using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 对局检测器。
///
/// 【2026-10-31 重要修正：主信号已从 tempArenaInfo.json 换成探针 live_&lt;tag&gt;.json】
/// 旧实现只盯 &lt;游戏&gt;\replays\tempArenaInfo.json，但**当前客户端（build 13357822）根本不会
/// 产生这个文件**：全盘搜索零命中；把 WorldOfWarships.exe 与 bin\ 下的二进制全量扫一遍，
/// "tempArenaInfo" 的 ASCII/UTF-16 命中数都是 0（字符串只出现在本程序自己的崩溃日志正则里）。
/// 结果是「检测到新对局」永不触发 → 开局气泡 / 自动分析 / 开局出生点简报整条链路静默失效。
///
/// 现在按可靠性排序取信号：
///   1) <b>探针 live_&lt;tag&gt;.json</b>（首选，唯一"开局即出现"的信号）
///      模组 WowsBAProbe 在判定进对局的那一刻就写第一份，之后每 5 秒覆盖写一次。
///      实测（2026-10-25）：probe_run.log 记 "battle detected at 2026-10-25 13:11:46 tag=131146"，
///      同目录 live_131146.json 的 CreationTime 正好也是 13:11:46 —— 与开局时刻一致。
///      tag 是 HHMMSS，天然一局一个；用 "tag@创建日期" 去重，跨天同秒也不会误判。
///   2) tempArenaInfo.json（兼容兜底，老版本客户端才有；逻辑与 20 分钟新鲜度保持不变）
///   3) 新 .wowsreplay（**对局结束**才有，实测创建时间 = 结束时刻，不能用于开局提示，
///      只作"本局已结束 / 回放已落盘"的旁证与复盘点）
///
/// 支持两种文件格式：纯 JSON 和二进制包装（前4字节 0x12 0x32 0x34 0x11）——
/// 后者正是 .wowsreplay 的头，所以回放里的 arenaInfo 也能用同一套解析器读出来。
/// </summary>
public sealed class GameFileMonitor
{
    private DateTimeOffset _latestWriteTime = DateTimeOffset.MinValue;

    /// <summary>已经处理过的探针对局键（tag@创建日期），保证"新对局只触发一次"。</summary>
    private string _lastProbeBattleKey = "";

    /// <summary>已经提示过的回放文件键，避免每 500ms 重复提示"回放已落盘"。</summary>
    private string _lastReplayKey = "";

    /// <summary>回放目录扫描节流（港口里也要轮询，别每 500ms 就把 replays 目录全 stat 一遍）。</summary>
    private DateTime _lastReplayScan = DateTime.MinValue;

    /// <summary>最近一次"live 文件过期"提示对应的键（防刷屏）。</summary>
    private string _lastStaleProbeKeyLogged = "";

    /// <summary>探针目录缓存（定位一次就够，目录被删/换版本时再重新定位）。</summary>
    private string? _probeDirCache;

    /// <summary>
    /// 探针 live 文件多久没被更新就不再视为"正在对局"。
    /// 模组每 5 秒覆盖写一次（Main.py 的 LIVE_INTERVAL=5.0），60 秒足够容忍加载卡顿
    /// 与短暂掉帧，又能避免把上一局（甚至昨天）留下的文件当成新对局。
    /// </summary>
    private static readonly TimeSpan ProbeLiveMaxAge = TimeSpan.FromSeconds(60);

    /// <summary>
    /// tempArenaInfo 的"新鲜度"上限（保留原有语义）。
    ///
    /// 为什么必须有：这个文件是**上一局留下的**，游戏退出后不会删。
    /// 以前程序启动时会把昨天那份当成"新对局"去分析——于是出现"明明是 3v3，
    /// 却显示我方 9 人 VS 敌方 9 人"这种荒谬结果，还会带出"血量 0/77200"这类过期数据。
    /// 20 分钟足够覆盖从匹配到进入战斗的等待，又不会误用陈年旧文件。
    /// </summary>
    private static readonly TimeSpan TempArenaInfoMaxAge = TimeSpan.FromMinutes(20);

    /// <summary>回放"刚出现"的判定窗口：回放是对局结束时才落盘的，30 分钟内出现才算本次对局。</summary>
    private static readonly TimeSpan ReplaySignalMaxAge = TimeSpan.FromMinutes(30);

    /// <summary>最近一次"忽略过期 tempArenaInfo"提示的日期（防刷屏，保留原有行为）。</summary>
    private DateTime _lastArenaInfoStaleWarned = DateTime.MinValue;

    /// <summary>重置监控状态（清空阵容后调用），使同一场对局也能被重新检测。</summary>
    public void ResetWatch()
    {
        _latestWriteTime = DateTimeOffset.MinValue;
        _lastProbeBattleKey = "";
        _lastReplayKey = "";
        _lastReplayScan = DateTime.MinValue;
    }

    // ================================================================ 新对局检测（统一入口）

