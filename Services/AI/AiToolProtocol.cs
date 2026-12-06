using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>
/// "AI 按需取数"协议（需求 10.4 / 12 的最小落地）。
///
/// 【为什么要有这个】
/// 现在每次分析都把一大堆数据一次性塞给模型，导致：
///   · 提示词极长、贵、且模型注意力被稀释（用户实测"返回大段无用内容，只有最后一段 JSON 有用"）；
///   · 模型真正需要什么，我们并不知道。
///
/// DSH（桌面 Agent）的做法是：**给模型一个工具清单，它只输出 toolCalls，宿主执行后再回灌**。
/// 这里照搬这个思路，但刻意做成"零工具框架"：
///   · 不需要 function-calling 支持（GLM / Qwen / DeepSeek 网页版都能用）；
///   · 模型只要输出一个 JSON：{"toolCalls":[{"name":"get_enemies"}]}；
///   · 宿主执行 → 把结果作为下一轮上下文 → 最多再来一轮。
///
/// 【约定】
///   · 一次最多 3 个工具（防"全都要"把上下文撑爆）；
///   · 工具名不认识就忽略并在日志里记一笔；
///   · 模型也可以不调工具，直接回答——协议是"可选加速器"，不是强制流程。
///
/// 【2026-11-14 与 AiToolRegistry 协同】
/// 官方 API 已支持标准 function calling，新会话（PilotAiSession / AssistantAiSession）走
/// <see cref="AiToolRegistry"/> 的真工具调用；本类**类名与旧用途保留**（老通道、老提示词、
/// 老调用点还在用），但对外额外提供：
///   · <see cref="BuildToolDefs"/>：直接从新注册表取 AiToolDef，给 IAiChatTransport 用；
///   · <see cref="IsKnown"/>：判断工具名是否在「旧清单 ∪ 新注册表」里；
///   · <see cref="InvokeRegisteredToolAsync"/>：走新注册表的统一执行/校验入口。
/// 旧的 <see cref="Tools"/> 列表**不删**：OpenAiAgentRunner、ShellWindow 等仍在消费它。
/// </summary>
public static class AiToolProtocol
{
    /// <summary>一次响应里最多认几个工具调用。</summary>
    public const int MaxCalls = 3;

    /// <summary>工具清单（名称 → 说明）。只列**已经实现**的，绝不写"未来会有"。</summary>
    public static readonly (string Name, string Desc)[] Tools =
    {
        ("get_status", "我的状态：血量/存活/位置是否标定/是否在射程内"),
        ("get_enemies", "敌舰列表：舰名、等级、血量%、距离、航向、航速、是否点亮"),
        ("get_damage_sources", "谁在打我：按攻击者累计的伤害排行"),
        ("get_priority", "优先目标：本地加权打分（仇恨/距离/残血/威胁/航向/火力）"),
        ("get_cross_mountain", "跨山判定：对当前优先目标的弹道与陆地遮挡结论"),
        ("get_ship_info", "我方战舰参数（主炮/鱼雷/血量/机动/隐蔽，来自官方数据）"),
        ("get_ribbons", "本局绶带计数（收益分析的输入之一）"),
        ("get_economy", "本局收益估算：伤害/银币收入/支出/经验，以及刚才那一炮值多少"),
        ("get_sanction", "服务器制裁系数（0.1~3，1=正常）与三项偏差明细"),
    };

    /// <summary>
    /// 输出纪律：直接拼在用户提示词末尾。
    /// 用户实测"返回大段无用内容，真正被解析的只有最后一段 JSON"——
    /// 所以这里把"能省则省"写成硬约束，而不是礼貌建议。
    /// </summary>
    public static string OutputDiscipline =>
        """
        【输出纪律（硬性）】
        - 不要复述我给你的数据（血量/距离/舰名/战绩/知识库参数），我这边都有。
        - 不要罗列参数、不要写开场白与总结套话。
        - 每部分最多 2 句话；全文不超过 900 字。
        - 需要实时数据自己调工具（见下），不要靠猜，也不要要求我"提供更多信息"。
        """.TrimEnd() +
        "\n\n" + Catalog();

