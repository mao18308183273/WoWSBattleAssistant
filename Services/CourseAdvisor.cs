using System;
using System.Collections.Generic;
using System.Linq;

namespace WoWSBattleAssistant.Services;

/// <summary>一条航线建议。</summary>
public sealed class CourseSuggestion
{
    /// <summary>建议航向（度，0=北，90=东）。</summary>
    public double HeadingDeg { get; set; }
    /// <summary>八方向文字（北/东北/…）。</summary>
    public string Compass { get; set; } = "";
    /// <summary>建议速度：全速 / 半速 / 倒车 / 停船。</summary>
    public string Speed { get; set; } = "全速";
    /// <summary>一句话理由（给气泡/语音）。</summary>
    public string Reason { get; set; } = "";
    /// <summary>方向向量（地图归一化坐标，dx 东、dy 南）。</summary>
    public double Dx { get; set; }
    public double Dy { get; set; }
    /// <summary>风险等级 0~1（越高越该撤）。</summary>
    public double Risk { get; set; }
    /// <summary>
    /// 距离是不是"估算值"：没有本局地图尺寸、也没有探针标定的真实距离时为 true，
    /// 文案里会带"距离为估算"的标注，避免 AI/玩家把 12km 兜底值当真值。
    /// </summary>
    public bool DistanceIsEstimate { get; set; }
}

/// <summary>
/// 航线建议器：**只给建议，不碰键盘**。
///
/// 【为什么只做建议，不做"真自动驾驶"】
/// 向游戏注入 W/A/S/D 让船自己跑，等于让程序替你操作 —— 这在《战舰世界》属于
/// 自动化脚本行为，有封号风险，而且会让"辅助"变成"代打"。
/// 所以这里只算出"往哪走、多快、为什么"，由叠加层画箭头 + 语音念出来，
/// 由你自己按键。既能减轻决策负担，又不动游戏输入。
///
/// 【判断依据（全部来自探针的真实数据）】
///  · 最近敌舰距离与方位 —— 决定"推进 / 保持距离 / 脱离"
///  · 自己的血量百分比   —— 残血时降低接战意愿
///  · 地图边界           —— 贴边时向内偏，避免被逼到墙角
///  · 队友重心           —— 孤军深入时朝队友靠拢
///
/// 【距离怎么来的（2026-11 修）】
/// 旧实现把归一化距离直接乘 12000 米，可真实地图有 10~16km，
/// 同一个 0.2 在 10km 图和 16km 图上差 1.2 公里，风险分档会整体偏移。
/// 现在按优先级取：
///   1. 探针标定后的真实距离 <see cref="ProbeDataMonitor.ProbeShip.DistanceMeters"/>（最准）；
///   2. map_sizes.json 里本局地图的 space_size（<see cref="MinimapTransform.GetSpaceSize"/>）；
///   3. 都拿不到才退回 12000m，并且 <see cref="CourseSuggestion.DistanceIsEstimate"/>=true、
///      文案里明确写"距离为估算"。
/// </summary>
public static class CourseAdvisor
{
    /// <summary>
    /// 本局地图名提供者（由接线方设置，例如拿到对局检测结果里的 MapName 后赋值）。
    /// 不设置时按 map_sizes.json 的默认边长估算，并在文案里标注"距离为估算"。
    /// </summary>
    public static Func<string?>? MapNameProvider { get; set; }

    /// <summary>1 世界单位 = 10 米（与 LiveReplayMonitor.K_METERS 同源）。</summary>
    private const double MetersPerWorldUnit = 10.0;

    /// <summary>兜底地图边长（米）：旧实现写死的 12000，现在只在查不到尺寸时使用。</summary>
    private const double FallbackSpanMeters = 12000.0;

