using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 小地图几何模型：**先算，再用画面校验**，不再靠"找亮度突变"去猜边界。
///
/// 【模型出处（不是经验值，是从游戏自己的 UI 脚本里抠出来的）】
/// 游戏 `bin\&lt;版本&gt;\res\scripts.zip` 里的 minimap 组件定义（Unbound UI 脚本）：
///     (def constant SCALE_STEP 0.5)
///     (def constant LIST_MAP_SCALES [1.0, 1.25, 1.5, 1.75, 2.0, 2.25])
///     (def constant MINIMAP_ASSETS_SIZE 196)
///     (var scaleRatio:number = "MINIMAP_ASSETS_SIZE * mapScale")
/// 也就是：小地图**正文**（真正绘制 10×10 网格的那块）边长 = 196 × 档位系数。
///
/// 【实测校正（1912×1073 截图，档位=2）】
/// 正文正好 294px 见方（196×1.5），右边/下边与客户区严格贴边，间距 0；
/// 左边一列 A~J、上边一行 1~10 的坐标字画在正文**外面**，不属于正文。
/// 1600×900（档位=2）实测正文仍 ≈295px → 与分辨率无关，UI 单位就是物理像素。
/// 所以：rect = (客户区右边 - side, 客户区下边 - side, side, side)。
///
/// 【为什么要校验】
/// preferences.xml 可能滞后（游戏没退出时不一定立刻落盘），界面缩放也可能不是 1.0。
/// 只信公式会画偏，所以算完必须在真实画面上验一遍；验不过就返回 null，
/// 让上层退回图像检测/手动框选 —— 宁可让用户框一次，也别把船画到聊天框上。
/// </summary>
public static class MinimapGeometry
{
    /// <summary>小地图正文基准边长（游戏 UI 常量 MINIMAP_ASSETS_SIZE，单位=像素）。</summary>
    private const double AssetsSize = 196.0;

    /// <summary>档位系数表（游戏 UI 常量 LIST_MAP_SCALES）。实测是 6 档 0~5，不是 0~4。</summary>
    private static readonly double[] MapScales = { 1.0, 1.25, 1.5, 1.75, 2.0, 2.25 };

    /// <summary>超出系数表后的每档增量（游戏脚本里的 SCALE_STEP）。</summary>
    private const double ScaleStep = 0.5;

    /// <summary>校验置信度阈值。低于它一律判"模型不可信"。</summary>
    public const double MinConfidence = 0.72;

    // 值两边带 Tab/空白，必须 \s* 吃掉；IgnoreCase 防止哪天标签大小写变了。
    private static readonly Regex SizeIndexRegex = new(
        @"<\s*minimapSizeIndex\s*>\s*([+-]?\d+)\s*<\s*/\s*minimapSizeIndex\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex InterfaceScaleRegex = new(
        @"<\s*interfaceScale\s*>\s*([0-9]+(?:[.,][0-9]+)?)\s*<\s*/\s*interfaceScale\s*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // ================================================================ Win32

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr hWnd, out RECT lpRect);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ClientToScreen(IntPtr hWnd, ref POINT lpPoint);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    // ================================================================ 档位

    /// <summary>
    /// 档位 → 尺寸系数（1.0 / 1.25 / 1.5 / 1.75 / 2.0 / 2.25；超过 5 按 0.5/档外推）。
    /// </summary>
    public static double ScaleForIndex(int sizeIndex)
    {
        if (sizeIndex < 0) return 0;
        if (sizeIndex < MapScales.Length) return MapScales[sizeIndex];
        // 与游戏脚本 fallback 完全一致：
        // LIST_MAP_SCALES[len-1] + SCALE_STEP * (index - len + 1)
        return MapScales[^1] + ScaleStep * (sizeIndex - MapScales.Length + 1);
    }

    /// <summary>
    /// 从 &lt;游戏根&gt;\preferences.xml 读 minimapSizeIndex。
    /// 解析失败返回 -1（值两边有 Tab，靠正则 \s* 处理）。
    /// </summary>
    public static int ReadSizeIndex(string? gamePath)
        => ReadSizeIndexFromFile(ResolvePreferencesPath(gamePath));

    /// <summary>读界面缩放（默认 1.0）。读不到返回 0，由调用方当 1.0 处理。</summary>
    public static double ReadInterfaceScale(string? gamePath)
        => ReadInterfaceScaleFromFile(ResolvePreferencesPath(gamePath));

