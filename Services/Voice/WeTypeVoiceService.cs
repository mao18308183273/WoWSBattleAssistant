using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WoWSBattleAssistant.Services.Voice;

/// <summary>
/// 微信输入法（WeType）云端语音识别——「宿主窗口 + 诊断日志」双通道服务。
///
/// ==========================================================================
/// 【这条通道到底在做什么（务必读懂，别理解错）】
/// --------------------------------------------------------------------------
/// 我们**不录音、不采集音频、不向腾讯发送任何数据**。录音、上传、云端识别，
/// 全部是**微信输入法自己**在做（它本来就常驻、本来就要麦克风权限、本来就联网）。
///
/// 我们只做两件事：
///   ① 提供一个**能接收 TSF 文本的窗口**（标准 WPF TextBox）并让它拿到焦点；
///   ② 把识别结果**读回来**：TextBox 内容（主通道）+ 明文诊断日志（辅通道）。
///
/// 微信输入法的 TSF 文本服务（wetype_tip.dll）是一个**标准 Windows 文本服务**，
/// 只会把语音文本写进"当前拥有焦点的 ITextStoreACP"。所以只要用户在我们窗口里说话，
/// 识别结果就会经公开的 TSF 接口落到我们的 TextBox 里——不注入进程、不读进程内存、
/// 不碰私有命名管道协议（研究阶段打通过的 session_v2 这里**完全不用**）、不改输入法配置。
///
/// 为什么要双通道：
///   · TextBox 给**文本内容**（日志里只有长度，没有文本）；
///   · 诊断日志给**会话状态机**（开始了吗？还在说吗？结束了吗？是识别失败还是正常结束？）
///     以及收尾时刻（abort 行比 TextChanged 更能说明"这一句说完了"）。
///   两路互相印证：日志出现 abort 且我们已收到文本 → 立刻交付，不必再等防抖；
///   日志出现 abort 且没有文本 → 明确"没识别出东西"，立即失败而不是空等超时。
///
/// 【诊断日志的事实（实测，见 Tools\_research_wechat_asr\README_v2.md）】
///   %TEMP%\WeTypeVoiceDiagnostic_&lt;宿主PID&gt;.log
///   文件名里的 PID 是**宿主窗口进程的 PID**，也就是**我们自己进程的 PID**
///   （因为 TextBox 在我们进程里，TSF 宿主就是我们）。
///   日志是 UTF-8 明文，事件词汇：
///     ... VoiceCompositionTrace start generation=N
///     ... VoiceCompositionTrace emit utf8_len=30 utf16_len=12 frozen_chars=0 mode=live generation=N
///     ... VoiceCompositionTrace abort reason=final_clipboard_paste generation=N   （正常结束）
///     ... VoiceCompositionTrace abort reason=finished_without_text generation=N   （结束但没文本）
///
/// 【可用性】
///   <see cref="IsAvailable"/> 只做只读检测：微信输入法进程（wetype_server 等）+
///   TSF 注册表项 HKLM\SOFTWARE\Microsoft\CTF\TIP\{86598FB9-...}。
///   不可用 → 返回 false，由 <see cref="Speech.SpeechEngineHost"/> 优雅降级到 Sherpa / SAPI。
///
/// 【线程】
///   · 窗口、DispatcherTimer、所有 UI 操作都在 UI 线程；
///   · 后台只有两件事：日志文件的增量读取（Task.Run + 自己的 CancellationToken）和超时等待
///     （Task.Delay + CancellationToken）；
///   · 后台线程**绝不直接碰 UI**：要改 UI 一律 <c>Dispatcher.BeginInvoke</c>。
///
/// 【不留下僵尸窗口/定时器】
///   每次听写都在 try/finally 里统一清理：停 DispatcherTimer、取消后台读取、解绑事件、关闭窗口。
///   超时、外部取消、用户按 Esc、订阅方抛异常，走的是同一条 <see cref="CleanupAsync"/> 收尾路径。
/// ==========================================================================
/// </summary>
public sealed class WeTypeVoiceService : IDisposable
{
    // ===================== 公开常量 / 判定 =====================

    /// <summary>微信输入法 TSF 文本服务（TIP）的 CLSID。只用于**只读**检测它是否注册。</summary>
    public const string WeTypeTipClsid = "{86598FB9-66A2-463E-B9C2-AEB906D477AD}";

    private const string TipRegistryKey = @"SOFTWARE\Microsoft\CTF\TIP\" + WeTypeTipClsid;

    /// <summary>能证明"微信输入法在跑"的进程名（引擎 / 渲染 / 服务 / TSF 侧组件）。</summary>
    private static readonly string[] WeTypeProcessNames =
    {
        "wetype_server", "wetype_renderer", "wetype_service", "wetype_update", "wetype_tip",
    };

