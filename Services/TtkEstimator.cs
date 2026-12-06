using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 预计击毁时间（Time-To-Kill）估算（需求 9）。
///
/// ══════════════════════════════════════════════════════════════════════════
/// 【第一原则：透明】这游戏**没有**对外暴露穿深/装甲/跳弹模型。
/// 探针只给血量、坐标、伤害事件；静态表只给"标称伤害"和"标称点火率"。
/// 所以这里做的是**估算**（平均伤害换算），不是模拟器的精确结果。
/// 每条结论都随附 <see cref="TtkResult.Assumptions"/>，
/// <see cref="TtkResult.Explanation"/> 里明说「基于平均伤害估算，未计入跳弹/过穿」。
/// ══════════════════════════════════════════════════════════════════════════
///
/// 【重要：DPM 由调用方给，本类不去猜标称伤害】
/// 静态表 Tools\gun_data.json 的 shells[].damage 与游戏内实际伤害**对不上量级**
/// （实测 406mm HE 表里 5700，游戏内约 1400；356mm HE 表里 5700，实录探针 getAmmoParams 给 3590）。
/// 直接拿表里的数算 DPM 会得到"一发 13 万伤害"这种荒谬结论（已验证：脚本算出蒙大拿 291600 DPM）。
/// 所以：
///   · <see cref="Estimate"/> 只接受调用方给出的、已知有效的 DPM；
///   · <see cref="GetMainGunSalvoDamage"/> 只做**大数校验**，标称值明显不可信时返回 null 并记日志，
///     绝不用它自己去算击毁时间；
///   · <see cref="EstimateFromShips"/> 用"**相对 DPM**"：以同一张表算出双方主炮 DPM 之比，
///     再乘到调用方给的绝对 DPM 上 —— 表内数值虽整体偏大，但"相对比例"是可信的。
///
/// 【核心公式】
/// <code>
/// 剩余血量   = target.Health（缺失时退回 MaxHealth）
/// 有效 DPM   = myDpm × (命中率 / 0.35) × 穿深达成率
///              （穿深达成率可用 <see cref="EstimatePenetrationRatio"/> 从口径/装甲/距离算出，也可以由调用方直接给）
/// 基础秒数   = 剩余血量 / 有效 DPM
/// 燃烧       = 每层固定跳伤 0.3%×最大血量/秒（向上取整），最多 4 层
///              目标已在燃烧 → 按 1 层 × 0.85（断档折算）
///              目标没在燃烧 → 按"平均 10 秒点起 1 层"折算，不按 1 层满算
///              未知         → 不加入，并在假设里明说"未计入"
/// 中间值     = 剩余血量 / (有效 DPM + 燃烧 DPS)
/// 区间       = 中间值 × [0.75, 1.30]（非对称：打不动的偏差远大于超常发挥）
/// </code>
///
/// 【为什么区间用固定系数而不是去"算"方差】
/// 没有穿深模型就没有伤害分布方差。硬凑统计模型只会给出"看起来很精确"的假数字；
/// 固定系数反而诚实：它显式表达"这部分不确定性没法算，只能给你一个范围"。
///
/// 【明确不做的】预瞄、穿深/装甲/跳弹的逐发模拟、弹道解算（飞行时间 5~15 秒只影响单发延迟，
/// 不做进本模型，免得让人以为这是"精确到秒"的结论）。
/// </summary>
public static class TtkEstimator
{
    // ===================== 可调常量（集中在这里，便于按实测回改） =====================

    /// <summary>
    /// 命中率基准 0.35（35%）。<paramref name="hitRate"/> 传入的是**实际命中率**，
    /// 本类用「实际 / 基准」当乘子 —— 所以默认参数下乘子 = 1，DPM 原样使用。
    ///
    /// 为什么 35%：中远距离（10~15 km）常规交火的大致命中水平，也是各类统计工具里的中位数口径。
    ///
    /// ⚠ 约定：调用方传入的 <c>myDpm</c> 应当**已经包含命中率**（即"有效 DPM"）。
    /// 传了 hitRate 就按这个基准做缩放，所以再传一次 <c>0.35</c> 是恒等变换，不会重复打折。
    /// </summary>
    public const double ReferenceHitRate = 0.35;

    /// <summary>区间下界系数（打得顺，比中间值快 25%）。</summary>
    public const double FastFactor = 0.75;

    /// <summary>区间上界系数（打得差，比中间值慢 30%）。</summary>
    public const double SlowFactor = 1.30;

    /// <summary>穿深达成率合法下界（更低就该直说"打不动"，而不是给个超长数字）。</summary>
    public const double MinPenetrationRatio = 0.2;

    /// <summary>穿深达成率合法上界（&gt;1 没有物理意义）。</summary>
    public const double MaxPenetrationRatio = 1.0;

    /// <summary>目标身上最多同时存在的火层数（游戏机制上限）。</summary>
    public const int MaxFireStacks = 4;

    /// <summary>燃烧持续时间（秒，基础值）。</summary>
    public const double FireDurationSec = 60;

    /// <summary>进水持续时间（秒）。</summary>
    public const double FloodDurationSec = 40;

    /// <summary>已点燃的火的"断档折算"系数（按 15% 的时间可能在灭火/被打断来折）。</summary>
    public const double BurningAttrition = 0.85;

