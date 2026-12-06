using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>
/// 把探针数据画成一张“干净的战术小地图”，给智驾会话当附件。
///
/// 为什么不用游戏小地图截图：
///   · 截图会带 UI 遮挡/缩放/颜色干扰，模型还要做 OCR；
///   · 探针已经有精确的归一化坐标、血量、朝向，直接画更准；
///   · 地形掩码是现成的，画出来比截图更容易判断岛屿/水道。
///
/// 注意：WPF DrawingVisual 必须在 STA/UI 线程调用；调用方用 Dispatcher 包一层。
/// </summary>
public static class TacticalMapRenderer
{
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, BitmapSource> BaseCache = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Brush WaterBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x0B, 0x1A, 0x2A)));
    private static readonly Brush LandBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x3A, 0x45, 0x52)));
    private static readonly Brush OwnBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x3D, 0xDC, 0x97)));
    private static readonly Brush AllyBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x4D, 0xA3, 0xFF)));
    private static readonly Brush EnemyBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xFF, 0x5C, 0x5C)));
    private static readonly Brush UnknownBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xC9, 0xA2, 0x4A)));
    private static readonly Brush TextBrush = Frozen(new SolidColorBrush(Color.FromRgb(0xF2, 0xF5, 0xFA)));
    private static readonly Brush MutedBrush = Frozen(new SolidColorBrush(Color.FromRgb(0x9A, 0xA8, 0xBA)));
    private static readonly Pen OwnPen = Frozen(new Pen(Brushes.White, 1.6));
    private static readonly Pen EnemyPen = Frozen(new Pen(EnemyBrush, 1.4));
    private static readonly Pen AllyPen = Frozen(new Pen(AllyBrush, 1.4));
    private static readonly Pen UnknownPen = Frozen(new Pen(UnknownBrush, 1.2));

    /// <summary>渲染 PNG；失败返回 null（调用方继续用结构化快照，不阻塞决策）。</summary>
    public static byte[]? RenderPng(ProbeDataMonitor probe, string? mapName, int size = 1024)
    {
        try
        {
            var bmp = RenderBitmap(probe, mapName, size);
            if (bmp == null) return null;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch (Exception ex)
        {
            AppLog.Warn("战术地图渲染失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>渲染为 BitmapSource；必须在 UI/STA 线程调用。</summary>
    public static BitmapSource? RenderBitmap(ProbeDataMonitor probe, string? mapName, int size = 1024)
    {
        try
        {
            size = Math.Clamp(size, 256, 2048);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var baseMap = GetBaseMap(mapName, size);
                dc.DrawImage(baseMap, new Rect(0, 0, size, size));

                DrawShips(dc, probe, mapName, size);
                DrawHeader(dc, probe, mapName, size);
            }

            var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();
            return rtb;
        }
        catch (Exception ex)
        {
            AppLog.Warn("战术地图绘制失败: " + ex.Message);
            return null;
        }
    }

    private static BitmapSource GetBaseMap(string? mapName, int size)
    {
        var key = (mapName ?? "(none)") + "|" + size;
        lock (CacheGate)
        {
            if (BaseCache.TryGetValue(key, out var cached)) return cached;
        }

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(WaterBrush, null, new Rect(0, 0, size, size));

            // 128×128 个 8px 块：比 256×256 快 4 倍，对航路规划足够。
            const int grid = 128;
            double cell = size / (double)grid;
            bool hasTerrain = TerrainMaskService.IsAvailable;
            for (int y = 0; y < grid; y++)
            {
                for (int x = 0; x < grid; x++)
                {
                    bool? land = hasTerrain
                        ? TerrainMaskService.IsLand(mapName, (x + 0.5) / grid, (y + 0.5) / grid)
                        : null;
                    if (land == true)
                        dc.DrawRectangle(LandBrush, null,
                            new Rect(x * cell, y * cell, cell + 0.6, cell + 0.6));
                }
            }

            if (!hasTerrain)
            {
                var text = Text("无地形掩码：只显示船位，不要判断岛屿", 18, MutedBrush);
                dc.DrawText(text, new Point(16, size - 40));
            }
        }

        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        rtb.Freeze();

        lock (CacheGate)
        {
            // 只缓存最近几张图，避免 57 张 1024×1024 把内存吃满。
            if (BaseCache.Count >= 6) BaseCache.Clear();
            BaseCache[key] = rtb;
        }
        return rtb;
    }

    private static void DrawShips(DrawingContext dc, ProbeDataMonitor probe, string? mapName, int size)
    {
        var me = probe.Me;
        var enemyIds = new HashSet<long>(probe.EnemyShips.Select(s => s.VehicleId));
        var myTeam = me?.TeamIdNullable;

        foreach (var s in probe.Ships)
        {
            if (!s.IsAlive) continue;
            var p = ToPixel(s, mapName, size);
            if (p == null) continue;

            bool isOwn = s.IsOwn;
            bool isEnemy = enemyIds.Contains(s.VehicleId);
            bool isAlly = !isOwn && !isEnemy && myTeam.HasValue && s.TeamIdNullable == myTeam;

            var brush = isOwn ? OwnBrush : isEnemy ? EnemyBrush : isAlly ? AllyBrush : UnknownBrush;
            var pen = isOwn ? OwnPen : isEnemy ? EnemyPen : isAlly ? AllyPen : UnknownPen;
            double r = isOwn ? 7 : 5;

            // 未点亮的敌舰画空心，表示“最后已知位置”，不要让模型误以为实时可见。
            var fill = (isEnemy && s.Visible != true) ? null : brush;
            dc.DrawEllipse(fill, pen, p.Value, r, r);

            if (s.HeadingDeg is double hdg && double.IsFinite(hdg))
            {
                var rad = hdg * Math.PI / 180.0;
                var dx = Math.Sin(rad) * (isOwn ? 18 : 13);
                var dy = -Math.Cos(rad) * (isOwn ? 18 : 13);
                dc.DrawLine(pen, p.Value, new Point(p.Value.X + dx, p.Value.Y + dy));
            }
        }
    }

    private static void DrawHeader(DrawingContext dc, ProbeDataMonitor probe, string? mapName, int size)
    {
        var title = "战术地图 · " + (string.IsNullOrWhiteSpace(mapName) ? "未知地图" : mapName);
        dc.DrawText(Text(title, 22, TextBrush), new Point(16, 12));

        var me = probe.Me;
        var age = probe.LastUpdate == DateTime.MinValue
            ? 999
            : (DateTime.Now - probe.LastUpdate).TotalSeconds;
        var enemies = probe.EnemyShips.Count(s => s.IsAlive);
        var allies = probe.Ships.Count(s => s.IsAlive && !s.IsOwn && me != null
                                            && me.TeamIdNullable.HasValue
                                            && s.TeamIdNullable == me.TeamIdNullable);
        var sub = $"本舰 {(me?.MapX is double mx ? mx.ToString("0.00", CultureInfo.InvariantCulture) : "?")}" +
                  $"/{(me?.MapY is double my ? my.ToString("0.00", CultureInfo.InvariantCulture) : "?")}" +
                  $" · 敌 {enemies} · 友 {allies} · 数据 {age:0.0}s";
        dc.DrawText(Text(sub, 15, MutedBrush), new Point(16, 42));

        // 右下角标一个“北”箭头，避免模型把屏幕方向当罗盘方向。
        var cx = size - 42.0;
        var cy = size - 42.0;
        dc.DrawLine(new Pen(MutedBrush, 2), new Point(cx, cy + 16), new Point(cx, cy - 16));
        dc.DrawLine(new Pen(MutedBrush, 2), new Point(cx, cy - 16), new Point(cx - 6, cy - 6));
        dc.DrawLine(new Pen(MutedBrush, 2), new Point(cx, cy - 16), new Point(cx + 6, cy - 6));
        dc.DrawText(Text("N", 14, MutedBrush), new Point(cx - 5, cy + 20));
    }

    private static Point? ToPixel(ProbeDataMonitor.ProbeShip s, string? mapName, int size)
    {
        if (s.MapX is double mx && s.MapY is double my)
            return new Point(Math.Clamp(mx, 0, 1) * size, Math.Clamp(my, 0, 1) * size);

        if (s.WorldX is double wx && s.WorldZ is double wz)
        {
            var span = TerrainMaskService.GetSpaceSizeMeters(mapName);
            if (span <= 0) return null;
            var nx = 0.5 + (wx * ProbeDataMonitor.MetersPerUnit) / span;
            var ny = 0.5 - (wz * ProbeDataMonitor.MetersPerUnit) / span;
            if (nx < 0 || nx > 1 || ny < 0 || ny > 1) return null;
            return new Point(nx * size, ny * size);
        }

        return null;
    }

    private static FormattedText Text(string text, double size, Brush brush)
    {
        return new FormattedText(
            text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface("Microsoft YaHei UI"),
            size,
            brush,
            1.0);
    }

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        try { freezable.Freeze(); } catch { }
        return freezable;
    }
}
