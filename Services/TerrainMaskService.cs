using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 陆地掩码查询（跨山射击的第一级判定：弹道平面是否穿过岛屿）。
///
/// 【数据从哪来】
/// 游戏地图包里的高度场（`spaces/&lt;map&gt;/terrain.bin`）已确认存在，但 2D 排布尚未解出；
/// 而小地图底图（`Tools/_research_minimap/out/*.png`）的 **alpha 通道就是陆地掩码**
/// （水面 alpha=0、陆地 alpha=255，过渡像素仅 0.57%，坐标残差 0）。
/// `Tools/extract_terrain_masks.py` 把它压成 256×256 位图（每张 8KB，57 张共约 460KB），
/// 这里只做"归一化坐标 → 位查询"，不依赖任何截图。
///
/// 【坐标约定】与 <see cref="MinimapTransform"/> 一致：
///   nx = x/size + 0.5，ny = 0.5 - z/size（size 来自 map_sizes.json）。
/// 所以既能喂 mapPosition（本来就是 0~1），也能喂标定后的世界坐标。
///
/// 【为什么不用高度】
/// 掩码只有"是岛/不是岛"，没有高度。判定分两级：本服务答"会不会撞岛"，
/// 高度比较交给 <see cref="CrossMountainAdvisor"/>（弹道顶点 vs 可调岛高阈值）。
/// </summary>
public static class TerrainMaskService
{
    private const int DefaultGrid = 256;

    private sealed class Mask
    {
        public int Grid = DefaultGrid;
        public byte[] Bits = Array.Empty<byte>();
        public double SpaceSize;          // map_sizes.json 的 space_size（世界单位，1000 ≈ 10km）
        public int Stride => (Grid + 7) / 8;
    }

    private static readonly Dictionary<string, Mask?> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<(string Key, double Size, int Grid)> Index = new();
    private static bool _loaded;
    private static readonly object Gate = new();

    /// <summary>索引是否已加载（UI 用来显示"地形数据可用/缺失"）。</summary>
    public static bool IsAvailable
    {
        get { EnsureLoaded(); return Index.Count > 0; }
    }

    /// <summary>已导出的地图数量（排障页显示）。</summary>
    public static int MapCount
    {
        get { EnsureLoaded(); return Index.Count; }
    }

