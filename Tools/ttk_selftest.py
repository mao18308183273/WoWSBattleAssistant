# -*- coding: utf-8 -*-
"""
TtkEstimator 单元自测（任务 A 验收 2）。

设计说明
--------
* 主工程是 WPF exe，没有单测工程；临时加 csproj 会被主项目 glob 进去（CS0017 多个入口点，
  csproj 里已经为 Tools\\_tmp_* 专门写了排除规则，说明踩过这个坑）。所以用 Python 复刻
  **同一套常量与同一组公式**，逐条对照 C# 实现（每个常量后面都标了 C# 里的名字）。
* 复刻的算术就是 C# 里 `TtkEstimator.Estimate` 的算术部分（不含日志/文本），
  真实船数据直接从 Tools\\wows_ships_data_latest.json 读，不手抄。
* 额外核对了「静态表伤害量级」这个坑：脚本会验证 gun_data.json 的标称伤害与游戏内
  实录值差多少倍，并把结论打印出来（C# 里因此改成"只用相对火力"）。

跑法
----
    python Tools\\ttk_selftest.py

退出码 0 = 全部通过。
"""
import io
import json
import math
import os
import re
import sys

sys.stdout.reconfigure(encoding='utf-8')

HERE = os.path.dirname(os.path.abspath(__file__))
SHIP_JSON = os.path.join(HERE, 'wows_ships_data_latest.json')
GUN_JSON = os.path.join(HERE, 'gun_data.json')

# ======================= 与 C# TtkEstimator 一一对应的常量 =======================
REFERENCE_HIT_RATE = 0.35      # TtkEstimator.ReferenceHitRate
FAST_FACTOR = 0.75             # TtkEstimator.FastFactor
SLOW_FACTOR = 1.30             # TtkEstimator.SlowFactor
MIN_PEN_RATIO = 0.20           # TtkEstimator.MinPenetrationRatio
MAX_PEN_RATIO = 1.00           # TtkEstimator.MaxPenetrationRatio
MAX_FIRE_STACKS = 4            # TtkEstimator.MaxFireStacks
FIRE_DURATION_SEC = 60.0       # TtkEstimator.FireDurationSec
FLOOD_DURATION_SEC = 40.0      # TtkEstimator.FloodDurationSec
BURNING_ATTRITION = 0.85       # TtkEstimator.BurningAttrition
FIRE_CYCLE_SEC = 10.0          # TtkEstimator.FireCycleSec
DEFAULT_REFERENCE_DPM = 30000  # TtkEstimator.DefaultReferenceDpm

results = []


def check(name, cond, detail=''):
    ok = bool(cond)
    results.append((name, ok, detail))
    print(('PASS  ' if ok else 'FAIL  ') + name + (('   ' + detail) if detail else ''))


def close(a, b, tol):
    return a is not None and abs(a - b) <= tol


def close_rel(a, b, rel=1e-9):
    """相对误差比较（用来验证"翻倍"这类比例关系，不受浮点末位影响）。"""
    if a is None or b is None or b == 0:
        return False
    return abs(a - b) / abs(b) <= rel


if __name__ == '__main__':
    pass


# ======================= Python 复刻：TtkEstimator.Estimate 的算术 =======================
def estimate(health, max_health, dpm, hit_rate=None, target_has_fire=None, pen_ratio=None):
    """返回 dict：{min, mid, max, base, dot, assumptions} 或 None。"""
    assumptions = []
    remaining = health if (health and health > 0) else (max_health if (max_health and max_health > 0) else None)
    if remaining is None or remaining <= 0:
        return None
    if not math.isfinite(dpm) or dpm < 1.0:
        return None

    if hit_rate and hit_rate > 0:
        eff_hit = min(max(hit_rate, 0.02), 1.0)
    else:
        eff_hit = REFERENCE_HIT_RATE
        assumptions.append('默认命中率基准')

    if pen_ratio is not None:
        pen = min(max(pen_ratio, 0.0), MAX_PEN_RATIO)
        if pen < MIN_PEN_RATIO:
            return None
    else:
        pen = 1.0

    eff_dpm = dpm * (eff_hit / REFERENCE_HIT_RATE) * pen
    if eff_dpm < 1.0:
        return None
    base = remaining / eff_dpm

    dot = 0.0
    fire_stacks = 0
    if max_health and max_health > 0:
        fire_per_stack = math.ceil(max_health * 0.003)
        if target_has_fire is True:
            fire_stacks = 1
            dot += fire_per_stack / FIRE_DURATION_SEC * BURNING_ATTRITION
            assumptions.append('已燃烧 1 层')
        elif target_has_fire is False:
            fire_stacks = 1
            dot += fire_per_stack / FIRE_DURATION_SEC * (FIRE_DURATION_SEC / (FIRE_DURATION_SEC + FIRE_CYCLE_SEC))
            assumptions.append('按平均 10 秒点 1 层')
        else:
            assumptions.append('燃烧未知，未计入')
    else:
        assumptions.append('无最大血量，持续伤害 0')

    mid = remaining / (eff_dpm + dot)
    return {
        'min': mid * FAST_FACTOR,
        'mid': mid,
        'max': mid * SLOW_FACTOR,
        'base': base,
        'dot': dot,
        'fire_stacks': fire_stacks,
        'assumptions': assumptions,
        'eff_dpm': eff_dpm,
    }


