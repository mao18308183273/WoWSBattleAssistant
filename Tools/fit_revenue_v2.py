# -*- coding: utf-8 -*-
"""收益拟合 v2：加入 模式/胜负/时长/绶带/基础收益 等特征，提高 R²。"""
import io, json, os, glob

PROBE = r'J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods\WowsBAProbe'
OUT = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant\Tools\revenue_fit_v2.json'

def g(o, *p):
    for k in p:
        if not isinstance(o, dict): return None
        o = o.get(k)
        if o is None: return None
    return o if isinstance(o, (int, float)) else None

def rib(tag):
    try:
        d = json.load(io.open(os.path.join(PROBE, 'ribbons_%s.json' % tag), encoding='utf-8'))
        c = d.get('counts') or {}
        return float(d.get('total') or 0), float(len(c))
    except Exception:
        return 0.0, 0.0

rows = []
for f in sorted(glob.glob(os.path.join(PROBE, 'stats_*.json'))):
    try:
        d = json.load(io.open(f, encoding='utf-8'))
        a = (d.get('args') or [{}])[0]
        me, pd, cm = a.get('me') or {}, a.get('privateData') or {}, a.get('common') or {}
        cr = g(pd, 'init_economics', 'credits')
        if cr is None: continue
        tag = os.path.basename(f)[6:-5]
        mods = g(pd, 'base_economics', 'credits_modifiers', 'sum') or 0.0
        spend = g(pd, 'base_economics', 'spendings', 'credits_sum') or 0.0
        basics = g(pd, 'base_economics', 'credits_basics', 'sum') or 0.0
        rt, rk = rib(tag)
        rows.append(dict(file=os.path.basename(f), damage=g(me, 'damage_etc') or 0.0,
                         kills=g(me, 'ships_killed') or 0.0, ribbons=rt, ribbonKinds=rk,
                         basics=basics, duration=float(cm.get('duration_sec') or 0),
                         win=float(cm.get('win_type_id') or 0),
                         finalCredits=cr + mods + spend,
                         baseExp=g(pd, 'base_economics', 'base_exp') or 0.0,
                         spend=spend, mods=mods, creditsBase=cr))
    except Exception as e:
        print('skip', os.path.basename(f), e)

def fit(rows, key, feats):
    n = len(feats) + 1
    if len(rows) < n + 1: return None
    A = [[0.0]*(n+1) for _ in range(n)]
    for r in rows:
        x = [1.0]+[r[f] for f in feats]; y = r[key]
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
    xs = [[1.0]+[r[f] for f in feats] for r in rows]; ys = [r[key] for r in rows]
    ybar = sum(ys)/len(ys)
    pred = [sum(c*x for c, x in zip(coef, xx)) for xx in xs]
    ssr = sum((y-p)**2 for y, p in zip(ys, pred)); sst = sum((y-ybar)**2 for y in ys)
    return dict(features=['const']+feats, coef=[round(c,4) for c in coef],
                r2=round(1-ssr/sst, 4) if sst > 1e-9 else None,
                rmse=round((ssr/len(ys))**0.5, 1),
                resid=[round(y-p) for y, p in zip(ys, pred)])

res = {'samples': len(rows), 'rows': rows}
for name, key, feats in [
    ('credits_base', 'finalCredits', ['damage', 'kills']),
    ('credits_v2', 'finalCredits', ['damage', 'kills', 'ribbons', 'basics', 'duration']),
    ('credits_v3', 'creditsBase', ['damage', 'kills', 'ribbons', 'basics', 'duration']),
    ('exp_v2', 'baseExp', ['damage', 'kills', 'ribbons', 'duration']),
]:
    res[name] = fit(rows, key, feats)
io.open(OUT, 'w', encoding='utf-8').write(json.dumps(res, ensure_ascii=False, indent=1, default=str))
print('samples', len(rows))
for k in ('credits_base', 'credits_v2', 'credits_v3', 'exp_v2'):
    v = res.get(k)
    if v: print('%-12s R2=%.3f RMSE=%-9.0f %s' % (k, v['r2'], v['rmse'], v['coef']))
print('→', OUT)
