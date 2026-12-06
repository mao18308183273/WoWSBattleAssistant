using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 系统托盘图标（Win32 Shell_NotifyIcon 实现）。
///
/// 【为什么不用 System.Windows.Forms.NotifyIcon】
/// 那需要给项目开 `UseWindowsForms=true`，而 WPF + WinForms 混用会让
/// `Application` / `MessageBox` / `Clipboard` 等类型出现二义性，
/// 这个项目里已经有几百处这样的引用，改起来风险远大于收益。
/// 直接调 Shell_NotifyIcon 只多 100 行 P/Invoke，且完全可控。
///
/// 【为什么用"消息专用窗口"】
/// Shell_NotifyIcon 需要一个窗口句柄接收回调消息。用 HWND_MESSAGE 的
/// 消息专用窗口：它不会出现在任务栏、不会被 Alt+Tab 选中、也不参与布局。
///
/// 【为什么要处理 TaskbarCreated】
/// 资源管理器崩溃重启后会清空所有托盘图标。系统会广播
/// "TaskbarCreated" 消息，收到后必须重新 Shell_NotifyIcon(NIM_ADD)，否则图标永远消失。
/// </summary>
public sealed class TrayIcon : IDisposable
{
    // ---- Win32 常量 ----
    private const int WM_APP = 0x8000;
    private const int WM_TRAYICON = WM_APP + 1;      // 自定义回调消息

    private const int NIM_ADD = 0x00000000;
    private const int NIM_MODIFY = 0x00000001;
    private const int NIM_DELETE = 0x00000002;

    private const int NIF_MESSAGE = 0x00000001;
    private const int NIF_ICON = 0x00000002;
    private const int NIF_TIP = 0x00000004;
    private const int NIF_INFO = 0x00000010;

    private const int NIIF_INFO = 0x00000001;

    // 鼠标消息
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const int HWND_MESSAGE = -3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public int uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadImage(IntPtr hinst, string name, uint type, int cx, int cy, uint load);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;

    private HwndSource? _source;
    private NOTIFYICONDATA _data;
    private IntPtr _hIcon;
    private bool _visible;
    private bool _disposed;
    private int _taskbarCreatedMsg;

    /// <summary>左键单击托盘图标。</summary>
    public event Action? LeftClick;
    /// <summary>右键单击（通常用来弹菜单）。</summary>
    public event Action? RightClick;
    /// <summary>左键双击。</summary>
    public event Action? DoubleClick;

    /// <summary>是否已成功加到托盘（加失败时可据此提示用户）。</summary>
    public bool IsVisible => _visible;

    /// <param name="tooltip">悬停提示（最多 127 个字符，超出会被系统截断）</param>
    public TrayIcon(string tooltip)
    {
        EnsureMessageWindow();
        EnsureIcon();

        _data = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _source!.Handle,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _hIcon,
            szTip = Truncate(tooltip, 127),
            szInfo = "",
            szInfoTitle = "",
        };

