# -*- coding: utf-8 -*-
"""给 VoiceSpeaker 的 Speak/SpeakAck 打上播报开始时间（看门狗用）。"""
import io

P = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant\Services\VoiceSpeaker.cs'
s = io.open(P, encoding='utf-8-sig', newline='').read()

if s.count('_speakStartedUtc = DateTime.UtcNow;') >= 2:
    print('already patched')
else:
    a = '                Synth.SpeakAsyncCancelAll();\n                _speaking = true;'
    b = '                Synth.SpeakAsyncCancelAll();\n                _speaking = true;\n                _speakStartedUtc = DateTime.UtcNow;'
    if a in s:
        s = s.replace(a, b, 1)
        print('speak patched')
    else:
        print('speak anchor missing')

    c = '                _speaking = true;\n                Synth.SpeakAsync("在");'
    d = '                _speaking = true;\n                _speakStartedUtc = DateTime.UtcNow;\n                Synth.SpeakAsync("在");'
    if c in s:
        s = s.replace(c, d, 1)
        print('ack patched')
    else:
        print('ack anchor missing')

    io.open(P, 'w', encoding='utf-8-sig', newline='').write(s)

print('count =', s.count('_speakStartedUtc'))
