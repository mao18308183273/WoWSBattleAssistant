using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services;
using WoWSBattleAssistant.Services.AI;
using WoWSBattleAssistant.Services.Shinoaki;
using WoWSBattleAssistant.Views;

namespace WoWSBattleAssistant.Views;

/// <summary>
/// 新的主外壳窗口：侧边导航 + 四个页面（开始 / 增强插件管理 / 设置 / 自助排障）。
///
/// 【它和 MainWindow 的关系】
/// MainWindow 是旧的「三步式悬浮窗」（截阵容→截小地图→分析），保留不动作为兼容入口。
/// 本窗口是新的主界面，接管全部功能并按「启动模式」组织：
///   · 一键启动    —— 按插件管理里勾选的开关启动
///   · 全功能启动  —— 全部插件打开
///   · 基础模式    —— 只留最基础的分析
/// 启动后主界面隐藏，只留小悬浮窗（MiniHudWindow）显示状态 + 箭头折叠菜单。
/// </summary>
public partial class ShellWindow : Window
{
    /// <summary>
    /// 当前主界面实例（单实例）。
    /// 对话框/悬浮窗拿不到构造参数时，用它来执行 AI 工具调用（按需取数）。
    /// </summary>
    public static ShellWindow? Current { get; private set; }

    private readonly AppSettings _settings;
    private readonly ShipDatabase _database = new();
    private readonly GameFileMonitor _fileMonitor = new();
    private ModDataMonitor? _modDataMonitor;

    /// <summary>本局「玩家+舰船+阵营」配对，用于查战绩（来自 tempArenaInfo，100% 准确）。</summary>
    private List<PlayerShipPair> _playerShipPairs = new();

    /// <summary>本局玩家威胁清单文本（懒查询 + 缓存，避免每次分析都重新联网）。</summary>
    private string _playerThreatText = "";

    /// <summary>本局是否已经查过战绩（查过就不再查，失败也记住，避免反复打接口）。</summary>
    private bool _threatQueryAttempted;

    /// <summary>战力对比悬浮窗（复用旧的 PowerOverlayWindow）。</summary>
    /// <summary>战力面板（读秒 90 秒显示 → 之后按住 ALT 显示；敌方减员后重算平均战力）。</summary>
    private Services.PowerOverlayPresenter? _powerPresenter;

    /// <summary>游戏进程只读内存访问器（懒创建，只有真正要用时才附着）。</summary>
    private MemoryReader? _memReader;

    // 注：LiveReplayMonitor / LiveAimMonitor 曾在这里 new 但从未 Start（只有 Stop 里 Dispose），
    // 即"声明了却永不运行"的死字段。随 MainWindow 一起退役；类本身保留，将来接实时预瞄可直接用。

    /// <summary>气泡调度器：AI 主动提出内容的唯一出口。</summary>
    private readonly BubblePresenter _bubbles = new();

    /// <summary>战斗事件引擎：本地闸门，决定"什么时候值得问 AI"。</summary>
    private readonly BattleEventEngine _events = new();

    /// <summary>
    /// 探针实时数据（WowsBAProbe 模组落盘）。
    /// 这是目前**唯一**能提供"当前血量 / 是否点亮 / 世界坐标 / 实际配置"的数据源；
    /// 旧 ModDataMonitor 读的 WowsBAMod 已被模组包删除，字段也只有 maxHealth。
    /// </summary>
    private readonly ProbeDataMonitor _probe = new();

    /// <summary>小地图路线叠加层控制器（懒创建，只有设置开启且 AI 给出路线时才建）。</summary>
    private RouteOverlayController? _routes;

    /// <summary>上一次向 AI 请求"战术补一句"的时间，用于节流（避免事件密集时打爆 API）。</summary>
    private DateTime _lastTacticalAsk = DateTime.MinValue;

    /// <summary>两次 AI 战术请求之间的最小间隔。20 秒是权衡：够快能跟上战况，又不至于刷屏/烧额度。</summary>
    /// <summary>AI 战术补问的默认最小间隔；实际用设置里的 TacticalAskMinGapSeconds。</summary>
    private static readonly TimeSpan TacticalAskMinGapDefault = TimeSpan.FromSeconds(20);

    private Services.Speech.SpeechEngineHost? _voiceController;
    private DispatcherTimer? _pollingTimer;
    private CancellationTokenSource? _cts;

    /// <summary>是否已启动（任一种模式）。</summary>
    private bool _running;

    // ---- AI 双会话接线（2026-11-14 总装）----
    // 智驾窗口独立于 _chatPanel（参谋/语音面板），互相关闭不影响对方。
    private Views.ChatPanelWindow? _pilotPanel;
    // 智驾输入执行器：托盘「AI 解锁」用（P0-9 的显式解锁闭环）。
    private Services.AI.AiInputExecutor? _aiInput;
    // 智驾自动决策会话（由 ShellWindow 的 3 秒定时器驱动；聊天窗口复用同一个实例）。
    private Services.AI.Sessions.PilotAiSession? _pilotAi;
    private Services.AI.Sessions.AssistantAiSession? _assistantAi;
    private Services.AI.ProbeBattleDataProvider? _aiData;
    // 左上角状态条 + 状态采样定时器。
    private Views.DriveStateOverlayWindow? _driveOverlay;
    private DispatcherTimer? _driveStateTimer;
    private DateTime _lastPilotTickAt = DateTime.MinValue;
    private string _lastPilotDecision = "";
    private string _lastPilotError = "";
    private int _pilotTickBusy;

    /// <summary>探针 live 默认 5 秒一帧；超过 6.5 秒才算真断流，避免每帧之间的正常空窗被误判。</summary>
    private const double ProbeStaleSeconds = 6.5;
    private LaunchMode _mode = LaunchMode.None;

    /// <summary>小悬浮窗（启动后才出现）。</summary>
    private MiniHudWindow? _hud;

    /// <summary>当前对局的对话上下文。</summary>
    private ConversationContext? _conversation;

    /// <summary>
    /// 待插入情报队列（「插话发送」的落地）。
    /// 点亮、制裁判定等实时事件在 AI 忙碌时入队，等这一轮结束后随下一轮带上。
    /// </summary>
    private readonly PendingIntelQueue _pendingIntel = new();

    /// <summary>
    /// 小艺对话面板（需求 7.2）。唤醒词触发时弹出；
    /// 关闭后置 null（窗口是一次性的，不能复用 Closed 的 WPF Window）。
    /// </summary>
    private ChatPanelWindow? _chatPanel;

    /// <summary>本局模式（行动/随机/排位），来自 tempArenaInfo。</summary>
    private string _currentBattleMode = "";

    /// <summary>当前对局标识，变了就是新一局。</summary>
    private string? _currentBattleKey;

    /// <summary>XAML 元素是否已全部就绪（构造完成前不允许切页）。</summary>
    private bool _uiReady;

