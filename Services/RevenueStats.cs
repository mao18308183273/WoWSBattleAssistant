using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 一局收益记录（records.jsonl 一行）的强类型视图。
///
/// 【为什么全部用可空类型】
/// 采集端拿不到的东西必须保持 null，不能写 0：
///   · 0 会被当成"这一局真的打了 0 伤害"，混进场均后系统性拉低平均值；
///   · 全队伤害 / 协助伤害 / 侦察伤害 / 信号旗这些字段目前确实拿不到
///     （探针只落"我"的结算表和前 20 条伤害事件），写 0 等于撒谎。
/// 所以这里的数值字段一律 double?/int?，缺失原因放在 <see cref="Missing"/> 里。
/// </summary>
public sealed class RevenueRecord
{
    /// <summary>记录格式版本。1 = 旧 battles.jsonl，2 = 当前 records.jsonl。</summary>
    public int Schema { get; set; } = 2;

    public string CollectedAt { get; set; } = "";
    public string Tag { get; set; } = "";

    // ---------------------------------------------------------------- 对局
    /// <summary>地图显示名（如 46_Estuary）。探针 live 不提供地图，只有 ShellWindow 侧的 tempArenaInfo 有。</summary>
    public string? Map { get; set; }
    public int? MapId { get; set; }

    /// <summary>中文模式名（随机战/排位战/行动/大乱斗…），由 <see cref="RevenueCollector.DescribeMode"/> 归一。</summary>
    public string? Mode { get; set; }

    /// <summary>结算里的原始 battle_type（RandomBattle / BrawlBattle / PVEBattle…）。</summary>
    public string? BattleType { get; set; }
    public int? GameMode { get; set; }

    /// <summary>剧情/行动代号（PCVO009_OP_02_02…）。随机战为 null。</summary>
    public string? Scenario { get; set; }

    public double? DurationSec { get; set; }

    /// <summary>时长来源：stats = 结算 common.duration_sec（准）；app = 程序侧墙钟（含加载/结算界面，偏长）。</summary>
    public string? DurationSource { get; set; }

    /// <summary>对局开始时间（结算 common.start_dt，unix 秒）。拟合「版本/活动变化」时按时间分段用。</summary>
    public double? StartUnix { get; set; }

    /// <summary>true = 胜；false = 负；null = 无法判定（例如 PVE 里 winner_team_id 恒为 0）。</summary>
    public bool? Won { get; set; }

    /// <summary>win / loss / unknown —— 给界面直接显示的字符串。</summary>
    public string Result { get; set; } = "unknown";

    public int? WinnerTeamId { get; set; }
    public int? MyTeamId { get; set; }
    public int? WinTypeId { get; set; }

    // ---------------------------------------------------------------- 舰船
    public string? ShipInternal { get; set; }
    public string? ShipDisplay { get; set; }
    public int? ShipTier { get; set; }

    /// <summary>中文舰种（战列舰/巡洋舰/驱逐舰/航母/潜艇）。</summary>
    public string? ShipClass { get; set; }

    /// <summary>全局舰船 id（Tools/ship_name_map.json 的 shipId，不是本局 vehicle id）。</summary>
    public long? ShipGlobalId { get; set; }
    public bool? IsPremiumShip { get; set; }
    public bool? IsSpecialShip { get; set; }

    /// <summary>本局自己的 vehicle id（Entity id），用于从事件流里过滤"我造成/我承受"。</summary>
    public long? MyVehicleId { get; set; }

    // ---------------------------------------------------------------- 输出
    /// <summary>**我方造成**的伤害。界面/场均只认这个字段。</summary>
    public double? MyDamage { get; set; }

    /// <summary>全队伤害。当前数据源拿不到 → 基本恒为 null（原因见 Missing）。</summary>
    public double? TeamDamage { get; set; }

    /// <summary>
    /// 全场伤害。当前数据源拿不到"权威全场总伤"：结算 stats 里只有我自己的 damage 表，
    /// 所以这里保持 null；探针 dmg_*.json 采样出来的值放在 <see cref="BattleDamageAllSample"/>。
    /// 这样就不会再出现"把全场总伤当我的场均伤害"那种 5~10 倍虚高。
    /// </summary>
    public double? BattleDamageAll { get; set; }

    /// <summary>从 dmg_&lt;tag&gt;.json 采样得到的全场伤害之和（探针每局只留前 20 条事件，必然偏低）。</summary>
    public double? BattleDamageAllSample { get; set; }

    /// <summary>MyDamage 的来源：stats = 官方结算；stats.components = 结算分项相加；events-sample = 事件采样（偏低）。</summary>
    public string DamageSource { get; set; } = "none";

    /// <summary>MyDamage 是否"精确"（false 时不得参与场均计算）。</summary>
    public bool DamageExact { get; set; }

    public int? DamageEventsSeen { get; set; }

    /// <summary>true = 伤害事件没被探针的 20 条上限截断（全场样本完整）。</summary>
    public bool? DamageEventsComplete { get; set; }

    public double? DmgAp { get; set; }
    public double? DmgHe { get; set; }

    /// <summary>SAP/半穿甲：结算字段是 damage_main_cs（cs = common shell）。</summary>
    public double? DmgSap { get; set; }

    /// <summary>
    /// 主炮总伤害：结算字段是 damage_main。
    /// 实测结算里不一定同时给 damage_main_ap/he/cs，缺分项时要用它兜底主炮口径。
    /// </summary>
    public double? DmgMain { get; set; }

    public double? DmgTorpedo { get; set; }

    /// <summary>深水鱼雷伤害（damage_tpd_deep），已包含在 DmgTorpedo 里，这里单列便于核对。</summary>
    public double? DmgTpdDeep { get; set; }
    public double? DmgFire { get; set; }
    public double? DmgFlood { get; set; }
    public double? DmgRam { get; set; }

    /// <summary>副炮伤害：damage_atba_*（atba = all-terrain battery / 副炮）。</summary>
    public double? DmgSecondary { get; set; }

    /// <summary>航母/航空伤害：炸弹、火箭、鱼雷机、深弹等。</summary>
    public double? DmgCarrier { get; set; }

    /// <summary>鱼雷机（tbomb）伤害：damage_tbomb，已包含在 DmgCarrier 里，这里单列。</summary>
    public double? DmgTbomb { get; set; }

    /// <summary>对飞机造成的伤害：damage_planes（不计入对舰伤害，单列核对用）。</summary>
    public double? DmgPlanes { get; set; }

    /// <summary>航空器对航空器造成的伤害：结算 me.damage_planes_by_plane（航母战斗机互咬）。</summary>
    public double? DmgPlanesByPlane { get; set; }

    public double? DmgOther { get; set; }

    /// <summary>造成起火次数（不是伤害）。</summary>
    public int? Fires { get; set; }