        _visible = Shell_NotifyIcon(NIM_ADD, ref _data);
        if (!_visible)
        {
            AppLog.Warn("托盘图标添加失败（可能是系统托盘被禁用）");
            try { _source?.Dispose(); _source = null; } catch { }
        }
    }

    private void EnsureMessageWindow()
    {
        if (_source != null) return;

        _taskbarCreatedMsg = (int)RegisterWindowMessage("TaskbarCreated");

        // 必须是隐藏顶层窗口：HWND_MESSAGE 收不到 TaskbarCreated 广播，
        // 资源管理器重启后托盘图标会永久消失。
        var p = new HwndSourceParameters("WoWSBattleAssistant.Tray")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,              // 无边框、不可见
        };
        _source = new HwndSource(p);
        _source.AddHook(WndProc);
    }

    /// <summary>
    /// 取图标：优先从 Icons\app.ico 读（16/32 两个尺寸都准备好），
    /// 读不到就退回 exe 自带的图标，再不行用系统默认图标 —— 保证一定有图标可显示。
    /// </summary>
    private void EnsureIcon()
    {
        if (_hIcon != IntPtr.Zero) return;

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, "Icons", "app.ico"),
            Path.Combine(AppContext.BaseDirectory, "app.ico"),
        };

        foreach (var path in candidates)
        {
            try
            {
                if (!File.Exists(path)) continue;
                // 托盘用 16x16 最合适（高 DPI 下系统会自己缩放）
                var h = LoadImage(IntPtr.Zero, path, IMAGE_ICON, 16, 16, LR_LOADFROMFILE);
                if (h != IntPtr.Zero) { _hIcon = h; return; }
            }
            catch { }
        }

        // 兜底 1：从自身 exe 提取（ApplicationIcon 已经嵌进去了）
        try
        {
            var ico = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
            if (ico != null)
            {
                _hIcon = ico.Handle;
                // 注意：这个 Icon 没释放，句柄要在 Dispose 里销毁
                _ownedManagedIcon = ico;
                return;
            }
        }
        catch { }

        // 兜底 2：系统默认应用图标
        try
        {
            _hIcon = LoadImage(IntPtr.Zero, "#32512", IMAGE_ICON, 16, 16, 0); // IDI_APPLICATION
        }
        catch { }
    }

    private Icon? _ownedManagedIcon;

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 资源管理器重启后必须重新添加，否则图标永久消失
        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            try { _visible = Shell_NotifyIcon(NIM_ADD, ref _data); }
            catch { _visible = false; }
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            int mouse = lParam.ToInt32() & 0xFFFF;
            switch (mouse)
            {
                case WM_LBUTTONUP:
                    SafeRaise(LeftClick);
                    handled = true;
                    break;
                case WM_LBUTTONDBLCLK:
                    SafeRaise(DoubleClick);
                    SafeRaise(LeftClick);
                    handled = true;
                    break;
                case WM_RBUTTONUP:
                    // 必须先抢前台：否则弹出的菜单点一下就会立刻消失
                    try { SetForegroundWindow(hwnd); } catch { }
                    SafeRaise(RightClick);
                    handled = true;
                    break;
            }
        }
        return IntPtr.Zero;
    }

    private static void SafeRaise(Action? action)
    {
        if (action == null) return;
        try { action(); }
        catch (Exception ex) { AppLog.Error("托盘图标回调异常", ex); }
    }

    /// <summary>更新悬停提示（比如显示当前对局状态）。</summary>
    public void SetTooltip(string text)
    {
        if (_disposed) return;
        _data.szTip = Truncate(text, 127);
        _data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        try { Shell_NotifyIcon(NIM_MODIFY, ref _data); } catch { }
    }

    /// <summary>弹一个气泡提示（仅 Win10+ 有效，失败静默）。</summary>
    public void ShowBalloon(string title, string text)
    {
        if (_disposed) return;
        _data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_INFO;
        _data.szInfoTitle = Truncate(title, 63);
        _data.szInfo = Truncate(text, 255);
        _data.dwInfoFlags = NIIF_INFO;
        try { Shell_NotifyIcon(NIM_MODIFY, ref _data); } catch { }
        // 复位，避免后续 SetTooltip 又带出气泡
        _data.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    }

    private static string Truncate(string? s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max]);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_visible) Shell_NotifyIcon(NIM_DELETE, ref _data);
        }
        catch { }

        try
        {
            _source?.RemoveHook(WndProc);
            _source?.Dispose();
        }
        catch { }
        _source = null;

        try
        {
            if (_ownedManagedIcon != null) { _ownedManagedIcon.Dispose(); _ownedManagedIcon = null; }
            else if (_hIcon != IntPtr.Zero) DestroyIcon(_hIcon);
        }
        catch { }
        _hIcon = IntPtr.Zero;
    }
}