    public static CourseSuggestion Suggest(
        ProbeDataMonitor.ProbeShip me,
        IReadOnlyList<ProbeDataMonitor.ProbeShip> allies,
        IReadOnlyList<ProbeDataMonitor.ProbeShip> enemies)
    {
        var s = new CourseSuggestion();

        if (me.MapX is not double mx || me.MapY is not double my)
        {
            s.Reason = "还没拿到我的坐标（探针数据未就绪）";
            s.Compass = "未知";
            return s;
        }

        // ---- 本局地图边长（米）：决定归一化距离怎么换算成公里 ----
        var (mapSpanMeters, mapSpanEstimated) = ResolveMapSpanMeters();

        // ---- 最近的敌舰 ----
        var threat = enemies
            .Where(e => e.IsAlive && e.MapX is double && e.MapY is double)
            .Select(e => new
            {
                Ship = e,
                Dist = DistanceNorm(mx, my, e.MapX!.Value, e.MapY!.Value),
            })
            .OrderBy(x => x.Dist)
            .FirstOrDefault();

        // HealthPercent 是非可空 double（缺数据时实现给 1.0），直接用
        double hp = me.HealthPercent;

        // ---- 边界压力：越贴边越往中间推 ----
        double edgeDx = 0, edgeDy = 0;
        const double margin = 0.10;
        if (mx < margin) edgeDx += 1;
        if (mx > 1 - margin) edgeDx -= 1;
        if (my < margin) edgeDy += 1;
        if (my > 1 - margin) edgeDy -= 1;

        double dx, dy;
        string speed;
        double risk;

        if (threat == null)
        {
            // 没有敌舰信息：往地图中心走，先占位置
            dx = 0.5 - mx;
            dy = 0.5 - my;
            speed = "全速";
            risk = 0.1;
            s.Reason = "没有可用的敌舰位置，先向地图中心靠拢、保持机动";
        }
        else
        {
            double tx = threat.Ship.MapX!.Value;
            double ty = threat.Ship.MapY!.Value;

            // 距离：真实标定值 > 地图尺寸换算 > 12km 兜底
            bool distanceEstimated;
            double distMeters;
            if (threat.Ship.DistanceMeters is double realDist && realDist > 0)
            {
                distMeters = realDist;
                distanceEstimated = false;
            }
            else
            {
                distMeters = threat.Dist * mapSpanMeters;
                distanceEstimated = mapSpanEstimated;
            }
            s.DistanceIsEstimate = distanceEstimated;
            string estimateNote = distanceEstimated ? "（距离为估算）" : "";
            string distText = $"{distMeters / 1000:0.0} 公里{estimateNote}";

            // 8 公里内已点亮的敌舰数量：用来近似"被集火"
            int nearVisible = 0;
            foreach (var e in enemies)
            {
                if (!e.IsAlive || e.Visible != true) continue;
                if (e.MapX is not double ex || e.MapY is not double ey) continue;
                if (DistanceNorm(mx, my, ex, ey) * mapSpanMeters <= 8000) nearVisible++;
            }

            // 分档给出"为什么危险"，文案按档位分支（不再一律念"残血 X%"）
            string cause;
            if (hp < 0.3 && distMeters < 6000)
            {
                risk = 0.9; cause = "残血";
            }
            else if (distMeters < 3000)
            {
                risk = 0.8; cause = "贴脸";
            }
            else if (nearVisible >= 3 && distMeters < 8000)
            {
                risk = 0.75; cause = "被集火";
            }
            else if (hp < 0.5 && distMeters < 5000)
            {
                risk = 0.7; cause = "残血";
            }
            else if (threat.Ship.Visible != true && distMeters < 6000)
            {
                risk = 0.5; cause = "未点亮近敌";
            }
            else
            {
                risk = 0.25; cause = "常规";
            }

            if (risk >= 0.7)
            {
                // 脱离：朝"远离敌人"的方向，同时往队友/地图内侧偏
                dx = mx - tx;
                dy = my - ty;

                // 速度按实际档位分支：只有"真残血"才值得全速跑，
                // 满血贴脸/被集火时半速拖刀，保留转向余量与烟幕时机。
                bool critical = cause == "残血" && hp < 0.3;
                speed = critical ? "全速" : "半速";

                s.Reason = cause switch
                {
                    "残血" => critical
                        ? $"残血 {hp:P0} 且最近敌舰仅 {distText}，全速脱离、拉烟/找岛断视角"
                        : $"残血档：血量 {hp:P0} 偏低，最近敌舰 {distText}，半速拖刀撤离、别再换血",
                    "贴脸" => $"贴脸：敌舰已到 {distText}（我血量 {hp:P0}，不是残血），半速转向脱离、拉烟断视角，别继续对轰",
                    "被集火" => $"被集火：{nearVisible} 艘已点亮敌舰在 8 公里内（最近 {distText}），半速拖刀离场、别当靶子",
                    _ => $"最近敌舰 {distText}，风险偏高，建议脱离接触",
                };
            }
            else if (risk >= 0.5)
            {
                // 保持距离：沿"切线"方向机动（既不完全贴脸也不算逃跑）
                (dx, dy) = PickTangent(mx, my, tx, ty);
                speed = "半速";
                s.Reason = cause == "未点亮近敌"
                    ? $"有未点亮的敌舰在 {distText} 内（可能已进雷击/伏击距离），半速切向机动、保持警惕"
                    : $"与最近敌舰 {distText}，半速切向机动保持距离、别直冲";
            }
            else
            {
                // 推进：朝敌人方向，但斜切一点避免正面对炮
                dx = tx - mx;
                dy = ty - my;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len > 1e-6)
                {
                    // 侧偏 25°：正面推容易被集火
                    double ang = Math.Atan2(dx, -dy) + 25 * Math.PI / 180;
                    dx = Math.Sin(ang) * len;
                    dy = -Math.Cos(ang) * len;
                }
                speed = "全速";
                s.Reason = $"最近敌舰 {distText}、血量 {hp:P0}，可以压上去，但走斜线别正面";
            }
        }

        // ---- 叠加边界修正（贴边时强行往回带）----
        dx += edgeDx * 0.6;
        dy += edgeDy * 0.6;
        if ((edgeDx != 0 || edgeDy != 0) && string.IsNullOrEmpty(s.Reason))
            s.Reason = "接近地图边界，建议向内侧转，避免被逼到角落";

        // ---- 归一化方向 ----
        double n = Math.Sqrt(dx * dx + dy * dy);
        if (n < 1e-9) { dx = 0; dy = -1; n = 1; }
        dx /= n; dy /= n;

