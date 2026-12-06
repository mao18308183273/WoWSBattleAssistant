using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services;
using WoWSBattleAssistant.Services.AI.DeepSeek;

namespace WoWSBattleAssistant.Services.AI;

// ============================================================
//  DeepSeek 官方 API 的战局分析实现（2026-11-14）
//
//  【本文件的历史】
//    原来这里只有一个 2KB 的子类，覆写 BaseUrl/Model/ApiKey，请求仍然由
//    OpenAICompatibleAnalyzer 的基类自己发（基类用的是"最小 OpenAI 兼容子集"，
//    没有思考模式、没有 reasoning_content、没有用量统计、没有 strict 工具）。
//    现在改成：**所有网络调用都走 <see cref="DeepSeekApiClient"/>**，
//    基类只保留提示词资产（DefaultSystemPrompt / BuildUserPrompt / RecognitionSystemPrompt）
//    和调用方约定好的方法签名。
//
//  【为什么还要继承 OpenAICompatibleAnalyzer】
//    · 那些提示词是长期调出来的（硬性约束、四段式输出、阵容识别格式），重写会掉效果；
//    · 上层（ShellWindow / ChatPanelWindow）有 `analyzer is OpenAICompatibleAnalyzer` 的
//      能力探测，继承后 function calling 通道继续可用。
//    · AnalyzeAsync / RecognizeShipsAsync 在基类里不是 virtual，所以这里用
//      **重新实现接口** 的方式接管（见类声明后面的显式接口实现）——
//      调用方几乎都持有 IAIBattleAnalyzer，拿到的一定是新客户端路径。
//
//  【三条通道的分工】
//    · AnalyzeAsync          完整战局分析：流式 + 思考模式（UI 要逐字出字）
//    · CompleteTextAsync     轻量单轮：结构化输出/点亮决策，关思考保延迟
//    · CompleteTextStreamAsync 流式纯文本（面板兜底通道）
//
//  ⚠ 安全红线：**任何日志/异常里都不打印 API Key**；要展示就用 DeepSeekApiClient.MaskKey 脱敏。
// ============================================================

/// <summary>DeepSeek 官方 API（https://api.deepseek.com，OpenAI 兼容协议）分析器。</summary>
public sealed class DeepSeekApiAnalyzer : OpenAICompatibleAnalyzer, IAIBattleAnalyzer
{
    /// <summary>没配置 Key 时的统一中文提示（不含 Key，不含堆栈）。</summary>
    private const string MissingKeyMessage =
        "未配置 DeepSeek 官方 API Key：请到「设置 → AI」填写 platform.deepseek.com 生成的 sk- 开头密钥。";

    /// <summary>把历史消息（匿名对象）转 JsonNode 时用的选项。</summary>
    private static readonly JsonSerializerOptions HistoryJsonOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly Func<AppSettings> _settingsAccessor;
    private readonly DeepSeekApiClient _client;

    /// <summary>
    /// 推荐构造：注入配置读取委托。**每次请求都会重新读**，
    /// 用户在设置面板里改 Key/模型后立刻生效，不需要重启程序。
    /// </summary>
    public DeepSeekApiAnalyzer(Func<AppSettings> settingsAccessor)
    {
        _settingsAccessor = settingsAccessor ?? throw new ArgumentNullException(nameof(settingsAccessor));
        _client = new DeepSeekApiClient(settingsAccessor) { SourceTag = "analysis" };
    }

    /// <summary>
    /// 兼容旧调用（AIAnalyzerFactory 当前仍是 <c>new DeepSeekApiAnalyzer(key, model)</c>）：
    /// 把固定的 Key/模型包成一个配置源，内部仍然走同一套官方客户端。
    /// </summary>
    public DeepSeekApiAnalyzer(string apiKey, string? model)
    {
        var snapshot = new AppSettings
        {
            AiProvider = AiProvider.DeepSeekApi,
            DeepSeekApiKey = apiKey ?? "",
            DeepSeekApiModel = string.IsNullOrWhiteSpace(model) ? DeepSeekApiClient.DefaultModel : model!.Trim(),
        };
        _settingsAccessor = () => snapshot;
        _client = new DeepSeekApiClient(_settingsAccessor) { SourceTag = "analysis" };
    }

    /// <summary>底层官方客户端（智驾/辅助会话会直接复用它，不要另建 HttpClient）。</summary>
    public DeepSeekApiClient Client => _client;

