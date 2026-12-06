using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>
/// 结构化输出 —— 让 AI「必须」返回可解析的结构化数据，而不是一段自然语言。
///
/// 【为什么不能只写"请输出 JSON"】
/// 那是软约束。模型可能输出"好的，以下是 JSON：```json {...}```"、可能漏字段、
/// 可能把 action 写成"不弹"/"silent"/"skip" 三种不同写法。
/// 软约束的失败模式是：解析失败 → 整条链路挂掉 → 用户看到"AI 坏了"。
///
/// 【本类的做法（三层保险）】
///  1) **抽取**：从模型的自然语言里把 JSON 抠出来（容忍代码块围栏、前后废话、
///     思考链残留、多个 JSON 块）。抽取失败比解析失败常见得多。
///  2) **校验**：按 <see cref="StructuredSchema"/> 逐字段核对类型/枚举/必填，
///     不符合就给出**具体的错误说明**（哪个字段、期望什么、实际什么）。
///  3) **纠偏重试**：把错误说明回灌给模型，让它自己改一次。
///     这是 DSH 的 "structured_output 工具校验失败 → 转成 isError 工具结果让模型同 turn 自纠"
///     同一思路的简化版（我们走网页版协议，拿不到 tools 字段，只能在 prompt 层做）。
///
/// 二次仍不合法 → 降级为 <see cref="StructuredResult.Fallback"/>，
/// 由调用方决定"是保守展示还是干脆不展示"。
/// </summary>
public sealed class StructuredSchema
{
    /// <summary>字段名。</summary>
    public string Name { get; init; } = "";

    /// <summary>字段类型（用于生成给模型看的 schema 文本 + 校验）。</summary>
    public StructuredFieldType Type { get; init; } = StructuredFieldType.String;

    /// <summary>是否必填。缺失的必填字段会让整次调用判为不合法。</summary>
    public bool Required { get; init; } = true;

    /// <summary>允许的取值集合（Type=Enum 时有效）。空表示不限制。</summary>
    public IReadOnlyList<string> Allowed { get; init; } = Array.Empty<string>();

    /// <summary>字段含义说明（写进 prompt，帮助模型理解语义）。</summary>
    public string Description { get; init; } = "";

    /// <summary>是否允许为空字符串。默认允许（"不需要弹"时正文就该是空）。</summary>
    public bool AllowEmpty { get; init; } = true;
}

/// <summary>结构化字段类型。</summary>
public enum StructuredFieldType
{
    String,
    Number,
    Bool,
    /// <summary>对象（本项目当前只用于嵌套字典，校验时只确认是对象）。</summary>
    Object,
    /// <summary>字符串数组。</summary>
    StringArray,
}

/// <summary>结构化输出的一次调用结果。</summary>
public sealed class StructuredResult
{
    /// <summary>是否拿到了合法结构化数据。</summary>
    public bool Success { get; set; }

    /// <summary>解析出的字段（按 schema 的字段名）。</summary>
    public Dictionary<string, object?> Fields { get; set; } = new();

    /// <summary>模型的原始回复（排查用）。</summary>
    public string Raw { get; set; } = "";

    /// <summary>失败原因（Success=false 时有效）。</summary>
    public string Error { get; set; } = "";

    /// <summary>是否走了降级路径（模型两次都没给出合法结构）。</summary>
    public bool Degraded { get; set; }

    /// <summary>取字符串字段。</summary>
    public string GetString(string name) =>
        Fields.TryGetValue(name, out var v) ? (v?.ToString() ?? "") : "";

    /// <summary>取数值字段。</summary>
    public double GetNumber(string name) =>
        Fields.TryGetValue(name, out var v) && v != null &&
        double.TryParse(v.ToString(), out var d) ? d : 0;

    /// <summary>取布尔字段。兼容 "true"/"1"/"yes" 等写法。</summary>
    public bool GetBool(string name)
    {
        if (!Fields.TryGetValue(name, out var v) || v == null) return false;
        var s = v.ToString()!.Trim().ToLowerInvariant();
        return s is "true" or "1" or "yes" or "是" or "y";
    }

    /// <summary>取字符串数组字段。</summary>
    public IReadOnlyList<string> GetStringArray(string name)
    {
        if (!Fields.TryGetValue(name, out var v) || v is not JsonArray arr) return Array.Empty<string>();
        return arr.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList();
    }
}

/// <summary>
/// 结构化输出的执行器：抽取 → 校验 → 纠偏重试 → 降级。
/// </summary>
public static class StructuredOutput
{
    /// <summary>
    /// 从模型的自然语言回复里抽取第一个 JSON 对象。
    ///
    /// 现实里模型会犯这些错，所以都要兜住：
    ///   · 整段包在 ```json ... ``` 里
    ///   · JSON 前后有"好的，以下是判断结果："之类的废话
    ///   · 思考链（reasoning）残留在前面
    ///   · 前面有多个 JSON 块，取第一个能解析的
    /// </summary>
    public static bool TryExtractJson(string raw, out JsonObject? obj, out string? extractError)
    {
        obj = null;
        extractError = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            extractError = "回复为空";
            return false;
        }

        // 1) 直接尝试整体解析
        if (TryParseObject(raw, out obj)) return true;

        // 2) 逐个找 {...} 平衡括号块（考虑字符串里的转义引号与花括号）
        foreach (var candidate in ScanBalancedObjects(raw))
        {
            if (TryParseObject(candidate, out obj)) return true;
        }

