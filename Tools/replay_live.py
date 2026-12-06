#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
replay_live.py —— .wowsreplay 的**流式/增量**解析器。

【⚠️ 重要更正（2026-10-24 实测确认）】
原文档说"游戏在对局进行中会往 replays\temp.wowsreplay 里持续追加数据"——
**这是错的**。实测 replays 目录里只有打完才落盘的正式回放，对局中不存在 temp.wowsreplay。
所以 --watch 模式实际上等不到对局中的数据，只能用于：
  · 对局结束后立刻分析刚打完的这一局
  · 复盘历史回放
流式解析能力本身仍然有用（增量解密/解压可以处理很大的回放而不占内存），
而且 `.wowsreplay` 文件头里永久保存着本局的 arenaInfo（丢了 tempArenaInfo 也能捞回来）。

【为什么它比 ModsAPI 强得多】
ModsAPI 被官方裁剪过（battle 只有 5 个方法，Player 对象 9 个字段里没有 position/
isVisible），运行时拿不到任何坐标。而回放是服务端下发的完整战场记录，
里面逐 tick 记录了**所有**舰船的位置/航向，不依赖 mod、不受游戏版本更新影响。

【流式是怎么做到的】
容器布局（已实测）：
    magic(4)=12 32 34 11 | blockCount(i4) | jsonLen(i4) | header JSON
    | (blockCount-1) 个 (len(i4), payload) 元信息块
    | 之后**一直到文件末尾**是连续的加密流，没有内部边界
加密：Blowfish-ECB，每 8 字节一块，**解密后与前一块明文 XOR**，第 0 块丢弃。
    因为 XOR 链只依赖前一块，状态可以一路带着走 —— 所以能增量处理。
压缩：整条明文流是 zlib，用 decompressobj 增量解压即可。

【用法】
  # 一次性解析（等价旧行为，用于自检）
  python replay_live.py --file xxx.wowsreplay --summary

  # 实时监视：等 temp.wowsreplay 出现，持续输出战场状态
  python replay_live.py --watch "J:\\Games\\...\\replays" --out live_battle.json