    /// <summary>
    /// 统一的对局信号探测入口。返回 null 表示"这一拍没有新对局"。
    ///
    /// 语义约定：
    ///   · <see cref="BattleStartDetection.IsPostBattle"/> = false → 真的是"新对局开始"，
    ///     调用方可以立刻做开局气泡 / 挂自动分析；
    ///   · = true → 只是"对局结束、回放落盘"的旁证，**不能**当成开局提示（数据是上一局的）。
    ///
    /// 每次判定都会用 AppLog 记下"信号来自哪个源 + 判定依据的时间戳"，方便事后排障：
    /// 以前这里静默失灵了整整几个版本，就是因为日志里看不出来用了哪个文件、哪个时间。
    /// </summary>
    public BattleStartDetection? DetectBattleStart(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return null;

        // 1) 首选：探针 live_<tag>.json（开局即出现，唯一可靠的"开始"信号）
        var byProbe = DetectByProbeLive(gamePath);
        if (byProbe != null)
            return byProbe;

        // 2) 兼容兜底：tempArenaInfo.json（当前客户端不产生，保留给老版本/其它渠道）
        var byArena = DetectByTempArenaInfo(gamePath);
        if (byArena != null)
            return byArena;

        // 3) 旁证：新回放（对局结束信号，只用于提示"本局已结束"）
        return DetectByReplay(gamePath);
    }

    /// <summary>
    /// 用探针的 live_&lt;tag&gt;.json 判定新对局。
    /// 判定依据三条：① 文件在被监控目录里最新；② 最近 ≤60 秒被写过（= 现在真的在对局中）；
    /// ③ tag 与上次处理的不同（同一局只触发一次）。
    /// </summary>
    private BattleStartDetection? DetectByProbeLive(string gamePath)
    {
        var dir = ResolveProbeDir(gamePath);
        if (string.IsNullOrEmpty(dir))
            return null;

        FileInfo? newest = null;
        try
        {
            foreach (var f in Directory.GetFiles(dir, "live_*.json"))
            {
                try
                {
                    var fi = new FileInfo(f);
                    if (newest == null || fi.LastWriteTime > newest.LastWriteTime)
                        newest = fi;
                }
                catch { /* 单个文件被占用/删除，跳过 */ }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"扫描探针 live 文件失败 {dir}: {ex.Message}");
            return null;
        }

        if (newest == null)
            return null;

        var tag = TagOfLiveFile(newest.Name);
        if (string.IsNullOrEmpty(tag))
            return null;

        var writeTime = newest.LastWriteTime;
        var createdAt = newest.CreationTime;
        var age = DateTime.Now - writeTime;

        if (age > ProbeLiveMaxAge)
        {
            // 程序刚启动、上一局留下的旧文件：只提示一次，别每 500ms 刷屏
            var staleKey = $"{tag}@{createdAt:yyyyMMdd}";
            if (_lastStaleProbeKeyLogged != staleKey)
            {
                _lastStaleProbeKeyLogged = staleKey;
                AppLog.Info($"探针 live 文件已过期，不作为新对局信号：" +
                            $"{newest.Name}（最后写入 {writeTime:MM-dd HH:mm:ss}，距今 {age.TotalMinutes:0.0} 分钟）");
            }
            return null;
        }

        // 去重键带上创建日期：tag 是 HHMMSS，不同天同一秒开的两局 tag 会撞。
        var key = $"{tag}@{createdAt:yyyyMMdd}";
        if (key == _lastProbeBattleKey)
            return null;

        // ---- 交叉校验：这份 live 是不是"已经打完的那一局"留下的？ ----
        //
        // 探针在整局里每 5 秒覆盖写一次，所以**对局刚结束时文件仍然很新鲜**。
        // 如果用户恰好在打完 60 秒内启动本程序，光看"文件新鲜"会把上一局误报成新对局
        // （还会拿那份已经结束的阵容去触发 AI 分析）。
        // 判据：回放是在对局**结束**那一刻创建的（实测 13:21:59 = 结束时刻，
        // 而 live 的最后写入是 13:21:58），所以"最新回放不早于 live 最后写入"就说明
        // 这局已经结束了 —— 交给回放分支去报"对局结束"。
        var replayEnd = FindNewestReplayTime(gamePath);
        if (replayEnd.HasValue && replayEnd.Value >= writeTime.AddSeconds(-10))
        {
            // 也要占住去重键：否则下一拍（500ms 后）还会重新判定一次、再刷一条同样的日志。
            _lastProbeBattleKey = key;
            AppLog.Info($"探针 live（tag={tag}）看起来属于刚结束的一局：" +
                        $"最新回放创建于 {replayEnd.Value:HH:mm:ss}，未早于 live 最后写入 {writeTime:HH:mm:ss} —— " +
                        "不当作新对局，交由回放信号报「对局结束」");
            return null;
        }

        var detection = ParseProbeLive(newest.FullName, tag, createdAt);
        if (detection == null || !detection.Success)
            return null;

        var previousKey = _lastProbeBattleKey;
        _lastProbeBattleKey = key;
        AppLog.Info($"对局信号源=探针 live｜文件={newest.Name}｜tag={tag}｜" +
                    $"创建 {createdAt:yyyy-MM-dd HH:mm:ss.fff}（≈开局时刻）｜最后写入 {writeTime:HH:mm:ss.fff}" +
                    $"（{age.TotalSeconds:0} 秒前）｜玩家 {detection.Players.Count} 名｜" +
                    $"判定=新 tag（上次 {(string.IsNullOrEmpty(previousKey) ? "无" : previousKey)}）");
        return new BattleStartDetection
        {
            Source = BattleSignalSource.ProbeLive,
            SourceFile = newest.FullName,
            Tag = tag,
            Timestamp = createdAt,
            Reason = $"live 文件在 {writeTime:HH:mm:ss} 刚被写入（{age.TotalSeconds:0} 秒前），tag={tag} 与上次不同",
            Detection = detection,
        };
    }

