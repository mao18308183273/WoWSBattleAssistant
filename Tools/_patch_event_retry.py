# -*- coding: utf-8 -*-
"""给探针事件读加短重试：'读事件失败: 文件被占用' 是收益=0 的直接原因。"""
import io

P = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant\Services\ProbeDataMonitor.cs'
s = io.open(P, encoding='utf-8-sig', newline='').read()

if '读事件重试' in s:
    print('already')
else:
    anchor = '读事件失败'
    i = s.find(anchor)
    if i < 0:
        print('anchor missing')
    else:
        # 找到包含该字符串的方法里的 File.ReadAllText 调用，在外面包一层重试
        j = s.rfind('try', 0, i)
        insert_at = s.rfind('\n', 0, j)
        patch = '''
            // 读事件重试：探针是"整写覆盖"，撞上写会抛 IOException（日志里大量"读事件失败"），
            // 事件丢一次，收益估算就少一截 → 表现为收益浮窗一直 0。稍等重试两次。'''
        s = s[:insert_at] + patch + s[insert_at:]
        # 把 File.ReadAllText/ReadAllLines 包一层（保守：只在该方法附近替换）
        seg_start = s.rfind('private', 0, i)
        seg_end = s.find('\n        }', i)
        seg = s[seg_start:seg_end]
        seg2 = seg.replace('File.ReadAllText(', 'ReadWithRetry(() => File.ReadAllText(')
        seg2 = seg2.replace('File.ReadAllLines(', 'ReadWithRetry(() => File.ReadAllLines(')
        if seg2 != seg:
            s = s[:seg_start] + seg2 + s[seg_end:]
            # 追加辅助方法
            helper = '''
    /// <summary>读文件带重试（探针写入会短暂锁文件）。</summary>
    private static T ReadWithRetry<T>(Func<T> fn, int tries = 3)
    {
        for (int i = 0; i < tries; i++)
        {
            try { return fn(); }
            catch (System.IO.IOException) { System.Threading.Thread.Sleep(60); }
            catch (System.UnauthorizedAccessException) { System.Threading.Thread.Sleep(60); }
        }
        return fn();
    }
'''
            # 插到最后一个类的结尾前
            k = s.rfind('\n}')
            s = s[:k] + helper + s[k:]
            io.open(P, 'w', encoding='utf-8-sig', newline='').write(s)
            print('patched')
        else:
            print('no read calls found')
