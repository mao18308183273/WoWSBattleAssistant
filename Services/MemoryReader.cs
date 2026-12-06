using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 游戏进程内存**只读**访问器。
///
/// 【为什么需要它】
/// ModsAPI 的 Python 对象被官方裁剪过（`Player` 只有 9 个字段，没有 position/isVisible），
/// 而 `Vehicle.def` 里那些字段（position / yaw / serverSpeedRaw / shipConfig / health …
/// 全都标着 `ALL_CLIENTS`）**客户端本来就收到了** —— 服务端为了渲染必须下发。
/// 只是 Python 层没暴露给我们。所以最后一步只能直接读客户端自己的内存。
///
/// 【安全边界（重要，别越线）】
///   · **只读**：只用 ReadProcessMemory，**绝不** WriteProcessMemory / CreateRemoteThread /
///     SetWindowsHookEx / 注入 DLL。
///   · 不修改游戏任何状态、不改变游戏行为。
///   · 读到的数据严格等于"客户端自己已经知道的东西"（被点亮的敌舰才在 AoI 里），
///     不会凭空得到客户端本来没有的信息。
///
/// 风险提示：仍然属于"第三方进程读取游戏内存"，没有官方保证。建议先用小号验证。
///
/// 【用法约束】
/// 每次读都要判返回值。地址失效（对局结束、实体销毁）是常态，
/// 调用方必须把"读失败"当成正常分支而不是异常。
/// </summary>
public sealed class MemoryReader : IDisposable
{
    // ---------------- Win32 ----------------
    private const uint PROCESS_VM_READ = 0x0010;
    private const uint PROCESS_QUERY_INFORMATION = 0x0400;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr handle, IntPtr baseAddress,
        byte[] buffer, int size, out int bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsWow64Process(IntPtr handle, out bool isWow64);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MODULEENTRY32W
    {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExePath;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Module32FirstW(IntPtr snapshot, ref MODULEENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Module32NextW(IntPtr snapshot, ref MODULEENTRY32W entry);

    private const uint TH32CS_SNAPMODULE = 0x00000008;
    private const uint TH32CS_SNAPMODULE32 = 0x00000010;

    // ---------------- 状态 ----------------
    private IntPtr _handle = IntPtr.Zero;
    private Process? _process;

    public bool IsAttached => _handle != IntPtr.Zero && _process is { HasExited: false };
    public int ProcessId => _process?.Id ?? 0;
    public string ProcessName => _process?.ProcessName ?? "";

    /// <summary>主模块基址（WorldOfWarships64.exe）。未附着为 0。</summary>
    public IntPtr ModuleBase { get; private set; }

    /// <summary>主模块大小（字节）。用于把 RVA 换算成绝对地址、限定扫描范围。</summary>
    public int ModuleSize { get; private set; }

    /// <summary>上一次失败原因（给 UI/日志用）。</summary>
    public string LastError { get; private set; } = "";

    /// <summary>成功读取的字节数（诊断用，能证明"真的读到了"）。</summary>
    public long TotalBytesRead { get; private set; }

    /// <summary>失败次数（诊断用）。地址失效很常见，这个数字高不代表出错。</summary>
    public long FailedReads { get; private set; }

    // ================================================================ 附着

    /// <summary>
    /// 附着到游戏进程。进程名默认 `WorldOfWarships64`（64 位客户端）。
    /// 返回 false 时 <see cref="LastError"/> 说明原因，不抛异常。
    /// </summary>
    public bool Attach(string processName = "WorldOfWarships64")
    {
        Detach();
        try
        {
            var procs = Process.GetProcessesByName(processName)
                .OrderByDescending(p => SafeStartTime(p))
                .ToList();
            if (procs.Count == 0)
            {
                LastError = $"未找到进程 {processName}（游戏没启动？）";
                return false;
            }
            var proc = procs[0];

            // 32 位客户端进程名可能不带 64 后缀，这里只做提示不做阻断
            var handle = OpenProcess(PROCESS_VM_READ | PROCESS_QUERY_INFORMATION, false, proc.Id);
            if (handle == IntPtr.Zero)
            {
                LastError = $"OpenProcess 失败（错误码 {Marshal.GetLastWin32Error()}）。" +
                            "通常是权限不足：游戏以管理员运行时，本程序也需要管理员权限。";
                return false;
            }

            _handle = handle;
            _process = proc;

            // 取主模块基址与大小
            if (!TryResolveMainModule(proc, out var baseAddr, out var size, out var err))
            {
                LastError = err;
                Detach();
                return false;
            }
            ModuleBase = baseAddr;
            ModuleSize = size;
            LastError = "";
            AppLog.Info($"内存读取器已附着：{proc.ProcessName}({proc.Id}) " +
                        $"基址=0x{baseAddr.ToInt64():X} 大小=0x{size:X}");
            return true;
        }
        catch (Exception ex)
        {
            LastError = "附着异常：" + ex.Message;
            Detach();
            return false;
        }
    }

    /// <summary>附着后自检：读 PE 头，确认"真的能读到游戏内存"而不是只有句柄。</summary>
    public bool SelfTest(out string report)
    {
        var sb = new StringBuilder();
        if (!IsAttached)
        {
            report = "未附着到游戏进程";
            return false;
        }

        sb.AppendLine($"进程：{ProcessName} (PID {ProcessId})");
        sb.AppendLine($"主模块基址：0x{ModuleBase.ToInt64():X}，大小：{ModuleSize / 1024.0 / 1024.0:0.0} MB");

        // PE 头前两字节必须是 "MZ"
        if (!TryReadBytes(ModuleBase, 2, out var mz) || mz.Length < 2 || mz[0] != (byte)'M' || mz[1] != (byte)'Z')
        {
            sb.AppendLine("❌ 读 PE 头失败：句柄拿到了但读不到内存（权限或保护问题）");
            report = sb.ToString();
            return false;
        }
        sb.AppendLine("✅ PE 头读取正常（MZ）");

        // e_lfanew + PE 签名，进一步确认读到的是真模块
        if (TryReadInt(ModuleBase + 0x3C, out var e_lfanew) && e_lfanew > 0 && e_lfanew < 0x400)
        {
            var peAddr = ModuleBase + e_lfanew;
            if (TryReadBytes(peAddr, 4, out var sig) && sig.Length == 4 &&
                sig[0] == (byte)'P' && sig[1] == (byte)'E')
            {
                sb.AppendLine("✅ PE 签名正常（PE\\0\\0）");
                if (TryReadWord(peAddr + 4, out var machine))
                {
                    var arch = machine switch
                    {
                        0x8664 => "x64",
                        0x14c => "x86",
                        _ => $"0x{machine:X4}"
                    };
                    sb.AppendLine($"✅ 架构：{arch}");
                }
            }
            else
            {
                sb.AppendLine("⚠ PE 签名读取异常（e_lfanew 可能不对）");
            }
        }

        sb.AppendLine();
        sb.AppendLine($"累计读取：{TotalBytesRead} 字节，失败 {FailedReads} 次");
        report = sb.ToString();
        return true;
    }

    private static DateTime SafeStartTime(Process p)
    {
        try { return p.StartTime; } catch { return DateTime.MinValue; }
    }

    private bool TryResolveMainModule(Process proc, out IntPtr baseAddr, out int size, out string error)
    {
        baseAddr = IntPtr.Zero;
        size = 0;
        error = "";

        var snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32, (uint)proc.Id);
        if (snapshot == IntPtr.Zero || snapshot == new IntPtr(-1))
        {
            error = $"CreateToolhelp32Snapshot 失败（错误码 {Marshal.GetLastWin32Error()}）";
            return false;
        }

        try
        {
            var entry = new MODULEENTRY32W { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32W>() };
            var exeName = proc.ProcessName + ".exe";
            if (!Module32FirstW(snapshot, ref entry))
            {
                error = "Module32First 失败";
                return false;
            }
            do
            {
                if (string.Equals(entry.szModule, exeName, StringComparison.OrdinalIgnoreCase))
                {
                    baseAddr = entry.modBaseAddr;
                    size = (int)entry.modBaseSize;
                    return true;
                }
            } while (Module32NextW(snapshot, ref entry));

            error = $"模块快照里没有 {exeName}";
            return false;
        }
        finally
        {
            try { CloseHandle(snapshot); } catch { }
        }
    }

    public void Detach()
    {
        try { if (_handle != IntPtr.Zero) CloseHandle(_handle); } catch { }
        _handle = IntPtr.Zero;
        _process = null;
        ModuleBase = IntPtr.Zero;
        ModuleSize = 0;
    }

    public void Dispose() => Detach();

    // ================================================================ 基本读取

    /// <summary>读任意字节。失败返回 false（不抛异常）。</summary>
    public bool TryReadBytes(IntPtr address, int count, out byte[] buffer)
    {
        buffer = Array.Empty<byte>();
        if (!IsAttached || count <= 0) { FailedReads++; return false; }
        try
        {
            var buf = new byte[count];
            if (!ReadProcessMemory(_handle, address, buf, count, out var read) || read != count)
            {
                FailedReads++;
                return false;
            }
            buffer = buf;
            TotalBytesRead += count;
            return true;
        }
        catch
        {
            FailedReads++;
            return false;
        }
    }

    public bool TryReadByte(IntPtr address, out byte value)
    {
        value = 0;
        if (!TryReadBytes(address, 1, out var b)) return false;
        value = b[0];
        return true;
    }

    public bool TryReadWord(IntPtr address, out ushort value)
    {
        value = 0;
        if (!TryReadBytes(address, 2, out var b)) return false;
        value = BitConverter.ToUInt16(b, 0);
        return true;
    }

    public bool TryReadInt(IntPtr address, out int value)
    {
        value = 0;
        if (!TryReadBytes(address, 4, out var b)) return false;
        value = BitConverter.ToInt32(b, 0);
        return true;
    }

    public bool TryReadUInt(IntPtr address, out uint value)
    {
        value = 0;
        if (!TryReadBytes(address, 4, out var b)) return false;
        value = BitConverter.ToUInt32(b, 0);
        return true;
    }

    public bool TryReadFloat(IntPtr address, out float value)
    {
        value = 0;
        if (!TryReadBytes(address, 4, out var b)) return false;
        value = BitConverter.ToSingle(b, 0);
        return true;
    }

    public bool TryReadDouble(IntPtr address, out double value)
    {
        value = 0;
        if (!TryReadBytes(address, 8, out var b)) return false;
        value = BitConverter.ToDouble(b, 0);
        return true;
    }

    /// <summary>读指针（64 位）。会顺带过滤明显非法的值（0、0xFFFF...、过小）。</summary>
    public bool TryReadPtr(IntPtr address, out IntPtr value)
    {
        value = IntPtr.Zero;
        if (!TryReadBytes(address, 8, out var b)) return false;
        var raw = BitConverter.ToInt64(b, 0);
        if (raw <= 0x10000 || raw == -1) return false;
        value = new IntPtr(raw);
        return true;
    }

    /// <summary>读 3 个连续 float（Vector3：世界坐标 x/y/z）。</summary>
    public bool TryReadVector3(IntPtr address, out float x, out float y, out float z)
    {
        x = y = z = 0;
        if (!TryReadBytes(address, 12, out var b)) return false;
        x = BitConverter.ToSingle(b, 0);
        y = BitConverter.ToSingle(b, 4);
        z = BitConverter.ToSingle(b, 8);
        return IsPlausibleFloat(x) && IsPlausibleFloat(y) && IsPlausibleFloat(z);
    }

    /// <summary>
    /// 过滤"看起来像坐标"的 float：排除 NaN/Inf、排除天文数字。
    /// 地图坐标单位下几千到几万都合理，所以上限放到 1e6。
    /// </summary>
    public static bool IsPlausibleFloat(float v)
        => !float.IsNaN(v) && !float.IsInfinity(v) && Math.Abs(v) < 1_000_000f;

    // ================================================================ 多级指针

    /// <summary>
    /// 沿多级指针链取值，例如 Follow(base, 0x10, 0x28) =
    /// read_ptr(base + 0x10) → +0x28。
    /// 任一环失败返回 IntPtr.Zero。
    /// </summary>
    public IntPtr Follow(IntPtr address, params int[] offsets)
    {
        var cur = address;
        foreach (var off in offsets)
        {
            if (!TryReadPtr(cur + off, out var next)) return IntPtr.Zero;
            cur = next;
        }
        return cur;
    }

    /// <summary>把 RVA（相对模块基址的偏移）换算成绝对地址。</summary>
    public IntPtr FromRva(long rva) => ModuleBase == IntPtr.Zero ? IntPtr.Zero : ModuleBase + (int)rva;

    // ================================================================ 模式扫描

    /// <summary>
    /// 在模块的只读/代码区里做朴素的字节模式扫描（支持通配符）。
    ///
    /// 【为什么自己做而不用 AOB 库】
    /// 项目零第三方依赖；而且我们只需要"找一段固定的机器码"，
    /// 朴素扫描配合正确的区间限制就够用（模块约 150MB，扫一遍几百毫秒，可接受）。
    ///
    /// pattern 里用 null 表示通配（任意字节）。例如：
    ///   new byte?[] { 0x48, 0x8B, null, null, 0xE8 }
    /// maxResults 控制返回条数，避免误匹配刷屏。
    /// </summary>
    public List<IntPtr> ScanPattern(byte?[] pattern, int maxResults = 32,
                                    long startRva = 0, long endRva = -1)
    {
        var results = new List<IntPtr>();
        if (!IsAttached || pattern.Length == 0 || ModuleBase == IntPtr.Zero) return results;

        long size = ModuleSize;
        long start = Math.Max(0, startRva);
        long end = endRva < 0 ? size : Math.Min(size, endRva);
        if (end <= start) return results;

        // 分块读取，块之间留出 pattern.Length-1 的重叠，避免模式跨块漏掉
        const int ChunkSize = 4 * 1024 * 1024;
        int overlap = pattern.Length - 1;
        var buffer = new byte[ChunkSize + overlap];

        long pos = start;
        while (pos < end && results.Count < maxResults)
        {
            int want = (int)Math.Min(ChunkSize + overlap, end - pos);
            if (want <= pattern.Length) break;

            if (!TryReadBytes(ModuleBase + (int)pos, want, out var chunk)) 
            {
                // 某些段不可读（guard page 等），跳过这一块继续
                pos += ChunkSize;
                continue;
            }

            for (int i = 0; i <= chunk.Length - pattern.Length; i++)
            {
                bool match = true;
                for (int j = 0; j < pattern.Length; j++)
                {
                    var expected = pattern[j];
                    if (expected.HasValue && chunk[i + j] != expected.Value) { match = false; break; }
                }
                if (match)
                {
                    results.Add(ModuleBase + (int)(pos + i));
                    if (results.Count >= maxResults) break;
                }
            }
            pos += ChunkSize;
        }
        return results;
    }

    /// <summary>把 "48 8B ?? ?? E8" 这种 AOB 字符串解析成 pattern。</summary>
    public static byte?[] ParseAob(string aob)
    {
        var parts = aob.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        var list = new List<byte?>(parts.Length);
        foreach (var p in parts)
        {
            if (p is "??" or "?" or "**") list.Add(null);
            else if (byte.TryParse(p, System.Globalization.NumberStyles.HexNumber, null, out var b))
                list.Add(b);
            else
                list.Add(null);
        }
        return list.ToArray();
    }

    // ================================================================ 诊断

    /// <summary>一行状态，给自助排障页显示。</summary>
    public string StatusLine()
    {
        if (!IsAttached)
            return string.IsNullOrEmpty(LastError) ? "未附着" : "未附着：" + LastError;
        return $"已附着 {ProcessName}({ProcessId}) · 基址 0x{ModuleBase.ToInt64():X} · " +
               $"读取 {TotalBytesRead} 字节 / 失败 {FailedReads} 次";
    }
}
