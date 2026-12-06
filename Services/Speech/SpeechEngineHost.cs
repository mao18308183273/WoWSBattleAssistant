using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Services.Voice;

namespace WoWSBattleAssistant.Services.Speech;

/// <summary>
/// 语音识别宿主：在「sherpa-onnx 本地离线引擎」和「Windows 系统引擎（SAPI）」之间切换，
/// 对上层（ShellWindow）暴露**一套统一事件**，上层不需要知道用的是哪个引擎。
///
/// 【为什么还要这一层】
/// 两个引擎的能力不同：
///   · VoiceController（SAPI）自带"命令语法 + 自由听写"双语法，所以有独立的 QuestionRecognized；
///   · SherpaSpeechEngine 没有语法约束（永远是自由听写），识别出来的是一句自由文本。
/// 如果让上层分别处理，ShellWindow 里会出现一堆 if/else。这里把差异吸收掉：
///   · 句子命中"提问关键词" → QuestionRecognized（走 AI 问答）；
///   · 句子命中动作词 → CommandRecognized（带相似度分数）；
///   · 都不命中 → 只记日志，不误触发。
///
/// 【自动选择与降级】
/// 选择 sherpa 但模型没导入 / 原生库缺失 / 麦克风打不开时，**自动降级到系统 SAPI**，
/// 并把"为什么降级 + 模型去哪下"通过 StatusChanged 明说（写进运行日志，不静默失效）。
///
/// 【线程】
/// 两个引擎的事件都在**各自的识别线程**触发，本类把 sherpa 的回调切回 UI 线程
/// （ShellWindow 的处理函数里有大量 UI 操作），SAPI 本来就在 UI 线程回调。订阅方无需再切。
/// </summary>
public sealed class SpeechEngineHost : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly object _gate = new();

    private VoiceController? _sapi;
    private SherpaSpeechEngine? _sherpa;

    /// <summary>已释放（Dispose 后所有入口都要安全忽略）。</summary>
    private bool _disposed;

    /// <summary>
    /// 微信输入法云语音通道（可选，优先级最高的"免麦克风"引擎）。
    ///
    /// 它和上面两个引擎有个本质差别：**它不常驻监听、也没有唤醒词**。
    /// 它只在"上层明确要一句话"时开一次宿主窗口，用户说完返回文本。
    /// 所以它不进 <see cref="Start"/> 的常驻启动流程，而是由
    /// <see cref="ListenOnceAsync"/> / <see cref="RequestWeTypeCapture"/> 按需拉起。
    /// </summary>
    private WeTypeVoiceService? _wetype;

    /// <summary>引擎优先级（设置里的 VoiceEnginePriority，已解析成有序列表，第一项优先级最高）。</summary>
    private SpeechEngineKind[] _priority = { SpeechEngineKind.WeType, SpeechEngineKind.Sherpa, SpeechEngineKind.System };

    /// <summary>
    /// 设置里的「自动选择语音引擎」开关（AutoSelectSpeechEngine）。
    /// true = 按 <see cref="_priority"/> 自动挑并降级；false = 严格只用 <see cref="_kind"/>，失败就报错、不偷偷换。
    /// </summary>
    private bool _autoSelect = true;

    private double _confidence = 0.55;
    private string _wakeWord = "小艺小艺";
    private SpeechEngineKind _kind = SpeechEngineKind.Sherpa;
    private string _modelPath = "";

    /// <summary>
    /// 当前的设置快照（只读引用）。宿主持有 ShellWindow 传进来的那个实例，
    /// 所以设置页保存后这里**自动**看到新值——唤醒交接的开关不需要重启程序就能生效。
    /// </summary>
    private readonly AppSettings _settings;

    /// <summary>
    /// 唤醒 → 麦克风交接 → 回传 → 恢复 状态机（懒创建，第一次用到时才建）。
    ///
    /// 它和 <see cref="Start"/> 的关系：sherpa 常开监听占着麦克风，微信输入法就拿不到；
    /// 所以唤醒命中时由状态机**当场把 sherpa 停掉**、把设备让出去，拿到文本后再启动回来。
    /// 生命周期方法的循环要小心：状态机内部调 <see cref="_startListenerForHandoff"/>
    /// 时会**绕过**「已让出麦克风」这个闸门，否则恢复那一步会自己把自己挡住。
    /// </summary>
    private VoiceMicHandoff? _handoff;

    /// <summary>状态机的懒创建锁（它要在 UI 线程建，而 <see cref="EnsureHandoff"/> 可能被任意线程调到）。</summary>
    private readonly object _handoffGate = new();

    /// <summary>交接进行中：<see cref="Start"/> 不应在此时把麦克风抢回来（由状态机自己决定何时恢复）。</summary>
    private volatile bool _handoffActive;

    /// <summary>本次会话实际启用的引擎（降级后与设置里选的不同，用于状态显示）。</summary>
    private string _activeEngine = "";

    /// <summary>最近一次降级/失败原因，给设置页和日志看。</summary>
    private string _lastFallbackReason = "";

    public SpeechEngineHost(Dispatcher dispatcher, AppSettings settings)
    {
        _dispatcher = dispatcher;
        _settings = settings;
        _confidence = Math.Clamp(settings.VoiceConfidenceThreshold, 0, 1);
        _wakeWord = string.IsNullOrWhiteSpace(settings.WakeWord) ? "小艺小艺" : settings.WakeWord!;
        _kind = NormalizeKind(settings.SpeechEngine);
        _modelPath = settings.SherpaModelPath ?? "";
        _autoSelect = settings.AutoSelectSpeechEngine;
        _priority = ResolvePriority(settings);
    }

    /// <summary>
    /// 把"严格度"换算成指定引擎的阈值（没有 Host 实例时也能算，设置页自检用）。
    ///
    /// sherpa 的阈值是"与命令模板的最小相似度（1-CER）"，语义与"严格度"基本同刻度；
    /// SAPI 用的是系统识别置信度，同一严格度下数值天然偏低，所以整体下移
    /// <see cref="SapiThresholdOffset"/>（0.55 严格度 ⇒ SAPI 0.40，保持历史默认值语义）。
    /// WeType 走的是云端大模型，没有可调的置信度阈值，返回严格度本身（仅作显示）。
    /// </summary>
    public static double ThresholdFor(SpeechEngineKind kind, double strictness)
    {
        double s = double.IsNaN(strictness) ? 0.55 : Math.Clamp(strictness, 0, 1);
        return kind == SpeechEngineKind.System
            ? Math.Clamp(s - SapiThresholdOffset, 0.05, 0.95)
            : Math.Clamp(s, 0.05, 0.95);
    }

    /// <summary>"严格度"→ SAPI 置信度阈值的偏移量。0.55 严格度 ⇒ SAPI 0.40（保持默认值语义）。</summary>
    public const double SapiThresholdOffset = 0.15;

    /// <summary>
    /// 把设置里的「引擎优先级」字符串解析成有序枚举数组。
    ///
    /// 设置值形如 <c>"WeType,Sherpa,Sapi"</c>：
    ///   · 接受 WeType / WeType / 微信 / 微信输入法、Sherpa / 本地 / sherpa-onnx、Sapi / SAPI / System / 系统；
    ///   · 大小写不敏感、允许空格与中文逗号分隔；
    ///   · 没写到的引擎按默认顺序补在后面（保证"总有引擎可用"）；
    ///   · 全空/全错 → 用默认优先级 <c>WeType,Sherpa,System</c>。
    /// </summary>
    public static SpeechEngineKind[] ParsePriority(string? raw)
    {
        var list = new System.Collections.Generic.List<SpeechEngineKind>();
        foreach (string rawItem in (raw ?? string.Empty).Split(new[] { ',', '，', ';', '；', '|', ' ', '/', '\t' },
                                                              StringSplitOptions.RemoveEmptyEntries))
        {
            string t = rawItem.Trim();
            if (t.Length == 0) continue;
            SpeechEngineKind kind;
            if (t.Equals("WeType", StringComparison.OrdinalIgnoreCase) || t.Equals("微信", StringComparison.Ordinal)
                || t.Equals("微信输入法", StringComparison.Ordinal) || t.Equals("wetype", StringComparison.OrdinalIgnoreCase))
                kind = SpeechEngineKind.WeType;
            else if (t.Equals("Sherpa", StringComparison.OrdinalIgnoreCase) || t.Equals("本地", StringComparison.Ordinal)
                     || t.Equals("sherpa-onnx", StringComparison.OrdinalIgnoreCase))
                kind = SpeechEngineKind.Sherpa;
            else if (t.Equals("Sapi", StringComparison.OrdinalIgnoreCase) || t.Equals("System", StringComparison.OrdinalIgnoreCase)
                     || t.Equals("系统", StringComparison.Ordinal) || t.Equals("windows", StringComparison.OrdinalIgnoreCase))
                kind = SpeechEngineKind.System;
            else if (t.Equals("WeChat", StringComparison.OrdinalIgnoreCase))
                kind = SpeechEngineKind.WeChat;     // 兼容旧设置值
            else
                continue;                            // 不认识就跳过，不让脏配置把整条链打瘫

            if (!list.Contains(kind)) list.Add(kind);
        }

        if (list.Count == 0)
            return new[] { SpeechEngineKind.WeType, SpeechEngineKind.Sherpa, SpeechEngineKind.System };

        // 没写到的常驻引擎补在后面，保证降级链永远有出口
        foreach (var fallback in new[] { SpeechEngineKind.Sherpa, SpeechEngineKind.System })
            if (!list.Contains(fallback)) list.Add(fallback);

        return list.ToArray();
    }

    /// <summary>
    /// 生效的优先级：
    ///   · 勾了「自动选择语音引擎」→ 用设置里的 VoiceEnginePriority（默认 WeType,Sherpa,System）；
    ///   · 没勾 → **严格只用 Settings.SpeechEngine 选的那个**（失败就报错，不偷偷换），
    ///     这正是 AutoSelectSpeechEngine 的原有语义，这里不做任何放宽。
    /// </summary>
    private static SpeechEngineKind[] ResolvePriority(AppSettings settings)
    {
        if (!settings.AutoSelectSpeechEngine) return new[] { NormalizeKind(settings.SpeechEngine) };
        return ParsePriority(settings.VoiceEnginePriority);
    }

    /// <summary>识别到一条指令（文本, 置信度）。sherpa 的"置信度"是与命令模板的相似度（1-CER）。</summary>
    public event Action<string, double>? CommandRecognized;

    /// <summary>听到唤醒词。</summary>
    public event Action<string>? WakeWordDetected;

    /// <summary>识别到一个"提问"（走 AI 问答通道）。</summary>
    public event Action<string>? QuestionRecognized;

    /// <summary>状态变化（启动/停止/出错原因）。</summary>
    public event Action<string>? StatusChanged;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
                return _sapi?.IsRunning == true || _sherpa?.IsRunning == true;
        }
    }

    /// <summary>
    /// 当前引擎名（日志/排障页显示）。
    /// 注意"微信输入法云语音"是**按需**引擎（没有常驻监听），所以只要它参与了优先级链就报它。
    /// </summary>
    public string Name
    {
        get
        {
            lock (_gate)
            {
                if (_sherpa != null) return "Sherpa（本地离线）";
                if (_sapi != null) return "SystemSAPI（Windows 自带）";
                if (_kind == SpeechEngineKind.WeChat) return "微信输入法（桥接）";
                if (WeTypePreferred) return "微信输入法（云语音，按需）";
                return _kind == SpeechEngineKind.Sherpa ? "Sherpa(未启动)" : "SystemSAPI(未启动)";
            }
        }
    }

    /// <summary>
    /// 微信输入法云语音是否在本次优先级链里、且排在第一个（即"默认就用它"）。
    /// 上层可以据此决定要不要显示"按住 Ctrl+Win 说话"的提示。
    /// </summary>
    public bool WeTypePreferred => _priority.Length > 0 && _priority[0] == SpeechEngineKind.WeType;

    /// <summary>当前的引擎优先级（已解析，给设置页/排障页显示）。</summary>
    public SpeechEngineKind[] EnginePriority => _priority;

    /// <summary>当前引擎的人类可读描述，含失败原因。</summary>
    public string StatusText
    {
        get
        {
            lock (_gate)
            {
                if (_sherpa != null) return "sherpa｜" + _sherpa.StatusText;
                if (_sapi != null) return "系统 SAPI｜" + (_sapi.IsRunning ? "运行中" : "未运行")
                                           + (string.IsNullOrEmpty(_lastFallbackReason) ? "" : "（" + _lastFallbackReason + "）");
                if (_kind == SpeechEngineKind.WeChat)
                    return "微信输入法｜桥接模式（把光标放到面板输入框，用语音键说话）";
                if (WeTypePreferred)
                {
                    string we = _wetype == null
                        ? "微信输入法云语音｜未初始化"
                        : "微信输入法云语音｜" + (_wetype.IsAvailable ? "可用，按需开窗" : "不可用（" + _wetype.AvailabilityDetail + "）");
                    return string.IsNullOrEmpty(_lastFallbackReason) ? we : we + "（" + _lastFallbackReason + "）";
                }
                return string.IsNullOrEmpty(_lastFallbackReason) ? "未启动" : "未启动（" + _lastFallbackReason + "）";
            }
        }
    }

    /// <summary>本次会话实际在跑的引擎：Sherpa / SystemSAPI / (未启动)。设置页用来显示降级结果。</summary>
    public string ActiveEngineName
    {
        get { lock (_gate) return _activeEngine; }
    }

    /// <summary>
    /// 实时部分识别结果。
    ///   · sherpa：解码线程产出的部分文本；
    ///   · 微信输入法：由 <see cref="PartialTextChanged"/> 事件推送（这里返回最近一次，空表示没有）。
    /// 其它引擎为空。
    /// </summary>
    public string PartialText
    {
        get { lock (_gate) return _sherpa?.PartialText ?? _weTypePartial; }
    }

    /// <summary>微信输入法云语音最近一次的部分结果（只在内存里留一份给 PartialText 用）。</summary>
    private string _weTypePartial = string.Empty;

    /// <summary>唤醒词（运行时改会同步给引擎）。</summary>
    public string WakeWord
    {
        get => _wakeWord;
        set
        {
            _wakeWord = string.IsNullOrWhiteSpace(value) ? "小艺小艺" : value;
            lock (_gate)
            {
                // VoiceController 的唤醒词是普通属性；sherpa 用 UpdateWakeWord 重建别名表（O(1)）
                try { if (_sapi != null) _sapi.WakeWord = _wakeWord; } catch { }
                try { _sherpa?.UpdateWakeWord(_wakeWord); } catch { }
            }
        }
    }

    /// <summary>是否处于"刚被唤醒、正在等提问"的状态。</summary>
    public bool InQuestionMode
    {
        get
        {
            lock (_gate)
                return _sapi?.InQuestionMode == true || _sherpa?.InQuestionMode == true;
        }
    }

    /// <summary>
    /// 启动常驻监听（麦克风引擎）。
    ///
    /// 【WeType 不在这里启动】它是按需引擎：没有常驻监听、没有唤醒词，
    /// 只有上层要"一句话"时才开宿主窗口（见 <see cref="ListenOnceAsync"/>）。
    /// 但它的**可用性**在这里评估一次：可用就把 _activeEngine 标成 WeType，
    /// 让上层知道"默认会走微信输入法云语音"。
    ///
    /// 【优先级链】实际选择由 Priority 决定（AutoSelectSpeechEngine 勾选时用 VoiceEnginePriority，
    /// 不勾选时只有用户显式选的那一个，语义与改造前一致——不偷偷换引擎）：
    ///   · 链首是 WeType：评估可用性；可用则不再启动任何麦克风引擎（省麦克风、省 CPU）；
    ///     不可用 → 按链继续，回落 Sherpa / SAPI，并把原因写进日志；
    ///   · 链首是 Sherpa：跟原来完全一样（失败时按 AutoSelect 决定是否退到 SAPI）；
    ///   · 链首是 System：直接用 SAPI。
    /// </summary>
    public void Start()
    {
        // 交接进行中（麦克风正让给微信输入法 / 正在恢复）：**不要**再启动一遍。
        // 真正的恢复由状态机在 Restoring 阶段自己调 Start，这时 _handoffActive 已复位。
        // 少了这道闸门会出现"sherpa 刚让出麦克风，上层一调 Start 又抢回来"，微信输入法当场录不到音。
        if (_handoffActive)
        {
            AppLog.Info("[语音交接] 语音交接进行中，忽略这次启动请求（恢复由状态机负责）");
            return;
        }

        lock (_gate)
        {
            if (_disposed || IsRunningLocked()) return;

            // 微信输入法的"桥接"模式：不启动任何麦克风引擎，用户对着面板输入框说话即可。
            if (_kind == SpeechEngineKind.WeChat && !_autoSelect)
            {
                EmitStatus("微信输入法桥接模式：不占用麦克风。把光标放到小艺输入框，用微信输入法语音键说话即可（无唤醒词）。");
                return;
            }

            var chain = _priority;
            SpeechEngineKind first = chain.Length > 0 ? chain[0] : _kind;

            // 唤醒交接（EnableWakeWordHandoff）需要**常开的唤醒词监听器**：
            // 唤醒词只有 sherpa（文本模糊匹配）这类常驻引擎才有，WeType 是按需引擎、没有唤醒词。
            // 所以下面「WeType 可用就不启麦克风引擎」这条捷径，在交接开启时必须改走：
            //   WeType 可用（按需） + Sherpa 常开（专门当唤醒器）。
            bool needWakeListener = _settings.EnableWakeWordHandoff
                                    && !string.IsNullOrWhiteSpace(_wakeWord);

            // ① 链首 = WeType：先评估这条"免费 + 质量好"的通道
            if (first == SpeechEngineKind.WeType)
            {
                if (TryEnsureWeTypeLocked(out string why))
                {
                    _activeEngine = "WeType";
                    _lastFallbackReason = "";
                    if (!needWakeListener)
                    {
                        EmitStatus("已启用微信输入法云语音（不占麦克风、不本机录音）：需要说话时会弹宿主窗口，" +
                                   "按住 Ctrl+Win 说话即可。不可用时会自动回落到本地引擎。");
                        return;   // 不再启动麦克风引擎：这条通道更好且更省资源
                    }

                    // 交接开启：微信输入法负责"那句话的质量"，
                    // sherpa 只负责"听唤醒词 + 唤醒时把麦克风让出去"，两者分工明确。
                    EmitStatus("已启用唤醒交接：sherpa 常开监听只负责听唤醒词，唤醒后把麦克风交给微信输入法。" +
                               "（设置里关掉「唤醒后用微信输入法识别」可回到不占麦克风的方式）");

                    // 注意：这里**不** return。要像平时一样继续走本地引擎分支，
                    // 否则 sherpa 没起、唤醒词没人听，交接永远不可能被触发。
                    // TryStartSherpaLocked 是幂等的：真起来了下面那次调用会直接返回 true。
                }
                else
                {
                    _lastFallbackReason = "微信输入法不可用：" + why;
                    EmitStatus("微信输入法云语音不可用（" + why + "），按优先级回落到本地引擎。");
                    // 交接还想要微信输入法来收尾；这里照样继续走本地分支，理由同上。
                }
            }

            // ② 链里剩下的本地引擎（Sherpa 优先，其次 SAPI）
            bool wantSherpa = System.Array.IndexOf(chain, SpeechEngineKind.Sherpa) >= 0
                              || first == SpeechEngineKind.Sherpa
                              || needWakeListener;      // 交接需要 sherpa 当唤醒器，哪怕优先级表里没写
            bool wantSapi = System.Array.IndexOf(chain, SpeechEngineKind.System) >= 0
                            || first == SpeechEngineKind.System;

            if (wantSherpa && TryStartSherpaLocked()) return;

            if (wantSherpa && first == SpeechEngineKind.Sherpa)
            {
                string why = string.IsNullOrWhiteSpace(_lastFallbackReason) ? "原因未知" : _lastFallbackReason;

                // 「自动选择语音引擎」不勾选：严格用用户选的那个，失败就报错，**不偷偷换引擎**。
                if (!_autoSelect)
                {
                    string msg = "sherpa 无法启动（" + why + "）。设置里未勾选「自动选择语音引擎」，" +
                                 "本次不会切换到 Windows 系统引擎。";
                    if (!IsSherpaModelAvailable(_modelPath))
                        msg += " 模型下载地址：" + SherpaModelImporter.DownloadUrl;
                    EmitStatus(msg);
                    AppLog.Warn(msg);
                    return;
                }

                EmitStatus("sherpa 不可用（" + why + "），已自动降级到 Windows 系统语音引擎。");
            }

            if (wantSapi || _autoSelect) TryStartSapiLocked();
        }

        // 启动完成（无论最终落在哪个引擎）：让交接状态机的显示对上「等待唤醒 / 语音未启用」
        NotifyHandoffListenerStarted();
    }

    private bool IsRunningLocked()
        => _sherpa?.IsRunning == true || _sapi?.IsRunning == true;

    /// <summary>
    /// 判断 sherpa 现在能不能用（只查文件系统，不加载模型——加载要 1.8s，不能进状态刷新）。
    /// 设置页也用这个结论显示"本地引擎可用/需导入模型"。
    /// </summary>
    public static bool IsSherpaModelAvailable(string? modelPath)
        => SherpaModelImporter.ResolveModelDirectory(modelPath, out _) != null;

    private bool TryStartSherpaLocked()
    {
        try
        {
            // 先清理旧实例：Start 在"已 Stop 但对象还在"时若直接 new，旧 recognizer 不会被释放
            if (_sherpa != null)
            {
                try { _sherpa.Dispose(); } catch { }
                _sherpa = null;
            }

            _sherpa = new SherpaSpeechEngine(
                string.IsNullOrWhiteSpace(_modelPath) ? null : _modelPath,
                _wakeWord, _confidence);

            // **sherpa 的事件在解码线程上触发**，而 ShellWindow 的处理函数里有大量 UI 操作
            // （WindowState、NavSettings、气泡窗口…）。必须切回 UI 线程，否则跨线程访问 WPF 控件。
            _sherpa.CommandRecognizedScored += (t, c) => PostToUi(() => OnLocalCommand(t, c));
            _sherpa.WakeWordDetected += t => PostToUi(() =>
            {
                // ① 唤醒 → 麦克风交接（需求：喊了「小艺小艺」就把麦克风让给微信输入法）。
                //    **必须在触发上层事件之前**发起：交接的第一步就是停 sherpa，
                //    越早停，用户按 Ctrl+Win 时设备越可能已经空闲。
                //    接管成功（状态机已开始停麦）时短路原来的「唤醒后继续听写」路径：
                //    麦克风都交出去了，本地听写只会等满 15 秒超时，然后弹一句"没听清"，
                //    把微信输入法刚拿到的文本盖过去。
                bool handoffStarted = TryStartWakeHandoff(t);

                WakeWordDetected?.Invoke(t);

                if (handoffStarted) return;
                // 唤醒后把用户随便说的一句话收下来交给 VoiceIntentRouter 做语义理解
                // （以前只能匹配几十条固定短语，其它说法被静默丢弃 → "唤醒了、说完没反应"）。
                StartLocalQuestionCapture();
            });
            _sherpa.StatusChanged += t => PostToUi(() => EmitStatus("sherpa｜" + t));
            _sherpa.Start();

            if (_sherpa.IsRunning)
            {
                _activeEngine = "Sherpa";
                _lastFallbackReason = "";
                EmitStatus("sherpa 引擎已启动（本地离线，无需系统语音包）");
                return true;
            }

            // 没跑起来：把原因带出去，销毁实例，交给上层降级
            _lastFallbackReason = _sherpa.StatusText;
            EmitStatus("sherpa 未启动：" + _sherpa.StatusText);
            try { _sherpa.Dispose(); } catch { }
            _sherpa = null;
            return false;
        }
        catch (Exception ex)
        {
            _lastFallbackReason = "初始化异常：" + ex.Message;
            EmitStatus("sherpa 初始化异常：" + ex.Message);
            try { _sherpa?.Dispose(); } catch { }
            _sherpa = null;
            return false;
        }
    }

    /// <summary>切回 UI 线程执行（sherpa 的识别/状态回调都在解码线程上）。</summary>
    private void PostToUi(Action action)
    {
        try
        {
            if (_dispatcher.CheckAccess()) action();
            else _dispatcher.BeginInvoke(action);
        }
        catch (Exception ex)
        {
            // Dispatcher 已关闭（程序退出中）时会抛，忽略即可
            try { System.Diagnostics.Debug.WriteLine("PostToUi failed: " + ex.Message); } catch { }
        }
    }

    // ===================== 微信输入法云语音（按需引擎） =====================

    /// <summary>微信输入法云语音此刻是否可用（只读探测：进程 + TSF 注册表；未初始化时现建一个探一下）。</summary>
    public bool IsWeTypeAvailable
    {
        get
        {
            lock (_gate)
            {
                if (_wetype != null) return _wetype.IsAvailable;
            }
            // 还没初始化：直接静态探（不建对象，避免在状态刷新里产生副作用）
            return WeTypeVoiceService.IsWeTypeProcessRunning() || WeTypeVoiceService.IsTipRegistered();
        }
    }

    /// <summary>微信输入法云语音是否已经初始化过（上层据此决定要不要显示"按住 Ctrl+Win"提示）。</summary>
    public bool WeTypeInitialized
    {
        get { lock (_gate) return _wetype != null; }
    }

    /// <summary>
    /// 懒初始化微信输入法云语音通道。返回 false 表示不可用，why 里是原因（给日志/状态用）。
    /// 只在 UI 线程/受 _gate 保护时调用；失败不会抛异常。
    /// </summary>
    private bool TryEnsureWeTypeLocked(out string why)
    {
        try
        {
            if (_wetype == null)
            {
                var svc = new WeTypeVoiceService(_dispatcher);
                // 把通道自己的状态/部分结果接到宿主的事件上：
                // 订阅方（ShellWindow）只需要认一套事件，不用关心底下是哪个引擎。
                svc.PartialText += text =>
                {
                    string snapshot = text ?? string.Empty;   // 先落成非空局部变量，闭包里就不再有可空引用
                    PostToUi(() =>
                    {
                        lock (_gate) _weTypePartial = snapshot;
                        try { PartialTextChanged?.Invoke(snapshot); } catch { }
                    });
                };
                svc.StatusChanged += text => EmitStatus(text);
                _wetype = svc;
            }

            if (!_wetype.CheckAvailability(out string detail))
            {
                why = detail;
                return false;
            }

            why = detail;
            return true;
        }
        catch (Exception ex)
        {
            why = "初始化异常：" + ex.Message;
            try { _wetype?.Dispose(); } catch { }
            _wetype = null;
            return false;
        }
    }

    /// <summary>微信输入法云语音的流式中间结果（已清理的当前全文，UI 线程触发）。</summary>
    public event Action<string>? PartialTextChanged;

    /// <summary>
    /// 【推荐入口】用优先级链识别**一句话**，返回最终文本（null = 没识别到/超时/取消）。
    ///
    /// 降级顺序完全按 <see cref="EnginePriority"/>：
    ///   1. WeType 在链里且可用 → 开宿主窗口让用户说（最省事、质量最好、零成本）；
    ///   2. WeType 拿不到（不可用 / 用户没说话超时）→ 回落到链里的本地引擎（sherpa 听写 / SAPI）；
    ///   3. 全都失败 → 返回 null，上层照旧处理"没听清"。
    ///
    /// 【为什么用"短超时 + 回落"而不是一直等】
    /// 这条通道需要用户真的说话；如果用户其实想用本地引擎（比如没开微信输入法、或不想弹窗），
    /// 死等 15 秒只会让人以为程序卡住。默认给 8 秒：足够说一句，不够再退本地。
    ///
    /// 注意：**不会**自动改用户的设置，也不会偷偷切常驻引擎；只影响这一次调用。
    /// </summary>
    public async Task<string?> ListenOnceAsync(
        TimeSpan? weTypeTimeout = null,
        TimeSpan? localTimeout = null,
        CancellationToken ct = default)
    {
        var chain = _priority;
        bool weTypeFirst = System.Array.IndexOf(chain, SpeechEngineKind.WeType) >= 0;

        if (weTypeFirst && !_disposed)
        {
            string? text = await ListenOnceWithWeTypeAsync(weTypeTimeout ?? TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(text)) return text;
            if (ct.IsCancellationRequested) return null;

            lock (_gate)
            {
                if (_wetype != null && _wetype.LastEndReason == "user_cancelled")
                {
                    // 用户主动按 Esc：这是明确的"我不要用微信输入法"，不要再去开本地引擎打断他
                    EmitStatus("用户取消了微信输入法语音，本次不再回落本地引擎（" + _wetype.LastEndReason + "）");
                    return null;
                }
            }

            EmitStatus("微信输入法云语音没拿到文本，回落到本地引擎。");
        }

        return await ListenOnceWithLocalAsync(localTimeout ?? TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
    }

    /// <summary>只用微信输入法云语音听一句（不降级）。</summary>
    private async Task<string?> ListenOnceWithWeTypeAsync(TimeSpan timeout, CancellationToken ct)
    {
        WeTypeVoiceService? svc;
        lock (_gate)
        {
            if (_disposed) return null;
            if (!TryEnsureWeTypeLocked(out string why))
            {
                EmitStatus("微信输入法云语音不可用：" + why);
                return null;
            }
            svc = _wetype;
        }
        if (svc == null) return null;
        return await svc.ListenOnceAsync(timeout, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 回落到本地引擎听一句：sherpa 可用就开场提问听写（15s，静音 2.5s 收尾），
    /// 不可用再用 SAPI（<see cref="VoiceController"/> 自带的听写模式）。
    /// 两条路都不可用时返回 null（不抛异常）。
    /// </summary>
    private async Task<string?> ListenOnceWithLocalAsync(TimeSpan timeout, CancellationToken ct)
    {
        // ① sherpa：用引擎自带的"开听写 → 拿到一句 → 回调"封装
        if (_sherpa != null && _sherpa.IsRunning && _sherpa.SupportsFreeDictation)
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                _sherpa.BeginQuestionCapture(
                    onQuestion: text => tcs.TrySetResult(text),
                    onTimeout: why =>
                    {
                        EmitStatus("本地引擎没听清：" + why);
                        tcs.TrySetResult(null);
                    },
                    maxSeconds: Math.Max(1, (int)timeout.TotalSeconds),
                    silenceSeconds: 2.5);

                using var reg = ct.Register(() =>
                {
                    try { _sherpa?.EndQuestionCapture(); } catch { }
                    tcs.TrySetResult(null);
                });
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);
                using var reg2 = timeoutCts.Token.Register(() => tcs.TrySetResult(null));

                string? got = await tcs.Task.ConfigureAwait(false);
                return got;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                AppLog.Warn("本地引擎听写失败：" + ex.Message);
                return null;
            }
            finally
            {
                try { _sherpa?.EndQuestionCapture(); } catch { }
            }
        }

        // ② SAPI：复用宿主已有的"唤醒 → 听写 → QuestionRecognized"链路
        //    （VoiceController 的提问模式会自己切听写语法并定时收尾）。
        //    这里临时挂一个 QuestionRecognized 监听，拿到第一句就交付，finally 里解绑。
        if (_sapi != null && _sapi.IsRunning)
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<string> handler = text =>
            {
                if (!string.IsNullOrWhiteSpace(text)) tcs.TrySetResult(text);
            };
            try
            {
                _sapi.QuestionRecognized += handler;
                StartLocalQuestionCapture();

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(timeout);
                using var reg2 = timeoutCts.Token.Register(() => tcs.TrySetResult(null));

                string? got = await tcs.Task.ConfigureAwait(false);
                return got;
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                AppLog.Warn("SAPI 听写失败：" + ex.Message);
                return null;
            }
            finally
            {
                try { _sapi.QuestionRecognized -= handler; } catch { }
            }
        }

        EmitStatus("没有可用的本地引擎（sherpa 未启动 / 无 SAPI 中文识别包）");
        return null;
    }

    /// <summary>
    /// 请求"用微信输入法云语音说一句话"：开宿主窗口，说完把文本作为 QuestionRecognized 交付。
    /// 给热键/按钮用（不需要 await 的场景）。通道不可用时会明确提示，不会静默。
    /// </summary>
    public void RequestWeTypeCapture(TimeSpan? timeout = null)
    {
        _ = RequestWeTypeCaptureAsync(timeout);
    }

    /// <summary>上面那个的 async 版本（异常都在内部分别消化，不会让调用方 await 抛）。</summary>
    public async Task RequestWeTypeCaptureAsync(TimeSpan? timeout = null)
    {
        try
        {
            string? text = await ListenOnceWithWeTypeAsync(timeout ?? TimeSpan.FromSeconds(15), CancellationToken.None)
                .ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text))
            {
                EmitStatus("微信输入法云语音：这次没有拿到文本");
                return;
            }
            PostToUi(() =>
            {
                EmitStatus("听到（微信输入法）：" + text);
                QuestionRecognized?.Invoke(text);
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn("微信输入法云语音请求失败：" + ex.Message);
        }
    }

    private bool TryStartSapiLocked()
    {
        try
        {
            _sapi = new VoiceController(_dispatcher, _confidence)
            {
                WakeWord = _wakeWord,
            };
            _sapi.CommandRecognized += (t, c) => CommandRecognized?.Invoke(t, c);
            _sapi.WakeWordDetected += t => WakeWordDetected?.Invoke(t);
            _sapi.QuestionRecognized += t => QuestionRecognized?.Invoke(t);
            _sapi.StatusChanged += t => EmitStatus("SAPI｜" + t);
            _sapi.Start();

            if (_sapi.IsRunning) _activeEngine = "SystemSAPI";

            EmitStatus(_sapi.IsRunning
                ? "系统 SAPI 引擎已启动"
                : "系统 SAPI 未启动（可能缺少中文语音识别包）");
            return _sapi.IsRunning;
        }
        catch (Exception ex)
        {
            _lastFallbackReason = "SAPI 异常：" + ex.Message;
            EmitStatus("系统 SAPI 初始化异常：" + ex.Message);
            try { _sapi?.Dispose(); } catch { }
            _sapi = null;
            return false;
        }
    }

    /// <summary>
    /// 本地引擎把自由文本交给上层前要做两件事：
    ///   ① 认出"提问"（走 AI 问答通道）；
    ///   ② 把口语化的说法映射成 ShellWindow 认识的动作词——上层 HandleVoiceCommand
    ///      的 switch 用的是「分析/恢复/最小化/设置/复制」这套，不映射就会"识别到了但没动作"。
    /// </summary>
    private void OnLocalCommand(string text, double confidence)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        if (LooksLikeQuestion(text))
        {
            QuestionRecognized?.Invoke(text);
            return;
        }

        string? mapped = MapLocalCommand(text);
        if (mapped == null) return;                    // 未知指令：不误触发
        CommandRecognized?.Invoke(mapped, confidence);
    }

    /// <summary>本地识别文本 → 上层动作词。返回 null 表示不处理。</summary>
    private static string? MapLocalCommand(string text)
    {
        // 顺序有讲究：先匹配更长的词，避免「停止分析」被「分析」抢走
        foreach (var (key, action) in LocalCommandMap)
            if (text.Contains(key, StringComparison.Ordinal)) return action;
        return null;
    }

    private static readonly (string Key, string Action)[] LocalCommandMap =
    {
        ("停止分析", "停止分析"),
        ("开始分析", "分析"),
        ("重新分析", "分析"),
        ("分析一下", "分析"),
        ("打开气泡", "打开气泡"),
        ("关闭气泡", "关闭气泡"),
        ("停止语音", "停止语音"),
        ("打开语音", "打开语音"),
        ("关闭语音", "停止语音"),
        ("停止播报", "关闭气泡"),
        ("最小化", "最小化"),
        ("恢复", "恢复"),
        ("打开设置", "设置"),
        ("设置", "设置"),
        ("复制结果", "复制"),
        ("复制", "复制"),
    };

    /// <summary>判断一句识别结果是不是"提问"而非"命令"。</summary>
    private static bool LooksLikeQuestion(string text)
    {
        foreach (string k in QuestionKeywords)
            if (text.Contains(k, StringComparison.Ordinal)) return true;
        return false;
    }

    private static readonly string[] QuestionKeywords =
    {
        "往哪", "在哪", "谁最", "还剩", "要不要", "该打谁", "怎么走", "危险",
        "什么", "为什么", "如何", "多少",
    };

    public void Stop()
    {
        lock (_gate)
        {
            try { _sherpa?.Stop(); } catch { }
            try { _sapi?.Stop(); } catch { }
            _weTypePartial = string.Empty;
        }

        // 上层主动停语音（例如对话面板切键盘输入）：告诉状态机"保持静音"，
        // 这样就算此刻正好在交接，恢复阶段也不会把麦克风偷偷抢回来。
        try { _handoff?.RequestMute(); } catch { }
        try { _handoff?.NotifyListenerStopped(); } catch { }
    }

    public void UpdateConfidenceThreshold(double threshold)
    {
        _confidence = Math.Clamp(threshold, 0, 1);
        lock (_gate)
        {
            try { _sherpa?.UpdateConfidenceThreshold(_confidence); } catch { }
            try { _sapi?.UpdateConfidenceThreshold(_confidence); } catch { }
        }
    }

    /// <summary>
    /// 唤醒后进入自由听写，把用户的一句话收下来交给上层。
    ///
    /// 失败/超时都会以 "没听清：…" 的状态文案上报，ShellWindow 会把它显示成气泡
    /// ——这比"什么都不发生"好得多（以前就是静默丢弃）。
    ///
    /// 为什么要延迟 450ms 才开始听：
    /// 唤醒时会用 TTS 回一声"在"，那句话会被麦克风自己收进去，
    /// 于是提问前面多出"在/我在"，污染识别结果。等回话播完再开麦最干净。
    /// </summary>
    private async void StartLocalQuestionCapture()
    {
        var s = _sherpa;
        if (s == null) return;

        if (!s.SupportsFreeDictation)
        {
            EmitStatus("没听清：本地引擎未就绪（检查模型是否导入）");
            return;
        }

        try
        {
            // 等唤醒应答播完（同时让用户反应过来该说话了）
            await Task.Delay(450).ConfigureAwait(true);
            if (!ReferenceEquals(_sherpa, s) || !s.IsRunning) return;   // 期间被停止/重启过

            s.BeginQuestionCapture(
                onQuestion: text =>
                {
                    PostToUi(() =>
                    {
                        EmitStatus("听到：" + text);
                        QuestionRecognized?.Invoke(text);
                    });
                },
                onTimeout: why =>
                {
                    PostToUi(() => EmitStatus("没听清：" + why));
                },
                maxSeconds: 15,
                silenceSeconds: 2.5);
        }
        catch (Exception ex)
        {
            EmitStatus("没听清：听写启动失败 " + ex.Message);
        }
    }

    // ═══════════════════════════════════════════════════════════════════
    //  唤醒 → 麦克风交接（需求：喊了唤醒词就把麦克风让给微信输入法）
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// 唤醒 → 麦克风交接 → 回传 → 恢复 的状态机实例（**懒创建**：第一次唤醒时才建）。
    ///
    /// 上层（ChatPanelWindow / ShellWindow）订阅它的 <see cref="VoiceMicHandoff.TextRecognized"/>、
    /// <see cref="VoiceMicHandoff.StateChanged"/>、<see cref="VoiceMicHandoff.Info"/> 即可，
    /// 不需要自己关心 sherpa 什么时候停、什么时候起。
    ///
    /// 返回 null 表示：还没被唤醒过（懒创建），或已经在 <see cref="Dispose"/> 之后。
    /// </summary>
    public VoiceMicHandoff? WakeHandoff
    {
        get
        {
            lock (_handoffGate) return _handoff;
        }
    }

    /// <summary>本次会话是否启用「唤醒后把麦克风交给微信输入法」（读设置，热生效）。</summary>
    public bool WakeHandoffEnabled
    {
        get
        {
            try { return _settings.EnableWakeWordHandoff; }
            catch { return false; }
        }
    }

    /// <summary>
    /// 唤醒命中时的入口：请求把麦克风交给微信输入法。返回 true 表示这次唤醒已被接管
    /// （调用方**不要**再走「唤醒后本地听写」）。在非 UI 线程上调用也安全（内部会切线程）。
    /// </summary>
    private bool TryStartWakeHandoff(string wakeText)
    {
        try
        {
            var handoff = EnsureHandoff();
            if (handoff == null) return false;

            // 只管"开始交接"这一步是同步的：状态机自己会把 sherpa 停掉再开窗，
            // 这里**绝不等**它完成（等的话唤醒应答、面板弹出都会被拖慢 1~2 秒）。
            bool taken = handoff.TryBeginHandoff(wakeText);
            if (taken)
            {
                _handoffActive = true;
                AppLog.Info("[语音交接] 唤醒已接管：本次不再走「唤醒后本地听写」");
            }
            return taken;
        }
        catch (Exception ex)
        {
            // 交接这套东西坏了不能把唤醒本身搞坏：退回原来的路径，并记日志
            AppLog.Error("[语音交接] 启动交接失败，退回「唤醒后本地听写」", ex);
            return false;
        }
    }

    /// <summary>
    /// 懒创建交接状态机（线程安全）。**必须在 UI 线程创建**：
    /// 它内部要用 UI Dispatcher 把事件/状态撤回界面。
    /// </summary>
    private VoiceMicHandoff? EnsureHandoff()
    {
        lock (_handoffGate)
        {
            if (_disposed) return null;
            if (_handoff != null) return _handoff;
        }

        // 不在 UI 线程就先排队到 UI 线程建；本次调用直接判定"没接管"——不能在这里同步等，
        // 因为调用方可能是 sherpa 的解码线程，等 UI 线程会互相卡死。
        if (!_dispatcher.CheckAccess())
        {
            try { _dispatcher.BeginInvoke(new Action(() => { try { EnsureHandoff(); } catch { } })); }
            catch { }
            return null;
        }

        lock (_handoffGate)
        {
            if (_disposed) return null;
            if (_handoff != null) return _handoff;

            var handoff = new VoiceMicHandoff(
                _dispatcher,
                () => _settings,
                startListener: StartListenerForHandoff,
                stopListener: StopListenerForHandoff,
                ensureWeType: EnsureWeTypeForHandoff,
                isListenerRunning: () => _sherpa?.IsRunning == true);

            // 状态机把自己的状态变化转发成宿主的 StatusChanged，运行日志里就有完整时间线。
            // （状态机自己已经写了 "[语音交接] X -> Y 原因=…" 的一行日志，这里只给人看的文案。）
            handoff.StateChanged += (state, detail) =>
            {
                try
                {
                    EmitStatus("麦克风交接｜" + VoiceMicHandoff.DescribeState(state)
                               + (string.IsNullOrWhiteSpace(detail) ? "" : "（" + detail + "）"));
                }
                catch { }
            };

            _handoff = handoff;
            AppLog.Info("[语音交接] 状态机已创建（释放延迟 "
                        + VoiceMicHandoff.ClampReleaseDelay(_settings.WakeHandoffReleaseDelayMs)
                        + "ms / 捕获超时 "
                        + VoiceMicHandoff.ClampCaptureTimeoutSec(_settings.WakeHandoffCaptureTimeoutSec)
                        + "s / 自动恢复=" + _settings.WakeHandoffRestoreListener + "）");
            return handoff;
        }
    }

    /// <summary>交接状态机在 Restoring 阶段调用的「启动监听」。</summary>
    private void StartListenerForHandoff()
    {
        try
        {
            Start();
        }
        catch (Exception ex)
        {
            AppLog.Error("[语音交接] 恢复监听时启动引擎异常", ex);
        }
        finally
        {
            // Start 是同步的（返回时解码线程/录音线程已经起好了），所以锁步解除闸门是安全的；
            // 万一它抛了，这里也一定解除——否则闸门永远关着，之后所有 Start 都会被忽略。
            _handoffActive = false;
        }
    }

    /// <summary>
    /// 【只给状态机用】停掉常开监听、释放麦克风，但**不**记「上层要求静音」。
    ///
    /// ⚠ 这和公共 <see cref="Stop"/> 的区别是这个 bug 的核心：
    /// 状态机在 HandingOff 阶段暂停监听，本质上是**同一轮交接的一部分**，稍后要自己恢复；
    /// 如果这里走公共 Stop，它会把"上层要求静音"的标记置上，
    /// 于是恢复阶段看到 muted=true 就不恢复 —— 唤醒词喊一次就永久失效。
    /// 公共 Stop 只给真正的上层调用（对话面板切键盘、用户关语音）用。
    /// </summary>
    private void StopListenerForHandoff()
    {
        lock (_gate)
        {
            try { _sherpa?.Stop(); } catch { }
            try { _sapi?.Stop(); } catch { }
            _weTypePartial = string.Empty;
        }
        AppLog.Info("[语音交接] 已暂停常开监听并释放麦克风（交接中间态，不记静音）");
    }

    /// <summary>状态机开微信输入法窗口前的 lazy 初始化（和 <see cref="ListenOnceAsync"/> 共用同一个实例）。</summary>
    private WeTypeVoiceService? EnsureWeTypeForHandoff()
    {
        lock (_gate)
        {
            if (_disposed) return null;
            if (!TryEnsureWeTypeLocked(out string why))
            {
                EmitStatus("微信输入法云语音不可用：" + why);
                return null;
            }
            return _wetype;
        }
    }

    /// <summary>宿主启动监听之后，把状态机的显示同步成「等待唤醒 / 语音未启用」。</summary>
    private void NotifyHandoffListenerStarted()
    {
        try
        {
            // 这里**只**在状态机已经存在时才同步：没被唤醒过就不必为了显示去建它。
            var handoff = WakeHandoff;
            if (handoff == null) return;
            // 交接进行中的 Restoring 由状态机自己收尾，不能在这里抢先刷成 Listening。
            if (handoff.IsBusy) return;
            handoff.NotifyListenerStarted();
        }
        catch (Exception ex)
        {
            AppLog.Warn("[语音交接] 同步监听状态失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 旧配置里的脏枚举值统一归到可用的几项之一（1 曾是 Vosk → 现在按 Sherpa 处理）。
    /// WeChat / WeType 都是显式选择，原样保留。
    /// </summary>
    private static SpeechEngineKind NormalizeKind(SpeechEngineKind kind)
        => kind switch
        {
            SpeechEngineKind.System => SpeechEngineKind.System,
            SpeechEngineKind.WeChat => SpeechEngineKind.WeChat,
            SpeechEngineKind.WeType => SpeechEngineKind.WeType,
            _ => SpeechEngineKind.Sherpa,
        };

    private void EmitStatus(string text)
    {
        // 同时写 AppLog：出问题时看 app.log 才有线索，排障不用靠猜
        try { AppLog.Info("语音｜" + text); } catch { }
        try { StatusChanged?.Invoke(text); } catch { }
    }

    public void Dispose()
    {
        // 交接状态机先关：它会取消进行中的微信输入法窗口，再把麦克风还回去。
        // ⚠ 必须在有 _gate 的情况下**先**取出来再释放，不能让它在锁里回调 Start/Stop 造成自锁。
        VoiceMicHandoff? handoff;
        lock (_handoffGate)
        {
            handoff = _handoff;
            _handoff = null;
        }
        try { handoff?.Shutdown(); } catch { }

        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _sherpa?.Dispose(); } catch { }
            try { _sapi?.Dispose(); } catch { }
            try { _wetype?.Dispose(); } catch { }
            _sherpa = null;
            _sapi = null;
            _wetype = null;
            _activeEngine = "";
        }
    }
}
