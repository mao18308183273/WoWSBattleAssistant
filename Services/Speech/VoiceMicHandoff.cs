using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services.Voice;

namespace WoWSBattleAssistant.Services.Speech;

/// <summary>
/// 「唤醒 → 麦克风交接 → 回传 → 恢复」状态机。
///
/// ==========================================================================
/// 【需求（用户原话）】
///   喊了「小艺小艺」唤醒之后，我们的语音引擎就暂时不占用麦克风了，
///   麦克风的主动权交给微信输入法；识别完成之后（手动点「停止识别」，
///   或者一段时间没有反应）就自动停止，然后把常开监听还回来。
/// ==========================================================================
///
/// 【它解决的矛盾】
///   · 唤醒词靠 sherpa **常开流式 ASR + 文本匹配**实现（KWS 常驻要吃 68~83% CPU，
///     常开 ASR 只有 15~28%，所以选了后者）；
///   · 但那条常开链路会**一直占着 Windows 默认录音设备**（NAudio 的 WaveInEvent），
///     微信输入法的语音键按下后拿不到麦克风，用户看到的就是「说了一句话，什么都没发生」。
///
///   两个需求天然冲突，只能**在时间上错开**：只有唤醒命中的那一瞬间才把设备交出去，
///   拿到文本（或超时 / 用户手动停止）立刻还回来。这就是本类存在的全部理由。
///
/// 【状态机】
/// <code>
///
///              StartListening()                     唤醒词命中 且 EnableWakeWordHandoff=true
///   Idle ───────────────────────► Listening ───────────────────────────────────┐
///    ▲                              ▲   │                                      │
///    │ Stop()/Dispose()             │   └◄─────────────┐                      ▼
///    │  · 上层要求静音（键盘输入）   │                 │                  HandingOff
///    │  · 恢复监听三次失败           │             Restoring   （await sherpa.Stop 真正完成）
///    │                              │                 ▲                        │
///    └──────────────────────────────┴── Finishing ◄───┴── WeTypeCapturing ◄────┘
///                                        ▲                         （释放延迟 400ms 后开窗）
///                                        └── 拿到文本 / 超时 / 手动停止 / 出错
/// </code>
///
/// 【两条铁律（踩了功能就废）】
///   1. **交接前必须等 sherpa 真正停完**：<c>SherpaSpeechEngine.Stop()</c> 内部是
///      <c>WaveInEvent.StopRecording()</c> → 等 <c>RecordingStopped</c>（≤1.5s）→ <c>Dispose()</c>，
///      只有 Dispose 之后 WinMM 才真正归还设备。不等它就去开微信输入法窗口，
///      用户按 Ctrl+Win 会录到一片静音（而且输入法不会报错）。
///      所以 Stop 放到后台线程跑，并**真的 await 它的完成**；拿不到「已停」的结论就放弃本次交接。
///   2. **任何路径都必须恢复监听**：唤醒一次之后唤醒词永久失效，是这个功能最难排查的故障。
///      所以 <see cref="RunHandoffAsync"/> 用两层 finally 兜底（状态 → 恢复监听 → 复位防重入），
///      恢复时还会先检查「引擎还活着吗 / 上层是不是主动要求静音了」，只在真的该开的时候开。
///
/// 【线程】
///   · 状态迁移、唤醒入口：UI 线程（<see cref="TryBeginHandoff"/> 自己会切）；
///   · sherpa 的 Stop 与恢复启动：**后台线程**（它们会 Join 线程、各自最多等 1.5~2s，放 UI 线程会卡界面）；
///   · 微信输入法听写：它内部自己切 UI 线程（窗口在 UI 线程创建）；
///   · 对外事件（<see cref="StateChanged"/> / <see cref="TextRecognized"/> / <see cref="Info"/>）
///     一律切回 UI 线程触发，订阅方不需要自己 Dispatcher。
/// </summary>
public sealed class VoiceMicHandoff : IDisposable
{
    /// <summary>释放延迟的合法下界（毫秒）。</summary>
    public const int MinReleaseDelayMs = 100;

    /// <summary>释放延迟的合法上界（毫秒）。</summary>
    public const int MaxReleaseDelayMs = 2000;

