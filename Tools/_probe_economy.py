# -*- coding: utf-8 -*-
"""一次性侦查：GameParams 里有没有收益/经济相关字段，炮弹有没有单发伤害。

用法：python Tools/_probe_economy.py
输出：屏幕上打印 + 写 Tools/economy_probe.json
"""
import io
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import extract_gun_data as E  # noqa: E402

GAME = r'J:\Games\World_of_Warships_CN360'
BUILD = '13357822'


def load_gp():
    idx = os.path.join(GAME, 'bin', BUILD, 'idx', 'system_data.idx')
    pkg = os.path.join(GAME, 'res_packages', 'system_data_0001.pkg')
    if not os.path.exists(idx):
        print('idx 不存在:', idx)
        return None
    if not os.path.exists(pkg):
        print('pkg 不存在:', pkg)
        return None
    entries = E.read_idx_file(idx)
    for e in entries:
        path = getattr(e, 'path', None) or (e[0] if isinstance(e, (tuple, list)) else '')
        if 'GameParams' in str(path):
            blob = E.read_entry(pkg, e)
            return E.load_game_params(blob)
    print('idx 里没有 GameParams，条目数', len(entries))
    return None


def keys_with(obj, words, limit=40):
    out = {}
    if not isinstance(obj, dict):
        return out
    for k, v in obj.items():
        lk = str(k).lower()
        if any(w in lk for w in words) and len(out) < limit:
            out[str(k)] = v if not isinstance(v, (dict, list)) else '<%s>' % type(v).__name__
    return out


def main():
    gp = load_gp()
    if gp is None:
        print('GameParams 未加载')
        return
    print('顶层类型', type(gp), '条目', len(gp))

    ships = gp.get('') if isinstance(gp, dict) and '' in gp else gp
    result = {'ship_keys': [], 'ship_sample': {}, 'shell_sample': {}, 'economy_globals': {}}

    # 1) 找一艘船看经济字段
    target = None
    for k in ('PZSC109_Sejong', 'PZSC109_Sejong_1945'):
        if isinstance(ships, dict) and k in ships:
            target = k
            break
    if target is None and isinstance(ships, dict):
        for k in ships:
            if 'Sejong' in str(k):
                target = k
                break
    print('样本船', target)
    if target:
        sh = ships[target]
        result['ship_sample'] = keys_with(sh, ['econom', 'credit', 'exp', 'cost', 'price', 'profit', 'bonus'])
        result['ship_all_keys'] = sorted([str(x) for x in sh.keys()])[:60]
        print('船只经济字段:', json.dumps(result['ship_sample'], ensure_ascii=False)[:800])

    # 2) 炮弹：alphaDamage / damage
    shells = {}
    if isinstance(gp, dict):
        for k, v in (ships or {}).items():
            if 'Artillery' in str(k) or 'Shell' in str(k) or 'Projectile' in str(k):
                d = keys_with(v, ['damage', 'alpha', 'piercing', 'burn', 'flood'])
                if d:
                    shells[str(k)] = d
                if len(shells) >= 3:
                    break
    result['shell_sample'] = shells
    print('炮弹样本:', json.dumps(shells, ensure_ascii=False)[:800])

    # 3) 全局经济参数（可能叫 economics / economy 集合）
    for k, v in (ships or {}).items():
        lk = str(k).lower()
        if 'econom' in lk or 'credit' in lk or 'battle_result' in lk:
            result['economy_globals'][str(k)] = keys_with(v, ['credit', 'exp', 'coef', 'factor', 'rate'])
            if len(result['economy_globals']) >= 5:
                break
    print('全局经济:', json.dumps(result['economy_globals'], ensure_ascii=False)[:800])

    out = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'economy_probe.json')
    io.open(out, 'w', encoding='utf-8').write(json.dumps(result, ensure_ascii=False, indent=1, default=str))
    print('已写', out)


if __name__ == '__main__':
    main()
