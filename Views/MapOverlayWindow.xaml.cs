using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace WoWSBattleAssistant.Views;

/// <summary>
/// 小地图走位路线叠加层：覆盖"小地图那一个矩形"，透明、置顶、点击穿透。
///
/// 【为什么只盖小地图，不做全屏】
/// WPF 的 AllowsTransparency 会让窗口走 DWM 的逐像素混合路径，窗口面积越大，
/// 每秒要合成的像素越多。全屏透明层在核显/多屏/高分辨率机器上实测会掉帧，
/// 甚至拖慢游戏本身；而这张图只需要浮在小地图上，区域通常不到屏幕的 1/6。
///
/// 【坐标系】
/// 所有公开 API 的坐标都是**屏幕物理像素**（与 GetWindowRect / Graphics.CopyFromScreen
/// 一致，因为小地图区域是框选出来的物理像素）。窗口自身的 Left/Top/Width/Height 是
/// WPF 逻辑像素（DIP），所以在 PlaceOn 里按当前 DPI 换算一次。
///
/// 【线程】本类所有方法都必须在创建它的 UI 线程调用（控制器负责 Dispatcher 派发）。
/// </summary>
public partial class MapOverlayWindow : Window
{
    // ---- Win32 扩展样式 ----
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    /// <summary>
    /// 已画内容的"重放脚本"。保存的是委托而不是 Shape，因为 DPI 变化后
    /// 同一批屏幕坐标要按新缩放重新换算成本地坐标；直接留着 Shape 会偏移、变糊。
    /// </summary>
    private readonly List<Action> _scene = new();

    /// <summary>最近一次请求的屏幕矩形（物理像素）。DPI 变化后据此重新定位。</summary>
    private Rect _screenRect = Rect.Empty;

    private double _dpiScaleX = 1.0;
    private double _dpiScaleY = 1.0;

    public MapOverlayWindow()
    {
        InitializeComponent();

        // 游戏多半在主屏，但玩家可能把游戏拖到缩放不同的副屏；一旦 DPI 变了，
        // 同一个物理矩形对应的 DIP 尺寸就变了，必须重新定位并按新缩放重画。
        DpiChanged += MapOverlayWindow_DpiChanged;
    }

    /// <summary>窗口句柄创建后立刻贴扩展样式（在 Loaded 之前，避免出现一帧能被点到的窗口）。</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        var hwnd = new WindowInteropHelper(this).Handle;
        var ex = GetWindowLong(hwnd, GWL_EXSTYLE);

        // 四个样式各司其职：
        //   LAYERED     —— 分层窗口，透明像素才真的透出游戏画面（AllowsTransparency 的底层依赖）；
        //   TRANSPARENT —— 鼠标命中穿透，点击直接落到游戏上，绝不会被这层截走；
        //   NOACTIVATE  —— 显示/点击都不激活自己，游戏不会因为叠加层而失去焦点；
        //   TOOLWINDOW  —— 不进 Alt+Tab、不进任务栏，玩家切换窗口时看不见它。
        SetWindowLong(hwnd, GWL_EXSTYLE,
            ex | WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);

