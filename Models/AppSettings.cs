using System.Windows;
using WoWSBattleAssistant.Services;
using WoWSBattleAssistant.Services.Speech;

namespace WoWSBattleAssistant.Models;

/// <summary>
/// 应用配置。持久化到 %AppData%\WoWSBattleAssistant\settings.json
/// </summary>
public sealed class AppSettings
{
    /// <summary>当前选用的 AI 提供方</summary>
    public AiProvider AiProvider { get; set; } = AiProvider.Glm;

    // ===== 智谱 GLM =====
    public string GlmApiKey { get; set; } = string.Empty;
    public string GlmModel { get; set; } = "glm-4v"; // glm-4v / glm-4v-plus

    // ===== 通义千问 VL =====
    public string QwenApiKey { get; set; } = string.Empty;
    public string QwenModel { get; set; } = "qwen-vl-plus"; // qwen-vl-plus / qwen-vl-max

    // ===== DeepSeek 视觉(网页版逆向,需登录态) =====
    /// <summary>authorization Bearer Token,从浏览器 F12 → Network → 任意 api 请求的 authorization 头复制(去掉 "Bearer " 前缀)</summary>
    public string DeepSeekToken { get; set; } = string.Empty;

    /// <summary>
    /// DeepSeek 官方 API Key（platform.deepseek.com 申请，sk- 开头）。
    ///
    /// 与 <see cref="DeepSeekToken"/> 完全是两条路：
    ///   · 网页版逆向（Token+Cookie）：免费，但受网页端限流/风控，且每次新会话都算一次；
    ///   · 官方 API（本字段）：走 https://api.deepseek.com，无网页限流，按 token 计费。
    /// 选 <see cref="AiProvider.DeepSeekApi"/> 时用这条，不需要 Cookie。
    /// </summary>
    public string DeepSeekApiKey { get; set; } = string.Empty;

    /// <summary>
    /// 官方 API 的模型名。合法值以服务端返回为准（2026-10-31 实测：deepseek-flash、deepseek-v4-pro）。
    /// 填错服务端会返回 invalid_request_error 并列出全部合法名——那个报错本身就是文档。
    /// </summary>
    public string DeepSeekApiModel { get; set; } = "deepseek-flash";

    /// <summary>自定义 OpenAI 兼容端点：BaseUrl（如 https://api.moonshot.cn/v1）。</summary>
    public string CustomBaseUrl { get; set; } = "";

    /// <summary>自定义端点的 API Key。</summary>
    public string CustomApiKey { get; set; } = "";

    /// <summary>自定义端点的模型名（如 kimi-k3、minimax-m3.1-flash、glm-5.3-flash）。</summary>
    public string CustomModel { get; set; } = "";

    /// <summary>自定义模型是否支持图片输入（支持就勾上，能带阵容/小地图截图分析）。</summary>
    public bool CustomVision { get; set; } = true;
    /// <summary>Cookie 整行(含 ds_session_id 等),从 F12 → Network → 请求头 cookie 复制。用于通过 WAF。</summary>
    public string DeepSeekCookie { get; set; } = string.Empty;

    /// <summary>
    /// DeepSeek 设备标识（UUID v4）。网页端对每个 /api/ 请求都带 x-device-id / x-device-model，
    /// 服务端风控会校验；留空则首次使用时自动生成并回写本文件（同一台机器固定复用同一个 id）。
    /// </summary>
    public string DeepSeekDeviceId { get; set; } = string.Empty;

    /// <summary>DeepSeek 思考模式（开启=显示思考链但更慢，关闭=仅回复文本更快）</summary>
    public bool EnableDeepSeekThinking { get; set; } = true;

    /// <summary>
    /// DeepSeek 网页版模型类型（2026-09 合并升级后默认 "default"；"vision" 为旧识图模式，仅兼容回退用）。
    /// 取值：default / vision
    /// </summary>
    public string DeepSeekModelType { get; set; } = "default";

    /// <summary>启用语音指令控制</summary>
    public bool EnableVoiceControl { get; set; } = false;

    /// <summary>启用双方战力对比悬浮窗（开局自动显示双方战力总和，单击展开明细）</summary>
    public bool EnablePowerOverlay { get; set; } = false;

