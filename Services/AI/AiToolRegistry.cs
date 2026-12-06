using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services.AI.Sessions;

namespace WoWSBattleAssistant.Services.AI;

// ============================================================
//  AI 工具注册表（2026-11-14）
//
//  【为什么要有它】
//  旧方案（Services/AI/AiToolProtocol.cs）是「让模型输出 JSON 描述要调什么工具」的土办法，
//  只能取数、不能执行、还要靠字符串解析。官方 API 支持标准 function calling 之后，
//  工具的定义/校验/执行应该集中在一处，两个会话（智驾 / 参谋）共用同一张表。
//
//  【设计要点】
//    · 工具**定义**（name/description/JSON Schema）与**执行器**（handler）一起注册；
//    · 每个工具都有严格 JSON Schema（type/properties/required/additionalProperties:false 写全），
//      以后把 EnableStrictSchemas 打开即可走官方 strict 模式（需 base_url 走 /beta）；
//    · InvokeAsync 统一做参数校验 + try/catch，异常转成一句给模型看的中文，**绝不抛到会话层**；
//    · 数据来源全部依赖注入（IAiBattleDataProvider / IAiInputExecutor / Func<BattleSnapshot>），
//      工具层不 new 服务、不碰 ShellWindow；
//    · 工具表可以单例（AiToolRegistry.Shared），会话必须可多实例。
//
//  【权限边界】
//    · 读类工具：两个会话都能用；
//    · 写类工具：pilotOnly=true，只有智驾会话能看到；主炮/鱼雷/锁定还要求 AllowWeapons=true；
//    · 本软件工具：assistantOnly=true，只有参谋会话能看到。
// ============================================================

/// <summary>工具注册表。默认构造即注册第一批内置工具；两个会话共用 <see cref="Shared"/>。</summary>
public sealed class AiToolRegistry
{
    /// <summary>一个已注册工具。对模型只暴露前四项，其余是宿主侧的路由/权限信息。</summary>
    private sealed class ToolEntry
    {
        public string Name { get; init; } = "";
        public string Description { get; init; } = "";
        public string ParametersJsonSchema { get; init; } = NoArgsSchema;
        public Func<JsonObject, CancellationToken, Task<string>> Handler { get; init; } = (_, _) => Task.FromResult("");
        public bool PilotOnly { get; init; }
        public bool AssistantOnly { get; init; }
        public bool RequiresWeapons { get; init; }
        public bool Strict { get; init; }
    }

    // ---------------------------------------------------------------- 严格 JSON Schema
    // 全部满足官方 strict 要求：object + properties + required + additionalProperties:false。
    // 没有参数的工具用空 properties + 空 required，这样开 strict 也不会被拒。

    private const string NoArgsSchema =
        """{"type":"object","properties":{},"required":[],"additionalProperties":false}""";

    private const string ThrottleSchema =
        """{"type":"object","properties":{"gear":{"type":"integer","enum":[-1,0,1,2,3,4],"description":"-1=后退一档，0=停车，1~4=前进一至四档"}},"required":["gear"],"additionalProperties":false}""";

    private const string RudderSchema =
        """{"type":"object","properties":{"normalized":{"type":"number","minimum":-1,"maximum":1,"description":"-1=满左舵，0=回正，+1=满右舵"}},"required":["normalized"],"additionalProperties":false}""";

    private const string BearingSchema =
        """{"type":"object","properties":{"bearing_deg":{"type":"number","minimum":0,"maximum":360,"description":"罗盘方位角，正北=0，顺时针"}},"required":["bearing_deg"],"additionalProperties":false}""";

    private const string AmmoSchema =
        """{"type":"object","properties":{"ammo":{"type":"string","enum":["ap","he","sap","torpedo"],"description":"弹种：ap=穿甲弹，he=高爆弹，sap=半穿甲弹，torpedo=鱼雷"}},"required":["ammo"],"additionalProperties":false}""";

    private const string TorpedoSchema =
        """{"type":"object","properties":{"spread":{"type":"string","enum":["narrow","wide","single"],"description":"narrow=窄角齐射，wide=宽角扇面，single=单发"}},"required":["spread"],"additionalProperties":false}""";

    private const string ConsumableSchema =
        """{"type":"object","properties":{"slot":{"type":"integer","enum":[1,2,3,4,5],"description":"消耗品槽位 1~5"}},"required":["slot"],"additionalProperties":false}""";

    private const string LockTargetSchema =
        """{"type":"object","properties":{"vehicle_id":{"type":"integer","minimum":0,"description":"目标载具 id（从 get_enemies 的 vehicle_id 取）"}},"required":["vehicle_id"],"additionalProperties":false}""";

    private const string SetFeatureSchema =
        """{"type":"object","properties":{"name":{"type":"string","description":"本软件功能名，例如 autopilot、live_aim、route_overlay"},"on":{"type":"boolean","description":"true=开启，false=关闭"}},"required":["name","on"],"additionalProperties":false}""";

