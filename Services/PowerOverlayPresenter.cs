using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using WoWSBattleAssistant.Models;
using WoWSBattleAssistant.Views;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 一条"当前还活着的敌舰"输入。由调用方从探针快照（<see cref="ProbeDataMonitor.ProbeShip"/>）
/// 或回放快照构造，每拍传给 <see cref="PowerOverlayPresenter.Tick"/>。
///
/// 除名字外都可不填：拿不到战绩时保持 <see cref="HasStats"/>=false，
/// Presenter 会自动按玩家名从之前 <c>ApplyStats</c> 灌入的战绩里补全。
/// </summary>
public sealed class AliveEnemy
{
    /// <summary>玩家名（可带 [军团] 前缀；匹配时会自动去掉）。</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>舰船名（可空）。</summary>
    public string ShipName { get; set; } = string.Empty;

    /// <summary>命中战绩时的 PR。仅 <see cref="HasStats"/>=true 时参与平均。</summary>
    public int PrValue { get; set; }

    /// <summary>胜率（百分数，如 48.2 表示 48.2%）。仅 <see cref="HasStats"/>=true 时参与平均。</summary>
    public double WinRate { get; set; }

    /// <summary>本条是否自带可用战绩（PR&gt;0）。false 时由 Presenter 按名字补全。</summary>
    public bool HasStats { get; set; }

    /// <summary>是否 AI/bot（仅用于明细标注）。</summary>
    public bool IsBot { get; set; }
}

/// <summary>单个队伍在面板上要显示的战力摘要。</summary>
public sealed class PowerTeamDisplay
{
    /// <summary>队伍人数（我方=名单人数；敌方=当前存活人数）。</summary>
    public int Count { get; init; }

    /// <summary>真正拿到战绩、参与平均的人数。</summary>
    public int Counted { get; init; }

    /// <summary>平均 PR（没有可用战绩时为 null）。</summary>
    public int? AveragePr { get; init; }

    /// <summary>平均胜率（百分数，没有可用战绩时为 null）。</summary>
    public double? AverageWinRate { get; init; }

    /// <summary>是否有人没查到战绩（显示时 PR 前加 "~"）。</summary>
    public bool Partial => Counted < Count;
}

/// <summary>明细列表中的一行（敌方）。</summary>
public sealed class PowerPlayerDisplay
{
    public string Name { get; init; } = string.Empty;
    public string ShipName { get; init; } = string.Empty;
    public int PrValue { get; init; }
    public double WinRate { get; init; }
    public bool HasStats { get; init; }
    public bool IsAlive { get; init; } = true;
    public bool IsBot { get; init; }
}

/// <summary>
/// 面板一次性渲染所需的全部数据。由 Presenter 计算好（含"只算存活者"的平均值），
/// 窗口只负责排版，不再做任何统计，避免两边算法漂移。
/// </summary>
public sealed class PowerOverlayDisplay
{
    /// <summary>当前存活敌舰数；-1 表示还没有存活数据。</summary>
    public int EnemyAlive { get; init; } = -1;

    /// <summary>开局时的敌方总人数（用于判断是否减员）。</summary>
    public int EnemyTotal { get; init; }

    public PowerTeamDisplay Ally { get; init; } = new();
    public PowerTeamDisplay Enemy { get; init; } = new();

    /// <summary>敌方明细（含已阵亡者，按名单顺序）。</summary>
    public IReadOnlyList<PowerPlayerDisplay> EnemyPlayers { get; init; } = Array.Empty<PowerPlayerDisplay>();

    /// <summary>兼容旧调用：把一次战绩查询结果直接转成显示数据（默认全部存活）。</summary>
    public static PowerOverlayDisplay FromThreatInfos(IReadOnlyList<PlayerThreatInfo> infos)
    {
        var allies = infos.Where(i => i.Relation == 0 || i.Relation == 1).ToList();
        var enemies = infos.Where(i => i.Relation == 2).ToList();

        return new PowerOverlayDisplay
        {
            EnemyAlive = enemies.Count,
            EnemyTotal = enemies.Count,
            Ally = BuildTeam(allies, allies.Count),
            Enemy = BuildTeam(enemies, enemies.Count),
            EnemyPlayers = enemies.Select(ToPlayerDisplay).ToList(),
        };
    }