    /// <summary>战力悬浮窗位置（逻辑像素）</summary>
    public double OverlayLeft { get; set; } = 200;
    public double OverlayTop { get; set; } = 200;

    /// <summary>
    /// 语音识别"严格度"阈值（0.0-1.0，越高越严格）。
    ///
    /// 【语义变化】SAPI 时代这是识别器给的置信度；sherpa 不提供置信度，
    /// 现在它是**识别文本与命令模板的最小相似度（1 - CER）**：0.55 表示允许约 45% 的字错。
    /// 默认 0.55 是按 small-ctc 模型 CER 1.3% 的实测结果留出的余量。
    /// </summary>
    public double VoiceConfidenceThreshold { get; set; } = 0.55;

    /// <summary>战舰数据 JSON 文件路径（945 艘船知识库）。安装器自动写入，也可手动修改。</summary>
    public string ShipDataPath { get; set; } = string.Empty;

    /// <summary>游戏服务器（用于 shinoaki 玩家战绩查询）。cn=国服, asia=亚服, eu=欧服, na=美服, ru=俄服</summary>
    public string Server { get; set; } = "cn";

    /// <summary>游戏安装目录（用于自动读取 tempArenaInfo.json）。留空则自动从注册表检测。</summary>
    public string GamePath { get; set; } = string.Empty;

    /// <summary>
    /// Python 3 解释器路径（用于回放扫描 / 出生点知识库自动更新）。
    /// 留空则自动探测 PATH 上的 python、py、常见安装目录。
    /// 扫描脚本是纯标准库实现，任何 Python 3.7+ 都能跑，不需要装第三方包。
    /// </summary>
    public string PythonPath { get; set; } = string.Empty;

    /// <summary>是否启用阵容自动检测（读取 tempArenaInfo.json，跳过截图+AI识别步骤）</summary>
    public bool AutoDetectLineup { get; set; } = true;

    /// <summary>
    /// 启用官方 ModsAPI 模组（WowsBAMod）：在设置好游戏目录后自动安装到
    /// res_mods\&lt;版本&gt;\PnFMods\，采集对局实时数据（血量/缎带/统计）供 AI 分析。
    /// 模组对游戏完全只读、不提供游戏内优势。
    /// </summary>
    public bool EnableWowsMod { get; set; } = true;

    /// <summary>启用「实时战况」悬浮窗（显示模组连接状态 + 血量/伤害/击杀/事件，证明模组工作）</summary>
    public bool EnableLiveOverlay { get; set; } = true;

    /// <summary>实时战况悬浮窗位置（逻辑像素）</summary>
    public double LiveOverlayLeft { get; set; } = 1080;
    public double LiveOverlayTop { get; set; } = 400;

    /// <summary>战绩查询 API 后端选择</summary>
    public ApiBackend ApiBackend { get; set; } = ApiBackend.Shinoaki;

    /// <summary>WG Public API 的 application_id（公开 ID，用于战绩查询）</summary>
    public string WgApplicationId { get; set; } = "447ec579e994976e39dec0e7d0bac644";

    /// <summary>小地图在屏幕上的区域（设备像素坐标）</summary>
    public Rect MinimapRegion { get; set; } = Rect.Empty;

    /// <summary>
    /// 框选小地图区域时游戏窗口的屏幕矩形（锚点）。有了它，游戏窗口移动/改变大小后
    /// 截图区域会自动跟着换算，不会截偏。为空则用绝对坐标（旧行为）。
    /// </summary>
    public Rect MinimapAnchorWindow { get; set; } = Rect.Empty;

    /// <summary>截取小地图时按住 Alt（游戏内 Alt = 小地图叠加舰名/血量/航向，AI 更好读）。</summary>
    public bool MinimapHoldAlt { get; set; } = true;

    /// <summary>先把小地图放大到最大再截（截完自动缩回）。关闭=直接截渲染结果（更稳、不会截偏）。</summary>
    public bool MinimapZoomToMax { get; set; } = true;   // 放大后再截（名条/血量更清晰）

