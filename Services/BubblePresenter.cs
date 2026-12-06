using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Views;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 气泡调度器 —— 「AI 主动提出内容」的唯一出口。
///
/// 新设计把气泡定位成纯展示的通知，而不是可交互悬浮窗：
///   · 固定在屏幕左侧中部，不记忆拖动位置（点击已穿透，本来也拖不动）；
///   · 同一时刻最多 3 条，按各自的实际高度向上堆叠，不再用固定 60px 间距；
///   · 每条淡入 150ms，停留 4 秒（危急 8 秒），淡出 300ms 后自行销毁；
///   · 不再有「思考中」占位气泡，AI 结果出来才展示，减少干扰。
///
/// 队列按「优先级 + 到达顺序」取，避免 Event 密集时糊屏。
/// 窗口每次展示都新建，关闭后不回收；语义简单，也不会卡死队列。
/// </summary>
public sealed class BubblePresenter
{
    /// <summary>全局开关（小悬浮窗可切换）。</summary>
    public static volatile bool GloballyEnabled = true;

    /// <summary>同时最多显示几个气泡。超过就排队，等有气泡关闭再出。</summary>
    private const int MaxLive = 3;

    /// <summary>相邻气泡之间的垂直间距（逻辑像素）。高度按 ActualHeight 实测，这里只留呼吸缝。</summary>
    private const double StackGap = 8;

    /// <summary>普通条目停留时间（秒）。</summary>
    private const double NormalLifetime = 4;

    /// <summary>危急条目停留时间（秒），是普通条目的两倍。</summary>
    private const double CriticalLifetime = 8;

    /// <summary>
    /// 气泡左边缘（逻辑像素）。窗口根元素额外留了 4px 给投影，
    /// 所以 20 对应视觉上的约 24px，符合「离左边约 24px」。
    ///
    /// 位置和时长先写成常量：AppSettings 目前已有 BubbleLeft / BubbleTop 等字段，
    /// 为避免与其他改动冲突，本次不新增配置项；以后需要可配置时，
    /// 把这里替换成 _settings 上的新字段即可。
    /// </summary>
    private const double StackLeft = 20;

    /// <summary>
    /// 栈底位置占工作区高度的比例。新气泡从栈底向上生长，
    /// 单条时气泡中心大约在屏幕中线略上方（垂直居中偏上）。
    /// </summary>
    private const double StackBottomRatio = 0.52;

    /// <summary>布局尚未完成时的高度估值，仅用于避免第一帧跳到 0,0。</summary>
    private const double EstimatedHeight = 96;

    /// <summary>
    /// 队列条目。Seq 是自增序号，只用于「同优先级时先进先出」。
    /// 不依赖 List.Sort 的顺序（它不稳定），排序键显式写出来才可靠。
    /// </summary>
    private readonly record struct QueueItem(string Title, string Detail, string Hint,
                                             string Source, int Priority, string? Speak,
                                             long Seq);

    private readonly List<QueueItem> _queue = new();

    /// <summary>屏幕上还活着的气泡，按创建顺序；最后一个是最新的，堆在栈底。</summary>
    private readonly List<LiveBubbleWindow> _live = new();

    /// <summary>队列会被后台线程（事件引擎）写入，用锁保护，避免和 UI 线程取队首打架。</summary>
    private readonly object _queueGate = new();

    private long _seq;
    private AppSettings? _settings;

    public void Attach(AppSettings settings, ShipDatabase db)
    {
        _settings = settings;

        // 气泡已经不需要查舰船数据；参数保留是为了不改 ShellWindow 的调用。
        _ = db;

        GloballyEnabled = true;
    }

    public void Detach()
    {
        lock (_queueGate) _queue.Clear();

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;

        void CloseAll()
        {
            foreach (var win in _live.ToArray())
            {
                try { win.Close(); } catch { }
            }
            _live.Clear();
        }

        if (dispatcher.CheckAccess()) CloseAll();
        else dispatcher.Invoke(CloseAll);
    }

    // ------------------------------------------------------------ 对外 API

    /// <summary>危急事件（被集火、将被击沉）。红色，优先级最高。</summary>
    public void ShowCritical(string title, string detail, string hint, string? speak = null)
        => Enqueue(title, detail, hint, "实时态势", 95, speak);

    /// <summary>重要事件（敌舰阵亡/队友阵亡、进入气旋）。黄色。</summary>
    public void ShowImportant(string title, string detail, string hint, string? speak = null)
        => Enqueue(title, detail, hint, "实时态势", 80, speak);

