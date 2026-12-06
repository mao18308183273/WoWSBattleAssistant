using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace WoWSBattleAssistant.Services.AI.Sessions;

// ============================================================
//  AI 双会话公共契约（2026-11-14）
//
//  一局战斗里最多开两个 AI 对话窗口：
//    · 智驾会话 PilotAiSession     —— 负责开车，读全部数据 + 执行操作；
//    · 辅助会话 AssistantAiSession —— 回答提问 / 给建议 / 开关本软件功能，不驾驶。
//  两个会话各自独立的消息历史，共用同一个 AiToolRegistry（工具表可以单例，会话必须可多实例）。
//
//  本文件放三类东西：
//    1. 数据契约：BattleSnapshot / ShipSnapshot / IAiBattleDataProvider（由调用方实现，别 new 服务）；
//    2. 消息契约：AiAttachment / AiTurnResult；
//    3. 会话基类：AiSessionBase（工具循环、插话、裁剪、附件转多模态块）。
// ============================================================

/// <summary>对话角色。决定 system prompt、可用工具集、窗口标题配色。</summary>
public enum AiChatRole
{
    /// <summary>智驾 AI：开车，有写操作权限。</summary>
    Pilot,
    /// <summary>参谋 AI：答疑与开关本软件功能，不驾驶。</summary>
    Assistant,
}

// ============================================================
//  战斗数据契约（依赖注入：调用方把真实数据源包成这些接口/委托）
// ============================================================

/// <summary>一艘战舰的最小快照。字段刻意保持克制：模型需要的是结论素材，不是全量遥测。</summary>
public sealed class ShipSnapshot
{
    /// <summary>游戏内载具 id（锁定目标用）。</summary>
    public long VehicleId { get; init; }
    /// <summary>舰名（已本地化；未知时为 null）。</summary>
    public string? Name { get; init; }
    /// <summary>舰种：战列舰/巡洋舰/驱逐舰/航空母舰/潜艇。</summary>
    public string? ShipType { get; init; }
    /// <summary>等级（1~11，未知为 null）。</summary>
    public int? Tier { get; init; }
    public bool IsAlive { get; init; } = true;
    /// <summary>当前血量；拿不到为 null。</summary>
    public double? Hp { get; init; }
    public double? MaxHp { get; init; }
    /// <summary>血量百分比（0~100）。</summary>
    public double? HpPercent { get; init; }
    /// <summary>与本舰距离（米）。</summary>
    public double? DistanceMeters { get; init; }
    /// <summary>相对本舰的方位角（0~360，正北 0，顺时针）。</summary>
    public double? BearingDeg { get; init; }
    /// <summary>航向（0~360，正北 0，顺时针）；只有回放/模组能给。</summary>
    public double? HeadingDeg { get; init; }
    /// <summary>航速（节）。</summary>
    public double? SpeedKnots { get; init; }
    /// <summary>是否被我方点亮（可见）。</summary>
    public bool? IsSpotted { get; init; }
}

/// <summary>世界坐标（米）。X 向东、Z 向北是本项目一贯约定。</summary>
public sealed class PositionSnapshot
{
    public double X { get; init; }
    public double Z { get; init; }
}

/// <summary>可见性状态。模型判断「谁在打我、我看不看得见」靠它。</summary>
public sealed class VisibilitySnapshot
{
    /// <summary>本舰是否被敌方点亮。</summary>
    public bool? SelfSpotted { get; init; }
    /// <summary>当前可见敌舰数量。</summary>
    public int? SpottedEnemies { get; init; }
    /// <summary>本舰对海被发现距离（km）。</summary>
    public double? DetectionRangeKm { get; init; }
}

/// <summary>当前战况快照。没有对局时返回 <see cref="NotInBattle"/>，绝不返回 null。</summary>
public sealed class BattleSnapshot
{
    public bool InBattle { get; init; }
    /// <summary>地图名（本地化）。</summary>
    public string? MapName { get; init; }
    /// <summary>战斗已进行/剩余时间，人类可读（例如「剩 12:34」）。</summary>
    public string? BattleTime { get; init; }
    /// <summary>战斗剩余秒数（拿得到就给）。</summary>
    public int? BattleTimeSeconds { get; init; }
    public ShipSnapshot? MyShip { get; init; }
    public IReadOnlyList<ShipSnapshot> Enemies { get; init; } = Array.Empty<ShipSnapshot>();
    public IReadOnlyList<ShipSnapshot> Allies { get; init; } = Array.Empty<ShipSnapshot>();
    public PositionSnapshot? SelfPos { get; init; }
    public VisibilitySnapshot? Visibility { get; init; }
    /// <summary>快照数据年龄（秒）；大于 2 秒时智驾应降级/拒绝操作。</summary>
    public double? DataAgeSeconds { get; init; }

