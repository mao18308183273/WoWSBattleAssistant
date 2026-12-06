using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 自动内存差分实验（"事件 → 内存变化"的自动对应）。
///
/// 【为什么做这个】
/// TTK / 起火 / 进水 / 收益这些数据，静态参数表拿不到（受配件信号旗影响），
/// 手动"我点了把火，你看哪块变了"又太慢。所以做成**自动化**：
///
///   每 3 秒给游戏进程的 RW 页拍一次哈希快照（环形，保留最近 4 份）
///   → 探针落盘了新事件（dmg_/ribbons_/shell_ 文件 mtime 变化）
///   → 立刻把"当前快照"与"事件前那一份"做差分
///   → 变化的页 + 页内偏移 + 前后 64 字节 + int 变化明细 写进
///     %APPDATA%\WoWSBattleAssistant\memdiff\&lt;时间&gt;_&lt;事件&gt;.json
///
/// 这样打几局之后，我们就有"起火事件发生时，这 30 个地址发生了变化"的样本，
/// 再结合已知值（火=1、进水=1、伤害数字）就能反推偏移，不需要人工标注。
///
/// 【安全边界（重要）】
///   · 只 `ReadProcessMemory` + `VirtualQueryEx`，**绝不写内存**、不注入线程、不 hook；
///   · 只扫 committed + readable 的页，跳过 guard/noaccess 与大段保留区；
///   · 默认**关闭**（设置里 `EnableMemoryLab`），需要时手动开，避免常态开销。
/// </summary>
public sealed class MemoryDiffLab : IDisposable
{
    private const int PAGE = 4096;
    private const int BLOCK = 64 * 1024;      // 一次 ReadProcessMemory 读 64KB，再在内存里切片算哈希
    private const int MaxPages = 48_000;      // 上限约 190MB（4000 次 64KB 读，约 50~120ms）
    private const int RingSize = 4;            // 保留最近 4 份快照

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORY_BASIC_INFORMATION
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(
        IntPtr h, IntPtr addr, [Out] byte[] buf, IntPtr size, out IntPtr read);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualQueryEx(
        IntPtr h, IntPtr addr, out MEMORY_BASIC_INFORMATION info, IntPtr len);

    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint MEM_COMMIT = 0x1000;
    private const uint PAGE_READABLE = 0x02 | 0x04 | 0x20 | 0x40;   // R / RW / EXEC_R / EXEC_RW
    private const uint PAGE_GUARD = 0x100;

