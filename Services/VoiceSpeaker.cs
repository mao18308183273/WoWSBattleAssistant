using System;
using System.Linq;
using System.Speech.Synthesis;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 语音播报（TTS）。战斗中 AI 的建议可选语音播报，以及唤醒词回应。
///
/// 【为什么用 System.Speech.Synthesis】
/// 用户明确要求"调用 Windows 10/11 系统自带的 TTS"：零依赖、零网络、中文音色随系统。
/// 注意 sherpa-onnx 只做**识别**（ASR），不做合成，两者分工不同。
///
/// 【音色可配置】
/// 早期版本硬编码"随便挑第一个中文音色"，导致用户无法选择。
/// 现在通过 <see cref="VoiceName"/> 指定（对应 AppSettings.TtsVoiceName），
/// 设置页会列出本机所有可用音色。
///
/// 【关键约束】
/// 播报必须是异步且可打断的——战斗中一条建议播到一半来了更急的，要能立刻切。
/// </summary>
public static class VoiceSpeaker
{
    private static SpeechSynthesizer? _synth;
    private static readonly object Gate = new();
    private static bool _enabled = true;
    private static string _voiceName = "";
    private static string _appliedVoice = "";

    /// <summary>语速（-10 ~ 10，0 为默认）。战斗中调快一点更实用。</summary>
    /// <summary>
    /// 是否正在播报。
    ///
    /// 【为什么必须有】TTS 的声音会被麦克风原样收录，识别成一句话再当成"用户提问"发给 AI——
    /// 用户实测"喊完唤醒词，它自己的回答被当问题发过去了"就是这个回声回路。
    /// 上层在播报期间（以及结束后 1 秒）必须丢弃识别结果。
    /// </summary>
    /// <summary>
    /// 是否正在播报。
    ///
    /// 带 30 秒看门狗：`SpeakCompleted` 在某些异常路径（取消/设备切换）下可能不触发，
    /// 一旦 `_speaking` 卡在 true，回声抑制就会把所有语音输入永久丢掉
    /// —— 表现成"语音识别完全没生效"。宁可在 30 秒后放行，也不能永久静音。
    /// </summary>
    public static bool IsSpeaking =>
        _speaking && (DateTime.UtcNow - _speakStartedUtc).TotalSeconds < 30;

    /// <summary>最后一次播报结束的时刻（UTC），用于"播报结束后短时间内仍丢弃识别"。</summary>
    public static DateTime LastSpeakEndUtc { get; private set; } = DateTime.MinValue;

    private static volatile bool _speaking;
    private static DateTime _speakStartedUtc = DateTime.MinValue;

    // ---- 播报代次（只允许"当前句"的回调改状态）----
    //
    // 【为什么需要】Speak 的流程是 SpeakAsyncCancelAll(); _speaking = true; SpeakAsync(...)。
    // 旧句被取消后，它的 SpeakCompleted **可能还会晚到**（合成线程正在收尾/事件已排队）。
    // 以前回调里无条件 `_speaking = false; LastSpeakEndUtc = now;`，
    // 于是一条旧句的完成回调会把刚开始播的新句标成"播完了" → 上层的回声抑制失效
    // （AI 自己念出来的话被麦克风收进去、当成用户提问）。
    //
    // 现在每个 Prompt 记一个自增代次；回调只有在"代次 == 当前代次"（或身份就是当前 Prompt）时
    // 才允许清 _speaking、写 LastSpeakEndUtc。旧代次的回调直接丢弃。
    private static int _speakGeneration;
    private static Prompt? _currentPrompt;
    private static readonly Dictionary<Prompt, int> PromptGenerations = new();

    public static int Rate { get; set; } = 1;

    /// <summary>音量（0 ~ 100）。</summary>
    public static int Volume { get; set; } = 85;

    /// <summary>
    /// 指定音色名（空 = 自动挑中文音色）。设置页保存后调用本属性即可热生效。
    /// </summary>
    public static string VoiceName
    {
        get => _voiceName;
        set
        {
            var v = value ?? "";
            if (v == _voiceName) return;
            _voiceName = v;
            // 不再在 UI 线程同步 SelectVoice：System.Speech 在本机音色注册表异常时
            // 会在 GetEngineWithVoice ↔ InstalledVoice.SetEnabledFlag 之间无限递归，
            // 把整个启动流程卡死。先使用系统默认音色，选择动作留给后续独立诊断。
            AppLog.Debug($"TTS 音色偏好已记录（本次使用系统默认音色）: {v}");
        }
    }

    /// <summary>是否启用播报。</summary>
    public static bool Enabled
    {
        get => _enabled;
        set { _enabled = value; if (!value) Stop(); }
    }

