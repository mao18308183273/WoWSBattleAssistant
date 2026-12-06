using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 屏幕截图服务。按保存的设备像素区域截取小地图。
/// 坐标系：MinimapRegion 使用物理像素坐标（与 Graphics.CopyFromScreen 一致）。
/// </summary>
public static class ScreenCaptureService
{
    /// <summary>截取指定区域，返回 WPF 可显示的 BitmapSource</summary>
    public static BitmapSource CaptureRegion(Rect region)
    {
        if (region.IsEmpty || region.Width <= 0 || region.Height <= 0)
            throw new InvalidOperationException("小地图区域未设置，请先在设置中框选小地图位置。");

        var x = (int)Math.Round(region.X);
        var y = (int)Math.Round(region.Y);
        var w = (int)Math.Round(region.Width);
        var h = (int)Math.Round(region.Height);

        using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            // 屏幕可见边界（**全部用物理像素**）。
            //
            // 踩过的坑：旧代码用 `g.DpiX / 96.0` 当缩放系数，但 g 来自
            // `new Bitmap(w,h,...)` 创建的位图，它的 DPI 恒为 96 →
            // scaleX/scaleY 永远是 1.0。而本程序是 PerMonitorV2，
            // SystemParameters.VirtualScreen* 返回的是 **DIP**。
            // 结果 150%/200% 缩放下会把 DIP 当像素比较：小地图只要在屏幕右侧/下方，
            // 就被判成"完全超出屏幕"抛异常，或只截到一部分 → 小地图分析/实时视觉全线失效。
            //
            // 正确做法：用 WinForms Screen（它给的就是物理像素）求并集。
            var bounds = GetPhysicalVirtualScreenBounds();
            var vLeft = bounds.Left;
            var vTop = bounds.Top;
            var vRight = bounds.Right;
            var vBottom = bounds.Bottom;

            var srcLeft = Math.Max(x, vLeft);
            var srcTop = Math.Max(y, vTop);
            var srcRight = Math.Min(x + w, vRight);
            var srcBottom = Math.Min(y + h, vBottom);

            if (srcRight <= srcLeft || srcBottom <= srcTop)
                throw new InvalidOperationException("截图区域完全超出屏幕范围，请重新框选小地图位置。");

            // 只拷贝与屏幕可见区域相交的部分，其余区域保持透明（不影响目标尺寸）
            var clipW = srcRight - srcLeft;
            var clipH = srcBottom - srcTop;
            g.CopyFromScreen(srcLeft, srcTop, srcLeft - x, srcTop - y,
                new System.Drawing.Size(clipW, clipH), CopyPixelOperation.SourceCopy);
        }

        return ToBitmapSource(bmp);
    }

    /// <summary>
    /// 多显示器全屏边界（**物理像素**）。
    ///
    /// 为什么不用 WPF 的 SystemParameters：它返回 DIP，与 CopyFromScreen 的物理像素
    /// 坐标系不一致，非 100% 缩放时就会算错。
    /// 为什么不用 WinForms Screen：本项目没开 UseWindowsForms，为一个小功能引入整套
    /// WinForms 不划算。
    /// 这里用 GetSystemMetrics：因为进程声明了 PerMonitorV2（见 app.manifest），
    /// 系统会按"每显示器 DPI 感知"返回**物理像素**，正好和 CopyFromScreen 对齐。
    /// </summary>
    private static System.Drawing.Rectangle GetPhysicalVirtualScreenBounds()
    {
        const int SM_XVIRTUALSCREEN = 76;
        const int SM_YVIRTUALSCREEN = 77;
        const int SM_CXVIRTUALSCREEN = 78;
        const int SM_CYVIRTUALSCREEN = 79;
        try
        {
            int x = GetSystemMetrics(SM_XVIRTUALSCREEN);
            int y = GetSystemMetrics(SM_YVIRTUALSCREEN);
            int w = GetSystemMetrics(SM_CXVIRTUALSCREEN);
            int h = GetSystemMetrics(SM_CYVIRTUALSCREEN);
            if (w > 0 && h > 0)
                return new System.Drawing.Rectangle(x, y, w, h);
        }
        catch { }

        // 兜底：用 DIP × 系统 DPI 粗算（宁可稍微宽松，也不要直接抛异常）
        try
        {
            var src = PresentationSource.FromVisual(System.Windows.Application.Current?.MainWindow);
            var m = src?.CompositionTarget?.TransformToDevice ?? System.Windows.Media.Matrix.Identity;
            return new System.Drawing.Rectangle(
                (int)Math.Round(SystemParameters.VirtualScreenLeft * m.M11),
                (int)Math.Round(SystemParameters.VirtualScreenTop * m.M22),
                (int)Math.Round(SystemParameters.VirtualScreenWidth * m.M11),
                (int)Math.Round(SystemParameters.VirtualScreenHeight * m.M22));
        }
        catch
        {
            return new System.Drawing.Rectangle(0, 0, 1920, 1080);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    /// <summary>把 BitmapSource 编码为 PNG 字节数组</summary>
    public static byte[] EncodeToPngBytes(BitmapSource source)
    {
        using var ms = new MemoryStream();
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        encoder.Save(ms);
        return ms.ToArray();
    }

    /// <summary>把 BitmapSource 编码为 Base64 字符串（用于 GLM 等需要 base64 的 API）</summary>
    public static string EncodeToBase64(BitmapSource source)
    {
        var bytes = EncodeToPngBytes(source);
        return Convert.ToBase64String(bytes);
    }

    /// <summary>Bitmap -> BitmapSource，并冻结以便跨线程使用</summary>
    private static BitmapSource ToBitmapSource(Bitmap bmp)
    {
        var hBitmap = bmp.GetHbitmap();
        try
        {
            var src = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    /// <summary>截图前可选：临时隐藏悬浮窗，避免它出现在小地图截图里</summary>
    public static Rect ValidateRegion(Rect region)
    {
        if (region.Width < 10 || region.Height < 10)
            throw new InvalidOperationException("小地图区域过小，请重新框选。");
        return region;
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
