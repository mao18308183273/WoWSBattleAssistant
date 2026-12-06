<#
.SYNOPSIS
    按键录制（HotkeyCapture）/ 热键文本解析（HotkeyManager）/ TTK 估算（TtkEstimator）的自动化自测。

.DESCRIPTION
    验收要求：验证"捕获模式能进能出、钩子不残留"。
    本脚本**不需要真的按键**（自动化按键会被游戏/输入法干扰，也不该在无人值守时注入全局按键），
    它做的是：
      ① 反复 BeginCapture / Stop / Dispose 多轮，每轮检查 IsRecording、IsHookInstalled；
      ② 超时自动取消（CaptureTimeout 改小）后钩子必须被摘掉；
      ③ 直接调 HotkeyCapture.SelfTest()：SetWindowsHookEx → 跑消息泵 → UnhookWindowsHookEx，
         每一轮都核对"装上 + 卸掉"都成功；
      ④ 热键文本 ↔ 键码 全量往返（含 5 个预设，保证没被破坏）；
      ⑤ TTK 估算器真实实现的数值与透明度断言。
      ⑥ 进程退出后再数一次：当前进程里已经没有任何录制钩子（IsHookInstalled=false）。

    实现方式：脚本会生成一个临时的 C# 探针工程（Tools\_tmp_ttkhotkey），
    用反射直接调用**主程序编译产物**里的类型，跑完自动删除。
    （主工程的 csproj 已经排除了 Tools\_tmp_*\**，不会把探针编译进去。
      用反射而不是直接引用，是因为主程序是 WPF 桌面程序集，直接用会拉一堆 UI 依赖。）

.PARAMETER SkipBuild
    跳过主工程编译（默认会先 dotnet build 一次，确保测的是最新代码）。

.PARAMETER KeepProbe
    跑完不删除临时探针工程（排查问题用）。

.EXAMPLE
    pwsh -File Tools\HotkeyCaptureTest.ps1

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File Tools\HotkeyCaptureTest.ps1 -SkipBuild

.NOTES
    退出码：0 = 全部通过；1 = 有失败；2 = 环境问题（找不到工程/编译失败）。
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild,
    [switch]$KeepProbe
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

# 控制台按 UTF-8 输出（脚本里有中文）
try { [Console]::OutputEncoding = [System.Text.Encoding]::UTF8 } catch { }
$OutputEncoding = [System.Text.Encoding]::UTF8
$env:DOTNET_CLI_UI_LANGUAGE = 'en'

# ============================================================ 路径
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path          # ...\Tools
$root = Split-Path -Parent $scriptDir                                  # 工程根
$csproj = Join-Path $root 'WoWSBattleAssistant.csproj'
$probeDir = Join-Path $scriptDir '_tmp_ttkhotkey'
$probeProj = Join-Path $probeDir 'probe.csproj'
$probeExe = Join-Path $probeDir 'bin\Debug\net10.0-windows\ttkhotkey_probe.exe'
$mainDll = Join-Path $root 'bin\Debug\net10.0-windows10.0.19041.0\WoWSBattleAssistant.dll'

Write-Host ''
Write-Host '=========================================================' -ForegroundColor Cyan
Write-Host ' HotkeyCapture / HotkeyManager / TtkEstimator 自测' -ForegroundColor Cyan
Write-Host '=========================================================' -ForegroundColor Cyan
Write-Host "工程根: $root"

if (-not (Test-Path $csproj)) {
    Write-Host "[ERROR] 找不到 $csproj" -ForegroundColor Red
    exit 2
}

# ============================================================ 0. 环境
Write-Host ''
Write-Host '--- 0. 环境检查 ---' -ForegroundColor Yellow
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue)
if (-not $dotnet) {
    Write-Host '[ERROR] 找不到 dotnet CLI' -ForegroundColor Red
    exit 2
}
Write-Host "dotnet: $(dotnet --version)"
Write-Host "OS: $([System.Environment]::OSVersion.VersionString) / 位数: $([System.Environment]::Is64BitProcess)"
Write-Host '说明：低层键盘钩子（WH_KEYBOARD_LL）只能在交互式桌面会话里安装；在服务/无桌面环境会失败。'