    /// <summary>live_205821.json → 205821。</summary>
    private static string? TagOfLiveFile(string fileName)
    {
        var bn = Path.GetFileNameWithoutExtension(fileName);   // live_205821
        if (!bn.StartsWith("live_", StringComparison.OrdinalIgnoreCase)) return null;
        var tag = bn["live_".Length..];
        return string.IsNullOrWhiteSpace(tag) ? null : tag;
    }

    /// <summary>
    /// 把探针 live_&lt;tag&gt;.json 转成统一的对局检测结果。
    /// 说明：这个文件只有"全员状态"，**没有**地图/天气/剧本；那些字段只有 tempArenaInfo
    /// 或回放头里才有。所以这里把元数据留空（而不是编一个假值），让上层与 AI 明确知道"未知"。
    /// </summary>
    private BattleDetectionResult? ParseProbeLive(string livePath, string tag, DateTime createdAt)
    {
        var result = new BattleDetectionResult
        {
            Source = BattleSignalSource.ProbeLive,
            // 用文件的创建时间当对局标识：它就是探针判定"进对局"的时刻（实测与开局同秒），
            // 也让 ApplyLineupDetection 里"同一局只处理一次"的键保持稳定。
            BattleStartTime = createdAt.ToString("yyyy-MM-dd HH:mm:ss"),
            BattleType = "",
        };

        try
        {
            var node = JsonNode.Parse(File.ReadAllText(livePath, System.Text.Encoding.UTF8)) as JsonObject;
            if (node?["players"] is not JsonArray rows)
            {
                result.Error = "live 文件里没有 players 数组";
                return result;
            }

            // 阵营判定需要先知道"我在哪一队"，才能把队友/敌人分开
            long myTeam = long.MinValue;
            bool hasOwn = false;
            foreach (var r in rows)
            {
                if (r is not JsonObject ro) continue;
                if (BoolOf(ro["isOwn"]) == true)
                {
                    hasOwn = true;
                    myTeam = LongOf(ro["teamId"]) ?? long.MinValue;
                    break;
                }
            }

            foreach (var r in rows)
            {
                if (r is not JsonObject ro) continue;

                var isOwn = BoolOf(ro["isOwn"]) == true;
                var teamId = LongOf(ro["teamId"]) ?? -1;

                // 0=自己 1=队友 2=敌方（沿用 DetectedPlayer.Relation 的既有约定）
                int relation = isOwn ? 0 : (hasOwn && teamId != myTeam ? 2 : 1);

                var internalShipName = TextOf(ro["shipName"]);
                string? prettyName = null;
                try
                {
                    // 探针给的是 PASB017_Montana_1945 这类内部名，直接显示没法看；
                    // PrettifyShip 会查舰船名映射换成中文，查不到才原样返回。
                    prettyName = ProbeDataMonitor.PrettifyShip(internalShipName);
                }
                catch { prettyName = internalShipName; }

                result.Players.Add(new DetectedPlayer
                {
                    PlayerName = TextOf(ro["name"]) ?? "",
                    ShipId = LongOf(ro["shipId"]) ?? 0,
                    ShipRawName = prettyName,
                    Relation = relation,
                    IsBot = BoolOf(ro["isBot"]) == true,
                });
            }

            result.Success = result.Players.Count > 0;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;
            AppLog.Warn($"解析探针 live 文件失败 {Path.GetFileName(livePath)}: {ex.Message}");
        }
        return result;
    }

    /// <summary>
    /// tempArenaInfo.json 兼容路径（20 分钟新鲜度 + 写入时间戳去重，与旧实现完全一致）。
    /// </summary>
    private BattleStartDetection? DetectByTempArenaInfo(string gamePath)
    {
        var latest = GetLatestTempArenaInfoFile(gamePath);
        if (string.IsNullOrEmpty(latest))
            return null;

        DateTime stamp;
        try { stamp = File.GetLastWriteTime(latest); }
        catch { return null; }

        var age = DateTime.Now - stamp;
        if (age > TempArenaInfoMaxAge)
        {
            if (_lastArenaInfoStaleWarned != stamp.Date)
            {
                _lastArenaInfoStaleWarned = stamp.Date;
                AppLog.Info($"忽略过期的 tempArenaInfo（{stamp:MM-dd HH:mm}，已 {age.TotalHours:0.0} 小时前）——等新对局开始");
            }
            return null;
        }

        var detection = ParseTempArenaInfo(latest);
        if (!detection.Success)
            return null;

        detection.Source = BattleSignalSource.TempArenaInfo;
        AppLog.Info($"对局信号源=tempArenaInfo｜文件={Path.GetFileName(latest)}｜" +
                    $"最后写入 {stamp:yyyy-MM-dd HH:mm:ss.fff}｜玩家 {detection.Players.Count} 名");
        return new BattleStartDetection
        {
            Source = BattleSignalSource.TempArenaInfo,
            SourceFile = latest,
            Tag = "",
            Timestamp = stamp,
            Reason = $"tempArenaInfo 写入时间 {stamp:HH:mm:ss}（{age.TotalMinutes:0.0} 分钟前，未超过 20 分钟上限）",
            Detection = detection,
        };
    }