    /// <summary>捕获超时的合法下界（秒）。</summary>
    public const int MinCaptureTimeoutSec = 5;

    /// <summary>捕获超时的合法上界（秒）。</summary>
    public const int MaxCaptureTimeoutSec = 60;

    /// <summary>设置里没填/填错时用的默认值（与 AppSettings 的默认值保持一致）。</summary>
    public const int DefaultReleaseDelayMs = 400;
    public const int DefaultCaptureTimeoutSec = 20;

    /// <summary>
    /// 等待 sherpa <c>Stop()</c> 完成的最长时间。
    /// Stop 内部自己已经会等「录音线程退出」(1.5s) +「解码线程退出」(2s)，这里再加外壳：
    /// 超过这个时限就说明设备状态不可信，**放弃交接**（宁可这次不开微信输入法窗口，也不能两个进程抢麦）。
    /// </summary>
    private static readonly TimeSpan StopWaitLimit = TimeSpan.FromSeconds(6);

    /// <summary>恢复监听最多试几次。失败 = 唤醒词失效，所以必须重试。</summary>
    private const int RestoreAttempts = 3;

    private readonly Dispatcher _dispatcher;
    private readonly object _gate = new();

    /// <summary>供引擎侧读取**当前**设置（用户在设置页改了开关，不重启也要生效）。</summary>
    private readonly Func<AppSettings> _settingsAccessor;

    /// <summary>启动常开监听（把麦克风拿回来）。由宿主接到 <c>SpeechEngineHost.Start</c>。</summary>
    private readonly Action _startListener;

    /// <summary>停掉常开监听（把麦克风放掉）。由宿主接到 <c>SpeechEngineHost.Stop</c>。</summary>
    private readonly Action _stopListener;

    /// <summary>懒初始化微信输入法通道（不可用时返回 null）。由宿主提供，共用同一个服务实例。</summary>
    private readonly Func<WeTypeVoiceService?> _ensureWeType;

    /// <summary>轮询"引擎现在是否在监听"。null = 没有轮询器（认为 Start 调过就算在听）。</summary>
    private readonly Func<bool>? _isListenerRunning;

    private volatile VoiceHandoffState _state = VoiceHandoffState.Idle;
    private string _stateDetail = "语音未启用";
    private volatile bool _disposed;

    /// <summary>上层要求静音（用户把对话面板切成了键盘输入）。恢复阶段必须尊重它，不能把麦偷偷抢回来。</summary>
    private bool _muteRequested;

    /// <summary>手动「停止识别」/ 外部取消用的取消源（<see cref="RequestStopCapture"/> 触发）。</summary>
    private CancellationTokenSource? _captureCts;

    /// <summary>防重入：0 = 空闲，1 = 有一轮交接在跑。用 Interlocked 而不是锁，因为它要跨 await 存活。</summary>
    private int _handoffBusy;

    /// <summary>轮询到的"引擎没在跑"的连续次数（连续 2 次才把 Listening 改成 Idle，防抖动）。</summary>
    private int _idlePollHits;

    /// <summary>
    /// 状态变化（**在 UI 线程触发**）。参数：新状态 + 给人看的中文说明。
    /// 订阅方（对话面板 / 主窗口）据此切换「等待唤醒 / 已交给微信输入法 / 正在识别」这些文案。
    /// </summary>
    public event Action<VoiceHandoffState, string>? StateChanged;

    /// <summary>
    /// 语音文本拿到了（**在 UI 线程触发**）。
    ///
    /// ⚠ 只负责把文本送到上层，**不自动发送**：让用户在输入框里确认或回车，
    /// 否则一句误识别就直接把话发出去（还白花一次 AI 额度）。
    /// </summary>
    public event Action<string, VoiceCaptureSource>? TextRecognized;

    /// <summary>需要在界面上提示的信息（交接失败原因 / 超时 / 拿到文本，UI 线程触发）。</summary>
    public event Action<string>? Info;