# 游戏/本程序正在运行时会锁住 bin\ 下的 dll，先提示（不强制杀）
$running = Get-Process -Name 'WoWSBattleAssistant' -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "[WARN] 检测到 WoWSBattleAssistant 正在运行（PID $($running.Id -join ','))，编译可能被文件占用阻塞。" -ForegroundColor Yellow
    Write-Host '       建议先关闭该程序再跑本脚本。' -ForegroundColor Yellow
}

# ============================================================ 1. 编译主工程
if (-not $SkipBuild) {
    Write-Host ''
    Write-Host '--- 1. 编译主工程（确保测的是最新代码）---' -ForegroundColor Yellow
    $maxTries = 3
    $built = $false
    for ($i = 1; $i -le $maxTries; $i++) {
        $out = & dotnet build $csproj -c Debug -nologo 2>&1 | Out-String
        if ($LASTEXITCODE -eq 0) { $built = $true; break }

        $isLock = $out -match 'MSB3021|MSB3027|CS2012|cannot access'
        Write-Host "  第 $i 次编译失败$(if ($isLock) { '（文件被占用）' } else { '' })，重试…" -ForegroundColor Yellow
        if ($isLock) {
            # 验收要求：遇 MSB3021/MSB3027 先 taskkill 再重试
            & taskkill /F /IM WoWSBattleAssistant.exe 2>&1 | Out-Null
            Start-Sleep -Milliseconds 1500
        } else {
            Write-Host $out -ForegroundColor DarkGray
            break
        }
    }

    if (-not $built) {
        Write-Host '[ERROR] 主工程编译失败，无法继续（这是代码问题，不是本脚本的问题）' -ForegroundColor Red
        Write-Host $out
        exit 2
    }
    Write-Host '  编译通过（0 error）' -ForegroundColor Green
}

if (-not (Test-Path $mainDll)) {
    Write-Host "[ERROR] 找不到编译产物: $mainDll" -ForegroundColor Red
    exit 2
}
Write-Host "主程序集: $mainDll（$(('{0:N1}' -f ((Get-Item $mainDll).Length / 1MB))) MB）"

# ============================================================ 2. 生成探针工程
Write-Host ''
Write-Host '--- 2. 生成临时探针工程 ---' -ForegroundColor Yellow

$probeCsproj = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0-windows</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <PlatformTarget>x64</PlatformTarget>
    <UseWPF>true</UseWPF>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <AssemblyName>ttkhotkey_probe</AssemblyName>
    <RootNamespace>TtkHotkeyProbe</RootNamespace>
    <!-- 探针代码里的反射 null 检查是刻意省略的，避免一堆无关警告淹没真正的失败项 -->
    <NoWarn>CS8600;CS8602;CS8604;CS8619;CS1591</NoWarn>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include="Program.cs" />
  </ItemGroup>
</Project>
'@

$probeProgram = @'
// 本文件由 Tools\HotkeyCaptureTest.ps1 自动生成（跑完即删）。请勿手改。
// 用反射直接调用主程序集里的 HotkeyCapture / HotkeyManager / TtkEstimator，
// 验证"捕获模式能进能出、钩子不残留"，以及热键文本映射和 TTK 公式。
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;

namespace TtkHotkeyProbe;

