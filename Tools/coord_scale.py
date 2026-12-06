#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
coord_scale.py —— 回放坐标单位标定（这是整个项目最关键的常量）。

【结论：1 世界单位 = 10.0 米。★ 不要改回 8.15，见下方"验证方法"】

回放流与探针给的世界坐标是"10 米一格"的栅格，官方公式即：
    mapX = 0.5 + worldX / (border_km * 100)
    mapY = 0.5 - worldZ / (border_km * 100)      # Y 轴翻转（纹理 v 向下）
`border_km * 100` 就是**世界单位**下的可玩区边长（10 km 图 = 1000 单位）。

【为什么是 10.0：验证方法（不是拟合近似，是三重锁定）】
用 **entity-id** 把探针 JSON 的 `mapPosition` 与同名局回放的 `world x/z` 配对，
成功 5 局，然后对 mapX~worldX、mapY~worldZ 做最小二乘回归：
  · 残差**精确为 0**（rmse_x = rmse_y = 0.00000）；
  · 反解出的 span 全是**整数**：1200 / 800 / 1000 / 1600 / 1400 单位
    （正好对应 12 / 8 / 10 / 16 / 14 km 的图），且与
    Tools/_gamedata/data/map_sizes.json 里的 `space_size` **逐张完全相等**。
只有"1 单位 = 10 米"能同时让残差归零、span 落在整数上；若取 8.15，
span 会变成 981.6 / 1472.4 … 这类非整数，残差也不再为 0。
  · 独立印证：回放头明写 `mapBorder="10x10_brawl"` 的地图，用"船不上岸"
    反推的可玩区边长正好 10 km（方法与表见 Tools/_research_minimap/README.md §2.2）。
复现命令：
    python Tools/_research_minimap/match_probe.py     # 按 entity-id 配对
    python Tools/_research_minimap/regress_probe.py   # 回归，看 rmse 与 span

【历史：以前的 8.15 是怎么来的、为什么错】
早期没有 mapPosition 真值，只能拿 `PositionEvent.speed`（km/h）与坐标差分反解：
    k = (speed / 3.6) / (坐标位移 / 时间)
相邻帧窗口只有 0.08~0.3 秒、位移常仅 0.03~0.09 单位，量化噪声把结果抬到
15.9 / 16.4；改用 0.5 秒长窗口后 5 艘船给出 7.43~9.71，取中位数 8.15。
它"看起来物理合理"（驱逐舰 39 节），实际是被噪声**系统性拉低**的偏小值：
按它算出的距离/飞行时间会比真值**小 18.5%**（真值/旧值 = 10/8.15 = 1.227），
速度则相应被高估，提前量、射程判断随之带偏。
结论：**不要再用 speed 差分标定这个常数**，用 mapPosition 配对的残差法。

