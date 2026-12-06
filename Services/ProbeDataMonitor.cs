using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 读取 <c>WowsBAProbe</c> 模组落盘的实时数据（**对局中**即可用）。
///
/// 【和 ModDataMonitor 的分工】
/// · <see cref="ModDataMonitor"/> 读的是旧模组 WowsBAMod 的 players.json/state.json，
///   那个模组已经被模组包覆盖删除，字段也只有 maxHealth（没有当前血量）。
/// · 本类读的是探针 WowsBAProbe —— 通过实测 ModsAPI 拿到的**真实**数据：
///     getPlayerInfo.shipGameData.health      → 当前血量（不是上限）
///     getPlayerInfo.shipGameData.isShipVisible → 是否被点亮
///     getPlayerInfo.shipGameData.yaw         → 朝向
///     getPlayerInfo.shipId                   → 等于 dataHub 里的 vehicle id
///     dataHub mapPosition.position           → 归一化坐标 0~1
///     onReceiveShellInfo.arg7                → 炮口世界坐标（用于现场标定）
/// 所以本类能给出"谁在哪、还剩多少血、有没有被点亮、装了什么"——这是旧模组做不到的。
///
/// 【坐标为什么要现场标定】
/// mapPosition 是 0~1 归一化值，Y 轴方向相反，且**每张图的原点偏移都不同**
/// （实测 8km 图上 z 偏了约 2 公里）。所以不能写死公式，必须每局用开火事件
/// 里"开火方 mapPosition ↔ 炮口世界坐标"的点对解一次最小二乘；残差通常 15~25 米。
///
/// 【只读】
/// 全程只读文件，不碰游戏进程、不写游戏目录。
/// </summary>
public sealed class ProbeDataMonitor
{
    /// <summary>
    /// 1 世界单位 = 10 米。★ 不再自己写死一份，直接引用 <see cref="LiveReplayMonitor.K_METERS"/>，
    /// 保证"探针标定结果"和"回放实时坐标"用的是同一个系数（以前两处各写 8.15，
    /// 一旦改标定就会漂移）。推导与验证见 Tools/coord_scale.py 顶部注释。
    /// </summary>
    public const double MetersPerUnit = LiveReplayMonitor.K_METERS;

    /// <summary>实时船位快照里的一艘船。</summary>
    public sealed class ProbeShip
    {
        public long PlayerId { get; set; }

        /// <summary>getPlayerInfo().shipId，同时也是 dataHub 里的 vehicle id —— 用它和坐标关联。</summary>
        public long VehicleId { get; set; }

        public string? Name { get; set; }

        /// <summary>shipConfig.name，如 PASB209_Delaware。比中文名更精确。</summary>
        public string? ShipName { get; set; }

        public int? Level { get; set; }

        /// <summary>
        /// 阵营 id（三态）。**null = 未知**，不能当作"同队"（旧代码缺键时用 -1，
        /// 若自己也是 -1 就会被算成友军，出现"我方 32/32、敌方 0/0"）。
        /// 消费方应优先读这个属性；<see cref="TeamId"/> 是给旧调用方的兼容别名。
        /// </summary>
        public int? TeamIdNullable { get; set; }

        /// <summary>兼容旧调用：未知阵营返回 -1（-1 不等于任何真实 teamId，不会被当成同队）。</summary>
        public int TeamId
        {
            get => TeamIdNullable ?? -1;
            set => TeamIdNullable = value;
        }

        public bool IsBot { get; set; }
        public bool IsOwn { get; set; }

        /// <summary>
        /// 是否存活（三态）。**null = 未知**，不能当作"已死"。
        /// 消费方应优先读这个属性；<see cref="IsAlive"/> 是给旧调用方的兼容别名。
        /// </summary>
        public bool? IsAliveNullable { get; set; }

        /// <summary>
        /// 兼容旧调用：未知存活状态返回 true（"未知"按"还活着"处理，
        /// 这样自动分析不会因为缺键整局跳过；要严格判断请读 <see cref="IsAliveNullable"/>）。
        /// </summary>
        public bool IsAlive
        {
            get => IsAliveNullable ?? true;
            set => IsAliveNullable = value;
        }

        /// <summary>当前血量（shipGameData.health）。**这是真值**，不是上限。</summary>
        public double? Health { get; set; }

        public double? MaxHealth { get; set; }

        /// <summary>是否被点亮（shipGameData.isShipVisible；缺键时回退 gd_isVisible）。</summary>
        public bool? Visible { get; set; }

        /// <summary>朝向（弧度）。</summary>
        public double? YawRad { get; set; }

        public double? SpeedKnots { get; set; }
        public double? HeadingDeg { get; set; }

        /// <summary>实际部件配置（c_hull / c_artillery / c_airDefense …）。</summary>
        public Dictionary<string, string>? Config { get; set; }

        /// <summary>归一化地图坐标 0~1。</summary>
        public double? MapX { get; set; }
        public double? MapY { get; set; }

        /// <summary>世界坐标（单位：世界单位，×MetersPerUnit 得米）。未标定时为 null。</summary>
        public double? WorldX { get; set; }
        public double? WorldZ { get; set; }

        /// <summary>距我距离（米）。未标定时为 null。</summary>
        public double? DistanceMeters { get; set; }

        /// <summary>
        /// 血量百分比（三态）：缺 Health/MaxHealth 时返回 **null**，不再伪装成满血 1.0。
        /// 消费方应显式处理 null（例如"血量未知"），不要直接当 100%。
        /// </summary>
        public double? HealthPercentOrNull =>
            Health.HasValue && MaxHealth is > 0
                ? Math.Clamp(Health.Value / MaxHealth.Value, 0, 1)
                : null;

        /// <summary>
        /// 兼容旧调用：缺数据时仍返回 1.0（旧语义）。**新代码请用
        /// <see cref="HealthPercentOrNull"/>**，否则"未知"仍会被当成满血。
        /// </summary>
        public double HealthPercent => HealthPercentOrDefault;

        /// <summary>显式命名的兼容访问器（与 <see cref="HealthPercent"/> 等价）。</summary>
        public double HealthPercentOrDefault => HealthPercentOrNull ?? 1.0;
    }