    /// <summary>
    /// 抓图前按「+」放大到最大所需的按键次数。
    /// 8 次足够到顶；太多浪费时间，太少可能没放大到最大。
    /// </summary>
    public int MinimapZoomPresses { get; set; } = 8;

    /// <summary>按住 Alt 后等游戏渲染出舰名/血量的毫秒数（太小会截到没叠加信息的帧）。</summary>
    public int MinimapAltSettleMs { get; set; } = 260;

    /// <summary>
    /// 自动航行：把建议航线通过"点小地图"交给游戏自带的自动航行系统。
    ///
    /// 默认开启。这不是注入 W/A/S/D —— 只是在小地图上点一个航点，
    /// 之后由游戏自己开船，玩家仍掌握启停与转向的最终控制。
    /// </summary>
    public bool EnableAutoPilot { get; set; } = true;

    /// <summary>
    /// WASD 自动航行（程序持续替你转向 + 控油门）。
    ///
    /// ⚠ 默认 **关闭**：这属于自动化代打，Wargaming 对自动化游戏行为是封号处理。
    /// 必须在设置里主动勾选，再用 <see cref="AutoPilotHotkey"/>（默认 Ctrl+Alt+F9，或语音/托盘）
    /// 显式接管才会动作；
    /// 按任意 WASD/ESC 立刻退回手动。
    /// </summary>
    public bool EnableAutoPilotWasd { get; set; } = false;

    /// <summary>
    /// AI 智驾（让 AI 会话替你打舵/切油门）的**独立总开关**。
    ///
    /// P0-3: 见 docs\AI核心审查_20261114.md —— 以前智驾闸门误读了 <see cref="EnableAutoPilotWasd"/>：
    /// 既让"用户根本没同意"的智驾写操作放行，又会在写操作时把玩家自己的 WASD 自动驾驶踢掉。
    /// 现在两个开关彻底分开，且默认 **false**：必须用户显式打开，AI 才能动键鼠。
    /// 与 <c>AiToolRegistry.AllowWeapons</c> 也是两个独立开关（那个只管开火/鱼雷/锁定）。
    /// </summary>
    public bool EnableAiPilot { get; set; } = false;

    /// <summary>自动驾驶热键预设 id（见 HotkeyManager.Presets）</summary>
    public string AutoPilotHotkey { get; set; } = "ctrl+alt+f9";

    /// <summary>是否启用热键（用户可能想完全禁用）</summary>
    public bool EnableHotkeys { get; set; } = true;

    /// <summary>
    /// 这个热键是不是玩家自己「按一下录制」录出来的（而不是从 5 个预设里选的）。
    ///
    /// 为什么需要单独记一个标记：设置页的下拉框只能显示 <see cref="HotkeyManager.Presets"/> 里的 5 个预设，
    /// 录制的组合不在其中就会显示为空。以前 <c>ApplyTo</c> 在"下拉框没选中"时会回退成默认的
    /// ctrl+alt+f9 —— 等于把玩家刚录好的组合悄悄改回默认值，保存后热键"看起来又不对了"。
    /// 有这个标记，保存时就能判断"下拉框空着是因为玩家选了录制"，从而**保留录制值**。
    /// </summary>
    public bool AutoPilotHotkeyIsCustom { get; set; } = false;

    /// <summary>悬浮窗位置 X（逻辑像素）</summary>
    public double WindowLeft { get; set; } = 100;
    public double WindowTop { get; set; } = 100;
    public double WindowWidth { get; set; } = 420;
    public double WindowHeight { get; set; } = 620;

    /// <summary>分析时是否附加完整战舰知识库文本（默认仅附加命中的舰船）</summary>
    public bool AttachKnowledgeBase { get; set; } = true;

    /// <summary>自定义系统提示词（可空，空则用内置默认）</summary>
    public string SystemPrompt { get; set; } = string.Empty;

    /// <summary>
    /// 采样温度（0~1.5）。战术建议要"稳"，默认 0.3；
    /// 想让它更发散可以调高，但会牺牲一致性。
    /// 以前硬编码在请求体里，用户无法调整。
    /// </summary>
    public double AiTemperature { get; set; } = 0.3;

