using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WoWSBattleAssistant.Views;

/// <summary>
/// 「正在启动中」浮窗（需求 8，仿 NVIDIA Overlay notification）。
/// 视觉令牌取自 NVIDIA App 的 osc/index.html 内联 CSS（黑底 .85、白字 .9、8px 圆角、#76B900 绿）。
/// 交互：左缘滑入 200ms、滑出 180ms；不抢焦点、点击穿透、不进 Alt+Tab。
/// 状态行由日志驱动（ShellWindow.AppendRunLog 调用 SetStatus）。
/// </summary>
public partial class StartupToastWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private bool _closing;

    public StartupToastWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyStyle();
        Loaded += (_, _) => PlayEnter();
    }

    private void ApplyStyle()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        }
        catch { }
    }

    private void PlayEnter()
    {
        try
        {
            // 沿左缘滑入 200ms + 淡入
            BeginAnimation(LeftProperty, new DoubleAnimation(-420, 0, TimeSpan.FromMilliseconds(200))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } });
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));

            // 绿色光环呼吸，表示"还在跑"
            Ring.BeginAnimation(OpacityProperty, new DoubleAnimation(0.25, 1, TimeSpan.FromMilliseconds(900))
            { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase() });
        }
        catch { }
    }

    public void SetStatus(string text)
    {
        if (_closing || string.IsNullOrWhiteSpace(text)) return;
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                TxtStatus.Text = text.Trim();
                TxtStatus.BeginAnimation(OpacityProperty,
                    new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(180)));
            }));
        }
        catch { }
    }

    public async Task FinishAsync(string? finalText = null)
    {
        if (_closing) return;
        _closing = true;
        try
        {
            if (!string.IsNullOrWhiteSpace(finalText)) TxtStatus.Text = finalText;
            TxtTitle.Text = "启动完成";
            Ring.BeginAnimation(OpacityProperty, null);   // 停止呼吸
            Ring.Opacity = 0.6;
            await Task.Delay(900);

            BeginAnimation(LeftProperty, new DoubleAnimation(0, -420, TimeSpan.FromMilliseconds(180))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } });
            BeginAnimation(OpacityProperty, new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180)));
            await Task.Delay(220);
            Close();
        }
        catch { try { Close(); } catch { } }
    }

    public async Task FailAsync(string reason)
    {
        if (_closing) return;
        _closing = true;
        try
        {
            TxtTitle.Text = "启动失败";
            TxtStatus.Text = reason;
            await Task.Delay(1800);
            Close();
        }
        catch { try { Close(); } catch { } }
    }
}