    private static PowerTeamDisplay BuildTeam(IReadOnlyList<PlayerThreatInfo> list, int officialCount)
    {
        var counted = list.Where(i => i.SearchHit == true && !i.HasError && i.PrValue > 0).ToList();
        return new PowerTeamDisplay
        {
            Count = officialCount,
            Counted = counted.Count,
            AveragePr = counted.Count == 0 ? null : (int)Math.Round(counted.Average(i => (double)i.PrValue)),
            AverageWinRate = counted.Count == 0 ? null : counted.Average(i => i.WinRate),
        };
    }

    private static PowerPlayerDisplay ToPlayerDisplay(PlayerThreatInfo info) => new()
    {
        Name = info.UserName,
        ShipName = info.ShipName,
        PrValue = info.PrValue,
        WinRate = info.WinRate,
        HasStats = info.SearchHit == true && !info.HasError && info.PrValue > 0,
        IsAlive = true,
        IsBot = info.IsBot,
    };
}

/// <summary>
/// 顶部战力面板的"大脑"，只做四件事：
///
///   1. <b>开局 90 秒读秒窗口</b>：<see cref="OnNewBattle"/> 起计时，显示 90 秒后自动隐藏；
///   2. <b>之后按住 ALT 才显示</b>：25ms 轮询 <c>GetAsyncKeyState(VK_MENU)</c>，
///      按住显示、松开隐藏。<b>刻意不用 RegisterHotKey</b> —— ALT 是修饰键，
///      注册全局热键会吃掉游戏输入；
///   3. <b>存活过滤</b>：<see cref="Tick"/> 收到"当前存活敌舰"后，只对存活者算平均 PR/胜率，
///      标题显示「敌方剩 N 人」；
///   4. <b>记住位置</b>：拖动结束后写回 <see cref="AppSettings.LiveOverlayLeft"/>/<see cref="AppSettings.LiveOverlayTop"/>。
///
/// 典型用法（全部在 UI 线程调用）：
/// <code>
/// _powerPresenter = new PowerOverlayPresenter(_settings);
///
/// // 检测到新对局（tempArenaInfo / 回放名单就绪）
/// _powerPresenter.OnNewBattle(_playerShipPairs);          // 或 OnNewBattle(lineupInfo)
///
/// // 战绩查询完成后补数据（异步，不会重排窗口）
/// _powerPresenter.ApplyStats(infos);
///
/// // 每拍/每秒把"当前还活着的敌舰"喂进来（没有数据时传 null 或空数组都可以，
/// // null=不更新；空数组=确实全灭）
/// _powerPresenter.Tick(aliveEnemies);
///
/// // 对局结束/面板关闭
/// _powerPresenter.Dispose();
/// </code>
/// </summary>
public sealed class PowerOverlayPresenter : IDisposable
{
    /// <summary>开局强制显示时长（秒）。</summary>
    public const int ReadingWindowSeconds = 90;

    /// <summary>ALT 轮询周期（毫秒）。</summary>
    public const int AltPollIntervalMs = 25;

    /// <summary>
    /// 战斗数据空闲多久就判定"对局已结束"并停掉 25ms 轮询（秒）。
    /// 探针/模组在对局结束后都会停更，而 <see cref="Tick"/> 每 1.5 秒会喂一次存活数据，
    /// 所以连续 15 秒收不到就是真的打完了——取 15 秒是为了容忍结算页面卡顿/短暂读盘抖动，
    /// 又不至于让打完一局之后还空转几十秒。
    /// </summary>
    private const int DataIdleStopSeconds = 15;

    private const int VkMenu = 0x12;      // VK_MENU：通用 Alt
    private const int VkLMenu = 0xA4;     // 左 Alt
    private const int VkRMenu = 0xA5;     // 右 Alt

    private const double DefaultLeft = 16;
    private const double DefaultTop = 16;
    private const double CollapsedHeight = 46;
    private const double ShippedLiveOverlayLeft = 1080;
    private const double ShippedLiveOverlayTop = 400;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private readonly AppSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _pollTimer;
    private readonly double _defaultLeft;
    private readonly double _defaultTop;

    private readonly List<RosterPlayer> _enemyOrder = new();
    private readonly Dictionary<string, RosterPlayer> _enemiesByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, RosterPlayer> _alliesByKey = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StatData> _statsByKey = new(StringComparer.OrdinalIgnoreCase);

