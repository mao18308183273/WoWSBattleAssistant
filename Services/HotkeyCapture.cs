using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Input;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 按键录制捕获（需求 4）：让玩家"按一下"就把组合键录下来，而不是从几个预设里挑。
///
/// 【为什么必须用低层键盘钩子，而不是 WPF 的 KeyDown / PreviewKeyDown】
/// 用户在**游戏里**按热键（全屏、游戏窗口有焦点），本程序的 WPF 窗口根本收不到键盘消息。
/// 只有 <c>WH_KEYBOARD_LL</c>（SetWindowsHookEx 的全局钩子）能在游戏拿到按键**之前**看到它。
///
/// 【为什么必须抑制按键（回调里 return 1）】
/// 录制过程中玩家按 F9 时，游戏不该同时收到 F9 —— 否则"录一个键"就顺手在游戏里发了一条消息、
/// 放了一次炮。所以捕获期间命中"组合键"的那次按键**消费掉**，不传下去。
///
/// 【为什么钩子必须装在专用线程上（本类最关键的设计）】
/// <c>WH_KEYBOARD_LL</c> 的钩子函数由**安装它的那个线程**通过消息泵回调
/// （低级钩子的回调排在安装线程的消息队列里）。如果把钩子装在 UI 线程：
///   · UI 线程一旦卡住（比如在读 16MB 的知识库 JSON），全系统的键盘输入都会跟着卡；
///   · 回调里做任何耗时操作也会拖慢所有键盘输入（低级钩子是全局的）。
/// 所以这里开一个专用线程：自己 SetWindowsHookEx → 跑 GetMessage 消息泵 → 自己 UnhookWindowsHookEx。
///
/// 【怎么保证 UnhookWindowsHookEx 一定被执行（不残留钩子）】
/// 四道保险叠在一起，缺一道就可能留下"看不见的钩子"让全系统键盘变慢：
///   ① <b>finally 兜底</b>：<see cref="CaptureLoop"/> 用 try/finally 包住整个消息泵，任何异常都走 Unhook。
///   ② <b>结束即卸载</b>：每个按键回调里先检查"这次是不是该结束了"（录到合法组合 / 按 ESC / 失败），
///      该结束就立刻 <c>PostThreadMessage(WM_QUIT)</c> 让消息泵退出，而不是"等下一个人再退出"。
///   ③ <b>看门狗</b>：<see cref="Stop"/> / <see cref="Dispose"/> 先打信号，若专用线程 1500ms 内没退出
///      就直接对它 <c>PostThreadMessage(WM_QUIT)</c>，再等 1500ms；仍不退出才<strong>放弃等待</strong>并记 Error
///      （此时线程栈上的 finally 仍会在它自己退出时执行，但调用方不会再被卡住）。
///   ④ <b>超时自动取消</b>：<see cref="CaptureTimeout"/>（默认 15 秒）到点自动取消录制，
///      避免玩家撇下对话框、钩子一直挂着。
///
/// 【录制规则】
///   · 至少一个修饰键（Ctrl/Alt/Shift/Win），否则提示「请至少组合一个修饰键」
///   · 只按修饰键不算完成（玩家还在组合中），只更新预览
///   · ESC 取消录制
///   · 不允许 Win 键：Win+某键会被系统抢（Win+D 桌面、Win+L 锁定），录了也用不了
///   · 单键（没修饰键）不合法；纯粹的组合键会被**消费**掉，不会传给游戏
///
/// 用法：
/// <code>
/// using var capture = new HotkeyCapture();
/// capture.Preview += text => TxtPreview.Text = text;      // 「Ctrl + Alt + F9」实时预览
/// capture.Completed += result => { ... 检查冲突 + 注册 ... };
/// capture.Cancelled += (reason, timedOut) => { ... };
/// capture.BeginCapture(myCallback, myCancelCallback);     // 15 秒内没按就自动取消
/// </code>
/// </summary>
public sealed class HotkeyCapture : IDisposable
{
    // ===================== Win32 常量 =====================

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int WM_QUIT = 0x0012;

    private const int VK_ESCAPE = 0x1B;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;      // Alt
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_LSHIFT = 0xA0;
    private const int VK_RSHIFT = 0xA1;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RCONTROL = 0xA3;
    private const int VK_LMENU = 0xA4;
    private const int VK_RMENU = 0xA5;