    /// <summary>一句话说完的判定：TextBox 静默超过这么久且已有文本 → 认为说完了。</summary>
    private static readonly TimeSpan DebounceInterval = TimeSpan.FromMilliseconds(800);

    /// <summary>诊断日志轮询间隔。</summary>
    private static readonly TimeSpan LogPollInterval = TimeSpan.FromMilliseconds(150);

    /// <summary>开窗后，等多长时间再"补一次焦点"（输入法激活可能慢于窗口显示）。</summary>
    private static readonly TimeSpan RefocusDelay = TimeSpan.FromMilliseconds(350);

    /// <summary>
    /// final_clipboard_paste 场景的文本落地宽限：剪贴板粘贴比 abort 行略晚，
    /// 等这么久再决定要不要交付（只在这段窗口内抢收，不延长整体超时）。
    /// </summary>
    private static readonly TimeSpan ClipboardGrace = TimeSpan.FromMilliseconds(250);

    private static readonly Regex RxStart = new(@"VoiceCompositionTrace\s+start\b", RegexOptions.Compiled);
    private static readonly Regex RxEmit = new(@"VoiceCompositionTrace\s+emit\b.*?utf8_len=(\d+)", RegexOptions.Compiled);
    private static readonly Regex RxUtf16Len = new(@"utf16_len=(\d+)", RegexOptions.Compiled);
    private static readonly Regex RxGeneration = new(@"generation=(\d+)", RegexOptions.Compiled);
    private static readonly Regex RxAbort = new(@"VoiceCompositionTrace\s+abort\b(?:\s+reason=(\S+))?", RegexOptions.Compiled);

    private readonly Dispatcher _dispatcher;
    private readonly object _gate = new();

    /// <summary>串行化听写：同一时刻只允许一个宿主窗口，否则两个窗口抢焦点必然互相打架。</summary>
    private readonly SemaphoreSlim _listenGate = new(1, 1);

    private volatile bool _disposed;

    /// <summary>最近一次检测结论（给上层做状态显示，避免反复查进程表）。</summary>
    private volatile bool _lastAvailable;

    /// <summary>最近一次检测的说明文字（哪个进程缺失 / 注册表缺失）。</summary>
    private volatile string _lastAvailabilityDetail = "尚未检测";

    public WeTypeVoiceService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    /// <summary>
    /// 流式中间结果（每收到一次增量就触发一次）。
    ///
    /// 订阅方注意：本事件在 **UI 线程**触发；但为了万无一失，
    /// 从内部后台路径转发时也会经 Dispatcher，订阅方拿到的永远是 UI 线程。
    /// 文本是**已清理**的当前全文（不是增量片段），直接拿去显示即可。
    /// </summary>
    public event Action<string>? PartialText;

    /// <summary>状态变化（开窗 / 开始识别 / 收到 / 超时 / 取消），给人看的中文描述。</summary>
    public event Action<string>? StatusChanged;

    /// <summary>最近一次听写是否拿到文本（用于判断"到底是用户没说，还是这条通道坏了"）。</summary>
    public bool LastListenSucceeded { get; private set; }

    /// <summary>最近一次听写的结束原因（日志里的 abort reason，或超时/取消）。</summary>
    public string LastEndReason { get; private set; } = string.Empty;

    /// <summary>最近一次检测的说明（哪里不满足）。</summary>
    public string AvailabilityDetail => _lastAvailabilityDetail;

    /// <summary>本进程的诊断日志路径（宿主 PID = 我们自己）。不保证已存在。</summary>
    public static string DiagnosticLogPath => Path.Combine(
        Path.GetTempPath(),
        "WeTypeVoiceDiagnostic_" + Environment.ProcessId.ToString() + ".log");

    // ===================== 可用性检测 =====================

    /// <summary>
    /// 微信输入法云语音通道此刻能不能用。
    ///
    /// 只做**只读**检测（查进程 + 查注册表），不启动任何东西、不改任何配置：
    ///   · 进程：任一 wetype_* 在跑（最常见的是 wetype_server.exe）；
    ///   · 注册表：TSF 文本服务已注册（HKLM\SOFTWARE\Microsoft\CTF\TIP\{86598FB9-...}）。
    /// 两者**或**关系：有的机器 TIP 由服务进程按需拉起，启动瞬间看不到 wetype_tip.exe，
    /// 只查进程会误判成"没装"；反过来个别环境读 HKLM 受限，只查注册表也会误判。
    ///
    /// 这是同步方法（查进程表约 1~5ms），上层在状态刷新里可以安全调用。
    /// </summary>
    public bool IsAvailable => DetectAvailability(out string detail, out bool processOk, out bool tipOk, _lastAvailable);

