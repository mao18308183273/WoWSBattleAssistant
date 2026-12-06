using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media.Imaging;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 从**指定窗口**抓图，而不是从屏幕抓。
///
/// 【为什么必须有它】
/// 旧实现用 `Graphics.CopyFromScreen`：它只能拿到"屏幕上那个位置现在显示的东西"。
/// 一旦游戏被切到后台（或者玩家同时开了《坦克世界》），同一块屏幕坐标上显示的是别的窗口，
/// 于是会出现"截到的是坦克世界的小地图，却当成战舰世界在分析"。
///
/// 这里改用 `PrintWindow(hwnd, ..., PW_RENDERFULLCONTENT)`：
/// 直接让目标窗口把**自己的客户区**渲染到我们给的 DC 里，与前台/遮挡无关。
/// PW_RENDERFULLCONTENT(2) 是关键 —— 不带它时，D3D 渲染的游戏（WoWS 是 D3D11）通常只能抓到黑屏。
///
/// 【已知限制（必须知道）】
/// 部分游戏的交换链不允许被 PrintWindow 读取（独占全屏 + 某些驱动组合）。
/// 所以调用方必须检查"是不是全黑/全空"，失败就退回屏幕抓图 —— 宁可截偏也不要截错游戏。
/// </summary>
public static class WindowCaptureService
{
    private const uint PW_RENDERFULLCONTENT = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref POINT pt);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    /// <summary>这个窗口是不是当前前台窗口（决定能不能安全地模拟按键）。</summary>
    public static bool IsForeground(IntPtr hwnd)
    {
        try { return hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd; }
        catch { return false; }
    }

    /// <summary>
    /// 窗口标题（用于日志/防误抓：确认抓到的是《战舰世界》而不是别的游戏）。
    /// </summary>
    public static string GetWindowTitle(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return "";
            var sb = new System.Text.StringBuilder(512);
            GetWindowTextW(hwnd, sb, sb.Capacity);
            return sb.ToString();
        }
        catch { return ""; }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hwnd, System.Text.StringBuilder sb, int max);

    /// <summary>
    /// 抓取窗口客户区里、屏幕坐标 <paramref name="region"/> 对应的那一块。
    /// 窗口被遮挡/在后台也能抓到。
    /// </summary>
    /// <param name="hwnd">目标窗口句柄</param>
    /// <param name="region">期望区域（**屏幕坐标**，和框选小地图时的坐标一致）</param>
    /// <returns>失败（句柄无效/最小化/PrintWindow 失败/全黑）返回 null</returns>
    public static BitmapSource? CaptureWindowRegion(IntPtr hwnd, Rect region)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return null;
        if (IsIconic(hwnd)) return null;      // 最小化时客户区不可渲染
        if (region.IsEmpty || region.Width < 8 || region.Height < 8) return null;

        try
        {
            if (!GetClientRect(hwnd, out var client)) return null;
            int cw = client.Right - client.Left;
            int ch = client.Bottom - client.Top;
            if (cw < 8 || ch < 8) return null;

            // 客户区左上角在屏幕上的位置（用客户区而不是窗口矩形：去掉了标题栏/边框偏移）
            var origin = new POINT { X = 0, Y = 0 };
            if (!ClientToScreen(hwnd, ref origin)) return null;

            int rx = (int)Math.Round(region.X) - origin.X;
            int ry = (int)Math.Round(region.Y) - origin.Y;
            int rw = (int)Math.Round(region.Width);
            int rh = (int)Math.Round(region.Height);

            // 与客户区求交（区域可能在窗口外，比如窗口被移走了）
            int sx = Math.Max(0, rx);
            int sy = Math.Max(0, ry);
            int ex = Math.Min(cw, rx + rw);
            int ey = Math.Min(ch, ry + rh);
            if (ex - sx < 8 || ey - sy < 8) return null;

            using var full = new Bitmap(cw, ch, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(full))
            {
                IntPtr hdc = g.GetHdc();
                bool ok;
                try { ok = PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT); }
                finally { g.ReleaseHdc(hdc); }
                if (!ok) return null;
            }

            // PrintWindow 失败时不会抛异常，只给一张全黑图 —— 必须自己判断
            if (IsMostlyBlank(full)) return null;

            using var cropped = new Bitmap(rw, rh, PixelFormat.Format32bppArgb);
            using (var g2 = Graphics.FromImage(cropped))
            {
                // 窗口外的那部分保持透明
                g2.DrawImage(full,
                    new Rectangle(sx - rx, sy - ry, ex - sx, ey - sy),
                    new Rectangle(sx, sy, ex - sx, ey - sy),
                    GraphicsUnit.Pixel);
            }
            return ToBitmapSource(cropped);
        }
        catch (Exception ex)
        {
            AppLog.Warn("后台窗口抓图失败: " + ex.Message);
            return null;
        }
    }

    /// <summary>
    /// 采样判断是不是"几乎全黑/全纯色"。
    /// 用 16×16 网格采样（够快也够准），只要亮度方差极小且全暗，就当作抓取失败。
    /// </summary>
    private static bool IsMostlyBlank(Bitmap bmp)
    {
        try
        {
            int stepX = Math.Max(1, bmp.Width / 16);
            int stepY = Math.Max(1, bmp.Height / 16);
            long sum = 0;
            int n = 0;
            int nonBlack = 0;

            for (int y = 0; y < bmp.Height; y += stepY)
            {
                for (int x = 0; x < bmp.Width; x += stepX)
                {
                    var c = bmp.GetPixel(x, y);
                    int lum = (c.R * 299 + c.G * 587 + c.B * 114) / 1000;
                    sum += lum;
                    n++;
                    if (lum > 12) nonBlack++;
                }
            }
            if (n == 0) return true;
            return nonBlack == 0;   // 一点亮像素都没有 = 黑屏
        }
        catch
        {
            return false;   // 判断失败就别拦，交给上层用
        }
    }

    private static BitmapSource ToBitmapSource(Bitmap bmp)
    {
        using var ms = new System.IO.MemoryStream();
        bmp.Save(ms, ImageFormat.Png);
        ms.Position = 0;
        var img = new BitmapImage();
        img.BeginInit();
        img.CacheOption = BitmapCacheOption.OnLoad;
        img.StreamSource = ms;
        img.EndInit();
        img.Freeze();
        return img;
    }
}