    /// <summary>钩子的最低合法虚拟键码 / 最高虚拟键码（RegisterHotKey 只接受 1~254）。</summary>
    private const int MinVirtualKey = 1;
    private const int MaxVirtualKey = 0xFE;

    /// <summary>KBDLLHOOKSTRUCT.flags 里的注入标志位（SendInput 注入的按键）。</summary>
    private const uint LLKHF_INJECTED = 0x10;
    private const uint LLKHF_LOWER_IL_INJECTED = 0x02;

    // ===================== P/Invoke =====================

    /// <summary>HOOKPROC：低级钩子回调。必须保持强引用，否则被 GC 回收后回调地址失效 → 进程崩溃。</summary>
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessageW(uint idThread, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
        public uint wMsg;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KBDLLHOOKSTRUCT
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    // ===================== 对外类型 =====================

    /// <summary>录制成功的结果。</summary>
    /// <param name="Modifiers"><see cref="HotkeyManager.ModAlt"/> 等按位或（已去掉 Win）。</param>
    /// <param name="VirtualKey">主键的虚拟键码。</param>
    /// <param name="Display">给人看的文本，如 <c>Ctrl+Alt+F9</c>。</param>
    /// <param name="Id">可直接当 <see cref="HotkeyManager"/> 的 id 用（小写，如 <c>ctrl+alt+f9</c>）。</param>
    public sealed record CaptureResult(uint Modifiers, uint VirtualKey, string Display, string Id);

    /// <summary>预览状态（玩家正在按，还没凑齐合法组合）。</summary>
    public enum PreviewState
    {
        /// <summary>只按了修饰键，或还没按键。</summary>
        Partial,
        /// <summary>组合合法，松开即可完成。</summary>
        Valid,
        /// <summary>组合不合法（含 Win 键 / 裸键）。</summary>
        Invalid,
    }

    /// <summary>
    /// 实时预览。<see cref="Text"/> 形如「Ctrl + Alt + F9」，
    /// <see cref="State"/> 区分"还在组合中 / 合法 / 不合法"。
    /// </summary>
    public sealed record PreviewInfo(string Text, PreviewState State, uint Modifiers, uint VirtualKey);

    // ===================== 事件 =====================

    /// <summary>
    /// 实时预览：玩家每按一个键就触发一次（含只按修饰键）。
    /// **回调可能不在 UI 线程**（低层钩子跑在专用线程上），订阅者需要自己切回 UI 线程。
    /// 内部已捕获订阅者异常，不会打断钩子回调。
    /// </summary>
    public event Action<PreviewInfo>? Preview;

    /// <summary>录制成功。<paramref name="result"/> 已按规则校验（至少一个修饰键、无 Win、键码合法）。</summary>
    public event Action<CaptureResult>? Completed;

    /// <summary>录制被取消。参数：原因（给玩家看的中文）、是否因为超时。</summary>
    public event Action<string, bool>? Cancelled;

    // ===================== 状态 =====================

    /// <summary>默认录制超时：15 秒没有按键就自动取消，避免钩子一直挂着。</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    /// <summary>专用线程启动后多久内必须装好钩子（超时视为安装失败）。</summary>
    private static readonly TimeSpan HookInstallTimeout = TimeSpan.FromSeconds(3);

    /// <summary>停止时等专用线程退出的时长（第一轮）。</summary>
    private static readonly TimeSpan StopJoinTimeout = TimeSpan.FromMilliseconds(1500);

    /// <summary>强制 PostThreadMessage(WM_QUIT) 后再等的时长（第二轮）。</summary>
    private static readonly TimeSpan StopForceTimeout = TimeSpan.FromMilliseconds(1500);

    private readonly object _sync = new();

    private Thread? _hookThread;
    private volatile uint _hookThreadId;
    private volatile bool _installFailed;
    private string? _installError;
    private readonly ManualResetEventSlim _installed = new(false);

    /// <summary>钩子句柄。只由专用线程写、由专用线程 finally 读，其它线程只用来判断"装没装上"。</summary>
    private volatile IntPtr _hookHandle;

    /// <summary>回调委托的强引用（防止 GC 回收导致回调地址悬空）。</summary>
    private LowLevelKeyboardProc? _proc;

    private volatile bool _recording;
    private volatile bool _disposed;

    /// <summary>
    /// 取消信号：Stop/Dispose 打信号，超时线程也打信号。
    /// 用 volatile + 消息泵里的短超时 GetMessage 实现 —— 不用 CancellationTokenSource，
    /// 免得在钩子回调里触发的取消动作反过来等钩子线程自己（自锁）。
    /// </summary>
    private volatile bool _cancelRequested;

    /// <summary>本次录制的回调（取消时为 null）。</summary>
    private Action<uint, uint>? _onCaptured;
    private Action? _onCancelled;

    /// <summary>超时定时器（System.Threading.Timer，回调不在 UI 线程）。</summary>
    private Timer? _timeoutTimer;

    /// <summary>当前按下的修饰键状态（只在钩子线程上读写）。</summary>
    private bool _ctrlDown, _altDown, _shiftDown, _winDown;

    /// <summary>是否正在录制。</summary>
    public bool IsRecording => _recording;

    /// <summary>捕获超时（可改；录制开始时取值）。</summary>
    public TimeSpan CaptureTimeout { get; set; } = DefaultTimeout;

    /// <summary>
    /// 是否抑制（吃掉）录到的按键，默认 true。
    /// 设为 false 时按键会继续传给游戏 —— 只在排障时用（例如验证"钩子有没有真的看到按键"）。
    /// </summary>
    public bool SuppressKeys { get; set; } = true;

    /// <summary>
    /// 是否忽略注入的按键（SendInput 合成，默认 true）。
    /// 忽略可以避免 <see cref="HotkeyManager.SelfTestAsync"/> 之类自动注入的按键被当成用户操作录进来。
    /// </summary>
    public bool IgnoreInjectedKeys { get; set; } = true;

    /// <summary>当前钩子是否真的挂在系统里（诊断用，给自测脚本看状态）。</summary>
    public bool IsHookInstalled => _hookHandle != IntPtr.Zero;

    // ===================== 对外 API =====================

    /// <summary>
    /// 开始录制。
    ///
    /// 重复调用是**幂等**的：先 <see cref="Stop"/> 上一次，再开始新的。
    /// 钩子安装失败时立刻回调 <paramref name="onCancelled"/>（并记日志），不会留下半开状态。
    /// </summary>
    /// <param name="onCaptured">录到合法组合时回调（参数：修饰键、虚拟键码）。在钩子线程上调用。</param>
    /// <param name="onCancelled">取消 / 失败 / 超时时回调（无参数）。在钩子线程或定时器线程上调用。</param>
    public void BeginCapture(Action<uint, uint> onCaptured, Action onCancelled)
    {
        if (onCaptured == null) throw new ArgumentNullException(nameof(onCaptured));

        ObjectDisposedException.ThrowIf(_disposed, this);

        // 幂等：先停掉上一次
        Stop(silent: true);

        lock (_sync)
        {
            _onCaptured = onCaptured;
            _onCancelled = onCancelled;
            _cancelRequested = false;
            _installFailed = false;
            _installError = null;
            _hookHandle = IntPtr.Zero;
            _hookThreadId = 0;
            _ctrlDown = _altDown = _shiftDown = _winDown = false;

            // 钩子回调委托必须活到卸载为止（存字段 = 强引用）
            _proc = HookCallback;

            _installed.Reset();
            _recording = true;

            var thread = new Thread(CaptureLoop)
            {
                IsBackground = true,           // 后台线程：主程序退出时不会因为它卡住
                Name = "HotkeyCapture-Hook",
            };
            _hookThread = thread;
            thread.Start();
        }

        // 等钩子装好（最多 3 秒）。在 UI 线程上这里是"阻塞等待"，但通常 1~5ms 就装好了。
        var ok = _installed.Wait(HookInstallTimeout);

        if (!ok)
        {
            // 线程起不来 / 卡住：主动取消，避免留下"录制中"的假状态
            _cancelRequested = true;
            _installFailed = true;
            _installError = $"钩子线程 {HookInstallTimeout.TotalSeconds:0} 秒内没有启动完成";
            AppLog.Warn("按键录制：" + _installError);
            FinishCancel(timedOut: false, reason: "无法启动按键钩子（线程启动超时）。" +
                                                   "可以继续用「测试注册」或直接选择预设组合。");
            return;
        }

        if (_installFailed)
        {
            FinishCancel(timedOut: false, reason: "按键钩子安装失败：" + (_installError ?? "未知原因") +
                                                   "。可以继续用「测试注册」或直接选择预设组合。");
            return;
        }

        // 起超时定时器：到点自动取消（避免钩子一直挂着）
        var timeout = CaptureTimeout <= TimeSpan.Zero ? DefaultTimeout : CaptureTimeout;
        _timeoutTimer?.Dispose();
        _timeoutTimer = new Timer(_ => OnTimeout(), null, timeout, Timeout.InfiniteTimeSpan);

        AppLog.Info($"按键录制已开始（超时 {(int)timeout.TotalSeconds} 秒，含 ESC 取消；钩子线程 id={_hookThreadId}）");
    }

    /// <summary>
    /// 停止录制（会卸载钩子并等专用线程退出）。可重复调用；未在录制时静默返回。
    /// 若确实在录制，会触发一次 <see cref="Cancelled"/>。
    /// </summary>
    /// <param name="silent">true = 不触发 <see cref="Cancelled"/>（用于"开始新录制前先停旧的"）。</param>
    public void Stop(bool silent = false)
    {
        Thread? thread;
        lock (_sync)
        {
            if (!_recording) return;
            _recording = false;
            _cancelRequested = true;
            thread = _hookThread;
            _hookThread = null;
        }

        try { _timeoutTimer?.Dispose(); } catch { }
        _timeoutTimer = null;

        JoinHookThread(thread);

        // 触发回调（silent 时不触发，避免"开始新录制"也弹一次取消）
        if (!silent)
        {
            var cb = _onCancelled;
            _onCaptured = null;
            _onCancelled = null;
            if (cb != null)
            {
                try { cb(); }
                catch (Exception ex) { AppLog.Warn("按键录制取消回调异常: " + ex.Message); }
            }
            AppLog.Info("按键录制已取消（用户主动停止）");
        }
        else
        {
            _onCaptured = null;
            _onCancelled = null;
        }
    }

    /// <summary>释放：停止录制、卸载钩子、释放定时器。可重复调用。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { Stop(silent: true); }
        catch (Exception ex) { AppLog.Warn("释放按键录制失败: " + ex.Message); }
        try { _installed.Dispose(); } catch { }
        try { _timeoutTimer?.Dispose(); } catch { }
        _timeoutTimer = null;
    }

