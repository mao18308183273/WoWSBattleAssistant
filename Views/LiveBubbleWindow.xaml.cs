using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WoWSBattleAssistant.Views;

/// <summary>
/// 实时分析通知气泡。纯展示：没有标题栏、关闭按钮、时间戳、来源标签，
/// 也不显示思考状态；鼠标完全穿透，不抢焦点，淡入后由调度器定时淡出销毁。
///
/// 交互模型已经简化成「显示 -> 停留 -> 淡出 -> 关闭」，
/// 所以窗口里不再处理点击、拖拽、置顶或重播。
/// 窗口本身仍然一次性的：BubblePresenter 每次展示都 new 一个，关闭后不回收。
/// </summary>
public partial class LiveBubbleWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    /// <summary>正文显示上限（含省略号）。超出部分截断，避免气泡长得像一篇文章。</summary>
    private const int MaxBodyChars = 120;

    /// <summary>标题也做保守截断，防止异常输入把气泡撑满整块屏幕。</summary>
    private const int MaxTitleChars = 40;

    /// <summary>淡入时长（毫秒）。与需求一致：150ms。</summary>
    private const double FadeInMs = 150;

    /// <summary>淡出时长（毫秒）。与需求一致：300ms。</summary>
    private const double FadeOutMs = 300;

    private const double BaseFontSizeTitle = 12.5;
    private const double BaseFontSizeBody = 12.0;
    private const double BaseLineHeightBody = 18.0;
    private const double BaseWidth = 300.0;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private bool _closing;

    public LiveBubbleWindow()
    {
        InitializeComponent();

        // 必须赶在窗口真正显示前挂样式。SourceInitialized 时 HWND 已创建、
        // 但还没首次呈现，此时改扩展样式不会闪一下「可点击」的状态。
        SourceInitialized += (_, _) => ApplyClickThroughStyles();
    }

    /// <summary>
    /// 按倍率缩放气泡内文字和宽度（BubblePresenter 会调用，必须保留）。
    ///
    /// 4K / 200% DPI 下原始字号偏小；宽度同比放大才能保持每行字数差不多，
    /// 否则字变大后被原宽度挤成很多行，气泡会被拉得很高。
    /// </summary>
    public void ApplyFontScale(double scale)
    {
        if (double.IsNaN(scale) || scale <= 0) return;

        TxtTitle.FontSize = Math.Round(BaseFontSizeTitle * scale, 1);
        TxtBody.FontSize = Math.Round(BaseFontSizeBody * scale, 1);
        TxtBody.LineHeight = Math.Round(BaseLineHeightBody * scale, 1);

        // 宽度最多放大到 1.6 倍，再大就会盖住左侧半个战场。
        Width = Math.Round(BaseWidth * Math.Min(scale, 1.6), 0);
    }

    /// <summary>
    /// 填充一条通知。只展示标题和正文，来源、语音文本等参数仅为兼容旧调用方保留。
    /// </summary>
    /// <param name="title">短标题（如「被集火」），为空则不显示标题行。</param>
    /// <param name="detail">正文事实描述。</param>
    /// <param name="hint">战术建议，会接在正文后面一起显示。</param>
    /// <param name="source">来源标注，按新设计不再显示。</param>
    /// <param name="priority">优先级，决定左侧色条颜色。</param>
    /// <param name="speakText">语音播报文本，窗口不再提供重播按钮，仅由调度器播报。</param>
    public void SetContent(string title, string detail, string hint, string source,
                           int priority, string? speakText = null)
    {
        // 来源标签和重播功能已删掉，参数保留是为了不改动调用方签名。
        _ = source;
        _ = speakText;

        string safeTitle = Truncate(title, MaxTitleChars);
        TxtTitle.Text = safeTitle;
        TxtTitle.Visibility = string.IsNullOrWhiteSpace(safeTitle)
            ? Visibility.Collapsed
            : Visibility.Visible;

        string body = (detail ?? string.Empty).Trim();
        string safeHint = (hint ?? string.Empty).Trim();
        if (safeHint.Length > 0)
            body = body.Length == 0 ? safeHint : body + "  " + safeHint;

        TxtBody.Text = Truncate(body, MaxBodyChars);
        TxtBody.Visibility = string.IsNullOrWhiteSpace(TxtBody.Text)
            ? Visibility.Collapsed
            : Visibility.Visible;
        TxtBody.Margin = TxtTitle.Visibility == Visibility.Visible
            ? new Thickness(0, 3, 0, 0)
            : new Thickness(0, 0, 0, 0);

        var accent = priority switch
        {
            >= 90 => Color.FromRgb(0xF8, 0x71, 0x71),  // 危急 红
            >= 70 => Color.FromRgb(0xFB, 0xBF, 0x24),  // 重要 黄
            >= 50 => Color.FromRgb(0x38, 0xBD, 0xF8),  // 一般 蓝
            _ => Color.FromRgb(0x9B, 0xA4, 0xB8)        // 提示 灰
        };
        RootBorder.BorderBrush = new SolidColorBrush(accent);
    }

    /// <summary>
    /// 淡入（150ms）。显示前 Opacity 为 0，调用后由动画推到 1。
    /// onCompleted 用于让调度器在「完全显现」之后再开始计算停留时间，
    /// 这样 4 秒停留期不会把 150ms 淡入也算进去。
    /// </summary>
    public void FadeIn(Action? onCompleted = null)
    {
        var anim = new DoubleAnimation(0.0, 1.0, TimeSpan.FromMilliseconds(FadeInMs))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        if (onCompleted != null)
            anim.Completed += (_, _) => onCompleted();
        BeginAnimation(OpacityProperty, anim);
    }

    /// <summary>淡出（300ms）后自行关闭。重复调用只生效一次。</summary>
    public void FadeOutAndClose()
    {
        if (_closing) return;
        _closing = true;

        double from = double.IsNaN(Opacity) ? 1.0 : Opacity;
        var anim = new DoubleAnimation(from, 0.0, TimeSpan.FromMilliseconds(FadeOutMs))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        anim.Completed += (_, _) =>
        {
            try { Close(); } catch { /* 窗口可能已被 DismissAll 关掉 */ }
        };
        BeginAnimation(OpacityProperty, anim);
    }

    /// <summary>
    /// 加 WS_EX_TRANSPARENT | WS_EX_NOACTIVATE：鼠标事件直接穿透到游戏，
    /// 窗口也不会被激活。WS_EX_TOOLWINDOW 让它不出现在 Alt+Tab 里。
    /// </summary>
    private void ApplyClickThroughStyles()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;

            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            int wanted = style | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW;
            if (wanted != style)
                SetWindowLong(hwnd, GWL_EXSTYLE, wanted);
        }
        catch
        {
            // 样式设置失败只影响点击穿透，不值得让气泡弹不出来。
        }
    }

    /// <summary>
    /// 截断到 maxChars 个字符（省略号也算一个字符）。
    /// 按 UTF-16 长度近似「字数」，并避免把代理对（emoji 等）从中间劈开。
    /// </summary>
    private static string Truncate(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || maxChars <= 0) return string.Empty;

        string value = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (value.Length <= maxChars) return value;

        int cut = maxChars - 1;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
        return value.Substring(0, cut).TrimEnd() + "…";
    }
}