    /// <summary>拼进系统提示词的工具说明。</summary>
    public static string Catalog()
    {
        var sb = new StringBuilder();
        sb.AppendLine("【可用工具（按需取数，不要一次要全部）】");
        foreach (var (name, desc) in Tools) sb.AppendLine($"- {name}：{desc}");
        sb.AppendLine();
        sb.AppendLine("需要实时数据时，**只输出一行 JSON**，不要夹带其它文字：");
        sb.AppendLine("""{"toolCalls":[{"name":"get_enemies"}]}""");
        sb.AppendLine("宿主会把结果回灌给你，你再用一两句话给结论。一次最多 3 个工具。");
        sb.AppendLine("如果现有信息已经够回答，就不要调工具，直接给结论。");
        return sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 从新的工具注册表取官方 function calling 定义（智驾会话 forPilot=true，参谋会话 false）。
    /// 老通道继续用 <see cref="Catalog"/>，新通道用这个，两者共用同一张工具表。
    /// </summary>
    public static IReadOnlyList<AiToolDef> BuildToolDefs(bool forPilot, AiToolRegistry? registry = null)
        => (registry ?? AiToolRegistry.Shared).BuildToolDefs(forPilot);

    /// <summary>
    /// 注册表工具清单的文本版（给不能走原生 function calling 的通道/提示词兜底用）。
    /// P0-7: 见 docs\AI核心审查_20261114.md —— 这里和 <see cref="AiToolRegistry.BuildToolDefs"/> 同源，
    /// 执行器没接线时同样不会列写工具（模型不会去撞"只读模式"）。
    /// </summary>
    public static string RegistryCatalog(bool forPilot, AiToolRegistry? registry = null)
    {
        var sb = new StringBuilder();
        var defs = (registry ?? AiToolRegistry.Shared).BuildToolDefs(forPilot);
        if (defs.Count == 0) return "";
        sb.AppendLine("【官方 function calling 工具（宿主自动执行，不要用文本 JSON 描述）】");
        foreach (var def in defs)
            sb.AppendLine($"- {def.Name}：{def.Description}");
        return sb.ToString().TrimEnd();
    }

    /// <summary>工具名是否认识：旧清单 ∪ 新注册表（大小写不敏感）。</summary>
    public static bool IsKnown(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var normalized = name.Trim();
        return Tools.Any(t => string.Equals(t.Name, normalized, StringComparison.OrdinalIgnoreCase))
               || AiToolRegistry.Shared.Contains(normalized);
    }

    /// <summary>
    /// 走新注册表统一执行一次工具（参数校验 + 异常兜底都在注册表里）。
    /// 老通道想把文本 JSON 调用升级成真工具调用时，用这个当执行器。
    /// </summary>
    public static Task<string> InvokeRegisteredToolAsync(string name, string argumentsJson,
        CancellationToken ct = default)
        => AiToolRegistry.Shared.InvokeAsync(name, argumentsJson, ct);

    /// <summary>一条工具调用。</summary>
    public sealed record ToolCall(string Name);

    /// <summary>
    /// 从模型回复里解析 toolCalls。宽容处理：代码块、大小写、裸数组、`"tool"` 单值都认。
    /// 解析失败返回空列表（绝不抛）。
    /// </summary>
    public static IReadOnlyList<ToolCall> Parse(string? text)
    {
        var result = new List<ToolCall>();
        if (string.IsNullOrWhiteSpace(text)) return result;

        var payload = ExtractJson(text);
        if (payload == null) return result;

        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            Collect(doc.RootElement, result);
        }
        catch (JsonException)
        {
            return result;
        }

        return result
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .Take(MaxCalls)
            .ToList();
    }

    private static void Collect(JsonElement root, List<ToolCall> sink)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in root.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String) Add(item.GetString(), sink);
                else if (item.ValueKind == JsonValueKind.Object) FromObject(item, sink);
            }
            return;
        }

        if (root.ValueKind != JsonValueKind.Object) return;

        foreach (var prop in root.EnumerateObject())
        {
            if (prop.Name.Equals("toolCalls", StringComparison.OrdinalIgnoreCase) ||
                prop.Name.Equals("tools", StringComparison.OrdinalIgnoreCase) ||
                prop.Name.Equals("calls", StringComparison.OrdinalIgnoreCase))
            {
                Collect(prop.Value, sink);
                return;
            }
            if (prop.Name.Equals("tool", StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                Add(prop.Value.GetString(), sink);
                return;
            }
        }

        // 兼容 {"name":"get_enemies"} 这种单条
        FromObject(root, sink);
    }

    private static void FromObject(JsonElement obj, List<ToolCall> sink)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (p.Name.Equals("name", StringComparison.OrdinalIgnoreCase) &&
                p.Value.ValueKind == JsonValueKind.String)
            {
                Add(p.Value.GetString(), sink);
                return;
            }
        }
    }

    private static void Add(string? name, List<ToolCall> sink)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        var n = name.Trim().ToLowerInvariant();
        if (!Tools.Any(t => t.Name == n)) return;      // 不认识就忽略，不猜
        sink.Add(new ToolCall(n));
    }

    /// <summary>先找 ```json 代码块；没有再退化为"第一个 { 到最后一个 }"。</summary>
    private static string? ExtractJson(string text)
    {
        int f1 = text.IndexOf("```", StringComparison.Ordinal);
        if (f1 >= 0)
        {
            int bodyStart = text.IndexOf('\n', f1);
            int f2 = text.IndexOf("```", bodyStart + 1, StringComparison.Ordinal);
            if (bodyStart > 0 && f2 > bodyStart)
            {
                var body = text[(bodyStart + 1)..f2].Trim();
                if (body.StartsWith('{') || body.StartsWith('[')) return body;
            }
        }
        int start = text.IndexOf('{');
        int arr = text.IndexOf('[');
        if (start < 0 || (arr >= 0 && arr < start)) start = arr;
        if (start < 0) return null;
        int end = text.LastIndexOf('}');
        int endArr = text.LastIndexOf(']');
        if (endArr > end) end = endArr;
        return end > start ? text[start..(end + 1)] : null;
    }
}