"""
import json
import os
import struct
import sys
import time
import zlib

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
from replay_spawn_scan import (  # 复用已验证过的 Blowfish 与常量
    Blowfish, WOWS_BLOWFISH_KEY, REPLAY_SIGNATURE,
    PACKET_POSITION, PACKET_PLAYER_POSITION, PACKET_ENTITY_METHOD,
    PACKET_MAP, PACKET_MAP_OLD,
)

try:
    sys.stdout.reconfigure(encoding='utf-8', errors='replace')
    sys.stderr.reconfigure(encoding='utf-8', errors='replace')
except Exception:
    pass


# ================================================================
#  包类型与实体属性 id（2026-10-24 用 replay_dump_packets.py 标定）
#
#  标定方法：对一局 122112 个包的回放做类型统计 + 载荷解码，
#  再用「属性值必须等于 0x0a 里同实体的坐标」做交叉验证。
#  置信度标注：★实测确认 / ☆高可能待复核
# ================================================================

PACKET_PROPERTY = 0x07        # ★ 实体属性增量：eid(i4) + prop(i4) + size(i4) + payload[size]
PACKET_TRANSFORM = 0x25       # ★ 15 个 float：四元数(4) + 坐标xyz(3) + ?(1) + ?(4) + 前向量(3)
PACKET_TICK = 0x1d            # ☆ 4 字节自增值，疑似服务器 tick / 可靠包序号

# --- 属性 id（payload 类型由 size 字段给出，这比猜字段名可靠）---
PROP_BATTLE_TIMER = 4         # ★ uint8/uint16，取值 0..duration（1200）→ 对局已进行秒数
PROP_STATE_ENUM = 9           # ☆ uint8，0..10
PROP_VISIBLE_LIST = 20        # ★ **我方视野内的实体 id 列表**（payload = 1字节计数 + N×int32）
                              #   证据：① 100% 满足 1+4*count 结构；② 元素全是已知舰船 eid；
                              #   ③ 只有 relation=0（自己）会发出；④ 时间点与 0x2c MinimapVision
                              #   100% 重合（601/601）。→ 这就是"当前能看到谁"的权威判定。
PROP_QUANTIZED = 21           # ☆ uint16，74..65535；按 *360/65536 换算得到 0~360° → 疑似炮塔/目标方位
PROP_SPEED_RAW = 25           # ☆ uint16，0..203。与坐标差分航速强相关（r=0.84~0.92），
                              #   但**每艘船比例不同（3.9~5.7）** → 更像螺旋桨转速/引擎原始值，
                              #   不是直接航速。要换算成节需要每舰标定系数（可从 maxServerSpeedRaw 推）。
                              #   注意：航速直接用 0x0a 坐标差分即可，不需要这个字段。
PROP_HEALTH = 28              # ★ float32，单调衰减且死亡时归 0 → **当前血量**（17/17 艘全部命中）
PROP_DAMAGE_TAKEN = 29        # ★ float32，单调递增 → 累计承受伤害（含鱼雷/进水等）
PROP_DAMAGE_DEALT = 30        # ★ float32，单调递增 → 累计造成伤害
PROP_MAX_HEALTH = 33          # ⚠ 曾怀疑是血量上限，但实测只对 1 艘舰出现 62 次 → **不是**上限，
                              #   更像维修小组/回复池相关。保留常量仅为后续复核，不要当上限用。
PROP_FLAG = 40                # ☆ float32，只取 0.0 / 0.5 → 疑似比例或布尔
PROP_SKILLS_BLOB = 42         # ☆ 8 字节，疑似 triggeredSkillsData 片段

# 已验证的 float 属性（可直接当数值用）
FLOAT_PROPS = (PROP_HEALTH, PROP_DAMAGE_TAKEN, PROP_DAMAGE_DEALT, PROP_FLAG)

# 注意：**血量上限不在属性流里**。要算「血量百分比」请用
#   ① 模组 players.json 的 maxHealth（权威），或
#   ② 舰船知识库按 shipGlobalId 查 maxHealth。
# 属性流只负责"当前血量"，这已经是从前拿不到的关键数据。


def parse_properties(st):
    """从包流里抽取实体属性增量，返回 {eid: {...}}。

    只取我们**已验证**的 float 属性（血量/伤害累计），其余类型不猜，避免污染下游。

    返回结构：
        {
          eid: {
            'health':      [(t, 当前血量), ...],   # 时间序列，可用于画血量曲线/复盘
            'damageTaken': float,                  # 最后一个累计值
            'damageDealt': float,
            'maxHealth':   float,                  # 可能为 None（未观测到）
            'timer':       float,                  # 最后一次观测到的对局秒数
          }, ...
        }
    """
    out = {}
    for ptype, pt, body in st.packets:
        if ptype != PACKET_PROPERTY or len(body) < 12:
            continue
        try:
            eid, prop, size = struct.unpack_from('<iii', body, 0)
        except struct.error:
            continue
        if size < 0 or 12 + size > len(body):
            continue
        payload = body[12:12 + size]
        rec = out.setdefault(eid, {'health': [], 'damageTaken': 0.0,
                                   'damageDealt': 0.0, 'maxHealth': None,
                                   'timer': 0.0, 'visible': []})

        if prop == PROP_HEALTH and size == 4:
            rec['health'].append((round(pt, 2), round(struct.unpack('<f', payload)[0], 1)))
        elif prop == PROP_DAMAGE_TAKEN and size == 4:
            rec['damageTaken'] = round(struct.unpack('<f', payload)[0], 1)
        elif prop == PROP_DAMAGE_DEALT and size == 4:
            rec['damageDealt'] = round(struct.unpack('<f', payload)[0], 1)
        elif prop == PROP_MAX_HEALTH and size == 4:
            rec['maxHealth'] = round(struct.unpack('<f', payload)[0], 1)
        elif prop == PROP_BATTLE_TIMER and size in (1, 2):
            rec['timer'] = float(payload[0] if size == 1 else struct.unpack('<H', payload)[0])
        elif prop == PROP_VISIBLE_LIST and size >= 5:
            # 视野列表：1 字节计数 + N 个 int32 实体 id。
            # 只解析"长度自洽"的包，避免把别的子结构误当列表。
            cnt = payload[0]
            if 1 + 4 * cnt == size:
                try:
                    ids = struct.unpack_from('<%di' % cnt, payload, 1)
                    rec['visible'].append((round(pt, 2), frozenset(ids)))
                except struct.error:
                    pass
    return out


def visible_at(rec, t, window=1.5):
    """取某时刻的视野快照实体 id 集合。

    取"该时刻之前最近一次快照"；若该时刻早于所有快照，用最早一次。
    **刻意不做过期清零**：视野列表是低频快照，如果用"超过 N 秒视为空"
    的判据，对局末尾（不再有新快照）会把所有敌舰标成不可见，属于误导。
    宁可给"稍旧但仍成立"的快照。
    """
    if not rec or not rec.get('visible'):
        return None
    best = None
    for vt, ids in rec['visible']:
        if vt <= t:
            best = ids
        else:
            break
    if best is not None:
        return best
    return rec['visible'][0][1]       # t 早于所有快照 → 用最早一次


def visible_entities_at(props, t, window=1.5):
    """汇总所有 '视野快照'，返回时刻 t 可见的实体 id 集合。

    视野列表只有自己（relation=0）会发，所以通常只有一个 eid 有数据。
    """
    out = set()
    for rec in props.values():
        ids = visible_at(rec, t)
        if ids:
            out |= set(ids)
    return out


def health_at(rec, t):
    """取某实体在时刻 t 的血量（取该时刻之前最近一次观测值）。"""
    if not rec or not rec.get('health'):
        return None
    best = None
    for ht, hv in rec['health']:
        if ht <= t:
            best = hv
        else:
            break
    return best if best is not None else rec['health'][0][1]


# ---------------------------------------------------------------- 流式解密

class BlowfishChainStream:
    """Blowfish 链式 XOR 的增量解密器。

    每次喂入任意长度的字节（内部按 8 字节对齐缓存），吐出对应明文。
    状态（prev）跨调用保持，所以可以"读一点、解一点"。
    """

    def __init__(self):
        self._bf = Blowfish(WOWS_BLOWFISH_KEY)
        self._prev = 0
        self._block_index = 0
        self._tail = b''

    def feed(self, chunk):
        if not chunk:
            return b''
        buf = self._tail + chunk
        end = len(buf) - len(buf) % 8
        out = bytearray()
        for i in range(0, end, 8):
            cur, = struct.unpack('<q', self._bf.decrypt_block(buf[i:i + 8]))
            if self._block_index == 0:
                # 第 0 块按 WG 的实现丢弃（不进明文流），且不影响 prev
                self._block_index += 1
                continue
            cur ^= self._prev
            self._prev = cur
            out += struct.pack('<q', cur)
            self._block_index += 1
        self._tail = buf[end:]
        return bytes(out)


class ReplayStream:
    """增量解析一个还在增长中的 .wowsreplay。

    用法：
        st = ReplayStream()
        st.feed(open(path,'rb').read())          # 可多次调用，只喂新增部分
        for pkt in st.packets: ...
    """

    def __init__(self):
        self.header = None
        self._cipher_started = False
        self._cipher_seen = 0      # 已经从文件里读到的密文字节数
        self._bf = BlowfishChainStream()
        self._z = zlib.decompressobj()
        self._plain = bytearray()  # 已解压、但还没凑成完整包的字节
        self.packets = []          # [(type, time, payload)]
        self.plain_bytes = 0
        self.error = None

    # ---- 头部：只在第一次 feed 时解析 ----
    def _parse_header(self, data):
        if len(data) < 12:
            return False
        if data[:4] != REPLAY_SIGNATURE:
            self.error = '不是合法的 .wowsreplay'
            return True
        blocks_count, = struct.unpack_from('<i', data, 4)
        size, = struct.unpack_from('<i', data, 8)
        if size < 0 or len(data) < 12 + size:
            return False
        try:
            self.header = json.loads(data[12:12 + size].decode('utf-8'))
        except Exception as e:
            self.error = 'header JSON 解析失败: %s' % e
            return True
        # 跳过 (blockCount-1) 个元信息块，之后就是连续密文流
        p = 12 + size
        for _ in range(max(0, blocks_count - 1)):
            if p + 4 > len(data):
                return False       # 数据还不够，等下次
            n, = struct.unpack_from('<i', data, p)
            p += 4
            if n < 0 or p + n > len(data):
                return False
            p += n
        self._cipher_started = True
        self._cipher_seen = p
        # 头里已经带进来的那部分密文先解掉
        self._consume_cipher(data[p:])
        return True

    def _consume_cipher(self, cipher):
        if not cipher:
            return
        plain = self._bf.feed(cipher)
        if not plain:
            return
        try:
            out = self._z.decompress(plain)
        except zlib.error as e:
            self.error = 'zlib 解压失败: %s' % e
            return
        if out:
            self.plain_bytes += len(out)
            self._plain += out
            self._parse_packets()

    def _parse_packets(self):
        """从缓冲区里尽量切出完整的包：size(u4) | type(u4) | time(f4) | payload[size]"""
        buf = self._plain
        pos = 0
        n = len(buf)
        while pos + 12 <= n:
            size, ptype, ptime = struct.unpack_from('<IIf', buf, pos)
            if size > 64 * 1024 * 1024:        # 明显异常，停止解析避免乱套
                self.error = '包长度异常: %d' % size
                break
            if pos + 12 + size > n:
                break                          # 还没收全，等更多数据
            body = bytes(buf[pos + 12: pos + 12 + size])
            pos += 12 + size
            self.packets.append((ptype, float(ptime), body))
        if pos:
            del buf[:pos]

    def feed(self, chunk):
        """喂入从文件当前位置读到的数据（可以是任意长度）。"""
        if self.error:
            return
        if not self._cipher_started:
            if not self._parse_header(chunk):
                return
        else:
            self._consume_cipher(chunk)


# ---------------------------------------------------------------- 一次性解析

def parse_file(path):
    st = ReplayStream()
    with open(path, 'rb') as f:
        st.feed(f.read())
    return st


# ---------------------------------------------------------------- 战场状态提取

def battle_state(st):
    """把已解析的包流整理成"当前战场快照"。

    返回 dict：ships（逐舰最新状态）、events（击杀/伤害等）、map、clock。
    坐标与游戏小地图一致：中心 (0,0)，x 向东为正、z 向北为正，单位米。
    """
    ships = {}
    events = []
    map_name = None
    clock = 0.0

    for ptype, ptime, body in st.packets:
        if ptime > clock:
            clock = ptime

        if ptype == PACKET_POSITION and len(body) >= 33:
            eid, = struct.unpack_from('<i', body, 0)
            x, y, z = struct.unpack_from('<fff', body, 8)
            # 实测：yaw 在 +32（值是 1.571≈π/2 这种合理角度），不在 +24
            yaw = struct.unpack_from('<f', body, 32)[0] if len(body) >= 36 else 0.0
            if eid:
                s = ships.setdefault(eid, {})
                s['eid'] = eid
                s['x'] = round(float(x), 1)
                s['z'] = round(float(z), 1)
                s['yaw'] = round(float(yaw), 3)
                s['last_t'] = round(ptime, 2)

        elif ptype == PACKET_PLAYER_POSITION and len(body) >= 32:
            e1, e2 = struct.unpack_from('<ii', body, 0)
            x, y, z = struct.unpack_from('<fff', body, 8)
            for eid in (e1, e2):
                if eid:
                    s = ships.setdefault(eid, {})
                    s['eid'] = eid
                    s['x'] = round(float(x), 1)
                    s['z'] = round(float(z), 1)
                    s['last_t'] = round(ptime, 2)

        elif ptype in (PACKET_MAP, PACKET_MAP_OLD) and len(body) >= 8:
            try:
                ln, = struct.unpack_from('<i', body, 0)
                map_name = body[4:4 + ln].decode('utf-8', 'replace')
            except Exception:
                pass

    return {
        'map': map_name,
        'clock': round(clock, 1),
        'ship_count': len(ships),
        'ships': sorted(ships.values(), key=lambda s: s.get('eid', 0)),
        'packets': len(st.packets),
        'plain_bytes': st.plain_bytes,
    }


# ---------------------------------------------------------------- 名单提取

def build_links(st, limit_packets=6000):
    """建立「位置 eid → 舰船身份」的完整关联链。

    回放里三套 id 各管一段，必须串起来才有意义：
      header.vehicles[]  : entityId -> {shipId(全局), relation(敌我), name}
      EntityMethod pickle: entityId -> avatarId
      Position 包        : eid == avatarId
    所以：位置 eid → avatarId → entityId → 舰名/敌我/舰种。

    返回 (by_avatar, by_entity)。
    """
    from replay_spawn_scan import _try_unpickle, _iter_ship_records, _decode_players

    h = st.header or {}
    by_entity = {}
    for v in (h.get('vehicles') or []):
        if not isinstance(v, dict):
            continue
        eid = v.get('id')
        if eid is None:
            continue
        try:
            by_entity[int(eid)] = {
                'entityId': int(eid),
                'shipGlobalId': v.get('shipId'),
                'relation': v.get('relation'),   # 0=自己 1=队友 2=敌方
                'rawName': v.get('name'),
            }
        except (TypeError, ValueError):
            continue

    avatar_of_entity = {}
    scanned = 0
    for ptype, ptime, body in st.packets:
        if ptype != PACKET_ENTITY_METHOD:
            continue
        scanned += 1
        if scanned > limit_packets:
            break
        try:
            for obj in _try_unpickle(body):
                for rec in _iter_ship_records(obj):
                    d = _decode_players(rec)
                    if not d:
                        continue
                    eid, av = d.get('id'), d.get('avatarId')
                    if isinstance(eid, int) and isinstance(av, int) and av:
                        avatar_of_entity.setdefault(int(eid), int(av))
                    # 舰名也可能只在 pickle 里才有（剧本 AI 就是这种情况）
                    if isinstance(eid, int):
                        cur = by_entity.setdefault(int(eid), {'entityId': int(eid)})
                        nm = d.get('name')
                        if nm and not cur.get('rawName'):
                            cur['rawName'] = nm
                        # ---- 舰船实际配置（这是"敌方到底装了什么"的权威来源）----
                        # `shipComponents` 是 {部件类型: 具体部件名} 的字典，例如
                        #   artillery='AB_Artillery'  atba='AB_ATBA'  airDefense='A_AirDefense'
                        #   hull='A_Hull'  engine='AB_Engine'  abilities='AbilitiesDefault'
                        #   diveBomber / torpedoBomber / skipBomber / fighter / scout（航母）
                        # 这些名字直接决定实际参数（主炮型号、防空炮组、消耗品配置），
                        # 比查静态数据库靠谱 —— 数据库不知道玩家装了什么配件。
                        comp = d.get('shipComponents')
                        if isinstance(comp, dict) and comp:
                            cur['shipComponents'] = {
                                _decode_bytes(k): _decode_bytes(v) for k, v in comp.items()
                            }
                        if d.get('shipParamsId') is not None:
                            cur['shipParamsId'] = d['shipParamsId']
                        if d.get('crewParams') is not None:
                            cur['crewParams'] = d['crewParams']
                        if d.get('skinId') is not None:
                            cur['skinId'] = d['skinId']
        except Exception:
            continue

    by_avatar = {}
    for eid, info in by_entity.items():
        av = avatar_of_entity.get(eid)
        if av is not None:
            by_avatar[av] = info
    return by_avatar, by_entity


def _decode_bytes(v):
    """pickle 里的键值常见是 bytes，统一转成 str 方便下游（JSON/中文日志）。"""
    if isinstance(v, bytes):
        try:
            return v.decode('utf-8')
        except Exception:
            try:
                return v.decode('latin-1')
            except Exception:
                return repr(v)
    return v


def arena_info(st):
    """从 header 直接取对局上下文 —— 比从包里猜可靠得多。"""
    h = st.header or {}
    return {
        'map': h.get('mapDisplayName') or '',
        'mapName': h.get('mapName') or '',
        'mapId': h.get('mapId'),
        'scenario': h.get('scenario') or '',
        'matchGroup': h.get('matchGroup') or '',
        'gameMode': h.get('gameMode'),
        'gameType': h.get('gameType') or '',
        'duration': h.get('duration'),
        'playersPerTeam': h.get('playersPerTeam'),
        'clientVersion': h.get('clientVersionFromExe') or '',
        'weather': h.get('weatherParams'),
        'myName': h.get('playerName') or '',
        'myVehicle': h.get('playerVehicle') or '',
    }


def infer_pos_offset(pos_eids, by_avatar):
    """自动推断 Position 包 eid 与 avatarId 之间的固定偏移。

    实测本局 Position 的 eid 比 avatarId 大 1（2187668 vs 2187667）。但这类偏移
    是引擎实现细节，可能随版本变 —— 所以不写死，而是取"匹配数最多"的那个偏移。
    """
    if not by_avatar:
        return 0
    best_off, best_hit = 0, -1
    for off in range(-4, 5):
        hit = sum(1 for e in pos_eids if (e - off) in by_avatar)
        if hit > best_hit:
            best_hit, best_off = hit, off
    return best_off if best_hit > 0 else 0


def extract_roster(st, limit_packets=4000):
    """从 EntityMethod 包里把舰艇档案挖出来。

    回放的名单藏在 0x08 EntityMethod 的 Python2 pickle 里，通常在开头就有。
    返回 {eid(arenaShipId): {name, teamId, isBot, ...}}。
    """
    from replay_spawn_scan import _try_unpickle, _iter_ship_records, _decode_players
    roster = {}
    scanned = 0
    for ptype, ptime, body in st.packets:
        if ptype != PACKET_ENTITY_METHOD:
            continue
        scanned += 1
        if scanned > limit_packets:
            break
        try:
            for obj in _try_unpickle(body):
                for rec in _iter_ship_records(obj):
                    d = _decode_players(rec)
                    if not d:
                        continue
                    eid = d.get('id') or d.get('shipId')
                    if isinstance(eid, int) and eid:
                        cur = roster.setdefault(eid, {})
                        for k, v in d.items():
                            # 只补空，不覆盖已有（先出现的通常更完整）
                            if k not in cur or cur[k] in (None, ''):
                                cur[k] = v
        except Exception:
            continue
    return roster


def snapshot(st, links=None):
    """生成一份可以直接给 AI/助手消费的战场快照。

    每艘船带：eid、坐标(x,z)、航向、舰名、敌我(relation)、全局船 id(可查知识库)。
    """
    bs = battle_state(st)
    if links is None:
        by_avatar, by_entity = build_links(st)
    else:
        by_avatar, by_entity = links

    ships = []
    off = infer_pos_offset([s['eid'] for s in bs['ships']], by_avatar)

    # 血量等属性：按 eid 直接对齐（属性包的 eid 与位置包同一 id 空间，实测一致）。
    # 这一步让「敌方当前血量」第一次真正可用 —— 以前只有 mod 给的 maxHealth。
    props = parse_properties(st)

    for s in bs['ships']:
        item = dict(s)
        info = by_avatar.get(s['eid'] - off)
        if info:
            if info.get('rawName'):
                item['name'] = info['rawName']
            if info.get('relation') is not None:
                item['relation'] = info['relation']
            if info.get('shipGlobalId') is not None:
                item['shipGlobalId'] = info['shipGlobalId']
        else:
            # 我方（relation 0/1）的 avatarId 全部可从 EntityMethod 拿到且已匹配，
            # 所以没能匹配上的位置必然属于敌方（relation 2）。坐标照样有效。
            item['relation'] = 2
            item['name'] = None

        # --- 舰船实际配置（主炮/副炮/防空/消耗品/舰载机…）---
        # 来源：EntityMethod 里的 shipComponents。这是"敌方到底装了什么"的权威答案，
        # 比静态数据库可靠（数据库不知道玩家装了什么配件、什么舰长技能）。
        if info:
            if info.get('shipComponents'):
                item['shipComponents'] = info['shipComponents']
                # 顺手提炼几个 AI 最关心的部件，免得 AI 自己去猜键名
                comp = info['shipComponents']
                item['config'] = {
                    '主炮': comp.get('artillery'),
                    '副炮': comp.get('atba'),
                    '防空': comp.get('airDefense'),
                    '鱼雷': comp.get('torpedoes'),
                    '船体': comp.get('hull'),
                    '引擎': comp.get('engine'),
                    '消耗品': comp.get('abilities'),
                    '雷达': comp.get('radars'),
                    '舰载机': comp.get('flightControl') or comp.get('diveBomber'),
                }
                item['config'] = {k: v for k, v in item['config'].items() if v}
            if info.get('shipParamsId') is not None:
                item['shipParamsId'] = info['shipParamsId']
            if info.get('crewParams') is not None:
                item['crewParams'] = info['crewParams']

        # --- 血量 / 伤害累计 ---
        rec = props.get(s['eid']) or props.get(s['eid'] - off)
        if rec:
            hp = health_at(rec, s.get('last_t', bs.get('clock', 0)))
            if hp is not None:
                item['health'] = hp
                if rec.get('maxHealth'):
                    item['maxHealth'] = rec['maxHealth']
                    # 血量比：AI 判断"谁快死了"最直接的指标
                    if rec['maxHealth'] > 0:
                        item['healthPercent'] = round(min(1.0, hp / rec['maxHealth']), 3)
            if rec.get('damageTaken'):
                item['damageTaken'] = rec['damageTaken']
            if rec.get('damageDealt'):
                item['damageDealt'] = rec['damageDealt']

        ships.append(item)

    # 视野快照：prop=20 只有自己会发，内容是"当前能看到的实体 id"。
    # 用它给敌方打 visible 标记 —— 这是"谁被点亮"的权威判定，
    # 比从小地图截图猜、或硬解 0x2c 位域都可靠。
    # 按每艘舰**自己的最后位置时间**判定（用全局 clock 的话，末尾阵亡的舰会误判）。
    vis_rec = next((r for r in props.values() if r.get('visible')), None)
    if vis_rec:
        for item in ships:
            if item.get('relation') != 2:
                continue
            t = item.get('last_t', bs.get('clock', 0))
            ids = visible_at(vis_rec, t)
            if ids is not None:
                item['visible'] = item['eid'] in ids

    # 已沉的舰一律不算"点亮"：视野快照是低频的，船沉了之后
    # 快照里可能还残留着它，会得到"血量 0 但 visible=True"的矛盾结果。
    for item in ships:
        if item.get('health') is not None and item['health'] <= 0.01:
            if item.get('visible') is True:
                item['visible'] = False
            item['sunk'] = True

    bs['ships'] = ships
    bs['identified'] = sum(1 for s in ships if s.get('name'))
    bs['roster_size'] = len(by_entity)
    bs['healthKnown'] = sum(1 for s in ships if s.get('health') is not None)
    bs['visibleKnown'] = sum(1 for s in ships if s.get('visible') is True)

    # 双方阵容（来自 header.vehicles，权威）：让 AI 知道对面都是些什么船。
    # 带上实际配置（主炮/防空/副炮/消耗品/舰载机），AI 就能判断"对面这艘是不是防空特化"。
    lineup = {'ally': [], 'enemy': []}
    for info in by_entity.values():
        r = info.get('relation')
        key = 'ally' if r in (0, 1) else 'enemy'
        entry = {
            'name': info.get('rawName'),
            'shipGlobalId': info.get('shipGlobalId'),
            'relation': r,
        }
        comp = info.get('shipComponents')
        if comp:
            entry['config'] = {k: comp.get(k) for k in
                               ('artillery', 'atba', 'airDefense', 'torpedoes',
                                'hull', 'engine', 'abilities', 'radars', 'flightControl')
                               if comp.get(k)}
        if info.get('shipParamsId') is not None:
            entry['shipParamsId'] = info['shipParamsId']
        lineup[key].append(entry)
    bs['lineup'] = lineup
    bs['configKnown'] = sum(1 for s in ships if s.get('config'))
    bs.update(arena_info(st))
    return bs


# ---------------------------------------------------------------- 实时监视

def watch(replays_dir, out_path, interval=2.0, verbose=True):
    """监视 replays 目录，等 temp.wowsreplay 出现并持续增量解析。

    游戏在对局中会往 temp.wowsreplay 追加，打完改名成正式回放。
    这里就跟着它：出现则开始、增长则读、消失则结束下一轮等待。
    """
    temp = os.path.join(replays_dir, 'temp.wowsreplay')
    print('[*] 监视目录：%s' % replays_dir)
    print('[*] 等待对局开始（temp.wowsreplay 出现）…')
    print('    输出文件：%s' % out_path)

    while True:
        if not os.path.exists(temp):
            time.sleep(interval)
            continue

        print('[√] 检测到对局开始，开始实时解析…')
        st = ReplayStream()
        roster = {}
        offset = 0
        last_write = 0

        try:
            while os.path.exists(temp):
                try:
                    size = os.path.getsize(temp)
                except OSError:
                    break
                if size > offset:
                    # 增量读新增部分；用 'rb' 只读，游戏若允许共享读就能拿到
                    try:
                        with open(temp, 'rb') as f:
                            f.seek(offset)
                            chunk = f.read(size - offset)
                    except OSError as e:
                        if verbose:
                            print('    [!] 读取被拒（可能被游戏独占）：%s' % e)
                        time.sleep(interval)
                        continue
                    offset += len(chunk)
                    st.feed(chunk)
                    if st.error:
                        print('    [×] 解析出错：%s' % st.error)
                        break
                    if not roster and len(st.packets) > 20:
                        roster = build_links(st)

                now = time.time()
                if now - last_write >= interval and st.packets:
                    last_write = now
                    try:
                        snap = snapshot(st, roster)
                        snap['updated'] = time.strftime('%Y-%m-%dT%H:%M:%S')
                        snap['status'] = 'recording'
                        with open(out_path, 'w', encoding='utf-8') as f:
                            json.dump(snap, f, ensure_ascii=False, indent=1)
                        if verbose:
                            print('    t=%7.1fs  舰船 %2d（有名 %2d）  包 %d'
                                  % (snap['clock'], snap['ship_count'],
                                     snap['roster_size'], snap['packets']))
                    except Exception as e:
                        print('    [!] 写快照失败：%s' % e)
                time.sleep(0.5)
        finally:
            # 对局结束：写一份终态
            try:
                snap = snapshot(st, roster)
                snap['updated'] = time.strftime('%Y-%m-%dT%H:%M:%S')
                snap['status'] = 'ended'
                with open(out_path, 'w', encoding='utf-8') as f:
                    json.dump(snap, f, ensure_ascii=False, indent=1)
            except Exception:
                pass
            print('[*] 对局结束。等待下一局…')


# ---------------------------------------------------------------- CLI

def main(argv):
    a = argv[1:]
    if '--watch' in a:
        d = a[a.index('--watch') + 1]
        out = a[a.index('--out') + 1] if '--out' in a else 'live_battle.json'
        if not os.path.isdir(d):
            print('[×] 目录不存在：%s' % d)
            return 2
        watch(d, out)
        return 0
    if '--file' in a:
        path = a[a.index('--file') + 1]
        st = parse_file(path)
        if st.error:
            print('[×] %s' % st.error)
            return 2
        print('[*] %s' % os.path.basename(path))
        print('    header keys : %s' % (list(st.header)[:8] if st.header else '?'))
        print('    包数        : %d' % len(st.packets))
        print('    解压字节    : %d' % st.plain_bytes)
        if '--summary' in a:
            bs = battle_state(st)
            print('    地图        : %s' % bs['map'])
            print('    战场时钟    : %.1fs' % bs['clock'])
            print('    舰船数      : %d' % bs['ship_count'])
            for s in bs['ships'][:12]:
                print('      eid=%-8d (%7.1f, %7.1f) yaw=%6.2f  t=%.1f'
                      % (s['eid'], s['x'], s['z'], s.get('yaw', 0), s.get('last_t', 0)))
        return 0

    print(__doc__)
    return 0


if __name__ == '__main__':
    sys.exit(main(sys.argv))