        // 3) 去掉 Markdown 围栏后再试（有些模型围栏不闭合）
        var stripped = Regex.Replace(raw, "```[a-zA-Z]*", " ").Replace("```", " ");
        if (TryParseObject(stripped, out obj)) return true;
        foreach (var candidate in ScanBalancedObjects(stripped))
        {
            if (TryParseObject(candidate, out obj)) return true;
        }

        extractError = "回复中找不到可解析的 JSON 对象";
        return false;
    }

    private static bool TryParseObject(string s, out JsonObject? obj)
    {
        obj = null;
        var t = s.Trim();
        if (t.Length == 0) return false;
        // 去掉首尾可能带的分号
        t = t.TrimEnd(';').Trim();
        if (!t.StartsWith("{") || !t.EndsWith("}")) return false;
        try
        {
            if (JsonNode.Parse(t) is JsonObject o) { obj = o; return true; }
        }
        catch { /* 解析失败继续找下一段 */ }
        return false;
    }

    /// <summary>扫描文本里所有括号平衡的 {...} 片段（按出现顺序）。</summary>
    private static IEnumerable<string> ScanBalancedObjects(string text)
    {
        var results = new List<string>();
        int depth = 0, start = -1;
        bool inStr = false, esc = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (inStr)
            {
                if (esc) esc = false;
                else if (c == '\\') esc = true;
                else if (c == '"') inStr = false;
                continue;
            }
            if (c == '"') { inStr = true; continue; }
            if (c == '{')
            {
                if (depth == 0) start = i;
                depth++;
            }
            else if (c == '}')
            {
                if (depth > 0)
                {
                    depth--;
                    if (depth == 0 && start >= 0)
                    {
                        results.Add(text[start..(i + 1)]);
                        start = -1;
                    }
                }
            }
        }
        return results;
    }

    /// <summary>
    /// 按 schema 校验解析结果。返回所有错误（空列表 = 合法）。
    /// 错误信息要**具体到字段**，这样回灌给模型时它知道该改什么。
    /// </summary>
    public static List<string> Validate(JsonObject obj, IReadOnlyList<StructuredSchema> schema)
    {
        var errors = new List<string>();
        foreach (var f in schema)
        {
            var has = obj.TryGetPropertyValue(f.Name, out var v) && v != null;
            if (!has)
            {
                if (f.Required) errors.Add($"缺少必填字段 \"{f.Name}\"");
                continue;
            }

            switch (f.Type)
            {
                case StructuredFieldType.String:
                    var sv = v!.GetValue<string>();
                    if (!f.AllowEmpty && string.IsNullOrWhiteSpace(sv))
                        errors.Add($"字段 \"{f.Name}\" 不允许为空");
                    if (f.Allowed.Count > 0 &&
                        !f.Allowed.Any(a => string.Equals(a, sv.Trim(), StringComparison.OrdinalIgnoreCase)))
                        errors.Add($"字段 \"{f.Name}\" 的值 \"{sv}\" 不在允许集合 [{string.Join(", ", f.Allowed)}] 中");
                    break;

                case StructuredFieldType.Number:
                    if (!double.TryParse(v!.ToString(), out _))
                        errors.Add($"字段 \"{f.Name}\" 必须是数字，实际是 \"{v}\"");
                    break;

                case StructuredFieldType.Bool:
                    var bs = v!.ToString()!.Trim().ToLowerInvariant();
                    if (bs is not ("true" or "false" or "0" or "1" or "yes" or "no" or "是" or "否"))
                        errors.Add($"字段 \"{f.Name}\" 必须是布尔值，实际是 \"{v}\"");
                    break;

                case StructuredFieldType.Object:
                    if (v is not JsonObject)
                        errors.Add($"字段 \"{f.Name}\" 必须是对象");
                    break;

                case StructuredFieldType.StringArray:
                    if (v is not JsonArray arr)
                        errors.Add($"字段 \"{f.Name}\" 必须是数组");
                    else if (arr.Any(x => x is null))
                        errors.Add($"字段 \"{f.Name}\" 的数组元素不能为 null");
                    break;
            }
        }
        return errors;
    }

    /// <summary>把 schema 转成写进 prompt 的说明文本。</summary>
    public static string DescribeSchema(IReadOnlyList<StructuredSchema> schema)
    {
        var sb = new StringBuilder();
        sb.AppendLine("严格输出一个 JSON 对象，不要任何额外文字、不要 Markdown 代码块标记。JSON 结构如下：");
        sb.AppendLine("{");
        foreach (var f in schema)
        {
            var type = f.Type switch
            {
                StructuredFieldType.String => "string",
                StructuredFieldType.Number => "number",
                StructuredFieldType.Bool => "boolean",
                StructuredFieldType.Object => "object",
                StructuredFieldType.StringArray => "string[]",
                _ => "string",
            };
            var req = f.Required ? "必填" : "可选";
            sb.AppendLine($"  \"{f.Name}\": {type},   // {req}{(f.Allowed.Count > 0 ? "，取值只能为：" + string.Join(" / ", f.Allowed) : "")}{(f.Description.Length > 0 ? "；" + f.Description : "")}");
        }
        sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>
    /// 把校验错误转成给模型的纠偏指令。
    /// 关键：**只说错在哪、说清期望**，不重新描述整个任务——否则模型会重写一遍。
    /// </summary>
    public static string BuildCorrectionPrompt(IReadOnlyList<string> errors)
    {
        var sb = new StringBuilder();
        sb.AppendLine("你上一次的回复不符合格式要求。请**只重新输出那个 JSON 对象**，不要任何解释文字。");
        sb.AppendLine("以下是具体问题：");
        foreach (var e in errors) sb.AppendLine("- " + e);
        return sb.ToString();
    }
}
