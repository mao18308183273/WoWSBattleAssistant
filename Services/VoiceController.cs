using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Speech.Recognition;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 语音指令 + 唤醒词。
///
/// 【两种工作模式】
///   ① 指令模式（默认常驻）：只认语法表里的短语，噪声不会被当成指令。
///   ② 提问模式（唤醒后临时进入）：喊唤醒词 → 助手回一声 → 接下来这句用**自由听写**识别，
///      识别结果整句送给 AI 当问题。
///
/// 【为什么用「两条语法 + 开关」而不是动态加载】
/// System.Speech 运行中反复 LoadGrammar/UnloadGrammar 有已知的竞态（引擎内部状态不同步，
/// 偶发 InvalidOperationException 后再也认不出）。两条语法在启动时都装好，
/// 只切换 Grammar.Enabled，切换是纯状态位操作，稳定得多。
///
/// 【为什么提问模式要关掉指令语法】
/// 否则用户问「对面航母在哪」，可能被指令语法的「分析」先吃掉，
/// 变成执行指令而不是提问。关掉指令语法，识别结果必然来自听写。
/// </summary>
public sealed class VoiceController : IDisposable
{
    private SpeechRecognitionEngine? _engine;
    private Grammar? _commandGrammar;
    private Grammar? _dictationGrammar;
    private readonly Dispatcher _dispatcher;
    private double _confidenceThreshold;
    private bool _userRequestedStop;
    private int _restartCount;
    private const int MaxRestarts = 3;

    /// <summary>提问模式的持续时长。到点自动退回指令模式，避免一直听写把无关对话也发出去。</summary>
    private static readonly TimeSpan QuestionWindow = TimeSpan.FromSeconds(9);

    /// <summary>提问模式计时器（到点切回指令模式）。</summary>
    private DispatcherTimer? _questionTimer;

    /// <summary>是否处于提问模式（唤醒后）。</summary>
    public bool InQuestionMode { get; private set; }

    /// <summary>唤醒词（默认「小艺小艺」）。可运行时改。</summary>
    public string WakeWord { get; set; } = "小艺小艺";

    /// <summary>识别到指令（来自指令语法）。</summary>
    public event Action<string, double>? CommandRecognized;

    /// <summary>识别到唤醒词。参数是命中的唤醒词全文。</summary>
    public event Action<string>? WakeWordDetected;

    /// <summary>提问模式下识别到的问题文本。</summary>
    public event Action<string>? QuestionRecognized;

    /// <summary>状态变化（给 UI 显示）。</summary>
    public event Action<string>? StatusChanged;

    public bool IsRunning => _engine != null;

    public VoiceController(Dispatcher dispatcher, double confidenceThreshold = 0.5)
    {
        _dispatcher = dispatcher;
        _confidenceThreshold = confidenceThreshold;
    }

    /// <summary>运行时更新置信度阈值，无需重启引擎。</summary>
    public void UpdateConfidenceThreshold(double threshold) => _confidenceThreshold = threshold;

    // ================================================================ 启动 / 停止

