using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WoWSBattleAssistant.Services.AI.DeepSeek;

// ============================================================
//  DeepSeek 官方 API 的内部 DTO 与 JSON 序列化辅助（2026-11-14）
//
//  为什么单独一个文件：
//    · 官方 API 是 OpenAI 兼容协议的**子集 + 若干扩展**（thinking / reasoning_effort /
//      reasoning_content / file 内容块 / 内置 web_search 工具），OpenAI 官方 SDK 的 DTO
//      表达不了这些字段；
//    · 契约层（AiChatTransport.cs）只有面向业务的模型，不该被 JSON 字段名污染；
//    · 这里全部是 internal：只给 DeepSeekApiClient 用，不对外暴露。
//
//  注意：
//    · 本文件只描述"线上格式"，不做任何业务判断；
//    · 所有请求 DTO 的字段都可空，配合 DsJson.Options 的 WhenWritingNull 实现
//      "没设置就不出现在请求体里"（官方对多余字段比较敏感，能省则省）。
// ============================================================

/// <summary>DeepSeek 请求/响应用的 JSON 序列化选项。</summary>
internal static class DsJson
{
    /// <summary>
    /// 写请求体用的选项：
    /// · 不写出 null 字段（官方对 null 字段容忍度不稳定，省略最安全）；
    /// · 中文不转义成 \uXXXX（排障时日志里能直接读）；
    /// · 读响应时字段名大小写不敏感（官方偶尔把 Usage 写成 usage/Usage 混着来）。
    /// </summary>
    public static readonly JsonSerializerOptions Options = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

// ============================================================
//  一、对话补全（POST /chat/completions）
// ============================================================

/// <summary>对话补全请求体。</summary>
internal sealed class DsChatRequestBody
{
    [JsonPropertyName("model")] public string Model { get; set; } = "deepseek-flash";

    [JsonPropertyName("messages")] public List<DsMessage> Messages { get; set; } = new();

    [JsonPropertyName("stream")] public bool Stream { get; set; }

    [JsonPropertyName("max_tokens")] public int MaxTokens { get; set; } = 4096;

    /// <summary>
    /// 温度。⚠ 官方文档明确：**思考模式下 temperature 被忽略（不报错）**。
    /// 为了不让人误以为它在生效，本客户端只在 thinking=disabled 时才写这个字段。
    /// </summary>
    [JsonPropertyName("temperature")] public double? Temperature { get; set; }

    /// <summary>
    /// 思考强度 low / high / max。只在 thinking=enabled 时下发。
    /// 官方映射：minimal→low、medium→high、xhigh→high、ultra→max。
    /// </summary>
    [JsonPropertyName("reasoning_effort")] public string? ReasoningEffort { get; set; }

    /// <summary>
    /// 思考模式开关。⚠ 官方文档写的是 Python SDK 的 `extra_body={"thinking":{...}}`，
    /// 但那是 SDK 参数名，**HTTP 线上字段就是顶层 `thinking`**，不要真去嵌套一个 extra_body。
    /// </summary>
    [JsonPropertyName("thinking")] public DsThinking? Thinking { get; set; }

    /// <summary>
    /// 工具清单。这里混装两种：标准 function 工具 + 内置联网工具（{"type":"web_search"}）。
    /// 用 DsTool 表达，因为内置联网工具没有 function 子对象。
    /// </summary>
    [JsonPropertyName("tools")] public List<DsTool>? Tools { get; set; }

    /// <summary>
    /// 工具选择：省略=auto / "none"=禁用 / {"type":"function","function":{"name":...}}=强制某个函数。
    /// </summary>
    [JsonPropertyName("tool_choice")] public JsonNode? ToolChoice { get; set; }

    /// <summary>
    /// 流式专用：{"include_usage": true}。
    /// P0-4: 见 docs\AI核心审查_20261114.md —— 官方**流式请求必须显式声明**才会在最后
    /// 单独补一个只带 usage 的 chunk；不写这个字段，流式请求的 usage 永远是 null，
    /// AiUsageLedger 就永远记 0 token（"用量统计"实际不工作）。
    /// </summary>
    [JsonPropertyName("stream_options")] public DsStreamOptions? StreamOptions { get; set; }
}

/// <summary>stream_options：目前官方只认 include_usage 一项。</summary>
internal sealed class DsStreamOptions
{
    [JsonPropertyName("include_usage")] public bool IncludeUsage { get; set; } = true;
}

/// <summary>思考模式开关。</summary>
internal sealed class DsThinking
{
    [JsonPropertyName("type")] public string Type { get; set; } = "enabled";
}

/// <summary>一条消息。content 有两种形态：纯字符串，或内容块数组。</summary>
internal sealed class DsMessage
{
    [JsonPropertyName("role")] public string Role { get; set; } = "user";