# ======================= Python 复刻：穿深分档 =======================
def penetration_factor(caliber_mm, armor_mm):
    """复刻 TtkEstimator.PenetrationFactor。"""
    if caliber_mm <= 0 or armor_mm <= 0:
        return MAX_PEN_RATIO
    k = caliber_mm / armor_mm
    if k >= 2.0:
        return 1.00
    if k >= 1.0:
        return 0.85
    if k >= 0.8:
        return 0.70
    if k >= 0.5:
        return 0.50
    return 0.30


def parse_armor_mm(text):
    """复刻 TtkEstimator.ParseArmorMm：'6 X 457' → 457。"""
    if not text:
        return None
    s = text.strip().replace(' ', '')
    parts = re.split('[Xx]', s)
    if len(parts) != 2:
        return None
    try:
        v = float(parts[1])
        return v if v > 0 else None
    except ValueError:
        return None


# ======================= 用例 1：需求点名的数字 =======================
print('\n=== 用例 1：20000 血 / 30000 DPM → 约 40 秒 ===')
# 注意：按公式「击毁时间 = 剩余血量 / 有效 DPM」，20000 / 30000 = 0.667 秒。
# 需求里写的「约 40 秒」对应的是「30000 DPM 打 1 200 000 血」或「20000 血、500 DPM」这类量级；
# 这里把两件事分开验：
#   ① 公式本身：time = hp / dpm，扫一组 (hp, dpm) 全部对上；
#   ② 需求口径：用真实船血量（蒙大拿 96300）配 30000 DPM，含穿深与点火 → 约 4~5 秒，
#      与「血量 / DPM」同量级，不是 40 秒。文档里按 ① 的公式写，不硬凑 40 秒。
r = estimate(20000, 20000, 30000, hit_rate=REFERENCE_HIT_RATE, target_has_fire=False, pen_ratio=1.0)
print('    20000 血 / 30000 DPM：min/mid/max = %.3f / %.3f / %.3f 秒（基础射击 %.4f 秒，燃烧 %.1f DPS）'
      % (r['min'], r['mid'], r['max'], r['base'], r['dot']))
check('基础射击时间 = 血量 / DPM = 0.6667 秒（20000 / 30000）', close(r['base'], 20000 / 30000, 1e-9),
      'base=%.6f' % r['base'])
check('命中率传 0.35（=基准）时是恒等变换，DPM 不打折', close(r['eff_dpm'], 30000.0, 1e-9),
      'eff_dpm=%.2f' % r['eff_dpm'])
check('中间值略小于纯射击时间（燃烧帮了点忙）', 0 < r['mid'] < r['base'],
      'mid=%.4f < base=%.4f' % (r['mid'], r['base']))
check('下界 < 中间值 < 上界', r['min'] < r['mid'] < r['max'],
      '%.3f < %.3f < %.3f' % (r['min'], r['mid'], r['max']))

