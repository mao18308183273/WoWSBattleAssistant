using System;
using System.Text;

namespace WoWSBattleAssistant.Services;

/// <summary>一次"跨山射击"判定的结果。</summary>
public sealed class CrossMountainAdvice
{
    public bool HasBallistics;
    public bool HasTerrain;
    public double DistanceKm;
    public double FlightSec;
    public double ApexM;
    public double ImpactAngleDeg;
    public double ImpactSpeed;
    public int LandSpans;
    public double LandMeters;
    public double IslandHeightAssumed;

    /// <summary>一句话结论（给气泡/日志用）。</summary>
    public string Verdict = "";

    /// <summary>多行明细（给 AI / 排障页用）。</summary>
    public string Detail = "";

    public bool Ok => HasBallistics;
}

/// <summary>
/// 跨山射击判定（需求 2）：弹道解算 + 陆地掩码遮挡 + 分级结论。
///
/// 【为什么不读地形高度】
/// `terrain.bin` 的高度场已定位但 2D 排布尚未解出；而 760×760 底图的 alpha 通道
/// 就是干净的陆地掩码（坐标残差 0）。所以这里做**两级判定**：
///   ① 平面：弹道连线是否穿过陆地、穿过多长 → <see cref="TerrainMaskService"/>
///   ② 高度：弹道顶点 vs 可调"岛高阈值"（默认 80m，玩家可在设置里改）
/// 结论刻意写成"可能可越顶"而不是"能命中"——我们确实没有逐岛真高。
///
/// 【后续升级点】
/// 探针已经加入 `Lesta.rayCast(...RAYCAST_TERRAIN)` 的实机探测（`lesta_probe.json`）。
/// 一旦签名确定，这里把"平面采样"换成"对地形做射线"，就能给出真正的遮挡判定。
/// </summary>
public static class CrossMountainAdvisor
{
    /// <summary>默认岛高阈值（米）。WoWS 的岛多为 40~150m，80m 是保守中值。</summary>
    public const double DefaultIslandHeightM = 80;

