# -*- coding: utf-8 -*-
"""Windows 11 圆角：给无边框窗口（ShellWindow/ChatPanel）套 DWM 圆角。"""
import io

ROOT = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant'

HELPER = '''

/// <summary>
/// Windows 11 圆角：无边框窗口（WindowStyle=None）默认仍是直角，
/// 需要通过 DWMWCA 设置窗口角偏好（Windows 11 专有，Win10 上调用无效，安全）。
/// 值 2 = ROUND（系统圆角），33 = ROUNDSMALL（小圆角）。
/// </summary>
internal static class Win11Corners
{
    private const int DWMWCA_WINDOW_CORNER_PREFERENCE = 33;

    [System.Runtime.InteropServices.DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(
        IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>给窗口套系统圆角。窗口句柄就绪后调用一次即可。</summary>
    public static void Apply(IntPtr hwnd, bool small = false)
    {
        try
        {
            int pref = small ? 3 : 2;   // 3=ROUNDSMALL, 2=ROUND
            _ = DwmSetWindowAttribute(hwnd, DWMWCA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int));
        }
        catch { }
    }
}
'''

# 1) 把 helper 写进 ThemeManager.cs（一个通用的静态类文件，安全位置）
p = ROOT + r'\Services\Win11Corners.cs'
io.open(p, 'w', encoding='utf-8-sig', newline='').write(
    'using System;\n\nnamespace WoWSBattleAssistant.Services;\n' + HELPER)
print('helper written')

# 2) ShellWindow：SourceInitialized/Loaded 时套圆角
p = ROOT + r'\Views\ShellWindow.xaml.cs'
s = io.open(p, encoding='utf-8-sig', newline='').read()
if 'Win11Corners' not in s:
    anchor = '        InitializeComponent();\n        Current = this;'
    add = '''        InitializeComponent();
        Current = this;
        // Windows 11 系统圆角（直角太扎眼，用户明确指出）
        SourceInitialized += (_, _) => Services.Win11Corners.Apply(new System.Windows.Interop.WindowInteropHelper(this).Handle);'''
    assert anchor in s, 'anchor missing'
    s = s.replace(anchor, add, 1)
    io.open(p, 'w', encoding='utf-8-sig', newline='').write(s)
    print('ShellWindow ok')
else:
    print('ShellWindow exists')

# 3) ChatPanelWindow 同样
p = ROOT + r'\Views\ChatPanelWindow.xaml.cs'
s = io.open(p, encoding='utf-8-sig', newline='').read()
if 'Win11Corners' not in s:
    anchor = '        InitializeComponent();\n        SourceInitialized += (_, _) => ApplyToolWindowStyle();'
    add = '''        InitializeComponent();
        SourceInitialized += (_, _) => { ApplyToolWindowStyle(); Services.Win11Corners.Apply(new System.Windows.Interop.WindowInteropHelper(this).Handle); };'''
    assert anchor in s, 'anchor missing 2'
    s = s.replace(anchor, add, 1)
    io.open(p, 'w', encoding='utf-8-sig', newline='').write(s)
    print('ChatPanel ok')
else:
    print('ChatPanel exists')
