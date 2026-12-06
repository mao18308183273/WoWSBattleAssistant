# -*- coding: utf-8 -*-
"""mapPosition -> 世界坐标 的稳健标定（v3）。

前两版的问题：
  v1 只有 2 点、且 id 必须相同 → 拟合退化，S 估成 6059（错）
  v2 用 mapBorder 固定 span，Z 轴吻合（误差 ≤6 单位），但 X 轴两点都挤在地图西缘，
     没有杠杆，scale/offset 分不开，出现 ~80 单位的假偏移

本版做法：
  1. span 由回放头 `mapBorder`（形如 "10x10_brawl"）换算：span = km*1000/K_METERS
     ★ K_METERS = 10（1 世界单位 = 10 米），所以 10x10 的图 span 正好是 1000 单位，
       与 Tools/_gamedata/data/map_sizes.json 里 space_size=1000 完全对上；
       若取旧的 8.15 会得到 1226.99 这种非整数，和尺寸表对不上 —— 这就是本脚本
       反证 K_METERS 的用处之一。
  2. 用 **Z 轴** 对齐时间（Z 已验证可靠）：对每个候选时刻 t，把模组每个点的
     pred_z 与回放所有舰的 z 做最近邻匹配，取匹配数最多、误差最小的 t
  3. 在最优 t 上，用**所有**匹配上的 (mapX, world_x) 做最小二乘，同时解 scale 与 offset
     —— 点数一多，X 方向就有杠杆，能真正验证 scale 是否等于 span

仅读文件，不碰游戏。ASCII 输出。
"""
import io
import json
import re
import struct
import sys
from collections import defaultdict

sys.path.insert(0, ".")
import replay_live as rl
from coord_scale import K_METERS

REPLAY = sys.argv[1] if len(sys.argv) > 1 else \
    r"J:\Games\World_of_Warships_CN360\replays\20261024_204225_PASB209-Delaware_e04_Halloween_2018.wowsreplay"
POS = sys.argv[2] if len(sys.argv) > 2 else \
    r"J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods\WowsBAProbe\p204224_t45_pos.json"

st = rl.ReplayStream()
with open(REPLAY, "rb") as f:
    while True:
        chunk = f.read(1 << 20)
        if not chunk:
            break
        st.feed(chunk)

h = st.header or {}
border = str(h.get("mapBorder") or "")
m = re.match(r"(\d+)\s*x\s*(\d+)", border)
print("replay : %s" % REPLAY.rsplit("\\", 1)[-1])
print("border : %r  map: %r" % (border, h.get("mapName")))
if not m:
    print("!! cannot parse mapBorder")
    sys.exit(0)
span = (float(m.group(1)) + float(m.group(2))) / 2.0 * 1000.0 / K_METERS
print("span   : %.1f world units  (%.1f km, K=%.3f)" % (span, span * K_METERS / 1000.0, K_METERS))

# ---------- 模组点：vehicle + minimapMarker 的归一化坐标（去重） ----------
d = json.load(io.open(POS, encoding="utf-8"))
pts = []
seen = set()
for coll in ("vehicle", "vehicleInfo", "minimapMarker"):
    for r in (d.get(coll) or {}).get("rows") or []:
        mp = r.get("mapPosition")
        if not mp:
            continue
        key = (round(mp["x"], 6), round(mp["y"], 6))
        if key in seen:
            continue
        seen.add(key)
        pts.append((key[0], key[1]))
print("mod points (unique): %d" % len(pts))
for i, (mx, my) in enumerate(pts):
    print("   #%d map=(%.6f, %.6f)" % (i, mx, my))

# ---------- 回放：所有舰的坐标序列 ----------
seq = defaultdict(list)
clock = 0.0
for ptype, pt, body in st.packets:
    if pt > clock:
        clock = pt
    if ptype != rl.PACKET_POSITION or len(body) < 33:
        continue
    eid = struct.unpack_from("<i", body, 0)[0]
    x, y, z = struct.unpack_from("<fff", body, 8)
    if eid:
        seq[eid].append((pt, x, z))
print("replay ships: %d  duration=%.1fs" % (len(seq), clock))


def interp(s, t):
    if t <= s[0][0]:
        return s[0][1], s[0][2]
    if t >= s[-1][0]:
        return s[-1][1], s[-1][2]
    lo, hi = 0, len(s) - 1
    while hi - lo > 1:
        mid = (lo + hi) // 2
        if s[mid][0] <= t:
            lo = mid
        else:
            hi = mid
    t0, x0, z0 = s[lo]
    t1, x1, z1 = s[hi]
    dt = t1 - t0 or 1e-9
    r = (t - t0) / dt
    return x0 + (x1 - x0) * r, z0 + (z1 - z0) * r


# ---------- 用 Z 轴对齐时间 ----------
best = None
t = 0.0
tstep = 1.0
while t <= clock:
    frame = [(eid, interp(s, t)) for eid, s in seq.items() if s]
    if not frame:
        t += tstep
        continue
    for sy in (1, -1):
        pairs = []
        for (mx, my) in pts:
            pz = (my - 0.5) * span * sy
            cand = min(frame, key=lambda kv: abs(kv[1][1] - pz))
            dz = abs(cand[1][1] - pz)
            if dz <= 40.0:          # 40 世界单位 = 400 米，足够区分不同舰
                pairs.append((mx, my, cand[0], cand[1][0], cand[1][1], dz))
        score = (len(pairs), -sum(p[5] for p in pairs))
        if pairs and (best is None or score > best[0]):
            best = (score, t, sy, pairs)
    t += tstep

if not best:
    print("\n!! Z-alignment failed: no frame matched")
    sys.exit(0)

score, t_best, sy, pairs = best
print("\n=== Z alignment ===")
print("t=%.1fs  sign_y=%d  matched=%d/%d  sum|dz|=%.1f"
      % (t_best, sy, len(pairs), len(pts), -score[1]))

# ---------- 用匹配上的点解 X 的 scale+offset ----------
if len(pairs) >= 2:
    xs = [(p[0], p[3]) for p in pairs]     # (mapX, world_x)
    n = float(len(xs))
    sx = sum(p[0] for p in xs)
    syy = sum(p[1] for p in xs)
    sxx = sum(p[0] * p[0] for p in xs)
    sxy = sum(p[0] * p[1] for p in xs)
    den = n * sxx - sx * sx
    if abs(den) > 1e-9:
        a = (n * sxy - sx * syy) / den
        b = (syy - a * sx) / n
        resid = sum((a * p[0] + b - p[1]) ** 2 for p in xs) / n
        print("\n=== X fit (scale + offset) ===")
        print("  world_x = %.2f * mapX + %.2f   rmse=%.1f units (%.0f m)"
              % (a, b, resid ** 0.5, resid ** 0.5 * K_METERS))
        print("  compare a with span %.1f  -> ratio %.3f" % (span, a / span))
        print("  implied map centre at mapX=%.4f" % (-b / a if a else 0))
else:
    print("\n!! not enough matched points for X fit")

print("\n=== pairs ===")
for p in pairs:
    print("  map=(%.6f,%.6f) eid=%-9d world=(%.1f,%.1f) dz=%.1f" % p)