    /// <summary>本局坐标标定结果：world = a*map + b（x 轴）、c*map + d（z 轴）。</summary>
    public sealed class CalibrationResult
    {
        public double A { get; set; }
        public double B { get; set; }
        public double C { get; set; }
        public double D { get; set; }
        public double ResidualX { get; set; }
        public double ResidualZ { get; set; }
        public int Samples { get; set; }

        public double ResidualXMeters => ResidualX * MetersPerUnit;
        public double ResidualZMeters => ResidualZ * MetersPerUnit;
        public double SpanUnits => (Math.Abs(A) + Math.Abs(C)) / 2.0;
        public double SpanKm => SpanUnits * MetersPerUnit / 1000.0;
    }

    /// <summary>一条开火/伤害事件（供事件引擎判断"被集火"）。</summary>
    public sealed class ProbeEvent
    {
        public double Time { get; set; }
        public long Shooter { get; set; }
        public long Victim { get; set; }
        public double Damage { get; set; }
        public bool HasWorld { get; set; }
        public double WorldX { get; set; }
        public double WorldZ { get; set; }

        /// <summary>
        /// 命中标志位（128=主炮被毁 256=鱼雷管被毁 512=副炮被毁）。
        /// 0 表示这条事件没有 flags 信息（伤害事件本来就没有）。
        /// </summary>
        public int FlagsRaw { get; set; }
    }

    // 命中标志位（与模组侧定义一致）
    /// <summary>主炮被毁。</summary>
    public const int FlagMainGunDestroyed = 128;
    /// <summary>鱼雷发射管被毁。</summary>
    public const int FlagTorpedoTubesDestroyed = 256;
    /// <summary>副炮被毁。</summary>
    public const int FlagSecondaryDestroyed = 512;


    private readonly object _lock = new();
    private readonly List<ProbeShip> _ships = new();
    private readonly List<ProbeEvent> _events = new();

    private string? _probeDir;
    private string _lastTag = "";
    private DateTime _lastFileWrite = DateTime.MinValue;
    private DateTime _lastScan = DateTime.MinValue;

    /// <summary>探针输出目录（找到后缓存）。</summary>
    public string? ProbeDir { get { lock (_lock) return _probeDir; } }

    public string? BattleTag { get { lock (_lock) return _lastTag; } }

    /// <summary>最近一次成功读到数据的时间。</summary>
    public DateTime LastUpdate { get { lock (_lock) return _lastFileWrite; } }

    /// <summary>是否处于"有实时数据"的状态（文件在最近 20 秒内更新过）。</summary>
    public bool HasLiveData
    {
        get
        {
            lock (_lock)
                return _ships.Count > 0 && (DateTime.Now - _lastFileWrite).TotalSeconds < 20;
        }
    }

    /// <summary>本局坐标是否已标定（样本 ≥3 且残差可接受）。</summary>
    public bool Calibrated => Calibration is not null;

    public CalibrationResult? Calibration { get; private set; }

    /// <summary>当前所有船（含自己、队友、敌方、AI）。</summary>
    public IReadOnlyList<ProbeShip> Ships
    {
        get { lock (_lock) return _ships.ToArray(); }
    }

    public ProbeShip? Me
    {
        get { lock (_lock) return _ships.FirstOrDefault(s => s.IsOwn); }
    }

    /// <summary>敌方存活舰，按"威胁度"排序：已点亮 → 距离近 → 血量低。</summary>
    public IReadOnlyList<ProbeShip> EnemyShips
    {
        get
        {
            lock (_lock)
            {
                var me = _ships.FirstOrDefault(s => s.IsOwn);
                int? myTeam = me?.TeamIdNullable;
                return _ships
                    .Where(s => IsEnemyOf(s, myTeam))
                    .OrderByDescending(s => s.Visible == true)
                    .ThenBy(s => s.DistanceMeters ?? double.MaxValue)
                    // 未知血量排最后，不要当成满血参与"残血优先"
                    .ThenBy(s => s.HealthPercentOrNull ?? double.MaxValue)
                    .ToArray();
            }
        }
    }

    /// <summary>
    /// 判定"是不是敌方"。缺 teamId 时语义是**未知**：
    ///   · 我方阵营已知 → 未知阵营的船按"非我方"处理（不当作同队），保留在列表里；
    ///   · 我方阵营也未知 → 只把有明确阵营的船列为潜在敌方（无法判断关系的不冒充敌人）。
    /// </summary>
    private static bool IsEnemyOf(ProbeShip s, int? myTeam)
    {
        if (s.IsOwn) return false;
        if (!myTeam.HasValue) return s.TeamIdNullable.HasValue;
        return !s.TeamIdNullable.HasValue || s.TeamIdNullable.Value != myTeam.Value;
    }

    public IReadOnlyList<ProbeEvent> RecentEvents
    {
        get { lock (_lock) return _events.ToArray(); }
    }

    // ================================================================ 我方部件损毁

    /// <summary>
    /// 我方主炮被毁次数（本局累计）。
    ///
    /// 为什么要在这里单独算：旧模组 WowsBAMod 早被模组包覆盖删除，
    /// 而它那条链路（events.jsonl）才是原来唯一产出此计数的地方 ——
    /// 只剩探针时，BattleEventEngine 读到的计数永远是 0，"主炮被毁"告警整局不响。
    /// 这里直接解析探针 shell 事件的 flagsRaw 补上。
    /// </summary>
    public int MyMainGunDestroyedCount
    {
        get
        {
            lock (_lock) return CountMyFlags(FlagMainGunDestroyed);
        }
    }

    /// <summary>我方鱼雷发射管被毁次数（本局累计）。</summary>
    public int MyTorpedoTubesDestroyedCount
    {
        get
        {
            lock (_lock) return CountMyFlags(FlagTorpedoTubesDestroyed);
        }
    }

