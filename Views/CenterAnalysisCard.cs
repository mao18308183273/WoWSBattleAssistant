using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using System.Windows.Threading;
using WoWSBattleAssistant.Services;

namespace WoWSBattleAssistant.Views;

/// <summary>
/// 开局读秒阶段的「本局分析」大卡片（用户要求：不是气泡，是屏幕中央一张大卡）。
///
/// 用法：开局读秒（对局开始后 ~90s 内）拿到 AI 分析 → ShowAnalysis(text)；
/// 卡片置顶、半透明黑底、可滚动读长文，30 秒后自动淡出；点标题栏可拖走；点 × 关闭。
/// 气泡只保留给战斗中的瞬时事件（点亮/残血/受击）。
/// </summary>
public class CenterAnalysisCard : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private readonly TextBlock _body;
    private readonly DispatcherTimer _autoClose;
    private bool _closing;

    public CenterAnalysisCard()
    {
        Title = "本局分析";
        Width = 760;
        Height = 560;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ShowActivated = false;

        var border = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 0x0D, 0x15, 0x22)),
            CornerRadius = new CornerRadius(14),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, 0x38, 0xBD, 0xF8)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(18, 12, 18, 14),
        };
        border.Effect = new System.Windows.Media.Effects.DropShadowEffect
        { BlurRadius = 22, ShadowDepth = 3, Opacity = 0.5, Color = Colors.Black };

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // 标题栏（可拖动 + 关闭按钮）
        var head = new DockPanel { LastChildFill = true, Cursor = Cursors.SizeAll, Margin = new Thickness(0, 0, 0, 8) };
        head.MouseLeftButtonDown += (_, e) => { try { DragMove(); } catch { } };

        var close = new Button
        {
            Content = "✕",
            Width = 30,
            Height = 24,
            Margin = new Thickness(8, 0, 0, 0),
            Background = Brushes.Transparent,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8)),
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
        };
        close.Click += async (_, _) => await CloseAsync();
        DockPanel.SetDock(close, Dock.Right);

        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(new Ellipse
        {
            Width = 10,
            Height = 10,
            Fill = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        });
        title.Children.Add(new TextBlock
        {
            Text = "本局分析（开局读秒）",
            FontSize = 17,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF2, 0xF6, 0xFC)),
            VerticalAlignment = VerticalAlignment.Center,
        });

        head.Children.Add(close);
        head.Children.Add(title);
        Grid.SetRow(head, 0);

        _body = new TextBlock
        {
            FontSize = 13.5,
            LineHeight = 21,
            Foreground = new SolidColorBrush(Color.FromRgb(0xD7, 0xDE, 0xEA)),
            TextWrapping = TextWrapping.Wrap,
        };
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _body,
        };
        Grid.SetRow(scroll, 1);

        grid.Children.Add(head);
        grid.Children.Add(scroll);
        border.Child = grid;
        Content = border;
        Opacity = 0;

        // 自动关闭定时器只建一次（每次 Show 重建会把旧 timer + Tick 闭包留在 Dispatcher 上）。
        // 构造函数本身就在 UI 线程跑，符合 DispatcherTimer 必须 UI 线程创建的要求。
        _autoClose = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _autoClose.Tick += async (_, _) => { _autoClose.Stop(); await CloseAsync(); };
    }

    public void ShowAnalysis(string text, string? subtitle = null)
    {
        try
        {
            _body.Text = string.IsNullOrWhiteSpace(text) ? "（AI 未给出内容）" : text;
            Show();
            BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220)));

            // 30 秒自动淡出（读秒阶段的分析不该一直挡着屏幕）。
            // 复用同一个定时器：Stop 后重新 Start，计时从这次显示重新算。
            _autoClose.Stop();
            _autoClose.Start();
        }
        catch (Exception ex)
        {
            AppLog.Warn("中央分析卡显示失败: " + ex.Message);
        }
    }

    private async Task CloseAsync()
    {
        if (_closing) return;
        _closing = true;
        try
        {
            _autoClose.Stop();
            var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(180));
            BeginAnimation(OpacityProperty, fade);
            await Task.Delay(200);
            // 用 Hide 而不是 Close：窗口 Close 之后不能再 Show，
            // 而 ShellWindow 缓存了这张卡（_centerCard ??=），关掉就永远显示不出来了。
            Hide();
        }
        catch { try { Hide(); } catch { } }
        finally
        {
            // 必须复位：否则下一次 ShowAnalysis 进来就被 _closing 挡掉
            _closing = false;
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, ex | WS_EX_TOOLWINDOW);
        }
        catch { }
    }
}
