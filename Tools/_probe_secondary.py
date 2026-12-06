# -*- coding: utf-8 -*-
"""侦查：副炮（secondary）参数与单发伤害（alphaDamage）能不能从 GameParams 静态拿到。

TTK 只算副炮 → 需要每艘船的副炮：口径、装填、射程、单发伤害、炮塔数、射界。
"""
import io
import json
import os
import sys

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import extract_gun_data as E  # noqa: E402

GAME = r'J:\Games\World_of_Warships_CN360'
BUILD = '13357822'
OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), 'secondary_probe.json')


def load_gp():
    idx = os.path.join(GAME, 'bin', BUILD, 'idx', 'system_data.idx')
    pkg = os.path.join(GAME, 'res_packages', 'system_data_0001.pkg')
    print('idx exists', os.path.exists(idx), 'pkg exists', os.path.exists(pkg))
    if not (os.path.exists(idx) and os.path.exists(pkg)):
        return None
    entries = E.read_idx_file(idx)
    print('idx entries', len(entries))
    items = entries.items() if isinstance(entries, dict) else [(getattr(e, 'path', ''), e) for e in entries]
    for path, e in items:
        if 'GameParams' in str(path):
            print('found', path)
            return E.load_game_params(E.read_entry(pkg, e))
    # 打印前几个 path 看格式
    for path, _ in list(items)[:5]:
        print('sample path', path)
    return None


def find_keys(obj, words, depth=0, prefix='', out=None, limit=60):
    if out is None:
        out = []
    if depth > 2 or not isinstance(obj, dict) or len(out) >= limit:
        return out
    for k, v in obj.items():
        lk = str(k).lower()
        if any(w in lk for w in words):
            out.append(prefix + str(k) + ' = ' + (repr(v)[:120] if not isinstance(v, (dict, list)) else '<%s>' % type(v).__name__))
            if len(out) >= limit:
                return out
        if isinstance(v, dict):
            find_keys(v, words, depth + 1, prefix + str(k) + '.', out, limit)
    return out


def main():
    gp = load_gp()
    if gp is None:
        print('未加载')
        return
    ships = gp.get('') if '' in gp else gp
    print('条目', len(ships))

    target = None
    for k in ships:
        if 'Sejong' in str(k):
            target = k
            break
    if target is None:
        target = next(iter(ships))
    sh = ships[target]
    print('样本船', target)

    # 1) 结构：hull / artillery / secondary
    print('顶层键', [str(x) for x in list(sh.keys())[:20]])
    hull = None
    for k, v in sh.items():
        if 'hull' in str(k).lower() and isinstance(v, dict):
            hull = v
            print('hull 键', [str(x) for x in list(v.keys())[:25]])
            break

    result = {'ship': str(target), 'ship_keys': [str(x) for x in sh.keys()]}

    # 2) hull 里的副炮槽位（A_secondary / B_secondary / secondary）
    if hull:
        sec = {k: v for k, v in hull.items() if 'secondary' in str(k).lower()}
        result['hull_secondary'] = {str(k): (str(v) if not isinstance(v, list) else [str(x) for x in v])
                                    for k, v in sec.items()}
        print('hull.secondary 槽位:', json.dumps(result['hull_secondary'], ensure_ascii=False)[:600])

    # 3) 副炮弹药/火炮参数：找 alphaDamage
    guns = {}
    for k, v in ships.items():
        lk = str(k).lower()
        if ('gun' in lk or 'artillery' in lk) and isinstance(v, dict):
            hit = find_keys(v, ['alpha', 'damage', 'reload', 'range'], limit=12)
            if hit:
                guns[str(k)] = hit
            if len(guns) >= 3:
                break
    result['gun_samples'] = guns
    print('火炮样本:', json.dumps(guns, ensure_ascii=False)[:800])

    # 4) 全库统计：有多少条目带 alphaDamage
    n_alpha = 0
    sample = None
    for k, v in ships.items():
        if not isinstance(v, dict):
            continue
        if 'alpha' in json.dumps(v, default=str)[:4000].lower():
            n_alpha += 1
            if sample is None:
                sample = str(k)
    result['entries_with_alpha'] = n_alpha
    result['alpha_sample_key'] = sample
    print('含 alpha 的条目数', n_alpha, '样本', sample)

    io.open(OUT, 'w', encoding='utf-8').write(json.dumps(result, ensure_ascii=False, indent=1, default=str))
    print('已写', OUT)


if __name__ == '__main__':
    main()