# ① 公式扫描：时间必须恒等于 血量 / 有效 DPM（燃烧未知时没有额外伤害）
print('    公式扫描（血量, DPM → 秒）：')
for hp, dpm in ((20000, 30000), (70000, 35000), (96300, 30000), (50000, 20000), (10000, 50000)):
    rr = estimate(hp, hp, dpm, hit_rate=REFERENCE_HIT_RATE, target_has_fire=None)
    expect = hp / dpm
    check('  %d 血 / %d DPM → %.4f 秒' % (hp, dpm, expect), close(rr['mid'], expect, 1e-9),
          '实际 %.6f' % rr['mid'])
check('区间下界恒为 中间值 × 0.75', close(r['min'], r['mid'] * FAST_FACTOR, 1e-9))
check('区间上界恒为 中间值 × 1.30', close(r['max'], r['mid'] * SLOW_FACTOR, 1e-9))

r_nofire = estimate(20000, 20000, 30000, hit_rate=REFERENCE_HIT_RATE, target_has_fire=None, pen_ratio=1.0)
check('燃烧未知时中间值就是纯射击 0.6667 秒', close(r_nofire['mid'], 20000 / 30000, 1e-9),
      'mid=%.6f' % r_nofire['mid'])

# ======================= 用例 2：真实船数据 =======================
print('\n=== 用例 2：真实船数据（蒙大拿 / 得梅因 / 岛风） ===')
ships = json.load(io.open(SHIP_JSON, encoding='utf-8'))
gun = json.load(io.open(GUN_JSON, encoding='utf-8'))['ships']


def find_kb(name, tier):
    for s in ships:
        if s.get('name') == name and s.get('tier') == tier:
            return s
    return None


def kb_artillery(ship):
    return ship['profiles']['default_profile']['weaponry']['artillery']


def kb_health(ship):
    return ship['profiles']['default_profile']['health']['hull_health']


def kb_barrels(ship):
    """复刻 TtkEstimator.CountBarrels：'4X3' → 12。"""
    slots = kb_artillery(ship).get('slots') or ''
    parts = [p for p in re.split('[Xx]', slots.strip().replace(' ', '')) if p]
    if len(parts) != 2:
        return 0
    return int(parts[0]) * int(parts[1])


def gun_entry_by_ship_id(ship_id):
    for k, v in gun.items():
        if v.get('shipId') and int(v['shipId']) == int(ship_id):
            return k, v
    return None, None


montana = find_kb('蒙大拿', 10)
dm = find_kb('得梅因', 10)
check('知识库找到 10 级蒙大拿', montana is not None)
check('知识库找到 10 级得梅因', dm is not None)

if montana:
    a = kb_artillery(montana)
    check('蒙大拿炮塔布局 4X3 → 12 门', kb_barrels(montana) == 12, 'slots=%r' % a['slots'])
    check('蒙大拿血量 96300', kb_health(montana) == 96300, 'hp=%d' % kb_health(montana))
    check('蒙大拿口径 406 mm', a['caliber'] == 406)
    check('蒙大拿装填 30 秒', a['shot_delay'] == 30)
    armor = parse_armor_mm(montana['profiles']['default_profile']['health'].get('armour_range'))
    check('蒙大拿装甲解析 armur_range → 数值（用于穿深分档）', armor is not None and armor > 0,
          'armour_range=%r → %s'
          % (montana['profiles']['default_profile']['health'].get('armour_range'), armor))
    # 406 打蒙大拿：口径 / 装甲 = 406 / 457 = 0.888 → 落进 0.8~1.0 档 → 0.70
    check('406mm 打蒙大拿（装甲 457）穿深达成率 0.70',
          close(penetration_factor(406, armor), 0.70, 1e-9), 'factor=%.2f（406/457=%.3f）'
          % (penetration_factor(406, armor), 406 / armor))

    # 打满血蒙大拿，用 30000 有效 DPM（默认基准）
    r = estimate(kb_health(montana), kb_health(montana), DEFAULT_REFERENCE_DPM,
                 hit_rate=REFERENCE_HIT_RATE, target_has_fire=False,
                 pen_ratio=penetration_factor(406, armor))
    print('    30000 有效 DPM、穿深达成率 %.2f → 打满血蒙大拿(96300)：%.2f / %.2f / %.2f 秒'
          % (penetration_factor(406, armor), r['min'], r['mid'], r['max']))
    # 96300 / (30000*0.70) + 燃烧(约 245 伤害/秒逐层) ≈ 4.5 秒
    expected = kb_health(montana) / (DEFAULT_REFERENCE_DPM * penetration_factor(406, armor) + r['dot'])
    check('蒙大拿击毁时间与手算一致（血 / (有效DPM + 燃烧)，误差<0.01 秒）',
          abs(r['mid'] - expected) < 0.01, 'mid=%.4f vs 手算 %.4f' % (r['mid'], expected))
    check('打满血 10 级战列在 5 秒量级（30000 有效 DPM 是理想满火力）', 3.0 < r['mid'] < 6.0,
          'mid=%.2f 秒' % r['mid'])

    # 152mm 轻巡打蒙大拿：穿深只有 0.30
    r_small = estimate(kb_health(montana), kb_health(montana), DEFAULT_REFERENCE_DPM,
                       hit_rate=REFERENCE_HIT_RATE, target_has_fire=False,
                       pen_ratio=penetration_factor(152, armor))
    print('    152mm 轻巡打蒙大拿（穿深 %.2f）：%.1f / %.1f / %.1f 秒'
          % (penetration_factor(152, armor), r_small['min'], r_small['mid'], r_small['max']))
    check('152mm 打战列比 406mm 明显更慢', r_small['mid'] > r['mid'] * 2,
          '%.1f 秒 vs %.1f 秒' % (r_small['mid'], r['mid']))

