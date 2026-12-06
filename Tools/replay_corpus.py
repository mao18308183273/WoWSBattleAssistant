#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""replay_corpus.py —— 把《战舰世界》回放导出成「AI 学习语料」（JSONL，每行一局）。

================================================================================
一、这是什么
================================================================================
本脚本读取 `.wowsreplay`，为**每一局**产出**一行合法 JSON**，字段固定、数值已
四舍五入，适合：
  · 训练/微调（把一局压缩成一条结构化样本）
  · 检索（按船名/舰种/玩法标签筛"像这样的局"）
  · 统计分析（伤害分布、走位风格、生存时间……）

复用的已标定能力（不重复造轮子）：
  · `replay_live.ReplayStream`        —— 流式解密解包（按 1MB 分块喂，不整文件读）
  · `replay_live.build_links`         —— 回放 eid → {玩家名/敌我/船 id/实际配置}
  · `replay_live.snapshot`            —— 每舰血量/伤害/点亮/配置/阵容
  · `replay_live.parse_properties`    —— 血量曲线、累计伤害（prop 28/29/30）
  · `coord_scale.K_METERS`            —— 1 坐标单位 = 10 米（世界坐标单位，非米）

================================================================================
二、用法
================================================================================
    python replay_corpus.py                     # 扫描默认回放目录，全部导出
    python replay_corpus.py --limit 3           # 只导最新 3 局
    python replay_corpus.py --replay X.wowsreplay
    python replay_corpus.py --out corpus.jsonl  # 默认 Tools\\_corpus\\corpus.jsonl
    python replay_corpus.py --track-step 2      # 轨迹抽稀间隔（秒），默认 2

  默认回放目录：J:\\Games\\World_of_Warships_CN360\\replays
  可用环境变量 WOWS_PATH 覆盖（取 <WOWS_PATH>\\replays）。
  自动跳过 temp.wowsreplay。
  单局失败不会中断整体：异常写入 Tools\\_corpus\\failures.log，继续下一局。
  结束时打印：处理 N 局 / 成功 M / 失败 K / 总船数 / 高战标记数。

================================================================================
三、一行记录的结构（详见字段注释）
================================================================================
{
  "replay": "20261024_205825_xxx.wowsreplay",
  "map": "s06_Atoll",                    # header.mapDisplayName
  "scenario": "PCVO009_OP_02_02_...",    # header.scenario（剧本）
  "matchGroup": "pve",                   # pve / brawl / event / coop …
  "duration": 878.5,                     # 实际对局秒数 = 最后一个包的时间
  "ships": [ { ...见下... } ],
  "lineup": {"ally": [...], "enemy": [...]},   # header.vehicles 的权威名单
  "events": [{"t": 422.0, "type": "sink", ...}] # 只写有把握的：击沉
}

每艘船：
  name            玩家名（回放里就叫这个；AI 船可能是 IDS_xxx 本地化键）
  relation        0=自己 1=队友 2=敌方
  isBot           true/false；无法判定时 null（不猜）
  shipGlobalId    回放里的全局船 id（可去知识库查）
  shipNameZh      中文船名（Tools\\ship_names_zh.json / wows_ships_data_latest.json）
  shipType        舰种中文（战列舰/巡洋舰/驱逐舰/航空母舰/潜艇）
  level           等级 1..11
  config          实际配置（主炮/副炮/防空/鱼雷/船体/引擎/消耗品/雷达/舰载机）
  spawn           {t,x,z} 首次出现的位置（坐标单位，1 单位 = 10 米，见 coord_scale.K_METERS）
  track           [[t,x,z,yaw], ...] 抽稀后的轨迹
  hpCurve         [[t,hp], ...] 血量变化点（只记变化点，不记每个 tick）
  damageTaken     累计承受伤害
  damageDealt     累计造成伤害
  visible         局末是否被点亮（prop=20 的权威判定；判不了为 null）
  sunk / sunkAt   是否击沉 / 击沉时刻
  movement        {avgSpeedKn, turns, avgEnemyDistKm, style} 走位量化指标
  threatScore     0~1 威胁分（见下）
  tags            ["高战", "肉盾", "集火目标", "推进型", ...]

