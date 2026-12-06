using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 回放流监视器 —— 注意：**它给不了实时数据**。
///
/// 【重要更正（2026-11-08 复核）】
/// 本类早期注释写的是"游戏会把战场记录**持续**写进 replays\temp.wowsreplay"，
/// 这个说法是**错的**，实测已两次否证：
///   · Tools\replay_live.py 开头就记着 2026-10-24 的实测结论："对局中不存在
///     temp.wowsreplay，只有打完才落盘"
///   · 2026-11-08 再次复核：replays\temp.wowsreplay 存在但 **0 字节**
/// 也就是说，回放**只在对局结束后**才完整，本类只能做"局后复盘"，
/// 不能用于对局中的实时判断。真正的实时数据走 ModsAPI 探针（ProbeDataMonitor）。
///
/// 【为什么还留着它】
/// 局后复盘仍然有价值：回放里有**逐 tick 的完整 float32 坐标**，是当前唯一能把
/// "坐标换算公式"验证到高精度的数据源（用它投影到地图底图上统计压岛率，
/// 20 张图 18 张成立、压岛率中位 0.0169%）。所以它现在的定位是
/// **离线标定与校验工具**，不是实时数据通路。
///
/// 【做法】
/// 启动 Tools\replay_live.py 的 --watch 模式（纯标准库，零依赖），它解析
/// 已落盘的回放并写成 JSON；本类定时读这个 JSON，翻译成可喂给 AI 的中文文本。
/// </summary>
public sealed class LiveReplayMonitor : IDisposable
{
    /// <summary>
    /// ★ 回放坐标单位 → 米的换算系数（1 世界单位 = 10 米，精确值）。
    ///
    /// 【为什么是 10.0】用 entity-id 把探针 JSON 的 mapPosition 与同名局回放的
    /// world x/z 配对 5 局后回归：mapX = 0.5 + worldX/(border_km*100)，
    /// 残差精确为 0，反解 span 全为整数 1200/800/1000/1600 单位（=12/8/10/16 km）。
    /// 推导过程见 Tools/coord_scale.py 顶部注释与 Tools/_research_minimap/README.md §2.2。
    ///
    /// 【不要改回 8.15】那是早期用 PositionEvent.speed 差分反解的值：相邻帧位移
    /// 只有 0.03~0.09 单位，量化噪声把结果系统性拉低。用它算出的距离和飞行时间
    /// 会比真值小 18.5%（要乘 10/8.15 = 1.227 才回到真值），提前量与射程判断随之全错。
    /// Python 侧唯一权威定义是 coord_scale.K_METERS，两边必须保持同一个值。
    /// </summary>
    public const double K_METERS = 10.0;

    /// <summary>快照 JSON 的落地位置（放在程序目录下，避免权限问题）。</summary>
    public string SnapshotPath { get; }

    public string? ReplaysDir { get; set; }
    public bool Running => _proc is { HasExited: false };
    public string LastStatus { get; private set; } = "未启动";
    public DateTime LastUpdate { get; private set; } = DateTime.MinValue;

    private Process? _proc;
    private Timer? _timer;
    private BattleSnapshot? _snapshot;
    private bool _disposed;

    public LiveReplayMonitor()
    {
        SnapshotPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WoWSBattleAssistant", "live_battle.json");
    }

    // ---------------------------------------------------------------- 启动/停止

