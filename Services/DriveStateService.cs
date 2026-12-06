using System;

namespace WoWSBattleAssistant.Services;

/// <summary>智驾状态（只描述“现在谁在控制”，不参与控制）。</summary>
public enum DriveMode
{
    Off,
    Armed,
    Driving,
    Degraded,
    HumanOverride,
    EmergencyStop,
}

/// <summary>
/// 给左上角状态条用的快照。字符串全部由调用方组装好，Overlay 只负责显示，
/// 避免 UI 层再判断业务状态。
/// </summary>
public sealed class DriveStateSnapshot
{
    public DriveMode Mode { get; init; } = DriveMode.Off;
    public string Title { get; init; } = "手动驾驶";
    public string Detail { get; init; } = "";
    public string Footer { get; init; } = "";
    /// <summary>#RRGGBB；UI 用这个做边框/圆点颜色。</summary>
    public string Accent { get; init; } = "#5D6575";
    /// <summary>是否呼吸闪烁（只有真正在注入按键时）。</summary>
    public bool Pulse { get; init; }
    public DateTime UpdatedAt { get; init; } = DateTime.Now;
    public double DataAgeSeconds { get; init; } = 999;

    public static DriveStateSnapshot Off(string detail = "") => new()
    {
        Mode = DriveMode.Off,
        Title = "手动驾驶",
        Detail = detail,
        Footer = "AI 智驾未接管",
        Accent = "#5D6575",
    };
}

/// <summary>
/// 全局状态源：AutoPilotDriver / AiInputExecutor / ShellWindow 都往这里发，
/// 状态条只订阅这一处，避免每个窗口各自拼状态。
/// </summary>
public static class DriveStateService
{
    private static readonly object Gate = new();
    private static DriveStateSnapshot _current = DriveStateSnapshot.Off();
    private static DateTime _lastPublish = DateTime.MinValue;

    /// <summary>状态变化。事件在发布线程触发；UI 订阅方自己 Dispatcher 切线程。</summary>
    public static event Action<DriveStateSnapshot>? Changed;

    public static DriveStateSnapshot Current
    {
        get { lock (Gate) return _current; }
    }

    /// <summary>
    /// 发布状态。500ms 内相同内容不重复触发；数据年龄变化由 UI 自己按 UpdatedAt 估算，
    /// 所以不需要每 100ms 刷一次事件。
    /// </summary>
    public static void Publish(DriveStateSnapshot snapshot)
    {
        if (snapshot == null) return;

        bool changed;
        lock (Gate)
        {
            changed = _current.Mode != snapshot.Mode
                      || _current.Title != snapshot.Title
                      || _current.Detail != snapshot.Detail
                      || _current.Footer != snapshot.Footer
                      || _current.Accent != snapshot.Accent
                      || _current.Pulse != snapshot.Pulse
                      || (DateTime.Now - _lastPublish).TotalMilliseconds >= 500;

            if (!changed) return;
            _current = snapshot;
            _lastPublish = DateTime.Now;
        }

        try { Changed?.Invoke(snapshot); }
        catch (Exception ex) { AppLog.Debug("DriveState 事件订阅方异常: " + ex.Message); }
    }

    /// <summary>测试/停止时复位。</summary>
    public static void Reset(string detail = "")
        => Publish(DriveStateSnapshot.Off(detail));
}