    /// <summary>
    /// 纯字符串，或 List&lt;DsContentPart&gt;（多模态内容块）。
    /// 用 object 是因为线上两种形态都合法，序列化时按运行时类型走。
    /// assistant 消息只有 tool_calls 时这里留 null（会被忽略）。
    /// </summary>
    [JsonPropertyName("content")] public object? Content { get; set; }

    /// <summary>
    /// 思考链。⚠⚠ 硬性坑：**带 tools 的会话，后续每一轮都必须把历史每一条 assistant
    /// 消息的 reasoning_content 原样回传**，漏一条服务端就 400。
    /// 本客户端在 BuildMessages 里无条件透传（不管本轮带不带 tools 都透传，无害）。
    /// </summary>
    [JsonPropertyName("reasoning_content")] public string? ReasoningContent { get; set; }

    /// <summary>assistant 产出的工具调用（原样回传给服务端，下一轮模型据此续接）。</summary>
    [JsonPropertyName("tool_calls")] public List<DsToolCall>? ToolCalls { get; set; }

    /// <summary>role=tool 时对应的调用 id。</summary>
    [JsonPropertyName("tool_call_id")] public string? ToolCallId { get; set; }

    /// <summary>role=tool 时可选带上函数名（部分兼容端点要求）。</summary>
    [JsonPropertyName("name")] public string? Name { get; set; }
}

/// <summary>内容块。text / image_url / file 三类。</summary>
internal sealed class DsContentPart
{
    [JsonPropertyName("type")] public string Type { get; set; } = "text";

    [JsonPropertyName("text")] public string? Text { get; set; }

    /// <summary>
    /// 图片：三种传法共用这个子对象
    ///   1. base64 内联：url = "data:image/jpeg;base64,..."
    ///   2. 外部 URL：url = "https://..."
    ///   3. Files API 复用：不走这里，走下面的 file_id（见 DsContentPart.FileId）
    /// </summary>
    [JsonPropertyName("image_url")] public DsImageUrl? ImageUrl { get; set; }

    /// <summary>file 内容块：Files API 上传返回的 file_id（file-api-xxx）。</summary>
    [JsonPropertyName("file_id")] public string? FileId { get; set; }

    /// <summary>file 内容块的另一种写法：直接给 data URL（文件名另给 filename）。</summary>
    [JsonPropertyName("file_data")] public string? FileData { get; set; }

    [JsonPropertyName("filename")] public string? FileName { get; set; }
}

/// <summary>图片地址 + 细节档位。</summary>
internal sealed class DsImageUrl
{
    [JsonPropertyName("url")] public string Url { get; set; } = "";

    /// <summary>
    /// low / high / original / auto（high 与 original 等价，auto 也等价于 original）。
    /// 小地图这种细线图必须 original，全屏战斗画面用 low 省 token。
    /// </summary>
    [JsonPropertyName("detail")] public string? Detail { get; set; }
}

/// <summary>工具定义（type=function）。内置联网工具只写 type，Function 留 null。</summary>
internal sealed class DsTool
{
    [JsonPropertyName("type")] public string Type { get; set; } = "function";

    [JsonPropertyName("function")] public DsFunctionDef? Function { get; set; }
}

/// <summary>function 工具定义。</summary>
internal sealed class DsFunctionDef
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("description")] public string Description { get; set; } = "";

    /// <summary>JSON Schema。契约里给的是字符串，这里提前解析成节点。</summary>
    [JsonPropertyName("parameters")] public JsonNode? Parameters { get; set; }

    /// <summary>
    /// strict 模式（Beta）。要求 object 全部属性 required 且 additionalProperties:false。
    /// ⚠ 只有 base_url 走 https://api.deepseek.com/beta 才生效，否则服务端会报错。
    /// </summary>
    [JsonPropertyName("strict")] public bool? Strict { get; set; }
}

