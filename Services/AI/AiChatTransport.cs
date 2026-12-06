using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WoWSBattleAssistant.Services.AI;

// ============================================================
//  AI 传输层契约（2026-11-14）
//
//  为什么单独抽这一层：
//    · 现在有三条通道：官方 API（api.deepseek.com）、网页版逆向（chat.deepseek.com）、
//      任意 OpenAI 兼容端点（Kimi/GLM/Qwen…）。上层（智驾会话、辅助会话、工具循环）
//      不该关心走哪条。
//    · 官方 API 的图片有三种传法（base64 / 外部 URL / Files API 的 file_id），
//      工具调用、思考强度、用量统计也都要走同一套参数，所以参数模型必须统一。
//
//  谁实现：Services/AI/DeepSeek/DeepSeekApiClient（官方 API）
//          Services/AI/DeepSeek/DeepSeekWebClient（网页逆向，可选兜底）
//          Services/AI/CustomOpenAiTransport（任意 OpenAI 兼容端点）
//
//  谁消费：Services/AI/Sessions/PilotAiSession（智驾）、AssistantAiSession（辅助）
// ============================================================

/// <summary>图片的三种投递方式，对应官方文档的三种传法。</summary>
public enum AiImageKind
{
    /// <summary>data:image/png;base64,... 内联。最简单，但计入 48 MiB 请求体上限。</summary>
    Base64DataUrl,
    /// <summary>公网可访问的 http(s) 链接（游戏截图不可能用，留着给外部图片）。</summary>
    ExternalUrl,
    /// <summary>先用 Files API 上传拿到的 file_id（file-api-xxx）。多轮复用同一张图时用这个。</summary>
    FileId,
}

/// <summary>消息内容块。纯文本消息可以不建块，直接给 <see cref="AiMessage.Content"/>。</summary>
public sealed class AiContentBlock
{
    /// <summary>text / image</summary>
    public string Type { get; init; } = "text";
    public string? Text { get; init; }
    public AiImageKind ImageKind { get; init; } = AiImageKind.Base64DataUrl;
    /// <summary>Base64DataUrl 时为完整 data URL；ExternalUrl 时为链接；FileId 时留空。</summary>
    public string? ImageUrl { get; init; }
    /// <summary>FileId 方式时的 file_id。</summary>
    public string? FileId { get; init; }
    /// <summary>low / high / original / auto。小地图用 original，全屏画面用 low 省 token。</summary>
    public string Detail { get; init; } = "original";

    public static AiContentBlock TextPart(string text) => new() { Type = "text", Text = text };

    public static AiContentBlock ImageBase64(string dataUrl, string detail = "original")
        => new() { Type = "image", ImageKind = AiImageKind.Base64DataUrl, ImageUrl = dataUrl, Detail = detail };

    public static AiContentBlock ImageFileId(string fileId)
        => new() { Type = "image", ImageKind = AiImageKind.FileId, FileId = fileId, Detail = "original" };

    /// <summary>
    /// 外部 http(s) 链接方式。
    /// 注意：不能叫 ImageUrl —— 与上面同名属性冲突会 CS0102，所以带 External 前缀。
    /// </summary>
    public static AiContentBlock ImageExternalUrl(string url, string detail = "low")
        => new() { Type = "image", ImageKind = AiImageKind.ExternalUrl, ImageUrl = url, Detail = detail };
}

/// <summary>一次工具调用（模型产出）。</summary>
public sealed class AiToolCall
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    /// <summary>模型给的参数，**原始 JSON 字符串**，未校验。执行前必须按 schema 校验。</summary>
    public string ArgumentsJson { get; init; } = "{}";
}

/// <summary>一条对话消息。</summary>
public sealed class AiMessage
{
    /// <summary>system / user / assistant / tool</summary>
    public string Role { get; init; } = "user";

    /// <summary>纯文本内容。与 <see cref="Blocks"/> 二选一；Blocks 非空时以 Blocks 为准。</summary>
    public string? Content { get; init; }

    /// <summary>多模态内容块（图片 + 文字）。</summary>
    public List<AiContentBlock>? Blocks { get; init; }

    /// <summary>思考链。**带 tools 的请求必须原样回传历史 reasoning_content，否则 400。**</summary>
    public string? ReasoningContent { get; init; }

    /// <summary>assistant 消息里的工具调用。</summary>
    public List<AiToolCall>? ToolCalls { get; init; }

    /// <summary>role=tool 时，对应的 tool_call_id。</summary>
    public string? ToolCallId { get; init; }

    public static AiMessage System(string text) => new() { Role = "system", Content = text };
    public static AiMessage User(string text) => new() { Role = "user", Content = text };
    public static AiMessage UserWithBlocks(List<AiContentBlock> blocks) => new() { Role = "user", Blocks = blocks };
    public static AiMessage ToolResult(string toolCallId, string content)
        => new() { Role = "tool", ToolCallId = toolCallId, Content = content };
}