    /// <summary>「当前不在对局」的规范快照。</summary>
    public static BattleSnapshot NotInBattle { get; } = new() { InBattle = false };
}

/// <summary>
/// 战斗数据提供者（依赖注入点）。
///
/// 实现方负责把游戏数据/回放/模组探针包成**只读**数据，不要在这里做任何输入注入。
/// 除 <see cref="GetSnapshot"/> 外的成员都有默认实现（返回 null），
/// 调用方只实现自己拿得到的部分即可；缺失时工具会返回「该数据源未接入」，不会崩。
/// </summary>
public interface IAiBattleDataProvider
{
    /// <summary>当前战况快照；没有对局时返回 <see cref="BattleSnapshot.NotInBattle"/>。</summary>
    BattleSnapshot GetSnapshot();

    /// <summary>我方战舰参数（主炮/鱼雷/血量/机动/隐蔽）。</summary>
    JsonObject? GetShipInfo() => null;

    /// <summary>本局收益估算（伤害/银币/经验/支出）。</summary>
    JsonObject? GetEconomy() => null;

    /// <summary>服务器制裁系数与偏差明细。</summary>
    JsonObject? GetSanction() => null;

    /// <summary>弹药状态（弹种、穿深、可选弹种）。</summary>
    JsonObject? GetAmmo() => null;

    /// <summary>消耗品状态（槽位、剩余数量、冷却）。</summary>
    JsonObject? GetConsumables() => null;

    /// <summary>地图信息（尺寸、边界、己方出生方向、关键点位）。</summary>
    JsonObject? GetMapInfo() => null;

    /// <summary>谁在打我：按攻击者累计的伤害排行。</summary>
    JsonObject? GetDamageSources() => null;

    /// <summary>跨山判定：对当前优先目标的弹道与陆地遮挡结论。</summary>
    JsonObject? GetCrossMountain() => null;

    /// <summary>优先目标分解得分（本地加权：仇恨/距离/残血/威胁/航向/火力）。</summary>
    JsonObject? GetPriorityTargets() => null;
}

// ============================================================
//  消息契约
// ============================================================

/// <summary>
/// 一轮用户消息要带的图片附件。
/// 会话层负责把它转成 <see cref="AiContentBlock.ImageBase64"/>，工具层只回答「图片已附加」。
/// </summary>
public sealed class AiAttachment
{
    /// <summary>screen / minimap / other。用于写进文字说明，模型靠它区分图是什么。</summary>
    public string Kind { get; init; } = "screen";
    /// <summary>PNG 字节。空数组视为无效附件，会话会直接忽略。</summary>
    public byte[] Png { get; init; } = Array.Empty<byte>();
    public string FileName { get; init; } = "screen.png";
    /// <summary>low / high / original / auto。小地图用 original，全屏画面用 low 省 token。</summary>
    public string Detail { get; init; } = "low";

    public static AiAttachment Screen(byte[] png)
        => new() { Kind = "screen", Png = png, FileName = $"screen_{DateTime.Now:HHmmss}.png", Detail = "low" };

    public static AiAttachment Minimap(byte[] png)
        => new() { Kind = "minimap", Png = png, FileName = $"minimap_{DateTime.Now:HHmmss}.png", Detail = "original" };

    /// <summary>给模型看的一句话说明。</summary>
    public string Describe() => Kind switch
    {
        "minimap" => "小地图（original 清晰度，用于看相对位置与岛屿）",
        "screen" => "全屏战斗画面（low 清晰度，用于看准星/血条/提示）",
        _ => Kind,
    };
}

