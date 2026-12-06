using System;
using WoWSBattleAssistant.Models;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>调用强度：决定"发多少、发多勤"。</summary>
public enum AiCallIntensity
{
    /// <summary>精简：网页逆向通道用。短提示、少发、合并请求，避免限流。</summary>
    Lean,

    /// <summary>标准：官方 API 默认。</summary>
    Standard,

    /// <summary>全量：上下文大的模型用（1M/300K），可以塞完整对局数据与知识库。</summary>
    Rich,
}

/// <summary>
/// 「因材施教」的调用策略：不同通道用不同的发送密度与详细度。
///
/// 【为什么必须分开】
/// 网页逆向（DeepSeek 网页版）是**会话制 + 有风控**：每开一段对话都算一次，
/// 发得勤、发得长都会撞限流（实测出现过"47 行 data 只回 2 个字符"）。
/// 官方 API 是按 token 计费的无状态接口，既没有会话概念也没有网页风控，
/// 所以可以放心把实时数据、知识库、历史都塞进去，也可以问得更频繁。
///
/// 【策略怎么落地】
///   · <see cref="LiveDataMaxChars"/>：实时数据文本截断长度（Lean 只留最关键的几百字）
///   · <see cref="SpotGapMultiplier"/>：点亮决策最小间隔的倍数（Lean 拉长到 3 倍）
///   · <see cref="IncludeKnowledgeBase"/>：是否附带战舰参数知识库（Lean 关掉，省 token 也省时间）
/// </summary>
public static class AiCallPolicy
{
    /// <summary>网页逆向通道（会话制 + 风控）——只有它需要 Lean。</summary>
    public static bool IsWebReverse(AiProvider provider) => provider == AiProvider.DeepSeek;

    public static AiCallIntensity For(AiProvider provider, AppSettings settings)
    {
        if (IsWebReverse(provider)) return AiCallIntensity.Lean;
        // 官方 API：上下文窗口大的模型给 Rich，其余 Standard
        var model = provider switch
        {
            AiProvider.DeepSeekApi => settings.DeepSeekApiModel,
            AiProvider.CustomOpenAi => settings.CustomModel,
            _ => "",
        } ?? "";
        if (model.Contains("1m", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("300k", StringComparison.OrdinalIgnoreCase) ||
            model.Contains("long", StringComparison.OrdinalIgnoreCase))
            return AiCallIntensity.Rich;
        return AiCallIntensity.Standard;
    }

    /// <summary>实时数据文本最多保留多少字符（超出截断，附一行提示）。</summary>
    public static int LiveDataMaxChars(AiCallIntensity intensity) => intensity switch
    {
        AiCallIntensity.Lean => 1400,
        AiCallIntensity.Rich => 12000,
        _ => 5000,
    };

    /// <summary>点亮决策的最小间隔倍数（Lean 把用户设置值放大 3 倍，避免连发触发限流）。</summary>
    public static double SpotGapMultiplier(AiCallIntensity intensity) => intensity switch
    {
        AiCallIntensity.Lean => 3.0,
        AiCallIntensity.Rich => 1.0,
        _ => 1.0,
    };

    /// <summary>是否附带战舰参数知识库（Lean 关掉）。</summary>
    public static bool IncludeKnowledgeBase(AiCallIntensity intensity) => intensity != AiCallIntensity.Lean;

    /// <summary>按策略截断文本（保留头部，尾部加一行说明）。</summary>
    public static string Trim(string text, AiCallIntensity intensity)
    {
        if (string.IsNullOrEmpty(text)) return text;
        int max = LiveDataMaxChars(intensity);
        if (text.Length <= max) return text;
        return text[..max] + $"\n…（已按 {intensity} 策略截断，共 {text.Length} 字）";
    }
}
