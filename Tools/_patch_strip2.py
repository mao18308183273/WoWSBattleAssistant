# -*- coding: utf-8 -*-
"""修 StripToolCalls：裸数组 [{"name":...}] 也要剥掉（截图实测模型两种都会输出）。"""
import io

P = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant\Views\ShellWindow.xaml.cs'
s = io.open(P, encoding='utf-8-sig', newline='').read()

anchor = '"\\\\{\\\\s*\\"toolCalls\\"[\\\\s\\\\S]*?\\\\}\\\\s*\\\\}?", "");'
add = anchor + '''
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned,
            "\\\\s*\\\\[\\\\s*\\\\{\\\\s*\\"name\\"[\\\\s\\\\S]*?\\\\]\\\\s*", " ");
        cleaned = System.Text.RegularExpressions.Regex.Replace(cleaned,
            "\\\\s*\\\\[\\\\s*\\\\{[^\\\\]]{0,200}\\\\]\\\\s*", " ");'''

if '"name\\"' in s and '裸数组' in s:
    print('already')
elif anchor in s:
    s = s.replace(anchor, add, 1)
    io.open(P, 'w', encoding='utf-8-sig', newline='').write(s)
    print('patched')
else:
    print('anchor missing')