    public void Start()
    {
        if (_engine != null) return;
        try
        {
            _userRequestedStop = false;
            var culture = new CultureInfo("zh-CN");

            var all = SpeechRecognitionEngine.InstalledRecognizers().ToList();
            AppLog.Info($"可用语音识别器: {all.Count} 个");
            foreach (var r in all) AppLog.Info($"  [{r.Culture.Name}] {r.Name}");

            var info = all.FirstOrDefault(r => r.Culture.Equals(culture));
            if (info != null)
            {
                _engine = new SpeechRecognitionEngine(info);
                AppLog.Info($"zh-CN 引擎: {info.Name}");
            }
            else
            {
                AppLog.Warn("无 zh-CN 引擎，尝试默认引擎");
                try { _engine = new SpeechRecognitionEngine(); }
                catch (Exception ex)
                {
                    AppLog.Error("默认引擎创建失败: " + ex.Message);
                    StatusChanged?.Invoke("未找到语音识别引擎");
                    return;
                }
            }

            _engine.SpeechRecognized += OnSpeechRecognized;
            _engine.SpeechRecognitionRejected += OnSpeechRejected;
            _engine.RecognizeCompleted += OnRecognizeCompleted;
            _engine.AudioStateChanged += (_, args) =>
            {
                if (args.AudioState == AudioState.Stopped && !_userRequestedStop)
                {
                    AppLog.Warn("音频意外停止，2 秒后尝试重启");
                    Task.Delay(2000).ContinueWith(_ => TryRestart());
                }
            };

            // ---- 语法一：指令（含唤醒词）----
            try
            {
                var cmds = new Choices();
                cmds.Add("截图", "截取小地图", "截小地图", "截", "分析", "开始分析", "分析战局",
                    "清空", "重置", "自动模式", "手动模式", "精简模式", "完整模式", "迷你模式", "简洁模式",
                    "最小化", "最小化窗口", "最小化悬浮窗", "恢复", "恢复窗口", "还原窗口",
                    "战力浮窗", "战力悬浮窗", "打开战力", "显示战力", "关闭战力", "隐藏战力", "收起战力",
                    "详细", "看详细", "展开详情", "简略", "看简略", "收起详情",
                    "复制", "复制结果", "发送", "发送消息", "设置", "打开设置", "关闭设置",
                    // 唤醒词变体：中文识别对叠词容易漏字，多给几个写法提高命中率
                    "小艺小艺", "小艺", "小意小意", "小艺小亿");
                _commandGrammar = new Grammar(new GrammarBuilder(cmds) { Culture = culture })
                {
                    Name = "commands",
                    Enabled = true
                };
                _engine.LoadGrammar(_commandGrammar);
                AppLog.Info("指令语法已加载");
            }
            catch (Exception ex)
            {
                AppLog.Error("指令语法加载失败: " + ex.Message);
            }

            // ---- 语法二：自由听写（默认关，唤醒后才开）----
            try
            {
                _dictationGrammar = new DictationGrammar { Name = "question", Enabled = false };
                _engine.LoadGrammar(_dictationGrammar);
                AppLog.Info("听写语法已加载（默认禁用，唤醒后启用）");
            }
            catch (Exception ex)
            {
                AppLog.Warn("听写语法加载失败（唤醒提问将不可用）: " + ex.Message);
                _dictationGrammar = null;
            }

            // ---- 音频输入 ----
            try
            {
                _engine.SetInputToDefaultAudioDevice();
                AppLog.Info("已设置默认麦克风");
            }
            catch (Exception ex)
            {
                AppLog.Error("麦克风打开失败: " + ex.Message);
                try { _engine.SetInputToNull(); } catch { }
            }

            _engine.BabbleTimeout = TimeSpan.FromSeconds(0);
            _engine.EndSilenceTimeout = TimeSpan.FromSeconds(0);
            _engine.InitialSilenceTimeout = TimeSpan.FromSeconds(0);
            _engine.RecognizeAsync(RecognizeMode.Multiple);
            _restartCount = 0;
            StatusChanged?.Invoke("语音已启动");
            AppLog.Info("语音识别启动完成");
        }
        catch (Exception ex)
        {
            StatusChanged?.Invoke("语音启动失败: " + ex.Message);
            AppLog.Error("语音启动异常", ex);
            _engine?.Dispose();
            _engine = null;
        }
    }

    public void Stop()
    {
        if (_engine == null) return;
        try
        {
            _userRequestedStop = true;
            _questionTimer?.Stop();
            _engine.RecognizeAsyncCancel();
            _engine.SetInputToNull();
        }
        catch { }
    }

    public void Dispose()
    {
        Stop();
        try { _questionTimer?.Stop(); } catch { }
        _questionTimer = null;
        _engine?.Dispose();
        _engine = null;
        _commandGrammar = null;
        _dictationGrammar = null;
    }

    // ================================================================ 识别

    private void OnSpeechRecognized(object? sender, SpeechRecognizedEventArgs args)
    {
        var text = (args.Result?.Text ?? "").Trim();
        var conf = args.Result?.Confidence ?? 0;
        AppLog.Info($"语音识别: \"{text}\" conf={conf:0.00} 提问模式={InQuestionMode}");

        if (string.IsNullOrWhiteSpace(text)) return;

        // 提问模式：这一句整体当问题，不做指令匹配
        if (InQuestionMode)
        {
            // 听写模式的置信度普遍偏低（长句更是），阈值比指令模式放宽 0.15
            if (conf < Math.Max(0.2, _confidenceThreshold - 0.15))
            {
                AppLog.Info("  提问置信度不足，忽略");
                return;
            }
            ExitQuestionMode("问题已收到");
            _dispatcher.Invoke(() =>
            {
                try { QuestionRecognized?.Invoke(text); }
                catch (Exception ex) { AppLog.Error("问题处理异常: " + ex.Message, ex); }
            });
            return;
        }

        if (conf < _confidenceThreshold)
        {
            AppLog.Info("  置信度过低，忽略");
            return;
        }

        // 唤醒词优先于指令：避免「小艺小艺」被当成别的东西
        if (IsWakeWord(text))
        {
            _dispatcher.Invoke(() =>
            {
                try
                {
                    EnterQuestionMode();
                    WakeWordDetected?.Invoke(text);
                }
                catch (Exception ex) { AppLog.Error("唤醒处理异常: " + ex.Message, ex); }
            });
            return;
        }

        var cmd = MapToCommand(text);
        if (cmd != null)
        {
            AppLog.Info($"  匹配指令: {cmd}");
            _dispatcher.Invoke(() =>
            {
                try { CommandRecognized?.Invoke(cmd, conf); }
                catch (Exception ex) { AppLog.Error("指令执行异常: " + ex.Message, ex); }
            });
        }
        else
        {
            AppLog.Info("  未匹配指令");
        }
    }

    private void OnSpeechRejected(object? sender, SpeechRecognitionRejectedEventArgs args)
    {
        // 只在提问模式下关心被拒（说明用户说的话没识别出来），指令模式被拒是常态不用记
        if (!InQuestionMode) return;
        var txt = args.Result?.Text ?? "";
        if (!string.IsNullOrWhiteSpace(txt))
            AppLog.Info($"提问被拒: \"{txt}\" cf={args.Result?.Confidence:0.00}");
    }