/// <summary>消息里的工具调用（回传历史时用）。</summary>
internal sealed class DsToolCall
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("type")] public string Type { get; set; } = "function";
    [JsonPropertyName("function")] public DsFunctionCall Function { get; set; } = new();
}

/// <summary>工具调用的函数名 + 原始 JSON 参数字符串（**不是**解析后的对象）。</summary>
internal sealed class DsFunctionCall
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("arguments")] public string Arguments { get; set; } = "{}";
}

/// <summary>非流式响应体。</summary>
internal sealed class DsChatResponse
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("choices")] public List<DsChoice>? Choices { get; set; }
    /// <summary>字段缺失就跳过（要求里明确说了）。</summary>
    [JsonPropertyName("usage")] public DsUsage? Usage { get; set; }
    [JsonPropertyName("error")] public DsApiError? Error { get; set; }
}

/// <summary>一个候选（非流式带 message，流式带 delta）。</summary>
internal sealed class DsChoice
{
    [JsonPropertyName("index")] public int Index { get; set; }
    [JsonPropertyName("message")] public DsResponseMessage? Message { get; set; }
    [JsonPropertyName("delta")] public DsDelta? Delta { get; set; }
    [JsonPropertyName("finish_reason")] public string? FinishReason { get; set; }
}

/// <summary>非流式响应里的 assistant 消息。</summary>
internal sealed class DsResponseMessage
{
    [JsonPropertyName("role")] public string? Role { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }

    /// <summary>思考链（与 content 同级）。下一轮必须回传，否则 400。</summary>
    [JsonPropertyName("reasoning_content")] public string? ReasoningContent { get; set; }

    [JsonPropertyName("tool_calls")] public List<DsResponseToolCall>? ToolCalls { get; set; }
}

/// <summary>响应里的工具调用。</summary>
internal sealed class DsResponseToolCall
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("index")] public int? Index { get; set; }
    [JsonPropertyName("function")] public DsFunctionCallDelta? Function { get; set; }
}

/// <summary>流式 delta。content / reasoning_content 都是"片段"，要自己拼。</summary>
internal sealed class DsDelta
{
    [JsonPropertyName("role")] public string? Role { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }
    [JsonPropertyName("reasoning_content")] public string? ReasoningContent { get; set; }
    [JsonPropertyName("tool_calls")] public List<DsStreamToolCall>? ToolCalls { get; set; }
}

/// <summary>
/// 流式工具调用增量。
/// ⚠ 坑：首个 chunk 带 id / type / function.name，后续 chunk **只带 arguments 片段**，
/// 多个工具调用靠 index 区分；必须按 index 累积，不能当成每次一个完整调用。
/// </summary>
internal sealed class DsStreamToolCall
{
    [JsonPropertyName("index")] public int? Index { get; set; }
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("function")] public DsFunctionCallDelta? Function { get; set; }
}

/// <summary>工具调用的增量函数片段（name 只在首块出现，arguments 分多块拼）。</summary>
internal sealed class DsFunctionCallDelta
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("arguments")] public string? Arguments { get; set; }
}

/// <summary>一个 SSE 数据块。</summary>
internal sealed class DsStreamChunk
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("model")] public string? Model { get; set; }
    [JsonPropertyName("choices")] public List<DsChoice>? Choices { get; set; }
    /// <summary>部分兼容实现会在最后一个 chunk 里塞 usage；有就收，没有就跳过。</summary>
    [JsonPropertyName("usage")] public DsUsage? Usage { get; set; }
    [JsonPropertyName("error")] public DsApiError? Error { get; set; }
}

/// <summary>token 用量。</summary>
internal sealed class DsUsage
{
    [JsonPropertyName("prompt_tokens")] public int PromptTokens { get; set; }
    [JsonPropertyName("completion_tokens")] public int CompletionTokens { get; set; }
    [JsonPropertyName("total_tokens")] public int TotalTokens { get; set; }

    [JsonPropertyName("prompt_tokens_details")] public DsPromptTokensDetails? PromptTokensDetails { get; set; }

