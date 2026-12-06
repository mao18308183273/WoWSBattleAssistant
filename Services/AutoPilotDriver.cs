using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// WASD 自动航行：由程序持续替玩家操作船只（转向 + 油门）。
///
/// ⚠⚠ 风险声明（不是免责套话，是事实）⚠⚠
/// 这不是"模拟一次按键"，而是**程序持续替你玩**。Wargaming 的用户协议禁止
/// 自动化游戏行为，一旦被判定为脚本/代打，处理结果是封号。
/// 因此本功能：
///   · 默认**关闭**（必须在设置里主动勾选才生效）
///   · 只有你显式"接管"（Ctrl+Alt+F9 / 语音 / 托盘菜单）才动键盘
///   · 你按任意 WASD / 空格 / ESC 都会**立刻退出接管**（防误触、防抢操作）
///   · 阵亡、退出对局、游戏失去前台、程序关闭，全部自动松手
///   · 每 200ms 最多一次按键动作，绝不连点刷键
///
/// 想稳妥一点就别开它，用「建议航线」（只画线 + 点小地图航点）已经能省很多操作。
/// </summary>
public static class AutoPilotDriver
{
    // ---- 按键 ----
    // 扫描码统一放在 GameInputHelper：ReleaseAll 必须认识 W/A/S/D 才能真正兜底。
    private const byte SCAN_W = GameInputHelper.SCAN_W;
    private const byte SCAN_A = GameInputHelper.SCAN_A;
    private const byte SCAN_S = GameInputHelper.SCAN_S;
    private const byte SCAN_D = GameInputHelper.SCAN_D;
    // 接管热键不再硬编码：统一读 settings.AutoPilotHotkey（默认 ctrl+alt+f9）。
    // 裸 F9 在游戏里是「发送消息」，用它当接管键必然误触。
    private const int VK_ESCAPE = 0x1B;
    private const int VK_SPACE = 0x20;
    private const int VK_W = 0x57;
    private const int VK_A = 0x41;
    private const int VK_S = 0x53;
    private const int VK_D = 0x44;

    // 每档按键后的间隔由 ThrottleTapGapMs / ThrottleTapHoldMs 控制（见「方向控制」配置区）：
    // 游戏对"同一键连点"有最小间隔要求，太快会被合并成一次。

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    /// <summary>设置里的总开关（默认 false）。</summary>
    public static volatile bool Enabled;

    /// <summary>当前是否正在接管（用户显式开启）。</summary>
    public static volatile bool Engaged;

    /// <summary>状态变化回调（用于日志/气泡）。</summary>
    public static event Action<string>? StatusChanged;

    private static ProbeDataMonitor? _probe;
    private static Func<Models.AppSettings>? _settings;
    private static Timer? _timer;
    private static readonly object _gate = new();

    private static double _lastHeadingDeg = double.NaN;
    private static readonly Queue<(DateTime At, double X, double Y)> _track = new();
    private static DateTime _lastActionAt = DateTime.MinValue;
    private static DateTime _lastCourseCalcAt = DateTime.MinValue;
    private static CourseSuggestion? _course;
    private static int _hotEdge;
    private static string _hotkeyText = "";
    private static (uint Mods, int Vk)? _parsedHotkey;
    private static string _lastStatus = "";
    /// <summary>Tick 重入保护：Timer 每 120ms 一跳，而单次动作可能 Sleep 220ms。</summary>
    private static int _inTick;

    // ---- 油门档位跟踪 ----
    //
    // 游戏里油门是"档位"（-1 倒车 / 0 停 / 1 1/4 / 2 1/2 / 3 3/4 / 4 全速），
    // 按一下 W/S 只动一档。旧实现只按一次 W 就算"设好了"，之后永不修正，
    // 于是船一开始是 1/4 速就永远 1/4 速。这里改成跟踪档位、按差值补按。
    //
    // ⚠ 我们**读不到**当前真实档位（探针没有这个字段），所以：
    //   · 接管时用实测航速 SpeedKnots 估一个起点（EstimateThrottleLevel）；
    //   · 之后以"按成功就校准"的 _throttleLevel 为准，差值决定按 W 还是 S；
    //   · 一次没按准就把档位标回"未知"，下一拍用航速重新估，绝不谎报。
    private const int ThrottleUnknown = -99;
    private static int _throttleLevel = ThrottleUnknown;
    private static int _throttleTarget = ThrottleUnknown;

    /// <summary>接管时刻（用于给玩家留出"松手"的宽限期）。</summary>
    private static DateTime _engagedAt = DateTime.MinValue;

    /// <summary>航向估不出来时的最后一次提示时间（防刷日志）。</summary>
    private static DateTime _lastHeadingHintAt = DateTime.MinValue;

    /// <summary>降档建议的最后提示时间。</summary>
    private static DateTime _lastSlowHintAt = DateTime.MinValue;

    /// <summary>
    /// Toggle 去重：F9 有两条通道（RegisterHotKey 与轮询兜底），
    /// 一次按键会触发两次 Toggle → 表现为"按了没反应"（开完立刻关）。
    /// 350ms 内只认第一次。
    /// </summary>
    private static DateTime _lastToggleAt = DateTime.MinValue;

    // ================================================================ 方向控制（智驾共用）
    //
    // 这一块是「把方向控制做扎实」的核心：可配的油门点按节奏、持续转向控制器、
    // 紧急停止 / 连续失败上锁。AutoPilotDriver 自己的 Tick 和 AI 智驾
    // （Services\AI\AiInputExecutor）走的是**同一套实现** —— 保证行为一致，
    // 也保证两个控制源不会同时按住两个方向键。
    //
    // 配置项故意用 public static 字段而不是塞进 AppSettings：
    // 本模块不改 AppSettings（那是另一条 UI/持久化链路），先用代码级可调参数落地。

    /// <summary>切档时两下 W/S 之间的间隔（毫秒）。游戏对同一键连点有最小间隔，太快会被合并成一次。默认 75（要求 60~90）。</summary>
    public static int ThrottleTapGapMs = 75;

    /// <summary>单次点按 W/S 的按住时长（毫秒）。太短游戏可能识别不到"按下"。</summary>
    public static int ThrottleTapHoldMs = 30;

    /// <summary>同一次切档失败后，再次尝试的最小间隔（毫秒）——「时间窗内不重复发」的兜底。</summary>
    public static int ThrottleMinRepeatMs = 700;

    /// <summary>切档后读航速校验的窗口（毫秒）。窗口内不重复发同方向切档键，防止丢事件后连点刷键。</summary>
    public static int ThrottleVerifyMs = 2500;

    /// <summary>航速没按预期变化时最多重试几次；超过就信任已下发的档位（避免无限重按）。</summary>
    public static int ThrottleVerifyMaxRetries = 2;

    /// <summary>转向控制器每拍的长度（毫秒）。要求 100~200ms。</summary>
    public static int SteerTickMs = 150;

    /// <summary>转向控制器单拍最短按键时长（毫秒）：小误差只轻点一下。</summary>
    public static int SteerMinPulseMs = 60;

    /// <summary>误差每 1° 换算的按键时长（毫秒），用于 P 控制：误差大按得久。</summary>
    public static double SteerPulseMsPerDegree = 5.0;

    /// <summary>航向死区（度）：误差在 ±3° 内不再打舵，避免左右来回抖。</summary>
    public static int SteerDeadZoneDeg = 3;

    /// <summary>持续转向的最大持续时间（毫秒），超时中止并松手。默认 6 秒。</summary>
    public static int SteerMaxDurationMs = 6000;

    /// <summary>连续多少拍都落在死区内才算"到位"（船有惯性，一拍可能只是路过）。</summary>
    public static int SteerSettleTicks = 2;

    /// <summary>紧急停止热键：Ctrl+Shift+F12（不再用裸 F12，F12 是游戏快捷消息键）。</summary>
    private const int VK_F12 = 0x7B;
    private const int VK_CONTROL = 0x11;
    private const int VK_SHIFT = 0x10;

