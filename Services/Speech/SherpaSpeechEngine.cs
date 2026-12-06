using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using SherpaOnnx;

namespace WoWSBattleAssistant.Services.Speech;

/// <summary>
/// sherpa-onnx 本地离线中文语音识别引擎（流式 zipformer2-CTC，int8 量化模型）。
///
/// 【为什么换掉 Vosk】
/// 实测（本机，同一批 TTS 语料）sherpa small-ctc 单句 141ms、RTF 0.056、CER 1.3%，
/// 而 Vosk 中文小模型既慢又常错；sherpa 自带 runtime.win-x64（22MB），不需要额外装
/// ONNX Runtime，也不需要系统中文语音包。Vosk 因此整体移除。
///
/// 【为什么是"常开 ASR + 文本匹配"而不是 KWS 唤醒】
/// sherpa 的 KeywordSpotter 确实能严格命中唤醒词，但实测常驻 CPU 68~83%；
/// 常开流式 ASR 只有 15~28%。所以这里叫醒人靠**识别文本的模糊匹配**，
/// UpdateWakeWord 只是改一个字符串，O(1)，不重建任何原生对象。
///
/// 【线程模型（与 ISpeechEngine 约定一致）】
///   · NAudio 的 DataAvailable 跑在驱动线程：只做"把 PCM 塞进缓冲"，绝不解码；
///   · 解码线程 SherpaDecode：从重采样链读 100ms 浮点帧 → AcceptWaveform/Decode → 端点判定 → 事件；
///   · Start/Stop/Dispose：调用方线程，全部在 _lifecycleLock 里。
/// 所有事件都在**解码线程**触发，订阅方自己 Dispatcher 切回 UI。
///
/// 【踩过的坑（都体现在代码里）】
///   1. 模型文件必须 UTF-8 无 BOM：带 BOM 时 sherpa 报 "Cannot find ID for token ﻿x"。
///   2. 端点后必须 Reset(stream) 复用同一个流，不要每句 CreateStream（分配抖动）。
///   3. Stop 不要 Dispose recognizer：重建一次要 1.6~1.9s，用户会以为卡死。
///   4. sherpa 不返回置信度：这里用"与命令模板的最小编辑距离相似度(1-CER)"代替阈值判断。
///   5. **原生层用 C 的 fopen 打开模型路径，Windows 上不走 UTF-8**：
///      模型目录一旦含中文（用户自己建的中文目录，或 Windows 用户名是中文导致 %APPDATA% 含中文），
///      就报 "tokens: '...\' does not exist" 或直接构造函数返回空句柄（随后 NRE）。
///      实测 mklink /J 和硬链接都能绕过，所以这里自动做一份 ASCII 镜像（见 SherpaModelImporter）。
/// </summary>
public sealed class SherpaSpeechEngine : ISpeechEngine
{
    // ═══════════════════════════════════════════════════════════════════
    //  一、常量
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>sherpa 中文模型的固定输入格式：16kHz 单声道 float。</summary>
    private const int SampleRate = 16000;

    /// <summary>一次喂给模型的帧长：100ms = 1600 个 float 样本。实测端到端足够低，也不会让 CPU 空转。</summary>
    private const int ChunkSamples = 1600;

    /// <summary>partial 文本限流间隔：sherpa 的 GetResult 每次都会分配字符串，太频繁会拖慢解码线程。</summary>
    private const int PartialIntervalMs = 250;

    /// <summary>人声能量门限（RMS，float 样本 0~1）。只用于"提问听写"里的静音超时判断。</summary>
    private const double VoiceRmsThreshold = 0.012;

    /// <summary>默认最大值 / 静音判定（秒），调用方可覆盖。</summary>
    private const double DefaultMaxDictationSeconds = 15;
    private const double DefaultSilenceSeconds = 2.5;

    private const string EngineDisplayName = "sherpa-onnx 流式中文（zipformer2-CTC int8）";

    // ═══════════════════════════════════════════════════════════════════
    //  二、命令模板（置信度代理 + 触发门槛）
    //
    //  sherpa 不给置信度，所以"这句话到底算不算指令"必须自己判：
    //  把识别文本和每个模板算一次相似度（1 - 编辑距离/较长者长度），取最大值。
    //  改设置里的「识别严格度」就是改这个最大值的门槛。
    //  模板里同时留了"提问类"和"控制类"：提问的原文还要送给 AI，所以模板只用于判门槛，
    //  真正上报给上层的仍然是识别出来的原文。
    //
    //  ⚠ 模板**不在这里定义**：统一放在 <see cref="SpeechVocabulary"/>，
    //  与宿主的动作表/提问关键词同源，避免出现"引擎认得、宿主不认"的静默丢句。
    // ═══════════════════════════════════════════════════════════════════

    // ═══════════════════════════════════════════════════════════════════
    //  三、字段
    // ═══════════════════════════════════════════════════════════════════

    private readonly object _lifecycleLock = new();
    private readonly object _decodeLock = new();
    private readonly object _parseLock = new();

    private readonly string? _preferredModelPath;

    private OnlineRecognizer? _rec;
    private OnlineStream? _stream;
    private string _resolvedModelDir = string.Empty;
    /// <summary>真正交给原生层的目录（可能是 ASCII 镜像）。用于状态栏诊断。</summary>
    private string _nativeModelDir = string.Empty;

    // ── 录音链路 ────────────────────────────────────────────────────
    private WaveInEvent? _mic;
    /// <summary>与 _mic 配对：确认录音线程已退出（见 <see cref="StopAndDisposeMic"/>）。</summary>
    private ManualResetEventSlim? _micStopSignal;
    private BufferedWaveProvider? _captureBuffer;
    private ISampleProvider? _resampleChain;
    private Thread? _decodeThread;
    private volatile bool _isRunning;
    private volatile bool _closing;
    /// <summary>诊断模式：不占麦克风，只跑链路（回归测试/无麦机器自检）。</summary>
    private volatile bool _diagnosticMode;
    private int _decodeErrorLogged;

    private volatile string _partialText = string.Empty;

    // ── 解析 / 匹配状态 ──
    // sherpa 是**端点驱动**：每句只有一个终结果（partial 只用于"正在听"的显示，不派发事件），
    // 所以不需要 Vosk 那套"游标 + 本句已触发集合"的去重逻辑——同一句话不可能被上报两次。
    // 唤醒词与问题同句时（"小艺小艺现在该往哪走"），这里**不再缓存**那半句：
    // 而是立刻通过 QuestionDetected(..., fromSameUtterance: true) 交给宿主决定
    // "直接交付"还是"开听写窗口"（缓存会绕开宿主，还会因为 450ms 延迟把问题拖成过期）。

    // ── 提问听写状态 ────────────────────────────────────────────────
    private volatile bool _inQuestionMode;
    private Action<string>? _onQuestion;
    private Action<string>? _onTimeout;
    private long _questionStartedAt;
    private long _lastVoiceAt;
    private bool _questionHeardVoice;
    private long _questionMaxMs;
    private long _questionSilenceMs;
    private long _questionSession;