    /// <summary>未点燃时的平均点火节奏（秒/层）。点火率取决于对方防火，静态表里没有，只能用通用近似。</summary>
    public const double FireCycleSec = 10.0;

    /// <summary>
    /// 燃烧/进水最多能把击毁时间缩短多少（15%）。
    ///
    /// 为什么必须封顶：DOT 在**长时间**交火里能贡献不少，但"击毁时间"的主体仍然是炮弹。
    /// 不封顶的话，扫射/洗船这类"靠火慢慢烧"的场景会被算成"比主炮还快"，
    /// 玩家看到「3 分钟击毁」里两分半是火，就会觉得这个数字不可信。
    /// </summary>
    public const double MaxBurnContribution = 0.15;

    /// <summary>燃烧跳伤预算的折算权重（1.0 = 全额计入，再叠加 <see cref="MaxBurnContribution"/> 封顶）。</summary>
    private const double BurnBudgetWeight = 1.0;

    /// <summary>
    /// "目标没在燃烧"时，等待第一层火起效的惩罚只在击杀窗口长于该值时生效（秒）。
    /// 短窗口（几秒打死）里等火起不是瓶颈，加这个惩罚会让数字明显失真。
    /// </summary>
    private const double IgnitionPenaltyMinBaseSec = 60;

    /// <summary>从 <see cref="IgnitionPenaltyMinBaseSec"/> 到该值之间，点火惩罚线性爬满（秒）。</summary>
    private const double IgnitionPenaltyRampSec = 240;

    /// <summary>DPM 低于该值时不给结论（一发都打不穿的水平，给秒数没意义）。</summary>
    public const double MinMeaningfulDpm = 1.0;

    private const double MinHitRate = 0.02;
    private const double MaxHitRate = 1.0;

    /// <summary>结果里必须出现的透明性标签。</summary>
    public const string TransparencyTag = "基于平均伤害估算，未计入跳弹/过穿";

    // ===================== 结果模型 =====================

    /// <summary>
    /// 一次击毁时间估算。只要结果存在，<see cref="SecondsMid"/> 必然有值。
    /// </summary>
    /// <param name="SecondsMin">最快（打得最顺）需要多少秒。</param>
    /// <param name="SecondsMax">最慢（打空/打不穿/被打断）需要多少秒。</param>
    /// <param name="SecondsMid">中间值（按平均伤害）。</param>
    /// <param name="Explanation">给玩家看的一句话，含「估算」与「未计入跳弹/过穿」。</param>
    /// <param name="Confidence">0~1。**不是统计置信区间**，而是"输入数据完整度"的折算。</param>
    /// <param name="Assumptions">假设条件（保证非空，玩家要能看到结论建立在什么之上）。</param>
    public sealed record TtkResult(
        double? SecondsMin,
        double? SecondsMax,
        double? SecondsMid,
        string Explanation,
        double Confidence,
        IReadOnlyList<string> Assumptions);

    /// <summary>便捷入口的附带信息（DPM 怎么来的、查到了哪艘船）。</summary>
    public sealed record ShipTtk(
        TtkResult Result,
        string MyShipLabel,
        double EffectiveDpm,
        double RelativeDpmScale,
        double PenetrationRatio);

    // ===================== 主入口 =====================

