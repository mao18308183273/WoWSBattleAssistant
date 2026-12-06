# -*- coding: utf-8 -*-
"""收益拟合：从探针 stats_*.json 抽取 (特征→真实收益) 做最小二乘。"""
import io, json, os, glob

PROBE = r'J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods\WowsBAProbe'
OUT = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant\Tools\revenue_fit.json'

def g(o, *p):
    for k in p:
        if not isinstance(o, dict): return None
        o = o.get(k)
        if o is None: return None
    return o if isinstance(o, (int, float)) else None

rows = []
for f in sorted(glob.glob(os.path.join(PROBE, 'stats_*.json'))):
    try:
        d = json.load(io.open(f, encoding='utf-8'))
        a = (d.get('args') or [{}])[0]
        me, pd = a.get('me') or {}, a.get('privateData') or {}
        cr = g(pd, 'init_economics', 'credits')
        if cr is None: continue
        mods = g(pd, 'base_economics', 'credits_modifiers', 'sum') or 0.0
        spend = g(pd, 'base_economics', 'spendings', 'credits_sum') or 0.0
        rows.append(dict(file=os.path.basename(f), creditsBase=cr, mods=mods, spend=spend,
                         finalCredits=cr + mods + spend,
                         baseExp=g(pd, 'base_economics', 'base_exp') or 0.0,
                         damage=g(me, 'damage_etc') or 0.0, kills=g(me, 'ships_killed') or 0.0,
                         taken=g(me, 'received_damage_etc') or 0.0,
                         prem=pd.get('is_premium'), pt=pd.get('premium_type')))
    except Exception as e:
        print('skip', os.path.basename(f), e)

def fit(rows, key, feats):
    if len(rows) < len(feats) + 1: return None
    n = len(feats) + 1
    A = [[0.0]*(n+1) for _ in range(n)]
    for r in rows:
        x = [1.0] + [r[f] for f in feats]
        y = r[key]
        for i in range(n):
            for j in range(n): A[i][j] += x[i]*x[j]
            A[i][n] += x[i]*y
    for i in range(n):
        p = max(range(i, n), key=lambda k: abs(A[k][i]))
        if abs(A[p][i]) < 1e-12: return None
        A[i], A[p] = A[p], A[i]
        pv = A[i][i]
        for j in range(i, n+1): A[i][j] /= pv
        for k in range(n):
            if k == i: continue
            f = A[k][i]
            for j in range(i, n+1): A[k][j] -= f*A[i][j]
    coef = [A[i][n] for i in range(n)]
    xs = [[1.0]+[r[f] for f in feats] for r in rows]
    ys = [r[key] for r in rows]
    ybar = sum(ys)/len(ys)
    pred = [sum(c*x for c, x in zip(coef, xx)) for xx in xs]
    ssr = sum((y-p)**2 for y, p in zip(ys, pred)); sst = sum((y-ybar)**2 for y in ys)
    r2 = 1 - ssr/sst if sst > 1e-9 else None
    return dict(coef=coef, r2=r2, resid=[round(y-p, 1) for y, p in zip(ys, pred)])

res = {'samples': len(rows), 'rows': rows}
if rows:
    res['credits_fit'] = fit(rows, 'finalCredits', ['damage', 'kills'])
    res['exp_fit'] = fit(rows, 'baseExp', ['damage', 'kills'])
    res['credits_per_damage'] = (sum(r['finalCredits'] for r in rows) /
                                 sum(r['damage'] for r in rows)) if sum(r['damage'] for r in rows) else None
    res['spend_per_taken'] = (sum(r['spend'] for r in rows) /
                              sum(r['taken'] for r in rows)) if sum(r['taken'] for r in rows) else None
io.open(OUT, 'w', encoding='utf-8').write(json.dumps(res, ensure_ascii=False, indent=1, default=str))
print('samples', len(rows))
for r in rows[:12]:
    print(' %-26s dmg=%-8.0f kills=%-3.0f 战斗所得=%-8.0f 加成=%-7.0f 支出=%-9.0f 最终=%-8.0f 经验=%-6.0f 高账=%s'
          % (r['file'], r['damage'], r['kills'], r['creditsBase'], r['mods'], r['spend'], r['finalCredits'], r['baseExp'], r['prem']))
print('credits_fit', json.dumps(res.get('credits_fit'), ensure_ascii=False))
print('exp_fit', json.dumps(res.get('exp_fit'), ensure_ascii=False))
print('credits_per_damage', res.get('credits_per_damage'), 'spend_per_taken', res.get('spend_per_taken'))
print('→', OUT)