    /// <summary>
    /// 启动后台解析进程。失败不会抛异常（没有 Python 也能继续用其它功能）。
    /// </summary>
    public bool Start(string? pythonExe = null, string? replaysDir = null)
    {
        if (replaysDir != null) ReplaysDir = replaysDir;
        if (string.IsNullOrWhiteSpace(ReplaysDir))
        {
            LastStatus = "未指定回放目录";
            return false;
        }

        var script = Path.Combine(AppContext.BaseDirectory, "Tools", "replay_live.py");
        if (!File.Exists(script))
        {
            LastStatus = $"缺少脚本：{script}";
            AppLog.Warn(LastStatus);
            return false;
        }

        var py = pythonExe;
        if (string.IsNullOrWhiteSpace(py)) py = SpawnDbUpdater.FindPython();
        if (string.IsNullOrWhiteSpace(py))
        {
            LastStatus = "未找到 Python 3，实时回放解析未启用";
            AppLog.Warn(LastStatus);
            return false;
        }

        try
        {
            var dir = Path.GetDirectoryName(SnapshotPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir!);

            var psi = new ProcessStartInfo
            {
                FileName = py!,
                Arguments = $"\"{script}\" --watch \"{ReplaysDir}\" --out \"{SnapshotPath}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            _proc = Process.Start(psi);
            if (_proc == null)
            {
                LastStatus = "无法启动解析进程";
                return false;
            }
            LastStatus = "已启动，等待对局开始";
            AppLog.Info($"实时回放监视：已启动（目录 {ReplaysDir}）");

            _timer = new Timer(_ => ReadSnapshot(), null,
                               TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(2));
            return true;
        }
        catch (Exception ex)
        {
            LastStatus = "启动失败：" + ex.Message;
            AppLog.Warn("实时回放监视启动失败：" + ex.Message);
            return false;
        }
    }

    public void Stop()
    {
        _timer?.Dispose();
        _timer = null;
        try
        {
            if (_proc is { HasExited: false })
            {
                _proc.Kill(true);
                _proc.WaitForExit(3000);
            }
        }
        catch { /* 进程可能已退出 */ }
        _proc = null;
        LastStatus = "已停止";
    }

    // ---------------------------------------------------------------- 读取快照

    private void ReadSnapshot()
    {
        try
        {
            if (!File.Exists(SnapshotPath)) return;
            var txt = File.ReadAllText(SnapshotPath);
            if (string.IsNullOrWhiteSpace(txt)) return;
            var snap = JsonSerializer.Deserialize<BattleSnapshot>(txt, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
            });
            if (snap == null) return;
            _snapshot = snap;
            LastUpdate = DateTime.Now;
            LastStatus = snap.Status == "ended" ? "对局已结束" : "解析中";
        }
        catch (Exception ex)
        {
            AppLog.Warn("读取实时快照失败：" + ex.Message);
        }
    }

    // ---------------------------------------------------------------- 给 AI 的文本

