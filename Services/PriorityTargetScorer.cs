using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace WoWSBattleAssistant.Services;

/// <summary>一个候选目标的打分结果（可解释：每个维度都能单独看）。</summary>
public sealed class ScoredTarget
{
    public long VehicleId;
    public string Label = "";
    public string? PlayerName;
    public double DistanceKm;
    public double? SpeedKnots;
    public double? HeadingDeg;
    public int Level;

    /// <summary>总分 0~100。</summary>
    public double Score;

    // 各维度贡献（0~1 归一化后的加权前值，方便排障时看"为什么它排第一"）
    public double HatePart;
    public double DistancePart;
    public double HealthPart;
    public double ThreatPart;
    public double AnglePart;
    public double FirepowerPart;

    public string Explain() =>
        $"仇恨{HatePart:0.00} 距离{DistancePart:0.00} 残血{HealthPart:0.00} " +
        $"威胁{ThreatPart:0.00} 航向{AnglePart:0.00} 火力{FirepowerPart:0.00}";
}

/// <summary>
/// 优先目标打分（需求 5）：把"仇恨值"作为主权重，其余按需求给的维度加权。
///
/// 【权重（需求 5.3 的综合）】
///   仇恨 0.35｜距离 0.20｜残血 0.15｜威胁(等级/舰种) 0.15｜航向角(是否朝我) 0.10｜火力 0.05
///
/// 【仇恨值怎么算】
/// 需求 5.1："哪方单位对我造成伤害越高，仇恨越高"。
/// 探针的伤害事件（`onReceiveDamagesOnShip`）带攻击者 id 与伤害，
/// 这里按 `Victim == 我` 过滤后按攻击者累加，再对全场最大值归一化。
/// 若一局里没有任何伤害事件（开局/单方面碾压），全部为 0——此时排名由距离/威胁决定，
/// 这是**预期行为**，不是 bug。
///
/// 【为什么权重放代码里而不是设置项】
/// 用户还没给具体数值；等实测几局后按"AI 建议是否靠谱"再调，比先做一堆滑块更实际。
/// </summary>
public static class PriorityTargetScorer
{
    public const double WHate = 0.35;
    public const double WDistance = 0.20;
    public const double WHealth = 0.15;
    public const double WThreat = 0.15;
    public const double WAngle = 0.10;
    public const double WFirepower = 0.05;