    /// <summary>
    /// 命中上下文硬盘缓存的输入 token 的**另一种官方字段名**（老/新版文档写法不一致）。
    /// 与 prompt_tokens_details.cached_tokens 二选一出现，取两者较大的那个，缺了就 0。
    /// </summary>
    [JsonPropertyName("prompt_cache_hit_tokens")] public int PromptCacheHitTokens { get; set; }

    /// <summary>兼容个别实现把 cached_tokens 直接放在 usage 顶层。</summary>
    [JsonPropertyName("cached_tokens")] public int CachedTokens { get; set; }
}

/// <summary>输入 token 明细：cached_tokens 是命中上下文硬盘缓存的那部分（省钱）。</summary>
internal sealed class DsPromptTokensDetails
{
    [JsonPropertyName("cached_tokens")] public int CachedTokens { get; set; }
}

/// <summary>错误体。官方格式：{"error":{"message","type","code"}}。</summary>
internal sealed class DsApiError
{
    [JsonPropertyName("message")] public string? Message { get; set; }
    [JsonPropertyName("type")] public string? Type { get; set; }
    [JsonPropertyName("code")] public string? Code { get; set; }
}

// ============================================================
//  二、Files API / OCR / ASR / TTS / 搜索 / 抓取
// ============================================================

/// <summary>POST /files 的响应。</summary>
internal sealed class DsFileObject
{
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("object")] public string? Object { get; set; }
    [JsonPropertyName("filename")] public string? FileName { get; set; }
    [JsonPropertyName("bytes")] public long? Bytes { get; set; }
    [JsonPropertyName("purpose")] public string? Purpose { get; set; }
    [JsonPropertyName("created_at")] public long? CreatedAt { get; set; }
}

/// <summary>OCR 响应：每页 text（含 &lt;｜box｜&gt; 坐标标记）。</summary>
internal sealed class DsOcrResponse
{
    [JsonPropertyName("pages")] public List<DsOcrPage>? Pages { get; set; }
    /// <summary>兼容：部分实现直接返回单段 text。</summary>
    [JsonPropertyName("text")] public string? Text { get; set; }
}

internal sealed class DsOcrPage
{
    [JsonPropertyName("index")] public int? Index { get; set; }
    [JsonPropertyName("text")] public string? Text { get; set; }
}

/// <summary>ASR 响应。</summary>
internal sealed class DsAsrResponse
{
    [JsonPropertyName("text")] public string? Text { get; set; }
}

/// <summary>TTS 请求体。</summary>
internal sealed class DsTtsRequest
{
    [JsonPropertyName("text")] public string Text { get; set; } = "";

    /// <summary>音色：stella（女声，默认）/ tide（男声）。</summary>
    [JsonPropertyName("voice_id")] public string VoiceId { get; set; } = "stella";

    /// <summary>输出格式，目前用 wav。</summary>
    [JsonPropertyName("format")] public string Format { get; set; } = "wav";

    /// <summary>是否过滤 Markdown 记号（语音不该念出 ** 和 #）。</summary>
    [JsonPropertyName("filter_markdown")] public bool FilterMarkdown { get; set; } = true;
}

/// <summary>搜索请求体。count 1~50。</summary>
internal sealed class DsSearchRequest
{
    [JsonPropertyName("query")] public string Query { get; set; } = "";
    [JsonPropertyName("count")] public int Count { get; set; } = 5;
    [JsonPropertyName("need_content")] public bool NeedContent { get; set; } = true;
}

/// <summary>搜索结果数组。</summary>
internal sealed class DsSearchResponse
{
    [JsonPropertyName("results")] public List<DsSearchResult>? Results { get; set; }
}

internal sealed class DsSearchResult
{
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("url")] public string? Url { get; set; }
    [JsonPropertyName("summary")] public string? Summary { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }
    [JsonPropertyName("snippet")] public string? Snippet { get; set; }
}

/// <summary>抓取请求体。</summary>
internal sealed class DsFetchRequest
{
    [JsonPropertyName("url")] public string Url { get; set; } = "";
}

/// <summary>抓取响应：标题 + Markdown 正文。</summary>
internal sealed class DsFetchResponse
{
    [JsonPropertyName("title")] public string? Title { get; set; }
    [JsonPropertyName("content")] public string? Content { get; set; }
}