    /// <summary>
    /// 单次回复最大 token 数（256~32768）。默认 4096。
    /// 太小会截断分析，太大浪费额度。
    /// </summary>
    public int AiMaxOutputTokens { get; set; } = 4096;

    // ===================== 自适应迭代（个人画像） =====================

    /// <summary>学习时要求的最少样本局数；低于此数脚本只提示不下结论。</summary>
    public int LearnMinBattles { get; set; } = 3;

    /// <summary>学习完成后是否把结果写入 stats\profile.json（供下次分析复用）。</summary>
    public bool LearnApplyProfile { get; set; } = true;

    /// <summary>分析时是否把个人画像注入 AI 上下文（让建议贴合自己的习惯）。</summary>
    public bool LearnInjectProfile { get; set; } = true;

    // ===================== 实时分析气泡 =====================

    /// <summary>启用实时分析气泡（AI 主动提出内容的展示载体）。</summary>
    public bool EnableLiveBubble { get; set; } = true;

    /// <summary>
    /// 是否允许「AI 自动分析」（开局/对局变化时自动调用 AI）。
    /// 关掉后只有手动点「立即分析」才会调 AI —— 省额度、省弹窗。
    /// </summary>
    public bool EnableAutoAnalysis { get; set; } = true;

    /// <summary>
    /// 气泡位置（逻辑像素）。负数表示用默认位置（屏幕右侧中部）。
    /// 用户拖动气泡后自动记住，下次开局回到同一处。
    /// </summary>
    public double BubbleLeft { get; set; } = -1;
    public double BubbleTop { get; set; } = -1;

    /// <summary>气泡字号缩放（高分屏/4K 下 1.2 更易读）。</summary>
    public double BubbleFontScale { get; set; } = 1.0;

    // ===================== 战斗事件 / AI 主动播报 =====================

    /// <summary>启用战斗事件智能提示（被集火/队友阵亡/部件被毁等本地判定 + AI 补建议）。</summary>
    public bool EnableBattleEvents { get; set; } = true;

    /// <summary>两次 AI 战术请求的最小间隔（秒）。防止交火密集时刷爆 API 额度。</summary>
    public int TacticalAskMinGapSeconds { get; set; } = 20;

    // ===================== 点亮提示（AI 决策） =====================
    //
    // 需求 1：点亮提示不再由本地规则直弹，而是先问 AI「要不要弹、弹什么」。
    // 下面几项控制这个链路的频率与去重策略 ——
    // 用户反馈过「灭点之后重新点亮，结果又分析占用大量资源」，
    // 所以闸门参数要能调，让用户按自己的对局节奏收紧或放宽。

    /// <summary>
    /// 启用「AI 决策点亮提示」。
    /// 关闭后回退到旧行为：本地规则判定直接弹气泡（不消耗 AI）。
    /// </summary>
    public bool EnableSpotAiDecision { get; set; } = true;

    /// <summary>
    /// 敌舰灭点后，多久之后重新点亮才算「新交战」、值得再次问 AI（秒）。
    /// 低于这个时长的重新点亮视为视野抖动（分线/遮挡/渲染延迟），直接跳过。
    /// </summary>
    public int SpotReSpotSilenceSeconds { get; set; } = 45;

    /// <summary>
    /// 两次点亮决策之间的全局最小间隔（秒）。防止一波交火连打十几次 AI。
    /// </summary>
    public int SpotDecisionMinGapSeconds { get; set; } = 8;

    /// <summary>
    /// 单局最多问 AI 多少次点亮决策。超过就不再问 —— 宁可少说也不错说。
    /// </summary>
    public int SpotDecisionMaxPerBattle { get; set; } = 12;

    /// <summary>
    /// AI 不可用时的降级策略：是否仍然按本地射程规则弹一条朴素提示。
    /// 开启 = 战术信息不丢；关闭 = 严格遵循「AI 说才弹」。
    /// </summary>
    public bool SpotDecisionFallbackBubble { get; set; } = true;

    // ===================== 内存差分实验（研究用） =====================