    /// <summary>最近一份回放的创建时间（没有回放返回 null）。用于"这局是不是已经打完了"的交叉校验。</summary>
    private static DateTime? FindNewestReplayTime(string gamePath)
    {
        try
        {
            var replayDir = Path.Combine(gamePath, "replays");
            if (!Directory.Exists(replayDir)) return null;

            DateTime? newest = null;
            foreach (var f in Directory.GetFiles(replayDir, "*.wowsreplay"))
            {
                try
                {
                    var t = File.GetCreationTime(f);
                    if (newest == null || t > newest) newest = t;
                }
                catch { }
            }
            return newest;
        }
        catch { return null; }
    }

    /// <summary>
    /// 新 .wowsreplay（**对局结束**信号）。实测创建时间 = 结束时刻，
    /// 所以只作为旁证返回（IsPostBattle=true），绝不冒充"开局"。
    /// 回放目录扫描做 5 秒节流，避免港口里每 500ms 就把整个目录 stat 一遍。
    /// </summary>
    private BattleStartDetection? DetectByReplay(string gamePath)
    {
        if ((DateTime.Now - _lastReplayScan).TotalSeconds < 5)
            return null;
        _lastReplayScan = DateTime.Now;

        var newest = FindNewestReplay(gamePath);
        if (newest == null)
            return null;

        var age = DateTime.Now - newest.CreationTime;
        if (age > ReplaySignalMaxAge)
            return null;

        var key = $"{newest.Name}@{newest.CreationTime.Ticks}";
        if (key == _lastReplayKey)
            return null;
        _lastReplayKey = key;

        // 回放头里就是 arenaInfo（0x12 0x32 0x34 0x11 + 版本 + 长度 + JSON），
        // 能读出完整地图/剧本/阵容。只用来写日志与复盘参考，不触发"新对局"。
        string detail = "";
        try
        {
            var parsed = ParseTempArenaInfo(newest.FullName);
            if (parsed.Success)
                detail = $"｜{parsed.MapName}｜{parsed.BattleType}｜{parsed.Players.Count} 名玩家";
        }
        catch (Exception ex)
        {
            AppLog.Warn($"解析回放头失败 {newest.Name}: {ex.Message}");
        }

        AppLog.Info($"对局结束信号源=回放｜文件={newest.Name}｜创建 {newest.CreationTime:yyyy-MM-dd HH:mm:ss}" +
                    $"（{age.TotalMinutes:0.0} 分钟前，回放在对局结束时才落盘）{detail}");
        return new BattleStartDetection
        {
            Source = BattleSignalSource.Replay,
            SourceFile = newest.FullName,
            Tag = "",
            Timestamp = newest.CreationTime,
            IsPostBattle = true,
            Reason = $"回放创建于 {newest.CreationTime:HH:mm:ss}（对局已结束）",
        };
    }

    /// <summary>找 replays 目录里创建时间最新的那份回放。</summary>
    private static FileInfo? FindNewestReplay(string gamePath)
    {
        try
        {
            var replayDir = Path.Combine(gamePath, "replays");
            if (!Directory.Exists(replayDir)) return null;

            FileInfo? newest = null;
            foreach (var f in Directory.GetFiles(replayDir, "*.wowsreplay"))
            {
                try
                {
                    var fi = new FileInfo(f);
                    if (newest == null || fi.CreationTime > newest.CreationTime)
                        newest = fi;
                }
                catch { }
            }
            return newest;
        }
        catch { return null; }
    }

    /// <summary>定位探针输出目录（缓存；目录消失或版本号变了会自动重新找）。</summary>
    private string? ResolveProbeDir(string gamePath)
    {
        if (!string.IsNullOrEmpty(_probeDirCache) && Directory.Exists(_probeDirCache))
            return _probeDirCache;

        _probeDirCache = ProbeDataMonitor.LocateProbeDir(gamePath);
        return _probeDirCache;
    }

    /// <summary>查找最新的 tempArenaInfo.json 并判断是否有新对局。
    /// 传入游戏根目录路径，返回文件路径，若无新对局返回空字符串。</summary>
    public string GetLatestTempArenaInfoFile(string gamePath)
    {
        if (string.IsNullOrWhiteSpace(gamePath))
            return "";

        var replayDir = Path.Combine(gamePath, "replays");
        if (!Directory.Exists(replayDir))
            return "";

        var files = Directory.GetFiles(replayDir, "tempArenaInfo.json", SearchOption.AllDirectories);
        if (files.Length == 0)
        {
            _latestWriteTime = DateTimeOffset.MinValue;
            return "";
        }

        DateTimeOffset newest = DateTimeOffset.MinValue;
        string newestFile = "";
        foreach (var f in files)
        {
            try
            {
                var fi = new FileInfo(f);
                if (fi.LastWriteTime > newest)
                {
                    newest = fi.LastWriteTime;
                    newestFile = f;
                }
            }
            catch { /* 文件可能被占用跳过 */ }
        }

        if (newest <= _latestWriteTime)
            return ""; // 无新文件

        _latestWriteTime = newest;
        AppLog.Info($"检测到新 tempArenaInfo: {Path.GetFileName(newestFile)} ({newest:HH:mm:ss.fff})");
        return newestFile;
    }