    private PowerOverlayWindow? _window;
    private DateTime _readingUntilUtc;
    /// <summary>最近一次收到战斗数据的时间（UTC）。看门狗用它判断对局是否已结束。</summary>
    private DateTime _lastBattleDataUtc;
    private string _lastSignature = string.Empty;
    private int _enemyTotal;
    private bool _battleActive;
    private bool _hasAliveData;
    private bool _altDown;
    private bool _userHidden;
    private bool _visible;
    private bool _disposed;

    /// <summary>面板当前是否显示。</summary>
    public bool IsVisible => _visible;

    /// <summary>是否还在开局 90 秒强制显示窗口内。</summary>
    public bool IsReadingWindow => _battleActive && DateTime.UtcNow < _readingUntilUtc;

    /// <summary>当前存活敌舰数（最近一次 <see cref="Tick"/> 的结果；未收到数据时为名单人数）。</summary>
    public int EnemyAliveCount => _enemyOrder.Count(p => p.IsAlive);

    /// <summary>创建 Presenter。必须在 UI 线程构造（内部 25ms DispatcherTimer 用当前 Dispatcher）。</summary>
    public PowerOverlayPresenter(AppSettings settings)
        : this(settings, DefaultLeft, DefaultTop)
    {
    }

    /// <summary>创建 Presenter，并指定"没有历史位置时"的默认左上角坐标。</summary>
    public PowerOverlayPresenter(AppSettings settings, double defaultLeft, double defaultTop)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _defaultLeft = defaultLeft;
        _defaultTop = defaultTop;