    /// <summary>
    /// 自动内存差分：每 3 秒给游戏进程拍一次只读页哈希快照，探针落盘新事件时
    /// 自动把"事件前/后"的差异写进 `%APPDATA%\WoWSBattleAssistant\memdiff\`。
    ///
    /// 用途：自动找出"起火/进水/伤害/结算"对应的内存地址，不用人工标注。
    /// 默认关闭——它每 3 秒要遍历几百 MB 的可读页，开着会有一点 IO 开销。
    /// **只读**：绝不写内存、不注入线程、不 hook。
    /// </summary>
    public bool EnableMemoryLab { get; set; } = true;

    // ===================== 收益浮窗（需求 14） =====================

    /// <summary>
    /// 游戏内实时收益浮窗：显示本局累计估算银币/经验、刚才那一炮值多少。
    /// 系数目前是社区经验值（客户端收益公式是加密 pyc，读不出），等真实结算样本够了再拟合。
    /// </summary>
    public bool EnableEconomyOverlay { get; set; } = true;

    /// <summary>每点伤害的银币系数（可在设置里调；拟合入口）。</summary>
    public double EconomyCreditsPerDamage { get; set; } = 2.0;

    /// <summary>每点伤害的经验系数。</summary>
    public double EconomyExpPerDamage { get; set; } = 0.33;

    // ===================== 跨山射击（需求 2） =====================

    /// <summary>
    /// 启用「跨山射击参考」：对最近的可见敌舰自动做一次弹道 + 遮挡判定，
    /// 结论写进运行日志与 AI 的实时数据（不额外弹窗，避免刷屏）。
    /// </summary>
    public bool EnableCrossMountainAdvice { get; set; } = true;

    /// <summary>
    /// 岛高阈值（米）：弹道顶点高于它才判"可能可越顶"。
    /// 我们没有逐岛真高，这是唯一的可调假设；WoWS 岛屿多为 40~150m。
    /// </summary>
    public double IslandHeightMeters { get; set; } = 80;

    // ===================== 实时视觉分析 =====================

    /// <summary>
    /// 启用「实时视觉分析」：对局中周期性截取小地图，连同实时数据一起发给视觉模型，
    /// 让 AI 真正"看到"战况，而不只是读文字。
    ///
    /// 默认关闭：每轮都会调一次视觉模型（比纯文本贵）。
    /// 截屏走被动 GDI 抓屏（不模拟按键、不碰游戏进程），但建议用户明确开启后再用。
    /// </summary>
    public bool EnableRealtimeVision { get; set; } = false;

    /// <summary>实时视觉分析的间隔（秒）。默认 90 秒——战况变化没那么快，太密既贵又吵。</summary>
    public int RealtimeVisionIntervalSeconds { get; set; } = 90;

    // ===================== 路线叠加层 =====================

    /// <summary>启用小地图路线叠加层（AI 给的走位路线画在游戏小地图上）。</summary>
    public bool EnableRouteOverlay { get; set; } = true;

    /// <summary>叠加层透明度（0.2~1.0）。</summary>
    public double RouteOverlayOpacity { get; set; } = 0.85;

    // ===================== 语音播报（TTS） =====================

    /// <summary>战斗中把 AI 建议语音播报出来。</summary>
    public bool VoiceSpeakAdvice { get; set; } = false;

    /// <summary>TTS 语速（-10~10，0 为系统默认）。战斗中略快更实用。</summary>
    public int VoiceRate { get; set; } = 1;

    /// <summary>TTS 音量（0~100）。</summary>
    public int VoiceVolume { get; set; } = 85;

    /// <summary>唤醒词（默认"小艺小艺"）。空则禁用唤醒。</summary>
    public string WakeWord { get; set; } = "小艺小艺";

    // ===================== 语音识别引擎（可切换） =====================