    // ===================== 专用线程：装钩子 + 消息泵 + 卸载 =====================

    /// <summary>
    /// 钩子专用线程的主体。整个函数被 try/finally 包住 ——
    /// 无论正常退出、异常、还是被 Stop 打信号，finally 里都一定执行 UnhookWindowsHookEx。
    /// </summary>
    private void CaptureLoop()
    {
        IntPtr hook = IntPtr.Zero;
        try
        {
            _hookThreadId = GetCurrentThreadId();

            // 低级钩子的 hMod：本进程的模块句柄（托管 exe 用 GetModuleHandle(null)）。
            var module = GetModuleHandleW(null);
            hook = SetWindowsHookExW(WH_KEYBOARD_LL, _proc!, module, 0);
            if (hook == IntPtr.Zero)
            {
                var err = Marshal.GetLastWin32Error();
                _installError = $"SetWindowsHookEx(WH_KEYBOARD_LL) 返回 0（Win32 {err}：{DescribeWin32(err)}）。" +
                                "常见原因：目标进程权限更高（游戏以管理员运行而本程序不是），或被安全软件拦截";
                _installFailed = true;
                AppLog.Warn("按键录制：" + _installError);
                return;   // finally 里 hook 仍是 0，不会误调用 Unhook
            }

            _hookHandle = hook;
            _installed.Set();
            AppLog.Info($"按键钩子已安装（WH_KEYBOARD_LL，线程 {_hookThreadId}，句柄 0x{hook.ToInt64():X}）");

            // ===== 消息泵：低级钩子的回调靠它投递 =====
            // 用带超时的 GetMessage（通过 PeekMessage 等待）而不是阻塞式 GetMessage，
            // 这样即使没人按键，也能每 100ms 检查一次"是不是该退出了"。
            var msg = default(MSG);
            while (true)
            {
                if (_cancelRequested || !_recording) break;

                // PM_REMOVE = 1；等待 100ms
                if (!PeekMessageW(out msg, IntPtr.Zero, 0, 0, PM_REMOVE))
                {
                    Thread.Sleep(20);
                    continue;
                }

                if (msg.wMsg == WM_QUIT) break;

                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            _installFailed = (_hookHandle == IntPtr.Zero);
            _installError = $"{ex.GetType().Name}: {ex.Message}";
            AppLog.Error("按键录制线程异常（将卸载钩子）", ex);
        }
        finally
        {
            // ① 兜底卸载：只要装上了就一定要摘掉
            var handle = _hookHandle;
            _hookHandle = IntPtr.Zero;
            if (handle != IntPtr.Zero)
            {
                try
                {
                    if (UnhookWindowsHookEx(handle))
                        AppLog.Info($"按键钩子已卸载（句柄 0x{handle.ToInt64():X}）");
                    else
                        AppLog.Error($"卸载按键钩子失败（句柄 0x{handle.ToInt64():X}，" +
                                     $"Win32 {Marshal.GetLastWin32Error()}）—— 钩子可能残留");
                }
                catch (Exception ex)
                {
                    AppLog.Error("卸载按键钩子抛异常", ex);
                }
            }

            _proc = null;
            _hookThreadId = 0;
            _installed.Set();
        }
    }

    private const uint PM_REMOVE = 0x0001;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PeekMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax,
                                           uint wRemoveMsg);