    private volatile string _statusText = "sherpa 未启动";
    private string _wakeWord = "小艺小艺";
    /// <summary>唤醒词别名（已归一化，按长度降序）：叠词额外接受前半段。</summary>
    private string[] _wakeAliases = Array.Empty<string>();
    /// <summary>设定值：与命令模板的最小相似度门槛（1-CER 语义），默认 0.55。</summary>
    private double _confidenceThreshold = 0.55;

    private bool _disposed;

    private readonly ConcurrentQueue<string> _statusQueue = new();

    // ═══════════════════════════════════════════════════════════════════
    //  四、ISpeechEngine 实现
    // ═══════════════════════════════════════════════════════════════════

    /// <inheritdoc />
    public string Name => EngineDisplayName;

    /// <inheritdoc />
    public bool IsRunning => _isRunning;

    /// <inheritdoc />
    public string StatusText => _statusText;

    /// <inheritdoc />
    public event Action<string>? CommandRecognized;

    /// <inheritdoc />
    public event Action<string>? WakeWordDetected;

    /// <inheritdoc />
    public event Action<string>? StatusChanged;

    /// <summary>
    /// 带置信度的指令事件。接口里的 <see cref="CommandRecognized"/> 不带分数，
    /// 而 SpeechEngineHost 需要把分数交给上层显示，所以额外暴露一个。
    /// 两者内容一致，订阅方**只需订阅一个**（Host 订阅的是这个）。
    /// </summary>
    public event Action<string, double>? CommandRecognizedScored;

    /// <summary>每一句的原始识别结果（含未命中模板的闲话）。给「测试麦克风」和排障用。</summary>
    public event Action<string>? TextRecognized;

    /// <summary>
    /// 识别到"附带问题"：唤醒词和问题在**同一句**里（"小艺小艺，现在该往哪走"）。
    ///
    /// 【为什么要有这个事件】
    /// 以前这句话会先被存进引擎内部，等宿主调 <see cref="BeginQuestionCapture"/> 时再同步交付，
    /// 等于**绕开了宿主**：宿主的回声抑制、状态气泡、"是否该开听写窗口"的判断全部不执行；
    /// 而且宿主是唤醒后等 450ms 才开听写，等它拿到时用户早已说完，只能白等 15 秒超时。
    ///
    /// 现在：引擎只负责**上报信号**，由宿主决定是"直接交付给问答通道"还是"开听写窗口"。
    /// </summary>
    /// <param name="text">问题原文（已去掉唤醒词）。</param>
    /// <param name="fromSameUtterance">true = 与唤醒词同一句，用户已经问完了，不要再开听写窗口。</param>
    public event Action<string, bool>? QuestionDetected;

    /// <summary>实时部分结果（"正在听：xxx"），可能为空。</summary>
    public string PartialText => _partialText;

    /// <summary>sherpa 没有语法，永远是自由听写，所以只要 recognizer 建好就支持。</summary>
    public bool SupportsFreeDictation => _rec != null;

    /// <summary>是否正处于"唤醒后听写"状态。</summary>
    public bool InQuestionMode => _inQuestionMode;

    /// <summary>当前用的模型目录（可能经过 ASCII 镜像转换）。排障页/日志用。</summary>
    public string ModelDirectory => _resolvedModelDir;

    /// <summary>
    /// 创建引擎。构造函数不碰原生库——真正的加载在 <see cref="Start"/>，
    /// 这样设置页可以随便 new 来查状态，缺模型也不会把进程带崩。
    /// </summary>
    /// <param name="modelPath">模型目录；空则按 <see cref="SherpaModelImporter"/> 的默认位置查找。</param>
    /// <param name="wakeWord">唤醒词，默认「小艺小艺」；空表示不要唤醒。</param>
    /// <param name="confidenceThreshold">与命令模板的最小相似度门槛，默认 0.55。</param>
    public SherpaSpeechEngine(string? modelPath = null, string wakeWord = "小艺小艺", double confidenceThreshold = 0.55)
    {
        _preferredModelPath = string.IsNullOrWhiteSpace(modelPath) ? null : modelPath!.Trim().Trim('"');
        _confidenceThreshold = ClampConfidence(confidenceThreshold);
        ApplyWakeWord(wakeWord);
    }