    /// <summary>
    /// 对敌方存活舰打分并降序返回。
    /// </summary>
    /// <param name="ships">全部舰船（内部按阵营过滤）</param>
    /// <param name="myTeam">我方阵营 id</param>
    /// <param name="myVehicleId">自己的 vehicleId（用于过滤"谁在打我"）</param>
    /// <param name="events">探针伤害/开火事件（可为空）</param>
    /// <param name="myRangeKm">我方主炮射程（公里，用于"是否已进入射程"加分；0=未知）</param>
    public static List<ScoredTarget> Rank(
        IReadOnlyList<ProbeDataMonitor.ProbeShip> ships,
        int myTeam,
        long myVehicleId,
        IReadOnlyList<ProbeDataMonitor.ProbeEvent>? events,
        double myRangeKm)
    {
        var result = new List<ScoredTarget>();
        if (ships == null || ships.Count == 0) return result;

        var me = ships.FirstOrDefault(s => s.IsOwn) ?? ships.FirstOrDefault(s => s.VehicleId == myVehicleId);

        // ---- 仇恨：按攻击者累加"打我的伤害" ----
        var hateByAttacker = new Dictionary<long, double>();
        double maxHate = 0;
        if (events != null && me != null)
        {
            foreach (var e in events)
            {
                if (e.Damage <= 0) continue;
                if (e.Victim != me.VehicleId) continue;    // 只看打我的人
                if (e.Shooter == 0 || e.Shooter == me.VehicleId) continue;
                hateByAttacker.TryGetValue(e.Shooter, out var cur);
                cur += e.Damage;
                hateByAttacker[e.Shooter] = cur;
                if (cur > maxHate) maxHate = cur;
            }
        }

        var enemies = ships
            .Where(s => s.IsAlive && !s.IsOwn && s.TeamId != myTeam && s.DistanceMeters is > 0)
            .ToList();
        if (enemies.Count == 0) return result;

        double maxDist = enemies.Max(s => s.DistanceMeters ?? 0);
        if (maxDist <= 0) maxDist = 1;

        foreach (var e in enemies)
        {
            var st = new ScoredTarget
            {
                VehicleId = e.VehicleId,
                Label = ProbeDataMonitor.PrettifyShip(e.ShipName) ?? e.Name ?? "敌舰",
                PlayerName = e.Name,
                DistanceKm = (e.DistanceMeters ?? 0) / 1000.0,
                SpeedKnots = e.SpeedKnots,
                HeadingDeg = e.HeadingDeg,
                Level = e.Level ?? 0,
            };

            // 仇恨（0~1）
            hateByAttacker.TryGetValue(e.VehicleId, out var hate);
            st.HatePart = maxHate > 0 ? Math.Clamp(hate / maxHate, 0, 1) : 0;

            // 距离（越近越高；射程内额外加权，因为"打得着"才有意义）
            double dist = e.DistanceMeters ?? 0;
            st.DistancePart = Math.Clamp(1.0 - dist / maxDist, 0, 1);
            if (myRangeKm > 0 && dist <= myRangeKm * 1000.0) st.DistancePart = Math.Min(1.0, st.DistancePart + 0.15);

            // 残血（血量百分比越低越优先，但满血高威胁目标不该被无视 → 用 (1-hp) 的 0.7 次方压一压）
            double hpPct = e.HealthPercent is double p ? p : 1.0;
            st.HealthPart = Math.Clamp(Math.Pow(1.0 - hpPct, 0.7), 0, 1);

            // 威胁：等级（1~11）+ 舰种粗判（能从配置看出有主炮的按战列/巡洋加权）
            double lvl = Math.Clamp((e.Level ?? 5) / 11.0, 0, 1);
            double typeBonus = 0;
            try
            {
                if (e.Config != null)
                {
                    if (e.Config.ContainsKey("artillery")) typeBonus += 0.10;
                    if (e.Config.ContainsKey("torpedoes")) typeBonus += 0.05;
                }
            }
            catch { }
            if (e.IsBot) typeBonus -= 0.10;   // 人机决策更笨，威胁略低
            st.ThreatPart = Math.Clamp(lvl + typeBonus, 0, 1);

            // 航向角：目标朝我（0°）最危险，横穿/远离逐级降。
            st.AnglePart = ComputeApproachScore(me, e);

            // 火力：用主炮射程当代理（缺伤害/穿深模型，射程是最稳定的相对火力信号）
            double range = GunDataService.GetRangeMeters(e.ShipName, null);
            st.FirepowerPart = Math.Clamp(range / 25000.0, 0, 1);

            st.Score = 100.0 * (WHate * st.HatePart + WDistance * st.DistancePart
                                + WHealth * st.HealthPart + WThreat * st.ThreatPart
                                + WAngle * st.AnglePart + WFirepower * st.FirepowerPart);
            result.Add(st);
        }

        return result.OrderByDescending(s => s.Score).ToList();
    }

    /// <summary>
    /// "它是不是朝我开"：用目标的航向 与 "目标→我" 的方位差算。
    /// 返回 1 = 正对我，0 = 背对我/横穿。
    /// 缺航向或缺坐标时返回中性 0.5（不要因为没数据就把目标排到最后）。
    /// </summary>
    private static double ComputeApproachScore(ProbeDataMonitor.ProbeShip? me, ProbeDataMonitor.ProbeShip target)
    {
        if (me?.MapX is not double mx || me.MapY is not double my) return 0.5;
        if (target.MapX is not double tx || target.MapY is not double ty) return 0.5;
        if (target.HeadingDeg is not double hdg) return 0.5;

        // 目标 → 我的方位（地图 y 向下=南，与航向 0=北 一致）
        double dx = mx - tx;
        double dy = my - ty;
        if (Math.Abs(dx) < 1e-6 && Math.Abs(dy) < 1e-6) return 0.5;
        double bearing = (Math.Atan2(dx, -dy) * 180.0 / Math.PI + 360.0) % 360.0;
        double diff = Math.Abs(((bearing - hdg + 540.0) % 360.0) - 180.0); // 0=正对
        return Math.Clamp(1.0 - diff / 90.0, 0, 1);   // 90° 以上视为无威胁
    }

    /// <summary>给 AI / 日志用的紧凑文本（带分解得分，便于事后验证权重是否合理）。</summary>
    public static string Describe(IReadOnlyList<ScoredTarget> ranked, int top = 3)
    {
        if (ranked.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine("【优先目标（本地加权：仇恨0.35/距离0.20/残血0.15/威胁0.15/航向0.10/火力0.05）】");
        int n = 0;
        foreach (var t in ranked)
        {
            if (n++ >= top) break;
            var extras = new List<string>();
            if (t.SpeedKnots is double v) extras.Add($"{v:0}节");
            if (t.HeadingDeg is double h) extras.Add($"航向{h:0}°");
            sb.AppendLine($"  {n}. {t.Label}（{t.PlayerName}）{t.DistanceKm:0.0}km 得分 {t.Score:0}" +
                          (extras.Count > 0 ? "｜" + string.Join("｜", extras) : "") +
                          $"｜{t.Explain()}");
        }
        return sb.ToString().TrimEnd();
    }
}
