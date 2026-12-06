using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace WoWSBattleAssistant.Services.Speech;

/// <summary>
/// sherpa-onnx 中文模型的导入 / 定位工具（设置页「导入模型」和引擎启动都用它）。
///
/// 【为什么模型不进安装包】
/// 模型压缩包 20.3MB、解压约 25.8MB，且许可证与权重来源需要用户自己确认；
/// 装到安装目录（Program Files）普通用户还没写权限。所以：
///   · 程序只带 NuGet 里的原生库（22MB）；
///   · 模型由用户下载后点「导入模型」放进 %APPDATA%\WoWSBattleAssistant\models\；
///   · 缺模型时引擎启动失败，并由 SpeechEngineHost 自动降级到 Windows SAPI。
///
/// 【为什么还要做「ASCII 镜像」】
/// 实测（见 SherpaSpeechEngine 顶部注释第 5 条）：sherpa 原生层用 C 的 fopen 打开模型路径，
/// Windows 上不走 UTF-8。模型目录或 %APPDATA% 里一旦有中文（用户名叫"张三"、
/// 或用户自己建了中文目录），原生层就报 "tokens: '...' does not exist"，
/// 更糟的是构造函数可能返回空句柄，随后 NRE。
/// 硬链接（同卷免费、不占额外空间）到纯 ASCII 路径即可绕过；跨卷时退化成复制。
/// </summary>
public static class SherpaModelImporter
{
    /// <summary>官方发布包名：放进 models 根目录的默认子目录名。</summary>
    public const string DefaultModelFolderName = "sherpa-onnx-streaming-zipformer-small-ctc-zh-int8-2025-04-01";

    /// <summary>模型下载地址（约 20.3MB，解压后 25.8MB）。</summary>
    public const string DownloadUrl =
        "https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/" +
        DefaultModelFolderName + ".tar.bz2";

    /// <summary>缺模型时给用户看的说明（引擎启动失败和设置页共用，避免两处文案不一致）。</summary>
    public static string MissingModelAdvice =>
        "请在设置 → 语音设置里点「📦 导入模型…」选择解压后的 " + DefaultModelFolderName + " 目录；" +
        "下载地址：" + DownloadUrl +
        "（tar.bz2，用 7-Zip / tar -xjf 解压，解压后应包含 model.int8.onnx、tokens.txt）。" +
        "在此之前语音识别会自动使用 Windows 自带引擎。";