    /// <summary>造成进水次数（不是伤害）。</summary>
    public int? Floods { get; set; }

    public int? Kills { get; set; }
    public int? Citadels { get; set; }

    /// <summary>团队击沉数：结算 me.team_ships_killed（全队合计，不是我个人的）。</summary>
    public int? TeamShipsKilled { get; set; }

    /// <summary>主炮命中数（hits_main_ap/he/cs 之和）。</summary>
    public int? Hits { get; set; }

    /// <summary>主炮开火数（shots_main_ap/he/cs 之和）。</summary>
    public int? Shots { get; set; }

    public double? HitRate { get; set; }

    /// <summary>命中/开火来源：stats = 结算；events-sample = shell_*.json 采样（探针只留前 60 条、且每 2 发采样 1 发）。</summary>
    public string? HitsSource { get; set; }

    // ---------------------------------------------------------------- 承伤
    public double? ReceivedDamage { get; set; }

    /// <summary>
    /// <summary>
    /// 潜在伤害 = 结算 me.agro_total（官方权威值）。
    /// 【2026-11-15 口径修正】实测第二局全量字段：agro_total=881700 = agro_art 295900
    /// + agro_tpd 585800 + agro_air 0 + agro_dbomb 0，**四项分项之和精确相等**。
    /// 之前「agro_total 不存在」的结论来自首局样例的字段截断（v5 探针 repr[:3000] 截断），
    /// 按 art+air 口径会丢掉 2/3 的量（鱼雷被瞄准 agro_tpd 是大头）。
    /// agro_total 缺失时才退回分项之和。
    /// </summary>
    public double? PotentialDamage { get; set; }

    /// <summary>火炮仇恨/被瞄准量：结算 me.agro_art。</summary>
    public double? AgroArt { get; set; }

    /// <summary>航空仇恨/被瞄准量：结算 me.agro_air。</summary>
    public double? AgroAir { get; set; }

    /// <summary>鱼雷仇恨/被瞄准量：结算 me.agro_tpd（实测一局 585800，占总量 2/3）。</summary>
    public double? AgroTpd { get; set; }

    /// <summary>深水炸弹仇恨：结算 me.agro_dbomb。</summary>
    public double? AgroDbomb { get; set; }

    /// <summary>本局点亮敌方鱼雷数：结算 me.tpds_spotted（实测 27）。</summary>
    public int? TpdSpotted { get; set; }

    /// <summary>我方全队占点数：结算 me.team_captured_points（实测 43）。</summary>
    public double? TeamCapturedPoints { get; set; }

    /// <summary>
    /// 结算 me.distance 原始值（实测 19.08）。**单位未实证**：
    /// 候选是百米（=1.9km 平均交战距离，对 Brawl 合理）或公里（不合理地远）。
    /// 存原始值，等实测对照后再定名；拟合时先按候选单位做归一化敏感性分析。
    /// </summary>
    public double? SettlementDistanceRaw { get; set; }

    public int? ReceivedFires { get; set; }
    public int? ReceivedFloods { get; set; }

    /// <summary>被炮弹命中次数：结算 me.received_hits_by_artillery。</summary>
    public int? ReceivedHitsByArtillery { get; set; }

    /// <summary>承受的起火伤害：结算 me.received_damage_fire。</summary>
    public double? ReceivedDamageFire { get; set; }

    /// <summary>承受的 HE 伤害：结算 me.received_damage_by_he。</summary>
    public double? ReceivedDamageByHe { get; set; }

    // ---------------------------------------------------------------- 隐藏数据（v6 结算确认存在）
    /// <summary>重要模块被打穿/红炮次数：结算 me.module_major_crits。</summary>
    public int? ModuleMajorCrits { get; set; }

    /// <summary>模块失效（损坏）总次数：结算 me.module_breaks，一行「炮塔坏了/舵坏了」累计。</summary>
    public int? ModuleBreaks { get; set; }

    /// <summary>我造成的起火次数：结算 me.module_fires（顶层唯一可靠的起火计数）。</summary>
    public int? ModuleFires { get; set; }

    /// <summary>我造成的进水次数：结算 me.module_floods。</summary>
    public int? ModuleFloods { get; set; }

    /// <summary>占点得分：结算 me.cp_capture_points。</summary>
    public int? CpCapturePoints { get; set; }

    /// <summary>占点被中断/丢失分：结算 me.cp_dropped_points。</summary>
    public int? CpDroppedPoints { get; set; }

    /// <summary>由舰载机击落的敌机数：结算 me.planes_killed_by_plane。</summary>
    public int? PlanesKilledByPlane { get; set; }

    /// <summary>玩家名（来自结算 me.name，\xNN 形式会还原成中文）。</summary>
    public string? PlayerName { get; set; }

    /// <summary>玩家公会标签（结算 me.clan_tag，如 -YN-）。</summary>
    public string? ClanTag { get; set; }

    // ---------------------------------------------------------------- 团队
    /// <summary>协助伤害。客户端结算结构里没有这个字段 → null。</summary>
    public double? AssistDamage { get; set; }

    /// <summary>侦察伤害。客户端结算结构里没有这个字段 → null。</summary>
    public double? ScoutingDamage { get; set; }

    /// <summary>点亮数：只有 first_ships_spotted（首亮）可用；ships_spotted 缺失时为 null。</summary>
    public int? Spots { get; set; }

    /// <summary>首亮数单独存一份，避免把"首亮"当成"总点亮"。</summary>
    public int? FirstSpots { get; set; }

    // ---------------------------------------------------------------- 绶带/勋章
    /// <summary>完整绶带计数（探针 onGotRibbon 的 key → 次数）。绝不截断。</summary>
    public Dictionary<string, int>? Ribbons { get; set; }
    public int? RibbonTotal { get; set; }

    public List<string>? Achievements { get; set; }

    /// <summary>勋章的原始载荷（结构未定，原样留档）。</summary>
    public string? AchievementsRaw { get; set; }

    // ---------------------------------------------------------------- 经济
    // 【2026-11-14 重大修正】银币/经验真值**确实存在**，在 privateData.prem_economics /
    // privateData.base_economics 里（不是 arg0 顶层、也不是 me 里）。
    // 之前只看 me 得出"结算没有经济真值"的结论是错的。
    //
    // 同一局给出**两份** economics，这是天然的反事实对照（A/B）：
    //   · prem_economics —— 假设该局有高级账号
    //   · base_economics —— 假设没有高级账号
    // 实测两局倍率完全稳定：银币 ×1.5000、经验 ×1.65。详见 docs/收益计算_打通记录_20261114.md。
    //
    // 下面 Credits/Exp 是**该玩家本局实际账号状态**对应的那份（见 EconomicsBasis）：
    // 是 prem_economics 还是 base_economics，由 privateData.is_premium / premium_type 决定。

