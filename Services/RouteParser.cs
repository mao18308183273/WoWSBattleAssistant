using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 从 AI 的自然语言回复里解析结构化走位路线。
///
/// 【约定格式】（靠 prompt 引导，这里只负责解析；解析器必须对模型的"自由发挥"宽容）
/// <code>
/// {"routes":[{"label":"开局走位","kind":0,"points":[[1200,-800],[800,-400],[0,0]]}],
///  "spawns":[{"label":"敌方主力","x":3000,"z":-2000,"enemy":true}]}
/// </code>
///
/// 【为什么全程不抛异常】
/// 这段代码跑在"AI 已经给出分析结果"的链路上，模型输出本来就不可靠：
/// 少括号、trailing comma、坐标写成字符串都很常见。解析失败的最坏结果应该是
/// "这次不画路线"，绝不能把主流程（气泡/语音/日志）带崩。
/// </summary>
public static class RouteParser
{
    /// <summary>匹配 ```json ... ``` 或 ``` ... ``` 代码块。</summary>
    private static readonly Regex JsonFence = new(
        @"```(?:json)?\s*(?<body>[\s\S]*?)```",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>从 AI 回复里抽 JSON 块并解析。解析失败返回空结果，不抛异常。</summary>
    public static (List<TacticalRoute> Routes,
                   List<(string Label, double X, double Z, bool IsEnemy)> Spawns) Parse(string? aiText)
    {
        var routes = new List<TacticalRoute>();
        var spawns = new List<(string Label, double X, double Z, bool IsEnemy)>();

        if (string.IsNullOrWhiteSpace(aiText)) return (routes, spawns);

        var payload = ExtractJson(aiText);
        if (payload == null) return (routes, spawns);

        try
        {
            using var doc = JsonDocument.Parse(payload, new JsonDocumentOptions
            {
                // 模型很爱在最后一行留逗号 / 塞 // 注释，这两项放开能救回不少输出
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (routes, spawns);

            // 有些模型会套一层 {"result": {...}} / {"data": {...}}，往下找一层真正的负载。
            if (!HasProp(root, "routes") && !HasProp(root, "spawns"))
            {
                foreach (var prop in root.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.Object &&
                        (HasProp(prop.Value, "routes") || HasProp(prop.Value, "spawns")))
                    {
                        root = prop.Value;
                        break;
                    }
                }
            }

            ParseRoutes(root, routes);
            ParseSpawns(root, spawns);
        }
        catch (JsonException ex)
        {
            AppLog.Debug($"路线 JSON 解析失败（本次不画）：{ex.Message}");
        }
        catch (Exception ex)
        {
            // 包括 InvalidOperationException、越界等；宁可少画一次，也不能打断分析流程。
            AppLog.Debug($"路线解析异常（本次不画）：{ex.Message}");
        }

        return (routes, spawns);
    }

    // ------------------------------------------------------------------ JSON 提取

    /// <summary>先找代码块；没有代码块再退化为"第一个 { 到最后一个 }"。</summary>
    private static string? ExtractJson(string text)
    {
        foreach (Match m in JsonFence.Matches(text))
        {
            var body = m.Groups["body"].Value.Trim();
            if (body.StartsWith('{')) return body;
        }

        // 模型经常在 JSON 前后加"以下是路线："这种话，直接按最外层花括号切。
        // 用 LastIndexOf 而不是配平括号：宁可在多余文本上失败，也不写一个半吊子解析器。
        int start = text.IndexOf('{');
        int end = text.LastIndexOf('}');
        if (start >= 0 && end > start) return text[start..(end + 1)];

        return null;
    }

    // ------------------------------------------------------------------ routes

    private static void ParseRoutes(JsonElement root, List<TacticalRoute> routes)
    {
        if (!TryProp(root, "routes", out var node) || node.ValueKind != JsonValueKind.Array)
            return;

        foreach (var item in node.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            var route = new TacticalRoute();

            if (TryProp(item, "label", out var labelNode) &&
                labelNode.ValueKind == JsonValueKind.String)
            {
                var label = labelNode.GetString();
                if (!string.IsNullOrWhiteSpace(label)) route.Label = label.Trim();
            }

            // kind 只是 UI 配色，不认识的数值按"建议路线"处理，不影响画线。
            if (TryProp(item, "kind", out var kindNode) && TryGetInt(kindNode, out var kind))
                route.Kind = kind is >= 0 and <= 2 ? kind : 0;

            if (!TryProp(item, "points", out var pointsNode) ||
                pointsNode.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var pointNode in pointsNode.EnumerateArray())
            {
                if (!TryReadPoint(pointNode, out var x, out var z)) continue;
                route.Points.Add((x, z));
            }

            // 一个点的"路线"没有意义（画不出方向），至少两个点才收。
            if (route.Points.Count >= 2) routes.Add(route);
        }
    }

    /// <summary>points 里的一项：支持 [x,z] 和 {"x":..,"z":..} 两种写法。</summary>
    private static bool TryReadPoint(JsonElement node, out double x, out double z)
    {
        x = 0;
        z = 0;

        if (node.ValueKind == JsonValueKind.Array)
        {
            if (node.GetArrayLength() < 2) return false;
            return TryGetDouble(node[0], out x) && TryGetDouble(node[1], out z);
        }

        if (node.ValueKind == JsonValueKind.Object)
        {
            if (!TryProp(node, "x", out var xn) || !TryGetDouble(xn, out x)) return false;
            if (!TryProp(node, "z", out var zn) || !TryGetDouble(zn, out z)) return false;
            return true;
        }

        return false;
    }

    // ------------------------------------------------------------------ spawns

    private static void ParseSpawns(
        JsonElement root, List<(string Label, double X, double Z, bool IsEnemy)> spawns)
    {
        if (!TryProp(root, "spawns", out var node) || node.ValueKind != JsonValueKind.Array)
            return;

        foreach (var item in node.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;

            if (!TryProp(item, "x", out var xn) || !TryGetDouble(xn, out var x)) continue;
            if (!TryProp(item, "z", out var zn) || !TryGetDouble(zn, out var z)) continue;

            var label = "出生点";
            if (TryProp(item, "label", out var labelNode) &&
                labelNode.ValueKind == JsonValueKind.String)
            {
                var text = labelNode.GetString();
                if (!string.IsNullOrWhiteSpace(text)) label = text.Trim();
            }

            // 缺 enemy 字段时按"敌方"处理：行动模式里 AI 出生点绝大多数是敌人，
            // 标红比标绿更安全（漏标友军只是少一个绿点，漏标敌军会让玩家误判方向）。
            bool isEnemy = true;
            if (TryProp(item, "enemy", out var enemyNode) && TryGetBool(enemyNode, out var parsed))
                isEnemy = parsed;

            spawns.Add((label, x, z, isEnemy));
        }
    }

    // ------------------------------------------------------------------ JSON 取值工具

    /// <summary>大小写不敏感的取属性：模型会把 "Points"/"Label"/"Enemy" 随便大写。</summary>
    private static bool TryProp(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;

        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static bool HasProp(JsonElement obj, string name) => TryProp(obj, name, out _);

    /// <summary>数字或"数字字符串"都接受（模型常把坐标写成 "1200"）。</summary>
    private static bool TryGetDouble(JsonElement node, out double value)
    {
        value = 0;
        bool ok;
        switch (node.ValueKind)
        {
            case JsonValueKind.Number:
                ok = node.TryGetDouble(out value);
                break;
            case JsonValueKind.String:
                ok = double.TryParse(node.GetString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out value);
                break;
            default:
                return false;
        }

        // NaN/Infinity 会让后续坐标换算与绘图抛异常，这里直接判为非法。
        return ok && !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private static bool TryGetInt(JsonElement node, out int value)
    {
        value = 0;
        if (node.ValueKind == JsonValueKind.Number) return node.TryGetInt32(out value);
        if (node.ValueKind == JsonValueKind.String)
            return int.TryParse(node.GetString(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out value);
        return false;
    }

    private static bool TryGetBool(JsonElement node, out bool value)
    {
        value = false;
        switch (node.ValueKind)
        {
            case JsonValueKind.True: value = true; return true;
            case JsonValueKind.False: value = false; return true;
            case JsonValueKind.Number:
                if (node.TryGetInt32(out var n)) { value = n != 0; return true; }
                return false;
            case JsonValueKind.String:
                var text = node.GetString()?.Trim();
                if (string.Equals(text, "true", StringComparison.OrdinalIgnoreCase) ||
                    text == "1" || text == "是")
                { value = true; return true; }
                if (string.Equals(text, "false", StringComparison.OrdinalIgnoreCase) ||
                    text == "0" || text == "否")
                { value = false; return true; }
                return false;
            default:
                return false;
        }
    }
}
