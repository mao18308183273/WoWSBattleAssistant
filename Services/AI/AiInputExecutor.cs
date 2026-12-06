using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using WoWSBattleAssistant.Models;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>
/// 智驾指令执行器：把 <see cref="IAiInputExecutor"/> 的语义翻译成**键鼠注入**。
///
/// 【红线】只做输入注入（SendInput 键鼠，和真人同源），
/// 绝不读游戏内存、绝不构造/重放发给服务器的协议包 —— 那属于伪造协议。
///
/// 【分层】
///   · 本类只负责**安全闸门**（对局中 / 前台 / 已接管 / 未紧急停止 / 连续失败上锁）
///     和"指令 → 动作"的翻译；
///   · 方向/油门的实际控制律在 <see cref="AutoPilotDriver"/>（和它自己的 Tick 共用一套实现，
///     保证不会两个控制源同时按住方向键）；键鼠注入在 <see cref="GameInputHelper"/>。
///
/// 【本版范围】用户明确要求：只做**方向驾驶**。
/// 自动开火 / 预判瞄准 / 消耗品这一批先空着：<see cref="AllowWeapons"/> 默认 false，
/// 关闭时武器相关指令一律返回「武器操作已禁用」，一根手指都不动。
/// </summary>
public sealed class AiInputExecutor : IAiInputExecutor
{
    private readonly Func<AppSettings> _settings;
    private readonly Func<bool> _inBattle;

    /// <summary>连续失败次数（达到 <see cref="MaxConsecutiveFailures"/> 自动上锁）。</summary>
    private int _consecutiveFailures;

    /// <summary>是否已被连续失败自动上锁（要用户重新接管并调 <see cref="Unlock"/> 才解除）。</summary>
    private volatile bool _locked;

    /// <summary>上锁 / 置位用的同一把锁（P0-9：_locked 与计数必须原子地一起改）。</summary>
    private readonly object _lockGate = new();

    /// <summary>
    /// 【P0-1/P0-2】停止代号：任何"停止"动作（F12 紧急停止、自动上锁、stop 工具、异常兜底）
    /// 都先 +1。所有按键注入循环（油门点按 / 打舵 / 转向 / 武器）**每一拍**都重新读这个字段，
    /// 一旦发现和自己开始时拿到的号码不同，立刻 ReleaseAll 并返回 —— 这就是"操作进行中也能被叫停"。
    /// volatile 保证别的线程（AutoPilotDriver.Tick 定时器 / 气泡线程）加完马上可见。
    /// </summary>
    private volatile int _stopEpoch;

    /// <summary>连续失败达到这个次数就自动上锁并停车。</summary>
    private const int MaxConsecutiveFailures = 3;

    /// <summary>
    /// 闸门额外要求：用户必须先在设置里打开「AI 智驾」（<see cref="AppSettings.EnableAiPilot"/>，默认 false）。
    /// P0-3: 见 docs\AI核心审查_20261114.md —— 独立开关，不再借用 WASD 自动驾驶的那个开关。
    /// </summary>
    private bool UserAllowed => _settings()?.EnableAiPilot == true;

    /// <summary>转向指令的默认超时（毫秒）：给定航向 6 秒还转不到就 Fail 并松手。</summary>
    private const int TurnTimeoutMs = 6000;

    /// <summary>鼠标像素 / 航向度 的粗换算系数（WoWS 默认视角灵敏度下的经验值，仅用于转视角）。</summary>
    public static double MousePixelsPerDegree = 3.5;

    /// <summary>两次武器/消耗品操作之间的最小间隔（毫秒），避免连点被游戏当成长按。</summary>
    public static int WeaponCooldownMs = 350;

    /// <summary>上次武器/鼠标操作时间（节流用）。P0-6: 见 docs\AI核心审查_20261114.md —— 改 static：注册表单例共享，实例字段等于没节流。</summary>
    private static DateTime _lastWeaponAt = DateTime.MinValue;

