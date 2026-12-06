# -*- coding: utf-8 -*-
"""修航速差分：实测 158 节的两个根因（dt 假设过小、mapPosition 可能是视口归一化）。"""
import io

P = r'C:\Users\mao_z\Downloads\WoWSBattleAssistant\GameMods\WowsBAProbe\Main.py'
s = io.open(P, encoding='utf-8-sig', newline='').read()

old = """        out = []
        for eid, (x, y) in cur.items():
            prev = _live_prev_pos.get(eid)
            if prev is None:
                continue
            dx = (x - prev[0]) * size_m
            dy = (y - prev[1]) * size_m      # 地图 y 向下(south)
            dist = (dx * dx + dy * dy) ** 0.5
            if dist < 1.0:
                continue
            v_ms = dist / dt
            # 屏幕/地图坐标：x 东为正，y 南为正 → 航向角 0=北，顺时针
            import math as _m
            hdg = (_m.degrees(_m.atan2(dx, -dy)) + 360.0) % 360.0
            out.append({'id': eid, 'v': round(v_ms * 1.94384, 1), 'hdg': round(hdg, 0)})
        _live_prev_pos = cur
        return out"""

new = """        out = []
        import math as _m
        for eid, (x, y) in cur.items():
            prev = _live_prev_pos.get(eid)
            if prev is None:
                continue
            # 【2026-11-01 修复：158 节的根因】
            # 1) dt 原来写死 LIVE_INTERVAL=5s，但 _run_live 实际可能被事件触发得更密，
            #    dt 变小 → 速度被放大。改成用真实时间差（_live_prev_ts）。
            # 2) mapPosition 可能是"视口归一化"（小地图放大后同样位移的 Δx 变大），
            #    于是放大截图时算出的速度会成倍虚高。做法：
            #    · 只在 Δx/Δy 归一化差 < 0.15 时才信（一次性大跳视为不可信）；
            #    · 速度上限 55 节（WoWS 最快驱逐也就 55 节上下），超过就只给航向、不给速度。
            dx_n = x - prev[0]
            dy_n = y - prev[1]
            nd = (dx_n * dx_n + dy_n * dy_n) ** 0.5
            hdg = (_m.degrees(_m.atan2(dx_n, -dy_n)) + 360.0) % 360.0
            if nd < 0.0005:
                continue
            if nd > 0.15:
                # 疑似缩放跳变：只报航向，速度标 0 表示不可信
                out.append({'id': eid, 'v': 0.0, 'hdg': round(hdg, 0)})
                continue
            v_ms = nd * size_m / max(dt, 0.5)
            v_kn = v_ms * 1.94384
            if v_kn > 55.0:
                out.append({'id': eid, 'v': 0.0, 'hdg': round(hdg, 0)})
                continue
            out.append({'id': eid, 'v': round(v_kn, 1), 'hdg': round(hdg, 0)})
        _live_prev_pos = cur
        return out"""

assert old in s, 'anchor missing'
s = s.replace(old, new, 1)

# dt 用真实时间差
old2 = """    global _live_prev_pos
    cur = {}"""
new2 = """    global _live_prev_pos, _live_prev_ts
    import time as _t
    now_t = _t.time()
    dt = max(0.5, now_t - (_live_prev_ts if _live_prev_ts else now_t - LIVE_INTERVAL))
    _live_prev_ts = now_t
    cur = {}"""
assert old2 in s
s = s.replace(old2, new2, 1)

# 字段定义
old3 = "_live_prev_pos = {}"
new3 = "_live_prev_pos = {}\n_live_prev_ts = 0.0"
assert old3 in s
s = s.replace(old3, new3, 1)

io.open(P, 'w', encoding='utf-8-sig', newline='').write(s)
print('patched')