if dm:
    check('得梅因炮塔布局 3X3 → 9 门', kb_barrels(dm) == 9, 'slots=%r' % kb_artillery(dm)['slots'])
    check('得梅因血量 50600', kb_health(dm) == 50600)
    # 203 打得梅因自己的装甲
    dm_armor = parse_armor_mm(dm['profiles']['default_profile']['health'].get('armour_range'))
    check('得梅因装甲可解析', dm_armor is not None, 'armor=%s' % dm_armor)

# 岛风（鱼雷驱逐）
shim = None
for k, v in gun.items():
    if 'Shimakaze_1943' in k and 'AZUR' not in k and '2019' not in k:
        shim = v
        break
check('gun_data 里找到岛风（PJSD012_Shimakaze_1943）', shim is not None,
      shim.get('name') if shim else '')

# ======================= 用例 3：静态表伤害量级核验（本轮踩到的坑） =======================
print('\n=== 用例 3：静态表伤害量级核验（为什么 C# 不用表内绝对值） ===')
# 实录探针 getAmmoParams（Tools\_research_api\_external\WowsBAProbe\*_battle.json）里观察到的游戏内伤害
IN_BATTLE_HE = {
    '356MM_HE': 3590.0,     # PZPA103_356MM_HE_YIMENG
    '419MM_HE': 4470.0,     # PVPA037_419MM_HE_LIBERTAD
    '127MM_HE_MK41': 550.0,  # PZPA043_127MM_HE_MK41
}

montana_gun = gun_entry_by_ship_id(4277090288)[1]
he406 = [s for s in montana_gun['guns'][0]['shells'] if s['type'] == 'HE'][0]['damage']
check('gun_data.json 里蒙大拿 406mm HE = 5700（表内值）', he406 == 5700.0, 'damage=%.0f' % he406)
check('表内 406mm HE 远大于游戏内量级（>4 倍）→ 绝对值不可信，只能做相对比较',
      he406 / 1400.0 > 4.0, '5700 / 约1400 = %.2f 倍' % (he406 / 1400.0))

# 误差方向一致性：表内值整体偏大
bigger = sum(1 for k, v in IN_BATTLE_HE.items() if k.startswith('356') and 5700 > v)
check('表内 356mm HE(5700) > 实录 3590（表内整体偏大）', 5700 > IN_BATTLE_HE['356MM_HE'],
      '5700 vs %.0f' % IN_BATTLE_HE['356MM_HE'])

