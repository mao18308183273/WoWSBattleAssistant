using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Views;

namespace WoWSBattleAssistant.Services;

/// <summary>一条走位路线（AI 输出解析后的结果）。</summary>
public sealed class TacticalRoute
{
    public string Label { get; set; } = "建议路线";

    /// <summary>途经点，世界坐标（地图中心 0,0，x 东为正，z 北为正），单位=米。</summary>
    public List<(double X, double Z)> Points { get; set; } = new();

    /// <summary>0=建议路线（绿）1=危险区（红）2=集结点（蓝）</summary>
    public int Kind { get; set; }
}

/// <summary>
/// 叠加层控制器：管理 <see cref="MapOverlayWindow"/> 的生命周期与绘制。
///
/// 【职责边界】
/// 这里只做三件事：把"世界坐标路线"翻译成屏幕像素、把结果画到覆盖小地图的透明窗口上、
/// 以及跟着游戏窗口移动/缩放重新对齐。它不认识 AI、不读文件、不开线程。
///
/// 【线程】
/// 公开方法可能被后台线程调用（分析回调、定时器），所以所有 WPF 操作统一
/// Dispatcher.BeginInvoke 派发到创建本对象时所在的 UI 线程；绘制数据在派发前
/// 已经拷贝成普通数组，避免跨线程访问可变的 List。
///
/// 【单位换算（很容易踩错）】
/// TacticalRoute 的坐标是**米**（LiveReplayMonitor.BuildBattleText 给 AI 的就是米），
/// 而 MinimapTransform / map_sizes.json 用的是**回放世界单位**（1 单位 = 10 米，
/// 即 LiveReplayMonitor.K_METERS）。这里统一折算，不把两种单位混进转换函数。
/// </summary>
public sealed class RouteOverlayController : IDisposable
{
    // ---- 颜色约定（与设置页/AI 提示词保持一致，改这里就够了）----
    private static readonly Color ColorSuggested = Color.FromRgb(0x34, 0xD3, 0x99);  // 建议路线 绿
    private static readonly Color ColorDanger = Color.FromRgb(0xF8, 0x71, 0x71);     // 危险区 红
    private static readonly Color ColorRally = Color.FromRgb(0x60, 0xA5, 0xFA);      // 集结点 蓝
    private static readonly Color ColorEnemySpawn = Color.FromRgb(0xF8, 0x71, 0x71); // 敌方出生点 红
    private static readonly Color ColorAllySpawn = Color.FromRgb(0x34, 0xD3, 0x99);  // 我方出生点 绿

    private readonly Dispatcher _dispatcher;
    private MapOverlayWindow? _window;
    private Rect _minimapScreenRect = Rect.Empty;
    private bool _enabled = true;
    private bool _disposed;

    /// <summary>
    /// 叠加层不透明度（0.2~1）。来自 AppSettings.RouteOverlayOpacity。
    /// 以前这个字段定义了却没人读，设置里调了没反应；太透明会看不清、太实会挡地图。
    /// </summary>
    private double _opacity = 0.85;

    // ---- 图层 ----
    // 为什么要有图层：MapOverlayWindow 每次绘制前都要 Clear()，如果三类内容
    // （出生点 / 路线 / 实时船位）各画各的，后画的会把先画的擦掉。
    // 所以这里把三类内容都存成**屏幕坐标**，任何一方更新时统一重绘。
    private readonly List<(Point P, string Label, Color Color, double Radius, bool Filled)> _spawnLayer = new();
    private readonly List<(List<Point> Pts, Color Color, double Thickness, bool Dashed, string? Label)> _routeLayer = new();
    private readonly List<(Point P, string Label, Color Color, double Radius, bool Filled)> _shipLayer = new();
    /// <summary>建议航线（画在船位下方，是一条带箭头的短线）。</summary>
    private readonly List<(List<Point> Pts, Color Color, double Thickness, bool Dashed, string? Label)> _courseLayer = new();

    // 实时船位配色
    private static readonly Color ColorSelf = Color.FromRgb(0xFA, 0xCC, 0x15);       // 自己 黄
    private static readonly Color ColorAllyShip = Color.FromRgb(0x38, 0xBD, 0xF8);   // 队友 蓝
    private static readonly Color ColorEnemyVisible = Color.FromRgb(0xF8, 0x71, 0x71); // 敌方已点亮 红
    private static readonly Color ColorEnemyHidden = Color.FromRgb(0x94, 0xA3, 0xB8);  // 敌方未点亮 灰

