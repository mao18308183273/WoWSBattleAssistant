using System;
using System.Linq;

namespace WoWSBattleAssistant.Services.Speech;

/// <summary>
/// 语音识别引擎种类。可在设置里切换（用户要求"识别引擎可切换"）。
///
/// 旧的 Vosk 已整体移除；旧配置里的 <c>"SpeechEngine": 1</c>（曾是 Vosk）反序列化后
/// 落到 <see cref="Sherpa"/>——正好是现在的默认引擎，语义上也最接近（本地离线）。
/// 更旧/更脏的值（例如 2）会被 SpeechEngineHost 归一到 <see cref="System"/>。
/// </summary>
public enum SpeechEngineKind
{
    /// <summary>sherpa-onnx 本地离线引擎（自带中文模型，不依赖系统语音包）。默认。</summary>
    Sherpa = 0,

    /// <summary>Windows 自带 System.Speech（SAPI）。零依赖，但需要系统装了中文识别包；仅作兜底。</summary>
    System = 1,

    /// <summary>
    /// 微信输入法「桥接」模式（需求 11.1a）。
    ///
    /// 微信输入法的语音识别**没有对外 API**（不登录也能用，但只服务于它自己的输入框），
    /// 所以这里不是"调用它的引擎"，而是"借道上屏"：
    ///   · 不启动我们的麦克风，不占音频设备；
    ///   · 由用户把光标放在小艺面板的输入框里，用微信输入法的语音键说话；
    ///   · 识别结果直接上屏到我们的 TextBox，面板检测到停顿后自动发送。
    ///
    /// 代价：没有唤醒词（唤醒词仍靠 Sherpa/SAPI 或热键），且依赖输入法行为，属于实验性。
    /// </summary>
    WeChat = 2,

    /// <summary>
    /// 微信输入法「云端语音」引擎（走 TSF 宿主窗口 + 诊断日志双通道）。
    ///
    /// 【和上面的 <see cref="WeChat"/> 不是一回事】
    ///   · <see cref="WeChat"/>：借用户**已经打开的面板输入框**，不弹窗、不占麦克风，但只在面板可见时有效；
    ///   · <see cref="WeType"/>：由我们**自己弹一个宿主小窗**并让它拿到焦点，
    ///     用户在里面按 Ctrl+Win 说话，识别文本经标准 TSF 写进我们的 TextBox。
    ///     所以它既能被 <see cref="SpeechEngineHost.ListenOnceAsync"/> 当成"一句话识别器"用，也与面板是否打开无关。
    ///
    /// 【它不是"调微信的引擎"】
    /// 我们不录音、不把音频传给腾讯：录音和上传都是微信输入法自己做的（它要麦克风权限、要联网），
    /// 我们只是提供一个能收 TSF 文本的窗口，再把结果读回来。
    /// 详见 <see cref="Voice.WeTypeVoiceService"/> 与 docs\微信输入法语音接入_20261114.md。
    ///
    /// 代价：需要用户真的在宿主窗口里说一句话（全屏游戏下要先切出来）；
    /// 用不了时 <see cref="SpeechEngineHost"/> 会按 VoiceEnginePriority 回落到 Sherpa / SAPI。
    /// </summary>
    WeType = 3,
}

/// <summary>
/// 语音识别引擎的统一契约。
///
/// 【为什么要抽象】
/// 两个引擎的行为差别很大：
///   · SAPI 需要在系统里注册 zh-CN 识别器，Win11 上经常缺失；
///   · sherpa-onnx 自带模型（26MB），纯本地、零网络，但对麦克风采样率有硬要求（16k 单声道）。
/// 上层（VoiceController / ShellWindow）不应该关心这些差异，所以统一成这个接口，
/// 由 <see cref="SpeechEngineHost"/> 按设置创建并负责降级。
///
/// 【线程约定（重要）】
/// 所有事件都在**引擎自己的线程**上触发（SAPI 是识别线程，sherpa 是解码线程）。
/// 订阅方必须自己 Dispatcher 切回 UI 线程——这是历史实现里踩过的坑。
/// </summary>
public interface ISpeechEngine : IDisposable
{
    /// <summary>引擎显示名（给日志/设置页用）。</summary>
    string Name { get; }

    /// <summary>是否正在运行。</summary>
    bool IsRunning { get; }

    /// <summary>当前状态描述（识别器名 / 模型名 / 出错原因），用于排障页显示。</summary>
    string StatusText { get; }

    /// <summary>识别到一条指令（已去掉空格、已小写化）。</summary>
    event Action<string>? CommandRecognized;

    /// <summary>检测到唤醒词（例如"小艺小艺"）。</summary>
    event Action<string>? WakeWordDetected;

    /// <summary>状态变化（启动/停止/出错），参数是给人看的描述。</summary>
    event Action<string>? StatusChanged;

    /// <summary>启动监听。内部要保证重复调用安全（已启动则忽略）。</summary>
    void Start();

    /// <summary>停止监听并释放录音设备。可再次 Start。</summary>
    void Stop();

    /// <summary>
    /// 动态更新置信度阈值（设置页保存后热生效，不需要重启）。
    /// sherpa 没有原生置信度，实现里用"与命令模板的最小相似度"代替，语义见各实现注释。
    /// </summary>
    void UpdateConfidenceThreshold(double threshold);

    /// <summary>动态更新唤醒词（设置页保存后热生效）。</summary>
    void UpdateWakeWord(string wakeWord);
}