    // ===== 基类要求的四个属性（基类的旧通道仍会用它们，保持一致） =====

    protected override string BaseUrl => DeepSeekApiClient.OfficialBaseUrl;

    protected override string Model => CurrentModelName;

    protected override string ApiKey => _settingsAccessor()?.DeepSeekApiKey ?? "";

    public override string ProviderName => $"DeepSeek 官方 {CurrentModelName}";

    /// <summary>
    /// 官方视觉能力：deepseek-flash 支持图片（阵容图 / 小地图截图）。
    /// 纯文本模型（如老的 deepseek-chat）带图会被服务端拒绝——那种情况请在设置里换模型。
    /// </summary>
    protected override bool SupportsVision => true;

    /// <summary>配置里当前生效的模型名（空则 deepseek-flash）。</summary>
    private string CurrentModelName
    {
        get
        {
            var model = _settingsAccessor()?.DeepSeekApiModel;
            return string.IsNullOrWhiteSpace(model) ? DeepSeekApiClient.DefaultModel : model!.Trim();
        }
    }

    /// <summary>配置里当前生效的思考模式开关（网页版与官方 API 共用一个开关字段）。</summary>
    private bool ThinkingEnabled => _settingsAccessor()?.EnableDeepSeekThinking ?? true;

    // =====================================================================
    //  通道 1：完整战局分析（显式重新实现接口 → 走官方客户端）
    // =====================================================================

    /// <summary>
    /// 完整战局分析。基类同名方法不是 virtual，所以用显式接口实现接管：
    /// 调用方持有 IAIBattleAnalyzer 时，拿到的就是这里的新客户端路径。
    /// </summary>
    async Task<BattleAnalysisResult> IAIBattleAnalyzer.AnalyzeAsync(BattleAnalysisRequest request, CancellationToken ct)
        => await AnalyzeViaOfficialApiAsync(request, ct).ConfigureAwait(false);

    private async Task<BattleAnalysisResult> AnalyzeViaOfficialApiAsync(BattleAnalysisRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = new BattleAnalysisResult { ProviderName = ProviderName };
        try
        {
            if (string.IsNullOrWhiteSpace(ApiKey)) throw new InvalidOperationException(MissingKeyMessage);

            // 判断是否是"追问"：有历史 + 有追问文本才算，和基类口径一致
            var isFollowUp = !string.IsNullOrWhiteSpace(request.FollowUpQuestion) && request.Conversation != null;

            if (!isFollowUp)
            {
                // 截图编码：UiElement 只能在 UI 线程访问，这里由调用方已经准备好 Base64 就用现成的
                if (string.IsNullOrWhiteSpace(request.ImageBase64) && request.MinimapImage != null)
                    request.ImageBase64 = ScreenCaptureService.EncodeToBase64(request.MinimapImage);
                if (request.LineupImage != null && string.IsNullOrWhiteSpace(request.LineupImageBase64))
                    request.LineupImageBase64 = ScreenCaptureService.EncodeToBase64(request.LineupImage);

                // 没截图也要能分析：只靠文本上下文（阵容/地图/实时数据/战绩）
                if (string.IsNullOrWhiteSpace(request.ImageBase64))
                    AppLog.Warn($"{ProviderName}：未提供小地图截图，本次为纯文本分析（精度略降）。");
            }

            var systemPrompt = string.IsNullOrWhiteSpace(request.SystemPrompt)
                ? DefaultSystemPrompt
                : request.SystemPrompt;

            var chat = new AiChatRequest
            {
                Model = CurrentModelName,
                Thinking = ThinkingEnabled,       // 战局分析用思考模式：结论质量比几十毫秒延迟重要
                ReasoningEffort = "high",
                MaxOutputTokens = MaxOutputTokens > 0 ? MaxOutputTokens : 4096,
                Temperature = Temperature,
            };

            // 来源标签在客户端构造时已设成 analysis，这里不用再传（用量账本靠它区分会话）

            BuildMessagesForAnalysis(chat, request, systemPrompt, isFollowUp);

            // 流式：UI 需要逐字出字；思考链不往 UI 推（面板只要正文）
            var text = new StringBuilder();
            await foreach (var delta in _client.StreamAsync(chat, ct).ConfigureAwait(false))
            {
                if (delta.IsDone) break;
                if (string.IsNullOrEmpty(delta.ContentDelta)) continue;
                text.Append(delta.ContentDelta);
                request.OnStreamChunk?.Invoke(delta.ContentDelta!);
            }

            result.Content = text.ToString();
            result.Success = !string.IsNullOrWhiteSpace(result.Content);
            if (!result.Success)
                result.Error = $"{ProviderName} 未返回正文（可能被内容过滤，或思考链未收敛）。";
            result.Elapsed = sw.Elapsed;
            return result;
        }
        catch (OperationCanceledException)
        {
            // 与基类一致：取消不当错误弹窗，只标记失败
            result.Success = false;
            result.Error = "已取消。";
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;   // 客户端异常已是中文、且不含 Key
            result.Elapsed = sw.Elapsed;
            AppLog.Warn($"{ProviderName} 战局分析失败：{ex.GetType().Name}: {ex.Message}");
            return result;
        }
    }