/// <summary>一轮会话的结果。会话内部把所有异常都收成这样，不往 UI 抛。</summary>
public sealed class AiTurnResult
{
    public bool Success { get; init; }
    /// <summary>最终给用户看的文本（Success 时非空）。</summary>
    public string Text { get; init; } = "";
    /// <summary>失败原因（中文短句）。</summary>
    public string? Error { get; init; }
    /// <summary>是否被取消。取消不算失败，UI 不要弹红字。</summary>
    public bool Cancelled { get; init; }
    /// <summary>本轮一共发了几次补全请求。</summary>
    public int Rounds { get; init; }
    /// <summary>每次补全的用量（会话不落盘，由调用方/客户端负责统计）。</summary>
    public IReadOnlyList<AiUsage> Usages { get; init; } = Array.Empty<AiUsage>();
    /// <summary>本轮调用过的工具名（按调用顺序）。</summary>
    public IReadOnlyList<string> ToolCalls { get; init; } = Array.Empty<string>();
    /// <summary>最后一次补全的 finish_reason。</summary>
    public string FinishReason { get; init; } = "";

    public int PromptTokens => Usages.Sum(u => u.PromptTokens);
    public int CompletionTokens => Usages.Sum(u => u.CompletionTokens);
    public int TotalTokens => Usages.Sum(u => u.TotalTokens);
    public int CachedTokens => Usages.Sum(u => u.CachedTokens);

    public static AiTurnResult Ok(string text, int rounds, IReadOnlyList<AiUsage>? usages = null,
        IReadOnlyList<string>? toolCalls = null, string finishReason = "")
        => new()
        {
            Success = true,
            Text = text ?? "",
            Rounds = rounds,
            Usages = usages ?? Array.Empty<AiUsage>(),
            ToolCalls = toolCalls ?? Array.Empty<string>(),
            FinishReason = finishReason ?? "",
        };

    public static AiTurnResult Fail(string error, IReadOnlyList<AiUsage>? usages = null,
        IReadOnlyList<string>? toolCalls = null, int rounds = 0)
        => new()
        {
            Success = false,
            Error = string.IsNullOrWhiteSpace(error) ? "未知错误" : error,
            Rounds = rounds,
            Usages = usages ?? Array.Empty<AiUsage>(),
            ToolCalls = toolCalls ?? Array.Empty<string>(),
        };

    public static AiTurnResult CancelledResult(IReadOnlyList<AiUsage>? usages = null,
        IReadOnlyList<string>? toolCalls = null, int rounds = 0)
        => new()
        {
            Success = false,
            Cancelled = true,
            Error = "已取消",
            Rounds = rounds,
            Usages = usages ?? Array.Empty<AiUsage>(),
            ToolCalls = toolCalls ?? Array.Empty<string>(),
        };
}

// ============================================================
//  会话基类
// ============================================================

/// <summary>
/// AI 会话基类：把「工具循环 + 官方 function calling + 插话 + 历史裁剪」一次做对。
///
/// 【官方硬要求（照抄文档，别省）】
///   · 带 tools 的请求，后续每一轮都必须把历史 reasoning_content 原样回传，否则 400；
///   · 模型返回 tool_calls 后，先追加 assistant（含 tool_calls），再逐个追加 role=tool 的结果，然后重新请求；
///   · Chat Completions 不支持在对话中间插 tool 调用，但**支持插 system 消息** —— 插话就走这条路。
///
/// 【为什么会话必须可多实例】两个窗口各自独立历史、独立取消；任何 static 状态都会把两局对话搅在一起。
/// </summary>
public abstract class AiSessionBase
{
    private readonly object _gate = new();
    private readonly List<AiMessage> _messages = new();

    /// <summary>请求进行中收到的实时情报（复用已有的 next-step 队列思路）。</summary>
    private readonly PendingIntelQueue _pendingIntel = new();

    private bool _inFlight;

    protected AiSessionBase(IAiChatTransport transport, AiToolRegistry toolRegistry,
        AiChatRole role, string? systemPrompt)
    {
        ChatTransport = transport ?? throw new ArgumentNullException(nameof(transport));
        ToolRegistry = toolRegistry ?? throw new ArgumentNullException(nameof(toolRegistry));
        Role = role;
        SystemPrompt = string.IsNullOrWhiteSpace(systemPrompt) ? DefaultSystemPrompt : systemPrompt;
    }

    /// <summary>传输层（官方 API / 网页逆向 / 任意 OpenAI 兼容端点）。</summary>
    protected IAiChatTransport ChatTransport { get; }

    /// <summary>工具注册表（与另一个会话共用）。</summary>
    protected AiToolRegistry ToolRegistry { get; }

    public AiChatRole Role { get; }

    /// <summary>系统提示词。子类在构造时给角色专属版本。</summary>
    public string SystemPrompt { get; set; }

    // ---------------------------------------------------------------- 模型参数

