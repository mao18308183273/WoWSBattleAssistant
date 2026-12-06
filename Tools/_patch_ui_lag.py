# -*- coding: utf-8 -*-
"""UI 卡顿修复：设置页诊断加缓存；排障页刷新改后台。"""
import io, re

ROOT = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant'

p = ROOT + r'\Views\Pages\SettingsPage.xaml.cs'
s = io.open(p, encoding='utf-8-sig', newline='').read()
if 'diagCacheAt' not in s:
    old = '    private void UpdateDiagnostics()\n    {'
    new = ('    private static DateTime _diagCacheAt = DateTime.MinValue;\n'
           '    private static string _diagCacheKey = "";\n\n'
           '    private void UpdateDiagnostics()\n'
           '    {\n'
           '        // 目录扫描 + 模组检测是秒级操作，来回切标签页时不该反复跑\n'
           '        string key = (TxtGamePath?.Text ?? "") + "|" + (TxtSherpaModelPath?.Text ?? "");\n'
           '        var now = DateTime.Now;\n'
           '        if (key == _diagCacheKey && (now - _diagCacheAt).TotalSeconds < 20) return;\n'
           '        _diagCacheKey = key;\n'
           '        _diagCacheAt = now;\n'
           '        UpdateDiagnosticsCore();\n'
           '    }\n\n'
           '    private void UpdateDiagnosticsCore()\n'
           '    {')
    assert old in s, 'settings anchor missing'
    s = s.replace(old, new, 1)
    io.open(p, 'w', encoding='utf-8-sig', newline='').write(s)
    print('SettingsPage cached')
else:
    print('SettingsPage already')

p = ROOT + r'\Views\ShellWindow.xaml.cs'
s = io.open(p, encoding='utf-8-sig', newline='').read()
if 'RefreshTroubleshootPageAsync' not in s:
    m = re.search(r'( *)private void RefreshTroubleshootPage\(\)\s*\n\1\{', s)
    if not m:
        print('troubleshoot anchor missing')
    else:
        ind = m.group(1)
        i = m.end() - 1
        depth = 0
        j = i
        while j < len(s):
            if s[j] == '{': depth += 1
            elif s[j] == '}':
                depth -= 1
                if depth == 0: break
            j += 1
        body = s[i:j+1]
        inner = body.replace('\n', '\n' + ind + '    ')
        newm = (ind + 'private void RefreshTroubleshootPage()\n' + ind + '{\n'
                + ind + '    _ = RefreshTroubleshootPageAsync();\n' + ind + '}\n\n'
                + ind + 'private async System.Threading.Tasks.Task RefreshTroubleshootPageAsync()\n' + ind + '{\n'
                + ind + '    try\n' + ind + '    {\n'
                + ind + '        await System.Threading.Tasks.Task.Run(() =>\n' + ind + '        {\n'
                + inner + '\n' + ind + '        });\n'
                + ind + '    }\n'
                + ind + '    catch (Exception ex) { AppLog.Warn("刷新排障页失败: " + ex.Message); }\n' + ind + '}')
        s = s[:m.start()] + newm + s[j+1:]
        io.open(p, 'w', encoding='utf-8-sig', newline='').write(s)
        print('troubleshoot async')
else:
    print('troubleshoot already')
