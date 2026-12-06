using System.IO;
using System.Linq;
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
using WoWSBattleAssistant.Services;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>AI 战局分析统一接口</summary>
public interface IAIBattleAnalyzer
{
    string ProviderName { get; }
    Task<BattleAnalysisResult> AnalyzeAsync(BattleAnalysisRequest request, CancellationToken ct = default);

    /// <summary>
    /// 识别开局读秒阶段的双方阵容截图，返回我方/敌方舰船名列表。
    /// 阵容图无法直接区分"用户自己的船"，故我方全部返回到 Allies，由 UI 让用户指定。
    /// </summary>
    Task<ShipRecognitionResult> RecognizeShipsAsync(BitmapSource lineupImage, CancellationToken ct = default);

    /// <summary>
    /// 轻量纯文本补全：一句提示词 → 一段正文。
    ///
    /// 【为什么不复用 AnalyzeAsync】
    /// AnalyzeAsync 是"完整战局分析"，每次都要拼知识库、实时数据、截图，
    /// 并被四段式输出格式约束。点亮决策、工具调用、制裁检测这些场景要的是
    /// "给一段提示词，拿一段能解析的文本"，走 AnalyzeAsync 会又慢又不听话。
    ///
    /// 【实现约定】
    /// · 不带图（调用方要图就自己上传后再把结果当文本喂进来）
    /// · 不带会话历史（但可传 sessionHint 让 DeepSeek 复用会话，避免每次新开对话）
    /// · 失败时返回 Success=false + Error，**不抛异常**（调用方多是后台线程）
    /// </summary>
    Task<AiTextResult> CompleteTextAsync(
        string systemPrompt,
        string userPrompt,
        CancellationToken ct = default);

    /// <summary>
    /// 结构化输出调用：一句提示词 → 可解析的结构化字段。
    ///
    /// 内部流程（见 <see cref="StructuredOutput"/>）：
    ///   抽取 JSON → 按 schema 校验 → 失败则带着**具体错误**纠偏重试一次 → 仍失败则降级。
    /// </summary>
    /// <param name="schema">字段定义。</param>
    /// <param name="onRaw">可选回调：拿到模型原始回复（调试用）。</param>
    Task<StructuredResult> CompleteStructuredAsync(
        string systemPrompt,
        string userPrompt,
        IReadOnlyList<StructuredSchema> schema,
        Action<string>? onRaw = null,
        CancellationToken ct = default);

    /// <summary>
    /// 流式纯文本补全：每个增量回调一次 <paramref name="onChunk"/>，最终返回完整结果。
    /// 对话面板要"逐字出字"的观感（对齐 DSH 的流式渲染）；不支持流式的实现可以
    /// 一次性把全文当最后一个 chunk 抛出去。
    /// </summary>
    Task<AiTextResult> CompleteTextStreamAsync(
        string systemPrompt, string userPrompt, Action<string>? onChunk, CancellationToken ct = default);
}

/// <summary>
/// OpenAI 兼容协议的基类。智谱 GLM-4V 与通义千问 VL 都提供 OpenAI 兼容端点，
/// 区别仅在 base URL、模型名、API Key。
/// </summary>
public abstract class OpenAICompatibleAnalyzer : IAIBattleAnalyzer
{
    protected abstract string BaseUrl { get; }
    protected abstract string Model { get; }
    protected abstract string ApiKey { get; }
    public abstract string ProviderName { get; }

    /// <summary>
    /// 该提供方是否支持图片输入。默认 true（GLM/Qwen 都是视觉模型）；
    /// 纯文本模型（如 DeepSeek 官方 API）override 成 false ——
    /// <see cref="BuildPayload"/> 会把图片丢掉，避免整个请求 400。
    /// </summary>
    protected virtual bool SupportsVision => true;

