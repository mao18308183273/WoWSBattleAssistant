using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using WoWSBattleAssistant.Models;

namespace WoWSBattleAssistant.Services.AI.DeepSeek;

/// <summary>
/// DeepSeek 视觉识图分析器。
/// 协议与 OpenAI 兼容协议不同:需上传文件拿 file_id + PoW 挑战 + SSE 流,
/// 故独立实现 <see cref="IAIBattleAnalyzer"/>,不继承 OpenAICompatibleAnalyzer。
///
/// 调用链:
/// 1) chat_session/create → chat_session_id
/// 2) create_pow_challenge(target_path=/api/v0/file/upload_file) → 挑战
/// 3) 解 PoW → x-ds-pow-response;upload_file(multipart) → file_id
/// 4) 轮询 fetch_files 直到 status=SUCCESS、audit_result=pass
/// 5) create_pow_challenge(target_path=/api/v0/chat/completion) → 挑战
/// 6) 解 PoW;completion(SSE) → 累积 RESPONSE 片段
/// </summary>
public sealed class DeepSeekVisionAnalyzer : IAIBattleAnalyzer
{
    private const string BaseHost = "https://chat.deepseek.com";

    // ---- 浏览器指纹头（值以 2026-10-31 真实抓包为准，来源 /tmp/dsreq/log.requests.json）----
    //
    // 【x-client-bundle-id】抓包实测 = "com.deepseek.chat"（不是 com.deepseek.chat-web-prod）。
    //   前端 main.js 模块 40093 的映射：brand==="dseek" ? "com.deepseek.chat.nov" : "com.deepseek.chat"
    //   网页端 chat.deepseek.com 属于 deepseek 品牌 → 取 "com.deepseek.chat"。
    //   之前写死 "com.deepseek.chat-web-prod" 是 2026-09 的旧值，网页端已改。
    private const string ClientBundleId = "com.deepseek.chat";
    // 抓包实测 x-client-version = 2.7.0（之前写死 2.5.0，落后两个版本）。
    private const string ClientVersion = "2.7.0";

    // PoW 响应头名。前端 main.js 模块 84212 原文：
    //   d=(e,t,n)=>["X-DS-PoW-Response", n(JSON.stringify({algorithm,challenge,salt,answer,signature,target_path}))]
    //   l=(e,t)   =>["X-DS-Guest-PoW-Response", t(JSON.stringify({salt,answer}))]   ← 未登录访客变体
    // 已登录（带 Bearer token）必须用 X-DS-PoW-Response，且载荷必须带 target_path。
    // 注意：HTTP 头名大小写不敏感，历史上写成 "x-ds-pow-response" 与之等价、并非故障点；
    // 这里保持与前端完全一致，只是为了跟抓包逐字对照时不出歧义。
    // 真正的载荷格式（字段与顺序）与前端 btoa(JSON.stringify(...)) 逐字节一致，已实测比对通过。
    private const string PowHeaderName = "X-DS-PoW-Response";

