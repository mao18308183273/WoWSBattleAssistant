using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;

namespace WoWSBattleAssistant.Services;

/// <summary>一次结算的结果（给调用方/UI 用：说明这次到底记没记、样本够不够）。</summary>
public readonly record struct SanctionRecordResult(
    bool Recorded,
    string Message,
    int Samples,
    double Coefficient,
    bool EnoughSamples);

/// <summary>
/// 服务器制裁检测（需求 15）。
///
/// 【思路】不比"感觉"，比**可计算的偏差**。三个独立指标各自出一个比值（1=正常）：
///
/// 1. 命中偏差（每局/滚动）：实际命中数 ÷ 理论期望命中数。
///    理论值 = 开火数 × 命中率(距离/散布模型)；由 <see cref="ExpectedHitRate"/> 给经验曲线。
/// 2. 阵容偏差（每局）：我方队伍战力 ÷ 敌方队伍战力。
///    低于 1 说明"总是给你匹配弱队友"，连续多局才计入（单局波动太大）。
/// 3. 集火偏差（PVE/PVP）：我承受的伤害占比 ÷ 我应承受的占比（按队伍人数均摊）。
///
/// 综合系数：
///   · 0.1 → 服务器很照顾你；1 → 正常；2~3 → 明显不利。
///   反着算：`1 / 平均偏差`，所以"偏差越大 → 系数越大"。
///
/// 【为什么要有历史】单局噪音极大（一次失误就 0 命中）。所以每个指标都在
/// `%APPDATA%\WoWSBattleAssistant\sanction.json` 里做**指数滑动平均**（α=0.3），
/// 只有连续偏离才涨到 2 以上 —— 这也是用户要求的"涨到一定程度再提醒"。
///
/// 【数据从哪来（2026-11 修）】
/// **本类不自己找文件、不解析回放**：<see cref="RecordBattle"/> 由外部在收到结算数据时
/// 显式调用并喂入本局数字（开火/命中/距离/双方战力/承伤）。零调用方时它就是纯 dormant，
/// 不会伪造"样本"。
///
/// 【样本不足必须说"样本不足"，不能给极端值】
/// 旧实现里 <see cref="ExpectedHitRate"/>(0)=0 → expected 被 1e-6 兜底 → ratio 直接爆到
/// 上限 5.0，一局 0 距离数据就能把"制裁系数"顶到顶。现在：
///   · 开火 <see cref="MinShotsForHitStats"/> 轮、或距离/战力/承伤分母缺失 → 该指标**跳过**；
///   · 三个指标全跳过 → 本局不计入样本，直接返回"样本不足"；
///   · 偏差比值统一夹在 [0.2, 3.0]，不再出现 5.0/8.0 这种极端值；
///   · 总样本 <see cref="MinSamplesForConclusion"/> 局时，结论明确标注"样本不足，仅供参考"。
/// </summary>
public static class SanctionDetector
{
    private static readonly object Gate = new();

    /// <summary>命中偏差至少需要多少轮开火（样本太少时 1 轮不中就是 ratio=0）。</summary>
    private const int MinShotsForHitStats = 5;

    /// <summary>给出结论前至少需要的有效对局数。</summary>
    private const int MinSamplesForConclusion = 5;

    private static string File_ => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WoWSBattleAssistant", "sanction.json");

    /// <summary>滚动状态：三项偏差的 EMA + 各自的样本数。</summary>
    private sealed class State
    {
        public double HitRatio = 1.0;      // 实际/期望
        public double LineupRatio = 1.0;   // 我方/敌方战力
        public double FocusRatio = 1.0;    // 实际承伤/应承伤
        public int HitSamples;             // 命中偏差的有效局数
        public int LineupSamples;          // 阵容偏差的有效局数
        public int FocusSamples;           // 集火偏差的有效局数
        public int Samples;                // 有效对局总数（至少一项指标入账）
        public double Coefficient = 1.0;
        public DateTime UpdatedAt = DateTime.MinValue;
    }

    private static State _state = new();

    private static void Load()
    {
        try
        {
            if (!File.Exists(File_)) return;
            var node = JsonNode.Parse(File.ReadAllText(File_)) as JsonObject;
            if (node == null) return;
            int samples = (int)Num(node["Samples"], 0);
            _state = new State
            {
                HitRatio = Num(node["HitRatio"], 1.0),
                LineupRatio = Num(node["LineupRatio"], 1.0),
                FocusRatio = Num(node["FocusRatio"], 1.0),
                // 旧文件没有分项样本数：按"总样本"回填，避免 Describe 显示成 0 局
                HitSamples = node["HitSamples"] == null ? samples : (int)Num(node["HitSamples"], 0),
                LineupSamples = node["LineupSamples"] == null ? samples : (int)Num(node["LineupSamples"], 0),
                FocusSamples = node["FocusSamples"] == null ? samples : (int)Num(node["FocusSamples"], 0),
                Samples = samples,
                Coefficient = Num(node["Coefficient"], 1.0),
            };
        }
        catch { }
    }