    /// <summary>判断识别文本是否是唤醒词。容忍识别引擎把叠词识别成单次、或带「在吗」。</summary>
    private bool IsWakeWord(string text)
    {
        var t = text.Replace(" ", "").Replace("\u3000", "");
        foreach (var w in new[] { WakeWord, "小艺", "小意", "小艺在吗" })
        {
            if (string.IsNullOrWhiteSpace(w)) continue;
            if (t.Contains(w, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    // ================================================================ 提问模式切换

    /// <summary>进入提问模式：关指令语法、开听写，起一个超时计时器。</summary>
    private void EnterQuestionMode()
    {
        if (_dictationGrammar == null)
        {
            AppLog.Warn("听写语法不可用，唤醒后无法提问");
            return;
        }
        InQuestionMode = true;
        try
        {
            if (_commandGrammar != null) _commandGrammar.Enabled = false;
            _dictationGrammar.Enabled = true;
        }
        catch (Exception ex) { AppLog.Warn("切换语法失败: " + ex.Message); }

        StatusChanged?.Invoke("在听…");

        _questionTimer?.Stop();
        _questionTimer = new DispatcherTimer { Interval = QuestionWindow };
        _questionTimer.Tick += (_, _) =>
        {
            _questionTimer?.Stop();
            ExitQuestionMode("提问超时，已回到指令模式");
        };
        _questionTimer.Start();
    }

    /// <summary>退出提问模式：切回指令语法。</summary>
    private void ExitQuestionMode(string reason)
    {
        if (!InQuestionMode) return;
        InQuestionMode = false;
        try
        {
            if (_dictationGrammar != null) _dictationGrammar.Enabled = false;
            if (_commandGrammar != null) _commandGrammar.Enabled = true;
        }
        catch (Exception ex) { AppLog.Warn("恢复指令语法失败: " + ex.Message); }
        _questionTimer?.Stop();
        _questionTimer = null;
        StatusChanged?.Invoke("语音已启动");
        AppLog.Info("退出提问模式: " + reason);
    }

    // ================================================================ 指令映射

    private static string? MapToCommand(string t)
    {
        t = t.Replace(" ", "").Replace("\u3000", "").Trim();
        return t switch
        {
            "截图" or "截取小地图" or "截小地图" or "截" => "截小地图",
            "分析" or "开始分析" or "分析战局" => "分析",
            "清空" or "重置" => "清空",
            "自动模式" => "切自动",
            "手动模式" => "切手动",
            "精简模式" or "完整模式" or "迷你模式" or "简洁模式" => t.Replace("模式", ""),
            "精简" or "完整" or "迷你" or "简洁" => t,
            "最小化" or "最小化窗口" or "最小化悬浮窗" => "最小化",
            "恢复" or "恢复窗口" or "还原窗口" => "恢复",
            "战力浮窗" or "战力悬浮窗" or "打开战力" or "显示战力" => "开战力",
            "关闭战力" or "隐藏战力" or "收起战力" => "关战力",
            "详细" or "看详细" or "展开详情" => "看详细",
            "简略" or "看简略" or "收起详情" => "看简略",
            "复制" or "复制结果" => "复制",
            "发送" or "发送消息" => "发送",
            "设置" or "打开设置" => "设置",
            "关闭设置" => "关闭设置",
            _ => null
        };
    }

    public static string? GetInstalledRecognizerInfo()
    {
        try
        {
            return SpeechRecognitionEngine.InstalledRecognizers()
                .FirstOrDefault(r => r.Culture.Name == "zh-CN")?.Name;
        }
        catch (Exception ex)
        {
            AppLog.Warn("获取语音识别器信息失败: " + ex.Message);
            return null;
        }
    }

    // ================================================================ 异常恢复

    private void OnRecognizeCompleted(object? sender, RecognizeCompletedEventArgs args)
    {
        var err = args.Error;
        _engine?.Dispose();
        _engine = null;
        _commandGrammar = null;
        _dictationGrammar = null;
        InQuestionMode = false;

        if (err != null)
        {
            AppLog.Error($"语音异常: {err.GetType().Name}: {err.Message}", err);
            StatusChanged?.Invoke($"语音错误: {err.Message}");
            if (err is InvalidOperationException)
            {
                AppLog.Warn("内部错误，已禁用语音（重启软件可恢复）");
                return;
            }
            if (!_userRequestedStop) TryRestart();
        }
        else if (!_userRequestedStop)
        {
            TryRestart();
        }
    }

    private void TryRestart()
    {
        if (_restartCount >= MaxRestarts)
        {
            AppLog.Warn("语音重启次数用尽，放弃自动恢复");
            return;
        }
        _restartCount++;
        Task.Delay(3000).ContinueWith(_ =>
        {
            try
            {
                Start();
                if (_engine != null) _restartCount = 0;
            }
            catch (Exception ex) { AppLog.Error("语音重启异常: " + ex.Message); }
        });
    }
}