    /// <summary>
    /// 评估一次"我方 → 敌舰"的跨山射击。
    /// </summary>
    /// <param name="myShipInternal">我方战舰内部名（如 PJSB018_Yamato_1944），用于查弹道数据</param>
    /// <param name="shellType">AP / HE / SAP（找不到就用第一种）</param>
    /// <param name="distanceMeters">与我方距离（米）</param>
    /// <param name="mapName">地图名（用于取掩码）</param>
    /// <param name="myNx">我方归一化坐标 X（mapPosition，0~1，可为 null）</param>
    /// <param name="myNy">我方归一化坐标 Y</param>
    /// <param name="targetNx">目标归一化坐标 X</param>
    /// <param name="targetNy">目标归一化坐标 Y</param>
    /// <param name="islandHeightMeters">岛高阈值（米）</param>
    public static CrossMountainAdvice Evaluate(
        string? myShipInternal, string? shellType, double distanceMeters, string? mapName,
        double? myNx, double? myNy, double? targetNx, double? targetNy,
        double islandHeightMeters = DefaultIslandHeightM)
    {
        var r = new CrossMountainAdvice
        {
            DistanceKm = distanceMeters / 1000.0,
            IslandHeightAssumed = islandHeightMeters,
        };

        // ---- ① 弹道 ----
        var traj = GunDataService.SolveTrajectory(myShipInternal, null, distanceMeters, shellType ?? "AP");
        if (traj == null)
        {
            r.Verdict = distanceMeters <= 0
                ? "距离未知，无法解算弹道"
                : $"{r.DistanceKm:0.0} km 超出该舰主炮射程（或缺少该舰弹道数据）";
            r.Detail = r.Verdict;
            return r;
        }
        r.HasBallistics = true;
        r.FlightSec = traj.FlightTimeSec;
        r.ApexM = traj.ApexMeters;
        r.ImpactAngleDeg = traj.ImpactAngleDeg;
        r.ImpactSpeed = traj.ImpactSpeed;

        var sb = new StringBuilder();
        sb.AppendLine($"距离 {r.DistanceKm:0.0} km｜飞行 {r.FlightSec:0.0} s｜顶点 {r.ApexM:0} m" +
                      $"｜落角 {r.ImpactAngleDeg:0}°｜落速 {r.ImpactSpeed:0} m/s");

        // ---- ② 遮挡 ----
        if (myNx is double x1 && myNy is double y1 && targetNx is double x2 && targetNy is double y2)
        {
            var (spans, landMeters, hasData) = TerrainMaskService.SampleLine(
                mapName, x1, y1, x2, y2, distanceMeters);
            r.HasTerrain = hasData;
            r.LandSpans = spans;
            r.LandMeters = landMeters;

            // ---- 距离口径自检（2026-10-31 用户反馈"20 多公里报成 9.6 公里"）----
            // 用同一份归一化坐标按图尺寸再算一遍距离：两个数如果差很多，
            // 说明 mapPosition 不是整图归一化（或被标定压扁了），直接把证据写进日志。
            double sizeM = TerrainMaskService.GetSpaceSizeMeters(mapName);
            if (sizeM > 0)
            {
                double dx = x2 - x1, dy = y2 - y1;
                double nd = Math.Sqrt(dx * dx + dy * dy);
                double mapKm = nd * sizeM / 1000.0;
                sb.AppendLine($"口径自检：归一化差 {nd:0.0000} × 图边长 {sizeM / 1000:0.0} km → {mapKm:0.0} km" +
                              $"（当前用的距离是 {r.DistanceKm:0.0} km）");
                if (r.DistanceKm > 0.5 && mapKm > 0.5 &&
                    Math.Abs(mapKm - r.DistanceKm) / r.DistanceKm > 0.30)
                {
                    sb.AppendLine($"⚠ 两种距离口径不一致（差 {Math.Abs(mapKm - r.DistanceKm) / r.DistanceKm:P0}）：" +
                                  "mapPosition 可能不是整图归一化，跨山/遮挡结论仅供参考");
                }
            }
        }

        if (!r.HasTerrain)
        {
            r.Verdict = $"无地形数据（未知地图），仅弹道：{r.DistanceKm:0.0} km / {r.FlightSec:0.0} s";
            r.Detail = sb.ToString() + "地形掩码缺失：先跑 Tools/extract_terrain_masks.py，并确认地图名可匹配。";
            return r;
        }

        if (r.LandSpans == 0)
        {
            r.Verdict = $"可直射：无遮挡（{r.DistanceKm:0.0} km，飞行 {r.FlightSec:0.0} s，落角 {r.ImpactAngleDeg:0}°）";
            r.Detail = sb.ToString() + "弹道平面未穿过任何陆地。";
            return r;
        }

        // 越顶判定：顶点高于"岛高阈值"就认为有机会从顶上过
        bool canClear = r.ApexM > islandHeightMeters;
        sb.AppendLine($"途中穿过 {r.LandSpans} 段陆地，累计约 {r.LandMeters:0} m；" +
                      $"顶点 {r.ApexM:0} m vs 岛高阈值 {islandHeightMeters:0} m");

        r.Verdict = canClear
            ? $"可能可越顶：穿岛 {r.LandSpans} 段，顶点 {r.ApexM:0} m > 阈值 {islandHeightMeters:0} m" +
              $"（落角 {r.ImpactAngleDeg:0}°，越顶后命中甲板概率随落角增大）"
            : $"建议换位：顶点 {r.ApexM:0} m ≤ 岛高阈值 {islandHeightMeters:0} m，弹道会被山体挡住";

        r.Detail = sb.ToString() +
                   "注意：岛高是**阈值假设**（地图内各岛高度不同，我们没有逐岛真高），" +
                   "结论只作参考；后续用 Lesta.rayCast(RAYCAST_TERRAIN) 可升级为真遮挡判定。";
        return r;
    }
}