    public ShellWindow()
    {
        InitializeComponent();
        Current = this;
        // Windows 11 系统圆角（直角太扎眼，用户明确指出）
        SourceInitialized += (_, _) => Services.Win11Corners.Apply(new System.Windows.Interop.WindowInteropHelper(this).Handle);          // 供对话面板等"没有构造参数引用"的地方取实时数据（单实例）
        _settings = SettingsStore.Load();

        if (!File.Exists(_settings.ShipDataPath))
        {
            // 以前只在 exeDir 里找，结果数据放在 Tools\ 时永远找不到 →
            // ShipDatabase 不加载 → 分析/防空/舰种判断全部失效。
            // 现在按"发布布局 → 开发布局"顺序多找一个候选目录。
            var exeDir = AppContext.BaseDirectory;
            var searchDirs = new[]
            {
                exeDir,                                                       // 发布后：直接放 exe 旁
                Path.Combine(exeDir, "Tools"),                                 // 发布后：Tools\ 子目录
                Path.GetFullPath(Path.Combine(exeDir, "..", "..", "..", "Tools")), // 开发期：工程根 Tools\
            };
            foreach (var dir in searchDirs)
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    var hit = Directory.GetFiles(dir, "wows_ships_data_*.json")
                                       .OrderByDescending(f => f)
                                       .FirstOrDefault();
                    if (hit != null)
                    {
                        _settings.ShipDataPath = hit;
                        SettingsStore.Save(_settings);
                        AppLog.Info($"自动定位战舰知识库: {hit}");
                        break;
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"搜索知识库目录失败 {dir}: {ex.Message}");
                }
            }
        }

        Loaded += ShellWindow_Loaded;
        LocationChanged += ShellWindow_LocationChanged;
        Closing += ShellWindow_Closing;

        // 恢复位置（与旧主窗口共用同一组位置字段）
        double vsL = SystemParameters.VirtualScreenLeft, vsT = SystemParameters.VirtualScreenTop;
        double vsW = SystemParameters.VirtualScreenWidth, vsH = SystemParameters.VirtualScreenHeight;
        Left = Math.Max(vsL - Width + 80, Math.Min(_settings.WindowLeft, vsL + vsW - 80));
        Top = Math.Max(vsT - Height + 60, Math.Min(_settings.WindowTop, vsT + vsH - 60));
        if (_settings.WindowWidth > 0) Width = _settings.WindowWidth;
        if (_settings.WindowHeight > 0) Height = _settings.WindowHeight;

        TxtVersion.Text = "V4.6.0";

        // XAML 里 NavStart.IsChecked="True" 会在 InitializeComponent 期间触发 Checked，
        // 那时页面元素还没就绪（见 ShowPage 的注释）。这里构造完成后补一次真正的初始切页。
        ApplyInitialPage();
    }

    // ================================================================ 启动流程

    private async void ShellWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            AppLog.Info("ShellWindow 启动（新主界面）");
            UpdateModelStatus();
            ApplyTheme();
            BuildPluginPage();
            BuildTroubleshootPage();
            RefreshQuickSummary();

            await LoadDatabaseAsync();

            // 托盘图标：让用户随时能点回主界面（不依赖悬浮窗的小箭头）
            InitTrayIcon();

            // F9 全局热键（切换自动驾驶）——必须用 RegisterHotKey，轮询会漏按键。
            // 注册后会做启动自检（自己注入一次看 WM_HOTKEY 是否真回来），
            // 因为"注册成功但收不到消息"是这个功能最常见的静默失效方式。
            // 这里不 await：自检要等 500ms，别把窗口初始化卡住；失败会自己写运行日志。
            _ = InitHotkeysAsync();

            // ---- AI 双会话接线（2026-11-14 总装）----
            // 只在用户配置了 DeepSeek 官方 API Key 时才启用新通道；
            // 没配就保持 DefaultSessionFactory == null，对话面板自动走旧的分析器通道，功能不丢。
            InitAiSessions();
            // 航线建议要知道本局地图名，才能查真实地图尺寸（原来硬编码 12km）
            Services.CourseAdvisor.MapNameProvider = () => _lastDetection?.MapName;

            // 自动开始（"分析自动化"的必要前提）：
            // 以前所有引擎（语音/事件引擎/探针刷新/叠加层）只在用户点
            // 「一键启动 / 全功能启动 / 基础模式」时才启动，程序刚打开时什么都不跑，
            // 用户开了游戏却发现"没反应"。这里按插件管理的勾选状态自动进 Quick 模式，
            // 用户仍可随时点其它按钮切换。
            try
            {
                if (!_running)
                {
                    Start(LaunchMode.Quick);
                    AppendRunLog("✓ 已按插件勾选自动开始（可随时点「全功能启动」或「基础模式」切换）");
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn("自动开始失败（可手动点启动按钮）: " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            // 主界面初始化任何一步失败都不该让窗口白屏/闪退：
            // 记全栈 + 在日志区显示，用户至少能用「自助排障」看到发生了什么。
            AppLog.Error("主界面初始化失败", ex);
            try
            {
                AppendRunLog("❌ 界面初始化失败：" + ex.Message);
                TxtStatusLine.Text = "界面初始化异常（详见日志）";
            }
            catch { }
        }
    }

    private async System.Threading.Tasks.Task LoadDatabaseAsync()
    {
        var path = _settings.ShipDataPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            TxtStatusDetail.Text = "⚠ 战舰知识库未配置，请到「设置」里指定数据文件（影响 AI 分析的参数准确性）";
            return;
        }
        try
        {
            TxtStatusDetail.Text = "正在加载战舰知识库…";
            var progress = new Progress<string>(s => TxtStatusDetail.Text = s);
            await _database.LoadAsync(path, progress);
            TxtStatusDetail.Text = $"知识库已就绪：{_database.TotalCount} 艘战舰";
        }
        catch (Exception ex)
        {
            TxtStatusDetail.Text = "⚠ 知识库加载失败：" + ex.Message;
        }
    }

    private void UpdateModelStatus()
    {
        var provider = _settings.AiProvider switch
        {
            AiProvider.Glm => $"智谱 {_settings.GlmModel}",
            AiProvider.Qwen => $"通义 {_settings.QwenModel}",
            AiProvider.DeepSeek => "DeepSeek 视觉",
            AiProvider.DeepSeekApi => $"DeepSeek API {_settings.DeepSeekApiModel}",
            AiProvider.CustomOpenAi => $"自定义 {_settings.CustomModel}",
            _ => "未知"
        };
        var keyOk = _settings.AiProvider switch
        {
            AiProvider.Glm => !string.IsNullOrWhiteSpace(_settings.GlmApiKey),
            AiProvider.Qwen => !string.IsNullOrWhiteSpace(_settings.QwenApiKey),
            AiProvider.DeepSeek => !string.IsNullOrWhiteSpace(_settings.DeepSeekToken),
            AiProvider.DeepSeekApi => !string.IsNullOrWhiteSpace(_settings.DeepSeekApiKey),
            AiProvider.CustomOpenAi => !string.IsNullOrWhiteSpace(_settings.CustomApiKey),
            _ => false
        };
        TxtModelStatus.Text = keyOk ? $"模型: {provider}" : $"模型: {provider}（未填凭证）";
        TxtModelStatus.Foreground = keyOk
            ? new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8))
            : new SolidColorBrush(Color.FromRgb(0xFB, 0x92, 0x3C));
    }

    // ================================================================ 三种启动模式

    /// <summary>启动模式。</summary>
    private enum LaunchMode { None, Quick, Full, Basic }

    private void BtnQuickStart_Click(object sender, RoutedEventArgs e)
    {
        ApplyPluginSelection();          // 按插件管理里勾的状态
        Start(LaunchMode.Quick);
    }

    private void BtnFullStart_Click(object sender, RoutedEventArgs e)
    {
        SetAllPlugins(true);
        Start(LaunchMode.Full);
    }

    private void BtnBasicStart_Click(object sender, RoutedEventArgs e)
    {
        SetAllPlugins(false);
        // 基础模式固定保留：自动检测阵容 + 小地图分析
        _settings.AutoDetectLineup = true;
        _settings.EnableWowsMod = false;
        _settings.EnableLiveOverlay = false;
        _settings.EnablePowerOverlay = false;
        _settings.EnableVoiceControl = false;
        SettingsStore.Save(_settings);
        Start(LaunchMode.Basic);
    }

    private void BtnStopAll_Click(object sender, RoutedEventArgs e) => Stop();

    private void Start(LaunchMode mode)
    {
        // 切换启动模式时不要把主界面闪一下（Stop 默认会 Show）
        if (_running) { Stop(showMain: false); }

        // 需求 8：启动时在屏幕左侧弹出提示（第一行「正在启动中」，第二行实时自检状态）。
        // 以前点完按钮界面直接消失，用户完全不知道有没有启动成功。
        ShowStartupToast();
        _mode = mode;
        _running = true;
        _events.Reset();

        // 1) 官方模组数据（全功能/一键启动且用户勾选时）
        if (_settings.EnableWowsMod)
        {
            var modDataDir = WowsModInstaller.GetRuntimeModDataDir(_settings.GamePath)
                             ?? WowsModInstaller.GetModDataDir();
            _modDataMonitor = new ModDataMonitor(modDataDir, id => _database.GetShipDisplayName(id));
            var installed = WowsModInstaller.IsInstalled(_settings.GamePath);
            if (!installed)
                AppendRunLog($"⚠ 模组未安装（设置 → 安装模组），实时花名册/伤害归属不可用");
            else
                AppendRunLog("✓ 官方模组数据通道已就绪");
        }

        // 2) 自动检测阵容（tempArenaInfo.json）
        if (_settings.AutoDetectLineup) StartAutoDetection();

        // 3) 战力悬浮窗：按设置创建（显隐由 Presenter 自己按「开局读秒 / 按住 ALT」控制）
        SyncPowerOverlay();

        // 3a) AI 通道自检：把"到底在用哪个 provider、有没有 key"写进日志
        //     —— 用户踩过"改了设置没生效，其实还在走网页通道"的坑。
        try
        {
            var prov = _settings.AiProvider;
            string keyState = prov switch
            {
                Models.AiProvider.DeepSeekApi => string.IsNullOrWhiteSpace(_settings.DeepSeekApiKey) ? "缺少 API Key" : "Key 已填",
                Models.AiProvider.CustomOpenAi => string.IsNullOrWhiteSpace(_settings.CustomApiKey) ? "缺少 API Key" : "Key 已填",
                Models.AiProvider.DeepSeek => string.IsNullOrWhiteSpace(_settings.DeepSeekToken) ? "缺少 Token" : "Token 已填",
                _ => string.IsNullOrWhiteSpace(_settings.GlmApiKey) ? "缺少 Key" : "Key 已填",
            };
            string model = prov switch
            {
                Models.AiProvider.DeepSeekApi => _settings.DeepSeekApiModel,
                Models.AiProvider.CustomOpenAi => _settings.CustomModel,
                _ => "",
            };
            AppendRunLog($"AI 通道：{prov}{(string.IsNullOrWhiteSpace(model) ? "" : " / " + model)}（{keyState}）");
        }
        catch { }

        // 3c) 收益浮窗（需求 14）：按设置创建并显示（点击穿透，不挡瞄准）
        SyncEconomyOverlay();

        // 3d) 内存差分实验（研究用，默认关）：开着才会附着游戏进程做只读快照
        if (_settings.EnableMemoryLab && _memLab == null)
        {
            _memLab = new MemoryDiffLab();
            if (_memLab.Attach())
                AppendRunLog("🧪 内存差分实验已开启（只读，事件触发时记录变化页）");
            else
                AppendRunLog("🧪 内存差分实验未附着（游戏未运行或无权限，可用管理员身份重试）");
        }

        // 3b) 地形掩码自检：跨山判定依赖它，缺了要立刻在日志里说清楚（别静默降级）
        try
        {
            AppendRunLog(TerrainMaskService.IsAvailable
                ? $"⛰ 地形掩码已就绪（{TerrainMaskService.MapCount} 张图，跨山判定可用）"
                : "⚠ 地形掩码缺失（跨山判定将退化为仅弹道；跑 Tools/extract_terrain_masks.py 后重启）");
        }
        catch { }

        // 3b) 自动驾驶驱动：常驻但默认不动作（Enabled 由设置控制，
        //     Engaged 由 F9/语音/托盘显式开启）
        try
        {
            Services.AutoPilotDriver.Enabled = _settings.EnableAutoPilotWasd;
            Services.AutoPilotDriver.StatusChanged += msg =>
            {
                try { AppendRunLog("🚗 " + msg); } catch { }
            };
            Services.AutoPilotDriver.Start(_probe, () => _settings);
        }
        catch (Exception ex)
        {
            AppLog.Warn("启动自动驾驶驱动失败: " + ex.Message);
        }

        // 4) 语音
        if (_settings.EnableVoiceControl) InitVoiceControl();

        // 4b) 语音播报（TTS）参数：即使不开语音指令，播报也可能单独开
        VoiceSpeaker.Enabled = _settings.VoiceSpeakAdvice;
        VoiceSpeaker.Rate = _settings.VoiceRate;
        VoiceSpeaker.Volume = _settings.VoiceVolume;
        // 音色也要在启动时应用：以前只在"保存设置"回调里赋值，
        // 重启程序后用户选的音色不生效，必须再点一次保存。
        try { VoiceSpeaker.VoiceName = _settings.TtsVoiceName ?? ""; } catch { }
        if (_settings.VoiceSpeakAdvice)
            AppendRunLog($"✓ 语音播报已启用（{VoiceSpeaker.CurrentVoiceName ?? "系统默认语音"}）");

        // 5) 气泡调度器（实时分析结果的唯一出口，任何模式都开）
        _bubbles.Attach(_settings, _database);
        if (!_settings.EnableLiveBubble)
        {
            BubblePresenter.GloballyEnabled = false;
            AppendRunLog("· 实时分析气泡已关闭（设置 → 其他设置）");
        }
        else
        {
            AppendRunLog("✓ 实时分析气泡已启用");
        }

        // 5b) 路线叠加层（懒创建，只有 AI 给出路线时才真正建窗口）
        if (_settings.EnableRouteOverlay)
        {
            _routes ??= new RouteOverlayController();
            _routes.Enabled = true;
            try { _routes.SyncPosition(_settings); } catch { }
            AppendRunLog("✓ 小地图路线叠加层已就绪（AI 给出路线时自动显示）");
        }

        // 5c) 战斗事件引擎（AI 主动提出内容的闸门）
        //     注意：即使"事件提示"关掉也要启动——航母攻击建议、"探针实时数据"刷新、
        //     叠加层船位都复用同一个采样定时器；所以这里**无条件启动**（不再依赖旧模组）。
        StartEventEngine();
        StartRealtimeVision();
        // 6) 局后复盘通路（回放已落盘才能用，对局中不产数据）
        if (!string.IsNullOrWhiteSpace(_settings.GamePath))
        {
            var replays = Path.Combine(_settings.GamePath!, "replays");
            if (Directory.Exists(replays))
                AppendRunLog("· 回放目录已识别（对局结束后可用于复盘/出生点知识库累积）");
        }

        // 7) 出生点知识库自动更新（后台，只读回放）
        _ = System.Threading.Tasks.Task.Run(() =>
            SpawnDbUpdater.Update(_settings.GamePath, _settings.PythonPath));

        // 8) 隐藏主界面，显示小悬浮窗
        Hide();
        EnsureHud();
        _hud?.SetMode(ModeLabel(mode));
        StartDriveStateTimer();
        var label = mode switch
        {
            LaunchMode.Quick => "一键启动",
            LaunchMode.Full => "全功能启动",
            LaunchMode.Basic => "基础模式",
            _ => "已启动"
        };
        AppendRunLog($"🚀 {label}完成 —— 主界面已隐藏，右上角小悬浮窗可随时唤回");
        TxtStatusLine.Text = $"运行中（{label}）";
        StatusDot.Background = new SolidColorBrush(Color.FromRgb(0x37, 0xD6, 0x7A));

        // 启动浮窗收场：变绿「启动完成」→ 滑出屏幕
        try { _ = _startupToast?.FinishAsync($"已就绪（{label}）"); } catch { }
        _startupToast = null;
    }

    private static string ModeLabel(LaunchMode mode) => mode switch
    {
        LaunchMode.Quick => "一键启动",
        LaunchMode.Full => "全功能",
        LaunchMode.Basic => "基础模式",
        _ => "就绪"
    };

    /// <summary>
    /// 停止全部功能。
    ///
    /// 【2026-10-31 崩溃修复】
    /// 原来无条件 `Show()`。退出程序时 `Closing → Stop() → Show()`，
    /// 而 WPF 在窗口关闭期间禁止 Show/Close/EnsureHandle，直接抛
    /// InvalidOperationException（用户实测弹"程序遇到未处理的错误"）。
    /// 现在：`showMain` 由调用方决定，且退出/关闭期间一律不再动窗口可见性。
    /// </summary>
    private void Stop(bool showMain = true)
    {
        // 收益采集：停止前先把当前局落盘（探针目录/文件都还在，晚了可能已经被覆盖）
        try { FlushRevenue(); } catch { }

        try { _cts?.Cancel(); } catch { }
        _pollingTimer?.Stop();
        _eventTimer?.Stop();
        _visionTimer?.Stop();
        _visionTimer = null;
        // 自动驾驶必须先松手，再停其它东西（顺序反了会留下按住的键）
        try { Services.AutoPilotDriver.Disengage("程序停止"); } catch { }
        try { Services.AutoPilotDriver.Stop(); } catch { }

        _voiceController?.Dispose();
        _voiceController = null;
        VoiceSpeaker.Stop();

        // 收益浮窗：停止时关掉，别留在屏幕上
        try { _economyOverlay?.Close(); } catch { }
        _economyOverlay = null;

        // 内存实验：断开只读句柄
        try { _memLab?.Dispose(); } catch { }
        _memLab = null;
        _bubbles.Detach();
        _routes?.Dispose();
        _routes = null;
        try { _powerPresenter?.Dispose(); } catch { }
        _powerPresenter = null;
        _memReader?.Dispose();
        _memReader = null;
        StopDriveStateTimer();
        _hud?.Close();
        _hud = null;
        _running = false;
        _mode = LaunchMode.None;
        _pendingAutoAnalysis = false;
        _lastTacticalAsk = DateTime.MinValue;

        // 只有"用户在界面上点停止"才把主界面叫回来；退出/关闭/切换模式时一律不动
        if (showMain && !_closing && !_exitingForReal)
        {
            try { Show(); } catch { /* 窗口正在关闭时禁止 Show，直接忽略 */ }
        }

        TxtStatusLine.Text = "已停止";
        StatusDot.Background = new SolidColorBrush(Color.FromRgb(0x5D, 0x65, 0x75));
        AppendRunLog("■ 已停止全部功能");
    }

    /// <summary>供小悬浮窗「停止全部」调用（不弹主界面）。</summary>
    public void StopAllFromHud()
    {
        Stop(showMain: false);
        _hud?.Close();
        _hud = null;
    }

    private void EnsureHud()
    {
        if (_hud != null) { _hud.Show(); return; }
        _hud = new MiniHudWindow(this)
        {
            Left = Math.Max(0, SystemParameters.WorkArea.Width - 320),
            Top = Math.Max(0, SystemParameters.WorkArea.Height - 200),
        };
        _hud.Show();
    }

    // ================================================================ 导航

    private void NavStart_Checked(object sender, RoutedEventArgs e) => ShowPage(PageStart, "开始");
    private void NavPlugins_Checked(object sender, RoutedEventArgs e) => ShowPage(PagePlugins, "增强插件管理");
    private void NavSettings_Checked(object sender, RoutedEventArgs e)
    {
        BuildSettingsPage();
        ShowPage(PageSettings, "设置");
    }
    private void NavTroubleshoot_Checked(object sender, RoutedEventArgs e)
    {
        RefreshTroubleshootPage();
        ShowPage(PageTroubleshoot, "自助排障");
    }

    // ================================================================ 收益统计（需求 14）

    /// <summary>
    /// 收益页：读取 `%APPDATA%\WoWSBattleAssistant\revenue\records.jsonl`。
    ///
    /// 【这一页现在显示什么】
    ///   1. 总览（局数、场均、是否达到拟合门槛）
    ///   2. 数据质量报告（捕获结算的局数、字段缺失率排行、潜在伤害口径校验）
    ///   3. 最近一局明细（伤害分项 / 潜在伤害 / 模块 / 占点与点亮）
    ///   4. 历史对局列表
    ///
    /// 2、3 是 2026-11-14 打通结算解析后新加的：以前只有"可拟合样本 N 局"一句话，
    /// 用户看不出到底缺什么。详细口径与字段映射见 docs/收益计算_打通记录_20261114.md。
    /// </summary>
    private void NavRevenue_Checked(object sender, RoutedEventArgs e)
    {
        BuildRevenuePage();
        RefreshRevenue();
        ShowPage(PageRevenue, "收益统计");
    }

    private bool _revenueBuilt;
    private TextBlock? _revSummary;
    private TextBlock? _revQuality;
    private TextBlock? _revDetail;
    private ListBox? _revList;

    private void BuildRevenuePage()
    {
        if (_revenueBuilt || PageRevenue == null) return;
        _revenueBuilt = true;

        var root = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };

        root.Children.Add(new TextBlock
        {
            Text = "收益统计（需求 14）",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xE8, 0xEE, 0xF8)),
            Margin = new Thickness(0, 0, 0, 4),
        });

        _revSummary = new TextBlock
        {
            Text = "正在读取…",
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8)),
            Margin = new Thickness(0, 0, 0, 10),
        };
        root.Children.Add(_revSummary);

        // ---- 数据质量报告（局数 / 样本是否足够 / 字段缺失率 / agro 口径）----
        _revQuality = new TextBlock
        {
            Text = "",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Foreground = new SolidColorBrush(Color.FromRgb(0x8F, 0xB8, 0xD8)),
            Margin = new Thickness(0, 0, 0, 8),
        };
        root.Children.Add(_revQuality);

        // ---- 最近一局的收益明细（伤害 / 潜在伤害 / 模块 / 占点）----
        _revDetail = new TextBlock
        {
            Text = "",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 19,
            Foreground = new SolidColorBrush(Color.FromRgb(0xC8, 0xD4, 0xE4)),
            Margin = new Thickness(0, 0, 0, 10),
        };
        root.Children.Add(_revDetail);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
        var btnRefresh = new Button { Content = "🔄 刷新", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
        btnRefresh.Click += (_, _) => RefreshRevenue();
        var btnOpen = new Button { Content = "📂 打开数据目录", Padding = new Thickness(12, 5, 12, 5) };
        btnOpen.Click += (_, _) =>
        {
            try
            {
                System.IO.Directory.CreateDirectory(RevenueCollector.DataDir);
                System.Diagnostics.Process.Start("explorer.exe", RevenueCollector.DataDir);
            }
            catch (Exception ex) { AppLog.Warn("打开收益目录失败: " + ex.Message); }
        };
        buttons.Children.Add(btnRefresh);
        buttons.Children.Add(btnOpen);
        root.Children.Add(buttons);

        _revList = new ListBox
        {
            FontSize = 11.5,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = new SolidColorBrush(Color.FromRgb(0xD6, 0xDD, 0xEA)),
            MaxHeight = 460,
        };
        root.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = _revList,
        });

        PageRevenue.Children.Add(root);
    }

    /// <summary>
    /// 刷新收益页：总览 + 数据质量报告 + 最近一局明细 + 历史列表。
    ///
    /// 【为什么加"质量报告"和"最近一局明细"】
    /// 以前这一页只有一句"可拟合样本 N 局"，用户看不出**为什么不够**、
    /// **哪个字段没采到**。现在把 → 局数 / 是否够拟合 / 字段缺失率 / agro 口径检验
    /// / 最近一局的伤害·潜在伤害·模块·占点 全部摆出来，配合 Tools/revenue_fit.py
    /// 的诊断模式，能直接判断"再打几局就有戏"还是"缺的是 y 本身，打多少局都没用"。
    /// </summary>
    private void RefreshRevenue()
    {
        try
        {
            var rows = RevenueCollector.LoadRecords(200);
            if (_revList == null || _revSummary == null) return;

            _revList.Items.Clear();
            if (rows.Count == 0)
            {
                _revSummary.Text = "还没有采集到对局。\n" +
                                   "· 打开「一键启动」并打一局，结束后会自动落一条记录；\n" +
                                   "· 数据文件：" + RevenueCollector.DataFile;
                if (_revQuality != null) _revQuality.Text = "";
                if (_revDetail != null) _revDetail.Text = "";
                return;
            }

            // ---- 汇总（RevenueStats 负责"样本 <5 就说样本不足"，不在这里算场均）----
            string careerText = "";
            try
            {
                var career = RevenueStats.LoadCareer(20);
                careerText = career.SummaryLine;
                if (!string.IsNullOrWhiteSpace(career.FitReadiness))
                    careerText += "\n" + career.FitReadiness;
            }
            catch (Exception exCareer) { AppLog.Warn("收益统计汇总失败: " + exCareer.Message); }

            if (string.IsNullOrWhiteSpace(careerText))
            {
                double avgRibbon = rows.Average(r => r.RibbonTotal);
                careerText = $"共 {rows.Count} 局｜场均绶带 {avgRibbon:0.0}｜" +
                             $"场均时长 {(rows.Average(r => r.DurationSec) / 60):0.0} 分钟";
            }
            _revSummary.Text = careerText;

            // ---- 数据质量报告 ----
            var report = RevenueStats.LoadQualityReport();
            if (_revQuality != null)
            {
                var sb = new System.Text.StringBuilder();
                sb.Append("【数据质量】局数 ").Append(report.TotalRecords)
                  .Append("｜捕获结算 ").Append(report.StatsText);
                sb.Append('\n').Append(report.ReadinessText);
                sb.Append('\n').Append(report.AgroText);
                sb.Append('\n').Append(report.FieldGapText);
                // 采不到 y 时把话说透：这不是"再打几局就行"的问题
                if (report.FitUsable == 0)
                    sb.Append("\n银币/经验真值：结算里没有这两个字段，只能推算（不是再打几局能解决的）。");
                _revQuality.Text = sb.ToString();
            }

            // ---- 最近一局明细 ----
            // 注意：明细要的是完整记录（含 agro/模块/占点这些 BattleRecord 不含的字段），
            // 所以这里另取一次 LoadRecordObjects，不能用上面那个精简的 LoadRecords。
            if (_revDetail != null)
            {
                var full = RevenueCollector.LoadRecordObjects(0);
                _revDetail.Text = full.Count > 0
                    ? BuildLatestRevenueDetail(full[full.Count - 1])
                    : "";
            }

            // ---- 历史列表 ----
            foreach (var r in Enumerable.Reverse(rows).Take(50))
            {
                var when = r.CollectedAt;
                // 伤害要区分"精确值"和"事件采样估算"：探针 dmg_<tag>.json 只存前 20 条事件，
                // 采样值系统性偏低，标 ≈ 以免被当成真实场均。
                string dmgText = r.MyDamage.HasValue
                    ? (r.DamageIsExact ? $"{r.MyDamage:0}" : $"≈{r.MyDamage:0}(采样)")
                    : "—";
                var line = $"{when}｜{r.Ship}｜{r.Map}｜伤害 {dmgText}｜绶带 {r.RibbonTotal}";
                if (r.Kills > 0) line += $"｜击沉 {r.Kills}";
                if (!string.IsNullOrWhiteSpace(r.Mode)) line += $"｜{r.Mode}";
                if (r.Credits > 0) line += $"｜银币 {r.Credits:0}";
                if (r.Exp > 0) line += $"｜经验 {r.Exp:0}";
                if (!string.IsNullOrWhiteSpace(r.Result)) line += $"｜{r.Result}";
                _revList.Items.Add(line);
            }
        }
        catch (Exception ex)
        {
            if (_revSummary != null) _revSummary.Text = "读取失败：" + ex.Message;
        }
    }

    /// <summary>
    /// 拼"最近一局收益明细"：伤害分项 / 潜在伤害 / 模块 / 占点。
    ///
    /// 只显示**确实采到**的项（= null 的整段不出现），否则界面上会全是"—"，
    /// 分不清"这局没打"和"没采到"。
    /// </summary>
    private static string BuildLatestRevenueDetail(RevenueRecord r)
    {
        var sb = new System.Text.StringBuilder();
        var ship = !string.IsNullOrWhiteSpace(r.ShipDisplay) ? r.ShipDisplay!
                 : !string.IsNullOrWhiteSpace(r.ShipInternal) ? r.ShipInternal!
                 : "未知舰船";
        sb.Append("【最近一局】").Append(r.CollectedAt).Append("｜").Append(ship);
        if (r.ShipTier is int tier) sb.Append("（").Append(tier).Append(" 级）");
        if (!string.IsNullOrWhiteSpace(r.Mode)) sb.Append("｜").Append(r.Mode);
        if (r.Won is bool won) sb.Append(won ? "｜胜" : "｜负");

        // 伤害：总 + 分项（只列非空非零的）
        sb.Append('\n').Append("伤害：");
        sb.Append(r.MyDamage.HasValue ? $"{r.MyDamage.Value:0}" : "未采到");
        if (r.MyDamage.HasValue && !r.DamageExact) sb.Append("（事件采样，偏低）");
        var parts = new List<string>();
        if (r.DmgMain is > 0) parts.Add($"主炮 {r.DmgMain.Value:0}");
        if (r.DmgTorpedo is > 0) parts.Add($"鱼雷 {r.DmgTorpedo.Value:0}");
        if (r.DmgTpdDeep is > 0) parts.Add($"其中深水雷 {r.DmgTpdDeep.Value:0}");
        if (r.DmgFire is > 0) parts.Add($"点火 {r.DmgFire.Value:0}");
        if (r.DmgFlood is > 0) parts.Add($"进水 {r.DmgFlood.Value:0}");
        if (r.DmgSecondary is > 0) parts.Add($"副炮 {r.DmgSecondary.Value:0}");
        if (r.DmgCarrier is > 0) parts.Add($"航空 {r.DmgCarrier.Value:0}");
        if (r.DmgTbomb is > 0) parts.Add($"鱼雷机 {r.DmgTbomb.Value:0}");
        if (r.DmgOther is > 0) parts.Add($"其它 {r.DmgOther.Value:0}");
        if (parts.Count > 0) sb.Append("（").Append(string.Join("＋", parts)).Append("）");

        // 潜在伤害：agro_art + agro_air
        sb.Append('\n').Append("潜在伤害：");
        if (r.PotentialDamage.HasValue)
        {
            sb.Append($"{r.PotentialDamage.Value:0}");
            if (r.AgroArt.HasValue || r.AgroAir.HasValue)
                sb.Append($"（火炮 {(r.AgroArt ?? 0):0} ＋ 航空 {(r.AgroAir ?? 0):0}）");
        }
        else sb.Append("未采到");
        if (r.ReceivedDamage.HasValue)
            sb.Append("｜承受伤害 ").Append($"{r.ReceivedDamage.Value:0}");

        // 模块（隐藏数据）
        var mods = new List<string>();
        if (r.ModuleMajorCrits is int mc) mods.Add($"重创 {mc}");
        if (r.ModuleBreaks is int mb) mods.Add($"失效 {mb}");
        if (r.ModuleFires is int mf) mods.Add($"起火 {mf}");
        if (r.ModuleFloods is int mfl) mods.Add($"进水 {mfl}");
        sb.Append('\n').Append("模块：").Append(mods.Count > 0 ? string.Join("｜", mods) : "未采到");

        // 占点与点亮
        var cps = new List<string>();
        if (r.CpCapturePoints is int cp) cps.Add($"占点分 {cp}");
        if (r.CpDroppedPoints is int cpd) cps.Add($"丢失分 {cpd}");
        if (r.FirstSpots is int fs) cps.Add($"首亮 {fs}");
        if (r.PlanesKilledByPlane is int pk) cps.Add($"舰载机击落 {pk}");
        if (r.Kills is int k) cps.Add($"击沉 {k}");
        sb.Append('\n').Append("占点/点亮：").Append(cps.Count > 0 ? string.Join("｜", cps) : "未采到");

        // 经济：有就显示，没有就明说"只能推算"
        sb.Append('\n').Append("银币/经验：");
        if (r.Credits.HasValue || r.Exp.HasValue)
        {
            sb.Append(r.Credits.HasValue ? $"银币 {r.Credits.Value:0}" : "银币 —");
            sb.Append("｜");
            sb.Append(r.Exp.HasValue ? $"经验 {r.Exp.Value:0}" : "经验 —");
        }
        else
        {
            sb.Append("结算未提供真值（只能按伤害/击杀/点亮推算）");
        }
        return sb.ToString();
    }

    private void ShowPage(FrameworkElement page, string title)
    {
        // 关键时序问题：XAML 里 NavStart.IsChecked="True" 会在 InitializeComponent() 期间
        // 就同步触发 Checked 事件，而那时 PageStart/PagePlugins/... 这些字段还没被赋值，
        // 直接访问必然 NullReferenceException（已踩过：表现为启动即弹错误框）。
        // 所以构造完成前一律跳过，构造末尾再由 ApplyInitialPage() 补一次。
        if (!_uiReady || page == null) return;

        PageStart.Visibility = Visibility.Collapsed;
        PagePlugins.Visibility = Visibility.Collapsed;
        PageSettings.Visibility = Visibility.Collapsed;
        PageRevenue.Visibility = Visibility.Collapsed;
        PageTroubleshoot.Visibility = Visibility.Collapsed;
        page.Visibility = Visibility.Visible;
        if (TxtPageTitle != null) TxtPageTitle.Text = title;
    }

    /// <summary>XAML 元素全部就绪后，把初始页真正显示出来。</summary>
    private void ApplyInitialPage()
    {
        _uiReady = true;
        ShowPage(PageStart, "开始");
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1) DragMove();
    }

    private void BtnMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void BtnClose_Click(object sender, RoutedEventArgs e)
    {
        var r = MessageBox.Show("退出会同时停止所有正在运行的功能（模组数据采集、气泡提示等）。\n确定退出？",
            "退出确认", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;

        // 统一走 ExitApplication：那里会设 _exitingForReal/_closing、先停功能再 Close。
        // 原来这条路径是 Stop() + Shutdown()，而 Closing 里又会 Cancel + Hide，
        // 导致退出不干净，且 Stop 里的 Show() 在关闭期间抛异常。
        ExitApplication();
    }

    private void BtnExit_Click(object sender, RoutedEventArgs e) => BtnClose_Click(sender, e);

    /// <summary>是否有真的在退出（区分"点 X 收进托盘"和"从托盘菜单退出"）。</summary>
    private bool _exitingForReal;

    /// <summary>窗口正在走关闭流程（此时 WPF 禁止 Show/Close/EnsureHandle）。</summary>
    private bool _closing;

    private bool _trayHintShown;

    private void ShellWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _settings.WindowLeft = Left;
        _settings.WindowTop = Top;
        _settings.WindowWidth = Width;
        _settings.WindowHeight = Height;
        SettingsStore.Save(_settings);

        // 点 X 不等于退出：收进托盘继续在后台跑（否则一关窗口就没法再点进主界面了）。
        // 真要退出请用托盘菜单的「退出程序」。
        if (!_exitingForReal && _tray is { IsVisible: true })
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                try { _tray.ShowBalloon("仍在后台运行", "窗口已收进托盘。左键点托盘图标可以再打开主界面。"); }
                catch { }
            }
            AppendRunLog("窗口已收进托盘（点 X 不会退出，托盘菜单里可以退出程序）");
            AppLog.Info("窗口收进托盘（程序继续在后台运行）");
            return;
        }

        // 真正退出：先标记"正在关闭"，再停功能（Stop 里就不会再 Show）
        _closing = true;
        UninitHotkeys();
        Stop(showMain: false);
        try { _tray?.Dispose(); _tray = null; } catch { }
    }

    private void ShellWindow_LocationChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded) return;
        _settings.WindowLeft = Left;
        _settings.WindowTop = Top;
        _settings.WindowWidth = Width;
        _settings.WindowHeight = Height;
        SettingsStore.Save(_settings);
    }

    private void ShellWindow_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 文本框内不拦截
        if (Keyboard.FocusedElement is System.Windows.Controls.TextBox ||
            Keyboard.FocusedElement is System.Windows.Controls.PasswordBox)
            return;
        if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return;
        e.Handled = true;
    }

    // ================================================================ 运行日志

    /// <summary>
    /// 显示「正在启动中」浮窗（需求 8，Nvidia App 样式）。
    /// 位置在屏幕左边缘偏上，不挡准星；不抢焦点、不进 Alt+Tab。
    /// 状态行由日志驱动（AppendRunLog 会调用 SetStatus），收场由 Start 末尾触发。
    /// </summary>
    private void ShowStartupToast()
    {
        try
        {
            if (_startupToast != null)
            {
                try { _startupToast.Close(); } catch { }
                _startupToast = null;
            }
            _startupToast = new Views.StartupToastWindow();
            _startupToast.Show();
        }
        catch (Exception ex)
        {
            AppLog.Warn("启动浮窗显示失败: " + ex.Message);
        }
    }

    private void AppendRunLog(string line)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            var sb = new StringBuilder(TxtRunLog.Text);
            if (sb.Length > 0) sb.Append('\n');
            sb.Append($"{DateTime.Now:HH:mm:ss}  {line}");
            TxtRunLog.Text = sb.ToString();
        }));

        // 启动浮窗第二行跟着日志走：这样"正在加载什么/正在准备什么"就是**真实**进度，
        // 不是写死的假动画（用户明确要 Nvidia 那种自检显示）。
        try { _startupToast?.SetStatus(line); } catch { }

        // 同时落盘：以前"运行日志"只写界面文本框，重启就丢，
        // 用户把日志发过来时里面没有关键行（跨山结论/阵亡/航点都在这里）。
        try { AppLog.Info(line); } catch { }
    }

    // ================================================================ 自动检测（替代旧三步流程）

    private void StartAutoDetection()
    {
        if (string.IsNullOrWhiteSpace(_settings.GamePath) || !Directory.Exists(_settings.GamePath))
        {
            AppendRunLog("⚠ 未配置游戏目录，「设置 → 游戏目录」填好后才能自动识别对局");
            return;
        }
        if (_pollingTimer?.IsEnabled == true) return;
        if (_pollingTimer != null)
        {
            _pollingTimer.Stop();
            _pollingTimer.Tick -= OnPollingTimer;
        }
        _pollingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _pollingTimer.Tick += OnPollingTimer;
        _pollingTimer.Start();
        // 这里不再写死"轮询 tempArenaInfo.json"：当前客户端根本不产生那个文件，
        // 真正的开局信号是探针的 live_<tag>.json（详见 GameFileMonitor 顶部说明）。
        AppendRunLog("✓ 对局自动检测已启动（500ms 轮询：探针 live_<tag>.json 为主信号，" +
                     "tempArenaInfo.json 为兼容兜底）");
    }

    private void OnPollingTimer(object? sender, EventArgs e)
    {
        // 刷新模组数据放在最前面：它只是只读文件 + 内存缓存，很轻，
        // 而且自动分析要靠它产出的花名册（等 HasRoster 为真才能分析）。
        _modDataMonitor?.CheckNow();
        PumpPendingAutoAnalysis();

        // 这里**不能**因为"上一轮分析还在跑"就直接 return：
        // 一次分析如果卡在 HTTP 超时（HttpClient 最长 10 分钟），这 10 分钟内
        // 连"有没有开新对局"都不检测 → 下一局漏检、不分析、不出生点简报。
        // 是否允许真正发起分析，由 PumpPendingAutoAnalysis / RunAutoAnalysisAsync 内部判断。
        try
        {
            // 信号源判定、20 分钟新鲜度、时间戳/tag 去重全部收敛到 GameFileMonitor 内部：
            // 以前这些逻辑散在 UI 层，换个数据源就得重写一遍去重，极易漏。
            var signal = _fileMonitor.DetectBattleStart(_settings.GamePath);
            if (signal == null) return;

            if (signal.IsPostBattle)
            {
                // 回放是"对局结束"才落盘的（实测创建时间 = 结束时刻），
                // 所以只能当复盘提示，绝不能拿去当开局阵容 —— 那是上一局的 18 个人。
                if (_pendingPostBattleNotice != signal.SourceFile)
                {
                    _pendingPostBattleNotice = signal.SourceFile;
                    AppendRunLog($"🏁 本局已结束（信号源：{signal.Describe()}，{signal.Timestamp:HH:mm:ss}）" +
                                 "——回放已落盘，可用于复盘/出生点知识库累积");
                }
                return;
            }

            var result = signal.Detection;
            if (result == null || !result.Success) return;

            // 把"凭什么判定是新对局"写进运行日志：以后这条链路再坏，一眼能看出是哪个源、哪个时间戳
            AppendRunLog($"🔍 对局信号：{signal.Describe()}｜判定依据：{signal.Reason}");
            ApplyLineupDetection(result);
        }
        catch (Exception ex)
        {
            AppLog.Warn("自动检测异常: " + ex.Message);
        }
    }

    /// <summary>上一次已提示过"对局结束"的回放文件，避免同一份回放重复提示。</summary>
    private string _pendingPostBattleNotice = "";

    // ---------------------------------------------------------------- 事件引擎驱动

    private DispatcherTimer? _eventTimer;

    /// <summary>
    /// 启动战斗事件引擎：每 1.5 秒取一次模组快照，本地判定"有没有值得说的事"。
    /// 有事件 → 直接推气泡（事实部分）；同时把事件交给 AI 补一句战术含义。
    /// </summary>
    private void StartEventEngine()
    {
        if (_eventTimer?.IsEnabled == true) return;
        _eventTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _eventTimer.Tick += (_, _) =>
        {
            try
            {
                // 探针数据每 tick 刷新（内部有 800ms 节流，重复调用无害）。
                // 放在最前面：即使旧模组完全没数据，探针也可能有。
                try { _probe.Refresh(_settings.GamePath); }
                catch (Exception ex) { AppLog.Warn("探针刷新失败: " + ex.Message); }

                bool modInBattle = _modDataMonitor?.InBattle ?? false;
                bool probeLive = _probe.HasLiveData;

                // 收益采集不能依赖"对局中仍有实时数据"：结算文件通常与 live 停止更新同时出现。
                TickRevenueCollection();
                try
                {
                    var statsTag = _probe.BattleTag;
                    if (!string.IsNullOrEmpty(statsTag) && statsTag != _revenueFlushedTag)
                    {
                        var dir = _probe.ProbeDir;
                        if (dir != null && File.Exists(Path.Combine(dir, $"stats_{statsTag}.json")))
                        {
                            FlushRevenue();
                            _revenueFlushedTag = statsTag;
                        }
                    }
                }
                catch { }

                if (!modInBattle && !probeLive)
                {
                    RefreshLiveStatusLine();
                    return;
                }

                // ---- 我已阵亡：停止自动分析与战术播报 ----
                //
                // 为什么必须停：人死了之后客户端进入观战，探针照样在更新别人的数据，
                // 旧逻辑于是继续弹"敌舰被点亮""优先目标"这类**对活人有用、对尸体没用**的提示，
                // 还会继续调 AI 花额度。用户实测就遇到"我都死了它还在分析"。
                // 手动分析仍然允许（复盘用），只是不再自动打扰。
                bool meDead = probeLive && _probe.Me is { IsAlive: false };
                if (meDead != _meDeadNoticeShown)
                {
                    _meDeadNoticeShown = meDead;
                    AppendRunLog(meDead
                        ? "☠ 我已阵亡，已暂停自动分析（仍可手动点「立即分析」做复盘）"
                        : "✓ 重新进入战斗，自动分析已恢复");
                }

                // 事件提示可单独关闭，但采样定时器仍要跑（航母建议复用）
                if (_settings.EnableBattleEvents && !meDead)
                {
                    // 旧模组事件（有数据时才跑）
                    if (modInBattle)
                    {
                        var evs = _events.Evaluate(_modDataMonitor!, DateTime.Now);
                        foreach (var ev in evs) DispatchBattleEvent(ev);
                    }
                    // 探针驱动的新事件：点亮 / 残血 / 我在掉血
                    foreach (var ev in EvaluateProbeEvents(DateTime.Now)) DispatchBattleEvent(ev);
                }

                // 航母专享：按敌方防空强弱给出攻击顺序建议（内部自带 15 秒节流）
                if (!meDead) RefreshCarrierAdviceIfNeeded();

                // 小地图区域为空时补做一次自动定位。
                //
                // 为什么不能只在"检测到新对局"时做：区域可能是中途被清空/被改错的
                // （比如用户手动重置、或之前存了错的值），那一整局叠加层就整个哑掉。
                // 这里在对局中兜底：只要为空、且有实时数据，就每 20 秒尝试一次，
                // 成功后立刻写盘，下一拍 SyncShipMarkers 就能画出来。
                if (_settings.MinimapRegion.IsEmpty && _probe.HasLiveData
                    && (DateTime.Now - _lastMinimapRetry).TotalSeconds > 20)
                {
                    _lastMinimapRetry = DateTime.Now;
                    try
                    {
                        var hwndMm = GameInputHelper.FindGameWindow();
                        var foundMm = Services.MinimapAutoLocator.Locate(hwndMm);
                        if (foundMm.Success)
                        {
                            _settings.MinimapRegion = foundMm.Region;
                            _settings.MinimapAnchorWindow = GameInputHelper.GetWindowScreenRect(hwndMm);
                            SettingsStore.Save(_settings);
                            AppendRunLog("🖼 对局中补定位小地图成功（" + foundMm.Message + "）");
                        }
                        else
                        {
                            AppLog.Info("对局中补定位小地图失败：" + foundMm.Message);
                        }
                    }
                    catch (Exception exMm)
                    {
                        AppLog.Warn("补定位小地图异常: " + exMm.Message);
                    }
                }

                // 叠加层：把我方/敌方位置画到小地图上（用归一化坐标，不需要标定）
                SyncShipMarkers();

                // 战力面板：把"当前还活着的敌舰"喂给 Presenter（只做存活过滤与人数，
                // 战绩由 ApplyStats 的缓存按名字补全，所以这里 HasStats 留 false）
                FeedPowerPanel();

                // 跨山射击参考：弹道 + 陆地掩码（需求 2）。内部自带 5 秒节流。
                UpdateCrossMountainAdvice();

                // 收益估算（需求 14）：每拍刷新浮窗，开一炮就能看到"值多少"
                UpdateEconomy();

                // 内存差分实验（研究用）：探针落新事件时，自动记录"哪些内存页变了"
                try { _memLab?.Tick(_probe.ProbeDir, _probe.BattleTag); } catch { }

                // 收益边界检测已提前到"无实时数据也会执行"的位置；这里只保留状态行。

                // 实时状态行（血量 / 存活数 / 标定状态），让界面每 1.5 秒真的在动
                RefreshLiveStatusLine();

                // 内存看门狗：常驻程序如果长时间跑图/跑语音，内存涨到危险区要能查到
                CheckMemoryFootprint();
            }
            catch (Exception ex)
            {
                AppLog.Warn("事件引擎异常: " + ex.Message);
            }
        };
        _eventTimer.Start();
        AppendRunLog("✓ 战斗事件引擎已启动（1.5s 采样；数据源：探针实时数据 + 旧模组摘要）");
    }

    // ---------------------------------------------------------------- 探针驱动的事件

    private readonly Dictionary<long, bool> _lastVisible = new();
    /// <summary>每艘敌舰上次收到「被点亮」提示的时间（30 秒冷却，防可见状态抖动刷屏）。</summary>
    private readonly Dictionary<long, DateTime> _lastSpotNoticeAt = new();
    /// <summary>每艘敌舰从什么时候开始连续可见（要求持续 1.5 秒才算真点亮）。</summary>
    private readonly Dictionary<long, DateTime> _visibleSince = new();
    private readonly Dictionary<long, double> _lastHp = new();
    private DateTime _lastLowHpWarn = DateTime.MinValue;

    /// <summary>
    /// 点亮事件闸门：决定"这次点亮要不要真的问 AI"。
    /// 解决用户反馈的"灭点后重新点亮又分析占用大量资源"。
    /// </summary>
    private readonly SpotEventGate _spotGate = new();

    /// <summary>
    /// 点亮决策服务：组装数据包 → AI 结构化决策 → 解析展示。
    /// 懒创建 —— 字段初始化时 _settings 还没赋值，不能直接引用。
    /// </summary>
    private SpotDecisionService? _spotDecision;

    private SpotDecisionService SpotDecision =>
        _spotDecision ??= new SpotDecisionService(AIAnalyzerFactory.CreateAsync, () => _settings);
    /// <summary>上一次是否已提示"我阵亡、暂停分析"，用于只在状态切换时提示一次。</summary>
    private bool _meDeadNoticeShown;
    /// <summary>上一次尝试补定位小地图的时间（20 秒节流）。</summary>
    private DateTime _lastMinimapRetry = DateTime.MinValue;

    // 跨山射击参考（需求 2）：每 5 秒对最近敌舰算一次，结论进日志 + AI 实时数据
    private DateTime _lastCrossAdviceAt = DateTime.MinValue;
    private string _crossAdviceText = "";
    private string _lastCrossVerdict = "";

    // 收益采集（需求 14）：一局一条 JSONL，攒够样本再拟合公式
    private string _revTag = "";
    private string _revShip = "";
    private string? _revMap;
    private DateTime _revStart;

    /// <summary>已经因为"结算数据出现"而落过盘的 tag（避免每拍重复写）。</summary>
    private string _revenueFlushedTag = "";

    /// <summary>
    /// 收益采集的"局边界"检测：探针 tag 变了 = 上一局结束 / 新一局开始。
    /// 为什么用 tag 而不是 onBattleEnd：这个版本 onBattleStatsReceived 没触发过，
    /// tag 变化是更可靠的边界（对局退出时探针会换 tag）。
    /// </summary>
    private void TickRevenueCollection()
    {
        try
        {
            var tag = _probe.BattleTag;
            if (string.IsNullOrEmpty(tag) || tag == _revTag) return;

            if (_revTag.Length > 0) FlushRevenue();

            _revTag = tag!;
            _revShip = _probe.Me?.ShipName ?? "";
            _revMap = _lastDetection?.MapName;
            _revStart = DateTime.Now;
        }
        catch (Exception ex)
        {
            AppLog.Warn("收益采集 tick 失败: " + ex.Message);
        }
    }

    private void FlushRevenue()
    {
        if (_revTag.Length == 0) return;
        try
        {
            var ok = RevenueCollector.Collect(_probe.ProbeDir, _revTag, _revShip, _revMap,
                (DateTime.Now - _revStart).TotalSeconds, _probe.Me?.VehicleId ?? 0,
                // 探针 live 数据里没有地图名/战斗模式，用对局检测的结果补上；
                // 模式由 DescribeMode 统一归一（随机/排位/行动/大乱斗…），不传中文避免口径漂移。
                mode: null,
                battleType: _lastDetection?.BattleType,
                myTeamId: _probe.Me?.TeamId ?? 0,
                scenario: _lastDetection?.Scenario);
            if (ok) AppendRunLog($"💰 已采集本局收益数据（累计 {RevenueCollector.CountLines()} 局）");

            // ---- 需求 15：服务器制裁检测落库（2026-11-14 总装补线）----
            // 审计发现 RecordBattle 从未被调用 → 永远显示「样本不足」。
            // 这里用探针事件能算出来的指标落库：承伤（我/全队）、队内人数。
            // 开火数/命中数当前探针事件里区分不出「射击」与「命中」，
            // 传 0 让 RecordBattle 自己跳过命中指标（它会如实标注「样本不足」），
            // 等模组侧补了射击事件再把这两项接上。
            try
            {
                var meShip = _probe.Me;
                var myVid = meShip?.VehicleId ?? 0;
                double myTaken = 0, teamTaken = 0;
                var myTeam = meShip?.TeamId;
                foreach (var ev in _probe.RecentEvents)
                {
                    if (ev.Victim == myVid) myTaken += ev.Damage;
                    if (myTeam is int t)
                    {
                        var victim = _probe.Ships.FirstOrDefault(s => s.VehicleId == ev.Victim);
                        if (victim?.TeamId == t) teamTaken += ev.Damage;
                    }
                }
                int teamSize = Math.Max(1, _probe.Ships.Count(s => s.TeamId == myTeam && s.IsAlive));
                var sanction = Services.SanctionDetector.RecordBattle(
                    shots: 0, hits: 0,
                    avgDistanceKm: (meShip?.DistanceMeters ?? 0) / 1000.0,
                    myTeamPower: null, enemyTeamPower: null,
                    myTaken: myTaken, teamTaken: teamTaken, teamSize: teamSize);
                AppendRunLog($"🛡 制裁样本：{sanction.Message}");
            }
            catch (Exception ex)
            {
                AppLog.Warn("制裁检测落库失败: " + ex.Message);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("收益采集落盘失败: " + ex.Message);
        }
        _revTag = "";
    }

    /// <summary>
    /// 执行 AI 通过 toolCalls 请求的数据（需求 10.4「允许它自己选择要看的数据」）。
    ///
    /// 工具名已在 <see cref="AiToolProtocol"/> 里白名单校验；这里只负责"查真数据"，
    /// 每个工具返回**紧凑文本**（不做 JSON 嵌套），因为回灌给模型的是文字。
    /// 任何异常都转成一句可读错误返回，绝不让对话链路崩掉。
    /// </summary>
    public string ExecuteAiTool(string name)
    {
        try
        {
            var me = _probe.Me;
            switch (name)
            {
                case "get_status":
                {
                    if (me == null) return "不在对局中（没有我方数据）。";
                    var cal = _probe.Calibration;
                    return $"我：{ProbeDataMonitor.PrettifyShip(me.ShipName) ?? me.Name}｜" +
                           $"血量 {(me.Health is double h ? $"{h:0}/{me.MaxHealth:0}" : "未知")}｜" +
                           $"存活 {(me.IsAlive ? "是" : "否")}｜" +
                           $"位置 {(me.MapX is null ? "未知" : "已标定")}｜" +
                           $"标定 {(cal == null ? "无" : $"{cal.Samples} 组样本")}";
                }
                case "get_enemies":
                {
                    var foes = _probe.EnemyShips.Where(s => s.IsAlive).ToList();
                    if (foes.Count == 0) return "当前没有存活的敌方舰船数据。";
                    var sb = new StringBuilder("敌舰（存活）：\n");
                    foreach (var f in foes.Take(12))
                    {
                        var label = ProbeDataMonitor.PrettifyShip(f.ShipName) ?? f.Name ?? "未知";
                        sb.AppendLine($"· {label}｜{f.Level} 级｜" +
                                      $"{(f.HealthPercent is double p ? $"{p:P0}" : "血未知")}｜" +
                                      $"{(f.DistanceMeters is double d ? $"{d / 1000:0.0}km" : "距未知")}｜" +
                                      $"{(f.HeadingDeg is double hd ? $"航向{hd:0}°" : "航向未知")}｜" +
                                      $"{(f.SpeedKnots is double v ? $"{v:0}节" : "航速未知")}｜" +
                                      $"{(f.Visible == true ? "已点亮" : "未点亮")}");
                    }
                    return sb.ToString().TrimEnd();
                }
                case "get_damage_sources":
                {
                    if (me == null) return "不在对局中。";
                    var bySource = _probe.RecentEvents
                        .Where(e => e.Damage > 0 && e.Victim == me.VehicleId && e.Shooter != 0)
                        .GroupBy(e => e.Shooter)
                        .Select(g => (Id: g.Key, Dmg: g.Sum(x => x.Damage)))
                        .OrderByDescending(x => x.Dmg)
                        .Take(6).ToList();
                    if (bySource.Count == 0) return "本局暂时没有任何「打我」的伤害记录。";
                    var sb = new StringBuilder("正在打我（累计）：\n");
                    foreach (var (id, dmg) in bySource)
                    {
                        var who = _probe.Ships.FirstOrDefault(s => s.VehicleId == id);
                        var label = who == null ? id.ToString()
                            : (ProbeDataMonitor.PrettifyShip(who.ShipName) ?? who.Name ?? id.ToString());
                        sb.AppendLine($"· {label}：{dmg:0}");
                    }
                    return sb.ToString().TrimEnd();
                }
                case "get_priority":
                {
                    if (me == null) return "不在对局中。";
                    double rangeKm = GunDataService.GetRangeMeters(me.ShipName, null) / 1000.0;
                    var ranked = PriorityTargetScorer.Rank(_probe.Ships, me.TeamId, me.VehicleId,
                        _probe.RecentEvents, rangeKm);
                    return ranked.Count == 0 ? "没有可评估的敌方目标。"
                        : PriorityTargetScorer.Describe(ranked, top: 4);
                }
                case "get_cross_mountain":
                {
                    UpdateCrossMountainAdvice();
                    return string.IsNullOrWhiteSpace(_crossAdviceText)
                        ? "当前没有合适的跨山判定目标（可能没有已点亮敌舰）。"
                        : _crossAdviceText;
                }
                case "get_ship_info":
                {
                    if (me?.ShipName == null) return "未知我方战舰。";
                    var text = _database.BuildKnowledgeText(new[] { me.ShipName });
                    return string.IsNullOrWhiteSpace(text) ? "知识库未收录我方战舰。" : text.Trim();
                }
                case "get_ribbons":
                {
                    var dir = _probe.ProbeDir;
                    var tag = _probe.BattleTag;
                    if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(tag))
                        return "没有本局绶带数据。";
                    var path = System.IO.Path.Combine(dir, $"ribbons_{tag}.json");
                    if (!System.IO.File.Exists(path)) return "本局还没有绶带数据。";
                    return System.IO.File.ReadAllText(path);
                }
                case "get_economy":
                {
                    if (_economy == null) return "收益估算未启用（设置里打开「收益浮窗」）。";
                    var s = _economy.Snapshot;
                    return $"{s.Summary}｜最近一炮：{(string.IsNullOrWhiteSpace(s.LastShotNote) ? "无" : s.LastShotNote)}" +
                           "（系数为社区经验值，尚未用真实结算拟合）";
                }
                case "get_sanction":
                    return SanctionDetector.Describe();

                default:
                    return "（未实现的工具：" + name + "）";
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"执行 AI 工具 {name} 失败: {ex.Message}");
            return "工具执行失败：" + ex.Message;
        }
    }

    /// <summary>优先目标（需求 5）的加权结果文本，随实时数据一起喂给 AI。</summary>
    private string _priorityText = "";

    // 收益（需求 14）：实时估算 + 游戏内浮窗
    private EconomyTracker? _economy;
    private Views.EconomyOverlayWindow? _economyOverlay;

    // 内存差分实验（研究用）：事件驱动，找出"起火/进水/结算"对应的内存地址
    private MemoryDiffLab? _memLab;

    // 启动提示浮窗（需求 8）：点启动后立刻给可见反馈
    private Views.StartupToastWindow? _startupToast;

    // 开局读秒阶段的中央大卡片（需求：开局分析不要用气泡）
    private Views.CenterAnalysisCard? _centerCard;

    /// <summary>本局开始时刻（用来判断"开局读秒阶段"）。</summary>
    private DateTime _battleStartedAt = DateTime.MinValue;

    /// <summary>
    /// 从 AI 回复里剥掉 toolCalls JSON（用户反馈日志里出现"tool name / name"之类的裸 JSON）。
    /// 剥掉的调用执行一次并返回结果摘要，正文保留模型的自然语言部分。
    /// </summary>
    private string StripToolCalls(string? text, out string toolNote)
    {
        toolNote = "";
        if (string.IsNullOrWhiteSpace(text)) return text ?? "";
        var calls = Services.AI.AiToolProtocol.Parse(text);
        if (calls.Count == 0) return text.Trim();

        var sb = new System.Text.StringBuilder();
        foreach (var c in calls)
        {
            sb.Append(c.Name).Append('=').Append(ExecuteAiTool(c.Name)).Append("; ");
        }
        toolNote = "已取数：" + string.Join("、", calls.Select(c => c.Name));

        // 去掉 JSON 块（无代码块与有代码块两种），并把取数结果接到正文后面
        var cleaned = System.Text.RegularExpressions.Regex.Replace(
            text, "```(?:json)?\\s*[\\s\\S]*?```", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned,
            "\\{\\s*\"toolCalls\"[\\s\\S]*?\\}\\s*\\}?", "");
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned,
            "\\s*\\[\\s*\\{\\s*\"name\"[\\s\\S]*?\\]\\s*", " ");
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned,
            "\\s*\\[\\s*\\{[^\\]]{0,200}\\]\\s*", " ");
        cleaned = cleaned.Trim();
        return (cleaned + "\n\n【工具取数】" + sb).Trim();
    }
    /// <summary>上次的血量档位：0=健康 1=低于50% 2=低于25%。用边沿触发避免重复播报。</summary>
    private int _lastHpBand = 0;

    /// <summary>
    /// 用探针数据判定新事件。这些是旧模组根本做不到的：
    ///   · 敌舰**首次被点亮**（isShipVisible false→true）→ 立刻提醒"有人露头"
    ///   · 敌舰**残血**（≤30%）→ 提醒可以集火收人头
    ///   · **我自己**血量跌破 50%/25% → 生存预警
    /// 全部本地判定，零 AI 成本；AI 只在真正推送时被调用（且受 DispatchBattleEvent 节流）。
    /// </summary>
    /// <summary>
    /// 有效交战距离（公里）。
    ///
    /// 为什么需要它：以前只要敌舰被点亮就提示，哪怕它在 20 公里外根本打不到，
    /// 结果气泡一直在说"XX 被点亮"，全是噪音。
    /// 现在只提示**射程内**、或**即将进入射程**（1.15 倍）的目标。
    ///
    /// 目前拿不到每艘船的真实主炮射程（知识库里没有这项），先用 15km 这个
    /// 覆盖绝大多数 8~10 级战列/巡洋的保守值；探针配置里有 artillery 信息时优先用它。
    /// </summary>
    private double EffectiveEngagementRangeKm()
    {
        // 优先用真实主炮射程（客户端静态提取，1071 艘，覆盖 100%）
        try
        {
            var meNow = _probe.Me;
            if (meNow != null)
            {
                double realRange = GunDataService.GetRangeMeters(meNow.ShipName, null);
                if (realRange > 1000) return realRange / 1000.0;
            }
        }
        catch { }

        try
        {
            var cfg = _probe.Me?.Config;
            if (cfg != null)
            {
                // 探针的配置项里可能带射程（不同版本字段名不一，做包含匹配）
                foreach (var kv in cfg)
                {
                    if (!kv.Key.Contains("range", StringComparison.OrdinalIgnoreCase)) continue;
                    if (double.TryParse(kv.Value, out var m) && m > 3000 && m < 60000)
                        return m / 1000.0;
                }
            }
        }
        catch { }
        return 15.0;
    }

    private List<BattleEvent> EvaluateProbeEvents(DateTime now)
    {
        var list = new List<BattleEvent>();
        if (!_probe.HasLiveData) return list;

        var me = _probe.Me;
        int myTeam = me?.TeamId ?? 0;

        // 射程门槛：只提示射程内、或即将进入射程（1.15 倍）的目标。
        // 以前只要被点亮就提示，20 公里外的也算，气泡全是噪音。
        double rangeGate = EffectiveEngagementRangeKm() * 1.15 * 1000;

        // ---- 敌舰首次点亮 ----
        //
        // 【需求 1 改造】旧逻辑在这里直接产出一条 BattleEvent → DispatchBattleEvent
        // 本地直弹气泡，然后再异步问 AI "补一句"。结果是：
        //   · 弹不弹由本地规则决定，AI 只是装饰（用户明确要求"由 AI 决定"）
        //   · 灭点后重新点亮会重复消耗 AI 额度
        // 新逻辑：这里**只做"值不值得问 AI"的判定**（由 SpotEventGate 负责去重），
        // 真正的数据包组装、AI 决策、结构化解析全部交给 SpotDecisionService。
        //
        // 关闭「AI 决策点亮提示」时回退到旧行为（本地直弹，零 AI 消耗）。
        if (_settings.EnableSpotAiDecision)
        {
            SyncSpotGateSettings();
            foreach (var e in _probe.EnemyShips)
            {
                if (e.Visible is not bool vis) continue;

                // ---- 去抖：可见状态会抖（分线/遮挡/渲染延迟），必须连续可见 1.5 秒 ----
                if (vis)
                {
                    if (!_visibleSince.ContainsKey(e.VehicleId))
                        _visibleSince[e.VehicleId] = now;
                    else if ((now - _visibleSince[e.VehicleId]).TotalSeconds < 1.5)
                        continue;
                }
                else
                {
                    _visibleSince.Remove(e.VehicleId);
                }

                // ---- 闸门：首次点亮 / 沉默足够久后重新点亮 / 血量显著变化，才值得问 AI ----
                double hpPct = e.Health is double h && e.MaxHealth is > 0
                    ? h / e.MaxHealth.Value
                    : -1;
                if (!_spotGate.ShouldAsk(e.VehicleId, vis, hpPct, now, out var gateReason))
                {
                    if (gateReason.Length > 0)
                        AppLog.Info($"点亮闸门：{ProbeDataMonitor.PrettifyShip(e.ShipName) ?? e.Name} — {gateReason}");
                    continue;
                }

                AppLog.Info($"点亮闸门放行：{ProbeDataMonitor.PrettifyShip(e.ShipName) ?? e.Name} — {gateReason}");
                _ = RequestSpotDecisionAsync(e);
            }
        }
        else
        {
            // ---- 回退路径：旧的本地直弹（不消耗 AI）----
            foreach (var e in _probe.EnemyShips)
            {
                if (e.Visible is not bool vis) continue;
                bool prev = _lastVisible.TryGetValue(e.VehicleId, out var p) ? p : false;
                _lastVisible[e.VehicleId] = vis;
                if (!vis) { _visibleSince.Remove(e.VehicleId); continue; }
                if (!vis || prev) continue;

                if (e.DistanceMeters is double dVis && dVis > rangeGate) continue;
                if (!_visibleSince.ContainsKey(e.VehicleId))
                    _visibleSince[e.VehicleId] = now;
                else if ((now - _visibleSince[e.VehicleId]).TotalSeconds < 1.5)
                    continue;

                var label = ProbeDataMonitor.PrettifyShip(e.ShipName) ?? e.Name ?? "敌舰";
                var dist = e.DistanceMeters is > 0 ? $"，距我 {e.DistanceMeters.Value / 1000.0:0.0} 公里" : "";
                list.Add(new BattleEvent(
                    Kind: BattleEventKind.StatusChanged,
                    Priority: 62,
                    Title: "敌舰被点亮",
                    Detail: $"{label} 露头了{dist}",
                    Hint: "确认它是在推进还是只是被队友点亮；别为了打它把自己暴露给其他人"));
            }
        }

        // ---- 敌舰残血（可收人头）----
        foreach (var e in _probe.EnemyShips)
        {
            if (!e.IsAlive) continue;
            if (e.Health is not double hp || e.MaxHealth is not > 0) continue;
            double pct = hp / e.MaxHealth.Value;
            bool prevLow = _lastHp.TryGetValue(e.VehicleId, out var prev) && prev <= 0.3;
            _lastHp[e.VehicleId] = pct;
            if (pct <= 0.3 && !prevLow && e.Visible == true)
            {
                // 同一个射程门槛：残血但在射程外，提示也打不着
                if (e.DistanceMeters is double dLow && dLow > rangeGate) continue;

                var label = ProbeDataMonitor.PrettifyShip(e.ShipName) ?? e.Name ?? "敌舰";
                var dist = e.DistanceMeters is > 0 ? $"，距我 {e.DistanceMeters.Value / 1000.0:0.0} 公里" : "";
                list.Add(new BattleEvent(
                    Kind: BattleEventKind.FocusFire,
                    Priority: 72,
                    Title: "敌方残血",
                    Detail: $"{label} 只剩 {pct:P0} 血量{dist}",
                    Hint: "优先收掉它——少一个炮口比多打几千伤害更划算"));
            }
        }

        // ---- 我自己掉血 ----
        if (me?.Health is double myHp && me.MaxHealth is > 0)
        {
            double pct = myHp / me.MaxHealth.Value;
            // 分档边沿触发：只在"跨过某一档的那一次"提醒。
            // 旧写法是"跌破 50% 后每 90 秒重复一次"，且跌到 25% 时标题仍说"过半"。
            int band = pct <= 0.25 ? 2 : (pct <= 0.5 ? 1 : 0);
            if (band > _lastHpBand)
            {
                _lastHpBand = band;
                _lastLowHpWarn = now;
                var (title, hint) = band == 2
                    ? ("我的血量低于 25%", "立刻脱离交火、找掩体、交修理；这个血量被集火会瞬间没了")
                    : ("我的血量低于 50%", "找掩体、交修理、别再主动换血；留好撤退路线");
                list.Add(new BattleEvent(
                    Kind: BattleEventKind.TeamHpDrop,
                    Priority: band == 2 ? 90 : 80,
                    Title: title,
                    Detail: $"当前 {myHp:0}/{me.MaxHealth:0}（{pct:P0}）",
                    Hint: hint));
            }
            else if (band == 0)
            {
                _lastHpBand = 0;      // 回血/换船后复位，下一局也能正常触发
            }
        }

        return list;
    }

    // ---------------------------------------------------------------- 叠加层船位

    private DateTime _lastShipMarker = DateTime.MinValue;

    /// <summary>
    /// 把小地图上的船位画到叠加层。
    ///
    /// 这里**不需要世界坐标标定**：`mapPosition` 本身就是 0~1，而叠加层正好
    /// 覆盖在小地图矩形上，所以 mapX/mapY 直接乘宽高就是像素位置。
    /// （世界坐标只在需要"真实距离/方位"时才用，那才需要标定。）
    /// </summary>
    private void SyncShipMarkers()
    {
        if (!_settings.EnableRouteOverlay) return;
        if (!_probe.HasLiveData) return;
        // 运行中在设置页临时打开叠加层时 _routes 仍是 null：
        // 以前直接调用会每 1.5 秒抛一次 NullReferenceException（被外层 catch 吞掉，
        // 表现为"勾了开关但永远不出图"）。
        if (_routes == null) return;
        if ((DateTime.Now - _lastShipMarker).TotalSeconds < 1.5) return;
        _lastShipMarker = DateTime.Now;

        try
        {
            var me = _probe.Me;
            int myTeam = me?.TeamId ?? 0;
            var items = new List<(string Label, double MapX, double MapY, bool Enemy, bool Visible, bool Self)>();

            foreach (var s in _probe.Ships)
            {
                if (s.MapX is not double mx || s.MapY is not double my) continue;
                if (mx <= 0 || my <= 0 || mx >= 1 || my >= 1) continue;
                bool isMe = s.IsOwn;
                bool enemy = !isMe && s.TeamId != myTeam;
                if (!s.IsAlive && !isMe) continue;
                var label = isMe ? "我"
                    : (ProbeDataMonitor.PrettifyShip(s.ShipName) ?? s.Name ?? "");
                items.Add((label, mx, my, enemy, s.Visible == true, isMe));
            }
            if (items.Count == 0) return;

            _routes.ShowShips(items, _settings);
        }
        catch (Exception ex)
        {
            AppLog.Warn("叠加层船位绘制失败: " + ex.Message);
        }
    }

    /// <summary>把设置里的闸门参数同步到 <see cref="SpotEventGate"/>（用户可随时改）。</summary>
    private void SyncSpotGateSettings()
    {
        _spotGate.ReSpotSilenceSeconds = Math.Clamp(_settings.SpotReSpotSilenceSeconds, 5, 300);
        // 因材施教：网页逆向(会话制+风控)放大最小间隔；官方 API 按用户设置
        var spotIntensity = Services.AI.AiCallPolicy.For(_settings.AiProvider, _settings);
        _spotGate.MinGapSeconds = Math.Clamp(
            (int)(_settings.SpotDecisionMinGapSeconds * Services.AI.AiCallPolicy.SpotGapMultiplier(spotIntensity)),
            1, 300);
        _spotGate.MaxCallsPerBattle = Math.Clamp(_settings.SpotDecisionMaxPerBattle, 1, 60);
    }

    /// <summary>
    /// 点亮决策：组装数据包 → 发给 AI → 拿结构化 JSON → 按 action 决定弹不弹。
    ///
    /// 【为什么用"插话"而不是"新开一轮"】
    /// 需求 1.1 要求"采用插话发送"：AI 正在处理别的问题时，把点亮情报插进去，
    /// 让它参考新信息重新组织输出。本项目是单请求架构，做不到真正的 step 边界注入，
    /// 所以用 <see cref="PendingIntelQueue"/> 的 next-turn 语义：
    ///   · 如果此刻没有 AI 请求在跑 → 直接发起一次轻量决策请求（快，不打扰）
    ///   · 如果此刻有完整分析在跑 → 把情报入队，等那一轮结束后随下一轮带上
    /// 这既满足了"插话"的意图，又不会为了一个点亮取消掉正在跑的完整分析。
    /// </summary>
    private async Task RequestSpotDecisionAsync(ProbeDataMonitor.ProbeShip target)
    {
        try
        {
            var me = _probe.Me;
            string myShip = ProbeDataMonitor.PrettifyShip(me?.ShipName) ?? me?.Name ?? "未知";
            double myRangeKm = EffectiveEngagementRangeKm();

            // 其他战舰的简要数据（需求 1.1(d)）——排除自己这艘被点亮的。
            var others = _probe.Ships
                .Where(s => s.VehicleId != target.VehicleId && s.IsAlive)
                .ToList();

            // ---- 插话路径：完整分析正在跑 → 入队，不打断 ----
            if (_cts != null && !_cts.IsCancellationRequested)
            {
                var label = ProbeDataMonitor.PrettifyShip(target.ShipName) ?? target.Name ?? "敌舰";
                var dist = target.DistanceMeters is > 0 ? $"{target.DistanceMeters.Value / 1000.0:0.0}km" : "?km";
                _pendingIntel.EnqueueNextTurn("敌舰点亮",
                    $"{label} 被点亮，距我 {dist}" +
                    (myRangeKm > 0 ? $"，我方射程 {myRangeKm:0.0}km" : "") +
                    $"；请结合这条新情报修订当前结论。");
                AppendRunLog($"📌 插话入队：{label} 被点亮（{dist}）");
                return;
            }

            // ---- 直连路径：没有分析在跑 → 直接问 ----
            var decision = await SpotDecision.DecideAsync(target, others, myShip, myRangeKm)
                                             .ConfigureAwait(false);

            // ---- 降级路径：AI 不可用（结构化输出失败 / 调用异常）----
            //
            // 战术信息有强时效性，AI 挂了就回退到本地射程规则弹一条朴素提示，
            // 但要**明确告诉用户这是降级**，不能让用户以为这是 AI 的判断。
            if (decision.Degraded && _settings.SpotDecisionFallbackBubble)
            {
                var fb = SpotDecision.FallbackDecision(target, myRangeKm, decision.Error);
                if (fb.ShouldBubble)
                {
                    var d2 = Application.Current?.Dispatcher;
                    void ShowFb() => _bubbles.ShowInfo(fb.Title, fb.Body, "AI 不可用，按本地规则降级提示");
                    if (d2 != null)
                    {
                        if (d2.CheckAccess()) ShowFb();
                        else await d2.InvokeAsync(new Action(ShowFb));
                    }
                    AppendRunLog($"⚠ {fb.Title}｜{fb.Body}（降级）");
                    AppLog.Warn("点亮决策降级：" + decision.Error);
                    return;
                }
                AppLog.Warn($"点亮决策降级且不弹：{decision.Error}");
                return;
            }

            if (!decision.ShouldBubble)
            {
                // 需求 1.3(a)：意图为"不需要弹" → 不弹。
                // 但这条情报本身有价值 → 插话入队，供下一次完整分析参考。
                var label = ProbeDataMonitor.PrettifyShip(target.ShipName) ?? target.Name ?? "敌舰";
                var dist = target.DistanceMeters is > 0 ? $"{target.DistanceMeters.Value / 1000.0:0.0}km" : "?km";
                _pendingIntel.EnqueueNextTurn("敌舰点亮",
                    $"{label} 被点亮，距我 {dist}（AI 判断暂不打断，仅记录）。");
                AppLog.Info($"点亮决策：不弹。{decision.Reason}");
                return;
            }

            // 需求 1.3(b)：意图为"需要弹" → 解析内容并展示。
            var dispatcher = Application.Current?.Dispatcher;
            void Show() => _bubbles.ShowAdvice(decision.Title, decision.Body, decision.Reason, "AI 战术建议");
            if (dispatcher == null) return;
            if (dispatcher.CheckAccess()) Show();
            else await dispatcher.InvokeAsync(new Action(Show));

            AppendRunLog($"⚡ {decision.Title}｜{decision.Body}");
            AppLog.Info($"点亮决策：弹。{decision.Reason}");
        }
        catch (Exception ex)
        {
            AppLog.Warn("点亮决策流程异常: " + ex.Message);
        }
    }

    /// <summary>
    /// 把一条战斗事件推给用户：先立刻显示事实（零延迟），
    /// 再异步让 AI 补一句"该怎么办"（AI 回来后更新同一条气泡）。
    /// </summary>
    private void DispatchBattleEvent(BattleEvent ev)
    {
        if (ev.Priority >= 90)
            _bubbles.ShowCritical(ev.Title, ev.Detail, "正在分析对策…", SpeakText(ev));
        else if (ev.Priority >= 70)
            _bubbles.ShowImportant(ev.Title, ev.Detail, "正在分析对策…", SpeakText(ev));
        else
            _bubbles.ShowInfo(ev.Title, ev.Detail, "正在分析对策…");

        AppendRunLog($"⚡ {ev.Title}｜{ev.Detail}");

        // 节流：AI 战术请求不能跟着事件走，否则一波交火能打十几次 API。
        // 事实部分（上面）永远立刻显示，只有"AI 补一句"被限频。
        if (ev.Priority < 50) return;                                  // 低优先级不值得花 AI
        // 用设置里可调的间隔（下限 5 秒，避免调太小刷爆 API）
        // 战术补问同理：网页通道拉长间隔，避免连环请求触限流
        var askIntensity = Services.AI.AiCallPolicy.For(_settings.AiProvider, _settings);
        var gap = TimeSpan.FromSeconds(Math.Clamp(
            (int)(_settings.TacticalAskMinGapSeconds * Services.AI.AiCallPolicy.SpotGapMultiplier(askIntensity)), 5, 600));
        if (DateTime.Now - _lastTacticalAsk < gap) return;
        if (_cts != null && !_cts.IsCancellationRequested) return;      // 正在跑完整分析，别抢
        _lastTacticalAsk = DateTime.Now;

        // 异步让 AI 翻译成人话 + 补战术含义（不阻塞轮询）
        _ = Task.Run(async () =>
        {
            try
            {
                var hint = await AskAiForTacticalHintAsync(ev);
                if (!string.IsNullOrWhiteSpace(hint))
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                        _bubbles.ShowAdvice(ev.Title, ev.Detail, hint, "AI 战术建议")));
            }
            catch (Exception ex)
            {
                AppLog.Warn("AI 战术补充失败: " + ex.Message);
            }
        });
    }

    /// <summary>语音播报文本：只读事实，不读"正在分析"。</summary>
    private static string SpeakText(BattleEvent ev) => $"{ev.Title}。{ev.Detail}";

    /// <summary>
    /// 让 AI 针对一条已判定的事件给一句战术建议。
    /// 刻意不带图、不带知识库 —— 只要一句"该怎么办"，快且便宜。
    /// </summary>
    private async System.Threading.Tasks.Task<string> AskAiForTacticalHintAsync(BattleEvent ev)
    {
        if (_cts != null && !_cts.IsCancellationRequested) return "";
        try
        {
            var analyzer = await AIAnalyzerFactory.CreateAsync(_settings);
            var myShip = ResolveMyShip();
            // 把"当前态势"压缩成两三行塞进去：没有这些，AI 只能给通用废话
            // （比如"注意走位"），有了血量/人数/地图它才能说"你残血且少一艘，退到 5F"。
            var situation = BuildSituationOneLiner();
            var prompt =
                $"你是《战舰世界》战术助手。战斗中发生了一件事，请用一句中文（40字以内）给出最关键的应对动作，" +
                $"不要复述事件、不要客套、不要用「注意/建议」开头。\n" +
                $"事件：{ev.Title}——{ev.Detail}\n" +
                (string.IsNullOrEmpty(myShip) ? "" : $"我驾驶：{myShip}\n") +
                (string.IsNullOrEmpty(situation) ? "" : $"当前态势：{situation}\n") +
                $"只输出那一句应对动作。";

            var req = new BattleAnalysisRequest
            {
                MyShip = myShip,
                AllShips = "",
                SystemPrompt = "你是《战舰世界》资深战术助手，回答极其简洁。",
                // 复用对话上下文，让 AI 知道本局背景
                Conversation = _conversation,
                FollowUpQuestion = prompt,
            };
            // 用追问通道发一条纯文本（不带图）
            var r = await analyzer.AnalyzeAsync(req, CancellationToken.None);
            if (!r.Success) return "";
            var text = (r.Content ?? "").Trim();
            if (text.Length > 120) text = text[..120] + "…";
            return text;
        }
        catch (Exception ex)
        {
            AppLog.Warn("战术建议生成失败: " + ex.Message);
            return "";
        }
    }

    /// <summary>
    /// 把当前态势压成一句话（给"战术补一句"用）。
    /// 目的：让 AI 知道"我现在什么处境"，否则只能给通用废话。
    /// 只用权威数据（模组花名册），不推测。
    /// </summary>
    private string BuildSituationOneLiner()
    {
        var players = _modDataMonitor?.Players;
        if (players == null || players.Count == 0) return "";

        var me = players.FirstOrDefault(p => p.IsOwn);
        int myTeam = me?.TeamId ?? 0;
        var ally = players.Where(p => p.TeamId == myTeam).ToList();
        var foe = players.Where(p => p.TeamId != myTeam).ToList();

        var parts = new List<string>();
        if (me != null && me.MaxHealth > 0)
            parts.Add($"我{me.MaxHealth}血{(me.Alive ? "" : "（已阵亡）")}");
        parts.Add($"我方 {ally.Count(p => p.Alive)}/{ally.Count} 存活");
        parts.Add($"敌方 {foe.Count(p => p.Alive)}/{foe.Count} 存活");
        if (!string.IsNullOrEmpty(_currentBattleMode)) parts.Add(_currentBattleMode);
        if (!string.IsNullOrEmpty(_lastDetection?.MapName)) parts.Add(_lastDetection!.MapName!);

        return string.Join("，", parts);
    }

    private void ApplyLineupDetection(BattleDetectionResult detection)
    {
        var autoServer = GameFileMonitor.AutoDetectServer(_settings.GamePath);
        if (!string.IsNullOrEmpty(autoServer) && _settings.Server != autoServer)
        {
            _settings.Server = autoServer;
            SettingsStore.Save(_settings);
        }

        var newKey = detection.BattleStartTime;
        if (string.IsNullOrEmpty(newKey)) newKey = Guid.NewGuid().ToString();
        _currentBattleMode = detection.BattleType ?? "";
        _lastDetection = detection;

        if (_modDataMonitor != null)
        {
            _modDataMonitor.CurrentScenario = detection.Scenario ?? "";
            _modDataMonitor.CurrentMapName = detection.MapName ?? "";
        }

        bool newBattle = _currentBattleKey != newKey;
        if (newBattle)
        {
            _currentBattleKey = newKey;
            _conversation = null;
            _events.Reset();
            _events.BattleStart = DateTime.Now;
            _events.Duration = detection.Duration;

            // 新对局：重置战绩缓存 + 重建「玩家↔舰船↔阵营」配对
            _threatQueryAttempted = false;
            _playerThreatText = "";
            _playerShipPairs = BuildPlayerPairs(detection);
            _lastCarrierAdvice = DateTime.MinValue;
            _battleStartedAt = DateTime.Now;   // 判断"开局读秒阶段"用（中央大卡片 vs 气泡）

            // 战力面板：必须"先 OnNewBattle 再 ApplyStats"——StartBattle 内部会清空已灌入的战绩，
            // 顺序反了就永远是空面板。这里开局即建面板并重置名单。
            try { _powerPresenter?.OnNewBattle(_playerShipPairs); }
            catch (Exception exPower) { AppLog.Warn("战力面板开新局失败: " + exPower.Message); }

            // 收益估算：新对局清零（等级取我方舰船，口径暂无 → 用 203 兜底估弹药费）
            try { _economy?.Reset(_probe.Me?.Level ?? 8, 203); } catch { }

            // 战绩查询提前启动：以前它挂在"完整 AI 分析"链路里，
            // 一旦知识库没加载 / 没识别出自己舰船就提前 return，面板永远等不到 PR。
            _ = GetPlayerThreatTextAsync(CancellationToken.None);

            // 新对局：清掉自动航行的节流状态（否则开局 15 秒内不响应航点）
            Services.AutoPilotService.ResetThrottle();

            // 小地图没设过就自动检测一次（"全自动"路径）：
            // 用 PrintWindow 抓游戏画面找小地图边框，成功就存下来，省掉手动框选。
            // 失败不打扰用户，只在日志里留一行。
            if (_settings.MinimapRegion.IsEmpty)
            {
                try
                {
                    var hwndGame = GameInputHelper.FindGameWindow();
                    var found = Services.MinimapAutoLocator.Locate(hwndGame);
                    if (found.Success)
                    {
                        _settings.MinimapRegion = found.Region;
                        _settings.MinimapAnchorWindow = GameInputHelper.GetWindowScreenRect(hwndGame);
                        SettingsStore.Save(_settings);
                        AppendRunLog("🖼 小地图已自动定位（" + found.Message + "）");
                    }
                    else
                    {
                        AppLog.Info("小地图自动定位未成功：" + found.Message + "（可在设置里手动框选）");
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn("小地图自动定位异常: " + ex.Message);
                }
            }

            var ships = detection.Players.Count;
            var uniq = detection.Players.Select(p => p.ShipId).Distinct().Count();

            // 探针 live 里没有地图/模式/剧本（只有全员状态），这时 BattleType/MapName 是空的。
            // 以前直接拼出来就是"检测到新对局：｜｜18 名玩家"，看着像坏掉了。
            // 空值改成明确的"未知（探针信号不含）"，用户和 AI 都不会误读。
            var modeText = string.IsNullOrWhiteSpace(detection.BattleType)
                ? "模式未知（探针信号不含模式字段）"
                : detection.BattleType;
            var mapText = string.IsNullOrWhiteSpace(detection.MapName)
                ? "地图未知（探针信号不含地图字段）"
                : detection.MapName;
            AppendRunLog($"🎮 检测到新对局（信号源={detection.Source}）：{modeText}｜{mapText}｜" +
                         $"{ships} 名玩家｜{uniq} 种舰船");

            // 开局提示 ①：行动/剧情模式给出 AI 出生点知识库摘要（用户需求第 1 点）
            string spawnHint = "";
            if (!string.IsNullOrEmpty(detection.Scenario))
            {
                var brief = ScenarioSpawnKnowledge.Find(detection.Scenario, detection.MapName);
                if (brief != null)
                {
                    var waveInfo = brief.Waves.Count > 0
                        ? $"共 {brief.Waves.Count} 波，首波约 {brief.Waves[0].T:0} 秒后"
                        : $"共 {brief.SpawnList.Count} 个出生点";
                    spawnHint = $"AI 出生点知识库已加载（{brief.Runs.Count} 局样本）：{waveInfo}";
                    AppendRunLog($"📍 行动剧本 {detection.Scenario}：{spawnHint}");

                    // 把出生点画到叠加层上——玩家一眼就知道敌人从哪来
                    if (_settings.EnableRouteOverlay && _routes != null)
                    {
                        var spawns = brief.SpawnList
                            .Where(s => s.Team == 1)                    // 只画敌方（team==1）
                            .Select(s => (Label: ModPlayer.DescribeScenarioRole(s.Role ?? "") ?? "敌舰",
                                          X: s.X, Z: s.Z, IsEnemy: true))
                            .GroupBy(s => s.Label)
                            .Select(g => (g.Key, g.First().X, g.First().Z, true))
                            .ToList();
                        if (spawns.Count > 0)
                        {
                            _routes.ShowSpawns(spawns, detection.MapName, _settings);
                            AppendRunLog($"🗺 已在叠加层标出 {spawns.Count} 类敌方出生点");
                        }
                    }
                }
                else
                {
                    spawnHint = "此剧本暂无出生点数据（打一局后会自动累积）";
                    AppendRunLog($"📍 行动剧本 {detection.Scenario}：{spawnHint}");
                }
            }

            // 开局提示 ②：对局基本信息气泡
            if (_settings.ShowSpawnBriefingOnStart)
            {
                var title = string.IsNullOrWhiteSpace(detection.MapName)
                    ? "新对局开始"                                  // 探针信号拿不到地图，标题就别留空槽
                    : $"新对局开始｜{detection.MapName}";
                _bubbles.ShowInfo(title,
                    $"{modeText}｜{ships} 名玩家" +
                    (string.IsNullOrEmpty(detection.Weather) ? "" : $"｜{detection.Weather}"),
                    string.IsNullOrEmpty(spawnHint)
                        ? "开局先看清阵容与点位走向，别急着抢第一线。"
                        : spawnHint);
            }
        }

        if (!_settings.AutoDetectLineup) return;
        if (!_database.IsLoaded) return;   // 知识库没加载就没法构建参数，等加载完再说

        // 自动分析不能在这里直接触发：此刻 mod 的花名册往往还没落盘（players.json 每 2 秒才写一次），
        // 所以只挂一个"待分析"标记，由轮询在数据齐备后真正触发。
        if (newBattle)
        {
            _pendingAutoAnalysis = true;
            _autoAnalysisTries = 0;
        }
    }

    /// <summary>等待自动分析的标记（新对局时置位，数据齐备后消费）。</summary>
    private bool _pendingAutoAnalysis;

    /// <summary>AI 自动分析是否被用户关掉（插件管理页可开关）。</summary>
    private bool AutoAnalysisDisabled => _settings.EnableAutoAnalysis == false;

    /// <summary>已经等了多少个轮询周期（用于超时放弃，避免一直挂着）。</summary>
    private int _autoAnalysisTries;

    /// <summary>等待花名册落盘的最长轮询次数（500ms * 30 = 15 秒）。</summary>
    private const int AutoAnalysisMaxTries = 30;

    /// <summary>
    /// 轮询里调用：检查"待分析"标记，数据齐备就真正开跑。
    /// 之所以要等到 HasRoster，是因为 ResolveMyShip() 依赖花名册里的 isOwn 标记；
    /// 没有花名册就不知道我开的是哪艘船，分析出来也是错的。
    /// </summary>
    private void PumpPendingAutoAnalysis()
    {
        if (!_pendingAutoAnalysis) return;
        if (AutoAnalysisDisabled) { _pendingAutoAnalysis = false; return; }   // 用户关了自动分析
        if (_cts != null && !_cts.IsCancellationRequested) return;   // 上一轮还没跑完

        // 已阵亡就不自动分析了（手动仍可）
        if (_probe.HasLiveData && _probe.Me is { IsAlive: false })
        {
            _pendingAutoAnalysis = false;
            return;
        }

        // 以前这里只认旧模组的花名册（HasRoster），而旧模组早被模组包覆盖删除，
        // 于是"自动分析"永远等不到花名册、15 秒后静默跳过。
        // 现在探针有实时数据就算数据齐了 —— 花名册只是用来补阵容名字，不是必需。
        bool hasRoster = _modDataMonitor?.HasRoster == true || _probe.HasLiveData;
        if (!hasRoster)
        {
            _autoAnalysisTries++;
            if (_autoAnalysisTries >= AutoAnalysisMaxTries)
            {
                _pendingAutoAnalysis = false;
                AppendRunLog("⚠ 等待实时数据超时（15 秒）——探针模组可能未生效，自动分析已跳过");
            }
            return;
        }

        _pendingAutoAnalysis = false;
        _autoAnalysisTries = 0;
        _ = RunAutoAnalysisAsync();
    }

    /// <summary>
    /// 自动分析：数据齐了就发给 AI，不需要用户点按钮。
    /// 这是「分析功能自动化」的核心——把旧的三步流程变成全自动。
    /// </summary>
    private async System.Threading.Tasks.Task RunAutoAnalysisAsync()
    {
        if (_cts != null && !_cts.IsCancellationRequested) return;
        if (!_database.IsLoaded)
        {
            _bubbles.ShowWarning("无法分析", "战舰知识库未加载", "到「设置 → 主要设置」指定 wows_ships_data_*.json");
            return;
        }

        var myShip = ResolveMyShip();
        if (string.IsNullOrEmpty(myShip))
        {
            // 拿不到自己开的船：退一步，让用户手动选（这里只提示，不阻塞后续对局）
            _bubbles.ShowWarning("无法分析", "没识别出你驾驶的舰船", "模组花名册里没有 isOwn 标记，检查模组是否生效");
            AppendRunLog("⚠ 未识别出自己的舰船，自动分析跳过");
            return;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            // ---- 插话：本轮开始前先把积压的情报取出来带上 ----
            //
            // 这是 DSH 的 followup 语义在本项目的落地：
            // 点亮/制裁等实时情报在上一轮 AI 忙碌时入队，
            // 这一轮一开始就把它们作为「新增实时情报」塞进 prompt，
            // 让 AI 参考新信息重新组织结论，而不是丢掉。
            var carriedIntel = _pendingIntel.Drain();
            if (!string.IsNullOrWhiteSpace(carriedIntel))
            {
                AppLog.Info($"本轮分析携带 {carriedIntel.Split('\n').Length} 条插话情报。");
                AppendRunLog($"📌 携带 {carriedIntel.Split('\n').Length} 条新情报重新分析");
            }

            AppendRunLog($"🤖 正在分析本局（{myShip}）…");
            _bubbles.ShowThinking("分析本局局势…");
            SetResultPlaceholder("正在分析…");

            var names = BuildShipNames();
            // 网页通道(Lean)不附知识库：省 token、降延迟，也少一层被限流的风险
            var intensityForKb = Services.AI.AiCallPolicy.For(_settings.AiProvider, _settings);
            var kb = _settings.AttachKnowledgeBase && Services.AI.AiCallPolicy.IncludeKnowledgeBase(intensityForKb)
                ? _database.BuildKnowledgeText(names)
                : "";
            var live = BuildLiveDataText();
            var context = BuildBattleContextText();

            // 把插话情报并进实时数据段——它是"此刻新发生的事实"，
            // 放在这里比放在用户问题里更符合 AI 的阅读顺序。
            if (!string.IsNullOrWhiteSpace(carriedIntel))
            {
                live = (live ?? "") + "\n【本轮新增实时情报（请据此修订结论）】\n" + carriedIntel;
            }

            // 玩家战绩：首次分析前懒查询一次并缓存。
            // 这一步不能省 —— AI 需要"谁是真人、谁 PR 高"才能判断该先打谁；
            // 之前新界面把它丢了，AI 只能按舰船性能猜，威胁评估明显变弱。
            var threat = await GetPlayerThreatTextAsync(ct);

            var analyzer = await AIAnalyzerFactory.CreateAsync(_settings);
            var stream = new StringBuilder();

            // ---- 抓小地图（2026-10-31 修复：这里以前根本没抓，导致 AI 永远收不到图）----
            //
            // 症状："小地图截图也没能够成功发出去"。
            // 原因：新界面（ShellWindow）是实际的启动窗口（App.xaml StartupUri=Views/ShellWindow.xaml），
            // 但 RunAutoAnalysisAsync 构造 BattleAnalysisRequest 时**只填了文本字段**，
            // 既没设 ImageBase64/MinimapImage，也没调 CaptureMinimapAsync。
            // 于是 DeepSeekVisionAnalyzer 走到"没截图也要能分析"的降级分支（只发纯文本），
            // 上传链路一次都没跑过 —— 表现为"截图发不出去"，但日志里看不到任何上传错误。
            // 老界面 MainWindow.xaml.cs 是有截图的（EncodeToBase64(_minimapImage)），换界面时漏了。
            var minimapShot = await CaptureMinimapForAnalysisAsync(ct);
            var minimapBase64 = minimapShot != null
                ? ScreenCaptureService.EncodeToBase64(minimapShot)
                : "";

            var req = new BattleAnalysisRequest
            {
                MyShip = myShip,
                AllShips = string.Join("、", names),
                KnowledgeBaseText = kb,
                PlayerThreatText = threat,
                LiveBattleDataText = live,
                SystemPrompt = _settings.SystemPrompt,
                BattleMode = _currentBattleMode,
                LineupFromAutoDetect = true,
                Conversation = _conversation,
                // 把地图/天气/时长这些"已实现但没接入"的上下文真正塞进 prompt
                BattleContextText = context,
                // 小地图截图（视觉分析必需）
                MinimapImage = minimapShot,
                ImageBase64 = minimapBase64,
                OnStreamChunk = chunk =>
                {
                    stream.Append(chunk);
                    Dispatcher.BeginInvoke(new Action(() => AppendResultChunk(chunk)));
                },
            };
            AppLog.Info(minimapShot != null
                ? $"DeepSeek 分析输入：小地图截图已就绪（{minimapBase64.Length} 字节 base64）。"
                : "DeepSeek 分析输入：未取到小地图截图，本次为纯文本分析。");
            var r = await analyzer.AnalyzeAsync(req, ct);
            if (r.Success)
            {
                _conversation = new ConversationContext
                {
                    SystemPrompt = req.SystemPrompt,
                    KnowledgeBaseText = kb,
                    PlayerThreatText = threat,
                    DeepSeekSessionId = r.DeepSeekSessionId,
                    DeepSeekLastMessageId = r.DeepSeekLastMessageId,
                };
                _conversation.Messages.Add(new { role = "assistant", content = r.Content });

                FinalizeResult(r.Content);
                ShowFollowUp();
                BtnToggleDetail.Visibility = Visibility.Visible;

                // 气泡：长分析不再压成两行摘要（用户实测"内容不完整、根本看不全"）。
                // 完整正文进小艺面板（可滚动回看），气泡里给一段足够长、能读的正文。
                var brief = ExtractBrief(r.Content);
                var full = StripToolCalls(r.Content, out var toolNote);
                string bubbleBody;
                if (full.Length == 0) bubbleBody = brief.Body;
                else if (full.Length <= 900) bubbleBody = full;
                else bubbleBody = full[..900] + "\n…（完整内容见小艺面板）";

                try
                {
                    if (_chatPanel != null && _chatPanel.IsLoaded)
                        _chatPanel.AppendAssistantMessage(full);
                }
                catch { }

                // 开局读秒阶段（对局开始后 2 分钟内）→ 屏幕中央大卡片；战斗中 → 气泡
                if (DateTime.Now - _battleStartedAt < TimeSpan.FromMinutes(2))
                {
                    try
                    {
                        _centerCard ??= new CenterAnalysisCard();
                        _centerCard.ShowAnalysis(full);
                    }
                    catch (Exception exCard) { AppLog.Warn("中央分析卡失败: " + exCard.Message); }
                }

                _bubbles.ShowAdvice("本局分析完成", bubbleBody, brief.Title, $"来自 AI · {r.ProviderName}");
                TxtResultFooter.Text = $"完成 · {r.Elapsed.TotalSeconds:0.0}s · {r.ProviderName} · 命中 {names.Count} 艘";
                AppendRunLog($"✓ 分析完成（{r.Elapsed.TotalSeconds:0.0}s，{r.ProviderName}）");

                // AI 若给了路线 JSON，顺手画到叠加层上（解析失败静默跳过）
                TryShowRoutesFromAnalysis(r.Content);
            }
            else
            {
                SetResultError("❌ 分析失败：" + r.Error);
                _bubbles.ShowWarning("分析失败", r.Error ?? "未知错误", "检查设置里的 AI 凭证与网络");
                AppendRunLog("❌ 分析失败：" + r.Error);
            }
        }
        catch (OperationCanceledException)
        {
            AppendRunLog("· 分析已取消");
        }
        catch (Exception ex)
        {
            SetResultError("❌ 分析异常：" + ex.Message);
            AppendRunLog("❌ 分析异常：" + ex.Message);
        }
        finally
        {
            _cts = null;
        }
    }

    /// <summary>
    /// 本局元数据文本（地图/天气/时长/人数）。
    /// 这些字段 tempArenaInfo.json 一直都有，但旧代码只读了舰船列表就丢掉了，
    /// 导致 AI 只能靠小地图截图去"猜"地图和天气。
    /// </summary>
    private string BuildBattleContextText()
    {
        if (_lastDetection == null) return "";
        string baseText;
        try { baseText = _lastDetection.BuildContextText(); }
        catch { return ""; }

        // 个人战术画像（如果开启了注入且有学习结果）：
        // 让 AI 的建议贴合"我自己"的习惯，而不是泛泛而谈。
        // 画像由 Tools\learning_engine.py --apply 写到 stats\profile.json。
        try
        {
            if (_settings.LearnInjectProfile)
            {
                var profile = BuildPlayerProfileText();
                if (!string.IsNullOrWhiteSpace(profile))
                    baseText = baseText.TrimEnd() + Environment.NewLine + Environment.NewLine + profile;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("注入个人画像失败: " + ex.Message);
        }
        return baseText;
    }

    /// <summary>
    /// 读 stats\profile.json，压成一小段"我自己的规律"给 AI。
    /// 只取结论文本（conclusions[].text），不塞原始统计 —— 那些体积大且 AI 用不上。
    /// 文件不存在/格式变化都静默降级为空。
    /// </summary>
    private string BuildPlayerProfileText()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "stats", "profile.json");
            if (!File.Exists(path))
            {
                // 开发期：往上一级找工程根
                var dev = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "stats", "profile.json"));
                if (File.Exists(dev)) path = dev;
                else return "";
            }

            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path)) as System.Text.Json.Nodes.JsonObject;
            if (node == null) return "";

            var items = new List<string>();
            if (node["conclusions"] is System.Text.Json.Nodes.JsonArray arr)
            {
                foreach (var c in arr)
                {
                    var t = c?["text"]?.GetValue<string>();
                    if (string.IsNullOrWhiteSpace(t)) continue;
                    items.Add("· " + t!.Trim());
                    if (items.Count >= 8) break;      // 控制在 8 条内，避免挤占上下文
                }
            }
            if (items.Count == 0) return "";

            var sb = new StringBuilder();
            sb.AppendLine("【我的历史规律（来自本人回放统计，仅供你贴合我的习惯，不要在回答里罗列）】");
            foreach (var it in items) sb.AppendLine(it);
            return sb.ToString().TrimEnd();
        }
        catch (Exception ex)
        {
            AppLog.Warn("读取个人画像失败: " + ex.Message);
            return "";
        }
    }

    // ================================================================ 分析结果区

    /// <summary>最近一次对局检测结果（保留用于地图/天气/时长上下文）。</summary>
    private BattleDetectionResult? _lastDetection;

    private string _briefText = "";
    private string _detailText = "";
    private bool _showDetail;
    private readonly StringBuilder _resultBuffer = new();

    private void SetResultPlaceholder(string text)
    {
        _resultBuffer.Clear();
        _briefText = "";
        _detailText = "";
        TxtResult.Document.Blocks.Clear();
        TxtResult.Document.Blocks.Add(new Paragraph(new Run(text)
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0x5D, 0x65, 0x75)),
            FontSize = 11
        }));
        BtnToggleDetail.Visibility = Visibility.Collapsed;
        FollowUpPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>流式追加（保留 AI 的原始分段，最终再统一格式化一遍）。</summary>
    private void AppendResultChunk(string chunk)
    {
        _resultBuffer.Append(chunk);
        var doc = TxtResult.Document;
        var last = doc.Blocks.LastBlock as Paragraph;
        if (last == null)
        {
            last = new Paragraph();
            doc.Blocks.Add(last);
        }
        last.Inlines.Add(new Run(chunk) { Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD8, 0xE2)) });
        if (TxtResult.VerticalOffset >= TxtResult.ExtentHeight - TxtResult.ViewportHeight - 24)
            TxtResult.ScrollToEnd();
    }

    /// <summary>分析完成后统一格式化，并拆出"简略/详细"两份缓存。</summary>
    private void FinalizeResult(string content)
    {
        var raw = string.IsNullOrWhiteSpace(content) ? _resultBuffer.ToString() : content;
        SplitBriefDetail(raw);
        RenderResult(_showDetail ? _detailText : _briefText, fallbackToDetail: true);
    }

    private void SetResultError(string text)
    {
        _resultBuffer.Clear();
        TxtResult.Document.Blocks.Clear();
        TxtResult.Document.Blocks.Add(new Paragraph(new Run(text)
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0x71, 0x71)),
            FontSize = 12
        }));
        BtnToggleDetail.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 把 AI 输出拆成「简略」和「详细」。
    /// 约定：AI 被要求在详细内容前插一行 --- 作为分隔符（旧 MainWindow 也是这个约定）。
    /// 没有分隔符时全部当简略。
    /// </summary>
    private void SplitBriefDetail(string raw)
    {
        var text = raw.Trim();
        var sepIdx = text.IndexOf("\n---\n", StringComparison.Ordinal);
        if (sepIdx < 0) sepIdx = text.IndexOf("\n---\r\n", StringComparison.Ordinal);
        if (sepIdx < 0) sepIdx = text.IndexOf("---\n", StringComparison.Ordinal);

        if (sepIdx >= 0)
        {
            _briefText = text[..sepIdx].Trim();
            _detailText = text[(sepIdx + 3)..].TrimStart('\r', '\n', '-', ' ');
        }
        else
        {
            _briefText = text;
            _detailText = "";
        }
    }

    private void RenderResult(string text, bool fallbackToDetail = false)
    {
        if (string.IsNullOrWhiteSpace(text) && fallbackToDetail) text = _detailText;
        TxtResult.Document.Blocks.Clear();
        if (string.IsNullOrWhiteSpace(text)) return;

        // 轻量 Markdown 渲染：**加粗**、- 列表、1.【标题】、空行分段
        var paragraphs = text.Split(new[] { "\r\n\r\n", "\n\n" }, StringSplitOptions.RemoveEmptyEntries);
        foreach (var raw in paragraphs)
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0) continue;

            var p = new Paragraph { Margin = new Thickness(0, 2, 0, 6) };

            // 「1.【标题】」样式：用主色高亮，便于扫读
            var header = System.Text.RegularExpressions.Regex.Match(trimmed, @"^(\d+)\.【(.+?)】");
            if (header.Success)
            {
                p.Inlines.Add(new Run($"{header.Groups[1].Value}.【{header.Groups[2].Value}】")
                {
                    FontWeight = FontWeights.Bold,
                    FontSize = 13.5,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8))
                });
                var rest = trimmed[header.Length..].TrimStart('\r', '\n', ' ');
                if (rest.Length > 0)
                    p.Inlines.Add(new Run("\n" + rest) { Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD8, 0xE2)) });
                TxtResult.Document.Blocks.Add(p);
                continue;
            }

            // 列表项
            if (trimmed.StartsWith("- ") || trimmed.StartsWith("  - ") || trimmed.StartsWith("· "))
            {
                p.Inlines.Add(new Run("• " + System.Text.RegularExpressions.Regex.Replace(trimmed, @"^\s*[-·]\s*", ""))
                {
                    Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD8, 0xE2))
                });
                p.Margin = new Thickness(18, 1, 0, 3);
                TxtResult.Document.Blocks.Add(p);
                continue;
            }

            // **加粗** 分段渲染
            foreach (var part in System.Text.RegularExpressions.Regex.Split(trimmed, @"(\*\*.*?\*\*)"))
            {
                if (part.Length == 0) continue;
                if (part.StartsWith("**") && part.EndsWith("**") && part.Length > 4)
                    p.Inlines.Add(new Run(part[2..^2]) { FontWeight = FontWeights.Bold, Foreground = Brushes.White });
                else
                    p.Inlines.Add(new Run(part) { Foreground = new SolidColorBrush(Color.FromRgb(0xD4, 0xD8, 0xE2)) });
            }
            TxtResult.Document.Blocks.Add(p);
        }
    }

    private void ShowFollowUp() => FollowUpPanel.Visibility = Visibility.Visible;

    private void BtnToggleDetail_Click(object sender, RoutedEventArgs e)
    {
        _showDetail = !_showDetail;
        BtnToggleDetail.Content = _showDetail ? "简略" : "详细";
        RenderResult(_showDetail ? _detailText : _briefText, fallbackToDetail: true);
    }

    private void BtnCopyResult_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var range = new TextRange(TxtResult.Document.ContentStart, TxtResult.Document.ContentEnd);
            var text = range.Text.Trim();
            if (string.IsNullOrEmpty(text))
            {
                TxtResultFooter.Text = "暂无可复制的分析结果";
                return;
            }
            Clipboard.SetText(text);
            TxtResultFooter.Text = "已复制到剪贴板";
        }
        catch (Exception ex)
        {
            TxtResultFooter.Text = "复制失败：" + ex.Message;
        }
    }

    private void BtnReanalyze_Click(object sender, RoutedEventArgs e) => _ = RunAutoAnalysisAsync();

    private void TxtFollowUp_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && !Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            e.Handled = true;
            BtnFollowUp_Click(sender, e);
        }
    }

    /// <summary>
    /// 追问：在已有分析的基础上继续问。
    /// 走的是 FollowUpQuestion 通道，复用同一段对话上下文，AI 知道前面聊了什么。
    /// </summary>
    private async void BtnFollowUp_Click(object sender, RoutedEventArgs e)
    {
        var q = TxtFollowUp.Text.Trim();
        if (string.IsNullOrEmpty(q)) return;
        if (_conversation == null)
        {
            TxtResultFooter.Text = "请先完成一次分析，再追问";
            return;
        }
        if (_cts != null && !_cts.IsCancellationRequested)
        {
            TxtResultFooter.Text = "上一次请求还在进行中";
            return;
        }

        TxtFollowUp.Clear();
        BtnFollowUp.IsEnabled = false;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            // 在结果区末尾追加分隔线与提问，让对话可回溯
            AppendFollowUpHeader(q);

            var analyzer = await AIAnalyzerFactory.CreateAsync(_settings);
            var req = new BattleAnalysisRequest
            {
                FollowUpQuestion = q,
                Conversation = _conversation,
                MyShip = ResolveMyShip(),
                LiveBattleDataText = BuildLiveDataText(),
                OnStreamChunk = chunk => Dispatcher.BeginInvoke(new Action(() => AppendResultChunk(chunk))),
            };
            var r = await analyzer.AnalyzeAsync(req, ct);
            if (r.Success)
            {
                _conversation.Messages.Add(new { role = "user", content = q });
                _conversation.Messages.Add(new { role = "assistant", content = r.Content });
                if (!string.IsNullOrWhiteSpace(r.DeepSeekSessionId))
                    _conversation.DeepSeekSessionId = r.DeepSeekSessionId;
                _conversation.DeepSeekLastMessageId = r.DeepSeekLastMessageId;
                TxtResultFooter.Text = $"追问完成 · {r.ProviderName}";
            }
            else
            {
                AppendResultChunk($"\n（追问失败：{r.Error}）");
                TxtResultFooter.Text = "追问失败";
            }
        }
        catch (Exception ex)
        {
            AppendResultChunk($"\n（追问异常：{ex.Message}）");
        }
        finally
        {
            BtnFollowUp.IsEnabled = true;
            _cts = null;
            TxtResult.ScrollToEnd();
        }
    }

    private void AppendFollowUpHeader(string question)
    {
        var doc = TxtResult.Document;
        doc.Blocks.Add(new Paragraph(new Run($"── {DateTime.Now:HH:mm} ──")
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)),
            FontSize = 9.5
        })
        { Margin = new Thickness(0, 10, 0, 4) });
        doc.Blocks.Add(new Paragraph(new Run("💬 " + question)
        {
            Foreground = Brushes.White,
            FontWeight = FontWeights.Bold,
            FontSize = 12
        })
        { Margin = new Thickness(0, 2, 0, 4) });
        doc.Blocks.Add(new Paragraph(new Run("🤖 ")
        {
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8)),
            FontSize = 11
        })
        { Margin = new Thickness(0, 0, 0, 2) });
    }

    /// <summary>
    /// AI 若在回复里给了结构化路线 JSON，就画到小地图叠加层上。
    /// 解析失败静默跳过——路线是锦上添花，不能因为它让分析失败。
    /// </summary>
    private void TryShowRoutesFromAnalysis(string content)
    {
        try
        {
            if (!_settings.EnableRouteOverlay) return;
            var (routes, spawns) = RouteParser.Parse(content);
            if (routes.Count == 0 && spawns.Count == 0) return;
            _routes ??= new RouteOverlayController();
            _routes.Enabled = true;
            if (routes.Count > 0) _routes.ShowRoutes(routes, _lastDetection?.MapName, _settings);
            if (spawns.Count > 0) _routes.ShowSpawns(spawns, _lastDetection?.MapName, _settings);
            AppendRunLog($"🗺 路线已叠加到小地图（{routes.Count} 条路线 / {spawns.Count} 个标记）");

            // ---- AI 路线 → 真正的航点（以前只画线，船不会动）----
            //
            // 只取「建议路线」(kind=0) 的**终点**：AI 给的是世界坐标（米，与 map_sizes 同量纲），
            // 按 MinimapTransform 的同一套公式归一化后，交给 AutoPilotService 在小地图上点一下，
            // 之后由游戏自己的自动航行接管（只点一次，不持续注入按键）。
            //
            // 受 EnableAutoPilot 控制：这个开关的语义本来就是"允许程序点小地图设航点"，
            // 关掉它就不会有任何鼠标注入。
            if (_settings.EnableAutoPilot && routes.Count > 0)
            {
                var main = routes.FirstOrDefault(r => r.Kind == 0) ?? routes[0];
                if (main.Points.Count > 0)
                {
                    var (wx, wz) = main.Points[^1];
                    double space = MinimapTransform.GetSpaceSize(_lastDetection?.MapName);
                    if (space > 0)
                    {
                        double nx = wx / space + 0.5;
                        double ny = 0.5 - wz / space;
                        var (ok, msg) = Services.AutoPilotService.SetCourse(nx, ny, _settings);
                        AppendRunLog((ok ? "🧭 " : "🧭 航点未下发：") + msg +
                                     (ok ? $"（{main.Label}）" : ""));
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("路线叠加失败（已忽略）: " + ex.Message);
        }
    }

    /// <summary>
    /// 识别"我开的是哪艘船"。
    ///
    /// **两路数据都要试**：旧模组（ModDataMonitor）和探针（ProbeDataMonitor）。
    /// 之前只认旧模组 → 而旧模组已被模组包覆盖删除，基础模式还会强制关掉它，
    /// 结果 ResolveMyShip 永远返回空 → 自动分析直接跳过，功能"看似在、实际不工作"。
    /// </summary>
    private string ResolveMyShip()
    {
        // 1) 探针优先：它的 shipConfig.name 就是内部船名，且不依赖旧模组
        try
        {
            var me = _probe.Me;
            if (me != null)
            {
                var fromProbe = ProbeDataMonitor.PrettifyShip(me.ShipName);
                if (!string.IsNullOrWhiteSpace(fromProbe)) return fromProbe!;
                if (!string.IsNullOrWhiteSpace(me.Name)) return me.Name!;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("从探针识别自身舰船失败: " + ex.Message);
        }

        // 2) 旧模组兜底
        var own = _modDataMonitor?.Players.FirstOrDefault(p => p.IsOwn);
        if (own == null) return "";
        if (!string.IsNullOrEmpty(own.ShipInternal))
        {
            var pretty = PrettifyShip(own.ShipInternal);
            if (!string.IsNullOrEmpty(pretty)) return pretty;
        }
        return own.ShipGlobalId > 0 ? _database.GetShipDisplayName(own.ShipGlobalId) : "";
    }

    private static string PrettifyShip(string internalName)
    {
        // 同上：统一走 ShipNameResolver，避免出现"内部名/英文名"和游戏里中文名不一致
        if (string.IsNullOrWhiteSpace(internalName)) return "";
        return ShipNameResolver.Resolve(internalName, null, null);
    }

    private List<string> BuildShipNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var mine = ResolveMyShip();
        if (!string.IsNullOrEmpty(mine)) set.Add(mine);
        foreach (var p in _modDataMonitor?.Players ?? new List<ModPlayer>())
        {
            if (p.IsScenarioBot)
            {
                var pretty = PrettifyShip(p.ShipInternal);
                if (!string.IsNullOrEmpty(pretty)) set.Add(pretty);
                continue;
            }
            if (p.ShipGlobalId > 0)
            {
                var n = _database.GetShipDisplayName(p.ShipGlobalId);
                if (!n.StartsWith("未知")) set.Add(n);
            }
            else
            {
                var pretty = PrettifyShip(p.ShipInternal);
                if (!string.IsNullOrEmpty(pretty)) set.Add(pretty);
            }
        }
        return set.ToList();
    }

    /// <summary>
    /// 组装实时数据文本。顺序上**探针数据优先**：
    ///
    /// · 探针（ProbeDataMonitor）给的是实测真值：当前血量、是否点亮、朝向、
    ///   世界坐标（现场标定，误差 15~25 米）、实际配置。
    /// · 旧模组（ModDataMonitor）只有 maxHealth 和存活数，且那个模组已被
    ///   模组包覆盖删除，多数情况下是空的。
    ///
    /// 两者都拼上（而不是二选一），因为旧模组偶尔还能提供伤害归属，
    /// 且 AI 看到"两个来源"不会更糊涂——文本里有明确小标题。
    /// </summary>
    private string BuildLiveDataText()
    {
        var sb = new StringBuilder();

        // 1) 探针实时数据（首选）
        try
        {
            var probeText = _probe.GetLiveText();
            if (!string.IsNullOrWhiteSpace(probeText))
            {
                sb.AppendLine(probeText);
                sb.AppendLine();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("探针数据组装失败: " + ex.Message);
        }

        // 2) 旧模组摘要（兜底，多数时候为空）
        var mod = _modDataMonitor?.GetLiveSummary();
        if (!string.IsNullOrWhiteSpace(mod)) sb.Append(mod);

        // 敌方防空一览：AI 拿到这个才能判断"打谁不容易被防空打下来"。
        // 这些数据来自官方舰船库的 power.weaponry_anti_aircraft 评分，
        // 大部分船没有绝对射程/秒伤（源数据是 -1/null），所以如实标注"相对评级"。
        var aaText = BuildEnemyAntiAirText();
        if (!string.IsNullOrWhiteSpace(aaText))
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.Append(aaText);
        }

        // 3) 优先目标（需求 5：仇恨值加权，带分解得分便于复核）
        if (!string.IsNullOrWhiteSpace(_priorityText))
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.AppendLine(_priorityText);
        }

        // 4) 跨山射击参考（本地弹道 + 陆地掩码，非视觉；5 秒刷新一次）
        if (!string.IsNullOrWhiteSpace(_crossAdviceText))
        {
            if (sb.Length > 0) sb.AppendLine();
            sb.AppendLine("【跨山射击参考（本地计算：弹道解算 + 陆地掩码，未使用截图）】");
            sb.AppendLine(_crossAdviceText);
        }
        // 因材施教：网页通道只保留最关键的一段，官方 API 给全量
        return Services.AI.AiCallPolicy.Trim(sb.ToString(), Services.AI.AiCallPolicy.For(_settings.AiProvider, _settings));
    }

    /// <summary>
    /// 敌方舰船防空一览（给 AI 与航母建议共用）。
    /// 只列敌方存活舰，按防空评级从弱到强排——最该先打的目标排前面。
    /// </summary>
    private string BuildEnemyAntiAirText()
    {
        var players = _modDataMonitor?.Players;
        if (players == null || players.Count == 0) return "";

        var me = players.FirstOrDefault(p => p.IsOwn);
        int myTeam = me?.TeamId ?? 0;
        var foes = players.Where(p => p.TeamId != myTeam && p.Alive).ToList();
        if (foes.Count == 0) return "";

        var rows = new List<(string Label, AntiAirProfile? Aa)>();
        foreach (var f in foes)
        {
            var label = f.ShipGlobalId > 0
                ? _database.GetShipDisplayName(f.ShipGlobalId)
                : PrettifyShip(f.ShipInternal);
            if (string.IsNullOrEmpty(label)) label = f.Name;
            var aa = f.ShipGlobalId > 0 ? _database.GetAntiAir(f.ShipGlobalId) : null;
            rows.Add((label, aa));
        }

        // 按防空评级升序：弱的在前（航母优先打这些）
        rows = rows
            .OrderBy(r => r.Aa?.PowerScore ?? 0)
            .ThenBy(r => r.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sb = new StringBuilder();
        sb.AppendLine("- 敌方防空一览（按防空强弱升序，航母优先考虑前几个）：");
        foreach (var (label, aa) in rows.Take(14))
        {
            var desc = aa?.Describe() ?? "防空数据未知";
            sb.AppendLine($"  · {label}：{desc}");
        }
        return sb.ToString().TrimEnd();
    }

    // ---------------------------------------------------------------- 航母攻击建议

    /// <summary>上次刷新航母建议的时间（节流，避免每 1.5 秒重算+弹气泡）。</summary>
    private DateTime _lastCarrierAdvice = DateTime.MinValue;

    /// <summary>航母建议的刷新间隔。战况变化没那么快，15 秒足够。</summary>
    private static readonly TimeSpan CarrierAdviceGap = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 如果我开的是航母，算出"打谁最划算"并用气泡提示。
    ///
    /// 【已知数据限制（重要，别当成 bug）】
    /// 1. 我方中队血量/剩余架数：ModsAPI 被裁剪后拿不到。这里用一个**保守占位**
    ///    （满编 4 架、满血），它只影响"预计损失"的绝对百分比，不影响目标之间的排序。
    /// 2. 目标距离：运行时没有敌舰坐标，所以 DistanceKm 留 0。
    ///    AirStrikeAdvisor 的距离参数本来也不参与评分（评分用防空射程算暴露时间），
    ///    所以这不影响排序，只是 UI 上不显示距离。
    /// 3. 因此当前给出的核心价值是**排序**：哪艘船防空最弱、最值得先打。
    /// </summary>
    private void RefreshCarrierAdviceIfNeeded()
    {
        if (_modDataMonitor == null || !_modDataMonitor.InBattle) return;
        if (DateTime.Now - _lastCarrierAdvice < CarrierAdviceGap) return;

        try
        {
            var players = _modDataMonitor.Players;
            var me = players.FirstOrDefault(p => p.IsOwn);
            if (me == null) return;

            // 只对航母生效：非航母玩家看到"攻击建议"只会困惑
            var shipType = me.ShipGlobalId > 0 ? _database.GetShipType(me.ShipGlobalId) : "";
            var isCarrier = shipType.Contains("航母", StringComparison.Ordinal) ||
                            (me.ShipInternal?.Contains("_CV", StringComparison.OrdinalIgnoreCase) ?? false);
            if (!isCarrier) return;

            int myTeam = me.TeamId;
            var targets = new List<StrikeTarget>();
            foreach (var f in players.Where(p => p.TeamId != myTeam && p.Alive))
            {
                var label = f.ShipGlobalId > 0
                    ? _database.GetShipDisplayName(f.ShipGlobalId)
                    : PrettifyShip(f.ShipInternal);
                targets.Add(new StrikeTarget
                {
                    ShipId = f.ShipGlobalId,
                    Name = string.IsNullOrEmpty(label) ? f.Name : label,
                    AntiAir = f.ShipGlobalId > 0 ? _database.GetAntiAir(f.ShipGlobalId) : null,
                    // 没有实时血量比（mod 只给 maxHealth），按满血算最保守
                    HealthPercent = 1,
                    IsPriority = false,
                    DistanceKm = 0,
                });
            }
            if (targets.Count == 0) return;

            var squadron = new SquadronState
            {
                Name = "当前中队",
                PlanesTotal = 4,
                PlanesAlive = 4,
                HealthPercent = 1,
                AttackPower = 1,
            };
            var advices = AirStrikeAdvisor.Evaluate(squadron, targets, 3);
            if (advices.Count == 0) return;

            _lastCarrierAdvice = DateTime.Now;

            var best = advices[0];
            var detail = $"建议攻击：{best.Target.Name}（{best.Verdict}）";
            var hint = best.Reason;
            if (advices.Count > 1)
                hint += "\n备选：" + string.Join("、", advices.Skip(1).Select(a => a.Target.Name));

            _bubbles.ShowAdvice("航母攻击建议", detail, hint, "防空评级排序");
            AppendRunLog($"✈ 航母建议：{best.Target.Name} —— {best.Reason}");
        }
        catch (Exception ex)
        {
            AppLog.Warn("航母建议生成失败: " + ex.Message);
        }
    }

    /// <summary>从 AI 长文里抽出简短结论（气泡只显示 2~3 行）。</summary>
    private static (string Title, string Body) ExtractBrief(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) return ("", "");
        var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                           .Select(l => l.Trim())
                           .Where(l => l.Length > 0)
                           .ToList();
        var title = lines.FirstOrDefault(l => l.Contains("怎么玩")) ?? lines.FirstOrDefault() ?? "本局建议";
        title = title.Trim('*', '#', ' ', '【', '】', '1', '.', '2', '3', '4');
        var body = string.Join("\n", lines.Skip(1).Take(3));
        if (body.Length > 240) body = body[..240] + "…";
        return (title, body);
    }

    /// <summary>
    /// 从对局检测结果构建「玩家+舰船+阵营」配对，供战绩查询用。
    /// 舰船名优先用 tempArenaInfo 自带的，只有"纯等级"（如 "X"）或空值时才回退知识库 shipId 映射。
    /// </summary>
    private List<PlayerShipPair> BuildPlayerPairs(BattleDetectionResult detection)
    {
        var list = new List<PlayerShipPair>();
        foreach (var p in detection.Players)
        {
            var raw = (p.ShipRawName ?? "").Trim();
            string display;
            if (!string.IsNullOrWhiteSpace(raw) && !IsTierOnlyName(raw))
                display = raw;
            else if (_database.IsLoaded)
                display = _database.GetShipDisplayName(p.ShipId);
            else
                display = $"舰船({p.ShipId})";

            list.Add(new PlayerShipPair
            {
                Player = p.PlayerName,
                Ship = display,
                Relation = p.Relation,
                IsBot = p.IsBot,
            });
        }
        return list;
    }

    /// <summary>判断是否是纯罗马数字等级（tempArenaInfo 个别模式的 ship_name 只给等级）。</summary>
    private static bool IsTierOnlyName(string s)
        => s.Length <= 4 && s.All(c => c is 'I' or 'V' or 'X' or 'L' or 'C' or 'D' or 'M'
                                          or 'i' or 'v' or 'x');

    // ================================================================ 实时视觉分析

    /// <summary>实时视觉分析定时器（周期性截小地图送视觉模型）。</summary>
    private DispatcherTimer? _visionTimer;

    /// <summary>上一轮视觉分析的时间，用于节流与"别在刚分析完时再打一次"。</summary>
    private DateTime _lastVisionAnalysis = DateTime.MinValue;

    /// <summary>
    /// 启动实时视觉分析。目的：让 AI 真正"看到"战况。
    ///
    /// 【为什么用被动 GDI 抓屏，而不是 MinimapCaptureService】
    /// `MinimapCaptureService` 会模拟 Alt / +/- 按键（为了拿到更清晰的扩展信息），
    /// 那是在对局中动键鼠，每 90 秒来一次会干扰操作。
    /// 这里只需要"看一眼大概态势"，用 `ScreenCaptureService.CaptureRegion` 纯抓屏即可，零打扰。
    /// </summary>
    private void StartRealtimeVision()
    {
        if (!_settings.EnableRealtimeVision) return;
        if (_settings.MinimapRegion.IsEmpty)
        {
            AppendRunLog("⚠ 实时视觉分析未启动：还没框选小地图区域（设置 → 主要设置）");
            return;
        }
        if (_visionTimer?.IsEnabled == true) return;

        var intervalSec = Math.Clamp(_settings.RealtimeVisionIntervalSeconds, 30, 600);
        _visionTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(intervalSec) };
        _visionTimer.Tick += (_, _) =>
        {
            try
            {
                if (_modDataMonitor == null || !_modDataMonitor.InBattle) return;
                if (_cts != null && !_cts.IsCancellationRequested) return;   // 正在跑完整分析
                if (DateTime.Now - _lastVisionAnalysis < TimeSpan.FromSeconds(intervalSec - 5)) return;
                _lastVisionAnalysis = DateTime.Now;
                _ = RunRealtimeVisionAsync();
            }
            catch (Exception ex)
            {
                AppLog.Warn("实时视觉分析调度异常: " + ex.Message);
            }
        };
        _visionTimer.Start();
        AppendRunLog($"✓ 实时视觉分析已启动（每 {intervalSec} 秒截一次小地图给 AI）");
    }

    /// <summary>
    /// 为「分析本局」抓一张小地图（2026-10-31 新增）。
    ///
    /// 【为什么必须单独写一个方法】
    /// 实时视觉（<see cref="RunRealtimeVisionAsync"/>）走的是追问通道，它自己会截图；
    /// 而「分析本局」这条主链路以前压根不截图 —— 截图必须由调用方（这里）提供，
    /// 因为 <c>BattleAnalysisRequest.ImageBase64</c> 是调用方填的，Analyzer 只能被动接收。
    ///
    /// 【为什么不复用 CaptureMinimapAsync 的增强流程】
    /// 增强流程会模拟 Alt / "+" "-" 按键（为了拿小地图上的舰名血量叠加）。
    /// 实时视觉每 30~600 秒才跑一次且只在后台跑，干扰可接受；
    /// 但「分析本局」可能在对局中被用户手动触发，此时按下 Alt 会把游戏里的操作搞乱
    /// （按住 Alt 时热键匹配失效、鼠标状态变化），所以这里**只做纯抓屏**，
    /// 不碰任何按键。纯抓屏同样能让 AI 看到舰位与红绿点，够用。
    ///
    /// 抓不到时返回 null，由调用方走"纯文本分析"降级（不抛异常、不中断分析）。
    /// </summary>
    private async System.Threading.Tasks.Task<System.Windows.Media.Imaging.BitmapSource?> CaptureMinimapForAnalysisAsync(CancellationToken ct)
    {
        try
        {
            if (_settings.MinimapRegion.IsEmpty)
            {
                AppLog.Warn("小地图区域未设置，无法截图（到「设置 → 主要设置」框选小地图，或等待自动定位）。");
                return null;
            }

            // 区域按游戏窗口锚点换算（窗口移动/缩放后仍然截对位置）
            var hwnd = GameInputHelper.FindGameWindow();
            var currentWindow = GameInputHelper.GetWindowScreenRect(hwnd);
            var region = MinimapCaptureService.ResolveRegion(
                _settings.MinimapRegion, _settings.MinimapAnchorWindow, currentWindow);
            if (region.IsEmpty || region.Width < 20)
            {
                AppLog.Warn("小地图区域无效（换算后为空），跳过截图。");
                return null;
            }

            ct.ThrowIfCancellationRequested();

            // 游戏在后台时用 WGC 抓（不抢焦点、不截错画面）；在前台就纯抓屏。
            bool gameForeground = WindowCaptureService.IsForeground(hwnd);
            if (!gameForeground)
            {
                var bg = Services.WgcCaptureService.CaptureWindowRegion(hwnd, region, 3000, out var wgcErr);
                if (bg != null)
                {
                    AppLog.Info("分析用小地图截图：WGC 后台抓取成功。");
                    return bg;
                }
                AppLog.Warn($"分析用小地图截图：WGC 后台抓取失败（{wgcErr ?? "未知"}）。");
                return null;
            }

            // 前台：纯抓屏（不按 Alt / 不缩放，避免干扰玩家操作）
            var shot = ScreenCaptureService.CaptureRegion(region);
            if (shot == null)
            {
                AppLog.Warn("分析用小地图截图：纯抓屏返回空。");
                return null;
            }
            AppLog.Info("分析用小地图截图：前台纯抓屏成功。");
            return shot;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppLog.Warn("分析用小地图截图失败（已降级为纯文本分析）: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 抓小地图。默认走「放大到最大 + 按住 Alt」的增强流程，可按设置降级为纯抓屏。
    ///
    /// 完整流程（用户要求的那套）：
    ///   ① 连按「+」把小地图放到最大（拿到最高清晰度）
    ///   ② 按住 Alt —— 游戏会在小地图上叠加舰名/血量/航向
    ///   ③ 连拍多帧，取"最不空"的一帧（空白/黑屏会自动重试）
    ///   ④ 松开 Alt、按「-」缩回原状（异常路径也保证恢复，绝不卡在放大态）
    ///
    /// 这套逻辑在 <see cref="MinimapCaptureService"/> 里早已完整实现，
    /// 新界面此前为了"零打扰"改成了纯抓屏；现在按用户要求接回来。
    ///
    /// 注意：如果本程序窗口正好压在小地图上，会先临时隐藏——否则截到的是自己。
    /// </summary>
    private async System.Threading.Tasks.Task<System.Windows.Media.Imaging.BitmapSource?> CaptureMinimapAsync(Rect region)
    {
        // ---- 先确认抓到的是《战舰世界》，而不是屏幕上恰好摆在那儿的别的游戏 ----
        var hwnd = GameInputHelper.FindGameWindow();
        if (hwnd == IntPtr.Zero)
        {
            AppLog.Warn("抓图跳过：没找到《战舰世界》窗口（游戏未运行或还没进对局）");
            return null;
        }

        bool gameForeground = WindowCaptureService.IsForeground(hwnd);
        var title = WindowCaptureService.GetWindowTitle(hwnd);

        // ---- 游戏在后台：用窗口抓图，既不打扰前台，也不会截错游戏 ----
        //
        // 这是修「WoWS 挂后台时分析成了另一个游戏」的关键：
        // 旧的 CopyFromScreen 只能拿"屏幕那个位置现在显示什么"，前台是别的游戏就截错了。
        // PrintWindow 让 WoWS 自己渲染自己的客户区，与遮挡无关。
        if (!gameForeground)
        {
            // 首选 Windows Graphics Capture：系统合成层抓取，被遮挡也能拿到真实画面。
            // 实测 PrintWindow 对《战舰世界》返回失败（D3D11 交换链），GDI 这条路是死的。
            var bg = Services.WgcCaptureService.CaptureWindowRegion(hwnd, region, 3000, out var wgcErr);
            if (bg != null)
            {
                AppLog.Info($"后台抓图成功（WGC，目标窗口「{title}」，未激活游戏）");
                return bg;
            }

            // 再退一步试 GDI 窗口抓图（某些非 D3D 渲染的场景能用）
            var gdi = WindowCaptureService.CaptureWindowRegion(hwnd, region);
            if (gdi != null)
            {
                AppLog.Info($"后台抓图成功（GDI，目标窗口「{title}」）");
                return gdi;
            }

            // 都失败就**不能**退化成屏幕抓图 —— 那样一定截到前台别的程序
            AppLog.Warn($"后台抓图失败（WGC：{wgcErr ?? "未知"}），本轮跳过而不是截错画面");
            return null;
        }

        bool enhanced = _settings.MinimapHoldAlt || _settings.MinimapZoomToMax;
        if (!enhanced)
            return ScreenCaptureService.CaptureRegion(region);

        bool needHide = false;
        try
        {
            var selfRect = new Rect(Left, Top, Math.Max(1, ActualWidth), Math.Max(1, ActualHeight));
            needHide = IsVisible && selfRect.IntersectsWith(region);
        }
        catch { }

        if (needHide) { try { Hide(); } catch { } }
        try
        {
            var opt = new MinimapCaptureService.Options
            {
                HoldAlt = _settings.MinimapHoldAlt,
                ZoomToMax = _settings.MinimapZoomToMax,
                ZoomPresses = Math.Clamp(_settings.MinimapZoomPresses, 1, 24),
                AltSettleMs = Math.Clamp(_settings.MinimapAltSettleMs, 80, 800),
            };

            // ---- 抓图期间不要依赖全局热键 ----
            //
            // 这段（下面这行 await）内部会**主动按住 Alt** 去让小地图显示舰名/血量。
            // 而 RegisterHotKey 的匹配是"修饰键状态必须精确相等"：
            //   · 热键是 Ctrl+Alt+F9 时，Alt 已被我们按住，用户再按 Ctrl+F9 会变成
            //     Ctrl+Alt+F9 → 可能被误触发（自动驾驶被意外打开）；
            //   · 热键不带 Alt 时（例如以后加裸键预设），我们按住 Alt 就等于加了修饰键，
            //     WM_HOTKEY 根本不会投递 → 用户按键完全没反应。
            // 所以：这段时间内的用户操作一律走托盘菜单 / 界面按钮，别指望热键；
            // 抓图本身也只持续一两秒，不影响正常使用。
            // （ReleaseAlt 的落地位置在 MinimapCaptureService.CaptureOnce 的 finally，
            //   已做逐步容错 + ReleaseAll 兜底，异常路径也一定抬起 Alt。）
            var res = await System.Threading.Tasks.Task.Run(
                () => MinimapCaptureService.Capture(
                    _settings.MinimapRegion, _settings.MinimapAnchorWindow, opt));

            if (res?.Image != null)
            {
                var bits = new List<string>();
                if (res.UsedZoom) bits.Add("已放大");
                if (res.UsedAlt) bits.Add("按住Alt");
                if (!string.IsNullOrWhiteSpace(res.Warning)) bits.Add("⚠" + res.Warning);
                AppLog.Info("小地图抓取：" + (bits.Count > 0 ? string.Join("+", bits) : "普通抓屏"));
                return res.Image;
            }

            AppLog.Warn("小地图增强抓取未拿到图像，降级为纯抓屏");
            return ScreenCaptureService.CaptureRegion(region);
        }
        catch (Exception ex)
        {
            AppLog.Warn("小地图抓取异常（已降级为纯抓屏）: " + ex.Message);
            try { return ScreenCaptureService.CaptureRegion(region); }
            catch { return null; }
        }
        finally
        {
            if (needHide) { try { Show(); } catch { } }
        }
    }

    /// <summary>
    /// 截一张小地图 + 当前实时数据，让 AI 给两三句"现在该注意什么"。
    /// 走追问通道（不带完整四段格式），所以回答短、快。
    /// </summary>
    private async System.Threading.Tasks.Task RunRealtimeVisionAsync()
    {
        if (_cts != null && !_cts.IsCancellationRequested) return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            // 区域按窗口锚点换算（游戏窗口移动/缩放后仍然截对位置）
            var hwnd = GameInputHelper.FindGameWindow();
            var currentWindow = GameInputHelper.GetWindowScreenRect(hwnd);
            var region = MinimapCaptureService.ResolveRegion(
                _settings.MinimapRegion, _settings.MinimapAnchorWindow, currentWindow);
            if (region.IsEmpty || region.Width < 20)
            {
                AppLog.Warn("实时视觉分析：小地图区域无效，跳过本轮");
                return;
            }

            // 增强抓取：按「+」把小地图放到最大 → 按住 Alt 显示舰名/血量 → 连拍取最稳的一帧
            // → 自动按「-」缩回（异常路径也会缩回/松开，不会卡在放大状态）。
            // 这套逻辑在 MinimapCaptureService 里早就实现了，只是新界面之前为了"零打扰"
            // 改成了纯抓屏；现在按用户要求接回来，并保留"纯抓屏"作为可选降级。
            var shot = await CaptureMinimapAsync(region);
            if (shot == null) return;

            var base64 = ScreenCaptureService.EncodeToBase64(shot);
            var situation = BuildSituationOneLiner();
            var question =
                "这是当前对局的小地图截图（绿=我方，红=敌方，白箭头=我）。\n" +
                (string.IsNullOrEmpty(situation) ? "" : $"当前态势：{situation}\n") +
                "请用 2~3 句中文，只讲**现在最该注意的一件事**和对应的一个动作。" +
                "不要复述图中有什么，不要罗列建议清单，不要客套。";

            var analyzer = await AIAnalyzerFactory.CreateAsync(_settings);
            // 追问通道要求有 Conversation；没有就临时造一个空壳（Messages 为空也能发）
            var ctx = _conversation ?? new ConversationContext
            {
                SystemPrompt = "你是《战舰世界》战术助手，回答极简。"
            };
            var req = new BattleAnalysisRequest
            {
                MyShip = ResolveMyShip(),
                Conversation = ctx,
                FollowUpQuestion = question,
                ImageBase64 = base64,
                MinimapImage = shot,
                LiveBattleDataText = BuildLiveDataText(),
            };

            var r = await analyzer.AnalyzeAsync(req, ct);
            if (!r.Success || string.IsNullOrWhiteSpace(r.Content))
            {
                AppLog.Warn("实时视觉分析失败: " + (r.Error ?? "空回复"));
                return;
            }

            var text = r.Content.Trim();
            if (text.Length > 320) text = text[..320] + "…";
            _bubbles.ShowAdvice("实时战况", "AI 刚从当前小地图看到的：", text, "视觉分析");
            AppendRunLog("👁 实时视觉分析已更新气泡");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppLog.Warn("实时视觉分析异常: " + ex.Message);
        }
        finally
        {
            _cts = null;
        }
    }

    // ================================================================ 玩家战绩与战力面板

    /// <summary>本局玩家威胁清单（懒查询，一局只查一次）。</summary>
    private async System.Threading.Tasks.Task<string> GetPlayerThreatTextAsync(CancellationToken ct)
    {
        if (_threatQueryAttempted) return _playerThreatText;
        if (_playerShipPairs.Count == 0) return "";

        _threatQueryAttempted = true;
        try
        {
            AppendRunLog($"🔎 查询玩家战绩（{_playerShipPairs.Count} 人，{_settings.ApiBackend}）…");
            var progress = new Progress<string>(s => AppendRunLog("   " + s));
            var infos = await QueryPlayerStatsListAsync(progress, ct);
            _playerThreatText = BuildPlayerThreatText(infos);

            var hit = infos.Count(i => i.SearchHit == true);
            AppendRunLog($"✓ 战绩查询完成：命中 {hit}/{infos.Count}（真人有战绩）");

            // 战力面板：查询结果顺手刷新
            _powerPresenter?.ApplyStats(infos);
            return _playerThreatText;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // 战绩查询失败不该拦住分析 —— AI 少一份数据而已
            _playerThreatText = "";
            AppendRunLog("⚠ 战绩查询失败（已降级，不影响分析）：" + ex.Message);
            return "";
        }
    }

    /// <summary>按配置选择战绩后端（与旧 MainWindow 一致）。</summary>
    private async System.Threading.Tasks.Task<List<PlayerThreatInfo>> QueryPlayerStatsListAsync(
        IProgress<string>? progress, CancellationToken ct)
    {
        switch (_settings.ApiBackend)
        {
            case ApiBackend.WgPublic:
            case ApiBackend.WgPublicYuyuko:
                return await WgApiClient.AssessPlayersAsync(
                    _playerShipPairs, _settings.Server, _settings.WgApplicationId,
                    _settings.ApiBackend == ApiBackend.WgPublicYuyuko, progress, ct);
            case ApiBackend.Shinoaki:
            default:
                return await ShinoakiApiClient.AssessPlayersAsync(
                    _playerShipPairs, _settings.Server, progress, ct);
        }
    }

    /// <summary>
    /// 把结构化战绩拼成给 AI 的紧凑文本。
    /// 末尾那句"敌方统计结论"很关键：PVE/行动模式下 tempArenaInfo 不含敌方真人条目，
    /// 不明确写出来，AI 就会从"本局所有舰船"里凭空猜敌方玩家。
    /// </summary>
    private static string BuildPlayerThreatText(List<PlayerThreatInfo> infos)
    {
        if (infos.Count == 0) return "";
        var sb = new StringBuilder();
        sb.AppendLine("=== 玩家威胁评估（战绩 API 联网查询；玩家名与舰船名由游戏数据精确解析）===");
        sb.AppendLine("阵营：[自己] [队友] [敌方] —— 由游戏内部数据确定，100% 准确。");
        sb.AppendLine();
        foreach (var info in infos) sb.AppendLine(info.ToAiLine());

        var enemyCount = infos.Count(i => i.Relation == 2);
        var enemyReal = infos.Count(i => i.Relation == 2 && !i.IsBot && i.SearchHit == true);
        sb.AppendLine();
        if (enemyCount == 0)
            sb.AppendLine("【敌方统计结论】本局清单中没有[敌方]条目 → 本局没有敌方真人玩家" +
                          "（敌方全为 AI，或为行动/PVE 模式）。敌方威胁只按 AI 舰船参数评估，" +
                          "严禁编造敌方玩家、严禁从【本局所有舰船】猜测哪些是敌方。");
        else
            sb.AppendLine($"【敌方统计结论】本局敌方玩家共 {enemyCount} 名，其中疑似真人 {enemyReal} 名" +
                          "（战绩搜索命中）。威胁评估只能针对上述已列出的敌方条目，严禁新增清单外的敌方玩家。");
        return sb.ToString();
    }

    /// <summary>
    /// 按需创建 / 关闭战力对比悬浮窗（复用旧的 PowerOverlayWindow）。
    ///
    /// 以前这里只在 Start() 里 new 一次，且从不处理"运行中把开关关掉"，
    /// 于是插件页勾选/取消都要重启程序才生效（`SyncPowerOverlay` 本身也没人调用）。
    /// 现在：开→建，关→Dispose 置空，可在设置保存后热生效。
    /// </summary>
    private void SyncPowerOverlay()
    {
        if (_settings.EnablePowerOverlay)
        {
            if (_powerPresenter == null)
            {
                try { _powerPresenter = new Services.PowerOverlayPresenter(_settings); }
                catch (Exception ex) { AppLog.Warn("创建战力面板失败: " + ex.Message); }
            }
        }
        else if (_powerPresenter != null)
        {
            try { _powerPresenter.Dispose(); } catch { }
            _powerPresenter = null;
        }
        // （面板显隐由 Presenter 自己按「开局 90 秒读秒 / 按住 ALT」控制）
    }

    /// <summary>
    /// 每个事件 tick 把存活敌舰名单喂给战力面板。
    ///
    /// 为什么只传名字不传战绩：面板内部有 `_statsByKey` 缓存，
    /// `ApplyStats` 灌过一次后，Tick 只负责"谁还活着"，
    /// 未识别的名字（空名）必须过滤掉——否则 Presenter 会把它当成新敌人加进名单，
    /// 标题里的"共 N 人"就会被抬高。
    /// </summary>
    private void FeedPowerPanel()
    {
        var presenter = _powerPresenter;
        if (presenter == null) return;
        if (!_probe.HasLiveData) return;   // 没实时数据时传 null 语义=不动，避免把全员误判阵亡

        var alive = new List<Services.AliveEnemy>();
        foreach (var s in _probe.EnemyShips)
        {
            if (!s.IsAlive) continue;
            if (string.IsNullOrWhiteSpace(s.Name)) continue;
            alive.Add(new Services.AliveEnemy
            {
                Name = s.Name!,
                ShipName = ProbeDataMonitor.PrettifyShip(s.ShipName) ?? "",
                IsBot = s.IsBot,
            });
        }
        presenter.Tick(alive);
    }

    /// <summary>
    /// 收益浮窗的创建/关闭（需求 14）。放在游戏画面右上角，点击穿透，不抢焦点。
    /// </summary>
    private void SyncEconomyOverlay()
    {
        try
        {
            if (!_settings.EnableEconomyOverlay)
            {
                try { _economyOverlay?.Close(); } catch { }
                _economyOverlay = null;
                return;
            }

            if (_economyOverlay != null) { _economyOverlay.Show(); return; }

            _economy = _economy ?? new EconomyTracker(new EconomyCoefficients
            {
                CreditsPerDamage = _settings.EconomyCreditsPerDamage,
                ExpPerDamage = _settings.EconomyExpPerDamage,
            });

            _economyOverlay = new Views.EconomyOverlayWindow
            {
                Left = Math.Max(0, SystemParameters.WorkArea.Width - 250),
                Top = Math.Max(0, SystemParameters.WorkArea.Top + 70),
            };
            _economyOverlay.Show();
            AppendRunLog("💰 收益浮窗已开启（本局实时估算，系数未拟合）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("创建收益浮窗失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 每拍刷新收益估算。
    ///
    /// 【口径】全部来自探针已有的伤害事件：Shooter==我 → 造成伤害；Victim==我 → 承受伤害。
    /// 齐射数用"命中事件数"近似（探针没单独记开火轮次），所以弹药费偏低——
    /// 这是已知偏差，等 shell_*.json 的 shooter 字段接进来再校正。
    /// </summary>
    private void UpdateEconomy()
    {
        if (_economy == null) return;
        try
        {
            var me = _probe.Me;
            if (me == null) return;

            long dealt = 0, taken = 0;
            int hits = 0;
            foreach (var e in _probe.RecentEvents)
            {
                if (e.Damage <= 0) continue;
                if (e.Shooter == me.VehicleId) { dealt += (long)e.Damage; hits++; }
                if (e.Victim == me.VehicleId) taken += (long)e.Damage;
            }

            // 齐射数：数 shell_<tag>.json 里 shooter==我的行（开空炮也烧钱，不能只算命中）
            // 绶带：读 ribbons_<tag>.json 的 total（探针在 onGotRibbon 时累加写盘）
            int salvos = Services.RevenueCollector.CountMySalvos(_probe.ProbeDir, _probe.BattleTag, me.VehicleId);
            int ribbons = Services.RevenueCollector.ReadRibbonTotal(_probe.ProbeDir, _probe.BattleTag);
            if (salvos <= 0) salvos = hits;      // 探针还没写 shell 文件时退回命中数

            int aliveEnemies = _probe.EnemyShips.Count(s => s.IsAlive);
            _economy.Update(dealt, taken, salvos, ribbons, aliveEnemies);
            _economyOverlay?.Render(_economy.Snapshot, estimated: true);
        }
        catch (Exception ex)
        {
            AppLog.Warn("收益估算刷新失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 跨山射击参考（需求 2）：对"最近的可见敌舰"做一次弹道 + 陆地掩码判定。
    ///
    /// 为什么不弹气泡：这是"看一眼就有答案"的参考信息，每 5 秒弹一次必然刷屏。
    /// 结论写进运行日志（仅在变化时）与 AI 的实时数据，需要时由 AI 或玩家自己取。
    ///
    /// 判定链：GunDataService.SolveTrajectory（飞行时间/顶点/落角/落速）
    ///        + TerrainMaskService.SampleLine（连线穿了几段陆地）
    ///        → "可直射 / 可能可越顶 / 建议换位"
    /// </summary>
    private void UpdateCrossMountainAdvice()
    {
        if (!_settings.EnableCrossMountainAdvice) return;
        var now = DateTime.Now;
        if ((now - _lastCrossAdviceAt).TotalSeconds < 5) return;
        _lastCrossAdviceAt = now;

        try
        {
            var me = _probe.Me;
            if (me == null || !me.IsAlive) { _crossAdviceText = ""; return; }

            // ---- 优先目标打分（需求 5）：仇恨 0.35 起头的六维加权 ----
            double myRangeKm = GunDataService.GetRangeMeters(me.ShipName, null) / 1000.0;
            var ranked = PriorityTargetScorer.Rank(
                _probe.Ships, me.TeamId, me.VehicleId, _probe.RecentEvents, myRangeKm);
            _priorityText = PriorityTargetScorer.Describe(ranked);

            // 跨山判定用「打分第一」而不是「距离最近」：最近的那艘可能正在远离，没意义
            var target = ranked.Count > 0
                ? _probe.Ships.FirstOrDefault(s => s.VehicleId == ranked[0].VehicleId)
                : null;
            target ??= _probe.Ships
                .Where(s => s.IsAlive && s.TeamId != me.TeamId && s.DistanceMeters is > 0)
                .Where(s => s.Visible != false)
                .OrderBy(s => s.DistanceMeters)
                .FirstOrDefault();
            if (target == null) { _crossAdviceText = ""; return; }

            var advice = CrossMountainAdvisor.Evaluate(
                me.ShipName, "AP", target.DistanceMeters!.Value, _lastDetection?.MapName,
                me.MapX, me.MapY, target.MapX, target.MapY,
                _settings.IslandHeightMeters);

            var label = ProbeDataMonitor.PrettifyShip(target.ShipName) ?? target.Name ?? "敌舰";
            _crossAdviceText = $"【{label}】{advice.Verdict}\n{advice.Detail}";

            if (advice.Verdict != _lastCrossVerdict)
            {
                _lastCrossVerdict = advice.Verdict;
                AppendRunLog("⛰ " + label + "：" + advice.Verdict);
                AppLog.Info($"[跨山] {label}｜{advice.Verdict}｜" + advice.Detail.Replace("\n", " "));
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("跨山判定失败: " + ex.Message);
        }
    }

    // ================================================================ 语音

    private void InitVoiceControl()
    {
        try
        {
            // 用 SpeechEngineHost 统一封装：默认「sherpa 本地离线」，Windows 自带 SAPI 作兜底。
            // sherpa 起不来（模型没导入 / 原生库缺失 / 麦克风打不开）时自动降级到系统引擎，
            // 降级原因（含模型下载地址）会通过 StatusChanged 写进运行日志——不会静默失效。
            _voiceController = new Services.Speech.SpeechEngineHost(Dispatcher, _settings);
            _voiceController.CommandRecognized += HandleVoiceCommand;
            _voiceController.WakeWordDetected += HandleWakeWord;
            _voiceController.QuestionRecognized += HandleVoiceQuestion;
            _voiceController.StatusChanged += status =>
            {
                AppendRunLog("🎤 " + status);
                // 喊了唤醒词但整句没匹配到指令：必须给可见反馈。
                // 否则用户看到"唤醒了、说完啥也没发生"，会以为语音坏了。
                if (status != null && status.Contains("没听清", StringComparison.Ordinal))
                {
                    // 状态文案里的引擎前缀（"sherpa｜" / "SAPI｜"）不该念给用户看
                    string detail = status;
                    foreach (string prefix in new[] { "sherpa｜", "SAPI｜" })
                        detail = detail.Replace(prefix, "");
                    _bubbles.ShowWarning("没听清", detail,
                        "可以说：现在该往哪走 / 该打谁 / 谁最危险 / 还剩多少人 / 我要不要撤");
                }
            };
            _voiceController.Start();

            _voiceController.UpdateConfidenceThreshold(_settings.VoiceConfidenceThreshold);
            _voiceController.WakeWord = string.IsNullOrWhiteSpace(_settings.WakeWord)
                ? "小艺小艺" : _settings.WakeWord;

            AppendRunLog(_voiceController.IsRunning
                ? $"✓ 语音已启动（引擎：{_voiceController.Name}，唤醒词：{_voiceController.WakeWord}）"
                : $"⚠ 语音未启动：{_voiceController.StatusText}");
        }
        catch (Exception ex)
        {
            AppendRunLog("⚠ 语音启动失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 喊了唤醒词：立刻回一声「在」，让用户知道被听见了。
    /// 这一步很关键——没有回应，用户不知道是该继续说话还是重喊一遍。
    /// </summary>
    private void HandleWakeWord(string wakeText)
    {
        AppendRunLog($"🎤 唤醒：「{wakeText}」");
        VoiceSpeaker.SpeakAck();
        _bubbles.ShowInfo("在", "正在听你说话…",
            "随便说一句就行，比如「我现在该往哪走」「谁最危险」「还剩多少人」");

        // ---- 需求 7.2(a)：唤醒时弹出右侧对话小面板 ----
        ShowChatPanel();
        _chatPanel?.ShowVoiceListening();
    }

    /// <summary>
    /// 打开（或复用）小艺对话面板。
    /// 窗口关闭后不能复用（WPF Closed 窗口不可重开），所以关了就重建。
    /// </summary>
    private void ShowChatPanel()
    {
        try
        {
            if (_chatPanel != null && _chatPanel.IsLoaded && !_chatPanel.IsDismissed)
            {
                _chatPanel.SlideIn();
                return;
            }

            _chatPanel = new ChatPanelWindow();
            _chatPanel.VoicePauseRequested += () =>
            {
                // 需求 7.2(b)：用户点了输入框 → 临时关闭语音（防止把打字时的旁白也听进去）
                try
                {
                    _voiceController?.Stop();
                    AppendRunLog("🎤 对话面板请求暂停语音（键盘输入模式）");
                }
                catch { }
            };
            _chatPanel.VoiceResumeRequested += () =>
            {
                try
                {
                    _voiceController?.Start();
                    AppendRunLog("🎤 语音监听已恢复（对话面板）");
                }
                catch { }
            };
            _chatPanel.Closed += (_, _) => _chatPanel = null;
            _chatPanel.SlideIn();
        }
        catch (Exception ex)
        {
            AppLog.Warn("打开对话面板失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 唤醒后识别到的问题：走 AI 追问通道，结果同时用气泡显示 + 语音播报。
    /// 这是「语音召唤 AI」的完整闭环：喊 → 听 → 答 → 念。
    /// </summary>
    private async void HandleVoiceQuestion(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return;

        // ---- 回声抑制（2026-10-31 用户实测：喊完唤醒词，它自己的回答被当成问题发出去）----
        //
        // 成因：唤醒时我们 SpeakAck() 说"在"，这句话被麦克风收进去 → 识别成文本 →
        // 走 QuestionRecognized → 当成用户提问发给 AI。同理所有 TTS 播报都会回声。
        // 处理：播报中 + 播报结束后 1.2 秒内的识别结果一律丢弃；应答词也直接忽略。
        if (VoiceSpeaker.IsSpeaking ||
            (DateTime.UtcNow - VoiceSpeaker.LastSpeakEndUtc).TotalMilliseconds < 1200)
        {
            AppLog.Debug($"语音回声已忽略（TTS 播报中/刚结束）：「{question}」");
            return;
        }
        if (IsAckLikePhrase(question))
        {
            AppLog.Debug($"忽略应答词：「{question}」");
            return;
        }

        // ---- 「退下」：本地直判，不走 AI ----
        //
        // 误唤醒很常见（环境音/别人说话）。用户想的是"闭嘴、把窗口收了"，
        // 这时候再调一次 AI 不但慢，还会因为模型要理解"退下"而多花一次额度。
        // 所以放在最前面：命中就立刻关气泡 + 停播报 + 取消进行中的请求，然后返回。
        if (IsDismissPhrase(question))
        {
            DismissVoiceSession(question);
            return;
        }

        // ---- 自动驾驶口令（本地直判，不走 AI）----
        if (TryHandleAutoPilotPhrase(question)) return;

        AppendRunLog($"🎤 提问：{question}");
        _chatPanel?.AppendUserMessage(question);   // 面板打开时同步展示（形成连续对话）

        if (_cts != null && !_cts.IsCancellationRequested)
        {
            VoiceSpeaker.Speak("上一个问题还在处理，请稍等。");
            return;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            // ===== 新链路：先理解意图 → 再取真数据 → 最后组织回答 =====
            //
            // 旧链路是把问题直接丢给模型，模型只能读我们预先塞进去的一大段文本，
            // 拿不到"每艘敌舰的血量/距离/是否点亮"这些结构化数据，容易空泛甚至编造。
            // 新链路里模型只负责"听懂要做什么"，数值一律由软件从探针取，再决定要不要让模型润色。
            _bubbles.ShowThinking($"思考：{question}");

            var router = new Services.Voice.VoiceIntentRouter(() => _settings, _probe);
            var ans = await router.HandleAsync(question, ct);
            if (ct.IsCancellationRequested) return;

            // 需要"完整分析"（带截图）时转到既有流程
            if (ans.RequestFullAnalysis)
            {
                _bubbles.ShowInfo("开始完整分析", question, "正在截图并分析，稍等…");
                await RunAutoAnalysisAsync();
                return;
            }

            // ---- 组织展示：标题=结论，正文=可视觉化的数据行 ----
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(ans.Headline)) sb.AppendLine(ans.Headline);
            if (ans.Rows.Count > 0)
            {
                sb.AppendLine();
                foreach (var (label, value) in ans.Rows)
                    sb.AppendLine($"· {label}：{value}");
            }
            var body = sb.ToString().TrimEnd();
            if (body.Length > 700) body = body[..700] + "…";

            var title = ans.Kind switch
            {
                Services.Voice.VoiceIntentKind.Status => "我的状态",
                Services.Voice.VoiceIntentKind.Enemies => "敌舰分布",
                Services.Voice.VoiceIntentKind.Nearest => "最近的敌人",
                Services.Voice.VoiceIntentKind.Threat => "优先目标",
                Services.Voice.VoiceIntentKind.Team => "战局人数",
                Services.Voice.VoiceIntentKind.ShowMap => "地图标记",
                Services.Voice.VoiceIntentKind.Advice => "战术建议",
                _ => "回答",
            };

            var source = ans.FromAi ? "AI 判断" : "本地数据";
            _bubbles.ShowAdvice(title, question, body, source);
            _chatPanel?.AppendAssistantMessage($"【{title}】{body}");   // 面板同步展示答案

            // 小地图叠加层：把这次关注的船刷新一下（按需才刷，避免折腾）
            try
            {
                if (ans.Course is { } course && _probe.Me is { } me2
                    && me2.MapX is double cx && me2.MapY is double cy)
                {
                    // 把建议航线画到小地图上
                    _routes?.ShowCourse(cx, cy, course.Dx, course.Dy,
                        $"{course.Compass} {course.HeadingDeg:000}°", course.Risk, _settings);

                    // 默认开启自动航行：点一下小地图，交给游戏自己开
                    if (_settings.EnableAutoPilot)
                    {
                        double tx = Math.Clamp(cx + course.Dx * 0.25, 0.02, 0.98);
                        double ty = Math.Clamp(cy + course.Dy * 0.25, 0.02, 0.98);
                        var (ok, msg) = Services.AutoPilotService.SetCourse(tx, ty, _settings);
                        AppendRunLog(ok ? $"🧭 自动航行：{msg}" : $"🧭 自动航行未下发：{msg}");
                    }
                }
                else if (ans.Markers.Count > 0)
                {
                    SyncShipMarkers();
                }
            }
            catch { }

            // 语音只念结论那一句：念整段会太长，打断操作节奏
            var spoken = FirstSentences(ans.Headline, 2);
            if (!string.IsNullOrWhiteSpace(spoken)) VoiceSpeaker.Speak(spoken);
            AppendRunLog($"🎤 意图={ans.Kind}，来源={(ans.FromAi ? "AI" : "本地")}");
        }
        catch (OperationCanceledException)
        {
            // 用户主动取消：不提示
        }
        catch (Exception ex)
        {
            AppLog.Error("语音提问处理失败", ex);
            _bubbles.ShowWarning("语音提问失败", ex.Message, "可以再喊一次「小艺小艺」重试");
        }
        finally
        {
            try { _cts?.Dispose(); } catch { }
            _cts = null;
        }
    }

    /// <summary>
    /// 自动驾驶语音口令："你来开 / 自动航行" 接管，"我来开 / 手动" 退回。
    /// 本地直判，不花 API —— 这类控制命令不该等模型。
    /// </summary>
    private bool TryHandleAutoPilotPhrase(string text)
    {
        var t = text.Replace(" ", "").Replace("　", "");
        if (t.Length > 12) return false;

        bool wantsTakeOver = t.Contains("自动开船", StringComparison.Ordinal)
            || t.Contains("自动航行", StringComparison.Ordinal)
            || t.Contains("你来开", StringComparison.Ordinal)
            || t.Contains("帮我开", StringComparison.Ordinal)
            || t.Contains("接管", StringComparison.Ordinal);

        bool wantsManual = t.Contains("我来开", StringComparison.Ordinal)
            || t.Contains("我自己开", StringComparison.Ordinal)
            || t.Contains("手动", StringComparison.Ordinal)
            || t.Contains("停止自动", StringComparison.Ordinal)
            || t.Contains("别开了", StringComparison.Ordinal);

        if (wantsManual)
        {
            Services.AutoPilotDriver.Disengage("语音要求");
            _bubbles.ShowInfo("已退回手动", "自动驾驶已关闭", "船现在由你自己控制");
            return true;
        }

        if (wantsTakeOver)
        {
            if (!_settings.EnableAutoPilotWasd)
            {
                _bubbles.ShowWarning("自动驾驶未启用",
                    "设置里没开 WASD 自动驾驶",
                    "到「设置 → 主要设置 → 自动航行」勾选后再说一次");
                return true;
            }
            var msg = Services.AutoPilotDriver.Engage();
            _bubbles.ShowInfo("自动驾驶", msg, "按任意 WASD 或 ESC 可立刻退回手动");
            return true;
        }
        return false;
    }

    /// <summary>
    /// 是不是"退下"这类打发走的短语。
    ///
    /// 只放很短的口令词，避免误判 —— 比如"取消"单独用可能被当成别的意思，
    /// 所以要求是明确的打发走说法。
    /// </summary>
    private static bool IsDismissPhrase(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Replace(" ", "").Replace("　", "");

        // 太长的句子多半是在说话，不当成退下（防止"退下"出现在正常提问里被误判）
        if (t.Length > 8) return false;

        return t.Contains("退下", StringComparison.Ordinal)
            || t.Contains("闭嘴", StringComparison.Ordinal)
            || t.Contains("别说了", StringComparison.Ordinal)
            || t.Contains("没事了", StringComparison.Ordinal)
            || t.Contains("不问了", StringComparison.Ordinal)
            || t.Contains("安静", StringComparison.Ordinal)
            || t.Contains("取消", StringComparison.Ordinal)
            || t == "走开" || t == "滚" || t == "关掉" || t == "收起来";
    }

    /// <summary>
    /// 立刻收摊：关掉所有气泡、停掉正在念的语音、取消进行中的 AI 请求。
    /// 不播任何应答（用户要的是安静，不是听它回一句"好的"）。
    /// </summary>
    private void DismissVoiceSession(string phrase)
    {
        try
        {
            // 1) 取消正在跑的请求（如果有）
            try { _cts?.Cancel(); } catch { }

            // 2) 关掉所有气泡并清空排队（否则下一拍又会弹出来）
            _bubbles.DismissAll();

            // 3) 停掉正在播报的 TTS
            try { VoiceSpeaker.Stop(); } catch { }

            AppendRunLog($"🎤 「{phrase}」→ 已退出（气泡关闭，不再应答）");
            AppLog.Info($"语音退下：{phrase}");
        }
        catch (Exception ex)
        {
            AppLog.Warn("执行退下失败: " + ex.Message);
        }
    }

    /// <summary>旧的"直接问 AI"链路：保留作为兜底（意图路由完全失败时用）。</summary>
    private async void HandleVoiceQuestionLegacy(string question)
    {
        if (string.IsNullOrWhiteSpace(question)) return;

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            var analyzer = await AIAnalyzerFactory.CreateAsync(_settings);
            var req = new BattleAnalysisRequest
            {
                MyShip = ResolveMyShip(),
                Conversation = _conversation,
                LiveBattleDataText = BuildLiveDataText(),
                BattleContextText = BuildBattleContextText(),
                // 没有对话上下文时也要能答：把当前态势直接塞进问题里
                FollowUpQuestion = _conversation == null
                    ? $"{question}\n\n（当前态势：{BuildSituationOneLiner()}）"
                    : question,
                OnStreamChunk = null,
            };
            var r = await analyzer.AnalyzeAsync(req, ct);
            if (r.Success)
            {
                var answer = (r.Content ?? "").Trim();
                // 气泡里只放摘要，避免一大段糊在屏幕上
                var display = answer.Length > 300 ? answer[..300] + "…" : answer;
                _bubbles.ShowAdvice("回答", question, display, "语音提问");

                // 语音只念前两句：念完整段会太长，打断游戏节奏
                var spoken = FirstSentences(answer, 2);
                if (!string.IsNullOrWhiteSpace(spoken)) VoiceSpeaker.Speak(spoken);

                // 把这次问答并进对话上下文，后续提问能接着聊
                _conversation ??= new ConversationContext
                {
                    SystemPrompt = _settings.SystemPrompt,
                    DeepSeekSessionId = r.DeepSeekSessionId,
                    DeepSeekLastMessageId = r.DeepSeekLastMessageId,
                };
                _conversation.Messages.Add(new { role = "user", content = question });
                _conversation.Messages.Add(new { role = "assistant", content = answer });
            }
            else
            {
                _bubbles.ShowWarning("回答失败", r.Error ?? "未知错误", "检查设置里的 AI 凭证");
                VoiceSpeaker.Speak("抱歉，这次没查到答案。");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("语音提问失败: " + ex.Message);
            _bubbles.ShowWarning("回答异常", ex.Message, "");
        }
        finally
        {
            _cts = null;
        }
    }

    /// <summary>取前 N 句（按中文句末标点切），用于语音播报。</summary>
    private static string FirstSentences(string text, int n)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var parts = text.Split(new[] { '。', '！', '？', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var taken = parts.Take(n).Select(p => p.Trim()).Where(p => p.Length > 0).ToList();
        if (taken.Count == 0) return text.Length > 80 ? text[..80] : text;
        return string.Join("。", taken) + "。";
    }

    /// <summary>
    /// 是否是"应答词/唤醒词残留"，不该被当成提问：
    /// 唤醒时 TTS 说"在"，识别器经常把它听成"在/我在/嗯/诶"，甚至把唤醒词再听一遍。
    /// </summary>
    private static bool IsAckLikePhrase(string text)
    {
        var t = text.Trim().TrimEnd('。', '，', '!', '?', '！', '？', ' ');
        if (t.Length == 0) return true;
        if (t.Length > 6) return false;      // 长句不可能是应答词
        foreach (var a in new[] { "在", "我在", "嗯", "嗯嗯", "诶", "哎", "好", "你好",
                                  "小艺", "小艺小艺", "小艺同学" })
        {
            if (t == a) return true;
        }
        return false;
    }

    private void HandleVoiceCommand(string command, double confidence)
    {
        switch (command)
        {
            case "分析":
                _ = RunAutoAnalysisAsync();
                break;
            case "恢复":
                Show();
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                break;
            case "最小化":
                WindowState = WindowState.Minimized;
                break;
            case "设置":
                NavSettings.IsChecked = true;
                Show();
                Activate();
                break;
            case "复制":
                BtnCopyResult_Click(this, new RoutedEventArgs());
                break;

            // ---- 本地引擎的动作词（SpeechEngineHost.MapLocalCommand 把口语映射成这些词）----
            case "停止分析":
                try
                {
                    _cts?.Cancel();
                    _cts = null;
                    AppendRunLog("🎤 已停止分析");
                }
                catch { }
                break;

            case "打开气泡":
                BubblePresenter.GloballyEnabled = true;
                AppendRunLog("🎤 气泡已打开");
                break;

            case "关闭气泡":
                BubblePresenter.GloballyEnabled = false;
                AppendRunLog("🎤 气泡已关闭");
                break;

            case "停止语音":
                try
                {
                    _voiceController?.Stop();
                    AppendRunLog("🎤 语音监听已暂停（说「打开语音」可恢复）");
                }
                catch { }
                break;

            case "打开语音":
                try
                {
                    _voiceController?.Start();
                    AppendRunLog("🎤 语音监听已恢复");
                }
                catch { }
                break;

            default:
                AppendRunLog($"🎤 未识别的语音指令：{command}（置信度 {confidence:P0}）");
                break;
        }
    }

    // ================================================================ 插件管理页

    /// <summary>一个可勾选的增强插件。</summary>
    private sealed record PluginDef(string Key, string Title, string Desc, Func<AppSettings, bool> Get, Action<AppSettings, bool> Set);

    private readonly List<PluginDef> _plugins = new();

    private void BuildPluginPage()
    {
        _plugins.Clear();
        _plugins.Add(new PluginDef("autoLineup", "自动识别阵容",
            "读游戏对局文件（tempArenaInfo.json），开局即拿到双方玩家/舰船/阵营，100% 准确，无需截图。",
            s => s.AutoDetectLineup, (s, v) => s.AutoDetectLineup = v));
        _plugins.Add(new PluginDef("wowsMod", "实时数据模组",
            "官方 ModsAPI 模组：采集实时花名册、双方血量、逐舰伤害归属、缎带/炮弹事件。需在设置里安装模组并重启游戏。",
            s => s.EnableWowsMod, (s, v) => s.EnableWowsMod = v));
        _plugins.Add(new PluginDef("liveOverlay", "实时战况浮窗",
            "小窗显示模组连接状态与最近事件，用于确认数据通道是否正常。",
            s => s.EnableLiveOverlay, (s, v) => s.EnableLiveOverlay = v));
        _plugins.Add(new PluginDef("powerOverlay", "战力对比浮窗",
            "开局自动查询双方玩家战绩，显示双方平均 PR 对比，可展开每人明细。",
            s => s.EnablePowerOverlay, (s, v) => s.EnablePowerOverlay = v));
        _plugins.Add(new PluginDef("voice", "语音指令",
            "用中文语音控制程序（分析/最小化/恢复等），使用 Windows 内置识别，离线运行。",
            s => s.EnableVoiceControl, (s, v) => s.EnableVoiceControl = v));
        _plugins.Add(new PluginDef("bubble", "实时分析气泡",
            "战斗中把 AI 的建议以气泡形式浮在屏幕上，可语音播报。任何模式都建议开启。",
            s => true, (s, v) => { /* 气泡始终启用，此开关保留供将来细化 */ }));
        _plugins.Add(new PluginDef("knowledge", "附带战舰知识库",
            "分析时把本局舰船的官方参数一并发给 AI（射程/隐蔽/装甲/机动），显著减少 AI 编造数值。",
            s => s.AttachKnowledgeBase, (s, v) => s.AttachKnowledgeBase = v));

        PluginList.Children.Clear();

        // 「AI 自动分析」开关（插件管理页顶部）：关掉后只手动分析，不自动调 AI
        var chkAuto = new CheckBox
        {
            Content = "AI 自动分析（开局/局势变化时自动调用 AI；关掉后仅手动「立即分析」）",
            Foreground = new SolidColorBrush(Color.FromRgb(0xD6, 0xDD, 0xEA)),
            FontSize = 12.5,
            Margin = new Thickness(4, 0, 4, 10),
            IsChecked = _settings.EnableAutoAnalysis,
        };
        chkAuto.Checked += (_, _) => { _settings.EnableAutoAnalysis = true; SettingsStore.Save(_settings); };
        chkAuto.Unchecked += (_, _) => { _settings.EnableAutoAnalysis = false; SettingsStore.Save(_settings); };
        PluginList.Children.Add(chkAuto);
        PluginList.Children.Add(new TextBlock
        {
            Text = "勾选需要的功能，「一键启动」会按这里的勾选状态启动。",
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8)),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 12),
            TextWrapping = TextWrapping.Wrap
        });

        foreach (var p in _plugins)
        {
            PluginList.Children.Add(BuildPluginRow(p));
        }
    }

    private UIElement BuildPluginRow(PluginDef p)
    {
        var cb = new CheckBox
        {
            IsChecked = p.Get(_settings),
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 2, 10, 0),
            Cursor = Cursors.Hand
        };
        if (p.Key == "bubble") { cb.IsEnabled = false; cb.ToolTip = "气泡为实时分析的唯一出口，始终启用"; }

        var title = new TextBlock
        {
            Text = p.Title,
            Foreground = Brushes.White,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 3)
        };
        var desc = new TextBlock
        {
            Text = p.Desc,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8)),
            FontSize = 10.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 16
        };
        var text = new StackPanel();
        text.Children.Add(title);
        text.Children.Add(desc);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(cb, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(cb);
        grid.Children.Add(text);

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x20, 0x2E)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2B, 0x32, 0x47)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 10, 12, 10),
            Margin = new Thickness(0, 0, 0, 8),
            Child = grid
        };

        cb.Checked += (_, _) => { p.Set(_settings, true); SettingsStore.Save(_settings); RefreshQuickSummary(); };
        cb.Unchecked += (_, _) => { p.Set(_settings, false); SettingsStore.Save(_settings); RefreshQuickSummary(); };
        return border;
    }

    private void SetAllPlugins(bool on)
    {
        foreach (var p in _plugins) p.Set(_settings, on);
        SettingsStore.Save(_settings);
        BuildPluginPage();
    }

    private void ApplyPluginSelection()
    {
        // 一键启动 = 严格按插件管理的勾选状态，这里只需要确保持久化
        SettingsStore.Save(_settings);
    }

    /// <summary>
    /// 刷新"实时状态行"。
    ///
    /// 为什么需要：以前界面上的战况文字只在**完整分析跑完**时才更新一次，
    /// 用户看到的是"数据停在 16000，人死了也不刷新"。实时数据其实每 1.5 秒都在读，
    /// 只是没有地方展示。这里把最关键的三件事直接显示出来：
    /// 我的血量 / 双方存活 / 坐标标定状态。
    /// </summary>
    private void RefreshLiveStatusLine()
    {
        try
        {
            if (TxtStatusDetail == null) return;

            if (!_probe.HasLiveData)
            {
                // 没在局里就保持知识库/空闲提示，别乱覆盖
                return;
            }

            var sb = new StringBuilder();
            var me = _probe.Me;
            if (me != null)
            {
                sb.Append("我 ");
                if (me.Health is double hp && me.MaxHealth is > 0)
                    sb.Append($"{hp:0}/{me.MaxHealth:0}（{me.HealthPercent:P0}）");
                else if (me.IsAlive)
                    sb.Append("血量同步中");
                else
                    sb.Append("已阵亡");
            }

            var ships = _probe.Ships;
            int myTeam = me?.TeamId ?? 0;
            int allyAlive = ships.Count(s => s.TeamId == myTeam && s.IsAlive);
            int enemyAlive = ships.Count(s => s.TeamId != myTeam && s.IsAlive);
            if (ships.Count > 0)
                sb.Append($"　｜　我方存活 {allyAlive} / 敌方存活 {enemyAlive}");

            if (_probe.Calibration is { } cal)
                sb.Append($"　｜　坐标已标定（误差 {cal.ResidualXMeters:0}/{cal.ResidualZMeters:0} 米）");
            else
                sb.Append("　｜　坐标未标定（距离不可用）");

            sb.Append($"　｜　{DateTime.Now:HH:mm:ss}");
            TxtStatusDetail.Text = sb.ToString();
        }
        catch (Exception ex)
        {
            AppLog.Warn("刷新实时状态行失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 内存看门狗：每 30 秒看一次自己的提交内存，超过 1.2 GB 记一条 Warn。
    ///
    /// 为什么需要：这是常驻后台的程序（托盘常驻 + 每 5 秒读探针 + 语音引擎）。
    /// 一旦某处泄漏，用户只会感觉"系统越来越卡"，直到页面文件被顶满报 0xc000012d
    /// —— 那是系统级崩溃，日志里什么都留不下。这里至少能留下"什么时候开始涨"的证据。
    /// </summary>
    private DateTime _lastMemCheck = DateTime.MinValue;
    private bool _memWarned;

    private void CheckMemoryFootprint()
    {
        var now = DateTime.Now;
        if ((now - _lastMemCheck).TotalSeconds < 30) return;
        _lastMemCheck = now;
        try
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            double commitMb = p.PagedMemorySize64 / 1024.0 / 1024.0;
            double wsMb = p.WorkingSet64 / 1024.0 / 1024.0;

            if (commitMb > 1200 && !_memWarned)
            {
                _memWarned = true;
                AppLog.Warn($"内存占用偏高：提交 {commitMb:0} MB / 工作集 {wsMb:0} MB。" +
                            "如果持续上涨请反馈（会影响系统页面文件）。");
            }
            else if (commitMb < 800 && _memWarned)
            {
                _memWarned = false;   // 回落了，允许再次告警
            }
        }
        catch { }
    }

    private void RefreshQuickSummary()
    {
        var on = _plugins.Where(p => p.Get(_settings)).Select(p => p.Title).ToList();
        TxtQuickSummary.Text = on.Count == 0
            ? "当前未勾选任何增强功能，将只做最基础的阵容识别。"
            : "已启用：" + string.Join("、", on);
    }

    // ================================================================ 全局热键
    //
    // 注册统一走 Services.HotkeyManager（它自带"注册后注入一次做启动自检"的能力）。
    // 以前这里自己 DllImport RegisterHotKey + 自己挂消息钩子，问题是：
    // 注册成功 ≠ 能用 —— 修饰键不精确匹配、别人正按住 Alt、第三方低级钩子吞键，
    // 这三种情况注册全都返回 true，用户按了却没反应，日志里也看不出来。
    // 现在把注入自检放在 HotkeyManager 里，这里只负责"失败要说清楚 + 托盘菜单兜底"。

    private const uint ModAltCtrl = Services.HotkeyManager.ModAlt | Services.HotkeyManager.ModControl;

    private Services.HotkeyManager? _hotkeys;

    /// <summary>当前注册的热键 id（等于设置里的预设 id，如 ctrl+alt+f9）。</summary>
    private string _hotkeyId = "ctrl+alt+f9";

    /// <summary>当前热键的友好显示名（如 Ctrl+Alt+F9），用于托盘菜单文案。</summary>
    private string _hotkeyDisplay = "Ctrl+Alt+F9";

    /// <summary>热键是否真的可用（注册成功且自检通过）；false 时界面提示"走托盘菜单"。</summary>
    private bool _hotkeyUsable;

    /// <summary>热键不可用时的统一说明（托盘菜单始终可用，不依赖热键）。</summary>
    private const string HotkeyFallbackHint = "托盘图标右键菜单里的「自动驾驶」仍然可用";

    /// <summary>
    /// 注册全局热键切换自动驾驶，并做启动自检。
    ///
    /// **为什么不能用轮询**：原来每 120ms 查一次 GetAsyncKeyState，
    /// 而一次按键往往 50~80ms，快按就被整拍漏掉（用户实测按 F9 完全没反应）。
    /// RegisterHotKey 由系统在按键发生时投递 WM_HOTKEY，不会漏。
    ///
    /// **为什么注册后还要自检**：见 HotkeyManager 顶部注释的三种静默失效。
    /// 自检必须在 UI 线程 await（这里本来就是 UI 线程），否则消息泵停了必然误报超时。
    /// </summary>
    private async System.Threading.Tasks.Task InitHotkeysAsync()
    {
        try
        {
            var helper = new System.Windows.Interop.WindowInteropHelper(this);
            var hwnd = helper.EnsureHandle();

            // 读设置里的组合（不再硬编码）：预设来自 HotkeyManager.Presets，
            // 这里内联映射是为了把 settings 里的 id 换成 (修饰键, 虚拟键)，保持低耦合。
            // 【2026-11-14 总装】换成通用的 ParseHotkey：支持用户在设置页「录制」的任意
            // 组合（AutoPilotHotkeyIsCustom=true），不再只认 5 个预设字符串——
            // 旧 switch 会把录制值悄悄回落成 ctrl+alt+f9，玩家设了等于白设。
            uint mods = ModAltCtrl;
            uint vk = 0x78;   // VK_F9
            var combo = (_settings.AutoPilotHotkey ?? "ctrl+alt+f9").ToLowerInvariant();
            var parsed = Services.HotkeyManager.ParseHotkey(combo, requireModifier: true);
            if (parsed is { } hk)
            {
                mods = hk.Modifiers;
                vk = hk.VirtualKey;
            }
            else
            {
                // 解析失败（空串/非法组合）才回落默认；合法的录制组合不会被吞。
                combo = "ctrl+alt+f9";
            }
            var display = Services.HotkeyManager.Format(mods, vk);
            _hotkeyId = combo;
            _hotkeyDisplay = display;

            if (!_settings.EnableHotkeys)
            {
                _hotkeyUsable = false;
                AppLog.Info("全局热键已禁用（设置里关闭）——只能用托盘菜单切换自动驾驶");
                AppendRunLog($"· 全局热键已关闭（设置里可开）——{HotkeyFallbackHint}");
                return;
            }

            _hotkeys = new Services.HotkeyManager(hwnd);
            _hotkeys.HotkeyPressed += OnAutoPilotHotkeyPressed;

            var (ok, message) = _hotkeys.Register(combo, mods, vk);
            if (!ok)
            {
                // 注册都失败了，不必再自检；把原因原样写进运行日志 + AppLog，
                // 并明确告诉用户"功能没丢，走托盘菜单"，避免以为整个程序坏了。
                _hotkeyUsable = false;
                AppLog.Warn($"热键 {display} 注册失败：{message}");
                AppendRunLog($"⚠ 热键 {display} 注册失败：{message}");
                AppendRunLog($"   → 仍可正常使用：{HotkeyFallbackHint}；也可到「设置 → 热键」换一个组合");
                return;
            }

            AppLog.Info($"热键 {display} 已注册（切换自动驾驶，id={combo}）");
            // 先按"可用"记着，自检失败会立刻改回来。
            // 自检期间（最长 500ms）用户可能右键点托盘，那时菜单该显示真实组合。
            _hotkeyUsable = true;
            AppendRunLog($"✓ 热键 {display} 已注册（切换自动驾驶），正在自检…");

            // ---- 启动自检：自己注入一次，看 WM_HOTKEY 是否真的回来 ----
            var test = await _hotkeys.SelfTestAsync(combo);
            if (test.Passed && !test.TimedOut)
            {
                _hotkeyUsable = true;
                AppendRunLog($"✓ 热键自检通过（{test.Elapsed.TotalMilliseconds:0}ms 内收到 WM_HOTKEY）");
            }
            else if (test.TimedOut)
            {
                _hotkeyUsable = false;
                // 注册成功却收不到消息：这是"静默失效"的典型场景，必须显式告警
                AppLog.Warn($"热键 {display} 自检未通过：{test.Message}");
                AppendRunLog($"⚠ 热键 {display} 自检未通过：热键可能被占用或被拦截（注册成功但收不到按键）");
                AppendRunLog($"   → 仍可正常使用：{HotkeyFallbackHint}");
            }
            else
            {
                // "测不出来"（如 SendInput 被权限挡住）：不判定为坏，保留可用状态，只记一笔
                _hotkeyUsable = true;
                AppLog.Warn($"热键 {display} 自检未完成：{test.Message}");
                AppendRunLog($"· 热键 {display} 自检未完成（{test.Message}）");
            }
        }
        catch (Exception ex)
        {
            _hotkeyUsable = false;
            AppLog.Warn("注册热键失败: " + ex.Message);
            AppendRunLog($"⚠ 热键初始化异常：{ex.Message} —— {HotkeyFallbackHint}");
        }
    }

    /// <summary>热键触发：切换自动驾驶。回调在 HotkeyManager 的消息钩子内、已捕获异常。</summary>
    private void OnAutoPilotHotkeyPressed(string id)
    {
        try
        {
            var msgText = Services.AutoPilotDriver.Toggle();
            AppendRunLog("🚗 " + msgText);
            AppLog.Info($"热键 {id} → {msgText}");
            _bubbles.ShowInfo("自动驾驶", msgText,
                Services.AutoPilotDriver.Engaged ? "按任意 WASD 或 ESC 立刻退回手动" : "");
        }
        catch (Exception ex)
        {
            AppLog.Warn("热键处理失败: " + ex.Message);
        }
    }

    private void UninitHotkeys()
    {
        try
        {
            // Dispose 内部会注销全部热键并移除消息钩子（可重复调用）
            if (_hotkeys != null)
            {
                _hotkeys.HotkeyPressed -= OnAutoPilotHotkeyPressed;
                _hotkeys.Dispose();
                _hotkeys = null;
                AppLog.Info($"全局热键已注销（id={_hotkeyId}）");
                _hotkeyUsable = false;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("注销热键失败: " + ex.Message);
        }
    }

    // ================================================================ 托盘图标

    private Services.TrayIcon? _tray;

    /// <summary>
    /// 建立系统托盘图标。
    ///
    /// 为什么需要：以前要回主界面只能摸黑找悬浮窗、点那个小箭头，
    /// 窗口一关就彻底找不回来了。有了托盘：
    ///  · 左键单击 = 打开/前置主界面
    ///  · 右键 = 快捷菜单（分析 / 气泡 / 语音 / 退出）
    ///  · 点 X 只是收进托盘，程序继续在后台工作
    /// </summary>
    private void InitTrayIcon()
    {
        if (_tray != null) return;
        try
        {
            _tray = new Services.TrayIcon("WoWS 战斗助手 · 单击打开主界面");
            _tray.LeftClick += () => Dispatcher.BeginInvoke(new Action(OpenMainWindowFromTray));
            _tray.RightClick += () => Dispatcher.BeginInvoke(new Action(ShowTrayMenu));
            // 同时写 AppLog：托盘加失败是"静默故障"，排障时必须能查到
            AppLog.Info($"托盘图标已就绪（visible={_tray.IsVisible}）");
            AppendRunLog("✓ 托盘图标已就绪（左键打开主界面，右键出菜单）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("创建托盘图标失败: " + ex.Message);
            _tray = null;
        }
    }

    /// <summary>
    /// AI 双会话接线（智驾 / 参谋）。
    ///
    /// 【为什么放在这里】AiToolRegistry.TryAutoConfigure 是 P0-7 留下的自包含接线入口，
    /// 谁都不该在别处 new 执行器——统一从这里走，保证停止代号/闸门/解锁的语义一致。
    /// 【未配 Key 时的行为】什么都不接，ChatPanelWindow 走旧通道，一切照旧可用。
    /// </summary>
    private void InitAiSessions()
    {
        try
        {
            bool hasKey = _settings.AiProvider == Models.AiProvider.DeepSeekApi
                          && !string.IsNullOrWhiteSpace(_settings.DeepSeekApiKey);
            if (!hasKey)
            {
                AppendRunLog("· AI 双会话未接线（未配置 DeepSeek 官方 API Key）——对话面板走旧通道");
                return;
            }

            var transport = new Services.AI.DeepSeek.DeepSeekApiClient(() => _settings);

            // 探针 → IAiBattleDataProvider：让 get_snapshot/get_map_info 真正有数据，
            // 而不是永远回“当前不在对局中”。
            _aiData = new Services.AI.ProbeBattleDataProvider(
                _probe,
                _database,
                () => _lastDetection?.MapName,
                () => ParseBattleStart(_lastDetection?.BattleStartTime));

            _aiInput = Services.AI.AiToolRegistry.TryAutoConfigure(
                _probe,
                () => _settings,
                transport,
                _aiData,
                featureSwitch: null,
                snapshotProvider: () => _aiData?.GetSnapshot() ?? Services.AI.Sessions.BattleSnapshot.NotInBattle);

            // 智驾对话/自动决策共用同一个会话，避免聊天窗口和定时器各开一份历史。
            _pilotAi = new Services.AI.Sessions.PilotAiSession(
                transport,
                Services.AI.AiToolRegistry.Shared,
                CaptureGameScreenForAiAsync,
                CaptureTacticalMapForAiAsync);
            _assistantAi = new Services.AI.Sessions.AssistantAiSession(
                transport,
                Services.AI.AiToolRegistry.Shared,
                enableWebSearch: true);

            Views.ChatPanelWindow.DefaultSessionFactory = role =>
                role == Services.AI.Sessions.AiChatRole.Pilot
                    ? _pilotAi
                    : _assistantAi;

            // 本版仍然只做方向/油门；武器开关保持关闭，避免“接管”顺手把主炮也打了。
            Services.AI.AiToolRegistry.Shared.AllowWeapons = false;

            AppendRunLog("✓ AI 双会话已接线（智驾数据源=探针；武器操作仍关闭）");
            AppendRunLog("✓ 智驾自动决策已启用：仅当「AI 智驾」+「WASD 自动驾驶」都打开并接管后，每 3 秒跑一轮");
        }
        catch (Exception ex)
        {
            // 接线失败不该拖死主界面启动：记日志即可，旧通道照常工作。
            AppLog.Warn("AI 会话接线失败（保持旧通道）: " + ex.Message);
        }
    }

    /// <summary>解析 tempArenaInfo 的本地开始时间（"yyyy-MM-dd HH:mm:ss"）。</summary>
    private static DateTime? ParseBattleStart(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTime.TryParse(text, out var dt) ? dt : null;
    }

    /// <summary>
    /// 智驾用全屏截图：WGC 优先（被遮挡/后台也能抓），失败且游戏在前台时退回屏幕区域。
    /// 缩到 1280 宽再编码，避免 4K PNG 把请求体撑爆。
    /// </summary>
    private Task<byte[]?> CaptureGameScreenForAiAsync(CancellationToken ct)
    {
        return Task.Run(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                var hwnd = GameInputHelper.FindGameWindow();
                if (hwnd == IntPtr.Zero) return null;

                BitmapSource? bmp = WgcCaptureService.CaptureWindow(hwnd, 1800);
                if (bmp == null && WindowCaptureService.IsForeground(hwnd))
                {
                    var rect = GameInputHelper.GetWindowScreenRect(hwnd);
                    if (!rect.IsEmpty) bmp = ScreenCaptureService.CaptureRegion(rect);
                }
                if (bmp == null) return null;

                bmp = DownscaleBitmap(bmp, 1280);
                return ScreenCaptureService.EncodeToPngBytes(bmp);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Warn("智驾全屏截图失败: " + ex.Message);
                return null;
            }
        }, ct);
    }

    /// <summary>
    /// 智驾用“战术小地图”：不用游戏截图，直接用探针坐标 + 地形掩码画。
    /// 这样模型看到的是干净、精确、无 UI 遮挡的地图。
    /// </summary>
    private Task<byte[]?> CaptureTacticalMapForAiAsync(CancellationToken ct)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return Task.FromResult<byte[]?>(null);

        return dispatcher.InvokeAsync(() =>
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                return Services.AI.TacticalMapRenderer.RenderPng(
                    _probe, _lastDetection?.MapName, 1024);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppLog.Warn("智驾战术地图截图失败: " + ex.Message);
                return null;
            }
        }).Task;
    }

    private static BitmapSource DownscaleBitmap(BitmapSource source, int maxWidth)
    {
        if (source.PixelWidth <= maxWidth) return source;
        double scale = maxWidth / (double)source.PixelWidth;
        var transformed = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        transformed.Freeze();
        return transformed;
    }

    private void EnsureDriveOverlay()
    {
        try
        {
            if (_driveOverlay != null) return;
            _driveOverlay = new Views.DriveStateOverlayWindow();
            _driveOverlay.Show();
        }
        catch (Exception ex)
        {
            AppLog.Warn("创建智驾状态条失败: " + ex.Message);
        }
    }

    private void StartDriveStateTimer()
    {
        if (_driveStateTimer != null) return;
        EnsureDriveOverlay();

        _driveStateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _driveStateTimer.Tick += (_, _) =>
        {
            try { UpdateDriveState(); } catch (Exception ex) { AppLog.Debug("状态条刷新失败: " + ex.Message); }
            try { MaybeTickPilot(); } catch (Exception ex) { AppLog.Warn("智驾定时决策失败: " + ex.Message); }
        };
        _driveStateTimer.Start();
    }

    private void StopDriveStateTimer()
    {
        try { _driveStateTimer?.Stop(); } catch { }
        _driveStateTimer = null;
        try { _driveOverlay?.Close(); } catch { }
        _driveOverlay = null;
        DriveStateService.Reset("程序已停止");
    }

    /// <summary>
    /// 状态条唯一的数据组装点：只描述“现在谁在控制”，不在这里发任何按键。
    /// </summary>
    private void UpdateDriveState()
    {
        var age = _probe.LastUpdate == DateTime.MinValue
            ? 999.0
            : (DateTime.Now - _probe.LastUpdate).TotalSeconds;
        bool hasProbe = _probe.HasLiveData && _probe.Me is { IsAlive: true };
        bool engaged = Services.AutoPilotDriver.Engaged;
        bool emergency = Services.AutoPilotDriver.EmergencyStopped;
        bool aiEnabled = _settings.EnableAiPilot;
        bool wasdEnabled = _settings.EnableAutoPilotWasd;

        DriveMode mode;
        string title;
        string detail;
        string footer;
        string accent;
        bool pulse = false;

        if (!_running)
        {
            mode = DriveMode.Off;
            title = "手动驾驶";
            detail = "程序未启动";
            footer = "AI 智驾未接管";
            accent = "#FF5D6575";
        }
        else if (emergency)
        {
            mode = DriveMode.EmergencyStop;
            title = "已急停";
            detail = "所有按键已释放，AI 不会自行恢复";
            footer = "确认安全后按 Ctrl+Alt+F9 重新接管";
            accent = "#FFFF5C5C";
        }
        else if (engaged && aiEnabled)
        {
            if (_pilotAi == null)
            {
                mode = DriveMode.Degraded;
                title = "AI 未接线";
                detail = "缺少 DeepSeek API Key 或会话初始化失败";
                footer = "当前只有 WASD 航向保持器在工作";
                accent = "#FFFFA94D";
            }
            else if (!hasProbe || age > ProbeStaleSeconds)
            {
                mode = DriveMode.Degraded;
                title = "AI 已退出控制";
                detail = $"数据延迟 {FormatAge(age)}，超过 {ProbeStaleSeconds:0.0}s 安全阈值";
                footer = "等待探针恢复；不会盲开";
                accent = "#FFFFA94D";
            }
            else if (_aiInput == null || !_aiInput.CanOperate)
            {
                mode = DriveMode.Degraded;
                title = "AI 已暂停";
                detail = "闸门拒绝：" + Truncate(_aiInput?.BlockReason ?? "输入执行器未接线", 54);
                footer = "检查「AI 智驾」开关、前台状态与急停锁";
                accent = "#FFFFA94D";
            }
            else
            {
                mode = DriveMode.Driving;
                title = !string.IsNullOrWhiteSpace(_lastPilotDecision) && string.IsNullOrWhiteSpace(_lastPilotError)
                    ? "AI 正在接管操作中"
                    : "AI 驾驶（规则航向）";
                detail = $"航向 {FormatBearing(Services.AutoPilotDriver.CurrentBearingDeg)} · " +
                         $"{FormatThrottle(Services.AutoPilotDriver.ThrottleGear)} · 数据 {FormatAge(age)}";
                footer = BuildPilotFooter();
                accent = "#FF3DDC97";
                pulse = true;
            }
        }
        else if (engaged)
        {
            mode = DriveMode.Armed;
            title = "WASD 自动航向";
            detail = $"航向 {FormatBearing(Services.AutoPilotDriver.CurrentBearingDeg)} · " +
                     $"{FormatThrottle(Services.AutoPilotDriver.ThrottleGear)} · 数据 {FormatAge(age)}";
            footer = "这是旧版航向保持器；AI 智驾开关未开";
            accent = "#FF4DA3FF";
        }
        else if (aiEnabled && wasdEnabled)
        {
            mode = DriveMode.Armed;
            title = "AI 待命";
            detail = hasProbe ? $"数据 {FormatAge(age)} · 按 Ctrl+Alt+F9 或语音「接管」" : "等待进入对局";
            footer = "AI 不会自行接管；需要你显式确认";
            accent = "#FF4DA3FF";
        }
        else
        {
            mode = DriveMode.Off;
            title = "手动驾驶";
            detail = aiEnabled
                ? "还需打开「WASD 自动驾驶」并显式接管"
                : "AI 智驾开关关闭";
            footer = "设置 → 主要设置 → AI 智驾";
            accent = "#FF5D6575";
        }

        DriveStateService.Publish(new DriveStateSnapshot
        {
            Mode = mode,
            Title = title,
            Detail = detail,
            Footer = footer,
            Accent = accent,
            Pulse = pulse,
            DataAgeSeconds = age,
        });
    }

    private string BuildPilotFooter()
    {
        if (!string.IsNullOrWhiteSpace(_lastPilotError))
            return "AI: " + Truncate(_lastPilotError, 72);
        if (!string.IsNullOrWhiteSpace(_lastPilotDecision))
            return "AI: " + Truncate(_lastPilotDecision.Replace('\n', ' ').Replace('\r', ' '), 72);
        return "AI: 等待第一轮决策 · Ctrl+Shift+F12 急停";
    }

    private static string FormatAge(double seconds)
        => seconds >= 900 ? "无数据" : seconds < 10 ? $"{seconds:0.0}s" : $"{seconds:0}s";

    private static string FormatBearing(double? bearing)
        => bearing is double b && double.IsFinite(b) ? $"{NormalizeBearing(b):000}°" : "—";

    private static double NormalizeBearing(double deg)
    {
        deg %= 360;
        return deg < 0 ? deg + 360 : deg;
    }

    private static string FormatThrottle(int gear) => gear switch
    {
        -1 => "倒车",
        0 => "停车",
        1 => "前进 1/4",
        2 => "前进 2/4",
        3 => "前进 3/4",
        4 => "全速",
        _ => "油门 —",
    };

    private static string Truncate(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        text = text.Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    /// <summary>
    /// 每 3 秒最多跑一轮智驾决策。只有“AI 开关 + WASD 开关 + 已接管 + 数据新鲜”同时满足才跑，
    /// 避免在后台/没对局时白烧 token。
    /// </summary>
    private void MaybeTickPilot()
    {
        if (!_running || _pilotAi == null) return;
        if (!_settings.EnableAiPilot || !Services.AutoPilotDriver.Engaged) return;
        if (!_probe.HasLiveData || _probe.Me is not { IsAlive: true }) return;
        if ((DateTime.Now - _probe.LastUpdate).TotalSeconds > ProbeStaleSeconds) return;
        if ((DateTime.Now - _lastPilotTickAt).TotalSeconds < 3.0) return;
        if (Interlocked.CompareExchange(ref _pilotTickBusy, 1, 0) != 0) return;

        _lastPilotTickAt = DateTime.Now;
        _ = RunPilotTickAsync(_pilotAi);
    }

    private async Task RunPilotTickAsync(Services.AI.Sessions.PilotAiSession session)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
            var result = await session.TickAsync(cts.Token).ConfigureAwait(false);
            if (result.Success)
            {
                _lastPilotError = "";
                _lastPilotDecision = string.IsNullOrWhiteSpace(result.Text) ? "（本轮无文字输出）" : result.Text;
                AppLog.Debug("智驾决策: " + Truncate(_lastPilotDecision, 200));
            }
            else
            {
                _lastPilotError = result.Error ?? "决策失败";
                AppLog.Warn("智驾决策失败: " + _lastPilotError);
            }
        }
        catch (OperationCanceledException)
        {
            _lastPilotError = "决策超时（18s）";
        }
        catch (Exception ex)
        {
            _lastPilotError = "决策异常：" + ex.Message;
            AppLog.Warn("智驾决策异常: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _pilotTickBusy, 0);
        }
    }

    /// <summary>打开（或复用）智驾 AI 窗口。与参谋/语音面板（_chatPanel）互相独立。</summary>
    private void ShowPilotPanel()
    {
        try
        {
            if (_pilotPanel != null && _pilotPanel.IsLoaded && !_pilotPanel.IsDismissed)
            {
                _pilotPanel.SlideIn();
                return;
            }

            _pilotPanel = new Views.ChatPanelWindow(Services.AI.Sessions.AiChatRole.Pilot);
            _pilotPanel.Closed += (_, _) => _pilotPanel = null;
            _pilotPanel.SlideIn();
            AppendRunLog("🤖 智驾 AI 窗口已打开（写操作默认关闭，设置里开「AI 智驾」后才生效）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("打开智驾 AI 窗口失败: " + ex.Message);
        }
    }

    /// <summary>从托盘把主界面叫回来：还原、前置、抢焦点。</summary>
    private void OpenMainWindowFromTray()
    {
        try
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            // Topmost 闪一下是把窗口真正拉到最前的可靠办法
            // （AttachThreadInput/SetForegroundWindow 在跨进程抢焦点时经常被系统拒绝）
            Topmost = true;
            Topmost = false;
            Focus();
        }
        catch (Exception ex)
        {
            AppLog.Warn("从托盘打开主界面失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 立刻算一次航线建议并画到小地图（托盘菜单/语音共用入口）。
    ///
    /// **只画线，不动键盘** —— 真正的自动驾驶需要向游戏注入 W/A/S/D，
    /// 那属于代打行为（有封号风险），默认不提供。
    /// </summary>
    private void ShowCourseSuggestionNow()
    {
        try
        {
            var me = _probe.Me;
            if (me?.MapX is not double mx || me.MapY is not double my)
            {
                _bubbles.ShowWarning("暂时算不出航线", "还没拿到我的坐标",
                    "探针数据未就绪，等进对局后再试");
                return;
            }

            var enemies = _probe.EnemyShips.Where(e => e.IsAlive).ToList();
            var allies = _probe.Ships
                .Where(s => s.TeamId == me.TeamId && s.IsAlive && !s.IsOwn)
                .ToList();

            var sug = Services.CourseAdvisor.Suggest(me, allies, enemies);

            // 画到小地图叠加层
            _routes?.ShowCourse(mx, my, sug.Dx, sug.Dy,
                $"{sug.Compass} {sug.HeadingDeg:000}°", sug.Risk, _settings);

            // 默认开启：把航点交给游戏自己的自动航行（点一下小地图，不注入 W/A/S/D）
            string pilotNote = "";
            if (_settings.EnableAutoPilot)
            {
                // 目标点放在建议方向上、离自己约 25% 地图宽度的位置
                double tx = Math.Clamp(mx + sug.Dx * 0.25, 0.02, 0.98);
                double ty = Math.Clamp(my + sug.Dy * 0.25, 0.02, 0.98);
                var (ok, msg) = Services.AutoPilotService.SetCourse(tx, ty, _settings);
                pilotNote = ok ? $"\n\n🧭 自动航行：{msg}" : $"\n\n🧭 自动航行未下发：{msg}";
            }

            var title = sug.Risk >= 0.7 ? "建议脱离" : (sug.Risk >= 0.5 ? "建议保持距离" : "建议推进");
            var detail = $"航向 {sug.Compass}（{sug.HeadingDeg:000}°），{sug.Speed}\n\n{sug.Reason}" + pilotNote;
            _bubbles.ShowAdvice(title, "航线建议", detail, "本地计算 · 航点交给游戏自动航行");
            VoiceSpeaker.Speak($"建议航向{sug.Compass}，{sug.Speed}");
        }
        catch (Exception ex)
        {
            AppLog.Warn("航线建议失败: " + ex.Message);
        }
    }

    /// <summary>托盘右键菜单。</summary>
    private void ShowTrayMenu()
    {
        try
        {
            var menu = new ContextMenu
            {
                Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            };

            var open = new MenuItem { Header = "打开主界面" };
            open.Click += (_, _) => OpenMainWindowFromTray();
            menu.Items.Add(open);

            var analyze = new MenuItem { Header = "立即分析本局" };
            analyze.Click += (_, _) => { OpenMainWindowFromTray(); _ = RunAutoAnalysisAsync(); };
            menu.Items.Add(analyze);

            var course = new MenuItem { Header = "建议航线（画到小地图）" };
            course.Click += (_, _) => ShowCourseSuggestionNow();
            menu.Items.Add(course);

            // ---- AI 双会话入口（2026-11-14 总装）----
            var pilotAi = new MenuItem { Header = "打开智驾 AI 窗口" };
            pilotAi.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ShowPilotPanel));
            menu.Items.Add(pilotAi);

            var pilot = new MenuItem
            {
                // 标签写实际生效的组合，并说明"热键不可用时这里是唯一入口"。
                // 以前硬编码"（F9 切换）"，用户改了组合或热键被拦截后，菜单还写着 F9，
                // 反而让人以为热键是好的。
                Header = "自动驾驶（" + (_hotkeyUsable ? _hotkeyDisplay + " 切换" : "托盘菜单切换（热键不可用）") + "）",
                IsCheckable = true,
                IsChecked = Services.AutoPilotDriver.Engaged,
            };
            pilot.Click += (_, _) =>
            {
                var msg = Services.AutoPilotDriver.Toggle();
                AppendRunLog("🚗 " + msg);
            };
            menu.Items.Add(pilot);

            // AI 解锁（P0-9 显式解锁闭环）：智驾连续失败上锁后，用户确认已重新接管就点这里。
            var aiUnlock = new MenuItem { Header = "AI 解锁（智驾出错后恢复）" };
            aiUnlock.Click += (_, _) =>
            {
                if (_aiInput == null)
                {
                    AppendRunLog("· AI 解锁：智驾尚未接线，无需解锁");
                    return;
                }
                _aiInput.Unlock();
                AppendRunLog("🔓 AI 智驾已解锁（可重新接管）");
            };
            menu.Items.Add(aiUnlock);

            menu.Items.Add(new Separator());

            var bubble = new MenuItem
            {
                Header = "实时分析气泡",
                IsCheckable = true,
                IsChecked = _settings.EnableLiveBubble,
            };
            bubble.Click += (_, _) =>
            {
                _settings.EnableLiveBubble = bubble.IsChecked;
                BubblePresenter.GloballyEnabled = bubble.IsChecked;
                SettingsStore.Save(_settings);
                AppendRunLog(_settings.EnableLiveBubble ? "气泡已开启（托盘）" : "气泡已关闭（托盘）");
            };
            menu.Items.Add(bubble);

            var voice = new MenuItem
            {
                Header = "语音监听",
                IsCheckable = true,
                IsChecked = _voiceController?.IsRunning == true,
            };
            voice.Click += (_, _) =>
            {
                try
                {
                    _settings.EnableVoiceControl = voice.IsChecked;
                    SettingsStore.Save(_settings);
                    if (voice.IsChecked) InitVoiceControl();
                    else _voiceController?.Stop();
                }
                catch (Exception ex) { AppLog.Warn("托盘切换语音失败: " + ex.Message); }
            };
            menu.Items.Add(voice);

            menu.Items.Add(new Separator());

            var exit = new MenuItem { Header = "退出程序" };
            exit.Click += (_, _) => ExitApplication();
            menu.Items.Add(exit);

            menu.IsOpen = true;
        }
        catch (Exception ex)
        {
            AppLog.Warn("显示托盘菜单失败: " + ex.Message);
        }
    }

    /// <summary>真正退出（托盘菜单入口）。</summary>
    private void ExitApplication()
    {
        try
        {
            _exitingForReal = true;
            _closing = true;
            try { _tray?.Dispose(); _tray = null; } catch { }
            Close();
            Application.Current?.Shutdown();
        }
        catch (Exception ex)
        {
            AppLog.Warn("退出程序失败: " + ex.Message);
        }
    }

    // ================================================================ 主题

    /// <summary>
    /// 应用主色。项目所有高亮都用 `App.xaml` 里的 `AccentBrush` 这个资源键，
    /// 所以换主题色只需要替换这一个 SolidColorBrush，所有引用它的控件自动跟随。
    /// </summary>
    private void ApplyTheme()
    {
        // 深色/浅色：Theme 字段以前是死配置（全项目没人读，界面还写着"浅色未实现"）。
        // 现在交给 ThemeManager 切换资源字典；强调色仍由用户设置驱动，两边互不覆盖。
        try
        {
            Services.ThemeManager.Apply(_settings.Theme);
        }
        catch (Exception ex)
        {
            AppLog.Warn("切换主题失败（已忽略）: " + ex.Message);
        }

        try
        {
            var hex = string.IsNullOrWhiteSpace(_settings.AccentColor) ? "#38BDF8" : _settings.AccentColor;
            var color = (Color)ColorConverter.ConvertFromString(hex)!;
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            Application.Current.Resources["AccentBrush"] = brush;
        }
        catch (Exception ex)
        {
            AppLog.Warn("应用主题色失败（已忽略）: " + ex.Message);
        }
    }

    // ================================================================ 设置页 / 排障页

    private void BuildSettingsPage()
    {
        // 设置页改成独立的 XAML 控件（Views\Pages\SettingsPage）。
        // 之前是在这里用 C# 拼 UI —— 设置项一多就完全没法维护，改一个控件要动一堆行号。
        if (PageSettings.Children.Count > 0) return;   // 只建一次，之后复用（保留用户当前填的内容）

        var page = new Pages.SettingsPage(_settings, _database);
        page.SettingsSaved += () =>
        {
            // 保存后立刻反映到主界面与运行时（模型名、主题色、TTS 参数等）
            UpdateModelStatus();
            ApplyTheme();

            // TTS 参数热生效（含音色）
            VoiceSpeaker.Rate = _settings.VoiceRate;
            VoiceSpeaker.Volume = _settings.VoiceVolume;
            VoiceSpeaker.Enabled = _settings.VoiceSpeakAdvice;
            try
            {
                VoiceSpeaker.VoiceName = _settings.TtsVoiceName ?? "";
            }
            catch (Exception ex)
            {
                AppLog.Warn("应用 TTS 音色失败: " + ex.Message);
            }

            // 语音识别参数热生效：以前保存后不重建 VoiceController，
            // 改唤醒词/阈值必须重启才生效（审计发现的缺陷）。
            RestartVoiceIfNeeded();

            // 热键同样热更新：以前设置页改了组合，RegisterHotKey 仍停留在旧组合，
            // 日志显示新组合、实际行为却是旧组合。
            try { UninitHotkeys(); _ = InitHotkeysAsync(); }
            catch (Exception ex) { AppLog.Warn("热键热更新失败: " + ex.Message); }

            // 游戏路径变更后立刻重扫探针目录；以前目录永久缓存，可能一直读旧版本。
            try { _probe.ResetDirectory(); } catch { }

            // 战力面板 / 收益浮窗 / 内存实验 开关热生效
            SyncPowerOverlay();
            SyncEconomyOverlay();
            if (!_settings.EnableMemoryLab)
            {
                try { _memLab?.Dispose(); } catch { }
                _memLab = null;
            }
            else if (_memLab == null)
            {
                _memLab = new MemoryDiffLab();
                if (_memLab.Attach()) AppendRunLog("🧪 内存差分实验已开启（只读）");
                else AppendRunLog("🧪 内存差分实验未附着（需管理员权限 / 游戏未运行）");
            }

            AppendRunLog("⚙ 设置已保存");
        };
        PageSettings.Children.Add(page);
    }

    /// <summary>
    /// 设置保存后按需重启语音识别：
    /// · 之前没启动、现在勾了"启用语音指令" → 启动
    /// · 引擎类型/唤醒词/阈值变了 → 用新参数重建
    /// 阈值本身若引擎支持热更新，也顺手调一次（避免重建麦克风）。
    /// </summary>
    private void RestartVoiceIfNeeded()
    {
        try
        {
            bool want = _settings.EnableVoiceControl;
            if (!want)
            {
                if (_voiceController != null)
                {
                    try { _voiceController.Stop(); } catch { }
                    try { _voiceController.Dispose(); } catch { }
                    _voiceController = null;
                    AppendRunLog("🎤 语音指令已关闭");
                }
                return;
            }

            double threshold = _settings.VoiceConfidenceThreshold;
            string wake = string.IsNullOrWhiteSpace(_settings.WakeWord) ? "小艺小艺" : _settings.WakeWord;

            if (_voiceController == null)
            {
                InitVoiceControl();           // 走统一的启动流程（内部读设置）
                return;
            }

            // 已启动：先尝试热更新，再判断是否需要重建
            bool needRebuild = !string.Equals(_voiceController.WakeWord, wake, StringComparison.Ordinal);
            _voiceController.UpdateConfidenceThreshold(threshold);
            _voiceController.WakeWord = wake;

            if (needRebuild)
            {
                AppendRunLog($"🎤 唤醒词已更新为「{wake}」");
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("重启语音识别失败: " + ex.Message);
        }
    }


    // ================================================================ 自助排障页

    private void BuildTroubleshootPage()
    {
        DiagList.Children.Clear();
        DiagList.Children.Add(new TextBlock
        {
            Text = "逐项检查环境是否就绪。红色项会说明原因与解决办法。",
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8)),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 12),
            TextWrapping = TextWrapping.Wrap
        });
    }

    private void RefreshTroubleshootPage()
    {
        _ = RefreshTroubleshootPageAsync();
    }

    private async System.Threading.Tasks.Task RefreshTroubleshootPageAsync()
    {
        try
        {
            await System.Threading.Tasks.Task.Run(() =>
            {
{
                BuildTroubleshootPage();
                DiagList.Children.Add(DiagRow("战舰知识库",
                    _database.IsLoaded ? $"✅ 已加载 {_database.TotalCount} 艘" : "❌ 未加载",
                    _database.IsLoaded ? "" : "到「设置 → 主要设置」指定 wows_ships_data_*.json。"));
        
                DiagList.Children.Add(DiagRow("游戏目录",
                    (!string.IsNullOrWhiteSpace(_settings.GamePath) && Directory.Exists(_settings.GamePath)) ? "✅ 已配置" : "❌ 未配置或不存在",
                    string.IsNullOrWhiteSpace(_settings.GamePath) ? "到「设置 → 主要设置」填写游戏根目录。" : ""));
        
                DiagList.Children.Add(DiagRow("AI 凭证",
                    HasAiKey() ? "✅ 已填写" : "❌ 未填写",
                    HasAiKey() ? "" : "到「设置 → 主要设置」填写当前提供方的 API Key / Token。"));
        
                var modInstalled = WowsModInstaller.IsInstalled(_settings.GamePath);
                DiagList.Children.Add(DiagRow("实时数据模组",
                    modInstalled ? "✅ 已安装" : "⬜ 未安装",
                    modInstalled ? "" : "实时花名册/伤害归属不可用。到「设置」安装模组后需重启游戏。"));
        
                var py = SpawnDbUpdater.FindPython(_settings.PythonPath);
                DiagList.Children.Add(DiagRow("Python（回放学习用）",
                    py != null ? $"✅ {py}" : "⬜ 未找到",
                    py == null ? "仅影响局后回放扫描与个人画像，不影响对局中功能。" : ""));
        
                var recognizer = VoiceController.GetInstalledRecognizerInfo();
                DiagList.Children.Add(DiagRow("中文语音引擎",
                    recognizer != null ? $"✅ {recognizer}" : "⬜ 未安装",
                    recognizer == null ? "仅影响语音指令。装中文语音包后重启软件。" : ""));
        
                DiagList.Children.Add(DiagRow("最近日志",
                    $"共 {AppLog.ReadTail(1).Split('\n').Length} 行", "异常时可到「设置 → 其他设置」导出日志反馈。"));
        
                // ---- 内存读取器自检（ModsAPI 拿不到的字段只能走这条路）----
                DiagList.Children.Add(BuildMemoryDiagCard());
            }
            });
        }
        catch (Exception ex) { AppLog.Warn("刷新排障页失败: " + ex.Message); }
    }

    /// <summary>内存读取器诊断卡片：一键附着 + 自检，把结果显示出来。</summary>
    private Border BuildMemoryDiagCard()
    {
        var sp = new StackPanel();

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        });
        head.Children.Add(new TextBlock
        {
            Text = "内存读取（只读）",
            Foreground = Brushes.White,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(head.Children[1], 1);
        sp.Children.Add(head);

        sp.Children.Add(new TextBlock
        {
            Text = "ModsAPI 拿不到位置/航速/配置/敌方当前血量，这些字段客户端本来就收到了，" +
                   "只能从进程内存只读出来。本工具只用 ReadProcessMemory，不写入、不注入、不改游戏。",
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8)),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 15,
            Margin = new Thickness(16, 3, 0, 6),
        });

        var result = new TextBox
        {
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            Height = 120,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 10,
            Margin = new Thickness(0, 6, 0, 6),
            Text = "点下面的按钮检测（需要游戏正在运行）。",
        };

        var btn = new Button
        {
            Content = "🔍 检测内存读取",
            Padding = new Thickness(12, 5, 12, 5),
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = new SolidColorBrush(Color.FromRgb(0x38, 0xBD, 0xF8)),
            Foreground = new SolidColorBrush(Color.FromRgb(0x0B, 0x12, 0x20)),
            Cursor = Cursors.Hand,
        };
        btn.Click += (_, _) =>
        {
            result.Text = "正在附着…";
            try
            {
                _memReader ??= new MemoryReader();
                if (!_memReader.IsAttached && !_memReader.Attach())
                {
                    result.Text = "❌ " + _memReader.LastError;
                    return;
                }
                var ok = _memReader.SelfTest(out var report);
                result.Text = (ok ? "" : "❌ 自检未通过\n") + report;
            }
            catch (Exception ex)
            {
                result.Text = "❌ 检测异常：" + ex.Message;
            }
        };

        sp.Children.Add(btn);
        sp.Children.Add(result);

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x20, 0x2E)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2B, 0x32, 0x47)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Child = sp,
        };
    }

    private bool HasAiKey() => _settings.AiProvider switch
    {
        AiProvider.Glm => !string.IsNullOrWhiteSpace(_settings.GlmApiKey),
        AiProvider.Qwen => !string.IsNullOrWhiteSpace(_settings.QwenApiKey),
        AiProvider.DeepSeek => !string.IsNullOrWhiteSpace(_settings.DeepSeekToken),
        _ => false
    };

    private static Border DiagRow(string title, string status, string hint)
    {
        var ok = status.StartsWith("✅");
        var warn = status.StartsWith("⬜");
        var color = ok ? Color.FromRgb(0x37, 0xD6, 0x7A) : warn ? Color.FromRgb(0xFB, 0x92, 0x3C) : Color.FromRgb(0xF8, 0x71, 0x71);

        var sp = new StackPanel();
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(new Border
        {
            Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
            Background = new SolidColorBrush(color),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0)
        });
        head.Children.Add(new TextBlock
        {
            Text = title,
            Foreground = Brushes.White,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(head.Children[1], 1);
        sp.Children.Add(head);
        sp.Children.Add(new TextBlock
        {
            Text = status,
            Foreground = new SolidColorBrush(color),
            FontSize = 11,
            Margin = new Thickness(16, 3, 0, 0)
        });
        if (!string.IsNullOrEmpty(hint))
            sp.Children.Add(new TextBlock
            {
                Text = hint,
                Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8)),
                FontSize = 10,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16, 2, 0, 0),
                LineHeight = 15
            });

        return new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x20, 0x2E)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x2B, 0x32, 0x47)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 8),
            Child = sp
        };
    }

    // ================================================================ 对外（供小悬浮窗/气泡调用）

    /// <summary>供小悬浮窗「分析一下」按钮调用。</summary>
    public void RequestAnalysis() => _ = RunAutoAnalysisAsync();

    /// <summary>供小悬浮窗显示当前状态摘要。</summary>
    public string StatusSummary => _running
        ? $"{ModeLabel(_mode)}｜{(_modDataMonitor?.InBattle == true ? "对局中" : "等待对局")}"
        : "未启动";
}
