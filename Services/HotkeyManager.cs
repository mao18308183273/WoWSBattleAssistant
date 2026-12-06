using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows.Interop;

namespace WoWSBattleAssistant.Services;

/// <summary>
/// 全局热键管理器（封装 Win32 <c>RegisterHotKey</c> / <c>WM_HOTKEY</c>）+ 启动自检。
///
/// 为什么需要它：以前热键硬编码成 F9，而 F9 正好和游戏内「发送消息」冲突 ——
/// <c>RegisterHotKey</c> 虽然返回成功，但按键被游戏吃掉，程序永远收不到 <c>WM_HOTKEY</c>，
/// 用户按了完全没反应。所以热键必须**可配置**，且注册失败时要能明确区分
/// 「被别的程序占用」和「参数非法」，而不是只打一行笼统的失败日志。
///
/// 【2026-10-31 补充：注册成功 ≠ 能用，所以加了启动自检】
/// 实测到的三种"静默失效"，全都发生在 <c>RegisterHotKey</c> 返回 true 之后：
///   ① <b>修饰键不精确匹配</b>：注册的是裸 F9，用户按住 Ctrl 或 Shift 再按 F9 时，
///      系统认为按的是另一个键，WM_HOTKEY 根本不投递（实测 3 次全哑）。
///      本类的 <see cref="Validate"/> 因此**强制至少一个修饰键**，从源头堵掉这种组合。
///   ② <b>外部程序临时按住修饰键</b>：自己抓图时会主动按住 Alt（MinimapCaptureService），
///      这期间若热键是"裸键"或依赖 Alt 状态，必然哑。所以调用方在这段时间不要依赖热键。
///   ③ <b>第三方低级键盘钩子</b>（<c>WH_KEYBOARD_LL</c> 里 <c>return 1</c>）：按键与
///      SendInput 注入都会被吞掉，热键和游戏的 RawInput 会一起全灭，而注册依旧返回 true。
/// 这三种情况光看 RegisterHotKey 的返回值一个都发现不了。所以注册成功后，
/// 用 <see cref="SelfTestAsync"/> 自己注入一次该组合、等 500ms 看有没有 WM_HOTKEY 回来，
/// 收不到就明确告警"可能被占用或被拦截"。
///
/// 用法：
/// <code>
/// var hotkeys = new HotkeyManager(hwnd);          // 主窗口句柄
/// hotkeys.HotkeyPressed += id => { ... };         // 回调参数是注册时的 id
/// var (ok, msg) = hotkeys.Register("ctrl+alt+f9", HotkeyManager.ModControl | HotkeyManager.ModAlt, 0x78);
/// if (ok) { var t = await hotkeys.SelfTestAsync("ctrl+alt+f9"); ... }
/// hotkeys.Unregister("ctrl+alt+f9");
/// hotkeys.Dispose();                               // 注销全部 + 移除消息钩子
/// </code>
///
/// 注意：<see cref="HwndSource.AddHook"/> 和窗口句柄有线程亲和性，请在主窗口的 UI 线程上创建/释放。
/// <see cref="SelfTestAsync"/> 也必须在 UI 线程上 await —— WM_HOTKEY 靠 UI 线程的消息泵投递，
/// 阻塞 UI 线程去 Sleep 等待，等于自己把消息泵停了，必然"自检失败"。
/// </summary>
public sealed class HotkeyManager : IDisposable
{
    // ===================== Win32 常量 =====================

    public const uint ModAlt = 0x0001;
    public const uint ModControl = 0x0002;
    public const uint ModShift = 0x0004;
    public const uint ModWin = 0x0008;

    /// <summary>按住不放时不重复触发（Win7+）。可按需与其它修饰键按位或。</summary>
    public const uint ModNoRepeat = 0x4000;

    private const uint AllModifiers = ModAlt | ModControl | ModShift | ModWin | ModNoRepeat;
    private const int WmHotkey = 0x0312;

    /// <summary>ERROR_HOTKEY_ALREADY_REGISTERED：这个组合已被其它窗口注册。</summary>
    private const int ErrorHotkeyAlreadyRegistered = 1409;
    /// <summary>ERROR_INVALID_PARAMETER：修饰键/虚拟键参数不合法。</summary>
    private const int ErrorInvalidParameter = 87;
    /// <summary>ERROR_ACCESS_DENIED：目标窗口权限不足（例如以管理员运行的游戏窗口）。</summary>
    private const int ErrorAccessDenied = 5;

    /// <summary>应用内热键 id 的起始值（0x0000~0xBFFF 归应用使用）。</summary>
    private const int FirstNativeId = 0x2000;
    private const int LastNativeId = 0xBFFF;

    // ===================== 预设组合 =====================

    /// <summary>
    /// 一个预设热键。<see cref="Id"/> 是持久化到 settings.json 的稳定标识，
    /// <see cref="Display"/> 是给用户看的友好文本。
    /// </summary>
    public sealed record HotkeyPreset(string Id, string Display, uint Modifiers, uint VirtualKey);