    private const string WebSearchSchema =
        """{"type":"object","properties":{"query":{"type":"string","description":"搜索关键词，可用 site: / lang: 等语法"}},"required":["query"],"additionalProperties":false}""";

    // ---------------------------------------------------------------- 状态

    private readonly object _gate = new();
    private readonly Dictionary<string, ToolEntry> _tools = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    /// <summary>单例：两个会话共用同一张工具表（会话本身仍然各自 new）。</summary>
    public static AiToolRegistry Shared { get; } = new();

    /// <summary>战况快照入口（优先于 <see cref="DataProvider"/> 的 GetSnapshot）。</summary>
    public Func<BattleSnapshot>? SnapshotProvider { get; set; }

    /// <summary>战斗数据提供者（读类工具的数据来源）。</summary>
    public IAiBattleDataProvider? DataProvider { get; private set; }

    /// <summary>智驾写操作执行器。</summary>
    public IAiInputExecutor? InputExecutor { get; private set; }

    /// <summary>本软件功能开关（参数：功能名、是否开启），由调用方注入。</summary>
    public Func<string, bool, Task<string>>? FeatureSwitch { get; private set; }

    /// <summary>联网搜索/抓取通道（通常就是当前的 IAiChatTransport）。</summary>
    public IAiChatTransport? Transport { get; private set; }

    /// <summary>
    /// 是否允许主炮/鱼雷/锁定入列工具清单。用户明确要求先空着，默认 false：
    /// 三个工具照常注册（代码路径已验证），但不发给模型，模型不会尝试开火。
    /// </summary>
    public bool AllowWeapons { get; set; }

    /// <summary>是否给所有工具打 strict=true（需要 Official API 的 /beta base_url，官方仍标 Beta）。</summary>
    public bool EnableStrictSchemas { get; set; }

    public AiToolRegistry()
    {
        RegisterReadTools();
        RegisterPilotTools();
        RegisterAssistantTools();
    }

    // ---------------------------------------------------------------- 依赖注入

    /// <summary>注入工具的数据/执行来源。启动期调一次即可；传 null 的项保持原值。</summary>
    public void Configure(
        IAiBattleDataProvider? dataProvider = null,
        IAiInputExecutor? inputExecutor = null,
        Func<string, bool, Task<string>>? featureSwitch = null,
        IAiChatTransport? transport = null,
        Func<BattleSnapshot>? snapshotProvider = null)
    {
        if (dataProvider != null) DataProvider = dataProvider;
        if (inputExecutor != null) InputExecutor = inputExecutor;
        if (featureSwitch != null) FeatureSwitch = featureSwitch;
        if (transport != null) Transport = transport;
        if (snapshotProvider != null) SnapshotProvider = snapshotProvider;
    }

    // ================================================================ 启动期接线（P0-7）
    //
    // P0-7: 见 docs\AI核心审查_20261114.md —— 全仓库没有任何一处给这个单例接线，
    // 于是 InputExecutor 永远是 null：模型看到的写工具一调就失败。
    // 接线代码本来该写在 ShellWindow 初始化里，但那个文件不在本次可改范围，
    // 所以把"接线"做成一个**自包含的静态入口**，接线方在启动期调一行即可：
    //
    //     AiToolRegistry.TryAutoConfigure(_probe, () => _settings, deepSeekClient);
    //
    // 之后按需（用户打开「AI 智驾」时）再调：
    //     AiToolRegistry.Shared.AllowWeapons = ...;      // 主炮/鱼雷/锁定，默认 false
    //     ChatPanelWindow.DefaultSessionFactory = role =>
    //         role == AiChatRole.Pilot
    //             ? new PilotAiSession(deepSeekClient, AiToolRegistry.Shared, CaptureScreenAsync, CaptureMinimapAsync)
    //             : new AssistantAiSession(deepSeekClient, AiToolRegistry.Shared, enableWebSearch: true);
    //
    // **接线顺序要求**：P0-1/P0-2/P0-3/P0-6/P0-9 的修复必须先生效（本次已全部落进代码）：
    // 只要 EnableAiPilot 没开，闸门就会拒绝一切写操作，所以提前接线本身是安全的。

    /// <summary>已接线的那次配置（便于排障/测试判断是否重复接线）。</summary>
    public static AiInputExecutor? AutoConfiguredInput { get; private set; }