================================================================================
四、业务规则（全部只用回放内可得的客观指标，不联网）
================================================================================
1) 高战：damageDealt 位于全场前 30%（按名次，前 ceil(0.3*N) 名，且 >0）
2) 肉盾：damageTaken 位于全场前 30%（同上）
3) 集火目标：局末血量 < 30% 上限 且 造成伤害在前 30%
   血量上限优先取 roster 里的 maxHealth（权威）；没有则用血量曲线的最大值
   （曲线首个观测点可能已经被打过，因此这是保守估计）。
   注意：这一定义下被集火打死的船也会被标上（它确实是被集火的目标）。
4) 走位风格（用抽稀轨迹算三个指标）：
     avgSpeedKn        平均航速（节）= 轨迹总路程 / 时间跨度 × K_METERS × 1.9438
                       （K_METERS = 10 米/单位，见 coord_scale.py；不要写死数字，
                         这个常数历史上错过两次）
     turns             转向次数 = 累计航向变化 / 45°
     avgEnemyDistKm    与"最近对手"的平均直线距离（每采样点取全时间最近对手）
   判定顺序（先命中先归）：
     · 平均航速 < 5 节，或轨迹跨度 < 30 秒     → 守点型
     · 平均最近对手距离 ≥ 10 km                → 远程型
     · 平均最近对手距离 ≤ 8 km 且 前1/3→后1/3 距离缩小 ≥ 1 km → 推进型
     · 其余                                    → 游走型
5) threatScore = 0.6 × 伤害归一化 + 0.4 × 生存时间归一化
     · 伤害归一化   = damageDealt / 全场最高 damageDealt
     · 生存归一化   = 生存秒数 / 对局时长（生存秒数 = sunkAt 或最后一次出现）
   权重说明：伤害是"威胁"的主因（6 成），活得久才能持续输出（4 成）。
   这是启发式排序分，不是胜率预测。

================================================================================
五、已知边界（不要当成 bug 去"修"）
================================================================================
· 敌舰身份能不能查出来，取决于回放里有没有它的 avatar/entity 映射。
  战役/剧情（pve）里的 AI 波次船常常只有位置与血量，没有船 id →
  shipNameZh / shipType / level 一律写 null，**绝不编造**。
· 位置流里除了船还有飞机/固定物（无血量、无伤害），本脚本会把
  "既没身份、又没有血量/伤害记录"的实体过滤掉，避免污染"总船数"。
