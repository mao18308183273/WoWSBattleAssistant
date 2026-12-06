#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
replay_dump_packets.py —— 回放包类型标定工具。

【为什么需要它】
回放里本来包含**完整**的战场记录（逐 tick 船位、开火、命中、烟雾、消耗品、击沉…），
但项目目前只标定了 5 种包类型：
    0x0a Position / 0x2b PlayerPosition / 0x08 EntityMethod
    0x28 Map / 0x27 Map(旧) / 0x2c MinimapVision
其余类型一律丢弃 —— 也就是说「谁在什么时候用什么弹打了谁、多少伤害」
这些**本来能拿到**的数据现在拿不到。

【这个工具做什么】
把一局回放里的**所有**包类型统计出来，并对未知类型 dump 出：
    · 出现次数、时间分布（首末出现）
    · 包体长度分布
    · 若干样本的十六进制 + 可解释性尝试（float 三元组 / 小整数 / pickle / 字符串）

用法：
    python replay_dump_packets.py                      # 自动找最新一局
    python replay_dump_packets.py --replay X.wowsreplay
    python replay_dump_packets.py --heavy 8            # 每种类型多 dump 几帧
    python replay_dump_packets.py --only 0x0b,0x0c     # 只看指定类型

输出：
    Tools\\_packet_dump\\<回放名>_packets.txt   完整统计与样本
    Tools\\_packet_dump\\<回放名>_packets.json  结构化结果（便于后续写解析器）

【怎么用它标定类型】
1. 先跑一遍，看哪些类型「数量多、且集中在交火时段」→ 大概率是开火/命中包
2. 用 --only 只 dump 那几种，看包体长度是否固定、是否含船 id + 数值
3. 和 `stats_parsed.json` / 回放里的缎带事件对时间轴，确认语义
4. 确认后把常量加进 replay_live.py，并在这里补一行注释说明依据