【为什么仍保留 calibrate()】
它现在只是一项"合理性自检"（速度量级对不对），输出的 k 系统性偏小，且本身
依赖 K_METERS 之外的信息，**不能**用来覆盖 K_METERS。要复核换算请用上面的 regress_probe.py。
"""
import math
import os
import statistics
import sys

# ★ 标定结果：1 世界单位 = 10.0 米（精确值，不是拟合近似）
#   依据：mapPosition ↔ 回放世界坐标按 entity-id 配对 5 局，回归残差精确为 0，
#   反解 span 全为整数 1200/800/1000/1600/1400 单位，与 map_sizes.json 的
#   space_size 逐张相等（=12/8/10/16/14 km）。
#   ★ 严禁改回 8.15：那是早期用 speed 差分标定被量化噪声拉低的偏小值，
#     用它算出的距离/飞行时间会比真值小 18.5%（要乘 1.227 才回到真值）。
#     详见模块文档"为什么是 10.0"。
#   唯一权威来源；C# 侧 Services/LiveReplayMonitor.K_METERS 必须与此一致。
K_METERS = 10.0
# 若将来又走 speed 差分，量级应落在 9.5~10.5 之间；明显偏小说明窗口太短（噪声压制了位移）。
K_MIN, K_MAX = 9.5, 10.5           # 合理区间，仅用于 calibrate() 结果自检

try:
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
except Exception:
    pass


def to_meters(units, k=K_METERS):
    """坐标单位 → 米"""
    return units * k


def to_units(meters, k=K_METERS):
    """米 → 坐标单位"""
    return meters / k


def calibrate(replay, me_id=None, gamedata=None):
    """用 speed 字段做量级自检（**不能**用来覆盖 K_METERS，见模块文档）。

    结果通常比真实的 10.0 偏小 1~2 成：speed 是整数、低速相对误差大，
    且位置量化噪声会压低位移。只当"单位是不是十米级"的粗筛。
    """
    from wows_replay_parser import parse_replay
    if gamedata is None:
        gamedata = os.path.join(os.path.dirname(os.path.abspath(__file__)),
                                '_gamedata', 'data', 'scripts_entity', 'entity_defs')
    r = parse_replay(replay_path=replay, gamedata_path=gamedata)
    if me_id is None:
        me_id = next((p.entity_id for p in r.players if p.relation == 0), None)

    tr = {}
    for e in r.events:
        if type(e).__name__ != 'PositionEvent' or e.entity_id == me_id:
            continue
        if e.speed is None or e.speed <= 1:
            continue
        l = tr.setdefault(e.entity_id, [])
        if not l or e.timestamp - l[-1][0] > 0.5:
            l.append((e.timestamp, e.x, e.z, e.speed))

    # 长窗口（0.5 秒）首尾差分 —— 窗口太短时量化噪声会把 k 压得更低，
    # 但即便用长窗口，这个方法也只能给量级，不能当作 K_METERS 的依据。
    WINDOW = 0.5
    ks = []
    for l in tr.values():
        for i in range(1, len(l)):
            if l[i][3] is None or l[i][3] < 50:   # 只取明确在高速移动的时段
                continue
            j = i
            while j > 0 and l[i][0] - l[j - 1][0] <= WINDOW:
                j -= 1
            dt = l[i][0] - l[j][0]
            if dt < 0.3:
                continue
            d = math.hypot(l[i][1] - l[j][1], l[i][2] - l[j][2])
            if d < 1.0:
                continue
            ks.append((l[i][3] / 3.6) / (d / dt))   # km/h -> m/s，再除以单位/秒
    if not ks:
        return None
    ks.sort()
    return {
        'n': len(ks),
        'k': statistics.median(ks),
        'p25': ks[len(ks) // 4],
        'p75': ks[3 * len(ks) // 4],
    }


if __name__ == '__main__':
    import glob
    d = os.path.join(os.environ.get('WOWS_PATH', r'J:\Games\World_of_Warships_CN360'), 'replays')
    files = [f for f in sorted(glob.glob(os.path.join(d, '*.wowsreplay')),
                               key=os.path.getmtime, reverse=True) if 'temp' not in f]
    if not files:
        print('找不到回放')
        sys.exit(1)
    print('坐标单位量级自检（speed 差分；仅供粗筛，权威值见 K_METERS = 10.0）\n')
    allk = []
    for f in files[:5]:
        try:
            r = calibrate(f)
        except Exception as ex:
            print('  %-44s 失败 %s' % (os.path.basename(f)[:44], str(ex)[:50]))
            continue
        if r:
            allk.append(r['k'])
            print('  %-44s n=%5d  k=%.2f  [%.1f~%.1f]'
                  % (os.path.basename(f)[:44], r['n'], r['k'], r['p25'], r['p75']))
    if allk:
        k = statistics.median(allk)
        print('\n  速度差分 k = %.2f（通常偏小 1~2 成，属正常现象）' % k)
        print('  权威换算仍用 K_METERS = %.1f 米/单位' % K_METERS)
        print('  常用换算：100 单位=%.0f米  500=%.0f米  1000=%.0f米'
              % (100 * K_METERS, 500 * K_METERS, 1000 * K_METERS))
        if not (K_MIN <= k <= K_MAX):
            print('  ⚠ k=%.2f 超出 [%.1f, %.1f]：先怀疑差分窗口/过滤条件，不要改 K_METERS'
                  % (k, K_MIN, K_MAX))