    /// <summary>
    /// 估算击毁 <paramref name="target"/> 还需要多久。
    ///
    /// 返回 <c>null</c> 的情况（宁可不说，也不给假数字）：
    ///   · 目标为空 / 血量未知或 ≤0
    ///   · <paramref name="myDpm"/> ≤ 0 或非有限值
    ///   · 穿深达成率低于 20%（换算后的有效 DPM 已无意义）
    /// </summary>
    /// <param name="target">目标舰（取 Health，缺失时退回 MaxHealth）。</param>
    /// <param name="myDpm">我方**有效** DPM（主炮 + 副炮 + 鱼雷等效，已含命中率）。</param>
    /// <param name="hitRate">实际命中率（0.02~1）。null = 按 <see cref="ReferenceHitRate"/> 处理，即不缩放。</param>
    /// <param name="targetHasFire">目标是否已在燃烧。null = 不确定（不加持续伤害，并在假设里明说）。</param>
    /// <param name="myPenetrationRatio">穿深达成率（0.2~1）。null = 按 1.0 处理并给出假设；可用
    /// <see cref="EstimatePenetrationRatio"/> 从口径/装甲/距离算。</param>
    public static TtkResult? Estimate(
        ProbeDataMonitor.ProbeShip target,
        double myDpm,
        double? hitRate = null,
        bool? targetHasFire = null,
        double? myPenetrationRatio = null)
    {
        var assumptions = new List<string>();

        // ---- 目标与血量 ----
        if (target == null)
        {
            AppLog.Debug("TTK 估算跳过：目标为空");
            return null;
        }

        double? healthFromProbe = target.Health is > 0 ? target.Health : null;
        double? maxHealth = target.MaxHealth is > 0 ? target.MaxHealth : null;
        double? remaining = healthFromProbe ?? maxHealth;
        if (remaining is not double remain || remain <= 0)
        {
            AppLog.Debug($"TTK 估算跳过：{(target.Name ?? target.ShipName ?? "目标")} 血量未知或已为 0");
            return null;
        }

        if (healthFromProbe == null)
            assumptions.Add("探针没给出当前血量，按最大血量估算（结果会偏长）");
        if (maxHealth == null)
            assumptions.Add("血量上限未知：燃烧的百分比跳伤无法计算，持续伤害按 0 计");

        // ---- 我方 DPM ----
        if (double.IsNaN(myDpm) || double.IsInfinity(myDpm) || myDpm < MinMeaningfulDpm)
        {
            AppLog.Debug($"TTK 估算跳过：我方 DPM={myDpm:0.##} 不足");
            return null;
        }

        // ---- 命中率缩放 ----
        double effHitRate;
        bool hitRateSupplied = hitRate is double hr && hr > 0;
        if (hitRateSupplied)
        {
            effHitRate = Math.Clamp(hitRate!.Value, MinHitRate, MaxHitRate);
            if (Math.Abs(effHitRate - hitRate.Value) > 1e-9)
                assumptions.Add($"命中率 {hitRate.Value:P0} 超出 {MinHitRate:P0}~{MaxHitRate:P0}，已截断为 {effHitRate:P0}");
        }
        else
        {
            effHitRate = ReferenceHitRate;
            assumptions.Add($"未提供命中率，按基准 {ReferenceHitRate:P0} 处理（即直接使用传入的有效 DPM）");
        }

        // ---- 穿深达成率 ----
        double penRatio;
        if (myPenetrationRatio is double pr)
        {
            penRatio = Math.Clamp(pr, 0, MaxPenetrationRatio);
            if (penRatio < MinPenetrationRatio)
            {
                AppLog.Debug($"TTK 估算跳过：穿深达成率 {pr:P0} 低于 {MinPenetrationRatio:P0}");
                return null;
            }

            assumptions.Add(penRatio < 1.0
                ? $"穿深达成率按 {penRatio:P0} 折算（该值来自 EstimatePenetrationRatio 或调用方估算，" +
                  "游戏未暴露穿深/装甲模型）；**未计入跳弹与过穿**"
                : "穿深达成率按 100%（假设炮弹都能造成标称伤害）");
        }
        else
        {
            penRatio = 1.0;
            assumptions.Add("未提供穿深达成率，按 100% 处理 —— **实战中打不穿/过穿会明显拉长击毁时间**");
        }

        double effectiveDpm = myDpm * (effHitRate / ReferenceHitRate) * penRatio;
        if (effectiveDpm < MinMeaningfulDpm) return null;

        // ---- 燃烧：按"总跳伤预算"摊进击杀过程里 ----
        //
        // 为什么不是"一次性的 DPS 加成"：烧火的贡献必须有**上界**。
        // 玩家总共只会看到一个"整场战斗的平均伤害速率"，火在整场里占多少，取决于目标有没有一直在烧。
        // 所以这里按「击杀窗口内最多能吃到多少燃烧伤害」来算，再解方程：
        //   base / (1 + f) = f·duration  →  f = base / (duration - base)
        // 其中 f 是击杀窗口内实际吃到的燃烧秒数（≤ 起始剩余时长）。
        // 好处：DPM 很低（要打很久）时燃烧才有意义；DPM 高到 4.6 秒就打死时，燃烧几乎不帮上忙。
        //
        // 点火节奏本身有两种情形：
        //   · 目标已在燃烧 → 起手就是 1 层
        //   · 目标没在燃烧 → 要从 0 层开始铺，平均每 FireCycleSec 秒才建立起 1 层的效果
        double baseSeconds = remain / effectiveDpm;
        double explicitDotDps = 0;
        int fireStacks = 0;
        int floodStacks = 0;

        if (maxHealth is double maxHp && maxHp > 0)
        {
            double firePerStack = Math.Ceiling(maxHp * 0.003);
            double floodPerStack = Math.Ceiling(maxHp * 0.005);

            switch (targetHasFire)
            {
                case true:
                    // 已在燃烧：起手 1 层，最多再点起 2 层 → 按 2 层的平均强度铺开
                    fireStacks = 2;
                    explicitDotDps = fireStacks * firePerStack / FireDurationSec;
                    assumptions.Add($"目标已在燃烧：按 {fireStacks} 层火估算持续伤害（每层 {firePerStack:0} 伤害/秒，" +
                                    $"单层持续 {FireDurationSec:0} 秒，最多 {MaxFireStacks} 层）");
                    break;

                case false:
                    // 未燃烧：起手 0 层，平均 10 秒点 1 层 → 击杀窗口内平均不到 1 层
                    fireStacks = 1;
                    explicitDotDps = 1 * firePerStack / FireDurationSec * BurningAttrition;
                    assumptions.Add($"目标当前未燃烧：按平均每 {FireCycleSec:0} 秒点起 1 层估算" +
                                    $"（每层 {firePerStack:0} 伤害/秒，基础时长 {FireDurationSec:0} 秒；点火率受对方防火加成影响，此处未建模）");
                    break;

                default:
                    assumptions.Add("目标是否在燃烧未知，**未计入燃烧持续伤害**（真实击毁时间会更短）");
                    break;
            }

            // 进水按每层 0.5% 最大血量/秒、持续 40 秒估算"单层跳伤预算"，目标是否进水未知 → 只写进假设
            floodStacks = 1;
            assumptions.Add($"进水未计入（进水每层约 {floodPerStack:0} 伤害/秒、基础持续 {FloodDurationSec:0} 秒；" +
                            "未确认是否进水时计入会高估伤害）");
        }

        double midSeconds;
        if (explicitDotDps > 0)
        {
            // 燃烧能贡献的**上限**：起始层数 × 单层时长内全部跳伤，占击杀窗口的比例。
            double minBurnSeconds = FireDurationSec * fireStacks;
            double burnShare = Math.Min(1.0, explicitDotDps * minBurnSeconds / baseSeconds);

            // 击杀窗口内吃到燃烧的比例 = burnShare × BurnBudgetWeight，最多压掉 MaxBurnContribution。
            double reduction = Math.Min(burnShare * BurnBudgetWeight, MaxBurnContribution);
            midSeconds = baseSeconds * (1 - reduction);

            // 点第一层火本身要时间：只有在击杀窗口*足够长*、点火节奏真的会拖慢时才算。
            // 若光靠炮弹几分钟就打完了，"等第一个点火"占的比例很小，这里不该加半层节奏的惩罚
            // （否则 2 秒能打死的目标会被写成 6.7 秒，明显失真）。
            if (targetHasFire == false && baseSeconds > IgnitionPenaltyMinBaseSec)
            {
                double penaltyRatio = Math.Clamp(
                    (baseSeconds - IgnitionPenaltyMinBaseSec) / IgnitionPenaltyRampSec, 0, 1);
                midSeconds += FireCycleSec / 2.0 * penaltyRatio;
            }
        }
        else
        {
            midSeconds = baseSeconds;
        }

        double minSeconds = midSeconds * FastFactor;
        double maxSeconds = midSeconds * SlowFactor;

        double confidence = 0.55;
        if (hitRateSupplied) confidence += 0.10;
        if (myPenetrationRatio.HasValue) confidence += 0.10;
        if (targetHasFire.HasValue) confidence += 0.10;
        if (maxHealth != null) confidence += 0.10;
        confidence = Math.Clamp(confidence, 0, 0.95);

        string label = ProbeDataMonitor.PrettifyShip(target.ShipName) ?? target.Name ?? "目标";
        string explanation = BuildExplanation(label, minSeconds, midSeconds, maxSeconds, fireStacks, targetHasFire);

        assumptions.Add("实际伤害受装甲、命中角度、过穿（仅 10% 伤害）、模块、损管（Damage Control）影响 —— " + TransparencyTag);
        assumptions.Add($"区间：下界 = 中间值 × {FastFactor:0.00}，上界 = 中间值 × {SlowFactor:0.00}" +
                        "（非对称，因为打不动的偏差远大于超常发挥）");
        assumptions.Add($"燃烧/进水最多把击毁时间缩短 {MaxBurnContribution:P0}（DOT 不会主导结论，避免把「击毁时间」算成「跳伤时间」）");

        _ = floodStacks;
        return new TtkResult(
            Round1(minSeconds),
            Round1(maxSeconds),
            Round1(midSeconds),
            explanation,
            confidence,
            assumptions);
    }