    /// <summary>本局实际拿到的净银币（按玩家真实账号状态取 prem 或 base）。拟合目标 y。</summary>
    public double? Credits { get; set; }

    /// <summary>本局实际拿到的经验（按玩家真实账号状态取 prem 或 base）。拟合目标 y。</summary>
    public double? Exp { get; set; }

    /// <summary>基础经验 base_exp（不含任何加成，纯战斗产出）。这是最"干净"的拟合目标。</summary>
    public double? BaseExp { get; set; }

    /// <summary>
    /// Credits/Exp 取自哪一份 economics：prem = 有高账，base = 无高账。
    /// 拟合时必须知道，否则会把"高账加成"当成战斗表现的影响。
    /// </summary>
    public string EconomicsBasis { get; set; } = "none";

    /// <summary>结算扣费（修理/弹药/补给），stats 里是负数。</summary>
    public double? Spendings { get; set; }

    public double? CreditsModifiers { get; set; }
    public double? ExpModifiers { get; set; }
    public bool? IsPremiumAccount { get; set; }
    public int? PremiumType { get; set; }

    // ---- 反事实对照样本（同一局的两套经济结算）----
    /// <summary>有高账假设下的净银币（prem_economics.credits）。</summary>
    public double? PremCredits { get; set; }
    public double? PremExp { get; set; }
    public double? PremFreeExp { get; set; }
    public double? PremCrewExp { get; set; }
    public double? PremTotalCredits { get; set; }

    /// <summary>无高账假设下的净银币（base_economics.credits）。</summary>
    public double? BaseCredits { get; set; }
    public double? BaseBaseExp { get; set; }
    public double? BaseFreeExp { get; set; }
    public double? BaseCrewExp { get; set; }
    public double? BaseTotalCredits { get; set; }

    /// <summary>有高账时的经验（含高账加成），与 <see cref="BaseExp"/> 对照可解出高账倍率。</summary>
    public double? PremExpValue { get; set; }

    // ---- 经济分解项（收益公式的构成成分，可用来反推系数而不是盲拟合）----
    /// <summary>自由经验 free_exp。</summary>
    public double? FreeExp { get; set; }

    /// <summary>指挥官经验 crew_exp。</summary>
    public double? CrewExp { get; set; }

    /// <summary>精英经验 elite_exp（满级船的溢出经验）。</summary>
    public double? EliteExp { get; set; }

    /// <summary>账号点数 account_points。</summary>
    public double? AccountPoints { get; set; }

    /// <summary>战斗基础银币 base_credits（不含任何加成）。</summary>
    public double? BaseCreditsRaw { get; set; }

    /// <summary>战斗银币 battle_credits（base 之后、modifiers 之前）。</summary>
    public double? BattleCredits { get; set; }

    /// <summary>加成汇总 mods_credits_summ（信号旗/迷彩/加成卡/高账合在一起）。</summary>
    public double? ModsCreditsSum { get; set; }

    /// <summary>加成汇总 mods_exp_summ。</summary>
    public double? ModsExpSum { get; set; }

    /// <summary>加成汇总 mods_free_exp_summ。</summary>
    public double? ModsFreeExpSum { get; set; }

    /// <summary>加成汇总 mods_crew_exp_summ。</summary>
    public double? ModsCrewExpSum { get; set; }

    /// <summary>任务奖励银币 quests_credits_summ。</summary>
    public double? QuestsCreditsSum { get; set; }

    /// <summary>任务奖励经验 quests_exp_summ。</summary>
    public double? QuestsExpSum { get; set; }

    /// <summary>银币惩罚 credits_penalty（打队友等）。</summary>
    public double? CreditsPenalty { get; set; }

    /// <summary>经验惩罚 exp_penalty。</summary>
    public double? ExpPenalty { get; set; }

    /// <summary>扣费明细里的 credits_sum（修理/弹药/补给合计，负数）。</summary>
    public double? SpendingsCreditsSum { get; set; }

    /// <summary>
    /// 各加成项的明细（modifiers.items）：name → value。
    /// 这是"信号旗/迷彩/加成卡各自加了多少"的唯一线索（只有 id 没有名字，但 id 可跨局归类）。
    /// </summary>
    public Dictionary<string, double>? CreditsModifierItems { get; set; }
    public Dictionary<string, double>? ExpModifierItems { get; set; }
    public Dictionary<string, double>? FreeExpModifierItems { get; set; }

    /// <summary>银币/经验来源：stats.privateData.prem_economics / base_economics / none。</summary>
    public string EconomySource { get; set; } = "none";

    // ---- 交互明细（分敌舰的伤害/模块/点亮，可算"对几条船造成伤害"这类特征）----
    /// <summary>我对多少条敌舰造成过伤害（interactions 里伤害非 0 的目标数）。</summary>
    public int? TargetShipsDamaged { get; set; }

    /// <summary>我对多少条敌舰造成过模块伤害。</summary>
    public int? TargetShipsModuled { get; set; }

    /// <summary>interactions 里点亮的敌舰数（Scouting）。</summary>
    public int? TargetShipsScouted { get; set; }

    /// <summary>interactions 的原始明细（结构随版本变，原样留档供复盘）。</summary>
    public JsonNode? InteractionsRaw { get; set; }

    public bool StatsCaptured { get; set; }
    public bool ResultsCaptured { get; set; }

    /// <summary>
    /// 结算数据的文件名（stats_&lt;tag&gt;.json / stats_raw.json / stats_full.json …）。
    /// 排障用：能一眼看出"这一局的结算到底是从哪个文件读到的"。
    /// </summary>
    public string? StatsFileName { get; set; }

    /// <summary>字段缺失原因（key = 字段名）。采集端负责填，界面负责展示。</summary>
    public Dictionary<string, string>? Missing { get; set; }

    /// <summary>原始结算载荷（拟合/复盘用）。只在 stats 捕获到时存在。</summary>
    public JsonNode? StatsRaw { get; set; }

    /// <summary>非空表示这条记录是从旧 battles.jsonl 迁移来的。</summary>
    public string? MigratedFrom { get; set; }

    // ================================================================
    //  解析
    // ================================================================