    private static int ReadSizeIndexFromFile(string? prefsPath)
    {
        if (prefsPath == null) return -1;
        try
        {
            var text = File.ReadAllText(prefsPath);
            var m = SizeIndexRegex.Match(text);
            if (!m.Success) return -1;
            if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int idx)) return -1;
            // 游戏允许外推到很大，但超过 9 明显是脏数据（9 档 = 470px+），拒绝
            return idx is >= 0 and <= 9 ? idx : -1;
        }
        catch { return -1; }
    }

    private static double ReadInterfaceScaleFromFile(string? prefsPath)
    {
        if (prefsPath == null) return 0;
        try
        {
            var text = File.ReadAllText(prefsPath);
            var m = InterfaceScaleRegex.Match(text);
            if (!m.Success) return 0;
            var raw = m.Groups[1].Value.Replace(',', '.');
            return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                ? v : 0;
        }
        catch { return 0; }
    }

    private static string? ResolvePreferencesPath(string? gamePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(gamePath)) return null;
            var dir = gamePath!.Trim().Trim('"');
            var direct = Path.Combine(dir, "preferences.xml");
            if (File.Exists(direct)) return direct;
            // 容忍用户把 bin\<版本> 或 bin 填进来
            for (int i = 0; i < 3 && dir != null; i++)
            {
                dir = Path.GetDirectoryName(dir);
                if (dir == null) break;
                var p = Path.Combine(dir, "preferences.xml");
                if (File.Exists(p)) return p;
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 设置里没填游戏路径时，从窗口 PID 的 exe 位置往上找 preferences.xml。
    /// （exe 在 &lt;根&gt;\bin\&lt;版本&gt;\bin64\，往上 3 层就是游戏根）
    /// </summary>
    private static string? GamePathFromWindow(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return null;
            GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return null;
            using var proc = System.Diagnostics.Process.GetProcessById((int)pid);
            var exe = proc.MainModule?.FileName;
            if (string.IsNullOrEmpty(exe)) return null;
            var dir = Path.GetDirectoryName(exe);
            for (int i = 0; i < 4 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir, "preferences.xml"))) return dir;
                dir = Path.GetDirectoryName(dir);
            }
        }
        catch { /* 权限/进程已退出：交给上层回退 */ }
        return null;
    }

    // ================================================================ 估算

    /// <summary>
    /// 纯计算：给定客户区、档位，返回小地图**正文**矩形（屏幕坐标）。
    /// </summary>
    /// <param name="clientRect">客户区（不是窗口外框）的屏幕矩形</param>
    /// <param name="sizeIndex">minimapSizeIndex</param>
    /// <param name="region">小地图正文矩形</param>
    /// <param name="interfaceScale">界面缩放（preferences 里的 interfaceScale；未实测，见报告）</param>
    public static bool TryEstimate(Rect clientRect, int sizeIndex, out Rect region,
                                   double interfaceScale = 1.0)
    {
        region = Rect.Empty;
        if (clientRect.IsEmpty || clientRect.Width < 64 || clientRect.Height < 64) return false;
        if (sizeIndex < 0) return false;
        if (!(interfaceScale > 0.25 && interfaceScale < 4.0)) interfaceScale = 1.0;

        double side = Math.Round(AssetsSize * ScaleForIndex(sizeIndex) * interfaceScale);
        if (side < 32 || side > Math.Min(clientRect.Width, clientRect.Height)) return false;

        // 右下贴边、零边距；不是"留 20px"、也不是按比例留空 —— 实测就是贴死。
        region = new Rect(clientRect.Right - side, clientRect.Bottom - side, side, side);
        return true;
    }

    // ================================================================ 解析 + 校验

    /// <summary>
    /// 读档位 → 算矩形 → 用真实画面校验。校验不过返回 null（上层回退）。
    /// </summary>
    public static Rect? Resolve(IntPtr hwnd, string? gamePath)
        => Resolve(hwnd, gamePath, out _, out _);

    /// <summary>同上，额外给出置信度与诊断文本（供日志/界面显示）。</summary>
    public static Rect? Resolve(IntPtr hwnd, string? gamePath,
                                out double confidence, out string detail)
    {
        confidence = 0;
        detail = "";

        if (hwnd == IntPtr.Zero) { detail = "窗口句柄为空"; return null; }

        var client = GetClientScreenRect(hwnd);
        if (client.IsEmpty) { detail = "拿不到客户区矩形"; return null; }

        var prefs = ResolvePreferencesPath(gamePath) ?? ResolvePreferencesPath(GamePathFromWindow(hwnd));
        int configured = ReadSizeIndexFromFile(prefs);
        double iface = ReadInterfaceScaleFromFile(prefs);
        if (!(iface > 0.25 && iface < 4.0)) iface = 1.0;

        // ---- 抓一帧整块客户区（WGC 优先，后台/被遮挡也能抓）----
        var shot = WgcCaptureService.CaptureWindow(hwnd, 3000);
        string source = "WGC";
        if (shot == null)
        {
            // PrintWindow 对 WoWS 通常失败，但留作兜底；再不行只能前台屏幕抓
            shot = WindowCaptureService.CaptureWindowRegion(hwnd, client);
            source = "GDI窗口";
            if (shot == null)
            {
                if (!WindowCaptureService.IsForeground(hwnd))
                {
                    detail = "抓不到游戏画面（WGC/GDI 均失败且游戏不在前台）";
                    return null;
                }
                shot = ScreenCaptureService.CaptureRegion(client);
                source = "屏幕";
            }
        }
        if (shot == null) { detail = "抓不到游戏画面"; return null; }

        var gray = ToGray(shot, out int iw, out int ih);
        if (gray == null || iw < 200 || ih < 200) { detail = "画面太小"; return null; }

        // 抓图尺寸与客户区尺寸可能差 1px（WGC 取整），统一按比例映射
        double sx = iw / client.Width;
        double sy = ih / client.Height;
        Rect ToImage(Rect r) => new(
            (r.X - client.X) * sx, (r.Y - client.Y) * sy,
            r.Width * sx, r.Height * sy);

        // ---- 第一轮：按 6 个真实档位各算一个候选（不收缩），选得分最高的 ----
        // 为什么连其它档也试：preferences.xml 可能滞后（游戏没退出时不一定立刻落盘）。
        // 候选只有游戏自己的 6 个固定系数，每个都要过同一套画面校验，不存在"瞎猜"。
        //
        // 界面缩放再试一次 1.0：这个值只是从 preferences 读到、没法独立验证；
        // 若游戏其实没把它乘到小地图上（或值过期），带着它算会全线偏移，
        // 必须允许"按 1.0 再算一遍"，否则明明能算准却被一个不可靠参数拖死。
        var order = BuildIndexOrder(configured);
        var ifaceCandidates = Math.Abs(iface - 1.0) > 0.001
            ? new[] { iface, 1.0 }
            : new[] { 1.0 };

        double bestConf = -1;
        Rect bestRect = Rect.Empty;
        int bestIndex = -1;
        double usedIface = 1.0;
        string bestMetrics = "";
        string configuredFail = "";

        foreach (double candIface in ifaceCandidates)
        {
            foreach (int idx in order)
            {
                if (!TryEstimate(client, idx, out var est, candIface)) continue;
                double c = Evaluate(gray, iw, ih, ToImage(est), out string metrics);
                if (idx == configured && Math.Abs(candIface - iface) < 0.001)
                    configuredFail = metrics;

                // 只有"明显更好"才替换，避免同分时把 preferences 的档位挤掉
                if (c > bestConf + 0.01)
                {
                    bestConf = c;
                    bestRect = est;
                    bestIndex = idx;
                    usedIface = candIface;
                    bestMetrics = metrics;
                }
            }
            // 这一轮已经够可信，就不用再试备选界面缩放了
            if (bestConf >= MinConfidence) break;
        }

        // ---- 第二轮：算出来的框偏大时，按比例收缩后重验（保持右下角锚点）----
        // 触发条件：第一轮没通过。原因可能是界面缩放读错/游戏把地图画得比常量小。
        // 只在 preferences 的档位上收缩（其它档位已经在第一轮按原尺寸试过了）。
        double shrinkFactor = 1.0;
        if (bestConf < MinConfidence && configured >= 0
            && TryEstimate(client, configured, out var baseEst, usedIface))
        {
            foreach (double f in new[] { 0.97, 0.94, 0.90, 0.86 })
            {
                var cand = new Rect(
                    baseEst.Right - baseEst.Width * f, baseEst.Bottom - baseEst.Height * f,
                    baseEst.Width * f, baseEst.Height * f);
                double c = Evaluate(gray, iw, ih, ToImage(cand), out string metrics);
                if (c > bestConf + 0.01)
                {
                    bestConf = c;
                    bestRect = cand;
                    bestIndex = configured;
                    shrinkFactor = f;
                    bestMetrics = metrics;
                }
            }
        }

        string summary = configured < 0
            ? $"preferences 读不到档位，按画面反推为 {bestIndex} 档"
            : bestIndex == configured
                ? (shrinkFactor < 0.999
                    ? $"档位={configured}，但直接算出的框偏大，按 {shrinkFactor:P0} 收缩后通过校验"
                    : $"档位={configured}（与 preferences 一致）")
                : $"preferences 档位={configured} 校验不过，画面实测更像 {bestIndex} 档";

        if (bestIndex < 0 || bestConf < MinConfidence)
        {
            detail = $"校验未通过：{summary}，置信度 {bestConf:0.00} < {MinConfidence:0.00}" +
                     (configuredFail.Length > 0 ? $"；preferences 档位度量 {configuredFail}" : "") +
                     $"，来源={source}";
            AppLog.Info("小地图几何校验 | 失败 | " + detail);
            return null;
        }

        double chosenScale = ScaleForIndex(bestIndex) * shrinkFactor;
        detail = $"{summary}，边长=196×{chosenScale:0.00}×界面缩放{usedIface:0.###}" +
                 $"={bestRect.Width:0}px，客户区={client.Width:0}×{client.Height:0}，" +
                 $"来源={source}，置信度={bestConf:0.00}，度量[{bestMetrics}]";
        confidence = bestConf;
        AppLog.Info($"小地图几何校验 | 通过 | {bestRect} | " + detail);
        return bestRect;
    }

    /// <summary>档位候选顺序：preferences 的档位优先，然后按距离由近到远。</summary>
    private static List<int> BuildIndexOrder(int configured)
    {
        var list = new List<int>();
        if (configured >= 0 && configured <= 9) list.Add(configured);
        // 只试游戏实际存在的 6 档（0~5），不试外推档
        for (int d = 1; d <= 5; d++)
        {
            int a = configured < 0 ? -1 : configured - d;
            int b = configured < 0 ? -1 : configured + d;
            if (a >= 0 && a <= 5 && !list.Contains(a)) list.Add(a);
            if (b >= 0 && b <= 5 && !list.Contains(b)) list.Add(b);
        }
        for (int i = 0; i <= 5; i++) if (!list.Contains(i)) list.Add(i);
        return list;
    }

    // ================================================================ 校验实现

    /// <summary>
    /// 对候选矩形打 0~1 的置信度。四个证据按权重合成：
    ///  ① 上边、左边是连续直线（±6px 抖动）                    0.40
    ///  ② 内部有地图纹理（方差明显高于外部海面/天空）          0.25
    ///  ③ 边界两侧"料"不同（场景 vs 半透明地图；防框到图内部） 0.20
    ///  ④ 内部没有大面积纯色深色 UI（聊天框）                  0.15
    /// </summary>
    private static double Evaluate(byte[] g, int iw, int ih, Rect rect, out string metrics)
    {
        metrics = "";

        int l = (int)Math.Round(rect.X);
        int t = (int)Math.Round(rect.Y);
        int w = (int)Math.Round(rect.Width);
        int h = (int)Math.Round(rect.Height);
        if (w < 32 || h < 32) return 0;

        // 出界（比如窗口比屏幕大）太多就没法验，直接判 0；少量出界允许，按可见部分算
        int vl = Math.Max(0, l), vt = Math.Max(0, t);
        int vr = Math.Min(iw, l + w), vb = Math.Min(ih, t + h);
        double visible = (double)Math.Max(0, vr - vl) * Math.Max(0, vb - vt) / ((double)w * h);
        if (visible < 0.90) return 0;

        int inset = Math.Max(2, (int)(Math.Min(w, h) * 0.08));
        int x0 = l + inset, y0 = t + inset;
        int x1 = l + w - inset, y1 = t + h - inset;
        x0 = Math.Max(x0, 0); y0 = Math.Max(y0, 0);
        x1 = Math.Min(x1, iw); y1 = Math.Min(y1, ih);
        if (x1 - x0 < 16 || y1 - y0 < 16) return 0;

        // ---- ① 纹理：内部方差 vs 外部 ----
        MeanStd(g, iw, ih, x0, y0, x1, y1, 2, out double inMean, out double inStd);

        // 外部取"左边一条"和"上边一条"合在一起（小地图上方是海面/天空，纹理少）
        int band = (int)Math.Clamp(Math.Min(w, h) * 0.35, 24, 160);
        long sum = 0, sum2 = 0; int n = 0;
        Accumulate(g, iw, ih, Math.Max(0, l - band), t, Math.Max(0, l - 3), t + h, 2, ref sum, ref sum2, ref n);
        Accumulate(g, iw, ih, l, Math.Max(0, t - band), l + w, Math.Max(0, t - 3), 2, ref sum, ref sum2, ref n);
        double outStd = 0;
        if (n >= 200)
        {
            double m = sum / (double)n;
            double var = sum2 / (double)n - m * m;
            outStd = Math.Sqrt(Math.Max(0, var));
        }

        double innerScore = Clamp01((inStd - 6) / 10);           // 6 以下=纯色，16 以上=满
        double ratioScore = Clamp01((inStd + 2) / (outStd + 6) - 1);
        double textureScore = 0.7 * innerScore + 0.3 * ratioScore;

        // ---- ② 上边/左边直线（±6px 抖动）----
        const int tol = 6, gradThr = 8;
        int step = Math.Max(2, w / 150);
        int margin = Math.Max(4, w / 10);

        int topN = 0, topHit = 0;
        for (int x = l + margin; x < l + w - margin; x += step)
        {
            if (x < 1 || x >= iw - 1) continue;
            int best = 0;
            for (int dy = -tol; dy <= tol; dy++)
            {
                int y = t + dy;
                if (y < 1 || y >= ih - 1) continue;
                int d = Math.Abs(g[(y - 1) * iw + x] - g[(y + 1) * iw + x]);
                if (d > best) best = d;
            }
            if (best >= gradThr) topHit++;
            topN++;
        }

        int leftN = 0, leftHit = 0;
        for (int y = t + margin; y < t + h - margin; y += step)
        {
            if (y < 1 || y >= ih - 1) continue;
            int best = 0;
            for (int dx = -tol; dx <= tol; dx++)
            {
                int x = l + dx;
                if (x < 1 || x >= iw - 1) continue;
                int d = Math.Abs(g[y * iw + x - 1] - g[y * iw + x + 1]);
                if (d > best) best = d;
            }
            if (best >= gradThr) leftHit++;
            leftN++;
        }
        if (topN < 10 || leftN < 10) return 0;

        double topFrac = topHit / (double)topN;
        double leftFrac = leftHit / (double)leftN;
        double edgeScore = (topFrac + leftFrac) / 2;
        // 单边断裂 = 至少一条边没落在小地图边界上（典型：框大了，上边落在海面里）
        if (Math.Min(topFrac, leftFrac) < 0.45) edgeScore *= 0.6;

        // ---- ③ 边界两侧的"料"必须不同 ----
        //
        // 【为什么需要这一条】
        // 只看"边上有强梯度"会被小地图**内部**的网格线骗过去：真正的边界两边是
        // 游戏场景 vs 半透明地图，平均亮度差明显；而框小了落在图内部时，两边都是地图，
        // 均值差接近 0（±6px 抖动还能蹭到网格线，梯度照样很强）。
        // 实测：正确矩形 min(上,左)=13.5，框小一档 min=0.6，框大一档 min=1.3。
        int off = Math.Max(3, (int)(Math.Min(w, h) * 0.012));
        int bcBand = Math.Max(8, (int)(Math.Min(w, h) * 0.05));
        int cx0 = l + margin, cx1 = l + w - margin;
        int cy0 = t + margin, cy1 = t + h - margin;
        double topContrast = Math.Abs(
            Mean(g, iw, ih, cx0, t + off, cx1, t + off + bcBand) -
            Mean(g, iw, ih, cx0, t - off - bcBand, cx1, t - off));
        double leftContrast = Math.Abs(
            Mean(g, iw, ih, l + off, cy0, l + off + bcBand, cy1) -
            Mean(g, iw, ih, l - off - bcBand, cy0, l - off, cy1));
        double minContrast = Math.Min(topContrast, leftContrast);

        double boundaryScore = Clamp01((minContrast - 4) / 6);

        // ---- ④ 纯色深色块（聊天框那种）：大面积才扣分 ----
        const int bs = 16;
        int blocks = 0, darkBlocks = 0;
        for (int by = y0; by + bs <= y1; by += bs)
        {
            for (int bx = x0; bx + bs <= x1; bx += bs)
            {
                MeanStd(g, iw, ih, bx, by, bx + bs, by + bs, 1, out double bm, out double bsd);
                blocks++;
                if (bsd < 2.5 && bm < 40) darkBlocks++;
            }
        }
        double darkFrac = blocks > 0 ? darkBlocks / (double)blocks : 0;
        double cleanScore = 1 - Math.Min(1, darkFrac / 0.35);

        double conf = 0.40 * edgeScore + 0.25 * textureScore
                    + 0.15 * cleanScore + 0.20 * boundaryScore;

        // 硬闸门：有一条边的外侧和内侧几乎一样 → 这个框多半落在小地图内部，不可信
        if (minContrast < 4.0) conf = Math.Min(conf, 0.55);

        metrics = $"内均值{inMean:0.0}/内方差{inStd:0.0}/外方差{outStd:0.0} " +
                  $"上边{topFrac:0.00}/左边{leftFrac:0.00} 深色块{darkFrac:0.00} " +
                  $"边界差{topContrast:0.0}/{leftContrast:0.0} " +
                  $"分项[纹理{textureScore:0.00} 边{edgeScore:0.00} 干净{cleanScore:0.00} 边界{boundaryScore:0.00}]";
        return Clamp01(conf);
    }

    private static double Clamp01(double v) => v < 0 ? 0 : (v > 1 ? 1 : v);

    /// <summary>一块区域的灰度均值（越界自动裁剪；空区域返回 0）。</summary>
    private static double Mean(byte[] g, int iw, int ih, int x0, int y0, int x1, int y1)
    {
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(iw, x1); y1 = Math.Min(ih, y1);
        long sum = 0; int n = 0;
        for (int y = y0; y < y1; y++)
        {
            int row = y * iw;
            for (int x = x0; x < x1; x++)
            {
                sum += g[row + x];
                n++;
            }
        }
        return n == 0 ? 0 : sum / (double)n;
    }

    private static void Accumulate(byte[] g, int iw, int ih,
        int x0, int y0, int x1, int y1, int step,
        ref long sum, ref long sum2, ref int n)
    {
        x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
        x1 = Math.Min(iw, x1); y1 = Math.Min(ih, y1);
        for (int y = y0; y < y1; y += step)
        {
            int row = y * iw;
            for (int x = x0; x < x1; x += step)
            {
                int v = g[row + x];
                sum += v; sum2 += (long)v * v; n++;
            }
        }
    }

    private static void MeanStd(byte[] g, int iw, int ih,
        int x0, int y0, int x1, int y1, int step,
        out double mean, out double std)
    {
        long sum = 0, sum2 = 0; int n = 0;
        Accumulate(g, iw, ih, x0, y0, x1, y1, step, ref sum, ref sum2, ref n);
        if (n == 0) { mean = 0; std = 0; return; }
        mean = sum / (double)n;
        double var = sum2 / (double)n - mean * mean;
        std = Math.Sqrt(Math.Max(0, var));
    }

    // ================================================================ 图像 / 坐标

    /// <summary>客户区（不含标题栏/边框）的屏幕矩形。物理像素，与 WGC/PrintWindow 一致。</summary>
    private static Rect GetClientScreenRect(IntPtr hwnd)
    {
        try
        {
            if (!GetClientRect(hwnd, out var r)) return Rect.Empty;
            int w = r.Right - r.Left, h = r.Bottom - r.Top;
            if (w <= 0 || h <= 0) return Rect.Empty;

            var origin = new POINT { X = 0, Y = 0 };
            if (!ClientToScreen(hwnd, ref origin)) return Rect.Empty;

            return new Rect(origin.X, origin.Y, w, h);
        }
        catch { return Rect.Empty; }
    }

    /// <summary>转 8 位灰度（不缩放：边线检测要 1px 精度）。</summary>
    private static byte[]? ToGray(BitmapSource src, out int w, out int h)
    {
        w = 0; h = 0;
        try
        {
            BitmapSource conv = src.Format == PixelFormats.Gray8
                ? src
                : new FormatConvertedBitmap(src, PixelFormats.Gray8, null, 0);
            w = conv.PixelWidth;
            h = conv.PixelHeight;
            if (w <= 0 || h <= 0) return null;
            var buf = new byte[w * h];
            conv.CopyPixels(buf, w, 0);
            return buf;
        }
        catch { return null; }
    }
}