    public static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                var indexPath = FindIndex();
                if (indexPath == null)
                {
                    AppLog.Warn("陆地掩码索引缺失（先跑 Tools/extract_terrain_masks.py）");
                    return;
                }
                using var doc = JsonDocument.Parse(File.ReadAllText(indexPath));
                foreach (var e in doc.RootElement.EnumerateArray())
                {
                    var key = e.TryGetProperty("key", out var k) ? k.GetString() : null;
                    if (string.IsNullOrWhiteSpace(key)) continue;
                    double size = e.TryGetProperty("size", out var s) && s.TryGetDouble(out var sv) ? sv : 0;
                    int grid = e.TryGetProperty("grid", out var g) && g.TryGetInt32(out var gv) ? gv : DefaultGrid;
                    Index.Add((key!, size, grid));
                }
                AppLog.Info($"陆地掩码已加载：{Index.Count} 张图（{Path.GetDirectoryName(indexPath)}）");
            }
            catch (Exception ex)
            {
                AppLog.Warn("加载陆地掩码索引失败: " + ex.Message);
            }
        }
    }

    private static string? FindIndex()
    {
        foreach (var c in Candidates())
        {
            try { if (File.Exists(c)) return c; } catch { }
        }
        return null;
    }

    private static IEnumerable<string> Candidates()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Tools", "terrain_masks", "index.json");
        yield return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "Tools", "terrain_masks", "index.json"));
        yield return Path.Combine(Directory.GetCurrentDirectory(), "Tools", "terrain_masks", "index.json");
    }

    /// <summary>按地图名取掩码；找不到返回 null（调用方按"无数据"降级）。</summary>
    private static Mask? Get(string? mapName)
    {
        EnsureLoaded();
        if (Index.Count == 0) return null;
        var norm = Normalize(mapName);
        if (norm.Length == 0) return null;

        foreach (var (key, size, grid) in Index)
        {
            var kn = Normalize(key);
            if (kn == norm || kn.EndsWith("_" + norm, StringComparison.OrdinalIgnoreCase)
                || norm.EndsWith("_" + kn, StringComparison.OrdinalIgnoreCase))
            {
                if (Cache.TryGetValue(key, out var cached)) return cached;
                var m = Load(key, size, grid);
                Cache[key] = m;
                return m;
            }
        }
        return null;
    }

    private static Mask? Load(string key, double size, int grid)
    {
        try
        {
            var dir = Path.GetDirectoryName(FindIndex()!)!;
            var bin = Path.Combine(dir, key + ".bin");
            if (!File.Exists(bin)) return null;
            var bits = File.ReadAllBytes(bin);
            if (bits.Length < (grid * grid + 7) / 8) return null;
            return new Mask { Grid = grid, Bits = bits, SpaceSize = size };
        }
        catch (Exception ex)
        {
            AppLog.Warn($"读取陆地掩码失败 {key}: {ex.Message}");
            return null;
        }
    }

    /// <summary>去掉前导数字与前缀差异（"06_Atoll" == "s06_Atoll" == "Atoll"）。</summary>
    private static string Normalize(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var s = name.Trim().ToLowerInvariant();
        s = s.Replace('\\', '/');
        int slash = s.LastIndexOf('/');
        if (slash >= 0) s = s[(slash + 1)..];
        int us = s.IndexOf("__", StringComparison.Ordinal);
        if (us > 0) s = s[..us];
        // 去掉前导 "s06_" / "06_" 这类序号（只去一次，避免把正常名字削掉）
        int i = 0;
        while (i < s.Length && (char.IsDigit(s[i]) || s[i] == '_')) i++;
        if (i > 0 && i < s.Length) s = s[i..];
        if (s.StartsWith("s") && s.Length > 1 && char.IsDigit(s[1]))
        {
            int j = 1;
            while (j < s.Length && (char.IsDigit(s[j]) || s[j] == '_')) j++;
            if (j < s.Length) s = s[j..];
        }
        return s;
    }

    /// <summary>
    /// 地图边长（米）。取 map_sizes 的 space_size × 10（1 世界单位 = 10 米，与
    /// <see cref="ProbeDataMonitor.MetersPerUnit"/> 同源）。查不到返回 0。
    /// </summary>
    public static double GetSpaceSizeMeters(string? mapName)
    {
        var m = Get(mapName);
        return m == null || m.SpaceSize <= 0 ? 0 : m.SpaceSize * 10.0;
    }

    /// <summary>
    /// 归一化坐标处是否为陆地。返回 null = 无该图数据（不是"海"）。
    /// </summary>
    public static bool? IsLand(string? mapName, double nx, double ny)
    {
        var m = Get(mapName);
        if (m == null) return null;
        if (nx < 0 || nx > 1 || ny < 0 || ny > 1) return false;   // 图外一律当海
        int x = (int)Math.Clamp(nx * m.Grid, 0, m.Grid - 1);
        int y = (int)Math.Clamp(ny * m.Grid, 0, m.Grid - 1);
        int bit = m.Bits[y * m.Stride + (x >> 3)];
        return ((bit >> (7 - (x & 7))) & 1) != 0;
    }

    /// <summary>
    /// 沿两点之间的直线采样，返回"穿过几段陆地"以及陆地总长度（米）。
    ///
    /// stepMeters 只用来决定采样密度：掩码本身 256 边（12km 图约 47m/px），
    /// 采样过密没有额外信息，过疏会漏掉窄岛，默认 40m 与像素尺度匹配。
    /// </summary>
    public static (int Spans, double LandMeters, bool HasData) SampleLine(
        string? mapName, double nx1, double ny1, double nx2, double ny2,
        double distanceMeters, double stepMeters = 40)
    {
        var m = Get(mapName);
        if (m == null) return (0, 0, false);
        if (distanceMeters <= 0) return (0, 0, true);

        int steps = (int)Math.Clamp(distanceMeters / Math.Max(stepMeters, 10), 8, 400);
        bool prev = false;
        int spans = 0;
        int landSteps = 0;
        for (int i = 0; i <= steps; i++)
        {
            double t = (double)i / steps;
            double nx = nx1 + (nx2 - nx1) * t;
            double ny = ny1 + (ny2 - ny1) * t;
            bool land = IsLand(mapName, nx, ny) == true;
            if (land)
            {
                landSteps++;
                if (!prev) spans++;
            }
            prev = land;
        }
        double metersPerStep = distanceMeters / steps;
        return (spans, landSteps * metersPerStep, true);
    }
}