    /// <summary>
    /// 创建状态机。**必须在 UI 线程调用**：它要拿到 UI Dispatcher 才能把后台线程的结果撤回界面。
    /// </summary>
    /// <param name="dispatcher">UI Dispatcher（所有对外事件都从这里发出）。</param>
    /// <param name="settingsAccessor">返回**当前**设置（不要缓存，用户随时可能改开关）。</param>
    /// <param name="startListener">启动常开监听（宿主接到 <c>SpeechEngineHost.Start</c>）。</param>
    /// <param name="stopListener">停止常开监听（宿主接到 <c>SpeechEngineHost.Stop</c>）。</param>
    /// <param name="ensureWeType">懒初始化微信输入法通道；不可用返回 null。</param>
    /// <param name="isListenerRunning">可选：查询引擎此刻是否在监听（用于把 Restoring 收成 Listening）。</param>
    public VoiceMicHandoff(
        Dispatcher dispatcher,
        Func<AppSettings> settingsAccessor,
        Action startListener,
        Action stopListener,
        Func<WeTypeVoiceService?> ensureWeType,
        Func<bool>? isListenerRunning = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _settingsAccessor = settingsAccessor ?? throw new ArgumentNullException(nameof(settingsAccessor));
        _startListener = startListener ?? throw new ArgumentNullException(nameof(startListener));
        _stopListener = stopListener ?? throw new ArgumentNullException(nameof(stopListener));
        _ensureWeType = ensureWeType ?? throw new ArgumentNullException(nameof(ensureWeType));
        _isListenerRunning = isListenerRunning;
    }

    // ===================== 对外只读状态 =====================

    /// <summary>当前状态。</summary>
    public VoiceHandoffState State => _state;

    /// <summary>当前状态的中文说明（可以直接贴到界面状态栏）。</summary>
    public string StateDetail
    {
        get { lock (_gate) return _stateDetail; }
    }

    /// <summary>是不是正在做「一件要把麦克风交给别人的事」（交接 / 捕获 / 收尾 / 恢复）。</summary>
    public bool IsBusy => _state is VoiceHandoffState.HandingOff
                                or VoiceHandoffState.WeTypeCapturing
                                or VoiceHandoffState.Finishing
                                or VoiceHandoffState.Restoring;

    /// <summary>此刻能不能「停止识别」（只有微信输入法捕获阶段才有意义）。</summary>
    public bool CanRequestStop => _state == VoiceHandoffState.WeTypeCapturing;

    /// <summary>状态 → 界面上那句话（与用户描述的三句话一一对应）。</summary>
    public static string DescribeState(VoiceHandoffState state) => state switch
    {
        VoiceHandoffState.Listening => "等待唤醒",
        VoiceHandoffState.HandingOff => "正在把麦克风交给微信输入法…",
        VoiceHandoffState.WeTypeCapturing => "麦克风已交给微信输入法，请在窗口里按 Ctrl+Win 说话",
        VoiceHandoffState.Finishing => "正在识别…",
        VoiceHandoffState.Restoring => "正在恢复唤醒监听…",
        _ => "语音未启用",
    };

    // ===================== 生命周期（由宿主调用） =====================

    /// <summary>
    /// 宿主启动常开监听之后调一次：把状态从 Idle 推到 Listening（如果引擎确实在跑）。
    /// 唤醒词没启用时也会调，这时状态保持 Idle——界面据此显示「语音未启用」。
    /// </summary>
    public void NotifyListenerStarted()
    {
        if (_disposed) return;
        lock (_gate) { if (_handoffBusy != 0) return; }
        if (_isListenerRunning == null || _isListenerRunning())
            Transition(VoiceHandoffState.Listening, "sherpa 常开监听中，等待唤醒");
        else
            Transition(VoiceHandoffState.Idle, "语音未启用");
    }

    /// <summary>宿主停止常开监听之后调一次（用户手动停语音 / 关程序）。</summary>
    public void NotifyListenerStopped()
    {
        if (_disposed) return;
        lock (_gate) { if (_handoffBusy != 0) return; }
        Transition(VoiceHandoffState.Idle, "语音已停止");
    }

    /// <summary>
    /// 上层要求「暂时不要监听」（对话面板切到键盘输入时，宿主会停麦）。
    /// 记下这个意愿：即使此刻正好在交接，恢复阶段也不会把麦克风偷偷抢回去。
    /// </summary>
    public void RequestMute()
    {
        lock (_gate) _muteRequested = true;
        AppLog.Info("[语音交接] 上层要求静音监听（键盘输入模式）");
    }

