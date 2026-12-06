using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services;

namespace WoWSBattleAssistant.Services.AI.DeepSeek;

// ============================================================
//  DeepSeek 官方 API 客户端（2026-11-14）
//
//  定位：IAiChatTransport 的官方实现，**彻底替代网页逆向**（chat.deepseek.com + PoW）。
//  全部端点是官方 OpenAI 兼容协议，不引任何新 NuGet 包（HttpClient + System.Text.Json）。
//
//  本文档覆盖的端点：
//    A. POST /chat/completions         对话 / 视觉 / 思考模式 / function calling / SSE 流式
//    B. POST /files                    上传文件（图片拿 file_id 多轮复用 / 文档给 OCR 用）
//    C. POST /v1/tools/ocr             版面识别（返回带 <｜box｜> 坐标的文本）
//    D. POST /v1/tools/asr             语音识别（16k 16bit WAV / Ogg Opus，≤8MiB、≤120s）
//    E. POST /v1/tools/tts             语音合成（stella 女声 / tide 男声，返回 wav 字节）
//    F. POST /v1/tools/search          网页搜索（5 元/1000 次）
//    G. POST /v1/tools/fetch           网页抓取（返回 Markdown，5 元/1000 次）
//
//  工程约束：
//    · HttpClient 全程静态复用（handler 池化 + 长连接），绝不每次 new；
//    · 每次调用都重新从 Func&lt;AppSettings&gt; 读配置：用户改 Key / 模型不用重启程序；
//    · **日志和异常里绝不出现 API Key**，需要展示时用 MaskKey 脱敏成 sk-***后4位；
//    · 所有公开方法都带 CancellationToken 并向下传递。
// ============================================================

/// <summary>DeepSeek 官方 API 客户端。</summary>
public sealed class DeepSeekApiClient : IAiChatTransport
{
    /// <summary>官方 base URL。文档：所有端点都在这个域名下，鉴权 Authorization: Bearer &lt;API_KEY&gt;。</summary>
    public const string OfficialBaseUrl = "https://api.deepseek.com";

    /// <summary>Beta base URL：只有它才认 tools[].function.strict。</summary>
    public const string BetaBaseUrl = "https://api.deepseek.com/beta";

    /// <summary>没配置模型时的兜底值（2026-10 实测可用的旗舰模型）。</summary>
    public const string DefaultModel = "deepseek-flash";

    /// <summary>普通请求（含非流式对话、OCR、搜索…）单次超时：120 秒。</summary>
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(120);

    /// <summary>
    /// 流式请求的"首字节超时"：60 秒内必须收到响应头。
    /// 比普通请求短——真的能出字的话，响应头通常 1~3 秒就到；
    /// 60 秒还没开始，说明链路或服务端出问题了，早点报错别让用户干等。
    /// </summary>
    private static readonly TimeSpan StreamFirstByteTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// 流式请求的"整体超时"：600 秒。
    /// 长思考 + 长回答可能跑十几分钟，但绝不能无限挂着（战斗中会卡住会话队列）。
    /// </summary>
    private static readonly TimeSpan StreamTotalTimeout = TimeSpan.FromSeconds(600);

    /// <summary>流式请求的"读超时"：两段数据间隔超过这个值就认为连接假死。</summary>
    private static readonly TimeSpan StreamReadTimeout = TimeSpan.FromSeconds(120);

    /// <summary>可重试状态码：只有这四个。429 限流、500/503/504 服务端抖动。</summary>
    private static readonly int[] RetryableStatusCodes = { 429, 500, 503, 504 };

    /// <summary>最多重试次数（首次之外再试 3 次，即单请求最多 4 次）。</summary>
    private const int MaxRetryAttempts = 3;

    /// <summary>
    /// 全局复用的 HttpClient。
    /// · Timeout 设成无限：超时由我们自己用 CancellationTokenSource 控制（流式读超时才能分开算）；
    /// · SocketsHttpHandler 池化连接 10 分钟，战斗中高频短请求不用反复 TCP/TLS 握手。
    /// </summary>
    private static readonly HttpClient Http = CreateHttpClient();

    private readonly Func<AppSettings> _settingsAccessor;

    /// <summary>只提示一次"Key 格式可疑"，避免每条请求都刷日志。</summary>
    private bool _keyFormatWarned;

    /// <summary>
    /// 创建客户端。
    /// </summary>
    /// <param name="settingsAccessor">
    /// 配置读取委托。**每次请求都会重新调用**（而不是构造时快照），
    /// 这样用户在设置面板里改 Key/模型后立刻生效，无需重启。
    /// </param>
    public DeepSeekApiClient(Func<AppSettings> settingsAccessor)
    {
        _settingsAccessor = settingsAccessor ?? throw new ArgumentNullException(nameof(settingsAccessor));
    }

    /// <summary>
    /// 用量账本。默认写进程级共享实例（%APPDATA%\WoWSBattleAssistant\ai\usage.jsonl），
    /// 需要隔离统计时可以换一个实例。
    /// </summary>
    public AiUsageLedger Ledger { get; set; } = AiUsageLedger.Shared;

    /// <summary>
    /// 来源标签，写进用量账本，用来区分"这笔钱是谁花的"：
    /// pilot（智驾会话）/ assistant（辅助会话）/ spot（点亮决策）/ analysis（战局分析）/ tool（工具链）。
    /// </summary>
    public string SourceTag { get; set; } = "api";

    /// <summary>是否强制走 Beta 端点（默认关）。带 strict 工具时会自动切到 Beta，不需要手动开。</summary>
    public bool UseBetaEndpoint { get; set; }

    /// <summary>当前配置里的模型名（每次读取，实时生效）。</summary>
    public string CurrentModel => ResolveModel(null);

    // =====================================================================
    //  配置与鉴权
    // =====================================================================

    /// <summary>读配置快照；委托返回 null 时用默认配置兜底（防御式，不让空引用炸穿）。</summary>
    private AppSettings Settings => _settingsAccessor() ?? new AppSettings();

    /// <summary>
    /// 解析模型名：请求里指定优先，否则用设置里的 DeepSeekApiModel，再否则 deepseek-flash。
    /// </summary>
    private string ResolveModel(string? requested)
    {
        var model = !string.IsNullOrWhiteSpace(requested) ? requested : Settings.DeepSeekApiModel;
        return string.IsNullOrWhiteSpace(model) ? DefaultModel : model!.Trim();
    }

    /// <summary>
    /// 取 API Key；为空时抛中文异常。**任何情况下都不会把 Key 原文写进日志/异常。**
    /// </summary>
    private string ResolveApiKey()
    {
        var key = Settings.DeepSeekApiKey?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new InvalidOperationException(
                "未配置 DeepSeek 官方 API Key：请到「设置 → AI」填写 platform.deepseek.com 生成的 sk- 开头密钥。");
        }