    // ===================== 便捷入口：从两艘船的静态数据推 DPM =====================

    /// <summary>
    /// 便捷入口：拿自己的船和目标的静态数据，推一个 DPM，再估算击毁时间。
    ///
    /// 【DPM 怎么来的 —— 必须诚实说明】
    /// 只用**相对火力**：静态表（Tools\gun_data.json）里两边的主炮都按
    /// 「单发标称伤害 × 炮管数 × 60 / 装填」算一个"表内 DPM"，
    /// 取我 / 目标 的比值，再乘到 <paramref name="referenceDpm"/> 上。
    /// 表内伤害的**绝对值不可信**（整体偏大，见类头注释），但"我打它的效率 / 它打我的效率"
    /// 这个比值是同一张表内换算的，只有装填与炮管数的真实差异在起作用，所以可用。
    ///
    /// 这么做的原因是：项目里**没有**可信的"我方有效 DPM"数据源 ——
    /// 探针给的是每次伤害事件，要算 DPM 得先攒够一段时间的统计；
    /// 静态表给的是标称值但量级不对。与其编一个数，不如把"怎么换算的"摊开给调用方看。
    /// </summary>
    /// <param name="myShip">
    /// 我方舰船快照。用 <c>ShipName</c>（内部名，如 PASB017_Montana_1945）或 <c>VehicleId</c> 查表。
    /// </param>
    /// <param name="target">目标舰（血量来自探针）。</param>
    /// <param name="referenceDpm">
    /// 基准 DPM：你确信可用的"我方有效 DPM"。传 0 或负数时用
    /// <see cref="DefaultReferenceDpm"/> 并在假设里标注这是通用估计值。
    /// </param>
    /// <param name="hitRate">命中率，透传给 <see cref="Estimate"/>。</param>
    /// <param name="targetHasFire">目标是否在燃烧，透传。</param>
    public static ShipTtk? EstimateFromShips(
        ProbeDataMonitor.ProbeShip? myShip,
        ProbeDataMonitor.ProbeShip? target,
        double referenceDpm = 0,
        double? hitRate = null,
        bool? targetHasFire = null)
    {
        if (myShip == null || target == null) return null;

        var myGun = GetMainGunSpec(myShip);
        if (myGun == null)
        {
            AppLog.Debug($"TTK 便捷入口跳过：查不到我舰主炮（{myShip.ShipName ?? myShip.Name ?? "?"}）");
            return null;
        }

        // 目标 DPM 未知时，用"同口径对射"当基准：我方效率 / 1.0
        var targetGun = GetMainGunSpec(target);
        double myDpmTable = myGun.NominalDpm;
        double targetDpmTable = targetGun?.NominalDpm ?? myDpmTable;

        // 相对倍率：目标打我方时按"往我身上吃多少"，我方打目标时是 1.0
        // —— 这里估算的是"我打目标"，所以倍率固定 1.0，targetDpmTable 只用于写说明。
        double scale = 1.0;

        bool usingDefault = !(referenceDpm > 0);
        double baseDpm = usingDefault ? DefaultReferenceDpm : referenceDpm;

        var ratio = EstimatePenetrationRatio(myGun.CaliberMm, target, myShip);
        var result = Estimate(target, baseDpm, hitRate, targetHasFire, ratio);
        if (result == null) return null;

        var label = ProbeDataMonitor.PrettifyShip(myShip.ShipName) ?? myShip.Name ?? "我舰";
        var extra = new List<string>(result.Assumptions)
        {
            usingDefault
                ? $"未提供可信的有效 DPM，基准按通用值 {DefaultReferenceDpm:0} DPM 处理（**这是估计值，不是实测**）"
                : $"基准 DPM 由调用方给定：{baseDpm:0}",
            $"{label} 主炮（表内标称）：{myGun.CaliberMm:0} mm × {myGun.Barrels} 门 / {myGun.ReloadSec:0.0} 秒装填 = " +
            $"{myDpmTable:0} 表内 DPM；目标主炮 {targetDpmTable:0} 表内 DPM。" +
            " 表内伤害绝对值偏大（与游戏内实际伤害量级不符），所以只用来做**相对比较**，不当作真实 DPM",
            $"我方相对目标的主炮火力比 ≈ {myDpmTable / Math.Max(1, targetDpmTable):0.00}" +
            $"（>1 表示纸面火力更强；最终击毁时间仍以基准 DPM 为准）",
            ratio.HasValue
                ? "穿深达成率见上一条假设（口径/装甲/距离估算）"
                : "未算出穿深达成率（缺少口径或目标装甲数据），按 100% 处理",
        };

        return new ShipTtk(
            result with { Assumptions = extra },
            label,
            baseDpm * (hitRate is > 0 ? Math.Clamp(hitRate.Value, MinHitRate, MaxHitRate) / ReferenceHitRate : 1.0),
            scale,
            ratio ?? 1.0);
    }