注：本脚本**只读**回放文件，不碰游戏进程。
"""
import argparse
import glob
import json
import math
import os
import struct
import sys
import time
from collections import Counter, defaultdict

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

import replay_live as rl                      # 复用已验证的流式解密/解包
from replay_spawn_scan import (               # noqa: E402
    PACKET_POSITION, PACKET_PLAYER_POSITION, PACKET_ENTITY_METHOD,
    PACKET_MAP, PACKET_MAP_OLD,
)

try:
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
except Exception:
    pass

DEFAULT_REPLAY_DIR = r'J:\Games\World_of_Warships_CN360\replays'
OUT_DIR = os.path.join(HERE, '_packet_dump')

# 已标定的类型（用来区分"已知"与"未知"）
KNOWN = {
    PACKET_POSITION: 'PositionEvent（船位）',
    PACKET_PLAYER_POSITION: 'PlayerPosition',
    PACKET_ENTITY_METHOD: 'EntityMethod（名单/pickle）',
    PACKET_MAP: 'Map（12.6+）',
    PACKET_MAP_OLD: 'Map（旧版）',
    0x2c: 'MinimapVisionEvent（可见性/自舰）',
    0x16: 'Version',
}

# 待标定时的猜测表：只用于给输出加一句提示，不参与解析
GUESS = {
    0x0b: '疑似 Position 变体 / 航向速度',
    0x0c: '疑似 瞄准/炮塔状态',
    0x1b: '疑似 血量变化',
    0x20: '疑似 开火事件（ShotEvents）',
    0x21: '疑似 炮弹飞行（Projectile）',
    0x22: '疑似 命中（HitLocation）',
    0x31: '疑似 烟雾（Smoke）',
    0x32: '疑似 消耗品（ConsumableUsage）',
    0x35: '疑似 击沉（ShipKill）',
}


# ---------------------------------------------------------------- 包体可解释性尝试

def try_floats(body, limit=6):
    """把包体按 float32 解读，返回"看起来像坐标/速度"的连续三元组。"""
    out = []
    n = len(body) // 4
    vals = []
    for i in range(min(n, 64)):
        v = struct.unpack_from('<f', body, i * 4)[0]
        vals.append(v)
    # 找连续的、量级合理的三元组（地图坐标几千~几万，速度 0~40）
    for i in range(0, len(vals) - 2):
        a, b, c = vals[i], vals[i + 1], vals[i + 2]
        if all(_plausible(x) for x in (a, b, c)):
            out.append((i * 4, [round(a, 2), round(b, 2), round(c, 2)]))
            if len(out) >= limit:
                break
    return out


def _plausible(v):
    if math.isnan(v) or math.isinf(v):
        return False
    return abs(v) < 1e6 and abs(v) > 1e-3


def try_ints(body, limit=8):
    """按 int32 解读前若干项（很多包是 船id + 数值）。"""
    out = []
    n = min(len(body) // 4, limit)
    for i in range(n):
        out.append(struct.unpack_from('<i', body, i * 4)[0])
    return out


def try_pickle(body):
    """尝试当 Python2 pickle 解读（EntityMethod 那类包）。"""
    try:
        from replay_spawn_scan import _try_unpickle
        objs = _try_unpickle(body)
        if objs:
            return '%d 个对象, 首类型=%s' % (len(objs), type(objs[0]).__name__)
    except Exception:
        pass
    return None


def try_ascii(body, minlen=4):
    """抽出可打印 ASCII 片段（船名/内部名）。"""
    out = []
    cur = []
    for byte in body:
        ch = chr(byte)
        if 32 <= byte < 127:
            cur.append(ch)
        else:
            if len(cur) >= minlen:
                out.append(''.join(cur))
            cur = []
    if len(cur) >= minlen:
        out.append(''.join(cur))
    return out[:6]


def describe_sample(ptype, ptime, body):
    """给一帧包生成可读描述。"""
    parts = ['t=%.2fs' % ptime, 'len=%d' % len(body), 'hex=' + body[:32].hex()]

    fl = try_floats(body)
    if fl:
        parts.append('floats=' + ', '.join('@%d%s' % (off, v) for off, v in fl[:3]))

    ints = try_ints(body)
    if ints:
        parts.append('ints=' + ','.join(str(x) for x in ints[:6]))

    pk = try_pickle(body)
    if pk:
        parts.append('pickle=' + pk)

    asc = try_ascii(body)
    if asc:
        parts.append('ascii=' + '|'.join(asc))

    return '  '.join(parts)


# ---------------------------------------------------------------- 主流程

def pick_latest():
    files = [f for f in glob.glob(os.path.join(DEFAULT_REPLAY_DIR, '*.wowsreplay'))
             if 'temp' not in os.path.basename(f).lower()]
    if not files:
        return None
    files.sort(key=os.path.getmtime, reverse=True)
    return files[0]


def analyse(path, heavy=4, only=None):
    t0 = time.time()
    st = rl.ReplayStream()
    with open(path, 'rb') as f:
        while True:
            chunk = f.read(1 << 20)
            if not chunk:
                break
            st.feed(chunk)
    elapsed = time.time() - t0

    print('[*] %s' % os.path.basename(path))
    print('    解密+解包耗时 %.1fs，包数 %d，解压字节 %d' % (elapsed, len(st.packets), st.plain_bytes))
    if st.error:
        print('    [!] 解析错误: %s' % st.error)
    h = st.header or {}
    print('    地图: %s  模式: %s  剧本: %s' %
          (h.get('mapDisplayName'), h.get('matchGroup'), h.get('scenario')))
    print()

    counts = Counter()
    first_t = {}
    last_t = {}
    sizes = defaultdict(Counter)
    samples = defaultdict(list)
    bodies = defaultdict(list)

    for ptype, ptime, body in st.packets:
        if only and ptype not in only:
            continue
        counts[ptype] += 1
        if ptype not in first_t:
            first_t[ptype] = ptime
        last_t[ptype] = ptime
        # 长度分布只保留前 8 种高频长度，防止噪声
        if len(sizes[ptype]) < 8 or len(body) in sizes[ptype]:
            sizes[ptype][len(body)] += 1
        if len(samples[ptype]) < heavy:
            samples[ptype].append((ptime, body))
        # 留一点包体给后续离线分析（每类最多 40 帧）
        if len(bodies[ptype]) < 40:
            bodies[ptype].append((ptime, body.hex()))

    print('%-8s %-28s %8s  %-18s %s' % ('类型', '含义', '数量', '时间范围', '常见长度'))
    print('-' * 108)
    for ptype, cnt in counts.most_common():
        tag = KNOWN.get(ptype, '未知' + ('（' + GUESS[ptype] + '）' if ptype in GUESS else ''))
        rng = '%.1f~%.1fs' % (first_t[ptype], last_t[ptype])
        lens = ','.join('%d×%d' % (l, c) for l, c in sizes[ptype].most_common(3))
        print('0x%02x     %-28s %8d  %-18s %s' % (ptype, tag, cnt, rng, lens))

    print()
    print('=== 未知类型样本 ===')
    for ptype, cnt in counts.most_common():
        if ptype in KNOWN:
            continue
        print()
        print('[0x%02x] %d 个包  %s' % (ptype, cnt, GUESS.get(ptype, '')))
        for ptime, body in samples[ptype]:
            print('   ' + describe_sample(ptype, ptime, body))

    # 落盘
    os.makedirs(OUT_DIR, exist_ok=True)
    base = os.path.splitext(os.path.basename(path))[0]
    txt_path = os.path.join(OUT_DIR, base + '_packets.txt')
    json_path = os.path.join(OUT_DIR, base + '_packets.json')

    with open(txt_path, 'w', encoding='utf-8') as f:
        f.write('回放: %s\n' % path)
        f.write('地图: %s  模式: %s  剧本: %s\n\n' %
                (h.get('mapDisplayName'), h.get('matchGroup'), h.get('scenario')))
        f.write('%-8s %-28s %8s  %-18s %s\n' % ('类型', '含义', '数量', '时间范围', '常见长度'))
        for ptype, cnt in counts.most_common():
            tag = KNOWN.get(ptype, '未知' + ('（' + GUESS[ptype] + '）' if ptype in GUESS else ''))
            rng = '%.1f~%.1fs' % (first_t[ptype], last_t[ptype])
            lens = ','.join('%d×%d' % (l, c) for l, c in sizes[ptype].most_common(5))
            f.write('0x%02x     %-28s %8d  %-18s %s\n' % (ptype, tag, cnt, rng, lens))
        f.write('\n=== 未知类型样本 ===\n')
        for ptype, cnt in counts.most_common():
            if ptype in KNOWN:
                continue
            f.write('\n[0x%02x] %d 个包  %s\n' % (ptype, cnt, GUESS.get(ptype, '')))
            for ptime, body in samples[ptype]:
                f.write('   ' + describe_sample(ptype, ptime, body) + '\n')

    with open(json_path, 'w', encoding='utf-8') as f:
        json.dump({
            'replay': path,
            'header': {k: h.get(k) for k in
                       ('mapDisplayName', 'matchGroup', 'scenario', 'duration',
                        'playersPerTeam', 'clientVersionFromExe')},
            'packets': {
                '0x%02x' % ptype: {
                    'count': counts[ptype],
                    'firstT': round(first_t[ptype], 2),
                    'lastT': round(last_t[ptype], 2),
                    'sizes': dict(sizes[ptype].most_common(8)),
                    'known': ptype in KNOWN,
                    'knownAs': KNOWN.get(ptype),
                    'guess': GUESS.get(ptype),
                    'samples': [{'t': round(t, 2), 'hex': b.hex()} for t, b in bodies[ptype]],
                }
                for ptype in counts
            },
        }, f, ensure_ascii=False, indent=1)

    print()
    print('已写出:')
    print('  ' + txt_path)
    print('  ' + json_path)
    print()
    print('下一步：对疑似的开火/命中类型用 --only 0xNN 单独 dump，')
    print('        再和 stats_parsed.json 的缎带/伤害时间轴对照，确定语义后写进 replay_live.py。')
    return 0


def main(argv):
    ap = argparse.ArgumentParser()
    ap.add_argument('--replay', help='指定回放文件')
    ap.add_argument('--heavy', type=int, default=4, help='每种类型 dump 几帧样本')
    ap.add_argument('--only', help='只分析这些类型，如 0x0b,0x0c')
    a = ap.parse_args()

    only = None
    if a.only:
        only = set()
        for s in a.only.split(','):
            s = s.strip()
            if s:
                only.add(int(s, 16) if s.lower().startswith('0x') else int(s, 16))

    path = a.replay or pick_latest()
    if not path or not os.path.isfile(path):
        print('[×] 找不到回放文件。用 --replay 指定，或把回放放到 %s' % DEFAULT_REPLAY_DIR)
        return 2
    return analyse(path, heavy=max(1, a.heavy), only=only)


if __name__ == '__main__':
    sys.exit(main(sys.argv))