    private static readonly HotkeyPreset[] PresetList =
    {
        // 都带两个修饰键：游戏里几乎不会占用，也不容易和输入法/浏览器快捷键撞车。
        new("ctrl+alt+f9",  "Ctrl+Alt+F9",  ModControl | ModAlt,   0x78), // VK_F9
        new("ctrl+shift+f10","Ctrl+Shift+F10", ModControl | ModShift, 0x79), // VK_F10
        new("ctrl+alt+w",   "Ctrl+Alt+W",   ModControl | ModAlt,   0x57), // VK_W
        new("alt+shift+q",  "Alt+Shift+Q",  ModAlt | ModShift,     0x51), // VK_Q
        new("ctrl+alt+v",   "Ctrl+Alt+V",   ModControl | ModAlt,   0x56), // VK_V
    };

    /// <summary>内置的安全预设组合（游戏几乎不会占用）。顺序即设置页下拉框顺序。</summary>
    public static IReadOnlyList<HotkeyPreset> Presets => PresetList;

    /// <summary>按 id 查找预设（不区分大小写）。找不到返回 null。</summary>
    public static HotkeyPreset? FindPreset(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var key = id.Trim();
        foreach (var preset in PresetList)
        {
            if (string.Equals(preset.Id, key, StringComparison.OrdinalIgnoreCase))
                return preset;
        }
        return null;
    }

    // ===================== 热键文本 ↔ 键码（供「按一下录制」使用） =====================
    //
    // 设置里持久化的是像 "ctrl+alt+f9" 这样的**文本 id**（AppSettings.AutoPilotHotkey）。
    // 以前 ShellWindow 里写死了一个 switch，只认 5 个预设立项 —— 玩家录了新组合也存不进去、
    // 重启后还会掉回默认值。下面这几个函数把"文本 ↔ (修饰键, 虚拟键码)"做成了通用映射，
    // 与预设完全兼容（5 个预设的 id 就是 <see cref="ToId"/> 的输出）。

    /// <summary>
    /// 把（修饰键，虚拟键码）转成规范 id：小写、按 Ctrl+Alt+Shift+Win 的顺序、键名用
    /// <see cref="KeyName"/> 的写法，例如 <c>ctrl+alt+f9</c> / <c>alt+shift+q</c>。
    /// 与 <see cref="Presets"/> 里的 Id 同构，所以二者可以互相替代。
    /// </summary>
    public static string ToId(uint modifiers, uint vk) => Format(modifiers, vk).ToLowerInvariant();

    /// <summary>
    /// 解析热键文本（<c>ctrl+alt+f9</c> / <c>alt + shift + q</c> / <c>Ctrl+Alt+W</c>）。
    ///
    /// 修饰键名：ctrl/control、alt、shift、win。
    /// 主键名：字母、数字、f1~f24、num0~num9、方向键、以及 <see cref="KeyName"/> 里列出的符号键
    /// （;, =, ,, -, ., /, `, [, \, ] ,'）与小键盘键。
    ///
    /// 解析失败返回 null（调用方应回退到默认组合）。**这里不做"猜"**：
    /// 认不出的键名一律当失败，免得把一个打不出来的组合注册上去。
    /// </summary>
    /// <param name="text">热键文本。</param>
    /// <param name="requireModifier">是否强制要求至少一个修饰键（与 <see cref="Validate"/> 口径一致，默认 true）。</param>
    public static (uint Modifiers, uint VirtualKey)? ParseHotkey(string? text, bool requireModifier = true)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        var trimmed = text.Trim();

        // 【陷阱】小键盘加号的名字里自带 '+'（KeyName 输出 "Num+"），
        // 直接按 '+' 切会得到 "ctrl" / "num" / "" 三段，Num+ 永远解析不出来。
        // 所以按"从右往左找第一个真正的分隔符"来切：跳过 "num+" 里的那个 '+'。
        var segments = SplitHotkeyText(trimmed);

        uint mods = 0;
        uint vk = 0;

        foreach (var raw in segments)
        {
            var s = raw.Trim();
            if (s.Length == 0) continue;

            switch (s.ToLowerInvariant())
            {
                case "ctrl":
                case "control": mods |= ModControl; continue;
                case "alt": mods |= ModAlt; continue;
                case "shift": mods |= ModShift; continue;
                case "win": mods |= ModWin; continue;
            }

            if (vk != 0) return null;      // 出现了两个主键 → 不是合法组合

            var code = VirtualKeyFromName(s);
            if (code == null) return null;
            vk = code.Value;
        }

        if (segments.Count == 0 || vk == 0) return null;
        if (requireModifier && (mods & (ModAlt | ModControl | ModShift | ModWin)) == 0) return null;
        if (vk > 0xFE) return null;

