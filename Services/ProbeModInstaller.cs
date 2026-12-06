using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 安装 / 卸载「实时数据探针」模组（WowsBAProbe）。
///
/// 【为什么需要它】
/// 项目以前只能靠外部脚本（Tools\install_probe.ps1）装模组，用户在界面里找不到入口，
/// 而自助排障页却写着"到设置安装模组"——是个死链。现在把这件事做进程序：
/// 一键安装/修复/卸载，并显示模组目录与状态。
///
/// 【和 WowsModInstaller 的区别】
/// WowsModInstaller 管的是旧的 WowsBAMod（读 players.json/state.json）。
/// 那个模组的数据格式拿不到"当前血量 / 是否点亮 / 世界坐标"，
/// 现在实时数据走的是 WowsBAProbe（探针），所以本类单独管理它。
/// 两者的共同点是：都只是往 res_mods 里放一个 Python 文件，只读游戏以外的东西。
///
/// 【安全边界】
/// 只在 res_mods\PnFMods\ 下创建/删除自己的目录，不碰游戏本体任何文件。
/// </summary>
public static class ProbeModInstaller
{
    public const string ModName = "WowsBAProbe";
    private const string MainPyResource = "WoWSBattleAssistant.GameMods.WowsBAProbe.Main.py";

    /// <summary>模组目录：&lt;游戏&gt;\bin\&lt;版本&gt;\res_mods\PnFMods\WowsBAProbe</summary>
    public static string? GetProbeDir(string? gamePath)
    {
        var resMods = WowsModInstaller.ResolveResModsDir(gamePath);
        return resMods == null ? null : Path.Combine(resMods, "PnFMods", ModName);
    }

    /// <summary>PnFModsLoader.py 的路径（ModsAPI 的激活入口）。</summary>
    public static string? GetLoaderPath(string? gamePath)
    {
        var resMods = WowsModInstaller.ResolveResModsDir(gamePath);
        return resMods == null ? null : Path.Combine(resMods, "PnFModsLoader.py");
    }

    public static bool IsInstalled(string? gamePath)
    {
        var dir = GetProbeDir(gamePath);
        if (dir == null) return false;
        var f = Path.Combine(dir, "Main.py");
        try { return File.Exists(f) && new FileInfo(f).Length > 1024; }
        catch { return false; }
    }

    /// <summary>从程序内嵌资源读出探针源码。</summary>
    private static string? ReadEmbeddedSource()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream(MainPyResource);
            if (stream != null)
            {
                using var sr = new StreamReader(stream, Encoding.UTF8);
                return sr.ReadToEnd();
            }

            // 兜底：内嵌资源名可能因目录大小写/命名规则变化，按后缀再找一次
            foreach (var name in asm.GetManifestResourceNames())
            {
                if (!name.EndsWith("WowsBAProbe.Main.py", StringComparison.OrdinalIgnoreCase))
                    continue;
                using var s2 = asm.GetManifestResourceStream(name);
                if (s2 == null) continue;
                using var sr2 = new StreamReader(s2, Encoding.UTF8);
                return sr2.ReadToEnd();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("读取内嵌探针源码失败: " + ex.Message);
        }