    /// <summary>
    /// 启动监听。重复调用安全（已启动直接返回）。
    /// **任何失败都不抛异常**：模型缺失 / 原生库缺失 / 麦克风打不开都写进 StatusText
    /// 并触发 StatusChanged，让 SpeechEngineHost 安静地降级到系统引擎。
    /// </summary>
    public void Start()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                SetStatus("sherpa 引擎已释放，请重新创建实例");
                return;
            }
            if (_isRunning) return;

            // sherpa-onnx 的 win-x64 运行库只有 64 位；32 位进程会 BadImageFormatException。
            if (!Environment.Is64BitProcess)
            {
                SetStatus("sherpa 需要 64 位进程（当前是 32 位），无法加载 onnxruntime.dll。");
                AppLog.Warn("sherpa 启动失败：当前进程不是 64 位");
                return;
            }

            SetStatus("正在加载 sherpa 模型…");

            try
            {
                if (!EnsureRecognizerLocked(out string? failReason))
                {
                    SetStatus("⚠ " + failReason);
                    AppLog.Warn("sherpa 启动失败：" + failReason);
                    return;
                }

                // 必须在 OpenAudio 之前清掉：上一次 Stop 会把它置 true，
                // 而麦克风回调靠它挡"设备还在写、已经不要了"的帧。
                _closing = false;
                OpenAudio();

                // 旧解码线程必须先退干净再置 _isRunning：顺序反了的话旧线程看到 _isRunning=true
                // 会继续跑，Join 永远成功不了，最后两个线程同时解码同一条采样链。
                // （正常路径下旧线程在 _isRunning=false 时最多 8ms 就跳出循环，这里只是兜底。）
                if (!WaitDecodeThreadExit(1500))
                {
                    _closing = true;
                    try { CloseAudio(); } catch { }
                    const string busy = "sherpa 上一个解码线程仍未退出，本次启动已放弃（避免两个线程同时解码同一路音频）。" +
                                        "请稍后点一次「重新打开语音」。";
                    SetStatus("⚠ " + busy);
                    AppLog.Warn(busy);
                    return;
                }

                _isRunning = true;
                EnsureDecodeThread();

                SetStatus($"sherpa 已启动：{Path.GetFileName(_resolvedModelDir)}（16kHz 流式，常开识别）");
                AppLog.Info("sherpa 已启动，模型目录：" + _resolvedModelDir);
            }
            catch (DllNotFoundException ex)
            {
                CleanupAfterFailedStart();
                const string msg = "缺少 sherpa 原生库（onnxruntime.dll / sherpa-onnx-c-api.dll），" +
                                   "通常是 NuGet 的 runtime.win-x64 没被复制到输出目录。";
                SetStatus(msg);
                AppLog.Error(msg, ex);
            }
            catch (BadImageFormatException ex)
            {
                CleanupAfterFailedStart();
                const string msg = "sherpa 原生库位数不匹配（需要 x64 进程）或文件损坏。";
                SetStatus(msg);
                AppLog.Error(msg, ex);
            }
            catch (Exception ex)
            {
                CleanupAfterFailedStart();
                SetStatus("sherpa 启动失败：" + ex.Message);
                AppLog.Error("sherpa 启动失败", ex);
            }
        }
    }

    /// <summary>
    /// 只加载模型、不开麦克风（诊断/自检用）。设置页和命令行都能用它验证
    /// "模型能不能加载、加载多久"，即使机器上没有麦克风也能跑。
    /// </summary>
    /// <param name="detail">成功时是模型信息，失败时是"为什么 + 去哪下"。</param>
    public bool TryLoadModelOnly(out string detail)
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                detail = "引擎已释放";
                return false;
            }

            try
            {
                if (!EnsureRecognizerLocked(out string? failReason))
                {
                    detail = failReason ?? "模型加载失败";
                    SetStatus("⚠ " + detail);
                    return false;
                }
                detail = $"模型加载成功：{_resolvedModelDir}（原生层使用 {_nativeModelDir}）";
                SetStatus("sherpa 模型已就绪（未启动麦克风）");
                return true;
            }
            catch (Exception ex)
            {
                detail = "模型加载异常：" + ex.Message;
                SetStatus(detail);
                AppLog.Error("sherpa 模型加载异常", ex);
                return false;
            }
        }
    }

    /// <summary>
    /// 加载模型 + 建 recognizer（幂等：已加载直接返回 true）。
    /// 失败时返回 false 并通过 <paramref name="failReason"/> 带回**能照做**的说明。
    /// 调用方需持有 <see cref="_lifecycleLock"/>。
    /// </summary>
    private bool EnsureRecognizerLocked(out string? failReason)
    {
        failReason = null;
        if (_rec != null) return true;

        string? modelDir = SherpaModelImporter.ResolveModelDirectory(_preferredModelPath, out List<string> tried);
        if (modelDir == null)
        {
            // 明确告诉用户去哪下、放哪，而不是"启动失败"四个字。
            failReason = "未找到 sherpa 中文模型。已查找：" + string.Join("；", tried) + "。" +
                         SherpaModelImporter.MissingModelAdvice;
            return false;
        }
        _resolvedModelDir = modelDir;

        var sw = Stopwatch.StartNew();
        _nativeModelDir = SherpaModelImporter.EnsureAsciiLoadableDir(modelDir, out string? mirrorNote);
        if (!string.IsNullOrEmpty(mirrorNote))
            AppLog.Info("sherpa 模型目录镜像：" + mirrorNote);

        _rec = BuildRecognizer(_nativeModelDir);
        sw.Stop();
        AppLog.Info($"sherpa 模型加载完成（{sw.ElapsedMilliseconds}ms）：{_nativeModelDir}");
        return true;
    }

    /// <summary>
    /// 直接识别一段 16kHz 单声道 float 音频（不开麦克风）。
    /// 用途：设置页「自检」、命令行验收、以及把 TTS 生成的 wav 喂进来做回归。
    /// 与实时链路共用同一个 recognizer，所以结果能代表真实运行时的识别质量。
    /// </summary>
    public string RecognizeSamples(float[] samples, int sampleRate = SampleRate)
    {
        if (samples == null || samples.Length == 0) return string.Empty;

        lock (_lifecycleLock)
        {
            if (_disposed) return string.Empty;
            if (!EnsureRecognizerLocked(out string? failReason))
            {
                AppLog.Warn("离线识别失败：" + failReason);
                return string.Empty;
            }

            if (sampleRate != SampleRate)
                samples = ResampleLinear(samples, sampleRate, SampleRate);

            OnlineRecognizer rec = _rec!;
            using var stream = rec.CreateStream();

            int pos = 0;
            while (pos < samples.Length)
            {
                int n = Math.Min(ChunkSamples, samples.Length - pos);
                var chunk = new float[n];
                Array.Copy(samples, pos, chunk, 0, n);
                pos += n;
                stream.AcceptWaveform(SampleRate, chunk);
                while (rec.IsReady(stream)) rec.Decode(stream);
            }

            // 补一小段静音让尾部 token 落地，再 InputFinished 冲刷
            stream.AcceptWaveform(SampleRate, new float[SampleRate / 4]);
            stream.InputFinished();
            while (rec.IsReady(stream)) rec.Decode(stream);

            return NormalizeText(rec.GetResult(stream).Text);
        }
    }

    /// <summary>
    /// 把一段 PCM 塞进**实时链路**（和麦克风走同一条路：缓冲 → 重采样链 → 解码线程 → 端点 → 事件）。
    ///
    /// 为什么需要它：设置页自检、以及回归测试都希望验证"事件真的会触发、端点真的会切句"，
    /// 光测 RecognizeSamples（离线一次性解码）覆盖不到这些。
    /// **只应在 <see cref="StartForDiagnostics"/> 之后调用**：真实运行时麦克风在写同一个缓冲，
    /// 混进去会得到"环境噪声 + 注入音频"的奇怪结果，测不出确定结论。
    /// </summary>
    /// <param name="samples">float 样本（-1..1）。</param>
    /// <param name="sampleRate">采样率；非 16k 会按线性插值重采样。</param>
    public void FeedPcmForDiagnostics(float[] samples, int sampleRate = SampleRate)
    {
        if (samples == null || samples.Length == 0) return;

        var buffer = _captureBuffer;
        if (buffer == null || !_isRunning)
        {
            AppLog.Warn("FeedPcmForDiagnostics：引擎未运行，忽略");
            return;
        }
        if (!_diagnosticMode)
        {
            AppLog.Warn("FeedPcmForDiagnostics：当前是真实麦克风模式，注入音频会与现场声音混流，已忽略");
            return;
        }

        if (sampleRate != SampleRate)
            samples = ResampleLinear(samples, sampleRate, SampleRate);

        var format = buffer.WaveFormat;

        // 采集缓冲存的是 16bit PCM（WaveInEvent 的原生格式），按 short 写，
        // ToSampleProvider() 会在解码线程侧转成 float——和真实麦克风完全同一条路径。
        byte[] bytes = new byte[samples.Length * 2];
        for (int i = 0; i < samples.Length; i++)
        {
            short v = (short)Math.Clamp(samples[i] * 32767f, -32768f, 32767f);
            bytes[i * 2] = (byte)(v & 0xFF);
            bytes[i * 2 + 1] = (byte)((v >> 8) & 0xFF);
        }
        try { buffer.AddSamples(bytes, 0, bytes.Length); }
        catch (Exception ex) { AppLog.Warn("FeedPcmForDiagnostics 写入失败：" + ex.Message); }
    }

    /// <summary>
    /// 计算一句话与命令模板的最大相似度（0~1）。设置页/测试可以直接用，
    /// 让用户先看到"这句话会被判成几分"再决定阈值，而不是盲调滑块。
    /// </summary>
    public static double ScoreCommand(string text) => ConfidenceOf(text, SpeechVocabulary.AllTemplates);

    /// <summary>
    /// 简易线性插值重采样。只用于离线自检（实时链路走 NAudio 的 WdlResampling，质量更好），
    /// 所以不追求抗混叠，代码越短越不容易出错。
    /// </summary>
    private static float[] ResampleLinear(float[] input, int fromRate, int toRate)
    {
        if (fromRate == toRate || input.Length == 0) return input;
        int outLen = (int)((long)input.Length * toRate / fromRate);
        var output = new float[outLen];
        double step = (double)fromRate / toRate;
        for (int i = 0; i < outLen; i++)
        {
            double src = i * step;
            int i0 = (int)src;
            int i1 = Math.Min(i0 + 1, input.Length - 1);
            double frac = src - i0;
            output[i] = (float)(input[i0] * (1 - frac) + input[i1] * frac);
        }
        return output;
    }

    /// <summary>
    /// 麦克风自检：录一段音频再用当前模型离线识别，返回识别文本（空串表示没听清）。
    ///
    /// 为什么单独写一套而不复用实时链路：设置页里引擎可能正在运行（麦克风被占），
    /// 也可能没启动；这里独立开一条采集链路，跑完立刻关掉，不干扰语音控制。
    /// 用 Task.Run 跑，调用方（UI）可以 await，不会卡界面。
    /// </summary>
    public async System.Threading.Tasks.Task<string> TestMicrophoneAsync(double seconds = 5)
    {
        int clamped = (int)Math.Clamp(seconds, 1, 30);

        return await System.Threading.Tasks.Task.Run(() =>
        {
            lock (_lifecycleLock)
            {
                if (_disposed) throw new InvalidOperationException("引擎已释放");
                if (!EnsureRecognizerLocked(out string? failReason))
                    throw new InvalidOperationException(failReason ?? "模型未就绪");
            }

            var collected = new List<float>();
            var format = new WaveFormat(SampleRate, 16, 1);

            using (var mic = new WaveInEvent { WaveFormat = format, BufferMilliseconds = 100, NumberOfBuffers = 4 })
            {
                var buffer = new BufferedWaveProvider(format)
                {
                    // 这里是一边录一边攒，攒不快就丢旧数据，避免无限涨内存
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromSeconds(clamped + 5),
                };
                mic.DataAvailable += (_, e) => { try { buffer.AddSamples(e.Buffer, 0, e.BytesRecorded); } catch { } };
                mic.StartRecording();

                var chain = buffer.ToSampleProvider();
                var frame = new float[ChunkSamples];
                var deadline = Environment.TickCount64 + clamped * 1000L;
                while (Environment.TickCount64 < deadline)
                {
                    int read = chain.Read(frame, 0, frame.Length);
                    if (read <= 0)
                    {
                        Thread.Sleep(10);
                        continue;
                    }
                    for (int i = 0; i < read; i++) collected.Add(frame[i]);
                }
                try { mic.StopRecording(); } catch { }
            }

            if (collected.Count == 0) return string.Empty;
            return RecognizeSamples(collected.ToArray());
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// 停止监听并关闭麦克风。**保留 recognizer**：重建一次要 1.6~1.9s，
    /// 用户从设置里"停止语音/打开语音"来回切会明显卡顿。
    /// 可以从解码线程的事件回调里调用（内部跳过 Join 自己，避免自锁）。
    /// </summary>
    public void Stop()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;

            bool wasRunning = _isRunning;
            _isRunning = false;
            _closing = true;
            CloseAudio();

            // 只有解码线程确实退出后才动 _stream：否则会和仍在原生解码里的线程抢同一个流。
            bool threadExited = WaitDecodeThreadExit(2000);
            if (threadExited)
            {
                lock (_decodeLock)
                {
                    if (_stream != null)
                    {
                        try { _rec?.Reset(_stream); } catch { }
                        try { _stream.Dispose(); } catch { }
                        _stream = null;
                    }
                }
            }
            else
            {
                AppLog.Warn("sherpa 停止：解码线程 2 秒内未退出，本次跳过流重置（不会另开线程，下次启动会先等它退出）");
            }

            ExitQuestionModeLocked(silent: true);
            ResetParserState();
            _partialText = string.Empty;

            if (wasRunning)
            {
                SetStatus(threadExited
                    ? "sherpa 已停止（模型仍驻留内存，重启很快）"
                    : "sherpa 已停止，但解码线程仍在收尾；下次启动会先等它退出");
                AppLog.Info("sherpa 已停止");
            }
        }
    }

    /// <summary>
    /// 动态更新"识别严格度"。sherpa 没有真正的置信度，这里是**与命令模板的最小相似度**门槛：
    /// 0.55 表示允许约 45% 的字错（1-CER 语义）。低于门槛的句子不会当成指令上报。
    /// </summary>
    public void UpdateConfidenceThreshold(double threshold)
    {
        _confidenceThreshold = ClampConfidence(threshold);
        AppLog.Info($"sherpa 模板相似度门槛更新为 {_confidenceThreshold:0.00}");
    }

    /// <summary>动态更新唤醒词。常开 ASR 方案下只是改字符串 + 重建别名表，O(1)，不打断录音。</summary>
    public void UpdateWakeWord(string wakeWord)
    {
        ApplyWakeWord(wakeWord);
        AppLog.Info("sherpa 唤醒词更新为：" + (string.IsNullOrEmpty(_wakeWord) ? "(无)" : _wakeWord));
    }

    /// <summary>
    /// 进入"自由听写"：把接下来这一句话整句交给 <paramref name="onQuestion"/>。
    /// sherpa 本来就是自由识别，所以这里只是打开一个开关 + 计时（不再有 Vosk 那种重建识别器的开销）。
    ///
    /// ⚠ 这里**只开听写窗口**，不再消费"唤醒词后那半句"：
    /// 同句附带的问题由 <see cref="QuestionDetected"/> 上报，交付策略由宿主决定。
    /// </summary>
    public void BeginQuestionCapture(Action<string> onQuestion, Action<string> onTimeout,
        double maxSeconds = DefaultMaxDictationSeconds, double silenceSeconds = DefaultSilenceSeconds)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || !_isRunning)
            {
                SafeTimeout(onTimeout, "引擎未在运行");
                return;
            }

            _onQuestion = onQuestion;
            _onTimeout = onTimeout;
            _questionMaxMs = (long)(ClampMaxDictationSeconds(maxSeconds) * 1000);
            _questionSilenceMs = (long)(ClampSilenceSeconds(silenceSeconds) * 1000);
            _questionStartedAt = Environment.TickCount64;
            _lastVoiceAt = 0;
            _questionHeardVoice = false;
            _questionSession++;
            _inQuestionMode = true;
        }
    }

    /// <summary>结束听写状态（上层超时/取消时调用）。</summary>
    public void EndQuestionCapture()
    {
        lock (_lifecycleLock)
            ExitQuestionModeLocked(silent: true);
    }

    // ═══════════════════════════════════════════════════════════════════
    //  五、recognizer 构建
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// 按实测最优参数建流式识别器：
    ///   · ModelType = zipformer2_ctc + OnlineZipformer2CtcModelConfig（单文件 CTC 模型，
    ///     写成默认的 zipformer 会报 'attention_dims' does not exist in the metadata）；
    ///   · NumThreads = 2（再多会被 ONNX 自旋拖到 400% CPU，收益极小）；
    ///   · EnableEndpoint + Rule2 = 0.5s：用户一停就切句（实测端点后 25~72ms 出定稿）。
    /// </summary>
    private static OnlineRecognizer BuildRecognizer(string modelDir)
    {
        string modelFile = FindModelFile(modelDir);
        string tokensFile = Path.Combine(modelDir, "tokens.txt");
        if (!File.Exists(tokensFile))
            throw new FileNotFoundException("模型目录缺少 tokens.txt：" + modelDir);

        var config = new OnlineRecognizerConfig
        {
            FeatConfig = new FeatureConfig { SampleRate = SampleRate, FeatureDim = 80 },
            ModelConfig = new OnlineModelConfig
            {
                Zipformer2Ctc = new OnlineZipformer2CtcModelConfig { Model = modelFile },
                Tokens = tokensFile,
                NumThreads = 2,
                Provider = "cpu",
                ModelType = "zipformer2_ctc",
                Debug = 0,
            },
            DecodingMethod = "greedy_search",
            EnableEndpoint = 1,
            // Rule1：整句最长静音（无任何识别内容时切句）
            Rule1MinTrailingSilence = 2.4f,
            // Rule2：说过话之后的静音——**改成 0.5s 才有"说完就出字"的体感**
            Rule2MinTrailingSilence = 0.5f,
            // Rule3：单句最长时长，避免有人一直说话不出结果
            Rule3MinUtteranceLength = 20.0f,
        };

        OnlineRecognizer rec;
        try
        {
            rec = new OnlineRecognizer(config);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("sherpa 创建识别器失败（模型文件损坏或与 ModelType 不匹配）：" + ex.Message, ex);
        }

        // ⚠ 原生层在配置不合法时**不抛异常**，而是返回空句柄：后面任何调用都 NRE。
        // 这里做一次冒烟测试，把"模型加载失败"变成一句人话。
        try
        {
            using var probeStream = rec.CreateStream();
            _ = rec.GetResult(probeStream).Text;
        }
        catch (Exception ex)
        {
            try { rec.Dispose(); } catch { }
            throw new InvalidOperationException(
                "sherpa 模型加载失败（句柄为空）。常见原因：模型文件不完整、tokens.txt 带 BOM、" +
                "或模型路径含原生层打不开的字符。" + ex.Message, ex);
        }

        return rec;
    }

    /// <summary>优先 int8 模型，其次 fp32（用户可能下错包）。</summary>
    private static string FindModelFile(string modelDir)
    {
        foreach (string name in new[] { "model.int8.onnx", "model.onnx" })
        {
            string path = Path.Combine(modelDir, name);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException("模型目录里没有 model.int8.onnx / model.onnx：" + modelDir);
    }

    // ═══════════════════════════════════════════════════════════════════
    //  六、录音（NAudio WinMM，16kHz 单声道）
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>候选采集格式：优先直接 16k 单声道（免重采样），失败再退常见设备格式。</summary>
    private static readonly WaveFormat[] CaptureCandidates =
    {
        new WaveFormat(SampleRate, 16, 1),
        new WaveFormat(48000, 16, 1),
        new WaveFormat(44100, 16, 1),
        new WaveFormat(48000, 16, 2),
        new WaveFormat(44100, 16, 2),
    };

    /// <summary>
    /// 打开默认麦克风并搭好「采集 → 单声道 → 16kHz」链路。
    /// 为什么要试多种格式：不少 USB 声卡/蓝牙耳机不支持 16k 单声道直接采集，
    /// waveInOpen 会直接失败；退到设备原生格式再用 WdlResampling 重采样最稳。
    /// </summary>
    private void OpenAudio()
    {
        CloseAudio();

        var errors = new List<string>();
        foreach (var format in CaptureCandidates)
        {
            var mic = new WaveInEvent
            {
                WaveFormat = format,
                BufferMilliseconds = 100,
                NumberOfBuffers = 4,
            };
            var stopSignal = new ManualResetEventSlim(false);

            try
            {
                var buffer = new BufferedWaveProvider(format)
                {
                    // 解码偶尔跟不上时宁可丢旧数据，也不要无限涨内存
                    DiscardOnBufferOverflow = true,
                    BufferDuration = TimeSpan.FromSeconds(6),
                    // ⚠ 必须关掉：默认 ReadFully=true 时，缓冲空了 Read 会返回"填满的静音"而不是 0。
                    // 那样解码线程永远读得到数据、空转占 CPU，而且这些补出来的静音会被模型当成
                    // 真实的停顿 → 端点每 0.5s 就切一次句，一整句话被切成一堆碎片（实测现象：
                    // "现"、"叫"、"好一" 各自成句）。关掉后空缓冲返回 0，解码线程正常 Sleep。
                    ReadFully = false,
                };

                // 用来确认"录音线程真的退出了"。NAudio 的 StopRecording 只是置状态 + 唤一次事件，
                // 线程可能还在 DoRecording 里跑；不等它就把 mic Dispose 掉，它会在已释放的
                // WaveInBuffer 上调用 waveInPrepareHeader → 访问违例 0xC0000005（实测崩溃点）。
                mic.RecordingStopped += (_, _) => { try { stopSignal.Set(); } catch { } };

                mic.DataAvailable += (_, e) =>
                {
                    // ⚠ 驱动线程：只做拷贝进环形缓冲，绝不解码。
                    // Stop/Dispose 之后回调可能还在飞，用 _closing 挡掉，避免往已弃用的缓冲写数据。
                    if (_closing) return;
                    try { buffer.AddSamples(e.Buffer, 0, e.BytesRecorded); }
                    catch { /* 缓冲已满/已释放：丢掉这一帧即可 */ }
                };

                ISampleProvider chain = buffer.ToSampleProvider();
                if (format.Channels > 1)
                {
                    // 双声道下混：左右各半，避免削波
                    chain = new StereoToMonoSampleProvider(chain) { LeftVolume = 0.5f, RightVolume = 0.5f };
                }
                if (format.SampleRate != SampleRate)
                    chain = new WdlResamplingSampleProvider(chain, SampleRate);

                mic.StartRecording();

                _mic = mic;
                _micStopSignal = stopSignal;
                _captureBuffer = buffer;
                _resampleChain = chain;
                _diagnosticMode = false;
                return;
            }
            catch (Exception ex)
            {
                errors.Add($"{format.SampleRate}Hz/{format.Channels}ch: {ex.Message}");
                try { mic.Dispose(); } catch { }
                try { stopSignal.Dispose(); } catch { }
            }
        }

        throw new InvalidOperationException(
            "打不开录音设备（可能没有麦克风、被独占或权限被拒）。尝试过：" + string.Join("；", errors));
    }

    /// <summary>
    /// 诊断用：不打开任何录音设备，只跑「缓冲 → 重采样链 → 解码线程 → 端点 → 事件」这条链路。
    /// 用途：
    ///   · 没有麦克风的机器上验证模型/链路是否正常；
    ///   · 回归测试用 <see cref="FeedPcmForDiagnostics"/> 喂固定音频，结果可复现。
    /// 真实运行永远走 <see cref="Start"/>，不会进这里。
    /// </summary>
    public void StartForDiagnostics()
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _isRunning) return;

            if (!EnsureRecognizerLocked(out string? failReason))
            {
                SetStatus("⚠ " + failReason);
                return;
            }

            CloseAudio();

            var format = new WaveFormat(SampleRate, 16, 1);
            var buffer = new BufferedWaveProvider(format)
            {
                DiscardOnBufferOverflow = true,
                BufferDuration = TimeSpan.FromSeconds(30),
                // 同上：必须 ReadFully=false，否则空缓冲会返回静音，解码线程空转 + 端点乱切句。
                ReadFully = false,
            };

            _captureBuffer = buffer;
            _resampleChain = buffer.ToSampleProvider();
            _diagnosticMode = true;
            _closing = false;
            _isRunning = true;
            EnsureDecodeThread();

            SetStatus("sherpa 诊断模式已启动（不占用麦克风，可用 FeedPcmForDiagnostics 喂音频）");
        }
    }

    /// <summary>当前是否是诊断模式（不占麦克风）。</summary>
    public bool IsDiagnosticMode => _diagnosticMode;

    private void CloseAudio()
    {
        var mic = _mic;
        var stopSignal = _micStopSignal;
        _mic = null;
        _micStopSignal = null;

        // 先让录音线程确定退出，再 Dispose——顺序反了会在 NAudio 内部崩 0xC0000005。
        StopAndDisposeMic(mic, stopSignal);

        _captureBuffer = null;
        _resampleChain = null;
        _diagnosticMode = false;
    }

    /// <summary>
    /// 安全地停掉并释放 WaveInEvent。
    /// NAudio 的 <c>StopRecording()</c> 是"通知 + 立刻返回"，录音线程还在
    /// <c>DoRecording</c> 里做 <c>buffer.Reuse()</c>；此时 <c>Dispose</c> 会释放缓冲，
    /// 线程接着调 <c>waveInPrepareHeader(已释放缓冲)</c> → 进程直接 0xC0000005。
    /// 所以必须等 RecordingStopped 回调（最多 1.5s）再释放。
    /// </summary>
    private static void StopAndDisposeMic(WaveInEvent? mic, ManualResetEventSlim? stopSignal)
    {
        if (mic == null)
        {
            try { stopSignal?.Dispose(); } catch { }
            return;
        }

        try { mic.StopRecording(); } catch { }
        try { stopSignal?.Wait(1500); } catch { }
        try { mic.Dispose(); } catch { }
        try { stopSignal?.Dispose(); } catch { }
    }

    private void EnsureDecodeThread()
    {
        if (_decodeThread != null && _decodeThread.IsAlive) return;
        _decodeThread = new Thread(DecodeLoop)
        {
            IsBackground = true,
            Name = "SherpaDecode",
            Priority = ThreadPriority.AboveNormal,
        };
        _decodeThread.Start();
    }

    /// <summary>
    /// 等解码线程真正退出，返回 false 表示超时仍在跑。
    ///
    /// 【为什么要看 Join 的结果】
    /// 以前这里 Join 完就把引用丢了、不管线程死没死。若它卡在原生解码/麦克风回调里没退出，
    /// 下一次 Start 会再 new 一个线程 → **两个解码线程同时读同一路音频**，
    /// 结果是一句话被劈成两半、事件重复触发，而且没有任何日志能看出来。
    /// 现在超时就把引用**保留**（下次还能继续 Join），调用方必须放弃本次 Start。
    /// </summary>
    private bool WaitDecodeThreadExit(int timeoutMs)
    {
        var t = _decodeThread;
        if (t == null) return true;
        if (!t.IsAlive)
        {
            _decodeThread = null;
            return true;
        }
        if (ReferenceEquals(Thread.CurrentThread, t))
        {
            // 从解码线程自己的事件回调里 Stop：不能 Join 自己，也不该等自己。
            _decodeThread = null;
            return true;
        }

        try { t.Join(timeoutMs); } catch (Exception ex) { AppLog.Warn("等待解码线程退出时异常：" + ex.Message); }

        if (t.IsAlive) return false;      // 保留 _decodeThread，下一次继续等
        _decodeThread = null;
        return true;
    }

    // ═══════════════════════════════════════════════════════════════════
    //  七、解码线程
    // ═══════════════════════════════════════════════════════════════════

    private void DecodeLoop()
    {
        var frame = new float[ChunkSamples];
        long lastPartialTick = 0;
        string lastPartial = string.Empty;

        while (_isRunning)
        {
            string? finalText = null;
            string? partial = null;
            QuestionOutcome? question = null;

            try
            {
                ISampleProvider? chain = _resampleChain;
                if (chain == null)
                {
                    Thread.Sleep(20);
                    continue;
                }

                int read = chain.Read(frame, 0, frame.Length);
                long now = Environment.TickCount64;

                lock (_decodeLock)
                {
                    if (!_isRunning || _rec == null) break;
                    _stream ??= _rec.CreateStream();

                    if (read > 0)
                    {
                        var samples = read == frame.Length ? frame : frame[..read];

                        // 人声能量：只用于提问听写的静音超时，不影响识别本身
                        if (ChunkHasVoice(samples))
                        {
                            _lastVoiceAt = now;
                            _questionHeardVoice |= _inQuestionMode;
                        }

                        _stream.AcceptWaveform(SampleRate, samples);
                        while (_rec.IsReady(_stream)) _rec.Decode(_stream);
                    }
                    else
                    {
                        // 缓冲空：别空转，让出 CPU
                        Thread.Sleep(8);
                    }

                    if (_rec.IsEndpoint(_stream))
                    {
                        finalText = _rec.GetResult(_stream).Text;
                        // 端点后复用同一个 stream，省掉每句的分配与状态抖动
                        _rec.Reset(_stream);
                        _partialText = string.Empty;
                        lastPartial = string.Empty;
                    }
                    else if (read > 0 && now - lastPartialTick >= PartialIntervalMs)
                    {
                        lastPartialTick = now;
                        string p = _rec.GetResult(_stream).Text;
                        if (!string.Equals(p, lastPartial, StringComparison.Ordinal))
                        {
                            lastPartial = p;
                            partial = p;
                        }
                    }

                    // 提问听写的超时判定必须每轮都跑（哪怕没有新音频），
                    // 但**本 round 已经有终结果时必须让位**：同一轮里"先派发 finalText、再报超时"
                    // 会让用户刚说完的那句话先被交付、紧接着又收到"没听清"的状态覆盖；
                    // 而先算超时再派发则可能把这句话直接吞成"超时、没听到"。
                    if (finalText == null && _inQuestionMode)
                        question = EvaluateQuestionTimeoutLocked(now);
                }
            }
            catch (Exception ex)
            {
                // 设备被拔掉时不要每 8ms 刷一条日志
                if (Interlocked.Exchange(ref _decodeErrorLogged, 1) == 0)
                    AppLog.Error("sherpa 解码线程异常（后续同类异常不再记录）", ex);
                Thread.Sleep(80);
                continue;
            }

            // 事件一律在锁外触发：订阅者可能同步调 Stop/Start，锁内回调有死锁风险
            if (partial != null) _partialText = partial;
            if (finalText != null) HandleFinalText(finalText);
            if (question != null) FireQuestionOutcome(question);
        }
    }

    /// <summary>提问听写的结束原因（在锁内算好，锁外触发回调）。</summary>
    private sealed class QuestionOutcome
    {
        public bool IsQuestion;
        public string Text = string.Empty;
        public string Message = string.Empty;
        public Action<string>? OnQuestion;
        public Action<string>? OnTimeout;
    }

    private QuestionOutcome? EvaluateQuestionTimeoutLocked(long now)
    {
        if (!_inQuestionMode) return null;

        long elapsed = now - _questionStartedAt;

        // ① 静音超时：听过人声之后又安静了 silenceMs
        if (_questionHeardVoice && _lastVoiceAt > 0 && now - _lastVoiceAt >= _questionSilenceMs)
            return BuildQuestionOutcomeLocked(false, "", "说完后静音超时");

        // ② 总时长超时
        if (elapsed >= _questionMaxMs)
            return BuildQuestionOutcomeLocked(false, "", $"超过 {_questionMaxMs / 1000.0:0.#} 秒没说完");

        return null;
    }

    private QuestionOutcome? BuildQuestionOutcomeLocked(bool isQuestion, string text, string message)
    {
        var outcome = new QuestionOutcome
        {
            IsQuestion = isQuestion,
            Text = text,
            Message = message,
            OnQuestion = _onQuestion,
            OnTimeout = _onTimeout,
        };
        _inQuestionMode = false;
        _onQuestion = null;
        _onTimeout = null;
        _questionSession++;
        return outcome;
    }

    private void FireQuestionOutcome(QuestionOutcome outcome)
    {
        try
        {
            if (outcome.IsQuestion) outcome.OnQuestion?.Invoke(outcome.Text);
            else SafeTimeout(outcome.OnTimeout, outcome.Message);
        }
        catch (Exception ex)
        {
            AppLog.Error("sherpa 提问回调异常", ex);
        }
    }

    /// <summary>一帧 float 里有没有人声（RMS 门限，见 <see cref="VoiceRmsThreshold"/>）。</summary>
    private static bool ChunkHasVoice(float[] samples)
    {
        if (samples.Length == 0) return false;
        double sum = 0;
        for (int i = 0; i < samples.Length; i++) sum += (double)samples[i] * samples[i];
        return Math.Sqrt(sum / samples.Length) >= VoiceRmsThreshold;
    }

    // ═══════════════════════════════════════════════════════════════════
    //  八、文本处理：唤醒 / 指令 / 提问
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// 处理一句终结果。顺序：先看句首是不是唤醒词，再看是不是指令（过相似度门槛），
    /// 提问状态下则整句交给 AI。
    /// </summary>
    private void HandleFinalText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;

        string text = NormalizeText(raw);
        if (text.Length == 0) return;

        bool wasRunning = _isRunning;

        // ---- 提问听写中：整句就是问题 ----
        if (_inQuestionMode)
        {
            QuestionOutcome? outcome;
            lock (_parseLock) outcome = BuildQuestionOutcomeLocked(true, text, "");
            if (outcome != null) FireQuestionOutcome(outcome);
            RaiseText(text);
            return;
        }

        bool fireWake = false;
        bool fireCommand = false;
        string wakeRemainder = string.Empty;
        double confidence = 0;

        lock (_parseLock)
        {
            // ---- 唤醒词（只认句首，允许同音字误差，见 MatchWakePrefix）----
            int consumed = MatchWakePrefix(text);
            if (consumed > 0)
            {
                fireWake = true;
                wakeRemainder = text[consumed..].Trim();
            }

            // ---- 指令：门槛是"与命令模板的最小相似度"----
            // 整句就是唤醒词本身（"小艺小艺"）时不参与指令匹配，否则会被当成模糊指令。
            confidence = ConfidenceOf(text, SpeechVocabulary.AllTemplates);
            fireCommand = confidence >= _confidenceThreshold && !LooksLikePureWake(text);
        }

        if (fireWake)
        {
            RaiseWakeWord();
            if (wasRunning && !_isRunning) return;

            // 唤醒词后面还带着话（"小艺同学现在该往哪走"）：**不在引擎里缓存**，
            // 立刻上报"附带问题"信号，由宿主决定直接交付还是开听写窗口。
            // 同一句里已经带着问题就不再走指令通道，否则同一个问题会被处理两遍
            // （用户会看到"分析跑两次"或"AI 答两次"）。
            if (wakeRemainder.Length >= 2)
            {
                fireCommand = false;
                RaiseQuestionDetected(wakeRemainder, fromSameUtterance: true);
                if (wasRunning && !_isRunning) return;
            }
        }

        if (fireCommand)
        {
            RaiseCommand(text, confidence);
            if (wasRunning && !_isRunning) return;
        }

        RaiseText(text);
    }

    /// <summary>
    /// 清掉跨句残留状态。sherpa 每句都是独立终结果，唤醒附带问题也不再缓存，
    /// 所以这里只需要复位"正在听"的显示文本。
    /// </summary>
    private void ResetParserState()
    {
        _partialText = string.Empty;
    }

    private void ExitQuestionModeLocked(bool silent)
    {
        if (!_inQuestionMode && _onQuestion == null && _onTimeout == null) return;
        _inQuestionMode = false;
        _onQuestion = null;
        _onTimeout = null;
        _questionSession++;
        _questionHeardVoice = false;
        _lastVoiceAt = 0;
        if (!silent) AppLog.Debug("sherpa 退出提问听写");
    }

    /// <summary>整句就是唤醒词本身（"小艺小艺"）——不要当指令去匹配模板。</summary>
    private bool LooksLikePureWake(string text)
    {
        if (_wakeAliases.Length == 0) return false;
        foreach (string alias in _wakeAliases)
            if (string.Equals(text, alias, StringComparison.Ordinal)) return true;
        return false;
    }

    private void ApplyWakeWord(string wakeWord)
    {
        _wakeWord = string.IsNullOrWhiteSpace(wakeWord) ? string.Empty : wakeWord.Trim();

        string normalized = NormalizeText(_wakeWord);
        var aliases = new List<string>();
        if (normalized.Length > 0)
        {
            aliases.Add(normalized);
            // 叠词唤醒词（"小艺小艺"）额外接受前半段：中文识别叠词经常只出一半。
            if (normalized.Length >= 4 && normalized.Length % 2 == 0)
            {
                int half = normalized.Length / 2;
                string first = normalized[..half];
                if (string.Equals(first, normalized[half..], StringComparison.Ordinal) && !aliases.Contains(first))
                    aliases.Add(first);
                }

                // 「小艺同学」也算唤醒（用户实测常用这个说法，但别名表里只有叠词和前半段）。
                if (normalized.Length >= 2)
                {
                foreach (var extra in new[] { normalized[..2] + "同学", normalized[..2] + "你好" })
                    if (!aliases.Contains(extra)) aliases.Add(extra);
                }
                }
        _wakeAliases = aliases.OrderByDescending(a => a.Length).ToArray();
    }

    /// <summary>
    /// 句首是否命中唤醒词，返回命中的字符数（0 = 没命中）。
    ///
    /// 【为什么要容错】
    /// 实测 TTS 读「小艺小艺」，模型识别成「小一小异」——两个字都成了同音字。
    /// 只允许 1 个字的差异时这种最常见的情况反而唤醒不了，用户会觉得"唤醒词没用"。
    /// 所以按**相似度 ≥ 0.5 且首字相同**判定：
    ///   · 首字相同是关键约束——「小」是唤醒词最稳的音节，
    ///     没有它，随便一句"现在该往哪走"都可能被算成唤醒（首字不同，相似度也低）。
    ///   · 0.5 意味着 4 字唤醒词允许错 2 个字，正好覆盖「小一小异」这类双同音字情况。
    /// </summary>
    private int MatchWakePrefix(string text)
    {
        if (_wakeAliases.Length == 0) return 0;

        // ① 完全命中（最常见）
        foreach (string alias in _wakeAliases)
            if (text.StartsWith(alias, StringComparison.Ordinal)) return alias.Length;

        // ② 模糊命中：取等长/多一字的句首窗口，比相似度
        foreach (string alias in _wakeAliases)
        {
            // 太短的别名不做模糊匹配：叠词唤醒词会额外加入"小艺"这个 2 字别名，
            // 对 2 字允许错 1 字等于"凡是以小开头的句子都算唤醒"，误唤醒会失控。
            if (alias.Length < 3 || text.Length < alias.Length) continue;
            if (text[0] != alias[0]) continue;                 // 首字必须对得上

            foreach (int window in new[] { alias.Length, alias.Length + 1 })
            {
                if (text.Length < window) continue;
                string head = text[..window];
                int max = Math.Max(head.Length, alias.Length);
                double sim = 1.0 - (double)Levenshtein(head, alias) / max;
                if (sim >= 0.5) return Math.Min(window, alias.Length);
            }
        }
        return 0;
    }

    /// <summary>
    /// 置信度代理：识别文本与所有命令模板的最大相似度（1 - 归一化编辑距离）。
    /// sherpa 不提供任何概率，这是最贴近"这句话像不像我认识的指令"的可解释替代。
    /// </summary>
    private static double ConfidenceOf(string text, IReadOnlyList<string> templates)
    {
        if (string.IsNullOrWhiteSpace(text)) return 0;
        string t = NormalizeText(text);
        if (t.Length == 0) return 0;

        double best = 0;
        foreach (string tpl in templates)
        {
            string n = NormalizeText(tpl);
            if (n.Length == 0) continue;
            int max = Math.Max(t.Length, n.Length);
            int d = Levenshtein(t, n);
            double sim = 1.0 - (double)d / max;
            if (sim > best) best = sim;
        }
        return Math.Clamp(best, 0, 1);
    }

    /// <summary>标准 Levenshtein（滚动数组，短串开销可忽略）。</summary>
    private static int Levenshtein(string a, string b)
    {
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;

        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;

        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>
    /// 归一化：去掉空白与标点、全角转半角、英文小写。
    /// 中文 ASR 输出常带空格（"现在 该 往 哪 走"）和逗号，不归一化会让相似度算不准。
    /// </summary>
    private static string NormalizeText(string s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;

        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (char.IsWhiteSpace(c)) continue;
            if (c >= '\uFF01' && c <= '\uFF5E') { sb.Append((char)(c - 0xFEE0)); continue; }   // 全角 → 半角
            if (c == '\u3000') continue;
            if (IsCjk(c) || char.IsLetterOrDigit(c)) { sb.Append(char.ToLowerInvariant(c)); continue; }
            // 其余（标点、符号）一律丢弃
        }
        return sb.ToString();
    }

    private static bool IsCjk(char c) =>
        (c >= '\u4E00' && c <= '\u9FFF') ||
        (c >= '\u3400' && c <= '\u4DBF') ||
        (c >= '\uF900' && c <= '\uFAFF');

    // ═══════════════════════════════════════════════════════════════════
    //  九、事件与状态
    // ═══════════════════════════════════════════════════════════════════

    private void RaiseText(string text)
    {
        var handler = TextRecognized;
        if (handler == null) return;
        try { handler(text); } catch (Exception ex) { AppLog.Error("TextRecognized 订阅者异常", ex); }
    }

    private void RaiseWakeWord()
    {
        var handler = WakeWordDetected;
        if (handler == null) return;
        try { handler(_wakeWord); } catch (Exception ex) { AppLog.Error("WakeWordDetected 订阅者异常", ex); }
    }

    /// <summary>上报"唤醒词同句附带的问题"。宿主据此决定"直接交付"还是"开听写窗口"。</summary>
    private void RaiseQuestionDetected(string text, bool fromSameUtterance)
    {
        var handler = QuestionDetected;
        if (handler == null) return;
        try { handler(text, fromSameUtterance); }
        catch (Exception ex) { AppLog.Error("QuestionDetected 订阅者异常", ex); }
    }

    private void RaiseCommand(string text, double confidence)
    {
        var scored = CommandRecognizedScored;
        if (scored != null)
        {
            try { scored(text, confidence); }
            catch (Exception ex) { AppLog.Error("CommandRecognizedScored 订阅者异常", ex); }
        }

        var plain = CommandRecognized;
        if (plain != null)
        {
            try { plain(text); }
            catch (Exception ex) { AppLog.Error("CommandRecognized 订阅者异常", ex); }
        }
    }

    private void SetStatus(string text)
    {
        _statusText = text;
        try { StatusChanged?.Invoke(text); }
        catch (Exception ex) { AppLog.Error("StatusChanged 订阅者异常", ex); }
    }

    private static void SafeTimeout(Action<string>? onTimeout, string message)
    {
        if (onTimeout == null) return;
        try { onTimeout(message); } catch (Exception ex) { AppLog.Error("sherpa 超时回调异常", ex); }
    }

    private void CleanupAfterFailedStart()
    {
        _isRunning = false;
        _closing = true;
        try { CloseAudio(); } catch { }
        WaitDecodeThreadExit(1000);
    }

    private static double ClampConfidence(double value) => double.IsNaN(value) ? 0.55 : Math.Clamp(value, 0, 1);

    private static double ClampMaxDictationSeconds(double value)
        => double.IsNaN(value) ? DefaultMaxDictationSeconds : Math.Clamp(value, 2, 60);

    private static double ClampSilenceSeconds(double value)
        => double.IsNaN(value) ? DefaultSilenceSeconds : Math.Clamp(value, 0.5, 10);

    // ═══════════════════════════════════════════════════════════════════
    //  十、释放
    // ═══════════════════════════════════════════════════════════════════

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed) return;
            _disposed = true;

            _isRunning = false;
            _closing = true;
            try { CloseAudio(); } catch { }

            // 线程没退出就绝对不能碰 _stream/_rec：它们可能正在原生调用里被使用，
            // Dispose 掉会造成 0xC0000005。宁可让进程退出时由系统回收。
            bool threadExited = WaitDecodeThreadExit(1500);
            if (threadExited)
            {
                lock (_decodeLock)
                {
                    try { if (_stream != null) _stream.Dispose(); } catch { }
                    _stream = null;
                    // 只有真正退出程序时才释放 recognizer（Stop 里刻意保留）
                    try { _rec?.Dispose(); } catch { }
                    _rec = null;
                }
            }
            else
            {
                AppLog.Warn("sherpa 释放时解码线程未退出，跳过原生对象释放以避免访问违例");
            }

            ExitQuestionModeLocked(silent: true);
        }
    }
}