    /// <summary>
    /// 用探针 + 设置 + 传输层把单例接好。幂等：重复调用只会替换执行器（旧的会被标记为失效）。
    /// 未接线时写工具不会出现在工具清单里（见 <see cref="BuildToolDefs"/>），所以模型不会撞墙。
    /// </summary>
    /// <param name="probe">探针（判"是否在对局中"）。</param>
    /// <param name="settings">设置读取委托（每次闸门检查都重新读，用户勾选立刻生效）。</param>
    /// <param name="transport">AI 传输层（联网搜索等工具用；可空）。</param>
    /// <param name="dataProvider">读类工具的数据源（可空）。</param>
    /// <param name="featureSwitch">本软件功能开关（参谋会话的 set_feature 用；可空）。</param>
    public static AiInputExecutor? TryAutoConfigure(
        ProbeDataMonitor? probe,
        Func<AppSettings>? settings,
        IAiChatTransport? transport = null,
        IAiBattleDataProvider? dataProvider = null,
        Func<string, bool, Task<string>>? featureSwitch = null,
        Func<BattleSnapshot>? snapshotProvider = null)
    {
        if (probe == null || settings == null)
        {
            AppLog.Warn("AI 工具注册表未接线：探针或设置不可用，智驾写工具保持隐藏（只读模式）。");
            return null;
        }

        try
        {
            var input = AiInputExecutor.CreateForProbe(probe, settings);
            Shared.Configure(dataProvider, input, featureSwitch, transport, snapshotProvider);
            AutoConfiguredInput = input;
            AppLog.Info("AI 工具注册表已接线：智驾写工具已注册（是否真的能动键鼠由设置里的「AI 智驾」开关决定，默认关闭）");
            return input;
        }
        catch (Exception ex)
        {
            AppLog.Warn("AI 工具注册表接线失败（保持只读模式）：" + ex.Message);
            return null;
        }
    }

    // ---------------------------------------------------------------- 注册 API

    /// <summary>
    /// 注册一个工具。重名会覆盖旧定义并写一条 WARN（插件式扩展时也走这里）。
    /// </summary>
    /// <param name="name">工具名（snake_case，发给模型的名字）。</param>
    /// <param name="description">给模型看的用途说明，写清楚「什么时候该调」。</param>
    /// <param name="parametersJsonSchema">严格 JSON Schema 文本。</param>
    /// <param name="handler">执行体；参数已校验，异常会被 <see cref="InvokeAsync"/> 兜住。</param>
    /// <param name="pilotOnly">true = 只有智驾会话可见。</param>
    /// <param name="strict">是否要求模型严格按 schema 输出（需 /beta）。</param>
    public void Register(string name, string description, string parametersJsonSchema,
        Func<JsonObject, CancellationToken, Task<string>> handler,
        bool pilotOnly = false, bool strict = false)
        => RegisterCore(name, description, parametersJsonSchema, handler,
            pilotOnly, assistantOnly: false, requiresWeapons: false, strict);

    /// <summary>注册「只能参谋会话用」的工具（开关本软件功能、联网搜索）。</summary>
    public void RegisterAssistantTool(string name, string description, string parametersJsonSchema,
        Func<JsonObject, CancellationToken, Task<string>> handler, bool strict = false)
        => RegisterCore(name, description, parametersJsonSchema, handler,
            pilotOnly: false, assistantOnly: true, requiresWeapons: false, strict);

    /// <summary>注册武器类工具：只有智驾可用，且要 <see cref="AllowWeapons"/> 打开才进清单。</summary>
    public void RegisterPilotWeapon(string name, string description, string parametersJsonSchema,
        Func<JsonObject, CancellationToken, Task<string>> handler, bool strict = false)
        => RegisterCore(name, description, parametersJsonSchema, handler,
            pilotOnly: true, assistantOnly: false, requiresWeapons: true, strict);

    private void RegisterCore(string name, string description, string parametersJsonSchema,
        Func<JsonObject, CancellationToken, Task<string>> handler,
        bool pilotOnly, bool assistantOnly, bool requiresWeapons, bool strict)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("工具名不能为空。", nameof(name));
        if (handler == null) throw new ArgumentNullException(nameof(handler));
        if (string.IsNullOrWhiteSpace(parametersJsonSchema))
            throw new ArgumentException("必须提供 JSON Schema。", nameof(parametersJsonSchema));

        var entry = new ToolEntry
        {
            Name = name.Trim(),
            Description = description ?? "",
            ParametersJsonSchema = parametersJsonSchema,
            Handler = handler,
            PilotOnly = pilotOnly,
            AssistantOnly = assistantOnly,
            RequiresWeapons = requiresWeapons,
            Strict = strict,
        };