    /// <summary>AI 分析建议。蓝色。</summary>
    public void ShowAdvice(string title, string detail, string hint, string source)
        => Enqueue(title, detail, hint, source, 60, null);

    /// <summary>一般提示（首次点亮、进入终局）。灰色。</summary>
    public void ShowInfo(string title, string detail, string hint)
        => Enqueue(title, detail, hint, "实时态势", 40, null);

    /// <summary>警告（配置缺失、分析失败）。</summary>
    public void ShowWarning(string title, string detail, string hint)
        => Enqueue(title, detail, hint, "系统", 70, null);

    /// <summary>
    /// 旧版会在 AI 回答前弹一个「思考中」占位气泡；新设计是纯通知，
    /// 不再展示任何过程状态。方法保留为空实现，避免改动 ShellWindow 的调用点。
    /// AI 结果返回后仍会走 ShowAdvice / ShowInfo 正常出气泡。
    /// </summary>
    public void ShowThinking(string title)
    {
        _ = title;
    }

    // ------------------------------------------------------------ 内部

    private void Enqueue(string title, string detail, string hint, string source,
                         int priority, string? speak)
    {
        lock (_queueGate)
        {
            // Seq 单调递增；排序时用它兜底，保证同优先级严格按到达顺序出队。
            _queue.Add(new QueueItem(title, detail, hint, source, priority, speak, ++_seq));
        }
        Pump();
    }

    private void Pump()
    {
        if (!GloballyEnabled) return;

        lock (_queueGate)
        {
            if (_queue.Count == 0) return;
        }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;

        // 事件可能来自 AI 回调线程，统一回 UI 线程再碰 WPF 窗口对象。
        dispatcher.BeginInvoke(new Action(PumpCore), DispatcherPriority.Background);
    }

    private void PumpCore()
    {
        if (!GloballyEnabled) return;

        // 队列里可能同时有多条（例如被集火 + 队友阵亡），一次填满空槽位，
        // 让它们按高度向上堆叠显示；满了就等 Closed 再 Pump。
        while (_live.Count < MaxLive)
        {
            if (TakeNext() is not { } item) break;
            Spawn(item);
        }
    }

    /// <summary>
    /// 取「优先级最高、同优先级最早到达」的一条。
    /// 显式 OrderByDescending(Priority).ThenBy(Seq) 让每次取队首的规则确定且公平。
    /// </summary>
    private QueueItem? TakeNext()
    {
        lock (_queueGate)
        {
            if (_queue.Count == 0) return null;

            var next = _queue.OrderByDescending(x => x.Priority)
                             .ThenBy(x => x.Seq)
                             .First();
            _queue.Remove(next);
            return next;
        }
    }