    /// <summary>紧急停止锁：置位后所有方向/油门操作立即拒绝，必须用户重新接管才能解除。</summary>
    public static volatile bool EmergencyStopped;

    /// <summary>
    /// 【P0-1 / P0-2】「停止代号」校验钩子。由 AiInputExecutor 注入（见它的 RegisterStopEpochProbe）。
    ///
    /// P0-1: 见 docs\AI核心审查_20261114.md —— 智驾执行器每拍比对 stopEpoch；
    /// 驱动里每个注入循环（油门点按 / 打舵 / 转向 / 停船降档）都要在**每一拍**问一次
    /// "我这一轮还能继续按吗"，否则操作一旦开始就没人能拦（最长 6 秒），
    /// F12 按下去键还留在按住状态（船一路转圈）。
    /// 钩子由对方注册，这里绝不反向依赖 AI 层（本文件属于驾驶层，AI 层是它的调用方）。
    /// </summary>
    public static Func<int, bool>? StopEpochProbe;

    /// <summary>
    /// 这一轮还能不能继续按键。
    /// 返回 true 表示"必须立刻松手返回"：
    ///   · 没有注册校验钩子（智驾执行器还没接线）→ 退回只看急停锁，不让防护凭空失效；
    ///   · 已注册 → 交给它比对停止代号（接管计数变化 / 自动上锁 / stop 工具都会把号顶掉）。
    /// </summary>
    private static bool StopRequested(int stopEpoch)
    {
        if (EmergencyStopped) return true;
        var probe = StopEpochProbe;
        return probe != null && probe(stopEpoch);
    }

    /// <summary>接管计数：每次 <see cref="Engage"/> 自增。智驾执行器用它判断「用户是否重新接管过」以解除自动上锁。</summary>
    private static int _engageCount;

    /// <summary>接管次数（每次用户重新接管 +1）。</summary>
    public static int EngageCount => Volatile.Read(ref _engageCount);

    /// <summary>连续按键注入失败次数（≥3 触发紧急停止）。</summary>
    private static int _consecutiveKeyFailures;

    /// <summary>
    /// 动作互斥：Timer 的 Tick 和 AI 智驾的异步指令不能同时按键，
    /// 否则会出现"Tick 按 A、智驾按 D"两个方向键一起按住（舵直接对消/抖动）。
    /// </summary>
    private static readonly SemaphoreSlim ActionGate = new(1, 1);

    /// <summary>外部（AI 智驾）指定的目标航向；NaN = 没指定，回退到 CourseAdvisor 的建议航向。</summary>
    private static double _externalTargetHeadingDeg = double.NaN;   // 优先于 CourseAdvisor 的自动航向

    /// <summary>外部（AI 智驾）指定的油门档位；-99 = 没指定。带过期时间，避免 AI 掉线后一直按旧档位跑。</summary>
    private static int _externalThrottleTarget = -99;
    private static DateTime _externalThrottleUntil = DateTime.MinValue;
    private const double ExternalThrottleHoldSeconds = 8.0;

    /// <summary>外部（AI 智驾）指定的目标航向（度）。null = 没指定。</summary>
    public static double? ExternalTargetHeadingDeg
    {
        get
        {
            double v = _externalTargetHeadingDeg;
            return double.IsNaN(v) ? null : v;
        }
    }

    /// <summary>
    /// 当前可用航向（度，0=北，顺时针）。优先用模组 motion 给出的真实运动方向，
    /// 其次用位置差分（见 <see cref="EstimateHeading"/>）。null = 估算不出来。
    /// </summary>
    public static double? CurrentBearingDeg
    {
        get
        {
            double? mod = TryReadModHeading();
            if (mod is double h) return h;
            double last = _lastHeadingDeg;
            return double.IsNaN(last) ? null : last;
        }
    }

    /// <summary>当前跟踪的油门档位（<see cref="ThrottleUnknown"/> = 未知）。</summary>
    public static int ThrottleGear => _throttleLevel;

    /// <summary>最近一次设置的目标档位（<see cref="ThrottleUnknown"/> = 未知）。</summary>
    public static int ThrottleTargetGear => _throttleTarget;

    // ---- 切档校验状态 ----
    //
    // WoWS 里 W/S 是"一次一档"，连点太快会丢事件。下发后不能假装已经到位：
    //   · 能读航速 → 窗口内看航速有没有往预期方向动，动了就提前确认；
    //   · 读不到航速 → 只能靠时间窗兜底（窗口内绝不重复发），窗口结束信任已下发的档位。
    private struct ThrottleVerifyState
    {
        public int Target;
        public double? FromKnots;
        public DateTime At;
        public int Direction;   // +1 = 期望加速，-1 = 期望减速
    }

    private static ThrottleVerifyState? _throttleVerify;
    private static int _throttleVerifyRetries;
    private static DateTime _lastThrottleBurstAt = DateTime.MinValue;


    /// <summary>启动驱动循环（只启动一次，随程序生命周期）。</summary>
    public static void Start(ProbeDataMonitor probe, Func<Models.AppSettings> settings)
    {
        _probe = probe;
        _settings = settings;

        lock (_gate)
        {
            if (_timer != null) return;
            _timer = new Timer(_ => Tick(), null, 500, 25);
        }
        AppLog.Info("自动驾驶驱动已加载（默认关闭，需在设置里勾选并通过 Ctrl+Alt+F9 接管）");
    }

    public static void Stop()
    {
        lock (_gate)
        {
            _timer?.Dispose();
            _timer = null;
        }
        Disengage("驱动已停止");
    }

    /// <summary>切换接管状态（Ctrl+Alt+F9 / 语音 / 托盘菜单都走这里）。</summary>
    public static string Toggle()
    {
        // 双通道去重：热键注册成功时，RegisterHotKey 与下面的轮询兜底会各触发一次
        var now = DateTime.Now;
        if ((now - _lastToggleAt).TotalMilliseconds < 350) return "（同上一次按键，已忽略）";
        _lastToggleAt = now;

        if (!Enabled) return "自动驾驶未启用（请到设置 → 主要设置 勾选）";
        if (Engaged) { Disengage("用户关闭"); return "已退出自动驾驶"; }
        return Engage();
    }

    public static string Engage()
    {
        if (!Enabled) return "自动驾驶未启用";
        var me = _probe?.Me;
        if (_probe == null || !_probe.HasLiveData || me == null)
            return "不在对局中，无法接管";
        if (!me.IsAlive) return "已阵亡，无法接管";
        if (!IsGameForeground()) return "游戏不在前台，无法接管（后台发送按键会落到别的窗口）";

        ClearEmergencyStop();                 // 用户主动重新接管 = 解除紧急停止锁 / 失败上锁
        Interlocked.Increment(ref _engageCount);
        Engaged = true;
        _engagedAt = DateTime.Now;
        _track.Clear();
        _course = null;                       // 立刻重算一次航线，别用上一局的残留
        _throttleLevel = ThrottleUnknown;     // 接管先按未知处理；第一拍补按 W，避免停船状态“永远不动”
        _throttleTarget = ThrottleUnknown;
        _lastHeadingDeg = double.NaN;
        _externalTargetHeadingDeg = double.NaN;   // 新一次接管从建议航线开始
        _externalThrottleTarget = -99;
        _externalThrottleUntil = DateTime.MinValue;
        _throttleVerify = null;
        _throttleVerifyRetries = 0;
        _lastThrottleBurstAt = DateTime.MinValue;
        Emit("已接管：程序正在替你转向和调整油门（按 WASD/ESC 立刻退回手动）");
        return "已接管";
    }