        lock (_gate)
        {
            if (_tools.ContainsKey(entry.Name))
                AppLog.Warn($"AI 工具「{entry.Name}」重复注册，已覆盖旧定义。");
            _tools[entry.Name] = entry;
        }
    }

    /// <summary>当前是否注册过某工具（含被权限过滤掉的）。</summary>
    public bool Contains(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        lock (_gate) return _tools.ContainsKey(name.Trim());
    }

    /// <summary>所有已注册工具名（不过滤权限；排障用）。</summary>
    public IReadOnlyList<string> GetRegisteredNames()
    {
        lock (_gate) return _tools.Keys.OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// 构造给 <see cref="AiChatRequest.Tools"/> 的工具定义列表。
    /// </summary>
    /// <param name="forPilot">true = 智驾会话（含写操作，但武器要 AllowWeapons）；false = 参谋会话。</param>
    public IReadOnlyList<AiToolDef> BuildToolDefs(bool forPilot)
    {
        List<ToolEntry> entries;
        lock (_gate) entries = _tools.Values.ToList();

        // P0-7: 见 docs\AI核心审查_20261114.md —— 执行器没接上时，写工具**根本不发给模型**。
        // 以前是把 8 个写工具照样发给模型，模型一调就是"只读模式，无法执行"，报错文案看起来像临时故障，
        // 于是反复重试（每轮最多 6 轮 × 若干工具），白烧 token。
        // 现在 readOnly（= 没有执行器）只保留读工具，模型永远不去撞这堵墙。
        bool canWrite = forPilot && InputExecutor != null;

        return entries
            .Where(e => forPilot ? !e.AssistantOnly : !e.PilotOnly)
            .Where(e => !e.RequiresWeapons || (forPilot && AllowWeapons && canWrite))
            .Where(e => canWrite || !IsWriteTool(e))
            .OrderBy(e => e.Name, StringComparer.Ordinal)
            .Select(e => new AiToolDef
            {
                Name = e.Name,
                Description = e.Description,
                ParametersJsonSchema = e.ParametersJsonSchema,
                Strict = EnableStrictSchemas || e.Strict,
            })
            .ToList();
    }

    /// <summary>写类工具 = 智驾专用且不需要武器的那些（set_throttle / set_rudder / turn_to_bearing / stop / use_consumable / select_ammo / look_at_bearing）。</summary>
    private static bool IsWriteTool(ToolEntry entry) => entry.PilotOnly && !entry.RequiresWeapons;

    // ---------------------------------------------------------------- 统一执行入口

    /// <summary>
    /// 执行一次工具调用。参数校验、JSON 解析、异常兜底全在这里，返回值永远可以直接塞进 role=tool。
    /// 只有「调用方主动取消」会抛 <see cref="OperationCanceledException"/>（让整个会话停下）。
    /// </summary>
    public async Task<string> InvokeAsync(string name, string argumentsJson, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) return "工具名为空，已忽略。";

        ToolEntry? entry;
        lock (_gate) _tools.TryGetValue(name.Trim(), out entry);
        if (entry == null)
            return $"未知工具「{name.Trim()}」。只能调用工具清单里列出的工具。";

        JsonObject args;
        try
        {
            if (string.IsNullOrWhiteSpace(argumentsJson))
            {
                args = new JsonObject();
            }
            else
            {
                var node = JsonNode.Parse(argumentsJson);
                if (node is not JsonObject obj)
                    return $"工具「{entry.Name}」的参数必须是 JSON 对象，收到的是：{Shorten(argumentsJson, 200)}";
                args = obj;
            }
        }
        catch (JsonException ex)
        {
            return $"工具「{entry.Name}」的参数不是合法 JSON：{ex.Message}";
        }

        var validationError = ValidateArguments(args, entry.ParametersJsonSchema);
        if (validationError != null)
            return $"工具「{entry.Name}」参数不符合 schema：{validationError}";

        try
        {
            var output = await entry.Handler(args, ct).ConfigureAwait(false);
            return string.IsNullOrWhiteSpace(output)
                ? $"（工具「{entry.Name}」没有返回内容。）"
                : Shorten(output, 16000);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"AI 工具「{entry.Name}」执行失败: {ex.Message}");
            return $"工具「{entry.Name}」执行失败：{ex.Message}";
        }
    }

    // ================================================================
    //  读类工具（两个会话都可用）
    // ================================================================

    private void RegisterReadTools()
    {
        Register("get_snapshot",
            "取当前战况快照：是否在对局、地图、战斗时间、本舰、敌舰、友舰、坐标、可见性。每次决策前先调这个。",
            NoArgsSchema, (_, _) => Task.FromResult(SnapshotJson()));

        Register("get_self",
            "取本舰状态：血量、位置、可见性、距离最近敌人的情况。",
            NoArgsSchema, (_, _) => Task.FromResult(SelfJson()));

        Register("get_enemies",
            "取敌舰列表：舰名、舰种、等级、血量%、距离、方位、航向、航速、是否点亮。",
            NoArgsSchema, (_, _) => Task.FromResult(EnemiesJson()));

        Register("get_priority",
            "取优先目标分解得分：本地加权（仇恨/距离/残血/威胁/航向/火力）后的集火顺序。",
            NoArgsSchema, (_, _) => Task.FromResult(PriorityJson()));

        Register("get_damage_sources",
            "取「谁在打我」：按攻击者累计伤害排行。",
            NoArgsSchema, (_, _) => Task.FromResult(SectionJson(DataProvider?.GetDamageSources(), "伤害来源")));

        Register("get_cross_mountain",
            "取跨山判定：对当前优先目标的弹道与陆地遮挡结论。",
            NoArgsSchema, (_, _) => Task.FromResult(SectionJson(DataProvider?.GetCrossMountain(), "跨山判定")));

        Register("get_ship_info",
            "取我方战舰参数：主炮、鱼雷、血量、机动、隐蔽等（来自官方数据）。",
            NoArgsSchema, (_, _) => Task.FromResult(SectionJson(DataProvider?.GetShipInfo(), "舰船参数")));

        Register("get_economy",
            "取本局收益估算：伤害、银币收入、支出、经验。",
            NoArgsSchema, (_, _) => Task.FromResult(SectionJson(DataProvider?.GetEconomy(), "收益")));

        Register("get_sanction",
            "取服务器制裁系数（0.1~3，1=正常）与三项偏差明细。",
            NoArgsSchema, (_, _) => Task.FromResult(SectionJson(DataProvider?.GetSanction(), "制裁系数")));

        Register("get_ammo",
            "取弹药状态：当前弹种、可选弹种、穿深/标伤等。",
            NoArgsSchema, (_, _) => Task.FromResult(SectionJson(DataProvider?.GetAmmo(), "弹药")));

        Register("get_consumables",
            "取消耗品状态：各槽位剩余数量与冷却。",
            NoArgsSchema, (_, _) => Task.FromResult(SectionJson(DataProvider?.GetConsumables(), "消耗品")));

        Register("get_map_info",
            "取地图信息：地图名、尺寸、边界、己方出生方向、关键点位。",
            NoArgsSchema, (_, _) => Task.FromResult(MapInfoJson()));

        Register("get_time",
            "取时间：本机时间、本局已进行/剩余时间。",
            NoArgsSchema, (_, _) => Task.FromResult(TimeJson()));

        // 图片附件由会话层加进本轮 user 消息；工具层只负责告诉模型「图已经在了」，不在这里截屏。
        Register("get_screen_image",
            "取全屏战斗画面截图。图片会随本轮消息附给你，本工具只确认「图片已附加」。",
            NoArgsSchema, (_, _) => Task.FromResult(
                "图片已附加在本轮消息里（全屏战斗画面，detail=low）。直接看附图即可，不要重复请求同一张图。"));

        Register("get_minimap_image",
            "取小地图截图（含岛屿与相对位置）。图片会随本轮消息附给你，本工具只确认「图片已附加」。",
            NoArgsSchema, (_, _) => Task.FromResult(
                "图片已附加在本轮消息里（小地图，detail=original）。直接看附图判断相对位置与岛屿遮挡即可。"));
    }

    // ================================================================
    //  写类工具（智驾专用，转调 IAiInputExecutor）
    // ================================================================

    private void RegisterPilotTools()
    {
        Register("set_throttle", "设定油门档位：-1 后退一档，0 停车，1~4 前进一至四档。",
            ThrottleSchema, WriteTool((input, args, ct) =>
            {
                if (!TryGetInt(args, "gear", out var gear)) return Task.FromResult(AiActionResult.Fail("缺少 gear 参数。"));
                return input.SetThrottleAsync(gear, ct);
            }), pilotOnly: true);

        Register("set_rudder", "打舵：-1 满左舵 … +1 满右舵，0 回正。",
            RudderSchema, WriteTool((input, args, ct) =>
            {
                if (!TryGetDouble(args, "normalized", out var value)) return Task.FromResult(AiActionResult.Fail("缺少 normalized 参数。"));
                return input.SetRudderAsync(value, ct);
            }), pilotOnly: true);

        Register("turn_to_bearing", "朝指定罗盘方位转向（0~360，正北=0，顺时针），直到接近或超时。",
            BearingSchema, WriteTool((input, args, ct) =>
            {
                if (!TryGetDouble(args, "bearing_deg", out var bearing)) return Task.FromResult(AiActionResult.Fail("缺少 bearing_deg 参数。"));
                return input.TurnToBearingAsync(bearing, ct);
            }), pilotOnly: true);

        Register("stop", "立即停船并回正舵（松油门 + 释放所有按键）。紧急情况优先用这个。",
            NoArgsSchema, WriteTool((input, _, ct) => input.StopAsync(ct)), pilotOnly: true);

        // ---- 武器：默认不加入工具清单（AllowWeapons=false），用户明确说先空着 ----
        RegisterPilotWeapon("fire_main_gun", "主炮齐射一次。仅在工具清单出现时才可用。",
            NoArgsSchema, WriteTool((input, _, ct) => input.FireMainGunAsync(ct)));

        Register("select_ammo", "切换弹种：ap / he / sap / torpedo。",
            AmmoSchema, WriteTool((input, args, ct) =>
            {
                if (!TryGetString(args, "ammo", out var ammo)) return Task.FromResult(AiActionResult.Fail("缺少 ammo 参数。"));
                return input.SelectAmmoAsync(ammo, ct);
            }), pilotOnly: true);

        RegisterPilotWeapon("launch_torpedo", "发射鱼雷：窄角 / 宽角 / 单发。仅在工具清单出现时才可用。",
            TorpedoSchema, WriteTool((input, args, ct) =>
            {
                if (!TryGetString(args, "spread", out var spread)) return Task.FromResult(AiActionResult.Fail("缺少 spread 参数。"));
                return input.LaunchTorpedoAsync(spread, ct);
            }));

        Register("use_consumable", "使用消耗品槽位（1~5）。",
            ConsumableSchema, WriteTool((input, args, ct) =>
            {
                if (!TryGetInt(args, "slot", out var slot)) return Task.FromResult(AiActionResult.Fail("缺少 slot 参数。"));
                return input.UseConsumableAsync(slot, ct);
            }), pilotOnly: true);

        Register("look_at_bearing", "把视角转到指定方位（只动鼠标，不改变航向）。",
            BearingSchema, WriteTool((input, args, ct) =>
            {
                if (!TryGetDouble(args, "bearing_deg", out var bearing)) return Task.FromResult(AiActionResult.Fail("缺少 bearing_deg 参数。"));
                return input.LookAtBearingAsync(bearing, ct);
            }), pilotOnly: true);

        RegisterPilotWeapon("lock_target", "锁定目标（游戏内 X 键）。仅在工具清单出现时才可用。",
            LockTargetSchema, WriteTool((input, args, ct) =>
            {
                if (!TryGetLong(args, "vehicle_id", out var vehicleId)) return Task.FromResult(AiActionResult.Fail("缺少 vehicle_id 参数。"));
                return input.LockTargetAsync(vehicleId, ct);
            }));
    }

    /// <summary>写操作统一包装：执行器缺失 / 不允许操作 / 失败 都翻译成模型能读的一句话。</summary>
    private Func<JsonObject, CancellationToken, Task<string>> WriteTool(
        Func<IAiInputExecutor, JsonObject, CancellationToken, Task<AiActionResult>> action)
        => async (args, ct) =>
        {
            var input = InputExecutor;
            if (input == null) return ReadOnlyToolMessage;
            if (!input.CanOperate) return $"当前不能操作：{input.BlockReason}";

            var result = await action(input, args, ct).ConfigureAwait(false);
            return result.Ok ? result.Message : "操作被拒绝或失败：" + result.Message;
        };

    /// <summary>
    /// P0-7: 见 docs\AI核心审查_20261114.md —— 只读模式下一句话说明白，别让模型以为是"暂时性故障"。
    /// （正常情况连工具都不会发出去，这句只是纵深防御。）
    /// </summary>
    private const string ReadOnlyToolMessage =
        "该工具当前不可用：智驾执行器未接入或已被禁用（这是**稳定的只读模式**，不是临时故障）。" +
        "不要重试该工具，直接基于已有数据作答。";

    // ================================================================
    //  本软件工具（参谋专用）
    // ================================================================

    private void RegisterAssistantTools()
    {
        RegisterAssistantTool("set_feature",
            "开关本软件（WoWSBattleAssistant）的某个辅助功能，例如 autopilot / live_aim / route_overlay。",
            SetFeatureSchema, async (args, _) =>
            {
                if (!TryGetString(args, "name", out var featureName) || string.IsNullOrWhiteSpace(featureName))
                    return "缺少 name 参数。";
                if (!TryGetBool(args, "on", out var on))
                    return "缺少 on 参数。";

                var switcher = FeatureSwitch;
                if (switcher == null)
                    return "本软件功能开关未接入（没有注入 FeatureSwitch）。";

                var message = await switcher(featureName.Trim(), on).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(message)
                    ? $"已{(on ? "开启" : "关闭")}功能 {featureName.Trim()}。"
                    : message;
            });

        RegisterAssistantTool("web_search",
            "联网搜索（DeepSeek 官方搜索）：查舰船参数、机制、版本改动、攻略等外部资料。",
            WebSearchSchema, async (args, ct) =>
            {
                if (!TryGetString(args, "query", out var query) || string.IsNullOrWhiteSpace(query))
                    return "缺少 query 参数。";

                var transport = Transport;
                if (transport == null) return "联网搜索通道未接入。";

                var text = await transport.SearchAsync(query.Trim(), 5, ct).ConfigureAwait(false);
                return string.IsNullOrWhiteSpace(text)
                    ? "（联网搜索没有返回内容。）"
                    : "【联网搜索结果】\n" + text;
            });
    }

    // ================================================================
    //  读类工具的数据组装
    // ================================================================

    private const string NotInBattleText = "当前不在对局中（没有可用的战场数据）。可以正常聊天，但不要编造战场信息。";

    /// <summary>取快照；数据源异常时退化为「不在对局」，绝不把异常抛给模型。</summary>
    private BattleSnapshot CurrentSnapshot()
    {
        try
        {
            var snapshot = SnapshotProvider?.Invoke() ?? DataProvider?.GetSnapshot();
            return snapshot ?? BattleSnapshot.NotInBattle;
        }
        catch (Exception ex)
        {
            AppLog.Warn("AI 取战况快照失败: " + ex.Message);
            return BattleSnapshot.NotInBattle;
        }
    }

    private string SnapshotJson()
    {
        var snapshot = CurrentSnapshot();
        if (!snapshot.InBattle) return NotInBattleText;

        return ToJson(new
        {
            in_battle = true,
            map_name = snapshot.MapName,
            battle_time = snapshot.BattleTime,
            battle_time_seconds = snapshot.BattleTimeSeconds,
            data_age_seconds = snapshot.DataAgeSeconds,
            self = snapshot.MyShip,
            self_pos = snapshot.SelfPos,
            visibility = snapshot.Visibility,
            enemies = snapshot.Enemies,
            allies = snapshot.Allies,
        });
    }

    private string SelfJson()
    {
        var snapshot = CurrentSnapshot();
        if (!snapshot.InBattle) return NotInBattleText;
        if (snapshot.MyShip == null) return "（对局中，但本舰数据暂不可用。）";

        return ToJson(new
        {
            self = snapshot.MyShip,
            self_pos = snapshot.SelfPos,
            visibility = snapshot.Visibility,
            battle_time = snapshot.BattleTime,
        });
    }

    private string EnemiesJson()
    {
        var snapshot = CurrentSnapshot();
        if (!snapshot.InBattle) return NotInBattleText;

        return ToJson(new
        {
            in_battle = true,
            map_name = snapshot.MapName,
            count = snapshot.Enemies.Count,
            enemies = snapshot.Enemies,
            note = snapshot.Enemies.Count == 0 ? "当前没有可见敌舰（可能全灭或全部未点亮）。" : null,
        });
    }

    private string PriorityJson()
    {
        var provided = DataProvider?.GetPriorityTargets();
        if (provided != null) return provided.ToJsonString();

        var snapshot = CurrentSnapshot();
        if (!snapshot.InBattle) return NotInBattleText;

        var targets = snapshot.Enemies
            .Where(e => e.IsAlive)
            .Select(e => new
            {
                vehicle_id = e.VehicleId,
                name = e.Name,
                ship_type = e.ShipType,
                distance_m = e.DistanceMeters,
                hp_percent = e.HpPercent,
                score = Math.Round(LocalThreatScore(e), 2),
            })
            .OrderByDescending(t => t.score)
            .ToList();

        return ToJson(new
        {
            source = "local_fallback",
            note = "本地简化打分；正式评分请接入 IAiBattleDataProvider.GetPriorityTargets。",
            targets,
        });
    }

    /// <summary>本地兜底威胁分：残血 + 距离近 + 已点亮优先。</summary>
    private static double LocalThreatScore(ShipSnapshot ship)
    {
        double score = 50;
        if (ship.HpPercent is double hpPercent) score += (100 - Math.Clamp(hpPercent, 0, 100)) * 0.4;
        if (ship.DistanceMeters is double distance) score += Math.Clamp(20 - distance / 1000.0, -20, 20) * 1.5;
        if (ship.IsSpotted == true) score += 10;
        return score;
    }

    private string MapInfoJson()
    {
        var provided = DataProvider?.GetMapInfo();
        if (provided != null) return provided.ToJsonString();

        var snapshot = CurrentSnapshot();
        return ToJson(new
        {
            in_battle = snapshot.InBattle,
            map_name = snapshot.MapName,
            note = snapshot.InBattle ? null : "当前不在对局中。",
        });
    }

    private string TimeJson()
    {
        var snapshot = CurrentSnapshot();
        return ToJson(new
        {
            local_time = DateTime.Now.ToString("HH:mm:ss"),
            in_battle = snapshot.InBattle,
            battle_time = snapshot.BattleTime,
            battle_time_seconds = snapshot.BattleTimeSeconds,
        });
    }

    /// <summary>各数据源统一格式化：有数据给 JSON，没接入给一句「未接入」。</summary>
    private static string SectionJson(JsonObject? section, string label)
        => section != null
            ? section.ToJsonString()
            : $"（{label}数据源未接入或暂无数据。）";

    // ================================================================
    //  参数取值小工具
    // ================================================================

    private static bool TryGetInt(JsonObject args, string name, out int value)
    {
        value = 0;
        if (!TryGetDouble(args, name, out var number)) return false;
        value = (int)Math.Round(number);
        return true;
    }

    private static bool TryGetLong(JsonObject args, string name, out long value)
    {
        value = 0;
        if (!TryGetDouble(args, name, out var number)) return false;
        value = (long)Math.Round(number);
        return true;
    }

    private static bool TryGetDouble(JsonObject args, string name, out double value)
    {
        value = 0;
        return args.TryGetPropertyValue(name, out var node)
               && node is JsonValue jsonValue
               && jsonValue.TryGetValue<double>(out value);
    }

    private static bool TryGetString(JsonObject args, string name, out string value)
    {
        value = "";
        if (!args.TryGetPropertyValue(name, out var node) || node is not JsonValue jsonValue) return false;
        if (!jsonValue.TryGetValue<string>(out var text) || text == null) return false;
        value = text;
        return true;
    }

    private static bool TryGetBool(JsonObject args, string name, out bool value)
    {
        value = false;
        return args.TryGetPropertyValue(name, out var node)
               && node is JsonValue jsonValue
               && jsonValue.TryGetValue<bool>(out value);
    }

    // ================================================================
    //  JSON Schema 轻量校验（不引新包：只覆盖本表用到的关键字）
    // ================================================================

    private static string? ValidateArguments(JsonObject args, string schemaJson)
    {
        try
        {
            using var schemaDoc = JsonDocument.Parse(schemaJson);
            using var argsDoc = JsonDocument.Parse(args.ToJsonString());
            return ValidateArgument(argsDoc.RootElement, schemaDoc.RootElement, "$");
        }
        catch (JsonException ex)
        {
            AppLog.Warn("AI 工具 schema 解析失败: " + ex.Message);
            return null;   // schema 自己坏了不该挡住调用，交给 handler 兜底
        }
    }

    private static string? ValidateArgument(JsonElement value, JsonElement schema, string path)
    {
        if (schema.TryGetProperty("enum", out var enumElement) && enumElement.ValueKind == JsonValueKind.Array)
        {
            bool matched = enumElement.EnumerateArray().Any(item => item.GetRawText() == value.GetRawText());
            if (!matched) return $"{path} 必须是 {enumElement.GetRawText()} 之一，收到 {value.GetRawText()}";
        }

        if (!schema.TryGetProperty("type", out var typeElement) || typeElement.ValueKind != JsonValueKind.String)
            return null;

        return typeElement.GetString() switch
        {
            "object" => value.ValueKind == JsonValueKind.Object
                ? ValidateObject(value, schema, path)
                : $"{path} 应为对象",
            "array" => ValidateArray(value, schema, path),
            "string" => value.ValueKind == JsonValueKind.String ? null : $"{path} 应为字符串",
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? null : $"{path} 应为布尔值",
            "integer" => value.ValueKind != JsonValueKind.Number
                ? $"{path} 应为整数"
                : value.TryGetDouble(out var number) && number == Math.Truncate(number)
                    ? null
                    : $"{path} 应为整数",
            "number" => value.ValueKind == JsonValueKind.Number ? null : $"{path} 应为数字",
            _ => null,
        };
    }

    private static string? ValidateArray(JsonElement value, JsonElement schema, string path)
    {
        if (value.ValueKind != JsonValueKind.Array) return $"{path} 应为数组";
        if (!schema.TryGetProperty("items", out var itemsSchema)) return null;

        int index = 0;
        foreach (var item in value.EnumerateArray())
        {
            var error = ValidateArgument(item, itemsSchema, $"{path}[{index}]");
            if (error != null) return error;
            index++;
        }
        return null;
    }

    private static string? ValidateObject(JsonElement value, JsonElement schema, string path)
    {
        if (schema.TryGetProperty("required", out var requiredElement) && requiredElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in requiredElement.EnumerateArray())
            {
                var name = item.GetString();
                if (!string.IsNullOrEmpty(name) && !value.TryGetProperty(name, out _))
                    return $"{path} 缺少必填参数 {name}";
            }
        }

        var properties = schema.TryGetProperty("properties", out var propsElement)
                         && propsElement.ValueKind == JsonValueKind.Object
            ? propsElement
            : default;

        bool forbidAdditional = schema.TryGetProperty("additionalProperties", out var additionalElement)
                                && additionalElement.ValueKind == JsonValueKind.False;

        foreach (var property in value.EnumerateObject())
        {
            if (properties.ValueKind == JsonValueKind.Object
                && properties.TryGetProperty(property.Name, out var propertySchema))
            {
                var error = ValidateArgument(property.Value, propertySchema, $"{path}.{property.Name}");
                if (error != null) return error;
            }
            else if (forbidAdditional)
            {
                return $"{path} 不接受参数 {property.Name}";
            }
        }
        return null;
    }

    // ================================================================
    //  杂项
    // ================================================================

    private static string ToJson<T>(T value) => JsonSerializer.Serialize(value, JsonOptions);

    private static string Shorten(string text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max) return text;
        return text[..max] + $"…（已截断，原长 {text.Length} 字）";
    }
}