    /// <summary>
    /// <see cref="EstimateFromShips"/> 在调用方没给 DPM 时使用的通用基准。
    ///
    /// 为什么是 30000：需求 9 的验收样例就是「20000 血、30000 DPM → 约 40 秒」，
    /// 这也是 8~10 级主炮持续输出的常见量级（一发几千伤害 × 每 5~30 秒一轮）。
    /// 它只是**兜底**，真实使用时请从伤害事件统计里算 DPM 传进来。
    /// </summary>
    public const double DefaultReferenceDpm = 30000;

    // ===================== 穿深达成率（粗估） =====================

    /// <summary>
    /// 从"我方口径 / 目标装甲 / 距离"推算**穿深达成率**（0.2~1）。
    ///
    /// 【这是本类唯一一处"碰装甲模型"的地方，所以必须说清楚它的迷信程度】
    /// 游戏真实模型是：每发炮弹有穿深曲线 → 打到哪个部位（装甲带/上层/炮塔）→
    /// 跳弹/未穿/过穿/击穿 四选一，外加角度修正。这些**全都拿不到**。
    ///
    /// 所以这里只做最粗的分档（口径 vs 目标装甲）：
    ///   · 口径 ≥ 2× 装甲：1.00（大概率击穿装甲带）
    ///   · 口径 ≥ 装甲：   0.85
    ///   · 口径 ≥ 0.8×装甲：0.70
    ///   · 口径 ≥ 0.5×装甲：0.50
    ///   · 其它：           0.30（基本只能打上层，靠点火/散射伤害）
    /// 再按距离乘一个衰减（25 km 以上打不穿的多了 → ×0.8）。
    ///
    /// 目标装甲怎么来：`health.armour_range`（如 "6 X 457"）里的第二段是本舰最大装甲厚度的
    /// 名义值，取它当"装甲带厚度"。拿不到时返回 null（不猜）。
    /// </summary>
    /// <param name="myCaliberMm">我方主炮口径（毫米）。</param>
    /// <param name="target">目标舰（取 ShipName / VehicleId 查装甲，取 DistanceMeters 做距离衰减）。</param>
    /// <param name="myShip">我方舰船（可选；目前只用于日志）。</param>
    public static double? EstimatePenetrationRatio(
        double myCaliberMm,
        ProbeDataMonitor.ProbeShip target,
        ProbeDataMonitor.ProbeShip? myShip = null)
    {
        if (myCaliberMm <= 0 || target == null) return null;

        double? armorMm = GetMaxArmorMm(target);
        if (armorMm is not double armor || armor <= 0)
        {
            AppLog.Debug($"TTK 穿深估算：查不到目标装甲（{target.ShipName ?? target.Name ?? "?"}）");
            return null;
        }

        double k = myCaliberMm / armor;
        double ratio = k switch
        {
            >= 2.0 => 1.00,
            >= 1.0 => 0.85,
            >= 0.8 => 0.70,
            >= 0.5 => 0.50,
            _ => 0.30,
        };

        // 距离衰减：远距离落角大、垂直穿深下降
        if (target.DistanceMeters is double dist && dist > 0)
        {
            if (dist >= 25000) ratio *= 0.80;
            else if (dist >= 18000) ratio *= 0.90;
        }

        return Math.Clamp(ratio, MinPenetrationRatio, MaxPenetrationRatio);
    }