    public string Model { get; set; } = "deepseek-flash";
    public bool Thinking { get; set; } = true;
    /// <summary>low / high / max。</summary>
    public string ReasoningEffort { get; set; } = "high";
    public int MaxOutputTokens { get; set; } = 4096;
    /// <summary>最多保留几轮用户提问（默认 12）。裁剪不会拆散 tool_calls 与 tool 结果。</summary>
    public int HistoryTurnLimit { get; set; } = 12;
    /// <summary>
    /// 最多保留几条**带图片**的 user 消息（默认 2）。
    /// P0-5: 见 docs\AI核心审查_20261114.md —— 截图按 base64 常驻历史，每张按 1024 token 计，
    /// 智驾每 3 秒一轮很快就叠到几万 token + 几十 MB 请求体（先撞 413 再撞上下文）；
    /// 更早的带图轮会被就地降级成纯文本（见 <see cref="DowngradeOldImageMessagesCore"/>）。
    /// </summary>
    public int HistoryImageTurnLimit { get; set; } = 2;

    /// <summary>
    /// 带图轮占总轮数的上限（默认 3）。
    /// P0-5: 见 docs\AI核心审查_20261114.md —— 带图轮的 token 是纯文本轮的几十倍，
    /// 所以"总的 12 轮"之外再单独给带图轮一个更紧的上限。
    /// </summary>
    public int HistoryImageTurnLimitInTotal { get; set; } = 3;

    /// <summary>工具循环上限（默认 6 轮，防模型来回刷工具把 token 烧光）。</summary>
    public int MaxToolRounds { get; set; } = 6;
    /// <summary>是否启用模型内联网工具（仅 deepseek-v4-pro 支持）。</summary>
    public bool EnableWebSearch { get; set; }

    /// <summary>
    /// 流式增量回调（P0-4）。
    /// 参数：kind = content（正文）/ reasoning（思考链）/ finish（结束原因）。
    /// **有订阅者时才走 StreamAsync**：没有订阅者就照旧用非流式，行为和以前一致。
    ///
    /// P0-4: 见 docs\AI核心审查_20261114.md —— 以前会话**硬编码非流式** CompleteAsync，
    /// 聊天面板因此看不到任何中间过程，而且工具轮的非流式补全一跑几秒，
    /// 智驾 3 秒一拍的节奏下 IsBusy 长期为真、持续"本轮跳过"。
    /// 回调里**绝不做 WPF 操作**（会在非 UI 线程被调用），接线方自己 Dispatcher 切回去。
    /// </summary>
    public Action<string, string>? OnDelta { get; set; }

    /// <summary>当前是否有一轮请求在跑。</summary>
    public bool IsBusy { get { lock (_gate) return _inFlight; } }

    /// <summary>历史消息条数（诊断用）。</summary>
    public int MessageCount { get { lock (_gate) return _messages.Count; } }

    /// <summary>默认系统提示词（子类不传时兜底）。</summary>
    protected virtual string DefaultSystemPrompt =>
        "你是一个运行在《战舰世界》玩家桌面上的 AI 助手。回答用中文，先结论后理由，不编造数据。";

    /// <summary>本会话暴露给模型的工具清单。子类一般不用重写。</summary>
    protected virtual IReadOnlyList<AiToolDef> BuildToolDefs()
        => ToolRegistry.BuildToolDefs(Role == AiChatRole.Pilot);

    // ---------------------------------------------------------------- 核心：一轮会话