    // ===================== 钩子回调 =====================

    /// <summary>
    /// 低级键盘钩子回调（在专用线程上执行）。
    ///
    /// 铁律：这里面的任何异常都不能冒泡出去 —— 冒到 Win32 回调边界会直接崩进程
    /// （低级钩子回调没有托管异常处理）。所以整个函数体包在 try/catch 里。
    /// </summary>
    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode < 0) return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            if (!_recording) return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            var vk = (int)info.vkCode;

            bool injected = (info.flags & (LLKHF_INJECTED | LLKHF_LOWER_IL_INJECTED)) != 0;
            if (injected && IgnoreInjectedKeys) return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            int msg = wParam.ToInt32();
            bool isDown = msg is WM_KEYDOWN or WM_SYSKEYDOWN;
            bool isUp = msg is WM_KEYUP or WM_SYSKEYUP;

            // ---- ESC：取消录制（按下即取消，抬起也吃掉） ----
            if (vk == VK_ESCAPE)
            {
                if (isDown) Cancel(reason: "已按 ESC 取消录制。", timedOut: false);
                return SuppressKeys ? (IntPtr)1 : CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            }

            // ---- 修饰键：只更新状态 + 预览，不算完成 ----
            if (TryClassifyModifier(vk, out var modifierBit))
            {
                // Win 键按下优先处理：它虽然是修饰键，但录进去一定不可用
                if (modifierBit == HotkeyManager.ModWin)
                {
                    if (isDown)
                    {
                        _winDown = true;
                        EmitPreview(vk, PreviewState.Invalid);
                        Cancel(reason: "请不要在热键里用 Win 键（Win+D / Win+L 等会被系统抢先响应）。请换 Ctrl / Alt / Shift 组合。",
                               timedOut: false);
                        return SuppressKeys ? (IntPtr)1 : CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                    }
                    if (isUp) _winDown = false;
                    return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                }

                if (isDown)
                {
                    if (modifierBit == HotkeyManager.ModControl) _ctrlDown = true;
                    else if (modifierBit == HotkeyManager.ModAlt) _altDown = true;
                    else if (modifierBit == HotkeyManager.ModShift) _shiftDown = true;

                    // 只按修饰键 → 还在组合中，不完成
                    EmitPreview(vk: 0, state: PreviewState.Partial);
                    return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
                }

                if (isUp)
                {
                    if (modifierBit == HotkeyManager.ModControl) _ctrlDown = false;
                    else if (modifierBit == HotkeyManager.ModAlt) _altDown = false;
                    else if (modifierBit == HotkeyManager.ModShift) _shiftDown = false;
                }
                return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            }

            if (!isDown) return CallNextHookEx(_hookHandle, nCode, wParam, lParam);

            // ---- 主键：检查能否组成合法热键 ----
            uint mods = CurrentModifiers();

            if ((mods & HotkeyManager.ModWin) != 0)
            {
                EmitPreview(vk, PreviewState.Invalid);
                // Win 键不放进热键：系统会先吃掉 Win+X，录了也用不了
                Cancel(reason: "请不要在热键里用 Win 键（Win+D / Win+L 等会被系统抢先响应）。请换 Ctrl / Alt / Shift 组合。",
                       timedOut: false);
                return SuppressKeys ? (IntPtr)1 : CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            }

            if (vk < MinVirtualKey || vk > MaxVirtualKey)
            {
                // 媒体键等 RegisterHotKey 不接受：给提示但不结束录制（玩家可以继续按别的键）
                EmitPreview(vk, PreviewState.Invalid);
                return SuppressKeys ? (IntPtr)1 : CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            }

            if (mods == 0)
            {
                // 裸键：不合法，提示后继续等玩家补修饰键
                EmitPreview(vk, PreviewState.Invalid);
                return SuppressKeys ? (IntPtr)1 : CallNextHookEx(_hookHandle, nCode, wParam, lParam);
            }

            // ---- 合法组合：完成录制 ----
            EmitPreview(vk, PreviewState.Valid);
            Complete(mods, (uint)vk);
            return SuppressKeys ? (IntPtr)1 : CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }
        catch (Exception ex)
        {
            // 回调里绝不能让异常出去（会崩进程）。记日志后放行这个按键。
            try { AppLog.Error("按键钩子回调异常（已忽略该键）", ex); } catch { }
            try { return CallNextHookEx(_hookHandle, nCode, wParam, lParam); } catch { return IntPtr.Zero; }
        }
    }

    /// <summary>把虚拟键码归类成修饰键（左右手版本都算同一个修饰位）。</summary>
    private static bool TryClassifyModifier(int vk, out uint bit)
    {
        switch (vk)
        {
            case VK_CONTROL:
            case VK_LCONTROL:
            case VK_RCONTROL:
                bit = HotkeyManager.ModControl;
                return true;
            case VK_MENU:
            case VK_LMENU:
            case VK_RMENU:
                bit = HotkeyManager.ModAlt;
                return true;
            case VK_SHIFT:
            case VK_LSHIFT:
            case VK_RSHIFT:
                bit = HotkeyManager.ModShift;
                return true;
            case VK_LWIN:
            case VK_RWIN:
                bit = HotkeyManager.ModWin;
                return true;
            default:
                bit = 0;
                return false;
        }
    }

    /// <summary>
    /// 当前修饰键状态：钩子回调里维护的标记位 + <c>GetAsyncKeyState</c> 兜底。
    ///
    /// 为什么要兜底：如果玩家在录制**开始之前**就按着 Ctrl 不放，钩子看不到那次"按下"，
    /// 只看标记位会以为没有修饰键。GetAsyncKeyState 补上这个缺口。
    /// </summary>
    private uint CurrentModifiers()
    {
        uint mods = 0;
        if (_ctrlDown || IsPhysicallyDown(VK_CONTROL)) mods |= HotkeyManager.ModControl;
        if (_altDown || IsPhysicallyDown(VK_MENU)) mods |= HotkeyManager.ModAlt;
        if (_shiftDown || IsPhysicallyDown(VK_SHIFT)) mods |= HotkeyManager.ModShift;
        if (_winDown || IsPhysicallyDown(VK_LWIN) || IsPhysicallyDown(VK_RWIN)) mods |= HotkeyManager.ModWin;
        return mods;
    }

    private static bool IsPhysicallyDown(int vk)
    {
        try { return (GetAsyncKeyState(vk) & 0x8000) != 0; }
        catch { return false; }
    }

    // ===================== 完成 / 取消（都在钩子线程上） =====================

    /// <summary>
    /// 录制成功：先打结束标记 + 让消息泵退出（② 结束即卸载），再回调订阅者。
    ///
    /// 顺序很重要：**先**让消息泵退出（钩子会在 finally 里卸载），**再**回调 ——
    /// 这样订阅者（比如"立刻注册这个热键"）执行时，钩子已经确定摘掉了，
    /// 不会出现"我们自己的钩子把刚注册的热键吃掉"的怪现象。
    /// </summary>
    private void Complete(uint modifiers, uint vk)
    {
        _recording = false;
        _cancelRequested = true;
        PostQuit();

        try { _timeoutTimer?.Dispose(); } catch { }
        _timeoutTimer = null;

        var display = HotkeyManager.Format(modifiers, vk);
        var id = display.Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        var result = new CaptureResult(modifiers, vk, display, id);

        var captured = _onCaptured;
        _onCaptured = null;
        _onCancelled = null;

        AppLog.Info($"按键录制完成：{display}（修饰键 0x{modifiers:X}，vk 0x{vk:X2}）");

        if (captured != null)
        {
            try { captured(modifiers, vk); }
            catch (Exception ex) { AppLog.Warn("按键录制完成回调异常: " + ex.Message); }
        }

        try { Completed?.Invoke(result); }
        catch (Exception ex) { AppLog.Warn("按键录制 Completed 订阅者异常: " + ex.Message); }
    }

    /// <summary>取消录制（ESC / 不合法组合 / 唤醒失败 / 用户点取消）。</summary>
    private void Cancel(string reason, bool timedOut)
    {
        _recording = false;
        _cancelRequested = true;
        PostQuit();
        FinishCancel(timedOut, reason);
    }

    /// <summary>取消后的统一收尾（触发回调 + 事件）。可重复调用（第二次起是空操作）。</summary>
    private void FinishCancel(bool timedOut, string reason)
    {
        try { _timeoutTimer?.Dispose(); } catch { }
        _timeoutTimer = null;

        var cancelled = _onCancelled;
        _onCaptured = null;
        _onCancelled = null;

        if (timedOut)
            AppLog.Info($"按键录制超时自动取消：{reason}");
        else
            AppLog.Info($"按键录制已取消：{reason}");

        if (cancelled != null)
        {
            try { cancelled(); }
            catch (Exception ex) { AppLog.Warn("按键录制取消回调异常: " + ex.Message); }
        }

        try { Cancelled?.Invoke(reason, timedOut); }
        catch (Exception ex) { AppLog.Warn("按键录制 Cancelled 订阅者异常: " + ex.Message); }
    }

    /// <summary>超时定时器回调（定时器线程）：打信号 + 让消息泵退出 + 收尾。</summary>
    private void OnTimeout()
    {
        if (!_recording) return;
        var timeout = CaptureTimeout <= TimeSpan.Zero ? DefaultTimeout : CaptureTimeout;
        // 不足 1 秒时按毫秒报，避免打出「录制超时（0 秒内…）」这种看不出所以然的文案
        var span = timeout.TotalSeconds >= 1
            ? $"{timeout.TotalSeconds:0} 秒"
            : $"{timeout.TotalMilliseconds:0} 毫秒";
        Cancel(reason: $"录制超时（{span}内没有按到组合键），已自动关闭按键监听。", timedOut: true);
    }

    /// <summary>让专用线程的消息泵立刻退出（它退出时 finally 会卸载钩子）。</summary>
    private void PostQuit()
    {
        var tid = _hookThreadId;
        if (tid != 0)
        {
            try { PostThreadMessageW(tid, WM_QUIT, IntPtr.Zero, IntPtr.Zero); }
            catch (Exception ex) { AppLog.Debug("PostThreadMessage(WM_QUIT) 失败: " + ex.Message); }
        }
    }

    /// <summary>
    /// 等专用线程退出，带"兜底再催一次"的逻辑：
    ///   第一轮等 <see cref="StopJoinTimeout"/>；超时则 PostThreadMessage(WM_QUIT) 再等 <see cref="StopForceTimeout"/>；
    ///   仍未退出就不再等（记 Error），避免把 UI 线程卡死 —— 线程自己是后台线程，
    ///   它退出时栈上的 finally 仍会执行卸载。
    /// </summary>
    private void JoinHookThread(Thread? thread)
    {
        if (thread == null) return;

        try
        {
            if (!thread.Join(StopJoinTimeout))
            {
                AppLog.Warn($"按键钩子线程 {StopJoinTimeout.TotalMilliseconds:0}ms 内未退出，强制发送 WM_QUIT 后重试");
                PostQuit();
                if (!thread.Join(StopForceTimeout))
                {
                    // 不再等：即使卡住，也不让调用方（UI 线程）死锁
                    AppLog.Error("按键钩子线程仍未退出（可能卡在钩子回调里）。" +
                                 "钩子是后台线程上的，程序退出时会随进程一起清理；" +
                                 "如果反复出现，请重启本程序并在设置里反馈日志。");
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("等待按键钩子线程退出失败: " + ex.Message);
        }
    }

    // ===================== 预览 =====================

    /// <summary>
    /// 触发一次实时预览：把当前修饰键 + 主键拼成「Ctrl + Alt + F9」。
    /// 只按修饰键时主键传 0，文本就是「Ctrl + Alt + …」。
    /// </summary>
    private void EmitPreview(int vk, PreviewState state)
    {
        string text;
        if (state == PreviewState.Partial || vk == 0)
        {
            var modsOnly = FormatModifiers(CurrentModifiers());
            text = modsOnly.Length > 0 ? modsOnly + " + …" : "（等待按键…）";
        }
        else
        {
            var modsText = FormatModifiers(CurrentModifiers());
            var keyText = HotkeyManager.Format(vk: (uint)vk, modifiers: 0);
            text = modsText.Length > 0 ? $"{modsText} + {keyText}" : keyText;
        }

        var info = new PreviewInfo(text, state, CurrentModifiers(), (uint)vk);
        try { Preview?.Invoke(info); }
        catch (Exception ex) { AppLog.Warn("按键录制预览订阅者异常: " + ex.Message); }
    }

    private static string FormatModifiers(uint mods)
    {
        var parts = new List<string>(4);
        if ((mods & HotkeyManager.ModControl) != 0) parts.Add("Ctrl");
        if ((mods & HotkeyManager.ModAlt) != 0) parts.Add("Alt");
        if ((mods & HotkeyManager.ModShift) != 0) parts.Add("Shift");
        if ((mods & HotkeyManager.ModWin) != 0) parts.Add("Win");
        return string.Join(" + ", parts);
    }

    private static string DescribeWin32(int err) =>
        err > 0 ? new Win32Exception(err).Message : "未知错误";

    // ===================== 诊断 =====================

    /// <summary>
    /// 自测用：装钩子 → 跑一小段消息泵 → 卸载，返回全过程的时间与结果。
    /// 不依赖有人按键，专门用来验证"能装能卸、不残留"。
    /// </summary>
    /// <param name="soakMs">钩子挂着的时间（毫秒）。</param>
    public static HookSelfTestResult SelfTest(int soakMs = 300)
    {
        var sw = Stopwatch.StartNew();
        var errors = new List<string>();
        bool installed = false;
        bool uninstalled = false;
        long hookHandle = 0;

        IntPtr hook = IntPtr.Zero;
        LowLevelKeyboardProc proc = (code, w, l) => CallNextHookEx(IntPtr.Zero, code, w, l);
        try
        {
            hook = SetWindowsHookExW(WH_KEYBOARD_LL, proc, GetModuleHandleW(null), 0);
            if (hook != IntPtr.Zero)
            {
                hookHandle = hook.ToInt64();
                installed = true;

                // 挂着 soakMs，期间跑消息泵（低级钩子的回调要靠它投递）
                var soakEnd = sw.ElapsedMilliseconds + Math.Max(0, soakMs);
                while (sw.ElapsedMilliseconds < soakEnd)
                {
                    if (PeekMessageW(out var m, IntPtr.Zero, 0, 0, PM_REMOVE))
                    {
                        if (m.wMsg == WM_QUIT) break;
                        TranslateMessage(ref m);
                        DispatchMessageW(ref m);
                    }
                    else Thread.Sleep(10);
                }
            }
            else
            {
                errors.Add($"SetWindowsHookEx 返回 0（Win32 {Marshal.GetLastWin32Error()}）");
            }
        }
        catch (Exception ex)
        {
            errors.Add($"{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (hook != IntPtr.Zero)
            {
                try
                {
                    uninstalled = UnhookWindowsHookEx(hook);
                    if (!uninstalled) errors.Add($"UnhookWindowsHookEx 失败（Win32 {Marshal.GetLastWin32Error()}）");
                }
                catch (Exception ex)
                {
                    errors.Add("卸载异常: " + ex.Message);
                }
            }
        }

        sw.Stop();
        return new HookSelfTestResult(installed, uninstalled, hookHandle, sw.Elapsed, errors);
    }

    /// <summary><see cref="SelfTest"/> 的结果。</summary>
    /// <param name="Installed">钩子是否装上。</param>
    /// <param name="Uninstalled">钩子是否卸载成功。</param>
    /// <param name="HookHandle">钩子句柄（0 表示没装上）。</param>
    /// <param name="Elapsed">全过程耗时。</param>
    /// <param name="Errors">错误清单（空 = 正常）。</param>
    public sealed record HookSelfTestResult(
        bool Installed, bool Uninstalled, long HookHandle, TimeSpan Elapsed, IReadOnlyList<string> Errors);
}