    /// <summary>
    /// 组装分析请求的 messages：首轮=system + （阵容图+小地图图+提示词）；追问=历史 + 新问题。
    /// </summary>
    private void BuildMessagesForAnalysis(
        AiChatRequest chat, BattleAnalysisRequest request, string systemPrompt, bool isFollowUp)
    {
        if (isFollowUp)
        {
            // 历史消息（ShellWindow 存的是匿名对象 {role, content}）→ 契约层 AiMessage
            var history = ConvertHistory(request.Conversation!.Messages);
            // 长对话保护：只保留最近 10 条，避免 payload 无界膨胀（与基类同口径）
            const int maxHistory = 10;
            if (history.Count > maxHistory) history = history.Skip(history.Count - maxHistory).ToList();

            if (!history.Any(m => string.Equals(m.Role, "system", StringComparison.OrdinalIgnoreCase)))
                chat.Messages.Add(AiMessage.System(string.IsNullOrWhiteSpace(request.Conversation.SystemPrompt)
                    ? systemPrompt
                    : request.Conversation.SystemPrompt));

            chat.Messages.AddRange(history);

            var followUpText = "（直接回答我的问题，不要重复之前的分析，聚焦问题本身简洁回答）" + request.FollowUpQuestion;
            if (!string.IsNullOrWhiteSpace(request.ImageBase64))
            {
                chat.Messages.Add(AiMessage.UserWithBlocks(new List<AiContentBlock>
                {
                    // 小地图细线多，必须 original，low 会缩到 512×512 丢细节
                    AiContentBlock.ImageBase64($"data:image/png;base64,{request.ImageBase64}", "original"),
                    AiContentBlock.TextPart(followUpText),
                }));
            }
            else
            {
                chat.Messages.Add(AiMessage.User(followUpText!));
            }
            return;
        }

        chat.Messages.Add(AiMessage.System(systemPrompt));

        var blocks = new List<AiContentBlock>();
        // 阵容面板文字多、图小，用 high 足够
        if (!string.IsNullOrWhiteSpace(request.LineupImageBase64))
            blocks.Add(AiContentBlock.ImageBase64($"data:image/png;base64,{request.LineupImageBase64}", "high"));
        // 小地图是细线图，必须 original（low 会把点/线糊掉）
        if (!string.IsNullOrWhiteSpace(request.ImageBase64))
            blocks.Add(AiContentBlock.ImageBase64($"data:image/png;base64,{request.ImageBase64}", "original"));

        var userText = BuildUserPrompt(request);   // 基类拼装：知识库 / 实时数据 / 战绩 / 输出纪律
        if (blocks.Count > 0)
        {
            blocks.Add(AiContentBlock.TextPart(userText));
            chat.Messages.Add(AiMessage.UserWithBlocks(blocks));
        }
        else
        {
            chat.Messages.Add(AiMessage.User(userText));
        }
    }