    /// <summary>
    /// 上层要求「恢复监听」（对话面板关掉 / 切回语音模式）。
    /// 如果当前不在交接中，就按引擎真实状态把显示刷成 Listening。
    /// </summary>
    public void RequestResume()
    {
        lock (_gate) _muteRequested = false;
        AppLog.Info("[语音交接] 上层要求恢复监听");
        RefreshFromListener(force: true);
    }

    // ===================== 唤醒入口 =====================

    /// <summary>
    /// 引擎侧报告「听到唤醒词了」，请求把麦克风交给微信输入法。
    ///
    /// **必须是瞬间返回的**（fire-and-forget）：它可能在 sherpa 的解码线程上被调用，
    /// 一旦在那里 await，就会卡住解码循环——反而拖慢「释放麦克风」这个最要紧的动作。
    /// </summary>
    /// <param name="wakeText">命中的唤醒词（只用于日志）。</param>
    /// <returns>true = 这次唤醒已被本状态机接管（调用方不要再走原来的「唤醒后继续听」路径）。</returns>
    public bool TryBeginHandoff(string? wakeText)
    {
        if (_disposed) return false;

        AppSettings settings;
        try { settings = _settingsAccessor(); }
        catch (Exception ex)
        {
            AppLog.Warn("[语音交接] 读设置失败，按不启用来处理：" + ex.Message);
            return false;
        }

        // 开关关掉 → 完全走原路径（唤醒后 sherpa 继续听），一个字节的行为都不变
        if (!settings.EnableWakeWordHandoff) return false;

        // 上层要静音（键盘输入模式）时不要抢麦
        lock (_gate) { if (_muteRequested) return false; }

        // 防重入："正在 WeTypeCapturing 时又收到唤醒事件"理论上不可能（sherpa 已经停了），
        // 但任何并发调度错误的代价都是两个进程抢同一个麦克风，所以这里硬挡。
        if (Interlocked.CompareExchange(ref _handoffBusy, 1, 0) != 0)
        {
            AppLog.Info("[语音交接] 已有一轮交接在进行，忽略这次的唤醒事件（防重入）");
            return true;      // 仍然"接管"：不能让宿主再走一遍"唤醒后继续听"
        }

        // 后面的流程（状态事件、任务启动）都必须在 UI 线程上：
        // WPF 的 await 续体要回到 UI，而 UI 线程被后台线程阻塞时 BeginInvoke 才排得进去。
        if (!_dispatcher.CheckAccess())
        {
            try
            {
                _dispatcher.BeginInvoke(new Action(() => StartHandoff(settings, wakeText)));
                return true;
            }
            catch
            {
                // Dispatcher 已关闭（程序退出中）：复位并放弃
                Interlocked.Exchange(ref _handoffBusy, 0);
                return false;
            }
        }

        StartHandoff(settings, wakeText);
        return true;
    }

    /// <summary>真正启动一轮交接（UI 线程）。防重入计数已由调用方置位。</summary>
    private void StartHandoff(AppSettings settings, string? wakeText)
    {
        if (_disposed)
        {
            Interlocked.Exchange(ref _handoffBusy, 0);
            return;
        }

        try
        {
            AppLog.Info("[语音交接] 唤醒命中（「" + (string.IsNullOrWhiteSpace(wakeText) ? "?" : wakeText) + "」），开始交接麦克风");
            Transition(VoiceHandoffState.HandingOff, "唤醒词命中，正在释放 sherpa 麦克风");

            // fire-and-forget，但**不是 async void**：异常在 RunHandoffAsync 内部消化。
            _ = RunHandoffAsync(settings);
        }
        catch (Exception ex)
        {
            // 连"启动一轮交接"都失败（例如 Task 创建异常）：必须复位防重入，
            // 否则之后所有唤醒都会被"已有一轮交接在进行"挡掉，等于唤醒词报废。
            AppLog.Error("[语音交接] 启动交接流程失败，已复位状态", ex);
            Interlocked.Exchange(ref _handoffBusy, 0);
            Transition(VoiceHandoffState.Listening, "交接启动失败，继续保持监听");
        }
    }