        // 地图坐标：+X 东、+Y 南；航向 0=北
        double deg = Math.Atan2(dx, -dy) * 180.0 / Math.PI;
        if (deg < 0) deg += 360;

        s.Dx = dx;
        s.Dy = dy;
        s.HeadingDeg = deg;
        s.Compass = CompassOf(deg);
        s.Speed = speed;
        s.Risk = risk;
        if (string.IsNullOrEmpty(s.Reason)) s.Reason = "当前没有明显威胁，按既定路线推进";
        return s;
    }

    /// <summary>
    /// 计算"切向机动"方向：垂直于敌我连线，并保证**不朝向敌人**。
    ///
    /// 旧实现的 bug：切向向量与"指向敌人"的向量天然正交，点积恒等于 0，
    /// 所以 `if (点积 > 0) 反向` 这个判断永远不成立 —— 选哪一侧完全靠运气，
    /// 有可能选到"绕着敌人转"的那一侧，看起来就像主动贴上去。
    ///
    /// 现在的做法：
    ///   1. 用叉积符号在两支垂直方向里定一侧（取与"背离方向"同侧的那支）；
    ///   2. 把背离方向混入 40%，让合成向量与"指向敌人"的点积严格为负；
    ///   3. 最后再验一次，万一还朝向敌人就直接退回"纯背离"。
    /// </summary>
    private static (double Dx, double Dy) PickTangent(
        double mx, double my, double tx, double ty)
    {
        double ax = mx - tx;          // 背离方向（我 - 敌）
        double ay = my - ty;
        double awayLen = Math.Sqrt(ax * ax + ay * ay);
        if (awayLen < 1e-9) { ax = 0; ay = 1; awayLen = 1; }

        // 两支垂直方向
        double t1x = -ay, t1y = ax;
        double t2x = ay, t2y = -ax;

        // 叉积定侧：toward × t。取叉积为负的一支，
        // 表示切向落在"背离侧"（与 away 同侧），而不是绕向敌人。
        double towardX = -ax, towardY = -ay;
        double cross1 = towardX * t1y - towardY * t1x;
        double tangX = cross1 < 0 ? t1x : t2x;
        double tangY = cross1 < 0 ? t1y : t2y;
        double tangLen = Math.Sqrt(tangX * tangX + tangY * tangY);
        if (tangLen < 1e-9) return (ax / awayLen, ay / awayLen);
        tangX /= tangLen;
        tangY /= tangLen;

        // 混入背离分量：纯切向到敌人的距离不变，会一直"贴脸绕圈"；
        // 掺 40% 背离才能真的把距离拉大，同时保住侧身姿态。
        double dx = tangX + 0.4 * (ax / awayLen);
        double dy = tangY + 0.4 * (ay / awayLen);

        // 兜底校验：合成方向必须背离敌人（点积 < 0），否则直接退成纯背离
        double towardDot = dx * towardX + dy * towardY;
        if (towardDot >= 0) return (ax / awayLen, ay / awayLen);

        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-9) return (ax / awayLen, ay / awayLen);
        return (dx / len, dy / len);
    }

    /// <summary>
    /// 本局地图边长（米）+ 是否为兜底估算值。
    /// 优先问 <see cref="MinimapTransform"/> 的 map_sizes 表；拿不到就用 12km 并标记估算。
    ///
    /// 注意：map_sizes 里 12km 地图的 space_size 恰好也是默认值 1200，
    /// 所以**不能**用"等于默认值"判断是否估算 —— 那会把真实 12km 图标成估算。
    /// 这里只在"表没加载 / 没有地图名"时标估算。剩余不精确点：表已加载但地图名不认识时，
    /// GetSpaceSize 会安静地回退到 12km，这一层本类无法区分（已在报告里列为待确认项）。
    /// </summary>
    public static (double Meters, bool Estimated) ResolveMapSpanMeters()
    {
        string? mapName = null;
        try { mapName = MapNameProvider?.Invoke(); }
        catch (Exception ex) { AppLog.Debug("取本局地图名失败: " + ex.Message); }

        double units = MinimapTransform.GetSpaceSize(mapName);          // 世界单位
        bool tableLoaded = !string.IsNullOrEmpty(MinimapTransform.LoadedFrom);
        bool estimated = !tableLoaded || string.IsNullOrWhiteSpace(mapName) || units <= 0;

        double meters = units > 0 ? units * MetersPerWorldUnit : FallbackSpanMeters;
        if (double.IsNaN(meters) || meters <= 0) meters = FallbackSpanMeters;
        return (meters, estimated);
    }

    private static double DistanceNorm(double ax, double ay, double bx, double by)
    {
        double dx = bx - ax, dy = by - ay;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    public static string CompassOf(double deg)
    {
        int sector = (int)Math.Round(deg / 45.0) % 8;
        if (sector < 0) sector += 8;
        return sector switch
        {
            0 => "北",
            1 => "东北",
            2 => "东",
            3 => "东南",
            4 => "南",
            5 => "西南",
            6 => "西",
            _ => "西北",
        };
    }
}