    /// <summary>带详情的可用性检测（设置页/排障用）。每次都会真正查一遍。</summary>
    public bool CheckAvailability(out string detail)
    {
        bool ok = DetectAvailability(out detail, out bool processOk, out bool tipOk, false);
        if (!ok)
        {
            AppLog.Warn("微信输入法语音不可用：" + detail);
        }
        // 记录一次，让 IsAvailable 后续走缓存时语义一致（进程刚起来时下一轮会自然刷新）
        _lastAvailable = ok;
        _lastAvailabilityDetail = detail;
        return ok;
    }

    /// <summary>核心检测。cachedProcessSeen = 上次是否见过进程（只影响"进程没找到"时的复活判定）。</summary>
    private bool DetectAvailability(out string detail, out bool processOk, out bool tipOk, bool cachedProcessSeen)
    {
        processOk = IsWeTypeProcessRunning();
        tipOk = IsTipRegistered();

        if (processOk && tipOk)
        {
            detail = "微信输入法在运行，TSF 文本服务已注册";
            return true;
        }
        if (processOk && !tipOk)
        {
            detail = "微信输入法进程在运行，但没有找到 TSF 注册项（" + TipRegistryKey + "）——可能被精简版安装包裁掉了语音/TSF 组件";
            return true; // 进程在跑就已经有相当大的成功率，允许尝试
        }
        if (!processOk && tipOk)
        {
            detail = "TSF 已注册，但微信输入法进程没在运行（启动微信输入法后再试）";
            // 上次见过进程说明它刚退出/正在重启；仍然继续尝试（若进程真没起来，听写会正常超时失败）
            return cachedProcessSeen;
        }
        detail = "未检测到微信输入法（进程与 TSF 注册项都没有）：当前机器上这条通道不可用";
        return false;
    }

    /// <summary>是否有任一微信输入法进程在运行。</summary>
    public static bool IsWeTypeProcessRunning()
    {
        foreach (string name in WeTypeProcessNames)
        {
            try
            {
                var procs = Process.GetProcessesByName(name);
                if (procs.Length == 0) continue;
                foreach (var p in procs) p.Dispose();
                return true;
            }
            catch
            {
                // 进程枚举偶发权限异常：当成"这一项看不到"，继续查下一个
            }
        }
        return false;
    }

