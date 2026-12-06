using System;

namespace WoWSBattleAssistant.Services;


/// <summary>
/// Windows 11 圆角：无边框窗口（WindowStyle=None）默认仍是直角，
/// 需要通过 DWMWCA 设置窗口角偏好（Windows 11 专有，Win10 上调用无效，安全）。
/// 值 2 = ROUND（系统圆角），33 = ROUNDSMALL（小圆角）。
/// </summary>
internal static class Win11Corners
{
    private const int DWMWCA_WINDOW_CORNER_PREFERENCE = 33;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>给窗口套系统圆角。窗口句柄就绪后调用一次即可。</summary>
    public static void Apply(IntPtr hwnd, bool small = false)
    {
        try
        {
            int pref = small ? 3 : 2;   // 3=ROUNDSMALL, 2=ROUND
            _ = DwmSetWindowAttribute(hwnd, DWMWCA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { }
    }
}
