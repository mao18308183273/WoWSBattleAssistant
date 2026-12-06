using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace WoWSBattleAssistant.Services;

/// <summary>我方航空中队状态。</summary>
public sealed class SquadronState
{
    /// <summary>中队名/机型，可空。</summary>
    public string Name { get; set; } = "";

    /// <summary>剩余飞机数。</summary>
    public int PlanesAlive { get; set; }

    /// <summary>出击时飞机数。</summary>
    public int PlanesTotal { get; set; }

    /// <summary>中队血量比 0~1（拿不到就按 PlanesAlive/PlanesTotal 推）。</summary>
    public double HealthPercent { get; set; } = 1;

    /// <summary>攻击力系数（鱼雷/炸弹/火箭不同，默认 1）。</summary>
    public double AttackPower { get; set; } = 1;
}

/// <summary>一个可选攻击目标。</summary>
public sealed class StrikeTarget
{
    public long ShipId { get; set; }
    public string Name { get; set; } = "";

    /// <summary>我方（或中队）到该舰距离（公里）。</summary>
    public double DistanceKm { get; set; }

    public AntiAirProfile? AntiAir { get; set; }

    /// <summary>目标剩余血量比（1=满血）。</summary>
    public double HealthPercent { get; set; } = 1;

    /// <summary>是否已被标记为优先目标（如高战力玩家）。</summary>
    public bool IsPriority { get; set; }
}

/// <summary>一条攻击建议。</summary>
public sealed class StrikeAdvice
{
    public StrikeTarget Target { get; set; } = new();

    /// <summary>期望收益分（越高越好）。</summary>
    public double Score { get; set; }

    /// <summary>"推荐"/"可打"/"不建议"。</summary>
    public string Verdict { get; set; } = "";

    /// <summary>一句话理由，玩家要能一眼看懂。</summary>
    public string Reason { get; set; } = "";

    /// <summary>预计损失飞机比例（0~1）。</summary>
    public double ExpectedLossPercent { get; set; }
}

/// <summary>
/// 航空中队攻击建议（纯计算，不做 UI/网络/读文件）。
///
/// 【为什么用"期望收益"而不是直接打血最少的】
/// 航母一次出击的飞机是有限资源。目标选错不仅打不出伤害，还会把整队飞机
/// 送进高防空圈，下一波就没得打了。所以这里把"能打出多少收益"和
/// "会损失多少飞机"放在同一个分数里权衡，并把理由写出来让玩家自己能判断。
///
/// 【可解释性优先】
/// 所有系数都是常量 + 中文理由，不引入黑盒模型；玩家看懂理由后可以推翻建议。
/// </summary>
public static class AirStrikeAdvisor
{
    /// <summary>
    /// 飞机往返防空圈的近似速度（公里/秒）。
    /// 0.25 km/s ≈ 900 km/h，是各系航母航速/鱼雷机巡航速度的粗略中位数；
    /// 游戏里实际速度随机型与加速状态浮动，这里只用于"相对比较"，不追求绝对精确。
    /// </summary>
    private const double ApproachSpeedKmPerSec = 0.25;

    /// <summary>
    /// 单架飞机的等效血量经验值。游戏数据里拿不到"中队总血量"，
    /// 用 架数 × 该系数 作为分母把 DPS×暴露秒数 换算成损失比例。
    /// 取 1000（高等级飞机实际约 1500~2500），刻意偏低，宁可高估损失也不要把玩家飞机送掉；
    /// 这个值只影响损失百分比的绝对量级，不影响同一批目标之间的相对排序。
    /// </summary>
    private const double PlaneHitPoints = 1000.0;

    /// <summary>优先目标的收益加成（高价值玩家/指挥舰值得多冒一点风险）。</summary>
    private const double PriorityBonus = 1.4;

    /// <summary>判定"推荐"的损失上限：超过这个比例就不值得把整队飞机压上。</summary>
    private const double RecommendedLossLimit = 0.4;

    /// <summary>判定"不建议"的损失下限：再高基本等于送飞机。</summary>
    private const double ForbiddenLossLimit = 0.75;

    /// <summary>排名前 30% 才可能拿到"推荐"。</summary>
    private const double TopPercent = 0.30;