    /// <summary>微信输入法的 TSF 文本服务是否已注册（只读查询 HKLM，32/64 视图都查）。</summary>
    public static bool IsTipRegistered()
    {
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var key = baseKey.OpenSubKey(TipRegistryKey);
                    if (key != null) return true;
                }
                catch
                {
                    // 权限/视图不支持：忽略
                }
            }
        }
        return false;
    }

    /// <summary>给上层/设置页用的一行说明。</summary>
    public string DescribeAvailability()
    {
        bool ok = CheckAvailability(out string detail);
        return (ok ? "可用｜" : "不可用｜") + detail;
    }

    // ===================== 听一句话 =====================

    /// <summary>
    /// 开窗、等用户说一句话、返回识别文本、关窗。这是核心对外接口。
    ///
    /// 参数：
    ///   timeout —— 整次听写的最长等待时间（含"用户还没开口"的时间）。超时后返回 null。
    ///   ct      —— 外部取消（程序退出 / 用户关掉面板）。取消时同样立刻关窗清理。
    ///
    /// 返回值：清理后的识别文本；超时、取消、用户按 Esc、通道不可用、识别失败 → null。
    /// **正常失败不会抛异常**（异常只可能来自调用方传 null dispatcher 这类编程错误），
    /// 上层可以放心 await。
    ///
    /// 主通道（TextBox）与辅通道（诊断日志）的协同见本类顶部说明与 <see cref="ListenCoreAsync"/>。
    /// </summary>
    public async Task<string?> ListenOnceAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        if (_disposed) return null;
        if (timeout <= TimeSpan.Zero) timeout = TimeSpan.FromSeconds(15);

        // 串行化：前一次听写还没结束就再来一次，直接排队等（而不是两个窗口互相抢焦点）
        bool gateTaken = false;
        try
        {
            await _listenGate.WaitAsync(ct).ConfigureAwait(false);
            gateTaken = true;
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        try
        {
            if (_disposed) return null;
            return await ListenCoreAsync(timeout, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            LastListenSucceeded = false;
            LastEndReason = "cancelled";
            EmitStatus("微信输入法语音：已取消");
            return null;
        }
        catch (Exception ex)
        {
            LastListenSucceeded = false;
            LastEndReason = "error";
            AppLog.Error("微信输入法语音听写异常", ex);
            EmitStatus("微信输入法语音出错：" + ex.Message);
            return null;
        }
        finally
        {
            if (gateTaken)
            {
                try { _listenGate.Release(); } catch { }
            }
        }
    }

    /// <summary>
    /// 听写主流程。所有"清理"都收敛在 finally 里，任何分支都不会留下窗口或定时器。
    /// </summary>
    private async Task<string?> ListenCoreAsync(TimeSpan timeout, CancellationToken externalCt)
    {
        // 1) 可用性：不可用就别开窗了，直接失败让上层降级
        if (!IsAvailable)
        {
            LastListenSucceeded = false;
            LastEndReason = "unavailable";
            EmitStatus("微信输入法语音不可用：" + _lastAvailabilityDetail);
            return null;
        }

        // 2) 准备日志监听（辅通道）：先记下当前文件长度，只读"开窗之后"的新内容
        string logPath = DiagnosticLogPath;
        long logOffset = GetLogLengthOrZero(logPath);
        EmitStatus("微信输入法语音：准备听写（宿主窗口 PID " + Environment.ProcessId + "，诊断日志 " + Path.GetFileName(logPath) + "）");

        // 3) 内部取消源：外部取消 / 超时 / 日志显示"结束但没文本" / 用户 Esc，全部汇到这里
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        CancellationToken token = cts.Token;

        // 主通道状态
        var textGate = new object();
        string rawTextBox = string.Empty;      // TextBox 原文
        string lastPartial = string.Empty;     // 上次向上报告的部分结果
        string lastAbortReason = string.Empty;

        // 辅通道状态（只被日志轮询线程写，主流程只读"结束原因"这一路经，用 lock 保护）
        var logState = new LogSessionState();

        TaskCompletionSource<string?> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        WeTypeVoiceWindow? window = null;
        DispatcherTimer? debounce = null;
        Task? logTask = null;
        Task? timeoutTask = null;

        try
        {
            // ---- 3.1 开窗（必须回到 UI 线程）----
            window = await ShowWindowAsync().ConfigureAwait(false);
            if (window == null)
            {
                LastListenSucceeded = false;
                LastEndReason = "window_failed";
                EmitStatus("微信输入法语音：宿主窗口创建失败（Dispatcher 可能已关闭）");
                return null;
            }
            WeTypeVoiceWindow win = window;

            // ---- 3.2 防抖定时器：800ms 内 TextBox 没有新内容 = 一句话说完了 ----
            debounce = CreateDebounceTimer(() =>
            {
                lock (textGate)
                {
                    if (completion.Task.IsCompleted) return;
                    string candidate = WeTypeTextCleaner.Clean(rawTextBox);
                    if (candidate.Length == 0) return;          // 空内容不交付，继续等
                    completion.TrySetResult(candidate);
                }
            });

            // ---- 3.3 主通道：TextBox.TextChanged ----
            win.TextObserved += (_, text) =>
            {
                lock (textGate)
                {
                    if (completion.Task.IsCompleted) return;
                    rawTextBox = text ?? string.Empty;
                    string cleaned = WeTypeTextCleaner.Clean(rawTextBox);
                    // 有内容才算"真的收到了东西"（语音组合进行中可能先出现空格/零宽字符）
                    if (cleaned.Length > 0 && cleaned != lastPartial)
                    {
                        lastPartial = cleaned;
                        TryRaisePartial(cleaned);
                    }
                }
                try { debounce?.Stop(); debounce?.Start(); } catch { }
            };

            // ---- 3.4 用户取消（Esc / ✕） ----
            win.CancelRequested += (_, _) =>
            {
                EmitStatus("微信输入法语音：用户取消");
                lastAbortReason = "user_cancelled";
                try { cts.Cancel(); } catch { }
            };

            // ---- 3.5 辅通道：轮询诊断日志 ----
            logTask = Task.Run(() => PollLogAsync(
                logPath,
                logOffset,
                logState,
                onAbort: (state, reason) =>
                {
                    lock (textGate) lastAbortReason = reason;
                    // 日志说"结束了"：这是最可靠的收尾信号。
                    //   · final_clipboard_paste：最终文本走**剪贴板粘贴**落到宿主，
                    //     所以 abort 行出现时 TextBox 可能还差最后一跳 → 给 250ms 宽限再收；
                    //   · finished_without_text：明确没有识别结果 → 立刻收尾，让上层马上降级，
                    //     不要傻等满 timeout。
                    _ = CompleteAfterGraceAsync(
                        completion, textGate, () => rawTextBox,
                        IsClipboardPasteReason(reason) ? ClipboardGrace : TimeSpan.Zero,
                        state.Generation, state.EmitCount, state.LastUtf16Len);
                },
                token));

            // ---- 3.6 焦点：Show 之后补一次（输入法激活可能慢一帧以上）----
            PostToUi(() => win.FocusInput());
            _ = Task.Delay(RefocusDelay, token).ContinueWith(t =>
            {
                if (!t.IsCanceled) PostToUi(() => win.FocusInput());
            }, TaskScheduler.Default);

            EmitStatus("微信输入法语音：窗口已打开，请按住 Ctrl+Win 说话（Esc 取消）");

            // ---- 3.7 等：完成 / 超时 / 取消 ----
            timeoutTask = Task.Delay(timeout, CancellationToken.None);
            Task finished = await Task.WhenAny(completion.Task, timeoutTask, Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false);

            if (finished == completion.Task)
            {
                string? result = await completion.Task.ConfigureAwait(false);
                string cleaned = WeTypeTextCleaner.Clean(result);
                if (cleaned.Length > 0)
                {
                    LastListenSucceeded = true;
                    LastEndReason = string.IsNullOrEmpty(lastAbortReason) ? "text" : lastAbortReason;
                    EmitStatus("微信输入法语音：收到 " + cleaned.Length + " 字");
                    return cleaned;
                }

                LastListenSucceeded = false;
                LastEndReason = string.IsNullOrEmpty(lastAbortReason) ? "no_text" : lastAbortReason;
                EmitStatus("微信输入法语音：没有识别出文本（" + LastEndReason + "）");
                return null;
            }

            if (finished == timeoutTask)
            {
                LastListenSucceeded = false;
                LastEndReason = "timeout";
                EmitStatus("微信输入法语音：等待超时（" + (int)timeout.TotalSeconds + "s 内没说完一句话）");
                return null;
            }

            // 剩下的就是 token 被取消（外部取消，或日志确认"结束但没文本"）
            LastListenSucceeded = false;
            LastEndReason = string.IsNullOrEmpty(lastAbortReason) ? "cancelled" : lastAbortReason;
            EmitStatus("微信输入法语音：已结束（" + LastEndReason + "）");
            return null;
        }
        finally
        {
            // ---- 统一收尾：任何分支都走这里 ----
            // 顺序很重要：先取消后台任务 → 停定时器 → 解绑+关窗。
            try { cts.Cancel(); } catch { }

            try
            {
                if (logTask != null) await Task.WhenAny(logTask, Task.Delay(600)).ConfigureAwait(false);
            }
            catch { }

            try
            {
                if (window != null)
                {
                    WeTypeVoiceWindow w = window;
                    await InvokeOnUiAsync(() =>
                    {
                        try { debounce?.Stop(); } catch { }
                        try { w.DetachAndClose(); } catch { }
                    }).ConfigureAwait(false);
                }
                else
                {
                    try { debounce?.Stop(); } catch { }
                }
            }
            catch { }

            debounce = null;
            window = null;
            _ = timeoutTask; // 已无法取消的 Delay，任务本身会自然结束，不持有窗口/定时器引用
        }
    }

    /// <summary>
    /// 辅通道会话状态。只被日志轮询线程写；主流程通过 <see cref="LogAbortInfo"/> 读一次"结束原因"。
    ///
    /// 说明为什么单独建对象而不是几个 bool：日志解析需要知道"这次会话的 start 出现过没有"，
    /// 否则 emit/abort 行会在窗口开出来的瞬间被误认为"上一次会话残留"而忽略。
    /// </summary>
    private sealed class LogSessionState
    {
        public volatile bool Started;
        public int Generation = -1;
        public int EmitCount;
        public int LastUtf8Len;
        public int LastUtf16Len;
    }

    /// <summary>
    /// 给"到点再判定一次"用：等 grace 之后，如果还没有拿到结果，就按当前 TextBox 内容收尾。
    /// 唯一目的：解决 final_clipboard_paste 的竞态——剪贴板粘贴的文本会比 abort 行晚一点点进入 TextBox。
    ///
    /// 只在**有文本**时抢先完成；没有文本就什么都不做，让主流程继续等防抖/超时兜底
    /// （不能在这里判失败，因为 finished_without_text 之后输入法仍可能补一次文本落地）。
    /// </summary>
    private static async Task CompleteAfterGraceAsync(
        TaskCompletionSource<string?> completion,
        object gate,
        Func<string> getRawText,
        TimeSpan grace,
        int generation,
        int emitCount,
        int lastUtf16Len)
    {
        try
        {
            if (grace > TimeSpan.Zero) await Task.Delay(grace).ConfigureAwait(false);
            lock (gate)
            {
                if (completion.Task.IsCompleted) return;
                string candidate = WeTypeTextCleaner.Clean(getRawText());
                if (candidate.Length == 0) return;
                try
                {
                    AppLog.Info($"微信语音｜日志确认会话结束：generation={generation} emit={emitCount} " +
                                $"日志长度={lastUtf16Len} 字符 / TextBox {candidate.Length} 字符");
                }
                catch { }
                completion.TrySetResult(candidate);
            }
        }
        catch
        {
            // 收尾路径，异常忽略
        }
    }

    /// <summary>是不是"走剪贴板粘贴落地"的结束原因（此时文本落地比 abort 行略晚）。</summary>
    private static bool IsClipboardPasteReason(string? reason)
        => reason != null && reason.Contains("clipboard", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 辅通道：从 offset 开始增量读诊断日志，解析 start / emit / abort。
    ///
    /// 【共享与编码的两个坑（都在 Demo 里踩过）】
    ///   · FileShare 必须含 ReadWrite|Delete，否则会**阻塞输入法自己的日志写入**；
    ///   · 用 FileStream + UTF8Encoding(emitBOM:false)，并按"只处理完整行"的方式推进 offset，
    ///     否则多字节汉字被截断在两次读之间会解出乱码。
    ///
    /// 日志文件可能还不存在（微信输入法首次在本进程用语音时才创建），所以这里要容忍"文件稍后出现"。
    /// </summary>
    private static Task PollLogAsync(
        string logPath,
        long startOffset,
        LogSessionState state,
        Action<LogSessionState, string> onAbort,
        CancellationToken token)
    {
        return Task.Run(async () =>
        {
            long offset = startOffset;
            var buffer = new byte[64 * 1024];
            var decoder = new UTF8Encoding(false, false);
            var lineCarry = new StringBuilder();

            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (File.Exists(logPath))
                    {
                        using var fs = new FileStream(logPath, FileMode.Open, FileAccess.Read,
                            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
                        if (fs.Length < offset)
                        {
                            // 文件被轮转/重建：从新文件开头重新跟
                            offset = 0;
                            lineCarry.Clear();
                        }
                        if (fs.Length > offset)
                        {
                            fs.Seek(offset, SeekOrigin.Begin);
                            int read = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length), token).ConfigureAwait(false);
                            if (read > 0)
                            {
                                offset += read;
                                string chunk = decoder.GetString(buffer, 0, read);
                                lineCarry.Append(chunk);

                                // 只处理完整行：把最后一段（可能被截断）留到下一轮
                                string all = lineCarry.ToString();
                                int lastNl = all.LastIndexOf('\n');
                                if (lastNl >= 0)
                                {
                                    string complete = all.Substring(0, lastNl);
                                    lineCarry.Clear();
                                    lineCarry.Append(all, lastNl + 1, all.Length - lastNl - 1);

                                    foreach (string rawLine in complete.Split('\n'))
                                    {
                                        string line = rawLine.TrimEnd('\r');
                                        if (line.Length == 0) continue;
                                        if (ParseLogLine(line, state, onAbort))
                                        {
                                            // 已经拿到 abort：本次听写不需要再看日志了
                                            return;
                                        }
                                    }
                                }
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch
                {
                    // 文件被占用/权限/瞬时 IO 错误：下一轮重试，绝不把异常抛给听写主流程
                }

                try
                {
                    await Task.Delay(LogPollInterval, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }, token);
    }

    /// <summary>
    /// 解析一行日志。返回 true 表示这一行是"本次会话的结束行"（abort），调用方可以停止轮询。
    ///
    /// 只认 <c>VoiceCompositionTrace</c> 这一族事件；<c>VoiceWholeCompositionFallback</c> 之类
    /// 只含 session/generation 的行**不**能当成 start（它会在会话前后都出现，会造成误判）。
    /// </summary>
    private static bool ParseLogLine(
        string line,
        LogSessionState state,
        Action<LogSessionState, string> onAbort)
    {
        try
        {
            if (!line.Contains("VoiceCompositionTrace", StringComparison.Ordinal)) return false;

            if (RxStart.IsMatch(line))
            {
                if (!state.Started)
                {
                    state.Started = true;
                    Match mGen = RxGeneration.Match(line);
                    if (mGen.Success && int.TryParse(mGen.Groups[1].Value, out int gen)) state.Generation = gen;
                    AppLog.Info("微信语音｜诊断日志：语音会话开始 generation=" + state.Generation);
                }
                return false;
            }

            Match mEmit = RxEmit.Match(line);
            if (mEmit.Success)
            {
                if (int.TryParse(mEmit.Groups[1].Value, out int utf8Len))
                {
                    state.EmitCount++;
                    state.LastUtf8Len = utf8Len;
                    Match mU16 = RxUtf16Len.Match(line);
                    if (mU16.Success && int.TryParse(mU16.Groups[1].Value, out int u16)) state.LastUtf16Len = u16;
                }
                return false;
            }

            Match mAbort = RxAbort.Match(line);
            if (mAbort.Success)
            {
                string reason = mAbort.Groups[1].Success ? mAbort.Groups[1].Value : "unknown";
                AppLog.Info($"微信语音｜诊断日志：语音会话结束 reason={reason} emit={state.EmitCount} " +
                            $"最终长度={state.LastUtf16Len} 字符");
                onAbort(state, reason);
                return true;
            }

            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>取日志文件当前长度（不存在/读不到 → 0）。</summary>
    private static long GetLogLengthOrZero(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            return fi.Exists ? fi.Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    // ===================== UI 线程辅助 =====================

    /// <summary>在 UI 线程创建并显示宿主窗口（后台线程绝不直接碰 WPF）。</summary>
    private Task<WeTypeVoiceWindow?> ShowWindowAsync()
    {
        var tcs = new TaskCompletionSource<WeTypeVoiceWindow?>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    var w = new WeTypeVoiceWindow();

                    // 定位：优先放在主屏右下角（战斗时最小的干扰区域），否则居中
                    try
                    {
                        var area = SystemParameters.WorkArea;
                        w.WindowStartupLocation = WindowStartupLocation.Manual;
                        w.Left = Math.Max(area.Left + 8, area.Right - w.Width - 24);
                        w.Top = Math.Max(area.Top + 8, area.Bottom - w.Height - 24);
                    }
                    catch
                    {
                        w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
                    }

                    w.Show();
                    w.FocusInput();
                    tcs.TrySetResult(w);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            }));
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }

        // 加个超时：Dispatcher 万一卡住（例如正在播放模态对话框），不要无限等
        return WaitWithTimeout(tcs.Task, TimeSpan.FromSeconds(3));
    }

    /// <summary>给"必须回到 UI 线程才能做"的清理动作用；UI 线程已关闭时直接返回，不抛。</summary>
    private Task InvokeOnUiAsync(Action action)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            {
                tcs.TrySetResult(false);
                return Task.CompletedTask;
            }
            _dispatcher.BeginInvoke(new Action(() =>
            {
                try { action(); } catch { }
                tcs.TrySetResult(true);
            }), DispatcherPriority.Normal);
        }
        catch
        {
            tcs.TrySetResult(false);
        }
        // 清理不能无限等：200ms 内没排到就直接往下走
        return WaitWithTimeout(tcs.Task, TimeSpan.FromMilliseconds(200));
    }

    private void PostToUi(Action action)
    {
        try
        {
            if (_dispatcher.CheckAccess()) action();
            else if (!_dispatcher.HasShutdownStarted) _dispatcher.BeginInvoke(action);
        }
        catch
        {
            // Dispatcher 已关闭（程序退出中），忽略
        }
    }

    /// <summary>流式部分结果：统一在 UI 线程抛出，订阅方不必自己切线程。</summary>
    private void TryRaisePartial(string text)
    {
        PostToUi(() =>
        {
            try { PartialText?.Invoke(text); } catch (Exception ex) { AppLog.Warn("微信语音 PartialText 订阅者异常：" + ex.Message); }
        });
    }

    private void EmitStatus(string text)
    {
        try { AppLog.Info("微信语音｜" + text); } catch { }
        PostToUi(() => { try { StatusChanged?.Invoke(text); } catch { } });
    }

    /// <summary>创建防抖定时器（必须在 UI 线程调用，因为用的是窗口所属 Dispatcher）。</summary>
    private DispatcherTimer CreateDebounceTimer(Action onElapsed)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
        {
            Interval = DebounceInterval,
        };
        timer.Tick += (s, _) =>
        {
            try
            {
                if (s is DispatcherTimer t) t.Stop();   // 一次性：先停再回调，避免回调里又触发
            }
            catch { }
            try { onElapsed(); } catch (Exception ex) { AppLog.Warn("微信语音防抖回调异常：" + ex.Message); }
        };
        return timer;
    }

    private static async Task<T> WaitWithTimeout<T>(Task<T> task, TimeSpan timeout)
    {
        Task finished = await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false);
        if (finished != task) return default!;
        return await task.ConfigureAwait(false);
    }

    // ===================== 生命周期 =====================

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_gate)
        {
            // _listenGate 不 Dispose：可能还有一次听写在 finally 里 Release，Dispose 会让它抛
        }
    }
}

