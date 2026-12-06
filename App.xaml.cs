using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using WoWSBattleAssistant.Services;

namespace WoWSBattleAssistant;

public partial class App : Application
{
    // ================================================================ 单实例

    private static Mutex? _instanceMutex;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private const int SW_RESTORE = 9;
    private const int SW_SHOW = 5;

    /// <summary>
    /// **单实例保护**（很重要，不是可选项）。
    ///
    /// 这个程序常驻内存：WPF 本体 + 22 MB 语音原生库（sherpa-onnx）+ 26 MB 中文模型，
    /// 单个实例提交内存就几百 MB。用户在托盘里看不到窗口时会以为没启动，再双击一次，
    /// 就成了两个实例；开黑打完一局再点几次，能叠到好几个 —— 叠加正在运行的游戏
    /// （提交 4 GB 以上），一旦把页面文件顶满，系统会报 0xc000012d（提交限制），
    /// 表现为整个桌面短暂卡死。实测已经踩过一次。
    ///
    /// 所以第二个实例必须**把已存在的窗口叫出来然后自己退出**，而不是再起一份。
    /// </summary>
    private bool EnsureSingleInstance()
    {
        try
        {
            // 【2026-11-14 修复】Global\ → Local\：
        // Global 命名空间跨所有会话（含远程桌面/其它 Windows 用户），
        // 另一个用户登录着本程序时，这边会「已在运行」而拒绝启动。
        // 单实例的本意只是防同一天某桌面双开，Local\（按会话隔离）才是对的。
        _instanceMutex = new Mutex(true, @"Local\WoWSBattleAssistant.SingleInstance", out bool createdNew);
            if (createdNew) return true;

            // 已有实例：把它的主窗口叫到前面（窗口可能在托盘里，是隐藏状态，也能找到）
            var hwnd = FindWindow(null, "战舰世界 战术助手");
            if (hwnd != IntPtr.Zero)
            {
                ShowWindow(hwnd, SW_RESTORE);
                ShowWindow(hwnd, SW_SHOW);
                SetForegroundWindow(hwnd);
            }
            AppLog.Info("检测到程序已在运行，已唤醒已有窗口并退出本次启动。");
            return false;
        }
        catch (Exception ex)
        {
            // 互斥体创建失败（权限/命名冲突）时不要阻止启动，宁可多开也别打不开
            AppLog.Warn("单实例检查失败（按多开处理）: " + ex.Message);
            return true;
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        if (!EnsureSingleInstance())
        {
            Shutdown();
            return;
        }

        base.OnStartup(e);
        // 舰船名映射表：内部名 → 中文名。启动加载一次，失败只记日志不阻断。
        ShipNameResolver.Load();
        // 主炮数据（射程/初速/弹重）：替换原来『射程按 15km 猜』的做法
        GunDataService.Load();
        // UI 线程未处理异常：记录日志并提示后继续运行，避免无声闪退
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 非 UI 线程的致命异常：以前这段注册在 MainWindow 里，而 MainWindow 是死代码
        // → crash.log 从来没写过，进程崩了没有任何证据。现在迁到这里。
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception;
            var detail = DescribeException(ex) + "\n" + args;
            try { AppLog.Error("进程级未处理异常: " + DescribeException(ex), ex); } catch { }
            try
            {
                var dir = Path.GetDirectoryName(AppLog.LogPath) ?? AppContext.BaseDirectory;
                Directory.CreateDirectory(dir);
                File.AppendAllText(Path.Combine(dir, "crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] fatal={args.IsTerminating}\n{detail}\n\n");
            }
            catch { }
        };

        // 后台任务（async void 之外）的未观察异常：仅记录，不阻止进程
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("后台任务未处理异常: " + DescribeException(args.Exception));
            args.SetObserved();
        };
    }

    private static void OnDispatcherUnhandledException(
        object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // TargetInvocationException 的外层消息永远是"调用目标发生异常"，
        // 真正原因（尤其是 XAML 解析错误）在 InnerException 里。
        // 不把内层打出来，日志等于没用 —— 这次就是因为只记了外层，排查多花了一轮。
        var detail = DescribeException(e.Exception);
        AppLog.Error("UI 线程未处理异常 | " + detail);
        try
        {
            MessageBox.Show(
                "程序遇到未处理的错误：\n" + detail + "\n\n" +
                "详情已写入应用日志（设置 → 其他设置 → 日志），可导出后反馈。",
                "WoWS Battle Assistant", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch { /* 弹窗失败不继续抛 */ }
        // 记录并提示后继续运行，不让一个异常把整个程序拖垮
        e.Handled = true;
    }

    /// <summary>把异常链压成一段可读文本（含内层异常 + 首个带行号的堆栈帧），便于定位。</summary>
    private static string DescribeException(Exception? ex)
    {
        if (ex == null) return "(null)";
        var sb = new StringBuilder();
        var cur = ex;
        int depth = 0;
        while (cur != null && depth < 5)
        {
            sb.Append(depth == 0 ? "" : "\n  → 内层: ");
            sb.Append(cur.GetType().Name).Append(": ").Append(cur.Message);
            cur = cur.InnerException;
            depth++;
        }
        var frame = ex.StackTrace?
            .Split('\n')
            .Select(l => l.Trim())
            .FirstOrDefault(l => l.Contains(":line", StringComparison.Ordinal));
        if (!string.IsNullOrWhiteSpace(frame)) sb.Append("\n  位置: ").Append(frame);

        // 内层异常才是真凶，把它的完整堆栈也带上（外层堆栈通常只有 dispatcher 帧）
        var innermost = ex;
        while (innermost.InnerException != null) innermost = innermost.InnerException;
        if (innermost != ex && !string.IsNullOrWhiteSpace(innermost.StackTrace))
            sb.Append("\n  内层堆栈:\n").Append(innermost.StackTrace);

        return sb.ToString();
    }
}
