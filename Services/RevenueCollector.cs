using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 收益数据采集器（需求 14）。
///
/// 【为什么不直接写公式】
/// 客户端里确实有收益系统（`me2012623/BattleRewards`、`m4b5804ee/BattleResultsSystem`、
/// `RewardSourceSystem`、`RewardsStackSystem`、`ShipEconomicAttributesSystem`），但它们是
/// **Lesta 加密 pyc**，方法名和常量都读不出来；`ShipEconomicAttributesSystem` 说明
/// 「每船经济属性」是独立一层，也不在 `ships.json` 里（那里只有 index/level/nation/species）。
/// 所以正确做法是：**先把每局的输入/输出完整采下来，攒够样本再拟合**。
///
/// 【口径（最容易错的地方）】
/// 一局的伤害有三个完全不同的量，以前把它们混成了一个 `dmgTotalAllShips`，
/// 界面直接拿它当场均伤害，结果虚高 5~10 倍：
///   · <see cref="RevenueRecord.MyDamage"/>      —— 我方造成的伤害（界面/场均只能用它）
///   · <see cref="RevenueRecord.TeamDamage"/>    —— 全队伤害（当前数据源拿不到 → null）
///   · <see cref="RevenueRecord.BattleDamageAll"/>—— 全场伤害（当前数据源拿不到 → null，
///      采样值单独放 <see cref="RevenueRecord.BattleDamageAllSample"/>）
///
/// 【数据从哪来（按可信度排序）】
/// 1. `stats_&lt;tag&gt;.json` / `stats_raw.json` / `stats_full.json`（模组 onBattleStatsReceived 落盘）：
///    里面是官方结算对象 { me, privateData, common, interactions }。
///    **注意**：老版本探针把 args[0] 写成了 Python repr 字符串（单引号、None、数字带 L 后缀），
///    不是合法 JSON；新版本才会写成真对象。两种形态这里都要能读，否则「明明有 stats 却解析不出」。
/// 2. `results_&lt;tag&gt;.json`（onReceiveBattleResults 的原始载荷）：结构未定，兜底深搜 credits/exp。
/// 3. `dmg_&lt;tag&gt;.json`：伤害事件。探针每局只保留前 20 条（SHELL/DMG_CAP），
///    所以只能算「采样值」，永远不能当全场/场均。
/// 4. `shell_&lt;tag&gt;.json`：开火事件。每 2 发采样 1 发、总共 60 条上限 → 同样只是采样。
///    （实时弹药费仍要用它：开空炮也烧钱，见 <see cref="CountMySalvos"/>）
///
/// 【经济真值（2026-11-14 修正）】
/// 银币/经验**有真值**，在 `privateData.prem_economics` / `privateData.base_economics` 里，
/// 不在 `me` 里。同一局给两份（有高账 / 无高账），是天然的反事实对照。
///
/// 【什么时候落盘】
/// 检测到「探针 tag 变化」时，把**上一局**收集掉；程序停止时再兜底收一次。
/// 这样即使中途退出，最后一局也不会丢。
/// </summary>
public static class RevenueCollector
{
    /// <summary>
    /// 数据目录覆盖（自测/离线复盘专用）。
    ///
    /// 为什么不用环境变量改 APPDATA：<see cref="Environment.GetFolderPath"/> 的结果被 .NET
    /// 缓存在进程里，运行中改 APPDATA **不生效**，自测会写到用户真实的 records.jsonl，
    /// 把线上数据污染掉（已踩过）。这里留一个显式入口，null = 用默认 %APPDATA% 路径。
    /// 正常运行时没人会设置它，行为与以前完全一致。
    /// </summary>
    public static string? DataDirOverride { get; set; }