· 血量上限不在属性流里（prop 33 不是上限），必须靠 roster 或曲线推断。
· 坐标是回放坐标系（中心 0,0，x 东 z 北），要米就乘 coord_scale.K_METERS（10）。
"""

import argparse
import bisect
import glob
import json
import math
import os
import struct
import sys
import time
import traceback

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)

from replay_live import (          # 复用已标定的解析能力
    ReplayStream,
    build_links,
    snapshot,
    parse_properties,
    infer_pos_offset,
    PACKET_POSITION,
    PACKET_PLAYER_POSITION,
)
from coord_scale import K_METERS

# ------------------------------------------------------------------ 常量

DEFAULT_REPLAY_DIR = r'J:\Games\World_of_Warships_CN360\replays'
DEFAULT_OUT = os.path.join(HERE, '_corpus', 'corpus.jsonl')
FAIL_LOG = os.path.join(HERE, '_corpus', 'failures.log')
SHIP_DB = os.path.join(HERE, 'wows_ships_data_latest.json')
SHIP_NAMES_ZH = os.path.join(HERE, 'ship_names_zh.json')

CHUNK = 1024 * 1024                # 1MB 分块读，绝不 f.read() 整个文件
KNOTS_PER_MPS = 1.943844           # m/s → 节
TURN_UNIT_RAD = math.pi / 4        # "一次转向" = 45° 航向变化
TOP_RATIO = 0.30                   # 前 30%
LOW_HP_RATIO = 0.30                # 血量低于 30%

# 英文舰种 → 中文（wows_ships_data_latest.json 同时有 type/vtype，这里只做兜底）
TYPE_ZH = {
    'Battleship': '战列舰',
    'Cruiser': '巡洋舰',
    'Destroyer': '驱逐舰',
    'AirCarrier': '航空母舰',
    'Submarine': '潜艇',
}


# ------------------------------------------------------------------ 小工具

def _fnum(v, nd=1):
    """把数值规整成 nd 位小数；None / NaN / inf → None（保证 JSON 合法）。"""
    if v is None:
        return None
    try:
        x = float(v)
    except (TypeError, ValueError):
        return None
    if not math.isfinite(x):
        return None
    x = round(x, nd)
    return 0.0 if x == 0 else x       # 顺手消掉 -0.0


def _s(v):
    """字节/其它 → str，None 原样返回。"""
    if isinstance(v, bytes):
        try:
            return v.decode('utf-8')
        except Exception:
            return v.decode('latin-1', 'replace')
    return v if v is None else str(v)


def _ensure_dir(path):
    d = os.path.dirname(os.path.abspath(path))
    if d and not os.path.isdir(d):
        os.makedirs(d, exist_ok=True)


# ------------------------------------------------------------------ 舰船知识库

_SHIP_INDEX = None


def load_ship_index():
    """ship_id → {name(中文), type(中文舰种), tier(等级)}；查不到就是查不到。"""
    global _SHIP_INDEX
    if _SHIP_INDEX is not None:
        return _SHIP_INDEX

    idx = {}
    # 主源：wows_ships_data_latest.json（963 条，字段名已实测）：
    #   ship_id / name / type(英文) / vtype(中文) / tier / vlevel / nation
    try:
        with open(SHIP_DB, encoding='utf-8') as f:
            data = json.load(f)
        for it in data:
            if not isinstance(it, dict):
                continue
            sid = it.get('ship_id')
            if sid is None:
                continue
            try:
                sid = int(sid)
            except (TypeError, ValueError):
                continue
            typ = _s(it.get('vtype')) or TYPE_ZH.get(_s(it.get('type')))
            tier = it.get('tier')
            try:
                tier = int(tier) if tier is not None else None
            except (TypeError, ValueError):
                tier = None
            idx[sid] = {'name': _s(it.get('name')), 'type': typ, 'tier': tier}
    except Exception as e:
        print('[!] 读取船数据库失败（舰种/等级将写 null）：%s' % e, file=sys.stderr)

    # 备用：ship_names_zh.json 的值是 "中文名|等级|舰种|国家"
    try:
        with open(SHIP_NAMES_ZH, encoding='utf-8') as f:
            zh = json.load(f)
        for k, v in zh.items():
            try:
                sid = int(k)
            except (TypeError, ValueError):
                continue
            parts = str(v).split('|')
            name = parts[0] or None
            rec = idx.get(sid)
            if rec is None:
                tier = None
                typ = None
                if len(parts) > 1:
                    try:
                        tier = int(parts[1])
                    except (TypeError, ValueError):
                        tier = None
                if len(parts) > 2:
                    typ = parts[2] or None
                idx[sid] = {'name': name, 'type': typ, 'tier': tier}
            elif not rec.get('name'):
                rec['name'] = name
    except Exception as e:
        print('[!] 读取中文船名索引失败：%s' % e, file=sys.stderr)

    _SHIP_INDEX = idx
    return idx


def ship_meta(ship_index, ship_id):
    """返回 (中文名, 舰种, 等级)，查不到的位置给 None。"""
    if ship_id is None:
        return None, None, None
    try:
        rec = ship_index.get(int(ship_id))
    except (TypeError, ValueError):
        return None, None, None
    if not rec:
        return None, None, None
    return rec.get('name'), rec.get('type'), rec.get('tier')


# ------------------------------------------------------------------ 回放读取

def read_replay_stream(path, chunk=CHUNK):
    """流式喂入整局回放。1MB 一块，避免大回放一次性读爆内存。"""
    st = ReplayStream()
    with open(path, 'rb') as f:
        while True:
            buf = f.read(chunk)
            if not buf:
                break
            st.feed(buf)
            if st.error:
                break
    return st


def collect_tracks(st):
    """从包流里抽出每条实体的位置序列：{eid: [(t, x, z, yaw|None), ...]}。

    yaw 来自 0x25 Position 的 +32；0x24 PlayerPosition 没有 yaw，先留 None，
    抽稀后再用相邻位移补一个近似航向。
    """
    tracks = {}
    for ptype, ptime, body in st.packets:
        if ptype == PACKET_POSITION and len(body) >= 36:
            try:
                eid, = struct.unpack_from('<i', body, 0)
                x, _y, z = struct.unpack_from('<fff', body, 8)
                yaw = struct.unpack_from('<f', body, 32)[0]
            except struct.error:
                continue
            if not eid:
                continue
            tracks.setdefault(eid, []).append((float(ptime), float(x), float(z), float(yaw)))
        elif ptype == PACKET_PLAYER_POSITION and len(body) >= 32:
            try:
                e1, e2 = struct.unpack_from('<ii', body, 0)
                x, _y, z = struct.unpack_from('<fff', body, 8)
            except struct.error:
                continue
            for eid in (e1, e2):
                if eid:
                    tracks.setdefault(eid, []).append((float(ptime), float(x), float(z), None))
    return tracks


def downsample(points, step):
    """按时间桶抽稀：每个 step 秒的桶只保留**最后一个**观测（离桶尾最近的状态）。"""
    if not points:
        return []
    points.sort(key=lambda p: p[0])
    out = []
    cur_bucket = None
    for p in points:
        b = int(p[0] // step) if step > 0 else 0
        if b != cur_bucket:
            out.append(p)
            cur_bucket = b
        else:
            out[-1] = p          # 同一桶内后到的观测覆盖前一个
    return out


def fill_missing_yaw(points):
    """给 yaw 为 None 的点用相邻位移补一个近似航向（弧度，atan2(dz, dx)）。"""
    n = len(points)
    for i in range(n):
        if points[i][3] is not None:
            continue
        j = i + 1
        while j < n and points[j][3] is None and j - i < 4:
            j += 1
        if j < n and (j - i) >= 1:
            a, b = points[i], points[j]
        elif i > 0:
            a, b = points[i - 1], points[i]
        else:
            points[i] = (points[i][0], points[i][1], points[i][2], 0.0)
            continue
        dx, dz = b[1] - a[1], b[2] - a[2]
        if abs(dx) < 1e-9 and abs(dz) < 1e-9:
            points[i] = (points[i][0], points[i][1], points[i][2], 0.0)
        else:
            points[i] = (points[i][0], points[i][1], points[i][2], math.atan2(dz, dx))
    return points


def build_hp_curve(rec, max_points=600):
    """血量变化点 [[t,hp],...]：连续相同值只留一个，过长则均匀抽稀。

    同一时刻可能有多条属性包（分别扣血/回血），按四舍五入后的时间合并，
    保留该时刻**最后**一次观测，避免语料里出现重复时间点。
    """
    if not rec:
        return []
    raw = rec.get('health') or []
    out = []
    seen = {}
    last = None
    for t, h in raw:
        if last is not None and abs(h - last) < 0.05:
            continue
        key = _fnum(t, 1)
        row = [key, _fnum(h, 1)]
        if key in seen:                 # 同一时刻已有记录 → 覆盖为最新值
            out[seen[key]] = row
        else:
            seen[key] = len(out)
            out.append(row)
        last = h
    if len(out) > max_points:
        k = int(math.ceil(len(out) / float(max_points)))
        thinned = out[::k]
        if thinned[-1] is not out[-1]:
            thinned.append(out[-1])
        out = thinned
    return out


# ------------------------------------------------------------------ 轨迹指标

def _path_metrics(samples):
    """轨迹 → (总路程(坐标单位), 时间跨度秒, 累计航向变化弧度)。"""
    dist = 0.0
    yaw_total = 0.0
    for i in range(1, len(samples)):
        a, b = samples[i - 1], samples[i]
        dist += math.hypot(b[1] - a[1], b[2] - a[2])
        ya, yb = a[3], b[3]
        if ya is None or yb is None:
            continue
        d = abs(yb - ya) % (2 * math.pi)
        if d > math.pi:
            d = 2 * math.pi - d
        yaw_total += d
    span = (samples[-1][0] - samples[0][0]) if len(samples) >= 2 else 0.0
    return dist, span, yaw_total


def nearest_opponent_series(samples, opponents, max_gap=4.0):
    """每个采样点 → 到"最近对手"的直线距离（坐标单位）；找不到返回 []。

    对手轨迹按时间排序，用 bisect 取时间最近的一个点；超过 max_gap 秒的不算。
    """
    if not opponents:
        return []
    times = [[p[0] for p in tr] for tr in opponents]
    out = []
    for t, x, z, _yaw in samples:
        best = None
        for tr, ts in zip(opponents, times):
            i = bisect.bisect_left(ts, t)
            for j in (i - 1, i):
                if 0 <= j < len(tr):
                    p = tr[j]
                    if abs(p[0] - t) > max_gap:
                        continue
                    d = math.hypot(p[1] - x, p[2] - z)
                    if best is None or d < best:
                        best = d
        if best is not None:
            out.append(best)
    return out


def classify_style(avg_speed_kn, turns, avg_dist_km, advance_km, span):
    """走位风格判定（规则见模块文档第四节，纯客观阈值）。"""
    if span < 30 or avg_speed_kn is None or avg_speed_kn < 5.0:
        return '守点型'
    if avg_dist_km is None:
        return '游走型'
    if avg_dist_km >= 10.0:
        return '远程型'
    if avg_dist_km <= 8.0 and advance_km is not None and advance_km >= 1.0:
        return '推进型'
    return '游走型'


# ------------------------------------------------------------------ 单局导出

def replay_record(path, ship_index, track_step=2.0):
    """解析一局，返回 (record, info)。失败抛异常，由调用方记录。"""
    fname = os.path.basename(path)
    st = read_replay_stream(path)
    if st.error:
        raise RuntimeError('解析失败：%s' % st.error)
    if not st.header:
        raise RuntimeError('回放头为空（文件可能不完整）')

    header = st.header
    # 身份链只算一次，之后 snapshot 复用，避免重复 unpickle
    by_avatar, by_entity = build_links(st)
    snap = snapshot(st, (by_avatar, by_entity))
    props = parse_properties(st)
    tracks = collect_tracks(st)
    off = infer_pos_offset([int(e) for e in tracks], by_avatar)

    duration = _fnum(snap.get('clock'), 1) or 0.0
    if duration <= 0:
        duration = _fnum(header.get('duration'), 1) or 0.0

    # roster（EntityMethod 里的 Player 记录）里有权威的 isBot / maxHealth
    roster = {}
    try:
        from replay_live import extract_roster
        roster = extract_roster(st) or {}
    except Exception:
        roster = {}

    # ---- 1. 每艘船的轨迹/血量曲线 ----
    raw_ships = []
    for item in snap.get('ships') or []:
        eid = item.get('eid')
        if eid is None:
            continue
        pts = downsample(tracks.get(eid) or [], track_step)
        pts = fill_missing_yaw(pts)
        rec = props.get(eid) or props.get(eid - off) or {}

        curve = build_hp_curve(rec)
        dd = _fnum(item.get('damageDealt'), 1) or 0.0
        dt_taken = _fnum(item.get('damageTaken'), 1) or 0.0
        info = by_avatar.get(eid - off) or {}
        max_hp = None
        is_bot = None
        ent_id = info.get('entityId')
        if ent_id is not None and ent_id in roster:
            rr = roster[ent_id] or {}
            is_bot = rr.get('isBot')
            if isinstance(is_bot, bool) is False:
                is_bot = None if is_bot is None else bool(is_bot)
            try:
                max_hp = float(rr['maxHealth']) if rr.get('maxHealth') else None
            except (TypeError, ValueError):
                max_hp = None

        raw_ships.append({
            'eid': eid,
            'item': item,
            'info': info,
            'track': pts,
            'curve': curve,
            'damageDealt': dd,
            'damageTaken': dt_taken,
            'maxHp': max_hp,
            'hp': _fnum(item.get('health'), 1),
            'isBot': is_bot,
        })

    # ---- 2. 过滤"不是船"的实体（飞机/固定物：没身份、没血量、没伤害）----
    def _is_ship(s):
        if s['info'].get('rawName') or s['item'].get('name') or s['item'].get('shipGlobalId'):
            return True
        if s['curve']:
            return True
        return bool(s['damageDealt'] > 0 or s['damageTaken'] > 0)

    ships = [s for s in raw_ships if _is_ship(s)]

    # ---- 3. 伤害前 30% 的阈值（按名次，不是按数值分位）----
    n = len(ships)
    top_k = int(math.ceil(TOP_RATIO * n)) if n else 0
    dd_sorted = sorted((s['damageDealt'] for s in ships), reverse=True)
    dt_sorted = sorted((s['damageTaken'] for s in ships), reverse=True)
    dd_cut = dd_sorted[min(top_k, len(dd_sorted)) - 1] if top_k and dd_sorted else float('inf')
    dt_cut = dt_sorted[min(top_k, len(dt_sorted)) - 1] if top_k and dt_sorted else float('inf')
    dd_max = dd_sorted[0] if dd_sorted else 0.0

    # ---- 4. 逐舰组装 ----
    by_eid = {s['eid']: s for s in ships}
    out_ships = []
    n_elite = 0
    for s in ships:
        item = s['item']
        eid = s['eid']
        relation = item.get('relation')
        if relation is None:
            relation = 2 if not s['info'] else s['info'].get('relation')
        ship_gid = item.get('shipGlobalId')
        if ship_gid is None:
            ship_gid = s['info'].get('shipGlobalId')
        if ship_gid is not None:
            try:
                ship_gid = int(ship_gid)
            except (TypeError, ValueError):
                ship_gid = None

        name = _s(item.get('name')) or _s(s['info'].get('rawName')) or None
        name_zh, ship_type, level = ship_meta(ship_index, ship_gid)

        # isBot：roster 权威值优先；否则看 AI 的本地化键名（IDS_ 开头）
        is_bot = s['isBot']
        if is_bot is None and name:
            is_bot = True if name.startswith('IDS_') else None

        # ---- 轨迹 ----
        track = [[_fnum(p[0], 1), _fnum(p[1], 1), _fnum(p[2], 1),
                  _fnum(p[3], 3) if p[3] is not None else 0.0]
                 for p in s['track']]
        spawn = None
        if track:
            spawn = {'t': track[0][0], 'x': track[0][1], 'z': track[0][2]}

        # ---- 生存时间 / 击沉 ----
        sunk_at = None
        for t, h in s['curve']:
            if h is not None and h <= 0.01:
                sunk_at = t
                break
        if sunk_at is None and item.get('sunk'):
            sunk_at = _fnum(item.get('last_t'), 1)
        sunk = bool(sunk_at is not None)
        survival_s = duration if not sunk else min(sunk_at, duration)

        # ---- 走位指标：只跟"过滤后仍是船"的对手比 ----
        opponents = [by_eid[e]['track'] for e in by_eid
                     if e != eid
                     and (by_eid[e]['item'].get('relation') in (0, 1))
                     != (relation in (0, 1))
                     and by_eid[e]['track']]
        dist_units, span, yaw_total = _path_metrics(s['track'])
        avg_speed_kn = None
        if span > 1.0:
            avg_speed_kn = (dist_units / span) * K_METERS * KNOTS_PER_MPS
        turns = int(yaw_total / TURN_UNIT_RAD) if yaw_total else 0

        dser = nearest_opponent_series(s['track'], opponents)
        avg_dist_km = None
        advance_km = None
        if dser:
            avg_dist_km = (sum(dser) / len(dser)) * K_METERS / 1000.0
            if len(dser) >= 6:
                k = max(1, len(dser) // 3)
                head = sum(dser[:k]) / k
                tail = sum(dser[-k:]) / k
                advance_km = (head - tail) * K_METERS / 1000.0

        style = classify_style(avg_speed_kn, turns, avg_dist_km, advance_km, span)

        # ---- 标签 ----
        tags = []
        is_top_damage = s['damageDealt'] > 0 and s['damageDealt'] >= dd_cut
        is_top_tank = s['damageTaken'] > 0 and s['damageTaken'] >= dt_cut
        if is_top_damage:
            tags.append('高战')
            n_elite += 1
        if is_top_tank:
            tags.append('肉盾')
        # 血量低于 30%（上限优先 roster.maxHealth，其次曲线最大观测值）
        max_hp = s['maxHp']
        if max_hp is None and s['curve']:
            max_hp = max((h for _t, h in s['curve'] if h is not None), default=None)
        end_hp = s['hp']
        if end_hp is None and s['curve']:
            end_hp = s['curve'][-1][1]
        if (max_hp and end_hp is not None and max_hp > 0
                and end_hp < LOW_HP_RATIO * max_hp and is_top_damage):
            tags.append('集火目标')
        tags.append(style)

        # ---- 威胁分 ----
        dmg_norm = (s['damageDealt'] / dd_max) if dd_max > 0 else 0.0
        surv_norm = (survival_s / duration) if duration > 0 else 0.0
        threat = 0.6 * max(0.0, min(1.0, dmg_norm)) + 0.4 * max(0.0, min(1.0, surv_norm))

        config = {k: _s(v) for k, v in (item.get('config') or {}).items() if v}

        out_ships.append({
            'name': name,
            'relation': relation,
            'isBot': is_bot,
            'shipGlobalId': ship_gid,
            'shipNameZh': name_zh,
            'shipType': ship_type,
            'level': level,
            'config': config,
            'spawn': spawn,
            'track': track,
            'hpCurve': s['curve'],
            'damageTaken': _fnum(s['damageTaken'], 1),
            'damageDealt': _fnum(s['damageDealt'], 1),
            'visible': item.get('visible') if isinstance(item.get('visible'), bool) else None,
            'sunk': sunk,
            'sunkAt': _fnum(sunk_at, 1),
            'movement': {
                'avgSpeedKn': _fnum(avg_speed_kn, 1),
                'turns': turns,
                'avgEnemyDistKm': _fnum(avg_dist_km, 1),
                'advanceKm': _fnum(advance_km, 1),
                'style': style,
            },
            'threatScore': _fnum(threat, 3),
            'tags': tags,
        })

    # ---- 5. 阵容（header.vehicles，权威）----
    lineup = {'ally': [], 'enemy': []}
    for info in by_entity.values():
        rel = info.get('relation')
        gid = info.get('shipGlobalId')
        try:
            gid = int(gid) if gid is not None else None
        except (TypeError, ValueError):
            gid = None
        nm, typ, lvl = ship_meta(ship_index, gid)
        entry = {
            'name': _s(info.get('rawName')),
            'shipGlobalId': gid,
            'shipNameZh': nm,
            'shipType': typ,
            'level': lvl,
            'relation': rel,
        }
        lineup['ally' if rel in (0, 1) else 'enemy'].append(entry)

    # ---- 6. 事件：只写有把握的（击沉，来自血量归零）----
    events = []
    for s in ships:
        t0 = None
        for t, h in s['curve']:
            if h is not None and h <= 0.01:
                t0 = t
                break
        if t0 is not None:
            ev = {'t': _fnum(t0, 1), 'type': 'sink',
                  'eid': s['eid'],
                  'name': _s(s['item'].get('name')),
                  'shipGlobalId': s['item'].get('shipGlobalId')}
            events.append(ev)
    events.sort(key=lambda e: e['t'] or 0)

    record = {
        'replay': fname,
        'map': _s(snap.get('map')) or _s(header.get('mapDisplayName')) or None,
        'scenario': _s(snap.get('scenario')) or _s(header.get('scenario')) or None,
        'matchGroup': _s(snap.get('matchGroup')) or _s(header.get('matchGroup')) or None,
        'duration': _fnum(duration, 1),
        'ships': out_ships,
        'lineup': lineup,
        'events': events,
    }
    info_out = {'ships': len(out_ships), 'elite': n_elite, 'dropped': len(raw_ships) - len(ships)}
    return record, info_out


# ------------------------------------------------------------------ 批量 / CLI

def list_replays(replay_dir, limit=None):
    """按修改时间倒序列出回放（跳过 temp.wowsreplay）。"""
    files = [f for f in glob.glob(os.path.join(replay_dir, '*.wowsreplay'))
             if 'temp.wowsreplay' not in os.path.basename(f).lower()]
    files.sort(key=lambda p: os.path.getmtime(p), reverse=True)
    return files[:limit] if limit else files


def _fail(msg):
    _ensure_dir(FAIL_LOG)
    with open(FAIL_LOG, 'a', encoding='utf-8') as f:
        f.write('[%s] %s\n' % (time.strftime('%Y-%m-%d %H:%M:%S'), msg))


def main(argv=None):
    try:
        sys.stdout.reconfigure(encoding='utf-8', errors='replace')
        sys.stderr.reconfigure(encoding='utf-8', errors='replace')
    except Exception:
        pass

    ap = argparse.ArgumentParser(
        description='把 .wowsreplay 导出成 JSONL 语料（每行一局）',
        formatter_class=argparse.RawDescriptionHelpFormatter,
        epilog=__doc__.split('二、用法')[-1][:1200])
    ap.add_argument('--replay', action='append', default=None,
                    help='指定单局回放路径（可重复多次）')
    ap.add_argument('--dir', default=None,
                    help='回放目录（默认 %s）' % DEFAULT_REPLAY_DIR)
    ap.add_argument('--limit', type=int, default=None, help='只导最新 N 局')
    ap.add_argument('--out', default=DEFAULT_OUT,
                    help='输出 JSONL 路径（默认 Tools\\_corpus\\corpus.jsonl）')
    ap.add_argument('--track-step', type=float, default=2.0,
                    help='轨迹抽稀间隔秒（默认 2）')
    args = ap.parse_args(argv)

    ship_index = load_ship_index()
    if not ship_index:
        print('[!] 舰船知识库为空，舰种/等级将全部为 null', file=sys.stderr)

    if args.replay:
        files = list(args.replay)
    else:
        replay_dir = args.dir or os.environ.get('WOWS_REPLAY_DIR')
        if not replay_dir:
            base = os.environ.get('WOWS_PATH')
            replay_dir = os.path.join(base, 'replays') if base else DEFAULT_REPLAY_DIR
        if not os.path.isdir(replay_dir):
            print('[×] 回放目录不存在：%s' % replay_dir)
            return 2
        files = list_replays(replay_dir, args.limit)

    if not files:
        print('[×] 没有找到回放文件')
        return 2

    _ensure_dir(args.out)
    _ensure_dir(FAIL_LOG)

    ok = fail = total_ships = total_elite = 0
    t_start = time.time()
    step = max(0.2, args.track_step)

    print('[*] 回放 %d 局 → %s' % (len(files), args.out))
    with open(args.out, 'w', encoding='utf-8', newline='\n') as fout:
        for i, path in enumerate(files, 1):
            base = os.path.basename(path)
            t0 = time.time()
            try:
                rec, info = replay_record(path, ship_index, step)
                line = json.dumps(rec, ensure_ascii=False)
                fout.write(line + '\n')
                fout.flush()
                ok += 1
                total_ships += info['ships']
                total_elite += info['elite']
                print('  [%2d/%2d] √ %-52s 船 %2d（丢 %d） 高战 %d  %.1fs'
                      % (i, len(files), base[:52], info['ships'], info['dropped'],
                         info['elite'], time.time() - t0))
            except Exception as e:
                fail += 1
                detail = '%s | %s: %s\n%s' % (base, type(e).__name__, e,
                                              traceback.format_exc(limit=4))
                _fail(detail)
                print('  [%2d/%2d] × %-52s %s: %s'
                      % (i, len(files), base[:52], type(e).__name__, str(e)[:80]))

    elapsed = time.time() - t_start
    print('\n==== 统计 ====')
    print('  处理 %d 局  成功 %d  失败 %d' % (len(files), ok, fail))
    print('  总船数 %d  高战标记 %d' % (total_ships, total_elite))
    print('  输出 %s' % os.path.abspath(args.out))
    if fail:
        print('  失败详情 %s' % FAIL_LOG)
    print('  用时 %.1fs' % elapsed)
    return 0 if fail == 0 else 1


if __name__ == '__main__':
    sys.exit(main())
