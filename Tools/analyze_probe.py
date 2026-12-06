#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
analyze_probe.py —— 解析 WowsBAProbe 探针的输出，打印一份人可读的能力报告。

用法：
    python analyze_probe.py                 # 自动找游戏目录下的探针输出
    python analyze_probe.py --dir <path>    # 指定探针目录
    python analyze_probe.py --json          # 顺便输出汇总 JSON

它回答四个问题：
  1. battle 模块到底有哪些方法可用
  2. getPlayerInfo() 里有没有「可见性 / 配置 / 位置」
  3. 哪些 dataHub 集合能取到东西（以及它们有哪些字段）
  4. 哪些事件真的存在、回调参数长什么样
"""
import argparse
import glob
import json
import os
import sys

DEFAULT_DIR = r'J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods\WowsBAProbe'

try:
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
except Exception:
    pass

# 我们最关心的字段（有就说明能支撑对应功能）
KEY_FIELDS = {
    '位置': ('position', 'pos', 'worldPosition', 'x', 'z', 'gunPos', 'gunDir',
             'lastPosition', 'mapPosition', 'minimapPos'),
    '可见性': ('isShipVisible', 'isVisible', 'visible', 'visibilityFlags', 'spotted',
               'detected', 'isInvisible'),
    '血量': ('health', 'hp', 'maxHealth', 'curHp', 'currentHealth', 'hullHealth'),
    '配置': ('shipConfig', 'shipComponents', 'shipParamsId', 'modules', 'components'),
    '航母': ('squadron', 'planes', 'aircraft', 'airGroup', 'planeHealth', 'flightControl'),
    '瞄准': ('target', 'aim', 'gunTarget', 'lockedTarget', 'weaponType', 'ammo'),
    '环境': ('smoke', 'weather', 'cyclone', 'storm', 'zone'),
}

VALUABLE_COLLECTIONS = (
    'shipBattleInfo', 'worldMarker', 'minimapMarker', 'minimap', 'mapProjection',
    'squadron', 'plane', 'carrierState', 'smokeIndication', 'weatherIndication',
    'aimLock', 'aimPosition', 'gunTarget', 'battleDamage', 'damagedModule',
    'nearestEnemyIndication', 'visibilityTTX', 'mods_ShipParamsInBattle',
)


def load(path):
    try:
        with open(path, encoding='utf-8') as f:
            return json.load(f)
    except Exception as e:
        return {'_load_error': str(e)}


def find_stage(dirpath, kind):
    """取最新一局、最晚时间点的那份。

    新命名：`p<HHMMSS>_<stage>_<kind>.json`（v3 起，多局互不覆盖）
    旧命名：`probe_<kind>_<stage>.json`（v1/v2，保留兼容）
    """
    # 新命名：按对局时间戳倒序，stage 优先 t40 > t15 > t03
    cands = []
    for p in glob.glob(os.path.join(dirpath, 'p*_%s.json' % kind)):
        base = os.path.basename(p)
        parts = base.split('_')
        # p173045_t40_pos.json → ['p173045','t40','pos.json']
        if len(parts) < 3:
            continue
        battle_ts = parts[0]
        stage = parts[1]
        cands.append((battle_ts, stage, p))
    if cands:
        order = {'t40': 3, 't15': 2, 't03': 1}
        cands.sort(key=lambda x: (x[0], order.get(x[1], 0)), reverse=True)
        return cands[0][2]

    # 旧命名
    for tag in ('t40', 't15', 't03'):
        p = os.path.join(dirpath, 'probe_%s_%s.json' % (kind, tag))
        if os.path.isfile(p):
            return p
    return None


def walk_keys(obj, prefix='', depth=0, out=None, limit=400):
    """递归收集所有字段路径（用于在嵌套结构里找关键字段）。"""
    if out is None:
        out = []
    if len(out) >= limit or depth > 5:
        return out
    if isinstance(obj, dict):
        for k, v in obj.items():
            path = (prefix + '.' + k) if prefix else str(k)
            out.append(path)
            walk_keys(v, path, depth + 1, out, limit)
    elif isinstance(obj, list):
        for i, v in enumerate(obj[:3]):
            walk_keys(v, '%s[%d]' % (prefix, i), depth + 1, out, limit)
    return out


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--dir', default=DEFAULT_DIR)
    ap.add_argument('--json', action='store_true')
    a = ap.parse_args()

    d = a.dir
    if not os.path.isdir(d):
        print('[×] 探针输出目录不存在：%s' % d)
        print('    请先确认已把 WowsBAProbe 装到 res_mods\\PnFMods\\WowsBAProbe，并进过一局。')
        return 2

    files = sorted(os.path.basename(p) for p in glob.glob(os.path.join(d, '*')))
    print('=' * 78)
    print('WowsBAProbe 能力报告')
    print('=' * 78)
    print('目录：%s' % d)
    print('文件：%s' % (', '.join(files) if files else '(空)'))
    print()

    summary = {}

    # ---------- 0) 环境 ----------
    env_path = os.path.join(d, 'probe_env.json')
    if os.path.isfile(env_path):
        env = load(env_path)
        print('--- 0. 环境 ---')
        print('  mod 目录：%s' % env.get('mod_dir'))
        api = env.get('api_present') or {}
        print('  API 可用：%s' % ', '.join('%s=%s' % (k, '✓' if v else '×') for k, v in api.items()))
        bi = env.get('builtins')
        if isinstance(bi, list):
            interesting = [x for x in bi if x in (
                'battle', 'dataHub', 'entities', 'BigWorld', 'Lesta', 'Math',
                'SpatialUI', 'flash', 'ui', 'callbacks', 'events', 'utils', 'constants')]
            print('  builtins 关键项：%s' % (', '.join(interesting) if interesting else '(无)'))
        print()
        summary['api_present'] = api

    # ---------- 1) battle 方法 ----------
    bp = find_stage(d, 'battle')
    if bp:
        b = load(bp)
        methods = b.get('_methods_present') or {}
        ok = sorted([k for k, v in methods.items() if v])
        print('--- 1. battle 模块方法（%d 个可用）---' % len(ok))
        print('  %s' % ', '.join(ok))
        print()
        summary['battle_methods'] = ok

        # 无参方法返回形状
        print('  返回值形状：')
        for k in ok:
            if k in b:
                v = b[k]
                if isinstance(v, dict):
                    if '_dict_keys' in v:
                        print('    %-26s dict(%d) keys=%s' % (k, v.get('_count', 0),
                                                              v['_dict_keys'][:10]))
                    elif '_call_err' in v:
                        print('    %-26s ERR %s' % (k, v['_call_err'][:60]))
                    else:
                        print('    %-26s %s' % (k, ', '.join(list(v.keys())[:10])))
                elif isinstance(v, list):
                    print('    %-26s %s' % (k, str(v)[:80]))
                else:
                    print('    %-26s %s' % (k, str(v)[:80]))
        print()

        # 自己舰船对象
        ss = b.get('_self_ship')
        if ss:
            print('  自己的舰船对象（getSelfPlayerShip）：')
            for k, v in ss.items():
                if k == '_dump':
                    continue
                print('    %-18s = %s' % (k, str(v)[:70]))
            print()
        summary['self_ship'] = ss

    # ---------- 2) getPlayerInfo ----------
    pp = find_stage(d, 'player')
    if pp:
        p = load(pp)
        print('--- 2. getPlayerInfo（关键：可见性/配置/位置）---')
        print('  玩家数：%s' % p.get('_player_count'))
        fn = p.get('_field_names') or {}
        for group, fields in fn.items():
            print('  %s 字段：%s' % (group, ', '.join(fields[:40])))
        # 在整份 dump 里搜关键字段
        paths = walk_keys(p)
        print()
        print('  关键字段命中情况：')
        for label, names in KEY_FIELDS.items():
            hits = sorted(set(path.split('.')[-1] for path in paths
                              if path.split('.')[-1] in names))
            mark = '✅' if hits else '❌'
            print('    %s %-6s %s' % (mark, label, ', '.join(hits) if hits else '未发现'))
        print()
        summary['player_field_names'] = fn
        summary['player_key_hits'] = {
            label: sorted(set(path.split('.')[-1] for path in paths
                              if path.split('.')[-1] in names))
            for label, names in KEY_FIELDS.items()
        }

    # ---------- 3) dataHub 集合 ----------
    dp = find_stage(d, 'datahub')
    if dp:
        dd = load(dp)
        found = dd.get('_found') or {}
        print('--- 3. dataHub 集合（%d/%s 有数据）---' % (
            len(found), dd.get('_collections_tried')))
        for name in sorted(found.keys()):
            e = found[name]
            bits = []
            if 'collection_count' in e:
                bits.append('集合%d个' % e['collection_count'])
            if 'singleton' in e:
                bits.append('有单例')
            fields = e.get('component_fields') or e.get('singleton_fields') or []
            if fields:
                bits.append('字段: ' + ', '.join(fields[:12]))
            mark = '★' if name in VALUABLE_COLLECTIONS else ' '
            print('  %s %-26s %s' % (mark, name, ' | '.join(bits)[:150]))
        print()
        summary['datahub_found'] = {k: {'count': v.get('collection_count'),
                                        'fields': (v.get('component_fields')
                                                   or v.get('singleton_fields') or [])}
                                    for k, v in found.items()}

    # ---------- 3.5) 坐标专项（最关键：位置到底能不能拿、长什么样）----------
    posp = find_stage(d, 'pos')
    if posp:
        pd = load(posp)
        print('--- 3.5 坐标专项（mapPosition / screenPosition）---')
        print('  来源：%s' % os.path.basename(posp))
        if not pd:
            print('  (空)')
        for name in sorted(pd.keys()):
            e = pd[name] or {}
            rows = e.get('rows') or []
            print('  %s  count=%s  取样 %d 行' % (name, e.get('count'), len(rows)))
            for r in rows[:4]:
                ids = {k: v for k, v in r.items() if k in
                       ('playerId', 'avatarId', 'entityId', 'vehicleId', 'shipId',
                        'teamId', 'isBot', 'alive', 'isAlive')}
                vec = r.get('_vec') or {}
                mp = {k: v for k, v in vec.items() if 'mapPosition' in k}
                sp = {k: v for k, v in vec.items() if 'screenPosition' in k}
                other = {k: v for k, v in vec.items()
                         if 'mapPosition' not in k and 'screenPosition' not in k}
                line = []
                if ids:
                    line.append('ids=' + json.dumps(ids, ensure_ascii=False))
                if mp:
                    line.append('map=' + json.dumps(mp, ensure_ascii=False))
                if sp:
                    line.append('screen=' + json.dumps(sp, ensure_ascii=False))
                if other:
                    line.append('other=' + json.dumps(other, ensure_ascii=False))
                print('    ' + '  '.join(line)[:210])
            print()
            summary.setdefault('positions', {})[name] = {
                'count': e.get('count'),
                'sample': rows[:2],
            }

    # ---------- 4) 事件 ----------
    ep = os.path.join(d, 'probe_events.json')
    if os.path.isfile(ep):
        e = load(ep)
        detail = e.get('_detail') or {}
        ok = sorted([k for k, v in detail.items() if v == 'subscribed'])
        print('--- 4. 事件（%d 个可订阅）---' % len(ok))
        print('  %s' % ', '.join(ok))
        fired = [os.path.basename(x)[3:-4] for x in glob.glob(os.path.join(d, 'ev_*.log'))]
        fired = sorted(set(fired))
        print()
        print('  本局实际触发过的事件（%d 个）：%s' % (len(fired), ', '.join(fired) if fired else '(无)'))
        print()
        for name in fired[:20]:
            lp = os.path.join(d, 'ev_%s.log' % name)
            try:
                with open(lp, encoding='utf-8') as f:
                    first = f.readline().strip()
                print('    %-28s %s' % (name, first[:160]))
            except Exception:
                pass
        summary['events_subscribed'] = ok
        summary['events_fired'] = fired

    # ---------- 结论 ----------
    print()
    print('=' * 78)
    print('结论速览')
    print('=' * 78)
    hits = summary.get('player_key_hits') or {}
    for label in ('位置', '可见性', '血量', '配置', '航母', '瞄准', '环境'):
        h = hits.get(label) or []
        verdict = ('✅ 已拿到：' + ', '.join(h[:6])) if h else '❌ 没找到'
        print('  %-6s %s' % (label, verdict))

    if a.json:
        outp = os.path.join(d, 'probe_summary.json')
        try:
            with open(outp, 'w', encoding='utf-8') as f:
                json.dump(summary, f, ensure_ascii=False, indent=1)
            print()
            print('汇总已写出：%s' % outp)
        except Exception as ex:
            print('汇总写出失败：%s' % ex)
    return 0


if __name__ == '__main__':
    sys.exit(main())