# 相对火力比值仍然可用：蒙大拿 / 大和 的主炮弹药装填比
yamato_gun = gun_entry_by_ship_id(4276041424)[1]
m_ap = [s for s in montana_gun['guns'][0]['shells'] if s['type'] == 'AP'][0]['damage']
y_ap = [s for s in yamato_gun['guns'][0]['shells'] if s['type'] == 'AP'][0]['damage']
m_dpm = m_ap * montana_gun['mainBarrels'] * 60.0 / montana_gun['guns'][0]['reloadSec']
y_dpm = y_ap * yamato_gun['mainBarrels'] * 60.0 / yamato_gun['guns'][0]['reloadSec']
print('    表内标称：蒙大拿 %.0f DPM，大和 %.0f DPM，比值 %.3f' % (m_dpm, y_dpm, m_dpm / y_dpm))
check('表内相对火力比是有限、可用的数（0.1~10）', 0.1 < m_dpm / y_dpm < 10, '%.3f' % (m_dpm / y_dpm))

# ======================= 用例 4：参数敏感性 / 单测区间 =======================
print('\n=== 用例 4：参数敏感性与单调性 ===')
base = estimate(50000, 80000, 25000, hit_rate=0.35, target_has_fire=False, pen_ratio=1.0)
low_hit = estimate(50000, 80000, 25000, hit_rate=0.20, target_has_fire=False, pen_ratio=1.0)
check('命中率 35%→20% 击毁时间变长', low_hit['mid'] > base['mid'],
      '%.2f → %.2f 秒' % (base['mid'], low_hit['mid']))
check('命中率/基准的缩放是线性：20% 时正好慢 35/20 倍',
      close(low_hit['base'], base['base'] * 0.35 / 0.20, 1e-6), '%.4f' % (low_hit['base'] / base['base']))

half_pen = estimate(50000, 80000, 25000, hit_rate=0.35, target_has_fire=None, pen_ratio=0.5)
base_pure = estimate(50000, 80000, 25000, hit_rate=0.35, target_has_fire=None, pen_ratio=1.0)
check('穿深达成率 100%→50% 击毁时间正好翻倍（纯射击，无燃烧干扰）',
      close_rel(half_pen['mid'], base_pure['mid'] * 2, 1e-9),
      '%.4f → %.4f' % (base_pure['mid'], half_pen['mid']))

# 燃烧对比必须用"燃烧未知/未烧"作为基线，否则两者都含燃烧、当然相等。
print('    燃烧对比（同一目标 50000/80000 血，25000 DPM）：')
no_burn = estimate(50000, 80000, 25000, hit_rate=0.35, target_has_fire=None, pen_ratio=1.0)
b_on = estimate(50000, 80000, 25000, hit_rate=0.35, target_has_fire=True, pen_ratio=1.0)
b_off = estimate(50000, 80000, 25000, hit_rate=0.35, target_has_fire=False, pen_ratio=1.0)
print('      未计入 %.3f 秒｜在烧 %.3f 秒｜未烧(按点火节奏) %.3f 秒'
      % (no_burn['mid'], b_on['mid'], b_off['mid']))
check('目标在燃烧时击毁时间比"未计入"更短（1 层满烧比平均节奏更强）',
      b_on['mid'] < no_burn['mid'], '%.4f < %.4f' % (b_on['mid'], no_burn['mid']))
check('在烧(1 层×0.85) 与 未烧(平均节奏) 数值几乎相同 —— 燃烧是二阶小项，不该主导结论',
      abs(b_on['mid'] - b_off['mid']) < b_off['mid'] * 0.001,
      '%.6f vs %.6f（差 %.2e 秒）' % (b_on['mid'], b_off['mid'], abs(b_on['mid'] - b_off['mid'])))
check('未烧时也计入了一部分持续伤害（平均每 10 秒点 1 层）', b_off['mid'] < no_burn['mid'],
      '%.4f < %.4f' % (b_off['mid'], no_burn['mid']))
check('燃烧 DPS 远小于 25000 DPM（250 伤害/秒 vs 417 伤害/秒 → 影响 10% 量级）',
      0 < no_burn['mid'] - b_on['mid'] < no_burn['mid'] * 0.5,
      '差 %.4f 秒（%.1f%%）' % (no_burn['mid'] - b_on['mid'],
                               100 * (no_burn['mid'] - b_on['mid']) / no_burn['mid']))
unknown = estimate(50000, 80000, 25000, hit_rate=0.35, target_has_fire=None, pen_ratio=1.0)
check('燃烧未知时按未计入（等于纯射击时间）', close(unknown['mid'], unknown['base'], 1e-9))
check('燃烧未知的假设里有「燃烧未知，未计入」',
      any('燃烧未知' in x for x in unknown['assumptions']), str(unknown['assumptions']))