        // 25ms 轮询放在 UI 线程：GetAsyncKeyState 很便宜，而 WPF 的 Show/Hide 本来就要回 UI 线程。
        _dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        _pollTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(AltPollIntervalMs),
        };
        _pollTimer.Tick += OnPollTick;
    }

    // ================================================================ 对外 API

    /// <summary>
    /// 新对局开始：用回放/tempArenaInfo 名单重置阵容并启动 90 秒读秒窗口。
    /// 名单里 <c>Relation==2</c> 的算敌方，其余（0 自己 / 1 队友）算我方。
    /// 若整份名单没有 Relation（只传了敌方列表），则全部按敌方处理。
    /// </summary>
    public void OnNewBattle(IEnumerable<LiveReplayMonitor.LineupEntry> lineup)
    {
        var entries = lineup?.ToArray() ?? Array.Empty<LiveReplayMonitor.LineupEntry>();
        bool hasRelation = entries.Any(e => e.Relation.HasValue);
        var seeds = entries
            .Select(e => new Seed(e.Name, null, hasRelation ? (e.Relation ?? 2) : 2, false))
            .ToArray();
        BeginBattle(seeds);
    }

    /// <summary>新对局开始：直接使用已解析好的 LineupInfo（Ally/Enemy 两段名单）。</summary>
    public void OnNewBattle(LiveReplayMonitor.LineupInfo lineup)
    {
        var seeds = new List<Seed>();
        if (lineup?.Ally != null)
            seeds.AddRange(lineup.Ally.Select(e => new Seed(e.Name, null, 1, false)));
        if (lineup?.Enemy != null)
            seeds.AddRange(lineup.Enemy.Select(e => new Seed(e.Name, null, 2, false)));
        BeginBattle(seeds);
    }

    /// <summary>
    /// 新对局开始：使用主窗口已有的玩家/舰船配对（带舰船名与 bot 标记，推荐）。
    /// Relation：0=自己 1=队友 2=敌方。
    /// </summary>
    public void OnNewBattle(IEnumerable<PlayerShipPair> lineup)
    {
        var seeds = (lineup ?? Enumerable.Empty<PlayerShipPair>())
            .Select(p => new Seed(p.Player, p.Ship, p.Relation, p.IsBot))
            .ToArray();
        BeginBattle(seeds);
    }

    /// <summary>
    /// 战绩查询完成后调用：按玩家名把 PR/胜率/舰船名补进名单。
    /// 重复调用会覆盖旧值，不影响"存活"状态。
    /// </summary>
    public void ApplyStats(IEnumerable<PlayerThreatInfo> stats)
    {
        if (_disposed || stats == null) return;

        var list = stats.Select(i => new StatData(
                i.UserName,
                i.ShipName,
                i.Relation,
                i.PrValue,
                i.WinRate,
                i.SearchHit == true && !i.HasError && i.PrValue > 0,
                i.IsBot))
            .ToArray();

        RunOnUi(() => ApplyStatsCore(list));
    }

    /// <summary>
    /// 每拍喂入"当前还活着的敌舰"（可从 <see cref="ProbeDataMonitor"/> 的
    /// <c>EnemyShips.Where(s =&gt; s.IsAlive)</c> 构造）。
    ///
    /// · 传 <c>null</c> = 本拍没有数据，不改变任何状态；
    /// · 传空集合 = 确认敌方已全灭（标题会显示「敌方剩 0 人」）；
    /// · 只对这里出现的敌舰计算平均 PR/胜率，名单里没出现的自动标成阵亡。
    ///
    /// 内部按"渲染内容签名"去重：数据没变不会重排 UI，所以按探针频率高频调用也很轻。
    /// </summary>
    public void Tick(IEnumerable<AliveEnemy>? aliveEnemies)
    {
        if (_disposed || aliveEnemies == null) return;

        var snapshot = aliveEnemies
            .Select(e => new AliveSnapshot(e.Name, e.ShipName, e.PrValue, e.WinRate, e.HasStats, e.IsBot))
            .ToArray();
        RunOnUi(() =>
        {
            // 收到战斗数据 = 对局还在进行：刷新看门狗时间，把被看门狗停掉的轮询重新拉起来
            _lastBattleDataUtc = DateTime.UtcNow;
            if (_battleActive && !_disposed && !_pollTimer.IsEnabled) _pollTimer.Start();
            ApplyAliveSnapshot(snapshot);
        });
    }

    /// <summary>停止轮询并关闭面板。对局结束或主窗口关闭时调用。</summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        void Cleanup()
        {
            _pollTimer.Stop();
            _pollTimer.Tick -= OnPollTick;

            if (_window != null)
            {
                _window.DragCompleted -= OnWindowDragCompleted;
                _window.UserHidden -= OnWindowUserHidden;
                _window.Closed -= OnWindowClosed;
                try { _window.Close(); } catch { /* 窗口可能已在关闭流程中 */ }
                _window = null;
            }
            _visible = false;
            _battleActive = false;
        }

        try
        {
            if (_dispatcher.CheckAccess()) Cleanup();
            else _dispatcher.Invoke(Cleanup);
        }
        catch
        {
            // 应用已退出/Dispatcher 已关闭：直接清理字段即可，不再触碰 WPF 对象
            try { _pollTimer.Stop(); } catch { /* 非 UI 线程/Dispatcher 已停 */ }
            _window = null;
            _visible = false;
        }
    }

    // ================================================================ 开局 / 读秒

    private void BeginBattle(IReadOnlyList<Seed> seeds)
    {
        if (_disposed) return;
        RunOnUi(() => StartBattle(seeds));
    }

    private void StartBattle(IReadOnlyList<Seed> seeds)
    {
        _enemyOrder.Clear();
        _enemiesByKey.Clear();
        _alliesByKey.Clear();
        _statsByKey.Clear();
        _enemyTotal = 0;
        _lastSignature = string.Empty;
        _hasAliveData = false;

        foreach (var seed in seeds)
        {
            var key = NormalizeName(seed.Name);
            if (key.Length == 0) continue;

            if (seed.Relation == 2)
            {
                var enemy = new RosterPlayer
                {
                    Name = seed.Name?.Trim() ?? string.Empty,
                    ShipName = seed.ShipName?.Trim() ?? string.Empty,
                    IsBot = seed.IsBot,
                };
                if (!_enemiesByKey.ContainsKey(key))
                {
                    _enemiesByKey[key] = enemy;
                    _enemyOrder.Add(enemy);
                }
            }
            else if (!_alliesByKey.ContainsKey(key))
            {
                _alliesByKey[key] = new RosterPlayer
                {
                    Name = seed.Name?.Trim() ?? string.Empty,
                    ShipName = seed.ShipName?.Trim() ?? string.Empty,
                    IsBot = seed.IsBot,
                };
            }
        }

        _enemyTotal = _enemyOrder.Count;
        _battleActive = true;
        _userHidden = false;
        _readingUntilUtc = DateTime.UtcNow.AddSeconds(ReadingWindowSeconds);
        _lastBattleDataUtc = DateTime.UtcNow;   // 看门狗从现在开始算，避免开局读盘慢时被误判为结束
        _altDown = IsAltDown(); // 避免"按着 Alt 开局"时被当成新按下

        EnsureWindow();
        _window?.ResetForNewBattle();
        if (!_pollTimer.IsEnabled) _pollTimer.Start();

        SetVisible(true);
        RequestRender(true);
    }

    // ================================================================ 25ms ALT 轮询

    /// <summary>25ms 一次：只在这里决定显示/隐藏，外部 Tick 不控制可见性。</summary>
    private void OnPollTick(object? sender, EventArgs e)
    {
        if (_disposed || !_battleActive) return;

        bool alt = IsAltDown();
        bool wasAlt = _altDown;
        _altDown = alt;

        // 用户右键隐藏后，重新按一次 Alt 视为"我又想看了"
        if (alt && !wasAlt) _userHidden = false;

        bool reading = DateTime.UtcNow < _readingUntilUtc;
        bool shouldShow = !_userHidden && (reading || alt);

        if (shouldShow && !_visible)
        {
            SetVisible(true);
            RequestRender(true); // 重新出现时立即用最新数据刷一次
        }
        else if (!shouldShow && _visible)
        {
            SetVisible(false);
        }

        // 看门狗：连续 15 秒没有新的战斗数据 = 本局已结束（探针/模组都停了）。
        // 以前这里打完整局还一直 25ms 空转（40 次/秒唤醒 UI）；下一局 StartBattle 或
        // 收到第一拍 Tick 时会重新 Start，不会影响第二局。
        if (DateTime.UtcNow - _lastBattleDataUtc > TimeSpan.FromSeconds(DataIdleStopSeconds))
        {
            _battleActive = false;
            SetVisible(false);
            _pollTimer.Stop();
        }
    }

    private static bool IsAltDown()
    {
        // 同时查通用/左/右 Alt：部分键盘布局只更新 VK_LMENU/VK_RMENU 的高位。
        // 取 0x8000（当前按下）而不是 0x0001（上次调用后按过），避免抖动误判。
        return (GetAsyncKeyState(VkMenu) & 0x8000) != 0
            || (GetAsyncKeyState(VkLMenu) & 0x8000) != 0
            || (GetAsyncKeyState(VkRMenu) & 0x8000) != 0;
    }

    // ================================================================ 存活数据 / 战绩合并

    private void ApplyAliveSnapshot(IReadOnlyList<AliveSnapshot> aliveEnemies)
    {
        if (!_battleActive) return;

        // 还没拿到过任何存活数据时，空集合只说明"探针还没就绪"，不能把整队标死。
        // （真全灭一定发生在拿到过数据之后。）
        if (aliveEnemies.Count == 0 && !_hasAliveData) return;
        if (aliveEnemies.Count > 0) _hasAliveData = true;

        // 先全部标死，再把本拍还活着的逐个标活；这样减员立刻反映到平均值。
        foreach (var player in _enemyOrder) player.IsAlive = false;

        foreach (var alive in aliveEnemies)
        {
            if (string.IsNullOrWhiteSpace(alive.Name)) continue;

            var player = GetOrAddEnemy(alive.Name);
            player.IsAlive = true;

            if (!string.IsNullOrWhiteSpace(alive.ShipName))
                player.ShipName = alive.ShipName.Trim();

            if (alive.IsBot)
                player.IsBot = true;

            if (alive.HasStats && alive.PrValue > 0)
            {
                player.PrValue = alive.PrValue;
                player.WinRate = alive.WinRate;
                player.HasStats = true;
            }
            else if (_statsByKey.TryGetValue(NormalizeName(player.Name), out var stat))
            {
                ApplyStat(player, stat);
            }
        }

        _enemyTotal = Math.Max(_enemyTotal, _enemyOrder.Count);
        RequestRender(false);
    }

    private void ApplyStatsCore(IReadOnlyList<StatData> stats)
    {
        foreach (var stat in stats)
        {
            var key = NormalizeName(stat.Name);
            if (key.Length == 0) continue;

            _statsByKey[key] = stat;

            if (_enemiesByKey.TryGetValue(key, out var enemy))
            {
                ApplyStat(enemy, stat);
                continue;
            }
            if (_alliesByKey.TryGetValue(key, out var ally))
            {
                ApplyStat(ally, stat);
                continue;
            }

            // 名单里没有的人：按阵营补进对应名单，保证明细/平均不丢人。
            var player = new RosterPlayer
            {
                Name = stat.Name.Trim(),
                ShipName = stat.ShipName.Trim(),
                IsBot = stat.IsBot,
            };
            ApplyStat(player, stat);

            if (stat.Relation == 2)
            {
                _enemiesByKey[key] = player;
                _enemyOrder.Add(player);
                _enemyTotal = Math.Max(_enemyTotal, _enemyOrder.Count);
            }
            else
            {
                _alliesByKey[key] = player;
            }
        }

        RequestRender(true);
    }

    private void ApplyStat(RosterPlayer player, StatData stat)
    {
        if (stat.HasStats)
        {
            player.PrValue = stat.PrValue;
            player.WinRate = stat.WinRate;
            player.HasStats = true;
        }
        if (!string.IsNullOrWhiteSpace(stat.ShipName))
            player.ShipName = stat.ShipName.Trim();
        if (stat.IsBot)
            player.IsBot = true;
    }

    private RosterPlayer GetOrAddEnemy(string name)
    {
        var key = NormalizeName(name);
        if (_enemiesByKey.TryGetValue(key, out var existing))
            return existing;

        var player = new RosterPlayer { Name = name.Trim() };
        _enemiesByKey[key] = player;
        _enemyOrder.Add(player);
        return player;
    }

    /// <summary>去掉 [军团] 前缀、压缩空白、忽略大小写，用于把 tempArenaInfo / 探针的名字对上。</summary>
    private static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;

        var s = name.Trim();
        if (s.StartsWith("[", StringComparison.Ordinal))
        {
            int end = s.IndexOf(']');
            if (end > 0) s = s[(end + 1)..].Trim();
        }
        return s.ToLowerInvariant();
    }

    // ================================================================ 渲染 / 窗口

    private void RequestRender(bool force)
    {
        if (_window == null || !_visible) return;

        var display = BuildDisplay();
        var signature = BuildSignature(display);
        if (!force && signature == _lastSignature) return;

        _lastSignature = signature;
        try { _window.Render(display); } catch { /* 窗口关闭竞态，下一拍会重建 */ }
    }

    private PowerOverlayDisplay BuildDisplay()
    {
        var aliveEnemies = _enemyOrder.Where(p => p.IsAlive).ToList();

        return new PowerOverlayDisplay
        {
            EnemyAlive = aliveEnemies.Count,
            EnemyTotal = _enemyTotal,
            Ally = BuildTeam(_alliesByKey.Values, _alliesByKey.Count),
            Enemy = BuildTeam(aliveEnemies, aliveEnemies.Count),
            EnemyPlayers = _enemyOrder.Select(p => new PowerPlayerDisplay
            {
                Name = p.Name,
                ShipName = p.ShipName,
                PrValue = p.PrValue,
                WinRate = p.WinRate,
                HasStats = p.HasStats,
                IsAlive = p.IsAlive,
                IsBot = p.IsBot,
            }).ToList(),
        };
    }

    private static PowerTeamDisplay BuildTeam(IReadOnlyCollection<RosterPlayer> players, int officialCount)
    {
        var counted = players.Where(p => p.HasStats && p.PrValue > 0).ToList();
        return new PowerTeamDisplay
        {
            Count = officialCount,
            Counted = counted.Count,
            AveragePr = counted.Count == 0 ? null : (int)Math.Round(counted.Average(p => (double)p.PrValue)),
            AverageWinRate = counted.Count == 0 ? null : counted.Average(p => p.WinRate),
        };
    }

    /// <summary>只用来判断"画面内容有没有变"，避免每 25ms 重排一遍 WPF 文本。</summary>
    private static string BuildSignature(PowerOverlayDisplay d)
    {
        return string.Join('\u0001', new[]
        {
            d.EnemyAlive.ToString(),
            d.EnemyTotal.ToString(),
            d.Ally.Counted.ToString(),
            d.Ally.AveragePr?.ToString() ?? "-",
            d.Ally.AverageWinRate?.ToString("0.0") ?? "-",
            d.Enemy.Counted.ToString(),
            d.Enemy.AveragePr?.ToString() ?? "-",
            d.Enemy.AverageWinRate?.ToString("0.0") ?? "-",
            string.Join(',', d.EnemyPlayers.Select(p => p.Name + ":" + (p.IsAlive ? "1" : "0") + ":" + p.PrValue)),
        });
    }

    private void EnsureWindow()
    {
        if (_window != null) return;

        var window = new PowerOverlayWindow();
        var (left, top) = ResolveInitialPosition(window.Width);
        window.Left = left;
        window.Top = top;

        window.DragCompleted += OnWindowDragCompleted;
        window.UserHidden += OnWindowUserHidden;
        window.Closed += OnWindowClosed;
        _window = window;
    }

    /// <summary>
    /// 位置优先用上次拖动保存的 LiveOverlayLeft/Top；如果还是出厂默认值（1080,400），
    /// 说明从没拖过，按需求放在左上角（16,16）。最后统一夹到当前屏幕工作区里。
    /// </summary>
    private (double Left, double Top) ResolveInitialPosition(double windowWidth)
    {
        double left = _settings.LiveOverlayLeft;
        double top = _settings.LiveOverlayTop;

        bool shippedDefault = Math.Abs(left - ShippedLiveOverlayLeft) < 0.5
                              && Math.Abs(top - ShippedLiveOverlayTop) < 0.5;
        bool hasSaved = left > 0 && top > 0 && !shippedDefault;

        if (!hasSaved)
        {
            left = _defaultLeft;
            top = _defaultTop;
        }

        var virtualLeft = SystemParameters.VirtualScreenLeft;
        var virtualTop = SystemParameters.VirtualScreenTop;
        var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
        var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

        left = Math.Clamp(left, virtualLeft, Math.Max(virtualLeft, virtualRight - windowWidth));
        top = Math.Clamp(top, virtualTop, Math.Max(virtualTop, virtualBottom - CollapsedHeight));
        return (left, top);
    }

    private void SetVisible(bool show)
    {
        if (show == _visible) return;

        if (show)
        {
            EnsureWindow();
            try
            {
                _window!.Show(); // ShowActivated=False：不会抢游戏焦点
                _visible = _window.IsVisible;
            }
            catch
            {
                _visible = false;
            }
        }
        else
        {
            try
            {
                if (_window is { IsVisible: true }) _window.Hide();
            }
            catch { /* 窗口已关闭 */ }
            _visible = false;
        }
    }

    private void OnWindowDragCompleted()
    {
        if (_window == null) return;

        _settings.LiveOverlayLeft = _window.Left;
        _settings.LiveOverlayTop = _window.Top;
        SettingsStore.Save(_settings);
    }

    private void OnWindowUserHidden()
    {
        // 右键手动隐藏：在本次读秒结束前/下次按下 Alt 前保持隐藏
        _userHidden = true;
        _visible = false;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _window = null;
        _visible = false;
    }

    private void RunOnUi(Action action)
    {
        if (_disposed) return;
        try
        {
            if (_dispatcher.CheckAccess()) action();
            else _dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
        }
        catch
        {
            // Dispatcher 已关闭（退出中）
        }
    }

    // ================================================================ 内部模型

    private readonly record struct Seed(string? Name, string? ShipName, int Relation, bool IsBot);

    private readonly record struct AliveSnapshot(
        string Name, string ShipName, int PrValue, double WinRate, bool HasStats, bool IsBot);

    private sealed class StatData
    {
        public StatData(string name, string shipName, int relation, int prValue,
            double winRate, bool hasStats, bool isBot)
        {
            Name = name ?? string.Empty;
            ShipName = shipName ?? string.Empty;
            Relation = relation;
            PrValue = prValue;
            WinRate = winRate;
            HasStats = hasStats;
            IsBot = isBot;
        }

        public string Name { get; }
        public string ShipName { get; }
        public int Relation { get; }
        public int PrValue { get; }
        public double WinRate { get; }
        public bool HasStats { get; }
        public bool IsBot { get; }
    }

    private sealed class RosterPlayer
    {
        public string Name { get; set; } = string.Empty;
        public string ShipName { get; set; } = string.Empty;
        public int PrValue { get; set; }
        public double WinRate { get; set; }
        public bool HasStats { get; set; }
        public bool IsAlive { get; set; } = true;
        public bool IsBot { get; set; }
    }
}