    /// <summary>
    /// 从一行 JSON 构造。**同时兼容新 schema 与旧 battles.jsonl**：
    /// 旧记录的 dmgTotalAllShips 是全场 24 人的总伤（就是被修掉的那个 bug），
    /// 这里只把它存进 BattleDamageAllSample，绝不写进 MyDamage。
    /// </summary>
    public static RevenueRecord FromJsonObject(JsonObject o)
    {
        var rec = new RevenueRecord
        {
            Schema = (int)(Num(o["schema"]) ?? 2),
            CollectedAt = Str(o["collectedAt"]) ?? "",
            Tag = Str(o["tag"]) ?? "",

            Map = Str(o["map"]),
            MapId = Int(o["mapId"]),
            Mode = Str(o["mode"]),
            BattleType = Str(o["battleType"]),
            GameMode = Int(o["gameMode"]),
            Scenario = Str(o["scenario"]),
            DurationSec = Num(o["durationSec"]),
            DurationSource = Str(o["durationSource"]),
            StartUnix = Num(o["startUnix"]),
            Won = Bool(o["won"]),
            Result = Str(o["result"]) ?? "unknown",
            WinnerTeamId = Int(o["winnerTeamId"]),
            MyTeamId = Int(o["myTeamId"]),
            WinTypeId = Int(o["winTypeId"]),

            ShipInternal = Str(o["shipInternal"]) ?? Str(o["myShip"]),
            ShipDisplay = Str(o["shipDisplay"]) ?? Str(o["myShipDisplay"]),
            ShipTier = Int(o["shipTier"]),
            ShipClass = Str(o["shipClass"]),
            ShipGlobalId = (long?)Num(o["shipGlobalId"]),
            IsPremiumShip = Bool(o["isPremiumShip"]),
            IsSpecialShip = Bool(o["isSpecialShip"]),
            MyVehicleId = (long?)Num(o["myVehicleId"]),

            MyDamage = Num(o["myDamage"]),
            TeamDamage = Num(o["teamDamage"]),
            BattleDamageAll = Num(o["battleDamageAll"]),
            BattleDamageAllSample = Num(o["battleDamageAllSample"]),
            DamageSource = Str(o["damageSource"]) ?? "none",
            DamageExact = Bool(o["damageExact"]) ?? false,
            DamageEventsSeen = Int(o["damageEventsSeen"]),
            DamageEventsComplete = Bool(o["damageEventsComplete"]),

            DmgAp = Num(o["dmgAp"]),
            DmgHe = Num(o["dmgHe"]),
            DmgSap = Num(o["dmgSap"]),
            DmgMain = Num(o["dmgMain"]),
            DmgTorpedo = Num(o["dmgTorpedo"]),
            DmgTpdDeep = Num(o["dmgTpdDeep"]),
            DmgFire = Num(o["dmgFire"]),
            DmgFlood = Num(o["dmgFlood"]),
            DmgRam = Num(o["dmgRam"]),
            DmgSecondary = Num(o["dmgSecondary"]),
            DmgCarrier = Num(o["dmgCarrier"]),
            DmgTbomb = Num(o["dmgTbomb"]),
            DmgPlanes = Num(o["dmgPlanes"]),
            DmgPlanesByPlane = Num(o["dmgPlanesByPlane"]),
            DmgOther = Num(o["dmgOther"]),
            Fires = Int(o["fires"]),
            Floods = Int(o["floods"]),

            Kills = Int(o["kills"]),
            TeamShipsKilled = Int(o["teamShipsKilled"]),
            Citadels = Int(o["citadels"]),
            Hits = Int(o["hits"]),
            Shots = Int(o["shots"]),
            HitRate = Num(o["hitRate"]),
            HitsSource = Str(o["hitsSource"]),

            ReceivedDamage = Num(o["receivedDamage"]),
            PotentialDamage = Num(o["potentialDamage"]),
            AgroArt = Num(o["agroArt"]),
            AgroAir = Num(o["agroAir"]),
            AgroTpd = Num(o["agroTpd"]),
            AgroDbomb = Num(o["agroDbomb"]),
            TpdSpotted = Int(o["tpdSpotted"]),
            TeamCapturedPoints = Num(o["teamCapturedPoints"]),
            SettlementDistanceRaw = Num(o["settlementDistanceRaw"]),
            ReceivedFires = Int(o["receivedFires"]),
            ReceivedFloods = Int(o["receivedFloods"]),
            ReceivedHitsByArtillery = Int(o["receivedHitsByArtillery"]),
            ReceivedDamageFire = Num(o["receivedDamageFire"]),
            ReceivedDamageByHe = Num(o["receivedDamageByHe"]),
            ModuleMajorCrits = Int(o["moduleMajorCrits"]),
            ModuleBreaks = Int(o["moduleBreaks"]),
            ModuleFires = Int(o["moduleFires"]),
            ModuleFloods = Int(o["moduleFloods"]),
            CpCapturePoints = Int(o["cpCapturePoints"]),
            CpDroppedPoints = Int(o["cpDroppedPoints"]),
            PlanesKilledByPlane = Int(o["planesKilledByPlane"]),
            PlayerName = Str(o["playerName"]),
            ClanTag = Str(o["clanTag"]),

            AssistDamage = Num(o["assistDamage"]),
            ScoutingDamage = Num(o["scoutingDamage"]),
            Spots = Int(o["spots"]),
            FirstSpots = Int(o["firstSpots"]),

            RibbonTotal = Int(o["ribbonTotal"]),
            AchievementsRaw = Str(o["achievementsRaw"]),

            Credits = Num(o["credits"]),
            Exp = Num(o["exp"]),
            BaseExp = Num(o["baseExp"]),
            EconomicsBasis = Str(o["economicsBasis"]) ?? "none",
            Spendings = Num(o["spendings"]),
            CreditsModifiers = Num(o["creditsModifiers"]),
            ExpModifiers = Num(o["expModifiers"]),
            IsPremiumAccount = Bool(o["isPremiumAccount"]),
            PremiumType = Int(o["premiumType"]),
            EconomySource = Str(o["economySource"]) ?? "none",

            // ---- 反事实对照样本 + 经济分解项（2026-11-14 新增，老记录全为 null）----
            PremCredits = Num(o["premCredits"]),
            PremExp = Num(o["premExp"]),
            PremFreeExp = Num(o["premFreeExp"]),
            PremCrewExp = Num(o["premCrewExp"]),
            PremTotalCredits = Num(o["premTotalCredits"]),
            PremExpValue = Num(o["premExpValue"]),
            BaseCredits = Num(o["baseCredits"]),
            BaseBaseExp = Num(o["baseBaseExp"]),
            BaseFreeExp = Num(o["baseFreeExp"]),
            BaseCrewExp = Num(o["baseCrewExp"]),
            BaseTotalCredits = Num(o["baseTotalCredits"]),
            FreeExp = Num(o["freeExp"]),
            CrewExp = Num(o["crewExp"]),
            EliteExp = Num(o["eliteExp"]),
            AccountPoints = Num(o["accountPoints"]),
            BaseCreditsRaw = Num(o["baseCreditsRaw"]),
            BattleCredits = Num(o["battleCredits"]),
            ModsCreditsSum = Num(o["modsCreditsSum"]),
            ModsExpSum = Num(o["modsExpSum"]),
            ModsFreeExpSum = Num(o["modsFreeExpSum"]),
            ModsCrewExpSum = Num(o["modsCrewExpSum"]),
            QuestsCreditsSum = Num(o["questsCreditsSum"]),
            QuestsExpSum = Num(o["questsExpSum"]),
            CreditsPenalty = Num(o["creditsPenalty"]),
            ExpPenalty = Num(o["expPenalty"]),
            SpendingsCreditsSum = Num(o["spendingsCreditsSum"]),
            TargetShipsDamaged = Int(o["targetShipsDamaged"]),
            TargetShipsModuled = Int(o["targetShipsModuled"]),
            TargetShipsScouted = Int(o["targetShipsScouted"]),
            InteractionsRaw = o["interactionsRaw"]?.DeepClone(),

            StatsCaptured = Bool(o["statsCaptured"]) ?? Bool(o["hasStats"]) ?? false,
            ResultsCaptured = Bool(o["resultsCaptured"]) ?? Bool(o["hasResults"]) ?? false,
            StatsFileName = Str(o["statsFileName"]),
            MigratedFrom = Str(o["migratedFrom"]),
            // 读取时故意不解析 statsRaw（每局 30KB 结算原文）：统计只需要上面的扁平字段，
            // 解析原文会让浮窗 15 秒一次的刷新变慢。原文仍完整保留在 records.jsonl 里。
            StatsRaw = null,
        };

        // 绶带：新记录是 {counts:{...}} 结构的扁平化；旧记录直接是 map
        rec.Ribbons = ParseRibbons(o["ribbons"]);
        rec.Achievements = ParseStrings(o["achievements"]);
        rec.Missing = ParseStrMap(o["missing"]);
        // 加成项明细：{name: value} 两列数字的 map
        rec.CreditsModifierItems = ParseNumMap(o["creditsModifierItems"]);
        rec.ExpModifierItems = ParseNumMap(o["expModifierItems"]);
        rec.FreeExpModifierItems = ParseNumMap(o["freeExpModifierItems"]);

        // ---- 旧 schema 兜底 ----
        // 旧记录里这些字段名不一样，值本身是可用的，按语义搬过来。
        if (rec.MyDamage == null && Num(o["dealtDamage"]) is double legacyDealt && legacyDealt > 0)
        {
            // 旧 dealtDamage 来自 dmg 事件采样（20 条上限），不精确 → 标 sample
            rec.MyDamage = legacyDealt;
            rec.DamageExact = false;
            if (rec.DamageSource == "none") rec.DamageSource = "legacyEventsSample";
        }
        if (rec.BattleDamageAllSample == null && Num(o["dmgTotalAllShips"]) is double legacyAll && legacyAll > 0)
        {
            // 旧 dmgTotalAllShips = 全场总伤（含 24 人），只作为采样值保留，绝不进 MyDamage
            rec.BattleDamageAllSample = legacyAll;
        }
        if (rec.ReceivedDamage == null && Num(o["takenDamage"]) is double legacyTaken && legacyTaken > 0)
            rec.ReceivedDamage = legacyTaken;
        if (rec.ReceivedDamage == null && Num(o["receivedDamageEtc"]) is double legacyRecv && legacyRecv > 0)
            rec.ReceivedDamage = legacyRecv;
        if (rec.Kills == null && Num(o["shipsKilled"]) is double legacyKills)
            rec.Kills = (int)legacyKills;
        if (rec.DamageEventsSeen == null && Num(o["dmgRows"]) is double legacyRows)
            rec.DamageEventsSeen = (int)legacyRows;

        // 旧记录把"没采到"写成 0：0 不能当成真实值，统一回 null
        if (rec.Credits is <= 0) rec.Credits = null;
        if (rec.Exp is <= 0) rec.Exp = null;

        if (string.IsNullOrWhiteSpace(rec.Result)) rec.Result = "unknown";
        return rec;
    }