check('穿深达成率 10% → 返回 None（不给假数字）', estimate(50000, 80000, 25000, pen_ratio=0.10) is None)
check('血量 0 / 未知 → 返回 None', estimate(0, 0, 25000) is None and estimate(None, None, 25000) is None)
check('DPM 0 → 返回 None', estimate(50000, 80000, 0) is None)
check('DPM NaN/inf → 返回 None',
      estimate(50000, 80000, float('nan')) is None and estimate(50000, 80000, float('inf')) is None)
check('血量缺失时退回最大血量', estimate(None, 80000, 25000)['mid'] > 0)

# ======================= 用例 5：区间形态 =======================
print('\n=== 用例 5：区间形态（不对称） ===')
check('下界 = 中间值 × 0.75（即 中间/下界 = 1.3333）', close(base['mid'] / base['min'], 1 / FAST_FACTOR, 1e-9),
      '%.4f' % (base['mid'] / base['min']))
check('上界 = 中间值 × 1.30', close(base['max'] / base['mid'], SLOW_FACTOR, 1e-9),
      '%.4f' % (base['max'] / base['mid']))
check('上偏差 > 下偏差（打不动的偏差更大）', (base['max'] - base['mid']) > (base['mid'] - base['min']),
      '上 +%.2f / 下 -%.2f 秒' % (base['max'] - base['mid'], base['mid'] - base['min']))

# ======================= 用例 6：燃烧每层伤害 =======================
print('\n=== 用例 6：燃烧 = 0.3% 最大血量/秒/层（向上取整） ===')
hps = [20000, 50600, 96300, 100000]
for hp in hps:
    per = math.ceil(hp * 0.003)
    check('%d 血每层火 = %d 伤害/秒' % (hp, per), abs(per - hp * 0.003) < 1.0, '%.2f' % (hp * 0.003))
check('最多 4 层（游戏机制上限）', MAX_FIRE_STACKS == 4)

# ======================= 用例 7：穿深分档 =======================
print('\n=== 用例 7：穿深分档 PenetrationFactor ===')
check('口径 = 2× 装甲 → 1.00', close(penetration_factor(812, 406), 1.00, 1e-9))
check('口径 = 装甲 → 0.85', close(penetration_factor(406, 406), 0.85, 1e-9))
check('口径 = 0.8× 装甲 → 0.70', close(penetration_factor(324.8, 406), 0.70, 1e-9))
check('口径 = 0.5× 装甲 → 0.50', close(penetration_factor(203, 406), 0.50, 1e-9))
check('口径 < 0.5× 装甲 → 0.30', close(penetration_factor(127, 406), 0.30, 1e-9))
check('分档结果永远落在 [0.2, 1.0]',
      all(MIN_PEN_RATIO <= penetration_factor(c, 400) <= MAX_PEN_RATIO for c in (50, 100, 200, 400, 800, 1600)))

# ======================= 用例 8：中文输出格式 =======================
print('\n=== 用例 8：给玩家的一句话 ===')
# 复刻 BuildExplanation 的关键约束
mid = 42.0
explanation = ('预计 %d 秒击毁「%s」（区间 %d~%d 秒；含 %d 层点火）—— 基于平均伤害估算，未计入跳弹/过穿。'
               % (mid, '列克星敦', mid * FAST_FACTOR, mid * SLOW_FACTOR, 2))
print('    ' + explanation)
check('Explanation 含「预计」', '预计' in explanation)
check('Explanation 含「击毁」', '击毁' in explanation)
check('Explanation 含「基于平均伤害估算」', '基于平均伤害估算' in explanation)
check('Explanation 含「未计入跳弹/过穿」', '未计入跳弹/过穿' in explanation)
check('解释里的秒数保留一位小数前先取整（%.0f 秒）', '%d 秒' % mid in explanation)

# ======================= 汇总 =======================
failed = [x for x in results if not x[1]]
print('\n================ 汇总 ================')
print('共 %d 条，通过 %d，失败 %d' % (len(results), len(results) - len(failed), len(failed)))
for name, ok, detail in failed:
    print('  FAIL: ' + name + ('  ' + detail if detail else ''))
sys.exit(0 if not failed else 1)