    /// <summary>
    /// 发一轮用户消息并跑完整个工具循环。
    /// 绝不抛异常（取消返回 <see cref="AiTurnResult.Cancelled"/>，其它异常返回 <see cref="AiTurnResult.Fail"/>）。
    /// </summary>
    public async Task<AiTurnResult> SendAsync(string userText, IReadOnlyList<AiAttachment>? attachments, CancellationToken ct)
    {
        var hasText = !string.IsNullOrWhiteSpace(userText);
        var hasImage = attachments is { Count: > 0 } && attachments.Any(a => a.Png.Length > 0);
        if (!hasText && !hasImage) return AiTurnResult.Fail("没有可发送的内容。");

        lock (_gate)
        {
            if (_inFlight) return AiTurnResult.Fail("上一轮还在进行中，请等结束后再发。");
            _inFlight = true;
            _messages.Add(BuildUserMessage(userText, attachments));
        }

        var usages = new List<AiUsage>();
        var calledTools = new List<string>();
        var rounds = 0;

        try
        {
            for (int round = 0; round < MaxToolRounds; round++)
            {
                ct.ThrowIfCancellationRequested();
                DrainPendingIntel();

                var request = BuildRequest(includeTools: true);
                var result = await CompleteRoundAsync(request, ct).ConfigureAwait(false);
                rounds++;
                if (result.Usage != null) usages.Add(result.Usage);

                // 没有工具调用 = 本轮结束，模型给了最终回答
                if (!result.HasToolCalls)
                {
                    AppendAssistantMessage(result, toolCalls: null);
                    var answer = (result.Content ?? "").Trim();
                    if (answer.Length == 0) answer = "（模型没有给出文本回答。）";
                    return AiTurnResult.Ok(answer, rounds, usages, calledTools, result.FinishReason);
                }

                // P0-4: 流式时 tool_calls 是**按 index 分片**回来的，必须等 IsDone 才是完整参数；
                // 这里再兜一次：参数不是合法 JSON 就别拿去执行（否则模型会收到一堆"参数不符合 schema"）
                var usableCalls = result.ToolCalls.Where(c => !string.IsNullOrWhiteSpace(c.Name)).ToList();
                if (usableCalls.Count == 0)
                {
                    AppendAssistantMessage(result, toolCalls: null);
                    var raw = (result.Content ?? "").Trim();
                    return AiTurnResult.Ok(raw.Length == 0 ? "（模型返回了无法解析的工具调用。）" : raw,
                        rounds, usages, calledTools, result.FinishReason);
                }

                // 有工具调用：先原样追加 assistant（含 reasoning_content + tool_calls）
                AppendAssistantMessage(result, usableCalls);

                foreach (var call in usableCalls)
                {
                    ct.ThrowIfCancellationRequested();
                    calledTools.Add(call.Name);
                    NotifyDelta("tool", call.Name);
                    // 注册表内部统一校验/兜异常，这里拿到的永远是一句能直接给模型看的话
                    var output = await ToolRegistry
                        .InvokeAsync(call.Name, call.ArgumentsJson, ct)
                        .ConfigureAwait(false);
                    lock (_gate) _messages.Add(AiMessage.ToolResult(call.Id, output));
                }
            }

            // 到达轮次上限还没收敛：摘掉工具，强制模型直接给结论
            DrainPendingIntel();
            var finalRequest = BuildRequest(includeTools: false);
            finalRequest.Messages.Add(AiMessage.System("工具调用轮次已达上限。不要再请求工具，直接结合已有信息给结论。"));
            var finalResult = await CompleteRoundAsync(finalRequest, ct).ConfigureAwait(false);
            rounds++;
            if (finalResult.Usage != null) usages.Add(finalResult.Usage);
            AppendAssistantMessage(finalResult, toolCalls: null);

            var text = (finalResult.Content ?? "").Trim();
            if (text.Length == 0) text = "（本轮工具调用次数已达上限，模型没有给出最终结论。）";
            return AiTurnResult.Ok(text, rounds, usages, calledTools, finalResult.FinishReason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return AiTurnResult.CancelledResult(usages, calledTools, rounds);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[AI:{Role}] 会话请求失败: {ex.Message}");
            return AiTurnResult.Fail(ex.Message, usages, calledTools, rounds);
        }
        finally
        {
            lock (_gate)
            {
                _inFlight = false;
                TrimHistoryCore();
                // P0-? 见 docs\AI核心审查_20261114.md P1-10：本轮到的情报在锁内落地，
                // 否则下一次 BuildRequest 的 _messages.ToList() 会和这里的 Add 竞态
                FlushPendingIntelToHistoryLocked();
            }
        }
    }

    /// <summary>
    /// 跑一次补全：**有 OnDelta 订阅者就走流式**，否则走非流式。
    ///
    /// P0-4: 见 docs\AI核心审查_20261114.md
    ///   · 流式这样做：逐段回调 OnDelta，最后按 index 组装成完整的 <see cref="AiChatResult"/>
    ///     （StreamAsync 已经按 index 正确合并了 tool_calls，直接复用它的快照）；
    ///   · usage：流式用 include_usage 拿到的最后那个 chunk（DeepSeekApiClient 已经透传成 AiChatDelta.Usage）；
    ///   · 流式不改变任何历史语义：存进历史的依旧是**完整**的 assistant 消息 + reasoning_content。
    /// </summary>
    private async Task<AiChatResult> CompleteRoundAsync(AiChatRequest request, CancellationToken ct)
    {
        var onDelta = OnDelta;
        if (onDelta == null)
            return await ChatTransport.CompleteAsync(request, ct).ConfigureAwait(false);

        var result = new AiChatResult();
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        // 快照是"按 index 合并后的全量"，StreamAsync 已经按 index 归并好，直接按 Id 覆盖最新快照即可
        var calls = new Dictionary<string, AiToolCall>(StringComparer.Ordinal);
        var order = new List<string>();

        // 把 ct 传进底层流：取消能立刻打断正在读的 SSE
        await foreach (var delta in ChatTransport.StreamAsync(request, ct).ConfigureAwait(false))
        {
            if (!string.IsNullOrEmpty(delta.ContentDelta))
            {
                content.Append(delta.ContentDelta);
                SafeNotifyDelta(onDelta, "content", delta.ContentDelta!);
            }
            if (!string.IsNullOrEmpty(delta.ReasoningDelta))
            {
                reasoning.Append(delta.ReasoningDelta);
                SafeNotifyDelta(onDelta, "reasoning", delta.ReasoningDelta!);
            }
            if (!string.IsNullOrEmpty(delta.FinishReason))
            {
                result.FinishReason = delta.FinishReason!;
                SafeNotifyDelta(onDelta, "finish", delta.FinishReason!);
            }
            if (delta.Usage != null)
                result.Usage = delta.Usage;

            if (delta.ToolCallDelta is { } fragment)
            {
                // StreamAsync 的快照一定带 Id（首块就有）；用 Id 当键，后到的快照覆盖前面的半截
                var key = string.IsNullOrEmpty(fragment.Id) ? "0" : fragment.Id;
                if (!calls.ContainsKey(key)) order.Add(key);
                calls[key] = fragment;
            }
        }

        result.Content = content.Length > 0 ? content.ToString() : null;
        result.ReasoningContent = reasoning.Length > 0 ? reasoning.ToString() : null;
        result.ToolCalls = order.Select(k => calls[k]).ToList();
        return result;
    }

    private static void SafeNotifyDelta(Action<string, string> callback, string kind, string text)
    {
        try { callback(kind, text); }
        catch (Exception ex) { AppLog.Debug($"[AI] OnDelta 回调异常（已忽略，不影响对话）：{ex.Message}"); }
    }

    private void NotifyDelta(string kind, string text)
    {
        var onDelta = OnDelta;
        if (onDelta != null) SafeNotifyDelta(onDelta, kind, text);
    }

    // ---------------------------------------------------------------- 插话

    /// <summary>不带图片附件的便捷重载（聊天窗口用）。</summary>
    public Task<AiTurnResult> SendAsync(string userText, CancellationToken ct = default)
        => SendAsync(userText, null, ct);

    /// <summary>
    /// 插话：把一条实时情报作为 system 消息插进对话历史（官方 Chat Completions 允许对话中间插 system）。
    ///
    /// 正在请求中时不能篡改已经发出去的消息，所以先入队（next-step 语义），
    /// 等本轮下一个工具轮边界 / 请求结束后立刻补进历史。
    /// </summary>
    public void Interject(string intelText)
    {
        if (string.IsNullOrWhiteSpace(intelText)) return;
        var text = intelText.Trim();

        lock (_gate)
        {
            if (_inFlight)
            {
                _pendingIntel.EnqueueNextStep("实时情报", text);
                return;
            }
            _messages.Add(AiMessage.System(FormatIntel(text)));
        }
    }

    /// <summary>清空历史与积压情报（新对局开始时调用，避免上一局污染下一局）。</summary>
    public void Reset()
    {
        lock (_gate) _messages.Clear();
        _pendingIntel.Clear();
    }

    /// <summary>只读历史副本（排障/UI 回放用；不要拿它改历史）。</summary>
    public IReadOnlyList<AiMessage> GetHistorySnapshot()
    {
        lock (_gate) return _messages.ToList();
    }

    // ---------------------------------------------------------------- 请求构造

    /// <summary>构造一次补全请求：system prompt + 裁剪后的历史 + 当前可用工具。</summary>
    protected AiChatRequest BuildRequest(bool includeTools)
    {
        List<AiMessage> history;
        lock (_gate)
        {
            SanitizeToolPairingCore();
            TrimHistoryCore();
            history = _messages.ToList();
        }

        var defs = includeTools ? BuildToolDefs() : Array.Empty<AiToolDef>();
        var request = new AiChatRequest
        {
            Model = Model,
            Thinking = Thinking,
            ReasoningEffort = ReasoningEffort,
            MaxOutputTokens = MaxOutputTokens,
            EnableWebSearch = EnableWebSearch,
            Tools = defs.Count > 0 ? defs.ToList() : null,
        };
        request.Messages.Add(AiMessage.System(SystemPrompt));
        request.Messages.AddRange(history);
        return request;
    }

    /// <summary>把用户文本 + 附件转成一条 user 消息（附件走 Base64 data URL 多模态块）。</summary>
    private static AiMessage BuildUserMessage(string userText, IReadOnlyList<AiAttachment>? attachments)
    {
        var images = attachments?.Where(a => a.Png.Length > 0).ToList() ?? new List<AiAttachment>();
        if (images.Count == 0) return AiMessage.User(userText ?? "");

        var blocks = new List<AiContentBlock>();
        if (!string.IsNullOrWhiteSpace(userText)) blocks.Add(AiContentBlock.TextPart(userText));

        foreach (var image in images)
        {
            var dataUrl = "data:image/png;base64," + Convert.ToBase64String(image.Png);
            blocks.Add(AiContentBlock.TextPart($"（附件：{image.Describe()}，文件名 {image.FileName}）"));
            blocks.Add(AiContentBlock.ImageBase64(dataUrl, image.Detail));
        }

        // 纯图片消息也补一句文字，避免个别端点对「只有 image 的 user 消息」挑食
        if (string.IsNullOrWhiteSpace(userText))
            blocks.Add(AiContentBlock.TextPart("请看附图，结合当前战况作答；需要数据就调用工具。"));
        return AiMessage.UserWithBlocks(blocks);
    }

    // ---------------------------------------------------------------- 历史维护

    private void AppendAssistantMessage(AiChatResult result, List<AiToolCall>? toolCalls)
    {
        var content = string.IsNullOrWhiteSpace(result.Content) ? null : result.Content;
        lock (_gate)
        {
            _messages.Add(new AiMessage
            {
                Role = "assistant",
                Content = content,
                ReasoningContent = string.IsNullOrWhiteSpace(result.ReasoningContent) ? null : result.ReasoningContent,
                ToolCalls = toolCalls is { Count: > 0 } ? toolCalls : null,
            });
        }
    }

    /// <summary>请求前兜底：给「assistant 带 tool_calls 但 tool 结果缺失」补一条占位结果，否则官方端点会 400。</summary>
    private void SanitizeToolPairingCore()
    {
        for (int i = 0; i < _messages.Count; i++)
        {
            var message = _messages[i];
            if (message.Role != "assistant" || message.ToolCalls is not { Count: > 0 } calls) continue;

            var answered = new HashSet<string>(StringComparer.Ordinal);
            int j = i + 1;
            while (j < _messages.Count && _messages[j].Role == "tool")
            {
                if (!string.IsNullOrEmpty(_messages[j].ToolCallId)) answered.Add(_messages[j].ToolCallId!);
                j++;
            }

            var missing = calls.Where(c => !string.IsNullOrEmpty(c.Id) && !answered.Contains(c.Id)).ToList();
            if (missing.Count == 0) continue;

            var fillers = missing
                .Select(c => AiMessage.ToolResult(c.Id, "（该工具执行被中断，未返回结果。）"))
                .ToList();
            _messages.InsertRange(j, fillers);
            i = j + fillers.Count - 1;
        }
    }

    /// <summary>裁剪历史：保留最近 N 轮（一轮以 user 消息为界），system 提示词不在历史里、永远保留。</summary>
    private void TrimHistoryCore()
    {
        TrimHistoryByTurnLimitCore();
        DowngradeOldImageMessagesCore();
    }

    /// <summary>按 user 轮数裁剪（原有逻辑，不变）。</summary>
    private void TrimHistoryByTurnLimitCore()
    {
        if (HistoryTurnLimit <= 0) return;

        int userCount = _messages.Count(m => m.Role == "user");
        if (userCount <= HistoryTurnLimit) return;

        int drop = userCount - HistoryTurnLimit;
        int cut = -1;
        for (int i = 0; i < _messages.Count && drop > 0; i++)
        {
            if (_messages[i].Role != "user") continue;
            cut = i;
            drop--;
        }
        // 从某个 user 消息处整体切掉前缀：tool_calls 与 tool 结果天然在同一轮内，不会被拆散
        if (cut > 0) _messages.RemoveRange(0, cut);

        // P0-5: 见 docs\AI核心审查_20261114.md —— 带图轮单独收紧：只保留最近 HistoryImageTurnLimit 条
        TrimHistoryByImageTurnLimitCore();
    }

    /// <summary>
    /// P0-5: 见 docs\AI核心审查_20261114.md
    ///   · <see cref="HistoryImageTurnLimitInTotal"/>：带图轮最多占几轮（连同它的完整轮一起从头部切掉）；
    ///   · 切完之后，再把仍然留着的**更早**的带图 user 消息就地降级成纯文本。
    ///
    /// 为什么不再原样重发历史截图：每张图按 1024 token 计，智驾每 3 秒一轮、每轮 2 张（全屏 + 小地图），
    /// 12 轮就是 24 张 ≈ 24576 token 的纯图片开销，且每轮都要重新上传几十万字符的 base64，
    /// 请求体先撞 48 MiB 再撞上下文窗口。模型真正要看的是**本轮**画面，旧截图降到文字反而更省更准。
    /// </summary>
    private void DowngradeOldImageMessagesCore()
    {
        if (HistoryImageTurnLimit <= 0) return;

        // 倒序找带图 user 消息，前 HistoryImageTurnLimit 条原样保留，其余降级
        int kept = 0;
        for (int i = _messages.Count - 1; i >= 0; i--)
        {
            var message = _messages[i];
            if (message.Role != "user") continue;
            if (message.Blocks is not { Count: > 0 } blocks) continue;
            if (!blocks.Any(b => b != null && string.Equals(b.Type, "image", StringComparison.OrdinalIgnoreCase)))
                continue;

            if (kept < HistoryImageTurnLimit)
            {
                kept++;
                continue;
            }

            // 降级：只保留文字块，并把图片说明替换成一句"上一轮截图已省略"
            var texts = blocks
                .Where(b => b != null && string.Equals(b.Type, "text", StringComparison.OrdinalIgnoreCase))
                .Select(b => b!.Text)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();
            texts.Add("（上一轮截图已省略）");
            _messages[i] = new AiMessage
            {
                Role = "user",
                Content = string.Join("\n", texts),
                Blocks = null,
            };
        }
    }

    /// <summary>带图轮超过总上限时，把最老的"带图整轮"从头部切掉（不会切在 tool_calls 与 tool 之间）。</summary>
    private void TrimHistoryByImageTurnLimitCore()
    {
        if (HistoryImageTurnLimitInTotal <= 0) return;

        int imageTurns = _messages.Count(m => m.Role == "user" && HasImages(m));
        while (imageTurns > HistoryImageTurnLimitInTotal)
        {
            int cut = -1;
            for (int i = 0; i < _messages.Count; i++)
            {
                if (_messages[i].Role != "user" || !HasImages(_messages[i])) continue;
                cut = i;
                break;
            }
            if (cut <= 0) return;
            _messages.RemoveRange(0, cut);
            imageTurns--;
        }
    }

    private static bool HasImages(AiMessage message)
        => message.Blocks is { Count: > 0 } blocks
           && blocks.Any(b => b != null && string.Equals(b.Type, "image", StringComparison.OrdinalIgnoreCase));

    /// <summary>历史超长时裁剪（公开入口，UI 可在长会话后手动调）。</summary>
    public void TrimHistory()
    {
        lock (_gate) TrimHistoryCore();
    }

    // ---------------------------------------------------------------- 情报队列

    private void DrainPendingIntel()
    {
        var text = _pendingIntel.Drain();
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate) _messages.Add(AiMessage.System(FormatIntel(text)));
    }

    /// <summary>
    /// P1-10: 见 docs\AI核心审查_20261114.md —— 调用方必须已持有 <c>_gate</c>。
    /// 以前它在 finally 里**绕过锁**追加 system 消息，和下一次 BuildRequest 的 _messages.ToList() 竞态。
    /// </summary>
    private void FlushPendingIntelToHistoryLocked()
    {
        var text = _pendingIntel.Drain();
        if (string.IsNullOrWhiteSpace(text)) return;
        _messages.Add(AiMessage.System(FormatIntel(text)));
    }

    private static string FormatIntel(string text) =>
        "【新的实时情报】\n" + text + "\n结合以上情报重新评估；如果结论没变就继续执行原计划，不要重复解释。";
}