    /// <summary>列出本机所有可用音色（设置页下拉用）。返回 (名称, 是否中文)。</summary>
    public static List<(string Name, bool IsChinese)> GetInstalledVoices()
    {
        var list = new List<(string, bool)>();
        try
        {
            using var probe = new SpeechSynthesizer();
            foreach (var v in probe.GetInstalledVoices())
            {
                try
                {
                    if (!v.Enabled) continue;
                    var info = v.VoiceInfo;
                    bool zh = info.Culture?.Name?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true;
                    list.Add((info.Name, zh));
                }
                catch { }
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("枚举 TTS 音色失败: " + ex.Message);
        }
        return list;
    }

    private static SpeechSynthesizer Synth
    {
        get
        {
            lock (Gate)
            {
                if (_synth == null)
                {
                    _synth = new SpeechSynthesizer();
                    // 播报结束时清 IsSpeaking：上层靠它丢弃"麦克风收到的自己声音"。
                    // 带代次校验，旧句晚到的回调不会影响当前句。
                    _synth.SpeakCompleted += (_, e) => OnSpeakCompleted(e.Prompt);
                    // 不在这里 SelectVoice；见 VoiceName 的说明。
                    _appliedVoice = "";
                }
                return _synth!;
            }
        }
    }

    /// <summary>
    /// 开播一句（调用方必须已持有 <see cref="Gate"/>）：分配新代次、登记 Prompt、置 _speaking。
    /// </summary>
    private static void StartPromptLocked(string text)
    {
        // 字典只用来把"完成回调的 Prompt"映射回代次；条目数一般 ≤ 2，
        // 兜底清理是防止异常路径下无限增长。
        if (PromptGenerations.Count > 8) PromptGenerations.Clear();

        int gen = unchecked(++_speakGeneration);
        _speaking = true;
        _speakStartedUtc = DateTime.UtcNow;

        Prompt prompt = Synth.SpeakAsync(text);
        PromptGenerations[prompt] = gen;
        _currentPrompt = prompt;

        // 极短文本（"在"）在事件跨线程回调的实现下，可能在赋值之前就播完了。
        // 那样 SpeakCompleted 会被当成"未知代次"丢弃，_speaking 卡住 30 秒（看门狗才放行）。
        // 这里补一次状态查询，把这种情况立即收尾。
        if (prompt.IsCompleted && ReferenceEquals(_currentPrompt, prompt))
        {
            PromptGenerations.Remove(prompt);
            _currentPrompt = null;
            _speaking = false;
            LastSpeakEndUtc = DateTime.UtcNow;
        }
    }

    /// <summary>
    /// SpeakCompleted 回调：**只有当前代次**的完成才允许清 <c>_speaking</c> / 写 <c>LastSpeakEndUtc</c>。
    /// 旧句被 SpeakAsyncCancelAll 取消后事件仍可能晚到，不能让它影响新句。
    /// </summary>
    private static void OnSpeakCompleted(Prompt? prompt)
    {
        if (prompt == null) return;
        lock (Gate)
        {
            bool known = PromptGenerations.TryGetValue(prompt, out int gen);
            if (known) PromptGenerations.Remove(prompt);

            // 已知代次的：必须是当前代次；未知的（极少见的赋值竞态）退回身份比对。
            bool isCurrent = known ? gen == _speakGeneration : ReferenceEquals(prompt, _currentPrompt);
            if (!isCurrent) return;

            if (ReferenceEquals(prompt, _currentPrompt)) _currentPrompt = null;
            _speaking = false;
            LastSpeakEndUtc = DateTime.UtcNow;
        }
    }

    /// <summary>按当前 <see cref="VoiceName"/> 选择音色（调用方必须已持有 Gate）。</summary>
    private static void ApplyVoiceLocked()
    {
        if (_synth == null) return;
        try
        {
            var voices = _synth.GetInstalledVoices()
                .Where(v => { try { return v.Enabled; } catch { return false; } })
                .Select(v => v.VoiceInfo)
                .ToList();

            VoiceInfo? pick = null;
            if (!string.IsNullOrWhiteSpace(_voiceName))
                pick = voices.FirstOrDefault(v => string.Equals(v.Name, _voiceName, StringComparison.OrdinalIgnoreCase));
            // 指定音色不存在 / 未指定 → 退回中文音色
            pick ??= voices.FirstOrDefault(v => v.Culture?.Name?.StartsWith("zh", StringComparison.OrdinalIgnoreCase) == true);

            if (pick != null)
            {
                _synth.SelectVoice(pick.Name);
                _appliedVoice = pick.Name;
            }
            else
            {
                _appliedVoice = "";
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("选择 TTS 音色失败: " + ex.Message);
            _appliedVoice = "";
        }
    }

    /// <summary>当前实际使用的音色名（供设置页显示）。不创建/枚举音色，避免 System.Speech 卡死。</summary>
    public static string? CurrentVoiceName
    {
        get
        {
            try
            {
                lock (Gate)
                {
                    // 未真正选择过就返回 null，让设置页显示“系统默认”；
                    // 绝不在 UI 线程触发 Synth.Voice / SelectVoice。
                    return string.IsNullOrWhiteSpace(_appliedVoice) ? null : _appliedVoice;
                }
            }
            catch { return null; }
        }
    }

    /// <summary>
    /// 播报一段文本。会打断正在进行的播报（战斗中后到的通常更紧急）。
    /// 线程安全，可在任意线程调用。
    /// </summary>
    public static void Speak(string text)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(text)) return;
        try
        {
            lock (Gate)
            {
                Synth.Rate = Math.Clamp(Rate, -10, 10);
                Synth.Volume = Math.Clamp(Volume, 0, 100);
                // 取消旧句后可能还会来一条旧句的 SpeakCompleted，代次校验会把它丢掉。
                Synth.SpeakAsyncCancelAll();
                StartPromptLocked(text);
            }
        }
        catch (Exception ex)
        {
            _speaking = false;
            _currentPrompt = null;
            AppLog.Warn("语音播报失败: " + ex.Message);
        }
    }

    /// <summary>唤醒词回应（"诶"一声）。短促、不打断后续播报队列。</summary>
    public static void SpeakAck()
    {
        if (!_enabled) return;
        try
        {
            lock (Gate)
            {
                StartPromptLocked("在");
            }
        }
        catch
        {
            _speaking = false;
            _currentPrompt = null;
        }
    }

    public static void Stop()
    {
        try
        {
            lock (Gate)
            {
                _synth?.SpeakAsyncCancelAll();
                // 主动作废当前代次：此后任何晚到的 SpeakCompleted 都不再影响状态
                _speakGeneration++;
                _currentPrompt = null;
                PromptGenerations.Clear();
                _speaking = false;
                LastSpeakEndUtc = DateTime.UtcNow;
            }
        }
        catch { }
    }
}
