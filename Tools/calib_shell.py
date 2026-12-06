#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
calib_shell.py —— 用 ModsAPI 抓到开火数据，标定 mapPosition(0~1) → 世界坐标。

【为什么需要标定】
`dataHub` 的 `mapPosition` 是**归一化 0~1** 的，不是世界单位；
而且 Y 轴方向相反、每张图的**原点偏移还不一样**（实测 8km 小图上 z 偏了约 2km）。
所以不能写死公式，必须每局用实际数据现场解：
    world_x = a * mapX + b
    world_z = c * mapY + d

【数据从哪来】
`WowsBAProbe` 的 `_on_shell` 在每次开火事件时记录：
    · shooter（开火方 entity id）
    · world（事件 arg7，实测就是**炮口世界坐标**，残差 ≈24 米）
    · vehicles（当时全部舰船的 mapPosition 快照）
于是 (射手 mapPosition, world) 就是一对严格的对应点。

【用法】
    python calib_shell.py              # 取最新一局
    python calib_shell.py --all        # 每局都算一遍（看不同地图的差异）
    python calib_shell.py --file X     # 指定文件

输出：每轴的 a/b、残差（单位/米）、反推的地图边长。
残差小（<50 单位）说明标定可信；a 的绝对值就是地图边长（世界单位）。
"""
import argparse
import glob
import io
import json
import os
import sys

try:
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
except Exception:
    pass

# ★ 世界单位 → 米**只允许有一处权威定义**：coord_scale.K_METERS（现为 10.0）。
#   这里以前自己写死过 8.15（旧标定，错值），同一常量存两份迟早漂移；
#   直接引用后，改标定只需改 coord_scale.py 一处。
#   （用绝对路径插入，保证 `python calib_shell.py` 直接跑和 live_view 导入都能找到）
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from coord_scale import K_METERS      # noqa: E402  1 世界单位 = 10 米

DEFAULT_DIR = r'J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods\WowsBAProbe'
BORDER_JSON = r'J:\Games\World_of_Warships_CN360\replays\tempArenaInfo.json'


def lsq(xs, ys):
    """最小二乘 y = a*x + b，返回 (a, b, rmse)。"""
    n = float(len(xs))
    if n < 2:
        return None
    sx = sum(xs)
    sy = sum(ys)
    sxx = sum(x * x for x in xs)
    sxy = sum(x * y for x, y in zip(xs, ys))
    den = n * sxx - sx * sx
    if abs(den) < 1e-12:
        return None
    a = (n * sxy - sx * sy) / den
    b = (sy - a * sx) / n
    res = sum((a * x + b - y) ** 2 for x, y in zip(xs, ys)) / n
    return a, b, res ** 0.5


def collect(rows):
    """从 shell 行里抽出 (mapX,mapY,worldX,worldZ) 点对。

    匹配优先级：
      1. `vehicle` / `vehicleInfo` 行里的 `id` == shooter（最准）
      2. `minimapMarker` 行里的 `ownerId` == shooter（借来的舰船 id）
    """
    pairs = []
    for r in rows:
        wt = r.get('world')
        if not wt or len(wt) < 3:
            continue
        shooter = r.get('shooter')
        if not shooter:
            continue
        for v in r.get('vehicles') or []:
            if v.get('id') != shooter and v.get('ownerId') != shooter:
                continue
            mp = v.get('mapPosition')
            if not mp:
                continue
            pairs.append((mp['x'], mp['y'], wt[0], wt[2]))
    # 去重（同一帧会重复记录同一艘船）
    seen = set()
    uniq = []
    for p in pairs:
        k = (round(p[0], 6), round(p[1], 6), round(p[2], 1), round(p[3], 1))
        if k in seen:
            continue
        seen.add(k)
        uniq.append(p)
    return uniq


def report(path, verbose=True):
    try:
        d = json.load(io.open(path, encoding='utf-8'))
    except Exception as e:
        print('  load error: %r' % e)
        return None
    rows = d.get('rows') or []
    pairs = collect(rows)
    name = os.path.basename(path)
    if verbose:
        print('=' * 74)
        print('文件: %s   行数=%d   有效点对=%d' % (name, len(rows), len(pairs)))
    if len(pairs) < 3:
        if verbose:
            print('  !! 点对不足（需要 >=3），本局无法标定')
        return None

    fx = lsq([p[0] for p in pairs], [p[2] for p in pairs])
    fz = lsq([p[1] for p in pairs], [p[3] for p in pairs])
    if not fx or not fz:
        if verbose:
            print('  !! 拟合失败（某轴方差为 0，可能是同一位置反复开火）')
        return None

    a, b, rx = fx
    c, dd, rz = fz
    span = (abs(a) + abs(c)) / 2.0

    if verbose:
        print('  world_x = %+.2f * mapX %+.1f     残差 %.1f 单位 (%.0f 米)'
              % (a, b, rx, rx * K_METERS))
        print('  world_z = %+.2f * mapY %+.1f     残差 %.1f 单位 (%.0f 米)'
              % (c, dd, rz, rz * K_METERS))
        print('  反推地图边长 span ≈ %.0f 单位 ≈ %.2f km'
              % (span, span * K_METERS / 1000.0))
        print('  X 轴符号: %s   Y 轴: %s'
              % ('正' if a > 0 else '反', '正' if c > 0 else '反'))
        # 判断原点是否在中心
        cx = -b / a if a else 0
        cy = -dd / c if c else 0
        print('  mapX=%.4f 时 world_x=0 ；mapY=%.4f 时 world_z=0'
              % (cx, cy))
        if abs(cx - 0.5) < 0.02 and abs(cy - 0.5) < 0.02:
            print('  => 原点在正中心，可直接用 (map-0.5)*span')
        else:
            print('  => 原点**不在**中心（地图可玩区有偏移），必须用本次拟合的 a/b/c/d')

    return {
        'file': name,
        'pairs': len(pairs),
        'a': a, 'b': b, 'rx': rx,
        'c': c, 'd': dd, 'rz': rz,
        'span': span,
        'km': span * K_METERS / 1000.0,
    }


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--dir', default=DEFAULT_DIR)
    ap.add_argument('--file')
    ap.add_argument('--all', action='store_true', help='每局都算一遍')
    a = ap.parse_args()

    if a.file:
        files = [a.file]
    else:
        files = sorted(glob.glob(os.path.join(a.dir, 'shell_*.json')),
                       key=os.path.getmtime)
        if not files:
            print('[×] 没有 shell_*.json')
            print('    需要先跑 WowsBAProbe v10+ 并打一局（要在对局里开过火）')
            return 2
        if not a.all:
            files = files[-1:]

    results = []
    for f in files:
        r = report(f)
        if r:
            results.append(r)
        print()

    if len(results) > 1:
        print('=' * 74)
        print('多局对照（看不同地图的差异）')
        print('=' * 74)
        print('%-26s %6s %8s %8s %8s %8s' % ('file', 'pairs', 'a', 'c', 'span', 'km'))
        for r in results:
            print('%-26s %6d %8.1f %8.1f %8.0f %8.2f'
                  % (r['file'], r['pairs'], r['a'], r['c'], r['span'], r['km']))

    if results:
        r = results[-1]
        print()
        print('可直接用于 C# 的换算（本局）:')
        print('  double wx = %.4f * mapX %+.4f;' % (r['a'], r['b']))
        print('  double wz = %.4f * mapY %+.4f;' % (r['c'], r['d']))
        print('  // 精度: x 残差 %.0f 米, z 残差 %.0f 米'
              % (r['rx'] * K_METERS, r['rz'] * K_METERS))
    return 0


if __name__ == '__main__':
    sys.exit(main())
