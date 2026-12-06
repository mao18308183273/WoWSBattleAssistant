#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
live_view.py —— 实时看板：把 WowsBAProbe 抓到的数据用表格显示出来。

【它显示什么】
  · 阵营 / 玩家名 / 舰名 / 等级
  · 当前血量（getPlayerInfo.shipGameData.health —— 真实值，不是上限）
  · 是否被点亮（isShipVisible）
  · 朝向 yaw
  · 世界坐标（米）—— 由 mapPosition 经**本局现场标定**换算
  · 距我距离

【如何标定】
  读 shell_<tag>.json 里"开火方 mapPosition ↔ 炮口世界坐标"的点对，
  用最小二乘解出 world = a*map + b，缓存到本局结束。
  标定样本不足时先显示归一化坐标，等开火几次再自动切换成米。

【用法】
    python live_view.py             # 默认每 2 秒刷新
    python live_view.py --once      # 只打印一次
    python live_view.py --interval 1
    python live_view.py --dir <探针目录>

按 Ctrl+C 退出。只读文件，不碰游戏进程。
"""
import argparse
import glob
import io
import json
import math
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import calib_shell

try:
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
except Exception:
    pass

DEFAULT_DIR = calib_shell.DEFAULT_DIR
K_METERS = calib_shell.K_METERS


def load(path):
    try:
        with io.open(path, encoding='utf-8') as f:
            return json.load(f)
    except Exception:
        return None


def newest(dirpath, pattern):
    fs = glob.glob(os.path.join(dirpath, pattern))
    if not fs:
        return None
    return max(fs, key=os.path.getmtime)


def battle_tag_of(path):
    """p205400_t45_players.json → 205400"""
    b = os.path.basename(path)
    if not b.startswith('p'):
        return None
    return b[1:].split('_')[0]


def positions_of(pos_json):
    """{vehicleId: (mapX, mapY)}，来自 vehicle/vehicleInfo/minimapMarker。"""
    out = {}
    if not pos_json:
        return out
    found = pos_json if isinstance(pos_json, dict) else {}
    # probe_positions 的结构：{集合名: {count, rows:[...]}}
    for coll in ('vehicle', 'vehicleInfo', 'minimapMarker'):
        e = found.get(coll) or {}
        for r in e.get('rows') or []:
            mp = r.get('mapPosition')
            if not mp:
                continue
            vid = r.get('ownerId') or r.get('id')
            if vid is None:
                continue
            try:
                out[int(vid)] = (mp['x'], mp['y'])
            except Exception:
                pass
    return out


def calibrate(dirpath, tag):
    """用 shell_<tag>.json 解出 a/b/c/d；样本不足返回 None。"""
    p = os.path.join(dirpath, 'shell_%s.json' % tag)
    if not os.path.isfile(p):
        return None
    d = load(p)
    if not d:
        return None
    pairs = calib_shell.collect(d.get('rows') or [])
    if len(pairs) < 3:
        return None
    fx = calib_shell.lsq([q[0] for q in pairs], [q[2] for q in pairs])
    fz = calib_shell.lsq([q[1] for q in pairs], [q[3] for q in pairs])
    if not fx or not fz:
        return None
    # 残差太大说明数据脏，宁可不标
    if fx[2] > 120 or fz[2] > 120:
        return None
    return {'a': fx[0], 'b': fx[1], 'c': fz[0], 'd': fz[1],
            'rx': fx[2], 'rz': fz[2], 'n': len(pairs)}


def render(dirpath, cal_cache):
    tag = None
    pf = newest(dirpath, 'p*_players.json')
    if pf:
        tag = battle_tag_of(pf)
    else:
        # 还没生成紧凑导出时，退回到嵌套版（只有 4 人）
        pf = newest(dirpath, 'p*_player.json')
        tag = battle_tag_of(pf) if pf else None
    if not pf:
        print('等待对局数据…（探针需 v12+，且已进入对局）')
        return

    players = load(pf) or {}
    rows = players.get('rows')
    if rows is None:
        # 嵌套版兜底
        det = players.get('_players_detail') or {}
        rows = []
        for pid, v in det.items():
            gd = v.get('shipGameData') or {}
            sc = v.get('shipConfig') or {}
            rows.append({
                'pid': pid, 'name': v.get('name'), 'teamId': v.get('teamId'),
                'isBot': v.get('isBot'), 'isOwn': v.get('isOwn'),
                'shipId': v.get('shipId'), 'maxHealth': v.get('maxHealth'),
                'shipName': sc.get('name'),
                'gd_health': gd.get('health'), 'gd_isShipVisible': gd.get('isShipVisible'),
                'gd_yaw': gd.get('yaw'),
            })

    posf = newest(dirpath, 'p%s_t*_pos.json' % tag) if tag else None
    pos = positions_of(load(posf) if posf else None)

    cal = cal_cache.get(tag)
    if cal is None:
        cal = calibrate(dirpath, tag)
        cal_cache[tag] = cal

    me = None
    for r in rows:
        if r.get('isOwn'):
            me = r
            break

    def world(vid):
        mp = pos.get(vid)
        if not mp:
            return None
        mx, my = mp
        if not cal:
            return None
        return cal['a'] * mx + cal['b'], cal['c'] * my + cal['d']

    my_world = world(me.get('shipId')) if me else None

    lines = []
    lines.append('=' * 106)
    lines.append('实时看板   对局=%s   数据文件=%s' % (tag, os.path.basename(pf)))
    if cal:
        lines.append('坐标标定：样本 %d 组，x 残差 %.0f 米 / z 残差 %.0f 米'
                     % (cal['n'], cal['rx'] * K_METERS, cal['rz'] * K_METERS))
    else:
        lines.append('坐标标定：样本不足（需要 >=3 次开火），先显示归一化坐标')
    lines.append('=' * 106)
    hdr = '%-4s %-14s %-20s %5s %10s %6s %7s %16s %9s'
    lines.append(hdr % ('阵营', '玩家', '舰名', '等级', '血量', '点亮', '朝向', '世界坐标(米)', '距我(米)'))
    lines.append('-' * 106)

    def team_rank(r):
        return (0 if r.get('isOwn') else 1, r.get('teamId') or 0, -(r.get('maxHealth') or 0))

    for r in sorted(rows, key=team_rank):
        t = r.get('teamId')
        side = '★我' if r.get('isOwn') else ('我方' if t == (me or {}).get('teamId') else '敌方')
        if t is None:
            side = '?'
        name = (r.get('name') or '')[:14]
        ship = (r.get('shipName') or '')[:20]
        lvl = r.get('level')
        hp = r.get('gd_health')
        mx = r.get('maxHealth')
        if hp is not None and mx:
            hp_s = '%d/%d' % (hp, mx)
        elif hp is not None:
            hp_s = str(int(hp))
        elif mx:
            hp_s = '?/%d' % mx
        else:
            hp_s = '?'
        vis = r.get('gd_isShipVisible')
        vis_s = '是' if vis else ('否' if vis is False else '?')
        yaw = r.get('gd_yaw')
        yaw_s = '%d°' % (math.degrees(yaw)) if isinstance(yaw, (int, float)) else '-'
        w = world(r.get('shipId'))
        if w:
            wpos = '(%7.0f, %7.0f)' % (w[0] * K_METERS, w[1] * K_METERS)
            if my_world:
                d = math.hypot(w[0] - my_world[0], w[1] - my_world[1]) * K_METERS
                dist = '%7.0f' % d
            else:
                dist = '    -'
        else:
            mp = pos.get(r.get('shipId'))
            if mp:
                wpos = '(%5.3f,%5.3f)' % mp
            else:
                wpos = '        -'
            dist = '    -'
        lines.append(hdr % (side, name, ship, lvl if lvl is not None else '-',
                            hp_s, vis_s, yaw_s, wpos, dist))

    lines.append('-' * 106)
    bots = sum(1 for r in rows if r.get('isBot'))
    alive = sum(1 for r in rows if r.get('isAlive'))
    lines.append('共 %d 个实体：真人 %d / AI %d ；存活 %d'
                 % (len(rows), len(rows) - bots, bots, alive))
    print('\n'.join(lines))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--dir', default=DEFAULT_DIR)
    ap.add_argument('--interval', type=float, default=2.0)
    ap.add_argument('--once', action='store_true')
    a = ap.parse_args()

    cal_cache = {}
    try:
        while True:
            os.system('cls' if os.name == 'nt' else 'clear')
            try:
                render(a.dir, cal_cache)
            except Exception as e:
                print('渲染出错: %r' % e)
            if a.once:
                break
            time.sleep(a.interval)
    except KeyboardInterrupt:
        print('\n已退出。')
    return 0


if __name__ == '__main__':
    sys.exit(main())
