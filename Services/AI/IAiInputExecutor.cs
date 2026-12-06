using System.Threading;
using System.Threading.Tasks;

namespace WoWSBattleAssistant.Services.AI;

/// <summary>一次游戏内操作的结果。给模型看的是 <see cref="Message"/>，必须是能直接读的一句中文。</summary>
public sealed class AiActionResult
{
    public bool Ok { get; init; }
    public string Message { get; init; } = "";

    /// <summary>
    /// 「硬失败」：只有**按键注入失败 / 内部异常**才置 true，用来累计
    /// <see cref="AiInputExecutor"/> 的连续失败自动上锁。
    /// P0-9: 见 docs\AI核心审查_20261114.md —— 转向超时、读不到航向、节流这类**业务性失败**
    /// 是人类也会遇到的正常情况，绝不能让它们把智驾锁死。
    /// </summary>
    public bool IsHardFailure { get; init; }

    public static AiActionResult Success(string msg) => new() { Ok = true, Message = msg };
    public static AiActionResult Fail(string msg) => new() { Ok = false, Message = msg };

    /// <summary>注入失败 / 异常：计入连续失败。</summary>
    public static AiActionResult HardFail(string msg) => new() { Ok = false, Message = msg, IsHardFailure = true };
}

/// <summary>
/// 智驾指令执行器（唯一允许「写游戏」的入口）。
///
/// 【红线】只做**输入注入**（SendInput 键鼠，和真人同源），
/// 绝不构造/重放发给服务器的协议包 —— 那是伪造协议、必被封，且我们不碰网络层。
///
/// 【安全闸门】实现方必须自行保证：
///   · 不在对局中 / 游戏窗口失焦 / 处于菜单界面 → 一律返回 Fail，不按键
///   · 所有按键走 try/finally 释放，绝不把 W/A/S/D 按住不放
///   · 连续失败 N 次 → 自动 <see cref="StopAsync"/> 并上锁，等人重新启用
///   · 紧急停止（Ctrl+Shift+F12）一旦按下，所有操作立即拒绝
/// </summary>
public interface IAiInputExecutor
{
    /// <summary>当前是否允许执行（对局中 + 窗口在前台 + 未被紧急停止 + 用户已开启智驾）。</summary>
    bool CanOperate { get; }

    /// <summary>不允许操作时的原因（给模型/日志看）。</summary>
    string BlockReason { get; }

    /// <summary>设定油门档位：-1 后退一档 / 0 停车 / 1~4 前进一~四档（游戏里就是 W 连按次数与 S）。</summary>
    Task<AiActionResult> SetThrottleAsync(int gear, CancellationToken ct = default);

    /// <summary>打舵：-1 满左舵 … +1 满右舵，0 回正。内部换算成按住 A/D 的时长。</summary>
    Task<AiActionResult> SetRudderAsync(double normalized, CancellationToken ct = default);

    /// <summary>朝某个罗盘方位（0~360，正北=0，顺时针）按住转向，直到接近或超时。</summary>
    Task<AiActionResult> TurnToBearingAsync(double bearingDeg, CancellationToken ct = default);

    /// <summary>停船并回正舵（松油门 + 释放所有按键）。</summary>
    Task<AiActionResult> StopAsync(CancellationToken ct = default);

    /// <summary>主炮齐射一次。</summary>
    Task<AiActionResult> FireMainGunAsync(CancellationToken ct = default);

    /// <summary>切换弹种：ap / he / sap / torpedo。</summary>
    Task<AiActionResult> SelectAmmoAsync(string ammo, CancellationToken ct = default);

    /// <summary>发射鱼雷：窄角 / 宽角 / 单发。</summary>
    Task<AiActionResult> LaunchTorpedoAsync(string spread, CancellationToken ct = default);

    /// <summary>使用消耗品槽位（1~5）。</summary>
    Task<AiActionResult> UseConsumableAsync(int slot, CancellationToken ct = default);

    /// <summary>把视角转到指定方位（只动鼠标，不影响航向）。</summary>
    Task<AiActionResult> LookAtBearingAsync(double bearingDeg, CancellationToken ct = default);

    /// <summary>锁定目标（TTaro/游戏内 X 键）。</summary>
    Task<AiActionResult> LockTargetAsync(long vehicleId, CancellationToken ct = default);
}
