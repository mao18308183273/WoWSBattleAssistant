using System.Windows.Media.Imaging;

namespace WoWSBattleAssistant.Models;

/// <summary>一次战局分析的输入</summary>
public sealed class BattleAnalysisRequest
{
    /// <summary>小地图截图（可选：抓不到图时为 null，走纯文本分析）</summary>
    public BitmapSource? MinimapImage { get; set; }

    /// <summary>开局阵容面板截图（可选，用于 AI 验证。自动检测模式下可能为 null）</summary>
    public BitmapSource? LineupImage { get; set; }

    /// <summary>用户自己的战舰名称</summary>
    public string MyShip { get; set; } = string.Empty;

    /// <summary>本局所有舰船名称（扁平列表，不分敌我）</summary>
    public string AllShips { get; set; } = string.Empty;

    /// <summary>从知识库预提取的相关战舰参数文本</summary>
    public string KnowledgeBaseText { get; set; } = string.Empty;

    /// <summary>玩家威胁评估文本（来自战绩 API 查询：阵营+搜索命中+战绩数据）。
    /// 由 MainWindow 在分析前注入，AI 据此而非"看玩家名风格"判断威胁。</summary>
    public string PlayerThreatText { get; set; } = string.Empty;

    /// <summary>官方 ModsAPI 模组采集的实时对局数据摘要（血量/缎带/统计/事件，可空）。
    /// 由 MainWindow 在分析前注入，AI 据此了解对局进行到此刻的事实。</summary>
    public string LiveBattleDataText { get; set; } = string.Empty;

    /// <summary>系统提示词（空则用各 Analyzer 内置默认）</summary>
    public string SystemPrompt { get; set; } = string.Empty;

    /// <summary>小地图截图的 Base64（PNG）</summary>
    public string ImageBase64 { get; set; } = string.Empty;

    /// <summary>阵容截图的 Base64（PNG）。自动检测模式下可能为空。</summary>
    public string LineupImageBase64 { get; set; } = string.Empty;

    /// <summary>阵容是否来自自动检测（true=tempArenaInfo.json 解析，100%准确无需AI验证）。</summary>
    public bool LineupFromAutoDetect { get; set; }

    /// <summary>本局模式（如 行动/随机/排位/剧情 等；来自 tempArenaInfo.json matchGroup，可能为空）。</summary>
    public string BattleMode { get; set; } = string.Empty;

    /// <summary>
    /// 本局元数据上下文（地图/天气/时长上限/每队人数/事件代号/客户端版本）。
    /// 来自 tempArenaInfo.json，由 GameFileMonitor.BuildContextText() 生成。
    /// 以前这些字段一直存在但没人读，导致 AI 只能靠小地图截图猜地图和天气。
    /// </summary>
    public string BattleContextText { get; set; } = string.Empty;

    /// <summary>流式输出回调。AI 每生成一段文本就调用一次，用于实时更新 UI。</summary>
    public Action<string>? OnStreamChunk { get; set; }

    /// <summary>追问模式：非空时表示继续已有对话，直接作为用户追问文本发送。</summary>
    public string? FollowUpQuestion { get; set; }

    /// <summary>多轮对话上下文。非空时 Analyzer 将复用历史消息发送追问。</summary>
    public ConversationContext? Conversation { get; set; }
}

/// <summary>多轮对话上下文——分析完成后可继续追问</summary>
public sealed class ConversationContext
{
    /// <summary>OpenAI 兼容格式的消息历史（含 system/user/assistant 角色）</summary>
    public List<object> Messages { get; set; } = new();

    /// <summary>当前使用的系统提示词</summary>
    public string SystemPrompt { get; set; } = "";

    /// <summary>DeepSeek 专用：会话 ID</summary>
    public string? DeepSeekSessionId { get; set; }

    /// <summary>DeepSeek 专用：最后一条消息 ID（用于追问时作为 parent_message_id 续接同一段对话）</summary>
    public string? DeepSeekLastMessageId { get; set; }

    /// <summary>最后一次分析时使用的知识库文本（追问时复用）</summary>
    public string KnowledgeBaseText { get; set; } = "";

    /// <summary>最后一次分析时的玩家威胁文本（追问时复用）</summary>
    public string PlayerThreatText { get; set; } = "";
}

/// <summary>分析结果</summary>
public sealed class BattleAnalysisResult
{
    public bool Success { get; set; }
    public string Content { get; set; } = string.Empty;
    public string? Error { get; set; }
    public string ProviderName { get; set; } = string.Empty;
    public TimeSpan Elapsed { get; set; }

    /// <summary>DeepSeek 视觉引擎专用：本次分析所在的会话 ID（追问时复用，避免新开对话）。</summary>
    public string? DeepSeekSessionId { get; set; }

    /// <summary>DeepSeek 视觉引擎专用：本次分析返回的助手消息 ID（追问时作为 parent_message_id）。</summary>
    public string? DeepSeekLastMessageId { get; set; }
}