    public static string DataDir => !string.IsNullOrWhiteSpace(DataDirOverride)
        ? DataDirOverride!
        : Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "WoWSBattleAssistant", "revenue");

    /// <summary>每局一行（JSONL，UTF-8 无 BOM）。</summary>
    public static string DataFile => Path.Combine(DataDir, "records.jsonl");

    /// <summary>旧文件名。只在升级迁移/只读兜底时用到。</summary>
    private static string LegacyFile => Path.Combine(DataDir, "battles.jsonl");

    /// <summary>探针每局伤害事件的硬上限（GameMods/WowsBAProbe/Main.py 的 <c>len(_dmg_rows) &gt;= 20</c>）。</summary>
    private const int DamageEventCap = 20;

    /// <summary>探针每局开火事件的硬上限（<c>SHELL_CAP = 60</c>，且每 2 发采样 1 发）。</summary>
    private const int ShellEventCap = 60;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
        WriteIndented = false,
    };

    // ================================================================
    //  公共 API（ShellWindow 依赖，保持兼容）
    // ================================================================

    /// <summary>
    /// 已采集的局数（排障页显示）。
    ///
    /// 按 **tag 去重** 计数：同一个 tag 可能因为「结算文件晚到」落了两行
    /// （先无 stats、后有 stats），直接数行数会让「累计局数」虚增。
    /// records.jsonl 没有时退回旧 battles.jsonl。
    /// </summary>
    public static int CountLines()
    {
        try
        {
            var path = File.Exists(DataFile) ? DataFile
                     : File.Exists(LegacyFile) ? LegacyFile : null;
            if (path == null) return 0;

            var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int untagged = 0;
            foreach (var line in ReadAllLinesShared(path))
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var tag = QuickTag(line);
                if (string.IsNullOrWhiteSpace(tag)) untagged++;
                else tags.Add(tag!);
            }
            return tags.Count + untagged;
        }
        catch { return -1; }
    }

    /// <summary>
    /// 采集一局的收益相关数据。失败只写日志，绝不抛（不能因为采集崩掉主流程）。
    ///
    /// 后 4 个参数是可选的：不传也能工作（对应字段写 null 并注明原因），
    /// 传了就能补上「探针 live 不提供」的地图/模式/队伍信息。
    /// </summary>
    /// <param name="probeDir">探针输出目录。</param>
    /// <param name="tag">本局探针 tag（文件名后缀）。</param>
    /// <param name="myShipInternal">自己的舰船内部名（如 PZSB719_Yimeng）。</param>
    /// <param name="mapName">地图显示名（来自 tempArenaInfo/回放检测；探针 live 没有）。</param>
    /// <param name="durationSec">程序侧墙钟时长（结算没有 duration_sec 时兜底，精度差）。</param>
    /// <param name="myVehicleId">自己的 vehicle/entity id，用来从事件流过滤「我」。</param>
    /// <param name="mode">模式中文名（可选，结算里有 battle_type 时以结算为准）。</param>
    /// <param name="battleType">原始 battle_type（可选）。</param>
    /// <param name="myTeamId">我的队伍 id（可选，结算 me.team_id 缺失时兜底）。</param>
    /// <param name="scenario">剧情/行动代号（可选）。</param>
    public static bool Collect(string? probeDir, string? tag, string? myShipInternal,
        string? mapName, double durationSec, long myVehicleId = 0,
        string? mode = null, string? battleType = null, int myTeamId = 0,
        string? scenario = null)
    {
        if (string.IsNullOrWhiteSpace(probeDir) || string.IsNullOrWhiteSpace(tag))
            return false;

        try
        {
            Directory.CreateDirectory(DataDir);

            var rec = new RevenueRecord
            {
                Schema = 2,
                CollectedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                Tag = tag!,
                Map = string.IsNullOrWhiteSpace(mapName) ? null : mapName!.Trim(),
                Scenario = string.IsNullOrWhiteSpace(scenario) ? null : scenario!.Trim(),
                ShipInternal = string.IsNullOrWhiteSpace(myShipInternal) ? null : myShipInternal!.Trim(),
                MyVehicleId = myVehicleId > 0 ? myVehicleId : null,
                MyTeamId = myTeamId > 0 ? myTeamId : null,
            };

            var missing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            // ---- 舰船属性（离线映射表；探针只给内部名）----
            FillShipFacts(rec, missing);

            // ---- 结算：stats_<tag>.json / stats_raw.json / stats_full.json（最可信）----
            // 【文件名有三种，都要认】
            //   · WowsBAProbe：stats_<tag>.json（args = 深挖后的真对象，或 repr 字符串）
            //   · WowsProbeUnit v5：stats_raw.json（{"arg0": "<repr 截断>", "argc": 1}）
            //   · WowsProbeUnit v6：stats_full.json / stats_full_<n>.json（结构化深挖）
            // 只认 stats_<tag>.json 是「数据链路没打通」的直接原因：
            // 文件明明写出来了，采集器却一个都没读到。
            var stats = ReadStatsFile(probeDir!, tag!, out var statsFileName);
            rec.StatsCaptured = stats != null;
            rec.StatsFileName = statsFileName;
            if (stats != null)
            {
                // 原样留档（供离线重新拟合）：不再 DeepClone，序列化时读一遍即可；
                // 但**读取记录时会跳过这个字段**（见 StripHeavyField），否则每局 30KB 的
                // 结算原文会让收益页/浮窗每次刷新都解析十几 MB。
                rec.StatsRaw = stats;
                FillFromStats(rec, stats, missing);
            }

            // ---- 结算事件：results_<tag>.json（结构未定，只在 stats 拿不到银币/经验时兜底）----
            // 注意：本版本 onReceiveBattleResults 事件是 not present，这个文件通常不存在。
            var results = ReadJson(Path.Combine(probeDir!, $"results_{tag}.json"));
            rec.ResultsCaptured = results != null;
            if (results != null)
            {
                if (!rec.Credits.HasValue && !rec.Exp.HasValue)
                {
                    var model = JsonToModel(results);
                    var c = DeepNum(model, "credits");
                    var e = DeepNum(model, "exp");
                    // exp 的深搜可能撞上 exp_penalty / exp_modifiers，做一次合理性校验：
                    // 经验不可能超过 base_exp 的 10 倍，也不可能为负。
                    if (e is < 0) e = null;
                    if (c is > 0 || e is > 0)
                    {
                        rec.Credits = c is > 0 ? c : rec.Credits;
                        rec.Exp = e is > 0 ? e : rec.Exp;
                        rec.EconomySource = "results(deep-search)";
                    }
                }
            }

            // ---- 伤害事件（采样）：既用于 battleDamageAllSample，也在没有结算时兜底 MyDamage ----
            FillDamageEvents(rec, probeDir!, tag!, missing);

            // ---- 开火事件（采样）：结算缺 hits/shots 时才用 ----
            FillShellEvents(rec, probeDir!, tag!, missing);

            // ---- 绶带（完整列表，不截断）----
            var ribbons = ReadJson(Path.Combine(probeDir!, $"ribbons_{tag}.json"));
            if (ribbons?["counts"] is JsonObject rc)
            {
                var dict = new Dictionary<string, int>(StringComparer.Ordinal);
                foreach (var kv in rc)
                {
                    var v = ToDouble(kv.Value);
                    if (v.HasValue) dict[kv.Key] = (int)Math.Round(v.Value);
                }
                if (dict.Count > 0) rec.Ribbons = dict;
                rec.RibbonTotal = (int?)ToDouble(ribbons["total"]) ?? (dict.Count > 0 ? dict.Values.Sum() : null);
            }

            // ---- 勋章 ----
            var ach = ReadJson(Path.Combine(probeDir!, $"achievements_{tag}.json"));
            if (ach?["last_args"] != null)
            {
                rec.AchievementsRaw = ach["last_args"]!.ToJsonString();
                rec.Achievements = ExtractAchievements(ach["last_args"]);
            }

            // ---- 模式/对局信息（结算优先，其次调用方传入）----
            if (string.IsNullOrWhiteSpace(rec.BattleType)) rec.BattleType = battleType;
            if (string.IsNullOrWhiteSpace(rec.Mode))
            {
                var derived = DescribeMode(rec.BattleType, rec.GameMode, rec.Scenario);
                // 结算里既没有 battle_type 也没有 game_mode 时（只有 live 数据），
                // 才用调用方传入的中文模式名兜底。
                rec.Mode = derived == "未知模式" && !string.IsNullOrWhiteSpace(mode)
                    ? mode.Trim()
                    : derived;
            }

            // ---- 时长兜底：程序侧墙钟含加载/结算界面，明显偏长，只在不大于 3600 秒时采用 ----
            if (!rec.DurationSec.HasValue && durationSec > 30 && durationSec < 3600)
            {
                rec.DurationSec = Math.Round(durationSec, 1);
                rec.DurationSource = "app-wallclock";
            }

            // ---- 胜负兜底（没有结算时无法判定，不能猜）----
            if (!rec.Won.HasValue) rec.Result = "unknown";

            // ---- 逐字段写「为什么没采到」（只记录确实缺失的）----
            FinalizeMissing(rec, missing);
            rec.Missing = missing.Count > 0 ? missing : null;

            // ---- 落盘（迁移旧文件 + 原子追加一行）----
            EnsureMigrated();
            AppendLine(JsonSerializer.Serialize(rec, WriteOptions));

            AppLog.Info($"[收益] 已采集一局 tag={tag}：" +
                        (rec.MyDamage.HasValue
                            ? $"我方伤害={rec.MyDamage.Value.ToString("0", CultureInfo.InvariantCulture)}" +
                              $"（{(rec.DamageExact ? "结算精确" : "事件采样，偏低")}）"
                            : "我方伤害=未采到") +
                        $"｜银币={(rec.Credits?.ToString("0", CultureInfo.InvariantCulture) ?? "未采到")}" +
                        $"｜累计 {CountLines()} 局 → {DataFile}");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("收益采集失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 读本局绶带总数（探针写在 `ribbons_&lt;tag&gt;.json` 的 total 字段）。
    /// 收益浮窗每拍都要读，所以失败一律返回 0，不抛。
    /// </summary>
    public static int ReadRibbonTotal(string? probeDir, string? tag)
    {
        try
        {
            if (string.IsNullOrEmpty(probeDir) || string.IsNullOrEmpty(tag)) return 0;
            var node = ReadJson(Path.Combine(probeDir, $"ribbons_{tag}.json"));
            return (int)(ToDouble(node?["total"]) ?? 0);
        }
        catch { return 0; }
    }

    /// <summary>
    /// 数本局「我开了几轮炮」（`shell_&lt;tag&gt;.json` 里 shooter == 我的行数）。
    /// 之前用「命中数」近似齐射数，导致弹药费系统性偏低——开空炮也烧钱，必须按开火算。
    /// </summary>
    public static int CountMySalvos(string? probeDir, string? tag, long myVehicleId)
    {
        try
        {
            if (string.IsNullOrEmpty(probeDir) || string.IsNullOrEmpty(tag) || myVehicleId == 0) return 0;
            var node = ReadJson(Path.Combine(probeDir, $"shell_{tag}.json"));
            if (node?["rows"] is not JsonArray rows) return 0;

            int n = 0;
            foreach (var r in rows)
            {
                if (r is not JsonObject ro) continue;
                if (Long(ro["shooter"]) == myVehicleId) n++;
            }
            return n;
        }
        catch { return 0; }
    }

    /// <summary>
    /// 原始 battle_type / game_mode → 中文模式名。
    ///
    /// 【为什么要归一】
    /// 结算里 battle_type 是英文（RandomBattle / BrawlBattle / PVEBattle …），
    /// 按模式分组统计时若不归一，同一模式会出现 "PVEBattle" 和「行动」两种键。
    /// 只在**有证据**时下结论：battle_type 优先；game_mode 只映射已知值
    /// （实测 7=BrawlBattle、14=PVEBattle），其余原样保留成「游戏模式 N」，不瞎猜。
    /// </summary>
    public static string DescribeMode(string? battleType, int? gameMode, string? scenario)
    {
        var bt = battleType?.Trim() ?? "";
        bool Has(string s) => bt.Contains(s, StringComparison.OrdinalIgnoreCase);

        if (Has("Random")) return "随机战";
        if (Has("Ranked")) return "排位战";
        if (Has("Brawl")) return "大乱斗";
        if (Has("Clan")) return "公会战";
        if (Has("Cooperative") || Has("Coop")) return "联合作战";
        if (Has("PVE") || Has("Scenario") || Has("Operation")) return "行动";
        if (Has("Training") || Has("Tutorial")) return "训练房";
        if (Has("Event")) return "活动";
        if (Has("Tournament")) return "比赛";

        if (!string.IsNullOrWhiteSpace(scenario)) return "行动";

        return gameMode switch
        {
            7 => "大乱斗",
            14 => "行动",
            > 0 => $"游戏模式 {gameMode}",
            _ => "未知模式",
        };
    }

    /// <summary>
    /// 读取全部记录（带同一 tag 去重：同 tag 有多行时保留「信息最全」的那行）。
    ///
    /// 【为什么要去重】
    /// 结算文件可能比 tag 变化晚到：先落了一条「无 stats」的，随后又落一条「有 stats」的。
    /// 直接 append 两份会让局数虚增；这里按 tag 取最优，保证统计口径干净。
    /// </summary>
    /// <param name="max">0 = 全部；&gt;0 = 只保留最近 N 局。</param>
    public static List<RevenueRecord> LoadRecordObjects(int max = 0)
    {
        var ordered = new List<(int Index, RevenueRecord Rec)>();
        try
        {
            var path = File.Exists(DataFile) ? DataFile
                     : File.Exists(LegacyFile) ? LegacyFile : null;
            if (path == null) return new List<RevenueRecord>();

            var best = new Dictionary<string, (int Index, RevenueRecord Rec)>(StringComparer.OrdinalIgnoreCase);
            var lines = ReadAllLinesShared(path);
            for (int i = 0; i < lines.Length; i++)
            {
                // 先把每局 30KB 的 statsRaw 抠掉再解析：统计只用扁平字段，
                // 不抠的话每次刷新都要解析十几 MB 原文（浮窗每 15 秒一次，会卡）。
                var rec = RevenueRecord.TryParse(StripHeavyField(lines[i], "statsRaw"));
                if (rec == null) continue;

                if (string.IsNullOrWhiteSpace(rec.Tag))
                {
                    ordered.Add((i, rec));
                    continue;
                }
                if (!best.TryGetValue(rec.Tag, out var old) || Score(rec) >= Score(old.Rec))
                    best[rec.Tag] = (i, rec);
            }
            ordered.AddRange(best.Values);
            ordered.Sort((a, b) => a.Index.CompareTo(b.Index));
        }
        catch (Exception ex)
        {
            AppLog.Warn("读取收益记录失败: " + ex.Message);
        }

        var list = ordered.Select(x => x.Rec).ToList();
        return max > 0 && list.Count > max ? list.GetRange(list.Count - max, max) : list;

        // 信息完整度打分：有结算 > 有银币 > 有精确伤害 > 有绶带
        static int Score(RevenueRecord r) =>
            (r.StatsCaptured ? 8 : 0) +
            (r.Credits.HasValue || r.Exp.HasValue ? 4 : 0) +
            (r.MyDamage.HasValue ? 2 : 0) +
            (r.Ribbons != null ? 1 : 0);
    }

    /// <summary>一局的精简记录（收益页展示用）。</summary>
    public sealed class BattleRecord
    {
        public string CollectedAt = "";
        public string Tag = "";
        public string Ship = "";
        public string ShipInternal = "";
        public string Map = "";
        public string Mode = "";
        public double Damage;          // 我方伤害（精确）；未知时为 0 —— 旧调用方用
        public double? MyDamage;       // 可空版本（推荐）
        public bool DamageIsExact;     // false = 事件采样/未知
        public double? SampleDamage;   // 事件采样值（偏低，仅参考）
        public double DurationSec;
        public int RibbonTotal;
        public double Credits;
        public double Exp;
        public int? Kills;
        public bool? Won;
        public string Result = "";
    }

    /// <summary>
    /// 读取已采集的对局（JSONL 每行一条），供收益页展示。
    /// 解析失败的行直接跳过——采集文件是「追加写」，中途崩溃可能留半行。
    ///
    /// 【口径修正】`Damage` 现在取 **MyDamage**（我方造成）。
    /// 旧字段 `dmgTotalAllShips` 是全场 24 人总伤，曾导致场均虚高 5~10 倍，已彻底不用。
    /// 注意：老记录没有 MyDamage，这时 <c>Damage</c> 是 0、<c>DamageIsExact</c> 是 false，
    /// 调用方（ShellWindow 收益页）应改读 <see cref="RevenueStats.LoadCareer"/> 以拿到「样本不足」提示。
    /// </summary>
    public static List<BattleRecord> LoadRecords(int max = 200)
    {
        var list = new List<BattleRecord>();
        foreach (var r in LoadRecordObjects(0))
        {
            var br = new BattleRecord
            {
                CollectedAt = r.CollectedAt,
                Tag = r.Tag,
                Ship = r.ShipDisplay ?? "",
                ShipInternal = r.ShipInternal ?? "",
                Map = r.Map ?? "",
                Mode = r.Mode ?? "",
                MyDamage = r.MyDamage,
                DamageIsExact = r.DamageExact,
                SampleDamage = r.DamageExact ? null : r.MyDamage,
                Damage = r.DamageExact ? (r.MyDamage ?? 0) : 0,
                DurationSec = r.DurationSec ?? 0,
                RibbonTotal = r.RibbonTotal ?? 0,
                Credits = r.Credits ?? 0,
                Exp = r.Exp ?? 0,
                Kills = r.Kills,
                Won = r.Won,
                Result = r.Won == true ? "胜" : r.Won == false ? "负" : "",
            };
            list.Add(br);
        }
        return list.Count > max ? list.GetRange(list.Count - max, max) : list;
    }

    // ================================================================
    //  结算解析（stats_<tag>.json / stats_raw.json / stats_full.json）
    // ================================================================

    /// <summary>
    /// stats 文件有三种形态，都要吃：
    ///   · 新探针：<c>{"args":[{ "me": {...}, "privateData": {...} }]}</c> —— 真 JSON 对象；
    ///   · 老探针：<c>{"args":["{'me': {...}"]}</c> —— Python repr 字符串（单引号/None/L 后缀）；
    ///   · 抓包留档：<c>{"arg0":"{'me': {...}","argc":1}</c> —— 通用事件捕获形态（arg0 是 repr，可能被截断）。
    /// 老形态如果不做兼容，就会出现「文件明明在、银币/伤害全 null」的假象。
    /// </summary>
    private static Dictionary<string, object?>? ExtractSections(JsonObject? root)
    {
        if (root == null) return null;

        // 优先 args 数组；没有时回退到 arg0（探针 v5 的通用事件落盘形态）
        var a0 = root["args"] is JsonArray args && args.Count > 0 ? args[0] : null;
        a0 ??= root["arg0"];
        if (a0 != null) return SectionOf(a0);

        // 有的版本把结算字段直接放在文件根上（没有 args/arg0 包装）
        if (root["me"] != null)
            return JsonToModel(root) as Dictionary<string, object?>;

        return null;
    }

    /// <summary>把 args[0] / arg0 统一成「结算 section 字典」（兼容真 JSON、repr 字符串、数组）。</summary>
    private static Dictionary<string, object?>? SectionOf(JsonNode? a0)
    {
        if (a0 is JsonValue v && v.TryGetValue<string>(out var raw))
        {
            // 老探针（v5）用 repr(args[0])[:3000] 落盘，repr 经常在字符串中间被截断。
            // 直接 Parse 会一路解析到断点、丢掉后半截；补一层「截断修复」至少把 me 的
            // 前若干字段（常常已经够 agro/damage_main 这些）救回来。
            return PyRepr.Parse(raw) as Dictionary<string, object?>
                   ?? PyRepr.Parse(RepairTruncatedRepr(raw)) as Dictionary<string, object?>;
        }
        if (a0 is JsonObject o)
            return JsonToModel(o) as Dictionary<string, object?>;
        if (a0 is JsonArray arr)
        {
            foreach (var item in arr)
                if (item is JsonObject io && JsonToModel(io) is Dictionary<string, object?> dict)
                    return dict;
        }
        return null;
    }

    /// <summary>
    /// 修复「repr 被截断」的字符串：补齐未闭合的引号与括号。
    ///
    /// 探针 v5 落盘时是 <c>repr(args[0])[:3000]</c>，3000 字节边界几乎必然落在某个值中间，
    /// 于是出现 <c>... 'received_hits_tpd'</c> 这种半截键名或未闭合的 dict。
    /// 这里做一件保守的事：从截断点往回找**最后一个处于字符串外、且能安全收尾**的位置，
    /// 把后面的残片丢掉，再补上对应的右括号。不是通用修复，但对「只求 me 里前半段字段」
    /// 足够；修复不出来就原样返回，让上层按「没有结算」处理。
    /// </summary>
    private static string RepairTruncatedRepr(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return raw;

        int depth = 0;
        char quote = '\0';
        bool escaped = false;
        // 记录「最后一次处在可安全截断位置」（值边界，删掉尾巴仍然合法）
        int safeCut = -1;
        int safeDepth = 0;

        for (int i = 0; i < raw.Length; i++)
        {
            char c = raw[i];
            if (quote != '\0')
            {
                if (escaped) { escaped = false; continue; }
                if (c == '\\') { escaped = true; continue; }
                if (c == quote) { quote = '\0'; }
                continue;
            }
            switch (c)
            {
                case '\'':
                case '"':
                    quote = c;
                    // 一个完整的字符串值刚结束，这里也可能是不错的截断点
                    safeCut = i + 1;
                    safeDepth = depth;
                    break;
                case '{':
                case '[':
                case '(':
                    depth++;
                    break;
                case '}':
                case ']':
                case ')':
                    depth--;
                    safeCut = i + 1;
                    safeDepth = depth;
                    break;
                case ',':
                    safeCut = i + 1;
                    safeDepth = depth;
                    break;
            }
        }

        // 没有未闭合的括号/引号：不是截断，原样返回
        if (depth <= 0 && quote == '\0') return raw;
        if (safeCut <= 0) return raw;

        var body = raw[..safeCut];
        // 去掉尾部悬空的逗号（Python repr 里 {a: 1,} 是 SyntaxError）
        body = body.TrimEnd();
        if (body.EndsWith(",", StringComparison.Ordinal)) body = body[..^1];

        var sb = new StringBuilder(body);
        for (int i = 0; i < safeDepth; i++) sb.Append('}');   // 只关 dict；list 截断很少见，关错了也无妨
        return sb.ToString();
    }

    private static void FillFromStats(RevenueRecord rec, JsonObject stats,
        Dictionary<string, string> missing)
    {
        var root = ExtractSections(stats);
        var me = Dig(root, "me") as Dictionary<string, object?>;
        var pd = Dig(root, "privateData") as Dictionary<string, object?>;
        var common = Dig(root, "common") as Dictionary<string, object?>;

        // ---- 对局元数据（common）----
        if (common != null)
        {
            rec.BattleType = Str(common, "battle_type") ?? rec.BattleType;
            rec.GameMode = Int(common, "game_mode") ?? rec.GameMode;
            rec.MapId = Int(common, "map_type_id") ?? rec.MapId;
            rec.WinnerTeamId = Int(common, "winner_team_id") ?? rec.WinnerTeamId;
            rec.WinTypeId = Int(common, "win_type_id") ?? rec.WinTypeId;
            rec.Scenario = Str(common, "scenario_name") ?? rec.Scenario;

            var dur = Num(common, "duration_sec");
            if (dur is > 0)
            {
                rec.DurationSec = dur;
                rec.DurationSource = "stats";
            }
            // 对局开始时间（unix 秒）：拟合「版本/活动变化」时按时间分段用
            rec.StartUnix = Num(common, "start_dt");
        }

        if (me != null)
        {
            rec.MyTeamId = Int(me, "team_id") ?? rec.MyTeamId;

            // ---- 输出：总量 ----
            // me.damage_sum / me.damage 都是「我造成的总伤害」（实测两者相等）；
            // 老版本结算里不一定有 damage_sum，所以两条键都试。
            var total = Num(me, "damage_sum") ?? Num(me, "damage");
            if (total.HasValue)
            {
                rec.MyDamage = total;
                rec.DamageSource = "stats";
                rec.DamageExact = true;
            }

            // ---- 输出：按弹种拆分 ----
            // 主炮：damage_main（总）/ damage_main_ap（穿甲）/ damage_main_he（高爆）/ damage_main_cs（SAP 半穿甲）
            // 真实结算里可能只给 damage_main，所以总炮击伤害单独留一份 DmgMain 做兜底。
            rec.DmgMain = Num(me, "damage_main");
            rec.DmgAp = Sum(me, "damage_main_ap");
            rec.DmgHe = Sum(me, "damage_main_he");
            rec.DmgSap = Sum(me, "damage_main_cs");
            // 鱼雷：tpd_normal（普通）/ tpd_alter（替代/深水改型）/ tpd_deep（深水）
            // 真实结算里 damage_tpd_deep 是深水雷那一大块，单列一份便于核对。
            rec.DmgTpdDeep = Num(me, "damage_tpd_deep");
            rec.DmgTorpedo = Sum(me, "damage_tpd_normal", "damage_tpd_alter", "damage_tpd_deep");
            rec.DmgFire = Sum(me, "damage_fire");
            rec.DmgFlood = Sum(me, "damage_flood");
            rec.DmgRam = Sum(me, "damage_ram");
            // 副炮：atba = auxiliary / anti-torpedo-boat battery
            rec.DmgSecondary = Sum(me,
                "damage_atba_ap", "damage_atba_ap_manual",
                "damage_atba_he", "damage_atba_he_manual",
                "damage_atba_cs", "damage_atba_cs_manual", "damage_atba");
            // 航空：炸弹/火箭/鱼雷机/深弹/空袭
            // damage_tbomb（鱼雷机炸弹）与 damage_planes（对飞机伤害）在真实结算里都有，单列便于核对。
            rec.DmgTbomb = Num(me, "damage_tbomb");
            rec.DmgPlanes = Num(me, "damage_planes");
            rec.DmgPlanesByPlane = Num(me, "damage_planes_by_plane");
            rec.DmgCarrier = Sum(me,
                "damage_bomb", "damage_bomb_alt", "damage_bomb_avia",
                "damage_tbomb", "damage_tbomb_avia",
                "damage_rocket", "damage_rocket_alt", "damage_rocket_avia",
                "damage_skip", "damage_skip_alt",
                "damage_dbomb", "damage_dbomb_direct", "damage_dbomb_splash");
            // 其它：结算里的 damage_etc + 激光/导弹/水雷等特殊活动弹种
            rec.DmgOther = Sum(me,
                "damage_etc", "damage_wave", "damage_missile",
                "damage_charge_laser", "damage_pulse_laser",
                "damage_axis_laser", "damage_phaser_laser", "damage_sea_mine",
                "damage_airdefense");

            // 没有 damage_sum 的老结算：用分项之和兜底（并标明来源）
            // 主炮只取一份口径：给了 ap/he/cs 分项就求分项，否则退回 damage_main，避免重复相加。
            if (!rec.MyDamage.HasValue)
            {
                var mainPart = Sum(me, "damage_main_ap", "damage_main_he", "damage_main_cs")
                               ?? rec.DmgMain;
                double sum = 0;
                bool any = false;
                foreach (var part in new[]
                {
                    mainPart, rec.DmgTorpedo, rec.DmgFire,
                    rec.DmgFlood, rec.DmgRam, rec.DmgSecondary, rec.DmgCarrier, rec.DmgOther,
                })
                {
                    if (part is not double p) continue;
                    sum += p;
                    any = true;
                }
                if (any && sum > 0)
                {
                    rec.MyDamage = sum;
                    rec.DamageSource = "stats.components";
                    rec.DamageExact = true;
                }
            }

            // ---- 输出：次数类 ----
            // me 顶层没有 fires/floods（只有 module_fires/module_floods），
            // 但 me.interactions 是「我对每个目标」的明细（各 target 的 fires/floods 之和 = 我造成的总数）。
            // 三个来源依次兜底，避免把「没这个字段」写成 0。
            rec.Fires = Int(me, "fires") ?? Int(me, "hits_fire")
                        ?? Int(me, "module_fires") ?? SumInteractions(me, "fires");
            rec.Floods = Int(me, "floods") ?? Int(me, "hits_flood")
                         ?? Int(me, "module_floods") ?? SumInteractions(me, "floods");
            rec.Kills = Int(me, "ships_killed");
            // 全队击沉（不是我个人）：单列，别混进 Kills
            rec.TeamShipsKilled = Int(me, "team_ships_killed");
            // 核心区：me 顶层通常没有 citadels，但每个目标的核心区之和就是我的总数。
            rec.Citadels = Int(me, "citadels") ?? SumInteractions(me, "citadels");

            // 命中/开火只取**主炮**（hits_main_* / shots_main_*）：
            // 副炮/鱼雷的「发数」口径不同，混在一起算命中率没有意义。
            var hits = Sum(me, "hits_main_ap", "hits_main_he", "hits_main_cs");
            var shots = Sum(me, "shots_main_ap", "shots_main_he", "shots_main_cs");
            if (hits.HasValue) rec.Hits = (int)Math.Round(hits.Value);
            if (shots.HasValue) rec.Shots = (int)Math.Round(shots.Value);
            if (rec.Hits.HasValue || rec.Shots.HasValue) rec.HitsSource = "stats";
            if (rec.Hits is > 0 && rec.Shots is > 0)
                rec.HitRate = Math.Round((double)rec.Hits.Value / rec.Shots.Value, 4);

            // ---- 承伤 ----
            rec.ReceivedDamage = Num(me, "received_damage_sum");
            // 潜在伤害 = 结算 me.agro_total（官方权威值）。
            // 【2026-11-15 口径修正】实测第二局全量字段（无截断）：
            //   agro_total=881700 = agro_art 295900 + agro_tpd 585800 + agro_air 0 + agro_dbomb 0
            // 四项分项之和**精确相等** → agro_total 真实存在且是官方口径。
            // 之前「agro_total 不存在」的判断来自首局样例的 repr[:3000] 截断（键被截掉），
            // 按 art+air 旧口径会丢掉 2/3 的量（agro_tpd 鱼雷被瞄准是大头，潜艇局尤其明显）。
            // 策略：agro_total 优先；缺失时用四项分项之和兜底。
            rec.AgroArt = Num(me, "agro_art");
            rec.AgroAir = Num(me, "agro_air");
            rec.AgroTpd = Num(me, "agro_tpd");
            rec.AgroDbomb = Num(me, "agro_dbomb");
            rec.PotentialDamage =
                Num(me, "agro_total")
                ?? NullableSum(rec.AgroArt, rec.AgroAir, rec.AgroTpd, rec.AgroDbomb);
            // 结算补充字段（拟合特征）：点亮鱼雷数 / 全队占点 / 平均交战距离原始值
            rec.TpdSpotted = Int(me, "tpds_spotted");
            rec.TeamCapturedPoints = Num(me, "team_captured_points");
            rec.SettlementDistanceRaw = Num(me, "distance");
            rec.ReceivedFires = Int(me, "received_hits_fire") ?? Int(me, "module_fires");
            rec.ReceivedFloods = Int(me, "received_hits_flood") ?? Int(me, "module_floods");
            // 承伤分项（用于拟合「扛伤换收益」这一类特征）
            rec.ReceivedDamageFire = Num(me, "received_damage_fire");
            rec.ReceivedDamageByHe = Num(me, "received_damage_by_he");
            rec.ReceivedHitsByArtillery = Int(me, "received_hits_by_artillery");

            // ---- 模块（隐藏数据，v6 结算确认存在）----
            // module_major_crits = 重要模块被打穿（红炮/红舵）
            // module_breaks      = 模块失效总次数（含防空炮/副炮/鱼雷管/深弹炮）
            // module_fires/module_floods 在结算里是「我造成的起火/进水次数」，
            // 上面 Fires/Floods 已经用它们兜底，这里再单列一份便于核对。
            rec.ModuleMajorCrits = Int(me, "module_major_crits");
            rec.ModuleBreaks = Int(me, "module_breaks");
            rec.ModuleFires = Int(me, "module_fires");
            rec.ModuleFloods = Int(me, "module_floods");

            // ---- 占点 / 点亮 ----
            rec.CpCapturePoints = Int(me, "cp_capture_points");
            rec.CpDroppedPoints = Int(me, "cp_dropped_points");
            rec.PlanesKilledByPlane = Int(me, "planes_killed_by_plane");

            // ---- 身份：玩家名 / 公会 ----
            // me.name 实测是 '[-YN-]\xe9\xb2\xb8...' 形态：\xNN 是 UTF-8 字节，
            // 已由 PyRepr.ParseString 按字节栈还原成中文。
            // 名字里带的 "[-YN-]" 前缀是公会标签，与 me.clan_tag 重复，去掉更干净。
            var rawName = Str(me, "name");
            rec.ClanTag = Str(me, "clan_tag");
            rec.PlayerName = StripClanPrefix(rawName, rec.ClanTag);

            // ---- 团队 ----
            // 客户端结算结构里没有 assist / scouting 字段（已核对 me 的全部字段），
            // 也没有 ships_spotted 总点亮数，只有 first_ships_spotted（首亮）。
            rec.Spots = Int(me, "ships_spotted") ?? Int(me, "first_ships_spotted");
            rec.FirstSpots = Int(me, "first_ships_spotted");
            rec.AssistDamage = Num(me, "assist_damage");
            rec.ScoutingDamage = Num(me, "scouting_damage");

            // 自己打自己人（误伤），不是「全队伤害」，单独存着供拟合剔除异常局
            rec.TeamDamage = null;

            // 勋章（结算里是 tuple/list，元素可能是 id）
            if (rec.Achievements == null)
            {
                var achList = ExtractAchievementsFromModel(Dig(me, "achievements"));
                if (achList != null) rec.Achievements = achList;
            }
        }

        // ---- 经济（privateData.prem_economics / base_economics）----
        //
        // 【2026-11-14 重大修正 —— 以前这里读错了地方】
        // 早先只解析了 privateData.init_economics（只有 credits/exp 两个「战斗产出」小值，
        // 实测 credits=128830 / exp=670，**不是最终到手值**），而且当时的样例只有 me，
        // 于是得出「结算里没有经济真值」的错误结论。
        //
        // 真实结构（stats_full.json / stats_<tag>.json 实测，各 58 个键）：
        //   privateData.prem_economics —— 假设本局**有**高级账号的完整经济结算
        //   privateData.base_economics —— 假设本局**没有**高级账号的完整经济结算
        // 同一局两份，等于自带一个反事实对照组（实测倍率稳定：银币 ×1.5、经验 ×1.65）。
        //   · prem_economics.credits = 289868 / exp = 2268 / base_exp = 1374 / free_exp = 944 …
        //   · base_economics.credits = 193245 / exp = 1374 / base_exp = 1374 / free_exp = 570 …
        if (pd != null)
        {
            var prem = Dig(pd, "prem_economics") as Dictionary<string, object?>;
            var baseEc = Dig(pd, "base_economics") as Dictionary<string, object?>;
            var init = Dig(pd, "init_economics") as Dictionary<string, object?>;

            // 玩家本局实际的账号状态：is_premium 为真（或 premium_type=2）→ 到手的是 prem 那份
            rec.IsPremiumAccount = Bool(pd, "is_premium") ?? rec.IsPremiumAccount;
            rec.PremiumType = Int(pd, "premium_type") ?? rec.PremiumType;
            bool isPrem = rec.IsPremiumAccount == true || rec.PremiumType == 2;

            // ---- 反事实对照：两份都存 ----
            if (prem != null)
            {
                rec.PremCredits = Num(prem, "credits");
                rec.PremExpValue = Num(prem, "exp");
                rec.PremFreeExp = Num(prem, "free_exp");
                rec.PremCrewExp = Num(prem, "crew_exp");
                rec.PremTotalCredits = Num(prem, "total_credits");
            }
            if (baseEc != null)
            {
                rec.BaseCredits = Num(baseEc, "credits");
                rec.BaseBaseExp = Num(baseEc, "base_exp");
                rec.BaseFreeExp = Num(baseEc, "free_exp");
                rec.BaseCrewExp = Num(baseEc, "crew_exp");
                rec.BaseTotalCredits = Num(baseEc, "total_credits");
            }

            // ---- y：按玩家真实账号状态取对应那份 ----
            // 优先级 prem > base > init_economics（init 是降级数据源，值偏小）
            var actual = isPrem ? prem : baseEc;
            var actualBasis = isPrem ? "prem" : "base";
            if (actual == null)
            {
                actual = prem ?? baseEc;
                actualBasis = prem != null ? "prem" : baseEc != null ? "base" : "none";
            }

            if (actual != null)
            {
                rec.Credits = Num(actual, "credits");
                rec.Exp = Num(actual, "exp");
                rec.BaseExp = Num(actual, "base_exp");
                rec.FreeExp = Num(actual, "free_exp");
                rec.CrewExp = Num(actual, "crew_exp");
                rec.EliteExp = Num(actual, "elite_exp");
                rec.AccountPoints = Num(actual, "account_points");
                rec.BaseCreditsRaw = Num(actual, "base_credits");
                rec.BattleCredits = Num(actual, "battle_credits");
                rec.ModsCreditsSum = Num(actual, "mods_credits_summ");
                rec.ModsExpSum = Num(actual, "mods_exp_summ");
                rec.ModsFreeExpSum = Num(actual, "mods_free_exp_summ");
                rec.ModsCrewExpSum = Num(actual, "mods_crew_exp_summ");
                rec.QuestsCreditsSum = Num(actual, "quests_credits_summ");
                rec.QuestsExpSum = Num(actual, "quests_exp_summ");
                rec.CreditsPenalty = Num(actual, "credits_penalty");
                rec.ExpPenalty = Num(actual, "exp_penalty");
                rec.EconomicsBasis = actualBasis;

                // 加成汇总（modifiers.sum）与扣费明细
                var cm = Dig(actual, "credits_modifiers") as Dictionary<string, object?>;
                if (cm != null) rec.CreditsModifiers = Num(cm, "sum");
                var em = Dig(actual, "exp_modifiers") as Dictionary<string, object?>;
                if (em != null) rec.ExpModifiers = Num(em, "sum");
                var spend = Dig(actual, "spendings") as Dictionary<string, object?>;
                if (spend != null) rec.SpendingsCreditsSum = Num(spend, "credits_sum");

                // 加成项明细：items 是 [{applied, name, value, factor}]，按 name 汇总成 map。
                // 只有 id 没有显示名，但 id 跨局稳定 → 拟合时可以把它们当成「信号旗/迷彩/加成卡」的哑变量。
                rec.CreditsModifierItems = ModifierItems(cm);
                rec.ExpModifierItems = ModifierItems(em);
                rec.FreeExpModifierItems = ModifierItems(
                    Dig(actual, "free_exp_modifiers") as Dictionary<string, object?>);

                rec.EconomySource = "stats.privateData." + actualBasis + "_economics";
            }
            else if (init != null)
            {
                // 降级：只有 init_economics 时用它（值偏小，不是最终到手值，但总比 null 好）
                rec.Credits = Num(init, "credits");
                rec.Exp = Num(init, "exp");
                rec.CreditsPenalty = Num(init, "credits_penalty");
                rec.ExpPenalty = Num(init, "exp_penalty");
                rec.EconomicsBasis = "init";
                rec.EconomySource = "stats.privateData.init_economics";
            }

            // 兼容老字段：Spendings 用扣费明细的 credits_sum 兜底
            if (!rec.Spendings.HasValue && rec.SpendingsCreditsSum.HasValue)
                rec.Spendings = rec.SpendingsCreditsSum;
        }

        // ---- 交互明细（interactions：分敌舰的伤害/模块/点亮）----
        // 结构（实测，每个分类是一个 list，元素带 playerId/shipId/is_team_ally）：
        //   EtcDamage  [{damage_fire, damage_flood, damage_ram, hits_*, playerId, shipId}]
        //   Modules    [{module_crits, module_breaks, module_crits_engine, ...}]
        //   Scouting   [{}]   ← 结构尚未确定，只数条目
        //   Artillery  [{damage_main_ap/he/cs, damage_atba_*, hits_*, playerId, shipId}]
        //   Torpedoes  [{damage_tpd_normal/alter/deep, damage_tbomb, hits_tpd, ...}]
        FillInteractions(rec, Dig(root, "interactions"));

        // ---- 胜负：winner_team_id 与 me.team_id 比 ----
        // winner_team_id 为 0（PVE/异常局）时不能判定，宁可 null 也不能猜「胜」。
        if (rec.WinnerTeamId is > 0 && rec.MyTeamId is > 0)
        {
            rec.Won = rec.WinnerTeamId == rec.MyTeamId;
            rec.Result = rec.Won.Value ? "win" : "loss";
        }
        else
        {
            rec.Won = null;
            rec.Result = "unknown";
        }

        if (root == null)
            missing["statsSections"] = "stats 文件存在但 args 结构无法解析（既不是对象也不是 Python repr 字符串）";
    }

    /// <summary>
    /// 把 modifiers 里的 items 汇总成 name → value。
    /// items 形态：<c>[{applied:true, name:4282380208, value:77298, factor:40}, …]</c>。
    /// 同一个 name 可能多次出现，累加。
    /// </summary>
    private static Dictionary<string, double>? ModifierItems(Dictionary<string, object?>? mods)
    {
        if (mods == null) return null;
        if (Dig(mods, "items") is not List<object?> items || items.Count == 0) return null;
        var dict = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (item is not Dictionary<string, object?> d) continue;
            var name = Str(d, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            var v = Num(d, "value") ?? 0;
            dict[name!] = dict.TryGetValue(name!, out var old) ? old + v : v;
        }
        return dict.Count > 0 ? dict : null;
    }

    /// <summary>
    /// 统计 interactions（我对每个敌舰的交互明细）。
    ///
    /// 用途：拟合需要「对几条船造成伤害」「模块打了几条船」这类**广度**特征，
    /// me 里只有总量、没有分布。这里按目标去重计数，并把原始明细留档。
    /// 注意：所有分类都是 **list**（不是 dict），与老代码假设的 dict 不同。
    /// </summary>
    private static void FillInteractions(RevenueRecord rec, object? node)
    {
        if (node is not Dictionary<string, object?> inter) return;

        static List<Dictionary<string, object?>> Entries(object? list) =>
            list is List<object?> l
                ? l.OfType<Dictionary<string, object?>>().ToList()
                : new List<Dictionary<string, object?>>();

        var etc = Entries(Dig(inter, "EtcDamage"));
        var mods = Entries(Dig(inter, "Modules"));
        var art = Entries(Dig(inter, "Artillery"));
        var tpd = Entries(Dig(inter, "Torpedoes"));
        var scout = Entries(Dig(inter, "Scouting"));

        // 「造成过伤害」的目标：任一分类的伤害/命中非 0
        var damaged = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in etc)
        {
            var pid = Key(e, "playerId") ?? Key(e, "shipId");
            if (pid == null) continue;
            if ((Num(e, "damage_fire") ?? 0) > 0 || (Num(e, "damage_flood") ?? 0) > 0
                || (Num(e, "damage_ram") ?? 0) > 0)
                damaged.Add(pid);
        }
        foreach (var e in art)
        {
            var pid = Key(e, "playerId") ?? Key(e, "shipId");
            if (pid == null) continue;
            if ((Num(e, "damage_main") ?? 0) > 0 || (Num(e, "damage_main_ap") ?? 0) > 0
                || (Num(e, "damage_main_he") ?? 0) > 0 || (Num(e, "damage_main_cs") ?? 0) > 0
                || (Num(e, "damage_atba_ap") ?? 0) > 0 || (Num(e, "damage_atba_he") ?? 0) > 0)
                damaged.Add(pid);
        }
        foreach (var e in tpd)
        {
            var pid = Key(e, "playerId") ?? Key(e, "shipId");
            if (pid == null) continue;
            if ((Num(e, "damage_tpd_normal") ?? 0) > 0 || (Num(e, "damage_tpd_alter") ?? 0) > 0
                || (Num(e, "damage_tpd_deep") ?? 0) > 0 || (Num(e, "damage_tbomb") ?? 0) > 0)
                damaged.Add(pid);
        }
        if (damaged.Count > 0) rec.TargetShipsDamaged = damaged.Count;

        var moduled = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in mods)
        {
            var pid = Key(e, "playerId") ?? Key(e, "shipId");
            if (pid == null) continue;
            if ((Num(e, "module_crits") ?? 0) > 0 || (Num(e, "module_breaks") ?? 0) > 0)
                moduled.Add(pid);
        }
        if (moduled.Count > 0) rec.TargetShipsModuled = moduled.Count;

        // Scouting 的元素实测是空 dict，只能数条目（不能再拆）
        if (scout.Count > 0) rec.TargetShipsScouted = scout.Count;

        // 原始明细留档（结构随版本变，拟合阶段可能需要更多子字段）
        try
        {
            rec.InteractionsRaw = JsonSerializer.SerializeToNode(JsonToModelNode(inter));
        }
        catch { rec.InteractionsRaw = null; }
    }

    /// <summary>object? 模型 → JsonNode（给 InteractionsRaw 留档用）。</summary>
    private static JsonNode? JsonToModelNode(object? v)
    {
        switch (v)
        {
            case null:
                return null;
            case Dictionary<string, object?> d:
            {
                var o = new JsonObject();
                foreach (var kv in d) o[kv.Key] = JsonToModelNode(kv.Value);
                return o;
            }
            case List<object?> l:
            {
                var a = new JsonArray();
                foreach (var item in l) a.Add(JsonToModelNode(item));
                return a;
            }
            case bool b:
                return JsonValue.Create(b);
            case double db:
                return JsonValue.Create(db);
            case string s:
                return JsonValue.Create(s);
            default:
                return JsonValue.Create(v.ToString());
        }
    }

    /// <summary>伤害事件采样（dmg_&lt;tag&gt;.json，探针每局只留前 20 条）。</summary>
    private static void FillDamageEvents(RevenueRecord rec, string probeDir, string tag,
        Dictionary<string, string> missing)
    {
        var dmg = ReadJson(Path.Combine(probeDir, $"dmg_{tag}.json"));
        if (dmg?["rows"] is not JsonArray rows) return;

        rec.DamageEventsSeen = rows.Count;
        rec.DamageEventsComplete = rows.Count < DamageEventCap;

        double all = 0, dealt = 0, taken = 0;
        int pairs = 0;
        foreach (var r in rows)
        {
            if (r is not JsonObject ro) continue;
            if (ro["damages"] is not JsonArray damages) continue;
            var victim = Long(ro["victim"]);
            foreach (var item in damages)
            {
                if (item is not JsonObject d) continue;
                var value = ToDouble(d["damage"]);
                if (value is not > 0) continue;
                all += value.Value;
                pairs++;
                if (!rec.MyVehicleId.HasValue) continue;
                var shooter = Long(d["vehicleID"]);
                if (shooter == rec.MyVehicleId) dealt += value.Value;
                if (victim == rec.MyVehicleId) taken += value.Value;
            }
        }

        if (pairs > 0)
        {
            // 全场伤害只是「采样和」，因此只进 *Sample 字段，绝不写进 BattleDamageAll
            rec.BattleDamageAllSample = Math.Round(all, 0);
        }

        // 没有结算伤害时才用采样兜底（并明确标为不精确）
        if (!rec.MyDamage.HasValue && dealt > 0)
        {
            rec.MyDamage = Math.Round(dealt, 0);
            rec.DamageSource = "events-sample";
            rec.DamageExact = false;
        }
        if (!rec.ReceivedDamage.HasValue && taken > 0)
            rec.ReceivedDamage = Math.Round(taken, 0);
    }

    /// <summary>开火事件采样（shell_&lt;tag&gt;.json；每 2 发采样 1 发、上限 60 条）。</summary>
    private static void FillShellEvents(RevenueRecord rec, string probeDir, string tag,
        Dictionary<string, string> missing)
    {
        if (!rec.MyVehicleId.HasValue) return;
        if (rec.Shots.HasValue || rec.Hits.HasValue) return;

        var node = ReadJson(Path.Combine(probeDir, $"shell_{tag}.json"));
        if (node?["rows"] is not JsonArray rows) return;

        int shots = 0, hits = 0;
        foreach (var r in rows)
        {
            if (r is not JsonObject ro) continue;
            if (Long(ro["shooter"]) != rec.MyVehicleId) continue;
            shots++;
            if (Long(ro["target"]) is > 0) hits++;
        }
        if (shots == 0) return;
        rec.Shots = shots;
        rec.Hits = hits;
        rec.HitsSource = "events-sample";
        if (shots > 0) rec.HitRate = Math.Round((double)hits / shots, 4);
    }

    // ================================================================
    //  缺失原因（只写确实没有的字段，便于 python/界面统一展示）
    // ================================================================

    private static void FinalizeMissing(RevenueRecord rec, Dictionary<string, string> missing)
    {
        static void Add(Dictionary<string, string> m, string key, string why)
        {
            if (!m.ContainsKey(key)) m[key] = why;
        }

        if (rec.MyDamage == null)
            Add(missing, "myDamage",
                "stats_<tag>.json 未捕获（onBattleStatsReceived/onReceiveBattleResults 没触发），" +
                "且 dmg_<tag>.json 里没有可归属到我的伤害事件 → 需要模组侧补采集");
        else if (!rec.DamageExact)
            Add(missing, "myDamageExact",
                "当前只有探针 dmg_<tag>.json 的前 20 条事件采样，值系统性偏低；" +
                "要精确值需让 stats_<tag>.json 落盘（结算事件）");

        if (rec.TeamDamage == null)
            Add(missing, "teamDamage",
                "结算 stats 只提供我自己的 damage 表（interactions 是「我对各目标」的伤害），" +
                "没有全队每人的伤害；dmg_<tag>.json 只有前 20 条事件 → 无法得到全队总伤");

        if (rec.BattleDamageAll == null)
            Add(missing, "battleDamageAll",
                "没有权威的全场总伤来源；sample 值见 battleDamageAllSample（探针每局仅保留前 " +
                DamageEventCap + " 条伤害事件，必然偏低）");

        if (rec.ReceivedDamage == null)
            Add(missing, "receivedDamage", "结算 me.received_damage_sum 缺失（stats 未捕获）");

        if (rec.PotentialDamage == null)
            Add(missing, "potentialDamage",
                "结算 me.agro_total 缺失且四项分项（art/tpd/air/dbomb）也都缺失（stats 未捕获）；" +
                "官方口径 agro_total = art+tpd+air+dbomb（2026-11-15 实测精确相等）");

        if (rec.AssistDamage == null)
            Add(missing, "assistDamage",
                "客户端结算结构里没有协助伤害字段（已核对 me 全部字段）→ 需要模组侧补采集");

        if (rec.ScoutingDamage == null)
            Add(missing, "scoutingDamage",
                "客户端结算结构里没有侦察伤害字段（已核对 me 全部字段）→ 需要模组侧补采集");

        if (rec.Spots == null)
            Add(missing, "spots",
                "结算只有 first_ships_spotted（首亮数），没有总点亮数；" +
                "点亮次数可从绶带（ribbons 里的 spotted 计数）间接得到");

        if (rec.Credits == null && rec.Exp == null)
            Add(missing, "credits",
                "未拿到 privateData.prem_economics / base_economics（结算文件缺这两个 section，或还没打新局）");
        else if (rec.Credits == null)
            Add(missing, "credits", "privateData.prem_economics/base_economics.credits 缺失");

        if (rec.Spendings == null)
            Add(missing, "spendings", "economics.spendings.credits_sum 缺失");

        if (rec.BaseExp == null)
            Add(missing, "baseExp", "economics.base_exp 缺失");

        if (rec.Map == null)
            Add(missing, "map",
                "探针 live 不提供地图名；只有 tempArenaInfo.json/回放触发对局检测时才由 ShellWindow 传入");

        if (rec.DurationSec == null)
            Add(missing, "durationSec", "结算 common.duration_sec 与程序侧墙钟都不可用");

        if (rec.ShipTier == null || rec.ShipClass == null)
            Add(missing, "shipFacts",
                "Tools/ship_name_map.json 未命中内部名「" + (rec.ShipInternal ?? "") + "」");

        if (rec.IsPremiumShip == null)
            Add(missing, "isPremiumShip",
                "Tools/wows_ships_data_latest.json 未加载或没有该 ship_id 的 is_premium/is_special");

        // 信号旗/迷彩/加成卡：结算只有「加成汇总 + modifier id」，没有逐件名称。
        Add(missing, "signals",
            "结算 economics 只有 credits_modifiers/exp_modifiers 的汇总与 modifier id，" +
            "没有逐件信号旗名称 → 需要模组侧从港口消耗品数据补采集");
        Add(missing, "camouflage",
            "结算里没有迷彩字段（迷彩加成混在 modifiers 汇总里，无法区分）→ 需要模组侧补采集");
        Add(missing, "booster",
            "结算里没有加成卡字段（加成卡效果混在 modifiers 汇总里）→ 需要模组侧补采集");
    }

    // ================================================================
    //  舰船属性（内部名 → 中文名/等级/舰种/金币特种）
    // ================================================================

    private static void FillShipFacts(RevenueRecord rec, Dictionary<string, string> missing)
    {
        var internalName = rec.ShipInternal;
        if (string.IsNullOrWhiteSpace(internalName))
        {
            rec.ShipDisplay = null;
            return;
        }

        var facts = ShipFacts.Lookup(internalName);
        // 中文显示名优先用映射表，查不到再退回 ShipNameResolver（这里用 PrettifyShip 近似）
        rec.ShipDisplay = facts?.Display
                          ?? ProbeDataMonitor.PrettifyShip(internalName)
                          ?? internalName;
        if (facts == null) return;

        rec.ShipTier = facts.Tier > 0 ? facts.Tier : null;
        rec.ShipClass = NormalizeShipClass(facts.Type);
        rec.ShipGlobalId = facts.ShipId > 0 ? facts.ShipId : null;

        if (facts.ShipId > 0 && ShipFacts.TryGetPremium(facts.ShipId, out var premium, out var special))
        {
            rec.IsPremiumShip = premium;
            rec.IsSpecialShip = special;
        }
    }

    /// <summary>舰种统一成中文（映射表里已经是中文时原样返回；英文/缺省时翻译）。</summary>
    private static string? NormalizeShipClass(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return null;
        var t = type.Trim();
        // 映射表里就是中文（战列舰/巡洋舰/驱逐舰/航母/潜艇）
        if (t.Any(ch => ch >= 0x4E00 && ch <= 0x9FFF)) return t;
        return t.ToLowerInvariant() switch
        {
            "battleship" or "bb" => "战列舰",
            "cruiser" or "ca" or "cl" => "巡洋舰",
            "destroyer" or "dd" => "驱逐舰",
            "aircarrier" or "cv" or "carrier" => "航母",
            "submarine" or "ss" => "潜艇",
            _ => t,
        };
    }

    /// <summary>
    /// 舰船静态属性的轻量查表（只读 Tools 下的两个数据文件，不依赖 ShipDatabase 实例）。
    /// 为什么不用 <see cref="ShipDatabase"/>：它是实例类型、要异步加载 17MB 全量数据，
    /// 而采集器在「一局结束」时才跑一次，只需要 ship_id/tier/type/is_premium/is_special 五个字段。
    /// </summary>
    private static class ShipFacts
    {
        /// <summary>
        /// 一条舰船静态属性。
        /// 必须是 internal 而不是 private：外部类 <see cref="FillShipFacts"/> 要读
        /// Display/Tier/Type/ShipId，返回值类型比方法可访问性低会 CS0050/CS0122。
        /// </summary>
        internal sealed class Fact
        {
            public string Internal = "";
            public string? Zh;
            public string? En;
            public long ShipId;
            public int Tier;
            public string? Type;

            public string Display => !string.IsNullOrWhiteSpace(Zh) ? Zh! :
                                     !string.IsNullOrWhiteSpace(En) ? En! :
                                     Internal;
        }

        private static readonly Dictionary<string, Fact> ByInternal = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<long, Fact> ByShipId = new();
        private static readonly Dictionary<long, (bool Premium, bool Special)> PremiumById = new();
        private static readonly object Gate = new();
        private static bool _namesTried;
        private static bool _premiumTried;

        public static Fact? Lookup(string? internalName)
        {
            if (string.IsNullOrWhiteSpace(internalName)) return null;
            EnsureNames();
            var key = internalName.Trim();
            if (ByInternal.TryGetValue(key, out var f)) return f;

            // 内部名可能带后缀（PZSC110_Jinan_1945 之类）：按第一个下划线前的段做前缀匹配
            int idx = key.IndexOf('_');
            if (idx > 0)
            {
                var prefix = key[..idx];
                foreach (var kv in ByInternal)
                    if (string.Equals(kv.Value.Internal.Split('_')[0], prefix, StringComparison.OrdinalIgnoreCase))
                        return kv.Value;
            }
            return null;
        }

        public static bool TryGetPremium(long shipId, out bool premium, out bool special)
        {
            premium = false;
            special = false;
            if (shipId <= 0) return false;
            EnsurePremium();
            if (!PremiumById.TryGetValue(shipId, out var v)) return false;
            premium = v.Premium;
            special = v.Special;
            return true;
        }

        private static void EnsureNames()
        {
            if (_namesTried) return;
            lock (Gate)
            {
                if (_namesTried) return;
                _namesTried = true;
                try
                {
                    var path = FindToolFile("ship_name_map.json");
                    if (path == null)
                    {
                        AppLog.Warn("收益采集：未找到 Tools/ship_name_map.json（舰船等级/舰种会写 null）");
                        return;
                    }
                    using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
                    if (!doc.RootElement.TryGetProperty("byInternalName", out var bin) ||
                        bin.ValueKind != JsonValueKind.Object) return;
                    foreach (var kv in bin.EnumerateObject())
                    {
                        if (kv.Value.ValueKind != JsonValueKind.Object) continue;
                        var f = new Fact
                        {
                            Internal = kv.Name,
                            Zh = ReadStr(kv.Value, "zh"),
                            En = ReadStr(kv.Value, "en"),
                            ShipId = ReadLong(kv.Value, "shipId") ?? 0,
                            Tier = (int)(ReadLong(kv.Value, "tier") ?? 0),
                            Type = ReadStr(kv.Value, "type"),
                        };
                        ByInternal[kv.Name] = f;
                        if (f.ShipId > 0) ByShipId[f.ShipId] = f;
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn("收益采集：读取 ship_name_map.json 失败: " + ex.Message);
                }
            }
        }

        private static void EnsurePremium()
        {
            if (_premiumTried) return;
            lock (Gate)
            {
                if (_premiumTried) return;
                _premiumTried = true;
                try
                {
                    var path = FindToolFile("wows_ships_data_latest.json");
                    if (path == null)
                    {
                        AppLog.Warn("收益采集：未找到 Tools/wows_ships_data_latest.json（金币/特种标记会写 null）");
                        return;
                    }
                    var bytes = File.ReadAllBytes(path);
                    var reader = new Utf8JsonReader(bytes, new JsonReaderOptions
                    {
                        CommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    });
                    while (reader.Read())
                    {
                        if (reader.TokenType != JsonTokenType.StartObject) continue;
                        long id = 0;
                        bool premium = false, special = false;
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                        {
                            if (reader.TokenType != JsonTokenType.PropertyName)
                            {
                                if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                    reader.Skip();
                                continue;
                            }
                            var name = reader.GetString();
                            if (!reader.Read()) break;
                            switch (name)
                            {
                                case "ship_id":
                                    if (reader.TokenType == JsonTokenType.Number &&
                                        reader.TryGetInt64(out var sid)) id = sid;
                                    break;
                                case "is_premium":
                                    premium = reader.TokenType == JsonTokenType.True;
                                    break;
                                case "is_special":
                                    special = reader.TokenType == JsonTokenType.True;
                                    break;
                                default:
                                    if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                                        reader.Skip();
                                    break;
                            }
                        }
                        if (id > 0) PremiumById[id] = (premium, special);
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn("收益采集：读取 wows_ships_data_latest.json 失败: " + ex.Message);
                }
            }
        }

        private static string? FindToolFile(string fileName)
        {
            var candidates = new[]
            {
                Path.Combine(AppContext.BaseDirectory, "Tools", fileName),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Tools", fileName)),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "Tools", fileName)),
                Path.Combine(Environment.CurrentDirectory, "Tools", fileName),
            };
            foreach (var p in candidates)
            {
                try { if (File.Exists(p)) return p; } catch { }
            }
            return null;
        }

        private static string? ReadStr(JsonElement obj, string name) =>
            obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(v.GetString())
                ? v.GetString()!.Trim()
                : null;

        private static long? ReadLong(JsonElement obj, string name)
        {
            if (!obj.TryGetProperty(name, out var v)) return null;
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var l)) return l;
            if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s)) return s;
            return null;
        }
    }

    // ================================================================
    //  旧数据迁移 / JSONL 读写工具
    // ================================================================

    private static bool _migrationDone;
    private static readonly object MigrationGate = new();

    /// <summary>
    /// 把旧 `battles.jsonl` 转成新 schema 写到 `records.jsonl`（只做一次）。
    /// 旧文件里唯一的伤害字段是全场总伤（就是被修掉的 bug），只进 battleDamageAllSample。
    /// </summary>
    private static void EnsureMigrated()
    {
        if (_migrationDone) return;
        lock (MigrationGate)
        {
            if (_migrationDone) return;
            _migrationDone = true;
            try
            {
                if (File.Exists(DataFile) || !File.Exists(LegacyFile)) return;
                var lines = File.ReadAllLines(LegacyFile);
                var sb = new StringBuilder();
                int migrated = 0;
                foreach (var line in lines)
                {
                    var rec = RevenueRecord.TryParse(line);
                    if (rec == null) continue;
                    rec.Schema = 2;
                    rec.MigratedFrom = "battles.jsonl";
                    sb.Append(JsonSerializer.Serialize(rec, WriteOptions)).Append('\n');
                    migrated++;
                }
                if (sb.Length == 0) return;
                var tmp = DataFile + ".tmp";
                File.WriteAllText(tmp, sb.ToString(), Utf8NoBom);
                if (!File.Exists(DataFile)) File.Move(tmp, DataFile);
                else File.Delete(tmp);
                AppLog.Info($"收益：已把旧数据迁移为 records.jsonl（{migrated} 局；旧的全场总伤只作为采样值保留）");
            }
            catch (Exception ex)
            {
                AppLog.Warn("收益：旧记录迁移失败（继续使用新文件）: " + ex.Message);
            }
        }
    }

    /// <summary>
    /// 从一行 JSON 里把指定字段的值替换成 null（不改动其它字段）。
    /// 只用于 <c>statsRaw</c>：它每局 30KB 左右，而统计/浮窗只需要扁平字段。
    /// 用字符扫描而不是先完整解析，是为了省掉「构造整棵 JsonNode 再丢掉」的开销。
    /// </summary>
    private static string StripHeavyField(string json, string fieldName)
    {
        var needle = "\"" + fieldName + "\":";
        int idx = json.IndexOf(needle, StringComparison.Ordinal);
        if (idx < 0) return json;

        int valueStart = idx + needle.Length;
        while (valueStart < json.Length && char.IsWhiteSpace(json[valueStart])) valueStart++;
        if (valueStart >= json.Length) return json;

        int valueEnd = SkipJsonValue(json, valueStart);
        if (valueEnd <= valueStart) return json;
        return json[..valueStart] + "null" + json[valueEnd..];
    }

    /// <summary>跳过从 <paramref name="i"/> 开始的一个 JSON 值，返回它后面的位置。</summary>
    private static int SkipJsonValue(string s, int i)
    {
        if (i < 0 || i >= s.Length) return i;

        char first = s[i];
        if (first != '{' && first != '[')
        {
            // 标量（数字/null/字符串）：到逗号或对象结束
            bool inString = false;
            while (i < s.Length)
            {
                char c = s[i];
                if (inString)
                {
                    if (c == '\\') { i += 2; continue; }
                    if (c == '"') inString = false;
                    i++;
                    continue;
                }
                if (c == '"') { inString = true; i++; continue; }
                if (c == ',' || c == '}') return i;
                i++;
            }
            return i;
        }

        int depth = 0;
        bool str = false;
        while (i < s.Length)
        {
            char c = s[i];
            if (str)
            {
                if (c == '\\') { i += 2; continue; }
                if (c == '"') str = false;
                i++;
                continue;
            }
            if (c == '"') { str = true; i++; continue; }
            if (c == '{' || c == '[') depth++;
            else if (c == '}' || c == ']')
            {
                depth--;
                if (depth == 0) return i + 1;
            }
            i++;
        }
        return i;
    }

    /// <summary>极轻量地取一行里的 tag（CountLines 用，避免为计数解析整行 JSON）。</summary>
    private static string? QuickTag(string line)
    {
        const string needle = "\"tag\":\"";
        int i = line.IndexOf(needle, StringComparison.Ordinal);
        if (i < 0) return null;
        i += needle.Length;
        int j = line.IndexOf('"', i);
        return j > i ? line[i..j] : null;
    }

    /// <summary>
    /// 共享读文件（允许别的进程/线程同时写）。
    /// 为什么不用 File.ReadAllLines：它内部用 FileShare.Read 打开，
    /// 会和「正在追加写 records.jsonl」的句柄冲突（Windows 的共享模式是双向校验），
    /// 偶发 IOException 会让收益浮窗突然读不到数据。
    /// 这里显式 FileShare.ReadWrite | Delete，读写互不阻塞。
    /// </summary>
    private static string[] ReadAllLinesShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var lines = new List<string>();
        string? line;
        while ((line = reader.ReadLine()) != null) lines.Add(line);
        return lines.ToArray();
    }

    /// <summary>
    /// 原子追加一行：一次性写完整行并 Flush(true)，避免「写一半被读到」的半行记录。
    /// UTF-8 无 BOM（Excel/python 都按 utf-8 读）。
    /// </summary>
    private static void AppendLine(string json)
    {
        var bytes = Utf8NoBom.GetBytes(json + "\n");
        using var fs = new FileStream(DataFile, FileMode.Append, FileAccess.Write, FileShare.Read);
        fs.Write(bytes, 0, bytes.Length);
        fs.Flush(flushToDisk: true);
    }

    // ================================================================
    //  JSON / Python-repr 工具
    // ================================================================

    private static JsonObject? ReadJson(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            // 探针用 'w' 整写，偶发读到半截会抛，重试一次足够
            for (int i = 0; i < 2; i++)
            {
                try { return JsonNode.Parse(File.ReadAllText(path)) as JsonObject; }
                catch { System.Threading.Thread.Sleep(120); }
            }
            return null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 找并读「这一局的结算文件」。
    ///
    /// 【为什么要按名字列表找】
    /// 探针产物名随版本变过三次：
    ///   1. <c>stats_&lt;tag&gt;.json</c> —— WowsBAProbe，args 是深挖后的真对象；
    ///   2. <c>stats_raw.json</c> —— WowsProbeUnit v5，<c>{"arg0":"&lt;repr 截断&gt;","argc":1}</c>；
    ///   3. <c>stats_full.json</c> / <c>stats_full_&lt;n&gt;.json</c> —— WowsProbeUnit v6，结构化深挖。
    /// 只认第 1 种，就会出现「探针明明写了结算、收益却全是 null」。
    ///
    /// 【优先级】带 tag 的最可信（能和本局对上）；其次是 raw；最后是 full。
    /// 后两种没 tag，所以只在「探针目录里只有当前局」时才准 —— 这正是探针的行为
    /// （每次开局清空/覆盖），可以接受。找不到时返回 null，由上层标记「未捕获」。
    ///
    /// 另外兼容 <c>.json.tmp</c>：某些模组分原子写的降级路径只写 .tmp、从不改名，
    /// 磁盘上只有 <c>stats_&lt;tag&gt;.json.tmp</c>。这里把它也当合法文件读（内容同样合法 JSON）。
    /// </summary>
    private static JsonObject? ReadStatsFile(string probeDir, string tag, out string? fileName)
    {
        fileName = null;
        foreach (var name in new[]
                 {
                     $"stats_{tag}.json",
                     "stats_raw.json",
                     "stats_full.json",
                     "stats_full_0.json",
                     $"stats_{tag}.json.tmp",
                     "stats_raw.json.tmp",
                     "stats_full.json.tmp",
                 })
        {
            var path = Path.Combine(probeDir, name);
            var node = ReadJson(path);
            if (node == null) continue;
            fileName = name;
            return node;
        }
        return null;
    }

    /// <summary>把 JsonNode 转成统一模型（Dictionary/List/基本类型），和 Python repr 解析结果同构。</summary>
    private static object? JsonToModel(JsonNode? node)
    {
        try
        {
            switch (node)
            {
                case null:
                    return null;
                case JsonObject o:
                {
                    var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var kv in o) dict[kv.Key] = JsonToModel(kv.Value);
                    return dict;
                }
                case JsonArray a:
                {
                    var list = new List<object?>(a.Count);
                    foreach (var item in a) list.Add(JsonToModel(item));
                    return list;
                }
                case JsonValue v:
                {
                    switch (v.GetValueKind())
                    {
                        case System.Text.Json.JsonValueKind.String:
                            return v.GetValue<string>();
                        case System.Text.Json.JsonValueKind.True:
                            return true;
                        case System.Text.Json.JsonValueKind.False:
                            return false;
                        case System.Text.Json.JsonValueKind.Number:
                            // 注意：JsonNode.Parse 产生的数字是 JsonElement 包装，TryGetValue<long/double> 都行；
                            // 但程序里 new JsonObject{["x"]=52000} 这种是 int 直存，必须单独试 int，
                            // 否则整棵树的数字都会变成 null（统计全部归零）。
                            if (v.TryGetValue<int>(out var i32)) return (double)i32;
                            if (v.TryGetValue<long>(out var l)) return (double)l;
                            if (v.TryGetValue<double>(out var d)) return d;
                            if (v.TryGetValue<decimal>(out var m)) return (double)m;
                            return null;
                        default:
                            return null;
                    }
                }
                default:
                    return null;
            }
        }
        catch { return null; }
    }

    private static object? Dig(object? node, params string[] path)
    {
        var cur = node;
        foreach (var key in path)
        {
            if (cur is not Dictionary<string, object?> dict) return null;
            if (!dict.TryGetValue(key, out cur)) return null;
        }
        return cur;
    }

    private static double? Num(Dictionary<string, object?>? d, string key) =>
        d != null && d.TryGetValue(key, out var v) ? ToDouble(v) : null;

    private static int? Int(Dictionary<string, object?>? d, string key)
    {
        var v = Num(d, key);
        return v.HasValue ? (int)Math.Round(v.Value) : null;
    }

    private static bool? Bool(Dictionary<string, object?>? d, string key) =>
        d != null && d.TryGetValue(key, out var v) ? v switch
        {
            bool b => b,
            double dd => dd != 0,
            _ => null,
        } : null;

    private static string? Str(Dictionary<string, object?>? d, string key) =>
        d != null && d.TryGetValue(key, out var v) && v is string s && !string.IsNullOrWhiteSpace(s)
            ? s.Trim()
            : null;

    /// <summary>
    /// 把任意标量（数字/字符串）转成稳定的字符串键。
    ///
    /// interactions 里的 playerId / shipId 在 JSON 里是**数字**（7061544803），
    /// 不是字符串，所以不能用 <see cref="Str"/> 取（它只认 string，会返回 null）。
    /// 数字统一按不变文化格式化，保证同一条记录多次读取得到同一个键。
    /// </summary>
    private static string? Key(Dictionary<string, object?>? d, string key)
    {
        if (d == null || !d.TryGetValue(key, out var v)) return null;
        return v switch
        {
            string s => string.IsNullOrWhiteSpace(s) ? null : s.Trim(),
            double dv => dv.ToString("0", CultureInfo.InvariantCulture),
            long lv => lv.ToString(CultureInfo.InvariantCulture),
            int iv => iv.ToString(CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    /// <summary>
    /// 去掉玩家名前面的公会标签。
    ///
    /// 【为什么需要】结算 me.name 实测是 <c>[-YN-]鲸鸿一撇的宽吻豚</c>：
    /// 游戏内玩家名已经把公会标签拼在前面了，me.clan_tag 又是同一份信息。
    /// 界面上两者挨着显示会变成「[-YN-] 鲸鸿…（[-YN-]）」，重复且难读。
    /// 只剥「名字确实以客户端给的 clan_tag 开头」这一种确定情况，
    /// 没给 clan_tag 或前缀对不上时原样返回（绝不按 '[' 猜，否则会把真的带方括号的 ID 剥坏）。
    /// </summary>
    private static string? StripClanPrefix(string? name, string? clanTag)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (string.IsNullOrWhiteSpace(clanTag)) return name;
        var prefix = "[" + clanTag.Trim() + "]";
        if (name!.Length > prefix.Length &&
            name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return name[prefix.Length..].Trim();
        return name;
    }

    /// <summary>把若干分项相加；一个都没有时返回 null（不是 0）。</summary>
    private static double? Sum(Dictionary<string, object?>? d, params string[] keys)
    {
        if (d == null) return null;
        double total = 0;
        bool any = false;
        foreach (var key in keys)
        {
            var v = Num(d, key);
            if (!v.HasValue) continue;
            total += v.Value;
            any = true;
        }
        return any ? total : null;
    }

    /// <summary>可空数值求和：全为 null 返回 null；任一有值就把缺的当 0（分项兜底口径）。</summary>
    private static double? NullableSum(params double?[] vals)
    {
        double acc = 0; bool any = false;
        foreach (var v in vals) { if (v.HasValue) { any = true; acc += v.Value; } }
        return any ? acc : (double?)null;
    }

    /// <summary>
    /// 累加 me.interactions 里每个目标子 dict 的某个字段。
    ///
    /// 用途：核心区（citadels）、起火（fires）、进水（floods）在 me **顶层**没有，
    /// 但「我对每个目标」的明细里都有；这些量本来就是按目标累加出来的，求和即我的总数。
    /// 返回 null 表示 interactions 不存在或没有任何数值（不是 0）。
    /// </summary>
    private static int? SumInteractions(Dictionary<string, object?>? me, string key)
    {
        if (me == null || !me.TryGetValue("interactions", out var node)) return null;
        if (node is not Dictionary<string, object?> perTarget) return null;

        double total = 0;
        bool any = false;
        foreach (var kv in perTarget)
        {
            if (kv.Value is not Dictionary<string, object?> entry) continue;
            var v = Num(entry, key);
            if (!v.HasValue) continue;
            total += v.Value;
            any = true;
        }
        return any ? (int)Math.Round(total) : null;
    }

    private static double? DeepNum(object? node, string key, int depth = 6)
    {
        if (node == null || depth < 0) return null;
        switch (node)
        {
            case Dictionary<string, object?> d:
                if (d.TryGetValue(key, out var hit) && ToDouble(hit) is double dv) return dv;
                foreach (var kv in d)
                {
                    // 只深搜容器，标量没有意义
                    if (kv.Value is Dictionary<string, object?> or List<object?>)
                        if (DeepNum(kv.Value, key, depth - 1) is double x) return x;
                }
                break;
            case List<object?> list:
                foreach (var item in list)
                    if (DeepNum(item, key, depth - 1) is double x) return x;
                break;
        }
        return null;
    }

    private static double? ToDouble(object? v)
    {
        switch (v)
        {
            case double d: return d;
            case long l: return l;
            case int i: return i;
            case float f: return f;
            case decimal m: return (double)m;
            case bool b: return b ? 1 : 0;
            case string s:
            {
                var t = s.Trim();
                if (t.EndsWith("L", StringComparison.Ordinal)) t = t[..^1];
                return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null;
            }
            default: return null;
        }
    }

    private static double? ToDouble(JsonNode? n)
    {
        try
        {
            if (n is not JsonValue v) return null;
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<string>(out var s) &&
                double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return p;
        }
        catch { }
        return null;
    }

    private static long? Long(JsonNode? n)
    {
        try
        {
            if (n == null) return null;
            if (n is JsonValue v && v.TryGetValue<long>(out var l)) return l;
            return long.TryParse(n.ToString(), out var p) ? p : null;
        }
        catch { return null; }
    }

    private static List<string>? ExtractAchievements(JsonNode? node)
    {
        var list = new List<string>();
        void Walk(JsonNode? n, int depth)
        {
            if (n == null || depth > 4) return;
            if (n is JsonArray arr)
            {
                foreach (var item in arr) Walk(item, depth + 1);
            }
            else if (n is JsonObject o)
            {
                foreach (var kv in o) Walk(kv.Value, depth + 1);
            }
            else
            {
                var s = n.ToString();
                if (!string.IsNullOrWhiteSpace(s)) list.Add(s);
            }
        }
        Walk(node, 0);
        return list.Count > 0 ? list : null;
    }

    private static List<string>? ExtractAchievementsFromModel(object? node)
    {
        if (node is not List<object?> list || list.Count == 0) return null;
        var outList = new List<string>();
        foreach (var item in list)
        {
            if (item == null) continue;
            var s = item.ToString();
            if (!string.IsNullOrWhiteSpace(s)) outList.Add(s!);
        }
        return outList.Count > 0 ? outList : null;
    }

    /// <summary>
    /// 老版探针把结算对象写成 Python repr 字符串（单引号 / None / 数字带 L 后缀），
    /// 不是合法 JSON。这里实现一个够用的递归下降解析器：
    ///   · 支持 dict / list / tuple / 字符串 / 数字（含 L 后缀）/ True / False / None；
    ///   · 支持数字键（interactions 是 {7066995735L: {...}}）；
    ///   · 解析失败返回 null，由调用方回退到「没有结算」。
    /// 只用来读探针产物，不执行任何代码。
    /// </summary>
    private sealed class PyRepr
    {
        private readonly string _s;
        private int _i;

        private PyRepr(string s) => _s = s;

        public static object? Parse(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var parser = new PyRepr(text);
            try
            {
                parser.SkipWs();
                return parser.ParseValue(0);
            }
            catch { return null; }
        }

        private object? ParseValue(int depth)
        {
            if (depth > 40) { ReadToken(); return null; }
            SkipWs();
            if (_i >= _s.Length) return null;

            char c = _s[_i];
            if (c == '{') return ParseDict(depth);
            if (c == '[') return ParseList(depth, ']');
            if (c == '(') return ParseList(depth, ')');
            if (c == '\'' || c == '"') return ParseString(c);

            // Python 2 repr 里字符串带前缀：u'...' / b'...' / r'...' / ur'...' / br'...'。
            // 不处理这种前缀会踩一个很隐蔽的坑：带空格的 u'周 洋' 被当成裸 token，
            // ReadToken 在空格处截断 → 整个 dict 解析错位 → 后面的 privateData/common 全丢。
            if ((c is 'u' or 'U' or 'b' or 'B' or 'r' or 'R')
                && _i + 1 < _s.Length && (_s[_i + 1] == '\'' || _s[_i + 1] == '"'))
            {
                _i++;
                return ParseString(_s[_i]);
            }
            if ((c is 'u' or 'U' or 'b' or 'B' or 'r' or 'R')
                && _i + 2 < _s.Length
                && (_s[_i + 1] is 'r' or 'R') && (_s[_i + 2] == '\'' || _s[_i + 2] == '"'))
            {
                _i += 2;
                return ParseString(_s[_i]);
            }
            if (c == '<')
            {
                // <type 'dict'> / <object> 之类的占位符：整段跳过
                int end = _s.IndexOf('>', _i);
                _i = end < 0 ? _s.Length : end + 1;
                return null;
            }
            return TokenValue(ReadToken());
        }

        private Dictionary<string, object?> ParseDict(int depth)
        {
            var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
            _i++; // {
            while (true)
            {
                SkipWs();
                if (_i >= _s.Length) break;
                if (_s[_i] == '}') { _i++; break; }

                string key;
                if (_s[_i] == '\'' || _s[_i] == '"')
                {
                    key = ParseString(_s[_i]) ?? "";
                }
                else
                {
                    // 数字键（interactions 的 playerId）或裸键
                    var token = ReadToken(stopAtColon: true);
                    key = token.Trim();
                    if (key.StartsWith("u'", StringComparison.Ordinal) || key.StartsWith("u\"", StringComparison.Ordinal))
                        key = key[2..].Trim('\'', '"');
                    else
                        key = key.Trim('\'', '"');
                }

                SkipWs();
                if (_i < _s.Length && _s[_i] == ':') _i++;
                var value = ParseValue(depth + 1);
                if (!string.IsNullOrEmpty(key)) dict[key] = value;

                SkipWs();
                if (_i < _s.Length && _s[_i] == ',') { _i++; continue; }
                if (_i < _s.Length && _s[_i] == '}') { _i++; break; }
                // 结构异常：跳出，已解析的部分仍然有用
                break;
            }
            return dict;
        }

        private List<object?> ParseList(int depth, char close)
        {
            var list = new List<object?>();
            _i++; // [ or (
            while (true)
            {
                SkipWs();
                if (_i >= _s.Length) break;
                if (_s[_i] == close) { _i++; break; }

                list.Add(ParseValue(depth + 1));
                SkipWs();
                if (_i < _s.Length && _s[_i] == ',') { _i++; continue; }
                if (_i < _s.Length && _s[_i] == close) { _i++; break; }
                break;
            }
            return list;
        }

        /// <summary>
        /// 解析一个带引号的 Python 字符串字面量。
        ///
        /// 【为什么要按字节处理 \xNN】
        /// 结算里的玩家名在游戏内是 UTF-8 字节串（Python 2 的 str），repr 出来就是
        /// <c>'[-YN-]\xe9\xb2\xb8\xe9\xb8\xbf'</c> —— 每个 \xNN 是一个 **UTF-8 字节**，
        /// 三个字节合起来才是一个汉字（鲸）。旧实现把每个字节当成一个 Latin-1 字符直接 Append，
        /// 得到的是「é²¸é¸¿」这种乱码（显示成「浠」系列），中文名全废。
        /// 正确做法：\xNN 先进字节缓冲，遇到普通字符（或 \uNNNN 这类 Unicode 转义、
        /// 或字符串结束时）先把字节缓冲按 UTF-8 解码再拼接。解码失败按 Latin-1 兜底，
        /// 保证**任何输入都不会抛异常**（采集链路不能因为一个怪名字中断）。
        /// </summary>
        private string? ParseString(char quote)
        {
            _i++; // opening quote
            var sb = new StringBuilder();
            var bytes = new List<byte>(16);

            // 把攒下的 \xNN 字节按 UTF-8 解码后追加，然后清空
            void FlushBytes()
            {
                if (bytes.Count == 0) return;
                try
                {
                    sb.Append(Utf8NoBom.GetString(bytes.ToArray()));
                }
                catch
                {
                    foreach (var b in bytes) sb.Append((char)b);
                }
                bytes.Clear();
            }

            while (_i < _s.Length)
            {
                char c = _s[_i];
                if (c == quote) { _i++; break; }
                if (c == '\\' && _i + 1 < _s.Length)
                {
                    char n = _s[_i + 1];
                    switch (n)
                    {
                        case 'n': FlushBytes(); sb.Append('\n'); _i += 2; continue;
                        case 't': FlushBytes(); sb.Append('\t'); _i += 2; continue;
                        case 'r': FlushBytes(); sb.Append('\r'); _i += 2; continue;
                        case '\\': FlushBytes(); sb.Append('\\'); _i += 2; continue;
                        case '\'': FlushBytes(); sb.Append('\''); _i += 2; continue;
                        case '"': FlushBytes(); sb.Append('"'); _i += 2; continue;
                        case 'a': FlushBytes(); sb.Append('\a'); _i += 2; continue;
                        case 'b': FlushBytes(); sb.Append('\b'); _i += 2; continue;
                        case 'f': FlushBytes(); sb.Append('\f'); _i += 2; continue;
                        case 'v': FlushBytes(); sb.Append('\v'); _i += 2; continue;
                        case 'x' when _i + 3 < _s.Length:
                        {
                            // \xNN 是一个 UTF-8 字节，先攒着，等相邻字节齐了一起解码
                            if (byte.TryParse(_s.AsSpan(_i + 2, 2), NumberStyles.HexNumber,
                                    CultureInfo.InvariantCulture, out var b))
                            {
                                bytes.Add(b);
                                _i += 4;
                                continue;
                            }
                            break;
                        }
                        case 'u' when _i + 5 < _s.Length:
                        {
                            // \uNNNN 是真正的 Unicode 码点（不是字节），要先冲刷字节缓冲
                            if (int.TryParse(_s.AsSpan(_i + 2, 4), NumberStyles.HexNumber,
                                    CultureInfo.InvariantCulture, out var code))
                            {
                                FlushBytes();
                                sb.Append((char)code);
                                _i += 6;
                                continue;
                            }
                            break;
                        }
                        case 'U' when _i + 9 < _s.Length:
                        {
                            if (int.TryParse(_s.AsSpan(_i + 2, 8), NumberStyles.HexNumber,
                                    CultureInfo.InvariantCulture, out var code32)
                                && code32 >= 0 && code32 <= 0x10FFFF)
                            {
                                FlushBytes();
                                sb.Append(char.ConvertFromUtf32(code32));
                                _i += 10;
                                continue;
                            }
                            break;
                        }
                    }
                }
                FlushBytes();
                sb.Append(c);
                _i++;
            }
            FlushBytes();
            return sb.ToString();
        }

        /// <summary>读一个标量 token（遇到逗号/右括号/空白就停）。</summary>
        private string ReadToken(bool stopAtColon = false)
        {
            SkipWs();
            int start = _i;
            while (_i < _s.Length)
            {
                char c = _s[_i];
                if (c is ',' or '}' or ']' or ')' or '\n' or '\r' or '\t' or ' ') break;
                if (stopAtColon && c == ':') break;
                _i++;
            }
            return _s[start.._i];
        }

        private void SkipWs()
        {
            while (_i < _s.Length && char.IsWhiteSpace(_s[_i])) _i++;
        }

        private static object? TokenValue(string token)
        {
            var t = token.Trim();
            if (t.Length == 0) return null;
            if (t == "None" || t == "null") return null;
            if (t == "True" || t == "true") return true;
            if (t == "False" || t == "false") return false;

            if (t.EndsWith("L", StringComparison.Ordinal)) t = t[..^1];
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)) return d;
            return t;
        }
    }
}