    /// <summary>
    /// 解析 arenaInfo（tempArenaInfo.json 或 .wowsreplay 头里的同结构 JSON），返回对局检测结果。
    ///
    /// 注意：字段读取一律走宽容转换。旧代码用 <c>json["x"]?.GetValue&lt;int&gt;()</c>，
    /// 一旦某个字段类型变了（比如 duration 在回放里叫 battleDuration、或者干脆是字符串），
    /// 整个 try 块就抛异常 → Succes=false → 上层当成"没有对局"，静默失效。
    /// </summary>
    public BattleDetectionResult ParseTempArenaInfo(string filePath)
    {
        // 默认标成 TempArenaInfo：这个方法读的就是 arenaInfo 结构（tempArenaInfo.json
        // 和 .wowsreplay 头都是它）。不标注的话枚举会是默认值，下游 BuildContextText
        // 会把"权威值"当成"探针信号"处理。
        var result = new BattleDetectionResult { Source = BattleSignalSource.TempArenaInfo };
        try
        {
            var json = ReadTempArenaInfoFile(filePath);
            result.BattleType = TextOf(json["matchGroup"]) ?? "";
            result.BattleStartTime = TextOf(json["dateTime"]) ?? "";
            // 行动/剧情（PVE）才有 scenario；用它去查出生点知识库（Tools/spawn_db.json 的键）
            result.Scenario = TextOf(json["scenario"]) ?? "";
            result.MapName = TextOf(json["mapDisplayName"]) ?? "";
            result.PlayersPerTeam = (int)(LongOf(json["playersPerTeam"]) ?? 0);

            // 以前被忽略、但对 AI 判断很有价值的字段
            result.MapId = (int)(LongOf(json["mapId"]) ?? 0);
            // 回放头里叫 battleDuration（tempArenaInfo 里叫 duration），两个都认
            result.Duration = (int)(LongOf(json["duration"]) ?? LongOf(json["battleDuration"]) ?? 0);
            result.GameMode = (int)(LongOf(json["gameMode"]) ?? 0);
            result.GameType = TextOf(json["gameType"]) ?? "";
            result.EventType = TextOf(json["eventType"]) ?? "";
            result.ClientVersion = TextOf(json["clientVersionFromExe"]) ?? "";
            result.Weather = FlattenWeather(json["weatherParams"]);

            var vehicles = json["vehicles"] as JsonArray;
            if (vehicles == null) return result;

            // 注意：此处不使用知识库（知识库尚未加载时也能返回阵容）
            // 只从 arenaInfo 自身的字段中读取可能存在的舰船相关信息。
            foreach (var v in vehicles)
            {
                if (v is not JsonObject vo) continue;

                var name = TextOf(vo["name"]) ?? "";
                var relation = (int)(LongOf(vo["relation"]) ?? 0);
                var shipId = LongOf(vo["shipId"]) ?? 0;
                var playerId = LongOf(vo["id"]) ?? 0;

                // 尝试读取可能存在的舰船字段：不同版本/模式下可能有 ship_name /
                // vehicleName / params 等；如果没有则保持 null，后续 ApplyLineupDetection
                // 在知识库未命中时用 "舰船(shipId)" 作为降级显示。
                var shipRawName =
                    TextOf(vo["ship_name"]) ??
                    TextOf(vo["shipName"]) ??
                    TextOf(vo["vehicle_name"]) ??
                    TextOf(vo["title"]) ??
                    TextOf(vo["type"]);

                var shipParams = vo["ship_params"]?.ToJsonString();

                // bot（playerId <= 30，出现在剧情/护航/行动等 PVE 模式中）不丢弃，
                // 而是标记 IsBot=true 保留：这样行动模式的敌方 AI 阵容、舰船参数都能进入知识库，
                // 且威胁清单会明确标注 [AI] 而不是让敌我信息缺失。
                var isBot = playerId > 0 && playerId <= 30;

                result.Players.Add(new DetectedPlayer
                {
                    PlayerName = name,
                    ShipId = shipId,
                    ShipRawName = shipRawName,
                    ShipParams = shipParams,
                    Relation = relation,
                    IsBot = isBot,
                });
            }

            result.Success = result.Players.Count > 0;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;
        }
        return result;
    }