    // ===================== 手动停止 =====================

    /// <summary>
    /// 「停止识别」按钮：只在 <see cref="VoiceHandoffState.WeTypeCapturing"/> 阶段有效。
    /// 取消后微信输入法的宿主窗口立刻关闭、麦克风立刻还给 sherpa —— 这就是用户要的「手动停止」。
    /// </summary>
    public void RequestStopCapture()
    {
        CancellationTokenSource? cts;
        lock (_gate)
        {
            if (_state != VoiceHandoffState.WeTypeCapturing) return;
            cts = _captureCts;
        }
        try { cts?.Cancel(); } catch { }
        AppLog.Info("[语音交接] 用户点击「停止识别」，结束微信输入法捕获阶段");
    }

    // ===================== 状态机本体 =====================

    /// <summary>
    /// 一轮完整的交接：释放麦克风 → 释放延迟 → 微信输入法捕获 → 收尾 → 恢复监听。
    ///
    /// **两层 finally**：
    ///   · 内层保证「微信输入法窗口一定会关」（取消源一定释放）；
    ///   · 外层保证「监听一定会回来 / 状态一定不会卡死 / 防重入一定会复位」。
    /// </summary>
    private async Task RunHandoffAsync(AppSettings settings)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int releaseDelayMs = ClampReleaseDelay(settings.WakeHandoffReleaseDelayMs);
        int timeoutSec = ClampCaptureTimeoutSec(settings.WakeHandoffCaptureTimeoutSec);
        bool gotText = false;
        bool stoppedByUser = false;

