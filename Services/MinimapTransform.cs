using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using WoWSBattleAssistant.Models;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 世界坐标 ↔ 小地图屏幕像素的换算。
///
/// 【坐标约定（与游戏小地图一致）】
///   - 地图中心为 (0,0)；
///   - x 向东为正，z 向北为正（上=北）；
///   - 屏幕坐标 x 向右为正、y 向下为正，所以 z 变大时屏幕 y 变小。
///
/// 【单位说明】
/// 回放里的坐标是"世界单位"（1 单位 = 10 米，见 LiveReplayMonitor.K_METERS），
/// 而 map_sizes.json 的 space_size 也是同一套世界单位，因此这里**不做米制换算**；
/// 只有需要向玩家显示"多少公里"时才乘 K_METERS / 1000。
/// （旧注释写 8.15 是错的：那个值来自 speed 差分被噪声压低的旧标定，已统一修正为 10.0。
///   与 mapPosition 的官方公式 mapX = 0.5 + worldX/(border_km*100) 完全一致。）
///
/// 【地图尺寸表】
/// 运行时从程序目录的 Tools\_gamedata\data\map_sizes.json 读取；开发期回退到工程根目录。
/// 只缓存一次，文件不存在/解析失败时用默认值，绝不因为缺表而抛异常影响 overlay。
/// </summary>
public static class MinimapTransform
{
    /// <summary>查不到地图时的默认世界边长（世界单位）。取常见地图 1200 附近，只用于兜底。</summary>
    public const double DefaultSpaceSize = 1200.0;

    /// <summary>小地图是 10×10 网格（列 1-10，行 A-J）。</summary>
    private const int GridCells = 10;

    private static readonly object _loadLock = new();
    private static Dictionary<string, double>? _mapSizes;
    private static bool _loadAttempted;

    /// <summary>成功加载的地图尺寸表路径（排障用；失败为 null）。</summary>
    public static string? LoadedFrom { get; private set; }

    private static readonly Regex GridColRow = new(
        @"^\s*(\d{1,2})\s*([A-Za-z])\s*$", RegexOptions.Compiled);
    private static readonly Regex GridRowCol = new(
        @"^\s*([A-Za-z])\s*(\d{1,2})\s*$", RegexOptions.Compiled);