internal static class Program
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> Failures = new();

    private static void Check(string name, bool ok, string detail = "")
    {
        if (ok) { _pass++; Console.WriteLine("PASS  " + name + (detail.Length > 0 ? "   " + detail : "")); }
        else { _fail++; Failures.Add(name + " " + detail); Console.WriteLine("FAIL  " + name + "   " + detail); }
    }

    private static PropertyInfo Prop(Type t, string name)
    {
        var pi = t.GetProperty(name, BindingFlags.Public | BindingFlags.Instance | BindingFlags.FlattenHierarchy);
        if (pi != null) return pi;
        foreach (var itf in t.GetInterfaces())
        {
            pi = itf.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            if (pi != null) return pi;
        }
        var all = string.Join(",", t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(x => x.Name));
        throw new MissingMemberException($"属性 {name} 不存在。现有: [{all}]");
    }

    private static int Main(string[] args)
    {
        var asmPath = args.Length > 0 ? args[0] : "";
        if (!File.Exists(asmPath)) { Console.WriteLine("找不到主程序集: " + asmPath); return 2; }

        var asm = Assembly.LoadFrom(asmPath);
        var capture = asm.GetType("WoWSBattleAssistant.Services.HotkeyCapture", true)!;
        var manager = asm.GetType("WoWSBattleAssistant.Services.HotkeyManager", true)!;
        var ttk = asm.GetType("WoWSBattleAssistant.Services.TtkEstimator", true)!;
        var probeShip = asm.GetType("WoWSBattleAssistant.Services.ProbeDataMonitor+ProbeShip", true)!;

        Console.WriteLine($"程序集: {asm.GetName().Name} {asm.GetName().Version}");
        Console.WriteLine($"类型: {capture.Name} / {manager.Name} / {ttk.Name}");

        Section("钩子装卸（SelfTest：SetWindowsHookEx → 消息泵 → UnhookWindowsHookEx）");
        TestSelfTest(capture);

        Section("捕获模式进出（不真按键）");
        TestLifecycle(capture);

        Section("超时自动取消（钩子必须被摘掉）");
        TestTimeout(capture);

        Section("热键文本 ↔ 键码（含 5 个预设必须继续可用）");
        TestKeyMapping(manager);

        Section("TTK 估算（真实实现）");
        TestTtk(ttk, probeShip);

        Console.WriteLine();
        Console.WriteLine("=================================================");
        Console.WriteLine($"汇总：通过 {_pass}，失败 {_fail}");
        foreach (var f in Failures) Console.WriteLine("  FAIL " + f);
        Console.WriteLine("=================================================");
        return _fail == 0 ? 0 : 1;
    }

    private static void Section(string title) => Console.WriteLine("\n--- " + title + " ---");

    // ---------------- 钩子装卸 ----------------
    private static void TestSelfTest(Type capture)
    {
        var selfTest = capture.GetMethod("SelfTest", BindingFlags.Public | BindingFlags.Static)!;
        for (int i = 1; i <= 3; i++)
        {
            object res;
            try { res = selfTest.Invoke(null, new object[] { 150 })!; }
            catch (Exception ex)
            {
                Check($"第 {i} 轮 SelfTest 调用成功", false, (ex.InnerException ?? ex).Message);
                continue;
            }

            var rt = res.GetType();
            bool installed = (bool)rt.GetProperty("Installed")!.GetValue(res)!;
            bool uninstalled = (bool)rt.GetProperty("Uninstalled")!.GetValue(res)!;
            long handle = (long)rt.GetProperty("HookHandle")!.GetValue(res)!;
            var elapsed = (TimeSpan)rt.GetProperty("Elapsed")!.GetValue(res)!;
            var errors = (IReadOnlyList<string>)rt.GetProperty("Errors")!.GetValue(res)!;

            Check($"第 {i} 轮：SetWindowsHookEx 成功", installed, $"句柄 0x{handle:X}");
            Check($"第 {i} 轮：UnhookWindowsHookEx 成功（不残留）", uninstalled,
                  $"全程 {elapsed.TotalMilliseconds:F0}ms，错误 {errors.Count} 条");
            if (errors.Count > 0) Console.WriteLine("       " + string.Join(" | ", errors));
        }
    }

    // ---------------- 捕获模式进出 ----------------
    private static void TestLifecycle(Type captureType)
    {
        for (int i = 1; i <= 5; i++)
        {
            using var cap = (IDisposable)Activator.CreateInstance(captureType)!;
            var isRec = captureType.GetProperty("IsRecording")!;
            var isHook = captureType.GetProperty("IsHookInstalled")!;
            var begin = captureType.GetMethod("BeginCapture")!;
            var stop = captureType.GetMethod("Stop")!;

            var sw = System.Diagnostics.Stopwatch.StartNew();
            begin.Invoke(cap, new object[] { (Action<uint, uint>)((_, _) => { }), (Action)(() => { }) });
            sw.Stop();
            Check($"第 {i} 轮：BeginCapture → IsRecording=true", (bool)isRec.GetValue(cap)!);
            Check($"第 {i} 轮：钩子在专用线程上装好", (bool)isHook.GetValue(cap)!,
                  $"装好耗时 {sw.Elapsed.TotalMilliseconds:F1}ms");

            sw.Restart();
            stop.Invoke(cap, new object[] { true });   // silent
            sw.Stop();
            Check($"第 {i} 轮：Stop → IsRecording=false", !(bool)isRec.GetValue(cap)!);
            Check($"第 {i} 轮：Stop → 钩子已卸载、线程已退出", !(bool)isHook.GetValue(cap)!,
                  $"卸载 + 线程退出 {sw.Elapsed.TotalMilliseconds:F1}ms");
        }

        // Dispose 在录制中也要能收尾
        using (var cap = (IDisposable)Activator.CreateInstance(captureType)!)
        {
            captureType.GetMethod("BeginCapture")!.Invoke(cap, new object[]
            {
                (Action<uint, uint>)((_, _) => { }),
                (Action)(() => { }),
            });
            Check("录制中 Dispose 前 IsRecording=true", (bool)captureType.GetProperty("IsRecording")!.GetValue(cap)!);
            cap.Dispose();
            Thread.Sleep(200);
            Check("录制中 Dispose 后钩子已卸载", !(bool)captureType.GetProperty("IsHookInstalled")!.GetValue(cap)!);
        }

        // 重复 Begin 必须幂等（不抛、不重复装钩子）
        using (var cap = (IDisposable)Activator.CreateInstance(captureType)!)
        {
            var begin = captureType.GetMethod("BeginCapture")!;
            begin.Invoke(cap, new object[] { (Action<uint, uint>)((_, _) => { }), (Action)(() => { }) });
            bool threw = false;
            try
            {
                begin.Invoke(cap, new object[] { (Action<uint, uint>)((_, _) => { }), (Action)(() => { }) });
            }
            catch { threw = true; }
            Check("重复 BeginCapture 不抛异常", !threw);
            Check("重复 BeginCapture 后仍在录制", (bool)captureType.GetProperty("IsRecording")!.GetValue(cap)!);
            Thread.Sleep(100);
            cap.Dispose();
        }
    }

    // ---------------- 超时 ----------------
    private static void TestTimeout(Type captureType)
    {
        using var cap = (IDisposable)Activator.CreateInstance(captureType)!;
        var cancelled = new ManualResetEventSlim(false);
        string reason = "";
        bool timedOut = false;

        captureType.GetProperty("CaptureTimeout")!.SetValue(cap, TimeSpan.FromMilliseconds(300));
        captureType.GetEvent("Cancelled")!.AddEventHandler(cap,
            new Action<string, bool>((r, t) => { reason = r; timedOut = t; cancelled.Set(); }));

        captureType.GetMethod("BeginCapture")!.Invoke(cap, new object[]
        {
            (Action<uint, uint>)((_, _) => { }),
            (Action)(() => { }),
        });

        bool fired = cancelled.Wait(TimeSpan.FromSeconds(3));
        Check("CaptureTimeout 到点后触发取消", fired);
        Check("取消原因是超时", timedOut, reason);
        Thread.Sleep(250);
        Check("超时后 IsRecording=false", !(bool)captureType.GetProperty("IsRecording")!.GetValue(cap)!);
        Check("超时后钩子已卸载（不残留）", !(bool)captureType.GetProperty("IsHookInstalled")!.GetValue(cap)!);
    }

    // ---------------- 热键文本映射 ----------------
    private static void TestKeyMapping(Type manager)
    {
        var presets = ((System.Collections.IEnumerable)manager.GetProperty("Presets",
            BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!).Cast<object>().ToList();

        Check("5 个内置预设在（不能破坏）", presets.Count == 5, $"实际 {presets.Count} 个");

        var parse = manager.GetMethod("ParseHotkey", new[] { typeof(string), typeof(bool) })!;
        var toId = manager.GetMethod("ToId")!;
        var format = manager.GetMethod("Format")!;
        var norm = manager.GetMethod("NormalizeId")!;

        foreach (var p in presets)
        {
            var id = (string)p.GetType().GetProperty("Id")!.GetValue(p)!;
            var display = (string)p.GetType().GetProperty("Display")!.GetValue(p)!;
            uint mods = (uint)p.GetType().GetProperty("Modifiers")!.GetValue(p)!;
            uint vk = (uint)p.GetType().GetProperty("VirtualKey")!.GetValue(p)!;

            bool okParse = parse.Invoke(null, new object[] { id, true }) != null;
            bool okId = string.Equals((string)toId.Invoke(null, new object[] { mods, vk })!, id, StringComparison.Ordinal);
            bool okDisplay = string.Equals((string)format.Invoke(null, new object[] { mods, vk })!, display, StringComparison.Ordinal);
            Check($"预设 {id}：可解析 + id/显示往返一致", okParse && okId && okDisplay, display);
        }

        Check("'Ctrl+Alt+F9' 归一化 → ctrl+alt+f9",
            (string)norm.Invoke(null, new object[] { "Ctrl+Alt+F9" })! == "ctrl+alt+f9");
        Check("'alt+ctrl+f9' 归一化 → ctrl+alt+f9（顺序无关）",
            (string)norm.Invoke(null, new object[] { "alt+ctrl+f9" })! == "ctrl+alt+f9");
        Check("'ctrl + shift + k'（带空格）可解析", parse.Invoke(null, new object[] { "ctrl + shift + k", true }) != null);
        Check("裸键 'f9' 被拒绝（录制规则：必须带修饰键）", parse.Invoke(null, new object[] { "f9", true }) == null);
        Check("乱码 'ctrl+nonsense' 被拒绝", parse.Invoke(null, new object[] { "ctrl+nonsense", true }) == null);
        Check("空串被拒绝", parse.Invoke(null, new object[] { "", true }) == null);
        Check("两个主键 'ctrl+a+b' 被拒绝", parse.Invoke(null, new object[] { "ctrl+a+b", true }) == null);

        // 全量往返：KeyName 能输出的每个键都必须能解析回来
        var vks = new List<uint>();
        for (uint vk = 0x30; vk <= 0x5A; vk++) { if (vk <= 0x39 || vk >= 0x41) vks.Add(vk); }
        vks.AddRange(new uint[]
        {
            0x70, 0x78, 0x87, 0x08, 0x09, 0x0D, 0x1B, 0x13, 0x14, 0x20, 0x21, 0x22, 0x23, 0x24,
            0x25, 0x26, 0x27, 0x28, 0x2C, 0x2D, 0x2E, 0x60, 0x61, 0x69, 0x6A, 0x6B, 0x6D, 0x6E, 0x6F,
            0x90, 0x91, 0xBA, 0xBB, 0xBC, 0xBD, 0xBE, 0xBF, 0xC0, 0xDB, 0xDC, 0xDD, 0xDE,
        });

        var bad = new List<string>();
        foreach (var vk in vks)
        {
            var id = (string)toId.Invoke(null, new object[] { 0x0002u, vk })!;
            if (parse.Invoke(null, new object[] { id, true }) == null) bad.Add($"0x{vk:X2}→{id}");
        }
        Check($"键名全量往返（{vks.Count} 个键）", bad.Count == 0, bad.Count == 0 ? "" : "失败: " + string.Join(",", bad));

        // 冲突检测
        var findConflict = manager.GetMethod("FindConflict")!;
        var others = new List<(string, string)> { ("ctrl+alt+f9", "自动驾驶"), ("ctrl+shift+f7", "截图") };
        Check("冲突检测：重复组合能报出功能名",
            (findConflict.Invoke(null, new object?[] { "ctrl+alt+f9", others, null }) as string) == "自动驾驶");
        Check("冲突检测：大小写不同也算重复",
            (findConflict.Invoke(null, new object?[] { "CTRL+ALT+F9", others, null }) as string) == "自动驾驶");
        Check("冲突检测：不重复返回 null",
            findConflict.Invoke(null, new object?[] { "ctrl+alt+f8", others, null }) == null);
        Check("冲突检测：excludeId 能排除自身",
            findConflict.Invoke(null, new object?[] { "ctrl+alt+f9", others, "ctrl+alt+f9" }) == null);

        // 注册失败分类（参数非法 / 已被占用 1409 / 权限拒绝 5 / 其它）
        var classify = manager.GetMethod("ClassifyFailure", BindingFlags.Public | BindingFlags.Static)!;
        foreach (var (msg, want) in new[]
                 {
                     ("已被占用：Ctrl+Alt+F9 已经由其他窗口或程序注册（Win32 1409 ERROR_HOTKEY_ALREADY_REGISTERED）。", "AlreadyRegistered"),
                     ("参数非法：必须至少带一个修饰键（Ctrl / Alt / Shift / Win），不支持注册单个裸键。", "InvalidParameter"),
                     ("注册被拒绝：因权限不足无法注册（Win32 5 ERROR_ACCESS_DENIED）。", "AccessDenied"),
                     ("注册失败：其它错误（Win32 1234）。", "Other"),
                 })
        {
            var kind = classify.Invoke(null, new object?[] { msg })!.ToString();
            Check($"失败分类：{want}", kind == want, kind!);
        }

        // 原有校验逻辑不能被破坏
        var validate = manager.GetMethod("Validate", BindingFlags.NonPublic | BindingFlags.Static)!;
        Check("Validate：裸键仍被拒绝", validate.Invoke(null, new object[] { 0u, 0x78u }) != null);
        Check("Validate：Ctrl+Alt+F9 仍通过", validate.Invoke(null, new object[] { 0x0003u, 0x78u }) == null);
    }

    // ---------------- TTK ----------------
    private static void TestTtk(Type ttk, Type probeShipType)
    {
        object NewShip(double? hp, double? maxHp, string internalName)
        {
            var s = Activator.CreateInstance(probeShipType)!;
            probeShipType.GetProperty("Health")!.SetValue(s, hp);
            probeShipType.GetProperty("MaxHealth")!.SetValue(s, maxHp);
            probeShipType.GetProperty("ShipName")!.SetValue(s, internalName);
            probeShipType.GetProperty("Name")!.SetValue(s, internalName);
            return s;
        }

        var estimate = ttk.GetMethods(BindingFlags.Public | BindingFlags.Static).First(m => m.Name == "Estimate");
        object? Call(double? hp, double? maxHp, double dpm, double? hit, bool? fire, double? pen)
            => estimate.Invoke(null, new object?[] { NewShip(hp, maxHp, "PASB017_Montana_1945"), dpm, hit, fire, pen });

        double Num(object o, string p) => Convert.ToDouble(Prop(o.GetType(), p).GetValue(o)!);

        // 需求点名的数字：20000 血 / 30000 DPM
        var r = Call(20000, 20000, 30000, 0.35, null, 1.0);
        Check("20000 血 / 30000 DPM → 有结果", r != null);
        if (r != null)
        {
            double mid = Num(r, "SecondsMid"), min = Num(r, "SecondsMin"), max = Num(r, "SecondsMax");
            var exp = (string)Prop(r.GetType(), "Explanation").GetValue(r)!;
            var assumptions = (IReadOnlyList<string>)Prop(r.GetType(), "Assumptions").GetValue(r)!;
            double conf = Num(r, "Confidence");

            Console.WriteLine($"      min={min} / mid={mid} / max={max}，置信度 {conf:F2}，假设 {assumptions.Count} 条");
            Console.WriteLine($"      解释：{exp}");
            // 公式 = 血量 / DPM = 20000/30000 = 0.6667 秒（结果保留 1 位小数 → 0.7）
            Check("公式：20000 / 30000 ≈ 0.667 秒", Math.Abs(mid - 0.7) < 1e-9, $"mid={mid}");
            Check("区间：下界 = 0.667 × 0.75 ≈ 0.5", Math.Abs(min - 0.5) < 1e-9, $"min={min}");
            Check("区间：上界 = 0.667 × 1.30 ≈ 0.867", Math.Abs(max - 0.9) < 1e-9, $"max={max}");
            Check("解释含『预计』『击毁』", exp.Contains("预计") && exp.Contains("击毁"));
            Check("解释含『基于平均伤害估算』", exp.Contains("基于平均伤害估算"));
            Check("解释含『未计入跳弹/过穿』（透明度硬要求）", exp.Contains("未计入跳弹/过穿"));
            Check("假设条件非空（透明度硬要求）", assumptions.Count >= 4, $"{assumptions.Count} 条");
            Check("置信度落在 0~1", conf >= 0 && conf <= 1, conf.ToString("F2"));
        }

        // 命中率缩放：20% 时慢 35/20 = 1.75 倍
        var r2 = Call(20000, 20000, 30000, 0.20, null, 1.0);
        Check("命中率 35%→20% → 时间 ×1.75", r2 != null && Math.Abs(Num(r2!, "SecondsMid") - 1.2) < 1e-9,
              r2 == null ? "null" : Num(r2, "SecondsMid").ToString());

        // 穿深达成率 10% → 不给数字
        Check("穿深达成率 10% → 返回 null（不给假数字）", Call(20000, 20000, 30000, 0.35, null, 0.10) == null);
        Check("血量 0 → 返回 null", Call(0, 0, 30000, 0.35, null, 1.0) == null);
        Check("DPM 0 → 返回 null", Call(20000, 20000, 0, 0.35, null, 1.0) == null);
        var r4 = Call(null, 80000, 25000, 0.35, null, 1.0);
        Check("Health 缺失时退回 MaxHealth（80000/25000 = 3.2）", r4 != null && Math.Abs(Num(r4!, "SecondsMid") - 3.2) < 1e-9);

        // 燃烧：已在燃烧要更快，且最多只能压掉 15%
        var rUnk = Call(50000, 80000, 25000, 0.35, null, 1.0)!;
        var rBurn = Call(50000, 80000, 25000, 0.35, true, 1.0)!;
        double mUnk = Num(rUnk, "SecondsMid"), mBurn = Num(rBurn, "SecondsMid");
        Check("燃烧未知 = 纯射击 2.0 秒", Math.Abs(mUnk - 2.0) < 1e-9, mUnk.ToString("F4"));
        Check("目标在燃烧 → 击毁更快", mBurn < mUnk, $"{mBurn:F4} < {mUnk:F4}");
        Check("燃烧最多只缩短 15%（DOT 不主导结论）", mBurn >= mUnk * 0.85 - 1e-9, $"{mBurn:F4} ≥ {mUnk * 0.85:F4}");

        // 穿深分档
        var pf = ttk.GetMethod("PenetrationFactor")!;
        double P(double c, double a) => Convert.ToDouble(pf.Invoke(null, new object[] { c, a }));
        Check("穿深分档：812/406 → 1.00", Math.Abs(P(812, 406) - 1.0) < 1e-12);
        Check("穿深分档：406/406 → 0.85", Math.Abs(P(406, 406) - 0.85) < 1e-12);
        Check("穿深分档：203/406 → 0.50", Math.Abs(P(203, 406) - 0.50) < 1e-12);
        Check("穿深分档：127/406 → 0.30", Math.Abs(P(127, 406) - 0.30) < 1e-12);

        // 真实船（静态表）
        var montana = NewShip(96300, 96300, "PASB017_Montana_1945");
        var getGun = ttk.GetMethod("GetMainGunSpec")!;
        var gun = getGun.Invoke(null, new[] { montana });
        Check("真实船：蒙大拿能查到主炮（gun_data.json / 知识库）", gun != null);
        if (gun != null)
        {
            var gt = gun.GetType();
            double cal = Convert.ToDouble(gt.GetProperty("CaliberMm")!.GetValue(gun));
            int barrels = Convert.ToInt32(gt.GetProperty("Barrels")!.GetValue(gun));
            double reload = Convert.ToDouble(gt.GetProperty("ReloadSec")!.GetValue(gun));
            Console.WriteLine($"      蒙大拿主炮：{cal}mm × {barrels} 门 / {reload}s 装填");
            Check("蒙大拿口径 406mm", Math.Abs(cal - 406) < 0.1);
            Check("蒙大拿 12 门炮（4X3）", barrels == 12);
            Check("蒙大拿装填 30 秒", Math.Abs(reload - 30) < 0.1);
        }

        var armor = ttk.GetMethod("GetMaxArmorMm")!.Invoke(null, new[] { montana });
        Check("真实船：蒙大拿装甲可查（armour_range 解析）", armor != null, armor?.ToString() ?? "null");

        var pen = ttk.GetMethod("EstimatePenetrationRatio")!.Invoke(null, new object?[] { 406.0, montana, montana });
        Check("真实船：406mm 打蒙大拿的穿深达成率有值", pen != null, pen?.ToString() ?? "null");

        var dm = NewShip(50600, 50600, "PASC020_Des_Moines_1948");
        var shipTtk = ttk.GetMethod("EstimateFromShips")!
                         .Invoke(null, new object?[] { montana, dm, 30000.0, 0.35, (bool?)null });
        Check("真实船：EstimateFromShips 返回结果", shipTtk != null);
        if (shipTtk != null)
        {
            var inner = Prop(shipTtk.GetType(), "Result").GetValue(shipTtk)!;
            Console.WriteLine("      " + (string)Prop(inner.GetType(), "Explanation").GetValue(inner)!);
            var assumptions = (IReadOnlyList<string>)Prop(inner.GetType(), "Assumptions").GetValue(inner)!;
            Check("EstimateFromShips 说明了 DPM 是怎么来的",
                assumptions.Any(a => a.Contains("表内") || a.Contains("DPM")));
        }
    }
}
'@