    /// <summary>
    /// 把战场快照翻译成 AI 可直接使用的中文文本。
    /// 坐标系统与游戏小地图一致：中心 (0,0)，x 向东为正、z 向北为正，单位米。
    /// </summary>
    public string BuildBattleText()
    {
        // 先刷新一次：保证给 AI 的是最新的一帧，而不是定时器上次读到的旧值
        try { ReadSnapshot(); } catch { /* 读不到就用内存里上一帧 */ }
        var s = _snapshot;
        if (s == null || s.Ships == null || s.Ships.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("【实时战场态势（来自游戏回放流，逐 tick 精确坐标，权威值）】");
        sb.Append($"地图：{s.Map}");
        if (s.Duration > 0) sb.Append($"　已进行 {s.Clock:0}/{s.Duration} 秒");
        if (!string.IsNullOrEmpty(s.Scenario)) sb.Append($"　剧本：{s.Scenario}");
        sb.AppendLine();
        if (!string.IsNullOrEmpty(s.MyVehicle))
            sb.AppendLine($"我方所驾：{s.MyVehicle}{(string.IsNullOrEmpty(s.MyName) ? "" : "（" + s.MyName + "）")}");

        // 以自己为原点给方位，AI 更好用
        var me = s.Ships.FirstOrDefault(x => x.Relation == 0);
        double ox = me?.X ?? 0, oz = me?.Z ?? 0;   // 原始坐标单位，比较时保持同单位即可

        var allies = s.Ships.Where(x => x.Relation is 0 or 1).ToList();
        var foes = s.Ships.Where(x => x.Relation == 2).ToList();

        sb.AppendLine();
        sb.AppendLine($"我方 {allies.Count} 艘（含自己）：");
        foreach (var a in allies)
            sb.AppendLine("  " + Describe(a, ox, oz, true));

        sb.AppendLine();
        sb.AppendLine($"敌方 {foes.Count} 艘：");
        // 按离自己的距离由近到远 —— 威胁最大的排前面
        foreach (var f in foes.OrderBy(f => DistMeters(f.X, f.Z, ox, oz)))
            sb.AppendLine("  " + Describe(f, ox, oz, false));

        if (s.Lineup?.Enemy?.Count > 0)
        {
            sb.AppendLine();
            sb.Append("敌方阵容（本局参战舰船，可用于判断对面配置）：");
            sb.Append(string.Join("、", s.Lineup.Enemy
                .Where(e => !string.IsNullOrEmpty(e.Name))
                .Select(e => e.Name)!.Take(14)));
        }
        return sb.ToString().TrimEnd();
    }

    private static string Describe(BattleShip s, double ox, double oz, bool isAlly)
    {
        var sb = new StringBuilder();
        sb.Append(isAlly ? (s.Relation == 0 ? "自己" : "队友") : "敌舰");
        if (!string.IsNullOrEmpty(s.Name)) sb.Append(' ').Append(s.Name);
        // 坐标与距离都换算成米，避免把"坐标单位"当成米给出误导性的结论
        sb.Append($"　坐标({s.X * K_METERS:0}, {s.Z * K_METERS:0}) 米");

        // 航向：yaw 是弧度，转成角度。0 度对应方向随版本可能有偏移，故标注为参考值。
        if (Math.Abs(s.Yaw) > 0.0001)
            sb.Append($"　航向约 {(s.Yaw * 180.0 / Math.PI):0}°");

        // 当前血量：这是回放属性流带来的新能力（以前只有上限）。
        // 没有上限就不算百分比，直接给绝对值并注明"上限未知"，避免给出误导性的比例。
        if (s.Health.HasValue)
        {
            sb.Append($"　血量 {s.Health.Value:0}");
            if (s.DamageTaken is > 0)
                sb.Append($"（累计承伤 {s.DamageTaken.Value:0}）");
        }

        // 可见性：对敌方才有意义。false 时明确写"未点亮"，
        // 提醒 AI 不要在"看不见的敌人"身上给具体位置建议。
        if (s.Visible.HasValue && !isAlly)
            sb.Append(s.Visible.Value ? "　已点亮" : "　未点亮");

        // 实际配置：只挑 AI 决策用得上的几项，完整 37 项塞进去会淹没重点。
        // 这些名字能区分"防空特化/副炮特化/鱼雷特化"，比舰船类型标签更准。
        if (s.Config is { Count: > 0 })
        {
            var picks = new List<string>();
            foreach (var key in new[] { "主炮", "副炮", "防空", "鱼雷" })
            {
                if (s.Config.TryGetValue(key, out var v) && !string.IsNullOrEmpty(v))
                    picks.Add($"{key}={v}");
            }
            if (picks.Count > 0) sb.Append("　配置(").Append(string.Join(" ", picks)).Append(')');
        }

        // 排序只关心单调性，用世界单位直接比即可（不必先换成米）
        var d = DistMeters(s.X, s.Z, ox, oz);
        if (d >= 1)
            sb.Append($"　距我 {d:0} 米").Append('（').Append(Direction(s.X - ox, s.Z - oz)).Append('）');
        return sb.ToString();
    }

    /// <summary>
    /// 两点的直线距离，**换算成米**。
    /// 以前这里直接返回世界单位却标注成"米"，等于默认 1 单位 = 1 米，
    /// 把所有距离低估到十分之一；换算系数统一走 K_METERS。
    /// </summary>
    private static double DistMeters(double x, double z, double ox, double oz)
        => Math.Sqrt((x - ox) * (x - ox) + (z - oz) * (z - oz)) * K_METERS;

    /// <summary>方位判定的"附近"半径（世界单位；30 单位 = 300 米）。</summary>
    private const double NearbyRadiusUnits = 30.0;

    /// <summary>中文方位（东西在前；dz 记为北）。阈值用世界单位，与 K_METERS 解耦。</summary>
    private static string Direction(double dx, double dz)
    {
        const double r = NearbyRadiusUnits;
        if (Math.Abs(dx) < r && Math.Abs(dz) < r) return "附近";
        var ns = dz > r ? "北" : dz < -r ? "南" : "";
        var ew = dx > r ? "东" : dx < -r ? "西" : "";
        return ew + ns;
    }

    // ---------------------------------------------------------------- 数据模型

    public sealed class BattleSnapshot
    {
        public string? Status { get; set; }
        public string? Map { get; set; }
        public string? Scenario { get; set; }
        public double Clock { get; set; }
        public int? Duration { get; set; }
        public string? MyName { get; set; }
        public string? MyVehicle { get; set; }
        public int ShipCount { get; set; }
        public int Identified { get; set; }
        public List<BattleShip>? Ships { get; set; }
        public LineupInfo? Lineup { get; set; }
    }

    public sealed class BattleShip
    {
        public long Eid { get; set; }
        public double X { get; set; }
        public double Z { get; set; }
        public double Yaw { get; set; }
        public int? Relation { get; set; }
        public string? Name { get; set; }
        public long? ShipGlobalId { get; set; }

        // ---- 血量与伤害（2026-10-24 从回放属性流标定出来的）----
        // 以前回放只能给坐标；现在还能给"当前血量"，这对"A谁快死了/该集火谁"是决定性的。
        // 血量上限**不在**属性流里，要配合舰船知识库或模组 maxHealth 才能算百分比。

        /// <summary>当前血量（回放属性流 prop=28，实测 17/17 艘都能取到）。</summary>
        public double? Health { get; set; }

        /// <summary>累计承受伤害（prop=29，单调递增）。</summary>
        public double? DamageTaken { get; set; }

        /// <summary>累计造成伤害（prop=30，通常只有自己/少数实体有）。</summary>
        public double? DamageDealt { get; set; }

        /// <summary>
        /// 是否被我方视野看到（prop=20 的视野列表，只有自己 relation=0 会发）。
        /// 这是"谁被点亮"的权威判定，比从小地图截图猜可靠得多。
        /// null = 本局没拿到视野快照。
        /// </summary>
        public bool? Visible { get; set; }

        // ---- 舰船实际配置（2026-10-24 从 EntityMethod pickle 的 shipComponents 解出）----
        // 这是"敌方到底装了什么"的权威答案：游戏自己记的部件名，
        // 比查静态数据库可靠（数据库不知道玩家装了什么配件/舰长技能）。

        /// <summary>
        /// 提炼过的关键配置（中文键：主炮/副炮/防空/鱼雷/船体/引擎/消耗品/雷达/舰载机）。
        /// 值形如 "A_Artillery" / "AB1_Torpedoes" —— 是游戏内部的部件配置名。
        /// </summary>
        public Dictionary<string, string>? Config { get; set; }

        /// <summary>完整部件表（37 项左右，含 artillery/atba/airDefense/hull/engine/...）。</summary>
        public Dictionary<string, string>? ShipComponents { get; set; }

        /// <summary>舰船参数集 id（配件/改造会改它，可用来区分同型舰的不同装配）。</summary>
        public long? ShipParamsId { get; set; }
    }

    public sealed class LineupInfo
    {
        public List<LineupEntry>? Ally { get; set; }
        public List<LineupEntry>? Enemy { get; set; }
    }

    public sealed class LineupEntry
    {
        public string? Name { get; set; }
        public long? ShipGlobalId { get; set; }
        public int? Relation { get; set; }

        /// <summary>实际部件配置（artillery/atba/airDefense/torpedoes/hull/engine/abilities/radars/flightControl）。</summary>
        public Dictionary<string, string>? Config { get; set; }

        /// <summary>参数集 id。</summary>
        public long? ShipParamsId { get; set; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