    /// <summary>
    /// 统计"victim 是我方、且 flags 命中指定位"的事件条数。
    ///
    /// 注意：flags 描述的是**受击方**（victim）的部件损毁，所以必须过滤 victim，
    /// 不能看 shooter —— 之前把 shooter/target 的顺序记反过，这里以模组导出的
    /// `victim` 字段为准（ProbeEvent.Victim 来自 shell 的 "target"，语义是"被打的那艘"）。
    /// </summary>
    private int CountMyFlags(int flag)
    {
        if (flag == 0) return 0;

        // 我方车辆 id 集合：自己 + 同队（TeamId 未知时只算自己，避免误判）
        var myIds = new HashSet<long>();
        var me = _ships.FirstOrDefault(s => s.IsOwn);
        if (me != null && me.VehicleId != 0) myIds.Add(me.VehicleId);

        int myTeam = me?.TeamId ?? -999;
        if (myTeam != -999)
        {
            foreach (var s in _ships)
                if (s.TeamId == myTeam && s.VehicleId != 0) myIds.Add(s.VehicleId);
        }

        int n = 0;
        foreach (var e in _events)
        {
            if ((e.FlagsRaw & flag) == 0) continue;
            if (myIds.Count > 0 && !myIds.Contains(e.Victim)) continue;
            n++;
        }
        return n;
    }


    // ================================================================ 目录定位

    /// <summary>在游戏安装目录下找探针输出目录（bin\&lt;ver&gt;\res_mods\PnFMods\WowsBAProbe）。</summary>
    public static string? LocateProbeDir(string? gamePathHint)
    {
        var roots = new List<string>();
        if (!string.IsNullOrWhiteSpace(gamePathHint))
            roots.Add(gamePathHint!);
        roots.Add(@"J:\Games\World_of_Warships_CN360");
        roots.Add(@"C:\Games\World_of_Warships");
        roots.Add(@"D:\Games\World_of_Warships");

        string? bestDir = null;
        DateTime bestWrite = DateTime.MinValue;

        void Consider(string dir)
        {
            if (!Directory.Exists(dir)) return;
            // 游戏可能有多个 bin 版本；选最近写过探针文件的目录，避免永久读旧版本
            var stamp = Directory.EnumerateFiles(dir, "*.json", SearchOption.TopDirectoryOnly)
                .Select(f => { try { return File.GetLastWriteTime(f); } catch { return DateTime.MinValue; } })
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();
            if (stamp > bestWrite)
            {
                bestWrite = stamp;
                bestDir = dir;
            }
        }

        foreach (var root in roots)
        {
            try
            {
                if (!Directory.Exists(root)) continue;
                Consider(Path.Combine(root, "res_mods", "PnFMods", "WowsBAProbe"));
                Consider(Path.Combine(root, "bin", "res_mods", "PnFMods", "WowsBAProbe"));

                var bin = Path.Combine(root, "bin");
                if (!Directory.Exists(bin)) continue;
                foreach (var ver in Directory.GetDirectories(bin))
                    Consider(Path.Combine(ver, "res_mods", "PnFMods", "WowsBAProbe"));
            }
            catch (Exception ex)
            {
                AppLog.Warn($"定位探针目录失败 {root}: {ex.Message}");
            }
        }
        return bestDir;
    }

    /// <summary>强制重新扫描（设置里改了游戏路径后调用）。</summary>
    public void ResetDirectory() { lock (_lock) _probeDir = null; }

    // ================================================================ 刷新

    /// <summary>
    /// 刷新一次数据。由 ShellWindow 的定时器调用（建议 1.5 秒一次）。
    /// 内部有 800ms 的节流，重复调用无害。
    /// </summary>
    public void Refresh(string? gamePathHint)
    {
        lock (_lock)
        {
            if ((DateTime.Now - _lastScan).TotalMilliseconds < 800) return;
            _lastScan = DateTime.Now;

            _probeDir ??= LocateProbeDir(gamePathHint);
            if (_probeDir == null) return;

            try
            {
                // 优先读"实时"文件（模组每 5 秒覆盖写一次，含全员 + 坐标）。
                // 早先只读 p*_players.json（模组仅在 t+8s / t+45s 各写一次），
                // 导致约 65 秒后数据被判为过期，所有实时功能静默失效。
                var liveFile = NewestByPattern(_probeDir, "live_*.json");
                var liveTag = liveFile != null ? TagOfLive(liveFile) : null;
                if (liveFile != null && TryRefreshFromLive(liveFile)) return;

                // ---- 回退路径（live 读失败/尚无 live 时才走）----
                // 必须同时满足：
                //   ① tag 与"刚读到的 live tag"一致（没有 live 时与上一帧 _lastTag 一致）；
                //   ② players 文件在最近 20 秒内写过。
                // 任一不满足就**保持上一帧**：不清空 _ships、不改 _lastTag。
                // 旧代码直接取全局最新 p*_players.json，开局前 8 秒会命中上一局的
                // p<oldtag>_t45_players.json，把已结束对局的 32 条船装进来。
                var playersFile = NewestByPattern(_probeDir, "p*_players.json");
                if (playersFile == null) return;

                var tag = TagOf(playersFile);
                if (tag == null) return;

                var expectedTag = liveTag ?? (_lastTag.Length > 0 ? _lastTag : null);
                if (expectedTag != null && tag != expectedTag) return;

                var writeTime = File.GetLastWriteTime(playersFile);
                if (writeTime == DateTime.MinValue) return;
                if ((DateTime.Now - writeTime).TotalSeconds >= 20) return;

                if (tag != _lastTag)
                {
                    // 新对局：清空旧状态，避免上一局的船混进来
                    _lastTag = tag;
                    _ships.Clear();
                    _events.Clear();
                    Calibration = null;
                }

                var posFile = NewestByPattern(_probeDir, $"p{tag}_t*_pos.json");
                var shellFile = Path.Combine(_probeDir, $"shell_{tag}.json");
                var dmgFile = Path.Combine(_probeDir, $"dmg_{tag}.json");

                var posMap = ReadPositions(posFile);
                var ships = ReadPlayers(playersFile, posMap);

                // 标定（用开火事件）
                var cal = ReadCalibration(shellFile);
                if (cal != null) Calibration = cal;   // 只在新结果有效时替换，避免文本抖动

                // 应用标定 → 世界坐标 + 距离
                ApplyCalibration(ships);

                _events.Clear();
                _events.AddRange(ReadEvents(shellFile, dmgFile, posMap));

                _ships.Clear();
                _ships.AddRange(ships);
                _lastFileWrite = writeTime > DateTime.MinValue ? writeTime : DateTime.Now;
            }
            catch (Exception ex)
            {
                AppLog.Warn("ProbeDataMonitor.Refresh 失败: " + ex.Message);
            }
        }
    }