    public static void Disengage(string reason)
    {
        bool was = Engaged;
        Engaged = false;
        // 状态归零：下次接管要重新算航线、重新设定油门
        _course = null;
        _throttleLevel = ThrottleUnknown;
        _throttleTarget = ThrottleUnknown;
        _track.Clear();
        _externalTargetHeadingDeg = double.NaN;   // 不再拿外部航向继续打舵
        _externalThrottleTarget = -99;
        _externalThrottleUntil = DateTime.MinValue;
        _throttleVerify = null;
        _throttleVerifyRetries = 0;
        _lastThrottleBurstAt = DateTime.MinValue;
        _consecutiveKeyFailures = 0;

        // ⚠ 无条件松手：这是"船会不会一直转圈"的最后一道保险。
        // 以前的 Disengage 只改状态、不抬键，一次异常把 A/D 留在按下状态，
        // 退出接管之后船仍然满舵转圈，玩家只能手动按一下才会停。
        // 这里不判断"有没有按过"，直接全量抬一遍（WASD/Alt/Shift/+/-），
        // 反正抬起一个本来就没按的键是无害的。
        try { GameInputHelper.ReleaseAll(); }
        catch (Exception ex) { AppLog.Warn("退出自动驾驶时抬键失败: " + ex.Message); }

        if (was) Emit("已退出自动驾驶：" + reason);
    }

    private static void Emit(string msg)
    {
        if (_lastStatus == msg) return;
        _lastStatus = msg;
        try { AppLog.Info("自动驾驶｜" + msg); } catch { }
        try { StatusChanged?.Invoke(msg); } catch { }
    }

    private static bool IsGameForeground()
    {
        var hwnd = GameInputHelper.FindGameWindow();
        return hwnd != IntPtr.Zero && WindowCaptureService.IsForeground(hwnd);
    }

    // ================================================================ 主循环

    private static void Tick()
    {
        // Timer 会并发回调：上一拍还在 Sleep 时不能再来一拍，否则会同时按住两个方向键
        if (Interlocked.Exchange(ref _inTick, 1) == 1) return;
        try
        {
            var s = _settings?.Invoke();
            Enabled = s?.EnableAutoPilotWasd == true;

            // 设置里取消勾选 → 立刻松手。
            // 旧实现只是不再动作，`Engaged` 还留着；用户把开关再勾回来时，
            // 程序会在没有任何"接管"动作的情况下自己继续开船（危险且不符合预期）。
            if (!Enabled && Engaged) { Disengage("设置里已关闭自动驾驶"); return; }

            // ---- 紧急停止热键（Ctrl+Shift+F12）：任何状态下按下都立刻松手并上锁 ----
            //
            // 【为什么不是裸 F12】用户已确认 F12 是游戏内发送快捷消息的键，开火是鼠标。
            // 裸 F12 会把「发消息」误判成急停，所以要求三个键同时按下。
            // 仍然放在 Tick 最前面且不判断 EmergencyStopped：
            // 已经停过一次后再按，也要能再抬一遍键、再顶一次停止代号（幂等）。
            if (EmergencyHotkeyDown())
            {
                EmergencyStop("检测到 Ctrl+Shift+F12 紧急停止");
                HintEmergencyStop("检测到 Ctrl+Shift+F12 紧急停止");
                return;
            }

            // 接管热键（边沿检测，按住只算一次）。
            //
            // 【2026-10-31 修热键冲突】
            // 以前这里硬编码轮询裸 F9，而 HotkeyManager 注册的是 Ctrl+Alt+F9，于是：
            //   · 设置页写"按 F9"、日志也写"F9"，但真正注册的是 Ctrl+Alt+F9 → 自相矛盾；
            //   · 裸 F9 在游戏里是「发送消息」，玩家打字/发信号时会误触发接管。
            // 现在统一读 settings.AutoPilotHotkey（默认 ctrl+alt+f9），修饰键必须精确匹配。
            var hotkeyText = s?.AutoPilotHotkey ?? "ctrl+alt+f9";
            if (_hotkeyText != hotkeyText)
            {
                _hotkeyText = hotkeyText;
                _parsedHotkey = ParseHotkey(hotkeyText);
            }
            if (_parsedHotkey is { } hk)
            {
                int down = IsHotkeyDown(hk) ? 1 : 0;
                if (down == 1 && _hotEdge == 0)
                {
                    AppLog.Info($"检测到 {hotkeyText}（轮询兜底通道）");
                    ToggleEngagedSafely();
                }
                _hotEdge = down;
            }

            if (!Engaged) return;

            // ---- 各种"必须松手"的条件 ----
            if (_probe == null || !_probe.HasLiveData) { Disengage("不在对局中"); return; }
            var me = _probe.Me;
            if (me == null || !me.IsAlive) { Disengage("已阵亡"); return; }
            if (!IsGameForeground()) { Disengage("游戏失去前台"); return; }

            // ---- 每 200ms 最多一次动作 ----
            var now = DateTime.Now;
            if ((now - _lastActionAt).TotalMilliseconds < 200) return;

            // ---- 动作互斥：AI 智驾正在按键（TurnToBearingAsync 等）时本拍让路 ----
            // 不拿锁的话会出现"Tick 按 A、智驾按 D"两个方向键同时按住的局面。
            if (!ActionGate.Wait(0)) return;
            try
            {
                // ---- 玩家自己按了键：立刻退回手动 ----
                //
                // 这个判断必须在 ActionGate 内做：AI 智驾的 TurnToBearing / SetThrottle 也是 SendInput 注入，
                // 注入的 A/D/W/S 会出现在 GetAsyncKeyState 里；如果先判断，"智驾刚按下 A"就会被误判成
                // 「玩家手动接管」直接 Disengage —— 这是智驾一打舵就自动退出的隐蔽 bug。
                // 拿锁期间 AI 正在按键，本拍本来就该让路，所以延后到锁内判断。
                if (UserTouchedControls()) { Disengage("你已手动接管（检测到 WASD/ESC）"); return; }

                // ---- 航线每 1 秒重算一次（不用每拍都算）----
                if (_course == null || (now - _lastCourseCalcAt).TotalSeconds >= 1.0)
                {
                    var enemies = _probe.EnemyShips.Where(e => e.IsAlive).ToList();
                    var allies = _probe.Ships
                        .Where(s2 => s2.IsAlive && s2.TeamId == me.TeamId && !s2.IsOwn)
                        .ToList();
                    _course = CourseAdvisor.Suggest(me, allies, enemies);
                    _lastCourseCalcAt = now;
                }

                // ---- 第一条：油门（可配按键节奏 + 切档后校验，见 ApplyThrottle）----
                if (ApplyThrottle(me, _course.Speed, now)) return;
                if (EmergencyStopped) return;

                // ---- 第二条：转向 ----
                //
                // 外部（AI 智驾）指定的目标航向**优先**；没指定才用 CourseAdvisor 的建议航线。
                // 控制律与 AI 智驾共用 SteerOneTick：死区 ±3°、按误差比例决定按住时长、
                // 150ms 一拍 —— 船舶转向是渐进的，点一下根本转不到位，必须按住一会儿。
                double? external = ExternalTargetHeadingDeg;
                double targetHeading = external ?? _course.HeadingDeg;

                // 更新位置差分航向（模组 motion 缺失时 CurrentBearingDeg 的兜底）
                EstimateHeading(me, now);

                var step = SteerOneTick(targetHeading, CancellationToken.None);
                if (step.KeyFailed) NoteKeyResult(false);
                else if (step.Executed || step.InDeadZone) NoteKeyResult(true);
                if (EmergencyStopped) return;

                if (double.IsNaN(step.Err))
                {
                    // 船速太低 / 刚起步：位置差分和模组 motion 都给不出航向。
                    // 旧实现在这里直接 return，低速船于是**永远不转向**（只踩油门）。
                    if ((now - _lastHeadingHintAt).TotalSeconds > 30)
                    {
                        _lastHeadingHintAt = now;
                        Emit("航向估算中（船速过低或刚起步），已保持油门");
                    }
                    _lastActionAt = now;
                    return;
                }

                _lastActionAt = DateTime.Now;
                if (step.Executed && step.Heading is double heading)
                {
                    AppLog.Debug($"自动驾驶：当前 {heading:0}°，目标 {targetHeading:0}°"
                                 + $"（{(external is null ? "建议航线" : "智驾指定")}），误差 {step.Err:0}°，"
                                 + $"按 {(step.Err > 0 ? "D" : "A")} {step.HoldMs}ms");
                }
            }
            finally
            {
                ActionGate.Release();
            }
        }
        catch (Exception ex)
        {
            // 循环里绝不能抛：抛一次后面的 Timer 回调仍然会继续，但日志要留证据
            AppLog.Warn("自动驾驶循环异常: " + ex.Message);
            try { Disengage("内部异常"); } catch { }
        }
        finally
        {
            Interlocked.Exchange(ref _inTick, 0);
        }
    }