    /// <summary>一行解析失败时返回 null（不抛），调用方跳过即可。</summary>
    public static RevenueRecord? TryParse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            if (JsonNode.Parse(line) is JsonObject o) return FromJsonObject(o);
        }
        catch { /* 半行/坏行：跳过 */ }
        return null;
    }

    private static Dictionary<string, int>? ParseRibbons(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        // 新记录：{ "counts": {...} }；旧记录：直接 { key: n }
        var src = o["counts"] as JsonObject ?? o;
        var dict = new Dictionary<string, int>();
        foreach (var kv in src)
        {
            if (Num(kv.Value) is double d) dict[kv.Key] = (int)Math.Round(d);
        }
        return dict.Count > 0 ? dict : null;
    }

    private static List<string>? ParseStrings(JsonNode? node)
    {
        if (node is not JsonArray arr) return null;
        var list = new List<string>();
        foreach (var n in arr)
        {
            var s = n?.ToString();
            if (!string.IsNullOrWhiteSpace(s)) list.Add(s!);
        }
        return list.Count > 0 ? list : null;
    }

    private static Dictionary<string, string>? ParseStrMap(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        var dict = new Dictionary<string, string>();
        foreach (var kv in o)
        {
            var v = kv.Value?.ToString();
            if (!string.IsNullOrWhiteSpace(v)) dict[kv.Key] = v!;
        }
        return dict.Count > 0 ? dict : null;
    }

    /// <summary>解析 {name: value} 形式的数字 map（加成项明细用）。</summary>
    private static Dictionary<string, double>? ParseNumMap(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        var dict = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var kv in o)
        {
            if (Num(kv.Value) is double v) dict[kv.Key] = v;
        }
        return dict.Count > 0 ? dict : null;
    }

    private static string? Str(JsonNode? n)
    {
        try
        {
            if (n is JsonValue v && v.TryGetValue<string>(out var s))
                return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
            if (n == null) return null;
            var raw = n.ToString();
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        catch { return null; }
    }

    private static double? Num(JsonNode? n)
    {
        try
        {
            if (n is JsonValue v)
            {
                if (v.TryGetValue<double>(out var d)) return d;
                if (v.TryGetValue<long>(out var l)) return l;
                // 程序里直接构造的 JsonValue 可能是 int 直存（不是 JsonElement 包装），
                // 不试 int 会把它误判成"字段缺失"，导致统计全为 null。
                if (v.TryGetValue<int>(out var i32)) return i32;
                if (v.TryGetValue<bool>(out var b)) return b ? 1 : 0;
                if (v.TryGetValue<string>(out var s) &&
                    double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var p)) return p;
            }
        }
        catch { }
        return null;
    }

    private static int? Int(JsonNode? n)
    {
        var d = Num(n);
        return d.HasValue ? (int)Math.Round(d.Value) : null;
    }

    private static bool? Bool(JsonNode? n)
    {
        try
        {
            if (n is JsonValue v)
            {
                if (v.TryGetValue<bool>(out var b)) return b;
                if (v.TryGetValue<double>(out var d)) return d != 0;
                if (v.TryGetValue<string>(out var s))
                {
                    if (bool.TryParse(s, out var pb)) return pb;
                    return s switch { "1" => true, "0" => false, _ => null };
                }
            }
        }
        catch { }
        return null;
    }
}

