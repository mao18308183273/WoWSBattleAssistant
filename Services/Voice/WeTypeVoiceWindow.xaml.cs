using System;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;

namespace WoWSBattleAssistant.Services.Voice;

/// <summary>
/// 微信输入法云语音的 TSF 宿主窗口。
///
/// 【它为什么存在】
/// 微信输入法的语音**没有对外 API**：它只把识别结果经标准 TSF 写进"当前有焦点的文本控件"。
/// 所以要让识别结果落到我们的程序里，唯一的干净做法就是——给用户一个我们自己的、
/// 能拿到焦点的标准输入框。这个窗口就是那个输入框的容器。
/// 我们不录音、不联网、不碰微信输入法的任何文件或配置，只是"让用户在我们窗口里说话"。
///
/// 【使用约定（由 <see cref="WeTypeVoiceService"/> 负责）】
///   · 打开后自动激活窗口并把焦点放进输入框（<see cref="FocusInput"/>）；
///   · 外部通过 <see cref="TextObserved"/> 收增量文本，通过 <see cref="CancelRequested"/> 得知用户按了 Esc/✕；
///   · 关闭窗口必须由服务统一调用 <c>Close</c>，服务在 <c>OnClosed</c> 之后负责解绑所有事件、停掉定时器
///     ——绝不能让"定时器还活着但窗口已经没了"的僵尸状态出现。
///
/// 【线程】
/// 所有方法都必须在 UI 线程（窗口所属 Dispatcher）上调用。
/// </summary>
public partial class WeTypeVoiceWindow : Window
{
    /// <summary>输入框内容发生变化（含 TSF composition 的增量写入）。在 UI 线程触发。</summary>
    public event EventHandler<string>? TextObserved;

    /// <summary>用户要求取消（按 Esc 或点右上角 ✕）。在 UI 线程触发。</summary>
    public event EventHandler? CancelRequested;

    public WeTypeVoiceWindow()
    {
        InitializeComponent();
        TxtDictation.TextChanged += TxtDictation_TextChanged;

        // 开窗即激活（TSF 需要焦点在输入框上）。
        // 注意：失焦**不**自动关闭——用户可能要点一下别处（比如切换输入法状态）再回来。
        ShowActivated = true;
    }

    /// <summary>输入框当前文本（识别结果的**主通道**来源）。</summary>
    public string DictationText
    {
        get => TxtDictation.Text ?? string.Empty;
        set => TxtDictation.Text = value ?? string.Empty;
    }

    /// <summary>
    /// 把键盘焦点交给输入框。TSF 只有在这个控件拥有焦点时才会把语音文本写进来，
    /// 所以每次开窗都要显式调一次（单纯 Show() 有时焦点还在别处）。
    ///
    /// 用 <see cref="DispatcherPriority.Input"/> 排队而不是立即调用：
    /// 窗口刚 Show 完时 HWND 还没完全就绪，立刻 <c>Focus()</c> 偶发被系统丢掉。
    /// </summary>
    public void FocusInput()
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    Activate();
                    TxtDictation.Focus();
                    Keyboard.Focus(TxtDictation);
                    TxtDictation.CaretIndex = TxtDictation.Text.Length;
                }
                catch
                {
                    // 窗口可能在这 1 帧里已经被关掉了，忽略
                }
            }), DispatcherPriority.Input);
        }
        catch
        {
            // Dispatcher 已关闭（程序退出中），忽略
        }
    }

    /// <summary>更新底部状态文字（"正在识别…" / "已收到 N 字" / 失败原因）。</summary>
    public void SetStatus(string? text)
    {
        // XAML 里底栏左侧那个 TextBlock 没有名字（避免 XAML 里出现多余的字段名），
        // 这里按结构定位：DockPanel → 最后一个是底栏 Grid → 第一列。
        try
        {
            if (Content is System.Windows.Controls.Border border
                && border.Child is System.Windows.Controls.DockPanel dock
                && dock.Children.Count > 0
                && dock.Children[dock.Children.Count - 1] is System.Windows.Controls.Grid status
                && status.Children.Count > 0
                && status.Children[0] is System.Windows.Controls.TextBlock tb)
            {
                tb.Text = text ?? string.Empty;
            }
        }
        catch
        {
            // 纯展示用，失败不影响识别
        }
    }

    private void TxtDictation_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        try
        {
            TextObserved?.Invoke(this, TxtDictation.Text ?? string.Empty);
        }
        catch
        {
            // 订阅方异常不能把输入法的 TSF 回调（在同一个调用栈附近）带崩
        }
    }

    /// <summary>Esc 或窗口被系统关闭时都算"取消这次听写"。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            try { CancelRequested?.Invoke(this, EventArgs.Empty); } catch { }
            return;
        }
        base.OnKeyDown(e);
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        try { CancelRequested?.Invoke(this, EventArgs.Empty); } catch { }
    }

    /// <summary>
    /// 关闭窗口并解绑输入框事件。
    /// 一定要解绑：窗口对象可能被上一次听写的事件闭包引用着，
    /// 不解绑会让"已经关掉的窗口"继续触发 TextChanged → 文本串到下一次会话里。
    /// </summary>
    public void DetachAndClose()
    {
        try { TxtDictation.TextChanged -= TxtDictation_TextChanged; } catch { }
        try { CancelRequested = null; } catch { }
        try { TextObserved = null; } catch { }
        try { Close(); } catch { }
    }
}
