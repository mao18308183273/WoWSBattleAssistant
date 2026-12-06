using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media.Imaging;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 自动定位小地图在屏幕上的矩形，省掉"手动框选"。
///
/// 【为什么"能算"】
/// 小地图的位置/尺寸取决于：窗口大小、UI 缩放、minimapSizeIndex 档位。
/// 尺寸公式已经从游戏自己的 UI 脚本里读到（196×档位系数，实测 0~5 共 6 档），
/// 且小地图固定右下贴边 —— 所以正常路径是"算"，图像检测只作兜底。
/// （本文件下文保留的旧图像检测按"边框亮度突变"打分，容易把小地图旁边的聊天框框进来，
///   这正是 1104,468,816,612 那个 bug 的来源，只在几何校验失败时才走。）
///
/// 【关键前提】
/// 必须在 **PrintWindow / WGC 抓到的游戏画面**上检测，不能用屏幕截图：
/// 否则会把我们自己的悬浮面板、聊天框也当成候选（实测过，误判很严重）。
///
/// 【策略（2026-10 改版）】
/// 0) **优先"算"**：小地图尺寸由游戏设置 minimapSizeIndex 唯一决定（见 MinimapGeometry，
///    公式来自游戏自身的 UI 脚本：边长 = 196 × 档位系数，右下贴边）。先读 preferences.xml，
///    算出矩形，再用真实画面校验（上/左边直线 + 内外纹理差 + 边界两侧色差 + 纯色深色块）。
///    校验过了就直接返回。
///    为什么不再靠图像猜：旧版按"边框亮度突变"找边界，会把右下角的聊天框/队伍面板一起框进来
///    （日志里的 1104,468,816,612 就是这个 bug），画船必然偏。
/// 1) 算出/校验失败时，才退回下面的图像检测：
///    只看右下区域（小地图固定在右下角），逐条扫描可能的左/上边界打分；
/// 2) 分数太低就判定失败，让用户手动框选（宁可让他框一次，也别画错位置）。
/// </summary>
public static class MinimapAutoLocator
{
    /// <summary>检测结果。</summary>
    public sealed class Result
    {
        public bool Success { get; set; }
        /// <summary>屏幕坐标下的矩形。</summary>
        public Rect Region { get; set; }
        /// <summary>置信度 0~1（越高越可靠）。</summary>
        public double Confidence { get; set; }
        public string Message { get; set; } = "";
    }