/// <summary>
/// 一组记录（全部 / 按舰船 / 按模式 / 按地图）的统计。
///
/// 【样本不足的处理是本类的核心】
/// 需求明确要求"样本 &lt;5 时标注样本不足，不得给出会误导的平均值"，
/// 所以所有平均值在样本数 &lt; <see cref="RevenueStats.MinSample"/> 时**返回 null**，
/// 界面只能拿到 <c>DamageText</c> 这类文案方法，从根上避免有人直接把 3 局的平均当结论。
/// </summary>
public sealed class RevenueAggregate
{
    /// <summary>该组覆盖的记录数（含没有伤害数据的局）。</summary>
    public int Games { get; init; }

    public double? AvgDamage { get; init; }
    public int DamageGames { get; init; }

    /// <summary>事件采样口径的场均伤害（stats 缺失时才有值，系统性偏低）。</summary>
    public double? AvgDamageSampled { get; init; }
    public int SampledDamageGames { get; init; }

    public double? AvgReceivedDamage { get; init; }
    public int ReceivedGames { get; init; }

    public double? AvgKills { get; init; }
    public int KillGames { get; init; }

    public double? AvgCredits { get; init; }
    public int CreditsGames { get; init; }

    public double? AvgExp { get; init; }
    public int ExpGames { get; init; }

    public int Wins { get; init; }
    public int Losses { get; init; }
    public int ResultGames { get; init; }

    /// <summary>有胜负判定的局数 &lt; 5 时为 null。</summary>
    public double? WinRate => ResultGames >= RevenueStats.MinSample
        ? (double)Wins / ResultGames
        : null;

    public bool SampleEnough(int games) => games >= RevenueStats.MinSample;

    // ---- 给界面直接用的文案（避免调用方自己拼出误导性的数）----
    public string DamageText =>
        DamageGames >= RevenueStats.MinSample && AvgDamage.HasValue ? $"{AvgDamage.Value:0}"
        : SampledDamageGames >= RevenueStats.MinSample && AvgDamageSampled.HasValue
            ? $"≈{AvgDamageSampled.Value:0}（事件采样）"
            : $"样本不足（{Math.Max(DamageGames, SampledDamageGames)} 局）";

    public string ReceivedText =>
        ReceivedGames >= RevenueStats.MinSample && AvgReceivedDamage.HasValue
            ? $"{AvgReceivedDamage.Value:0}"
            : $"样本不足（{ReceivedGames} 局）";

    public string KillText =>
        KillGames >= RevenueStats.MinSample && AvgKills.HasValue
            ? $"{AvgKills.Value:0.00}"
            : $"样本不足（{KillGames} 局）";

    public string WinRateText =>
        WinRate.HasValue ? $"{WinRate.Value:P0}（{Wins}/{ResultGames}）"
        : $"样本不足（{ResultGames} 局）";

    public string CreditsText =>
        CreditsGames >= RevenueStats.MinSample && AvgCredits.HasValue
            ? $"{AvgCredits.Value:0}"
            : $"样本不足（{CreditsGames} 局）";

    public string ExpText =>
        ExpGames >= RevenueStats.MinSample && AvgExp.HasValue
            ? $"{AvgExp.Value:0}"
            : $"样本不足（{ExpGames} 局）";

    /// <summary>一句话概览（不含局数，局数由调用方补，避免"共 N 局｜N 局｜"重复）。</summary>
    public string Describe() =>
        $"场均伤害 {DamageText}｜场均承伤 {ReceivedText}｜场均击沉 {KillText}｜" +
        $"胜率 {WinRateText}｜场均银币 {CreditsText}｜场均经验 {ExpText}";

    internal static RevenueAggregate Build(IReadOnlyCollection<RevenueRecord> records)
    {
        var (exactSum, exactN) = Sum(records.Where(r => r.DamageExact).Select(r => r.MyDamage));
        // 事件采样场均只统计"非精确"的局：把精确局混进来再贴"事件采样"标签会误导。
        var (sampleSum, sampleN) = Sum(
            records.Where(r => !r.DamageExact).Select(r => r.MyDamage));
        var (recvSum, recvN) = Sum(records.Select(r => r.ReceivedDamage));
        var (killSum, killN) = Sum(records.Select(r => r.Kills.HasValue ? (double)r.Kills.Value : (double?)null));
        var (creditSum, creditN) = Sum(records.Select(r => r.Credits));
        var (expSum, expN) = Sum(records.Select(r => r.Exp));

        int wins = records.Count(r => r.Won == true);
        int losses = records.Count(r => r.Won == false);
        int result = wins + losses;

        return new RevenueAggregate
        {
            Games = records.Count,
            AvgDamage = exactN > 0 ? exactSum / exactN : null,
            DamageGames = exactN,
            AvgDamageSampled = sampleN > 0 ? sampleSum / sampleN : null,
            SampledDamageGames = sampleN,
            AvgReceivedDamage = recvN > 0 ? recvSum / recvN : null,
            ReceivedGames = recvN,
            AvgKills = killN > 0 ? killSum / killN : null,
            KillGames = killN,
            AvgCredits = creditN > 0 ? creditSum / creditN : null,
            CreditsGames = creditN,
            AvgExp = expN > 0 ? expSum / expN : null,
            ExpGames = expN,
            Wins = wins,
            Losses = losses,
            ResultGames = result,
        };
    }

    private static (double Sum, int N) Sum(IEnumerable<double?> values)
    {
        double sum = 0;
        int n = 0;
        foreach (var v in values)
        {
            if (!v.HasValue) continue;
            sum += v.Value;
            n++;
        }
        return (sum, n);
    }
}

/// <summary>按某个维度（舰船/模式/地图）分组的统计。</summary>
public sealed class RevenueGroup
{
    public string Key { get; init; } = "";
    public RevenueAggregate Stats { get; init; } = new();
}

/// <summary>趋势图上的一个点。</summary>
public sealed class RevenueTrendPoint
{
    public DateTime At { get; init; }
    public string Ship { get; init; } = "";
    public double? MyDamage { get; init; }
    public bool? Won { get; init; }
    public double? Credits { get; init; }

    public string Describe() =>
        $"{At:MM-dd HH:mm}｜{Ship}｜伤害 {(MyDamage.HasValue ? $"{MyDamage.Value:0}" : "—")}｜" +
        $"{(Won == true ? "胜" : Won == false ? "负" : "胜负未知")}";
}

/// <summary>
/// 收益统计总入口：总览 + 分组 + 趋势。
///
/// 【数据来源】
/// 全部来自 <c>%APPDATA%\WoWSBattleAssistant\revenue\records.jsonl</c>，
/// 也就是 <see cref="RevenueCollector"/> 每局追加的那一行；
/// 不在这里重新解析探针文件，保证"界面看到的"和"拟合用的"是同一份数据。
/// </summary>
public sealed class RevenueCareer
{
    public int TotalRecords { get; init; }