    /// <summary>弹种 → 扫描码。默认键位：1=AP、2=HE、3=SAP、4=鱼雷（游戏默认，可在游戏内改键）。</summary>
    private static readonly Dictionary<string, byte> AmmoScanMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ap"] = GameInputHelper.SCAN_1,
        ["he"] = GameInputHelper.SCAN_2,
        ["sap"] = GameInputHelper.SCAN_3,
        ["torpedo"] = GameInputHelper.SCAN_4,
    };

    /// <param name="settings">取当前设置（用于判断用户是否开启智驾）。</param>
    /// <param name="inBattle">是否在对局中（由调用方接探针，例如 ProbeDataMonitor.HasLiveData 且自己还活着）。</param>
    public AiInputExecutor(Func<AppSettings> settings, Func<bool> inBattle)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _inBattle = inBattle ?? throw new ArgumentNullException(nameof(inBattle));
    }

    /// <summary>用探针直接构造（对局中 = 有实时数据且自己还活着），供接线时少写两个 lambda。</summary>
    public static AiInputExecutor CreateForProbe(ProbeDataMonitor probe, Func<AppSettings> settings)
    {
        if (probe is null) throw new ArgumentNullException(nameof(probe));
        return new AiInputExecutor(settings, () => probe.HasLiveData && probe.Me is { IsAlive: true });
    }

    // ================================================================ 与 AutoPilotDriver 的停止联动（P0-1）
    //
    // 两个方向：
    //   · 驱动 → 执行器：驱动里发生急停（F12 / 失焦 / 阵亡 / 连续注入失败）时，
    //     通过 StopEpochStopRequested 事件通知执行器把停止代号 +1；
    //   · 执行器 → 驱动：驱动里的每个注入循环每拍调用 StopEpochProbe 回调，问"我还能继续按吗"。
    // 两者都在静态构造里各挂一次（用 -=/+= 保证重复 new 也不会重复订阅）。

    static AiInputExecutor()
    {
        try
        {
            AutoPilotDriver.StopEpochProbe += EpochStillValid;
            AutoPilotDriver.StopEpochStopRequested += OnDriverStopRequested;
        }
        catch (Exception ex)
        {
            AppLog.Warn("智驾执行器：注册停止代号联动失败（F12 仍会直接 ReleaseAll，但循环要下一轮才察觉）：" + ex.Message);
        }
    }

    /// <summary>驱动每拍问：这个代号还有效吗（返回 true = 继续按）。</summary>
    private static bool EpochStillValid(int epoch) => !StopRequestedSince(epoch);

    /// <summary>驱动发生了停止动作：把号顶掉，在跑的注入循环下一拍就退出。</summary>
    private static void OnDriverStopRequested()
    {
        try
        {
            Interlocked.Increment(ref _sharedStopEpoch);
            GameInputHelper.ReleaseAll();
        }
        catch (Exception ex) { AppLog.Debug("响应驱动停止时抬键失败: " + ex.Message); }
    }

    /// <summary>
    /// 武器/消耗品开关。**默认 false** —— 用户要求先空着，只做方向驾驶。
    /// 打开后才会真的注入开火/切弹/鱼雷/消耗品/锁定这些键鼠操作。
    /// </summary>
    public bool AllowWeapons { get; set; }

    /// <summary>是否因连续失败被自动上锁（上锁后所有操作一律拒绝）。</summary>
    public bool Locked => _locked;

    /// <summary>当前连续失败次数（排障用）。</summary>
    public int ConsecutiveFailures => Volatile.Read(ref _consecutiveFailures);

    /// <inheritdoc />
    public bool CanOperate => EvaluateGate().Ok;

    /// <inheritdoc />
    public string BlockReason
    {
        get
        {
            var gate = EvaluateGate();
            return gate.Ok ? "" : gate.Reason;
        }
    }

    // ================================================================ 安全闸门

    /// <summary>
    /// 统一安全闸门：已上锁 / 紧急停止 / 对局中 / 已接管 / **用户已开启 AI 智驾** / 游戏窗口在前台。
    /// 注意这里**故意不看 <see cref="AppSettings.EnableAutoPilotWasd"/>，也不再要求 Engaged 之前先看它** ——
    /// P0-3: 见 docs\AI核心审查_20261114.md —— 以前读 WASD 开关，导致"用户关掉 WASD 自动驾驶后
    /// 智驾写操作依然全通"，而且任何一次写操作都会反过来把玩家的 WASD 自动驾驶踢掉。
    /// </summary>
    private (bool Ok, string Reason) EvaluateGate()
    {
        RefreshLockState();

        if (_locked)
            return (false, "连续按键失败已自动上锁；请先重新接管（Ctrl+Alt+F9）再启用智驾");
        if (AutoPilotDriver.EmergencyStopped)
            return (false, "紧急停止已触发（Ctrl+Shift+F12）；请重新接管智驾");
        if (!_inBattle())
            return (false, "不在对局中");
        if (!AutoPilotDriver.Engaged)
            return (false, "自动驾驶未接管（先按接管热键）");
        if (!UserAllowed)
            return (false, "用户未开启 AI 智驾（设置 → AI 设置 → 允许 AI 接管方向与油门，默认关闭）");

        var hwnd = GameInputHelper.FindGameWindow();
        if (hwnd == IntPtr.Zero)
            return (false, "没找到《战舰世界》窗口");
        if (!WindowCaptureService.IsForeground(hwnd))
            return (false, "游戏窗口不在前台（后台注入会落到底下窗口）");

        return (true, "");
    }

    /// <summary>闸门不通过时直接返回 Fail（给各方法用的快捷方式）。</summary>
    private AiActionResult? CheckGate()
    {
        var gate = EvaluateGate();
        return gate.Ok ? null : AiActionResult.Fail(gate.Reason);
    }

    // ================================================================ 停止代号（P0-1）
    //
    // 「任何时刻按 F12 或任何异常路径都能立刻松手」的落地方式：
    //   · 注入前先拿一个号码，循环里每拍比对；
    //   · 任何停止动作都先 ReleaseAll（不排队、不等锁），再 +1 让在跑的循环赶紧退出。
    // 这一组方法是 static：AutoPilotDriver.Tick 里的 F12 通道也要能叫停这些循环。

    /// <summary>当前停止代号（只看不改，排障用）。</summary>
    internal static int CurrentStopEpoch => Volatile.Read(ref _sharedStopEpoch);

    /// <summary>
    /// 进程级停止代号。**必须 static**：
    ///   · 注册表是单例、执行器可能被 new 多次，但按键只有一套（SendInput），停止信号必须全局唯一；
    ///   · AutoPilotDriver.Tick 的 F12 通道（另一个类）也要能把号往上顶；
    ///   · 每次接管（EngageCount 变化）自动 +1，上一轮残留的循环必然失效，不会跨轮误放行。
    /// </summary>
    private static int _sharedStopEpoch;

    /// <summary>上一次同步的接管计数（接管变了说明上一轮的循环全部作废）。</summary>
    private static int _stopEpochEngage;

    /// <summary>
    /// 复核停止代号：接管计数变过、或号被顶过，就 +1 并返回 true（调用方据此放弃按键）。
    /// 注入循环每拍开头都调一次。
    /// </summary>
    internal static bool StopRequestedSince(int epoch)
    {
        SyncStopEpochWithEngage();
        if (Volatile.Read(ref _sharedStopEpoch) == epoch && !AutoPilotDriver.EmergencyStopped) return false;
        // P0-1: 见 docs\AI核心审查_20261114.md —— 循环一旦发现号变了，第一步就是全量抬键，绝不边走边查
        try { GameInputHelper.ReleaseAll(); } catch (Exception ex) { AppLog.Debug("停止时抬键失败: " + ex.Message); }
        return true;
    }

    /// <summary>立刻广播停止：先无条件 ReleaseAll，再 +1（顺序不能反，反了中间会留一个空窗）。</summary>
    internal static void RequestStop(string reason)
    {
        try { GameInputHelper.ReleaseAll(); }
        catch (Exception ex) { AppLog.Debug("停止时抬键失败: " + ex.Message); }
        Interlocked.Increment(ref _sharedStopEpoch);
        AppLog.Info("智驾：已广播停止（" + reason + "），所有按键已抬起");
    }

    /// <summary>接管计数变化 = 上一轮作废，把号顶上去，让残留循环立刻松手。</summary>
    private static void SyncStopEpochWithEngage()
    {
        int engage = AutoPilotDriver.EngageCount;
        if (Volatile.Read(ref _stopEpochEngage) == engage) return;
        Volatile.Write(ref _stopEpochEngage, engage);
        Interlocked.Increment(ref _sharedStopEpoch);
    }

    /// <summary>
    /// 注入前取号：顺手把上面几件事一次做完 ——
    ///   · 未接管 / 紧急停止 / 已上锁 / 用户没开智驾 → 直接返回 -1（调用方一根手指都不动）；
    ///   · 把本实例的 _stopEpoch 对齐到进程号（排障/观测用）。
    /// </summary>
    private int BeginInjection(string name)
    {
        SyncStopEpochWithEngage();
        int epoch = Volatile.Read(ref _sharedStopEpoch);
        _stopEpoch = epoch;

        // P0-1: 见 docs\AI核心审查_20261114.md —— 每个 await 之后、每次注入之前都重查这几条
        if (!AutoPilotDriver.Engaged)
            return -1;
        if (AutoPilotDriver.EmergencyStopped || _locked || !UserAllowed)
            return -1;

        AppLog.Debug($"智驾注入开始：{name}（停止代号 {epoch}）");
        return epoch;
    }

    /// <summary>带停止代号的投递：执行前后各查一次号，把"已被叫停"翻译成一句给模型看的话。</summary>
    private static AiActionResult FromDriver(int epoch, (bool Ok, string Message) result)
    {
        if (StopRequestedSince(epoch))
            return AiActionResult.Fail("操作被紧急停止/接管变更打断，按键已全部释放");
        // P0-9: 见 docs\AI核心审查_20261114.md —— 只有驱动自己说"按键注入失败"才算硬失败
        return result.Ok ? AiActionResult.Success(result.Message) : AiActionResult.Fail(result.Message);
    }

    /// <summary>
    /// 检测「用户重新接管」：EngageCount 变化（= 用户重新按了接管热键）即清空连续失败计数。
    ///
    /// P0-9: 见 docs\AI核心审查_20261114.md —— **不再**自动解锁。
    /// 以前靠"EngageCount 变没变"推断解锁，和上锁不是原子的，存在锁永远解不开的竞态；
    /// 现在解锁是显式动作（接线方在用户确认后调 <see cref="Unlock"/>）。
    /// </summary>
    private void RefreshLockState()
    {
        if (!_locked) return;
        if (AutoPilotDriver.EngageCount == _lockedAtEngageCount) return;
        if (_lockRegageHinted) return;
        _lockRegageHinted = true;
        AppLog.Info("智驾执行器：检测到用户重新接管；自动上锁仍保持（确认安全后调用 Unlock() 解锁）");
    }

    /// <summary>上锁后的"用户已重新接管"提示只打一次，避免刷屏。</summary>
    private volatile bool _lockRegageHinted;

    /// <summary>上锁时的接管计数（只用于提示"用户已经重新接管过了"，不参与解锁判断）。</summary>
    private int _lockedAtEngageCount;

    /// <summary>显式解锁（P0-9：解锁只能是显式动作，不靠计数推断）。</summary>
    public void Unlock()
    {
        lock (_lockGate)
        {
            if (!_locked) return;
            _locked = false;
            _lockRegageHinted = false;
            Interlocked.Exchange(ref _consecutiveFailures, 0);
        }
        AppLog.Info("智驾执行器：自动上锁已由用户显式解除");
    }

    /// <summary>
    /// 记录一次操作结果。**只有硬失败**（按键注入失败 / 内部异常）才累计；连续
    /// <see cref="MaxConsecutiveFailures"/> 次 → 自动上锁 + 立刻松手 + 弹气泡提示。
    ///
    /// P0-2: 见 docs\AI核心审查_20261114.md —— 不再调 AutoPilotDriver.EmergencyStop：
    /// 那会把全系统的急停位一起置上（连 F12 通道都会被自己关掉），这里只锁自己。
    /// P0-9: 业务性失败（超时/读不到航向/节流）根本不进这里，所以不会误锁。
    /// </summary>
    private void NoteResult(AiActionResult result)
    {
        // P0-9: 见 docs\AI核心审查_20261114.md —— 显式 Success / 非硬失败 都算"没出硬问题"
        if (result.Ok || !result.IsHardFailure)
        {
            Interlocked.Exchange(ref _consecutiveFailures, 0);
            return;
        }
        NoteHardFailure(result.Message);
    }

    /// <summary>记一次硬失败（内部异常等没有 AiActionResult 的路径用）。</summary>
    private void NoteHardFailure(string reason)
    {
        int n = Interlocked.Increment(ref _consecutiveFailures);
        if (n < MaxConsecutiveFailures) return;

        bool justLocked;
        int engageAtLock;
        lock (_lockGate)
        {
            // P0-9: 置位与"上锁时的接管计数"放同一把锁，避免半上锁状态
            justLocked = !_locked;
            _locked = true;
            engageAtLock = AutoPilotDriver.EngageCount;
            _lockedAtEngageCount = engageAtLock;
        }
        if (!justLocked) return;   // 已经锁着了，不重复弹窗

        AppLog.Warn($"智驾执行器：连续 {n} 次按键失败（{reason}），已自动上锁并松手");

        // P0-2: 只锁自己 + 立刻抬键 + 顶代号，让正在跑的注入循环当拍退出；不碰全系统急停位
        RequestStop("连续按键失败自动上锁");
        try { GameInputHelper.ReleaseAll(); }
        catch (Exception ex) { AppLog.Warn("智驾自动上锁时抬键失败: " + ex.Message); }

        // P0-2: 上锁必须让玩家在游戏里**看见**，只写日志等于没提示
        ShowLockBubble($"智驾连续 {n} 次按键失败，已自动上锁并松开所有按键。按 Ctrl+Alt+F9 重新接管后再启用。");

        // 油门回 0 的异步补一遍（已经不需要抢 ActionGate 了：StopCoreAsync 是先松手再降档）
        _ = Task.Run(async () =>
        {
            try { await StopCoreAsync(CancellationToken.None).ConfigureAwait(false); }
            catch (Exception ex) { AppLog.Debug("智驾自动停车兜底异常: " + ex.Message); }
        });
    }

    /// <summary>
    /// 上锁提示走气泡。注意：BubblePresenter 是**实例**（ShellWindow 私有一个），没有静态入口；
    /// 这里先试着挂到 WPF 主窗口（若主窗口正好是 ShellWindow），同时写一条 Warn 日志兜底，
    /// 接线方也可以订阅 <see cref="LockedNotice"/> 自己弹气泡。
    /// </summary>
    private static void ShowLockBubble(string detail)
    {
        try { LockedNotice?.Invoke(detail); }
        catch (Exception ex) { AppLog.Debug("智驾上锁气泡订阅者异常: " + ex.Message); }

        try
        {
            if (System.Windows.Application.Current?.MainWindow is { } mainWindow
                && TryShowBubble(mainWindow, detail))
                return;
        }
        catch (Exception ex) { AppLog.Debug("智驾上锁气泡失败: " + ex.Message); }

        AppLog.Warn("【智驾已自动上锁】" + detail);
    }

    /// <summary>借 <see cref="BubblePresenter"/> 弹一条警告气泡（不带 speak：语音播报留给用户自己决定）。</summary>
    private static bool TryShowBubble(System.Windows.Window mainWindow, string detail)
    {
        try
        {
            var field = mainWindow.GetType().GetField("_bubbles",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            if (field?.GetValue(mainWindow) is not BubblePresenter presenter) return false;
            presenter.ShowWarning("智驾已自动上锁", detail, "重新接管（Ctrl+Alt+F9）后再启用智驾；Ctrl+Shift+F12 任何时候都能紧急停止");
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Debug("智驾上锁气泡反射调用失败: " + ex.Message);
            return false;
        }
    }

    /// <summary>上锁提示的订阅入口（接线方可以用它自己弹气泡/面板，参数是给用户看的一句话）。</summary>
    public static event Action<string>? LockedNotice;

    /// <summary>闸门不通过时的一句话（给模型/日志看）。</summary>
    private string GateReasonOrUnknown()
    {
        var gate = EvaluateGate();
        return gate.Ok || string.IsNullOrWhiteSpace(gate.Reason) ? "当前不能操作（未接管/已上锁/用户未开启 AI 智驾）" : gate.Reason;
    }

    // ================================================================ 方向 / 油门

    /// <inheritdoc />
    public async Task<AiActionResult> SetThrottleAsync(int gear, CancellationToken ct = default)
    {
        if (gear is < -1 or > 4)
            return AiActionResult.Fail("油门档位必须在 -1~4 之间（-1 倒车 / 0 停船 / 1~4 前进）");

        var block = CheckGate();
        if (block is not null) return block;

        int epoch = BeginInjection("设定油门");
        if (epoch < 0) return AiActionResult.Fail(GateReasonOrUnknown());

        try
        {
            // P0-1: 见 docs\AI核心审查_20261114.md —— 驱动内部每下点按都比对 stopEpoch，F12 当拍松手
            var driverResult = await AutoPilotDriver.SetThrottleGearAsync(gear, epoch, ct).ConfigureAwait(false);
            var result = FromDriver(epoch, driverResult);
            NoteResult(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            // P0-9: 见 docs\AI核心审查_20261114.md —— 取消是业务性中断，不计入连续失败（以前这里漏锁又被当成失败）
            try { GameInputHelper.ReleaseAll(); } catch (Exception ex) { AppLog.Debug("油门取消时抬键失败: " + ex.Message); }
            return AiActionResult.Fail("油门操作已取消（按键均已释放）");
        }
        catch (Exception ex)
        {
            // P0-9: 见 docs\AI核心审查_20261114.md —— 只有走到这里的真异常才算硬失败
            var result = AiActionResult.HardFail("油门操作失败：" + ex.Message);
            NoteResult(result);
            return result;
        }
    }

    /// <inheritdoc />
    public async Task<AiActionResult> SetRudderAsync(double normalized, CancellationToken ct = default)
    {
        var block = CheckGate();
        if (block is not null) return block;
        if (!double.IsFinite(normalized))
            return AiActionResult.Fail("舵角不是有效数字");

        int epoch = BeginInjection("打舵");
        if (epoch < 0) return AiActionResult.Fail(GateReasonOrUnknown());

        // P1-1: 见 docs\AI核心审查_20261114.md —— 打舵只按住 SteerTickMs 一拍，长按交给 Tick 闭环累积
        try
        {
            var driverResult = await AutoPilotDriver.ApplyRudderAsync(normalized, epoch, ct).ConfigureAwait(false);
            var result = FromDriver(epoch, driverResult);
            NoteResult(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            try { GameInputHelper.ReleaseAll(); } catch (Exception ex) { AppLog.Debug("打舵取消时抬键失败: " + ex.Message); }
            return AiActionResult.Fail("打舵已取消（舵已松开）");
        }
        catch (Exception ex)
        {
            var result = AiActionResult.HardFail("打舵失败：" + ex.Message);
            NoteResult(result);
            return result;
        }
    }

    /// <inheritdoc />
    public async Task<AiActionResult> TurnToBearingAsync(double bearingDeg, CancellationToken ct = default)
    {
        var block = CheckGate();
        if (block is not null) return block;
        if (!double.IsFinite(bearingDeg))
            return AiActionResult.Fail("目标航向不是有效数字（0~360，正北=0，顺时针）");

        int epoch = BeginInjection("持续转向");
        if (epoch < 0) return AiActionResult.Fail(GateReasonOrUnknown());

        try
        {
            var driverResult = await AutoPilotDriver
                .TurnToBearingAsync(bearingDeg, TurnTimeoutMs, epoch, ct)
                .ConfigureAwait(false);
            var result = FromDriver(epoch, driverResult);
            NoteResult(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            try { GameInputHelper.ReleaseAll(); } catch (Exception ex) { AppLog.Debug("转向取消时抬键失败: " + ex.Message); }
            return AiActionResult.Fail("转向已取消（舵已松开）");
        }
        catch (Exception ex)
        {
            var result = AiActionResult.HardFail("转向失败：" + ex.Message);
            NoteResult(result);
            return result;
        }
    }

    /// <inheritdoc />
    public async Task<AiActionResult> StopAsync(CancellationToken ct = default)
    {
        var block = CheckGate();
        if (block is not null) return block;

        // P0-1: 见 docs\AI核心审查_20261114.md —— stop 自己也要能被叫停：先拿号再停车
        int epoch = BeginInjection("停车");
        if (epoch < 0) return AiActionResult.Fail(GateReasonOrUnknown());

        try
        {
            var result = await StopCoreAsync(ct).ConfigureAwait(false);
            if (StopRequestedSince(epoch))
                return AiActionResult.Fail("停车过程中收到紧急停止；按键已全部释放");
            NoteResult(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            try { GameInputHelper.ReleaseAll(); } catch (Exception ex) { AppLog.Debug("停车取消时抬键失败: " + ex.Message); }
            return AiActionResult.Fail("停车已取消（已尽力释放所有按键）");
        }
        catch (Exception ex)
        {
            var result = AiActionResult.HardFail("停车失败：" + ex.Message);
            NoteResult(result);
            return result;
        }
    }

    /// <summary>
    /// 停车核心：**先松手、再降档**（顺序是安全的关键），最后再兜一层全量抬键。
    ///
    /// P0-1: 见 docs\AI核心审查_20261114.md —— 以前第一件事是 StopShipAsync()，
    /// 它要抢 ActionGate；而正在跑的转向/油门循环拿着 ActionGate、用的又是短轮内不会取消的
    /// 会话 ct，于是"兜底停车"会一直等到那个循环自然结束（最长 6 秒）才抬键 ——
    /// 这段时间键还按着。现在第一条指令就是 ReleaseAll + 广播停止代号（都不经过 ActionGate），
    /// 循环下一拍就会自己放手。
    /// </summary>
    private async Task<AiActionResult> StopCoreAsync(CancellationToken ct)
    {
        // 1. 无条件先松开所有按键（不排队、不等任何锁）
        try { GameInputHelper.ReleaseAll(); }
        catch (Exception ex) { AppLog.Debug("停车第一步抬键失败: " + ex.Message); }

        // 2. 广播停止代号：正在跑的注入循环下一拍就退出，不会再按新键
        RequestStop("停车");

        // 3. 之后才降档归零。用**广播后的新代号**传进去，所以这里拿到的是"干净一次"的执行；
        //    若这期间按键注入失败，由 AutoPilotDriver 内部直接 EmergencyStop（见 SetThrottleGearAsync）
        var stop = await AutoPilotDriver.StopShipAsync(CurrentStopEpoch, ct).ConfigureAwait(false);

        // 4. 最后再兜一层，保证任何异常路径都不留按键
        try { GameInputHelper.ReleaseAll(); }
        catch (Exception ex) { AppLog.Debug("停车兜底抬键失败: " + ex.Message); }

        return new AiActionResult { Ok = stop.Ok, Message = stop.Message, IsHardFailure = !stop.Ok };
    }

    // ================================================================ 武器 / 消耗品 / 视角
    //
    // 这几项当前都受 AllowWeapons 控制，默认关闭（用户要求先空着）。
    // 打开后是"最小可用版本"：走游戏默认键位，不做弹道预判、不做目标自动选择。

    /// <inheritdoc />
    public Task<AiActionResult> FireMainGunAsync(CancellationToken ct = default)
        => WeaponAsync("主炮开火", () =>
        {
            ct.ThrowIfCancellationRequested();
            if (!GameInputHelper.ClickLeftMouse(30))
                return AiActionResult.Fail("主炮开火失败：鼠标左键注入被拒（已确保抬起）");
            return AiActionResult.Success("已点击鼠标左键（主炮齐射一次）");
        });

    /// <inheritdoc />
    public Task<AiActionResult> SelectAmmoAsync(string ammo, CancellationToken ct = default)
        => WeaponAsync("切换弹种", () =>
        {
            ct.ThrowIfCancellationRequested();
            string key = (ammo ?? "").Trim().ToLowerInvariant();
            if (!AmmoScanMap.TryGetValue(key, out byte scan))
                return AiActionResult.Fail($"未知弹种「{ammo}」；支持 ap / he / sap / torpedo");
            if (!GameInputHelper.TryTapScan(scan, 30, ct))
                return AiActionResult.Fail("切换弹种失败：按键注入被拒（已确保抬起）");
            return AiActionResult.Success($"已按数字键切换弹种「{key}」（游戏默认键位 1=AP / 2=HE / 3=SAP / 4=鱼雷）");
        });

    /// <inheritdoc />
    public Task<AiActionResult> LaunchTorpedoAsync(string spread, CancellationToken ct = default)
        => WeaponAsync("发射鱼雷", () =>
        {
            ct.ThrowIfCancellationRequested();
            // 最小版本：先用数字键切到鱼雷武器，再左键发射（扇形角度由游戏内设置决定）
            if (!GameInputHelper.TryTapScan(GameInputHelper.SCAN_4, 30, ct))
                return AiActionResult.Fail("切换鱼雷武器失败：按键注入被拒");
            if (!GameInputHelper.ClickLeftMouse(30))
                return AiActionResult.Fail("发射鱼雷失败：鼠标左键注入被拒（已确保抬起）");
            return AiActionResult.Success($"已切到鱼雷并点击左键发射（扇形「{spread}」由游戏内设置决定，本版不做角度控制）");
        });

    /// <inheritdoc />
    public Task<AiActionResult> UseConsumableAsync(int slot, CancellationToken ct = default)
        => WeaponAsync("使用消耗品", () =>
        {
            ct.ThrowIfCancellationRequested();
            if (slot is < 1 or > 5)
                return AiActionResult.Fail("消耗品槽位必须在 1~5 之间");
            // 游戏默认 Q = 使用当前消耗品；按槽位精确切槽需要游戏内绑定，本版只做 Q
            if (!GameInputHelper.TryTapScan(GameInputHelper.SCAN_Q, 30, ct))
                return AiActionResult.Fail("使用消耗品失败：按键注入被拒（已确保抬起）");
            return AiActionResult.Success($"已按 Q 使用当前消耗品（请求槽位 {slot}；精确切槽请在游戏内绑定）");
        });

    /// <inheritdoc />
    public Task<AiActionResult> LookAtBearingAsync(double bearingDeg, CancellationToken ct = default)
        => WeaponAsync("转视角", () =>
        {
            ct.ThrowIfCancellationRequested();
            if (!double.IsFinite(bearingDeg))
                return AiActionResult.Fail("视角方位不是有效数字");

            double? current = AutoPilotDriver.CurrentBearingDeg;
            if (current is not double heading)
                return AiActionResult.Fail("当前航向未知，没法换算视角需要转多少度");

            double delta = NormalizeAngle(bearingDeg - heading);
            int dx = Math.Clamp((int)Math.Round(delta * MousePixelsPerDegree), -600, 600);
            if (Math.Abs(dx) < 2)
                return AiActionResult.Success("视角已在目标方位附近，未移动鼠标");

            // 只动鼠标：不改变航向，也不碰键盘
            GameInputHelper.MoveMouseRelative(dx, 0);
            return AiActionResult.Success(
                $"已{(dx > 0 ? "右" : "左")}移鼠标 {Math.Abs(dx)} 像素（把视角转向 {bearingDeg:0}°，本版按固定灵敏度近似）");
        });

    /// <inheritdoc />
    public Task<AiActionResult> LockTargetAsync(long vehicleId, CancellationToken ct = default)
        => WeaponAsync("锁定目标", () =>
        {
            ct.ThrowIfCancellationRequested();
            // 键盘只能"锁定准星下的目标"，没有按 vehicleId 精确选目标的键位；
            // 先用 X 锁定视线中心，再由 AI 后续用转视角指令把准星压过去。
            if (!GameInputHelper.TryTapScan(GameInputHelper.SCAN_X, 30, ct))
                return AiActionResult.Fail("锁定目标失败：按键注入被拒（已确保抬起）");
            return AiActionResult.Success($"已按 X 锁定准星下的目标（车辆 {vehicleId}，无法按 id 精确定位）");
        });

    /// <summary>
    /// 武器类指令的统一包装：AllowWeapons → 闸门 → 停止代号 → 二次确认前台 → 节流 → 注入。
    /// 任何异常都不会把键鼠留在按下状态。
    ///
    /// P0-6: 见 docs\AI核心审查_20261114.md
    ///   · AllowWeapons 判断提到 CheckGate **之前**：以前闸门先过、再拒武器，而 finally 里无条件松舵，
    ///     于是"武器被禁用"时的每次调用都会把玩家/自动驾驶正在按的 A/D 强行打断；
    ///   · 删掉 finally 里的 ReleaseSteeringKeys()：武器操作本来就不按舵，在这里松舵是错的语义；
    ///   · 节流命中要记一次硬失败，否则模型无限连点时永远触发不了自动上锁。
    /// </summary>
    private async Task<AiActionResult> WeaponAsync(string name, Func<AiActionResult> action)
    {
        if (!AllowWeapons)
            return AiActionResult.Fail("武器操作已禁用（当前版本只开放方向驾驶；如需启用请打开 AllowWeapons）");

        var block = CheckGate();
        if (block is not null) return block;

        try
        {
            // 让出一次调度：缩小「检查完前台 → 真正按键」之间游戏被切走的窗口
            await Task.Yield();

            int epoch = BeginInjection(name);
            if (epoch < 0) return AiActionResult.Fail(GateReasonOrUnknown());

            var hwnd = GameInputHelper.FindGameWindow();
            if (hwnd == IntPtr.Zero || !WindowCaptureService.IsForeground(hwnd))
                return AiActionResult.Fail("游戏窗口不在前台，拒绝注入");

            var now = DateTime.UtcNow;
            if ((now - _lastWeaponAt).TotalMilliseconds < WeaponCooldownMs)
            {
                // P0-9: 节流是业务性拒绝；但"无限连点"本身是异常信号，记一次硬失败让它最终能上锁
                var throttled = AiActionResult.HardFail("操作太频繁（防止连点被游戏当成长按），请稍后再试");
                NoteResult(throttled);
                return throttled;
            }
            _lastWeaponAt = now;

            var result = action();
            if (StopRequestedSince(epoch))
                return AiActionResult.Fail("操作被紧急停止/接管变更打断");
            NoteResult(result);
            return result;
        }
        catch (OperationCanceledException)
        {
            return AiActionResult.Fail($"{name}已取消");
        }
        catch (Exception ex)
        {
            var result = AiActionResult.HardFail($"{name}失败：{ex.Message}");
            NoteResult(result);
            return result;
        }
    }

    /// <summary>把角度折算到 -180~180（用于视角方位差）。</summary>
    private static double NormalizeAngle(double deg)
    {
        while (deg > 180) deg -= 360;
        while (deg < -180) deg += 360;
        return deg;
    }
}