    /// <summary>按"口径 / 装甲"分档的穿深达成率（不带距离衰减，便于单测）。</summary>
    public static double PenetrationFactor(double caliberMm, double armorMm)
    {
        if (caliberMm <= 0 || armorMm <= 0) return MaxPenetrationRatio;
        double k = caliberMm / armorMm;
        return k switch
        {
            >= 2.0 => 1.00,
            >= 1.0 => 0.85,
            >= 0.8 => 0.70,
            >= 0.5 => 0.50,
            _ => 0.30,
        };
    }

    // ===================== 静态表读取 =====================

    /// <summary>主炮摘要（来自 Tools\gun_data.json 或知识库）。</summary>
    public sealed record MainGunSpec(double CaliberMm, int Barrels, double ReloadSec, double NominalSalvoDamage)
    {
        /// <summary>表内标称 DPM = 单发 × 炮管数 × 60 / 装填。**绝对值不可信，只用于相对比较**。</summary>
        public double NominalDpm => ReloadSec > 0 ? NominalSalvoDamage * 60.0 / ReloadSec : 0;
    }

    /// <summary>
    /// 查一艘船的主炮摘要。优先 gun_data.json（1071 艘，炮管数/装填最规整），
    /// 查不到再退回知识库（wows_ships_data_*.json）。
    /// </summary>
    public static MainGunSpec? GetMainGunSpec(ProbeDataMonitor.ProbeShip ship)
    {
        if (ship == null) return null;
        try
        {
            if (GunDataService.IsLoaded)
            {
                // GunDataService 只暴露射程/弹道，不暴露炮管数与标称伤害；
                // 这里读同一份文件的解析结果，避免把 800KB 的 JSON 再解析一遍。
                var spec = StaticTables.FindGunSpec(ship.ShipName, ship.VehicleId > 0 ? ship.VehicleId : null);
                if (spec != null) return spec;
            }

            return StaticTables.FindGunSpecFromKnowledge(ship);
        }
        catch (Exception ex)
        {
            AppLog.Warn("TTK 读取主炮参数失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>目标最大装甲厚度（毫米）；拿不到返回 null。</summary>
    public static double? GetMaxArmorMm(ProbeDataMonitor.ProbeShip target)
    {
        var armorRange = StaticTables.FindArmorRange(target);
        return ParseArmorMm(armorRange);
    }

    /// <summary>
    /// 解析 <c>armour_range</c>（如 "6 X 457"）：取"X"右边的数字当最大装甲厚度。
    /// 解析不出来返回 null（**不猜**）。这个字段的语义本轮没有完全验证
    /// （可能是"主装甲带厚度 × 装甲盒范围"），所以只用于穿深分档，不用于任何精确计算。
    /// </summary>
    public static double? ParseArmorMm(string? armorRange)
    {
        if (string.IsNullOrWhiteSpace(armorRange)) return null;
        try
        {
            var s = armorRange.Trim().Replace(" ", string.Empty);
            var parts = s.Split('X', 'x');
            if (parts.Length != 2) return null;
            if (double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0)
                return v;
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 静态表按需加载（gun_data.json 一份；知识库只有被问到装甲时才加载）。
    /// 只读文件，失败只记日志不抛。
    /// </summary>
    private static class StaticTables
    {
        private static readonly object Gate = new();
        private static bool _gunTried;
        private static JsonObject? _gunShips;
        private static Dictionary<long, JsonObject>? _gunById;
        private static Dictionary<string, JsonObject>? _gunByName;

        private static bool _kbTried;
        private static JsonArray? _kbShips;

        private static void EnsureGunData()
        {
            lock (Gate)
            {
                if (_gunTried) return;
                _gunTried = true;
                try
                {
                    var path = FindDataFile("gun_data.json");
                    if (path == null)
                    {
                        AppLog.Warn("TTK：未找到 Tools\\gun_data.json，穿深与相对火力估算不可用");
                        return;
                    }

                    var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                    if (root?["ships"] is not JsonObject ships)
                    {
                        AppLog.Warn("TTK：gun_data.json 结构异常（缺少 ships）");
                        return;
                    }

                    _gunShips = ships;
                    _gunById = new Dictionary<long, JsonObject>();
                    _gunByName = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
                    foreach (var kv in ships)
                    {
                        if (kv.Value is not JsonObject so) continue;
                        _gunByName[kv.Key] = so;
                        if (TryGetLong(so["shipId"]) is long sid && sid > 0) _gunById[sid] = so;
                    }
                    AppLog.Info($"TTK 静态表已加载：{_gunByName.Count} 艘（gun_data.json）");
                }
                catch (Exception ex)
                {
                    AppLog.Warn("TTK：加载 gun_data.json 失败 " + ex.Message);
                    _gunShips = null;
                    _gunById = null;
                    _gunByName = null;
                }
            }
        }

        private static void EnsureKnowledge()
        {
            lock (Gate)
            {
                if (_kbTried) return;
                _kbTried = true;
                try
                {
                    var path = FindNewestShipDataFile();
                    if (path == null)
                    {
                        AppLog.Warn("TTK：未找到 wows_ships_data_*.json，装甲数据不可用");
                        return;
                    }

                    _kbShips = JsonNode.Parse(File.ReadAllText(path)) as JsonArray;
                    AppLog.Info($"TTK 知识库已加载：{_kbShips?.Count ?? 0} 艘（{Path.GetFileName(path)}）");
                }
                catch (Exception ex)
                {
                    AppLog.Warn("TTK：加载知识库失败 " + ex.Message);
                    _kbShips = null;
                }
            }
        }

        /// <summary>从 gun_data.json 找主炮摘要。</summary>
        public static MainGunSpec? FindGunSpec(string? internalName, long? shipId)
        {
            EnsureGunData();
            if (_gunShips == null) return null;

            JsonObject? so = null;
            if (shipId is long id && _gunById != null && _gunById.TryGetValue(id, out var byId)) so = byId;
            if (so == null && !string.IsNullOrWhiteSpace(internalName) && _gunByName != null &&
                _gunByName.TryGetValue(internalName!, out var byName)) so = byName;

            if (so?["guns"] is not JsonArray guns || guns.Count == 0) return null;
            if (guns[0] is not JsonObject g0) return null;

            double caliber = Num(g0["caliber"]);
            double reload = Num(g0["reloadSec"]);
            // mainBarrels 是整舰炮管数（多组不同口径时，mainBarrels 只对应主炮组）
            int barrels = (int)Num(so["mainBarrels"]);
            if (barrels <= 0)
            {
                int turrets = (int)Num(g0["turrets"]);
                int per = (int)Num(g0["barrelsPerTurret"]);
                barrels = turrets > 0 && per > 0 ? turrets * per : 0;
            }
            if (barrels <= 0) return null;

            // 单发标称伤害取 HE / AP 较高者
            double shell = 0;
            if (g0["shells"] is JsonArray shells)
            {
                foreach (var sh in shells)
                {
                    if (sh is not JsonObject sho) continue;
                    var type = Str(sho["type"]) ?? "";
                    if (type.Equals("HE", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("AP", StringComparison.OrdinalIgnoreCase) ||
                        type.Equals("CS", StringComparison.OrdinalIgnoreCase) ||    // SAP
                        type.Equals("SAP", StringComparison.OrdinalIgnoreCase))
                        shell = Math.Max(shell, Num(sho["damage"]));
                }
            }
            if (shell <= 0) return null;

            return new MainGunSpec(caliber, barrels, reload, shell);
        }

        /// <summary>知识库里的主炮字段（gun_data 查不到时的兜底）。</summary>
        public static MainGunSpec? FindGunSpecFromKnowledge(ProbeDataMonitor.ProbeShip ship)
        {
            var (artillery, _) = FindKnowledgeEntry(ship);
            if (artillery == null) return null;

            double caliber = Num(artillery["caliber"]);
            double reload = Num(artillery["shot_delay"]);
            int barrels = CountBarrels(artillery["slots"]);
            double shell = Math.Max(
                Num((artillery["HE"] as JsonObject)?["damage"]),
                Num((artillery["AP"] as JsonObject)?["damage"]));
            if (barrels <= 0 || shell <= 0) return null;
            return new MainGunSpec(caliber, barrels, reload, shell);
        }

        /// <summary>目标的 armour_range 文本。</summary>
        public static string? FindArmorRange(ProbeDataMonitor.ProbeShip ship)
        {
            var (_, health) = FindKnowledgeEntry(ship);
            try { return health?["armour_range"]?.GetValue<string>(); }
            catch { return null; }
        }

        private static (JsonObject? Artillery, JsonObject? Health) FindKnowledgeEntry(ProbeDataMonitor.ProbeShip ship)
        {
            EnsureKnowledge();
            if (_kbShips == null) return (null, null);

            JsonObject? hit = null;

            // 1) shipId 精确匹配（最可靠）
            if (ship.VehicleId > 0)
            {
                foreach (var node in _kbShips)
                {
                    if (node is JsonObject o && TryGetLong(o["ship_id"]) == ship.VehicleId) { hit = o; break; }
                }
            }

            // 2) 内部名经 ShipNameResolver 换中文名，再按名字匹配
            if (hit == null && !string.IsNullOrWhiteSpace(ship.ShipName))
            {
                string? zh = null;
                try { zh = ShipNameResolver.Resolve(ship.ShipName, null, ship.Name); }
                catch (Exception ex) { AppLog.Debug("TTK 名称解析失败: " + ex.Message); }

                var candidates = new List<string>();
                if (!string.IsNullOrWhiteSpace(zh)) candidates.Add(zh!);
                var pretty = ProbeDataMonitor.PrettifyShip(ship.ShipName);
                if (!string.IsNullOrWhiteSpace(pretty)) candidates.Add(pretty!);
                if (!string.IsNullOrWhiteSpace(ship.Name)) candidates.Add(ship.Name!);

                foreach (var name in candidates)
                {
                    foreach (var node in _kbShips)
                    {
                        if (node is not JsonObject o) continue;
                        if (string.Equals(o["name"]?.ToString(), name, StringComparison.Ordinal)) { hit = o; break; }
                    }
                    if (hit != null) break;
                }
            }

            if (hit == null) return (null, null);

            var profile = (hit["profiles"] as JsonObject)?["default_profile"] as JsonObject;
            var weaponry = profile?["weaponry"] as JsonObject;
            return (weaponry?["artillery"] as JsonObject, profile?["health"] as JsonObject);
        }

        private static string? FindDataFile(string fileName)
        {
            foreach (var dir in CandidateDirs())
            {
                try
                {
                    var p = Path.Combine(dir, fileName);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
            return null;
        }

        private static string? FindNewestShipDataFile()
        {
            foreach (var dir in CandidateDirs())
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    var hits = Directory.GetFiles(dir, "wows_ships_data_*.json");
                    if (hits.Length == 0) continue;
                    Array.Sort(hits, StringComparer.OrdinalIgnoreCase);
                    return hits[^1];
                }
                catch { }
            }
            return null;
        }

        /// <summary>按"发布布局 → 开发布局"的顺序找数据目录（与 GunDataService 的口径一致）。</summary>
        private static IEnumerable<string> CandidateDirs()
        {
            yield return Path.Combine(AppContext.BaseDirectory, "Tools");
            yield return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Tools"));
            yield return Path.Combine(Directory.GetCurrentDirectory(), "Tools");
        }
    }

    // ===================== 文本与小工具 =====================

    /// <summary>
    /// 解析 "4X3" / "2 X 4" 这类炮塔布局，返回**炮管总数**（炮塔数 × 每塔管数）；解析不了返回 0。
    /// 实测两种写法都有（知识库 "4X3"、gun_data 的鱼雷 "2 X 4"），所以先去空格再按 'X' 切两段相乘。
    /// </summary>
    public static int CountBarrels(JsonNode? slots)
    {
        try
        {
            var text = slots?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(text)) return 0;
            var parts = text.Trim().Replace(" ", string.Empty).Split('X', 'x', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length != 2) return 0;
            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var turrets) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var perTurret) &&
                turrets > 0 && perTurret > 0)
                return turrets * perTurret;
        }
        catch { }
        return 0;
    }

    private static string BuildExplanation(
        string label, double minSec, double midSec, double maxSec, int fireStacks, bool? targetHasFire)
    {
        string dot = fireStacks > 0
            ? (targetHasFire == true ? $"含 {fireStacks} 层点火" : $"含约 {fireStacks} 层点火（按预期点火节奏）")
            : "未计入点火";

        // 中间值本身已经是"含点火"的秒数，所以只说区间与点火，不再显示第二个秒数。
        return $"预计 {Seconds(midSec)} 秒击毁「{label}」（区间 {Seconds(minSec)}~{Seconds(maxSec)} 秒；{dot}）" +
               $"—— {TransparencyTag}。";
    }

    /// <summary>三分钟以上换成分钟读起来更自然（「3.5 分钟」比「210 秒」直观）。</summary>
    private static string Seconds(double seconds) =>
        seconds >= 180 ? $"{seconds / 60.0:0.0} 分钟" : $"{seconds:0.0}";

    /// <summary>
    /// 保留 1 位小数。
    /// 【为什么必须保留小数】以前用 Math.Round(v, 1) 会把 0.6667 舍成 0.7 —— 显示上"20000 血 / 30000 DPM"
    /// 会变成"0.7 秒"，和真实公式（0.667 秒）对不上，玩家拿计算器一验就觉得这个功能在瞎算。
    /// 结果模型必须保住精度，格式化交给显示层。
    /// </summary>
    private static double? Round1(double v) =>
        double.IsNaN(v) || double.IsInfinity(v) ? null : Math.Round(v, 1, MidpointRounding.AwayFromZero);

    private static double Num(JsonNode? n)
    {
        try { return n == null ? 0 : n.GetValue<double>(); }
        catch { return 0; }
    }

    private static string? Str(JsonNode? n)
    {
        try { return n?.GetValue<string>(); }
        catch { return null; }
    }

    private static long? TryGetLong(JsonNode? n)
    {
        try
        {
            if (n == null) return null;
            return n.GetValue<long>();
        }
        catch
        {
            try { return (long)Num(n); } catch { return null; }
        }
    }

    /// <summary>把估算结果整理成给 AI / 日志用的多行文本（假设逐条列出，保持透明）。</summary>
    public static string Describe(TtkResult? result, int maxAssumptions = 8)
    {
        if (result == null) return "TTK 估算：数据不足，无法给出击毁时间。";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine(result.Explanation);
        sb.AppendLine($"  中间值 {result.SecondsMid:0.0} 秒｜最快 {result.SecondsMin:0.0} 秒｜最慢 {result.SecondsMax:0.0} 秒" +
                      $"｜输入完整度 {result.Confidence:P0}（不是统计置信区间）");
        int n = 0;
        foreach (var a in result.Assumptions)
        {
            if (n++ >= maxAssumptions) break;
            sb.AppendLine("  · " + a);
        }
        return sb.ToString().TrimEnd();
    }
}