    /// <summary>加载地图尺寸表（首次调用时读，之后缓存）。失败返回空表。</summary>
    public static void EnsureMapSizesLoaded()
    {
        lock (_loadLock)
        {
            if (_loadAttempted) return;
            _loadAttempted = true;

            foreach (var path in CandidatePaths())
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    using var doc = JsonDocument.Parse(File.ReadAllText(path));
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;

                    var parsed = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (prop.Value.ValueKind != JsonValueKind.Object) continue;
                        if (!prop.Value.TryGetProperty("space_size", out var sizeNode)) continue;

                        double size = 0;
                        if (sizeNode.ValueKind == JsonValueKind.Number)
                            size = sizeNode.GetDouble();
                        else if (sizeNode.ValueKind == JsonValueKind.String
                                 && double.TryParse(sizeNode.GetString(), NumberStyles.Any,
                                     CultureInfo.InvariantCulture, out var parsedSize))
                            size = parsedSize;

                        if (size > 0) parsed[prop.Name] = size;
                    }

                    if (parsed.Count == 0) continue;
                    _mapSizes = parsed;
                    LoadedFrom = path;
                    AppLog.Info($"地图尺寸表已加载：{parsed.Count} 张地图（{path}）");
                    return;
                }
                catch (Exception ex)
                {
                    // 单张表坏掉不应该让整个功能不可用，换下一个候选路径继续。
                    AppLog.Warn($"地图尺寸表读取失败({path}): {ex.Message}");
                }
            }

            _mapSizes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            AppLog.Warn("未找到地图尺寸表 map_sizes.json，小地图换算将使用默认边长");
        }
    }

    private static IEnumerable<string> CandidatePaths()
    {
        // 1) 发布后：程序目录 Tools\_gamedata\data\map_sizes.json
        yield return Path.Combine(AppContext.BaseDirectory, "Tools", "_gamedata", "data", "map_sizes.json");
        // 2) 开发期：bin\Debug\net10.0-windows 往上三级即工程根目录（与 ScenarioSpawnKnowledge 同一约定）
        yield return Path.Combine(AppContext.BaseDirectory, "..", "..", "..",
            "Tools", "_gamedata", "data", "map_sizes.json");
        // 3) 某些调试宿主会把当前目录设在工程根目录
        yield return Path.Combine(Directory.GetCurrentDirectory(),
            "Tools", "_gamedata", "data", "map_sizes.json");
    }

    /// <summary>按地图名取 space_size（世界单位边长）。找不到用 DefaultSpaceSize。</summary>
    public static double GetSpaceSize(string? mapName)
    {
        EnsureMapSizesLoaded();
        var sizes = _mapSizes;
        if (sizes == null || sizes.Count == 0) return DefaultSpaceSize;
        if (string.IsNullOrWhiteSpace(mapName)) return DefaultSpaceSize;

        var normalized = NormalizeMapName(mapName);
        if (normalized.Length == 0) return DefaultSpaceSize;

        // 1) 精确匹配（字典本身大小写不敏感）
        if (sizes.TryGetValue(normalized, out var exact)) return exact;
        if (sizes.TryGetValue(mapName.Trim(), out var rawExact)) return rawExact;

        // 2) 后缀匹配：调用方可能只拿到 "NA_fault_line" 或本地化名 "Fault Line"，
        //    而表键是 "17_NA_fault_line"。
        foreach (var kv in sizes)
        {
            if (kv.Key.EndsWith("_" + normalized, StringComparison.OrdinalIgnoreCase)
                || normalized.EndsWith("_" + kv.Key, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }

        // 3) 去掉前导序号后再比一次（"17_NA_fault_line" → "NA_fault_line"）
        var stripped = StripNumericPrefix(normalized);
        if (stripped.Length > 0)
        {
            foreach (var kv in sizes)
            {
                var keyStripped = StripNumericPrefix(kv.Key);
                if (string.Equals(keyStripped, stripped, StringComparison.OrdinalIgnoreCase)
                    || keyStripped.EndsWith("_" + stripped, StringComparison.OrdinalIgnoreCase)
                    || stripped.EndsWith("_" + keyStripped, StringComparison.OrdinalIgnoreCase))
                    return kv.Value;
            }
        }

        return DefaultSpaceSize;
    }

    /// <summary>
    /// 世界坐标 → 屏幕像素。
    /// 世界坐标约定：地图中心为 (0,0)，x 向东为正，z 向北为正（与游戏小地图一致，上=北）。
    /// </summary>
    public static Point WorldToScreen(double worldX, double worldZ,
        string? mapName, Rect minimapScreenRect)
    {
        if (minimapScreenRect.Width <= 0 || minimapScreenRect.Height <= 0)
            return minimapScreenRect.Location;

        double size = GetSpaceSize(mapName);
        if (size <= 0) size = DefaultSpaceSize;

        // 先把 [-size/2, +size/2] 归一化到 [0,1]，再映射到屏幕矩形。
        // z 向上为北，屏幕 y 向下，所以纵向要翻转。
        double nx = worldX / size + 0.5;
        double ny = 0.5 - worldZ / size;

        return new Point(
            minimapScreenRect.X + nx * minimapScreenRect.Width,
            minimapScreenRect.Y + ny * minimapScreenRect.Height);
    }

    /// <summary>屏幕像素 → 世界坐标（反向，调试用）。</summary>
    public static (double WorldX, double WorldZ) ScreenToWorld(Point screen,
        string? mapName, Rect minimapScreenRect)
    {
        double size = GetSpaceSize(mapName);
        if (size <= 0) size = DefaultSpaceSize;
        if (minimapScreenRect.Width <= 0 || minimapScreenRect.Height <= 0)
            return (0, 0);

        double nx = (screen.X - minimapScreenRect.X) / minimapScreenRect.Width;
        double ny = (screen.Y - minimapScreenRect.Y) / minimapScreenRect.Height;

        // WorldToScreen 的逆运算：nx = x/size+0.5，ny = 0.5-z/size
        return ((nx - 0.5) * size, (0.5 - ny) * size);
    }

    /// <summary>
    /// 把 "5E" 这类小地图格坐标转成该格中心的世界坐标
    /// （10x10 网格，列 1-10 从左到右，行 A-J 从上到下）。
    /// 同时容忍 "10J" 和 "E5" 两种写法、大小写与空格。
    /// </summary>
    public static (double WorldX, double WorldZ)? GridRefToWorld(string gridRef, string? mapName)
    {
        if (string.IsNullOrWhiteSpace(gridRef)) return null;

        string colText, rowText;
        var m = GridColRow.Match(gridRef);
        if (m.Success)
        {
            colText = m.Groups[1].Value;
            rowText = m.Groups[2].Value;
        }
        else
        {
            // 兼容 "E5" 这种行在前面的写法（有些玩家/表格会用）
            m = GridRowCol.Match(gridRef);
            if (!m.Success) return null;
            rowText = m.Groups[1].Value;
            colText = m.Groups[2].Value;
        }

        if (!int.TryParse(colText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var col)) return null;
        if (col < 1 || col > GridCells) return null;

        char rowChar = char.ToUpperInvariant(rowText[0]);
        int row = rowChar - 'A';
        if (row < 0 || row >= GridCells) return null;

        double size = GetSpaceSize(mapName);
        if (size <= 0) size = DefaultSpaceSize;
        double cell = size / GridCells;

        // 列 1 在最西侧，行 A 在最北侧；取格子中心而不是左上角。
        double worldX = (col - 0.5) * cell - size / 2;
        double worldZ = size / 2 - (row + 0.5) * cell;
        return (worldX, worldZ);
    }

    /// <summary>
    /// 把设置里保存的小地图区域换算成当前屏幕区域（游戏窗口可能被移动/缩放过）。
    /// 直接复用 MinimapCaptureService.ResolveRegion，保证和截图用的是同一套换算，
    /// 避免 overlay 标记与截图区域对不上。
    /// </summary>
    public static Rect ResolveMinimapRect(AppSettings settings)
    {
        var saved = settings.MinimapRegion;
        if (saved.IsEmpty || saved.Width <= 0) return saved;

        var hwnd = GameInputHelper.FindGameWindow();
        if (hwnd == IntPtr.Zero) return saved;

        var currentWindow = GameInputHelper.GetWindowScreenRect(hwnd);
        return MinimapCaptureService.ResolveRegion(saved, settings.MinimapAnchorWindow, currentWindow);
    }

    // ---- 地图名归一化 ----

    private static string NormalizeMapName(string mapName)
    {
        var s = mapName.Trim().Trim('"', '\'');
        // 调用方可能传文件名/路径（"17_NA_fault_line.png"）
        try { s = Path.GetFileNameWithoutExtension(s); }
        catch { /* 非法路径字符时按原字符串处理 */ }

        s = s.Replace(' ', '_').Trim('_');
        return s.ToLowerInvariant();
    }

    private static string StripNumericPrefix(string name)
    {
        int i = 0;
        while (i < name.Length && char.IsDigit(name[i])) i++;
        if (i > 0 && i < name.Length && name[i] == '_') i++;
        return name[i..];
    }
}
