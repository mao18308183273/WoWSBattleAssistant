using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 用 Windows Graphics Capture 抓**指定窗口**的画面，被遮挡/在后台也能抓。
///
/// 【为什么必须用它，而不是 GDI】
/// 实测两条 GDI 路都不行：
///  · `PrintWindow(PW_RENDERFULLCONTENT)` 对《战舰世界》直接返回 False（D3D11 交换链不让读）
///  · 抓"窗口矩形"的屏幕区域 —— 拿到的其实是前台那个窗口（同一块屏幕坐标上显示的东西）
/// WGC 是系统提供的合成层抓取，与遮挡无关。
///
/// 【这份代码里每个坑都是实测踩出来的，改动前务必看注释】
/// 1) TFM 必须是 net10.0-windows10.0.19041.0，否则没有 WinRT 投影
/// 2) RoGetActivationFactory **不能**直接用 interop 的 IID（返回 0x80004002），
///    要先取 IActivationFactory 再 QI
/// 3) 不能把 WinRT 对象强转成 ComImport 接口（调用时 InvalidCastException），
///    必须走 vtable 函数指针，CreateForWindow 在 slot 3
/// 4) `typeof(GraphicsCaptureItem).GUID` 不是真实 IID，必须写死常量
/// 5) 帧是 ID3D11Texture2D，要拷到 staging 纹理再 Map 才能读回 CPU
/// </summary>
public static class WgcCaptureService
{
    // GraphicsCaptureItem 的真实 IID（CsWinRT 类型上的 GUID 是空的）
    private static readonly Guid IidGraphicsCaptureItem =
        new("79C3F95B-31F7-4EC2-A464-632EF5D30760");

    private static readonly Guid IidActivationFactory =
        new("00000035-0000-0000-C000-000000000046");

    private static readonly Guid IidCaptureItemInterop =
        new("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356");

    private static readonly Guid IidDxgiInterfaceAccess =
        new("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1");

    [DllImport("d3d11.dll")]
    private static extern int D3D11CreateDevice(
        IntPtr adapter, int driverType, IntPtr software, uint flags,
        IntPtr featureLevels, uint count, uint sdk,
        out IntPtr device, out int featureLevel, out IntPtr context);

    [DllImport("d3d11.dll")]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    [DllImport("combase.dll")]
    private static extern int RoGetActivationFactory(IntPtr classId, ref Guid iid, out IntPtr factory);