    public RouteOverlayController()
    {
        // 通常由 UI 线程创建；Application.Current 为空（单元测试/剥离 UI 的场景）时退回当前线程。
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
    }

    /// <summary>显示/隐藏整个叠加层。</summary>
    /// <remarks>默认 true：调用方忘了赋值时也能看到路线，而不是"画了但永远不显示"。</remarks>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            Post(() =>
            {
                if (value)
                {
                    if (_minimapScreenRect.IsEmpty) return;   // 还没定位过，等 SyncPosition
                    EnsureWindow();
                    PlaceWindow();
                    ShowWindow();
                }
                else
                {
                    _window?.Hide();
                }
            });
        }
    }

    /// <summary>用当前设置（小地图区域 + 游戏窗口位置）刷新叠加层位置。</summary>
    public void SyncPosition(AppSettings settings)
    {
        if (_disposed) return;

        // 区域换算涉及 P/Invoke 与设置对象，先在调用线程算好，再一次性派发。
        var rect = ResolveMinimapRect(settings);
        // 设置里的不透明度每次调用都同步一次，改完设置立刻生效
        _opacity = settings.RouteOverlayOpacity;

        Post(() =>
        {
            _minimapScreenRect = rect;
            if (rect.IsEmpty)
            {
                // 没框选小地图就没有可覆盖的区域，直接藏起来比画在屏幕左上角好。
                _window?.Hide();
                return;
            }

            EnsureWindow();
            PlaceWindow();
            if (_enabled) ShowWindow(); else _window?.Hide();
        });
    }

    /// <summary>显示一组路线。</summary>
    public void ShowRoutes(IEnumerable<TacticalRoute> routes, string? mapName, AppSettings settings)
    {
        if (_disposed || routes == null) return;

        // 先物化成不可变快照：后台线程可能在派发之后继续改原来的 list。
        var snapshot = routes
            .Where(r => r != null && r.Points != null && r.Points.Count >= 2)
            .Select(r => new TacticalRoute
            {
                Label = r.Label,
                Kind = r.Kind,
                Points = r.Points.ToList(),
            })
            .ToList();

        var rect = ResolveMinimapRect(settings);
        // 设置里的不透明度每次调用都同步一次，改完设置立刻生效
        _opacity = settings.RouteOverlayOpacity;

        // 只更新"路线层"，然后统一重绘——否则会把出生点/船位擦掉
        _routeLayer.Clear();
        if (rect.IsEmpty)
        {
            AppLog.Warn("走位路线叠加失败：小地图区域未设置，请先在设置里框选小地图");
            return;
        }
        foreach (var route in snapshot)
        {
            var screenPoints = route.Points
                .Select(p => WorldToScreen(p.X, p.Z, mapName, rect))
                .ToList();
            _routeLayer.Add((screenPoints, KindColor(route.Kind),
                             route.Kind == 2 ? 2.0 : 2.5, route.Kind == 1,
                             string.IsNullOrWhiteSpace(route.Label) ? null : route.Label));
        }

        Post(() => Redraw(rect, $"路线 {_routeLayer.Count} 条（地图={mapName ?? "未知"}）"));
    }

    /// <summary>
    /// 显示实时船位（来自 WalkProbe 的 mapPosition，归一化 0~1）。
    ///
    /// 【为什么不需要世界坐标标定】
    /// 叠加层窗口本身就覆盖在小地图矩形上，而 mapPosition 是"占地图的百分比"，
    /// 所以直接 mapX*宽 / mapY*高 就是像素位置。世界坐标（米）只用于算真实距离。
    /// 这条路径完全绕开了"每张图原点偏移不同"的坑。
    /// </summary>
    public void ShowShips(IEnumerable<(string Label, double MapX, double MapY,
                                       bool Enemy, bool Visible, bool Self)> ships,
                          AppSettings settings)
    {
        if (_disposed || ships == null) return;
        var rect = ResolveMinimapRect(settings);
        // 设置里的不透明度每次调用都同步一次，改完设置立刻生效
        _opacity = settings.RouteOverlayOpacity;
        _shipLayer.Clear();
        if (rect.IsEmpty) return;

        foreach (var s in ships)
        {
            if (s.MapX < 0 || s.MapX > 1 || s.MapY < 0 || s.MapY > 1) continue;
            var p = new Point(s.MapX * rect.Width, s.MapY * rect.Height);
            var color = s.Self ? ColorSelf : (s.Enemy ? (s.Visible ? ColorEnemyVisible : ColorEnemyHidden)
                                                     : ColorAllyShip);
            // 只有自己带文字标签，敌舰用圆点，避免小地图上文字糊成一片
            var label = s.Self ? (string.IsNullOrWhiteSpace(s.Label) ? "我" : s.Label) : "";
            _shipLayer.Add((p, label, color, s.Self ? 6 : (s.Visible ? 4.5 : 3.5), true));
        }

        Post(() => Redraw(rect, $"船位 {_shipLayer.Count} 个"));
    }

    /// <summary>统一重绘：出生点 → 路线 → 船位（顺序即层级）。</summary>
    private void Redraw(Rect rect, string debugNote)
    {
        _minimapScreenRect = rect;
        if (_disposed || rect.IsEmpty) return;
        EnsureWindow();
        PlaceWindow();
        try
        {
            var op = Math.Clamp(_opacity, 0.2, 1.0);
            if (!double.IsNaN(op)) _window!.Opacity = op;
        }
        catch { }
        _window!.Clear();

        foreach (var m in _spawnLayer)
            _window.DrawMarker(m.P, m.Label, m.Color, m.Radius, m.Filled);

        foreach (var r in _routeLayer)
        {
            _window.DrawRoute(r.Pts, r.Color, r.Thickness, r.Dashed);
            if (!string.IsNullOrWhiteSpace(r.Label) && r.Pts.Count > 0)
                _window.DrawMarker(r.Pts[0], r.Label!, r.Color, radius: 0, filled: false);
        }

        // 建议航线画在船位下面：线太长会压制船标，所以用细虚线
        foreach (var c in _courseLayer)
        {
            _window.DrawRoute(c.Pts, c.Color, c.Thickness, c.Dashed);
            if (!string.IsNullOrWhiteSpace(c.Label) && c.Pts.Count > 0)
                _window.DrawMarker(c.Pts[^1], c.Label!, c.Color, radius: 3, filled: true);
        }

        foreach (var m in _shipLayer)
            _window.DrawMarker(m.P, m.Label, m.Color, m.Radius, m.Filled);

        if (_enabled) ShowWindow(); else _window.Hide();
        AppLog.Debug($"叠加层重绘：{debugNote}（区域={rect}）");
    }

    /// <summary>
    /// 画一条"建议航线"：从我所在位置沿建议方向画一段带箭头的线。
    ///
    /// 这是"自动驾驶"的**安全形态** —— 只把方向画出来，不注入任何按键。
    /// 真正模拟 W/A/S/D 属于代打，风险（封号）由用户自担，默认不提供。
    /// </summary>
    /// <param name="myMapX">我的归一化 X（0~1）</param>
    /// <param name="myMapY">我的归一化 Y（0~1）</param>
    /// <param name="dx">方向向量 X（已归一化）</param>
    /// <param name="dy">方向向量 Y（已归一化）</param>
    /// <param name="label">标签（例如"建议 东南 135° 全速"）</param>
    /// <param name="risk">风险 0~1，用来决定颜色（低=青，高=红）</param>
    public void ShowCourse(double myMapX, double myMapY, double dx, double dy,
                           string? label, double risk, AppSettings settings)
    {
        if (_disposed) return;
        try
        {
            var rect = ResolveMinimapRect(settings);
            if (rect.IsEmpty) return;
            _opacity = settings.RouteOverlayOpacity;

            // 线长：地图宽度的 12%，够看清又不糊住半张图
            const double len = 0.12;
            double ex = Math.Clamp(myMapX + dx * len, 0, 1);
            double ey = Math.Clamp(myMapY + dy * len, 0, 1);

            var pts = new List<Point>
            {
                new(myMapX * rect.Width, myMapY * rect.Height),
                new(ex * rect.Width, ey * rect.Height),
            };

            var color = risk >= 0.7 ? ColorFlee : (risk >= 0.5 ? ColorCaution : ColorCourse);

            _courseLayer.Clear();
            _courseLayer.Add((pts, color, 2.4, true, null));

            Post(() => Redraw(rect, $"建议航线 {label}"));
        }
        catch (Exception ex)
        {
            AppLog.Warn("绘制建议航线失败: " + ex.Message);
        }
    }

    /// <summary>清掉建议航线（不需要时调用）。</summary>
    public void ClearCourse()
    {
        _courseLayer.Clear();
        if (!_minimapScreenRect.IsEmpty) Post(() => Redraw(_minimapScreenRect, "清除建议航线"));
    }

    private static readonly Color ColorCourse = Color.FromRgb(0x38, 0xBD, 0xF8);   // 青：正常推进
    private static readonly Color ColorCaution = Color.FromRgb(0xFB, 0xBF, 0x24);  // 琥珀：保持距离
    private static readonly Color ColorFlee = Color.FromRgb(0xEF, 0x44, 0x44);     // 红：脱离

    /// <summary>显示一组出生点标记（行动模式 AI 从哪来）。</summary>
    public void ShowSpawns(IEnumerable<(string Label, double X, double Z, bool IsEnemy)> spawns,
                           string? mapName, AppSettings settings)
    {
        if (_disposed || spawns == null) return;

        var snapshot = spawns.ToList();
        var rect = ResolveMinimapRect(settings);
        // 设置里的不透明度每次调用都同步一次，改完设置立刻生效
        _opacity = settings.RouteOverlayOpacity;

        _spawnLayer.Clear();
        if (snapshot.Count == 0)
        {
            // 空列表 = 这局没有出生点情报，别把上一条留着误导玩家
            Post(() => Redraw(rect, "出生点已清空"));
            return;
        }

        // 单位判定必须在派发前做（它只依赖坐标数值，跟 UI 无关）。
        bool meters = LooksLikeMeters(MaxAbsOfSpawns(snapshot), mapName);

        if (rect.IsEmpty)
        {
            AppLog.Warn("出生点叠加失败：小地图区域未设置，请先在设置里框选小地图");
            return;
        }
        foreach (var spawn in snapshot)
        {
            if (string.IsNullOrWhiteSpace(spawn.Label)) continue;
            var screen = WorldToScreen(spawn.X, spawn.Z, mapName, rect, meters);
            _spawnLayer.Add((screen, spawn.Label,
                             spawn.IsEnemy ? ColorEnemySpawn : ColorAllySpawn, 6, true));
        }

        Post(() => Redraw(rect, $"出生点 {_spawnLayer.Count} 个（地图={mapName ?? "未知"}）"));
    }

    /// <summary>清空绘制（保留窗口）。</summary>
    public void Clear()
    {
        if (_disposed) return;
        _spawnLayer.Clear();
        _routeLayer.Clear();
        _shipLayer.Clear();
        Post(() => _window?.Clear());
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        var window = _window;
        _window = null;
        if (window == null) return;

        void CloseWindow()
        {
            try { window.Close(); }
            catch (Exception ex) { AppLog.Debug("关闭叠加层窗口失败：" + ex.Message); }
        }

        try
        {
            // 不阻塞调用线程：Dispose 可能在 UI 线程自己的回调里发生，
            // Invoke 会造成自等待死锁。窗口随消息队列关闭一次即可。
            if (window.Dispatcher.CheckAccess()) CloseWindow();
            else window.Dispatcher.BeginInvoke(CloseWindow);
        }
        catch (Exception ex)
        {
            // 应用退出时 Dispatcher 可能已经关了，此时窗口会随进程一起结束，不必强求。
            AppLog.Debug("派发叠加层关闭失败：" + ex.Message);
        }
    }

    // ==================================================================
    //  坐标与窗口
    // ==================================================================

    /// <summary>
    /// 小地图当前在屏幕上的矩形（物理像素）。
    /// 复用 MinimapCaptureService.ResolveRegion，保证叠加层和截图用的是同一套锚点换算；
    /// 游戏没开/拿不到窗口时退回设置里的绝对坐标（和截图行为一致）。
    /// </summary>
    private static Rect ResolveMinimapRect(AppSettings settings)
    {
        if (settings == null) return Rect.Empty;

        var saved = settings.MinimapRegion;
        if (saved.IsEmpty || saved.Width < 1 || saved.Height < 1) return Rect.Empty;

        var hwnd = GameInputHelper.FindGameWindow();
        var currentWindow = hwnd == IntPtr.Zero
            ? Rect.Empty
            : GameInputHelper.GetWindowScreenRect(hwnd);

        if (currentWindow.IsEmpty) return saved;

        return MinimapCaptureService.ResolveRegion(
            saved, settings.MinimapAnchorWindow, currentWindow);
    }

    /// <summary>世界坐标（默认米）→ 小地图上的屏幕像素。</summary>
    private static Point WorldToScreen(double x, double z, string? mapName,
                                       Rect minimapRect, bool inputIsMeters = true)
    {
        if (inputIsMeters)
        {
            // 米 → 回放世界单位。K_METERS 是项目里唯一的标定值（见 Tools/coord_scale.py），
            // 这里引用常量而不是再写一遍数字，避免以后标定更新时两处不一致。
            x /= LiveReplayMonitor.K_METERS;
            z /= LiveReplayMonitor.K_METERS;
        }

        return MinimapTransform.WorldToScreen(x, z, mapName, minimapRect);
    }

    /// <summary>
    /// 判断这批坐标是"米"还是"回放世界单位"。
    ///
    /// 为什么需要兜底判断：同一个 ShowSpawns 有两个真实数据源——
    ///   - RouteParser 解析 AI 输出：米（AI 看到的就是米）；
    ///   - ScenarioSpawnKnowledge/spawn_db.json：回放世界单位（1 单位 = 10 米）。
    /// 两者的数值差 10 倍，混用会让标记整体缩到地图中心附近。
    /// 合法世界单位一定落在 [-space/2, +space/2]，所以超出半张地图就只能是米；
    /// 这样 AI 出生点（通常在地图边缘，米制数值几千）能正确识别，
    /// 而 spawn_db 的 ±几百不会被误判。代价是"紧贴地图中心、米制数值又很小"的
    /// 出生点会被当成世界单位（偏移约 10 倍但仍在中心附近），实际几乎不会出现。
    /// </summary>
    private static bool LooksLikeMeters(double maxAbs, string? mapName)
    {
        double space = MinimapTransform.GetSpaceSize(mapName);
        if (space <= 0) space = MinimapTransform.DefaultSpaceSize;

        return maxAbs > space * 0.55;
    }

    private static double MaxAbsOfSpawns(
        IEnumerable<(string Label, double X, double Z, bool IsEnemy)> spawns)
    {
        double max = 0;
        foreach (var s in spawns)
        {
            max = Math.Max(max, Math.Abs(s.X));
            max = Math.Max(max, Math.Abs(s.Z));
        }
        return max;
    }

    private static Color KindColor(int kind) => kind switch
    {
        1 => ColorDanger,
        2 => ColorRally,
        _ => ColorSuggested,
    };

    private void Post(Action action)
    {
        try
        {
            if (_dispatcher.CheckAccess()) action();
            else _dispatcher.BeginInvoke(action);
        }
        catch (Exception ex)
        {
            // 应用退出时 Dispatcher 停止派发属于正常情况，记录一下即可，不影响主流程。
            AppLog.Debug("叠加层派发失败：" + ex.Message);
        }
    }

    private void EnsureWindow()
    {
        if (_window != null) return;

        var window = new MapOverlayWindow();
        window.Closed += (_, _) =>
        {
            // 窗口若被外部关掉，清掉引用，下次需要时会重建（不保留已死句柄）。
            if (ReferenceEquals(_window, window)) _window = null;
        };

        _window = window;

        // 先 Show 一次让 HWND 建立：扩展样式在 OnSourceInitialized 才加得上，
        // 而且有了句柄，DPI 才是"窗口所在显示器"的真实值，PlaceOn 的换算才不会偏。
        // 此刻画布还是空的，透明窗口不会闪。
        window.Show();
    }

    private void PlaceWindow()
    {
        if (_window == null || _minimapScreenRect.IsEmpty) return;
        _window.PlaceOn(_minimapScreenRect);
    }

    private void ShowWindow()
    {
        if (_window == null) return;
        if (_window.IsVisible) return;
        _window.Show();
    }
}