    private const string UserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) " +
        "Chrome/151.0.0.0 Safari/537.36 Edg/151.0.0.0";
    private const string SecChUa = "\"Not=A?Brand\";v=\"99\", \"Microsoft Edge\";v=\"151\", \"Chromium\";v=\"151\"";

    private static readonly int TzOffset =
        (int)TimeZoneInfo.Local.GetUtcOffset(DateTime.UtcNow).TotalSeconds;

    private string _token;
    private readonly string _cookie;
    private readonly bool _thinkingEnabled;
    private readonly string _modelType; // 2026-09 合并升级：默认 "default"（统一模型），旧识图模式为 "vision"

    // ---- 轻量纯文本通道的会话状态 ----
    //
    // 结构化调用（点亮决策等）在对局中会连续触发多次，每次新建会话会拖慢并浪费，
    // 所以这里记住会话 id + 最后一条消息 id，后续用 parent_message_id 续接同一段对话。
    // 这也顺带让 AI 记得本局上下文（"这局我开的是 X"），决策更连贯。
    private static string? _textSessionId;
    private static string? _textParentMessageId;

    // ---- 设备标识 ----
    //
    // 抓包实证：网页端对**每一个** /api/ 请求都带 x-device-id + x-device-model，
    // 并且 POST /api/v0/users/auth_token/check_device 的 body 也是 {device_id, device_model}。
    // 这两个头是服务端风控（risk control）的一部分，缺失会被判为"无头客户端"。
    //
    // device_id 必须是**稳定**的 UUID（网页端存在 IndexedDB 里长期复用），
    // 所以这里从设置里读；没有就生成一个并回写，保证同一台机器每次请求都用同一个 id。
    // device_model 网页端抓包是空字符串，保持一致。
    private string _deviceId = "";
    private const string DeviceModel = "";
    // static：本进程是否已登记过设备。
    // 网页端是"页面加载时登记一次"，这里对应"本进程首次分析时登记一次"——
    // 分析器每次分析都会 new 一个实例，用实例字段会导致每轮分析都多打一个请求。
    private static bool _deviceReported;

    /// <summary>稳定的设备 ID（UUID v4 形态），首次使用时生成并持久化。</summary>
    private string DeviceId
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_deviceId)) return _deviceId;
            _deviceId = SettingsStore.Load().DeepSeekDeviceId ?? "";
            if (!IsValidDeviceId(_deviceId))
            {
                _deviceId = Guid.NewGuid().ToString("D");
                try
                {
                    var s = SettingsStore.Load();
                    s.DeepSeekDeviceId = _deviceId;
                    SettingsStore.Save(s);
                    AppLog.Info("已生成 DeepSeek 设备标识 (device_id)。");
                }
                catch (Exception ex)
                {
                    AppLog.Warn("保存 DeepSeek device_id 失败（本次仍可继续）: " + ex.Message);
                }
            }
            return _deviceId;
        }
    }

    /// <summary>校验 device_id 是否为 UUID 形态（前端模块 55652 的正则是同样的 UUID 校验）。</summary>
    private static bool IsValidDeviceId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        return Guid.TryParse(id, out _);
    }

    private static readonly HttpClient Http = CreateClient();

    public string ProviderName => "DeepSeek 视觉";

    public DeepSeekVisionAnalyzer(string token, string cookie, bool thinkingEnabled = true,
        string modelType = "default")
    {
        _token = token ?? string.Empty;
        _cookie = cookie ?? string.Empty;
        _thinkingEnabled = thinkingEnabled;
        // 防御：只接受已知取值，非法值回退到 default（统一模型）
        _modelType = modelType is "default" or "vision" ? modelType : "default";
    }

    private static HttpClient CreateClient()
    {
        var handler = new HttpClientHandler
        {
            UseCookies = false, // 手动带 Cookie 头,完全复刻抓包
            AutomaticDecompression = System.Net.DecompressionMethods.GZip
                | System.Net.DecompressionMethods.Deflate
                | System.Net.DecompressionMethods.Brotli,
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
        return c;
    }

    // ===== IAIBattleAnalyzer =====

    public async Task<BattleAnalysisResult> AnalyzeAsync(BattleAnalysisRequest request, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new BattleAnalysisResult { ProviderName = ProviderName };
        try
        {
            EnsureToken();

            // ===== 追问模式 =====
            // 优先复用已有的 DeepSeek 会话（同一 chat_session_id + parent_message_id），
            // 真正把追问接在同一段对话里；只有会话不可用时（如程序重启后）才退回"历史重构成文本 + 新开会话"。
            if (!string.IsNullOrWhiteSpace(request.FollowUpQuestion) && request.Conversation != null)
            {
                var ctx = request.Conversation;

                var fuImages = new List<(byte[] bytes, string name)>();
                if (!string.IsNullOrWhiteSpace(request.ImageBase64))
                    fuImages.Add((Convert.FromBase64String(request.ImageBase64), "minimap.png"));

                if (!string.IsNullOrWhiteSpace(ctx.DeepSeekSessionId))
                {
                    // 复用同一会话：直接把新问题（及新截图）发给已有会话
                    var parentId = string.IsNullOrWhiteSpace(ctx.DeepSeekLastMessageId) ? null : ctx.DeepSeekLastMessageId;
                    var fuChat = await ChatWithImagesAsync(request.FollowUpQuestion, fuImages,
                        thinkingEnabled: false, request.OnStreamChunk, ct,
                        sessionId: ctx.DeepSeekSessionId, parentMessageId: parentId);
                    result.Success = true;
                    result.Content = fuChat.Content;
                    result.DeepSeekSessionId = fuChat.SessionId;
                    result.DeepSeekLastMessageId = fuChat.MessageId;
                    result.Elapsed = sw.Elapsed;
                    return result;
                }

                // 兜底：无可用会话时，把历史对话重构成文本，新开一个会话
                var followUpPrompt = BuildFollowUpPrompt(ctx, request.FollowUpQuestion);
                var fuContent = await ChatWithImagesAsync(followUpPrompt, fuImages,
                    thinkingEnabled: false, request.OnStreamChunk, ct);
                result.Success = true;
                result.Content = fuContent.Content;
                // 新会话也要回传 id：让后续追问能复用本次会话，
                // 否则每次重启后都只能重开会话、上下文断裂
                result.DeepSeekSessionId = fuContent.SessionId;
                result.DeepSeekLastMessageId = fuContent.MessageId;
                result.Elapsed = sw.Elapsed;
                return result;
            }

            // ===== 正常分析 =====
            if (request.MinimapImage != null && string.IsNullOrWhiteSpace(request.ImageBase64))
                request.ImageBase64 = ScreenCaptureService.EncodeToBase64(request.MinimapImage);
            if (request.LineupImage != null && string.IsNullOrWhiteSpace(request.LineupImageBase64))
                request.LineupImageBase64 = ScreenCaptureService.EncodeToBase64(request.LineupImage);

            // 没截图也要能分析：只靠文本上下文（阵容 / 地图 / 天气 / 时长 / 实时数据 / 战绩）。
            // 以前这里直接抛异常，导致"没框选小地图 → 每局分析都失败"，日志里只反复报
            // "缺少小地图截图"，看起来像 AI 坏了。
            if (string.IsNullOrWhiteSpace(request.ImageBase64))
                AppLog.Warn("DeepSeek：未提供小地图截图，本次为纯文本分析（精度略降）。");

            var systemPrompt = string.IsNullOrWhiteSpace(request.SystemPrompt)
                ? DefaultSystemPrompt : request.SystemPrompt;
            var userText = BuildUserPrompt(request);
            var prompt = systemPrompt + "\n\n" + userText;

            // 收集图片(阵容在前,小地图在后)；没有图就发纯文本
            var images = new List<(byte[] bytes, string name)>();
            if (!string.IsNullOrWhiteSpace(request.LineupImageBase64))
                images.Add((Convert.FromBase64String(request.LineupImageBase64), "lineup.png"));
            if (!string.IsNullOrWhiteSpace(request.ImageBase64))
                images.Add((Convert.FromBase64String(request.ImageBase64), "minimap.png"));

            // ===== 同局上下文记忆（不落盘）=====
            // DeepSeek 网页端本身会记忆会话：只要复用同一个 chat_session_id 并在
            // parent_message_id 上续接，AI 就能看到本局此前的分析/追问。
            // 分析（非追问）也复用已有会话：同局内多次"分析"都接在同一段网页对话里，
            // 不会每次开新对话而失忆。没有可用会话（首次分析/重启后）则自动新建。
            var reuseCtx = request.Conversation;
            var reuseSessionId = string.IsNullOrWhiteSpace(reuseCtx?.DeepSeekSessionId)
                ? null : reuseCtx.DeepSeekSessionId;
            var reuseParentId = string.IsNullOrWhiteSpace(reuseCtx?.DeepSeekLastMessageId)
                ? null : reuseCtx.DeepSeekLastMessageId;

            var chat = await ChatWithImagesAsync(prompt, images, thinkingEnabled: _thinkingEnabled,
                request.OnStreamChunk, ct, sessionId: reuseSessionId, parentMessageId: reuseParentId);
            result.Success = true;
            result.Content = chat.Content;
            result.DeepSeekSessionId = chat.SessionId;
            result.DeepSeekLastMessageId = chat.MessageId;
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
            AppLog.Error($"DeepSeek 分析失败: {ex.Message}", ex);
            result.Success = false;
            result.Error = ex.Message;
            result.Elapsed = sw.Elapsed;
            return result;
        }
    }

    public async Task<ShipRecognitionResult> RecognizeShipsAsync(BitmapSource lineupImage, CancellationToken ct = default)
    {
        var result = new ShipRecognitionResult { ProviderName = ProviderName, LineupImage = lineupImage };
        try
        {
            EnsureToken();
            if (lineupImage == null)
                throw new InvalidOperationException("缺少阵容截图。");

            var pngBytes = ScreenCaptureService.EncodeToPngBytes(lineupImage);
            var prompt = RecognitionSystemPrompt + "\n\n" +
                "请识别这张《战舰世界》开局阵容截图中每一行的玩家名与舰船名,组成配对返回,严格只输出 JSON。";

            var chat = await ChatWithImagesAsync(prompt,
                new List<(byte[], string)> { (pngBytes, "lineup.png") },
                thinkingEnabled: false, onChunk: null, ct);

            result.RawContent = chat.Content;
            LineupParser.Parse(chat.Content, result);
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
            AppLog.Error($"DeepSeek 阵容识别失败: {ex.Message}", ex);
            result.Success = false;
            result.Error = ex.Message;
            return result;
        }
    }

    // ===== 轻量纯文本 / 结构化输出 =====

    /// <summary>
    /// 轻量纯文本补全：复用同一套 chat_session，不带图。
    ///
    /// 【为什么不另写一条 HTTP 链路】
    /// ChatWithImagesAsync 的 images 传空列表时，行为就是"纯文本对话"：
    /// 设备登记 → 复用会话 → 跳过上传 → completion PoW → SSE。
    /// 走同一条链路能复用会话（parent_message_id 续接）、复用 Token 刷新、
    /// 复用 SSE 解析，不必维护第二份协议代码（那是最容易漂移的地方）。
    /// </summary>
    public async Task<AiTextResult> CompleteTextAsync(
        string systemPrompt,
        string userPrompt,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new AiTextResult { ProviderName = ProviderName };
        try
        {
            EnsureToken();

            var prompt = string.IsNullOrWhiteSpace(systemPrompt)
                ? userPrompt
                : systemPrompt + "\n\n" + userPrompt;

            // 复用本进程内的会话，避免每次结构化调用都新开一段网页对话。
            // 结构化调用比较频繁（点亮决策可能一局十几次），新开会话会拖慢并浪费。
            var chat = await ChatWithImagesAsync(prompt, new List<(byte[], string)>(),
                thinkingEnabled: false, onChunk: null, ct,
                sessionId: _textSessionId, parentMessageId: _textParentMessageId);
            _textSessionId = chat.SessionId;
            _textParentMessageId = chat.MessageId;

            result.Success = true;
            result.Content = chat.Content;
            result.SessionId = chat.SessionId;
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
            AppLog.Warn($"DeepSeek 纯文本补全失败: {ex.Message}");
            result.Success = false;
            result.Error = ex.Message;
            result.Elapsed = sw.Elapsed;
            return result;
        }
    }

    /// <summary>
    /// 流式纯文本补全（对话面板用）：把 onChunk 透传给 SSE 解析，会话同样复用。
    /// 这样面板能"逐字出字"，而不是等整段生成完再一次性蹦出来。
    /// </summary>
    public async Task<AiTextResult> CompleteTextStreamAsync(
        string systemPrompt, string userPrompt, Action<string>? onChunk, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new AiTextResult { ProviderName = ProviderName };
        try
        {
            EnsureToken();
            var prompt = string.IsNullOrWhiteSpace(systemPrompt)
                ? userPrompt
                : systemPrompt + "\n\n" + userPrompt;

            var chat = await ChatWithImagesAsync(prompt, new List<(byte[], string)>(),
                thinkingEnabled: false, onChunk: onChunk, ct,
                sessionId: _textSessionId, parentMessageId: _textParentMessageId);
            _textSessionId = chat.SessionId;
            _textParentMessageId = chat.MessageId;

            result.Success = true;
            result.Content = chat.Content;
            result.SessionId = chat.SessionId;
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
            AppLog.Warn("DeepSeek 流式补全失败: " + ex.Message);
            result.Success = false;
            result.Error = ex.Message;
            result.Elapsed = sw.Elapsed;
            return result;
        }
    }

    /// <summary>结构化输出调用（抽取→校验→纠偏重试→降级）。</summary>
    public Task<StructuredResult> CompleteStructuredAsync(
        string systemPrompt,
        string userPrompt,
        IReadOnlyList<StructuredSchema> schema,
        Action<string>? onRaw = null,
        CancellationToken ct = default)
        => StructuredCallRunner.RunAsync(CompleteTextAsync, systemPrompt, userPrompt, schema, onRaw, ct);

    // ===== 核心流程 =====

    /// <summary>上传图片并发起一次视觉对话。可传入已存在的会话 ID 与父消息 ID 实现追问续接，否则新建会话。</summary>
    private async Task<ChatResult> ChatWithImagesAsync(string prompt, List<(byte[] bytes, string name)> images,
        bool thinkingEnabled, Action<string>? onChunk, CancellationToken ct,
        string? sessionId = null, string? parentMessageId = null, bool allowTokenRefresh = true)
    {
        // 0) 设备登记（网页端在页面加载时先做这一步）
        //
        // 抓包实证：POST /api/v0/users/auth_token/check_device
        //   body = {"device_id":"<uuid>","device_model":""}
        //   headers 带 x-device-id / x-device-model + Authorization
        //   响应 = {"code":0,...,"biz_data":{"rotate":null}}
        // 网页端用它把"当前 token 属于哪台设备"登记上去。
        // 这一步失败不阻断（best-effort），但成功能让后续请求带上合法的设备上下文。
        await ReportDeviceAsync(ct);

        // 1) 创建会话（仅在没有可复用会话时才新建）
        var realSessionId = string.IsNullOrWhiteSpace(sessionId)
            ? await CreateSessionAsync(ct)
            : sessionId!;
        AppLog.Info($"DeepSeek 会话就绪: {Truncate(realSessionId, 16)}");

        // 2~4) 逐张上传 + 轮询
        var fileIds = new List<string>();
        foreach (var img in images)
            fileIds.Add(await UploadAndConfirmAsync(img.bytes, img.name, thinkingEnabled, ct));
        AppLog.Info($"DeepSeek 图片上传完成: {fileIds.Count} 张");

        // 5~6) completion 的 PoW + SSE
        await EnsureHifAsync(ct);
        AppLog.Info($"DeepSeek hif 令牌就绪（dliq={GetHifCachedValue("dliq") != null}, leim={GetHifCachedValue("leim") != null}）");
        var powHeader = await BuildPowHeaderAsync("/api/v0/chat/completion", ct);
        AppLog.Info("DeepSeek completion PoW 求解完成");

        var body = new
        {
            chat_session_id = realSessionId,
            parent_message_id = ParseParentMessageId(parentMessageId),   // 追问续接：必须传数字(u32)，实测传字符串 "2" 会被 422 拒绝
            model_type = _modelType,               // 2026-09 合并后统一模型为 "default"，不再硬编码 "vision"
            prompt,
            ref_file_ids = fileIds,
            thinking_enabled = thinkingEnabled,
            search_enabled = false,
            action = (string?)null,
            preempt = false,
        };

        var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseHost}/api/v0/chat/completion");
        ApplyCommonHeaders(req);
        req.Headers.TryAddWithoutValidation(PowHeaderName, powHeader);
        var hifDliq = await GetHifAsync("dliq", ct);
        var hifLeim = await GetHifAsync("leim", ct);
        if (hifDliq != null)
            req.Headers.TryAddWithoutValidation("x-hif-dliq", hifDliq);
        else
            AppLog.Warn("x-hif-dliq 缺失（hif-dliq 域名不可达，已降级跳过该头，仅带 x-hif-leim 尝试）");
        if (hifLeim != null)
            req.Headers.TryAddWithoutValidation("x-hif-leim", hifLeim);
        else
            AppLog.Warn("x-hif-leim 缺失");
        if (hifDliq == null && hifLeim == null)
            throw new InvalidOperationException(
                "无法获取 DeepSeek 验证令牌(hif-dliq/hif-leim)：两个验证服务器域名均不可达（网络或 DNS 异常）。\n" +
                "建议：检查网络后重试，或在设置中切换 AI 提供方到【智谱 GLM】/【通义千问】（国内直连更稳定）。");
        req.Content = new StringContent(JsonSerializer.Serialize(body, JsonOpts), Encoding.UTF8, "application/json");

        using var resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        if (resp.StatusCode == System.Net.HttpStatusCode.Unauthorized && allowTokenRefresh && await TryRefreshTokenAsync(ct))
        {
            // Token 已过期，通过 Cookie 刷新后重试一次（重新走完整流程，PoW/hif 重新生成）
            return await ChatWithImagesAsync(prompt, images, thinkingEnabled, onChunk, ct,
                sessionId, parentMessageId, allowTokenRefresh: false);
        }
        if (!resp.IsSuccessStatusCode)
        {
            var errText = await resp.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"completion 请求失败 {resp.StatusCode}: {Truncate(errText, 500)}");
        }

        AppLog.Info("DeepSeek completion 请求已发送,等待流式响应...");
        using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var (content, messageId) = await ReadSseAsync(reader, onChunk, ct);
        AppLog.Info($"DeepSeek completion 完成,正文长度 {content.Length}");
        AppLog.Info($"DeepSeek completion 正文预览: {Truncate(content.Replace('\n', ' ').Replace('\r', ' '), 200)}");
        return new ChatResult { SessionId = realSessionId, MessageId = messageId, Content = content };
    }

    /// <summary>
    /// 设备登记：POST /api/v0/users/auth_token/check_device
    ///
    /// 抓包实证 body = {"device_id":"&lt;uuid&gt;","device_model":""}，
    /// 响应 {"code":0,...,"biz_data":{"rotate":null}}。
    /// 失败不抛异常（best-effort）—— 登记只是补充设备上下文，缺了不影响主链路。
    /// </summary>
    private async Task ReportDeviceAsync(CancellationToken ct)
    {
        // 每次进程只登记一次即可，避免每轮分析都多打一个请求。
        if (_deviceReported) return;
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post,
                $"{BaseHost}/api/v0/users/auth_token/check_device");
            ApplyCommonHeaders(req);
            req.Content = new StringContent(
                JsonSerializer.Serialize(new { device_id = DeviceId, device_model = DeviceModel }),
                Encoding.UTF8, "application/json");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var resp = await Http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode)
            {
                AppLog.Warn($"DeepSeek 设备登记失败 HTTP {resp.StatusCode}（已忽略，不影响分析）。");
                return;
            }
            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            var node = JsonNode.Parse(text);
            var code = JGet(JGet(node, "data"), "biz_code")?.GetValue<int>()
                ?? node?["code"]?.GetValue<int>() ?? -1;
            if (code == 0)
            {
                _deviceReported = true;
                AppLog.Info("DeepSeek 设备登记成功。");
            }
            else
            {
                AppLog.Warn($"DeepSeek 设备登记返回 code={code}（已忽略，不影响分析）。");
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            AppLog.Warn("DeepSeek 设备登记超时（已忽略，不影响分析）。");
        }
        catch (Exception ex)
        {
            AppLog.Warn("DeepSeek 设备登记异常（已忽略，不影响分析）: " + ex.Message);
        }
    }

    /// <summary>POST /api/v0/chat_session/create → 返回 chat_session_id</summary>
    private async Task<string> CreateSessionAsync(CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseHost}/api/v0/chat_session/create");
        ApplyCommonHeaders(req);
        req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        var json = await SendAndReadAsync(req, ct);
        var biz = GetBizData(json);
        // 会话 id 在 data.biz_data.chat_session.id；用 PickDeep 兜住层级变化。
        var sessionId = PickDeep(biz, "id", "chat_session_id", "session_id");
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new InvalidOperationException("创建会话失败:未返回 chat_session_id。");
        return sessionId;
    }

    /// <summary>上传单张图片并轮询确认通过审核。</summary>
    private async Task<string> UploadAndConfirmAsync(byte[] pngBytes, string filename, bool thinkingEnabled, CancellationToken ct)
    {
        var powHeader = await BuildPowHeaderAsync("/api/v0/file/upload_file", ct);
        AppLog.Info("DeepSeek 上传 PoW 求解完成");

        var fileContent = new ByteArrayContent(pngBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        var multipart = new MultipartFormDataContent
        {
            { fileContent, "file", filename }
        };

        var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseHost}/api/v0/file/upload_file");
        ApplyCommonHeaders(req);
        req.Headers.TryAddWithoutValidation(PowHeaderName, powHeader);
        req.Headers.TryAddWithoutValidation("x-model-type", _modelType);
        req.Headers.TryAddWithoutValidation("x-file-size", pngBytes.Length.ToString());
        req.Headers.TryAddWithoutValidation("x-thinking-enabled", thinkingEnabled ? "1" : "0");
        req.Content = multipart;

        var json = await SendAndReadAsync(req, ct);
        var biz = GetBizData(json);
        // upload_file 的 biz_data 本身就是文件对象（data.biz_data.id），但层级可能变，
        // 用 PickDeep 同时兼容 biz_data.id 与 biz_data.file.id 等写法。
        var fileId = PickDeep(biz, "id", "file_id");
        if (string.IsNullOrWhiteSpace(fileId))
            throw new InvalidOperationException("上传文件失败:未返回 file_id。");

        await PollFileStatusAsync(fileId, ct);
        return fileId;
    }

    /// <summary>取响应信封的 data.biz_data。</summary>
    private static JsonNode? GetBizData(JsonNode? root)
        => JGet(JGet(root, "data"), "biz_data");

    /// <summary>轮询 fetch_files 直到 SUCCESS 且 audit_result=pass。</summary>
    private async Task PollFileStatusAsync(string fileId, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var req = new HttpRequestMessage(HttpMethod.Get,
                $"{BaseHost}/api/v0/file/fetch_files?file_ids={Uri.EscapeDataString(fileId)}");
            ApplyCommonHeaders(req);
            var json = await SendAndReadAsync(req, ct);
            var biz = GetBizData(json);
            var files = JGet(biz, "files") as JsonArray;
            var file = files?.FirstOrDefault();
            if (file is JsonObject fileObj)
            {
                var status = fileObj["status"]?.ToString();
                var audit = fileObj["audit_result"]?.ToString();
                if (status == "SUCCESS")
                {
                    if (audit == "pass")
                        return;
                    if (audit == "block" || audit == "reviewing_fail")
                        throw new InvalidOperationException($"图片审核未通过(audit_result={audit})。");
                    // pass 之外的其他值继续轮询
                }
                else if (status == "FAILED")
                    throw new InvalidOperationException("文件处理失败。");
            }
            await Task.Delay(500, ct);
        }
        throw new InvalidOperationException("等待图片处理超时(60s)。");
    }

    // ===== PoW =====

    /// <summary>获取挑战并求解,返回 base64 编码的 x-ds-pow-response 头。</summary>
    private async Task<string> BuildPowHeaderAsync(string targetPath, CancellationToken ct)
    {
        var challenge = await GetPowChallengeAsync(targetPath, ct);
        // 防御：挑战必须是 JSON 对象（新协议若结构变化则给出清晰报错，而不是 JsonObject 类型异常）
        if (challenge is not JsonObject chObj)
            throw new InvalidOperationException($"PoW 挑战响应结构异常: {Truncate(challenge?.ToJsonString() ?? "null", 200)}");
        var ch = chObj["challenge"]?.ToString()
            ?? throw new InvalidOperationException("PoW 挑战缺少 challenge 字段。");
        var salt = chObj["salt"]?.ToString()
            ?? throw new InvalidOperationException("PoW 挑战缺少 salt 字段。");
        var difficulty = chObj["difficulty"]?.GetValue<long>()
            ?? throw new InvalidOperationException("PoW 挑战缺少 difficulty 字段。");
        var expireAt = chObj["expire_at"]?.GetValue<long>()
            ?? throw new InvalidOperationException("PoW 挑战缺少 expire_at 字段。");
        var signature = chObj["signature"]?.ToString()
            ?? throw new InvalidOperationException("PoW 挑战缺少 signature 字段。");

        var answer = await DeepSeekPowSolver.SolveAsync(ch, salt, difficulty, expireAt, ct);

        var powObj = new
        {
            algorithm = "DeepSeekHashV1",
            challenge = ch,
            salt,
            answer,
            signature,
            target_path = targetPath,
        };
        var powJson = JsonSerializer.Serialize(powObj, JsonOpts);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(powJson));
    }

    /// <summary>POST /api/v0/chat/create_pow_challenge</summary>
    private async Task<JsonNode> GetPowChallengeAsync(string targetPath, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{BaseHost}/api/v0/chat/create_pow_challenge");
        ApplyCommonHeaders(req);
        req.Content = new StringContent(
            JsonSerializer.Serialize(new { target_path = targetPath }), Encoding.UTF8, "application/json");
        var json = await SendAndReadAsync(req, ct);
        var biz = GetBizData(json);
        return JGet(biz, "challenge")
            ?? throw new InvalidOperationException("获取 PoW 挑战失败。");
    }

    // ===== hif 缓存 =====

    private static readonly object HifLock = new();
    private static (string value, DateTime expiry) _hifDliq = ("", DateTime.MinValue);
    private static (string value, DateTime expiry) _hifLeim = ("", DateTime.MinValue);
    private static DateTime _hifDliqFailUntil = DateTime.MinValue;
    private static DateTime _hifLeimFailUntil = DateTime.MinValue;

    /// <summary>过期则刷新两个 hif 令牌。任一失败不抛异常（降级），由调用方决定是否继续。</summary>
    private static async Task EnsureHifAsync(CancellationToken ct)
    {
        await GetHifAsync("dliq", ct);
        await GetHifAsync("leim", ct);
    }

    /// <summary>返回缓存的 hif 值（不触发网络），获取失败时返回 null。</summary>
    private static string? GetHifCachedValue(string kind)
    {
        lock (HifLock)
        {
            var cur = kind == "dliq" ? _hifDliq : _hifLeim;
            return (!string.IsNullOrEmpty(cur.value) && cur.expiry > DateTime.UtcNow) ? cur.value : null;
        }
    }

    private static async Task<string?> GetHifAsync(string kind, CancellationToken ct)
    {
        (string value, DateTime expiry) cur;
        DateTime failUntil;
        lock (HifLock)
        {
            cur = kind == "dliq" ? _hifDliq : _hifLeim;
            failUntil = kind == "dliq" ? _hifDliqFailUntil : _hifLeimFailUntil;
        }
        if (!string.IsNullOrEmpty(cur.value) && cur.expiry > DateTime.UtcNow)
            return cur.value;

        // 失败冷却期（5 分钟）内不再重试，直接返回 null（避免每次分析都干等 8s*3 次重试）
        if (failUntil > DateTime.UtcNow)
            return null;

        // 最多重试 2 次（共 3 次尝试）
        Exception? lastEx = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var url = $"https://hif-{kind}.deepseek.com/query";
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                req.Headers.UserAgent.ParseAdd(UserAgent);
                req.Headers.Accept.ParseAdd("*/*");
                req.Headers.TryAddWithoutValidation("sec-ch-ua", SecChUa);
                req.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
                req.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
                req.Headers.Referrer = new Uri("https://chat.deepseek.com/");
                req.Headers.Add("Origin", "https://chat.deepseek.com");
                // 抓包证据：hif 域名的 CORS 预检
                //   access-control-request-headers: x-client-bundle-id,x-client-locale,x-client-platform,
                //                                     x-client-timezone-offset,x-client-version
                // 说明网页端对 hif 请求同样带这 5 个 client 头，缺了可能被 hif 网关拒。
                req.Headers.TryAddWithoutValidation("x-client-bundle-id", ClientBundleId);
                req.Headers.TryAddWithoutValidation("x-client-locale", "zh_CN");
                req.Headers.TryAddWithoutValidation("x-client-platform", "web");
                req.Headers.TryAddWithoutValidation("x-client-timezone-offset", TzOffset.ToString());
                req.Headers.TryAddWithoutValidation("x-client-version", ClientVersion);

                // 独立短超时：hif 域名网络波动时快速失败快速重试，避免挂满共享 HttpClient 的超时
                using var hifCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                hifCts.CancelAfter(TimeSpan.FromSeconds(8));

                using var resp = await Http.SendAsync(req, hifCts.Token);
                if (!resp.IsSuccessStatusCode)
                    throw new InvalidOperationException($"获取 hif-{kind} 失败: {resp.StatusCode}");
                var json = await resp.Content.ReadAsStringAsync(hifCts.Token);
                var node = JsonNode.Parse(json);
                var value = JGet(JGet(JGet(node, "data"), "biz_data"), "value")?.ToString()
                    ?? throw new InvalidOperationException($"hif-{kind} 响应缺少 value。");

                var ttl = 600;
                if (resp.Headers.TryGetValues("x-hif-ttl", out var ttls))
                {
                    var first = ttls.FirstOrDefault();
                    if (first != null && int.TryParse(first, out var t) && t > 0) ttl = t;
                }
                var expiry = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(30, ttl - 30));

                lock (HifLock)
                {
                    if (kind == "dliq") _hifDliq = (value, expiry);
                    else _hifLeim = (value, expiry);
                }
                AppLog.Info($"hif-{kind} 获取成功,用时 {sw.ElapsedMilliseconds}ms,TTL {ttl}s");
                return value;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                lastEx = ex;
                if (attempt < 2)
                {
                    AppLog.Warn($"hif-{kind} 第{attempt+1}次失败({sw.ElapsedMilliseconds}ms): {ex.Message}，2秒后重试");
                    await Task.Delay(2000, ct);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                lastEx = new TimeoutException($"hif-{kind} 请求 8 秒超时。");
                if (attempt < 2)
                {
                    AppLog.Warn($"hif-{kind} 第{attempt+1}次失败({sw.ElapsedMilliseconds}ms): 8秒超时，2秒后重试");
                    await Task.Delay(2000, ct);
                }
            }
        }

        // 3 次都失败：记录冷却 5 分钟，返回 null 交由调用方降级处理（不再抛异常阻断整条链路）
        lock (HifLock)
        {
            if (kind == "dliq") _hifDliqFailUntil = DateTime.UtcNow + TimeSpan.FromMinutes(5);
            else _hifLeimFailUntil = DateTime.UtcNow + TimeSpan.FromMinutes(5);
        }
        AppLog.Warn($"hif-{kind} 获取失败已冷却 5 分钟。最后一次错误: {lastEx?.Message}");
        return null;
    }

    // ===== SSE 解析 =====

    /// <summary>读取 SSE 流,累积 RESPONSE 类型片段的正文,并返回助手消息 ID(用于追问续接)。</summary>
    private static async Task<(string content, string? messageId)> ReadSseAsync(
        StreamReader reader, Action<string>? onChunk, CancellationToken ct)
    {
        var fragments = new List<Fragment>();
        var finished = false;
        var lastRespLen = 0; // 跟踪上次 RESPONSE 总长度，用于计算增量
        string? messageId = null; // 助手消息真实 id（优先）
        string? tempId = null;    // 临时 id（兜底）
        int dataLines = 0;        // 收到的 data 行数（诊断用）
        var rawSamples = new List<string>();   // 前几行原始 data（协议变更时唯一的证据）
        var eventSamples = new Dictionary<string, string>();   // 事件名 → 首条 payload（协议变更证据）
        // 服务端的错误通道：hint / toast（前端 bundle 里 SC/Sf 两个 schema）。
        // 2026-10-31 抓包确认：正文为空时服务端往往只发 hint{type:"error",content:"..."}，
        // 我们以前把它当"没有 delta"忽略掉，所以只看到"未返回正文"。
        string? serverHint = null;
        var sw = System.Diagnostics.Stopwatch.StartNew();

        // 总超时 120s：防止服务端保持连接但不下发数据导致永久挂起
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(120));

        try
        {
            // 当前 SSE 事件名。前端 main.js 的 ST.onServerEvent 只对 "delta" 事件做 patch 解析，
            // "ready" 事件带 response_message_id（助手消息 id，用于 parent_message_id 续接）。
            var currentEvent = "";

            while (!finished)
            {
                var line = await reader.ReadLineAsync(timeoutCts.Token);
                if (line == null) break;

                if (line.Length == 0) continue;
                if (line[0] == ':') continue;

                if (line.StartsWith("event:"))
                {
                    currentEvent = line["event:".Length..].Trim();
                    // 2026-09 新协议：finish 事件与 close 事件都是流结束信号（旧协议只有 close）
                    if (currentEvent is "close" or "finish") finished = true;
                    continue;
                }

                if (!line.StartsWith("data:")) continue;
                var payload = line["data:".Length..].TrimStart();
                if (payload.Length == 0 || payload == "[DONE]") continue;
                dataLines++;

                // 只对 delta 事件做 patch 解析；其它事件（ready/hint/toast/…）的数据结构完全不同，
                // 混在一起解析会把提示文本当成正文片段追加进去。
                // （没有 event: 行的老服务端一律当 delta 处理。）
                // 每个事件名留一条样本：协议一变，"事件名"本身就是关键证据。
                // 2026-10-31 实测：75 行 data、0 片段，日志里"（没有 delta 事件）"——
                // 说明服务端不再用 event: delta，而我们只对 delta 做解析。
                if (eventSamples.Count < 8 && !eventSamples.ContainsKey(currentEvent))
                    eventSamples[currentEvent] = payload.Length > 300 ? payload[..300] : payload;

                if (currentEvent is "" or "delta")
                {
                    // 协议变更诊断：把前 3 条 delta 的原始 payload 留下来。
                    if (rawSamples.Count < 3)
                    {
                        rawSamples.Add($"[{currentEvent}] " + (payload.Length > 400 ? payload[..400] : payload));
                    }
                    finished |= ProcessSseData(payload, fragments);
                    // 抽取助手消息 id：优先用真实 message_id，缺失时用 temporary_id 兜底
                    ExtractMessageId(payload, ref messageId, ref tempId);
                }
                else if (currentEvent == "ready")
                {
                    // ready 事件：{"response_message_id":N,"request_message_id":N,"model_type":"..."}
                    // 这是续接 parent_message_id 的权威来源（session-migrator README §8 明确要求）。
                    ExtractReadyMessageId(payload, ref messageId);
                }
                else if (currentEvent is "hint" or "toast")
                {
                    // hint: {type:"warning"|"error", content, clear_response, finish_reason}
                    // toast: {content, type, finish_reason}
                    try
                    {
                        var node = JsonNode.Parse(payload) as JsonObject;
                        var type = node?["type"]?.ToString();
                        var content = node?["content"]?.ToString();
                        var fr = node?["finish_reason"]?.ToString();
                        if (!string.IsNullOrWhiteSpace(content))
                        {
                            serverHint = (type == "error" ? "服务端错误：" : "服务端提示：") + content +
                                         (string.IsNullOrWhiteSpace(fr) ? "" : $"（finish_reason={fr}）");
                            AppLog.Warn($"DeepSeek {currentEvent}: {serverHint}");
                        }
                        if (type == "error") finished = true;   // 出错就别再等了
                    }
                    catch { /* 结构不符就忽略，继续等 delta */ }
                }
                else if (payload.Contains("\"fragments\"", StringComparison.Ordinal))
                {
                    // 事件名变了但结构仍是 v.response.fragments → 照常解析。
                    // 2026-10-31 实测：75 行 data、0 片段，全是非 delta 事件；这条兜底
                    // 让"服务端换事件名"不再直接等于"AI 哑了"。
                    finished |= ProcessSseData(payload, fragments);
                    ExtractMessageId(payload, ref messageId, ref tempId);
                }

                // 流式回调：每次处理 SSE 数据后，报告新增的 RESPONSE 内容
                if (onChunk != null)
                {
                    var currentResp = new StringBuilder();
                    foreach (var f in fragments)
                        if (f.Type == "RESPONSE")
                            currentResp.Append(f.Content);
                    var currentLen = currentResp.Length;
                    if (currentLen > lastRespLen)
                    {
                        var delta = currentResp.ToString(lastRespLen, currentLen - lastRespLen);
                        onChunk(delta);
                        lastRespLen = currentLen;
                    }
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            AppLog.Warn($"DeepSeek SSE 120s 超时,已收到 {dataLines} 行 data、{fragments.Count} 个片段。");
            throw new InvalidOperationException($"DeepSeek 响应超时(120s)：服务端未完成生成。已收到 {dataLines} 行数据。请稍后重试。");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLog.Error($"DeepSeek SSE 解析异常,已处理 {dataLines} 行 data、{fragments.Count} 个片段: {ex.Message}", ex);
            throw;
        }

        if (!finished)
        {
            AppLog.Warn($"DeepSeek SSE 流结束但未收到 FINISHED,共 {dataLines} 行 data、{fragments.Count} 个片段,用时 {sw.ElapsedMilliseconds}ms。");
        }
        else
        {
            AppLog.Info($"DeepSeek SSE 完成: {dataLines} 行 data,用时 {sw.ElapsedMilliseconds}ms");
        }

        var sb = new StringBuilder();
        foreach (var f in fragments)
        {
            if (f.Type == "RESPONSE")
                sb.Append(f.Content);
        }
        var text = sb.ToString();

        // 【2026-10-31 修复】以前这里把"没解析到正文"包装成一句假答案返回，
        // 上层完全不知道失败了，用户看到的是"（未返回正文，思考链：）"。
        // 现在明确抛出 → 调用方标 Success=false → 界面显示可操作的错误。
        if (string.IsNullOrEmpty(text))
        {
            var types = string.Join(",", fragments.GroupBy(f => f.Type)
                .Select(g => $"{g.Key}×{g.Count()}"));
            var sampleText = eventSamples.Count > 0
                ? string.Join(" || ", eventSamples.Select(kv => $"[{kv.Key}] {kv.Value}"))
                : "（一个 data 事件都没收到）";
            AppLog.Warn($"DeepSeek 正文为空：{dataLines} 行 data，片段[{types}]，" +
                        $"事件样本：{sampleText}");
            if (rawSamples.Count > 0)
                AppLog.Warn("DeepSeek delta 原始样本：" + string.Join(" || ", rawSamples));

            // 有服务端 hint 就直接把它当错误原因（比"未返回正文"有用得多）
            if (!string.IsNullOrWhiteSpace(serverHint))
                throw new InvalidOperationException("DeepSeek 没有返回正文。" + serverHint);

            throw new InvalidOperationException(
                $"DeepSeek 没有返回正文（收到 {dataLines} 行数据、片段 {(fragments.Count == 0 ? "0" : types)}）。" +
                "常见原因：登录态过期 / 协议字段变更。原始响应已写入 app.log，可发给开发者定位。");
        }

        return (text, messageId ?? tempId);
    }

    /// <summary>DeepSeek 的 parent_message_id 期望 u32 数字类型：SSE 返回的 message_id 以字符串形式存储，
    /// 直接序列化会被 422 拒绝（invalid type: string, expected u32），这里转成数字；非数字 id 原样返回兜底。</summary>
    private static object? ParseParentMessageId(string? parentMessageId)
    {
        if (string.IsNullOrWhiteSpace(parentMessageId)) return null;
        if (long.TryParse(parentMessageId, out var id)) return id;
        return parentMessageId;
    }
    /// <summary>
    /// 从 SSE "ready" 事件里取 response_message_id（助手消息 id）。
    ///
    /// 前端 main.js 的 ST.onServerEvent：
    ///   case "ready": this.onEvent({event:Sk.ready, data:{responseMessageId:e.data.response_message_id, ...}})
    /// 也就是 ready 事件的 data 顶层就有 response_message_id（不是 v.response.message_id）。
    /// 这个 id 是续接 parent_message_id 的权威来源 —— 缺了它追问就会另起分支、上下文断掉。
    /// </summary>
    private static void ExtractReadyMessageId(string payload, ref string? messageId)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(payload); }
        catch { return; }
        if (node is not JsonObject obj) return;
        var rid = obj["response_message_id"]?.ToString();
        if (!string.IsNullOrWhiteSpace(rid))
            messageId = rid;
    }

    /// <summary>从一条 SSE data 里读取助手消息 id（DeepSeek 视觉：v.response.message_id / temporary_id）。</summary>
    private static void ExtractMessageId(string payload, ref string? messageId, ref string? tempId)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(payload); }
        catch { return; }
        // 防御：非 JSON 对象直接返回
        if (node is not JsonObject obj) return;

        // 防御：中间节点 v 也必须是对象（?.只防 null 不防类型错误，v 为字符串/数组时 ["response"] 会抛）
        if (obj["v"] is not JsonObject vObj) return;
        var resp = vObj["response"];
        if (resp is not JsonObject r) return;

        var mid = r["message_id"]?.ToString();
        if (!string.IsNullOrWhiteSpace(mid))
            messageId = mid;
        var tid = r["temporary_id"]?.ToString();
        if (!string.IsNullOrWhiteSpace(tid))
            tempId = tid;
    }

    /// <summary>处理一条 SSE data,返回 true 表示收到完成信号。</summary>
    private static bool ProcessSseData(string payload, List<Fragment> fragments)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(payload); }
        catch { return false; }
        // 防御：非 JSON 对象（字符串/数组/数字等）直接跳过，避免 "The node must be of type 'JsonObject'"
        if (node is not JsonObject root) return false;

        // 初始完整响应:{"v":{"response":{...,"fragments":[...]}}}
        if (root["v"] is JsonObject vObj && vObj["response"] is JsonObject respObj)
        {
            if (respObj["fragments"] is JsonArray arr)
            {
                foreach (var f in arr)
                    AddFragment(fragments, f);
            }
            var st = respObj["status"]?.ToString();
            return st == "FINISHED";
        }

        var p0 = root["p"]?.ToString();
        var o = root["o"]?.ToString();
        var val = root["v"];

        // 2026-09 新协议路径格式兼容：可能带前导 "/"（/response/fragments）或点号分隔（response.fragments），
        // 统一归一化为 "response/fragments" 形式再比较，旧格式（response/fragments）不受影响。
        var p = p0 == null ? null : NormalizeDeltaPath(p0);

        if (p == null)
        {
            // 纯 {"v":"片段"} → 追加到当前最后一个片段
            if (val is JsonValue jv && fragments.Count > 0)
                fragments[^1].Content.Append(jv.ToString());
            return false;
        }

        // 批量操作
        //
        // 前端 main.js 的 SI.parse：BATCH 的 v 是数组，每一项自己带 {p,o,v}，
        // 子路径会拼上父路径（"父路径/子路径"）。所以 BATCH 里除了状态，
        // **也可能夹着正文片段** —— 以前这里只看状态、把正文全丢了，
        // 表现为"模型明明在回答、但界面只拿到零星几个字"。
        if (o == "BATCH" && val is JsonArray batch)
        {
            bool done = false;
            foreach (var item in batch)
            {
                // 防御：item 必须是 JSON 对象才访问字段
                if (item is not JsonObject itemObj) continue;
                var ip = itemObj["p"]?.ToString();
                if (ip != null) ip = NormalizeDeltaPath(ip);
                var io = itemObj["o"]?.ToString();
                var iv = itemObj["v"];

                // 子路径前缀：父路径非空时拼上（前端 SI.parse 的行为）
                var full = ip;
                if (ip != null && !string.IsNullOrEmpty(p) && p != "response")
                    full = NormalizeDeltaPath(p + "/" + ip);

                if (full != null && ApplyFragmentPatch(full, io, iv, fragments))
                    done = true;
            }
            return done;
        }

        // 单条 patch：片段新增 / 正文追加 / 状态
        return ApplyFragmentPatch(p, o, val, fragments);
    }

    /// <summary>
    /// 应用一条 fragment 相关 patch（路径形如 response/fragments[/{idx}]/content）。
    /// 返回 true 表示这条 patch 带来了完成信号。
    /// </summary>
    private static bool ApplyFragmentPatch(string p, string? o, JsonNode? val, List<Fragment> fragments)
    {
        // 新增片段：response/fragments + APPEND + 数组
        if (p == "response/fragments" && o == "APPEND" && val is JsonArray newFrags)
        {
            foreach (var f in newFrags)
                AddFragment(fragments, f);
            return false;
        }

        // 片段正文追加。
        //
        // 【为什么要按路径里的下标定位，而不是一律追加到最后一个片段】
        // 前端 main.js 的 Sn.write 会把路径按 "/" 拆开解析（数组下标是数字段），
        // 所以带思考链时正文路径是 response/fragments/0/content（思考）与
        // response/fragments/1/content（回答）——是两个不同的片段。
        // 以前这里一律 append 到 fragments[^1]（最后一个），
        // 于是思考内容被并进了回答片段，输出会夹带一堆思考链文字。
        var idx = ParseFragmentIndex(p);
        if (idx >= 0 && p.EndsWith("/content", StringComparison.Ordinal))
        {
            if (val != null)
            {
                // 下标越界说明该片段还没收到（片段数组是随 delta 陆续下发的），
                // 这时补一个空片段占位，保证内容不会丢。
                while (fragments.Count <= idx)
                    fragments.Add(new Fragment { Type = "RESPONSE", Content = new StringBuilder() });
                fragments[idx].Content.Append(val.ToString());
            }
            return false;
        }

        // 兜底：只带 /content 结尾但路径里没有下标（老协议）→ 追加到最后一个片段
        if (idx < 0 && p.EndsWith("/content", StringComparison.Ordinal))
        {
            if (fragments.Count > 0 && val != null)
                fragments[^1].Content.Append(val.ToString());
            return false;
        }

        // 完成信号：response/status 或 response/quasi_status = FINISHED
        if ((p == "response/status" || p == "response/quasi_status")
            && val?.ToString() == "FINISHED")
            return true;

        return false;
    }

    /// <summary>
    /// 从路径 response/fragments/{idx}/content 里解析片段下标；不是这个形状返回 -1。
    /// </summary>
    private static int ParseFragmentIndex(string p)
    {
        // 形如 "response/fragments/0/content"
        const string prefix = "response/fragments/";
        if (!p.StartsWith(prefix, StringComparison.Ordinal)) return -1;
        var rest = p[prefix.Length..];
        var slash = rest.IndexOf('/');
        if (slash <= 0) return -1;
        var numPart = rest[..slash];
        return int.TryParse(numPart, out var idx) && idx >= 0 ? idx : -1;
    }

    /// <summary>归一化 SSE delta 路径：去前导斜杠、点号转斜杠，统一成 "response/fragments" 风格。</summary>
    private static string NormalizeDeltaPath(string p)
        => p.TrimStart('/').Replace('.', '/');

    private static void AddFragment(List<Fragment> fragments, JsonNode? f)
    {
        if (f == null) return;
        // 防御：fragment 必须是 JSON 对象（新协议若把片段压成字符串/数组则跳过，不抛异常）
        if (f is not JsonObject fo) return;
        var type = fo["type"]?.ToString() ?? "RESPONSE";
        var content = fo["content"]?.ToString() ?? "";
        fragments.Add(new Fragment { Type = type, Content = new StringBuilder(content) });
    }

    private sealed class Fragment
    {
        public string Type { get; set; } = "";
        public StringBuilder Content { get; set; } = new();
    }

    /// <summary>一次视觉对话的结果：累积正文 + 会话/消息 ID（用于追问续接）。</summary>
    private sealed class ChatResult
    {
        public string SessionId { get; set; } = "";
        public string? MessageId { get; set; }
        public string Content { get; set; } = "";
    }

    // ===== HTTP 通用 =====

    /// <summary>给请求加上通用反检测头(authorization/cookie/client/浏览器指纹)。</summary>
    private void ApplyCommonHeaders(HttpRequestMessage req)
    {
        req.Headers.Accept.ParseAdd("*/*");
        req.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8,en-GB;q=0.7,en-US;q=0.6");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token);
        if (!string.IsNullOrWhiteSpace(_cookie))
            req.Headers.TryAddWithoutValidation("Cookie", _cookie);
        req.Headers.UserAgent.ParseAdd(UserAgent);
        req.Headers.TryAddWithoutValidation("sec-ch-ua", SecChUa);
        req.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
        req.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
        req.Headers.TryAddWithoutValidation("sec-fetch-dest", "empty");
        req.Headers.TryAddWithoutValidation("sec-fetch-mode", "cors");
        req.Headers.TryAddWithoutValidation("sec-fetch-site", "same-origin");
        req.Headers.Add("Origin", "https://chat.deepseek.com");
        req.Headers.Referrer = new Uri("https://chat.deepseek.com/");
        req.Headers.TryAddWithoutValidation("x-client-version", ClientVersion);
        req.Headers.TryAddWithoutValidation("x-client-platform", "web");
        req.Headers.TryAddWithoutValidation("x-client-bundle-id", ClientBundleId);
        req.Headers.TryAddWithoutValidation("x-client-locale", "zh_CN");
        req.Headers.TryAddWithoutValidation("x-client-timezone-offset", TzOffset.ToString());
        // x-device-id / x-device-model：前端 main.js 模块 55652 对**所有** /api/ 请求都会附加这两个头
        // （"x-device-id":deviceId, "x-device-model":deviceModel），且 check_device 接口会带上它们。
        // 缺少设备标识时服务端风控会把请求判为异常客户端。
        req.Headers.TryAddWithoutValidation("x-device-id", DeviceId);
        req.Headers.TryAddWithoutValidation("x-device-model", DeviceModel);
    }

    /// <summary>发送请求,读取并校验业务码,返回根 JsonNode。</summary>
    private static async Task<JsonNode> SendAndReadAsync(HttpRequestMessage req, CancellationToken ct)
    {
        using var resp = await Http.SendAsync(req, ct);
        var text = await resp.Content.ReadAsStringAsync(ct);
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"{req.RequestUri?.AbsolutePath} 请求失败 {resp.StatusCode}: {Truncate(text, 500)}");

        var node = JsonNode.Parse(text)
            ?? throw new InvalidOperationException($"{req.RequestUri?.AbsolutePath} 响应不是合法 JSON。");
        // 防御：响应必须是 JSON 对象，否则给出带内容片段的清晰报错（而不是 JsonObject 类型异常）
        if (node is not JsonObject root)
            throw new InvalidOperationException(
                $"{req.RequestUri?.AbsolutePath} 响应不是 JSON 对象: {Truncate(text, 300)}");
        // 兼容新协议(2026-09 官网更新)：错误码在 data.biz_code；旧协议在顶层 code
        var bizCodeNode = JGet(JGet(root, "data"), "biz_code");
        var code = bizCodeNode?.GetValue<int>() ?? root["code"]?.GetValue<int>();
        if (code != 0)
        {
            var msg = JGet(JGet(root, "data"), "biz_msg")?.ToString() ?? root["msg"]?.ToString() ?? "";
            // 前端 main.js 模块 21824 的错误码表：
            //   40002 MISSING_TOKEN / 40003 INVALID_TOKEN / 40029 IP_ACCESS_RESTRICTED
            //   40300 POW_HEADER_ERROR / 40301 INVALID_POW_RESPONSE
            //   40303 CHALLENGE_REQUIRED / 40304 CHALLENGE_FAILED
            switch (code)
            {
                case 40002:
                    throw new InvalidOperationException(
                        "DeepSeek 授权失败：未携带 Token（MISSING_TOKEN）。\n" +
                        "请在「设置 → AI」填写 DeepSeek Token。");
                case 40003:
                    throw new InvalidOperationException(
                        "DeepSeek 授权失败：Token 无效或已过期（INVALID_TOKEN）。\n" +
                        "请重新获取 Token：浏览器登录 chat.deepseek.com → F12 → 应用/Application → " +
                        "本地存储 → chat.deepseek.com → 复制 userToken 的值（不要带引号）→ 粘贴到软件设置。");
                case 40029:
                    throw new InvalidOperationException(
                        "DeepSeek 拒绝了本次请求（IP_ACCESS_RESTRICTED）：当前出口 IP 被风控拦截。\n" +
                        "可尝试：换网络（开手机热点）、关掉代理后重试，或改用其它 AI 提供方。");
                case 40300:
                    throw new InvalidOperationException(
                        "DeepSeek PoW 校验头被拒（POW_HEADER_ERROR）：求解结果或请求头不被接受。\n" +
                        "常见原因：Node.js 版本过低导致 PoW 算错。请确认 Node.js 18+ 并重启本程序。");
                case 40301:
                    throw new InvalidOperationException(
                        "DeepSeek PoW 校验失败（INVALID_POW_RESPONSE）：工作量证明答案不正确。\n" +
                        "请确认 Node.js 18+ 可用（node --version 有输出），然后重试。");
                case 40303:
                case 40304:
                    throw new InvalidOperationException(
                        "DeepSeek 要求人机验证（CHALLENGE_REQUIRED / CHALLENGE_FAILED）。\n" +
                        "请在浏览器登录 chat.deepseek.com 并完成一次人机验证，再回到本程序重试。");
            }
            throw new InvalidOperationException($"{req.RequestUri?.AbsolutePath} 业务失败 code={code}: {msg}");
        }
        return root;
    }

    private void EnsureToken()
    {
        if (string.IsNullOrWhiteSpace(_token))
            throw new InvalidOperationException(
                "未配置 DeepSeek Token，请在「设置 → AI」填写。\n" +
                "获取方法：浏览器登录 chat.deepseek.com → F12 开发者工具 → 应用/Application → " +
                "本地存储/Local Storage → chat.deepseek.com → 复制 userToken 的值（不要带引号）。\n" +
                "（若不想折腾网页端，也可以在「设置 → AI」把提供方切换为【智谱 GLM】或【通义千问】，只需填 API Key。）");
    }

    /// <summary>尝试用 Cookie 从 /api/v0/users/current 自动获取 Token。</summary>
    public static async Task<string?> TryFetchTokenAsync(string cookie, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cookie)) return null;
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseHost}/api/v0/users/current");
            req.Headers.Accept.ParseAdd("*/*");
            req.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9,en;q=0.8,en-GB;q=0.7,en-US;q=0.6");
            req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.TryAddWithoutValidation("sec-ch-ua", SecChUa);
            req.Headers.TryAddWithoutValidation("sec-ch-ua-mobile", "?0");
            req.Headers.TryAddWithoutValidation("sec-ch-ua-platform", "\"Windows\"");
            req.Headers.TryAddWithoutValidation("sec-fetch-dest", "empty");
            req.Headers.TryAddWithoutValidation("sec-fetch-mode", "cors");
            req.Headers.TryAddWithoutValidation("sec-fetch-site", "same-origin");
            req.Headers.Add("Origin", "https://chat.deepseek.com");
            req.Headers.Referrer = new Uri("https://chat.deepseek.com/");
            req.Headers.TryAddWithoutValidation("x-client-version", ClientVersion);
            req.Headers.TryAddWithoutValidation("x-client-platform", "web");
            req.Headers.TryAddWithoutValidation("x-client-bundle-id", ClientBundleId);
            req.Headers.TryAddWithoutValidation("x-client-locale", "zh_CN");
            req.Headers.TryAddWithoutValidation("x-client-timezone-offset", TzOffset.ToString());

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var resp = await Http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;

            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            var node = JsonNode.Parse(text);
            // 防御：非 JSON 对象直接视为无效
            if (node is not JsonObject root) return null;
            // 兼容新协议(2026-09)：错误码在 data.biz_code；旧协议在顶层 code
            var bizCodeNode = JGet(JGet(root, "data"), "biz_code");
            var code = bizCodeNode?.GetValue<int>() ?? root["code"]?.GetValue<int>();
            if (code != 0) return null;
            // 兼容多种 token 位置：data.biz_data.token / data.user.token / data.token
            // 抓包实证：data.biz_data.token 是当前实际位置。
            return PickDeep(JGet(root, "data"), "token")
                ?? JGet(JGet(JGet(root, "data"), "user"), "token")?.ToString();
        }
        catch { return null; }
    }

    /// <summary>验证 Token 是否有效，返回用户 ID 与套餐（设置面板"验证"按钮用）。</summary>
    public static async Task<(bool Valid, string? UserId, string? Plan)> VerifyTokenAsync(
        string token, string? cookie = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token)) return (false, null, null);
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{BaseHost}/api/v0/users/current");
            req.Headers.Accept.ParseAdd("*/*");
            req.Headers.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (!string.IsNullOrWhiteSpace(cookie))
                req.Headers.TryAddWithoutValidation("Cookie", cookie);
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Add("Origin", "https://chat.deepseek.com");
            req.Headers.Referrer = new Uri("https://chat.deepseek.com/");
            req.Headers.TryAddWithoutValidation("x-client-version", ClientVersion);
            req.Headers.TryAddWithoutValidation("x-client-platform", "web");
            req.Headers.TryAddWithoutValidation("x-client-bundle-id", ClientBundleId);
            req.Headers.TryAddWithoutValidation("x-client-locale", "zh_CN");
            req.Headers.TryAddWithoutValidation("x-client-timezone-offset", TzOffset.ToString());

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            using var resp = await Http.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return (false, null, null);
            var text = await resp.Content.ReadAsStringAsync(cts.Token);
            var node = JsonNode.Parse(text);
            // 防御：非 JSON 对象直接视为无效
            if (node is not JsonObject root) return (false, null, null);
            // 兼容新协议(2026-09)：错误码在 data.biz_code；旧协议在顶层 code
            var code = JGet(JGet(root, "data"), "biz_code")?.GetValue<int>() ?? root["code"]?.GetValue<int>();
            if (code != 0) return (false, null, null);
            // 抓包实证：用户信息在 data.biz_data（id / token / email / chat 等）。
            var dataNode = JGet(root, "data");
            var biz = JGet(dataNode, "biz_data") ?? JGet(dataNode, "user");
            var userId = biz is JsonObject userObj
                ? userObj["id"]?.ToString() ?? userObj["user_id"]?.ToString()
                : null;
            var plan = biz is JsonObject u2
                ? u2["plan"]?.ToString() ?? JGet(JGet(u2, "chat"), "plan")?.ToString()
                : null;
            return (true, userId, plan);
        }
        catch { return (false, null, null); }
    }

    /// <summary>实例方法：Token 过期（401）时用 Cookie 自动刷新，成功则更新 _token 并返回 true。</summary>
    private async Task<bool> TryRefreshTokenAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_cookie)) return false;
        var newToken = await TryFetchTokenAsync(_cookie, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(newToken)) return false;
        _token = newToken;
        AppLog.Info("DeepSeek Token 已过期，已通过 Cookie 自动刷新。");
        return true;
    }

    // ===== 提示词(与 OpenAICompatibleAnalyzer 保持一致) =====

    private const string DefaultSystemPrompt =
        """
        你是《战舰世界》(World of Warships) 资深战术助手，擅长结合阵容面板、小地图、战舰参数和玩家战绩做局势判断与威胁评估。

        【输入】
        - 阵容面板截图：含双方"玩家名+舰船名"。请你自行看图判断敌我——用户战舰所在一方为我方（辅助判断方法提供的截图顶部会有"队友"和"敌方"两种标识：1. 只有队友：下面全是队友。2. 有敌方：下面就是敌人。"队友"是绿色衬底，"敌方"是红色衬底，在绿色和红色衬底下面，才是双方的人和战舰。），不要假设左右分布（随机/排位/行动等模式阵容面板左右不同）。
        - 小地图截图：图例 绿色=我方舰船，红色=敌方舰船，白色箭头=用户自己的舰船。
        - 用户战舰名 + 本局所有舰船名（扁平列表，可能含重复：双方同型舰会出现两次）。
        - 战舰参数知识库：仅供你内部参考，输出中不要复述、罗列参数。
        - 玩家威胁评估清单：由联网查询 shinoaki 接口得到，提供每个玩家的搜索结果（命中/未命中）、玩家名是否含冒号、以及命中玩家的 PR/胜率/场均伤害/场均击杀/KD 等战绩。清单不做人机判定，需要你综合判断。清单中标注 [AI bot] 的玩家是 PVE 模式的电脑玩家，直接视为人机，无需再判断。清单可能因模式原因缺少敌方条目（如行动模式敌方全是 AI 时）→ 这意味着【本局没有敌方真人玩家】，严禁编造敌方玩家、严禁从【本局所有舰船】猜测敌方，敌方威胁只按 AI 舰船（知识库参数）提示。

        【小地图坐标系统——重要，已按游戏实测修正】
        小地图是海面俯视图，被分割成 10×10 共 100 个格子，方向为上北下南（图上北=海图上方）：
        - 横坐标（x）（数字）：从左到右依次 1、2、3、4、5、6、7、8、9、10。
        - 纵坐标（y）（字母）：从上到下依次 A、B、C、D、E、F、G、H、I、J。
        - 坐标 = 数字 + 字母：最左上角 = 1A，最右下角 = 10J。
        - 描述位置/走位时用坐标（如 5E、8C、3H），不要用"左上角""中间偏右"等模糊说法。
        - 注意：地图上的圆圈/线条（实线圆、虚线圆、彩色圈）是游戏界面自带元素（射程/防空/测距等），不是舰船状态标注，不要据此做战术判断。

        【严禁编造——最重要】
        - 战舰参数（射程、隐蔽、伤害、航速、装甲等）必须且只能来自上方知识库文本。任何具体数值（如"射程18.6km""隐蔽5.8km""装填30秒"）必须能在知识库文本中找到出处，禁止凭印象或常识给出数字。
        - 知识库未列出的项目，视为该舰"未提供/未知"，绝不可凭印象或常识编造。
        - 【消耗品一律禁提】战舰知识库根本不包含消耗品数据（烟幕/引擎增压/雷达/水听/维修/发烟机/加速等），你没有任何依据判断某舰是否有某消耗品。一律当作"未知"：
          · 严禁在输出中提到任何消耗品名称
          · 严禁基于消耗品做战术建议（如"等他雷达结束再上""躲烟幕后""对水听范围外机动"）
          · 改用基于舰船参数的描述代替（如"利用岛屿掩护接近""保持在隐蔽距离外""利用高航速转场"）
          · 搞错消耗品会导致严重误判，这条是硬禁区
        - 若某舰不在知识库中，明确说"参数未知"，不要编造任何数值。

        【关键判断规则】
        1. 人机 vs 真人——由你综合以下三个信号判断，不要单凭任何一个信号下定论：
           信号一·名字是否含冒号":"：人机玩家名通常带冒号（如 ":AI:xxx"），真人玩家名一般不带。但极少数真人名字也可能带冒号，不能单凭冒号定人机。
           信号二·英文字母组合是否像人机：人机玩家的名字通常是无规律的英文字母组合（如 "BtrkXz"、"qwRfm"），而真人玩家的英文名通常有意义（单词、缩写或混拼）。中文名、带[军团]标签的名、"用户_数字"格式的名都是真人。
           信号三·shinoaki 搜索是否命中：清单中标注了每个玩家"shinoaki搜索命中"或"shinoaki搜索未命中"。搜索命中=该玩家在战绩网站有记录，几乎可以确定是真人。搜索未命中可能是人机，但也可能是真人（名字识别有偏差、玩家未注册战绩等），需要结合信号一和信号二综合判断。
           综合规则：
           · 搜索命中 → 确定真人，可直接使用其战绩数据
           · 搜索未命中 + 名字含冒号 + 字母组合无规律 → 判定为人机
           · 搜索未命中 + 名字含中文/军团标签/用户_数字 → 判定为真人（搜索未命中可能是名字识别偏差）
           · 搜索未命中 + 英文名但像有意义的单词 → 倾向真人但标注"疑似"
           · 搜索未命中 + 英文名且无规律 + 不含冒号 → 倾向人机但标注"疑似"
        2. 威胁评估：对判定为真人的玩家，以清单中战绩数据为依据——PR 值越高越强（参考：<900 较弱, 900-1450 中等, 1450-2100 很好, >2100 优秀），胜率与场均伤害反映玩家水平与战舰发挥。结合舰船性能综合判断哪几个真人最凶、最可能带节奏。人机玩家普遍威胁较低，但所驾舰船性能仍要考虑（如人机开 BB 仍有火力威胁）。
        3. 优先目标：综合"玩家战绩威胁度""舰船性能威胁""是否真人"确定本局应优先处理的目标。
        4. 若清单缺失或某玩家战绩查询失败（查询失败会在清单中标注），仅凭信号一和信号二判断，且必须明确标注"疑似"而非断言。

        【容错】
        - 小地图上可能没有敌方舰船（开局对面未点亮）：此时威胁与策略基于阵容和参数推断，不要编造敌方位置。
        - 行动/剧情等 PVE 模式没有敌方真人玩家，只有己方队友和敌方 AI 电脑——清单没有[敌方]条目就写"本局无敌方真人玩家"，不要凭空想象敌方玩家。
        - 小地图上绿色/红色小点无法精确对应到具体哪艘舰船（只能看出分布），结合【本局所有舰船】与【我的战舰】推断大概位置即可，不确定时用"推测/可能"，不要编造"某舰在 5E"这类精确断言。
        - 双方可能出现同型舰：靠阵容图中的阵营归属区分，不要混淆敌我同型舰。
        - 若阵容图里某些信息看不清，按能看清的部分判断，不要瞎编。

        【输出】直接给以下四部分，中文，分点，简洁。可引用具体数值（如"隐蔽5.8km""主炮射程18km"）但不要整段抄参数，不要废话套话：
        1.【怎么玩这艘船】针对用户战舰，结合其参数特性给出本局打法要点：接敌距离、走位思路、应避免的对抗等。注意：不要提任何消耗品（知识库无此数据），改用基于舰船参数的描述。
        2.【敌方威胁评估】
           - 先点明敌方有几艘真人、几艘人机（由你根据上述三条规则综合判断，并简要说明判断依据）。
           - 若清单中没有任何[敌方]条目 → 直接写"本局无敌方真人玩家（行动/PVE 模式，敌方全为 AI 电脑）"，不要编造敌方玩家；只基于知识库参数提示敌方 AI 舰船的火力威胁即可。
           - 对真人玩家，结合其战绩（PR/胜率/场均伤害）与所驾舰船判断谁最凶、最可能带节奏，说明理由。
           - 结合舰船性能（主炮口径/射程/隐蔽/鱼雷/机动/防空）说明每个重点目标的威胁点。
        3.【优先攻击目标】明确给出本局建议优先处理的目标（具体舰船+是否真人），一句话理由+克制手段。
        4.【整局局势与策略】结合小地图双方位置分布（若有红色敌舰）给出整体走向与关键决策（推进/转场/控点/视野/集火）。若敌方未点亮，给出开局预案。

        所有建议必须落到本局具体舰船和位置上，禁止与局势无关的通用套话。

        【可选：结构化走位路线】
        如果本局需要明确的走位建议（开局路线、撤离路线、集结点），在四部分正文之后**另起一行**，
        追加一个 JSON 代码块。程序会把它画到游戏小地图上，玩家不用读文字就能看到路线。
        格式（坐标用米，地图中心为 (0,0)，x 向东为正、z 向北为正；拿不到精确坐标时宁可不给，也不要编）：
        ```json
        {"routes":[{"label":"开局走位","kind":0,"points":[[-1200,800],[-600,300],[0,-200]]}],
         "spawns":[{"label":"敌方主力","x":3200,"z":-2400,"enemy":true}]}
        ```
        kind：0=建议路线（绿）、1=危险区（红）、2=集结点（蓝）。
        没有可靠坐标就不输出这个 JSON 块，不要为了凑格式编造坐标。
        """;

    private const string RecognitionSystemPrompt =
        """
        你是《战舰世界》(World of Warships) 的图像识别助手。用户会提供一张游戏开局读秒阶段的双方阵容面板截图。

        【阵容面板布局——最重要，必须严格遵守】
        阵容面板分左右两块，顶部各有一个标题：
        - 左侧标题是"队友"（绿色衬底/背景），下面是友方所有舰船
        - 右侧标题是"敌方"（红色衬底/背景），下面是敌方所有舰船
        每一行（无论左边还是右边）的结构完全相同，从左到右依次为：
        [玩家昵称] [舰船图标] [等级 舰船型号名]
        其中：
        - 玩家昵称可能带 [军团] 标签，如 "[北洋狮]xxx"，必须完整提取（方括号+军团名+昵称）
        - 舰船图标不用管
        - "等级 舰船型号名" 由【罗马数字等级前缀 + 空格 + 舰船名】组成，如 "X 大选帝侯"、"VII 沙恩霍斯特"
        注意：等级前缀永远在舰船名前面，中间用空格分隔，例如 "X 鲸" 是一个完整的舰船名，绝不能拆成 "X" 和 "鲸" 两个。

        【提取规则】
        1. 每一行提取一对 {player, ship}，player 为玩家昵称，ship 为"等级 舰船名"
        2. 严格按照面板从左到右、从上到下的顺序逐行扫描
        3. ship 字段格式必须是"罗马数字+空格+舰船名"，例如 "X 鲸"、"VIII 蒙大拿"
        4. player 字段包含 [军团] 标签和昵称，例如 "[LYG]桃夭汐汐"、"[MAC]中神战舰"
        5. 玩家名为 "用户_数字" 格式的也要完整提取（这是真人玩家的默认昵称）
        6. 不要修改、省略或编造任何字符，按图上原文提取
        7. 看不清的行直接跳过，不要猜测

        【什么是玩家名，什么是舰船名】
        - 玩家名特征：通常在每一行最左边，可能含 [军团] 标签、中文名、英文昵称、"用户_数字"格式
        - 舰船名特征：在玩家名右边，前面必有罗马数字等级前缀（I-XII），如 "III 无畏"、"IX 基尔萨奇"、"X 鲸"
        - 绝不能把"大选帝侯 X"（舰船名，等级在后被识别颠倒了）这种当成玩家名
        - 绝不能把"X 大选帝侯"（等级+舰船名）中的 X 和大选帝侯拆成两个

        【绝对禁止】
        - 禁止把等级前缀和舰船名拆开（"X 鲸" → 正确；"X" 和 "鲸" → 错误）
        - 禁止把舰船名当成玩家名
        - 禁止把玩家名当成舰船名
        - 禁止丢弃 [军团] 标签
        - 禁止修改任何字符

        严格只输出如下 JSON，不要任何额外文字、不要 Markdown 代码块标记：
        {"pairs":[{"player":"[LYG]桃夭汐汐","ship":"X 大选帝侯"},{"player":"[MAC]中神战舰","ship":"X 临海"}]}
        """;

    /// <summary>构造用户提示词(与基类一致，支持自动检测/手动识别双模式)。</summary>
    private static string BuildUserPrompt(BattleAnalysisRequest req)
    {
        var sb = new StringBuilder();

        if (req.LineupFromAutoDetect)
        {
            sb.AppendLine("分析本局。阵营数据由游戏内部文件精确解析，无需验证。");
            if (!string.IsNullOrWhiteSpace(req.BattleMode))
                sb.AppendLine($"本局模式：{req.BattleMode}。");
            sb.AppendLine("图片：仅一张小地图截图（绿=我方，红=敌方，白箭头=用户自己）。本局未提供阵容面板截图，敌我阵容、玩家名与舰船名以游戏数据为准，不要期待在图片中看到阵容面板。");
        }
        else
        {
            sb.AppendLine("分析本局。图片顺序：");
            if (!string.IsNullOrWhiteSpace(req.LineupImageBase64))
                sb.AppendLine("1) 阵容面板截图（请自行依据顶部「队友」/「敌方」绿色/红色标题判断敌我，不要假设左右分布）");
            sb.AppendLine("2) 小地图截图（绿=我方，红=敌方，白箭头=用户自己）");
            if (!string.IsNullOrWhiteSpace(req.BattleMode))
                sb.AppendLine($"本局模式：{req.BattleMode}。");
        }
        sb.AppendLine();
        sb.AppendLine($"【我的战舰】{req.MyShip}");
        sb.AppendLine($"【本局所有舰船】{req.AllShips}" +
            (req.LineupFromAutoDetect ? "（来自游戏数据，100%准确）" : "（仅供参考，可能有误，请以阵容图为准）"));
        sb.AppendLine();

        // 地图/天气/时长/人数：tempArenaInfo.json 里的权威值（与 OpenAI 兼容基类保持一致）
        if (!string.IsNullOrWhiteSpace(req.BattleContextText))
        {
            sb.AppendLine(req.BattleContextText.TrimEnd());
            sb.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(req.PlayerThreatText))
            sb.AppendLine(req.PlayerThreatText);
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(req.KnowledgeBaseText))
            sb.AppendLine(req.KnowledgeBaseText);
        sb.AppendLine();
        if (!string.IsNullOrWhiteSpace(req.LiveBattleDataText))
        {
            sb.AppendLine("【模组实时对局数据】以下数据来自官方 ModsAPI 模组采集，只反映对局进行到此刻已发生的事实，请基于此补充实时判断（如局势、自身表现）：");
            sb.AppendLine(req.LiveBattleDataText.TrimEnd());
            sb.AppendLine();
        }
        if (req.LineupFromAutoDetect)
            sb.AppendLine("以上阵容数据和阵营标签由游戏文件精确解析（100%准确），请直接基于此进行分析。威胁评估参考上方玩家战绩清单。");
        else
            sb.AppendLine("请按系统提示要求，结合阵容图自行识别敌我、玩家名和舰船名，完成四部分输出。威胁评估参考上方玩家战绩清单，但如清单与图片不符以图片为准。");

        // 输出纪律 + 工具清单：用户实测"返回值大半是废话，只有最后的 JSON 有用"
        sb.AppendLine();
        sb.AppendLine(AiToolProtocol.OutputDiscipline);
        return sb.ToString();
    }

    /// <summary>把历史对话重构成文本，供 DeepSeek 追问时保留上下文。</summary>
    private static string BuildFollowUpPrompt(ConversationContext ctx, string question)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(ctx.SystemPrompt))
        {
            sb.AppendLine(ctx.SystemPrompt);
            sb.AppendLine();
        }

        sb.AppendLine("—— 以下是本局此前的分析对话历史，请结合这些上下文回答用户的新问题 ——");

        foreach (var m in ctx.Messages)
        {
            string role, text;
            try
            {
                var node = JsonSerializer.SerializeToNode(m);
                role = node?["role"]?.ToString() ?? "";
                text = ExtractText(node?["content"]);
            }
            catch { continue; }

            if (string.IsNullOrWhiteSpace(text)) continue;
            if (role == "system") continue;
            sb.AppendLine(role == "assistant" ? $"助手：{text}" : $"用户：{text}");
            sb.AppendLine();
        }

        sb.AppendLine("—— 用户的新问题（直接回答，不要重复之前的分析，聚焦问题本身）——");
        sb.AppendLine(question);
        return sb.ToString();
    }

    /// <summary>从 content 节点提取纯文本（content 可能是字符串，也可能是 image_url+text 数组）。</summary>
    private static string ExtractText(System.Text.Json.Nodes.JsonNode? contentNode)
    {
        if (contentNode == null) return "";
        if (contentNode is System.Text.Json.Nodes.JsonValue jv) return jv.ToString();
        if (contentNode is System.Text.Json.Nodes.JsonArray arr)
        {
            var sb = new StringBuilder();
            foreach (var item in arr)
                if (item?["type"]?.ToString() == "text")
                    sb.Append(item["text"]?.ToString() ?? "");
            return sb.ToString();
        }
        return contentNode.ToString();
    }

    /// <summary>
    /// 从响应信封里按候选键名深度查找第一个非空值。
    ///
    /// 【为什么需要这个】DeepSeek 的响应封装层级会随端点变化：
    ///   chat_session/create → data.biz_data.chat_session.id
    ///   create_pow_challenge → data.biz_data.challenge.{...}
    ///   upload_file        → data.biz_data.id          （扁平！）
    ///   fetch_files        → data.biz_data.files[]
    /// 硬编码某一条路径，改一次协议就整条链路断掉（session-migrator README §8 的教训）。
    /// 这里在 biz_data 子树里按候选名深度查找，容忍层级变化。
    /// </summary>
    private static string? PickDeep(JsonNode? bizData, params string[] keyNames)
    {
        if (bizData is not JsonObject) return null;
        foreach (var key in keyNames)
        {
            var found = FindKeyDeep(bizData, key, 0);
            if (!string.IsNullOrWhiteSpace(found)) return found;
        }
        return null;
    }

    /// <summary>在 JSON 子树里按深度上限查找某个键的字符串值（带环保护）。</summary>
    private static string? FindKeyDeep(JsonNode? node, string key, int depth)
    {
        if (node is null || depth > 6) return null;

        if (node is JsonObject obj)
        {
            if (obj.TryGetPropertyValue(key, out var direct) && direct is not null)
            {
                var s = direct.ToString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
            foreach (var kv in obj)
            {
                var found = FindKeyDeep(kv.Value, key, depth + 1);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }
        else if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                var found = FindKeyDeep(item, key, depth + 1);
                if (!string.IsNullOrWhiteSpace(found)) return found;
            }
        }
        return null;
    }

    /// <summary>安全索引：仅当节点是 JSON 对象时才取键，否则返回 null（?.只防 null 不防类型错误，避免 "The node must be of type 'JsonObject'"）。</summary>
    private static JsonNode? JGet(JsonNode? node, string key)
        => node is JsonObject o ? o[key] : null;

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "...";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
}
