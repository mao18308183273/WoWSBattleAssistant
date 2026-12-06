# -*- coding: utf-8 -*-
"""把死代码（MainWindow / AimPanel / 旧 SettingsWindow）从编译中移除。"""
import io
import re

P = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant\WoWSBattleAssistant.csproj'
s = io.open(P, encoding='utf-8-sig', newline='').read()

if 'MainWindow.xaml.cs' in s:
    print('already patched')
else:
    block = (
        '  <ItemGroup>\r\n'
        '    <Page Remove="MainWindow.xaml" />\r\n'
        '    <Compile Remove="MainWindow.xaml.cs" />\r\n'
        '    <Compile Remove="AimPanel.cs" />\r\n'
        '    <Page Remove="Views\\SettingsWindow.xaml" />\r\n'
        '    <Compile Remove="Views\\SettingsWindow.xaml.cs" />\r\n'
        '  </ItemGroup>\r\n\r\n'
    )
    # 在包含 coord_scale.py 的那个 ItemGroup 之前插入
    m = re.search(r'[ \t]*<ItemGroup>\s*\r?\n[ \t]*<None Include="Tools\\\\coord_scale\.py"', s)
    if not m:
        # 退路：插到 </Project> 前
        idx = s.rfind('</Project>')
        s = s[:idx] + block + s[idx:]
        print('fallback insert')
    else:
        s = s[:m.start()] + block + s[m.start():]
        print('inserted before coord_scale ItemGroup')
    io.open(P, 'w', encoding='utf-8-sig', newline='').write(s)