    [DllImport("combase.dll")]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string src, int len, out IntPtr hstring);

    [DllImport("combase.dll")]
    private static extern int WindowsDeleteString(IntPtr hstring);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hwnd, ref POINT pt);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        IntPtr CreateForWindow([In] IntPtr window, [In] ref Guid iid);
        IntPtr CreateForMonitor([In] IntPtr monitor, [In] ref Guid iid);
    }

    [ComImport, Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        IntPtr GetInterface([In] ref Guid iid);
    }

    private static IntPtr _d3dDevicePtr;
    /// <summary>
    /// 缓存的托管 D3D11 设备包装。**必须复用**：new ID3D11Device(ptr) 接管的是
    /// 原生指针那一个引用，用 using 包一层再 Dispose 会把它 Release 掉，
    /// 下一次抓图就拿着悬空指针在走（第二次抓图崩溃/黑屏的根因）。
    /// </summary>
    private static ID3D11Device? _d3dDevice;
    private static readonly object _deviceGate = new();

    /// <summary>系统是否支持 WGC（Win10 1803+）。</summary>
    public static bool IsSupported
    {
        get
        {
            try { return GraphicsCaptureSession.IsSupported(); }
            catch { return false; }
        }
    }

    /// <summary>上一次失败原因（给日志/界面显示）。</summary>
    public static string? LastError { get; private set; }

    /// <summary>
    /// 抓一帧该窗口的**整块客户区**。
    /// </summary>
    /// <param name="hwnd">目标窗口</param>
    /// <param name="timeoutMs">等第一帧的超时</param>
    public static BitmapSource? CaptureWindow(IntPtr hwnd, int timeoutMs = 3000)
        => CaptureCore(hwnd, Rect.Empty, timeoutMs, out _);

    /// <summary>
    /// 抓一帧并裁剪出屏幕坐标 <paramref name="region"/> 对应的那块。
    /// 与 GDI 版接口保持一致，方便直接替换调用方。
    /// </summary>
    public static BitmapSource? CaptureWindowRegion(IntPtr hwnd, Rect region, int timeoutMs = 3000)
        => CaptureCore(hwnd, region, timeoutMs, out _);

    /// <summary>同 <see cref="CaptureWindowRegion"/>，额外返回失败原因。</summary>
    public static BitmapSource? CaptureWindowRegion(IntPtr hwnd, Rect region, int timeoutMs, out string? error)
        => CaptureCore(hwnd, region, timeoutMs, out error);

    private static BitmapSource? CaptureCore(IntPtr hwnd, Rect region, int timeoutMs, out string? error)
    {
        error = null;
        LastError = null;

        try
        {
            if (hwnd == IntPtr.Zero) { error = "窗口句柄为空"; return null; }
            if (IsIconic(hwnd)) { error = "窗口已最小化，WGC 抓不到（最小化不是遮挡）"; return null; }
            if (!IsSupported) { error = "系统不支持 Windows Graphics Capture"; return null; }

            // ---- 目标窗口尺寸 ----
            if (!GetClientRect(hwnd, out var cr)) { error = "拿不到客户区大小"; return null; }
            int cw = cr.Right - cr.Left, ch = cr.Bottom - cr.Top;
            if (cw < 16 || ch < 16) { error = "客户区太小"; return null; }

            var origin = new POINT { X = 0, Y = 0 };
            ClientToScreen(hwnd, ref origin);

            // ---- 创建捕获项 ----
            var itemPtr = CreateItemForWindow(hwnd);
            if (itemPtr == IntPtr.Zero) { error = "CreateForWindow 失败"; return null; }
            var item = WinRT.MarshalInterface<GraphicsCaptureItem>.FromAbi(itemPtr);

            // ---- D3D 设备（复用）----
            var winrtDevice = EnsureDevice();
            if (winrtDevice == null) { error = "创建 D3D11 设备失败"; return null; }
            var d3d = _d3dDevice;
            if (d3d == null) { error = "D3D11 设备未初始化"; return null; }

            // ---- 帧池 + 会话 ----
            using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                winrtDevice, DirectXPixelFormat.B8G8R8A8UIntNormalized, 2, item.Size);
            using var session = pool.CreateCaptureSession(item);
            try { session.IsCursorCaptureEnabled = false; } catch { }

            var tcs = new TaskCompletionSource<Direct3D11CaptureFrame>();
            pool.FrameArrived += (p, _) =>
            {
                try
                {
                    var f = p.TryGetNextFrame();
                    if (f != null) tcs.TrySetResult(f);
                }
                catch { }
            };

            session.StartCapture();

            var finished = Task.WhenAny(tcs.Task, Task.Delay(Math.Clamp(timeoutMs, 300, 10000)))
                                .GetAwaiter().GetResult();
            if (finished != tcs.Task)
            {
                error = "超时没等到帧";
                return null;
            }

            using var frame = tcs.Task.Result;
            int fw = frame.ContentSize.Width, fh = frame.ContentSize.Height;
            if (fw <= 0 || fh <= 0) { error = "帧尺寸无效"; return null; }

            // ---- 读回像素 ----
            var pixels = ReadPixels(d3d, frame, out int rowPitch, out int w, out int h);
            if (pixels == null) { error = "读取帧像素失败"; return null; }

            // ---- 裁剪 ----
            int cropX = 0, cropY = 0, cropW = w, cropH = h;
            if (!region.IsEmpty)
            {
                // 屏幕坐标 → 帧内坐标（WGC 帧 = 客户区，左上角对 client 原点）
                cropX = (int)Math.Round(region.X - origin.X);
                cropY = (int)Math.Round(region.Y - origin.Y);
                cropW = (int)Math.Round(region.Width);
                cropH = (int)Math.Round(region.Height);

                cropX = Math.Max(0, Math.Min(cropX, w - 1));
                cropY = Math.Max(0, Math.Min(cropY, h - 1));
                cropW = Math.Max(1, Math.Min(cropW, w - cropX));
                cropH = Math.Max(1, Math.Min(cropH, h - cropY));
            }

            // BGRA8 → BitmapSource（WPF 要 Bgr32 + 紧凑行距）
            var outBuf = new byte[cropW * cropH * 4];
            for (int y = 0; y < cropH; y++)
            {
                int srcOff = (cropY + y) * rowPitch + cropX * 4;
                Buffer.BlockCopy(pixels, srcOff, outBuf, y * cropW * 4, cropW * 4);
            }

            var bmp = BitmapSource.Create(cropW, cropH, 96, 96,
                PixelFormats.Bgr32, null, outBuf, cropW * 4);
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex)
        {
            error = "WGC 异常：" + ex.Message;
            LastError = error;
            AppLog.Warn("WGC 抓图失败: " + ex.Message);
            return null;
        }
    }

    // ================================================================ 内部

    private static IntPtr CreateItemForWindow(IntPtr hwnd)
    {
        var name = "Windows.Graphics.Capture.GraphicsCaptureItem";
        int hr = WindowsCreateString(name, name.Length, out var hstr);
        if (hr < 0) return IntPtr.Zero;

        try
        {
            var iidFactory = IidActivationFactory;
            hr = RoGetActivationFactory(hstr, ref iidFactory, out var factoryBase);
            if (hr < 0) return IntPtr.Zero;

            // 必须先 QI 到 interop 接口（直接要它的 IID 会 E_NOINTERFACE）
            var iidInterop = IidCaptureItemInterop;
            hr = Marshal.QueryInterface(factoryBase, in iidInterop, out var factory);
            if (hr < 0) return IntPtr.Zero;

            IntPtr itemPtr;
            unsafe
            {
                // vtable: IUnknown 占 0/1/2，CreateForWindow 在 slot 3
                var vtbl = *(IntPtr**)factory;
                var fn = (delegate* unmanaged[Stdcall]<IntPtr, IntPtr, Guid*, IntPtr*, int>)vtbl[3];
                Guid iidItem = IidGraphicsCaptureItem;
                hr = fn(factory, hwnd, &iidItem, &itemPtr);
            }
            return hr < 0 ? IntPtr.Zero : itemPtr;
        }
        finally
        {
            WindowsDeleteString(hstr);
        }
    }

    private static IDirect3DDevice? EnsureDevice()
    {
        lock (_deviceGate)
        {
            try
            {
                if (_d3dDevicePtr == IntPtr.Zero)
                {
                    int hr = D3D11CreateDevice(IntPtr.Zero, 1 /*HARDWARE*/, IntPtr.Zero,
                        0x20 /*BGRA_SUPPORT*/, IntPtr.Zero, 0, 7,
                        out _d3dDevicePtr, out _, out _);
                    if (hr < 0)
                    {
                        AppLog.Warn($"D3D11CreateDevice 失败 0x{hr:X8}");
                        return null;
                    }
                }

                // 直接用缓存的托管接口，不再用 using 重新包装原生指针（会 Release 掉缓存引用）
                _d3dDevice ??= new ID3D11Device(_d3dDevicePtr);
                using var dxgi = _d3dDevice.QueryInterface<IDXGIDevice>();
                int hr2 = CreateDirect3D11DeviceFromDXGIDevice(dxgi.NativePointer, out var inspectable);
                if (hr2 < 0)
                {
                    AppLog.Warn($"CreateDirect3D11DeviceFromDXGIDevice 失败 0x{hr2:X8}");
                    return null;
                }
                return WinRT.MarshalInterface<IDirect3DDevice>.FromAbi(inspectable);
            }
            catch (Exception ex)
            {
                AppLog.Warn("初始化 D3D11 设备异常: " + ex.Message);
                return null;
            }
        }
    }

    private static byte[]? ReadPixels(ID3D11Device d3d, Direct3D11CaptureFrame frame,
                                      out int rowPitch, out int w, out int h)
    {
        rowPitch = 0; w = 0; h = 0;
        IntPtr texPtr = IntPtr.Zero;
        try
        {
            // IDirect3DSurface → QI 到 IDirect3DDxgiInterfaceAccess → ID3D11Texture2D
            IntPtr surfacePtr = ((WinRT.IWinRTObject)frame.Surface).NativeObject.ThisPtr;
            var iidAccess = IidDxgiInterfaceAccess;
            if (Marshal.QueryInterface(surfacePtr, in iidAccess, out var accessPtr) < 0) return null;

            var access = (IDirect3DDxgiInterfaceAccess)Marshal.GetTypedObjectForIUnknown(
                accessPtr, typeof(IDirect3DDxgiInterfaceAccess));

            var iidTex = typeof(ID3D11Texture2D).GUID;
            texPtr = access.GetInterface(ref iidTex);
            if (texPtr == IntPtr.Zero) return null;

            using var src = new ID3D11Texture2D(texPtr);
            var desc = src.Description;
            w = (int)desc.Width;
            h = (int)desc.Height;
            if (w <= 0 || h <= 0) return null;

            desc.Usage = ResourceUsage.Staging;
            desc.CPUAccessFlags = CpuAccessFlags.Read;
            desc.BindFlags = BindFlags.None;
            desc.MiscFlags = ResourceOptionFlags.None;
            using var staging = d3d.CreateTexture2D(desc);
            using var ctx = d3d.ImmediateContext;
            ctx.CopyResource(staging, src);

            var map = ctx.Map(staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                rowPitch = (int)map.RowPitch;
                var px = new byte[w * h * 4];
                unsafe
                {
                    byte* s = (byte*)map.DataPointer;
                    fixed (byte* d = px)
                    {
                        int copy = Math.Min(w * 4, rowPitch);
                        for (int y = 0; y < h; y++)
                            Buffer.MemoryCopy(s + y * rowPitch, d + y * w * 4, w * 4, copy);
                    }
                }
                return px;
            }
            finally
            {
                ctx.Unmap(staging, 0);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("WGC 读像素失败: " + ex.Message);
            return null;
        }
        finally
        {
            if (texPtr != IntPtr.Zero) Marshal.Release(texPtr);
        }
    }
}