        RefreshDpiScale();
    }

    // ==================================================================
    //  定位
    // ==================================================================

    /// <summary>把叠加层定位到指定屏幕矩形（物理像素 → WPF 逻辑像素需要按 DPI 换算）。</summary>
    public void PlaceOn(Rect screenRect)
    {
        // 空/零尺寸矩形直接忽略：Width=0 会被 WPF 当作 Auto，反而撑出一个怪窗口。
        if (screenRect.IsEmpty || screenRect.Width < 1 || screenRect.Height < 1)
            return;

        _screenRect = screenRect;

        // 每次都重新取缩放，不缓存：窗口可能刚被移到另一块缩放不同的显示器上。
        RefreshDpiScale();
        ApplyPlacement();
    }

    /// <summary>把物理矩形写进窗口的 DIP 属性。</summary>
    private void ApplyPlacement()
    {
        if (_screenRect.IsEmpty) return;

        Left = _screenRect.X / _dpiScaleX;
        Top = _screenRect.Y / _dpiScaleY;
        Width = Math.Max(1, _screenRect.Width / _dpiScaleX);
        Height = Math.Max(1, _screenRect.Height / _dpiScaleY);
    }

    /// <summary>取当前窗口的 DPI 缩放（物理像素 / DIP）。</summary>
    private void RefreshDpiScale()
    {
        var source = PresentationSource.FromVisual(this);
        if (source?.CompositionTarget != null)
        {
            // 和 RegionSelectorWindow 用同一套取法，保证框选与回显的换算一致。
            _dpiScaleX = source.CompositionTarget.TransformToDevice.M11;
            _dpiScaleY = source.CompositionTarget.TransformToDevice.M22;
        }
        else
        {
            // 还没建句柄（PlaceOn 可能在 Show 之前被调用）时，用 WPF 自己的 DPI 信息兜底。
            var dpi = VisualTreeHelper.GetDpi(this);
            _dpiScaleX = dpi.DpiScaleX;
            _dpiScaleY = dpi.DpiScaleY;
        }

        if (_dpiScaleX <= 0) _dpiScaleX = 1.0;
        if (_dpiScaleY <= 0) _dpiScaleY = 1.0;
    }

    private void MapOverlayWindow_DpiChanged(object sender, DpiChangedEventArgs e)
    {
        RefreshDpiScale();
        ApplyPlacement();
        ReplayScene();   // 缩放变了，旧的本地坐标全部失效，按新缩放重画
    }

    /// <summary>屏幕物理坐标 → 画布本地 DIP 坐标。</summary>
    private Point ToLocal(Point screen)
        => new((screen.X - _screenRect.X) / _dpiScaleX,
               (screen.Y - _screenRect.Y) / _dpiScaleY);

    // ==================================================================
    //  绘制 API
    // ==================================================================

    /// <summary>清空所有绘制内容。</summary>
    public void Clear()
    {
        _scene.Clear();
        DrawCanvas.Children.Clear();
    }

    /// <summary>画一条路线（折线 + 起点圆 + 终点箭头 + 途经点小圆）。points 是屏幕坐标。</summary>
    /// <param name="thickness">线宽，DIP（不是物理像素；WPF 会按 DPI 自动放大，视觉粗细稳定）。</param>
    public void DrawRoute(IReadOnlyList<Point> points,
                          Color color,
                          double thickness = 2.5,
                          bool dashed = false)
    {
        if (points == null || points.Count == 0) return;

        // 复制一份：调用方可能在后台线程复用/修改自己的列表。
        var snapshot = points.ToArray();
        Record(() => DrawRouteCore(snapshot, color, thickness, dashed));
    }

    private void DrawRouteCore(IReadOnlyList<Point> screenPoints,
                               Color color, double thickness, bool dashed)
    {
        var pts = screenPoints.Select(ToLocal).ToList();
        if (pts.Count == 0) return;

        var brush = FrozenBrush(color);

        if (pts.Count >= 2)
        {
            var polyline = new Polyline
            {
                Points = new PointCollection(pts),
                Stroke = brush,
                StrokeThickness = Math.Max(0.5, thickness),
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
            };
            if (dashed)
            {
                // 虚线：4DIP 实 / 3DIP 空。用 DashArray 而不是自己切段，线段连接处不会断裂。
                polyline.StrokeDashArray = new DoubleCollection(new[] { 4.0, 3.0 });
                polyline.StrokeDashCap = PenLineCap.Flat;
            }
            DrawCanvas.Children.Add(polyline);
        }

        // 起点实心圆（和途经点区分开，一眼能看出从哪出发）
        AddDot(pts[0], 4.0, brush);

        if (pts.Count >= 2)
        {
            // 中间点小圆：告诉玩家 AI 给的折线在哪拐弯
            for (int i = 1; i < pts.Count - 1; i++)
                AddDot(pts[i], 2.5, brush);

            AddArrowHead(pts[^2], pts[^1], brush);
        }
    }

    /// <summary>画一个带文字的标记点（如 "AI 出生点"、"优先目标"）。</summary>
    /// <param name="radius">圆点半径，DIP。传 0 表示只画文字（控制器用它给路线加标题）。</param>
    public void DrawMarker(Point at, string label, Color color,
                           double radius = 7, bool filled = true)
    {
        var safeLabel = label ?? string.Empty;
        Record(() => DrawMarkerCore(at, safeLabel, color, radius, filled));
    }

    private void DrawMarkerCore(Point at, string label, Color color, double radius, bool filled)
    {
        var local = ToLocal(at);
        var brush = FrozenBrush(color);

        if (radius > 0)
        {
            var circle = new Ellipse
            {
                Width = radius * 2,
                Height = radius * 2,
                Stroke = brush,
                StrokeThickness = 1.6,
                // 填充留透明度：完全实心会把小地图上的舰船/岛礁盖住，反而看不清。
                Fill = filled
                    ? FrozenBrush(Color.FromArgb(0xB4, color.R, color.G, color.B))
                    : Brushes.Transparent,
            };
            Canvas.SetLeft(circle, local.X - radius);
            Canvas.SetTop(circle, local.Y - radius);
            DrawCanvas.Children.Add(circle);
        }

        if (string.IsNullOrWhiteSpace(label)) return;

        var text = new TextBlock
        {
            Text = label,
            Foreground = brush,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            // 半透明黑底：地图底色可能是浅沙滩或深海水，纯文字容易糊在背景里。
            Background = FrozenBrush(Color.FromArgb(0x99, 0, 0, 0)),
            Padding = new Thickness(4, 1, 4, 1),
        };

        // 先量一次宽度决定放右边还是左边，避免贴近小地图右边缘时文字被裁掉。
        text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        double tx = local.X + radius + 6;
        double ty = local.Y - 9;
        double canvasWidth = DrawCanvas.ActualWidth > 0 ? DrawCanvas.ActualWidth : Width;
        if (canvasWidth > 0 && tx + text.DesiredSize.Width > canvasWidth)
            tx = local.X - radius - 6 - text.DesiredSize.Width;
        if (tx < 0) tx = 0;
        if (ty < 0) ty = 0;

        Canvas.SetLeft(text, tx);
        Canvas.SetTop(text, ty);
        DrawCanvas.Children.Add(text);
    }

    /// <summary>画一个圆圈区域（如敌方防空圈、烟幕范围）。</summary>
    /// <param name="radiusPx">半径，屏幕物理像素（和 center 同一套单位）。</param>
    public void DrawCircle(Point center, double radiusPx, Color color,
                           double thickness = 1.5, bool dashed = true)
    {
        if (radiusPx <= 0) return;
        Record(() => DrawCircleCore(center, radiusPx, color, thickness, dashed));
    }

    private void DrawCircleCore(Point center, double radiusPx, Color color,
                                double thickness, bool dashed)
    {
        var local = ToLocal(center);
        // radiusPx 是物理像素，画布单位是 DIP，这里必须除缩放，否则高 DPI 圈会小一圈。
        var radius = Math.Max(0.5, radiusPx / _dpiScaleX);

        var circle = new Ellipse
        {
            Width = radius * 2,
            Height = radius * 2,
            Stroke = FrozenBrush(color),
            StrokeThickness = Math.Max(0.5, thickness),
            Fill = Brushes.Transparent,
        };
        if (dashed)
            circle.StrokeDashArray = new DoubleCollection(new[] { 5.0, 3.0 });

        Canvas.SetLeft(circle, local.X - radius);
        Canvas.SetTop(circle, local.Y - radius);
        DrawCanvas.Children.Add(circle);
    }

    // ==================================================================
    //  内部辅助
    // ==================================================================

    /// <summary>记录一条"重放脚本"并立即执行。</summary>
    private void Record(Action draw)
    {
        // 还没定位过就画，坐标无从换算（窗口还是 100×100 的默认尺寸），直接忽略。
        if (_screenRect.IsEmpty) return;

        _scene.Add(draw);
        draw();
    }

    private void ReplayScene()
    {
        DrawCanvas.Children.Clear();
        foreach (var draw in _scene) draw();
    }

    private void AddDot(Point center, double radius, Brush brush)
    {
        var dot = new Ellipse
        {
            Width = radius * 2,
            Height = radius * 2,
            Fill = brush,
        };
        Canvas.SetLeft(dot, center.X - radius);
        Canvas.SetTop(dot, center.Y - radius);
        DrawCanvas.Children.Add(dot);
    }

    /// <summary>终点箭头：尖端落在折线终点，沿最后一段的方向摆正。</summary>
    private void AddArrowHead(Point from, Point to, Brush brush)
    {
        var angle = Math.Atan2(to.Y - from.Y, to.X - from.X);
        const double length = 13.0;   // DIP
        const double wing = 0.42;     // 半张角（弧度），约 24°，太尖/太钝都不好看

        var left = new Point(to.X - length * Math.Cos(angle - wing),
                             to.Y - length * Math.Sin(angle - wing));
        var right = new Point(to.X - length * Math.Cos(angle + wing),
                              to.Y - length * Math.Sin(angle + wing));

        var arrow = new Polygon
        {
            Points = new PointCollection { to, left, right },
            Fill = brush,
            Stroke = brush,
            StrokeThickness = 1,
        };
        DrawCanvas.Children.Add(arrow);
    }

    private static SolidColorBrush FrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();   // 冻结后可跨渲染线程共享，避免每次重绘都新建可动画对象
        return brush;
    }
}
