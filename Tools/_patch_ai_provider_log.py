# -*- coding: utf-8 -*-
"""一次性补丁：在 ShellWindow.Start() 里加"AI 通道自检"日志。"""
import io

P = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant\Views\ShellWindow.xaml.cs'
s = io.open(P, encoding='utf-8-sig', newline='').read()

anchor = '        // 3b) 地形掩码自检：跨山判定依赖它，缺了要立刻在日志里说清楚（别静默降级）'
add = '''        // 3a) AI 通道自检：把"到底在用哪个 provider、有没有 key"写进日志
        //     —— 用户踩过"改了设置没生效，其实还在走网页通道"的坑。
        try
        {
            var prov = _settings.AiProvider;
            string keyState = prov switch
            {
                Models.AiProvider.DeepSeekApi => string.IsNullOrWhiteSpace(_settings.DeepSeekApiKey) ? "缺少 API Key" : "Key 已填",
                Models.AiProvider.CustomOpenAi => string.IsNullOrWhiteSpace(_settings.CustomApiKey) ? "缺少 API Key" : "Key 已填",
                Models.AiProvider.DeepSeek => string.IsNullOrWhiteSpace(_settings.DeepSeekToken) ? "缺少 Token" : "Token 已填",
                _ => string.IsNullOrWhiteSpace(_settings.GlmApiKey) ? "缺少 Key" : "Key 已填",
            };
            string model = prov switch
            {
                Models.AiProvider.DeepSeekApi => _settings.DeepSeekApiModel,
                Models.AiProvider.CustomOpenAi => _settings.CustomModel,
                _ => "",
            };
            AppendRunLog($"AI 通道：{prov}{(string.IsNullOrWhiteSpace(model) ? "" : " / " + model)}（{keyState}）");
        }
        catch { }

'''

if add.strip() in s:
    print('already patched')
else:
    assert anchor in s, 'anchor missing'
    s = s.replace(anchor, add + anchor, 1)
    io.open(P, 'w', encoding='utf-8-sig', newline='').write(s)
    print('patched')