    /// <summary>
    /// 评估所有目标，按期望收益降序返回前 maxResults 条。
    /// 排名与"推荐"判定基于**完整目标列表**，先截断再排名会让阈值失真。
    /// </summary>
    public static List<StrikeAdvice> Evaluate(
        SquadronState squadron, IEnumerable<StrikeTarget> targets, int maxResults = 5)
    {
        var result = new List<StrikeAdvice>();
        if (maxResults <= 0) return result;

        squadron ??= new SquadronState();
        var list = (targets ?? Enumerable.Empty<StrikeTarget>())
            .Where(t => t != null)
            .ToList();
        if (list.Count == 0) return result;

        // 中队有效血量只算一次，所有目标共用同一个分母。
        double effectiveHp = EstimateSquadronHitPoints(squadron);
        double attackPower = Math.Max(0, squadron.AttackPower);

        var ranked = new List<StrikeAdvice>(list.Count);
        foreach (var target in list)
        {
            var antiAir = target.AntiAir;
            double rangeKm = antiAir?.MaxRangeKm ?? 0;
            double dps = antiAir?.TotalDps ?? 0;

            // 进出防空圈的暴露时间：射程 × 2（进+出）÷ 速度。
            // 射程 0（未知/无防空）时暴露时间按 0 处理，损失不会凭空捏造。
            double exposureSec = rangeKm > 0 ? rangeKm * 2 / ApproachSpeedKmPerSec : 0;

            double loss = exposureSec > 0 && dps > 0
                ? dps * exposureSec / effectiveHp
                : 0;
            loss = Math.Clamp(loss, 0, 1);

            // 收益：攻击力 × 目标血量（满血目标能打出更多伤害）× 优先目标加成。
            // 注意这里用的是**目标** HealthPercent；中队血量只影响上面的损失。
            double targetHp = Math.Clamp(target.HealthPercent, 0, 1);
            double benefit = attackPower * (1 + targetHp) * (target.IsPriority ? PriorityBonus : 1);

            ranked.Add(new StrikeAdvice
            {
                Target = target,
                Score = benefit * (1 - loss),
                ExpectedLossPercent = loss,
                Reason = BuildReason(target, loss),
            });
        }

        // 同分时损失小的优先，避免顺序受输入列表影响。
        ranked = ranked
            .OrderByDescending(a => a.Score)
            .ThenBy(a => a.ExpectedLossPercent)
            .ToList();

        // "前 30%"至少给 1 个名额，否则目标很少时永远没人能当"推荐"。
        int topCount = Math.Max(1, (int)Math.Ceiling(ranked.Count * TopPercent));
        for (int i = 0; i < ranked.Count; i++)
        {
            var advice = ranked[i];
            // 损失过高时即使收益第一也不推荐——这条优先于排名。
            if (advice.ExpectedLossPercent > ForbiddenLossLimit)
                advice.Verdict = "不建议";
            else if (i < topCount && advice.ExpectedLossPercent < RecommendedLossLimit)
                advice.Verdict = "推荐";
            else
                advice.Verdict = "可打";
        }

        return ranked.Take(maxResults).ToList();
    }

    /// <summary>
    /// 估算中队还能承受多少伤害（等效血量）。
    /// 优先用 HealthPercent；它为 0（拿不到）时按剩余架数/出击架数推。
    /// 架数也全是 0 时按一个满编小队兜底，避免调用方漏填字段导致所有分数归零。
    /// </summary>
    private static double EstimateSquadronHitPoints(SquadronState squadron)
    {
        double hpRatio = squadron.HealthPercent;
        if (hpRatio <= 0 && squadron.PlanesTotal > 0)
            hpRatio = squadron.PlanesAlive / (double)squadron.PlanesTotal;
        hpRatio = Math.Clamp(hpRatio, 0.02, 1);

        int planes = squadron.PlanesAlive > 0
            ? squadron.PlanesAlive
            : (squadron.PlanesTotal > 0 ? squadron.PlanesTotal : 4);
        return Math.Max(1, planes * PlaneHitPoints * hpRatio);
    }

    /// <summary>生成人话理由，例如 "防空 7.2km/188秒伤，预计损失 35% 飞机，目标残血 40%"。</summary>
    private static string BuildReason(StrikeTarget target, double loss)
    {
        var sb = new StringBuilder();
        var aa = target.AntiAir;
        if (aa == null || aa.MaxRangeKm <= 0)
        {
            // 没有射程就不知道暴露时间，明确写"数据缺失"而不是"无防空"，
            // 免得玩家误以为可以贴脸投弹。
            sb.Append("防空数据缺失（按无防空估算）");
        }
        else if (aa.IsEstimated)
        {
            // 估值来自官方能力值反推：只用来说"相对强弱"，不能冒充绝对数值。
            // 玩家看到"评级 88/100"就知道这是比较用的，不会拿 7.2km 去卡距离。
            sb.Append($"防空评级 {aa.PowerScore}/100（无绝对数值，按相对强弱排序）");
        }
        else
        {
            sb.Append($"防空 {aa.MaxRangeKm:0.#}km/{aa.TotalDps:0}秒伤");
            // 只有射程、秒伤为 0 时，损失会被算成 0，必须明确提示"可能低估"，
            // 否则玩家会以为这条建议是无风险的。
            if (aa.TotalDps <= 0)
                sb.Append("（秒伤缺失，损失可能被低估）");
        }

        sb.Append($"，预计损失 {loss * 100:0}% 飞机");

        if (target.IsPriority)
            sb.Append("，优先目标");

        double targetHp = Math.Clamp(target.HealthPercent, 0, 1);
        if (targetHp >= 0.99)
            sb.Append("，目标满血");
        else
            sb.Append($"，目标残血 {targetHp * 100:0}%");

        return sb.ToString();
    }
}