    /// <summary>模型安装根目录：%APPDATA%\WoWSBattleAssistant\models（沿用原 Vosk 的目录，方便迁移）。</summary>
    public static string TargetModelsDir
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(appData)) appData = Path.GetTempPath();
            return Path.Combine(appData, "WoWSBattleAssistant", "models");
        }
    }

    /// <summary>
    /// 判断一个目录是否"看起来像" sherpa 模型目录。
    /// 只看名字不够：用户常把内层目录也改名，所以按**关键文件**判断。
    /// </summary>
    public static bool LooksLikeSherpaModel(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return false;
        try
        {
            if (!Directory.Exists(dir)) return false;
            bool hasTokens = File.Exists(Path.Combine(dir, "tokens.txt"));
            bool hasModel = File.Exists(Path.Combine(dir, "model.int8.onnx"))
                            || File.Exists(Path.Combine(dir, "model.onnx"));
            return hasTokens && hasModel;
        }
        catch { return false; }
    }

    // ═══════════════════════════════════════════════════════════════════
    //  定位
    // ═══════════════════════════════════════════════════════════════════

    /// <summary>
    /// 找到可用的模型目录。
    /// 顺序：设置里指定的 → %APPDATA%\...\models\默认名 → models\* → 程序目录\models\*。
    /// 找不到返回 null，并通过 <paramref name="tried"/> 带回查过的位置（写进状态栏给用户看）。
    /// </summary>
    public static string? ResolveModelDirectory(string? preferredPath, out List<string> tried)
    {
        tried = new List<string>();

        // ① 用户显式指定的
        if (!string.IsNullOrWhiteSpace(preferredPath))
        {
            string p = preferredPath!.Trim().Trim('"');
            tried.Add(p);
            string? hit = TryAccept(p);
            if (hit != null) return hit;
        }

        var roots = new List<string>();
        try { roots.Add(TargetModelsDir); } catch { }
        try { roots.Add(Path.Combine(AppContext.BaseDirectory, "models")); } catch { }
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
                roots.Add(Path.Combine(localAppData, "WoWSBattleAssistant", "models"));
        }
        catch { }

        foreach (string root in roots)
        {
            // ② 默认名（最常见）
            string named = Path.Combine(root, DefaultModelFolderName);
            tried.Add(named);
            if (LooksLikeSherpaModel(named)) return named;

            // ③ 根目录下任意一个符合特征的同级目录
            try
            {
                if (!Directory.Exists(root)) continue;
                foreach (string d in Directory.GetDirectories(root))
                {
                    if (!tried.Contains(d, StringComparer.OrdinalIgnoreCase)) tried.Add(d);
                    if (LooksLikeSherpaModel(d)) return d;
                }
            }
            catch { /* 单个根目录不可读不影响继续找 */ }
        }

        return null;
    }

    /// <summary>
    /// 用户指定的路径接受三种形态：模型根 / 模型根的上一层（只含一个模型子目录）/ 指向 onnx 文件。
    /// </summary>
    private static string? TryAccept(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                string? parent = Path.GetDirectoryName(path);
                return LooksLikeSherpaModel(parent) ? parent : null;
            }
            if (!Directory.Exists(path)) return null;
            if (LooksLikeSherpaModel(path)) return path;

            var subs = Directory.GetDirectories(path).Where(LooksLikeSherpaModel).Take(2).ToArray();
            return subs.Length == 1 ? subs[0] : null;
        }
        catch { return null; }
    }

    /// <summary>列出已导入的模型目录（设置页显示用）。</summary>
    public static IReadOnlyList<string> ListInstalledModels()
    {
        try
        {
            string root = TargetModelsDir;
            if (!Directory.Exists(root)) return Array.Empty<string>();
            return Directory.GetDirectories(root)
                .Where(LooksLikeSherpaModel)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    // ═══════════════════════════════════════════════════════════════════
    //  ASCII 镜像（绕过原生层读不了中文路径的坑）
    // ═══════════════════════════════════════════════════════════════════

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

    /// <summary>
    /// 返回一个「原生层一定能打开」的模型目录。
    /// 路径本来就是纯 ASCII 时原样返回（绝大多数情况，零开销）；
    /// 含非 ASCII 字符时在某个 ASCII 可写根目录下建一份硬链接镜像。
    /// </summary>
    /// <param name="modelDir">真实模型目录。</param>
    /// <param name="note">给日志的说明（做了什么镜像 / 为什么失败）；无需镜像时为 null。</param>
    public static string EnsureAsciiLoadableDir(string modelDir, out string? note)
    {
        note = null;
        if (IsAsciiPath(modelDir)) return modelDir;

        try
        {
            string? baseDir = FindAsciiWritableBase();
            if (baseDir == null)
            {
                note = "模型路径含非 ASCII 字符（" + modelDir + "），且找不到可写的纯 ASCII 目录做镜像；" +
                       "请把模型放到纯英文路径（例如 C:\\sherpa-model）。";
                AppLog.Warn(note);
                return modelDir;      // 仍然尝试直连，让原生层给出它的错误
            }

            // 用真实路径的哈希做目录名：同一个模型重复启动直接复用，不同模型互不干扰
            string key = ShortHash(modelDir);
            string mirror = Path.Combine(baseDir, "sherpa_ascii_" + key);
            Directory.CreateDirectory(mirror);

            // 只镜像原生层真正要打开的文件（模型本体 / token 表 / bbpe 词典）
            int linked = 0, copied = 0;
            foreach (string name in new[] { "model.int8.onnx", "model.onnx", "tokens.txt", "bbpe.model", "bpe.model" })
            {
                string src = Path.Combine(modelDir, name);
                if (!File.Exists(src)) continue;
                string dst = Path.Combine(mirror, name);

                try
                {
                    var srcInfo = new FileInfo(src);
                    if (File.Exists(dst))
                    {
                        var dstInfo = new FileInfo(dst);
                        // 硬链接与源是同一个 inode，长度必然一致；复制出来的要对一下大小
                        if (dstInfo.Length == srcInfo.Length) continue;
                        File.Delete(dst);
                    }

                    if (CreateHardLink(dst, src, IntPtr.Zero)) linked++;
                    else
                    {
                        File.Copy(src, dst, overwrite: true);
                        copied++;
                    }
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"sherpa 模型镜像失败（{name}）：{ex.Message}");
                }
            }

            if (!LooksLikeSherpaModel(mirror))
            {
                note = "模型路径含非 ASCII 字符，且镜像到 " + mirror + " 失败（文件没齐）。";
                AppLog.Warn(note);
                return modelDir;
            }

            note = $"原路径含非 ASCII 字符，已镜像到 {mirror}（硬链接 {linked} 个、复制 {copied} 个）";
            return mirror;
        }
        catch (Exception ex)
        {
            note = "模型路径含非 ASCII 字符，镜像失败：" + ex.Message;
            AppLog.Warn(note);
            return modelDir;
        }
    }

    /// <summary>找一个存在、可写、且整条路径都是 ASCII 的根目录。</summary>
    private static string? FindAsciiWritableBase()
    {
        var candidates = new List<string>();
        try { candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WoWSBattleAssistant", "models_ascii")); } catch { }
        try { candidates.Add(Path.Combine(Path.GetTempPath(), "WoWSBattleAssistant", "models_ascii")); } catch { }
        try { candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WoWSBattleAssistant", "models_ascii")); } catch { }
        try { candidates.Add(Path.Combine(AppContext.BaseDirectory, "models_ascii")); } catch { }
        candidates.Add(Path.Combine("C:\\", "ProgramData", "WoWSBattleAssistant", "models_ascii"));

        foreach (string c in candidates)
        {
            if (string.IsNullOrWhiteSpace(c)) continue;
            if (!IsAsciiPath(c)) continue;      // 中文用户名下 %TEMP%/%APPDATA% 也是中文，跳过
            try
            {
                Directory.CreateDirectory(c);
                string probe = Path.Combine(c, ".w" + Guid.NewGuid().ToString("N")[..8]);
                File.WriteAllText(probe, "1");
                File.Delete(probe);
                return c;
            }
            catch { /* 无权限就试下一个 */ }
        }
        return null;
    }

    private static bool IsAsciiPath(string path)
    {
        foreach (char c in path)
            if (c > 127) return false;
        return true;
    }

    private static string ShortHash(string value)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    // ═══════════════════════════════════════════════════════════════════
    //  导入
    // ═══════════════════════════════════════════════════════════════════

    private static readonly string[] CopySkipExtensions =
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".tgz", ".md", ".py", ".sh",
    };

    /// <summary>
    /// 把用户选中的模型目录复制到 <see cref="TargetModelsDir"/>，返回目标路径。
    ///
    /// 源目录可以是模型根，也可以是它的上一层（只含一个模型子目录）——用户解压时经常多套一层。
    /// 复制完会把 tokens.txt 的 UTF-8 BOM 去掉：带 BOM 时 sherpa 会报
    /// "Cannot find ID for token ﻿&lt;blk&gt;"，是这套方案里最容易被误判成"模型坏了"的坑。
    /// </summary>
    /// <param name="sourceDir">源目录。</param>
    /// <param name="progress">进度回调（0..1 + 描述），在调用线程同步触发。</param>
    public static string ImportFromDirectory(string sourceDir, Action<double, string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(sourceDir))
            throw new ArgumentException("模型源目录不能为空", nameof(sourceDir));

        string source;
        try { source = Path.GetFullPath(sourceDir.Trim().Trim('"')); }
        catch (Exception ex) { throw new ArgumentException("模型源目录路径无效：" + sourceDir, nameof(sourceDir), ex); }

        if (!Directory.Exists(source))
            throw new DirectoryNotFoundException("模型源目录不存在：" + source);

        // 允许用户选到模型根的上一层
        if (!LooksLikeSherpaModel(source))
        {
            string[] candidates;
            try { candidates = Directory.GetDirectories(source).Where(LooksLikeSherpaModel).ToArray(); }
            catch (Exception ex) { throw new IOException("枚举模型源目录失败：" + ex.Message, ex); }

            if (candidates.Length == 1) source = candidates[0];
            else if (candidates.Length == 0)
                throw new InvalidOperationException(
                    "所选目录不像 sherpa 模型（需要同时有 tokens.txt 和 model.int8.onnx）。" +
                    "请选择解压后的 " + DefaultModelFolderName + " 目录。");
            else
                throw new InvalidOperationException(
                    "所选目录下有多个模型，无法确定导入哪一个：" + string.Join("、", candidates.Select(Path.GetFileName)));
        }

        string folderName = Path.GetFileName(source.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (string.IsNullOrWhiteSpace(folderName)) folderName = DefaultModelFolderName;

        string targetRoot = Path.GetFullPath(TargetModelsDir);
        if (IsSameOrUnder(source, targetRoot))
        {
            // 已在安装目录中不用复制，但 BOM 仍要处理：用户可能之前手动拷进去过带 BOM 的 tokens.txt
            StripUtf8Bom(Path.Combine(source, "tokens.txt"));
            progress?.Invoke(1.0, "模型已在安装目录中，无需复制");
            return source;
        }

        string destination = Path.Combine(targetRoot, folderName);
        progress?.Invoke(0.0, "正在检查模型文件…");

        var files = EnumerateFilesToCopy(source);
        if (files.Count == 0)
            throw new InvalidOperationException("模型目录里没有可导入的文件（是否只有压缩包？）。");

        long totalBytes = files.Sum(f => f.Length);
        long copied = 0;
        double lastReported = -1;

        try { Directory.CreateDirectory(destination); }
        catch (Exception ex) { throw new IOException("创建模型目标目录失败：" + destination + "：" + ex.Message, ex); }

        foreach (var entry in files)
        {
            string relative = Path.GetRelativePath(source, entry.Path);
            string targetPath = Path.Combine(destination, relative);
            string? targetDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(targetDir)) Directory.CreateDirectory(targetDir);

            progress?.Invoke(totalBytes <= 0 ? 0 : Math.Min(0.99, (double)copied / totalBytes), "正在复制 " + relative);
            copied += CopyFileWithProgress(entry.Path, targetPath, copied, totalBytes, lastReported, progress, out double reported);
            lastReported = reported;
        }

        StripUtf8Bom(Path.Combine(destination, "tokens.txt"));

        progress?.Invoke(1.0, "模型导入完成：" + folderName);
        return destination;
    }

    /// <summary>
    /// 去掉 UTF-8 BOM。sherpa 的 token 解析按行取 ID，BOM 会粘在第一个 token 前面
    /// （"﻿&lt;blk&gt;"），于是整张表都对不上，报错信息还很不直观。
    /// </summary>
    private static void StripUtf8Bom(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            {
                File.WriteAllBytes(path, bytes[3..]);
                AppLog.Info("已去掉 tokens.txt 的 UTF-8 BOM：" + path);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn("去 BOM 失败（不影响导入结果）：" + ex.Message);
        }
    }

    private sealed class FileEntry
    {
        public string Path = string.Empty;
        public long Length;
    }

    /// <summary>递归枚举要复制的文件，跳过压缩包/文档/苹果垃圾文件。</summary>
    private static List<FileEntry> EnumerateFilesToCopy(string sourceRoot)
    {
        var result = new List<FileEntry>();
        var stack = new Stack<string>();
        stack.Push(sourceRoot);

        while (stack.Count > 0)
        {
            string dir = stack.Pop();
            string[] files, dirs;
            try { files = Directory.GetFiles(dir); dirs = Directory.GetDirectories(dir); }
            catch (Exception ex) { throw new IOException("读取模型目录失败：" + dir + "：" + ex.Message, ex); }

            foreach (string sub in dirs)
            {
                if (string.Equals(Path.GetFileName(sub), "__MACOSX", StringComparison.OrdinalIgnoreCase)) continue;
                stack.Push(sub);
            }

            foreach (string file in files)
            {
                if (ShouldSkipFile(file)) continue;
                long length = 0;
                try { length = new FileInfo(file).Length; } catch { }
                result.Add(new FileEntry { Path = file, Length = length });
            }
        }
        return result;
    }

    private static bool ShouldSkipFile(string filePath)
    {
        string name = Path.GetFileName(filePath);
        if (name.StartsWith("._", StringComparison.Ordinal)) return true;
        if (string.Equals(name, ".DS_Store", StringComparison.OrdinalIgnoreCase)) return true;

        string ext = Path.GetExtension(name);
        if (ext.Length == 0) return false;
        foreach (string skip in CopySkipExtensions)
            if (string.Equals(ext, skip, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>分块复制并回调进度（模型本体 26MB，用 File.Copy 会让进度条长时间不动）。</summary>
    private static long CopyFileWithProgress(string sourcePath, string targetPath, long copiedBefore,
        long totalBytes, double lastReported, Action<double, string>? progress, out double reported)
    {
        reported = lastReported;
        const int ChunkSize = 1024 * 1024;
        byte[] buffer = new byte[ChunkSize];
        long copiedThisFile = 0;

        using (var input = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                output.Write(buffer, 0, read);
                copiedThisFile += read;

                if (progress == null || totalBytes <= 0) continue;
                double ratio = Math.Min(0.99, (double)(copiedBefore + copiedThisFile) / totalBytes);
                if (ratio - reported >= 0.01)      // 每 1% 才回调，避免刷爆 UI 线程
                {
                    reported = ratio;
                    progress(ratio, "正在复制 " + Path.GetFileName(sourcePath));
                }
            }
        }
        return copiedThisFile;
    }

    /// <summary>child 是否等于 parent 或位于 parent 之下（忽略大小写，Windows 语义）。</summary>
    private static bool IsSameOrUnder(string child, string parent)
    {
        try
        {
            string c = Path.GetFullPath(child).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string p = Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(c, p, StringComparison.OrdinalIgnoreCase)) return true;
            return c.StartsWith(p + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }
}