    /// <summary>
    /// 【Tick 用】把油门调到 CourseAdvisor 建议的目标档位。
    /// 返回 true 表示本拍已经做了油门动作（这一拍就不要再转向，避免同一拍按两个键）。
    ///
    /// 游戏里油门是档位：-1 倒车 / 0 停 / 1 ¼ / 2 ½ / 3 ¾ / 4 全速，按一下 W/S 只动一档。
    /// 现在的做法：
    ///   · 未知档位先用**实测航速**估起点（EstimateThrottleLevel）；估不出来且需要降档就只提示不瞎按；
    ///   · 按 diff 的符号决定 W（升档）还是 S（降档），每次只按一档、间隔 <see cref="ThrottleTapGapMs"/>；
    ///   · 切档后进入校验窗口（<see cref="ThrottleVerifyBlocks"/>），窗口内绝不重复发，防丢事件连点；
    ///   · 校验失败才把档位标回未知，下一拍按航速重估（不谎报）。
    /// </summary>
    private static bool ApplyThrottle(ProbeDataMonitor.ProbeShip me, string speedText, DateTime now)
    {
        // 档位表与游戏一致：-1 倒车 / 0 停 / 1 ¼ / 2 ½ / 3 ¾ / 4 全速
        int target;
        if (_externalThrottleTarget is >= -1 and <= 4 && now <= _externalThrottleUntil)
        {
            target = _externalThrottleTarget;
        }
        else
        {
            _externalThrottleTarget = -99;
            target = speedText switch
            {
                "半速" => 2,
                "停船" => 0,
                "倒车" => -1,
                _ => 4,
            };
        }
        _throttleTarget = target;

        // 目标变了：放弃上一轮的校验状态，按新目标重新算
        if (_throttleVerify is { } pending && pending.Target != target)
        {
            _throttleVerify = null;
            _throttleVerifyRetries = 0;
        }

        // 切档后的校验窗口内本拍不发按键（丢事件兜底：绝不连点刷键）
        if (ThrottleVerifyBlocks(me, now)) return false;

        int current = ResolveThrottleLevel(me, target, now);
        if (current == ThrottleUnknown) return false;

        int diff = target - current;
        if (diff == 0) return false;

        // 最小重复间隔：刚切过档就再等一拍，避免游戏把连点合并/吞掉
        if ((now - _lastThrottleBurstAt).TotalMilliseconds < ThrottleMinRepeatMs) return false;

        var (ok, msg) = ApplyThrottleBurstCore(target, diff, me, int.MinValue, CancellationToken.None);
        Emit(msg);
        NoteKeyResult(ok);
        return true;
    }

    /// <summary>
    /// 解析当前档位：已知就用跟踪值；未知就用实测航速反推。
    /// 读不到航速时只有「升到全速」是安全的（多按 W 到顶即停）；
    /// 降档/停船/倒车在未知状态下瞎按 S 可能从高速直接滑进倒车，所以只提示不代按。
    /// </summary>
    private static int ResolveThrottleLevel(ProbeDataMonitor.ProbeShip? me, int target, DateTime now)
    {
        if (_throttleLevel != ThrottleUnknown) return _throttleLevel;

        if (me?.SpeedKnots is double knots)
        {
            // 有实测航速：用它反推一个起点档位（比"假定全速/停船"都准）
            _throttleLevel = EstimateThrottleLevel(knots);
            return _throttleLevel;
        }

        if (target >= 4)
        {
            // 假定停船：升到全速最多多按几下 W，到顶即停，安全
            _throttleLevel = 0;
            return _throttleLevel;
        }

        if ((now - _lastSlowHintAt).TotalSeconds > 20)
        {
            _lastSlowHintAt = now;
            Emit($"想设定「{GearText(target)}」，但读不到当前航速，无法安全降档；请手动按 S");
        }
        return ThrottleUnknown;
    }

    /// <summary>
    /// 切档后校验：能读航速就等航速往预期方向动（动了提前确认）；
    /// 读不到航速就靠时间窗兜底 —— 窗口内绝不重复发，窗口结束信任已下发的档位。
    /// </summary>
    /// <returns>true = 校验窗口内，这一拍不要再发切档键。</returns>
    private static bool ThrottleVerifyBlocks(ProbeDataMonitor.ProbeShip? me, DateTime now)
    {
        if (_throttleVerify is not { } pv) return false;

        double elapsedMs = (now - pv.At).TotalMilliseconds;
        double? knots = me?.SpeedKnots;

        if (elapsedMs < ThrottleVerifyMs)
        {
            if (pv.FromKnots is double from && knots is double kn)
            {
                double delta = kn - from;
                if (Math.Abs(delta) >= 0.5 && Math.Sign(delta) == pv.Direction)
                {
                    // 航速已按预期变化：提前确认，不必等满窗口
                    _throttleVerify = null;
                    _throttleVerifyRetries = 0;
                    return false;
                }
                if (Math.Abs(delta) >= 2.0 && Math.Sign(delta) == -pv.Direction)
                {
                    // 航速明显反向：说明档位估计错了，标未知让下一拍按航速重估
                    _throttleLevel = ThrottleUnknown;
                    _throttleVerify = null;
                    AppLog.Debug("油门校验：航速变化方向与预期相反，档位标记为未知");
                    return false;
                }
            }
            return true;   // 窗口内：本拍让路，绝不重复发
        }

        // 窗口结束：读得到航速却没按预期动 → 可能丢了按键事件，重试有限次
        bool moved = false;
        if (pv.FromKnots is double fromKnots && knots is double nowKnots)
        {
            double delta = nowKnots - fromKnots;
            moved = Math.Abs(delta) >= 0.5 && Math.Sign(delta) == pv.Direction;
        }
        if (!moved && knots is not null && ++_throttleVerifyRetries <= ThrottleVerifyMaxRetries)
        {
            _throttleLevel = ThrottleUnknown;
            AppLog.Debug("油门校验：窗口内航速未按预期变化，档位标记为未知后重试");
        }
        // 读不到航速 → 时间窗兜底：信任已下发的档位，不再重发
        _throttleVerify = null;
        _throttleVerifyRetries = 0;
        return false;
    }

    /// <summary>
    /// 按档位差下发 W/S 点按。调用方必须已持有 <see cref="ActionGate"/>。
    /// P0-1: 见 docs\AI核心审查_20261114.md —— 每一下点按前比对停止代号，变了立刻松手返回
    /// （以前一次 5 下连点中间没有任何中断点，F12 按下去还要等这几下按完）。
    /// </summary>
    private static (bool Ok, string Message) ApplyThrottleBurstCore(int target, int diff,
                                                                    ProbeDataMonitor.ProbeShip? me,
                                                                    int stopEpoch, CancellationToken ct)
    {
        byte key = diff > 0 ? SCAN_W : SCAN_S;
        int taps = Math.Clamp(Math.Abs(diff), 1, 5);
        int okTaps = 0;

        for (int i = 0; i < taps; i++)
        {
            if (StopRequested(stopEpoch))
            {
                _throttleLevel = ThrottleUnknown;   // 没按完：别谎报档位
                _throttleVerify = null;
                try { GameInputHelper.ReleaseAll(); }
                catch (Exception ex) { AppLog.Debug("油门停止时抬键失败: " + ex.Message); }
                return (false, $"油门调整被紧急停止打断（{okTaps}/{taps} 下），按键均已释放");
            }
            ct.ThrowIfCancellationRequested();
            if (GameInputHelper.TryHoldScan(key, ThrottleTapHoldMs, ct)) okTaps++;
            // 最后一档按完就不用再等；否则留出「同一键最小间隔」，太快游戏会合并成一次
            if (i < taps - 1) GameInputHelper.SleepInterruptible(ThrottleTapGapMs, ct);
        }

        _lastThrottleBurstAt = DateTime.UtcNow;

        if (okTaps != taps)
        {
            _throttleLevel = ThrottleUnknown;   // 没按准：别谎报档位，下一拍按实际航速重估
            _throttleVerify = null;
            return (false, $"油门调整未完成（{okTaps}/{taps} 下），下一拍按实测航速重估");
        }

        _throttleLevel = target;               // 全部按成功才校准
        _throttleVerify = new ThrottleVerifyState
        {
            Target = target,
            FromKnots = me?.SpeedKnots,
            At = DateTime.UtcNow,
            Direction = Math.Sign(diff),
        };
        _throttleVerifyRetries = 0;
        return (true, $"油门 → 「{GearText(target)}」（{(key == SCAN_W ? "W" : "S")} {taps} 下，间隔 {ThrottleTapGapMs}ms）");
    }