        try
        {
            // ---------- ① HandingOff：真的把麦克风放掉 ----------
            // sherpa.Stop() 要等录音线程退出(≤1.5s) + 解码线程退出(≤2s)再 Dispose WaveInEvent，
            // 所以放后台线程跑；这里 await 的是"任务完成"，不是在 UI 线程上阻塞。
            bool released = await StopListenerAsync("唤醒命中").ConfigureAwait(true);
            if (!released)
            {
                // 释放失败：绝不能开微信输入法窗口（两个进程抢麦必然录不到），直接去恢复监听。
                EmitInfo("这次没能让出麦克风，已取消交接（唤醒词仍然可用）");
                return;
            }

            // ---------- ② 释放延迟：等 Windows 把设备真正还回来 ----------
            // WaveInEvent.Dispose() 关掉的是 WinMM 录音句柄，但驱动/音频引擎是**异步**回收的
            // （蓝牙/USB 声卡还要走一次 profile 切换）。设备还被我们占着的那一瞬间，
            // 微信输入法按下 Ctrl+Win 会录到静音或直接失败，而且它**不会报错**——
            // 用户看到的就是"窗口开了、说了话、没出字"。详见 docs\语音麦克风交接_20261114.md。
            AppLog.Info($"[语音交接] sherpa 已停，等待 {releaseDelayMs}ms 让音频设备真正释放");
            if (releaseDelayMs > 0) await Task.Delay(releaseDelayMs).ConfigureAwait(true);

            // ---------- ③ WeTypeCapturing：打开微信输入法宿主窗口，等用户说话 ----------
            WeTypeVoiceService? svc = _ensureWeType();
            if (svc == null)
            {
                EmitInfo("微信输入法不可用，这次交不了麦克风（唤醒词仍然可用）");
                AppLog.Warn("[语音交接] 微信输入法通道不可用，跳过捕获阶段");
                return;
            }

            string? text;
            {
                using var cts = new CancellationTokenSource();
                lock (_gate) _captureCts = cts;
                try
                {
                    Transition(VoiceHandoffState.WeTypeCapturing,
                        $"微信输入法窗口已打开，请按 Ctrl+Win 说话（最多 {timeoutSec} 秒）");

                    // WeTypeVoiceService 内部已经处理了两件容易踩的事：
                    //   · 诊断日志出现 abort finished_without_text → 立刻收尾（**不会死等满 timeout**）；
                    //   · 用户按 Esc / 点 ✕ → 取消，返回 null 并把 LastEndReason 记成 user_cancelled。
                    // 这里只需要补上「总超时兜底」和「我们自己的停止按钮」。
                    text = await svc.ListenOnceAsync(TimeSpan.FromSeconds(timeoutSec), cts.Token)
                                     .ConfigureAwait(true);
                    stoppedByUser = cts.IsCancellationRequested;
                }
                finally
                {
                    lock (_gate) _captureCts = null;
                }
            }

            gotText = !string.IsNullOrWhiteSpace(text);
            AppLog.Info("[语音交接] 微信输入法捕获结束："
                        + (gotText ? $"拿到 {text!.Length} 字" : "没有文本")
                        + "｜通道结论=" + (string.IsNullOrEmpty(svc.LastEndReason) ? "未知" : svc.LastEndReason));

            // ---------- ④ Finishing：窗口已经关掉（ListenOnceAsync 的 finally 保证），把结果交给上层 ----------
            Transition(VoiceHandoffState.Finishing, "微信输入法窗口已关闭，正在取回识别结果");

            if (gotText)
            {
                string final = text!.Trim();
                EmitInfo("听到（微信输入法）：「" + final + "」");
                try { TextRecognized?.Invoke(final, VoiceCaptureSource.WakeHandoff); }
                catch (Exception ex) { AppLog.Warn("[语音交接] TextRecognized 订阅方异常：" + ex.Message); }
            }
            else
            {
                // 用户没说 / 说了没识别出来 / 自己点了停止：都不是错误，只是这次没有结果。
                EmitInfo("这次没拿到语音文本（" + (stoppedByUser ? "已手动停止" : "没有听到内容") + "）");
            }
        }
        catch (OperationCanceledException)
        {
            AppLog.Info("[语音交接] 捕获阶段被取消");
        }
        catch (Exception ex)
        {
            // 交接链路上任何一处炸了都不能让用户失去唤醒词 —— 记日志，然后照常恢复。
            AppLog.Error("[语音交接] 交接异常（会在 finally 里恢复监听）", ex);
            EmitInfo("语音交接出错：" + ex.Message + "（唤醒监听会自动恢复）");
        }
        finally
        {
            try
            {
                // ---------- ⑤ Restoring：把麦克风拿回来 ----------
                bool shouldRestore, muted;
                lock (_gate)
                {
                    muted = _muteRequested;
                    shouldRestore = !_disposed && !muted && settings.WakeHandoffRestoreListener;
                }

                if (shouldRestore)
                {
                    Transition(VoiceHandoffState.Restoring, "正在重新启动 sherpa 常开监听");
                    await RestoreListenerAsync().ConfigureAwait(true);
                }
                else if (muted)
                {
                    // 上层要静音（键盘输入模式）：麦克风照样要还，只是不重新监听。
                    await StopListenerAsync("上层要求保持静音").ConfigureAwait(true);
                    Transition(VoiceHandoffState.Idle, "监听保持关闭（键盘输入模式）");
                }
                else if (!_disposed)
                {
                    // 设置里关掉了「自动恢复监听」：必须明确告诉用户唤醒词此刻是失效的，
                    // 不能让它默默坏掉（用户会以为是自己喊得不对）。
                    AppLog.Warn("[语音交接] 设置里关闭了「自动恢复监听」；唤醒词在重新打开语音前保持失效");
                    EmitInfo("按设置没有自动恢复监听，唤醒词暂时不可用（重新打开语音即可恢复）");
                    Transition(VoiceHandoffState.Idle, "监听未恢复（设置里关闭了自动恢复）");
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("[语音交接] 恢复阶段异常", ex);
            }
            finally
            {
                // ★ 最要紧的一步：无论上面发生什么，防重入都必须复位，
                //   否则下一次唤醒会被"正在交接中"永久挡掉 —— 唤醒词等于废了。
                Interlocked.Exchange(ref _handoffBusy, 0);
                AppLog.Info($"[语音交接] 本轮交接结束，累计 {sw.ElapsedMilliseconds}ms（" + (gotText ? "有文本" : "无文本") + "）");
            }
        }
    }