    /// <summary>有结算数据（银币/经验）的局数，用于提示"还差多少局才能拟合"。</summary>
    public int RecordsWithEconomy { get; init; }

    public RevenueAggregate Overall { get; init; } = new();
    public IReadOnlyList<RevenueGroup> ByShip { get; init; } = Array.Empty<RevenueGroup>();
    public IReadOnlyList<RevenueGroup> ByMode { get; init; } = Array.Empty<RevenueGroup>();
    public IReadOnlyList<RevenueGroup> ByMap { get; init; } = Array.Empty<RevenueGroup>();

    /// <summary>最近 N 局（按文件追加顺序，越靠后越新）。</summary>
    public IReadOnlyList<RevenueTrendPoint> RecentTrend { get; init; } = Array.Empty<RevenueTrendPoint>();

    /// <summary>收益页顶部的一句话。</summary>
    public string SummaryLine
    {
        get
        {
            var sb = new System.Text.StringBuilder();
            sb.Append($"共 {TotalRecords} 局");
            if (RecordsWithEconomy > 0) sb.Append($"（已采到结算 {RecordsWithEconomy} 局）");
            sb.Append("｜").Append(Overall.Describe());
            return sb.ToString();
        }
    }

    /// <summary>
    /// 拟合前的门槛提示：Tools/revenue_fit.py 要求 50+ 局**有结算 y** 的样本。
    /// 这里按"有银币或经验"的局数算，避免用总记录数骗自己（老局大多没有结算）。
    /// </summary>
    public string FitReadiness
    {
        get
        {
            int usable = RecordsWithEconomy;
            return usable >= RevenueStats.FitMinSample
                ? $"可拟合样本 {usable} 局，达到门槛（{RevenueStats.FitMinSample}+）。"
                : $"可拟合样本 {usable} 局，未达门槛（需 {RevenueStats.FitMinSample}+），还差 {RevenueStats.FitMinSample - usable} 局。";
        }
    }

    public static RevenueCareer Build(IEnumerable<RevenueRecord> records, int trend = 20)
    {
        var list = records as IReadOnlyList<RevenueRecord> ?? records.ToList();

        var byShip = BuildGroups(list, r =>
            !string.IsNullOrWhiteSpace(r.ShipDisplay) ? r.ShipDisplay!
            : !string.IsNullOrWhiteSpace(r.ShipInternal) ? r.ShipInternal!
            : "未知舰船");

        var byMode = BuildGroups(list, r =>
            !string.IsNullOrWhiteSpace(r.Mode) ? r.Mode! : "未知模式");

        var byMap = BuildGroups(list, r =>
            !string.IsNullOrWhiteSpace(r.Map) ? r.Map! : "未知地图");

        var trendPoints = list
            .TakeLast(Math.Max(1, trend))
            .Select(r => new RevenueTrendPoint
            {
                At = ParseTime(r.CollectedAt),
                Ship = !string.IsNullOrWhiteSpace(r.ShipDisplay) ? r.ShipDisplay! : (r.ShipInternal ?? ""),
                MyDamage = r.MyDamage,
                Won = r.Won,
                Credits = r.Credits,
            })
            .ToList();

        return new RevenueCareer
        {
            TotalRecords = list.Count,
            RecordsWithEconomy = list.Count(r => r.Credits.HasValue || r.Exp.HasValue),
            Overall = RevenueAggregate.Build(list),
            ByShip = byShip,
            ByMode = byMode,
            ByMap = byMap,
            RecentTrend = trendPoints,
        };
    }