    /// <summary>档位中文名（给日志/给模型看的消息）。</summary>
    public static string GearText(int gear) => gear switch
    {
        -1 => "倒车",
        0 => "停船",
        1 => "1/4 速",
        2 => "半速",
        3 => "3/4 速",
        4 => "全速",
        _ => "未知",
    };

    /// <summary>
    /// 用实测航速反推油门档位（读不到真实档位时的起点估计）。
    /// 阈值故意**偏低**：估低了只会多按几下 W（到满档自然停住）；
    /// 估高了会误按 S 降档，把船越开越慢，所以宁可低估。
    /// </summary>
    private static int EstimateThrottleLevel(double knots)
    {
        if (knots < 1.0) return 0;
        if (knots < 10.0) return 1;
        if (knots < 17.0) return 2;
        if (knots < 24.0) return 3;
        return 4;
    }

    // ================================================================ 方向控制公共 API
    //
    // 给 AI 智驾（IAiInputExecutor）用。这些方法只管"怎么按键"，
    // 安全闸门（对局中/前台/已接管/未紧急停止/连续失败上锁）由 AiInputExecutor 负责。
    // 每个方法都自己保证：异常/取消/超时一定松手。

    /// <summary>
    /// 把油门设到指定档位（-1 倒车 / 0 停船 / 1~4 前进档）。给 AI 智驾用。
    /// 已经是目标档位就什么都不按；档位差决定按 W（升档）还是 S（降档）。
    /// </summary>
    /// <param name="stopEpoch">
    /// 调用方（AiInputExecutor）的停止代号。**每一拍点按前都会比对**，变了立刻松手返回 ——
    /// P0-1: 见 docs\AI核心审查_20261114.md。不传（= int.MinValue）表示调用方不做停止比对，退回只看急停锁。
    /// </param>
    public static async Task<(bool Ok, string Message)> SetThrottleGearAsync(
        int gear, int stopEpoch = int.MinValue, CancellationToken ct = default)
    {
        if (gear is < -1 or > 4) return (false, "油门档位必须在 -1~4 之间");
        if (!Engaged) return (false, "自动驾驶未接管，拒绝动油门");
        if (EmergencyStopped) return (false, "紧急停止已触发，拒绝动油门");

        await ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // P0-1: 见 docs\AI核心审查_20261114.md —— 等锁这段时间也可能被叫停，拿到锁先查一次
            if (StopRequested(stopEpoch))
                return (false, "紧急停止/接管变更，已放弃本次油门操作（按键均已释放）");
            if (!Engaged) return (false, "自动驾驶已退出，已放弃本次油门操作");

            var me = _probe?.Me;
            var now = DateTime.Now;
            _throttleTarget = gear;
            // AI 的油门选择要压过 Tick 里 CourseAdvisor 的建议航速；8 秒没有新指令就交还规则。
            _externalThrottleTarget = gear;
            _externalThrottleUntil = now.AddSeconds(ExternalThrottleHoldSeconds);

            // 目标变了：放弃上一轮校验
            if (_throttleVerify is { } pending && pending.Target != gear)
            {
                _throttleVerify = null;
                _throttleVerifyRetries = 0;
            }

            int current = ResolveThrottleLevel(me, gear, now);
            if (current == ThrottleUnknown)
                return (false, "读不到当前航速，无法安全判断档位；请先手动按一下 W 或 S 再试");

            int diff = gear - current;
            if (diff == 0)
                return (true, $"油门已经在「{GearText(gear)}」，不重复按键");

            // 刚切过档：窗口内不重复发（避免连点丢事件）；对智驾来说这算"正在执行"而不是失败
            if (ThrottleVerifyBlocks(me, now))
                return (true, "刚切过档，正在等游戏响应（避免连点丢事件），本次未重复按键");
            if ((now - _lastThrottleBurstAt).TotalMilliseconds < ThrottleMinRepeatMs)
                return (true, "油门刚调整过，等待最小重复间隔（避免连点丢事件）");

            var result = await Task.Run(() => ApplyThrottleBurstCore(gear, diff, me, stopEpoch, ct), ct)
                .ConfigureAwait(false);

            // P0-1: 见 docs\AI核心审查_20261114.md —— 被叫停时不要在停车后继续"记失败"（会误上锁）
            if (!result.Ok && StopRequested(stopEpoch))
                return (false, "油门操作被紧急停止打断，按键已全部释放");

            // P0-1: 见 docs\AI核心审查_20261114.md —— 按键注入失败是"会卡键"级别的事故，
            // 没人在看这行日志的时候也必须自动松手：沿用驱动自带的 3 次连败即急停
            NoteKeyResult(result.Ok);
            return result;
        }
        catch (OperationCanceledException)
        {
            try { GameInputHelper.ReleaseAll(); }
            catch (Exception ex) { AppLog.Debug("油门取消时抬键失败: " + ex.Message); }
            return (false, "油门操作已取消（按键均已释放）");
        }
        finally
        {
            ActionGate.Release();
        }
    }

    /// <summary>
    /// 打舵：normalized -1 满左 / +1 满右 / 0 回正。内部换算成**按住** A/D 一小段时间。
    /// 船舶舵是渐进的，持续打舵由 <see cref="TurnToBearingAsync"/> 的闭环负责累积（不是一次按到底）。
    /// </summary>
    /// <param name="stopEpoch">P0-1: 调用方的停止代号，按前/按后都比对，变了立刻松手返回。</param>
    public static async Task<(bool Ok, string Message)> ApplyRudderAsync(
        double normalized, int stopEpoch = int.MinValue, CancellationToken ct = default)
    {
        if (!Engaged) return (false, "自动驾驶未接管，拒绝打舵");
        if (EmergencyStopped) return (false, "紧急停止已触发，拒绝打舵");
        if (StopRequested(stopEpoch)) return (false, "紧急停止/接管变更，已放弃打舵（未按键）");

        double n = Math.Clamp(normalized, -1.0, 1.0);

        // P1-1: 见 docs\AI核心审查_20261114.md —— 打舵全程（含取锁）在 ActionGate 内，
        // 保证 Tick 的 SteerOneTick 不会在"我们按下 A/D 到抬起之间"插进来反向打舵。
        await ActionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // P0-1: 见 docs\AI核心审查_20261114.md —— 等锁期间可能已被叫停，拿到锁第一件事就是复查
            if (StopRequested(stopEpoch))
                return (false, "紧急停止/接管变更，已放弃打舵（按键均已释放）");
            if (!Engaged) return (false, "自动驾驶已退出，已放弃打舵");

            if (Math.Abs(n) < 0.02)
            {
                // 0 = 回正：作废外部目标航向（不再按老航向打舵），舵交给游戏自己回中。
                //
                // ⚠ P1-1 的**正确落法**（见 docs\AI核心审查_20261114.md P1-1）：
                //   报告建议"把 ReleaseSteeringKeys 放进 ActionGate"，但照字面改会**把打舵彻底打死**：
                //   ReleaseSteeringKeys 发的是真正的 A/D 抬起（KEYUP），而无锁注入只按不抬
                //   （TryHoldScan 按下→保持→抬起，Tick 的 SteerOneTick 也一样），
                //   所以锁内调用必然把刚刚按住的 A/D 立刻松开。
                //   正确的语义是"**谁按住、谁负责松**"再叠加"**每一拍重新决策**"：
                //   我们这里只撤销目标、不碰键盘；游戏里舵本来就会自己回中，
                //   Tick/TurnToBearing 也会在死区内一直保持 A/D 抬起。
                SetExternalTargetHeadingDeg(null);
                return (true, "已回正舵并撤销目标航向（不再继续打舵；游戏内舵自动回中）");
            }

            // P1-1: 见 docs\AI核心审查_20261114.md —— 按住时长上限从 600ms 降到 SteerTickMs（150ms）。
            // 600ms 的"长按"会被两个 150ms 的闭环（Tick / TurnToBearing）当成异常状态反复抢锁，
            // 而且按住期间没有任何中断点。现在每次只按一拍，剩下的交给闭环一拍一拍累积。
            int holdMs = (int)Math.Round(SteerMinPulseMs + (SteerTickMs - SteerMinPulseMs) * Math.Abs(n));
            byte key = n > 0 ? SCAN_D : SCAN_A;

            if (!GameInputHelper.TryHoldScan(key, holdMs, ct))
            {
                try { GameInputHelper.ReleaseAll(); }
                catch (Exception ex) { AppLog.Debug("打舵失败时抬键异常: " + ex.Message); }
                return (false, "打舵按键注入失败（已确保松开）");
            }

            // P0-1: 按完再查一次：这期间被叫停的话，键已经由停止路径抬起了
            if (StopRequested(stopEpoch))
                return (false, "打舵被紧急停止打断（舵已松开）");

            AppLog.Debug($"智驾打舵：{(n > 0 ? "右" : "左")}舵 {Math.Abs(n):0.00}，按住 {holdMs}ms");
            return (true, $"已{(n > 0 ? "右" : "左")}打舵 {Math.Abs(n) * 100:0}%（按住 {holdMs}ms）");
        }
        catch (OperationCanceledException)
        {
            // P1-1: 松舵放到锁**外**（见上面 n≈0 分支的说明：ReleaseSteeringKeys 会真的抬起 A/D，
            // 放在锁内会把别的控制源正在按的那一下提前松开）。
            try { GameInputHelper.ReleaseSteeringKeys(); }
            catch (Exception ex) { AppLog.Debug("打舵取消时松舵失败: " + ex.Message); }
            return (false, "打舵已取消，舵已松开");
        }
        finally
        {
            ActionGate.Release();
        }
    }

    /// <summary>
    /// 持续转向控制器：以 <see cref="SteerTickMs"/> 为一拍反复「按住 A/D 一小段 → 松手复测」，
    /// 直到航向进入死区并稳定 <see cref="SteerSettleTicks"/> 拍，或超过 <see cref="SteerMaxDurationMs"/>。
    ///
    /// 要点：
    ///   · 每拍都重新读真实航向（模组 motion / 位置差分），不是开环按死；
    ///   · 误差越大按住越久（P 控制），接近目标自动缩短，避免过冲来回摆；
    ///   · 死区内立刻松手让舵回中；
    ///   · 超时/取消/异常一律松手并清掉外部目标，绝不留一个"永远朝旧目标打舵"的僵尸状态。
    /// 成功时外部目标航向会保留（船之后继续按这个航向走）。
    /// </summary>
    public static async Task<(bool Ok, string Message)> TurnToBearingAsync(double bearingDeg, int timeoutMs = 0,
                                                                          int stopEpoch = int.MinValue,
                                                                          CancellationToken ct = default)
    {
        if (!Engaged) return (false, "自动驾驶未接管，拒绝打舵");
        if (EmergencyStopped) return (false, "紧急停止已触发，拒绝打舵");
        if (!double.IsFinite(bearingDeg)) return (false, "目标航向不是有效数字");

        double target = NormalizeBearing360(bearingDeg);
        if (timeoutMs <= 0) timeoutMs = SteerMaxDurationMs;
        SetExternalTargetHeadingDeg(target);   // 外部目标优先于 CourseAdvisor 的自动航向

        var started = DateTime.UtcNow;
        int settleTicks = 0;
        int unknownHeadingTicks = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                // P0-1: 见 docs\AI核心审查_20261114.md —— 每拍第一件事：停止代号 / 急停 / 是否还接管。
                // 原来这里两条 return 都是**裸返回**（既不抬键也不清外部目标），
                // 急停之后 A/D 可能还按着，下一拍又照着旧目标继续打舵 —— 这才是"船一直转圈"的直接原因。
                if (StopRequested(stopEpoch))
                {
                    try { GameInputHelper.ReleaseSteeringKeys(); }
                    catch (Exception ex) { AppLog.Debug("转向停止时松舵失败: " + ex.Message); }
                    SetExternalTargetHeadingDeg(null);
                    return (false, "转向被紧急停止打断，舵已松开");
                }
                if (!Engaged)
                {
                    try { GameInputHelper.ReleaseSteeringKeys(); }
                    catch (Exception ex) { AppLog.Debug("退出接管时松舵失败: " + ex.Message); }
                    SetExternalTargetHeadingDeg(null);
                    return (false, "自动驾驶已退出，已松手");
                }
                if ((DateTime.UtcNow - started).TotalMilliseconds > timeoutMs)
                {
                    GameInputHelper.ReleaseSteeringKeys();
                    SetExternalTargetHeadingDeg(null);   // 超时还留着目标，Tick 会一直朝它打舵
                    return (false, $"转向超时（{timeoutMs / 1000.0:0.#} 秒内没到 {target:0}°，已松手）");
                }

                SteerStep step;
                await ActionGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // P0-1: 见 docs\AI核心审查_20261114.md —— 等锁期间可能已被叫停，拿到锁先复查再按键
                    if (StopRequested(stopEpoch))
                    {
                        SetExternalTargetHeadingDeg(null);
                        return (false, "转向被紧急停止打断，舵已松开");
                    }
                    step = SteerOneTick(target, ct);
                }
                finally { ActionGate.Release(); }

                // P0-1: 见 docs\AI核心审查_20261114.md —— 注入失败立即全量抬键（可能卡住了 A/D），
                // 并按驱动的连续失败规则自动急停；这里不再用"失败=业务失败"的口径糊过去
                if (step.KeyFailed)
                {
                    try { GameInputHelper.ReleaseAll(); }
                    catch (Exception ex) { AppLog.Debug("转向注入失败时抬键异常: " + ex.Message); }
                    NoteKeyResult(false);
                    SetExternalTargetHeadingDeg(null);
                    return (false, "转向按键注入失败（已强制松开所有按键）");
                }

                double err = step.Err;
                if (double.IsFinite(err))
                {
                    unknownHeadingTicks = 0;
                    if (Math.Abs(err) <= SteerDeadZoneDeg)
                    {
                        if (++settleTicks >= SteerSettleTicks)
                            return (true, $"已到达航向 {target:0}°（当前 {step.Heading:0}°，误差 {err:0.#}°）");
                    }
                    else
                    {
                        settleTicks = 0;
                    }
                }
                else if (++unknownHeadingTicks >= 8)
                {
                    GameInputHelper.ReleaseSteeringKeys();
                    SetExternalTargetHeadingDeg(null);
                    return (false, "估算不出当前航向（船可能停着），无法转向");
                }

                // 补齐节奏：一拍 = 按键时长 + 复测等待
                await Task.Delay(Math.Max(20, SteerTickMs - step.HoldMs), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            GameInputHelper.ReleaseSteeringKeys();
            SetExternalTargetHeadingDeg(null);
            return (false, "转向已取消，舵已松开");
        }
        catch (Exception ex)
        {
            try { GameInputHelper.ReleaseAll(); }
            catch (Exception ex2) { AppLog.Debug("转向异常时抬键失败: " + ex2.Message); }
            SetExternalTargetHeadingDeg(null);
            AppLog.Warn("持续转向异常: " + ex.Message);
            return (false, "转向失败：" + ex.Message);
        }
    }

    /// <summary>
    /// 停船：按档位差**精确点按** S 到 0 档（不会一路按到倒车档），然后松舵 + 释放所有按键。
    /// 注意 WoWS 里 S 是"减速/倒车"：从 2 档按一下到 1 档、再按一下到 0 档，再按才会进倒车，
    /// 所以这里只按 diff = 0 - 当前 的次数，绝不"多按几下求稳"。
    /// </summary>
    public static async Task<(bool Ok, string Message)> StopShipAsync(int stopEpoch = int.MinValue,
                                                                     CancellationToken ct = default)
    {
        // P0-1: 见 docs\AI核心审查_20261114.md —— 停车第一步永远是先抬键（不等 ActionGate）。
        // 以前这里上来就 SetThrottleGearAsync(0)，要先抢 ActionGate，而正在跑的转向循环拿着锁、
        // 用的又是短轮内不会取消的会话 ct，于是抬键要等那个循环自然结束（最长 6 秒）。
        try { GameInputHelper.ReleaseAll(); }
        catch (Exception ex) { AppLog.Debug("停车第一步抬键失败: " + ex.Message); }
        try { GameInputHelper.ReleaseSteeringKeys(); }
        catch (Exception ex) { AppLog.Debug("停车第一步松舵失败: " + ex.Message); }

        string throttleMsg;
        bool throttleOk;
        try
        {
            var (ok, msg) = await SetThrottleGearAsync(0, stopEpoch, ct).ConfigureAwait(false);
            throttleOk = ok;
            throttleMsg = msg;
        }
        catch (Exception ex)
        {
            throttleOk = false;
            throttleMsg = "油门归零失败：" + ex.Message;
        }

        // 回正舵 + 全量释放（含 W/A/S/D/Alt 等），异常路径也一定执行
        try { GameInputHelper.ReleaseSteeringKeys(); }
        catch (Exception ex) { AppLog.Debug("停车时松舵失败: " + ex.Message); }
        try { GameInputHelper.ReleaseAll(); }
        catch (Exception ex) { AppLog.Warn("停车时全量抬键失败: " + ex.Message); }

        AppLog.Info($"智驾停车：{throttleMsg}（所有按键已释放）");
        return (throttleOk, $"已停车：{throttleMsg}；舵已回正，所有按键已释放");
    }

    /// <summary>用户/智驾设置外部目标航向（度）。传 null 清除，回退到 CourseAdvisor 的自动航向。</summary>
    public static void SetExternalTargetHeadingDeg(double? bearingDeg)
    {
        if (bearingDeg is not double b || !double.IsFinite(b))
        {
            if (!double.IsNaN(_externalTargetHeadingDeg))
            {
                _externalTargetHeadingDeg = double.NaN;
                AppLog.Info("智驾：已清除外部目标航向，恢复建议航线");
            }
            return;
        }

        double normalized = NormalizeBearing360(b);
        _externalTargetHeadingDeg = normalized;
        AppLog.Info($"智驾：外部目标航向 {normalized:0}°（优先于建议航线）");
    }

    /// <summary>
    /// 紧急停止：立刻 ReleaseAll + 顶停止代号 + 退出接管 + 上锁。任何异常/失焦/连续失败都走这里。
    /// 上锁后所有方向/油门操作立即拒绝，必须用户重新接管（<see cref="Engage"/>）才解除。
    /// 本方法是**幂等**的：已经停过再调一次仍然会再抬一遍键、再顶一次代号（F12 按住不放也安全）。
    /// </summary>
    public static void EmergencyStop(string reason)
    {
        if (!EmergencyStopped) AppLog.Warn($"自动驾驶紧急停止：{reason}");
        EmergencyStopped = true;

        // 先无条件抬键：哪怕后面的 Disengage 抛异常，键也已经松开了
        try { GameInputHelper.ReleaseAll(); }
        catch (Exception ex) { AppLog.Warn("紧急停止时抬键失败: " + ex.Message); }
        try { GameInputHelper.ReleaseSteeringKeys(); }
        catch (Exception ex) { AppLog.Debug("紧急停止时松舵失败: " + ex.Message); }

        // P0-1: 见 docs\AI核心审查_20261114.md —— 顶掉停止代号，让正在跑的智驾注入循环下一拍就放手
        NotifyStopEpochProbe();

        try { Disengage("紧急停止（" + reason + "）"); }
        catch (Exception ex) { AppLog.Warn("紧急停止退出接管失败: " + ex.Message); }
    }

    /// <summary>已经触发过一阵，避免按提示占满气泡。</summary>
    private static DateTime _lastStoppedHintAt = DateTime.MinValue;

    /// <summary>
    /// 告知停止代号校验方："有停止动作发生了"。
    /// 对方（AiInputExecutor）收到后自己 +1；这里只负责转发，不保存状态。
    /// 通过一个单独的事件避免和"是否要停"的判定混在同一个回调里。
    /// </summary>
    private static void NotifyStopEpochProbe()
    {
        try { StopEpochStopRequested?.Invoke(); }
        catch (Exception ex) { AppLog.Debug("转发停止代号失败: " + ex.Message); }
    }

    /// <summary>停止动作广播（P0-1）：智驾执行器订阅它来把停止代号 +1。</summary>
    public static event Action? StopEpochStopRequested;

    /// <summary>
    /// 紧急停止之后的"看得见"的提示（P0-2）。
    /// 以前 F12 急停只写一行 AppLog，玩家在游戏里根本看不到，只会觉得"船突然不动了、之后也不动了"。
    /// 现在 F12 急停（游戏窗口在前台的正常情况）会弹一条**危急气泡**，告诉玩家怎么解除。
    /// 必须在 Disengage 之后调：Disengage 会发射 StatusChanged，别让两条提示互相盖。
    /// </summary>
    private static void HintEmergencyStop(string reason)
    {
        var now = DateTime.Now;
        if ((now - _lastStoppedHintAt).TotalSeconds < 2) return;   // 按住 F12 时别刷屏
        _lastStoppedHintAt = now;

        try
        {
            var owner = System.Windows.Application.Current?.MainWindow;
            if (owner != null && TryShowCriticalBubble(owner, reason)) return;
        }
        catch (Exception ex) { AppLog.Debug("紧急停止气泡失败: " + ex.Message); }
    }

    /// <summary>
    /// 用主窗口（ShellWindow）手里的 <c>BubblePresenter</c> 弹一条危急气泡。
    /// 为什么用反射：BubblePresenter 只有实例、没有静态入口，而它唯一的实例是 ShellWindow 的私有字段；
    /// 这里的宿主是 AutoPilotDriver，属于 Services 层，不能反向 new 一个窗口级 presenter
    /// （那样气泡不会跟主窗口的开关/缩放联动）。反射失败时退回日志，不影响停车。
    /// 正确的长期修法是给 BubblePresenter 加一个静态入口，但那要改 Views/，不在本次范围。
    /// </summary>
    private static bool TryShowCriticalBubble(System.Windows.Window owner, string reason)
    {
        var field = owner.GetType().GetField("_bubbles",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        if (field?.GetValue(owner) is not BubblePresenter presenter) return false;

        presenter.ShowCritical("已紧急停止（Ctrl+Shift+F12）",
            "所有按键已抬起，自动驾驶已退出：" + reason,
            "确认安全后按 Ctrl+Alt+F9 重新接管；船上的一切现在都由你控制");
        return true;
    }

    /// <summary>解除紧急停止锁。只由用户重新接管触发（见 <see cref="Engage"/>）。</summary>
    public static void ClearEmergencyStop()
    {
        if (!EmergencyStopped) return;
        EmergencyStopped = false;
        _consecutiveKeyFailures = 0;
        AppLog.Info("自动驾驶：紧急停止锁已解除（等待重新接管）");
    }

    /// <summary>记录一次按键结果：连续失败 3 次立刻紧急停止（上锁 + 松手）。</summary>
    private static void NoteKeyResult(bool ok)
    {
        if (ok)
        {
            _consecutiveKeyFailures = 0;
            return;
        }
        if (++_consecutiveKeyFailures >= 3)
            EmergencyStop("连续 3 次按键注入失败");
    }

    /// <summary>转向控制器单拍的结果。</summary>
    private readonly struct SteerStep
    {
        /// <summary>本拍确实按了 A/D。</summary>
        public bool Executed { get; init; }
        /// <summary>误差在死区内，已松手。</summary>
        public bool InDeadZone { get; init; }
        /// <summary>按键注入失败。</summary>
        public bool KeyFailed { get; init; }
        /// <summary>误差角（度，正 = 目标在右）。NaN = 航向未知。</summary>
        public double Err { get; init; }
        /// <summary>本拍按键时长（毫秒）。</summary>
        public int HoldMs { get; init; }
        /// <summary>本拍读到的航向。</summary>
        public double? Heading { get; init; }
    }

    /// <summary>
    /// 转向控制器的一拍：算误差 → 决定按 A/D 还是松手。
    /// 误差越大按住越久（60ms~<see cref="SteerTickMs"/>，P 控制），死区 ±<see cref="SteerDeadZoneDeg"/>°。
    /// 调用方必须已持有 <see cref="ActionGate"/>。
    /// </summary>
    private static SteerStep SteerOneTick(double targetBearingDeg, CancellationToken ct)
    {
        double? heading = CurrentBearingDeg;
        if (heading is not double h)
            return new SteerStep { Err = double.NaN };

        double err = NormalizeAngle(targetBearingDeg - h);
        if (Math.Abs(err) <= SteerDeadZoneDeg)
        {
            // 死区：松开 A/D，游戏里舵会自己回中
            GameInputHelper.ReleaseSteeringKeys();
            return new SteerStep { InDeadZone = true, Err = err, Heading = h };
        }

        byte key = err > 0 ? SCAN_D : SCAN_A;   // 目标在右 → 右舵；在左 → 左舵
        int holdMs = Math.Clamp((int)Math.Round(Math.Abs(err) * SteerPulseMsPerDegree),
                                SteerMinPulseMs, SteerTickMs);
        if (!GameInputHelper.TryHoldScan(key, holdMs, ct))
            return new SteerStep { KeyFailed = true, Err = err, Heading = h, HoldMs = holdMs };

        return new SteerStep { Executed = true, Err = err, Heading = h, HoldMs = holdMs };
    }

    /// <summary>
    /// 模组 motion 给出的真实运动方向（罗盘度，0=北）。探针 v15 起就有这个字段，
    /// 比位置差分更快更稳；缺失/无效时返回 null。
    /// </summary>
    private static double? TryReadModHeading()
    {
        var me = _probe?.Me;
        if (me?.HeadingDeg is double h && double.IsFinite(h))
            return NormalizeBearing360(h);
        return null;
    }

    /// <summary>把任意角度折算到 0~360 罗盘度。</summary>
    private static double NormalizeBearing360(double deg)
    {
        deg %= 360;
        if (deg < 0) deg += 360;
        return deg;
    }

    private static void ToggleEngagedSafely()
    {
        try
        {
            var msg = Toggle();
            Emit(msg);
        }
        catch (Exception ex)
        {
            AppLog.Warn("切换自动驾驶失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 解析 "ctrl+alt+f9" / "alt+f9" / "f10" 这类热键文本（与 HotkeyManager 的写法一致）。
    /// 解析失败返回 null（此时轮询通道不工作，只靠 RegisterHotKey）。
    /// </summary>
    private static (uint Mods, int Vk)? ParseHotkey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        uint mods = 0;
        int vk = 0;
        foreach (var raw in text.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var s = raw.Trim().ToLowerInvariant();
            switch (s)
            {
                case "ctrl":
                case "control": mods |= 0x0002; break;      // MOD_CONTROL
                case "alt": mods |= 0x0001; break;
                case "shift": mods |= 0x0004; break;
                case "win": mods |= 0x0008; break;
                default:
                    if (s.Length == 1 && s[0] >= 'a' && s[0] <= 'z') vk = char.ToUpperInvariant(s[0]);
                    else if (s.Length is >= 2 and <= 3 && s[0] == 'f'
                             && int.TryParse(s[1..], out var fn) && fn is >= 1 and <= 24)
                        vk = 0x6F + fn;                            // F1=0x70
                    break;
            }
        }
        return vk == 0 ? null : (mods, vk);
    }

    /// <summary>修饰键必须精确匹配（注册的是 Ctrl+Alt+F9，就不能被裸 F9 触发）。</summary>
    private static bool IsHotkeyDown((uint Mods, int Vk) hk)
    {
        if ((GetAsyncKeyState(hk.Vk) & 0x8000) == 0) return false;
        bool ctrl = (GetAsyncKeyState(0x11) & 0x8000) != 0;
        bool alt = (GetAsyncKeyState(0x12) & 0x8000) != 0;
        bool shift = (GetAsyncKeyState(0x10) & 0x8000) != 0;
        bool win = ((GetAsyncKeyState(0x5B) | GetAsyncKeyState(0x5C)) & 0x8000) != 0;
        if (((hk.Mods & 0x0002) != 0) != ctrl) return false;
        if (((hk.Mods & 0x0001) != 0) != alt) return false;
        if (((hk.Mods & 0x0004) != 0) != shift) return false;
        if (((hk.Mods & 0x0008) != 0) != win) return false;
        return true;
    }

    /// <summary>紧急停止：Ctrl+Shift+F12 三个键同时按下。裸 F12 留给游戏快捷消息。</summary>
    private static bool EmergencyHotkeyDown()
        => (GetAsyncKeyState(VK_F12) & 0x8000) != 0
           && (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0
           && (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;

    /// <summary>是否检测到玩家自己在操作（用来立刻让出控制权）。</summary>
    private static bool UserTouchedControls()
    {
        // 接管后 1.5 秒内不判：玩家可能还按着 W 触发接管，
        // 否则会出现"刚说已接管，下一拍就退出"的假失败。
        if ((DateTime.Now - _engagedAt).TotalSeconds < 1.5) return false;

        foreach (int vk in new[] { VK_W, VK_A, VK_S, VK_D, VK_ESCAPE, VK_SPACE })
        {
            if ((GetAsyncKeyState(vk) & 0x8000) != 0) return true;
        }
        return false;
    }

    /// <summary>
    /// 用**位置变化**估算当前实际航向。
    ///
    /// 为什么不读 yaw：探针里的 gd_yaw 语义（弧度/符号/是否含船体偏移）没验证过，
    /// 用错了会把船转向反方向。位置差分是"事实"，不依赖任何未验证的字段。
    /// 需要至少 1.5 秒、位移超过阈值才认为在移动。
    /// </summary>
    private static double? EstimateHeading(ProbeDataMonitor.ProbeShip me, DateTime now)
    {
        if (me.MapX is not double x || me.MapY is not double y) return null;

        _track.Enqueue((now, x, y));
        while (_track.Count > 0 && (now - _track.Peek().At).TotalSeconds > 6) _track.Dequeue();

        if (_track.Count < 5) return null;
        var first = _track.Peek();
        var last = _track.Last();
        double dx = last.X - first.X;
        double dy = last.Y - first.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);

        // 位移太小说明船还没动起来（刚接管/刚起步）。
        //
        // 阈值原来是 0.004（归一化图坐标）：按 12km 图算 ≈ 48m/4s ≈ 23 节，
        // 也就是**航速低于 23 节的船永远估不出航向、永远不转向**（战列舰/慢速船直接失效）。
        // 现在降到 0.0012（≈14m/6s ≈ 4.5 节），并拉长窗口到 6 秒提高稳定性。
        if (dist < 0.0012) return null;

        double deg = Math.Atan2(dx, -dy) * 180.0 / Math.PI;   // 地图 +Y 向南 → 北 = -Y
        if (deg < 0) deg += 360;
        _lastHeadingDeg = deg;
        return deg;
    }

    private static double NormalizeAngle(double deg)
    {
        while (deg > 180) deg -= 360;
        while (deg < -180) deg += 360;
        return deg;
    }
}
