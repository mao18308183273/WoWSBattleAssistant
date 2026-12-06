using System;
using System.Runtime.InteropServices;
using System.Windows;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 把「建议航线」交给游戏自己的自动航行系统。
///
/// 【为什么这样做，而不是注入 W/A/S/D】
/// 《战舰世界》本身就有自动航行：在小地图上点一个位置，船会自己开过去。
/// 这等价于玩家自己点了一下小地图 —— 只发**一次点击**，之后航向由游戏控制，
/// 我们不碰油门和舵，也不在战斗里持续干预。比起持续按住 W/A/S/D 那种"代打"，
/// 这个做法保留了玩家对自己操作的控制权，风险也低得多。
///
/// 【限制】
///  · 必须游戏在前台：后台窗口收不到鼠标点击（也不应该去抢焦点）
///  · 小地图区域必须先框选好，否则算不出点在哪
///  · 全局节流：默认 15 秒内不会重复下发，避免把航点刷成"抖"
/// </summary>
public static class AutoPilotService
{
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;

    [DllImport("user32.dll")]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT p);

    [DllImport("user32.dll")]
    private static extern void mouse_event(uint flags, uint dx, uint dy, uint data, UIntPtr extra);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    private static DateTime _lastCommandAt = DateTime.MinValue;
    private static (double X, double Y) _lastTarget = (-1, -1);

    /// <summary>上一次下发航点的时间（排障/日志用）。</summary>
    public static DateTime LastCommandAt => _lastCommandAt;

    /// <summary>
    /// 在小地图上点一下，让游戏把航点设到 (mapX, mapY)。
    /// </summary>
    /// <param name="mapX">归一化 X（0~1，从地图左到右）</param>
    /// <param name="mapY">归一化 Y（0~1，从地图上到下）</param>
    /// <param name="settings">用来取小地图区域/锚点</param>
    /// <param name="force">true = 忽略节流</param>
    /// <returns>是否成功下发</returns>
    public static (bool Ok, string Message) SetCourse(double mapX, double mapY,
                                                      Models.AppSettings settings, bool force = false)
    {
        try
        {
            if (mapX < 0 || mapX > 1 || mapY < 0 || mapY > 1)
                return (false, "目标点不在地图范围内");

            // ---- 节流 ----
            var now = DateTime.Now;
            if (!force)
            {
                if ((now - _lastCommandAt).TotalSeconds < 15)
                    return (false, "刚下发过航点，稍后再试（15 秒节流）");

                // 目标几乎没变就别重复点（避免航点抖动）
                if (_lastTarget.X >= 0 &&
                    Math.Abs(mapX - _lastTarget.X) < 0.02 &&
                    Math.Abs(mapY - _lastTarget.Y) < 0.02)
                    return (false, "目标点与上次几乎相同，跳过");
            }

            // ---- 必须有游戏窗口、且在前台 ----
            var hwnd = GameInputHelper.FindGameWindow();
            if (hwnd == IntPtr.Zero)
                return (false, "没找到《战舰世界》窗口");
            if (!WindowCaptureService.IsForeground(hwnd))
                return (false, "游戏不在前台，无法点击小地图（后台点击会落到底下窗口）");

            // ---- 算出屏幕坐标 ----
            var current = GameInputHelper.GetWindowScreenRect(hwnd);
            var region = MinimapCaptureService.ResolveRegion(
                settings.MinimapRegion, settings.MinimapAnchorWindow, current);
            if (region.IsEmpty || region.Width < 20)
                return (false, "小地图区域未设置（先去设置里框选）");

            int px = (int)Math.Round(region.X + mapX * region.Width);
            int py = (int)Math.Round(region.Y + mapY * region.Height);

            // ---- 点一下（先存光标位置，点完还原，别把玩家鼠标抢走）----
            POINT saved;
            bool hadCursor = GetCursorPos(out saved);
            try
            {
                SetCursorPos(px, py);
                System.Threading.Thread.Sleep(40);
                mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, UIntPtr.Zero);
                System.Threading.Thread.Sleep(30);
                mouse_event(MOUSEEVENTF_LEFTUP, 0, 0, 0, UIntPtr.Zero);
            }
            finally
            {
                if (hadCursor)
                {
                    System.Threading.Thread.Sleep(30);
                    SetCursorPos(saved.X, saved.Y);
                }
            }

            _lastCommandAt = now;
            _lastTarget = (mapX, mapY);
            AppLog.Info($"自动航行：已在小地图 ({px},{py}) 设置航点（归一化 {mapX:0.00},{mapY:0.00}）");
            return (true, $"已设置航点（小地图 {px},{py}）");
        }
        catch (Exception ex)
        {
            AppLog.Warn("设置自动航行航点失败: " + ex.Message);
            return (false, "设置航点失败：" + ex.Message);
        }
    }

    /// <summary>清掉节流状态（新对局开始时调用，否则开局 15 秒内不响应）。</summary>
    public static void ResetThrottle()
    {
        _lastCommandAt = DateTime.MinValue;
        _lastTarget = (-1, -1);
    }
}