    /// <summary>
    /// 把 weatherParams（形如 {"0":["PCOW003_Cloudy"],"1":["PCOW005_Evening"]}）
    /// 压成一段人/AI 都能读的中文。天气直接影响视野与隐蔽，是判断"会不会被点亮"的关键。
    /// 未知代号保留原名，避免误译。
    /// </summary>
    private static string FlattenWeather(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node == null) return "";
        try
        {
            var parts = new System.Collections.Generic.List<string>();
            System.Action<System.Text.Json.Nodes.JsonNode?> take = null!;
            take = n =>
            {
                if (n == null) return;
                if (n is System.Text.Json.Nodes.JsonArray arr)
                {
                    foreach (var e in arr) take(e);
                    return;
                }
                if (n is System.Text.Json.Nodes.JsonObject obj)
                {
                    foreach (var kv in obj) take(kv.Value);
                    return;
                }
                var s2 = n.ToString();
                if (!string.IsNullOrWhiteSpace(s2)) parts.Add(s2);
            };
            take(node);

            var zhs = new System.Collections.Generic.List<string>();
            foreach (var s in parts)
            {
                // 形如 PCOW003_Cloudy —— 取下划线后的语义部分
                var key = s.Contains('_') ? s.Substring(s.LastIndexOf('_') + 1) : s;
                var zh = key switch
                {
                    "Clear" => "晴朗",
                    "Cloudy" => "多云",
                    "Overcast" => "阴天",
                    "Rain" => "雨",
                    "Storm" => "暴风雨",
                    "Fog" => "雾",
                    "Snow" => "雪",
                    "Dawn" => "黎明",
                    "Day" => "白天",
                    "Evening" => "黄昏",
                    "Night" => "夜晚",
                    _ => key,
                };
                if (!zhs.Contains(zh)) zhs.Add(zh);
            }
            return zhs.Count > 0 ? string.Join("、", zhs) : "";
        }
        catch
        {
            return node.ToJsonString();
        }
    }

    /// <summary>读取 arenaInfo 文件：纯 JSON 或二进制包装（魔数 + 版本 + 字节长度 + JSON）两种格式。</summary>
    private static JsonNode ReadTempArenaInfoFile(string filePath)
    {
        // 回放文件可能上百 MB，但 arenaInfo 就在最前面几 KB —— 只读头部，别整文件读进内存。
        const int MaxHeaderBytes = 4 * 1024 * 1024;

        string? jsonText = null;
        using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                                       FileShare.ReadWrite | FileShare.Delete))
        {
            if (fs.Length < 4)
                throw new InvalidDataException("arenaInfo 文件太短，无法识别格式。");

            var magic = new byte[4];
            fs.ReadExactly(magic, 0, 4);

            if (magic[0] == 0x7B) // '{' —— 纯 JSON
            {
                fs.Seek(0, SeekOrigin.Begin);
                jsonText = ReadTextUpTo(fs, MaxHeaderBytes);
            }
            else if (magic[0] == 0x12 && magic[1] == 0x32 && magic[2] == 0x34 && magic[3] == 0x11)
            {
                // 布局：魔数(4) + 版本(4) + 长度(4) + JSON(长度字节) + 后续二进制
                // 实测 .wowsreplay 就是这样：3 / 2353 / {"matchGroup":...}
                var lenBuf = new byte[4];
                fs.Seek(8, SeekOrigin.Begin);
                fs.ReadExactly(lenBuf, 0, 4);
                int declared = BitConverter.ToInt32(lenBuf, 0);

                long available = fs.Length - 12;
                if (declared > 0 && declared <= available && declared <= MaxHeaderBytes)
                {
                    // 必须按**字节**截取再解码：declared 是 UTF-8 字节数，
                    // 而中文玩家名一个字符占 3 字节。旧代码用 StreamReader 读成字符串后
                    // 按字符数截断，中英文混排时会多截/少截，尾部 '}' 被削掉 → JSON 解析失败。
                    var buf = new byte[declared];
                    fs.ReadExactly(buf, 0, declared);
                    jsonText = System.Text.Encoding.UTF8.GetString(buf);
                }
                else
                {
                    // 长度字段不可信（不同版本布局不同）：读一段头部，再按花括号配对截出 JSON。
                    fs.Seek(12, SeekOrigin.Begin);
                    jsonText = TrimToJsonObject(ReadTextUpTo(fs, MaxHeaderBytes));
                }
            }
            else
            {
                throw new InvalidDataException(
                    $"arenaInfo 文件格式不识别（首字节 0x{magic[0]:X2}）。");
            }
        }

        if (string.IsNullOrWhiteSpace(jsonText))
            throw new InvalidDataException("arenaInfo 文件内容为空。");

        var node = JsonNode.Parse(jsonText)
            ?? throw new InvalidDataException("arenaInfo JSON 解析失败。");
        return node;
    }

    /// <summary>从流当前位置最多读 maxBytes 字节并按 UTF-8 解码（容错：非法字节替换而非抛异常）。</summary>
    private static string ReadTextUpTo(Stream s, int maxBytes)
    {
        var buf = new byte[maxBytes];
        int total = 0;
        while (total < maxBytes)
        {
            int n = s.Read(buf, total, maxBytes - total);
            if (n <= 0) break;
            total += n;
        }
        return System.Text.Encoding.UTF8.GetString(buf, 0, total);
    }

    /// <summary>
    /// 从一段文本里截出第一个完整的 JSON 对象（按花括号配对，跳过字符串里的括号与转义）。
    /// 用途：长度字段不可信时，靠结构本身把 JSON 和后面的二进制垃圾分开。
    /// </summary>
    private static string? TrimToJsonObject(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;

        int start = text.IndexOf('{');
        if (start < 0) return null;

        int depth = 0;
        bool inString = false, escaped = false;
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\') { escaped = true; continue; }
                if (c == '"') inString = false;
                continue;
            }

            if (c == '"') { inString = true; continue; }
            if (c == '{') depth++;
            else if (c == '}')
            {
                depth--;
                if (depth == 0) return text[start..(i + 1)];
            }
        }
        return null;   // 没闭合：头部数据里就是半截（例如正在写），交给上层当"暂无"处理
    }

    // ================================================================ JSON 小工具（探针文件用）
    //
    // 探针输出是 Python json.dump 的产物，字段类型不保证（同一个字段这局是字符串、
    // 下局可能是数字，布尔既可能是 true 也可能是 1）。所以取值一律"先试布尔/数字，失败再转字符串"，
    // 一个字段读不出来只让它变成 null，绝不抛异常把整局检测废掉。

    private static string? TextOf(JsonNode? n)
    {
        if (n == null) return null;
        try
        {
            return n.GetValueKind() switch
            {
                System.Text.Json.JsonValueKind.String => n.GetValue<string>(),
                System.Text.Json.JsonValueKind.Null => null,
                _ => n.ToJsonString().Trim('"'),
            };
        }
        catch { return null; }
    }

    private static long? LongOf(JsonNode? n)
    {
        if (n == null) return null;
        try
        {
            if (n.GetValueKind() == System.Text.Json.JsonValueKind.String)
                return long.TryParse(n.GetValue<string>(), out var l) ? l : null;
            if (n.GetValueKind() == System.Text.Json.JsonValueKind.Number)
                return (long)n.GetValue<double>();
        }
        catch { }
        return null;
    }

    private static bool? BoolOf(JsonNode? n)
    {
        if (n == null) return null;
        try
        {
            var kind = n.GetValueKind();
            if (kind == System.Text.Json.JsonValueKind.True) return true;
            if (kind == System.Text.Json.JsonValueKind.False) return false;
            if (kind == System.Text.Json.JsonValueKind.Number) return n.GetValue<double>() != 0;
            if (kind == System.Text.Json.JsonValueKind.String)
            {
                var s = n.GetValue<string>();
                if (bool.TryParse(s, out var b)) return b;
                // 探针有的字段写 1/0 字符串（如 gd_isVisible）
                if (s == "1") return true;
                if (s == "0") return false;
            }
        }
        catch { }
        return null;
    }

    /// <summary>从 clientrunner.log 自动检测所在服务器。</summary>
    public static string AutoDetectServer(string gamePath)
    {
        try
        {
            var logPath = Path.Combine(gamePath, "profile", "clientrunner.log");
            if (!File.Exists(logPath)) return "";

            using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var sr = new StreamReader(fs);
            var text = sr.ReadToEnd();
            int idx = text.LastIndexOf("Selected realm: ");
            if (idx < 0) return "";
            idx += 16;
            int end = text.IndexOf('\n', idx);
            if (end < 0) end = text.Length;
            var realm = text[idx..end].Trim().ToLowerInvariant();
            return realm switch
            {
                "ru" => "ru",
                "eu" => "eu",
                "na" => "na",
                "asia" => "asia",
                "cn" => "cn",
                _ => ""
            };
        }
        catch { return ""; }
    }
}