    private static void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(File_)!);
            var obj = new JsonObject
            {
                ["HitRatio"] = Math.Round(_state.HitRatio, 4),
                ["LineupRatio"] = Math.Round(_state.LineupRatio, 4),
                ["FocusRatio"] = Math.Round(_state.FocusRatio, 4),
                ["HitSamples"] = _state.HitSamples,
                ["LineupSamples"] = _state.LineupSamples,
                ["FocusSamples"] = _state.FocusSamples,
                ["Samples"] = _state.Samples,
                ["Coefficient"] = Math.Round(_state.Coefficient, 3),
                ["UpdatedAt"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
            File.WriteAllText(File_, obj.ToJsonString());
        }
        catch { }
    }

    /// <summary>经验命中率曲线：距离越远越低（游戏内散布随距离线性放大）。</summary>
    public static double ExpectedHitRate(double distanceKm)
    {
        // 距离未知（<=0）时**不猜**：返回 0 表示"这条曲线给不出期望"，
        // 调用方（RecordBattle）看到 0 会跳过命中指标，而不是拿 1e-6 兜底算出 5.0 的极端比值。
        if (distanceKm <= 0) return 0;
        // 近似：3km 内 45%，之后每公里掉 3.2 个百分点，最低 8%
        return Math.Clamp(0.45 - (distanceKm - 3) * 0.032, 0.08, 0.45);
    }

    /// <summary>
    /// 结算一局：把本局的三个偏差并入 EMA。
    ///
    /// **由外部显式喂数据**：本类不读回放、不扫日志、不自己找文件。
    /// 调用方拿到结算数字（例如探针/结算面板）后再调这里。
    /// 任一指标的分母不可靠（开火太少、距离未知、缺战力/承伤）时**跳过该指标**，
    /// 不拿 1e-6 之类的假分母硬算，也不产出 5.0 这种极端比值。
    /// </summary>
    /// <param name="shots">开火轮数（&lt;5 不计命中指标）</param>
    /// <param name="hits">命中次数</param>
    /// <param name="avgDistanceKm">平均交战距离（&lt;=0 视为未知，跳过命中指标）</param>
    /// <param name="myTeamPower">我方战力合计（可为 null，跳过阵容指标）</param>
    /// <param name="enemyTeamPower">敌方战力合计</param>
    /// <param name="myTaken">我承受的伤害</param>
    /// <param name="teamTaken">全队承受的伤害</param>
    /// <param name="teamSize">我方人数</param>
    public static SanctionRecordResult RecordBattle(int shots, int hits, double avgDistanceKm,
        double? myTeamPower, double? enemyTeamPower,
        double myTaken, double teamTaken, int teamSize)
    {
        lock (Gate)
        {
            Load();

            int recorded = 0;
            var skipped = new List<string>();

            // ---- 1) 命中偏差 ----
            if (shots < MinShotsForHitStats)
            {
                skipped.Add($"命中（开火 {shots} 轮 < {MinShotsForHitStats}）");
            }
            else if (avgDistanceKm <= 0)
            {
                skipped.Add("命中（交战距离未知）");
            }
            else
            {
                double expected = shots * ExpectedHitRate(avgDistanceKm);
                if (expected <= 0)
                {
                    skipped.Add("命中（期望命中数 <= 0）");
                }
                else
                {
                    double ratio = ClampRatio(hits / expected, 0.2, 3.0);
                    _state.HitRatio = Ema(_state.HitRatio, ratio);
                    _state.HitSamples++;
                    recorded++;
                }
            }

            // ---- 2) 阵容偏差 ----
            if (myTeamPower is > 0 && enemyTeamPower is > 0)
            {
                double ratio = ClampRatio(myTeamPower.Value / enemyTeamPower.Value, 0.2, 3.0);
                _state.LineupRatio = Ema(_state.LineupRatio, ratio);
                _state.LineupSamples++;
                recorded++;
            }
            else
            {
                skipped.Add("阵容（缺战力数据）");
            }

            // ---- 3) 集火偏差 ----
            if (teamTaken > 0 && teamSize > 0 && myTaken > 0)
            {
                double expected = teamTaken / teamSize;      // 均摊应承受
                if (expected <= 0)
                {
                    skipped.Add("集火（均摊承伤 <= 0）");
                }
                else
                {
                    double ratio = ClampRatio(myTaken / expected, 0.2, 3.0);
                    _state.FocusRatio = Ema(_state.FocusRatio, ratio);
                    _state.FocusSamples++;
                    recorded++;
                }
            }
            else
            {
                skipped.Add("集火（承伤/人数缺失）");
            }

            // 三个指标全跳过 → 本局**不计入样本**（否则 Samples 会被"空局"灌水）
            if (recorded > 0) _state.Samples++;
            _state.Coefficient = Compute(_state);
            _state.UpdatedAt = DateTime.Now;
            Save();

            bool enough = _state.Samples >= MinSamplesForConclusion;
            string skipNote = skipped.Count == 0 ? "" : "；跳过：" + string.Join("；", skipped);
            string message;
            if (recorded == 0)
            {
                message = "样本不足：本局没有可用的偏差数据，未计入统计" + skipNote;
            }
            else
            {
                message = $"已计入 {recorded} 项偏差，累计 {_state.Samples} 局"
                          + (enough ? "" : $"（样本不足 {MinSamplesForConclusion} 局，结论仅供参考）")
                          + skipNote;
            }

            return new SanctionRecordResult(recorded > 0, message, _state.Samples, _state.Coefficient, enough);
        }
    }

    /// <summary>把三个偏差折成一个 0.1~3 的系数（1=正常）。</summary>
    private static double Compute(State s)
    {
        // 没有任何有效样本：不给结论（coefficient 恒 1.0，而不是把空状态算成"略占便宜"）
        if (s.Samples <= 0) return 1.0;

        // 偏差越大 → 越不利。命中/阵容/集火三项取几何平均，任何一项崩掉都会抬升系数。
        // 命中：ratio<1 不利（该中没中）→ 1/ratio；阵容：ratio<1 不利 → 1/ratio；
        // 集火：ratio>1 不利（都打我）→ ratio。
        double hitPenalty = s.HitRatio > 0 ? 1.0 / s.HitRatio : 3.0;
        double lineupPenalty = s.LineupRatio > 0 ? 1.0 / s.LineupRatio : 3.0;
        double focusPenalty = s.FocusRatio;

        double geo = Math.Pow(Math.Max(1e-3, hitPenalty * lineupPenalty * focusPenalty), 1.0 / 3.0);
        // 样本少时向 1 收缩（避免第一局就喊制裁）
        double shrink = Math.Clamp(s.Samples / (double)MinSamplesForConclusion, 0.2, 1.0);
        double coef = 1.0 + (geo - 1.0) * shrink;
        return Math.Clamp(coef, 0.1, 3.0);
    }

    private static double ClampRatio(double ratio, double min, double max)
    {
        if (double.IsNaN(ratio) || double.IsInfinity(ratio)) return 1.0;
        return Math.Clamp(ratio, min, max);
    }

    private static double Ema(double old, double now) => 0.7 * old + 0.3 * now;

    /// <summary>给 AI 与 UI 用的一句话结论（**必定带样本量**）。</summary>
    public static string Describe()
    {
        lock (Gate)
        {
            Load();
            var s = _state;

            // 没样本就明说"没有样本"，不要拿默认 1.00 装作"正常"
            if (s.Samples <= 0)
            {
                return $"制裁系数：样本不足，暂无结论｜样本 0 局（至少需要 {MinSamplesForConclusion} 局有效数据）";
            }

            string mood;
            if (s.Samples < MinSamplesForConclusion)
            {
                mood = "样本不足，仅供参考";
            }
            else
            {
                mood = s.Coefficient switch
                {
                    <= 0.5 => "服务器明显很照顾你",
                    < 0.9 => "略占便宜",
                    <= 1.15 => "正常",
                    <= 2.0 => "略显不利",
                    <= 3.0 => "明显不利（疑似制裁）",
                    _ => "极不利",
                };
            }

            return $"制裁系数 {s.Coefficient:0.00}（{mood}）"
                   + $"｜命中偏差 {s.HitRatio:0.00}（{s.HitSamples} 局）"
                   + $"｜阵容偏差 {s.LineupRatio:0.00}（{s.LineupSamples} 局）"
                   + $"｜集火偏差 {s.FocusRatio:0.00}（{s.FocusSamples} 局）"
                   + $"｜样本 {s.Samples} 局"
                   + (s.Samples < MinSamplesForConclusion ? $"（不足 {MinSamplesForConclusion} 局，不下结论）" : "");
        }
    }

    /// <summary>当前系数（1=正常，越大越不利）。样本不足时仍返回 1.0。</summary>
    public static double Coefficient
    {
        get { lock (Gate) { Load(); return _state.Samples <= 0 ? 1.0 : _state.Coefficient; } }
    }

    /// <summary>当前是否已积累到可以下结论的样本量。</summary>
    public static bool HasEnoughSamples
    {
        get { lock (Gate) { Load(); return _state.Samples >= MinSamplesForConclusion; } }
    }

    private static double Num(JsonNode? n, double fallback)
    {
        try
        {
            if (n == null) return fallback;
            return double.TryParse(n.ToString(), out var v) ? v : fallback;
        }
        catch { return fallback; }
    }
}
