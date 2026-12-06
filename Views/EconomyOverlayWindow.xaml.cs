using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using WoWSBattleAssistant.Services;

namespace WoWSBattleAssistant.Views;

/// <summary>
/// 游戏内「本局收益」悬浮窗（需求 14）。
///
/// 设计取舍：
///   · **不抢焦点、不可交互**：`WS_EX_NOACTIVATE | WS_EX_TRANSPARENT`，
///     点击穿透，不会挡住瞄准；玩家在游戏里根本点不到它。
///   · 只显示两行核心数字（+ 一行"刚才那一炮"）：
///       本局：伤害 / 击沉 / 预估收益
///       场均：伤害 / 胜率（样本 N 局）
///     战斗中没人看得过来明细表。
///   · **口径**：本局伤害是 <see cref="EconomySnapshot.DealtDamage"/>（我方造成）；
///     场均伤害/胜率来自 <see cref="RevenueStats"/>，样本不足时只显示"样本不足"。
///
/// 【为什么以前数字会"停更且零线索"】
/// 旧实现整段 `catch { }`，渲染一抛（窗口已关、XAML 元素缺失、文件被占用）就静默失败，
/// 界面上表现为数字永远停在上一次的值。现在：
///   · 窗口已关闭 → 提前 return（不再对已释放的窗口做操作）；
///   · 其余异常 → AppLog.Warn 留线索，下一次 tick 仍会重试。
/// </summary>
public partial class EconomyOverlayWindow : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    /// <summary>场均统计的刷新节流（秒）。Render 每拍都可能被调，不能每次都读盘。</summary>
    private const double CareerRefreshSeconds = 15;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    /// <summary>窗口是否已关闭。关闭后 WPF 对象不可再操作，必须提前退出。</summary>
    private bool _closed;

    private RevenueCareer? _career;
    private DateTime _careerLoadedAt = DateTime.MinValue;
    private long _careerFileLength = -1;

    public EconomyOverlayWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) => ApplyOverlayStyle();
        // 关闭时打标记：Render 可能在窗口关闭后的下一拍仍被调用（ShellWindow 的定时器还在跑）
        Closed += (_, _) => _closed = true;
    }

    private void ApplyOverlayStyle()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int ex = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE,
                ex | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE);
        }
        catch (Exception ex)
        {
            AppLog.Warn("收益浮窗样式设置失败: " + ex.Message);
        }
    }

    /// <summary>
    /// 按快照刷新（由 ShellWindow 每拍调用）。
    /// 保持 2 参数签名以兼容现有调用点；场均数据由窗口自己按节流读取。
    /// </summary>
    public void Render(EconomySnapshot snap, bool estimated) => Render(snap, estimated, null);

    /// <summary>
    /// 按快照刷新，并可选地传入已算好的场均统计（避免重复读盘）。
    /// </summary>
    public void Render(EconomySnapshot snap, bool estimated, RevenueCareer? career)
    {
        // 窗口已关闭：提前 return，别在已释放的 HWND / 已释放的 WPF 元素上做任何事
        if (_closed) return;

        try
        {
            if (!IsLoaded) return;   // 还没 Show 出来（ShellWindow 刚 new 出来时）

            // ---- 第一行：本局（伤害 = 我方造成，不是全场总伤）----
            double net = snap.CreditsNet;
            TxtNow.Text = $"本局：伤害 {snap.DealtDamage:0} ｜ 击沉 {snap.Kills} ｜ " +
                          $"预估收益 {(net >= 0 ? "+" : "")}{net:0} 银币";
            TxtNow.Foreground = new SolidColorBrush(net >= 0
                ? Color.FromRgb(0x4A, 0xDE, 0x80)
                : Color.FromRgb(0xF8, 0x71, 0x71));

            // ---- 第二行：场均（样本不足时只说样本不足，不给误导性平均值）----
            var data = career ?? ReadCareerThrottled();
            TxtAvg.Text = BuildAverageLine(data);

            TxtLast.Text = string.IsNullOrWhiteSpace(snap.LastShotNote) ? "等待开炮…" : snap.LastShotNote;
            TxtTitle.Text = estimated ? "本局收益估算（未拟合）" : "本局收益";
        }
        catch (Exception ex)
        {
            // 以前这里是空 catch，数字停更时完全查不出原因；现在至少留一条日志。
            AppLog.Warn("收益浮窗渲染失败: " + ex.Message);
        }
    }

    /// <summary>拼"场均"那一行；样本不足统一写成"样本不足（N 局）"。</summary>
    private static string BuildAverageLine(RevenueCareer? career)
    {
        if (career == null)
            return "场均：读取中…";

        int total = career.TotalRecords;
        if (total < RevenueStats.MinSample)
            return $"场均：样本不足（{total} 局 < {RevenueStats.MinSample}）";

        var overall = career.Overall;
        // 胜率单独判样本：可能有 10 局记录但只有 3 局判定得出胜负
        var winText = overall.WinRate.HasValue
            ? overall.WinRate.Value.ToString("P0")
            : "样本不足";
        return $"场均：伤害 {overall.DamageText} ｜ 胜率 {winText}（样本 {total} 局）";
    }

    /// <summary>
    /// 读取场均统计（节流：15 秒或文件长度变化才重新解析）。
    /// 为什么按"文件长度"而不是 mtime：JSONL 是追加写，长度变化最直观；
    /// mtime 在 FAT/exFAT 上精度只有 2 秒，容易漏掉更新。
    /// </summary>
    private RevenueCareer? ReadCareerThrottled()
    {
        var now = DateTime.UtcNow;
        if (_career != null && (now - _careerLoadedAt).TotalSeconds < CareerRefreshSeconds)
            return _career;

        long length = -1;
        try
        {
            var fi = new FileInfo(RevenueCollector.DataFile);
            if (fi.Exists) length = fi.Length;
        }
        catch { /* 文件被占用/无权限：按"没有变化"处理，沿用上次结果 */ }

        if (_career != null && length == _careerFileLength)
        {
            _careerLoadedAt = now;
            return _career;
        }

        try
        {
            _career = RevenueStats.LoadCareer(20);
            _careerFileLength = length;
        }
        catch (Exception ex)
        {
            AppLog.Warn("收益浮窗读取场均统计失败: " + ex.Message);
            // 读失败不清空旧数据：宁可显示上一次的场均，也不要闪成 0
        }
        _careerLoadedAt = now;
        return _career;
    }
}