    /// <summary>
    /// 用哪个语音识别引擎。
    ///
    /// · <see cref="SpeechEngineKind.Sherpa"/>：sherpa-onnx 本地离线模型（约 26MB），
    ///   自带中文模型、不依赖系统语音包、纯本地零网络，实测单句 141ms / CER 1.3%。默认。
    /// · <see cref="SpeechEngineKind.System"/>：Windows 自带 System.Speech（SAPI）。
    ///   零依赖，但**要求系统装了 zh-CN 语音识别包**，Win11 上经常缺失，缺了会启动失败——仅作兜底。
    ///
    /// 「自动选择」由 SpeechEngineHost 实现：选 Sherpa 但模型缺失/加载失败时，
    /// 自动降级到系统引擎，并把原因和下载地址写进运行日志。
    /// </summary>
    public SpeechEngineKind SpeechEngine { get; set; } = SpeechEngineKind.Sherpa;

    /// <summary>
    /// 自动选择语音引擎（需求 11.2）。
    ///
    /// 勾选后：召唤 AI 时用本地引擎，并按"性能与可用性"自动挑 ——
    /// Sherpa 可用就用 Sherpa（单句 ~141ms），模型缺失/加载失败再退到 Windows SAPI。
    /// 不勾选：严格用 <see cref="SpeechEngine"/> 里选的那一个，失败就报错、不偷偷换。
    /// </summary>
    public bool AutoSelectSpeechEngine { get; set; } = true;

    /// <summary>
    /// 引擎优先级（逗号分隔，越靠前越优先）。默认 <c>"WeType,Sherpa,Sapi"</c>。
    ///
    /// 仅在勾选 <see cref="AutoSelectSpeechEngine"/> 时生效；不勾选则严格只用
    /// <see cref="SpeechEngine"/> 选的那一个（原有语义不变）。
    ///
    /// · <c>WeType</c>：微信输入法云端语音——**免费、不用登录、语义质量最好**。
    ///   注意它不录音也不传腾讯：录音/上传/识别全由微信输入法自己完成，我们只是提供一个
    ///   能收 TSF 文本的宿主窗口并把结果读回来（见 Services\Voice\WeTypeVoiceService.cs）。
    ///   代价：需要用户真的在宿主窗口里说一句（游戏全屏时要先切出来）。
    /// · <see cref="SpeechEngineKind.Sherpa"/> / <c>Sherpa</c>：本地离线模型，无需联网。
    /// · <c>Sapi</c>（等价 <c>System</c>）：Windows 自带，需系统装中文识别包，仅兜底。
    ///
    /// 没写到的引擎会自动补在后面；全空/全错 → 默认 WeType,Sherpa,System。
    /// 解析逻辑见 SpeechEngineHost.ParsePriority。
    /// </summary>
    public string VoiceEnginePriority { get; set; } = "WeType,Sherpa,Sapi";

    /// <summary>
    /// sherpa 模型目录（设置页可导入）。空则按以下顺序自动找：
    /// %APPDATA%\WoWSBattleAssistant\models\sherpa-onnx-streaming-zipformer-small-ctc-zh-int8-2025-04-01 →
    /// 该目录下任一模型子目录 → 程序目录\models\*。
    ///
    /// 旧配置里的 <c>VoskModelPath</c> 已废弃：反序列化时字段名对不上会被忽略，
    /// 于是这里保持默认空值，由上述自动查找接管。
    /// </summary>
    public string SherpaModelPath { get; set; } = string.Empty;

    /// <summary>
    /// TTS 音色名（Windows 系统自带语音，如 "Microsoft Huihui Desktop"）。
    /// 空则用系统默认中文音色。设置页会列出本机所有可用音色。
    /// </summary>
    public string TtsVoiceName { get; set; } = string.Empty;

    // ===================== 唤醒 → 麦克风交接（需求 2026-11-14） =====================
    //
    // 现状：唤醒词靠 sherpa **常开流式 ASR**（KWS 常驻 68~83% CPU，常开 ASR 只有 15~28%），
    // 而常开链路一直占着默认录音设备 —— 微信输入法按下 Ctrl+Win 语音键时拿不到麦克风。
    // 下面四项控制「唤醒命中后把麦克风让给微信输入法、拿到文本再还回来」这套交接。
    // 实现见 Services\Speech\VoiceMicHandoff.cs（状态机）与 SpeechEngineHost（接线）。
    // ⚠ 只增不改：上面的 WakeWord / SpeechEngine / VoiceEnginePriority 语义完全不动。

