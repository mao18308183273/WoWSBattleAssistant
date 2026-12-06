using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 游戏窗口控制与按键输入。
/// 用途：截小地图前把游戏窗口置前、按 "+" 把小地图缩放到最大（截图更清晰），
/// 截图完成后按 "-" 恢复。
///
/// 【IDA 逆向结论（2026-09-19）】游戏键盘输入走 RawInput 主路径
/// （WndProc → WM_INPUT → os::EventConverter::pushRawEvent，见 sub_140313800），
/// PostMessage WM_KEYDOWN 只产生窗口消息、不产生 RawInput，游戏收不到 →
/// 之前"按 + 无效"的根因。必须用 SendInput（系统把它当作真实硬件输入，
/// 会产生 WM_INPUT），且用 KEYEVENTF_SCANCODE 扫描码模式（最接近真实硬件，
/// 不依赖键盘布局）。游戏窗口需在前台（AttachThreadInput + SetForegroundWindow）。
/// 缩放键双发（主键盘 +/- 与 小键盘 +/-），放大/恢复对称，多按无害（到顶/到底即停）。
/// </summary>
public static class GameInputHelper
{
    // ---- Win32 ----
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowThreadProcessId(IntPtr hWnd, out uint processId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(IntPtr idAttach, IntPtr idAttachTo, bool fAttach);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hWnd);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    /// <summary>屏幕物理像素下的窗口矩形（含边框）。失败返回 Rect.Empty。</summary>
    public static Rect GetWindowScreenRect(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return Rect.Empty;
        try
        {
            if (!GetWindowRect(hwnd, out var r)) return Rect.Empty;
            if (r.Right <= r.Left || r.Bottom <= r.Top) return Rect.Empty;
            return new Rect(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
        }
        catch { return Rect.Empty; }
    }

    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    // 扫描码（硬件）：
    // 主键盘 '=' '+' 共用 scan 0x0D（+ 需 Shift）；主键盘 '-' '_' 共用 scan 0x0C
    // 小键盘 '+' scan 0x4E；小键盘 '-' scan 0x4A；左 Shift scan 0x2A
    private const byte SCAN_EQUALS = 0x0D;
    private const byte SCAN_MINUS = 0x0C;
    private const byte SCAN_NUMPAD_PLUS = 0x4E;
    private const byte SCAN_NUMPAD_MINUS = 0x4A;
    private const byte SCAN_LSHIFT = 0x2A;

    // ---- 自动驾驶用的 WASD 扫描码 ----
    // 必须放在这里（而不是只留在 AutoPilotDriver 里）：ReleaseAll 是"异常兜底"，
    // 只有它认识 W/A/S/D，才能保证方向盘不会在异常路径上卡住。
    public const byte SCAN_W = 0x11;
    public const byte SCAN_A = 0x1E;
    public const byte SCAN_S = 0x1F;
    public const byte SCAN_D = 0x20;

    // ---- 武器 / 消耗品 / 锁定用的扫描码 ----
    //
    // 「智驾」当前只开放方向驾驶，这批键**默认不会动**（见 AiInputExecutor.AllowWeapons，默认 false）；
    // 之所以放在这里而不是散落在 AI 模块里：注入路径只有一条（SendInput + 扫描码），
    // 集中在这里才能保证看门狗/异常兜底认识所有被按下的键。
    public const byte SCAN_1 = 0x02;   // 主键盘 1
    public const byte SCAN_2 = 0x03;   // 主键盘 2
    public const byte SCAN_3 = 0x04;   // 主键盘 3
    public const byte SCAN_4 = 0x05;   // 主键盘 4
    public const byte SCAN_5 = 0x06;   // 主键盘 5
    public const byte SCAN_Q = 0x10;   // 使用当前消耗品
    public const byte SCAN_X = 0x2D;   // 锁定准星下的目标

    /// <summary>方向/油门键：长时间"按住"会直接让船持续转圈，必须被看门狗覆盖。</summary>
    private static readonly byte[] SteeringScans = { SCAN_W, SCAN_A, SCAN_S, SCAN_D };

    // ---- 按住超时看门狗 ----
    //
    // 为什么需要它：SendInput 的 down 已经注入成功、up 却因为进程退出/异常/被拦截而没发出去时，
    // 游戏内那个键就永远处于"按住"状态 —— 自动驾驶里表现为船持续满舵转圈。
    // try/finally 只能覆盖"同一次调用里抛异常"，覆盖不了"进程崩了"和"线程被强杀"，
    // 所以再加一个独立定时器：任何方向/油门键被按住超过 MaxSteeringHoldMs 就强制抬起。
    //
    // ⚠ 只监视 WASD：Alt（小地图扩展信息）与 +/- 是**故意长按**的，
    //   把它们算进看门狗会在截图过程中被强行松开，反而制造 bug。
    private const int MaxSteeringHoldMs = 1200;
    private static readonly object _holdGate = new();
    private static readonly Dictionary<byte, DateTime> _heldSteering = new();
    private static Timer? _holdWatchdog;

    /// <summary>左 Alt 的硬件扫描码。游戏内按住 Alt = 小地图显示舰名/血量等扩展信息。</summary>
    public const byte SCAN_LALT = 0x38;

    /// <summary>
    /// 查找游戏主窗口句柄。
    /// 注意：不能用 Process.MainWindowHandle —— 实测它会返回过期/无效句柄
    /// （游戏多窗口/全屏切换时缓存失效，IsWindow=0）。用 EnumWindows 枚举 +
    /// PID 匹配 + 可见窗口 + 类名 "App"（游戏主窗口类）定位。
    /// </summary>
    public static IntPtr FindGameWindow()
    {
        HashSet<int> gamePids = new();
        foreach (var name in new[] { "WorldOfWarships64", "WorldOfWarships" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                    gamePids.Add(p.Id);
            }
            catch { /* 进程可能已退出 */ }
        }
        if (gamePids.Count == 0) return IntPtr.Zero;

        IntPtr fallback = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindow(hwnd) || !IsWindowVisible(hwnd)) return true;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (!gamePids.Contains((int)pid)) return true;

            var cls = new System.Text.StringBuilder(128);
            GetClassNameW(hwnd, cls, cls.Capacity);
            var className = cls.ToString();

            // 游戏主窗口类名 "App"（实测），优先命中
            if (className.Equals("App", StringComparison.OrdinalIgnoreCase))
            {
                fallback = hwnd;
                return false; // 停止枚举
            }
            if (fallback == IntPtr.Zero) fallback = hwnd;
            return true;
        }, IntPtr.Zero);
        return fallback;
    }

    /// <summary>把游戏窗口激活到前台（若最小化先还原）。用 AttachThreadInput 绕过 Windows 前台锁。</summary>
    public static bool ActivateGameWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (IsIconic(hwnd))
                ShowWindow(hwnd, 9 /*SW_RESTORE*/);

            // AttachThreadInput 组合：让系统认为本线程与游戏线程"同输入状态"，允许抢前台
            var curThread = (IntPtr)GetCurrentThreadId();
            var gameThread = GetWindowThreadProcessId(hwnd, out _);
            bool attached = false;
            if (curThread != gameThread && gameThread != IntPtr.Zero)
            {
                attached = AttachThreadInput(curThread, gameThread, true);
            }
            try
            {
                return SetForegroundWindow(hwnd);
            }
            finally
            {
                if (attached)
                    AttachThreadInput(curThread, gameThread, false);
            }
        }
        catch { return false; }
    }

    // ---- SendInput 扫描码注入（RawInput 能识别的唯一外部注入路径）----

    private static INPUT KeyInput(ushort scan, bool down)
    {
        return new INPUT
        {
            type = 1 /*INPUT_KEYBOARD*/,
            U = new InputUnion
            {
                ki = new KEYBDINPUT
                {
                    wVk = 0,
                    wScan = scan,
                    dwFlags = (down ? 0u : KEYEVENTF_KEYUP) | KEYEVENTF_SCANCODE,
                    time = 0,
                    dwExtraInfo = IntPtr.Zero
                }
            }
        };
    }

    /// <summary>检查 SendInput 实际注入数量；以前只看调用不看结果，注入失败也报"已接管"。</summary>
    private static void SendChecked(INPUT[] inputs, string action)
    {
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
        if (sent != inputs.Length)
            throw new InvalidOperationException(
                $"{action} 注入失败：SendInput 成功 {sent}/{inputs.Length}（错误码 {Marshal.GetLastWin32Error()}）。"
                + "请确认软件与游戏权限一致，且没有第三方拦截器吞键。");
    }

    /// <summary>发送一次按键序列（可选 Shift 修饰），扫描码模式。</summary>
    private static void SendScanKey(byte scan, bool withShift)
    {
        var list = new List<INPUT>();
        if (withShift) list.Add(KeyInput(SCAN_LSHIFT, down: true));
        list.Add(KeyInput(scan, down: true));
        list.Add(KeyInput(scan, down: false));
        if (withShift) list.Add(KeyInput(SCAN_LSHIFT, down: false));
        SendChecked(list.ToArray(), "按键");
    }

    // ---- 鼠标注入（开火 / 转视角）----
    //
    // 和键盘同源：都走 SendInput，系统当作真实硬件输入，游戏 RawInput 才收得到。
    // 注意：这里**只发输入**，不读游戏内存、不碰网络层。
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;

    private static INPUT MouseInput(uint flags, int dx = 0, int dy = 0) => new()
    {
        type = 0 /*INPUT_MOUSE*/,
        U = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = flags } }
    };

    /// <summary>相对移动鼠标（转视角）。dx &gt; 0 向右、dy &gt; 0 向下，单位是系统鼠标计数。</summary>
    public static void MoveMouseRelative(int dx, int dy)
    {
        if (dx == 0 && dy == 0) return;
        SendChecked(new[] { MouseInput(MOUSEEVENTF_MOVE, dx, dy) }, "鼠标移动");
    }

    /// <summary>点一下鼠标左键（主炮开火 / 鱼雷发射）。按下后按住 holdMs，抬起放在 finally。</summary>
    public static bool ClickLeftMouse(int holdMs = 25)
    {
        bool down = false;
        bool upOk = true;
        try
        {
            SendChecked(new[] { MouseInput(MOUSEEVENTF_LEFTDOWN) }, "鼠标按下");
            down = true;
            if (holdMs > 0) Thread.Sleep(holdMs);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"鼠标左键按下失败: {ex.Message}");
            return false;
        }
        finally
        {
            if (down)
            {
                try { SendChecked(new[] { MouseInput(MOUSEEVENTF_LEFTUP) }, "鼠标抬起"); }
                catch (Exception ex)
                {
                    upOk = false;
                    AppLog.Warn($"鼠标左键抬起失败（左键可能卡在按下状态，请手动点一下鼠标）: {ex.Message}");
                }
            }
        }
        return upOk;
    }

    /// <summary>只按下某个扫描码（不抬起）。用于「按住 Alt 再截图」。</summary>
    public static void KeyDownScan(byte scan)
    {
        SendChecked(new[] { KeyInput(scan, down: true) }, "按下");
        if (!IsSteeringKey(scan)) return;
        lock (_holdGate)
        {
            _heldSteering[scan] = DateTime.UtcNow;
            EnsureWatchdogLocked();
        }
    }

    /// <summary>抬起某个扫描码。必须与 KeyDownScan 成对调用。</summary>
    public static void KeyUpScan(byte scan)
    {
        // SendChecked 失败时异常会抛给调用方（TryTapScan 兜住），
        // 而"按住"记录故意保留 —— 交给看门狗下一跳重试，否则一次失败就永久漏掉这个键。
        SendChecked(new[] { KeyInput(scan, down: false) }, "抬起");
        if (IsSteeringKey(scan))
        {
            lock (_holdGate) _heldSteering.Remove(scan);
        }
    }

    /// <summary>
    /// 安全点按：press → hold → release，release 放在 finally 里。
    /// **所有"按一下 W/A/S/D/Q/X/数字"的地方都必须走这里**，不能裸写 KeyDown/KeyUp。
    /// </summary>
    /// <returns>按下与抬起都成功才返回 true；失败已写日志，不抛异常（取消也按失败返回，但键一定已抬起）。</returns>
    public static bool TryTapScan(byte scan, int holdMs, CancellationToken ct = default)
    {
        try
        {
            return TryHoldScan(scan, holdMs, ct);
        }
        catch (OperationCanceledException)
        {
            // TryHoldScan 的 finally 已经抬起键；这里只是不把取消当异常抛给"点按"调用方
            return false;
        }
    }

    /// <summary>
    /// 安全「按住」：press → hold（可被 CancellationToken 打断）→ release，release 在 finally 里。
    /// 转向控制器靠它实现「按住 100~200ms 再释放」；超时/取消也会**立刻抬键**，不会把 A/D 焊死。
    /// </summary>
    /// <returns>按下与抬起都成功才返回 true；注入失败写日志并返回 false；取消时抛 <see cref="OperationCanceledException"/>（键已抬起）。</returns>
    public static bool TryHoldScan(byte scan, int holdMs, CancellationToken ct = default)
    {
        bool down = false;
        bool upOk = true;
        try
        {
            ct.ThrowIfCancellationRequested();
            KeyDownScan(scan);
            down = true;
            SleepInterruptible(holdMs, ct);
        }
        catch (OperationCanceledException)
        {
            throw;   // finally 先抬键，再让调用方按"已取消"处理
        }
        catch (Exception ex)
        {
            AppLog.Warn($"按键失败（扫描码 0x{scan:X2}）: {ex.Message}");
            return false;   // finally 仍会执行，把可能已按下的键抬起来
        }
        finally
        {
            if (down)
            {
                try { KeyUpScan(scan); }
                catch (Exception ex)
                {
                    // 已记录在 _heldSteering 里，看门狗会重试
                    upOk = false;
                    AppLog.Warn($"抬键失败（扫描码 0x{scan:X2}，看门狗将重试）: {ex.Message}");
                }
            }
        }
        return upOk;
    }

    /// <summary>可被取消打断的等待（毫秒）。取消时抛 <see cref="OperationCanceledException"/>。</summary>
    public static void SleepInterruptible(int ms, CancellationToken ct = default)
    {
        if (ms <= 0) return;
        if (!ct.CanBeCanceled)
        {
            Thread.Sleep(ms);
            return;
        }
        if (ct.WaitHandle.WaitOne(ms))
            throw new OperationCanceledException(ct);
    }

    private static bool IsSteeringKey(byte scan)
    {
        foreach (var s in SteeringScans)
        {
            if (s == scan) return true;
        }
        return false;
    }

    /// <summary>调用方必须已持有 <see cref="_holdGate"/>。</summary>
    private static void EnsureWatchdogLocked()
    {
        if (_holdWatchdog != null) return;
        _holdWatchdog = new Timer(_ => WatchdogTick(), null, 250, 250);
    }

    /// <summary>看门狗：把按住超过 <see cref="MaxSteeringHoldMs"/> 的方向/油门键强制抬起。</summary>
    private static void WatchdogTick()
    {
        var overdue = new List<byte>();
        lock (_holdGate)
        {
            var nowUtc = DateTime.UtcNow;
            foreach (var kv in _heldSteering)
            {
                if ((nowUtc - kv.Value).TotalMilliseconds > MaxSteeringHoldMs)
                    overdue.Add(kv.Key);
            }
        }

        foreach (var scan in overdue)
        {
            try
            {
                SendChecked(new[] { KeyInput(scan, down: false) }, "看门狗抬起");
                lock (_holdGate) _heldSteering.Remove(scan);
                AppLog.Warn($"按键看门狗：扫描码 0x{scan:X2} 按住超过 {MaxSteeringHoldMs}ms，已强制抬起");
            }
            catch
            {
                // 下一跳继续重试；这里绝不能抛（Timer 回调里抛会杀进程）
            }
        }
    }

    /// <summary>按住 Alt（游戏内显示小地图扩展信息：舰名/血量/航向）。</summary>
    public static void HoldAlt() => KeyDownScan(SCAN_LALT);

    /// <summary>松开 Alt。</summary>
    public static void ReleaseAlt() => KeyUpScan(SCAN_LALT);

    /// <summary>
    /// 只抬起左/右舵（A/D）。转向控制器「进入死区就松手让舵回中」用；
    /// 不碰 W/S 的油门节奏（油门由 AutoPilotDriver 按档位差精确点按）。
    /// </summary>
    public static void ReleaseSteeringKeys()
    {
        foreach (var s in new[] { SCAN_A, SCAN_D })
        {
            try { KeyUpScan(s); }
            catch (Exception ex) { AppLog.Debug($"松舵 0x{s:X2} 失败: {ex.Message}"); }
        }
    }

    /// <summary>
    /// 紧急兜底：把当前所有可能被"按住"的键都抬起来，避免异常路径下 Alt/+/- 卡住，
    /// 以及 —— 更危险的 —— 自动驾驶的 W/A/S/D 卡住导致船持续满舵转圈。
    /// 每个键独立 try：任何一个失败都不能中断后面的键。
    /// </summary>
    public static void ReleaseAll()
    {
        foreach (var s in new[] { SCAN_W, SCAN_A, SCAN_S, SCAN_D,
                                  SCAN_LALT, SCAN_LSHIFT, SCAN_EQUALS, SCAN_MINUS,
                                  SCAN_NUMPAD_PLUS, SCAN_NUMPAD_MINUS })
        {
            try { KeyUpScan(s); }
            catch (Exception ex) { AppLog.Debug($"ReleaseAll 抬起 0x{s:X2} 失败: {ex.Message}"); }
        }
    }

    /// <summary>
    /// 发送一次"+"（先确保游戏前台）：主键盘 +（Shift+=）与小键盘 + 双发，
    /// 保证命中游戏硬编码的缩放键位。多按无害（小地图缩放到最大档即停）。
    /// </summary>
    public static void SendPlus(IntPtr hwnd)
    {
        ActivateGameWindow(hwnd);
        SendScanKey(SCAN_EQUALS, withShift: true);   // 主键盘 +
        Thread.Sleep(40);
        SendScanKey(SCAN_NUMPAD_PLUS, withShift: false); // 小键盘 +
    }

    /// <summary>发送一次"-"：主键盘 - 与小键盘 - 双发（与放大对称）。</summary>
    public static void SendMinus(IntPtr hwnd)
    {
        ActivateGameWindow(hwnd);
        SendScanKey(SCAN_MINUS, withShift: false);   // 主键盘 -
        Thread.Sleep(40);
        SendScanKey(SCAN_NUMPAD_MINUS, withShift: false); // 小键盘 -
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        // x64 下 INPUT 最大成员是 MOUSEINPUT(32)；只放 KEYBDINPUT 会把 cbSize 算成 32，
        // SendInput 直接拒绝，所有自动驾驶/缩放按键表现为"已发送但游戏没反应"。
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    /// <summary>
    /// 把小地图缩放到最大（按 "+" times 次），等待渲染后截图，再按 "-" 恢复。
    /// 全程容错：任何一步失败都不影响游戏，调用方自行降级。
    /// </summary>
    public static bool ZoomMinimapMax(Action capture, int times = 6, int pressDelayMs = 100, int renderWaitMs = 450)
    {
        var hwnd = FindGameWindow();
        if (hwnd == IntPtr.Zero || !ActivateGameWindow(hwnd)) return false;

        try
        {
            // 放大
            for (int i = 0; i < times; i++)
            {
                SendPlus(hwnd);
                Thread.Sleep(pressDelayMs);
            }
            Thread.Sleep(renderWaitMs);
            capture();
        }
        catch
        {
            // 截图失败也继续走恢复流程
        }
        finally
        {
            // 恢复（多按几次确保回到原位，多按到底/到顶无害）
            for (int i = 0; i < times + 2; i++)
            {
                SendMinus(hwnd);
                Thread.Sleep(pressDelayMs);
            }
        }
        return true;
    }
}