/// <summary>
/// 语音口语词表的**唯一真源**：引擎的命令模板、宿主的动作映射、宿主的"是否提问"关键词，
/// 全部从这一个类派生。
///
/// 【为什么必须收敛到一处】
/// 以前是三张各自手写的表：
///   · <see cref="SherpaSpeechEngine"/> 的模板里有「现在怎么办 / 给我建议 / 局势怎么样 / 我要撤吗」，
///     引擎因此会把这几句判成"指令"并上报；
///   · <see cref="SpeechEngineHost"/> 的动作表里没有它们，`MapLocalCommand` 返回 null 后直接 return；
///   · 提问关键词表里也没有它们 → 用户"喊了、说了、什么都没发生"。
/// 三处任意一处改了而另外两处没跟上，就会出现"引擎认得、宿主不认"的静默丢句。
/// 现在：口令词表（<see cref="LocalCommandMap"/>）同时生成控制类模板，提问模板同时生成提问关键词，
/// 新增一句话只需要改这一个文件。
/// </summary>
public static class SpeechVocabulary
{
    /// <summary>
    /// 提问类模板：用于（a）引擎算"这句话像不像我认识的句子"的相似度，
    /// （b）宿主判"这句话是不是在问我问题"。两者共用，不再各写一份。
    /// </summary>
    public static readonly string[] QuestionTemplates =
    {
        // 走位 / 航向
        "现在该往哪走", "该往哪走", "往哪走", "怎么走", "我该去哪", "走哪边", "怎么开", "航向",
        // 敌人位置
        "对面航母在哪", "航母在哪", "敌人都在哪", "哪里有敌人", "敌人在哪", "对面在哪",
        // 威胁 / 目标
        "谁最危险", "谁威胁最大", "谁最厉害", "谁最弱", "打谁最好", "该打谁", "先打谁", "集火谁",
        // 人数 / 局势
        "还剩多少人", "还剩几个", "剩多少人", "多少人", "还有几个", "现在什么局势", "局势怎么样",
        "现在怎么办", "怎么办", "给点建议", "给我建议", "帮我看看",
        // 生死决策
        "我要不要撤", "我要撤吗", "要不要撤", "要不要退", "该撤吗", "撤不撤", "我危险吗", "能不能打",
        // 自身状态
        "我血量", "我还有多少血", "我怎么样", "我状态", "我怎么状态", "我在哪",
        // 地图标记
        "标记一下", "标一下", "显示出来", "画出来", "标在地图",
    };

    /// <summary>
    /// 口令词表：Key = 用户可能说出的口语片段，Action = ShellWindow.HandleVoiceCommand 认识的**动作词**。
    /// 同时被宿主 <see cref="MapCommand"/> 和引擎的控制类模板使用（见 <see cref="ControlTemplates"/>），
    /// 因此不可能再出现"引擎认得、宿主没有对应动作"的漂移。
    /// </summary>
    public static readonly (string Key, string Action)[] LocalCommandMap =
    {
        // 顺序不重要：MapCommand 内部按 Key 长度降序匹配，避免「停止分析」被「分析」抢走
        ("停止分析", "停止分析"),
        ("开始分析", "分析"),
        ("重新分析", "分析"),
        ("分析一下", "分析"),
        ("打开气泡", "打开气泡"),
        ("关闭气泡", "关闭气泡"),
        ("停止播报", "关闭气泡"),
        ("停止语音", "停止语音"),
        ("打开语音", "打开语音"),
        ("关闭语音", "停止语音"),
        ("最小化", "最小化"),
        ("恢复", "恢复"),
        ("打开设置", "设置"),
        ("设置", "设置"),
        ("复制结果", "复制"),
        ("复制", "复制"),
        ("分析", "分析"),
    };

    /// <summary>控制类模板 = 口令词表的 Key（同一份数据，派生而不是手抄）。</summary>
    public static readonly string[] ControlTemplates = LocalCommandMap.Select(m => m.Key).ToArray();

    /// <summary>模板之外的口语疑问词，兜底"听起来像在问问题"。</summary>
    public static readonly string[] GenericQuestionWords =
    {
        "什么", "为什么", "如何", "多少", "哪", "吗",
    };

    /// <summary>
    /// 短疑问词：老版本关键词表的超集（"还剩三个"这类不完整句也能被认成提问）。
    /// 不改动它上面的模板即可，避免"模板加了一句、关键词没跟上"的旧问题。
    /// </summary>
    public static readonly string[] QuestionShortKeys =
    {
        "往哪", "在哪", "谁最", "还剩", "要不要", "该打谁", "怎么走", "危险",
        "局势", "情况", "建议", "标记",
    };

    /// <summary>引擎算相似度用的全量模板（提问 + 控制）。</summary>
    public static readonly string[] AllTemplates = QuestionTemplates.Concat(ControlTemplates).ToArray();

    /// <summary>宿主判"这是提问"的关键词 = 提问模板本身 + 短疑问词 + 通用疑问词。</summary>
    public static readonly string[] QuestionKeywords =
        QuestionTemplates.Concat(QuestionShortKeys).Concat(GenericQuestionWords).ToArray();

    /// <summary>
    /// 口令匹配（按 Key 长度降序，长的优先）。
    /// 返回 null 表示这张表里没有对应动作——调用方必须做兜底（见 SpeechEngineHost.OnLocalCommand），
    /// 不能再静默丢弃。
    /// </summary>
    public static string? MapCommand(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var (key, action) in LocalCommandMap.OrderByDescending(m => m.Key.Length))
            if (text.Contains(key, StringComparison.Ordinal)) return action;
        return null;
    }

    /// <summary>这句话像不像在提问（命中任一提问模板 / 通用疑问词即算）。</summary>
    public static bool LooksLikeQuestion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (string k in QuestionKeywords)
            if (text.Contains(k, StringComparison.Ordinal)) return true;
        return false;
    }
}