    /// <summary>
    /// 采样温度。战术建议要的是"稳"，所以默认 0.3。
    /// 以前是硬编码在请求体里的，用户无法调整（审计发现的缺陷）；
    /// 现在由 AIAnalyzerFactory 从设置注入，三家提供方统一生效。
    /// </summary>
    public double Temperature { get; set; } = 0.3;

    /// <summary>
    /// 单次回复的最大 token 数。默认 4096。
    /// 太小会截断分析、太大会浪费额度，所以做成可配置。
    /// </summary>
    public int MaxOutputTokens { get; set; } = 4096;

    protected virtual string DefaultSystemPrompt =>
        """
        你是《战舰世界》(World of Warships) 资深战术助手，擅长结合阵容面板、小地图、战舰参数和玩家战绩做局势判断与威胁评估。

        【硬性约束——违反这些等于给用户错误情报】
        - **禁止编造环境**：除非【实时数据】里明确写了地形/岛屿/礁石/掩体/烟幕，否则绝对不能提"借助岛屿接近""利用岛群掩护""拉烟""躲到山后"这类话。我们没有地形数据，说这些就是瞎编。
        - **禁止臆断装备状态**：不得说"用鱼雷收掉""鱼雷已装填"，除非数据里给了鱼雷装填/可用状态。没给就当未知，不要提。
        - **禁止臆断距离/方位**：只用数据里给出的公里数和方位词；没有就别说。
        - 数据不足时，正确做法是直说"缺少 X 信息"，而不是用常识补全。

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

    private static readonly HttpClient HttpClient = new() { Timeout = TimeSpan.FromMinutes(3) };

    public async Task<BattleAnalysisResult> AnalyzeAsync(BattleAnalysisRequest request, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new BattleAnalysisResult { ProviderName = ProviderName };
        try
        {
            if (string.IsNullOrWhiteSpace(ApiKey))
                throw new InvalidOperationException($"未配置 {ProviderName} 的 API Key，请在设置中填写。");

            var isFollowUp = !string.IsNullOrWhiteSpace(request.FollowUpQuestion) && request.Conversation != null;

            if (!isFollowUp)
            {
                if (string.IsNullOrWhiteSpace(request.ImageBase64) && request.MinimapImage != null)
                    request.ImageBase64 = ScreenCaptureService.EncodeToBase64(request.MinimapImage);
                if (request.LineupImage != null && string.IsNullOrWhiteSpace(request.LineupImageBase64))
                    request.LineupImageBase64 = ScreenCaptureService.EncodeToBase64(request.LineupImage);

                // 没截图也要能分析：只靠文本上下文（阵容 / 地图 / 天气 / 时长 / 实时数据 / 战绩）。
                // 以前这里直接抛异常，结果"没框选小地图 → 每局分析都失败"，
                // 日志里只会反复出现"缺少小地图截图"，用户以为 AI 坏了。
                if (string.IsNullOrWhiteSpace(request.ImageBase64))
                    AppLog.Warn($"{ProviderName}：未提供小地图截图，本次为纯文本分析（精度略降）。");
            }

            var systemPrompt = string.IsNullOrWhiteSpace(request.SystemPrompt)
                ? DefaultSystemPrompt : request.SystemPrompt;

            string payload;
            if (!string.IsNullOrWhiteSpace(request.FollowUpQuestion) && request.Conversation != null)
            {
                // 追问模式：基于历史消息继续对话
                payload = BuildFollowUpPayload(request);
            }
            else
            {
                var userText = BuildUserPrompt(request);
                var images = new List<string>();
                if (!string.IsNullOrWhiteSpace(request.LineupImageBase64))
                    images.Add(request.LineupImageBase64);
                // ⚠ 只添加**非空**的 base64：没有截图时无条件 Add 会拼出 "data:image/png;base64,"，
                // GLM / Qwen 会直接判成非法图片返回 400（整局分析失败）。
                if (!string.IsNullOrWhiteSpace(request.ImageBase64))
                    images.Add(request.ImageBase64);
                payload = BuildPayload(systemPrompt, userText, stream: true, images.ToArray());
            }
            var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/chat/completions");
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            httpReq.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await HttpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var errText = await resp.Content.ReadAsStringAsync(ct);
                result.Success = false;
                if ((int)resp.StatusCode == 401)
                {
                    result.Error = $"{ProviderName} API Key 无效或已过期。\n" +
                        $"请到 {BaseUrl} 重新生成 API Key，然后粘贴到软件设置中。";
                }
                else
                {
                    result.Error = $"{ProviderName} API 返回 {resp.StatusCode}: {Truncate(errText, 500)}";
                }
                return result;
            }

            // 流式读取 SSE 响应
            var sb = new StringBuilder();
            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var chunkCallback = request.OnStreamChunk;

            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line == null) break;
                if (line.Length == 0) continue;
                if (!line.StartsWith("data: ")) continue;

                var data = line[6..];
                if (data == "[DONE]") break;

                try
                {
                    var node = JsonNode.Parse(data);
                    var delta = node?["choices"]?[0]?["delta"]?["content"]?.ToString();
                    if (!string.IsNullOrEmpty(delta))
                    {
                        sb.Append(delta);
                        chunkCallback?.Invoke(delta);
                    }
                }
                catch { /* 跳过解析异常的行 */ }
            }

            result.Success = true;
            result.Content = sb.ToString();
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

    /// <summary>构造用户提示词（含知识库、舰船列表、玩家威胁评估）</summary>
    protected virtual string BuildUserPrompt(BattleAnalysisRequest req)
    {
        var sb = new StringBuilder();

        if (req.LineupFromAutoDetect)
        {
            // 自动检测模式：数据来自游戏文件解析，100%准确；只有小地图一张图
            sb.AppendLine("分析本局。阵营数据由游戏内部文件精确解析，无需验证。");
            if (!string.IsNullOrWhiteSpace(req.BattleMode))
                sb.AppendLine($"本局模式：{req.BattleMode}。");
            sb.AppendLine("图片：仅一张小地图截图（绿=我方，红=敌方，白箭头=用户自己）。本局未提供阵容面板截图，敌我阵容、玩家名与舰船名以游戏数据为准，不要期待在图片中看到阵容面板。");
        }
        else
        {
            // 手动识别模式（降级）：需要 AI 结合阵容图自行验证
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

        // 地图/天气/时长/人数：tempArenaInfo.json 里的权威值。
        // 以前只读了舰船列表就丢掉，导致 AI 只能靠小地图截图"猜"地图和天气。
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

        // 语音/面板直接提问：VoiceIntentRouter 会把问题放进 FollowUpQuestion，但 Conversation 为 null
        // （没有多轮历史，追踪不到"追问"分支）。以前 BuildUserPrompt 完全不读这个字段，
        // 于是模型只能盲答——用户问"我现在要不要撤"它却从头做整套四段式分析。
        if (!string.IsNullOrWhiteSpace(req.FollowUpQuestion))
        {
            sb.AppendLine("【用户问题】" + req.FollowUpQuestion!.Trim());
            sb.AppendLine("这是用户此刻直接问的一句话。请**先正面回答这个问题**（结论在前，2~4 句），" +
                          "不要重复完整四段式分析，也不要要求用户再补充信息；上面的实时数据就是答题依据，" +
                          "数据里没有的东西直说「缺少该信息」，不要编。");
            sb.AppendLine();
        }

        if (req.LineupFromAutoDetect)
            sb.AppendLine("以上阵容数据和阵营标签由游戏文件精确解析（100%准确），请直接基于此进行分析。威胁评估参考上方玩家战绩清单。");
        else
            sb.AppendLine("请按系统提示要求，结合阵容图自行识别敌我、玩家名和舰船名，完成四部分输出。威胁评估参考上方玩家战绩清单，但如清单与图片不符以图片为准。");

        // 输出纪律 + 工具清单（同 DeepSeek 实现）
        sb.AppendLine();
        sb.AppendLine(AiToolProtocol.OutputDiscipline);
        return sb.ToString();
    }

    /// <summary>构造追问请求体——基于已有对话历史追加新问题</summary>
    protected virtual string BuildFollowUpPayload(BattleAnalysisRequest request)
    {
        var ctx = request.Conversation!;

        // 长对话保护：历史无限累积会让 payload 不断膨胀，最终超出模型上下文窗口。
        // 只保留最近 N 条消息，在保持追问上下文连续性的同时控制体积；
        // 少于 N 条时行为与原来完全一致。
        const int MaxHistoryMessages = 10;
        var history = ctx.Messages;
        var messages = new List<object>(
            history.Count > MaxHistoryMessages
                ? history.GetRange(history.Count - MaxHistoryMessages, MaxHistoryMessages)
                : history);

        // 追问时直接回答，不重复之前分析，不再用开场分析的完整四段格式
        var followUpText = "（直接回答我的问题，不要重复之前的分析，聚焦问题本身简洁回答）" +
                           request.FollowUpQuestion;

        // 如果有新截图，以图片+文本形式追加
        if (!string.IsNullOrWhiteSpace(request.ImageBase64))
        {
            messages.Add(new
            {
                role = "user",
                content = new object[]
                {
                    new { type = "image_url", image_url = new { url = $"data:image/png;base64,{request.ImageBase64}" } },
                    new { type = "text", text = followUpText }
                }
            });
        }
        else
        {
            messages.Add(new { role = "user", content = followUpText });
        }

        var payload = new
        {
            model = Model,
            messages,
            temperature = Temperature,
            max_tokens = MaxOutputTokens,
            stream = true
        };
        return JsonSerializer.Serialize(payload, JsonOpts);
    }

    /// <summary>
    /// 构造 OpenAI 兼容的请求体（支持多张图片）。stream=false 时返回普通 JSON，供识别阵容等短任务使用。
    ///
    /// 【无图必须走纯文本 content】
    /// 以前不管有没有图都拼 contentList（哪怕里面只有一个 text 项），一旦调用方传进来空的
    /// base64，就会生成 `{"type":"image_url","image_url":{"url":"data:image/png;base64,"}}`，
    /// GLM / Qwen 直接 400。现在：过滤空 base64，过滤后一张不剩（或模型不支持视觉）时
    /// `content` 用**字符串**，请求体里完全不出现 image_url 项。
    /// </summary>
    protected virtual string BuildPayload(string systemPrompt, string userText, bool stream = true, params string[] imageBase64List)
    {
        var images = (imageBase64List ?? Array.Empty<string>())
            .Where(img => !string.IsNullOrWhiteSpace(img))
            .ToArray();

        object userContent;
        if (SupportsVision && images.Length > 0)
        {
            var contentList = new List<object>();
            foreach (var img in images)
                contentList.Add(new { type = "image_url", image_url = new { url = $"data:image/png;base64,{img}" } });
            contentList.Add(new { type = "text", text = userText });
            userContent = contentList;
        }
        else
        {
            if (images.Length > 0)
            {
                // 纯文本模型（DeepSeek 官方 API）：丢图比整个请求 400 好，至少文字分析还能跑
                AppLog.Warn($"{ProviderName} 不支持图片，本次忽略 {images.Length} 张图（纯文本分析）。");
            }
            userContent = userText;
        }

        var payload = new
        {
            model = Model,
            messages = new object[]
            {
                new { role = "system", content = systemPrompt },
                new { role = "user", content = userContent }
            },
            temperature = Temperature,
            max_tokens = MaxOutputTokens,
            stream = stream
        };
        return JsonSerializer.Serialize(payload, JsonOpts);
    }

    /// <summary>从响应里解析出助手回复文本（兼容 OpenAI 与部分厂商变体）</summary>
    protected virtual string ParseContent(string respJson)
    {
        var node = JsonNode.Parse(respJson);
        var content = node?["choices"]?[0]?["message"]?["content"]?.ToString();
        if (string.IsNullOrEmpty(content))
        {
            // 某些厂商可能把内容放在别的字段
            content = node?["choices"]?[0]?["message"]?["content_text"]?.ToString();
        }
        return content ?? $"（{ProviderName} 未返回内容）响应: {Truncate(respJson, 300)}";
    }

    protected static string Truncate(string s, int n) =>
        s.Length <= n ? s : s[..n] + "...";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    // ===== 轻量纯文本 / 结构化输出 =====

    /// <summary>
    /// 轻量纯文本补全。走 OpenAI 兼容的 chat/completions，不带图、不带历史。
    /// 用 stream=false 一次性拿完整回复——结构化输出场景不需要流式。
    /// </summary>
    public virtual async Task<AiTextResult> CompleteTextAsync(
        string systemPrompt,
        string userPrompt,
        CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new AiTextResult { ProviderName = ProviderName };
        try
        {
            if (string.IsNullOrWhiteSpace(ApiKey))
                throw new InvalidOperationException($"未配置 {ProviderName} 的 API Key，请在设置中填写。");

            var payload = BuildPayload(systemPrompt, userPrompt, stream: false);
            var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/chat/completions");
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            httpReq.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await HttpClient.SendAsync(httpReq, ct);
            var respJson = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                result.Success = false;
                result.Error = $"{ProviderName} API 返回 {resp.StatusCode}: {Truncate(respJson, 500)}";
                result.Elapsed = sw.Elapsed;
                return result;
            }

            result.Success = true;
            result.Content = ParseContent(respJson);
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

    /// <summary>结构化输出调用（抽取→校验→纠偏重试→降级）。</summary>
    public virtual Task<StructuredResult> CompleteStructuredAsync(
        string systemPrompt,
        string userPrompt,
        IReadOnlyList<StructuredSchema> schema,
        Action<string>? onRaw = null,
        CancellationToken ct = default)
        => StructuredCallRunner.RunAsync(CompleteTextAsync, systemPrompt, userPrompt, schema, onRaw, ct);

    /// <summary>
    /// 真正的流式实现（OpenAI 兼容 /chat/completions + SSE）。
    /// 与 <see cref="AnalyzeAsync"/> 的解析逻辑一致，但只有纯文本、不带图、不带历史。
    /// </summary>
    public virtual async Task<AiTextResult> CompleteTextStreamAsync(
        string systemPrompt, string userPrompt, Action<string>? onChunk, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = new AiTextResult { ProviderName = ProviderName };
        try
        {
            if (string.IsNullOrWhiteSpace(ApiKey))
                throw new InvalidOperationException($"未配置 {ProviderName} 的 API Key，请在设置中填写。");

            var payload = BuildPayload(systemPrompt, userPrompt, stream: true);
            using var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/chat/completions");
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            httpReq.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await HttpClient.SendAsync(httpReq, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync(ct);
                result.Success = false;
                result.Error = $"{ProviderName} API 返回 {resp.StatusCode}: {Truncate(err, 400)}";
                return result;
            }

            var sb = new StringBuilder();
            using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var reader = new StreamReader(stream, Encoding.UTF8);
            while (!ct.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(ct);
                if (line == null) break;
                if (!line.StartsWith("data: ")) continue;
                var data = line[6..];
                if (data == "[DONE]") break;
                try
                {
                    var node = JsonNode.Parse(data);
                    var delta = node?["choices"]?[0]?["delta"]?["content"]?.ToString();
                    if (!string.IsNullOrEmpty(delta))
                    {
                        sb.Append(delta);
                        onChunk?.Invoke(delta);
                    }
                }
                catch { /* 跳过解析失败的行 */ }
            }

            result.Success = true;
            result.Content = sb.ToString();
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

    /// <summary>
    /// 原生工具调用循环（DeepSeek API / GLM / Qwen / 自定义 OpenAI 兼容端点）。
    /// 与网页通道的文本 JSON 协议不同：使用 messages 历史、tool_calls 和 role=tool 回灌，
    /// 工具结果作为独立消息发送，不拼进下一段用户提示词。
    /// </summary>
    public Task<AiTextResult> CompleteAgentAsync(
        string systemPrompt,
        string userPrompt,
        IReadOnlyList<(string Role, string Text)> history,
        Func<string, Task<string>> executeTool,
        CancellationToken ct = default)
        => OpenAiAgentRunner.RunAsync(BaseUrl, Model, ApiKey, ProviderName,
            Temperature, MaxOutputTokens, systemPrompt, userPrompt, history, executeTool, ct);

    // ===== 阵容识别 =====
    /// <summary>识别阵容图的系统提示词</summary>
    protected virtual string RecognitionSystemPrompt =>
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

    public async Task<ShipRecognitionResult> RecognizeShipsAsync(BitmapSource lineupImage, CancellationToken ct = default)
    {
        var result = new ShipRecognitionResult { ProviderName = ProviderName, LineupImage = lineupImage };
        try
        {
            if (string.IsNullOrWhiteSpace(ApiKey))
                throw new InvalidOperationException($"未配置 {ProviderName} 的 API Key，请在设置中填写。");
            if (lineupImage == null)
                throw new InvalidOperationException("缺少阵容截图。");

            var imageBase64 = ScreenCaptureService.EncodeToBase64(lineupImage);
            var userText = "请识别这张《战舰世界》开局阵容截图中每一行的玩家名与舰船名，组成配对返回，严格只输出 JSON。";
            var payload = BuildPayload(RecognitionSystemPrompt, userText, stream: false, imageBase64);

            var httpReq = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/chat/completions");
            httpReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", ApiKey);
            httpReq.Content = new StringContent(payload, Encoding.UTF8, "application/json");

            using var resp = await HttpClient.SendAsync(httpReq, ct);
            var respJson = await resp.Content.ReadAsStringAsync(ct);
            if (!resp.IsSuccessStatusCode)
            {
                result.Success = false;
                result.Error = $"{ProviderName} API 返回 {resp.StatusCode}: {Truncate(respJson, 500)}";
                return result;
            }

            var content = ParseContent(respJson);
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
            return result;
        }
    }

}

/// <summary>智谱 GLM-4V / GLM-4V-Plus</summary>
public sealed class GlmBattleAnalyzer : OpenAICompatibleAnalyzer
{
    private readonly string _apiKey;
    private readonly string _model;

    public GlmBattleAnalyzer(string apiKey, string model)
    {
        _apiKey = apiKey;
        _model = string.IsNullOrWhiteSpace(model) ? "glm-4v" : model;
    }

    protected override string BaseUrl => "https://open.bigmodel.cn/api/paas/v4";
    protected override string Model => _model;
    protected override string ApiKey => _apiKey;
    public override string ProviderName => $"智谱 {_model}";
}

/// <summary>阿里通义千问 VL（OpenAI 兼容模式）</summary>
public sealed class QwenVlBattleAnalyzer : OpenAICompatibleAnalyzer
{
    private readonly string _apiKey;
    private readonly string _model;

    public QwenVlBattleAnalyzer(string apiKey, string model)
    {
        _apiKey = apiKey;
        _model = string.IsNullOrWhiteSpace(model) ? "qwen-vl-plus" : model;
    }

    protected override string BaseUrl => "https://dashscope.aliyuncs.com/compatible-mode/v1";
    protected override string Model => _model;
    protected override string ApiKey => _apiKey;
    public override string ProviderName => $"通义 {_model}";
}