    private void Spawn(QueueItem item)
    {
        var win = CreateWindow();
        if (win == null) return;

        win.SetContent(item.Title, item.Detail, item.Hint, item.Source,
                       item.Priority, item.Speak);

        // ---- 长文本自适应（用户实测：开局分析塞进 300px 小气泡，读不了也没法看全）----
        // 按字数分三档：短提示保持 300，中等 480，长分析 620；同时放开最大高度。
        int textLen = (item.Title?.Length ?? 0) + (item.Detail?.Length ?? 0) + (item.Hint?.Length ?? 0);
        if (textLen > 420)
        {
            win.Width = 620;
            win.MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height * 0.55);
        }
        else if (textLen > 200)
        {
            win.Width = 480;
            win.MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height * 0.45);
        }

        // 先给个估计位置，避免第一帧闪在屏幕左上角；Show 之后按实测高度重排。
        win.Left = StackLeft;
        win.Top = Math.Max(8, SystemParameters.WorkArea.Height * StackBottomRatio - EstimatedHeight);

        win.Show();

        // SizeToContent=Height：Show 之后强制一次布局，ActualHeight 才是真实高度。
        win.UpdateLayout();
        ReflowStack();

        // 布局完成、位置正确之后再淡入，避免看到气泡从错误位置跳过来。
        //
        // 停留时间按**阅读速度**算，而不是固定 4 秒：
        // 中文大约 8 字/秒，再加 6 秒反应时间，最少 6 秒、最多 45 秒。
        // 用户实测"两三秒就没了，根本来不及看"——固定时长对长文本必然不合理。
        double lifetime = item.Priority >= 90 ? CriticalLifetime : NormalLifetime;
        double readingNeed = 6 + textLen / 8.0;
        lifetime = Math.Clamp(Math.Max(lifetime, readingNeed), 6, 45);
        win.FadeIn(() => AutoCloseAfter(win, lifetime));

        // 语音播报（可配置）。UI 上没有重播按钮了，播报只在出现时进行。
        if (_settings != null && item.Speak != null && _settings.EnableVoiceControl)
            VoiceSpeaker.Speak(item.Speak);
    }

    /// <summary>每次展示都新建窗口。不复用，也就不存在「隐藏窗口算不算活动窗口」的矛盾。</summary>
    private LiveBubbleWindow? CreateWindow()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return null;
        if (!dispatcher.CheckAccess())
            return dispatcher.Invoke(() => CreateWindow());

        var win = new LiveBubbleWindow();

        // 应用字号缩放：高分屏（4K/200% DPI）下 1.0 会显得很小。
        try
        {
            var scale = _settings?.BubbleFontScale ?? 1.0;
            if (double.IsNaN(scale) || scale <= 0) scale = 1.0;
            scale = Math.Clamp(scale, 0.7, 2.5);
            if (Math.Abs(scale - 1.0) > 0.001)
                win.ApplyFontScale(scale);
        }
        catch (Exception ex)
        {
            AppLog.Warn("应用气泡字号缩放失败: " + ex.Message);
        }

        // 内容换行后实际高度可能再变一次，重排保证堆叠始终按真实高度。
        win.SizeChanged += (_, _) => ReflowStack();
        win.Closed += (_, _) => OnWindowClosed(win);

        _live.Add(win);
        return win;
    }

    private void OnWindowClosed(LiveBubbleWindow win)
    {
        // 已经回收过就直接忽略（Closed 可能被重复触达）
        if (!_live.Remove(win)) return;

        ReflowStack();
        Pump();
    }

    /// <summary>
    /// 立刻清空所有气泡并把队列倒掉（语音说「退下」时用）。
    /// 窗口关闭 + 队列清空两件事都要做，否则排队条目下一拍还会继续弹。
    /// </summary>
    public void DismissAll()
    {
        try
        {
            lock (_queueGate) _queue.Clear();
        }
        catch { }

        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;

        void CloseAll()
        {
            // 复制一份再关：Close 会触发 Closed，直接在列表上遍历并修改会抛异常。
            foreach (var win in _live.ToArray())
            {
                try { win.Close(); } catch { }
            }
        }

        try
        {
            if (dispatcher.CheckAccess()) CloseAll();
            else dispatcher.Invoke(CloseAll);
        }
        catch (Exception ex)
        {
            AppLog.Warn("关闭气泡失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 把还活着的气泡按实际高度从栈底向上排：最新的在最下面，
    /// 旧气泡被顶到上方。总高度超过可用空间时，最上面那条贴住 8px 顶部。
    /// </summary>
    private void ReflowStack()
    {
        if (_live.Count == 0) return;

        double areaW = SystemParameters.WorkArea.Width;
        double areaH = SystemParameters.WorkArea.Height;

        double total = 0;
        for (int i = 0; i < _live.Count; i++)
        {
            var w = _live[i];
            total += w.ActualHeight > 0 ? w.ActualHeight : EstimatedHeight;
        }
        total += StackGap * (_live.Count - 1);

        // 栈底默认在屏幕中线略下方（0.52），气泡整体向上生长；
        // 如果多条累计高度会顶出屏幕，就把整个栈往下挪，保证最上面那条仍然完整可见。
        double cursorBottom = Math.Max(areaH * StackBottomRatio, total + 8);
        cursorBottom = Math.Min(cursorBottom, areaH - 8);

        for (int i = _live.Count - 1; i >= 0; i--)
        {
            var win = _live[i];
            double width = win.Width > 0 ? win.Width : 300;
            double height = win.ActualHeight > 0 ? win.ActualHeight : EstimatedHeight;

            double top = Math.Max(8, cursorBottom - height);
            double left = Math.Clamp(StackLeft, 0, Math.Max(0, areaW - width - 8));

            win.Left = left;
            win.Top = top;

            cursorBottom = top - StackGap;
        }
    }

    /// <summary>
    /// 到点淡出并销毁。淡出动画结束后窗口自己 Close，
    /// Closed 回调里再做槽位回收和队列补位。
    /// </summary>
    private static void AutoCloseAfter(LiveBubbleWindow win, double seconds)
    {
        // 淡入结束前窗口可能已被 DismissAll 关掉，此时不用再起计时器。
        if (!win.IsLoaded || !win.IsVisible) return;

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(seconds) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            win.FadeOutAndClose();
        };

        // 用户/系统提前关掉时停表，避免定时器继续持有一个已关闭的窗口。
        win.Closed += (_, _) => timer.Stop();
        timer.Start();
    }
}