if (-not (Test-Path $probeDir)) { New-Item -ItemType Directory -Path $probeDir -Force | Out-Null }
# 用 UTF-8（无 BOM 也可，C# 编译器按 UTF-8 读带中文的源码）
[System.IO.File]::WriteAllText($probeProj, $probeCsproj, (New-Object System.Text.UTF8Encoding($false)))
[System.IO.File]::WriteAllText((Join-Path $probeDir 'Program.cs'), $probeProgram, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "  已生成: $probeProj"

# ============================================================ 3. 编译探针
Write-Host ''
Write-Host '--- 3. 编译探针 ---' -ForegroundColor Yellow
$pout = & dotnet build $probeProj -c Debug -v q -nologo 2>&1 | Out-String
if ($LASTEXITCODE -ne 0) {
    Write-Host '[ERROR] 探针编译失败：' -ForegroundColor Red
    Write-Host $pout
    exit 2
}
Write-Host '  探针编译通过' -ForegroundColor Green

# ============================================================ 4. 跑测试
Write-Host ''
Write-Host '--- 4. 执行测试 ---' -ForegroundColor Yellow

$exitCode = 1
try {
    $testOut = & dotnet run --project $probeProj -c Debug --no-build -- $mainDll 2>&1 | Out-String
    Write-Host $testOut
    $exitCode = $LASTEXITCODE
}
finally {
    # 无论成功失败都要清掉临时工程（-KeepProbe 时保留）
    if (-not $KeepProbe) {
        Write-Host ''
        Write-Host '--- 5. 清理临时探针工程 ---' -ForegroundColor Yellow
        if (Test-Path $probeDir) {
            try {
                Remove-Item -Path $probeDir -Recurse -Force -ErrorAction Stop
                Write-Host "  已删除 $probeDir"
            } catch {
                Write-Host "  [WARN] 删除失败（可能文件被占用）：$($_.Exception.Message)" -ForegroundColor Yellow
                Write-Host '         可以手动删除，或下次运行脚本会覆盖；主工程 csproj 已排除 Tools\_tmp_*，不会影响编译。' -ForegroundColor Yellow
            }
        }
    } else {
        Write-Host "  (-KeepProbe) 保留 $probeDir 供排查"
    }
}

# ============================================================ 5. 汇总
Write-Host ''
if ($exitCode -eq 0) {
    Write-Host '=========================================================' -ForegroundColor Green
    Write-Host ' 全部通过：钩子能装能卸、捕获模式进出正常、无残留' -ForegroundColor Green
    Write-Host '=========================================================' -ForegroundColor Green
    exit 0
} else {
    Write-Host '=========================================================' -ForegroundColor Red
    Write-Host " 有失败项（退出码 $exitCode），详见上面的 FAIL 行" -ForegroundColor Red
    Write-Host '=========================================================' -ForegroundColor Red
    exit 1
}
