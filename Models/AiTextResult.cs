using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace WoWSBattleAssistant.Models;

/// <summary>
/// 一次纯文本 AI 补全的结果（不带图、不带会话历史语义）。
///
/// 【为什么单独开一个方法，而不是复用 AnalyzeAsync】
/// AnalyzeAsync 是"完整战局分析"，里面塞了知识库、实时数据、小地图截图、
/// 四段式输出格式等一大堆东西。点亮决策、工具调用、制裁判定这些场景需要的
/// 是"一句提示词 → 一段纯文本"，硬套 AnalyzeAsync 会：
///   · 每次都触发知识库查询和截图编码（慢、浪费）
///   · 被四段式输出格式污染，模型不肯按我们要的 JSON 来
/// 所以单独开一条"轻量纯文本"通道。
/// </summary>
public sealed class AiTextResult
{
    /// <summary>是否成功。</summary>
    public bool Success { get; set; }

    /// <summary>模型返回的正文。</summary>
    public string Content { get; set; } = "";

    /// <summary>失败原因。</summary>
    public string? Error { get; set; }

    /// <summary>耗时。</summary>
    public TimeSpan Elapsed { get; set; }

    /// <summary>后端名称。</summary>
    public string ProviderName { get; set; } = "";

    /// <summary>DeepSeek 专用：本次会话 ID（供后续复用，避免每次新开会话）。</summary>
    public string? SessionId { get; set; }
}