    private static string? NewestByPattern(string dir, string pattern)
    {
        try
        {
            var files = Directory.GetFiles(dir, pattern);
            return files.Length == 0 ? null : files.OrderByDescending(File.GetLastWriteTime).First();
        }
        catch { return null; }
    }

    /// <summary>从文件名取 live 对局 tag（live_205821.json → 205821）。</summary>
    private static string? TagOfLive(string path)
    {
        var bn = Path.GetFileName(path);
        if (!bn.StartsWith("live_", StringComparison.OrdinalIgnoreCase)) return null;
        var rest = bn[5..];
        var dot = rest.LastIndexOf('.');
        if (dot >= 0) rest = rest[..dot];
        return rest.Length > 0 ? rest : null;
    }

    /// <summary>
    /// 从 live_&lt;tag&gt;.json 刷新（推荐路径）。
    /// 这个文件由模组每 5 秒覆盖写，结构是 {tag, players:[...], pos:[...]}，
    /// 一次读取就能同时拿到"全员状态 + 坐标"，不必再读两个大文件。
    /// </summary>
    private bool TryRefreshFromLive(string livePath)
    {
        try
        {
            var node = JsonNode.Parse(ReadTextWithRetry(livePath)) as JsonObject;
            if (node == null) return false;

            // tag 以文件名为准（最新 live 文件），内容里的 tag 仅作校验；
            // 两者不一致说明撞上了半写/旧文件，直接失败让上层走受校验的回退。
            var fileTag = TagOfLive(livePath);
            var contentTag = Str(node["tag"]);
            if (!string.IsNullOrEmpty(fileTag) && !string.IsNullOrEmpty(contentTag)
                && fileTag != contentTag)
            {
                AppLog.Warn($"实时文件 tag 不一致（文件名 {fileTag} / 内容 {contentTag}），跳过本帧");
                return false;
            }
            var tag = fileTag ?? contentTag;
            if (string.IsNullOrEmpty(tag)) return false;
            if (tag != _lastTag)
            {
                _lastTag = tag;
                _ships.Clear();
                _events.Clear();
                Calibration = null;
            }

            // 坐标：live 里 pos 是数组，每项 {src,id,ownerId,mapPosition:{x,y}}
            var posMap = new Dictionary<long, (double X, double Y)>();
            if (node["pos"] is JsonArray posArr)
            {
                foreach (var p in posArr)
                {
                    if (p is not JsonObject po) continue;
                    if (po["mapPosition"] is not JsonObject mp) continue;
                    var mx = Num(mp["x"]); var my = Num(mp["y"]);
                    if (mx == null || my == null) continue;
                    // minimapMarker 的 id 是标记实体 id，真正的舰 id 在 ownerId → **ownerId 优先**
                    var vid = Long(po["ownerId"]) ?? Long(po["id"]);
                    if (vid is null or 0) continue;
                    posMap[vid.Value] = (mx.Value, my.Value);
                }
            }

            // v 现在是可选的：模组在本局地图跨度还没标定出来时只写 hdg、不写 v
            //（旧逻辑把"v 缺失"整条丢掉，连航向也没了）。
            var motionMap = new Dictionary<long, (double? V, double Hdg)>();
            if (node["motion"] is JsonArray motionArr)
            {
                foreach (var m in motionArr)
                {
                    if (m is not JsonObject mo) continue;
                    var id = Long(mo["id"]); var v = Num(mo["v"]); var hdg = Num(mo["hdg"]);
                    if (id is null or 0 || hdg == null) continue;
                    motionMap[id.Value] = (v, hdg.Value);
                }
            }

            var ships = new List<ProbeShip>();
            if (node["players"] is JsonArray rows)
            {
                foreach (var r in rows)
                {
                    if (r is not JsonObject ro) continue;
                    var ship = ParseShip(ro, posMap);
                    if (motionMap.TryGetValue(ship.VehicleId, out var mv))
                    {
                        ship.SpeedKnots = mv.V;      // 可为 null：速度未知，但航向仍有效
                        ship.HeadingDeg = mv.Hdg;
                    }
                    ships.Add(ship);
                }
            }
            if (ships.Count == 0) return false;

            var shellFile = Path.Combine(_probeDir!, $"shell_{tag}.json");
            var dmgFile = Path.Combine(_probeDir!, $"dmg_{tag}.json");
            var cal = ReadCalibration(shellFile);
            if (cal != null) Calibration = cal;      // 粘滞：失败不清空

            ReadCamera(node);                        // 相机免标定量（speed_indicator 同款）
            ApplyCalibration(ships);
            ApplyMapSpanDistances(ships);            // 免标定距离链：地图名 → 归一化坐标差 × 边长

            try
            {
                _events.Clear();
                _events.AddRange(ReadEvents(shellFile, dmgFile, posMap));
            }
            catch { }

            _ships.Clear();
            _ships.AddRange(ships);
            _lastFileWrite = File.GetLastWriteTime(livePath);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("读实时文件失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>把一行 player JSON 解析成 ProbeShip（live 与 p*_players 两种文件共用）。</summary>
    private static ProbeShip ParseShip(JsonObject ro, Dictionary<long, (double X, double Y)> posMap)
    {
        var s = new ProbeShip
        {
            PlayerId = Long(ro["pid"]) ?? 0,
            VehicleId = Long(ro["shipId"]) ?? 0,
            Name = Str(ro["name"]),
            ShipName = Str(ro["shipName"]),
            Level = (int?)Long(ro["level"]),
            // 缺键 → null（未知），不再默认 -1/false 冒充"同队/已死"
            TeamIdNullable = (int?)Long(ro["teamId"]),
            IsBot = Bool(ro["isBot"]) ?? false,
            IsOwn = Bool(ro["isOwn"]) ?? false,
            IsAliveNullable = Bool(ro["isAlive"]),
            Health = Num(ro["gd_health"]),
            MaxHealth = Num(ro["maxHealth"]),
            // gd_isVisible 是兜底键（部分版本/部分船没有 isShipVisible）
            Visible = Bool(ro["gd_isShipVisible"]) ?? Bool(ro["gd_isVisible"]),
            YawRad = Num(ro["gd_yaw"]),
        };

        var cfg = new Dictionary<string, string>();
        foreach (var kv in ro)
        {
            if (!kv.Key.StartsWith("c_")) continue;
            var v = Str(kv.Value);
            if (!string.IsNullOrEmpty(v)) cfg[kv.Key[2..]] = v!;
        }
        if (cfg.Count > 0) s.Config = cfg;

        if (posMap.TryGetValue(s.VehicleId, out var mp))
        {
            s.MapX = mp.X;
            s.MapY = mp.Y;
        }

        // 血量校正：**活着或状态未知却不是正数**只能是"还没同步"，不是真的空血。
        // 实测：开局第一秒拿到 gd_health=0、maxHealth=77200，
        // AI 于是说"你血量 0/77200"——荒唐但确实发生过。
        // 明确 isAlive=false 的 0 血是真实阵亡，保留。
        if (s.IsAliveNullable != false && s.Health is double hp && hp <= 0)
            s.Health = null;

        return s;
    }

    /// <summary>p205400_t45_players.json → 205400</summary>
    private static string? TagOf(string path)
    {
        var bn = Path.GetFileName(path);
        if (!bn.StartsWith('p')) return null;
        var rest = bn[1..];
        var idx = rest.IndexOf('_');
        return idx > 0 ? rest[..idx] : null;
    }

    // ================================================================ 解析

    /// <summary>读坐标快照：vehicleId → (mapX, mapY)。</summary>
    private static Dictionary<long, (double X, double Y)> ReadPositions(string? posFile)
    {
        var map = new Dictionary<long, (double, double)>();
        if (posFile == null || !File.Exists(posFile)) return map;
        try
        {
            var node = JsonNode.Parse(ReadTextWithRetry(posFile)) as JsonObject;
            if (node == null) return map;
            foreach (var collName in new[] { "vehicle", "vehicleInfo", "minimapMarker" })
            {
                if (node[collName] is not JsonObject coll) continue;
                if (coll["rows"] is not JsonArray rows) continue;
                foreach (var r in rows)
                {
                    if (r is not JsonObject ro) continue;
                    if (ro["mapPosition"] is not JsonObject mp) continue;
                    var x = Num(mp["x"]);
                    var y = Num(mp["y"]);
                    if (x == null || y == null) continue;
                    // minimapMarker 的 id 是标记 id，真正的舰 id 在 ownerId
                    var vid = Long(ro["ownerId"]) ?? Long(ro["id"]);
                    if (vid is null or 0) continue;
                    map[vid.Value] = (x.Value, y.Value);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("读坐标快照失败: " + ex.Message);
        }
        return map;
    }

    /// <summary>读全体玩家紧凑导出（p&lt;tag&gt;_tNN_players.json）。</summary>
    private static List<ProbeShip> ReadPlayers(string playersFile, Dictionary<long, (double X, double Y)> posMap)
    {
        var list = new List<ProbeShip>();
        try
        {
            var node = JsonNode.Parse(ReadTextWithRetry(playersFile)) as JsonObject;
            if (node?["rows"] is not JsonArray rows) return list;
            foreach (var r in rows)
                if (r is JsonObject ro) list.Add(ParseShip(ro, posMap));
        }
        catch (Exception ex)
        {
            AppLog.Warn("读玩家数据失败: " + ex.Message);
        }
        return list;
    }

    /// <summary>从开火事件里解出本局标定（最小二乘 world = a*map + b）。</summary>
    private static CalibrationResult? ReadCalibration(string shellFile)
    {
        if (!File.Exists(shellFile)) return null;
        try
        {
            var node = JsonNode.Parse(ReadTextWithRetry(shellFile)) as JsonObject;
            if (node?["rows"] is not JsonArray rows) return null;

            var xs = new List<double>(); var wx = new List<double>();
            var ys = new List<double>(); var wz = new List<double>();
            var seen = new HashSet<string>();

            foreach (var r in rows)
            {
                if (r is not JsonObject ro) continue;
                if (ro["world"] is not JsonArray world || world.Count < 3) continue;
                var shooter = Long(ro["shooter"]);
                if (shooter is null or 0) continue;
                if (ro["vehicles"] is not JsonArray vehs) continue;

                foreach (var v in vehs)
                {
                    if (v is not JsonObject vo) continue;
                    // minimMarker 里的 id 是标记实体，ownerId 才是舰船 id；顺序写反会丢标定样本
                    var vid = Long(vo["ownerId"]) ?? Long(vo["id"]);
                    if (vid != shooter) continue;
                    if (vo["mapPosition"] is not JsonObject mp) continue;
                    var mx = Num(mp["x"]); var my = Num(mp["y"]);
                    if (mx == null || my == null) continue;
                    var wxi = Num(world[0]); var wzi = Num(world[2]);
                    if (wxi == null || wzi == null) continue;

                    var key = $"{mx:F6}|{my:F6}|{wxi:F1}|{wzi:F1}";
                    if (!seen.Add(key)) continue;
                    xs.Add(mx.Value); wx.Add(wxi.Value);
                    ys.Add(my.Value); wz.Add(wzi.Value);
                }
            }

            if (xs.Count < 6) return null;
            var fx = Fit(xs, wx); var fz = Fit(ys, wz);
            if (fx == null || fz == null) return null;

            var cal = new CalibrationResult
            {
                A = fx.Value.A, B = fx.Value.B, ResidualX = fx.Value.Rmse,
                C = fz.Value.A, D = fz.Value.B, ResidualZ = fz.Value.Rmse,
                Samples = xs.Count,
            };

            // ---- 合理性门槛（关键）----
            // 只靠最小二乘会出"病态拟合"：样本点若都挤在地图一侧，斜率几乎不可辨识，
            // 算出的距离能差 2~3 倍（实测见过"实际 4.9 公里被显示成 1.9 公里"，
            // 恰好是 ~2.6 倍缩放误差）。不合格就宁可不标定 —— 没距离远比错距离安全。
            if (cal.ResidualXMeters > 200 || cal.ResidualZMeters > 200) return null;
            var spanX = Math.Abs(cal.A);
            var spanZ = Math.Abs(cal.C);
            if (spanX < 1 || spanZ < 1) return null;

            // 同一张方形地图，两个轴的边长必须接近
            var ratio = spanX / spanZ;
            if (ratio < 0.85 || ratio > 1.18) return null;

            // 边长 3~60 公里的合理区间
            var km = cal.SpanKm;
            if (km < 3.0 || km > 60.0) return null;

            return cal;
        }
        catch (Exception ex)
        {
            AppLog.Warn("读标定数据失败: " + ex.Message);
            return null;
        }
    }

    private static (double A, double B, double Rmse)? Fit(List<double> xs, List<double> ys)
    {
        int n = xs.Count;
        if (n < 2) return null;
        double sx = 0, sy = 0, sxx = 0, sxy = 0;
        for (int i = 0; i < n; i++)
        {
            sx += xs[i]; sy += ys[i];
            sxx += xs[i] * xs[i]; sxy += xs[i] * ys[i];
        }
        double den = n * sxx - sx * sx;
        if (Math.Abs(den) < 1e-12) return null;      // 所有点挤在同一位置，解不出来
        double a = (n * sxy - sx * sy) / den;
        double b = (sy - a * sx) / n;
        double ss = 0;
        for (int i = 0; i < n; i++)
        {
            double d = a * xs[i] + b - ys[i];
            ss += d * d;
        }
        return (a, b, Math.Sqrt(ss / n));
    }

    private void ApplyCalibration(List<ProbeShip> ships)
    {
        if (Calibration is not { } cal) return;
        var me = ships.FirstOrDefault(s => s.IsOwn);
        double? myX = null, myZ = null;
        if (me?.MapX is double mmx && me.MapY is double mmy)
        {
            myX = cal.A * mmx + cal.B;
            myZ = cal.C * mmy + cal.D;
            me.WorldX = myX; me.WorldZ = myZ;
        }
        foreach (var s in ships)
        {
            if (s.MapX is not double mx || s.MapY is not double my) continue;
            var wx = cal.A * mx + cal.B;
            var wz = cal.C * my + cal.D;
            s.WorldX = wx; s.WorldZ = wz;
            if (myX is double ax && myZ is double az)
            {
                var dx = wx - ax; var dz = wz - az;
                s.DistanceMeters = Math.Sqrt(dx * dx + dz * dz) * MetersPerUnit;
            }
        }
    }

    // ================================================================ 距离（免标定）
    //
    // 【2026-11-15 新增】复刻社区 speed_indicator.unbound 的思路：
    //   两船距离 = 归一化坐标差 × 地图尺寸。
    // 地图尺寸的来源优先级：
    //   ① 地图名 → map_sizes.json 的 space_size（20 图验证过的公式：border_km = space_size/100 − 3）
    //   ② 相机免标定量 mapSizeRaw = visibilityRange / visibilityRangePerc（speed_indicator 同款），
    //      但它的单位还要实机验证（camera_probe.json 落盘后对照已知地图尺寸校一次系数），
    //      所以现在只做记录 + 与①的比值日志，不直接当米用。
    //   ③ 旧路径：回归标定（要等 40 秒采样，作为兜底保留）。
    // 修复的问题：旧代码只在标定成功后才有 DistanceMeters → 开局 40 秒内所有距离都是「未知」，
    // 且标定失败时整局都没有距离。

    /// <summary>本局地图的可用边长（米）。null = 地图名拿不到或表里查不到。</summary>
    private double? _mapSpanMeters;
    private string? _mapSpanSource;

    /// <summary>相机免标定量（live json 的 camera 节点）。null = 模组没拿到。</summary>
    public double? CameraMapSizeRaw { get; private set; }

    /// <summary>距离当前由哪条路径给出（排障用）：map / calib / none。</summary>
    public string DistanceMode { get; private set; } = "none";

    private void ApplyMapSpanDistances(List<ProbeShip> ships)
    {
        // ① 地图名路径：一次解析，之后复用（同局地图不变）
        if (_mapSpanMeters is null)
        {
            try
            {
                var mapName = Services.CourseAdvisor.MapNameProvider?.Invoke();
                if (!string.IsNullOrWhiteSpace(mapName))
                {
                    var units = MinimapTransform.GetSpaceSize(mapName);
                    // border_km = space_size(units)×10m/1000 − 3km（20 图验证公式）
                    var borderKm = units / 100.0 - 3.0;
                    if (borderKm is > 3.0 and < 60.0)
                    {
                        _mapSpanMeters = borderKm * 1000.0;
                        _mapSpanSource = mapName;
                    }
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("地图边长解析失败: " + ex.Message);
            }
        }

        // ② 相机量：只记录 + 校验比值（单位未实证前不用于距离）
        if (CameraMapSizeRaw is double cam && _mapSpanMeters is double span && span > 0)
        {
            if (_cameraRatioLogged == 0.0 && cam > 0)
            {
                _cameraRatioLogged = cam / span;
                AppLog.Info($"相机免标定量 mapSizeRaw={cam:0} vs 地图边长={span:0}m → 比值 {_cameraRatioLogged:0.000}（来源 {_mapSpanSource}）；" +
                            "该比值稳定后即可脱离地图名独立算距离");
            }
        }

        var me = ships.FirstOrDefault(s => s.IsOwn);
        if (me?.MapX is not double meX || me.MapY is not double meY) return;
        if (_mapSpanMeters is not double spanM) return;

        foreach (var s in ships)
        {
            if (s.DistanceMeters is not null) continue;      // 标定路径已给出 → 优先保留
            if (s.MapX is not double mx || s.MapY is not double my) continue;
            var dx = mx - meX; var dy = my - meY;
            var d = Math.Sqrt(dx * dx + dy * dy) * spanM;
            if (d is > 1.0 and < 100000.0)
                s.DistanceMeters = d;
        }
        DistanceMode = Calibration is not null ? "calib" : "map";
    }

    private double _cameraRatioLogged;

    /// <summary>从 live json 的 camera 节点读免标定量（speed_indicator 同款）。</summary>
    private void ReadCamera(JsonObject node)
    {
        try
        {
            if (node["camera"] is not JsonObject cam) return;
            var raw = Num(cam["mapSizeRaw"]);
            if (raw is > 100.0 and < 1000000.0)
                CameraMapSizeRaw = raw;
        }
        catch { }
    }

    private static List<ProbeEvent> ReadEvents(string shellFile, string dmgFile,
                                               Dictionary<long, (double X, double Y)> posMap)
    {
        var outList = new List<ProbeEvent>();
        try
        {
            if (File.Exists(shellFile))
            {
                var node = JsonNode.Parse(ReadTextWithRetry(shellFile)) as JsonObject;
                if (node?["rows"] is JsonArray rows)
                {
                    foreach (var r in rows)
                    {
                        if (r is not JsonObject ro) continue;
                        var ev = new ProbeEvent
                        {
                            Time = Num(ro["t"]) ?? 0,
                            Shooter = Long(ro["shooter"]) ?? 0,
                            Victim = Long(ro["target"]) ?? 0,
                            // 模组新增：flagsRaw 是位掩码（128/256/512）
                            FlagsRaw = (int)(Num(ro["flagsRaw"]) ?? 0),
                        };
                        if (ro["world"] is JsonArray w && w.Count >= 3)
                        {
                            var wx = Num(w[0]); var wz = Num(w[2]);
                            if (wx != null && wz != null)
                            {
                                ev.HasWorld = true; ev.WorldX = wx.Value; ev.WorldZ = wz.Value;
                            }
                        }
                        outList.Add(ev);
                    }
                }
            }
            if (File.Exists(dmgFile))
            {
                var node = JsonNode.Parse(ReadTextWithRetry(dmgFile)) as JsonObject;
                if (node?["rows"] is JsonArray rows)
                {
                    foreach (var r in rows)
                    {
                        if (r is not JsonObject ro) continue;
                        var victim = Long(ro["victim"]) ?? 0;
                        if (ro["damages"] is not JsonArray dmgs) continue;
                        foreach (var d in dmgs)
                        {
                            if (d is not JsonObject dobj) continue;
                            outList.Add(new ProbeEvent
                            {
                                Time = Num(ro["t"]) ?? 0,
                                Shooter = Long(dobj["vehicleID"]) ?? 0,
                                Victim = victim,
                                Damage = Num(dobj["damage"]) ?? 0,
                            });
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("读事件失败: " + ex.Message);
        }
        return outList;
    }

    // ================================================================ 给 AI 的文本

    /// <summary>
    /// 组装成一段可直接喂给 AI 的实时数据文本。
    /// 没有数据时返回空字符串（调用方据此降级到旧数据源）。
    /// </summary>
    public string GetLiveText(int maxEnemies = 8)
    {
        if (!HasLiveData) return "";
        var sb = new StringBuilder();
        var ships = Ships;
        var me = Me;
        var enemies = EnemyShips;

        sb.AppendLine("【实时数据（ModsAPI 实测字段：当前血量 / 点亮 / 朝向 / 位置 / 配置）】");

        if (me != null)
        {
            var myPct = me.HealthPercentOrNull;
            var hp = me.Health.HasValue && me.MaxHealth is > 0
                ? $"{me.Health:0}/{me.MaxHealth:0}（{(myPct.HasValue ? myPct.Value.ToString("P0") : "百分比未知")}）"
                : (me.Health?.ToString("0") ?? "未知");
            sb.AppendLine($"- 我：{me.Name} · {PrettifyShip(me.ShipName)}" +
                          $"{(me.Level is > 0 ? " · " + me.Level + " 级" : "")} · 血量 {hp}" +
                          (me.YawRad.HasValue ? $" · 朝向 {me.YawRad.Value * 180.0 / Math.PI:0}°" : ""));
        }

        // 坐标标定状态 —— 没标定时必须说清楚，否则 AI 会把距离当真
        if (Calibration is { } cal)
            sb.AppendLine($"- 坐标：已标定（{cal.Samples} 组样本，误差 x {cal.ResidualXMeters:0} 米 / z {cal.ResidualZMeters:0} 米，" +
                          $"地图边长约 {cal.SpanKm:0.0} 公里）");
        else
            sb.AppendLine("- 坐标：**尚未标定**（本局开火样本不足）。" +
                          "下面的距离信息不可用，位置只能参考「已点亮/未点亮」与相对方位。");

        // 队伍统计：缺 teamId / isAlive 的实体既不算我方也不算敌方，单独报"未知"。
        // 旧代码 `int myTeam = me?.TeamId ?? 0` 会把"我方未知"退化成 0，
        // 再配合 TeamId 默认 -1，就出现"我方 32/32、敌方 0/0"的假象。
        int? myTeam = me?.TeamIdNullable;
        int allyAlive = myTeam.HasValue
            ? ships.Count(s => s.TeamIdNullable == myTeam && s.IsAliveNullable == true)
            : 0;
        int allyTotal = myTeam.HasValue
            ? ships.Count(s => s.TeamIdNullable == myTeam)
            : 0;
        int enemyAlive = myTeam.HasValue
            ? ships.Count(s => s.TeamIdNullable.HasValue && s.TeamIdNullable != myTeam
                               && s.IsAliveNullable == true)
            : 0;
        int enemyTotal = myTeam.HasValue
            ? ships.Count(s => s.TeamIdNullable.HasValue && s.TeamIdNullable != myTeam)
            : 0;
        int teamUnknown = ships.Count(s => !s.TeamIdNullable.HasValue);
        int aliveUnknown = ships.Count(s => !s.IsAliveNullable.HasValue);
        sb.AppendLine($"- 存活：我方 {allyAlive}/{allyTotal}，敌方 {enemyAlive}/{enemyTotal}" +
                      $"（全部实体 {ships.Count} 个，其中 AI {ships.Count(s => s.IsBot)} 个" +
                      $"；阵营未知 {teamUnknown} 个，存活状态未知 {aliveUnknown} 个）");

        if (enemies.Count > 0)
        {
            sb.AppendLine("- 敌舰（已点亮优先、近者优先、残血优先）：");
            foreach (var e in enemies.Take(maxEnemies))
            {
                var parts = new List<string>();
                parts.Add(e.Visible == true ? "已点亮" : (e.Visible == false ? "未点亮" : "可见性未知"));
                parts.Add(PrettifyShip(e.ShipName) ?? "船型未知");
                if (e.Level is > 0) parts.Add(e.Level + " 级");
                if (e.Health.HasValue && e.MaxHealth is > 0)
                {
                    var pct = e.HealthPercentOrNull;
                    parts.Add($"血量 {e.Health:0}/{e.MaxHealth:0}（{(pct.HasValue ? pct.Value.ToString("P0") : "百分比未知")}）");
                }
                if (e.DistanceMeters is > 0)
                    parts.Add($"距我 {e.DistanceMeters.Value / 1000.0:0.0} 公里");
                if (e.YawRad.HasValue)
                    parts.Add($"朝向 {e.YawRad.Value * 180.0 / Math.PI:0}°");
                if (e.Config != null && e.Config.Count > 0)
                {
                    var keys = new[] { "artillery", "airDefense", "torpedoes", "hull" };
                    var kv = keys.Where(k => e.Config.ContainsKey(k))
                                 .Select(k => k switch
                                 {
                                     "artillery" => "主炮=" + e.Config[k],
                                     "airDefense" => "防空=" + e.Config[k],
                                     "torpedoes" => "鱼雷=" + e.Config[k],
                                     "hull" => "船体=" + e.Config[k],
                                     _ => k + "=" + e.Config[k],
                                 });
                    var cfg = string.Join(" ", kv);
                    if (cfg.Length > 0) parts.Add("配置 " + cfg);
                }
                if (e.IsBot) parts.Add("AI");
                sb.AppendLine($"  · {string.Join("｜", parts)}");
            }
            if (enemies.Count > maxEnemies)
                sb.AppendLine($"  · 另有 {enemies.Count - maxEnemies} 艘未列出");
        }

        // 最近被我打/打我的，帮助判断"被集火"
        var myVehicle = me?.VehicleId ?? 0;
        if (myVehicle != 0)
        {
            var taken = RecentEvents.Where(x => x.Victim == myVehicle && x.Damage > 0)
                                    .GroupBy(x => x.Shooter)
                                    .Select(g => (Src: g.Key, Dmg: g.Sum(x => x.Damage)))
                                    .OrderByDescending(t => t.Dmg).Take(4).ToArray();
            if (taken.Length > 0)
            {
                var label = string.Join("、", taken.Select(t =>
                    $"{ShipLabel(t.Src, ships)}（{t.Dmg:0}）"));
                sb.AppendLine($"- 正在打我：{label}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string ShipLabel(long vehicleId, IReadOnlyList<ProbeShip> ships)
    {
        var s = ships.FirstOrDefault(x => x.VehicleId == vehicleId);
        if (s == null) return $"实体{vehicleId}";
        return PrettifyShip(s.ShipName) ?? s.Name ?? $"实体{vehicleId}";
    }

    /// <summary>把 PASB209_Delaware 这种内部名变成可读形式。</summary>
    public static string? PrettifyShip(string? internalName)
    {
        // 以前只按第一个 '_' 切前缀（PASB209_Delaware → Delaware 英文），
        // 而且不认 '-'（回放里是 PRSS508-S-189 这种），导致气泡里直接显示内部名。
        // 现在交给 ShipNameResolver：内部名/short名/shipId → 中文名，查不到才退化。
        if (string.IsNullOrWhiteSpace(internalName)) return internalName;
        return ShipNameResolver.Resolve(internalName, null, null);
    }

    // ================================================================ JSON 小工具

    private static double? Num(JsonNode? n)
    {
        if (n == null) return null;
        try { return n.GetValue<double>(); }
        catch
        {
            try
            {
                if (n.GetValueKind() == System.Text.Json.JsonValueKind.String)
                    return double.TryParse(n.GetValue<string>(), out var d) ? d : null;
            }
            catch { }
            return null;
        }
    }

    private static long? Long(JsonNode? n)
    {
        if (n == null) return null;
        try { return n.GetValue<long>(); }
        catch
        {
            try
            {
                if (n.GetValueKind() == System.Text.Json.JsonValueKind.String)
                    return long.TryParse(n.GetValue<string>(), out var l) ? l : null;
                if (n.GetValueKind() == System.Text.Json.JsonValueKind.True) return 1;
                if (n.GetValueKind() == System.Text.Json.JsonValueKind.False) return 0;
            }
            catch { }
            try { return (long?)n.GetValue<double>(); } catch { return null; }
        }
    }

    private static bool? Bool(JsonNode? n)
    {
        if (n == null) return null;
        try { return n.GetValue<bool>(); }
        catch
        {
            var l = Long(n);
            return l.HasValue ? l.Value != 0 : null;
        }
    }

    private static string? Str(JsonNode? n)
    {
        if (n == null) return null;
        try { return n.GetValue<string>(); } catch { return null; }
    }

    /// <summary>读探针 JSON 时短暂重试：探针是覆盖写，容易撞上"文件被另一进程占用"。</summary>
    private static string ReadTextWithRetry(string path)
    {
        for (int i = 0; i < 4; i++)
        {
            try { return File.ReadAllText(path); }
            catch (IOException) when (i < 3) { Thread.Sleep(40); }
            catch (UnauthorizedAccessException) when (i < 3) { Thread.Sleep(40); }
        }
        return File.ReadAllText(path);
    }
}
