using System;
using System.Collections.Generic;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 点亮事件闸门 —— 决定"这次点亮要不要真的去问 AI"。
///
/// 【用户抱怨的原话】
/// "开局的点亮完全是点亮一个；包括灭点之后重新点亮，结果又分析占用大量资源。"
///
/// 【根因】
/// 旧实现的去重只有两个闸：
///   ① 连续可见 1.5 秒（防抖）
///   ② 同一艘船 30 秒内只提示一次
/// 但 30 秒冷却一过，灭点→重新点亮就会**再来一次完整 AI 分析**。
/// 一局里敌舰反复被点亮/灭点（视野遮挡、分线、烟幕）非常频繁，
/// 于是 AI 被调用十几次 —— 额度烧掉、界面刷屏、还互相覆盖。
///
/// 【本闸门的规则】
/// 对每艘敌舰维护一个状态机：
///   Unseen ──首次点亮──> Spotted（问 AI 一次）
///   Spotted ──灭点──> Spotted（**仍然记得**，不重置）
///   Spotted ──重新点亮──> 取决于"沉默时长"和"状态变化"：
///        · 灭点后 < ReSpotSilenceSeconds（默认 45 秒）→ **不重复问 AI**
///          （这是视野抖动，不是新情报）
///        · 灭点后 >= 45 秒 → 认为是"新的交战"，问一次 AI
///        · 期间敌舰血量跨过重要档位（>25% 血量的显著变化）→ 问一次 AI
///   此外全局还有：
///   · 单局 AI 调用次数上限（默认 12 次）—— 超过就不再问，宁可少说也不错说
///   · 全局最小间隔（默认 8 秒）—— 一波交火不会连打十几次
///
/// 这样"灭点后重新点亮"在绝大多数情况下**不再消耗 AI**，但真正的新情报仍然会被捕捉。
/// </summary>
public sealed class SpotEventGate
{
    /// <summary>一艘敌舰的点亮状态。</summary>
    private sealed class ShipState
    {
        /// <summary>本局是否已经问过 AI（首次点亮已处理）。</summary>
        public bool AskedThisBattle { get; set; }

        /// <summary>上次问 AI 的时刻。</summary>
        public DateTime LastAskedAt { get; set; } = DateTime.MinValue;

        /// <summary>上次灭点的时刻（用于算沉默时长）。</summary>
        public DateTime UnspottedAt { get; set; } = DateTime.MinValue;

        /// <summary>上次问 AI 时的血量百分比（用于判定状态显著变化）。</summary>
        public double LastHpPercent { get; set; } = 1.0;

        /// <summary>当前是否可见。</summary>
        public bool Visible { get; set; }
    }

    private readonly Dictionary<long, ShipState> _ships = new();

    /// <summary>沉默超过这个时长后重新点亮，算"新交战"，值得再问一次 AI。</summary>
    public int ReSpotSilenceSeconds { get; set; } = 45;

    /// <summary>两次 AI 决策之间的全局最小间隔（秒）。</summary>
    public int MinGapSeconds { get; set; } = 8;

    /// <summary>单局最多问 AI 多少次。</summary>
    public int MaxCallsPerBattle { get; set; } = 12;

    /// <summary>血量相对上次下降超过这个比例（绝对百分点）才算"状态显著变化"。</summary>
    public double SignificantHpDropRatio { get; set; } = 0.25;

    /// <summary>本局已问 AI 的次数。</summary>
    public int CallsThisBattle { get; private set; }

    /// <summary>最近一次问 AI 的时刻。</summary>
    public DateTime LastCallAt { get; private set; } = DateTime.MinValue;

    /// <summary>本局被"沉默抖动"挡掉的重复点亮次数（诊断用）。</summary>
    public int SuppressedCount { get; private set; }

    /// <summary>新对局开始时调用，清空所有状态。</summary>
    public void ResetBattle()
    {
        _ships.Clear();
        CallsThisBattle = 0;
        LastCallAt = DateTime.MinValue;
        SuppressedCount = 0;
    }

    /// <summary>
    /// 判断一次可见状态变化是否值得问 AI。
    /// </summary>
    /// <param name="vehicleId">敌舰 id。</param>
    /// <param name="visible">当前是否可见。</param>
    /// <param name="hpPercent">当前血量百分比（0~1），未知时传 -1。</param>
    /// <param name="now">当前时刻。</param>
    /// <param name="reason">若放行，说明放行原因（写日志用）。</param>
    /// <returns>true = 值得问 AI；false = 本次跳过。</returns>
    public bool ShouldAsk(long vehicleId, bool visible, double hpPercent, DateTime now, out string reason)
    {
        reason = "";

        if (!_ships.TryGetValue(vehicleId, out var st))
        {
            st = new ShipState();
            _ships[vehicleId] = st;
        }

        // ---- 灭点：只记录沉默时刻，不重置"已问过" ----
        if (!visible)
        {
            if (st.Visible)
            {
                st.UnspottedAt = now;
                st.Visible = false;
            }
            return false;
        }

        bool wasVisible = st.Visible;
        st.Visible = true;

        // ---- 还在持续可见（不是新点亮）→ 不问 ----
        if (wasVisible) return false;

        // ---- 首次点亮 → 问 ----
        if (!st.AskedThisBattle)
        {
            reason = "首次点亮";
            return Pass(st, hpPercent, now, out reason);
        }

        // ---- 重新点亮：看沉默时长 ----
        double silence = st.UnspottedAt == DateTime.MinValue
            ? double.MaxValue
            : (now - st.UnspottedAt).TotalSeconds;

        if (silence < ReSpotSilenceSeconds)
        {
            // 刚灭就又亮 —— 大概率是视野抖动（分线/遮挡/渲染延迟），不重复消耗。
            SuppressedCount++;
            reason = $"灭点后仅 {silence:0} 秒重新点亮，判为视野抖动，跳过";
            return false;
        }

        // ---- 沉默够久，但期间血量没大变化 → 仍是老情报 ----
        if (hpPercent >= 0 && st.LastHpPercent - hpPercent < SignificantHpDropRatio)
        {
            SuppressedCount++;
            reason = $"沉默 {silence:0} 秒后重新点亮但血量无显著变化，跳过";
            return false;
        }

        reason = $"沉默 {silence:0} 秒后重新点亮";
        return Pass(st, hpPercent, now, out reason);
    }

    /// <summary>全局闸门（调用次数上限 + 最小间隔）。</summary>
    private bool Pass(ShipState st, double hpPercent, DateTime now, out string reason)
    {
        reason = "";

        if (CallsThisBattle >= MaxCallsPerBattle)
        {
            SuppressedCount++;
            reason = $"本局 AI 决策次数已达上限（{MaxCallsPerBattle}），跳过";
            return false;
        }

        if (LastCallAt != DateTime.MinValue &&
            (now - LastCallAt).TotalSeconds < MinGapSeconds)
        {
            SuppressedCount++;
            reason = $"距上次 AI 决策不足 {MinGapSeconds} 秒，跳过";
            return false;
        }

        // 占用额度
        st.AskedThisBattle = true;
        st.LastAskedAt = now;
        if (hpPercent >= 0) st.LastHpPercent = hpPercent;
        CallsThisBattle++;
        LastCallAt = now;
        return true;
    }
}