    /// <summary>
    /// 唤醒词命中后，是否把麦克风交给微信输入法（默认 **true**）。
    ///
    /// · true：喊「小艺小艺」→ sherpa 立刻停麦 → 弹出微信输入法宿主窗口 → 用户按 Ctrl+Win 说话
    ///         → 拿到文本后自动恢复常开监听；
    /// · false：完全走原来的路径（唤醒后 sherpa 继续听，本地引擎自己识别）。
    /// 微信输入法不可用时即使为 true 也只会提示一句「交不了麦克风」，不会有别的副作用。
    /// </summary>
    public bool EnableWakeWordHandoff { get; set; } = true;

    /// <summary>
    /// 释放麦克风后等多久再打开微信输入法窗口（毫秒，默认 400，范围 100~2000）。
    ///
    /// 【为什么需要这个延迟】NAudio 的 <c>WaveInEvent.Dispose()</c> 关掉的是 WinMM 录音句柄，
    /// 但驱动/音频引擎是**异步**回收设备的（蓝牙、USB 声卡还要走一次 profile 切换）。
    /// 设备还被占着的那一瞬间，微信输入法按下 Ctrl+Win 会录到静音或直接失败，
    /// 而它**不会报错**——用户看到的就是「窗口开了、说了话、没出字」。
    ///
    /// 实测（本机 Realtek 板载麦）：100ms 偶发拿不到文本，400ms 连续多次稳定。
    /// 调大只会让用户多等一会儿；调小则可能开始偶发失败。超出范围按边界钳制。
    /// </summary>
    public int WakeHandoffReleaseDelayMs { get; set; } = 400;

    /// <summary>
    /// 微信输入法捕获阶段最长等多久（秒，默认 20，范围 5~60）。
    ///
    /// 注意它只是**兜底**：微信输入法那边一旦在诊断日志里报「结束但没有文本」，
    /// 或者用户自己按了 Esc / 点了「停止识别」，都会立刻结束，不会真的等满这个时间。
    /// </summary>
    public int WakeHandoffCaptureTimeoutSec { get; set; } = 20;

    /// <summary>
    /// 捕获结束后是否自动恢复 sherpa 常开监听（默认 **true**）。
    ///
    /// ⚠ 改成 false 意味着「每唤醒一次，唤醒词就失效一次，直到用户重新打开语音」——
    /// 这是给排障用的，正常使用务必保持 true（状态机会在界面上明确提示唤醒词已失效）。
    /// </summary>
    public bool WakeHandoffRestoreListener { get; set; } = true;

    // ===================== 主题 =====================

    /// <summary>主题：dark（默认）/ light。当前只实现深色，浅色留接口。</summary>
    public string Theme { get; set; } = "dark";

    /// <summary>主色（十六进制，如 #38BDF8）。改这个会换掉侧栏高亮/标题装饰/主按钮。</summary>
    public string AccentColor { get; set; } = "#38BDF8";

    // ===================== 行动模式出生点知识库 =====================

    /// <summary>进入行动/剧情地图时，开局用气泡提示 AI 出生点信息。</summary>
    public bool ShowSpawnBriefingOnStart { get; set; } = true;
}

public enum AiProvider
{
    Glm,          // 智谱 GLM-4V / GLM-4V-Plus
    Qwen,         // 阿里通义千问 VL
    DeepSeek,     // DeepSeek 网页版视觉(逆向,需登录态 Token+Cookie)
    DeepSeekApi,  // DeepSeek 官方 API（OpenAI 兼容，需 API Key；稳定、按量计费、无网页限流）
    CustomOpenAi  // 任意 OpenAI 兼容端点（BaseUrl + Model + Key，如 Kimi/MiniMax/MiMo/GLM-5.3…）
}

/// <summary>战绩查询 API 后端</summary>
public enum ApiBackend
{
    Shinoaki,       // wows.mgaia.top 背后 shinoaki API（默认，当前使用）
    WgPublic,       // WG Public API（官方，不支持 RU/CN）
    Vortex,         // Vortex API（第三方，支持所有区服）
    WgPublicYuyuko  // WG Public API 经 Yuyuko 中国代理
}