/// <summary>
/// 对局信号的来源。
/// 之所以要显式区分，是因为不同来源的**语义完全不同**：live 是"刚开局"，
/// tempArenaInfo 是"游戏写好了对局元数据"（老客户端），回放是"这局已经打完了"。
/// 混为一谈就会出现"拿上一局的阵容给这一局做开局提示"这类错误。
/// </summary>
public enum BattleSignalSource
{
    /// <summary>
    /// 未标注。
    /// 显式留一个 0 值：枚举默认值是 0，若把 ProbeLive 放在 0 位，
    /// 任何"忘了赋值"的地方都会静默变成"探针 live"，排查时会被带偏
    /// （最初写这个类时就踩到了：回放解析结果显示成"探针信号不含地图"）。
    /// </summary>
    Unknown = 0,

    /// <summary>探针 live_&lt;tag&gt;.json（当前客户端的可靠开局信号）。</summary>
    ProbeLive,

    /// <summary>tempArenaInfo.json（老版本客户端；当前 build 13357822 不产生）。</summary>
    TempArenaInfo,

    /// <summary>新的 .wowsreplay（对局结束时才落盘，只作旁证）。</summary>
    Replay,
}

/// <summary>
/// 一次"检测到对局"的完整描述：谁报的警、凭什么、时间戳是多少。
/// 日志与界面都从这里取值 —— 排查"为什么没触发 / 为什么误触发"时，这三个字段就是全部答案。
/// </summary>
public sealed class BattleStartDetection
{
    public BattleSignalSource Source { get; set; }

    /// <summary>触发判定的文件全路径。</summary>
    public string SourceFile { get; set; } = "";

    /// <summary>探针对局 tag（live 文件名里那串数字）；其它来源为空。</summary>
    public string Tag { get; set; } = "";

    /// <summary>
    /// 判定依据的时间戳：live 用创建时间（≈开局时刻），tempArenaInfo 用最后写入时间，
    /// 回放用创建时间（≈对局结束）。
    /// </summary>
    public DateTime Timestamp { get; set; }

    /// <summary>人话版判定理由（含"距今多少秒"），直接写进 AppLog。</summary>
    public string Reason { get; set; } = "";

    /// <summary>true = 这是"对局已结束"的旁证（回放落盘），不能当成开局提示。</summary>
    public bool IsPostBattle { get; set; }

    /// <summary>随之解析出的对局数据（回放信号下为 null：那份数据属于上一局）。</summary>
    public BattleDetectionResult? Detection { get; set; }

    /// <summary>给界面/日志看的短标签，如 "探针 live（tag=131146）"。</summary>
    public string Describe() => Source switch
    {
        BattleSignalSource.ProbeLive => $"探针 live（tag={Tag}）",
        BattleSignalSource.TempArenaInfo => "tempArenaInfo",
        BattleSignalSource.Replay => "回放",
        _ => "未知信号源",
    };
}