        // 最后兜底：开发期直接从工程目录读
        try
        {
            var dev = Path.Combine(AppContext.BaseDirectory, "GameMods", ModName, "Main.py");
            if (File.Exists(dev)) return File.ReadAllText(dev);
            var dev2 = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "GameMods", ModName, "Main.py"));
            if (File.Exists(dev2)) return File.ReadAllText(dev2);
        }
        catch { }
        return null;
    }

    /// <summary>
    /// 安装/修复。会做三件事：
    ///   1. 写 PnFMods\WowsBAProbe\Main.py
    ///   2. 若 PnFModsLoader.py 为空（某些模组包管理器会写成 0 字节），补写激活内容
    ///   3. 确保数据目录存在（模组会把 JSON 写在这里）
    /// </summary>
    public static (bool Ok, string Message) Install(string? gamePath)
    {
        try
        {
            var dir = GetProbeDir(gamePath);
            if (dir == null)
                return (false, "找不到游戏目录：请先在设置里指定「游戏根目录」（含 bin 文件夹的那一层）");

            var src = ReadEmbeddedSource();
            if (string.IsNullOrWhiteSpace(src) || src!.Length < 1024)
                return (false, "程序内缺少模组源码（内嵌资源丢失），请重新安装本程序");

            Directory.CreateDirectory(dir);
            var dst = Path.Combine(dir, "Main.py");
            // 用 UTF-8 无 BOM 写：Python 2 遇到 BOM 会报 SyntaxError（踩过）
            File.WriteAllText(dst, src, new UTF8Encoding(false));

            var loader = GetLoaderPath(gamePath);
            var loaderFixed = false;
            if (loader != null)
            {
                bool needStub = !File.Exists(loader) || new FileInfo(loader).Length == 0;
                if (needStub)
                {
                    File.WriteAllText(loader, "# ModsAPI activation\n", new UTF8Encoding(false));
                    loaderFixed = true;
                }
            }

            var dataDir = Path.Combine(dir, "data");
            try { Directory.CreateDirectory(dataDir); } catch { }

            var version = WowsModInstaller.ResolveVersionLabel(gamePath);
            var msg = $"已安装到：{dst}（客户端 {version}）" +
                      (loaderFixed ? "\n另外修复了 PnFModsLoader.py（原本是 0 字节，会导致模组不加载）" : "") +
                      "\n\n⚠ 模组只在游戏启动时加载，请重启游戏。";
            return (true, msg);
        }
        catch (Exception ex)
        {
            return (false, "安装失败：" + ex.Message);
        }
    }

    /// <summary>卸载：只删自己的模组目录。</summary>
    public static (bool Ok, string Message) Uninstall(string? gamePath)
    {
        try
        {
            var dir = GetProbeDir(gamePath);
            if (dir == null) return (false, "找不到游戏目录");
            if (!Directory.Exists(dir)) return (true, "模组本来就没安装。");
            Directory.Delete(dir, recursive: true);
            return (true, "已卸载。重启游戏后生效。");
        }
        catch (Exception ex)
        {
            return (false, "卸载失败（游戏可能正在运行，占用了文件）：" + ex.Message);
        }
    }

    /// <summary>给界面显示的状态摘要。</summary>
    public static string DescribeStatus(string? gamePath)
    {
        try
        {
            var resMods = WowsModInstaller.ResolveResModsDir(gamePath);
            if (resMods == null)
                return "⚠ 未找到游戏目录 —— 请到「主要设置」指定游戏根目录";

            var dir = GetProbeDir(gamePath);
            var version = WowsModInstaller.ResolveVersionLabel(gamePath);
            if (!IsInstalled(gamePath))
                return $"✗ 未安装（客户端 {version}）\n目标目录：{dir}";

            var file = Path.Combine(dir!, "Main.py");
            var info = new FileInfo(file);
            var loader = GetLoaderPath(gamePath);
            var loaderNote = (loader != null && File.Exists(loader) && new FileInfo(loader).Length == 0)
                ? "\n⚠ PnFModsLoader.py 是 0 字节，点「安装/修复」可一并修好"
                : "";

            // 模组是否已经产出数据（说明游戏里跑过）
            var live = Directory.Exists(dir)
                ? Directory.GetFiles(dir, "*.json")
                : Array.Empty<string>();
            var dataNote = live.Length == 0
                ? "\n尚未检测到数据文件（还没在游戏里跑过）"
                : $"\n已产出 {live.Length} 个数据文件";

            return $"✓ 已安装（客户端 {version}）\n文件：{file}\n大小：{info.Length / 1024} KB · 更新 {info.LastWriteTime:MM-dd HH:mm}" +
                   loaderNote + dataNote;
        }
        catch (Exception ex)
        {
            return "检查失败：" + ex.Message;
        }
    }
}