    /// <summary>
    /// 在给定的游戏窗口里自动找小地图。
    /// </summary>
    /// <param name="hwnd">游戏窗口句柄</param>
    public static Result Locate(IntPtr hwnd)
    {
        var r = new Result();
        try
        {
            if (hwnd == IntPtr.Zero)
            {
                r.Message = "没找到游戏窗口";
                return r;
            }

            // ================= ① 先算：游戏档位 → 几何模型 → 画面校验 =================
            //
            // 【为什么把这段放在最前面】
            // 小地图不是"找"出来的，是"算"出来的：尺寸只由 minimapSizeIndex 决定，
            // 位置固定右下贴边。算出来的矩形是唯一的，再用画面做一次证据校验，
            // 比在整块右下图里猜边界可靠得多 —— 旧逻辑正是把聊天框一起框进去了。
            //
            // 游戏路径优先用设置里的；没填时 MinimapGeometry 会从窗口进程 exe 往上找。
            try
            {
                string? gamePath = null;
                try { gamePath = SettingsStore.Load().GamePath; } catch { /* 配置读失败不影响计算 */ }

                var geo = MinimapGeometry.Resolve(hwnd, gamePath, out double geoConf, out string geoDetail);
                if (geo is Rect gr && !gr.IsEmpty)
                {
                    r.Success = true;
                    r.Region = gr;
                    r.Confidence = Math.Clamp(geoConf, 0.0, 1.0);
                    r.Message = $"已按游戏档位算出：{gr.Width:0}×{gr.Height:0} @ ({gr.X:0},{gr.Y:0})，" +
                                $"置信度 {geoConf:P0}";
                    AppLog.Info("小地图自动检测 | 几何模型 | " + geoDetail);
                    return r;
                }
                AppLog.Info("小地图几何模型未通过校验，回退图像检测 | " + geoDetail);
            }
            catch (Exception ex)
            {
                // 几何这条路任何异常都不许挡住兜底逻辑
                AppLog.Warn("小地图几何定位异常，回退图像检测: " + ex.Message);
            }

            // 抓整个客户区。
            //
            // 【实测结论，很重要】
            // `PrintWindow(PW_RENDERFULLCONTENT)` 对《战舰世界》**返回失败**（D3D11 交换链不让读），
            // 拿不到画面。所以这里必须分两条路：
            //   ① 游戏在前台 → 直接抓屏幕（此时屏幕那块内容就是游戏自己）
            //   ② 游戏在后台 → 放弃（屏幕上那块是别的窗口，抓了就是错的）
            //     真正的"后台抓图"需要 Windows Graphics Capture（Win10 1903+），GDI 走不通。
            var winRect = GameInputHelper.GetWindowScreenRect(hwnd);
            if (winRect.IsEmpty)
            {
                r.Message = "拿不到游戏窗口位置";
                return r;
            }

            // ① WGC：被遮挡也能抓，这是唯一"后台也能自动检测"的路
            var shot = WgcCaptureService.CaptureWindow(hwnd, 3000);

            // ② 其次 GDI 窗口抓图
            shot ??= WindowCaptureService.CaptureWindowRegion(hwnd, winRect);

            // ③ 最后：只有游戏在前台时才允许屏幕抓图
            if (shot == null)
            {
                if (!WindowCaptureService.IsForeground(hwnd))
                {
                    r.Message = "抓不到游戏画面（WGC 与 GDI 都失败，且游戏不在前台），请手动框选";
                    return r;
                }
                shot = ScreenCaptureService.CaptureRegion(winRect);
            }
            if (shot == null)
            {
                r.Message = "抓不到游戏画面，请手动框选";
                return r;
            }

            var gray = ToGray(shot, out int w, out int h);
            if (gray == null || w < 200 || h < 200)
            {
                r.Message = "画面太小，无法检测";
                return r;
            }

            // 只搜右下 45% 宽 / 55% 高（小地图固定在这里）
            int x0 = (int)(w * 0.55), y0 = (int)(h * 0.40);

            double bestScore = 0;
            int bestLeft = -1, bestTop = -1;

            // 左边界候选：右侧 1/3 内；上边界候选：下方 50% 内
            for (int left = x0; left < w - 60; left += 3)
            {
                // 边界的"垂直线"强度：这一列比左右各 4px 明显不同
                double colEdge = EdgeStrengthCol(gray, w, h, left, y0);
                if (colEdge < 6) continue;

                for (int top = y0; top < h - 60; top += 3)
                {
                    double rowEdge = EdgeStrengthRow(gray, w, h, top, left);
                    if (rowEdge < 6) continue;

                    // 候选矩形：从左/上边界一直延伸到画面右/下边缘（小地图贴边）
                    int rw = w - left;
                    int rh = h - top;
                    if (rw < 120 || rh < 120) continue;

                    // 内外色差 + 内部方差
                    double innerVar = Variance(gray, w, left + 6, top + 6, rw - 12, rh - 12);
                    double outerDiff = OuterDifference(gray, w, h, left, top);
                    double score = colEdge * 1.5 + rowEdge * 1.5 + outerDiff + Math.Min(innerVar, 60) * 0.8;

                    if (score > bestScore) { bestScore = score; bestLeft = left; bestTop = top; }
                }
            }

            if (bestLeft < 0 || bestScore < 40)
            {
                r.Message = $"没检测到小地图（置信度 {bestScore:0}），请手动框选";
                return r;
            }

            // 把窗口内坐标换算成屏幕坐标
            double sx = winRect.Width / w;
            double sy = winRect.Height / h;
            var rect = new Rect(
                winRect.X + bestLeft * sx,
                winRect.Y + bestTop * sy,
                (w - bestLeft) * sx,
                (h - bestTop) * sy);

            r.Success = true;
            r.Region = rect;
            r.Confidence = Math.Min(1.0, bestScore / 120.0);
            r.Message = $"已自动检测：{rect.Width:0}×{rect.Height:0} @ ({rect.X:0},{rect.Y:0})，置信度 {r.Confidence:P0}";
            AppLog.Info("小地图自动检测 | " + r.Message);
            return r;
        }
        catch (Exception ex)
        {
            r.Message = "检测异常：" + ex.Message;
            AppLog.Warn("小地图自动检测失败: " + ex.Message);
            return r;
        }
    }