/// <summary>
/// 微信语音文本清理器。
///
/// 需要处理的现实情况（都来自双通道实测）：
///   ① 首尾空白、全角空格、「」引号外的零宽字符；
///   ② 日志残留：万一有实现把诊断日志一行也写进了输入框（调试版/手滑复制），
///      要把 <c>… emit utf8_len=30 utf16_len=12 …</c>、<c>VoiceCompositionTrace</c> 这类片段摘掉；
///   ③ 双通道重复：TSF 增量写法 + 剪贴板整段粘贴可能造成同一句出现两遍（"你好你好"），
///      要把"整串是自身重复"的情况折叠成一份；
///   ④ 中文标点（，。？！、；：）必须保留，绝不能像指令识别那样把它们当噪声删掉。
///
/// 公开成独立静态类是为了能单独写单元测试/在排除故障时直接调用。
/// </summary>
public static class WeTypeTextCleaner
{
    /// <summary>日志行的特征片段：出现这些就说明有日志内容混进来了。</summary>
    private static readonly string[] LogMarkers =
    {
        "VoiceCompositionTrace", "VoiceWholeCompositionFallback", "utf8_len=", "utf16_len=",
        "frozen_chars=", "mode=live", "abort reason=", "generation=", "WeTypeVoiceDiagnostic",
    };