        return (mods, vk);
    }

    /// <summary>
    /// 把热键文本切成"修饰键 / 主键"的若干段。
    /// 唯一需要特殊处理的：<c>num+</c>（小键盘加号）里那个 '+' 不是分隔符。
    /// </summary>
    private static List<string> SplitHotkeyText(string text)
    {
        var result = new List<string>(4);
        var current = new System.Text.StringBuilder();

        for (int i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c != '+')
            {
                current.Append(c);
                continue;
            }

            // 这是不是 "num+" 里那个加号？判断依据：当前段恰好是 "num"（忽略大小写），
            // 且它后面不是分隔符（即这是整个词尾，或后面跟空白/结束）。
            var sofar = current.ToString().Trim();
            bool isNumPlus = string.Equals(sofar, "num", StringComparison.OrdinalIgnoreCase) &&
                             (i + 1 >= text.Length || text[i + 1] == ' ');
            if (isNumPlus)
            {
                current.Append(c);
                continue;
            }

            result.Add(current.ToString());
            current.Clear();
        }

        result.Add(current.ToString());
        return result;
    }

    /// <summary>
    /// 解析热键文本；失败时返回 <paramref name="fallbackId"/> 对应的预设（再失败返回默认的 Ctrl+Alt+F9）。
    ///
    /// 这是给"读设置里的热键、然后去注册"的地方用的：旧配置或手改坏的 id
    /// 不应该让热键彻底消失，但也不能乱猜 —— 所以只回退到**明确的默认值**。
    /// </summary>
    public static HotkeyPreset ResolveOrFallback(string? id, string fallbackId = "ctrl+alt+f9")
    {
        var parsed = ParseHotkey(id);
        if (parsed is { } p)
            return new HotkeyPreset(ToId(p.Modifiers, p.VirtualKey), Format(p.Modifiers, p.VirtualKey),
                                    p.Modifiers, p.VirtualKey);

        return FindPreset(fallbackId) ?? PresetList[0];
    }

    /// <summary>按名字反查虚拟键码（只认 <see cref="KeyName"/> 能输出的那些名字）。</summary>
    private static uint? VirtualKeyFromName(string name)
    {
        var s = name.Trim();
        if (s.Length == 0) return null;

        // 字母 / 数字（单字符）
        if (s.Length == 1)
        {
            var c = char.ToUpperInvariant(s[0]);
            if (c is >= 'A' and <= 'Z') return c;
            if (c is >= '0' and <= '9') return c;
        }

        var lower = s.ToLowerInvariant();

        // F1 ~ F24
        if (lower.Length is >= 2 and <= 3 && lower[0] == 'f' &&
            int.TryParse(lower.AsSpan(1), out var fn) && fn is >= 1 and <= 24)
            return (uint)(0x6F + fn);

        // Num0 ~ Num9 / Num* Num+ Num- Num. Num/
        // ⚠ 先排除 "numlock"：它也以 "num" 开头，但后面不是数字/符号。
        if (lower.Length > 3 && lower.StartsWith("num", StringComparison.Ordinal) && lower != "numlock")
        {
            var tail = lower[3..];
            if (tail.Length == 1 && tail[0] is >= '0' and <= '9') return (uint)(0x60 + (tail[0] - '0'));
            return tail switch
            {
                "*" => 0x6A,
                "+" => 0x6B,
                "-" => 0x6D,
                "." => 0x6E,
                "/" => 0x6F,
                _ => null,
            };
        }

        // 具名键（与 KeyName 的 switch 一一对应）
        return lower switch
        {
            "backspace" => 0x08,
            "tab" => 0x09,
            "enter" => 0x0D,
            "esc" or "escape" => 0x1B,
            "space" => 0x20,
            "pageup" => 0x21,
            "pagedown" => 0x22,
            "end" => 0x23,
            "home" => 0x24,
            "left" => 0x25,
            "up" => 0x26,
            "right" => 0x27,
            "down" => 0x28,
            "insert" or "ins" => 0x2D,
            "delete" or "del" => 0x2E,
            "pause" => 0x13,
            "capslock" => 0x14,
            "printscreen" => 0x2C,
            "numlock" => 0x90,
            "scrolllock" => 0x91,
            ";" => 0xBA,
            "=" => 0xBB,
            "," => 0xBC,
            "-" => 0xBD,
            "." => 0xBE,
            "/" => 0xBF,
            "`" => 0xC0,
            "[" => 0xDB,
            "\\" => 0xDC,
            "]" => 0xDD,
            "'" => 0xDE,
            _ => null,
        };
    }

    /// <summary>
    /// 检查一组组合是否和"其它已配置的热键"冲突（只比文本 id，不碰系统注册）。
    ///
    /// 为什么要单独做：<c>RegisterHotKey</c> 返回 1409 只说"被别人占用了"，
    /// 分不清是**本程序自己**的其它功能占着，还是游戏/别的软件占着。
    /// 录制完先在本程序内部查一遍，才能给出「和『自动驾驶』重复了」这种能直接行动的提示。
    /// </summary>
    /// <param name="id">待检查的 id（<see cref="ToId"/> / <see cref="HotkeyPreset.Id"/> 的写法）。</param>
    /// <param name="others">其它已配置的热键：(id, 功能名)。可空。</param>
    /// <param name="excludeId">要跳过的 id（编辑自身时排除自己）。可空。</param>
    public static string? FindConflict(
        string? id,
        IEnumerable<(string Id, string Label)>? others,
        string? excludeId = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        var key = NormalizeId(id);

        if (others == null) return null;
        foreach (var (otherId, label) in others)
        {
            if (string.IsNullOrWhiteSpace(otherId)) continue;
            if (excludeId != null &&
                string.Equals(NormalizeId(otherId), NormalizeId(excludeId), StringComparison.OrdinalIgnoreCase))
                continue;
            if (string.Equals(NormalizeId(otherId), key, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(label) ? otherId : label;
        }
        return null;
    }

    /// <summary>
    /// 规范化 id：本程序统一用 <see cref="ToId"/> 的写法（小写、修饰顺序固定）。
    /// 玩家手改的 <c>Ctrl+Alt+F9</c> 也能跟 <c>ctrl+alt+f9</c> 判成同一个组合。
    /// </summary>
    public static string NormalizeId(string id)
    {
        var parsed = ParseHotkey(id, requireModifier: false);
        return parsed is { } p ? ToId(p.Modifiers, p.VirtualKey) : id.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// 按"录到的组合"注册：先 <see cref="Register"/>，再把失败原因分类成
    /// <see cref="ClassifyFailure"/> 的结果，方便 UI 直接用同一套文案。
    /// </summary>
    /// <param name="id">稳定 id（建议用 <see cref="ToId"/>）。</param>
    /// <param name="modifiers">修饰键。</param>
    /// <param name="vk">虚拟键码。</param>
    public (bool Ok, string Message, HotkeyFailureKind Kind) RegisterAndClassify(
        string id, uint modifiers, uint vk)
    {
        var (ok, message) = Register(id, modifiers, vk);
        return (ok, message, ok ? HotkeyFailureKind.None : ClassifyFailure(message));
    }

    /// <summary>注册失败的分类（UI 据此选颜色/图标，而不是靠 Contains 猜）。</summary>
    public enum HotkeyFailureKind
    {
        /// <summary>成功。</summary>
        None,
        /// <summary>参数非法（含 Win32 87）。</summary>
        InvalidParameter,
        /// <summary>组合已被占用（Win32 1409）。</summary>
        AlreadyRegistered,
        /// <summary>权限不足（Win32 5）。</summary>
        AccessDenied,
        /// <summary>其它失败（附错误码）。</summary>
        Other,
    }

    /// <summary>
    /// 把 <see cref="Register"/> 返回的 <c>Message</c> 归类。
    ///
    /// 依赖的是 Register 里<strong>已经固定好</strong>的中文前缀（「参数非法：」「已被占用：」…），
    /// 所以这里不需要去解析 Win32 错误码 —— 错误码在那一层已经翻译成可读文本了。
    /// 前缀识别失败就落到 <see cref="HotkeyFailureKind.Other"/>，不会误判成"可用"。
    /// </summary>
    public static HotkeyFailureKind ClassifyFailure(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return HotkeyFailureKind.Other;
        if (message.StartsWith("参数非法", StringComparison.Ordinal) ||
            message.Contains("(Win32 87", StringComparison.Ordinal))
            return HotkeyFailureKind.InvalidParameter;
        if (message.StartsWith("已被占用", StringComparison.Ordinal) ||
            message.Contains("(Win32 1409", StringComparison.Ordinal))
            return HotkeyFailureKind.AlreadyRegistered;
        if (message.StartsWith("注册被拒绝", StringComparison.Ordinal) ||
            message.Contains("(Win32 5", StringComparison.Ordinal))
            return HotkeyFailureKind.AccessDenied;
        return HotkeyFailureKind.Other;
    }

    /// <summary>分类 → 给玩家的一句话建议（与 <see cref="DescribeFailure"/> 的正文互补，不重复）。</summary>
    public static string SuggestFor(HotkeyFailureKind kind) => kind switch
    {
        HotkeyFailureKind.None => "可以用了。",
        HotkeyFailureKind.InvalidParameter => "这个组合系统不接受，换一个（至少一个修饰键 + 一个主键）。",
        HotkeyFailureKind.AlreadyRegistered => "换一个组合，或先关闭占用它的程序；本程序自己的其它功能也可能占着同一个组合。",
        HotkeyFailureKind.AccessDenied => "以管理员身份运行本程序再试，或者换一个组合。",
        _ => "可以先用托盘菜单/预设组合，再把日志反馈给我们。",
    };


    // ===================== P/Invoke =====================

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    /// <summary>查询修饰键当前的真实按下状态（自检时用来判断"是否有人正按着修饰键"）。</summary>
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private const uint InputKeyboard = 1;
    private const uint KeyeventfKeyUp = 0x0002;

    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;      // Alt
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;

    // SendInput 的 INPUT 结构体：cbSize 必须等于**目标架构**下的 sizeof(INPUT)，
    // 否则 SendInput 直接返回 0（ERROR_INVALID_PARAMETER），自检会误报成"热键被拦截"。
    // x64 下 sizeof(INPUT)=40：type(4)+对齐(4)+联合体最大成员 MOUSEINPUT(32)。
    // 所以这里必须把 MOUSEINPUT 也声明进联合体，不能只放 KEYBDINPUT（那样只有 32）。
    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion U;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    // ===================== 状态 =====================

    private readonly IntPtr _hwnd;
    private readonly HwndSource? _source;
    private readonly object _sync = new();

    /// <summary>id → 注册信息。</summary>
    private readonly Dictionary<string, Registration> _registrations =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Win32 数值 id → 字符串 id，供 WM_HOTKEY 快速反查。</summary>
    private readonly Dictionary<int, string> _nativeIds = new();

    private int _nextNativeId = FirstNativeId;
    private bool _disposed;

    private sealed record Registration(string Id, int NativeId, uint Modifiers, uint VirtualKey);

    /// <summary>
    /// 热键被按下。参数是 <see cref="Register"/> 里传入的 id（如 <c>ctrl+alt+f9</c>）。
    /// 回调在 UI 线程上、于 Win32 消息钩子内触发，内部已捕获订阅者异常，不会打断消息循环。
    /// </summary>
    public event Action<string>? HotkeyPressed;

    /// <summary>
    /// 用承载 WM_HOTKEY 的窗口句柄创建管理器。
    /// </summary>
    /// <exception cref="ArgumentException">句柄为 0。</exception>
    /// <exception cref="InvalidOperationException">句柄不是 WPF HwndSource（无法挂消息钩子）。</exception>
    public HotkeyManager(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
            throw new ArgumentException("窗口句柄不能为 0。请先调用 WindowInteropHelper.EnsureHandle()。", nameof(hwnd));

        _hwnd = hwnd;
        _source = HwndSource.FromHwnd(hwnd)
                  ?? throw new InvalidOperationException(
                      "该窗口没有可用的 HwndSource，无法监听 WM_HOTKEY（仅支持 WPF 窗口）。");
        _source.AddHook(WndProc);
    }

    // ===================== 注册 / 注销 =====================

    /// <summary>
    /// 注册一个全局热键。
    ///
    /// 失败时返回 <c>Ok=false</c>，<c>Message</c> 以可区分的前缀开头：
    /// <list type="bullet">
    ///   <item><c>参数非法：…</c> —— 调用方参数问题（含 Win32 87）。</item>
    ///   <item><c>已被占用：…</c> —— 组合已被其它窗口/程序注册（Win32 1409）。</item>
    ///   <item><c>注册被拒绝：…</c> —— 权限不足（Win32 5）。</item>
    ///   <item><c>注册失败：…</c> —— 其它 Win32 错误，附错误码。</item>
    /// </list>
    /// </summary>
    /// <param name="id">稳定标识（会原样回传给 <see cref="HotkeyPressed"/>，且作为注销/去重键）。</param>
    /// <param name="modifiers"><see cref="ModAlt"/> 等修饰键按位或，必须至少带一个。</param>
    /// <param name="vk">Win32 虚拟键码（1~254），如 0x78 = F9。</param>
    public (bool Ok, string Message) Register(string id, uint modifiers, uint vk)
    {
        if (string.IsNullOrWhiteSpace(id))
            return (false, "参数非法：热键 id 不能为空。");

        var key = id.Trim();

        lock (_sync)
        {
            if (_disposed)
                return (false, "注册失败：HotkeyManager 已释放。");

            if (_registrations.ContainsKey(key))
                return (false, $"注册失败：热键 id「{key}」已经注册，请先 Unregister 再重试。");

            var invalid = Validate(modifiers, vk);
            if (invalid != null)
                return (false, invalid);

            var nativeId = AllocateNativeId();

            if (!RegisterHotKey(_hwnd, nativeId, modifiers, vk))
            {
                var error = Marshal.GetLastWin32Error();
                return (false, DescribeFailure(error, modifiers, vk));
            }

            _registrations[key] = new Registration(key, nativeId, modifiers, vk);
            _nativeIds[nativeId] = key;
            return (true, $"{Format(modifiers, vk)} 注册成功（id={key}）。");
        }
    }

    /// <summary>注销指定 id 的热键；不存在时静默返回。</summary>
    public void Unregister(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;

        Registration? registration;
        lock (_sync)
        {
            if (_disposed) return;
            if (!_registrations.TryGetValue(id.Trim(), out registration)) return;

            _registrations.Remove(registration.Id);
            _nativeIds.Remove(registration.NativeId);
        }

        // 在锁外调用 Win32：避免注销时的系统调用拖住消息钩子。
        UnregisterHotKey(_hwnd, registration.NativeId);
    }

    /// <summary>该 id 当前是否已成功注册。</summary>
    public bool IsRegistered(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (_sync) return _registrations.ContainsKey(id.Trim());
    }

    // ===================== 启动自检 =====================

    /// <summary>自检结果。</summary>
    public sealed record SelfTestResult(
        bool Passed,
        bool TimedOut,
        string Message,
        TimeSpan Elapsed);

    /// <summary>自检时等待 WM_HOTKEY 回来的时长。</summary>
    private static readonly TimeSpan SelfTestTimeout = TimeSpan.FromMilliseconds(500);

    /// <summary>自检期间收到的热键 id（收到就置位，不等回调逻辑跑完）。</summary>
    private volatile string? _selfTestExpectingId;

    /// <summary>
    /// 本次自检的完成信号。每次自检都新建一个 —— TaskCompletionSource 一旦完成就永远完成，
    /// 复用会导致第二次自检"立刻通过"（假阳性），比不测还糟。
    /// </summary>
    private volatile TaskCompletionSource<bool>? _selfTestDone;

    /// <summary>
    /// 启动自检：注册成功后，用 SendInput 自己注入一次该组合，等 500ms 看 WM_HOTKEY 是否回来。
    ///
    /// 为什么必须自检：<c>RegisterHotKey</c> 返回 true 只代表"这个组合在系统里没被别人注册"，
    /// 不代表按键真的能到达本程序。实测三种情况全是注册成功但收不到消息：
    /// 修饰键不精确匹配、外部程序正按住修饰键（自己抓图时按 Alt）、第三方低级钩子吞键。
    ///
    /// **必须在 UI 线程上 await**：WM_HOTKEY 由 UI 线程的消息泵投递，
    /// 在这里同步 Sleep 会把消息泵停掉，自检必然超时误报。
    ///
    /// 注入失败（SendInput 返回 0）时**不判定为热键有问题** —— 那可能是权限/UIPI 限制，
    /// 属于"测不出来"，此时返回 Passed=true 但把原因写进 Message，避免制造假警报。
    /// </summary>
    /// <param name="id">已注册的热键 id。</param>
    public async Task<SelfTestResult> SelfTestAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return new SelfTestResult(false, false, "自检跳过：id 为空。", TimeSpan.Zero);

        Registration? reg;
        lock (_sync)
        {
            if (_disposed)
                return new SelfTestResult(false, false, "自检跳过：HotkeyManager 已释放。", TimeSpan.Zero);
            if (!_registrations.TryGetValue(id.Trim(), out reg))
                return new SelfTestResult(false, false,
                    $"自检跳过：热键「{id}」尚未注册成功，无需自检。", TimeSpan.Zero);
        }

        var combo = Format(reg.Modifiers, reg.VirtualKey);

        // 有人正按着修饰键时注入会变成"另一个组合"，测出来必然是假失败 → 先让开
        var held = DescribeHeldModifiers(reg.Modifiers);
        if (held != null)
        {
            var msg = $"自检跳过：检测到 {held} 当前正被按住，" +
                      "此时注入的组合会和注册的组合不一致，测不准。" +
                      "（这正是「按住修饰键时热键失效」的同一类问题）";
            AppLog.Warn($"热键自检 {combo}：{msg}");
            return new SelfTestResult(true, false, msg, TimeSpan.Zero);
        }

        _selfTestExpectingId = reg.Id;
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _selfTestDone = done;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (!InjectCombo(reg.Modifiers, reg.VirtualKey))
            {
                var err = Marshal.GetLastWin32Error();
                var msg = $"自检未能完成：SendInput 注入 {combo} 失败（Win32 {err}），" +
                          "这通常是权限/输入桌面限制（例如游戏以管理员运行），不代表热键不可用。";
                AppLog.Warn($"热键自检 {combo}：{msg}");
                return new SelfTestResult(true, false, msg, sw.Elapsed);
            }

            // 等 WM_HOTKEY。用 Task.WhenAny + 超时，而不是 Sleep：
            // 必须把 UI 线程让出去，消息泵才能把 WM_HOTKEY 送进 WndProc。
            await Task.WhenAny(done.Task, Task.Delay(SelfTestTimeout)).ConfigureAwait(true);

            sw.Stop();
            bool got = done.Task.IsCompleted;

            if (!got)
            {
                var msg = $"{combo} 注册成功，但注入按键后 {SelfTestTimeout.TotalMilliseconds:0}ms 内没收到 WM_HOTKEY —— " +
                          "热键可能被占用或被拦截（第三方低级键盘钩子 return 1 会把热键与游戏输入一起吞掉）。" +
                          "本程序内仍可用托盘菜单操作。";
                AppLog.Warn($"热键自检失败：{msg}");
                return new SelfTestResult(false, true, msg, sw.Elapsed);
            }

            var okMsg = $"{combo} 自检通过：注入按键后收到 WM_HOTKEY（{sw.Elapsed.TotalMilliseconds:0}ms）。";
            AppLog.Info($"热键自检通过：{okMsg}");
            return new SelfTestResult(true, false, okMsg, sw.Elapsed);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var msg = $"自检异常：{ex.GetType().Name}: {ex.Message}";
            AppLog.Warn($"热键自检 {combo}：{msg}");
            return new SelfTestResult(false, false, msg, sw.Elapsed);
        }
        finally
        {
            _selfTestExpectingId = null;
            _selfTestDone = null;
        }
    }

    /// <summary>按修饰键 + 虚拟键码注入一次"按下并抬起"，用 SendInput（与真实按键同一条路径）。</summary>
    private static bool InjectCombo(uint modifiers, uint vk)
    {
        var inputs = new List<INPUT>(8);

        void Key(ushort code, bool down)
        {
            inputs.Add(new INPUT
            {
                type = InputKeyboard,
                U = new InputUnion
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = code,
                        wScan = 0,
                        dwFlags = down ? 0u : KeyeventfKeyUp,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero,
                    }
                }
            });
        }

        // 修饰键按下（顺序与用户手按一致：Ctrl → Alt → Shift → Win）
        var downOrder = new List<ushort>(4);
        if ((modifiers & ModControl) != 0) downOrder.Add(VkControl);
        if ((modifiers & ModAlt) != 0) downOrder.Add(VkMenu);
        if ((modifiers & ModShift) != 0) downOrder.Add(VkShift);
        if ((modifiers & ModWin) != 0) downOrder.Add(VkLWin);

        foreach (var m in downOrder) Key(m, down: true);
        Key((ushort)vk, down: true);
        Key((ushort)vk, down: false);
        // 抬起顺序反过来，和真实松手一致（先松主键再松修饰键时，系统仍能识别组合）
        for (int i = downOrder.Count - 1; i >= 0; i--) Key(downOrder[i], down: false);

        var arr = inputs.ToArray();
        var sent = SendInput((uint)arr.Length, arr, Marshal.SizeOf<INPUT>());
        return sent == (uint)arr.Length;
    }

    /// <summary>
    /// 检查该组合需要的修饰键里，是否有任何键**此刻**正被物理按下。
    /// 有就返回中文描述，没有返回 null。
    /// </summary>
    private static string? DescribeHeldModifiers(uint modifiers)
    {
        var held = new List<string>(4);
        try
        {
            if ((modifiers & ModControl) != 0 &&
                ((GetAsyncKeyState(VkControl) & 0x8000) != 0)) held.Add("Ctrl");
            if ((modifiers & ModAlt) != 0 &&
                ((GetAsyncKeyState(VkMenu) & 0x8000) != 0)) held.Add("Alt");
            if ((modifiers & ModShift) != 0 &&
                ((GetAsyncKeyState(VkShift) & 0x8000) != 0)) held.Add("Shift");
            if ((modifiers & ModWin) != 0 &&
                (((GetAsyncKeyState(VkLWin) & 0x8000) != 0) ||
                 ((GetAsyncKeyState(VkRWin) & 0x8000) != 0))) held.Add("Win");
        }
        catch { return null; }

        return held.Count == 0 ? null : string.Join("+", held);
    }

    /// <summary>注销全部热键并移除消息钩子。可重复调用。</summary>
    public void Dispose()
    {
        List<Registration> registrations;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            registrations = new List<Registration>(_registrations.Values);
            _registrations.Clear();
            _nativeIds.Clear();
        }

        foreach (var registration in registrations)
        {
            try { UnregisterHotKey(_hwnd, registration.NativeId); }
            catch (Exception ex) { AppLog.Warn($"注销热键 {registration.Id} 失败: {ex.Message}"); }
        }

        try { _source?.RemoveHook(WndProc); }
        catch (Exception ex) { AppLog.Warn("移除热键消息钩子失败: " + ex.Message); }
    }

    // ===================== 消息钩子 =====================

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmHotkey) return IntPtr.Zero;

        string? id;
        lock (_sync)
        {
            _nativeIds.TryGetValue(wParam.ToInt32(), out id);
        }

        if (id == null) return IntPtr.Zero;

        handled = true;

        // 自检期间：只置位"收到了"，**不**触发业务回调。
        // 否则启动自检会真的去切换一次自动驾驶 —— 用户什么都没按，船却自己开起来了。
        if (_selfTestExpectingId != null &&
            string.Equals(_selfTestExpectingId, id, StringComparison.OrdinalIgnoreCase))
        {
            try { _selfTestDone?.TrySetResult(true); } catch { }
            return IntPtr.Zero;
        }

        try
        {
            HotkeyPressed?.Invoke(id);
        }
        catch (Exception ex)
        {
            // 订阅者的异常绝不能冒泡进 Win32 消息循环，否则整个程序可能崩掉。
            AppLog.Warn($"热键 {id} 的处理逻辑异常: {ex.Message}");
        }

        return IntPtr.Zero;
    }

    // ===================== 参数校验 / 错误说明 =====================

    /// <summary>返回 null 表示合法；否则返回以「参数非法：」开头的说明。</summary>
    private static string? Validate(uint modifiers, uint vk)
    {
        if ((modifiers & ~AllModifiers) != 0)
            return $"参数非法：修饰键 0x{modifiers:X} 含未知标志位（只允许 Ctrl/Alt/Shift/Win/NoRepeat）。";

        if ((modifiers & (ModAlt | ModControl | ModShift | ModWin)) == 0)
            return "参数非法：必须至少带一个修饰键（Ctrl / Alt / Shift / Win），不支持注册单个裸键。";

        if (vk == 0 || vk > 0xFE)
            return $"参数非法：虚拟键码 0x{vk:X} 超出范围（RegisterHotKey 只接受 1~254）。";

        return null;
    }

    private int AllocateNativeId()
    {
        // 0x2000~0xBFFF 是应用可自由使用的区间；极端情况下回绕，跳过占用的 id。
        while (_nativeIds.ContainsKey(_nextNativeId))
        {
            _nextNativeId++;
            if (_nextNativeId > LastNativeId) _nextNativeId = FirstNativeId;
        }

        var id = _nextNativeId++;
        if (_nextNativeId > LastNativeId) _nextNativeId = FirstNativeId;
        return id;
    }

    private static string DescribeFailure(int errorCode, uint modifiers, uint vk)
    {
        var combo = Format(modifiers, vk);

        switch (errorCode)
        {
            case ErrorHotkeyAlreadyRegistered:
                return $"已被占用：{combo} 已经由其他窗口或程序注册" +
                       $"（Win32 {errorCode} ERROR_HOTKEY_ALREADY_REGISTERED）。" +
                       "请换一个组合，或先关闭占用它的程序。";

            case ErrorInvalidParameter:
                return $"参数非法：RegisterHotKey 认为 {combo} 不合法" +
                       $"（Win32 {errorCode} ERROR_INVALID_PARAMETER）。";

            case ErrorAccessDenied:
                return $"注册被拒绝：{combo} 因权限不足无法注册" +
                       $"（Win32 {errorCode} ERROR_ACCESS_DENIED）。目标窗口可能属于更高权限进程。";

            case 0:
                return $"注册失败：{combo} 未注册成功，但系统没有返回具体错误码。";

            default:
                return $"注册失败：{combo} 注册时返回 Win32 {errorCode}" +
                       $"（{new Win32Exception(errorCode).Message}）。";
        }
    }

    // ===================== 友好显示 =====================

    /// <summary>把修饰键 + 虚拟键码格式化成 <c>Ctrl+Alt+F9</c> 这样的文本。</summary>
    public static string Format(uint modifiers, uint vk)
    {
        var parts = new List<string>(5);

        if ((modifiers & ModControl) != 0) parts.Add("Ctrl");
        if ((modifiers & ModAlt) != 0) parts.Add("Alt");
        if ((modifiers & ModShift) != 0) parts.Add("Shift");
        if ((modifiers & ModWin) != 0) parts.Add("Win");

        parts.Add(KeyName(vk));
        return string.Join("+", parts);
    }

    private static string KeyName(uint vk)
    {
        // 字母 / 数字
        if (vk is >= 0x41 and <= 0x5A) return ((char)vk).ToString();
        if (vk is >= 0x30 and <= 0x39) return ((char)vk).ToString();

        // F1~F24
        if (vk is >= 0x70 and <= 0x87) return "F" + (vk - 0x6F);

        // 小键盘数字
        if (vk is >= 0x60 and <= 0x69) return "Num" + (vk - 0x60);

        return vk switch
        {
            0x08 => "Backspace",
            0x09 => "Tab",
            0x0D => "Enter",
            0x13 => "Pause",
            0x14 => "CapsLock",
            0x1B => "Esc",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2C => "PrintScreen",
            0x2D => "Insert",
            0x2E => "Delete",
            0x6A => "Num*",
            0x6B => "Num+",
            0x6D => "Num-",
            0x6E => "Num.",
            0x6F => "Num/",
            0x90 => "NumLock",
            0x91 => "ScrollLock",
            0xBA => ";",
            0xBB => "=",
            0xBC => ",",
            0xBD => "-",
            0xBE => ".",
            0xBF => "/",
            0xC0 => "`",
            0xDB => "[",
            0xDC => "\\",
            0xDD => "]",
            0xDE => "'",
            _ => $"VK_0x{vk:X2}"
        };
    }
}