    /// <summary>
    /// 在后台线程停掉常开监听，并**等它真的停完**（最多 <see cref="StopWaitLimit"/>）。
    /// 返回 false 表示没能在时限内确认「麦克风已经放掉」。
    /// </summary>
    private async Task<bool> StopListenerAsync(string reason)
    {
        try
        {
            Task stopTask = Task.Run(_stopListener);
            Task finished = await Task.WhenAny(stopTask, Task.Delay(StopWaitLimit)).ConfigureAwait(true);
            if (finished != stopTask)
            {
                AppLog.Warn($"[语音交接] 停止监听超时（{reason}），无法确认麦克风已释放");
                return false;
            }
            await stopTask.ConfigureAwait(true);       // 把内层异常抛给上层 catch
            AppLog.Info($"[语音交接] 监听已停止并释放麦克风（{reason}）");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"[语音交接] 停止监听异常（{reason}）：{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 恢复常开监听。**失败必须重试**：这里失败 = 唤醒词永久失效，是本功能最贵的 bug。
    /// 状态先停在 Restoring，等引擎真的跑起来（或重试成功）才收成 Listening。
    /// </summary>
    private async Task RestoreListenerAsync()
    {
        for (int attempt = 1; attempt <= RestoreAttempts; attempt++)
        {
            try
            {
                // sherpa.Start() 是同步的（模型已驻留内存，重建解码线程通常 <300ms），
                // 但仍然放后台线程：它内部会 Join 旧线程，最长可等 1.5s，UI 线程不能背这个锅。
                await Task.Run(_startListener).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"[语音交接] 恢复监听异常（第 {attempt} 次）：{ex.Message}");
            }

            // 给一小段宽限再确认，避免把「还在启动」误判成「没起来」
            await Task.Delay(150 * attempt).ConfigureAwait(true);
            if (ListenerLooksRunning())
            {
                Transition(VoiceHandoffState.Listening, "sherpa 常开监听已恢复，等待唤醒");
                return;
            }
            AppLog.Warn($"[语音交接] 恢复监听第 {attempt} 次后引擎仍未运行，重试");
        }

        // 三次都没起来：状态如实报成 Idle 并大声记日志，
        // 用户至少知道「喊不醒是因为这个」，而不是以为唤醒词坏了。
        AppLog.Error("[语音交接] 恢复监听连续 3 次失败，唤醒词当前不可用（请检查麦克风是否被其他程序占用）");
        EmitInfo("语音监听没能恢复，唤醒词暂时不可用（麦克风可能被别的程序占着）");
        Transition(VoiceHandoffState.Idle, "⚠ 唤醒监听恢复失败，请重新打开语音");
    }

    /// <summary>引擎此刻看起来是不是在监听（没有轮询器时，Start 调过就算在听）。</summary>
    private bool ListenerLooksRunning()
    {
        try
        {
            var poll = _isListenerRunning;
            return poll == null || poll();
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// 按引擎真实状态刷新 Idle / Listening 显示（UI 线程调用）。
    /// 交接中的状态不被它覆盖，免得把「正在捕获」刷成「等待唤醒」。
    /// </summary>
    /// <param name="force">true = 立即判定（上层明确要求）；false = 连续两次观测到才改（轮询用，防抖动）。</param>
    public void RefreshFromListener(bool force)
    {
        if (_disposed) return;
        lock (_gate) { if (_handoffBusy != 0 || _muteRequested) return; }

        if (ListenerLooksRunning())
        {
            _idlePollHits = 0;
            if (_state != VoiceHandoffState.Listening)
                Transition(VoiceHandoffState.Listening, "sherpa 常开监听中，等待唤醒");
            return;
        }

        if (force)
        {
            _idlePollHits = 2;
        }
        else if (++_idlePollHits < 2)
        {
            return;
        }

        if (_state == VoiceHandoffState.Listening)
            Transition(VoiceHandoffState.Idle, "语音未启用");
    }

    // ===================== 状态迁移 / 事件 =====================

    /// <summary>
    /// 唯一的状态写入口：保证（a）一次迁移只打一行日志；
    /// （b）<see cref="StateChanged"/> 一定在 UI 线程上、且一定在锁外触发（订阅方可以随便调用回来）。
    /// </summary>
    private void Transition(VoiceHandoffState next, string detail)
    {
        VoiceHandoffState prev;
        lock (_gate)
        {
            prev = _state;
            _state = next;
            _stateDetail = detail;
        }

        // 固定成一行，排障时 grep「[语音交接]」就能拉出完整时间线
        AppLog.Info($"[语音交接] {prev} -> {next} 原因={detail}");
        PostToUi(() =>
        {
            try { StateChanged?.Invoke(next, detail); }
            catch (Exception ex) { AppLog.Warn("[语音交接] StateChanged 订阅方异常：" + ex.Message); }
        });
    }

    /// <summary>给界面提示（UI 线程触发，订阅方异常不外溢）。</summary>
    private void EmitInfo(string message)
    {
        AppLog.Info("[语音交接] " + message);
        PostToUi(() =>
        {
            try { Info?.Invoke(message); }
            catch (Exception ex) { AppLog.Warn("[语音交接] Info 订阅方异常：" + ex.Message); }
        });
    }

    /// <summary>切回 UI 线程执行（Dispatcher 已关闭时安静丢弃）。</summary>
    private void PostToUi(Action action)
    {
        try
        {
            if (_dispatcher.CheckAccess()) action();
            else if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(action);
        }
        catch
        {
            // Dispatcher 关闭中（程序退出）：忽略，不能因为界面没了就把状态机带崩
        }
    }

    // ===================== 参数钳制 =====================

    /// <summary>释放延迟钳制到 [<see cref="MinReleaseDelayMs"/>, <see cref="MaxReleaseDelayMs"/>]；非法值回落默认 400ms。</summary>
    public static int ClampReleaseDelay(int ms)
        => ms <= 0 ? DefaultReleaseDelayMs : Math.Clamp(ms, MinReleaseDelayMs, MaxReleaseDelayMs);

    /// <summary>捕获超时钳制到 [<see cref="MinCaptureTimeoutSec"/>, <see cref="MaxCaptureTimeoutSec"/>]；非法值回落默认 20s。</summary>
    public static int ClampCaptureTimeoutSec(int sec)
        => sec <= 0 ? DefaultCaptureTimeoutSec : Math.Clamp(sec, MinCaptureTimeoutSec, MaxCaptureTimeoutSec);

    // ===================== 释放 =====================

    /// <summary>
    /// 停止监听并尽量把麦克风还给系统（程序退出时由宿主调用）。
    /// 顺手取消正在进行的捕获，否则微信输入法的宿主窗口会在退出过程中还挂着。
    /// </summary>
    public void Shutdown()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _captureCts?.Cancel(); } catch { }
        }
        try { _stopListener(); } catch { }
        AppLog.Info("[语音交接] 已关闭");
    }