    private static readonly Regex RxEmitFragment = new(
        @"\bemit\s+utf8_len\s*=\s*\d+.*$", RegexOptions.Compiled);

    private static readonly Regex RxLenFragment = new(
        @"\b(?:utf8_len|utf16_len|frozen_chars|generation)\s*=\s*\d+", RegexOptions.Compiled);

    private static readonly Regex RxTimestamp = new(
        @"^\d{4}-\d{2}-\d{2}\s+\d{2}:\d{2}:\d{2}(?:[.,]\d{1,7})?\s+pid=\d+\s*", RegexOptions.Compiled);

    private static readonly Regex RxZeroWidth = new(@"[\u200B-\u200F\uFEFF\u00AD]", RegexOptions.Compiled);

    private static readonly Regex RxSpaces = new(@"[ \t\u00A0\u3000]+", RegexOptions.Compiled);

    private static readonly Regex RxPunctSpaces = new(@"\s+([，。！？、；：）」』】》])", RegexOptions.Compiled);
    private static readonly Regex RxOpenPunctSpaces = new(@"([（「『【《])\s+", RegexOptions.Compiled);

    /// <summary>
    /// 清理识别文本。入参为 null/空白时返回空串（调用方据此判断"还没有结果"）。
    /// </summary>
    public static string Clean(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string s = raw;

        // ① 零宽字符 & 统一换行
        s = RxZeroWidth.Replace(s, string.Empty);
        s = s.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ');

        // ② 日志残留：整行是日志 → 丢弃该行；片段 → 摘掉
        if (ContainsLogMarker(s))
        {
            var kept = new StringBuilder();
            foreach (string piece in s.Split(' '))
                kept.Append(piece).Append(' ');
            string joined = kept.ToString();

            // 时间戳 + pid 前缀
            joined = RxTimestamp.Replace(joined, string.Empty);
            // emit 之后到行尾的内容都是日志
            joined = RxEmitFragment.Replace(joined, string.Empty);
            // 剩下的 key=value 片段
            joined = RxLenFragment.Replace(joined, string.Empty);
            s = joined;
        }

        // ③ 双通道重复："你好你好" → "你好"；"船舶在五点钟方向船舶在五点钟方向" → 一遍
        s = CollapseWholeRepeat(s);

        // ④ 空白规整（中文标点两侧不留空格，标点保留）
        s = RxSpaces.Replace(s, " ");
        s = RxPunctSpaces.Replace(s, "$1");
        s = RxOpenPunctSpaces.Replace(s, "$1");
        s = s.Trim().Trim(' ', '\t');

        return s;
    }

    /// <summary>是否含有诊断日志的特征片段。</summary>
    public static bool ContainsLogMarker(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (string marker in LogMarkers)
            if (text.Contains(marker, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>
    /// 折叠"整串是同一段重复 N 遍"的情况（只处理 N = 2~4，长度 ≥ 4 才做）。
    ///
    /// 只折叠**完整重复**，不做"字符挤压"——中文里"慢慢""看看""谢谢"都很正常，
    /// 真正需要处理的是双通道把整句送了两遍，而不是正常的叠字。
    /// </summary>
    public static string CollapseWholeRepeat(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        string s = text.Trim();
        int len = s.Length;
        if (len < 4) return s;

        for (int parts = 2; parts <= 4; parts++)
        {
            if (len % parts != 0) continue;
            int unit = len / parts;
            if (unit < 2) continue;
            string head = s.Substring(0, unit);
            bool allSame = true;
            for (int i = 1; i < parts; i++)
            {
                if (!string.Equals(s.Substring(i * unit, unit), head, StringComparison.Ordinal))
                {
                    allSame = false;
                    break;
                }
            }
            if (allSame) return head.Trim();
        }
        return s;
    }
}