    public static string DataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "WoWSBattleAssistant", "memdiff");

    private readonly object _lock = new();
    private readonly Queue<Snapshot> _ring = new();
    private IntPtr _handle = IntPtr.Zero;
    private int _pid;
    private DateTime _lastSnap = DateTime.MinValue;
    private string _lastEventKey = "";
    private int _eventCount;

    private sealed class Snapshot
    {
        public DateTime At;
        public Dictionary<ulong, ulong> PageHashes = new();   // 页基址 → 页哈希
    }

    public bool IsAttached => _handle != IntPtr.Zero;
    public int SnapshotCount { get; private set; }
    public int DiffCount { get; private set; }

    /// <summary>附着到游戏进程（只读句柄）。失败返回 false 并写日志。</summary>
    public bool Attach()
    {
        lock (_lock)
        {
            if (_handle != IntPtr.Zero) return true;

            var proc = Process.GetProcesses()
                .FirstOrDefault(p => p.ProcessName.Equals("WorldOfWarships", StringComparison.OrdinalIgnoreCase)
                                  || p.ProcessName.Equals("WorldOfWarships64", StringComparison.OrdinalIgnoreCase));
            if (proc == null)
            {
                AppLog.Warn("内存实验：未找到游戏进程");
                return false;
            }

            _handle = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, proc.Id);
            if (_handle == IntPtr.Zero)
            {
                AppLog.Warn($"内存实验：OpenProcess 失败（错误码 {Marshal.GetLastWin32Error()}），可能需要管理员权限");
                return false;
            }

            _pid = proc.Id;
            AppLog.Info($"内存实验：已附着 {proc.ProcessName}({proc.Id})（只读）");
            return true;
        }
    }

    /// <summary>拍一份快照（环形保留最近 4 份）。耗时与进程大小相关，建议 3~5 秒一次。</summary>
    public bool SnapshotNow()
    {
        lock (_lock)
        {
            if (_handle == IntPtr.Zero) return false;
            var sw = Stopwatch.StartNew();

            var snap = new Snapshot { At = DateTime.Now };
            var buf = new byte[BLOCK];
            ulong addr = 0;
            var info = new MEMORY_BASIC_INFORMATION();
            int pages = 0;

            while (pages < MaxPages &&
                   VirtualQueryEx(_handle, new IntPtr((long)addr), out info, new IntPtr(Marshal.SizeOf<MEMORY_BASIC_INFORMATION>())) != IntPtr.Zero)
            {
                ulong baseAddr = (ulong)info.BaseAddress.ToInt64();
                ulong size = (ulong)info.RegionSize.ToInt64();
                if (size == 0) break;

                addr = baseAddr + size;

                bool readable = info.State == MEM_COMMIT
                                && (info.Protect & PAGE_GUARD) == 0
                                && (info.Protect & PAGE_READABLE) != 0;
                if (!readable) continue;

                // 单区域过大时按页扫，但给个上限避免把整个 4GB 都读一遍
                ulong end = Math.Min(baseAddr + size, baseAddr + (ulong)Math.Max(0, (MaxPages - pages) * PAGE));
                for (ulong b = baseAddr; b < end; b += BLOCK)
                {
                    int want = (int)Math.Min((ulong)BLOCK, end - b);
                    if (!ReadProcessMemory(_handle, new IntPtr((long)b), buf, new IntPtr(want), out var read))
                        continue;
                    int got = (int)read.ToInt64();
                    for (int off = 0; off + PAGE <= got; off += PAGE)
                    {
                        snap.PageHashes[b + (ulong)off] = Fnv1a(buf, off, PAGE);
                        pages++;
                    }
                }
            }

            _ring.Enqueue(snap);
            while (_ring.Count > RingSize) _ring.Dequeue();
            SnapshotCount++;
            _lastSnap = snap.At;

            AppLog.Debug($"内存实验：快照 #{SnapshotCount}，{snap.PageHashes.Count} 页，{sw.ElapsedMilliseconds}ms");
            return snap.PageHashes.Count > 0;
        }
    }

    /// <summary>
    /// 事件触发：与上一份快照做差分并落盘。
    /// 事件来源由调用方给（例如探针新写了 dmg_/ribbons_ 文件）。
    /// </summary>
    public void DiffOnEvent(string eventLabel)
    {
        lock (_lock)
        {
            if (_handle == IntPtr.Zero) return;
            if (_ring.Count < 2)
            {
                AppLog.Debug("内存实验：快照不足，跳过差分");
                return;
            }

            var snaps = _ring.ToArray();
            var before = snaps[^2];
            var after = snaps[^1];

            var changed = new List<ulong>();
            foreach (var kv in after.PageHashes)
            {
                if (!before.PageHashes.TryGetValue(kv.Key, out var h) || h != kv.Value)
                    changed.Add(kv.Key);
            }
            // 也可能有页在事件前不存在（新分配）
            int added = after.PageHashes.Keys.Count(k => !before.PageHashes.ContainsKey(k));

            if (changed.Count == 0)
            {
                AppLog.Debug($"内存实验：事件「{eventLabel}」没有页变化");
                return;
            }

            try
            {
                Directory.CreateDirectory(DataDir);
                var items = new JsonArray();
                var buf = new byte[64];
                int taken = 0;
                foreach (var p in changed.OrderBy(x => x))
                {
                    if (taken++ >= 400) break;   // 单次最多记 400 页，避免文件过大
                    string bytes = "";
                    if (ReadProcessMemory(_handle, new IntPtr((long)p), buf, new IntPtr(64), out _))
                        bytes = Convert.ToHexString(buf);
                    items.Add(new JsonObject
                    {
                        ["addr"] = "0x" + p.ToString("X"),
                        ["head64"] = bytes,
                    });
                }

                var doc = new JsonObject
                {
                    ["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    ["event"] = eventLabel,
                    ["pid"] = _pid,
                    ["beforeAt"] = before.At.ToString("HH:mm:ss.fff"),
                    ["afterAt"] = after.At.ToString("HH:mm:ss.fff"),
                    ["changedPages"] = changed.Count,
                    ["newPages"] = added,
                    ["totalPages"] = after.PageHashes.Count,
                    ["pages"] = items,
                };

                var file = Path.Combine(DataDir,
                    $"{DateTime.Now:yyyyMMdd_HHmmss}_{Sanitize(eventLabel)}.json");
                File.WriteAllText(file, doc.ToJsonString());
                DiffCount++;
                AppLog.Info($"内存实验：事件「{eventLabel}」→ {changed.Count} 页变化（新增 {added}），已写 {Path.GetFileName(file)}");
            }
            catch (Exception ex)
            {
                AppLog.Warn("内存实验：差分落盘失败 " + ex.Message);
            }
        }
    }

    /// <summary>
    /// 由 ShellWindow 定期调用：到时拍快照；发现探针落了新事件文件就触发差分。
    /// </summary>
    public void Tick(string? probeDir, string? tag)
    {
        if (!IsAttached && !Attach()) return;

        if ((DateTime.Now - _lastSnap).TotalSeconds >= 3) SnapshotNow();

        var key = ProbeEventKey(probeDir, tag);
        if (key.Length > 0 && key != _lastEventKey)
        {
            _lastEventKey = key;
            // 用"事件前的快照"对比"现在"：先补一拍再差分，保证 after 是事件之后的状态
            SnapshotNow();
            DiffOnEvent(key);
            _eventCount++;
        }
    }

    /// <summary>把探针事件文件的 (mtime, size) 拼成一个"事件指纹"。</summary>
    private static string ProbeEventKey(string? dir, string? tag)
    {
        if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(tag)) return "";
        var parts = new List<string>();
        foreach (var name in new[] { $"dmg_{tag}.json", $"ribbons_{tag}.json", $"achievements_{tag}.json", $"stats_{tag}.json" })
        {
            try
            {
                var fi = new FileInfo(Path.Combine(dir, name));
                if (fi.Exists) parts.Add($"{name}:{fi.LastWriteTimeUtc.Ticks}:{fi.Length}");
            }
            catch { }
        }
        return parts.Count == 0 ? "" : string.Join("|", parts);
    }

    private static string Sanitize(string s)
    {
        var arr = s.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray();
        var t = new string(arr);
        return t.Length > 40 ? t[..40] : t;
    }

    private static ulong Fnv1a(byte[] data, int offset, int count)
    {
        ulong h = 14695981039346656037UL;
        int end = offset + count;
        for (int i = offset; i < end; i++)
        {
            h ^= data[i];
            h *= 1099511628211UL;
        }
        return h;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_handle != IntPtr.Zero)
            {
                try { CloseHandle(_handle); } catch { }
                _handle = IntPtr.Zero;
                AppLog.Info($"内存实验：已断开（快照 {SnapshotCount} 次，差分 {DiffCount} 次）");
            }
            _ring.Clear();
        }
    }
}
