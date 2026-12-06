using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services;
using WoWSBattleAssistant.Services.AI;
using WoWSBattleAssistant.Services.AI.Sessions;

namespace WoWSBattleAssistant.Views;

/// <summary>
/// 小艺对话面板（需求 7.2）。
///
/// 【需求原文】
/// (a) 唤醒「小艺小艺」时，在右侧弹出一个对话小面板，包含输入框和发送按键。
/// (b) 支持语音输入：唤醒 AI 后可进行语音对话；如果用户点击输入框，
///     就改为键盘输入，并临时关闭语音。
///
/// 【与气泡的关系】
/// 语音提问的处理管线（HandleVoiceQuestion：意图路由 / 自动驾驶口令 / AI 问答）
/// 保持不变；面板打开时，问答内容**同时**追加到面板里，形成连续对话的视觉。
/// 键盘输入则完全由面板自己处理（走 CompleteTextAsync 轻量通道 + 自维护历史）。
///
/// 【焦点模型——这是本窗口最容易踩的坑】
/// · 不能像气泡那样设 WS_EX_NOACTIVATE：设了输入框就永远点不进去。
/// · 用 ShowActivated=False 弹出：面板出现时不抢游戏焦点；
///   用户主动点击面板任意位置后，窗口获得焦点、可以打字。
/// · 游戏是全屏独占时点击可能被游戏吃掉——面板是 Topmost，显示在游戏之上，
///   点击命中的是面板自身，不会被游戏吞掉。
/// </summary>
public partial class ChatPanelWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;   // 不出现在 Alt+Tab

    /// <summary>对话历史上限（轮）。超出丢最旧的，防止 payload 无限膨胀。</summary>
    private const int MaxHistoryTurns = 12;

    private readonly List<(string Role, string Text)> _history = new();
    private CancellationTokenSource? _cts;
    private bool _voiceMode = true;
    private bool _keyboardEngaged;          // 用户点过输入框后进入键盘模式
    private bool _closing;

    /// <summary>用户点击了输入框，请求暂停语音引擎（ShellWindow 订阅后停麦克风）。</summary>
    public event Action? VoicePauseRequested;

    /// <summary>用户点了「恢复语音」/ 关闭面板，请求恢复语音引擎。</summary>
    public event Action? VoiceResumeRequested;

    /// <summary>
    /// 本窗口的角色：智驾 AI（开车，有写操作）或参谋 AI（答疑/开关本软件，不驾驶）。
    /// 同一个窗口类实例化成两个独立窗口，各自独立历史，互相关闭不影响对方。
    /// </summary>
    public AiChatRole Role { get; }

    /// <summary>
    /// 绑定的 AI 会话（新通道）。为 null 时回退到旧的 AIAnalyzerFactory 轻量通道，
    /// 这样没接线时老功能照常可用。
    /// </summary>
    public AiSessionBase? Session { get; set; }

    /// <summary>
    /// 默认会话工厂：由启动方注入（例如按设置创建官方 API 传输层 + 工具注册表 + 会话）。
    /// 工厂返回 null 或未注入时，窗口自动走旧通道。
    /// </summary>
    public static Func<AiChatRole, AiSessionBase?>? DefaultSessionFactory { get; set; }

    public ChatPanelWindow() : this(AiChatRole.Assistant, null, null)
    {
    }

    /// <param name="role">角色：Pilot=智驾 AI，Assistant=参谋 AI。</param>
    /// <param name="session">已建好的会话；null 时尝试用工厂创建。</param>
    /// <param name="sessionFactory">会话工厂；不传时用 <see cref="DefaultSessionFactory"/>。</param>
    public ChatPanelWindow(AiChatRole role, AiSessionBase? session = null,
        Func<AiChatRole, AiSessionBase?>? sessionFactory = null)
    {
        Role = role;
        InitializeComponent();
        ApplyRoleChrome();
        Session = session ?? (sessionFactory ?? DefaultSessionFactory)?.Invoke(role);
        SourceInitialized += (_, _) => { ApplyToolWindowStyle(); Services.Win11Corners.Apply(new System.Windows.Interop.WindowInteropHelper(this).Handle); };
    }

    /// <summary>按角色设置标题与主色（智驾=琥珀色，参谋=天蓝色），不动整体布局。</summary>
    private void ApplyRoleChrome()
    {
        bool pilot = Role == AiChatRole.Pilot;
        var accent = pilot ? Color.FromRgb(0xF5, 0x9E, 0x0B) : Color.FromRgb(0x38, 0xBD, 0xF8);
        try
        {
            Title = pilot ? "智驾 AI" : "参谋 AI";
            TxtRole.Text = pilot ? "智驾 AI" : "参谋 AI";
            TxtRole.Foreground = new SolidColorBrush(accent);
            RootBorder.BorderBrush = new SolidColorBrush(accent);
            BtnSend.Background = new SolidColorBrush(accent);
            BtnSend.Foreground = new SolidColorBrush(pilot ? Color.FromRgb(0x11, 0x11, 0x11) : Colors.White);
            TxtInput.BorderBrush = new SolidColorBrush(accent);
            TxtInput.CaretBrush = new SolidColorBrush(accent);
        }
        catch
        {
            // 纯视觉，失败不影响对话
        }
    }

    // ================================================================ 生命周期

    /// <summary>淡出关闭是否已开始（防复用：关了的面板不能再 SlideIn）。</summary>
    public bool IsDismissed => _closing;

    /// <summary>从屏幕右侧滑入。已在屏幕上则只置顶，不重复创建。</summary>
    public void SlideIn()
    {
        PositionAtRight();
        // 不调用 Activate()：那会把焦点从游戏抢走（玩家正在开炮时就掉焦点）。
        // ShowActivated=False + Show 已经保证面板可见但不激活，用户主动点面板才拿焦点。
        if (!IsVisible) Show();

        // 滑入动画：从右往左 24px + 淡入
        var translate = new TranslateTransform(24, 0);
        RootBorder.RenderTransform = translate;
        var animX = new DoubleAnimation(24, 0, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        var animO = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180));
        translate.BeginAnimation(TranslateTransform.XProperty, animX);
        BeginAnimation(OpacityProperty, animO);

        SetVoiceMode(_voiceMode, announce: false);

        // 微信输入法桥接（需求 11.1a）：没有对外 ASR 接口，只能"借道上屏 + 停顿自动发送"
        try
        {
            _weChatEnabled = SettingsStore.Load().SpeechEngine == Services.Speech.SpeechEngineKind.WeChat;
        }
        catch { _weChatEnabled = false; }
        HookWeChatBridge();
    }

    private bool _weChatHooked;
    private bool _weChatEnabled;
    private System.Windows.Threading.DispatcherTimer? _weChatTimer;

    /// <summary>
    /// 微信输入法桥接：微信输入法把识别结果直接打进当前焦点控件，
    /// 所以面板只要监听自己的输入框，检测到"说完停顿"就自动发送。
    /// 只在设置里选了微信输入法时生效，否则完全不干预用户打字。
    /// </summary>
    private void HookWeChatBridge()
    {
        if (_weChatHooked) return;
        _weChatHooked = true;

        // 用具名方法而不是 lambda：OnClosed 里要能解绑，否则已关闭的面板还被输入框事件引用着
        TxtInput.TextChanged += TxtInput_WeChatBridgeChanged;
    }

    private void TxtInput_WeChatBridgeChanged(object sender, TextChangedEventArgs e)
    {
        if (!_weChatEnabled) return;
        try
        {
            if (_weChatTimer == null)
            {
                _weChatTimer = new System.Windows.Threading.DispatcherTimer
                { Interval = TimeSpan.FromMilliseconds(1600) };
                _weChatTimer.Tick += (_, _) =>
                {
                    _weChatTimer!.Stop();
                    if (!string.IsNullOrWhiteSpace(TxtInput.Text)) _ = SendAsync();
                };
            }
            _weChatTimer.Stop();
            if (!string.IsNullOrWhiteSpace(TxtInput.Text)) _weChatTimer.Start();
        }
        catch { }
    }

    /// <summary>淡出并收起。真正的清理（停定时器/解绑/恢复语音）统一放在 OnClosed 里。</summary>
    private void Dismiss()
    {
        if (_closing) return;
        _closing = true;

        try { _cts?.Cancel(); } catch { }

        // 面板要收了：如果麦克风正挂在微信输入法那边，先让它收尾并把麦还回去，
        // 否则黑着屏还有一个宿主窗口抢焦点、麦克风也一直不在 sherpa 手上。
        try { if (_handoff?.CanRequestStop == true) _handoff.RequestStopCapture(); } catch { }

        var anim = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(200));
        anim.Completed += (_, _) =>
        {
            try { base.Close(); } catch { }
        };
        BeginAnimation(OpacityProperty, anim);
    }

    protected override void OnClosed(EventArgs e)
    {
        // 关闭时务必停掉所有 DispatcherTimer 并解绑事件：
        // 以前用 new Close() 遮蔽基类，且只 dispose 了 _cts，
        // _voiceIdle/_weChatTimer 关窗后还在后台跑（后台继续听麦/自动发送）。
        try { TxtInput.TextChanged -= TxtInput_WeChatBridgeChanged; } catch { }

        try { _voiceIdle?.Stop(); } catch { }
        try { _weChatTimer?.Stop(); } catch { }
        _voiceIdle = null;
        _weChatTimer = null;
        _weChatHooked = false;

        // 交接状态机的订阅必须解绑：面板对象可能被这些闭包引用着不释放
        UnsubscribeHandoff();

        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;

        // 面板关掉必须恢复语音，否则唤醒词就永远失灵了
        try { VoiceResumeRequested?.Invoke(); } catch { }

        base.OnClosed(e);
    }

    private void PositionAtRight()
    {
        var area = SystemParameters.WorkArea;
        // 两个窗口可同时存在：智驾窗外侧一列、参谋窗贴屏幕右缘，避免完全重叠。
        Left = Role == AiChatRole.Pilot
            ? Math.Max(area.Left + 12, area.Right - Width * 2 - 20)
            : area.Right - Width - 12;
        Top = Math.Max(8, area.Bottom - Height - 40);
    }

    private void ApplyToolWindowStyle()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero) return;
            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_TOOLWINDOW);
        }
        catch { /* 样式失败只影响 Alt+Tab 显示，不值得失败 */ }
    }

    // ================================================================ 消息展示

    /// <summary>追加一条用户消息（语音识别结果或键盘输入）。</summary>
    public void AppendUserMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _history.Add(("user", text.Trim()));
        TrimHistory();
        AddBubble(text.Trim(), isUser: true);
        ScrollToEnd();
    }

    /// <summary>追加一条 AI 回复（由 ShellWindow 的语音管线转接，或面板自己请求的结果）。</summary>
    public void AppendAssistantMessage(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        _history.Add(("assistant", text.Trim()));
        TrimHistory();
        AddBubble(text.Trim(), isUser: false);
        ScrollToEnd();
    }

    /// <summary>
    /// 把一条实时情报插进当前会话（由战斗事件引擎调用，例如「敌舰刚被点亮」）。
    /// 新通道走会话的 system 插话（请求中会排队，等本轮结束立刻补进历史）；旧通道只在面板显示一行。
    /// </summary>
    public void InterjectIntel(string intelText)
    {
        if (string.IsNullOrWhiteSpace(intelText)) return;
        var session = Session;
        if (session != null) session.Interject(intelText.Trim());
        else AppendAssistantMessage("（情报：" + intelText.Trim() + "）");
    }

    /// <summary>显示"思考中"占位，返回句柄用于完成后移除。</summary>
    private Border AddThinkingBubble(out Action remove)
    {
        var txt = new TextBlock
        {
            Text = "思考中…",
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8)),
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        var border = MakeBubble(txt, isUser: false, italic: true);
        PanelMessages.Children.Add(border);
        ScrollToEnd();
        remove = () => PanelMessages.Children.Remove(border);
        return border;
    }

    private void AddBubble(string text, bool isUser)
    {
        var txt = new TextBlock
        {
            Text = text,
            Foreground = new SolidColorBrush(isUser
                ? Color.FromRgb(0xE8, 0xEE, 0xF8)
                : Color.FromRgb(0xF8, 0xFA, 0xFC)),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        };
        PanelMessages.Children.Add(MakeBubble(txt, isUser, italic: false));

        // 超过 40 条气泡时清掉最老的几条，防止长对话把内存和渲染拖垮
        if (PanelMessages.Children.Count > 40)
            PanelMessages.Children.RemoveAt(0);
    }

    private Border MakeBubble(TextBlock content, bool isUser, bool italic)
    {
        bool light = ThemeManager.IsLight;
        var border = new Border
        {
            CornerRadius = new CornerRadius(isUser ? 10 : 4, isUser ? 4 : 10, 10, 10),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(isUser ? 48 : 0, 3, isUser ? 0 : 48, 3),
            MaxWidth = 300,
            HorizontalAlignment = isUser ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Background = new SolidColorBrush(
                isUser
                    ? (light ? Color.FromRgb(0xDB, 0xEA, 0xFE) : Color.FromRgb(0x1E, 0x3A, 0x5F))
                    : (light ? Color.FromRgb(0xF1, 0xF5, 0xF9) : Color.FromRgb(0x17, 0x1E, 0x2E))),
            BorderBrush = new SolidColorBrush(
                isUser ? Color.FromArgb(0x40, 0x38, 0xBD, 0xF8) : Color.FromArgb(0x30, 0x38, 0xBD, 0xF8)),
            BorderThickness = new Thickness(1),
        };
        if (italic) content.FontStyle = FontStyles.Italic;
        content.Foreground = new SolidColorBrush(
            light ? Color.FromRgb(0x0F, 0x17, 0x2A) : (isUser ? Color.FromRgb(0xE8, 0xEE, 0xF8) : Color.FromRgb(0xF8, 0xFA, 0xFC)));
        border.Child = content;
        return border;
    }

    private void TrimHistory()
    {
        while (_history.Count > MaxHistoryTurns * 2)
            _history.RemoveAt(0);
    }

    private void ScrollToEnd()
    {
        ScrollMessages.UpdateLayout();
        ScrollMessages.ScrollToEnd();
    }

    // ================================================================ 发送 / AI

    private async void BtnSend_Click(object sender, RoutedEventArgs e) => await SendAsync();

    private void TxtInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = SendAsync();
        }
    }

    /// <summary>面板自己的对话：带历史发给 AI，回复追加到面板并按需播报。</summary>
    private async Task SendAsync()
    {
        var text = TxtInput.Text?.Trim();
        if (string.IsNullOrWhiteSpace(text)) return;

        TxtInput.Clear();
        AppendUserMessage(text);

        if (_cts != null)
        {
            AppendAssistantMessage("（上一个问题还在处理，稍等）");
            return;
        }

        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        try
        {
            // 新通道：注入的会话自己维护历史、跑工具循环、处理插话。
            var session = Session;
            if (session != null)
            {
                var result = await session.SendAsync(text, ct);
                if (result.Success)
                {
                    var replyText = string.IsNullOrWhiteSpace(result.Text) ? "（本轮没有文本结论）" : result.Text;
                    AppendAssistantMessage(replyText);
                    if (VoiceSpeaker.Enabled && replyText.Length <= 160) VoiceSpeaker.Speak(replyText);
                }
                else if (!result.Cancelled)
                {
                    AppendAssistantMessage("AI 调用失败：" + (result.Error ?? "未知错误"));
                }
                return;
            }

            var analyzer = await AIAnalyzerFactory.CreateAsync(SettingsStore.Load());
            var prompt = BuildHistoryPrompt(text);

            var systemPrompt = ChatSystemPrompt;

            // OpenAI 兼容通道走原生 function calling：历史消息、tool_calls、role=tool 回灌、
            // 多步循环。网页逆向通道没有该协议，保留旧的文本 JSON 兼容路径。
            if (analyzer is OpenAICompatibleAnalyzer openAi)
            {
                var host = ShellWindow.Current;
                if (host == null) throw new InvalidOperationException("主界面尚未就绪，无法读取对局数据。");

                var history = _history.Take(_history.Count - 1)
                    .Select(h => (h.Role, h.Text)).ToList();
                var agentResult = await openAi.CompleteAgentAsync(systemPrompt, text, history,
                    name => Dispatcher.InvokeAsync(() => host.ExecuteAiTool(name)).Task, ct);
                if (!agentResult.Success)
                    throw new InvalidOperationException(agentResult.Error ?? "AI 调用失败");

                var answerText = agentResult.Content ?? "";
                // 工具协议的正文剥离开关保留，防止模型在原生调用之外又夹带旧格式 JSON
                var nativeExtraCalls = AiToolProtocol.Parse(answerText);
                if (nativeExtraCalls.Count > 0)
                {
                    var extra = new StringBuilder();
                    foreach (var call in nativeExtraCalls) extra.AppendLine(host.ExecuteAiTool(call.Name));
                    answerText = (answerText + "\n\n" + extra).Trim();
                }
                AppendAssistantMessage(answerText);
                if (VoiceSpeaker.Enabled && answerText.Length <= 160) VoiceSpeaker.Speak(answerText);
                return;
            }

            systemPrompt += "\n\n" + AiToolProtocol.Catalog();
            var answer = await StreamRoundAsync(analyzer, systemPrompt, prompt, ct);

            // ---- 按需取数：模型要数据 → 本地执行 → 回灌一次（最多一轮，防抖）----
            var calls = AiToolProtocol.Parse(answer);
            if (calls.Count > 0)
            {
                var host = ShellWindow.Current;
                if (host == null)
                {
                    AppendAssistantMessage("（当前没有主界面实例，无法读取实时数据）");
                    return;
                }

                var toolText = new StringBuilder();
                var used = new List<string>();
                foreach (var c in calls)
                {
                    used.Add(c.Name);
                    toolText.AppendLine($"【工具 {c.Name} 返回】");
                    toolText.AppendLine(host.ExecuteAiTool(c.Name));
                    toolText.AppendLine();
                }
                AppendAssistantMessage("（按需取数：" + string.Join("、", used) + "）");

                answer = await StreamRoundAsync(analyzer, systemPrompt,
                    prompt + "\n\n" + toolText +
                    "\n上面的数据刚取到。请只给结论（≤120 字），不要复述数据。",
                    ct);
            }

            if (!string.IsNullOrWhiteSpace(answer))
            {
                _history.Add(("assistant", answer));
                TrimHistory();

                // 面板在游戏中通常叠在小地图/战况旁边，念出来更安全
                if (VoiceSpeaker.Enabled && answer.Length <= 160)
                    VoiceSpeaker.Speak(answer);
            }
        }
        catch (OperationCanceledException)
        {
            // 用户取消：什么都别补，气泡已经在那儿
        }
        catch (Exception ex)
        {
            AppendAssistantMessage("对话异常：" + ex.Message);
            AppLog.Warn("对话面板 AI 调用失败: " + ex.Message);
        }
        finally
        {
            try { _cts?.Dispose(); } catch { }
            _cts = null;

            // 发完一条就回到语音模式：玩家在游戏里打字机会极少，默认应该一直听着
            if (!_voiceMode) RestoreVoiceNow("发送完成");
        }
    }

    /// <summary>
    /// 流式渲染一轮回答：chunk 先进缓冲，UI 定时器按 24ms/4 字"打字机"吐出，
    /// 这样即使服务端一次给一大段，看起来也是逐字出现的。
    ///
    /// 【工具调用抑制】模型的 toolCalls 也是一段 JSON，直接显示会很难看。
    /// 所以拿到第一个非空字符时判断：是 { 或 [ 就整轮不渲染，等结束再由调用方解析。
    ///
    /// 返回最终文本（失败返回空串，并把错误写进气泡里）。
    /// </summary>
    private async Task<string> StreamRoundAsync(
        IAIBattleAnalyzer analyzer, string systemPrompt, string prompt, CancellationToken ct)
    {
        const string caret = "▍";
        var pending = new StringBuilder();
        bool decided = false, suppressed = false, finished = false;

        var bubble = AddLiveBubble(out var liveText);
        liveText.Text = caret;

        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(24)
        };
        timer.Tick += (_, _) =>
        {
            string take;
            lock (pending)
            {
                if (pending.Length == 0)
                {
                    if (finished) timer.Stop();
                    return;
                }
                int n = Math.Min(4, pending.Length);
                take = pending.ToString(0, n);
                pending.Remove(0, n);
            }

            if (!decided)
            {
                var head = take.TrimStart();
                if (head.Length == 0) return;
                decided = true;
                suppressed = head[0] is '{' or '[';
                if (suppressed) bubble.Visibility = Visibility.Collapsed;
                else liveText.Text = "";
            }
            if (suppressed) return;

            liveText.Text = liveText.Text.TrimEnd('▍') + take + caret;
            ScrollToEnd();
        };
        timer.Start();

        var r = await analyzer.CompleteTextStreamAsync(systemPrompt, prompt, chunk =>
        {
            lock (pending) pending.Append(chunk);
        }, ct);

        // 收尾：剩余字符一次冲出去（定时器可能还在等下一拍）
        finished = true;
        lock (pending)
        {
            if (!decided)
            {
                var head = pending.ToString().TrimStart();
                decided = true;
                suppressed = head.Length > 0 && (head[0] is '{' or '[');
                if (suppressed) bubble.Visibility = Visibility.Collapsed;
                else liveText.Text = "";
            }
            if (!suppressed && pending.Length > 0)
                liveText.Text = liveText.Text.TrimEnd('▍') + pending;
            pending.Clear();
        }
        timer.Stop();

        if (suppressed)
        {
            PanelMessages.Children.Remove(bubble);
            return "";
        }

        liveText.Text = liveText.Text.TrimEnd('▍');

        if (!r.Success)
        {
            liveText.Text = "AI 调用失败：" + (r.Error ?? "未知错误");
            return "";
        }

        var answer = string.IsNullOrWhiteSpace(liveText.Text) ? (r.Content ?? "").Trim() : liveText.Text.Trim();
        return answer;
    }

    /// <summary>加一条可增量更新的 AI 气泡（无边框动画，直接往 TextBlock 里追加文字）。</summary>
    private Border AddLiveBubble(out TextBlock output)
    {
        var txt = new TextBlock
        {
            Text = "",
            Foreground = new SolidColorBrush(Color.FromRgb(0xF8, 0xFA, 0xFC)),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        };
        var border = MakeBubble(txt, isUser: false, italic: false);
        PanelMessages.Children.Add(border);
        if (PanelMessages.Children.Count > 40) PanelMessages.Children.RemoveAt(0);
        ScrollToEnd();
        output = txt;
        return border;
    }

    /// <summary>
    /// 把历史对话压进 prompt。CompleteTextAsync 是单轮接口，
    /// 多轮上下文只能靠把历史写成对话稿——对短对话（≤12 轮）效果足够好。
    /// </summary>
    private string BuildHistoryPrompt(string current)
    {
        if (_history.Count <= 1) return current;

        var sb = new StringBuilder();
        sb.AppendLine("【此前对话】");
        // 不含最后一条（当前输入），只带之前的
        for (int i = 0; i < _history.Count - 1; i++)
        {
            var (role, msg) = _history[i];
            sb.AppendLine(role == "user" ? $"用户：{msg}" : $"助手：{msg}");
        }
        sb.AppendLine();
        sb.AppendLine("【本次提问】");
        sb.AppendLine(current);
        return sb.ToString();
    }

    /// <summary>
    /// 系统提示词（2026-10-31 参考 DSH 重写）。
    ///
    /// DSH 的提示词风格是**极短、命令式、只写规则**：一句身份 + 环境约束 + 硬纪律 + 工具用法，
    /// 不写"你是一个乐于助人的助手"这类废话，也不列输出模板。实测这种写法模型更听话、输出更短。
    /// 这里按同一结构改写，并把"战斗中被打断"这个真实场景写进环境里。
    /// </summary>
    private const string ChatSystemPrompt =
        """
        你是《战舰世界》战斗助手「小艺」，运行在玩家的 Windows 桌面上。玩家随时可能在开炮、躲雷或被点亮。

        【环境】
        - 回答会被念出来（TTS），也会贴在屏幕右侧的小面板上；打断是常态，长答案没人看。
        - 你看不到游戏画面。所有事实只能来自宿主给你的数据，或你自己调工具取的数据。

        【纪律】
        - 中文。先结论，后理由。默认 1~3 句、不超过 120 字；只有用户明确说"详细分析"才展开。
        - 只说数据里有的。没给的距离/血量/航向/消耗品一律说"没看到"或"未知"；绝不编造，绝不用常识补全。
        - 不复述输入数据、不罗列参数、不写开场白和总结套话。
        - 给可执行动作，不给选项清单（"立刻右转 30 度脱离" 而不是 "你可以考虑……或者……"）。
        - 数据与直觉冲突时以数据为准；用了几秒前的快照就标一句"按 X 秒前数据"。

        【输出】
        默认纯文本。需要结构化（走位路线、标记点）时，正文之后单独给一个 ```json 代码块，不要混在正文里。
        """;

    // ================================================================ 语音 / 键盘切换

    /// <summary>
    /// 需求 7.2(b)：用户点击输入框 → 改键盘输入 + 临时关闭语音。
    /// 只在第一次点击时切换（之后输入框获得焦点、反复点击不该来回开关语音）。
    /// </summary>
    private void TxtInput_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        TxtInput.Focus();
        if (!_keyboardEngaged)
        {
            _keyboardEngaged = true;
            SetVoiceMode(false, announce: true);
            VoicePauseRequested?.Invoke();
        }
        StartVoiceIdleRestore();   // 10 秒没打字就自动回到语音，别让人以为"语音坏了"
        e.Handled = false;  // 放行默认焦点行为
    }

    private System.Windows.Threading.DispatcherTimer? _voiceIdle;

    /// <summary>
    /// 键盘模式下的自动恢复：10 秒没有输入就把语音重新打开。
    ///
    /// 【为什么必须做】用户实测"唤醒后再说话完全没反应"——
    /// 根因是面板一进键盘模式就 `VoicePauseRequested` 停掉麦克风，而恢复只有两条路：
    /// 点麦克风按钮 / 关面板。人一忙就忘了点，于是整局语音都哑着。
    /// </summary>
    private void StartVoiceIdleRestore()
    {
        if (_voiceIdle == null)
        {
            _voiceIdle = new System.Windows.Threading.DispatcherTimer
            { Interval = TimeSpan.FromSeconds(10) };
            _voiceIdle.Tick += (_, _) =>
            {
                _voiceIdle!.Stop();
                if (!_voiceMode) RestoreVoiceNow("键盘模式 10 秒无输入");
            };
        }
        _voiceIdle.Stop();
        _voiceIdle.Start();
    }

    /// <summary>立刻恢复语音监听（幂等：已经是语音模式就只停定时器）。</summary>
    private void RestoreVoiceNow(string reason)
    {
        _voiceIdle?.Stop();
        _keyboardEngaged = false;
        if (!_voiceMode) SetVoiceMode(true, announce: false);
        try { VoiceResumeRequested?.Invoke(); } catch { }
        AppLog.Info($"语音已恢复（{reason}）");
    }

    private void BtnVoiceToggle_Click(object sender, RoutedEventArgs e)
    {
        // 手动切换是双向的：键盘 → 恢复语音（并重新激活唤醒监听）
        SetVoiceMode(!_voiceMode, announce: true);
        if (_voiceMode)
        {
            _keyboardEngaged = false;
            VoiceResumeRequested?.Invoke();
        }
        else
        {
            VoicePauseRequested?.Invoke();
        }
    }

    /// <summary>更新模式指示（绿点 + 文案 + 输入框占位）。</summary>
    private void SetVoiceMode(bool voice, bool announce)
    {
        _voiceMode = voice;
        bool light = ThemeManager.IsLight;
        if (voice)
        {
            VoiceDot.Fill = new SolidColorBrush(Color.FromRgb(0x34, 0xD3, 0x99));
            TxtMode.Text = "语音输入中（说话即可）";
            TxtInput.Text = string.IsNullOrEmpty(TxtInput.Text) ? "" : TxtInput.Text;
        }
        else
        {
            VoiceDot.Fill = new SolidColorBrush(Color.FromRgb(0xFB, 0xBF, 0x24));
            TxtMode.Text = "键盘输入（语音已暂停，10 秒无输入自动恢复）";
        }
    }

    /// <summary>由 ShellWindow 转接：语音引擎识别到一句话。面板打开时同步展示。</summary>
    public void ShowVoiceListening()
    {
        bool wasPaused = !_voiceMode;
        _keyboardEngaged = false;
        SetVoiceMode(true, announce: false);
        // 唤醒时如果之前被键盘模式停过麦克风，必须显式恢复，否则引擎还是停着的
        if (wasPaused)
        {
            try { VoiceResumeRequested?.Invoke(); } catch { }
            AppLog.Info("唤醒后恢复语音监听");
        }

        // 唤醒可能已经触发了「麦克风交接」：立刻按真实状态刷新一次，
        // 免得先显示「等待唤醒」再跳到「已交给微信输入法」（闪一下很难看）。
        RefreshHandoffBar();
    }

    // ================================================================ 麦克风交接（需求 2026-11-14）

    /// <summary>
    /// 绑定唤醒 → 麦克风交接的状态机（由 ShellWindow 在创建面板时注入）。
    ///
    /// 不订阅也能用：这时面板只显示「等待唤醒 / 语音输入中」，不会崩。
    /// 订阅的都是 already-UI-thread 的事件（状态机内部已经 Dispatcher 过了），
    /// 所以处理函数里可以直接碰控件。
    /// </summary>
    public void AttachHandoff(Services.Speech.VoiceMicHandoff? handoff)
    {
        if (ReferenceEquals(_handoff, handoff)) return;
        UnsubscribeHandoff();
        _handoff = handoff;
        if (_handoff != null)
        {
            _onHandoffState = (_, _) => RefreshHandoffBar();
            _onHandoffText = (text, _) => FillRecognizedText(text);
            try { _handoff.StateChanged += _onHandoffState; } catch { }
            try { _handoff.TextRecognized += _onHandoffText; } catch { }
        }
        RefreshHandoffBar();
    }

    private Services.Speech.VoiceMicHandoff? _handoff;
    private Action<Services.Speech.VoiceHandoffState, string>? _onHandoffState;
    private Action<string, Services.Speech.VoiceCaptureSource>? _onHandoffText;

    /// <summary>解绑交接事件（面板关闭/切换绑定时调用，避免已关闭的面板被闭包引用住）。</summary>
    private void UnsubscribeHandoff()
    {
        var handoff = _handoff;
        if (handoff != null)
        {
            try { if (_onHandoffState != null) handoff.StateChanged -= _onHandoffState; } catch { }
            try { if (_onHandoffText != null) handoff.TextRecognized -= _onHandoffText; } catch { }
        }
        _onHandoffState = null;
        _onHandoffText = null;
        _handoff = null;
    }

    /// <summary>
    /// 按状态机刷新那条状态栏：文字 + 绿点颜色 + 「停止识别」按钮的可见性。
    ///
    /// 只在「真正用得上」的时候显示：
    ///   · 等待唤醒：显示（一行提示，不占地方）；
    ///   · 交接/捕获/收尾/恢复：显示（这是用户需要知道"麦克风在谁手里"的时刻）；
    ///   · 语音未启用：隐藏——面板本来就有自己的消息流，没必要多一行"没启用"。
    /// </summary>
    private void RefreshHandoffBar()
    {
        try
        {
            var handoff = _handoff;
            if (handoff == null)
            {
                HandoffBar.Visibility = Visibility.Collapsed;
                BtnStopListening.Visibility = Visibility.Collapsed;
                return;
            }

            var state = handoff.State;
            string detail = handoff.StateDetail;

            HandoffBar.Visibility = state == Services.Speech.VoiceHandoffState.Idle
                ? Visibility.Collapsed
                : Visibility.Visible;

            TxtHandoffState.Text = Services.Speech.VoiceMicHandoff.DescribeState(state);
            TxtHandoffState.ToolTip = string.IsNullOrWhiteSpace(detail) ? null : detail;

            // 绿点：监听中=绿、交接/收尾/恢复=黄、等微信输入法说话=红（跟宿主窗口的小红点呼应）
            HandoffDot.Fill = new SolidColorBrush(state switch
            {
                Services.Speech.VoiceHandoffState.Listening => Color.FromRgb(0x34, 0xD3, 0x99),
                Services.Speech.VoiceHandoffState.WeTypeCapturing => Color.FromRgb(0xF8, 0x71, 0x71),
                _ => Color.FromRgb(0xFB, 0xBF, 0x24),
            });

            // 「停止识别」只在微信输入法正在录音时出现（别的阶段按了也没意义）
            BtnStopListening.Visibility = state == Services.Speech.VoiceHandoffState.WeTypeCapturing
                ? Visibility.Visible
                : Visibility.Collapsed;
            BtnStopListening.IsEnabled = state == Services.Speech.VoiceHandoffState.WeTypeCapturing;
        }
        catch (Exception ex)
        {
            AppLog.Warn("刷新麦克风交接状态失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 「停止识别」：取消这次的微信输入法捕获。
    /// 取消后状态机会关掉宿主窗口、把麦克风还给 sherpa —— 不需要我们做别的事。
    /// </summary>
    private void BtnStopListening_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _handoff?.RequestStopCapture();
            // 立刻置灰，防止连点两下（第二下没有意义，还会让用户以为没反应）
            BtnStopListening.IsEnabled = false;
            TxtHandoffState.Text = "正在结束录音…";
            AppLog.Info("面板：用户点击「停止识别」");
        }
        catch (Exception ex)
        {
            AppLog.Warn("停止识别失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 识别到的语音文本**填进输入框，但不发送**。
    ///
    /// 【为什么不自动发送】用户在游戏里，一句话可能被误识别成一个意思完全不同的问题，
    /// 自动发出去既浪费额度又可能让 AI 说一堆无关的话。填好、把光标放末尾，
    /// 用户确认无误按回车即可（面板本来就有 Enter 发送）。
    /// 【焦点】这里**不调用 Activate()/Focus()**：面板是 ShowActivated=False 弹出来的，
    /// 主动抢焦点会把玩家从游戏里踢出来（这是以前修过的 bug，别退回去）。
    /// 只更新文本和光标位置——用户下次点进来直接就能改。
    /// </summary>
    private void FillRecognizedText(string? text)
    {
        try
        {
            string t = text?.Trim() ?? string.Empty;
            if (t.Length == 0) return;

            // 输入框里已有用户没发出去的内容时追加而不是覆盖，不能悄悄吃掉他打的字
            TxtInput.Text = string.IsNullOrWhiteSpace(TxtInput.Text) ? t : TxtInput.Text.TrimEnd() + " " + t;
            TxtInput.CaretIndex = TxtInput.Text.Length;

            // 在对话流里留一条"我听到了什么"，用户能一眼看出语音这步是不是对的；
            // 它不是「用户提问」，所以用斜体灰色的系统气泡，不计入 AI 历史。
            AddSystemBubble("🎤 " + t);
        }
        catch (Exception ex)
        {
            AppLog.Warn("填入识别文本失败：" + ex.Message);
        }
    }

    /// <summary>加一条浅色的系统提示气泡（不计入对话历史，不会被发给 AI）。</summary>
    private void AddSystemBubble(string text)
    {
        var txt = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            FontStyle = FontStyles.Italic,
            Foreground = new SolidColorBrush(Color.FromRgb(0x9B, 0xA4, 0xB8)),
        };
        var border = MakeBubble(txt, isUser: false, italic: true);
        // 系统气泡靠右一点、更淡，跟真正的 AI 回复区分开
        border.HorizontalAlignment = HorizontalAlignment.Right;
        border.Opacity = 0.85;
        PanelMessages.Children.Add(border);
        if (PanelMessages.Children.Count > 40) PanelMessages.Children.RemoveAt(0);
        ScrollToEnd();
    }

    // ================================================================ 杂项

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Dismiss();

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 1) DragMove();
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);
}