    public void Dispose() => Shutdown();
}

/// <summary>
/// 麦克风交接的状态。与用户视角的三句话一一对应：
/// 「等待唤醒」/「麦克风已交给微信输入法」/「正在识别」。
/// </summary>
public enum VoiceHandoffState
{
    /// <summary>未启用：没有常开监听（也就没有唤醒词）。</summary>
    Idle = 0,

    /// <summary>sherpa 常开监听中，占着麦克风，等唤醒词。</summary>
    Listening = 1,

    /// <summary>唤醒命中，正在释放 sherpa 的麦克风（等 Stop 真正完成）。</summary>
    HandingOff = 2,

    /// <summary>sherpa 已释放、微信输入法宿主窗口已打开，等用户按 Ctrl+Win 说话。</summary>
    WeTypeCapturing = 3,

    /// <summary>已有结果（文本 / 超时 / 手动停止），正在关闭微信输入法窗口并读取文本。</summary>
    Finishing = 4,

    /// <summary>正在重新启动 sherpa 常开监听。</summary>
    Restoring = 5,
}

/// <summary>这段语音文本来自哪条通道（上层据此决定要不要做回声抑制等）。</summary>
public enum VoiceCaptureSource
{
    /// <summary>本地常开引擎（sherpa / SAPI）直接识别。</summary>
    LocalEngine = 0,

    /// <summary>唤醒词命中后交接给微信输入法、由 TSF 写回宿主窗口的那一句。</summary>
    WakeHandoff = 1,
}
