using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 主炮数据与弹道计算。
///
/// 【数据来源】
/// `Tools/gun_data.json` 由 `Tools/extract_gun_data.py` 从客户端静态提取
/// （1071 艘船，初速/弹重/射程/装填 100% 覆盖，已用蒙大拿/大和/得梅因/岛风等抽样核对）。
/// 只读文件，不碰游戏进程。
///
/// 【弹道模型】
/// 二维质点 + 二次阻力：a = -k·|v|·v + g。
/// 关键点：**k 不是凭空取的** —— 用该炮的"初速 + 最大射程"反解出 k
/// （即找出让 45° 抛射刚好落到 maxDist 的阻力系数），
/// 这样同一门炮在不同距离上的飞行时间/落角才自洽。
/// 这不是游戏内部的真实弹道（那需要完整弹道表），但用它判断
/// "20 公里外弹道最高点多少米、能不能越过前方障碍"已经够用。
/// </summary>
public static class GunDataService
{
    private sealed class Gun
    {
        public double RangeM;
        public double ReloadSec;
        public double CaliberMm;
        public List<(string Type, double Speed, double Mass)> Shells = new();
    }

    private static readonly Dictionary<string, Gun> _byName = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, Gun> _byId = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;
    private static readonly object _gate = new();

    public static bool IsLoaded { get { lock (_gate) return _loaded; } }

    /// <summary>加载映射表（启动时调用一次；失败只记日志，不阻断）。</summary>
    public static void Load()
    {
        lock (_gate)
        {
            if (_loaded) return;
            try
            {
                var path = FindFile();
                if (path == null)
                {
                    AppLog.Warn("未找到 Tools\\gun_data.json，射程将回落到估算值");
                    return;
                }

                var root = JsonNode.Parse(File.ReadAllText(path)) as JsonObject;
                if (root?["ships"] is not JsonObject ships)
                {
                    AppLog.Warn("gun_data.json 结构异常（缺少 ships）");
                    return;
                }

                int n = 0;
                foreach (var kv in ships)
                {
                    if (kv.Value is not JsonObject so) continue;
                    if (so["guns"] is not JsonArray guns || guns.Count == 0) continue;
                    var g0 = guns[0] as JsonObject;
                    if (g0 == null) continue;

                    var gun = new Gun
                    {
                        RangeM = Num(g0["rangeKm"]) * 1000.0,
                        ReloadSec = Num(g0["reloadSec"]),
                        CaliberMm = Num(g0["caliber"]),
                    };
                    if (g0["shells"] is JsonArray shells)
                    {
                        foreach (var sh in shells)
                        {
                            if (sh is not JsonObject sho) continue;
                            gun.Shells.Add((Str(sho["type"]) ?? "", Num(sho["speed"]), Num(sho["weight"])));
                        }
                    }
                    if (gun.RangeM <= 0 || gun.Shells.Count == 0) continue;

                    _byName[kv.Key] = gun;
                    var id = Str(so["shipId"]);
                    if (!string.IsNullOrEmpty(id)) _byId[id!] = gun;
                    n++;
                }

                _loaded = n > 0;
                AppLog.Info($"主炮数据已加载：{n} 艘（射程/初速/弹重）");
            }
            catch (Exception ex)
            {
                AppLog.Warn("加载 gun_data.json 失败: " + ex.Message);
            }
        }
    }