    /// <summary>
    /// 把 ConversationContext.Messages（object 匿名对象）转成 AiMessage。
    /// 用 JsonSerializer.SerializeToNode 转一道：不依赖反射内省匿名类型的字段名，
    /// 也不要求调用方改成强类型（历史数据格式保持向后兼容）。
    /// </summary>
    private static List<AiMessage> ConvertHistory(List<object>? history)
    {
        var list = new List<AiMessage>();
        if (history == null) return list;

        foreach (var raw in history)
        {
            if (raw == null) continue;
            try
            {
                var node = JsonSerializer.SerializeToNode(raw, HistoryJsonOptions);
                if (node is not JsonObject obj) continue;

                var role = obj["role"]?.GetValue<string>() ?? "user";
                var content = ReadString(obj["content"]);
                var reasoning = ReadString(obj["reasoning_content"]);
                var toolCallId = ReadString(obj["tool_call_id"]);

                List<AiContentBlock>? blocks = null;
                if (obj["content"] is JsonArray array)
                {
                    blocks = new List<AiContentBlock>();
                    foreach (var item in array)
                    {
                        if (item is not JsonObject part) continue;
                        var type = ReadString(part["type"]);
                        if (string.Equals(type, "text", StringComparison.OrdinalIgnoreCase))
                        {
                            blocks.Add(AiContentBlock.TextPart(ReadString(part["text"]) ?? ""));
                        }
                        else if (string.Equals(type, "image_url", StringComparison.OrdinalIgnoreCase))
                        {
                            var url = ReadString(part["image_url"]?["url"]);
                            if (string.IsNullOrWhiteSpace(url)) continue;
                            // 历史里存的就是完整 data URL / 外部链接，原样交给客户端
                            blocks.Add(new AiContentBlock
                            {
                                Type = "image",
                                ImageKind = url!.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                                    ? AiImageKind.ExternalUrl
                                    : AiImageKind.Base64DataUrl,
                                ImageUrl = url,
                                Detail = ReadString(part["image_url"]?["detail"]) ?? "original",
                            });
                        }
                        else if (string.Equals(type, "file", StringComparison.OrdinalIgnoreCase))
                        {
                            var fileId = ReadString(part["file_id"]);
                            if (!string.IsNullOrWhiteSpace(fileId))
                                blocks.Add(AiContentBlock.ImageFileId(fileId!));
                        }
                    }
                }

                List<AiToolCall>? toolCalls = null;
                if (obj["tool_calls"] is JsonArray calls && calls.Count > 0)
                {
                    toolCalls = new List<AiToolCall>();
                    foreach (var item in calls)
                    {
                        if (item is not JsonObject call) continue;
                        var fn = call["function"];
                        var name = ReadString(fn?["name"]);
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        toolCalls.Add(new AiToolCall
                        {
                            Id = ReadString(call["id"]) ?? "",
                            Name = name!,
                            ArgumentsJson = ReadString(fn?["arguments"]) ?? "{}",
                        });
                    }
                }

                list.Add(new AiMessage
                {
                    Role = role,
                    Content = content,
                    Blocks = blocks is { Count: > 0 } ? blocks : null,
                    ReasoningContent = reasoning,
                    ToolCalls = toolCalls,
                    ToolCallId = toolCallId,
                });
            }
            catch (Exception ex)
            {
                // 历史里某条格式坏了：跳过，不要整轮追问失败
                AppLog.Warn($"DeepSeek 历史消息转换失败，已跳过一条：{ex.GetType().Name}: {ex.Message}");
            }
        }
        return list;
    }

    private static string? ReadString(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        return value.TryGetValue<string>(out var text) ? text : value.ToString();
    }

    // =====================================================================
    //  通道 2：轻量单轮补全（结构化输出 / 点亮决策 / 意图分类）
    // =====================================================================

    /// <summary>
    /// 轻量纯文本补全。刻意**关闭思考模式**：
    /// 这条通道的使用者（StructuredCallRunner、SpotDecisionService、语音意图路由）对延迟敏感，
    /// 思考链只会让战斗中该给的答案晚到；质量由提示词与"校验+纠偏重试"保证。
    /// 失败不抛异常，统一返回 Success=false + Error（调用方多是后台线程）。
    /// </summary>
    public override async Task<AiTextResult> CompleteTextAsync(
        string systemPrompt, string userPrompt, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new AiTextResult { ProviderName = ProviderName };
        try
        {
            if (string.IsNullOrWhiteSpace(ApiKey)) throw new InvalidOperationException(MissingKeyMessage);

            var chat = new AiChatRequest
            {
                Model = CurrentModelName,
                Thinking = false,
                ReasoningEffort = "low",
                MaxOutputTokens = MaxOutputTokens > 0 ? MaxOutputTokens : 4096,
                Temperature = Temperature,
            };
            chat.Messages.Add(AiMessage.System(systemPrompt ?? ""));
            chat.Messages.Add(AiMessage.User(userPrompt ?? ""));

            var response = await _client.CompleteAsync(chat, ct).ConfigureAwait(false);
            result.Content = response.Content ?? "";
            result.Success = !string.IsNullOrWhiteSpace(result.Content);
            if (!result.Success) result.Error = $"{ProviderName} 未返回正文。";
            result.Elapsed = sw.Elapsed;
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Success = false;
            result.Error = "已取消。";
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;
            result.Elapsed = sw.Elapsed;
            return result;
        }
    }

