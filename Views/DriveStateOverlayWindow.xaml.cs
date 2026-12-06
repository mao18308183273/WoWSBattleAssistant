using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using WoWSBattleAssistant.Services;

namespace WoWSBattleAssistant.Views;

/// <summary>
/// 左上角“谁在开车”状态条。只读显示，不接收鼠标（WS_EX_TRANSPARENT），
/// 不抢游戏焦点，游戏不在前台时自动隐藏。
/// </summary>
public partial class DriveStateOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_TRANSPARENT = 0x00000020;

    private readonly DispatcherTimer _pulseTimer;
    private bool _pulseOn = true;
    private bool _pulseEnabled;
    private bool _positioning;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    public DriveStateOverlayWindow()
    {
        InitializeComponent();
        _pulseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _pulseTimer.Tick += (_, _) =>
        {
            if (!_pulseEnabled) { Dot.Opacity = 1.0; return; }
            _pulseOn = !_pulseOn;
            Dot.Opacity = _pulseOn ? 1.0 : 0.35;
        };
        _pulseTimer.Start();

        DriveStateService.Changed += OnStateChanged;
        Loaded += (_, _) => { ApplyNoActivateStyles(); UpdateState(DriveStateService.Current); };
        Closed += (_, _) => DriveStateService.Changed -= OnStateChanged;
    }

    private void OnStateChanged(DriveStateSnapshot snapshot)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(() => UpdateState(snapshot)), DispatcherPriority.Background);
            return;
        }
        UpdateState(snapshot);
    }

    public void UpdateState(DriveStateSnapshot snapshot)
    {
        if (snapshot == null) return;

        TxtTitle.Text = snapshot.Title;
        TxtDetail.Text = snapshot.Detail;
        TxtFooter.Text = snapshot.Footer;

        var accent = ParseColor(snapshot.Accent, Color.FromRgb(0x5D, 0x65, 0x75));
        var brush = new SolidColorBrush(accent);
        brush.Freeze();
        Card.BorderBrush = brush;
        Dot.Fill = brush;

        _pulseEnabled = snapshot.Pulse;
        if (!_pulseEnabled)
        {
            Dot.Opacity = 1.0;
            _pulseOn = true;
        }

        PositionNearGame();
    }

    private void ApplyNoActivateStyles()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            ex |= WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex));
        }
        catch (Exception ex)
        {
            AppLog.Debug("智驾状态条设置窗口样式失败: " + ex.Message);
        }
    }

    /// <summary>贴到游戏客户区左上角；坐标是屏幕物理像素，WPF 用 DIP，需要按 DPI 换算。</summary>
    private void PositionNearGame()
    {
        // Show() 会同步触发 Loaded → UpdateState → 这里；不做重入保护会无限递归。
        if (_positioning) return;
        _positioning = true;
        try
        {
            var hwnd = GameInputHelper.FindGameWindow();
            if (hwnd == IntPtr.Zero)
            {
                if (IsVisible) Hide();
                return;
            }

            // 游戏不在前台时不显示，避免用户切到桌面还看到“正在接管”的假状态。
            if (!WindowCaptureService.IsForeground(hwnd))
            {
                if (IsVisible) Hide();
                return;
            }

            var rect = GameInputHelper.GetWindowScreenRect(hwnd);
            if (rect.IsEmpty || rect.Width < 100 || rect.Height < 100)
            {
                if (IsVisible) Hide();
                return;
            }

            var dpi = VisualTreeHelper.GetDpi(this);
            double sx = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
            double sy = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

            // 12px 左边距，向下 96px，避开游戏左上角比分/阵容条。
            Left = rect.Left / sx + 12;
            Top = rect.Top / sy + 96;

            if (!IsVisible)
            {
                Show();
                Topmost = true;
            }
        }
        catch (Exception ex)
        {
            AppLog.Debug("智驾状态条定位失败: " + ex.Message);
            if (IsVisible) Hide();
        }
        finally
        {
            _positioning = false;
        }
    }

    private static Color ParseColor(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try
        {
            if (ColorConverter.ConvertFromString(hex) is Color c) return c;
        }
        catch { }
        return fallback;
    }
}