    private static string? FindFile()
    {
        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Tools", "gun_data.json"),
            Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Tools", "gun_data.json")),
            Path.Combine(Directory.GetCurrentDirectory(), "Tools", "gun_data.json"),
        };
        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }

    /// <summary>按内部名或舰船 id 取该舰主炮最大射程（米）；查不到返回 0。</summary>
    public static double GetRangeMeters(string? internalName, long? shipId)
    {
        if (!IsLoaded) return 0;
        lock (_gate)
        {
            if (shipId is long id && _byId.TryGetValue(id.ToString(), out var g1)) return g1.RangeM;
            if (!string.IsNullOrWhiteSpace(internalName))
            {
                if (_byName.TryGetValue(internalName!, out var g2)) return g2.RangeM;
                // 兜底：忽略大小写与后缀（Yamato_1944 → yamato）
                var key = internalName!.ToLowerInvariant();
                foreach (var kv in _byName)
                {
                    var k = kv.Key.ToLowerInvariant();
                    if (k == key || k.StartsWith(key, StringComparison.Ordinal) || key.StartsWith(k, StringComparison.Ordinal))
                        return kv.Value.RangeM;
                }
            }
        }
        return 0;
    }

    /// <summary>一条弹道解。</summary>
    public sealed class Trajectory
    {
        public double FlightTimeSec;
        public double ApexMeters;
        public double ImpactAngleDeg;
        public double ImpactSpeed;
        public double LaunchAngleDeg;
        public string Warning = "";
    }

    /// <summary>
    /// 计算"打到 <paramref name="targetMeters"/> 距离"时的高抛弹道。
    /// 返回 null 表示该炮打不到（超出最大射程）。
    /// </summary>
    /// <param name="shellType">AP / HE / SAP；找不到就用第一种</param>
    public static Trajectory? SolveTrajectory(string? internalName, long? shipId,
                                              double targetMeters, string shellType = "AP")
    {
        if (!IsLoaded) return null;
        Gun? gun = null;
        lock (_gate)
        {
            if (shipId is long id) _byId.TryGetValue(id.ToString(), out gun);
            if (gun == null && !string.IsNullOrWhiteSpace(internalName))
                _byName.TryGetValue(internalName!, out gun);
        }
        if (gun == null) return null;
        if (targetMeters > gun.RangeM * 1.001 || targetMeters < 100) return null;

        var shell = gun.Shells.Find(s => string.Equals(s.Type, shellType, StringComparison.OrdinalIgnoreCase));
        if (shell.Speed <= 0) shell = gun.Shells[0];
        if (shell.Speed <= 0) return null;

        // 用"初速 + 最大射程"反解阻力系数 k，再用同一 k 算任意距离的弹道
        double k = SolveDrag(shell.Speed, gun.RangeM);
        return Integrate(shell.Speed, targetMeters, k);
    }

    private const double G = 9.81;

    /// <summary>二分找 k，使 45° 抛射的最大射程等于 rangeM。</summary>
    private static double SolveDrag(double v0, double rangeM)
    {
        // 上界原来写 5e-5，实测不够：初速 800 m/s 时 5e-5 对应的 45° 射程还有 21.7 km，
        // 也就是"12 km 射程的炮"永远解不到正确阻力，弹道会算成又平又远。
        // 5e-3 覆盖到"2 km 射程"这种极端（v0=800 时 5e-4 → 4.2 km），留足余量。
        double lo = 0, hi = 5e-3;   // 阻力系数范围（1/m）
        for (int i = 0; i < 40; i++)
        {
            double mid = (lo + hi) / 2;
            double r = MaxRange(v0, mid);
            if (r > rangeM) lo = mid; else hi = mid;
        }
        return (lo + hi) / 2;
    }

    /// <summary>一次积分的原始结果。</summary>
    private readonly struct Shot
    {
        public readonly double Range, Time, Apex, ImpactDeg, ImpactSpeed;
        public Shot(double range, double time, double apex, double impactDeg, double impactSpeed)
        {
            Range = range; Time = time; Apex = apex; ImpactDeg = impactDeg; ImpactSpeed = impactSpeed;
        }
    }

    /// <summary>
    /// 给定初速/阻力系数/发射角，积分出一条弹道（有阻力，中点法，dt=20ms）。
    ///
    /// 【历史 bug 修复（2026-10-31）】
    /// 原实现写成 `vx = v0*sin(ang); vy = v0*cos(ang)` —— **水平和垂直分量写反了**。
    /// 45° 时两者相等所以"最大射程"没露馅，但任何非 45° 的角度都会算出荒谬结果：
    /// 实测 2.7 km 的射击报出"飞行 109.6 s / 顶点 14596 m / 落角 88°"。
    /// 另外原二分区间用了 3°~85° 跨越了 45° 这个极值点，射程随角度先增后减，
    /// 二分在非单调区间上会收敛到错误解 —— 现在改成"低伸/高抛两条单调分支分别求"。
    /// </summary>
    private static Shot Simulate(double v0, double k, double angDeg)
    {
        double rad = angDeg * Math.PI / 180;
        double x = 0, y = 0;
        double vx = v0 * Math.Cos(rad);      // 水平分量
        double vy = v0 * Math.Sin(rad);      // 垂直分量
        double t = 0, apex = 0;
        const double dt = 0.02;

        for (int step = 0; step < 20000; step++)
        {
            double sp = Math.Sqrt(vx * vx + vy * vy);
            if (sp < 1e-6) break;
            double ax = -k * sp * vx;
            double ay = -k * sp * vy - G;

            double vx2 = vx + ax * dt / 2, vy2 = vy + ay * dt / 2;
            double sp2 = Math.Sqrt(vx2 * vx2 + vy2 * vy2);
            double ax2 = -k * sp2 * vx2;
            double ay2 = -k * sp2 * vy2 - G;

            x += vx2 * dt;
            y += vy2 * dt;
            vx += ax2 * dt;
            vy += ay2 * dt;
            t += dt;
            if (y > apex) apex = y;

            if (y <= 0 && step > 2) break;
        }

        double impactDeg = Math.Atan2(-vy, Math.Max(Math.Abs(vx), 1e-6)) * 180 / Math.PI;
        return new Shot(x, t, apex, impactDeg, Math.Sqrt(vx * vx + vy * vy));
    }

    /// <summary>给定 k，45° 抛射的落地距离。</summary>
    private static double MaxRange(double v0, double k) => Simulate(v0, k, 45).Range;

    /// <summary>
    /// 二分求"打到 target 距离"的发射角。
    /// 分支必须单调：低伸 1°→45° 射程递增；高抛 45°→85° 射程递减。
    /// </summary>
    private static (double Ang, Shot Shot) SolveAngle(
        double v0, double k, double target, double lo, double hi, bool increasing)
    {
        double bestAng = (lo + hi) / 2, bestErr = double.MaxValue;
        Shot best = Simulate(v0, k, bestAng);

        for (int i = 0; i < 32; i++)
        {
            double ang = (lo + hi) / 2;
            var s = Simulate(v0, k, ang);
            double err = Math.Abs(s.Range - target);
            if (err < bestErr) { bestErr = err; bestAng = ang; best = s; }

            bool tooShort = s.Range < target;
            // 低伸：射程随角度增；高抛：射程随角度减
            if (increasing == tooShort) lo = ang; else hi = ang;
            if (hi - lo < 1e-3) break;
        }
        return (bestAng, best);
    }

    /// <summary>
    /// 求一条能打到 targetMeters 的弹道。
    ///
    /// 【两种解，取更贴近目标的那个】
    /// · 低伸解（1°~45°）：游戏正常射击用的就是这条，跨山判定应当以它为准；
    /// · 高抛解（45°~85°）：射程不够时才有意义，顶点更高但飞行时间极长。
    /// 原来只搜一条且区间跨越 45°，会收敛到物理上不存在的解。
    /// </summary>
    private static Trajectory? Integrate(double v0, double targetMeters, double k)
    {
        if (double.IsNaN(targetMeters))
        {
            var s45 = Simulate(v0, k, 45);
            return new Trajectory
            {
                FlightTimeSec = s45.Time,
                ApexMeters = s45.Apex,
                LaunchAngleDeg = 45,
                ImpactAngleDeg = s45.ImpactDeg,
                ImpactSpeed = s45.ImpactSpeed,
            };
        }

        var low = SolveAngle(v0, k, targetMeters, 1, 45, increasing: true);
        var high = SolveAngle(v0, k, targetMeters, 45, 85, increasing: false);

        bool useHigh = Math.Abs(high.Shot.Range - targetMeters) + 1.0 < Math.Abs(low.Shot.Range - targetMeters);
        var pick = useHigh ? high : low;

        // 误差过大（>5% 且 >200m）说明这个目标距离本来就不在解上（例如超过最大射程），
        // 仍然返回最好解，但把警告带上，免得调用方拿它当精确值。
        double err = Math.Abs(pick.Shot.Range - targetMeters);
        string warning = err > Math.Max(200, targetMeters * 0.05)
            ? $"弹道解残差 {err:0} m（目标 {targetMeters:0} m，该距离可能不可达）"
            : "";

        return new Trajectory
        {
            FlightTimeSec = pick.Shot.Time,
            ApexMeters = pick.Shot.Apex,
            LaunchAngleDeg = pick.Ang,
            ImpactAngleDeg = pick.Shot.ImpactDeg,
            ImpactSpeed = pick.Shot.ImpactSpeed,
            Warning = warning,
        };
    }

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
}