    // =====================================================================
    //  通道 3：流式纯文本补全
    // =====================================================================

    /// <summary>
    /// 流式纯文本补全：每个正文增量回调一次 <paramref name="onChunk"/>，最终返回完整文本。
    /// 思考链不回调（面板只要正文）。
    /// </summary>
    public override async Task<AiTextResult> CompleteTextStreamAsync(
        string systemPrompt, string userPrompt, Action<string>? onChunk, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var result = new AiTextResult { ProviderName = ProviderName };
        try
        {
            if (string.IsNullOrWhiteSpace(ApiKey)) throw new InvalidOperationException(MissingKeyMessage);

            var chat = new AiChatRequest
            {
                Model = CurrentModelName,
                Thinking = ThinkingEnabled,
                ReasoningEffort = "high",
                MaxOutputTokens = MaxOutputTokens > 0 ? MaxOutputTokens : 4096,
                Temperature = Temperature,
            };
            chat.Messages.Add(AiMessage.System(systemPrompt ?? ""));
            chat.Messages.Add(AiMessage.User(userPrompt ?? ""));

            var text = new StringBuilder();
            await foreach (var delta in _client.StreamAsync(chat, ct).ConfigureAwait(false))
            {
                if (delta.IsDone) break;
                if (string.IsNullOrEmpty(delta.ContentDelta)) continue;
                text.Append(delta.ContentDelta);
                onChunk?.Invoke(delta.ContentDelta!);
            }

            result.Content = text.ToString();
            result.Success = !string.IsNullOrWhiteSpace(result.Content);
            if (!result.Success) result.Error = $"{ProviderName} 未返回正文。";
            result.Elapsed = sw.Elapsed;
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Success = false;
            result.Error = "已取消。";
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;
            result.Elapsed = sw.Elapsed;
            return result;
        }
    }

    // =====================================================================
    //  通道 4：阵容识别（显式重新实现接口）
    // =====================================================================

    /// <summary>
    /// 阵容面板识别。基类方法不是 virtual，同样用显式接口实现接管。
    /// 走非流式 + 低思考强度：识别要的是"严格 JSON"，不需要长篇推理。
    /// </summary>
    async Task<ShipRecognitionResult> IAIBattleAnalyzer.RecognizeShipsAsync(
        BitmapSource lineupImage, CancellationToken ct)
    {
        var result = new ShipRecognitionResult { ProviderName = ProviderName, LineupImage = lineupImage };
        try
        {
            if (string.IsNullOrWhiteSpace(ApiKey)) throw new InvalidOperationException(MissingKeyMessage);
            if (lineupImage == null) throw new InvalidOperationException("缺少阵容截图。");

            var imageBase64 = ScreenCaptureService.EncodeToBase64(lineupImage);
            var chat = new AiChatRequest
            {
                Model = CurrentModelName,
                Thinking = false,             // 识别任务：关思考，直接给 JSON
                ReasoningEffort = "low",
                MaxOutputTokens = MaxOutputTokens > 0 ? MaxOutputTokens : 4096,
                Temperature = 0.1,            // 识别要确定性，不要创作
            };
            chat.Messages.Add(AiMessage.System(RecognitionSystemPrompt));
            chat.Messages.Add(AiMessage.UserWithBlocks(new List<AiContentBlock>
            {
                AiContentBlock.ImageBase64($"data:image/png;base64,{imageBase64}", "high"),
                AiContentBlock.TextPart("请识别这张《战舰世界》开局阵容截图中每一行的玩家名与舰船名，组成配对返回，严格只输出 JSON。"),
            }));

            var response = await _client.CompleteAsync(chat, ct).ConfigureAwait(false);
            var content = response.Content ?? "";
            result.RawContent = content;
            LineupParser.Parse(content, result);
            return result;
        }
        catch (OperationCanceledException)
        {
            result.Success = false;
            result.Error = "已取消。";
            return result;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.Error = ex.Message;
            AppLog.Warn($"{ProviderName} 阵容识别失败：{ex.GetType().Name}: {ex.Message}");
            return result;
        }
    }
}