    // ================================================================ 图像工具

    /// <summary>转灰度并缩到不超过 480 宽（检测够用，快很多）。</summary>
    private static byte[]? ToGray(BitmapSource src, out int w, out int h)
    {
        w = 0; h = 0;
        try
        {
            var conv = new FormatConvertedBitmap(src, System.Windows.Media.PixelFormats.Gray8, null, 0);
            int sw = conv.PixelWidth, sh = conv.PixelHeight;
            int step = Math.Max(1, sw / 480);
            w = sw / step;
            h = sh / step;
            var buf = new byte[w * h];
            var srcBuf = new byte[sw * sh];
            conv.CopyPixels(srcBuf, sw, 0);

            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                    buf[y * w + x] = srcBuf[(y * step) * sw + (x * step)];

            return buf;
        }
        catch { return null; }
    }

    private static double EdgeStrengthCol(byte[] g, int w, int h, int x, int yStart)
    {
        if (x < 4 || x >= w - 4) return 0;
        double sum = 0;
        int n = 0;
        for (int y = yStart; y < h; y += 2)
        {
            int mid = g[y * w + x];
            int l = g[y * w + x - 4];
            int r = g[y * w + x + 4];
            sum += Math.Abs(mid - (l + r) / 2.0);
            n++;
        }
        return n == 0 ? 0 : sum / n;
    }

    private static double EdgeStrengthRow(byte[] g, int w, int h, int y, int xStart)
    {
        if (y < 4 || y >= h - 4) return 0;
        double sum = 0;
        int n = 0;
        for (int x = xStart; x < w; x += 2)
        {
            int mid = g[y * w + x];
            int up = g[(y - 4) * w + x];
            int dn = g[(y + 4) * w + x];
            sum += Math.Abs(mid - (up + dn) / 2.0);
            n++;
        }
        return n == 0 ? 0 : sum / n;
    }

    private static double Variance(byte[] g, int w, int x, int y, int ww, int hh)
    {
        double sum = 0, sum2 = 0;
        int n = 0;
        for (int yy = y; yy < y + hh; yy += 3)
        {
            if (yy < 0) continue;
            for (int xx = x; xx < x + ww; xx += 3)
            {
                if (xx < 0 || xx >= w) continue;
                double v = g[yy * w + xx];
                sum += v; sum2 += v * v; n++;
            }
        }
        if (n < 20) return 0;
        double mean = sum / n;
        return Math.Sqrt(Math.Max(0, sum2 / n - mean * mean));
    }

    /// <summary>小地图内部与"它左上方"的亮度/纹理差异：地图和海面明显不同。</summary>
    private static double OuterDifference(byte[] g, int w, int h, int left, int top)
    {
        // 取内部中间一小块
        int iw = Math.Min(60, (w - left) / 3);
        int ih = Math.Min(60, (h - top) / 3);
        if (iw < 10 || ih < 10) return 0;

        double inner = Mean(g, w, h, left + (w - left) / 2 - iw / 2, top + (h - top) / 2 - ih / 2, iw, ih);

        // 取左上方一块（小地图外面，通常是海面）
        int ox = Math.Max(0, left - 80);
        int oy = Math.Max(0, top - 80);
        double outer = Mean(g, w, h, ox, oy, Math.Min(60, w - ox), Math.Min(60, h - oy));

        return Math.Abs(inner - outer);
    }

    private static double Mean(byte[] g, int w, int h, int x, int y, int ww, int hh)
    {
        double sum = 0; int n = 0;
        for (int yy = y; yy < y + hh && yy < h; yy++)
            for (int xx = x; xx < x + ww && xx < w; xx++)
            { sum += g[yy * w + xx]; n++; }
        return n == 0 ? 0 : sum / n;
    }
}
