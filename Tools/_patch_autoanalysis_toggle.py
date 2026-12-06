# -*- coding: utf-8 -*-
"""插件管理页加「关闭 AI 自动分析」开关 + AppSettings + 门禁。"""
import io

ROOT = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant'

# 1) AppSettings：加 EnableAutoAnalysis
p = ROOT + r'\Models\AppSettings.cs'
s = io.open(p, encoding='utf-8-sig', newline='').read()
if 'EnableAutoAnalysis' not in s:
    anchor = '    public bool EnableLiveBubble { get; set; } = true;'
    add = anchor + '''

    /// <summary>
    /// 是否允许「AI 自动分析」（开局/对局变化时自动调用 AI）。
    /// 关掉后只有手动点「立即分析」才会调 AI —— 省额度、省弹窗。
    /// </summary>
    public bool EnableAutoAnalysis { get; set; } = true;'''
    assert anchor in s
    s = s.replace(anchor, add, 1)
    io.open(p, 'w', encoding='utf-8-sig', newline='').write(s)
    print('AppSettings ok')
else:
    print('AppSettings exists')

# 2) 插件页：在列表顶部插入开关
p = ROOT + r'\Views\ShellWindow.xaml.cs'
s = io.open(p, encoding='utf-8-sig', newline='').read()
if 'ChkAutoAnalysis' not in s:
    anchor = '        PluginList.Children.Clear();'
    add = anchor + '''

        // 「AI 自动分析」开关（插件管理页顶部）：关掉后只手动分析，不自动调 AI
        var chkAuto = new CheckBox
        {
            Content = "AI 自动分析（开局/局势变化时自动调用 AI；关掉后仅手动「立即分析」）",
            Foreground = new SolidColorBrush(Color.FromRgb(0xD6, 0xDD, 0xEA)),
            FontSize = 12.5,
            Margin = new Thickness(4, 0, 4, 10),
            IsChecked = _settings.EnableAutoAnalysis,
        };
        chkAuto.Checked += (_, _) => { _settings.EnableAutoAnalysis = true; SettingsStore.Save(_settings); };
        chkAuto.Unchecked += (_, _) => { _settings.EnableAutoAnalysis = false; SettingsStore.Save(_settings); };
        PluginList.Children.Add(chkAuto);'''
    assert anchor in s
    s = s.replace(anchor, add, 1)

    # 3) 门禁：PumpPendingAutoAnalysis / RunAutoAnalysisAsync 入口
    gate_anchor = '    private bool _pendingAutoAnalysis;'
    assert gate_anchor in s
    s = s.replace(gate_anchor, '''    private bool _pendingAutoAnalysis;

    /// <summary>AI 自动分析是否被用户关掉（插件管理页可开关）。</summary>
    private bool AutoAnalysisDisabled => _settings.EnableAutoAnalysis == false;''', 1)
    io.open(p, 'w', encoding='utf-8-sig', newline='').write(s)
    print('ShellWindow ok')
else:
    print('ShellWindow exists')
