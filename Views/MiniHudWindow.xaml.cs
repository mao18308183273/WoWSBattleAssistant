using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace WoWSBattleAssistant.Views;

/// <summary>
/// 启动后的小悬浮窗：显示当前状态 + 小箭头展开折叠菜单。
/// 永不抢键盘焦点（WS_EX_NOACTIVATE），游戏保持前台。
/// </summary>
public partial class MiniHudWindow : Window
{
    private readonly Views.ShellWindow _shell;
    private bool _menuOpen;
    private bool _bubblesOn = true;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    public MiniHudWindow(Views.ShellWindow shell)
    {
        InitializeComponent();
        _shell = shell;
        Loaded += (_, _) => ApplyNoActivate();
    }

    private void ApplyNoActivate()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        }
        catch { /* 不影响使用 */ }
    }

    /// <summary>更新状态文字（由 ShellWindow 调用）。</summary>
    public void SetMode(string mode) => Dispatcher.BeginInvoke(new Action(() =>
    {
        TxtStatus.Text = mode;
        TxtDetail.Text = _shell.StatusSummary;
    }));

    /// <summary>更新详细状态行。</summary>
    public void SetDetail(string detail) => Dispatcher.BeginInvoke(new Action(() =>
        TxtDetail.Text = detail));

    private void BtnArrow_Click(object sender, RoutedEventArgs e)
    {
        _menuOpen = !_menuOpen;
        MenuPanel.Visibility = _menuOpen ? Visibility.Visible : Visibility.Collapsed;
        BtnArrow.Content = _menuOpen ? "▼" : "▲";
        BtnArrow.Tag = _menuOpen ? "展开" : "收起";
        Height = double.NaN;
    }

    private void BtnAnalyze_Click(object sender, RoutedEventArgs e) => _shell.RequestAnalysis();

    private void BtnBubble_Click(object sender, RoutedEventArgs e)
    {
        _bubblesOn = !_bubblesOn;
        BtnBubble.Content = _bubblesOn ? "💬 气泡：开" : "💬 气泡：关";
        Services.BubblePresenter.GloballyEnabled = _bubblesOn;
    }

    private void BtnMain_Click(object sender, RoutedEventArgs e)
    {
        _shell.Show();
        if (_shell.WindowState == WindowState.Minimized) _shell.WindowState = WindowState.Normal;
        _shell.Activate();
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        _shell.StopAllFromHud();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        try { DragMove(); } catch { }
    }
}