        // 常见误配：把网页版 Token 填到了官方 API Key 里（网页 Token 不是 sk- 开头），
        // 那种情况所有请求都会 401，提前给一句可操作的提示比让用户看 401 强。
        if (!_keyFormatWarned && !key.StartsWith("sk-", StringComparison.OrdinalIgnoreCase))
        {
            _keyFormatWarned = true;
            AppLog.Warn($"DeepSeek 官方 API Key 格式可疑（{MaskKey(key)}）：官方 Key 通常以 sk- 开头。" +
                        "若填的是网页版 Token，请改用「DeepSeek 网页版」提供方。");
        }
        return key;
    }

    /// <summary>
    /// 提前校验配置（上层想在弹窗里立刻报错时可以调）。只校验，不打印 Key。
    /// </summary>
    public void EnsureConfigured()
    {
        _ = ResolveApiKey();
        _ = ResolveModel(null);
    }

    /// <summary>
    /// 脱敏 API Key：只留后 4 位。**所有要展示 Key 的地方都必须过这个函数。**
    /// </summary>
    public static string MaskKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "sk-***";
        var k = key.Trim();
        return k.Length <= 4 ? "sk-***" : "sk-***" + k[^4..];
    }

    // =====================================================================
    //  A. POST /chat/completions —— 非流式
    // =====================================================================

    /// <summary>
    /// 非流式补全。解析 content / reasoning_content / tool_calls / usage / finish_reason。
    /// 429/500/503/504 指数退避重试；400/401/402 直接抛可读中文异常。
    /// </summary>
    public async Task<AiChatResult> CompleteAsync(AiChatRequest request, CancellationToken ct = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));

        var plan = BuildChatPlan(request, stream: false);
        var json = JsonSerializer.Serialize(plan.Body, DsJson.Options);
        var sw = Stopwatch.StartNew();

        using var response = await SendCoreAsync(() => CreateJsonRequest(plan.Url, plan.ApiKey, json), "对话请求", streamMode: false, ct, mayBeBilled: true)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

        var result = ParseChatResponse(body, plan.Model);
        RecordUsage(plan.Model, result.Usage, sw.ElapsedMilliseconds, isStream: false, SourceTag);
        return result;
    }

    // =====================================================================
    //  A. POST /chat/completions —— SSE 流式
    // =====================================================================

    /// <summary>
    /// 流式补全（SSE）。
    ///
    /// 【三段式解析】
    ///   1. `data: {...}` 逐块反序列化；`data: [DONE]` 结束；
    ///   2. content / reasoning_content 是增量字符串，直接 yield；
    ///   3. tool_calls 是**按 index 分片**的：首块带 id/type/function.name，
    ///      后续块只带 function.arguments 的片段 → 这里按 index 累积后再 yield，
    ///      调用方拿到的 ArgumentsJson 可能仍是半截（要等 IsDone 才是完整 JSON）。
    ///
    /// 用 HttpCompletionOption.ResponseHeadersRead：响应头到了就开始读，
    /// 不会等整个响应体缓冲完（否则流式就没意义了）；读超时单独用 120 秒空闲判定。
    /// </summary>
    public async IAsyncEnumerable<AiChatDelta> StreamAsync(
        AiChatRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (request == null) throw new ArgumentNullException(nameof(request));

        var plan = BuildChatPlan(request, stream: true);
        var json = JsonSerializer.Serialize(plan.Body, DsJson.Options);
        var sw = Stopwatch.StartNew();
        AiUsage? usage = null;
        HttpResponseMessage? response = null;

        // 流式整体时限 600 秒：跨了整个"边生成边读"过程，不能挂在 HttpClient.Timeout 上
        // （HttpClient.Timeout 是全局的，会直接打断长流；这里只用 CancellationToken 收口）。
        using var streamCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        streamCts.CancelAfter(StreamTotalTimeout);

        try
        {
            response = await SendCoreAsync(
                    () => CreateJsonRequest(plan.Url, plan.ApiKey, json),
                    "流式对话",
                    streamMode: true,
                    ct,
                    allowRetry: true,
                    mayBeBilled: true)
                .ConfigureAwait(false);

            // index → 累积中的工具调用。SortedDictionary 让输出顺序稳定（0,1,2…）。
            var toolCalls = new SortedDictionary<int, ToolCallAccumulator>();
            string? finishReason = null;

            await using var stream = await response.Content.ReadAsStreamAsync(streamCts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            while (!ct.IsCancellationRequested)
            {
                var line = await ReadLineWithReadTimeoutAsync(reader, streamCts, ct).ConfigureAwait(false);
                if (line == null) break;                       // 服务器关了连接
                if (line.Length == 0) continue;                // SSE 空行 = 事件分隔

                // SSE 里也可能是 event:/id:/retry: 行，只认 data:
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();                   // 兼容 "data: " 与 "data:{"
                if (data.Length == 0) continue;
                if (data == "[DONE]") break;

                DsStreamChunk? chunk;
                try
                {
                    chunk = JsonSerializer.Deserialize<DsStreamChunk>(data, DsJson.Options);
                }
                catch (JsonException)
                {
                    // 单个 chunk 坏掉不该毁掉整轮对话：跳过继续读
                    AppLog.Warn($"DeepSeek 流式 chunk JSON 解析失败，已跳过：{Truncate(data, 200)}");
                    continue;
                }
                if (chunk == null) continue;

                if (chunk.Error != null)
                {
                    throw new InvalidOperationException(
                        $"DeepSeek 流式响应返回错误：{ExtractServerMessage(JsonSerializer.Serialize(chunk, DsJson.Options))}");
                }

                // 部分实现会在末尾 chunk 里带 usage；有就记下来
                if (chunk.Usage != null)
                {
                    usage = ToUsage(chunk.Usage);
                    // P0-4: 见 docs\AI核心审查_20261114.md —— 带 include_usage 时最后那个 chunk
                    // choices 是空数组、只有 usage；以前直接 continue 掉了，调用方永远拿不到用量。
                    if (usage != null) yield return new AiChatDelta { Usage = usage };
                }

                if (chunk.Choices == null || chunk.Choices.Count == 0) continue;

                foreach (var choice in chunk.Choices)
                {
                    if (!string.IsNullOrEmpty(choice.FinishReason))
                    {
                        finishReason = choice.FinishReason;
                        // P0-4: 见 docs\AI核心审查_20261114.md —— 把 finish_reason 传给调用方
                        // （会话层要按 stop / tool_calls / length 决定收尾方式，以前拿不到）
                        yield return new AiChatDelta { FinishReason = finishReason };
                    }

                    var delta = choice.Delta;
                    if (delta == null) continue;

                    if (!string.IsNullOrEmpty(delta.Content))
                        yield return new AiChatDelta { ContentDelta = delta.Content };

                    if (!string.IsNullOrEmpty(delta.ReasoningContent))
                        yield return new AiChatDelta { ReasoningDelta = delta.ReasoningContent };

                    if (delta.ToolCalls == null || delta.ToolCalls.Count == 0) continue;

                    foreach (var fragment in delta.ToolCalls)
                    {
                        var index = fragment.Index ?? 0;       // 缺 index 的兼容实现按 0 处理
                        if (!toolCalls.TryGetValue(index, out var slot))
                        {
                            slot = new ToolCallAccumulator();
                            toolCalls[index] = slot;
                        }
                        if (!string.IsNullOrEmpty(fragment.Id)) slot.Id = fragment.Id;
                        if (!string.IsNullOrEmpty(fragment.Function?.Name)) slot.Name = fragment.Function!.Name;
                        if (!string.IsNullOrEmpty(fragment.Function?.Arguments))
                            slot.Arguments.Append(fragment.Function!.Arguments);

                        // 每次合并后都抛一个快照：调用方可以边收边展示"正在调用 xxx"，
                        // 但 arguments 可能仍是不完整 JSON，**执行前必须等 IsDone**。
                        yield return new AiChatDelta
                        {
                            ToolCallDelta = new AiToolCall
                            {
                                Id = slot.Id ?? "",
                                Name = slot.Name ?? "",
                                ArgumentsJson = slot.Arguments.ToString(),
                            },
                        };
                    }
                }
            }

            if (finishReason == "content_filter")
            {
                AppLog.Warn("DeepSeek 流式响应被内容安全策略截断（finish_reason=content_filter）。");
            }
        }
        finally
        {
            // 无论正常结束、异常还是调用方提前 break，都要释放响应并记账
            response?.Dispose();
            RecordUsage(plan.Model, usage, sw.ElapsedMilliseconds, isStream: true, SourceTag);
        }

        yield return new AiChatDelta { IsDone = true };
    }

    // =====================================================================
    //  B. POST /files —— 上传文件拿 file_id
    // =====================================================================

    /// <summary>
    /// 上传文件，返回 file_id（形如 file-api-xxx）。
    ///
    /// purpose 语义（官方文档）：
    ///   · user_data              → 图片（多轮复用：下一轮请求里写 {"type":"file","file_id":...}）
    ///   · text_recognition       → 文档，纯文本识别
    ///   · rich_layout_recognition→ 文档，保留版面/坐标
    ///
    /// ⚠ multipart 里 **purpose 必须排在 file 之前**：官方按字段顺序解析，
    ///   顺序错了会报参数缺失（这是特别容易踩的一个坑）。
    /// </summary>
    public async Task<string> UploadFileAsync(
        byte[] bytes, string fileName, string purpose = "user_data", CancellationToken ct = default)
    {
        if (bytes == null || bytes.Length == 0) throw new ArgumentException("上传内容为空。", nameof(bytes));
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "file.bin";
        purpose = string.IsNullOrWhiteSpace(purpose) ? "user_data" : purpose.Trim();

        if (purpose is not ("user_data" or "text_recognition" or "rich_layout_recognition"))
            AppLog.Warn($"DeepSeek /files 的 purpose 取值不常见（{purpose}），官方只保证 user_data / text_recognition / rich_layout_recognition。");

        var key = ResolveApiKey();
        var url = OfficialBaseUrl + "/files";
        var sw = Stopwatch.StartNew();
        var fields = new[] { ("purpose", purpose) };

        using var response = await SendCoreAsync(
                () => CreateMultipartRequest(url, key, fields, bytes, fileName, "file"),
                "上传文件",
                streamMode: false,
                ct,
                // 上传不是幂等操作：重试可能产生重复文件、白占存储配额，所以失败直接抛
                allowRetry: false)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        RecordToolCall("files/upload", sw.ElapsedMilliseconds, SourceTag);

        var fileId = ParseFileId(body);
        if (string.IsNullOrWhiteSpace(fileId))
            throw new InvalidOperationException($"DeepSeek /files 未返回 file_id。服务端响应：{Truncate(body, 400)}");
        return fileId!;
    }

    /// <summary>从 /files 响应里取 id（兼容 id / file_id / data.id 三种写法）。</summary>
    private static string? ParseFileId(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            if (root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                return id.GetString();
            if (root.TryGetProperty("file_id", out var fid) && fid.ValueKind == JsonValueKind.String)
                return fid.GetString();
            if (root.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("id", out var nested) && nested.ValueKind == JsonValueKind.String)
                return nested.GetString();
        }
        catch (JsonException)
        {
            // 非 JSON 响应：交给调用方看原始文本
        }
        return null;
    }

    // =====================================================================
    //  C. POST /v1/tools/ocr
    // =====================================================================

    /// <summary>
    /// OCR / 版面识别。multipart 传 purpose + file，把每页 text 拼起来返回。
    /// 返回文本里**保留 &lt;｜box｜&gt;[[x1,y1,x2,y2]]&lt;｜/box｜&gt; 坐标标记**
    /// （坐标是 0~1000 的归一化值），上层要裁图/点坐标时直接解析这段标记即可。
    /// </summary>
    public async Task<string> OcrAsync(
        byte[] imageBytes, string fileName = "shot.png", string purpose = "rich_layout_recognition", CancellationToken ct = default)
    {
        if (imageBytes == null || imageBytes.Length == 0) throw new ArgumentException("OCR 输入为空。", nameof(imageBytes));
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "shot.png";
        purpose = string.IsNullOrWhiteSpace(purpose) ? "rich_layout_recognition" : purpose.Trim();

        var key = ResolveApiKey();
        var url = OfficialBaseUrl + "/v1/tools/ocr";
        var sw = Stopwatch.StartNew();
        var fields = new[] { ("purpose", purpose) };

        using var response = await SendCoreAsync(
                () => CreateMultipartRequest(url, key, fields, imageBytes, fileName, "file"),
                "OCR 识别",
                streamMode: false,
                ct,
                mayBeBilled: true)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        RecordToolCall("ocr", sw.ElapsedMilliseconds, SourceTag);

        var text = ParseOcrText(body);
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException($"DeepSeek OCR 未返回文本。服务端响应：{Truncate(body, 400)}");
        return text;
    }

    /// <summary>
    /// 从 OCR 响应里拼出全文。
    /// 优先 pages[].text（多页按顺序用空行分隔），兼容直接给 text 的实现。
    /// </summary>
    private static string ParseOcrText(string body)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<DsOcrResponse>(body, DsJson.Options);
            if (dto?.Pages is { Count: > 0 })
            {
                var sb = new StringBuilder();
                foreach (var page in dto.Pages)
                {
                    if (string.IsNullOrEmpty(page?.Text)) continue;
                    if (sb.Length > 0) sb.AppendLine().AppendLine();
                    sb.Append(page!.Text);
                }
                if (sb.Length > 0) return sb.ToString();
            }
            if (!string.IsNullOrWhiteSpace(dto?.Text)) return dto!.Text!.Trim();
        }
        catch (JsonException)
        {
            // 落到下面的裸文本兜底
        }

        // 兜底：响应不是我们认识的 JSON 结构，但可能本身就是纯文本
        var trimmed = body.Trim();
        return trimmed.StartsWith('{') || trimmed.StartsWith('[') ? "" : trimmed;
    }

    // =====================================================================
    //  D. POST /v1/tools/asr
    // =====================================================================

    /// <summary>
    /// 语音识别：16 kHz / 16 bit / 单声道 WAV 或 Ogg Opus，≤8 MiB、≤120 s，非流式，自动识别语种。
    /// multipart 里只传 file（不需要 purpose）。
    /// </summary>
    public async Task<string> TranscribeAsync(byte[] wavBytes, string fileName = "speech.wav", CancellationToken ct = default)
    {
        if (wavBytes == null || wavBytes.Length == 0) throw new ArgumentException("语音数据为空。", nameof(wavBytes));
        if (string.IsNullOrWhiteSpace(fileName)) fileName = "speech.wav";
        if (wavBytes.Length > 8 * 1024 * 1024)
            AppLog.Warn($"DeepSeek ASR 输入 {wavBytes.Length / 1024.0 / 1024.0:0.0} MiB 超过官方 8 MiB 上限，服务端可能拒绝。");

        var key = ResolveApiKey();
        var url = OfficialBaseUrl + "/v1/tools/asr";
        var sw = Stopwatch.StartNew();

        using var response = await SendCoreAsync(
                () => CreateMultipartRequest(url, key, Array.Empty<(string, string)>(), wavBytes, fileName, "file"),
                "语音识别",
                streamMode: false,
                ct,
                mayBeBilled: true)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        RecordToolCall("asr", sw.ElapsedMilliseconds, SourceTag);

        try
        {
            var dto = JsonSerializer.Deserialize<DsAsrResponse>(body, DsJson.Options);
            if (dto?.Text != null) return dto.Text.Trim();
        }
        catch (JsonException)
        {
            // 兼容直接返回纯文本的实现
        }
        var trimmed = body.Trim();
        if (trimmed.Length == 0)
            throw new InvalidOperationException("DeepSeek ASR 未返回文本。");
        return trimmed.StartsWith('{') ? throw new InvalidOperationException($"DeepSeek ASR 响应格式未知：{Truncate(body, 400)}") : trimmed;
    }

    // =====================================================================
    //  E. POST /v1/tools/tts
    // =====================================================================

    /// <summary>
    /// 语音合成：JSON {text, voice_id, format, filter_markdown}，返回 wav 字节。
    /// 音色：stella（女声，默认）/ tide（男声）。
    /// </summary>
    public async Task<byte[]> SynthesizeAsync(string text, string voiceId = "stella", CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("合成文本为空。", nameof(text));

        var key = ResolveApiKey();
        var url = OfficialBaseUrl + "/v1/tools/tts";
        var payload = new DsTtsRequest
        {
            Text = text,
            VoiceId = string.IsNullOrWhiteSpace(voiceId) ? "stella" : voiceId.Trim(),
            Format = "wav",
            FilterMarkdown = true,       // 别把 ** / # 念出来
        };
        var json = JsonSerializer.Serialize(payload, DsJson.Options);
        var sw = Stopwatch.StartNew();

        using var response = await SendCoreAsync(
                () => CreateJsonRequest(url, key, json),
                "语音合成",
                streamMode: false,
                ct,
                mayBeBilled: true)
            .ConfigureAwait(false);
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        RecordToolCall("tts", sw.ElapsedMilliseconds, SourceTag);

        if (LooksLikeWav(bytes)) return bytes;   // 主流情况：直接 audio/wav

        // 兼容两种少见的返回：JSON 里放 base64（data/audio/base64 字段）
        if (mediaType.Contains("json", StringComparison.OrdinalIgnoreCase) || LooksLikeJson(bytes))
        {
            var decoded = TryDecodeBase64Audio(bytes);
            if (decoded is { Length: > 0 }) return decoded!;
        }

        if (bytes.Length == 0)
            throw new InvalidOperationException("DeepSeek TTS 未返回音频数据。");
        return bytes;   // 兜底：把响应体当音频（可能是 mp3/ogg）
    }

    private static bool LooksLikeWav(byte[] bytes)
        => bytes.Length >= 12 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F';

    private static bool LooksLikeJson(byte[] bytes)
    {
        foreach (var b in bytes)
        {
            if (b == (byte)' ' || b == (byte)'\r' || b == (byte)'\n' || b == (byte)'\t') continue;
            return b == (byte)'{';
        }
        return false;
    }

    /// <summary>从 JSON 响应里找 base64 音频（data / audio / base64 / audio.data 等变体）。</summary>
    private static byte[]? TryDecodeBase64Audio(byte[] bytes)
    {
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            foreach (var name in new[] { "data", "audio", "base64", "audio_base64", "content" })
            {
                if (!root.TryGetProperty(name, out var el)) continue;
                if (el.ValueKind == JsonValueKind.String)
                {
                    var raw = el.GetString() ?? "";
                    if (raw.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        var comma = raw.IndexOf(',');
                        if (comma >= 0) raw = raw[(comma + 1)..];
                    }
                    return Convert.FromBase64String(raw);
                }
                if (el.ValueKind == JsonValueKind.Object &&
                    el.TryGetProperty("data", out var nested) && nested.ValueKind == JsonValueKind.String)
                {
                    return Convert.FromBase64String(nested.GetString() ?? "");
                }
            }
        }
        catch (Exception)
        {
            // 不是可解析的 base64 音频，让调用方拿兜底字节
        }
        return null;
    }

    // =====================================================================
    //  F. POST /v1/tools/search
    // =====================================================================

    /// <summary>
    /// 网页搜索。官方 count 范围 1~50，支持 site: / lang: / after: 等语法。
    /// 返回**给模型读的纯文本**（标题 + URL + 摘要），不是结构化对象——
    /// 上层一般直接拼进提示词，所以这里就按人/模型都能读的格式拼好。
    /// </summary>
    public async Task<string> SearchAsync(string query, int count = 5, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query)) throw new ArgumentException("搜索关键词为空。", nameof(query));

        var key = ResolveApiKey();
        var url = OfficialBaseUrl + "/v1/tools/search";
        var request = new DsSearchRequest
        {
            Query = query.Trim(),
            Count = Math.Clamp(count, 1, 50),
            NeedContent = true,      // 多拿点正文，模型判断更准（按次计费，不按字数）
        };
        var json = JsonSerializer.Serialize(request, DsJson.Options);
        var sw = Stopwatch.StartNew();

        using var response = await SendCoreAsync(
                () => CreateJsonRequest(url, key, json),
                "网页搜索",
                streamMode: false,
                ct,
                mayBeBilled: true)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        RecordToolCall("search", sw.ElapsedMilliseconds, SourceTag);

        return FormatSearchResults(body, query.Trim());
    }

    /// <summary>把 results[] 拼成给模型读的文本（title / url / summary）。</summary>
    private static string FormatSearchResults(string body, string query)
    {
        DsSearchResponse? dto = null;
        try
        {
            dto = JsonSerializer.Deserialize<DsSearchResponse>(body, DsJson.Options);
        }
        catch (JsonException)
        {
            // 落到裸文本兜底
        }

        if (dto?.Results == null || dto.Results.Count == 0)
        {
            var trimmed = body.Trim();
            return trimmed.StartsWith('{') || trimmed.StartsWith('[')
                ? $"（搜索「{query}」没有结果）"
                : trimmed;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"【联网搜索】{query}（{dto.Results.Count} 条）");
        var index = 1;
        foreach (var item in dto.Results)
        {
            if (item == null) continue;
            var title = string.IsNullOrWhiteSpace(item.Title) ? "(无标题)" : item.Title!.Trim();
            sb.AppendLine($"{index++}. {title}");
            if (!string.IsNullOrWhiteSpace(item.Url)) sb.AppendLine($"   URL: {item.Url!.Trim()}");
            var summary = item.Summary;
            if (string.IsNullOrWhiteSpace(summary)) summary = item.Content;
            if (string.IsNullOrWhiteSpace(summary)) summary = item.Snippet;
            if (!string.IsNullOrWhiteSpace(summary))
                sb.AppendLine($"   摘要: {Truncate(Flatten(summary!), 500)}");

            // 单条结果太长会把上下文撑爆：整体限制在 6000 字符左右
            if (sb.Length > 6000)
            {
                sb.AppendLine("…（结果过多，已截断）");
                break;
            }
        }
        return sb.ToString().TrimEnd();
    }

    // =====================================================================
    //  G. POST /v1/tools/fetch
    // =====================================================================

    /// <summary>抓取网页正文，返回 {title, content} 的 Markdown。</summary>
    public async Task<string> FetchAsync(string url, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url)) throw new ArgumentException("URL 为空。", nameof(url));

        var key = ResolveApiKey();
        var endpoint = OfficialBaseUrl + "/v1/tools/fetch";
        var payload = new DsFetchRequest { Url = url.Trim() };
        var json = JsonSerializer.Serialize(payload, DsJson.Options);
        var sw = Stopwatch.StartNew();

        using var response = await SendCoreAsync(
                () => CreateJsonRequest(endpoint, key, json),
                "网页抓取",
                streamMode: false,
                ct,
                mayBeBilled: true)
            .ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        RecordToolCall("fetch", sw.ElapsedMilliseconds, SourceTag);

        DsFetchResponse? dto = null;
        try
        {
            dto = JsonSerializer.Deserialize<DsFetchResponse>(body, DsJson.Options);
        }
        catch (JsonException)
        {
            // 裸文本兜底
        }

        if (dto == null || (string.IsNullOrWhiteSpace(dto.Content) && string.IsNullOrWhiteSpace(dto.Title)))
        {
            var trimmed = body.Trim();
            if (trimmed.Length == 0) throw new InvalidOperationException($"DeepSeek 抓取 {url} 未返回内容。");
            return trimmed.StartsWith('{') ? throw new InvalidOperationException($"DeepSeek 抓取响应格式未知：{Truncate(body, 400)}") : trimmed;
        }

        var content = dto.Content?.Trim() ?? "";
        var title = dto.Title?.Trim();
        return string.IsNullOrWhiteSpace(title) ? content : $"# {title}\n\n{content}";
    }

    // =====================================================================
    //  请求体组装（本文件最关键的逻辑：reasoning_content 回传、三种图片传法、工具格式）
    // =====================================================================

    /// <summary>一次请求的"计划"：请求体 + 实际 URL + 实际模型 + Key。重试时复用。</summary>
    private sealed record ChatPlan(DsChatRequestBody Body, string Url, string Model, string ApiKey);

    /// <summary>
    /// 组装请求体并决定端点（strict 工具 / 手动开关 → Beta）。
    /// 这里同时完成鉴权解析，出错会立刻抛中文异常（不会发出请求）。
    /// </summary>
    private ChatPlan BuildChatPlan(AiChatRequest request, bool stream)
    {
        var apiKey = ResolveApiKey();
        var model = ResolveModel(request.Model);

        var body = new DsChatRequestBody
        {
            Model = model,
            Stream = stream,
            MaxTokens = request.MaxOutputTokens > 0 ? request.MaxOutputTokens : 4096,
            Messages = BuildMessages(request),
            // 显式下发 thinking 开关：官方默认 enabled，这里写清楚 disabled 才能真关掉
            Thinking = new DsThinking { Type = request.Thinking ? "enabled" : "disabled" },
        };

        // P0-4: 见 docs\AI核心审查_20261114.md —— 流式必须显式要 usage，否则账本永远记 0 token
        if (stream) body.StreamOptions = new DsStreamOptions { IncludeUsage = true };

        if (request.Thinking)
        {
            // 思考模式下 temperature / presence_penalty / frequency_penalty 全部不生效（官方忽略，不报错）。
            // 既然不生效就干脆不发，避免使用者误以为调温度有用。
            body.ReasoningEffort = NormalizeReasoningEffort(request.ReasoningEffort);
        }
        else if (request.Temperature.HasValue)
        {
            body.Temperature = request.Temperature.Value;
        }

        var tools = BuildTools(request, model, out var needsBeta);
        body.Tools = tools;
        body.ToolChoice = BuildToolChoice(request.ToolChoice);

        var useBeta = UseBetaEndpoint || needsBeta;
        var baseUrl = useBeta ? BetaBaseUrl : OfficialBaseUrl;
        if (useBeta && request.Tools is { Count: > 0 })
            AppLog.Debug("DeepSeek 请求走 Beta 端点（strict 工具或手动开启）。");

        return new ChatPlan(body, baseUrl + "/chat/completions", model, apiKey);
    }

    /// <summary>
    /// 把契约层的消息列表转成官方 JSON。
    ///
    /// 【硬性坑 1：reasoning_content 必须原样回传 —— 由传输层兜底，调用方不用管】
    ///   官方铁律：**只要请求里带 tools，历史里每一条 assistant 消息的 reasoning_content
    ///   都必须原样回传**，漏一条就 400。
    ///   这里的实现是**默认行为**：遍历 messages 时，凡是 assistant 角色且 ReasoningContent
    ///   非空，就必然写回 reasoning_content —— 不做"本轮是否带 tools"的条件判断，
    ///   所以调用方（智驾/辅助会话、工具循环）只要把响应里的 reasoning_content 存回
    ///   AiMessage.ReasoningContent，就永远不会漏；不带 tools 时透传也无害。
    ///
    /// 【硬性坑 2：assistant 消息不能带图】
    ///   assistant 消息里出现 image_url → 400。这里把 assistant 的图块降级成文本并记日志。
    ///
    /// 【硬性坑 3：纯文本消息的 content 必须是字符串】
    ///   没有内容块（或块全被过滤）时不要拼数组，直接用字符串——
    ///   拼成空数组/只含空文本的数组会被服务端判成非法 content。
    /// </summary>
    private static List<DsMessage> BuildMessages(AiChatRequest request)
    {
        var result = new List<DsMessage>(request.Messages.Count);
        var hasAssistantReasoning = false;
        var hasAssistantMessages = false;

        foreach (var message in request.Messages)
        {
            if (message == null) continue;

            var role = NormalizeRole(message.Role);
            var ds = new DsMessage { Role = role };

            // ---- 视觉/工具历史字段 ----
            if (role == "assistant")
            {
                hasAssistantMessages = true;
                if (!string.IsNullOrEmpty(message.ReasoningContent))
                {
                    ds.ReasoningContent = message.ReasoningContent;
                    hasAssistantReasoning = true;
                }
                if (message.ToolCalls is { Count: > 0 })
                {
                    ds.ToolCalls = message.ToolCalls
                        .Where(tc => tc != null && !string.IsNullOrWhiteSpace(tc.Name))
                        .Select(tc => new DsToolCall
                        {
                            Id = string.IsNullOrWhiteSpace(tc.Id) ? Guid.NewGuid().ToString("N") : tc.Id,
                            Type = "function",
                            Function = new DsFunctionCall
                            {
                                Name = tc.Name.Trim(),
                                // arguments 是**原始 JSON 字符串**，不要再序列化一层
                                Arguments = string.IsNullOrWhiteSpace(tc.ArgumentsJson) ? "{}" : tc.ArgumentsJson,
                            },
                        })
                        .ToList();
                }
            }
            else if (role == "tool")
            {
                ds.ToolCallId = message.ToolCallId;
            }

            // ---- content ----
            var blocks = message.Blocks;
            if (blocks is { Count: > 0 })
            {
                if (role == "assistant")
                {
                    // assistant 带图 400：只保留文本部分
                    var text = string.Join("\n", blocks
                        .Where(b => b != null && string.Equals(b.Type, "text", StringComparison.OrdinalIgnoreCase))
                        .Select(b => b.Text)
                        .Where(t => !string.IsNullOrWhiteSpace(t)));
                    if (blocks.Any(b => b != null && !string.Equals(b.Type, "text", StringComparison.OrdinalIgnoreCase)))
                        AppLog.Warn("DeepSeek 官方 API：assistant 消息不允许携带图片/文件，已降级为纯文本。");
                    ds.Content = string.IsNullOrWhiteSpace(text) ? message.Content : text;
                }
                else
                {
                    var parts = new List<DsContentPart>();
                    foreach (var block in blocks)
                    {
                        if (block == null) continue;
                        var part = ToContentPart(block);
                        if (part != null) parts.Add(part);
                    }
                    // 块全被过滤（比如空 base64）时退回纯字符串，别发空数组
                    ds.Content = parts.Count > 0 ? parts : (object?)message.Content;
                }
            }
            else
            {
                ds.Content = role == "tool" ? (message.Content ?? "") : message.Content;
            }

            // ---- P0-8：带 tools 时，assistant 的 tool_calls 与 reasoning_content 必须成对出现 ----
            //
            // P0-8: 见 docs\AI核心审查_20261114.md —— 以前"自动回传 reasoning_content"只是注释里的约定，
            // 唯一兜底是一条 WARN，而且只在"历史里已经有 role=tool"时才触发，工具循环**第 1 轮**
            // （历史里还没有 tool 消息、但带了 30+ 个 tools）漏存就漏检，直接 400。
            //
            // 【为什么最终没按报告建议"直接抛 InvalidOperationException"】
            //   报告的写法假设"有 tool_calls 就一定有 reasoning_content"。但这是**前提未经验证**的假设：
            //   · 官方并没有承诺思考模式下每个 tool_calls 回复都包含思考链；
            //   · 某些轮次也可能因为 ContentFilter/长度截断而不带 reasoning_content。
            //   一旦命中这种正常响应，硬抛会让**整条会话永久卡死**（那条历史一直留在 _messages 里，
            //   每次 BuildRequest 都被拦，用户只能"新开对话"才能继续）——比原来的 400 更糟：
            //   400 至少还能在日志里看到服务端真正的原因。
            //   所以这里做成"**传输层强制诊断**"：本地精确拦截、点名是哪几个 tool_calls 缺了 reasoning、
            //   明确告诉排查方向，且每个请求形状只报一次（不刷日志），但**照旧把请求发出去** ——
            //   有问题让服务端 400（错误信息会带上这句），没问题就不误伤。
            //   会话层这边已经保证**不会**漏存（见 AiSessionBase.AppendAssistantMessage 与
            //   CompleteRoundAsync 的 reasoning 累积），所以这条分支正常情况下永远不触发，只当保险丝。
            if (request.Tools is { Count: > 0 }
                && ds.ToolCalls is { Count: > 0 }
                && string.IsNullOrWhiteSpace(ds.ReasoningContent))
            {
                string names;
                try { names = string.Join(", ", ds.ToolCalls.Select(tc => tc.Function?.Name)); }
                catch (Exception) { names = "?"; }   // 极端构造的调用集合也不能让格式化再抛一次
                WarnMissingReasoningOnce(names);
            }

            result.Add(ds);
        }

        // 带 tools 却一条 reasoning_content 都没有：这是最常见的 400 来源，提前提醒一句。
        // P0-8: 见 docs\AI核心审查_20261114.md —— 条件里去掉 hasToolMessages：
        // 工具循环第 1 轮历史里还没有 role=tool，但仍然可能因为漏存 reasoning 而被服务端判 400。
        if (request.Tools is { Count: > 0 } && hasAssistantMessages && !hasAssistantReasoning)
        {
            AppLog.Warn("DeepSeek 工具会话里没有回传任何 reasoning_content：若服务端返回 400，" +
                        "请确认每轮 assistant 消息都把响应里的 reasoning_content 原样存回 AiMessage.ReasoningContent。");
        }

        return result;
    }

    /// <summary>
    /// P0-8: 这个请求形状（缺 reasoning 的一组 tool_calls）已经报过警了吗。
    /// 用请求形状当键：同一份"坏历史"每轮只报一次，不会把日志刷满；历史变了会再报。
    /// </summary>
    private static readonly HashSet<string> ReportedMissingReasoningShapes = new(StringComparer.Ordinal);
    private static readonly object ReportedMissingReasoningGate = new();

    /// <summary>P0-8: 带 tools 的请求里出现"有 tool_calls 但没有 reasoning_content"的 assistant 消息 → 精确报警一次。</summary>
    private static void WarnMissingReasoningOnce(string toolNames)
    {
        var key = toolNames.Length > 200 ? toolNames[..200] : toolNames;
        lock (ReportedMissingReasoningGate)
        {
            if (!ReportedMissingReasoningShapes.Add(key)) return;
        }
        AppLog.Warn("DeepSeek 工具会话：请求里有一条 assistant 消息带 tool_calls 但没有 reasoning_content" +
                    $"（tool_calls: {toolNames}）。官方要求历史里 assistant 的 reasoning_content 必须原样回传，" +
                    "否则服务端大概率 400。请检查会话层是否把响应里的 reasoning_content 存回了 AiMessage.ReasoningContent。");
    }

    /// <summary>角色名归一化：契约层允许大小写混写，官方只认小写四种。</summary>
    private static string NormalizeRole(string? role)
    {
        var r = (role ?? "").Trim().ToLowerInvariant();
        return r switch
        {
            "system" => "system",
            "assistant" => "assistant",
            "tool" => "tool",
            _ => "user",
        };
    }

    /// <summary>
    /// 单个内容块 → 官方 content part。
    /// 覆盖图片三种传法：
    ///   ① Base64DataUrl：{"type":"image_url","image_url":{"url":"data:image/jpeg;base64,..."}}
    ///   ② ExternalUrl  ：{"type":"image_url","image_url":{"url":"https://..."}}
    ///   ③ FileId       ：{"type":"file","file_id":"file-api-xxx"}
    /// 另外支持 {"type":"file","file_data":"data:...","filename":"x.jpg"} 变体
    /// （契约没有专门字段，约定：Type="file" + ImageUrl=file_data + Text=filename）。
    /// </summary>
    private static DsContentPart? ToContentPart(AiContentBlock block)
    {
        var type = (block.Type ?? "text").Trim().ToLowerInvariant();

        if (type == "text")
        {
            // 空文本块没有意义，直接丢掉（有些兼容层不接受空 text）
            return string.IsNullOrEmpty(block.Text) ? null : new DsContentPart { Type = "text", Text = block.Text };
        }

        if (type == "image")
        {
            if (block.ImageKind == AiImageKind.FileId)
            {
                if (string.IsNullOrWhiteSpace(block.FileId))
                {
                    AppLog.Warn("DeepSeek 图片块用了 FileId 方式但 file_id 为空，已跳过该图。");
                    return null;
                }
                return new DsContentPart { Type = "file", FileId = block.FileId!.Trim() };
            }

            if (string.IsNullOrWhiteSpace(block.ImageUrl))
            {
                AppLog.Warn("DeepSeek 图片块缺少 URL/base64（常见原因：截图失败传了空串），已跳过该图。");
                return null;
            }

            var url = block.ImageUrl!.Trim();
            // 外部 URL 与 base64 data URL 走同一个 image_url 结构，区别只在 url 前缀
            if (block.ImageKind == AiImageKind.ExternalUrl && !url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                AppLog.Warn("DeepSeek 外部 URL 图片没有 http(s) 前缀，服务端大概率会拒绝。");

            return new DsContentPart
            {
                Type = "image_url",
                ImageUrl = new DsImageUrl { Url = url, Detail = NormalizeImageDetail(block.Detail) },
            };
        }

        if (type == "file")
        {
            if (!string.IsNullOrWhiteSpace(block.FileId))
                return new DsContentPart { Type = "file", FileId = block.FileId!.Trim() };
            if (!string.IsNullOrWhiteSpace(block.ImageUrl))
            {
                return new DsContentPart
                {
                    Type = "file",
                    FileData = block.ImageUrl!.Trim(),
                    FileName = string.IsNullOrWhiteSpace(block.Text) ? "file" : block.Text!.Trim(),
                };
            }
            AppLog.Warn("DeepSeek file 内容块既没有 file_id 也没有 file_data，已跳过。");
            return null;
        }

        // 未知类型：有文本就当文本，宁可降级也不要丢内容
        if (!string.IsNullOrWhiteSpace(block.Text)) return new DsContentPart { Type = "text", Text = block.Text };
        AppLog.Warn($"DeepSeek 不认识的内容块类型（{block.Type}），已跳过。");
        return null;
    }

    /// <summary>
    /// detail 归一化。官方 high 与 original 等价、auto 也等价于 original；
    /// 小地图这种细线图必须 original（low 会缩到 512×512 丢细节），全屏战斗画面用 low 省 token。
    /// </summary>
    private static string NormalizeImageDetail(string? detail)
    {
        return (detail ?? "").Trim().ToLowerInvariant() switch
        {
            "low" => "low",
            "high" => "high",
            "auto" => "auto",
            "original" => "original",
            _ => "original",
        };
    }

    /// <summary>
    /// 工具清单组装。
    /// · 标准 OpenAI function 格式；strict 只在 Beta 端点有效，所以有 strict 时自动切 Beta；
    /// · 内置联网 web_search **只有 deepseek-v4-pro 支持**；
    /// · 内置 web_search 不能与 deepseek_web_search / deepseek_read_url 同时声明（会 400）。
    /// </summary>
    private static List<DsTool>? BuildTools(AiChatRequest request, string model, out bool needsBeta)
    {
        needsBeta = false;
        var tools = new List<DsTool>();

        if (request.Tools is { Count: > 0 })
        {
            foreach (var def in request.Tools)
            {
                if (def == null || string.IsNullOrWhiteSpace(def.Name)) continue;

                var parsed = ParseParametersSchema(def.Name, def.ParametersJsonSchema);
                if (def.Strict) needsBeta = true;

                tools.Add(new DsTool
                {
                    Type = "function",
                    Function = new DsFunctionDef
                    {
                        Name = def.Name.Trim(),
                        Description = def.Description ?? "",
                        Parameters = parsed,
                        Strict = def.Strict ? true : null,
                    },
                });
            }
        }

        if (request.EnableWebSearch)
        {
            if (!SupportsBuiltInWebSearch(model))
            {
                AppLog.Warn($"DeepSeek 内置联网工具 web_search 仅 deepseek-v4-pro 支持，当前模型 {model}，已忽略 EnableWebSearch。");
            }
            else if (DeclaresWebSearchFunction(request.Tools))
            {
                AppLog.Warn("DeepSeek：已声明 web_search/deepseek_web_search/deepseek_read_url 函数工具，" +
                            "为免 400 不再附加内置 web_search（两者不能同时声明）。");
            }
            else
            {
                // 内置联网工具不是 function：只有 {"type":"web_search"}，没有 function 子对象
                tools.Add(new DsTool { Type = "web_search" });
            }
        }

        return tools.Count > 0 ? tools : null;
    }

    /// <summary>解析 ParametersJsonSchema 字符串；坏 JSON 退化为空对象 schema 并记日志。</summary>
    private static JsonNode ParseParametersSchema(string toolName, string? schemaJson)
    {
        if (!string.IsNullOrWhiteSpace(schemaJson))
        {
            try
            {
                var node = JsonNode.Parse(schemaJson);
                if (node is JsonObject) return node;
                AppLog.Warn($"DeepSeek 工具 {toolName} 的 parameters 不是 JSON 对象，已退化为空 schema。");
            }
            catch (JsonException ex)
            {
                AppLog.Warn($"DeepSeek 工具 {toolName} 的 JSON Schema 解析失败（{ex.Message}），已退化为空 schema。");
            }
        }
        return new JsonObject { ["type"] = "object", ["properties"] = new JsonObject() };
    }

    /// <summary>deepseek-v4-pro 是唯一支持内置 web_search 的模型。</summary>
    private static bool SupportsBuiltInWebSearch(string model)
        => model.Contains("v4-pro", StringComparison.OrdinalIgnoreCase);

    /// <summary>用户是否已经自己声明了联网类函数工具（与内置 web_search 互斥）。</summary>
    private static bool DeclaresWebSearchFunction(List<AiToolDef>? tools)
    {
        if (tools == null) return false;
        foreach (var t in tools)
        {
            if (t?.Name is not { } name) continue;
            if (name.Equals("web_search", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("deepseek_web_search", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("deepseek_read_url", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// tool_choice 组装：
    ///   省略 = auto（默认）；"none" = 禁用；其它字符串 = 强制调用该函数
    ///   （{"type":"function","function":{"name":"..."}}）。
    /// </summary>
    private static JsonNode? BuildToolChoice(string? toolChoice)
    {
        if (string.IsNullOrWhiteSpace(toolChoice)) return null;
        var value = toolChoice.Trim();

        if (value.Equals("auto", StringComparison.OrdinalIgnoreCase)) return null;
        if (value.Equals("none", StringComparison.OrdinalIgnoreCase)) return JsonValue.Create("none");

        return new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = value },
        };
    }

    /// <summary>
    /// 思考强度归一化。
    /// 官方认可 low / high / max；映射表：minimal→low、medium→high、xhigh→high、ultra→max。
    /// </summary>
    private static string NormalizeReasoningEffort(string? effort)
    {
        return (effort ?? "").Trim().ToLowerInvariant() switch
        {
            "low" or "minimal" => "low",
            "high" or "medium" or "xhigh" => "high",
            "max" or "ultra" => "max",
            _ => "high",     // 官方默认强度
        };
    }

    // =====================================================================
    //  响应解析
    // =====================================================================

    /// <summary>解析非流式响应：content / reasoning_content / tool_calls / usage / finish_reason。</summary>
    private static AiChatResult ParseChatResponse(string body, string model)
    {
        DsChatResponse? dto;
        try
        {
            dto = JsonSerializer.Deserialize<DsChatResponse>(body, DsJson.Options);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException(
                $"DeepSeek 响应不是合法 JSON（模型 {model}）：{ex.Message}；响应片段：{Truncate(body, 300)}", ex);
        }

        if (dto == null)
            throw new InvalidOperationException($"DeepSeek 返回空响应（模型 {model}）。");

        // 200 也可能包 error 体
        if (dto.Error != null || (dto.Choices == null || dto.Choices.Count == 0))
        {
            var message = ExtractServerMessage(body);
            if (dto.Error != null || !string.IsNullOrWhiteSpace(message))
                throw new InvalidOperationException($"DeepSeek 返回错误（模型 {model}）：{message}");
            throw new InvalidOperationException($"DeepSeek 响应没有 choices（模型 {model}）：{Truncate(body, 300)}");
        }

        var choice = dto.Choices[0];
        var msg = choice?.Message;

        var result = new AiChatResult
        {
            Content = string.IsNullOrEmpty(msg?.Content) ? null : msg!.Content,
            ReasoningContent = string.IsNullOrEmpty(msg?.ReasoningContent) ? null : msg!.ReasoningContent,
            FinishReason = choice?.FinishReason ?? "",
            Usage = ToUsage(dto.Usage),
            RawJson = Truncate(body, 4000),
        };

        if (msg?.ToolCalls is { Count: > 0 })
        {
            foreach (var call in msg.ToolCalls)
            {
                if (call == null) continue;
                var name = call.Function?.Name;
                if (string.IsNullOrWhiteSpace(name)) continue;   // 名字都没给，执行不了
                result.ToolCalls.Add(new AiToolCall
                {
                    Id = string.IsNullOrWhiteSpace(call.Id) ? Guid.NewGuid().ToString("N") : call.Id!,
                    Name = name!,
                    ArgumentsJson = string.IsNullOrWhiteSpace(call.Function?.Arguments) ? "{}" : call.Function!.Arguments!,
                });
            }
        }

        return result;
    }

    /// <summary>
    /// DsUsage → 契约层 AiUsage；缺失就返回 null（要求里明确"字段缺失就跳过"）。
    /// 命中缓存的输入 token 兼容三种写法（官方文档前后改过字段名）：
    ///   · usage.prompt_tokens_details.cached_tokens（现行）
    ///   · usage.prompt_cache_hit_tokens（同一含义的平铺写法）
    ///   · usage.cached_tokens（个别兼容实现的平铺写法）
    /// 取三者最大，全缺则 0。
    /// </summary>
    private static AiUsage? ToUsage(DsUsage? usage)
    {
        if (usage == null) return null;

        var cached = usage.PromptTokensDetails?.CachedTokens ?? 0;
        if (usage.PromptCacheHitTokens > cached) cached = usage.PromptCacheHitTokens;
        if (usage.CachedTokens > cached) cached = usage.CachedTokens;

        var total = usage.TotalTokens > 0 ? usage.TotalTokens : usage.PromptTokens + usage.CompletionTokens;
        return new AiUsage
        {
            PromptTokens = usage.PromptTokens,
            CompletionTokens = usage.CompletionTokens,
            TotalTokens = total,
            CachedTokens = cached,
        };
    }

    // =====================================================================
    //  HTTP 基础设施：统一鉴权头、超时、重试、错误翻译
    // =====================================================================

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(10),  // 长连接复用，战斗中高频请求
            ConnectTimeout = TimeSpan.FromSeconds(30),
            AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
        };
        // Timeout 交给每次请求的 CancellationTokenSource 管（流式要单独算读超时）
        return new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>构造 JSON POST 请求（每次重试都要新建 HttpRequestMessage，不能复用）。</summary>
    private static HttpRequestMessage CreateJsonRequest(string url, string apiKey, string json)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    /// <summary>
    /// 构造 multipart 请求。⚠ 字段顺序有语义：purpose 必须在 file 之前。
    /// </summary>
    private static HttpRequestMessage CreateMultipartRequest(
        string url,
        string apiKey,
        IReadOnlyList<(string Name, string Value)> fields,
        byte[] fileBytes,
        string fileName,
        string fileFieldName)
    {
        var form = new MultipartFormDataContent();

        // 先加普通字段（purpose），再加文件 —— 顺序不能反
        foreach (var (name, value) in fields)
            form.Add(new StringContent(value, Encoding.UTF8), name);

        var file = new ByteArrayContent(fileBytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(GuessMediaType(fileName));
        form.Add(file, fileFieldName, fileName);

        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        return request;
    }

    /// <summary>按扩展名猜 MIME（猜错通常也能过，但 Content-Type 对了更稳）。</summary>
    private static string GuessMediaType(string? fileName)
    {
        var ext = (System.IO.Path.GetExtension(fileName ?? "") ?? "").TrimStart('.').ToLowerInvariant();
        return ext switch
        {
            "png" => "image/png",
            "jpg" or "jpeg" => "image/jpeg",
            "webp" => "image/webp",
            "gif" => "image/gif",
            "bmp" => "image/bmp",
            "pdf" => "application/pdf",
            "docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            "doc" => "application/msword",
            "txt" or "md" => "text/plain",
            "wav" => "audio/wav",
            "mp3" => "audio/mpeg",
            "ogg" => "audio/ogg",
            "opus" => "audio/opus",
            _ => "application/octet-stream",
        };
    }

    /// <summary>
    /// 发送请求并处理重试。成功时**返回未释放的响应**，调用方负责 Dispose。
    ///
    /// 重试策略：
    ///   · 429 / 500 / 503 / 504：指数退避 + 抖动，最多再试 3 次；
    ///   · 网络异常 / 单次超时：同样重试；
    ///   · 400 / 401 / 402 / 403 / 404：不重试，立刻抛可读中文异常
    ///     （重试没有意义，只会拖慢报错）。
    ///
    /// 两个按端点区分的开关：
    ///   · <paramref name="allowRetry"/>=false：**完全不重试**（/files 上传用：
    ///     上传不是幂等操作，失败重试容易产生重复文件、白占存储配额）；
    ///   · <paramref name="mayBeBilled"/>=true：重试时用 AppLog.Info 明确播报"该请求可能已计费"，
    ///     让用户在日志/用量账本里能对上账（对话与按次计费的搜索/抓取/OCR/ASR/TTS 都算）。
    /// </summary>
    private static async Task<HttpResponseMessage> SendCoreAsync(
        Func<HttpRequestMessage> requestFactory,
        string operation,
        bool streamMode,
        CancellationToken ct,
        bool allowRetry = true,
        bool mayBeBilled = false)
    {
        var maxAttempts = allowRetry ? MaxRetryAttempts : 0;
        Exception? lastError = null;

        for (var attempt = 0; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();

            if (attempt > 0)
            {
                var delay = ComputeBackoff(attempt);
                if (mayBeBilled)
                {
                    // 计费类端点用 Info：用户看到"可能已计费"能解释账本里多出来的一笔
                    AppLog.Info($"DeepSeek {operation} 第 {attempt}/{maxAttempts} 次重试，" +
                                $"等待 {delay.TotalMilliseconds:0}ms（原因：{DescribeError(lastError)}；" +
                                "该请求可能已计费，请留意用量账本）");
                }
                else
                {
                    AppLog.Warn($"DeepSeek {operation} 第 {attempt}/{maxAttempts} 次重试，" +
                                $"等待 {delay.TotalMilliseconds:0}ms（原因：{DescribeError(lastError)}）");
                }
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }

            using var request = requestFactory();
            // 普通请求 120 秒；流式只等"首字节"60 秒（整体 600 秒由 StreamAsync 自己控）
            using var timeoutCts = new CancellationTokenSource(streamMode ? StreamFirstByteTimeout : RequestTimeout);
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);

            HttpResponseMessage? response = null;
            try
            {
                response = await Http.SendAsync(
                        request,
                        // 流式必须在响应头到达时就返回，不能等整个 body 缓冲完
                        streamMode ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead,
                        linkedCts.Token)
                    .ConfigureAwait(false);

                if (response.IsSuccessStatusCode) return response;

                var status = (int)response.StatusCode;
                var errorBody = await response.Content.ReadAsStringAsync(CancellationToken.None).ConfigureAwait(false);
                response.Dispose();
                response = null;

                if (IsRetryable(status) && attempt < maxAttempts)
                {
                    lastError = new InvalidOperationException($"HTTP {status}");
                    continue;
                }
                throw CreateApiException(status, errorBody);
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
            {
                response?.Dispose();
                lastError = ex;
                if (attempt < maxAttempts) continue;
                var limit = streamMode ? StreamFirstByteTimeout : RequestTimeout;
                throw new InvalidOperationException(
                    $"DeepSeek {operation} 超时（单次 {limit.TotalSeconds:0} 秒，已重试 {maxAttempts} 次）。" +
                    "战斗中网络抖动时请稍后重试，或把请求改走更轻的模型。", ex);
            }
            catch (HttpRequestException ex)
            {
                response?.Dispose();
                lastError = ex;
                if (attempt < maxAttempts) continue;
                throw new InvalidOperationException(
                    $"DeepSeek {operation} 网络请求失败（已重试 {maxAttempts} 次）：{ex.Message}", ex);
            }
        }

        // 理论上到不了这里（循环里要么 return 要么 throw），保留兜底
        throw new InvalidOperationException(
            $"DeepSeek {operation} 失败（已重试 {maxAttempts} 次）：{DescribeError(lastError)}");
    }

    private static bool IsRetryable(int status)
    {
        foreach (var code in RetryableStatusCodes)
            if (code == status) return true;
        return false;
    }

    /// <summary>指数退避 + 抖动：~500ms、~1000ms、~2000ms，各加 0~400ms 随机量打散并发。</summary>
    private static TimeSpan ComputeBackoff(int attempt)
    {
        var baseMs = 500.0 * Math.Pow(2, Math.Max(0, attempt - 1));
        return TimeSpan.FromMilliseconds(baseMs + Random.Shared.Next(0, 400));
    }

    private static string DescribeError(Exception? ex)
        => ex == null ? "未知" : $"{ex.GetType().Name}: {ex.Message}";

    /// <summary>
    /// 把 HTTP 状态码翻译成可读中文异常。**不含 API Key**（只可能包含 ErrorCode/服务端说明）。
    /// </summary>
    private static InvalidOperationException CreateApiException(int status, string body)
    {
        var serverMessage = ExtractServerMessage(body);

        var hint = status switch
        {
            400 => "请求参数被拒绝（400）。最常见三种原因：" +
                   "① 带 tools 的会话没有把历史每一条 assistant 的 reasoning_content 原样回传；" +
                   "② 图片/文件内容块格式不对（或 assistant 消息里带了图）；" +
                   "③ 用了 strict 工具但没走 https://api.deepseek.com/beta。",
            401 => "DeepSeek 官方 API Key 无效或已过期（401）：请到 platform.deepseek.com 重新生成，" +
                   "并确认设置里填的是 API Key（sk- 开头）而不是网页版 Token。",
            402 => "DeepSeek 账户余额不足（402）：请到 platform.deepseek.com 充值后再试。",
            403 => "没有访问该模型/接口的权限（403）：请确认账号已开通对应模型。",
            404 => "接口或模型不存在（404）：请检查设置里的模型名是否为 deepseek-flash / deepseek-v4-pro。",
            413 => "请求体过大（413）：图片 base64 内联会让请求体暴涨，建议改用 /files 上传拿 file_id 复用。",
            422 => "请求语义不合法（422）：请检查 tools 的 JSON Schema 与消息角色顺序。",
            429 => "请求过于频繁，触发限流（429）：重试后仍失败，请降低并发或稍等片刻。",
            >= 500 => $"DeepSeek 服务端错误（{status}），指数退避重试后仍失败，请稍后再试。",
            _ => $"DeepSeek 请求失败（HTTP {status}）。",
        };

        return new InvalidOperationException(
            string.IsNullOrWhiteSpace(serverMessage) ? hint : $"{hint}\n服务端说明：{serverMessage}");
    }

    /// <summary>从错误体里取人话：{"error":{"message":...}} / {"message":...} / 裸文本。</summary>
    private static string ExtractServerMessage(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var error))
                {
                    if (error.ValueKind == JsonValueKind.Object &&
                        error.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                        return Truncate(m.GetString() ?? "", 400);
                    if (error.ValueKind == JsonValueKind.String)
                        return Truncate(error.GetString() ?? "", 400);
                }
                if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
                    return Truncate(message.GetString() ?? "", 400);
            }
        }
        catch (JsonException)
        {
            // 非 JSON 错误体，直接截原文
        }
        return Truncate(body.Trim(), 400);
    }

    // =====================================================================
    //  流式辅助 / 用量记账
    // =====================================================================

    /// <summary>
    /// 流式逐行读 + 两级超时：
    ///   · 单行间隔超过 120 秒 → 判定连接假死；
    ///   · 整体超过 600 秒 → 判定该流太长，主动中止（防止战斗中会话队列被一个流粘死）。
    /// </summary>
    private static async Task<string?> ReadLineWithReadTimeoutAsync(
        StreamReader reader, CancellationTokenSource totalCts, CancellationToken userCt)
    {
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(totalCts.Token);
        readCts.CancelAfter(StreamReadTimeout);
        try
        {
            return await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!userCt.IsCancellationRequested)
        {
            if (totalCts.IsCancellationRequested)
                throw new InvalidOperationException(
                    $"DeepSeek 流式响应超过整体时限（{StreamTotalTimeout.TotalSeconds:0} 秒），已中止本次流。");
            throw new InvalidOperationException(
                $"DeepSeek 流式响应读取超时（{StreamReadTimeout.TotalSeconds:0} 秒没有新数据），已中止本次流。");
        }
    }

    /// <summary>工具调用的累积器（流式 tool_calls 按 index 合并用）。</summary>
    private sealed class ToolCallAccumulator
    {
        public string? Id;
        public string? Name;
        public StringBuilder Arguments { get; } = new();
    }

    /// <summary>记一次对话用量。**绝不因为统计失败影响主流程**（Ledger 内部已 try/catch）。</summary>
    private void RecordUsage(string model, AiUsage? usage, long elapsedMs, bool isStream, string source)
    {
        try
        {
            Ledger.Record("deepseek", model, usage, elapsedMs, isStream, source);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"AI 用量记账失败（不影响主流程）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 记一次工具端点调用（OCR/ASR/TTS/search/fetch/files）。这些端点不返回 token 用量，
    /// 但按次计费，所以记 0 token 也值得留痕（能统计调用次数与耗时）。
    /// </summary>
    private void RecordToolCall(string tool, long elapsedMs, string source)
    {
        try
        {
            Ledger.Record("deepseek", $"tool/{tool}", null, elapsedMs, isStream: false, source);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"AI 用量记账失败（不影响主流程）：{ex.GetType().Name}: {ex.Message}");
        }
    }

    // =====================================================================
    //  小工具
    // =====================================================================

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Length <= max ? text : text[..max] + "…";
    }

    /// <summary>把多行文本压成一行（搜索结果摘要里常有换行，拼进提示词会乱）。</summary>
    private static string Flatten(string text)
        => text.Replace("\r\n", " ").Replace('\n', ' ').Replace('\r', ' ').Trim();
}