    private static IReadOnlyList<RevenueGroup> BuildGroups(
        IReadOnlyList<RevenueRecord> records, Func<RevenueRecord, string> keySelector)
    {
        return records
            .GroupBy(keySelector, StringComparer.OrdinalIgnoreCase)
            .Select(g => new RevenueGroup
            {
                Key = g.Key,
                Stats = RevenueAggregate.Build(g.ToList()),
            })
            .OrderByDescending(g => g.Stats.Games)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static DateTime ParseTime(string s)
    {
        if (DateTime.TryParseExact(s, "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
            return t;
        return DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t2)
            ? t2 : DateTime.MinValue;
    }
}

/// <summary>
/// 单个字段的缺失统计（收益页「字段缺失率」那一行）。
/// </summary>
public sealed class RevenueFieldGap
{
    /// <summary>字段名（与 RevenueRecord 的属性名对应，小驼峰）。</summary>
    public string Field { get; init; } = "";

    /// <summary>中文含义（界面直接显示，不在这里做翻译）。</summary>
    public string Label { get; init; } = "";

    public int Missing { get; init; }
    public int Total { get; init; }

    /// <summary>缺失率 0~1。Total 为 0 时是 0（不除零）。</summary>
    public double MissingRate => Total > 0 ? (double)Missing / Total : 0;

    /// <summary>"缺 N 局（P%）"。</summary>
    public string Text => Total == 0
        ? "无数据"
        : $"{MissingRate:P0}（{Missing}/{Total} 缺）";
}

/// <summary>
/// 数据质量报告：判断「还差多少局才能拟合」的依据。
///
/// 【为什么要单独一个类】
/// 以前界面只有一句"可拟合样本 N 局"，用户不知道**为什么**不够。
/// 这里把「哪一局有结算」「哪个字段没采到」「agro 算得对不对」都算成可显示的结构，
/// 界面只负责拼字，不重复业务判断。
/// </summary>
public sealed class RevenueQualityReport
{
    public int TotalRecords { get; init; }

    /// <summary>捕获到结算文件（stats 系列）的局数。</summary>
    public int StatsCaptured { get; init; }

    public int CreditsAvailable { get; init; }
    public int ExpAvailable { get; init; }

    /// <summary>拟合门槛用的可用样本数（银币或经验至少一个有）。</summary>
    public int FitUsable { get; init; }

    /// <summary>能否开始拟合。</summary>
    public bool FitReady => FitUsable >= RevenueStats.FitMinSample;

    /// <summary>还差多少局（已达门槛为 0）。</summary>
    public int StillNeeded => Math.Max(0, RevenueStats.FitMinSample - FitUsable);

    /// <summary>字段缺失率排行（已按缺失率降序）。</summary>
    public IReadOnlyList<RevenueFieldGap> FieldGaps { get; init; } = Array.Empty<RevenueFieldGap>();

    /// <summary>潜在伤害口径校验：有 agro 分项的局数。</summary>
    public int AgroGames { get; init; }

    /// <summary>其中 potentialDamage == agro_art + agro_air 成立（容差 0.5）的局数。</summary>
    public int AgroConsistent { get; init; }

    public string StatsText => TotalRecords == 0
        ? "0 局"
        : $"{StatsCaptured}/{TotalRecords}（{((double)StatsCaptured / TotalRecords):P0}）";

    /// <summary>一行结论：能不能拟合 / 还差多少。</summary>
    public string ReadinessText => TotalRecords == 0
        ? $"还没有采集到对局（需 {RevenueStats.FitMinSample} 局才能拟合）。"
        : FitReady
            ? $"可拟合样本 {FitUsable} 局，已达门槛（{RevenueStats.FitMinSample}+）。"
            : $"可拟合样本 {FitUsable} 局，未达门槛（需 {RevenueStats.FitMinSample}+），还差 {StillNeeded} 局。";

    public string AgroText => AgroGames == 0
        ? "潜在伤害：还没解析到 agro 分项"
        : AgroConsistent == AgroGames
            ? $"潜在伤害口径正确（{AgroConsistent} 局均满足 art+tpd+air+dbomb = total）"
            : $"潜在伤害口径存疑（{AgroConsistent}/{AgroGames} 局满足 art+tpd+air+dbomb = total）";

    /// <summary>给界面用的缺失率排行文案（最多 6 条，避免撑爆页面）。</summary>
    public string FieldGapText
    {
        get
        {
            var worst = FieldGaps.Where(g => g.Missing > 0).Take(6).ToList();
            return worst.Count == 0
                ? "关键字段：全部齐全"
                : "缺失率最高：" + string.Join("｜", worst.Select(g => $"{g.Label} {g.MissingRate:P0}"));
        }
    }

    /// <summary>
    /// 从记录构造。缺失率只看 <see cref="CriticalFields"/> 里的关键字段
    /// （全字段上百个，全列出来没人看，而且大部分字段本来就永远采不到）。
    /// </summary>
    public static RevenueQualityReport Build(IReadOnlyList<RevenueRecord> records)
    {
        var n = records.Count;
        if (n == 0) return new RevenueQualityReport();

        var gaps = new List<RevenueFieldGap>(CriticalFields.Length);
        foreach (var (field, label, probe) in CriticalFields)
        {
            int missing = 0;
            foreach (var r in records) if (!probe(r)) missing++;
            gaps.Add(new RevenueFieldGap
            {
                Field = field,
                Label = label,
                Missing = missing,
                Total = n,
            });
        }
        gaps.Sort((a, b) =>
        {
            var c = b.MissingRate.CompareTo(a.MissingRate);
            return c != 0 ? c : string.CompareOrdinal(a.Field, b.Field);
        });

        int agroGames = 0, agroOk = 0;
        foreach (var r in records)
        {
            if (!r.AgroArt.HasValue && !r.AgroAir.HasValue
                && !r.AgroTpd.HasValue && !r.AgroDbomb.HasValue) continue;
            agroGames++;
            if (!r.PotentialDamage.HasValue) continue;
            // 2026-11-15 口径修正：agro_total = art+tpd+air+dbomb 四项之和（实测精确相等）。
            double expect = (r.AgroArt ?? 0) + (r.AgroAir ?? 0)
                          + (r.AgroTpd ?? 0) + (r.AgroDbomb ?? 0);
            if (Math.Abs(r.PotentialDamage.Value - expect) <= 0.5) agroOk++;
        }

        return new RevenueQualityReport
        {
            TotalRecords = n,
            StatsCaptured = records.Count(r => r.StatsCaptured),
            CreditsAvailable = records.Count(r => r.Credits.HasValue),
            ExpAvailable = records.Count(r => r.Exp.HasValue),
            FitUsable = records.Count(r => r.Credits.HasValue || r.Exp.HasValue),
            AgroGames = agroGames,
            AgroConsistent = agroOk,
            FieldGaps = gaps,
        };
    }

    /// <summary>
    /// 关键字段清单：(字段名, 中文含义, 是否有值)。
    /// 顺序不重要（后面会按缺失率重排），但这里列的是"缺了就不该拟合"的那批。
    /// </summary>
    private static readonly (string Field, string Label, Func<RevenueRecord, bool> Probe)[] CriticalFields =
    {
        ("myDamage", "我方伤害", r => r.MyDamage.HasValue),
        ("potentialDamage", "潜在伤害", r => r.PotentialDamage.HasValue),
        ("agroArt", "火炮仇恨", r => r.AgroArt.HasValue),
        ("agroAir", "航空仇恨", r => r.AgroAir.HasValue),
        ("dmgMain", "主炮伤害", r => r.DmgMain.HasValue),
        ("receivedDamage", "承受伤害", r => r.ReceivedDamage.HasValue),
        ("kills", "击沉", r => r.Kills.HasValue),
        ("firstSpots", "首亮", r => r.FirstSpots.HasValue),
        ("ribbonTotal", "绶带总数", r => r.RibbonTotal.HasValue),
        ("shipTier", "舰船等级", r => r.ShipTier.HasValue),
        ("durationSec", "对局时长", r => r.DurationSec.HasValue),
    };
}

/// <summary>收益统计的静态入口（读取 + 构造成 <see cref="RevenueCareer"/>）。</summary>
public static class RevenueStats
{
    /// <summary>
    /// 最小样本数。低于它一律只输出"样本不足"，不给平均值 —— 3 局的场均没有任何统计意义。
    /// 与 Tools/revenue_fit.py 的 50 局门槛是两回事：5 局是"能不能显示"，50 局是"能不能拟合"。
    /// </summary>
    public const int MinSample = 5;

    /// <summary>拟合门槛（和 revenue_fit.py 保持一致）。</summary>
    public const int FitMinSample = 50;
    /// <summary>读全部记录并构造统计（默认取最近 20 局做趋势）。</summary>
    public static RevenueCareer LoadCareer(int trend = 20)
    {
        try
        {
            return RevenueCareer.Build(RevenueCollector.LoadRecordObjects(0), trend);
        }
        catch (Exception ex)
        {
            AppLog.Warn("收益统计构造失败: " + ex.Message);
            return RevenueCareer.Build(Array.Empty<RevenueRecord>());
        }
    }

    /// <summary>样本不足时统一格式化成 "样本不足（N 局）"。</summary>
    public static string SampleNote(int n) =>
        n >= MinSample ? $"{n} 局" : $"样本不足（{n} 局 < {MinSample}）";

    /// <summary>
    /// 构造数据质量报告（收益页显示"局数 / 是否足够 / 字段缺失率 / 最近一局明细"用）。
    /// 任何异常都吞掉并返回空报告 —— 收益页是辅助信息，绝不能把主界面搞崩。
    /// </summary>
    public static RevenueQualityReport LoadQualityReport()
    {
        try
        {
            return RevenueQualityReport.Build(RevenueCollector.LoadRecordObjects(0));
        }
        catch (Exception ex)
        {
            AppLog.Warn("收益质量报告构造失败: " + ex.Message);
            return new RevenueQualityReport();
        }
    }
}