/// <summary>工具定义。ParametersJsonSchema 直接是 JSON Schema 文本。</summary>
public sealed class AiToolDef
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string ParametersJsonSchema { get; init; } = "{\"type\":\"object\",\"properties\":{}}";
    /// <summary>strict 模式（Beta，需要 base_url 走 /beta）。要求 additionalProperties:false 且所有属性 required。</summary>
    public bool Strict { get; init; }
}

/// <summary>token 用量（用于需求 3c 的用量统计）。</summary>
public sealed class AiUsage
{
    public int PromptTokens { get; init; }
    public int CompletionTokens { get; init; }
    public int TotalTokens { get; init; }
    /// <summary>命中上下文硬盘缓存的输入 token（省钱的那部分）。</summary>
    public int CachedTokens { get; init; }
}

/// <summary>一次补全的结果。</summary>
public sealed class AiChatResult
{
    public string? Content { get; set; }
    public string? ReasoningContent { get; set; }
    public List<AiToolCall> ToolCalls { get; set; } = new();
    public AiUsage? Usage { get; set; }
    /// <summary>stop / tool_calls / length / content_filter</summary>
    public string FinishReason { get; set; } = "";
    /// <summary>原始响应，排障用（已脱敏：不含 key）。</summary>
    public string? RawJson { get; set; }

    public bool HasToolCalls => ToolCalls.Count > 0;
}

/// <summary>流式增量。</summary>
public sealed class AiChatDelta
{
    /// <summary>文本增量</summary>
    public string? ContentDelta { get; init; }
    /// <summary>思考链增量</summary>
    public string? ReasoningDelta { get; init; }
    /// <summary>本段携带的工具调用增量（已合并到 <see cref="AiToolCall"/>，arguments 可能仍是半截）</summary>
    public AiToolCall? ToolCallDelta { get; init; }
    /// <summary>本段的 finish_reason（stop / tool_calls / length / content_filter），没到最后一拍时为 null。</summary>
    public string? FinishReason { get; init; }
    /// <summary>
    /// 本段携带的 token 用量。
    /// P0-4: 见 docs\AI核心审查_20261114.md —— 请求里带了 stream_options.include_usage 时，
    /// 官方会在最后单独发一个 choices 为空、只含 usage 的 chunk；以前这个用量被直接丢掉了，
    /// 于是"走流式的轮次"在账本里永远是 0 token。
    /// </summary>
    public AiUsage? Usage { get; init; }
    public bool IsDone { get; init; }
}

/// <summary>一次补全请求。</summary>
public sealed class AiChatRequest
{
    /// <summary>deepseek-flash（支持图片+工具）/ deepseek-v4-pro（支持内置 web_search）</summary>
    public string Model { get; init; } = "deepseek-flash";

    /// <summary>思考模式开关。官方默认开启。</summary>
    public bool Thinking { get; init; } = true;

    /// <summary>low / high / max（官方把 minimal→low、medium→high、xhigh→high、ultra→max）。</summary>
    public string ReasoningEffort { get; init; } = "high";

    public int MaxOutputTokens { get; init; } = 4096;

    public List<AiMessage> Messages { get; } = new();

    public List<AiToolDef>? Tools { get; init; }

    /// <summary>none 表示禁用工具；null 表示 auto。</summary>
    public string? ToolChoice { get; init; }

    /// <summary>是否启用模型内联网工具（仅 deepseek-v4-pro 支持 web_search）。</summary>
    public bool EnableWebSearch { get; init; }

    /// <summary>温度；思考模式下官方忽略此值。</summary>
    public double? Temperature { get; init; }
}

/// <summary>传输层契约。</summary>
public interface IAiChatTransport
{
    /// <summary>非流式补全。</summary>
    Task<AiChatResult> CompleteAsync(AiChatRequest request, CancellationToken ct = default);

    /// <summary>流式补全。逐段 yield；最后一段 IsDone=true。</summary>
    IAsyncEnumerable<AiChatDelta> StreamAsync(AiChatRequest request, CancellationToken ct = default);

    /// <summary>上传图片拿 file_id（官方 Files API），供多轮复用。</summary>
    Task<string> UploadFileAsync(byte[] bytes, string fileName, string purpose = "user_data", CancellationToken ct = default);

    /// <summary>OCR：返回每页文本（含 &lt;｜box｜&gt; 坐标标记）。</summary>
    Task<string> OcrAsync(byte[] imageBytes, string fileName = "shot.png", string purpose = "rich_layout_recognition", CancellationToken ct = default);

    /// <summary>语音识别：16 kHz 16 bit 单声道 WAV / Ogg Opus，≤8 MiB、≤120 s。</summary>
    Task<string> TranscribeAsync(byte[] wavBytes, string fileName = "speech.wav", CancellationToken ct = default);

    /// <summary>语音合成：返回 wav 字节。</summary>
    Task<byte[]> SynthesizeAsync(string text, string voiceId = "stella", CancellationToken ct = default);

    /// <summary>网页搜索：返回给模型阅读用的文本摘要。</summary>
    Task<string> SearchAsync(string query, int count = 5, CancellationToken ct = default);

    /// <summary>抓取网页正文（Markdown）。</summary>
    Task<string> FetchAsync(string url, CancellationToken ct = default);
}