/// <summary>对局检测结果，包含全部玩家信息和基本元数据。</summary>
public sealed class BattleDetectionResult
{
    public bool Success { get; set; }
    public string? Error { get; set; }

    /// <summary>这份数据是从哪个信号源来的（探针 live / tempArenaInfo）。</summary>
    public BattleSignalSource Source { get; set; }

    public string BattleType { get; set; } = "";
    public string BattleStartTime { get; set; } = "";

    /// <summary>剧本代号（行动/剧情模式才有，如 PCVO004_OP_01_04_s02_Naval_Defense_HIGH_LVL）。随机战为空。</summary>
    public string Scenario { get; set; } = "";

    /// <summary>地图显示名（如 s02_Naval_Defense）。</summary>
    public string MapName { get; set; } = "";

    /// <summary>每队人数（行动模式常为 7）。</summary>
    public int PlayersPerTeam { get; set; }

    // ------------------------------------------------------------
    // 以下字段 tempArenaInfo.json 里一直都有，但以前从没读进来。
    // 它们都是给 AI 的高质量上下文：以前 AI 只能靠小地图截图去"猜"地图和天气。
    // ------------------------------------------------------------

    /// <summary>地图内部 id（如 10）。</summary>
    public int MapId { get; set; }

    /// <summary>对局总时长（秒，常见 1200）。有了它 AI 才知道"还剩多久"。</summary>
    public int Duration { get; set; }

    /// <summary>游戏模式号（如 7）。</summary>
    public int GameMode { get; set; }

    /// <summary>游戏类型字符串（如 EventBattle）。</summary>
    public string GameType { get; set; } = "";

    /// <summary>事件代号（如 PCVE027），某些运营活动的标识。</summary>
    public string EventType { get; set; } = "";

    /// <summary>
    /// 天气参数（weatherParams，形如 {"0":["PCOW003_Cloudy"],...}）。
    /// 天气直接影响视野与隐蔽 —— 对 AI 判断"能不能被点亮"很关键。
    /// </summary>
    public string Weather { get; set; } = "";

    /// <summary>
    /// 客户端版本（如 "15,8,1,13243917"）。可用来校验 mod 与当前客户端是否匹配，
    /// 也能在 mod 失效时给出明确提示，而不是默默没数据。
    /// </summary>
    public string ClientVersion { get; set; } = "";

    public List<DetectedPlayer> Players { get; set; } = new();

    /// <summary>把上面这些元数据整理成一段可以直接喂给 AI 的文本。</summary>
    public string BuildContextText()
    {
        var sb = new System.Text.StringBuilder();

        // 探针 live 里**没有**地图/天气/剧本这些字段（只有全员状态），
        // 这时候不能装作"权威值"塞一堆空行给 AI —— 那会让它以为地图叫空字符串。
        // 明确写"未知"，并告诉它该靠截图/知识库判断，比编一个值安全。
        if (Source == BattleSignalSource.ProbeLive)
        {
            sb.AppendLine("【对局基本信息（来自探针实时数据；地图/天气/剧本本信号不提供，若下方为空请按未知处理）】");
            sb.AppendLine($"本局开始时间：{BattleStartTime}");
            if (Players.Count > 0)
                sb.AppendLine($"参战单位：{Players.Count} 个（含 AI）");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine("【对局基本信息（tempArenaInfo.json，权威值）】");
        sb.AppendLine($"模式：{BattleType}{(string.IsNullOrEmpty(GameType) ? "" : " / " + GameType)}" +
                      $"{(GameMode > 0 ? "（gameMode=" + GameMode + "）" : "")}");
        if (!string.IsNullOrEmpty(MapName))
            sb.AppendLine($"地图：{MapName}{(MapId > 0 ? "（mapId=" + MapId + "）" : "")}");
        if (!string.IsNullOrEmpty(Weather))
            sb.AppendLine($"天气：{Weather}");
        if (Duration > 0)
            sb.AppendLine($"本局时长上限：{Duration} 秒（{Duration / 60} 分 {Duration % 60} 秒）");
        if (PlayersPerTeam > 0)
            sb.AppendLine($"每队人数：{PlayersPerTeam}");
        if (!string.IsNullOrEmpty(EventType))
            sb.AppendLine($"事件代号：{EventType}");
        if (!string.IsNullOrEmpty(ClientVersion))
            sb.AppendLine($"客户端版本：{ClientVersion}");
        return sb.ToString().TrimEnd();
    }
}

/// <summary>tempArenaInfo.json 中解析出的单个玩家。</summary>
public sealed class DetectedPlayer
{
    /// <summary>玩家名（含 [军团] 标签）</summary>
    public string PlayerName { get; set; } = "";

    /// <summary>游戏内 shipId（数字）</summary>
    public long ShipId { get; set; }

    /// <summary>舰船原名（如果 tempArenaInfo.json 中提供了该字段）</summary>
    public string? ShipRawName { get; set; }

    /// <summary>舰船等级/类型/参数（如果 tempArenaInfo.json 中提供了 ship_params）</summary>
    public string? ShipParams { get; set; }

    /// <summary>阵营: 0=自己, 1=队友, 2=敌方</summary>
    public int Relation { get; set; }

    /// <summary>是否为 bot/AI（行动/剧情等 PVE 模式的电脑玩家；不查战绩，威胁清单标注 [AI]）</summary>
    public bool IsBot { get; set; }
}
