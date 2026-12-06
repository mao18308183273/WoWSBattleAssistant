# -*- coding: utf-8 -*-
# WowsBAProbe —— 深度字段探测器（一次性摸底用）
#
# 【为什么需要它】
# 我们之前以为 ModsAPI 被裁得只剩 5 个方法，但从社区模组源码里实证到
# `battle` 至少有 15+ 个方法（getPlayerInfo / getSelfHoopRanging / getAmmoParams …），
# 而且 `dhcomponents/` 下有 600+ 个 UI 数据组件。**字段清单是加密 .pyc，读不了**，
# 所以唯一可靠的办法是：进一局，把能 getattr 到的全部落盘。
#
# 【它做什么】
# 进对局后分几个时间点（3s / 15s / 40s）各跑一轮，dump：
#   1. battle 模块所有候选方法的存在性与返回值形状
#   2. battle.getPlayerInfo(pid) 的完整结构（含 shipGameData / shipConfig 的键）
#   3. battle.getSelfHoopRanging() / getAmmoParams() / getAmmoModifiers() 的字段
#   4. 100+ 个候选 dataHub 集合（getEntityCollections / getSingleEntity）的字段
#   5. 订阅 80+ 个候选事件，记录**哪些真存在**以及**回调参数签名**
# 输出到本模组目录（不写 data 子目录，避免沙箱建目录失败）。
#
# 【沙箱约束（实测）】
#   * 禁 os / json / sys / threading；可用 xml, copy, struct, Keys, Math, datetime, re, math, time, array
#   * open(path,'a') 被拦，只能 'w' 整写
#   * dir() 对部分 API 对象返回 []，但 **对普通对象和组件通常可用**，所以先试 dir()
#   * API 通过 builtins 注入，无需 import
#
# 用法：装到 res_mods\PnFMods\WowsBAProbe\Main.py，进一局（训练房最快），
#      打完后读同目录下的 probe_*.json / probe_events.log。

API_VERSION = 'API_v1.0'
MOD_NAME = 'WowsBAProbe'

# ---------- 必须显式 import time ----------
# 踩过的坑：ModsAPI 的沙箱**不会**把 time 注入 builtins，虽然文档说白名单里有。
# 之前直接调 time.time() 导致：
#   NameError: global name 'time' is not defined
# 而 _poll 外层是 try/except，于是轮询静默死掉、所有日志时间显示成 '?'，
# 排查了好几轮才发现。HidingTimer 也是靠 `import time` 才用上时间的。
try:
    import time
except Exception:
    time = None

# ---------- 路径（无 os 模块，靠 __file__ 推导）----------
try:
    _mf = __file__
    _mod_dir = _mf.rsplit('\\', 1)[0] if '\\' in _mf else _mf.rsplit('/', 1)[0]
except Exception:
    _mod_dir = ''

# 直接写模组根目录：沙箱建不了子目录，写不存在的目录会静默失败
_OUT_DIR = _mod_dir


# ---------- 极简 JSON 写出 ----------
def _js(v):
    if v is None:
        return 'null'
    if v is True:
        return 'true'
    if v is False:
        return 'false'
    t = type(v)
    if t is int:
        return repr(v)
    if t is long:
        return '%d' % v
    if t is float:
        if v != v or v == float('inf') or v == float('-inf'):
            return 'null'
        return repr(v)
    if t is unicode:
        try:
            v = v.encode('utf-8')
        except Exception:
            return _js(repr(v))
    if t is str or t is unicode:
        out = []
        for ch in v:
            if ch == '"':
                out.append('\\"')
            elif ch == '\\':
                out.append('\\\\')
            elif ch == '\n':
                out.append('\\n')
            elif ch == '\r':
                out.append('\\r')
            elif ch == '\t':
                out.append('\\t')
            elif ord(ch) < 32:
                out.append('\\u%04x' % ord(ch))
            else:
                out.append(ch)
        return '"' + ''.join(out) + '"'
    if t is list or t is tuple:
        return '[' + ','.join([_js(x) for x in v]) + ']'
    if t is dict:
        parts = []
        for k, val in v.items():
            parts.append(_js(k if isinstance(k, (str, unicode)) else str(k)) + ':' + _js(val))
        return '{' + ','.join(parts) + '}'
    try:
        if hasattr(v, 'co_name'):
            return _js('<code %s>' % v.co_name)
    except Exception:
        pass
    try:
        return _js(v.__class__.__name__)
    except Exception:
        return 'null'


def _atomic_write(path, text):
    """先写 .tmp 再替换：C# 端每 1.5s 读 live_*.json，截断写会读到半截 JSON。

    【2026-11-07 修复：os 未导入】
    旧代码直接 `getattr(os, 'replace', None)`，而沙箱不注入 os。NameError 被
    同一个 except 吞掉后走 `open(path,'w')` 截断写 —— "原子写"从未生效。
    现在**不 import os**（沙箱可能禁），改成：
      1) 先写临时文件（失败就返回 False，绝不碰目标文件）；
      2) `_os = globals().get('os')`，拿得到就 replace/rename；
      3) 拿不到（或 replace/rename 失败）就退化为"读临时文件 → 逐块写目标文件
         → 删除临时文件"的保守写法；
      4) 任何一步失败都返回 False，**不再退回直接截断写**。
    宁可本次不写（C# 继续用上一帧），也不要产生半截 JSON。
    """
    tmp = path + '.tmp'
    try:
        f = open(tmp, 'w')
        f.write(text)
        f.close()
    except Exception:
        return False

    _os = globals().get('os')

    # 首选：os.replace（原子替换，POSIX/Windows 都有）
    #
    # 【2026-11-14 致命 bug 修复：.tmp 从不改名】
    # 实测：沙箱**不注入 os**，所以 _os 恒为 None，上面两条 rename 分支永远走不到，
    # 每次都落到下面的"兜底复制"。而旧兜底在 `_os is not None` 为假时**既不复制也不改名**，
    # 于是只在磁盘上留下 `live_xxx.json.tmp`，真正的 `live_xxx.json` **从未存在过**。
    # C# 端 `NewestByPattern(dir, "live_*.json")` 因此永远匹配不到文件
    # → 血量/点亮/走位/仇恨等所有实时功能全部拿到空数据（从 11/8 起一直如此，且不报错）。
    # 修法：兜底路径改成"用 Python 内置 open 读回 tmp → 写目标 → 清理"，完全不依赖 os。
    if _os is not None:
        try:
            replace = getattr(_os, 'replace', None)
            if replace is not None:
                replace(tmp, path)
                return True
        except Exception:
            pass
        # 次选：remove + rename（Windows 上 remove 后 rename 不是原子，但至少
        # 目标文件先消失、不会留下"写了一半的旧文件 + 新文件没改名"的混合态）
        try:
            if getattr(_os, 'path', None) is not None and _os.path.exists(path):
                _os.remove(path)
            _os.rename(tmp, path)
            return True
        except Exception:
            pass

    # 兜底：无 os 时用内置 open 完成"读 tmp → 写目标 → 删 tmp"。
    # 这是唯一的降级路径；失败只返回 False，绝不直接 open(path,'w') 截断写。
    try:
        src = open(tmp, 'rb')
        dst = open(path, 'wb')
        try:
            while True:
                chunk = src.read(4096)
                if not chunk:
                    break
                dst.write(chunk)
            dst.flush()
        finally:
            try:
                dst.close()
            except Exception:
                pass
            try:
                src.close()
            except Exception:
                pass
        # 清理临时文件。没有 os.remove 时无法删除，只能留着（无害：带 .tmp 后缀，
        # C# 的 *.json 模式匹配不到它）。但**目标文件已经写好了**，这才是关键。
        try:
            if _os is not None:
                _os.remove(tmp)
        except Exception:
            pass
        return True
    except Exception:
        # 复制失败：目标文件可能仍是旧内容（或已被截断），但这次不写就是
        # 最安全的选择 —— C# 会因 JSON 解析失败保持上一帧。
        return False


def _write(name, obj):
    try:
        return _atomic_write(_OUT_DIR + '\\' + name, _js(obj))
    except Exception:
        return False


def _log(name, line):
    """追加写被沙箱拦了，所以用整写（每次覆盖，只保留最近内容）。走原子替换。"""
    try:
        _atomic_write(_OUT_DIR + '\\' + name, line)
    except Exception:
        pass


def _now():
    try:
        if time is None:
            return '?'
        return time.strftime('%Y-%m-%d %H:%M:%S')
    except Exception:
        return '?'


def _clock():
    """单调时钟（秒），失败时退化成一个自增计数器。

    没有正确的时间源时，用计数器也能让"每 0.5s 一次"的节流工作，
    只是对局阶段判定会不准 —— 总比整个轮询崩掉好。
    """
    if time is not None:
        try:
            return time.time()
        except Exception:
            pass
    return _fallback_clock()


_FC = [0.0]


def _fallback_clock():
    _FC[0] = _FC[0] + 0.016      # 假设 60fps
    return _FC[0]


def _get_builtin(name):
    try:
        bi = __builtins__
        if isinstance(bi, dict):
            return bi.get(name)
        return getattr(bi, name, None)
    except Exception:
        return None


# ============================================================
#  字段名候选池（dir() 失败时的兜底）
# ============================================================

CANDIDATE_FIELDS = (
    # 基础
    'id', 'entityId', 'playerId', 'avatarId', 'vehicleId', 'shipId', 'dbId', 'accountId',
    'name', 'playerName', 'shipName', 'shipInternal', 'internalName', 'clanTag', 'clanName',
    'teamId', 'team', 'relation', 'isBot', 'isAlive', 'alive', 'isOwn', 'isSunk',
    'tier', 'level', 'shipType', 'species', 'nation',
    # 位置 / 运动
    'position', 'pos', 'worldPosition', 'lastPosition', 'lastKnownPosition',
    'x', 'y', 'z', 'yaw', 'pitch', 'roll', 'heading', 'course', 'rotation',
    'speed', 'velocity', 'speedRaw', 'maxSpeed', 'enginePower', 'rudderAngle',
    'gunPos', 'gunDir', 'gunPosition', 'gunDirection', 'shotPos', 'shotDir',
    # 血量 / 状态
    'health', 'hp', 'maxHealth', 'curHp', 'currentHealth', 'hullHealth',
    'regenerationHealth', 'regeneratedHealth', 'burningFlags', 'isBurning', 'isFlooding',
    'isInvulnerable', 'apDamageLimitCoeff', 'repairCost',
    # 可见性
    'isShipVisible', 'isVisible', 'visible', 'isVisibleByEnemy', 'isVisibleByTeam',
    'visibilityFlags', 'visibilityTime', 'isInvisible', 'spotted', 'isSpotted',
    'detected', 'isDetected', 'visibility', 'vision', 'visibleness',
    'spottedBy', 'detectedBy', 'radar', 'hydro', 'isBlind',
    # 配置
    'shipConfig', 'shipGameData', 'shipComponents', 'shipParamsId', 'shipParams',
    'config', 'components', 'modules', 'modernization', 'upgrades', 'consumables',
    'mainConsumables', 'altConsumables', 'crewParams', 'crew', 'skills', 'learnedSkills',
    # 武器 / 瞄准
    'selectedWeapon', 'weaponType', 'target', 'targetId', 'lockedTarget', 'aim',
    'aimPosition', 'aimLock', 'gunTarget', 'weapons', 'guns', 'artillery', 'torpedo',
    'ammo', 'ammoType', 'ammoId', 'selectedAmmo', 'reload', 'reloadLeft', 'reloadTime',
    # 航母 / 飞机
    'squadron', 'squadrons', 'plane', 'planes', 'aircraft', 'airGroup', 'airGroups',
    'currentSquadron', 'activeSquadron', 'flightControl', 'diveBomber', 'torpedoBomber',
    'skipBomber', 'fighter', 'scout', 'planeHealth', 'planeCount', 'hasActiveMainSquadron',
    # 地图 / 区域
    'map', 'mapName', 'mapId', 'mapSize', 'mapBorder', 'sector', 'zone', 'zones',
    'capturePoints', 'smoke', 'smokes', 'smokeScreen', 'weather', 'cyclone', 'storm',
    'grid', 'cell', 'cellX', 'cellY', 'minimapPos',
    # 统计
    'damage', 'damageDealt', 'damageReceived', 'damageTotal', 'frags', 'kills', 'hits',
    'shots', 'fires', 'floods', 'citadels', 'interactions', 'stats', 'score', 'exp',
)


def _safe_get(obj, name):
    try:
        return getattr(obj, name)
    except Exception:
        return None


def _decode_bytes(v, _depth=0):
    """把 shipComponents 里的任意值转成可读字符串。

    【2026-11-07 修复】`probe_players_compact` 之前直接调 `_decode_bytes(...)`，
    但全仓库没有定义 → NameError 被 `except: pass` 吞掉 → c_hull/c_artillery/
    c_airDefense/... 永远不落盘。这里补齐，并且：
      · 兼容 Python2 的 str(bytes) / unicode / int / long / float / bool / None；
      · dict/list 递归**最多 2 层**（配置对象可能很深/带环，防止卡死或爆体积）；
      · 任何取不到的值都返回可读摘要，绝不向外抛异常；
      · 解码失败时依次尝试 utf-8 / gbk / latin-1，最后退 repr()。
    """
    try:
        if v is None:
            return ''
        t = type(v)
        if t is unicode:
            return v
        if t is str:
            for enc in ('utf-8', 'gbk', 'latin-1'):
                try:
                    return v.decode(enc)
                except Exception:
                    pass
            try:
                return repr(v)[:160]
            except Exception:
                return '<bytes>'
        if t is bool:
            return 'true' if v else 'false'
        if t is int or t is long:
            return '%d' % v
        if t is float:
            return repr(v)
        if t is dict:
            if _depth >= 2:
                return '<dict len=%d>' % len(v)
            parts = []
            for k, val in v.items():
                try:
                    kk = _decode_bytes(k, _depth + 1)
                except Exception:
                    kk = '?'
                try:
                    vv = _decode_bytes(val, _depth + 1)
                except Exception:
                    vv = '?'
                parts.append('%s=%s' % (kk, vv))
            return '{' + ', '.join(parts) + '}'
        if t is list or t is tuple:
            if _depth >= 2:
                return '<%s len=%d>' % (t.__name__, len(v))
            return '[' + ', '.join([_decode_bytes(x, _depth + 1) for x in v]) + ']'
        # 其他对象：类名 + 常见标识字段，最后退 repr()
        try:
            cls = v.__class__.__name__
        except Exception:
            cls = '?'
        bits = [cls]
        for f in ('name', 'id', 'value'):
            try:
                av = getattr(v, f)
                if isinstance(av, (str, unicode, int, long, float, bool)):
                    bits.append('%s=%s' % (f, _decode_bytes(av, _depth + 1)))
            except Exception:
                pass
        if len(bits) == 1:
            try:
                bits.append(repr(v)[:160])
            except Exception:
                pass
        return '<%s>' % ' '.join([b for b in bits if b])
    except Exception, e:
        try:
            return '<decode error: %s>' % repr(e)
        except Exception:
            return '<decode error>'


def _has_attr(obj, name):
    try:
        getattr(obj, name)
        return True
    except Exception:
        return False


def _field_names(obj):
    """尽力枚举对象的字段名：dir() → __dict__ → keys()。"""
    names = []
    try:
        d = dir(obj)
        if d:
            names.extend([str(n) for n in d if not str(n).startswith('_')])
    except Exception:
        pass
    try:
        dd = obj.__dict__
        if dd:
            names.extend([str(k) for k in dd.keys()])
    except Exception:
        pass
    try:
        ks = obj.keys()
        if ks:
            names.extend([str(k) for k in ks])
    except Exception:
        pass
    out = []
    seen = {}
    for n in names:
        if n in seen:
            continue
        seen[n] = 1
        out.append(n)
    return out


def _dump_scalar(v):
    t = type(v)
    if v is None:
        return None
    if t is bool:
        return v
    if t is int or t is long or t is float:
        return v
    if t is str or t is unicode:
        s = v
        if len(s) > 160:
            s = s[:160] + '...'
        return s
    return None


def _dump_obj(obj, depth=0, max_keys=60, max_depth=5):
    """把对象 dump 成 dict。depth 控制递归。

    max_depth 默认 5（第一版是 3）：实测 `entity.mapPosition.position`
    正好在第 3 层，被截成 '<Point>'，导致误判"没有坐标"。深度不够会漏关键数据。
    """
    if obj is None:
        return None
    sc = _dump_scalar(obj)
    if sc is not None:
        return sc
    if depth >= max_depth:
        try:
            return '<%s>' % type(obj).__name__
        except Exception:
            return '<obj>'

    t = type(obj)
    # dict
    if t is dict:
        out = {}
        n = 0
        for k in obj.keys():
            if n >= max_keys:
                out['__truncated__'] = True
                break
            try:
                out[str(k)] = _dump_obj(obj[k], depth + 1, max_keys, max_depth)
            except Exception:
                out[str(k)] = '<err>'
            n += 1
        return out
    # list / tuple
    if t is list or t is tuple:
        out = []
        for i, x in enumerate(obj):
            if i >= 12:
                out.append('...(%d total)' % len(obj))
                break
            out.append(_dump_obj(x, depth + 1, max_keys, max_depth))
        return out

    # 普通对象：先按字段名枚举
    names = _field_names(obj)
    used_dir = len(names) > 0

    # 补上候选池里"确实存在但 dir() 没给出"的
    extra = []
    if not used_dir:
        for nm in CANDIDATE_FIELDS:
            if _has_attr(obj, nm):
                extra.append(nm)
        names = extra

    if not names:
        try:
            return '<%s>' % type(obj).__name__
        except Exception:
            return '<obj>'

    out = {}
    n = 0
    for nm in names:
        if n >= max_keys:
            out['__truncated__'] = True
            break
        try:
            val = getattr(obj, nm)
        except Exception:
            continue
        if callable(val):
            continue
        dumped = _dump_obj(val, depth + 1, max_keys, max_depth)
        # 只丢 None。**不能把 0 / 0.0 当空值**——坐标 (0, 0) 是合法值，
        # 第一版把 0.0 一起过滤掉了，会让人误判"字段不存在"。
        if dumped is None:
            continue
        out[nm] = dumped
        n += 1
    return out


def _vec_of(obj, path_names):
    """按候选字段名从对象上抽 (x, y[, z]) 数值。

    专门对付 Point / Vector 这类对象：`mapPosition.position` 是 Point，
    直接 dump 会因为它没有可枚举字段而退化成 '<Point>'，
    这里显式取 .x/.y/.z 与 .position.x/.position.y。
    """
    out = {}
    for nm in path_names:
        v = _safe_get(obj, nm)
        if v is None:
            continue
        if isinstance(v, (int, float, long)):
            out[nm] = v
            continue
        for comp in ('x', 'y', 'z'):
            cv = _safe_get(v, comp)
            if isinstance(cv, (int, float, long)):
                out[nm + '.' + comp] = cv
        inner = _safe_get(v, 'position')
        if inner is not None:
            for comp in ('x', 'y', 'z'):
                cv = _safe_get(inner, comp)
                if isinstance(cv, (int, float, long)):
                    out[nm + '.position.' + comp] = cv
    return out or None


# ============================================================
#  1) battle 模块方法探测
# ============================================================

BATTLE_METHODS = (
    # 已从社区模组源码实证存在的
    'getPlayersInfo', 'getSelfPlayerInfo', 'getPlayerInfo', 'getPlayerShipInfo',
    'getSelfPlayerShip', 'getObserverShip', 'getPlayerByVehicleId', 'isObserverMode',
    'getSelfHoopRanging', 'getAmmoParams', 'getAmmoModifiers', 'getBulletKrupp',
    'getAmmoImpactSpeed', 'getSelectedAmmoId', 'getBattleStatistics',
    'getArenaInfoStr', 'getMinimapInfo', 'getTeamInfo', 'getDamageStat',
    'getVisibilityInfo', 'getConsumableInfo', 'getShipInfo', 'getShips',
    'getEntities', 'getVehicles', 'getBattleResult',
    # 猜的（存在就赚）
    'getPlayerShipInfo', 'getPlayerPlanes', 'getSquadronInfo', 'getSquadrons',
    'getAircraftInfo', 'getSmokeInfo', 'getWeatherInfo', 'getStormInfo',
    'getCapturePointInfo', 'getZoneInfo', 'getMapZones', 'getPlayerHealth',
    'getEntityPosition', 'getTargetInfo', 'getAimInfo', 'getLockedTarget',
    'getGunInfo', 'getReloadInfo', 'getTurretInfo', 'getMinimapVisionInfo',
    'getBattleTimer', 'getTeamScore', 'getOwnShipInfo', 'getShipConfig',
    'getShipComponents', 'getConsumables', 'getPlaneInfo', 'getAirGroupInfo',
    'getSelfPlaneInfo', 'getActiveSquadron', 'getCurrentSquadron',
)


def probe_battle(log):
    b = _get_builtin('battle')
    if b is None:
        return {'error': 'battle 不可用'}

    res = {}
    present = {}
    for name in BATTLE_METHODS:
        fn = _safe_get(b, name)
        if fn is None:
            continue
        present[name] = bool(callable(fn))
    res['_methods_present'] = present

    # 无参方法直接调用
    noarg = ('getPlayersInfo', 'getSelfPlayerInfo', 'getSelfPlayerShip', 'getObserverShip',
             'isObserverMode', 'getSelfHoopRanging', 'getAmmoModifiers', 'getBattleStatistics',
             'getArenaInfoStr', 'getMinimapInfo', 'getTeamInfo', 'getDamageStat',
             'getVisibilityInfo', 'getConsumableInfo', 'getBattleResult', 'getBattleTimer',
             'getTeamScore', 'getOwnShipInfo')
    for name in noarg:
        fn = _safe_get(b, name)
        if fn is None or not callable(fn):
            continue
        try:
            r = fn()
        except Exception as e:
            res[name] = {'_call_err': repr(e)[:160]}
            continue
        if isinstance(r, dict):
            # dict 只 dump 一项，避免爆量
            keys = list(r.keys())
            entry = {'_dict_keys': [str(k) for k in keys[:40]], '_count': len(keys)}
            if keys:
                try:
                    entry['_sample'] = _dump_obj(r[keys[0]], 0, 60, 3)
                except Exception:
                    pass
            res[name] = entry
        elif isinstance(r, (list, tuple)):
            res[name] = {'_list_len': len(r)}
        else:
            res[name] = _dump_obj(r, 0, 60, 3)

    # 有参方法：用 getSelfPlayerInfo().id 当参数试
    try:
        me = b.getSelfPlayerInfo()
        my_id = _safe_get(me, 'id')
    except Exception:
        me = None
        my_id = None

    if my_id is not None:
        for name in ('getPlayerInfo', 'getPlayerShipInfo'):
            fn = _safe_get(b, name)
            if fn is None or not callable(fn):
                continue
            try:
                res['%s(self)' % name] = _dump_obj(fn(my_id), 0, 80, 4)
            except Exception as e:
                res['%s(self)' % name] = {'_call_err': repr(e)[:160]}

    # 弹药参数
    try:
        weapon_mod = _get_builtin('constants')
        wt = _safe_get(weapon_mod, 'WeaponType')
        artillery = _safe_get(wt, 'ARTILLERY') if wt is not None else None
        if artillery is not None:
            ammo_id = b.getSelectedAmmoId(artillery)
            res['_selected_ammo_id'] = ammo_id
            if ammo_id:
                res['getAmmoParams'] = _dump_obj(b.getAmmoParams(ammo_id), 0, 60, 2)
    except Exception as e:
        res['_ammo_probe_err'] = repr(e)[:160]

    # 自己的舰船对象（name-mangled 私有字段）
    try:
        ship = b.getSelfPlayerShip()
        if ship is not None:
            info = {}
            for nm in ('_Ship__id', '_Ship__name', '_Ship__teamId'):
                v = _safe_get(ship, nm)
                if v is not None:
                    info[nm] = _dump_scalar(v)
            info['_class'] = type(ship).__name__
            info['_dump'] = _dump_obj(ship, 0, 50, 2)
            res['_self_ship'] = info
    except Exception as e:
        res['_self_ship_err'] = repr(e)[:160]

    log('probe_battle: methods=%d' % len(present))
    return res


# ============================================================
#  2) getPlayerInfo 深挖（最关键：shipGameData / shipConfig）
# ============================================================

def probe_player_info(log):
    b = _get_builtin('battle')
    if b is None:
        return {'error': 'battle 不可用'}
    out = {'_note': 'getPlayerInfo(pid) 的完整结构；isShipVisible / shipConfig 就在 shipGameData 里'}
    try:
        players = b.getPlayersInfo()
    except Exception as e:
        return {'error': 'getPlayersInfo 失败: ' + repr(e)[:120]}

    if not isinstance(players, dict):
        out['_players_type'] = type(players).__name__
        return out

    out['_player_count'] = len(players)
    ids = list(players.keys())
    out['_player_ids'] = [str(i) for i in ids[:30]]

    # 基本表：getPlayersInfo 单条结构
    if ids:
        try:
            out['_players_info_sample'] = _dump_obj(players[ids[0]], 0, 60, 3)
        except Exception:
            pass

    # 逐玩家 getPlayerInfo（只取前 4 个 + 全量键名）
    detail = {}
    for pid in ids[:4]:
        try:
            detail[str(pid)] = _dump_obj(b.getPlayerInfo(pid), 0, 80, 4)
        except Exception as e:
            detail[str(pid)] = {'_err': repr(e)[:120]}
    out['_players_detail'] = detail

    # 单独把 shipGameData / shipConfig 的键汇总出来（便于快速判断有没有位置/可见性）
    try:
        agg = {}
        for pid in ids:
            p = b.getPlayerInfo(pid)
            gd = _safe_get(p, 'shipGameData')
            if gd is not None:
                agg['shipGameData'] = _field_names(gd)
            sc = _safe_get(p, 'shipConfig')
            if sc is not None:
                agg['shipConfig'] = _field_names(sc)
            if agg:
                break
        out['_field_names'] = agg
    except Exception as e:
        out['_field_names_err'] = repr(e)[:120]

    log('probe_player_info: players=%d' % len(players))
    return out


# ============================================================
#  3) dataHub 集合探测
# ============================================================

# dhcomponents/ 下 600+ 组件的 lowerCamelCase 名（高价值子集）
COLLECTIONS = (
    # 舰船 / 玩家
    'shipBattleInfo', 'ship', 'vehicle', 'ownShip', 'vehicleInfo', 'vehicleDeathInfo',
    'avatar', 'player', 'bot', 'shipStructuralParts', 'shipATBA', 'shipModifier',
    'mods_ShipParamsInBattle', 'adjustedShipConfig', 'installedModule', 'stockModule',
    # 位置 / 小地图 / 世界标记
    'worldMarker', 'worldMarkerScale', 'minimap', 'minimapMarker', 'minimapRange',
    'minimapPath', 'minimapBezierPath', 'minimapAttentionPoint', 'minimapOption',
    'mapProjection', 'mapSector', 'mapSectorState', 'mapInfo', 'mapBorder',
    'pointOfInterest', 'interactiveZone', 'capturePointWorldView', 'keyTargetMarkerBattle',
    'screenOffset', 'heightOffset', 'circle',
    # 航母 / 飞机
    'squadron', 'plane', 'carrierState', 'carrierControl', 'aircarrier',
    'aircraft', 'airDefenseAura', 'airDefensiveFireAura', 'fightersWardIndication',
    'planeControl', 'payload', 'airSupportCharge',
    # 烟幕 / 天气 / 危险
    'smokeIndication', 'weatherIndication', 'localWeather', 'danger', 'simpleDanger',
    'visibleDanger', 'damageDanger', 'collisionDanger', 'minefield', 'mine',
    # 瞄准 / 武器
    'aimLock', 'aimPosition', 'terrainAim', 'gunTarget', 'gun', 'simpleGun',
    'gunMarker', 'weaponController', 'weaponControl', 'weaponSlot', 'continuousGun',
    'componentGun', 'gunsGroup', 'gunsCount', 'shootRange', 'altFireMode',
    'reloadBar', 'reloadModifier', 'battery', 'atbaControl', 'torpedoControl',
    'ammo', 'ammoSlotData', 'limitedAmmo',
    # 伤害 / 状态
    'battleDamage', 'damagedModule', 'module', 'regeneration', 'buffState',
    'wildFireState', 'rageMode', 'rageModeState', 'cruise', 'forsageElement',
    # 可见性
    'visibilityTTX', 'visibleDanger', 'nearestEnemyIndication',
    # 对局 / 统计
    'battleInfo', 'battleData', 'battleState', 'battleTimer', 'battleTeamScore',
    'teamScore', 'teamScoreTimer', 'battleResultsComponent', 'battleResultsEntry',
    'ribbon', 'subRibbon', 'tempRibbon', 'incomeRibbon', 'topRibbon',
    'battleChatAndLog', 'battleChatAndLogMessage', 'quickCommandsPanel',
    # 消耗品
    'battleConsumable', 'consumableSlotData', 'ability',
)


def probe_datahub(log):
    dh = _get_builtin('dataHub')
    if dh is None:
        return {'error': 'dataHub 不可用'}

    res = {'_collections_tried': len(COLLECTIONS),
           '_api': sorted([n for n in _field_names(dh)])[:60]}

    found = {}
    for name in COLLECTIONS:
        entry = {}
        # 集合
        try:
            coll = dh.getEntityCollections(name)
            if coll is not None:
                try:
                    n = len(coll)
                except Exception:
                    n = -1
                if n > 0:
                    entry['collection_count'] = n
                    try:
                        ent = coll[0]
                        comp = None
                        try:
                            comps = _get_builtin('constants')
                            cc = _safe_get(comps, 'UiComponents')
                            key = _safe_get(cc, name)
                            if key is not None:
                                comp = ent[key]
                        except Exception:
                            pass
                        if comp is None:
                            # 退一步：直接 dump 整个 entity
                            entry['entity_sample'] = _dump_obj(ent, 0, 50, 3)
                        else:
                            entry['component_fields'] = _field_names(comp)
                            entry['component_sample'] = _dump_obj(comp, 0, 60, 3)
                    except Exception as e:
                        entry['entity_err'] = repr(e)[:120]
        except Exception as e:
            entry['collection_err'] = repr(e)[:80]

        # 单例
        try:
            single = dh.getSingleEntity(name)
            if single is not None:
                entry['singleton'] = True
                try:
                    comps = _get_builtin('constants')
                    cc = _safe_get(comps, 'UiComponents')
                    key = _safe_get(cc, name)
                    comp = single[key] if key is not None else None
                    if comp is not None:
                        entry['singleton_fields'] = _field_names(comp)
                        entry['singleton_sample'] = _dump_obj(comp, 0, 60, 3)
                    else:
                        entry['singleton_sample'] = _dump_obj(single, 0, 40, 2)
                except Exception as e:
                    entry['singleton_err'] = repr(e)[:120]
        except Exception:
            pass

        if entry:
            found[name] = entry

    res['_found'] = found
    log('probe_datahub: found %d/%d collections' % (len(found), len(COLLECTIONS)))
    return res


# ============================================================
#  4) 事件探测（哪些真存在 + 回调参数签名）
# ============================================================

PROBE_EVENTS = (
    'onBattleStart', 'onBattleStarted', 'onBattleShown', 'onBattleEnd', 'onBattleQuit',
    'onBattleStatsReceived', 'onReceiveBattleResults',
    'onReceiveDamagesOnShip', 'onDamageReceived', 'onReceiveDamageStat',
    'onShipDamage', 'onShipRegen', 'onShipKill', 'onShipDestroyed', 'onVehicleKilled',
    'onVehicleVisibility', 'onGotRibbon', 'onReceiveShellInfo', 'onAchievementEarned',
    'onSFMEvent', 'onBattleChatMessage', 'onChatMessage',
    # 武器 / 瞄准
    'onArtilleryAmmoChanged', 'onArtilleryFireModeChanged', 'onWeaponTypeChanged',
    'onTargetLocked', 'onTargetChanged', 'onGunFired', 'onShotFired',
    'onReloadChanged', 'onAmmoChanged', 'onConsumableUsed', 'onConsumable',
    # 航母
    'onSquadronActivated', 'onSquadronDeactivated', 'onSquadronStart', 'onSquadronEnd',
    'onPlaneShotDown', 'onAircraftKilled', 'onPlaneCreated', 'onPlaneDestroyed',
    # 环境
    'onSmokeCreated', 'onSmokeDestroyed', 'onSmokeScreen', 'onWeatherChanged',
    'onStormStarted', 'onStormEnded', 'onCycloneStarted',
    # 占点 / 分数
    'onCapturePoint', 'onCapturePointChanged', 'onTeamScore', 'onZoneChanged',
    # 视野
    'onMinimapVisionInfo', 'onMinimapUpdate', 'onShipSpotted', 'onShipDetected',
    'onVisionChanged', 'onRadarDetected', 'onHydroDetected',
    # 输入
    'onMouseEvent', 'onKeyEvent',
    # 其它
    'onArenaStateReceived', 'onPlayerStateChanged', 'onEntityState', 'onUiReady',
)

_event_fire_count = {}
_event_lines = {}


def probe_events(log):
    ev = _get_builtin('events')
    if ev is None:
        return {'error': 'events 不可用'}

    present = {}
    subscribed = 0

    def make_handler(name):
        def handler(*args, **kwargs):
            try:
                cnt = _event_fire_count.get(name, 0)
                if cnt >= 5:
                    return
                _event_fire_count[name] = cnt + 1
                parts = []
                for i, a in enumerate(args):
                    parts.append('arg%d=%r' % (i, a))
                for k, v in kwargs.items():
                    parts.append('%s=%r' % (k, v))
                line = '%s t=%.1f %s  %s' % (
                    _now(), time.time(), name, ' | '.join(parts)[:600])
                # 累积在内存里再整写：沙箱禁追加模式（open 'a' 被拦），
                # 每次都重写全文才能保留前几次触发的记录。
                lst = _event_lines.setdefault(name, [])
                lst.append(line)
                try:
                    f = open(_OUT_DIR + '\\ev_' + name + '.log', 'w')
                    f.write('\n'.join(lst))
                    f.close()
                except Exception:
                    pass
            except Exception:
                pass
        return handler

    for name in PROBE_EVENTS:
        try:
            fn = getattr(ev, name)
        except Exception:
            present[name] = 'NO ATTR'
            continue
        if not callable(fn):
            present[name] = 'not callable'
            continue
        try:
            fn(make_handler(name))
            present[name] = 'subscribed'
            subscribed += 1
        except Exception as e:
            present[name] = 'ERR ' + repr(e)[:80]

    log('probe_events: subscribed %d/%d' % (subscribed, len(PROBE_EVENTS)))
    return {'_subscribed': subscribed, '_total': len(PROBE_EVENTS), '_detail': present}


# ============================================================
#  5) 驱动：进出对局多个时间点各跑一轮
# ============================================================

_probe_stage = 0
_probe_handle = None


# ============================================================
#  6) 坐标专项：mapPosition / screenPosition 是"位置"的答案
#
#  第一版用 max_depth=3 dump，`entity.mapPosition.position` 正好被截成 '<Point>'，
#  误判成"没有坐标"。实测这几个集合都挂着 mapPosition / screenPosition 组件：
#      worldMarker(6) minimapMarker(10) vehicle(5) vehicleInfo(5)
#      aimLock(1) nearestEnemyIndication(1)
#  本函数直接把数值取出来并尝试关联到 playerId / avatarId。
# ============================================================

POS_COLLECTIONS = (
    'vehicle', 'vehicleInfo', 'worldMarker', 'minimapMarker', 'aimLock',
    'nearestEnemyIndication', 'circle', 'interactiveZone', 'gunTarget',
    'squadron', 'plane', 'smokeIndication', 'weatherIndication', 'battleTimer',
    'shipBattleInfo', 'mods_ShipParamsInBattle',
)

ID_FIELDS = ('playerId', 'avatarId', 'entityId', 'vehicleId', 'shipId', 'id',
             'ownerId', 'teamId', 'isBot', 'alive', 'isAlive')
POS_FIELDS = ('mapPosition', 'screenPosition', 'position', 'worldPosition',
              'centerPoint', 'radius', 'azimuth', 'offset', 'distance')


def _resolve_entity(obj):
    """把"组件"解析成真正的 Entity（组件.entity）。

    踩坑记录（三轮才搞明白）：
      1. `getEntityCollections(name)` 返回的元素**就是该组件**（有 id / getProperties / className）。
      2. Entity 挂在**组件的 `.entity`** 上。早期 dump 能走到
         `entity.mapPosition.position`，走的就是这条路。
      3. 但**集合元素本身可能没有 `.entity`**（它可能只是个轻量包装），
         所以必须优先用"从索引取出的组件"去解析，而不是直接用集合元素。
         第一版我就是从集合元素解析，结果 Entity 永远是 None。
    """
    if obj is None:
        return None
    ent = _safe_get(obj, 'entity')
    if ent is not None:
        return ent
    return obj


def _diag(obj, label):
    """记录一个对象的可达性，用于下一轮定位（不猜，直接看）。"""
    d = {}
    if obj is None:
        d[label] = None
        return d
    try:
        d[label + '_cls'] = type(obj).__name__
    except Exception:
        pass
    e = _safe_get(obj, 'entity')
    d[label + '_has_entity'] = e is not None
    if e is not None:
        try:
            d[label + '_entity_cls'] = type(e).__name__
        except Exception:
            pass
        d[label + '_entity_fields'] = sorted(_field_names(e))[:24]
        mp = _safe_get(e, 'mapPosition')
        d[label + '_entity_has_mapPos'] = mp is not None
        if mp is not None:
            p = _safe_get(mp, 'position')
            d[label + '_mapPos_has_position'] = p is not None
            if p is not None:
                d[label + '_position_xyz'] = [
                    _safe_get(p, 'x'), _safe_get(p, 'y'), _safe_get(p, 'z')]
    d[label + '_fields'] = sorted(_field_names(obj))[:24]
    return d


def _entity_components(ent):
    """枚举 Entity 上挂的全部组件：{className: component}。

    两条路径都试：
      1. `listComponentIds` + `entity[cid]`
      2. `_Entity__components`（dump 里见过的内部字典）
    最后再按属性名兜底试 mapPosition / screenPosition。
    """
    out = {}

    def _add(c):
        cn = _safe_get(c, 'className')
        if isinstance(cn, (str, unicode)) and cn not in out:
            out[cn] = c

    # 路径 1：listComponentIds
    ids = _safe_get(ent, 'listComponentIds')
    if ids:
        try:
            idlist = list(ids)
        except Exception:
            idlist = []
        for cid in idlist:
            try:
                _add(ent[cid])
            except Exception:
                pass

    # 路径 2：内部组件字典
    inner = _safe_get(ent, '_Entity__components')
    if isinstance(inner, dict):
        for cid in list(inner.keys()):
            try:
                _add(inner[cid])
            except Exception:
                pass

    # 兜底：按属性名直接取
    for cn in ('mapPosition', 'screenPosition', 'worldMarker', 'minimapMarker',
               'vehicle', 'plane', 'circle'):
        if cn in out:
            continue
        c = _safe_get(ent, cn)
        if c is not None:
            out[cn] = c
    return out


def probe_positions(log):
    dh = _get_builtin('dataHub')
    if dh is None:
        return {'error': 'dataHub 不可用'}

    cc = _safe_get(_get_builtin('constants'), 'UiComponents')
    out = {}

    for name in POS_COLLECTIONS:
        rows = []
        try:
            coll = dh.getEntityCollections(name)
        except Exception:
            continue
        if coll is None:
            continue
        try:
            n = len(coll)
        except Exception:
            continue
        if n <= 0:
            continue

        take = 20 if name in ('vehicle', 'worldMarker', 'minimapMarker', 'circle') else 6
        for ent in coll[:take]:
            row = {}

            # 关键顺序：先拿到"索引里的组件"，再从**组件**解析 Entity。
            # 集合元素本身可能没有 .entity（前几轮就栽在这），所以把 comp 放第一位。
            comp = None
            try:
                key = _safe_get(cc, name)
                if key is not None:
                    comp = ent[key]
            except Exception:
                pass
            if comp is None and _safe_get(ent, 'className') == name:
                comp = ent

            entity_obj = _resolve_entity(comp)
            if entity_obj is comp:
                # comp 上没有 .entity，再从集合元素试一次
                entity_obj = _resolve_entity(ent)

            comps = _entity_components(entity_obj)
            if comp is None:
                comp = comps.get(name)

            # id 类：组件、Entity、原始元素都试
            for src in (comp, entity_obj, ent):
                if src is None:
                    continue
                for f in ID_FIELDS:
                    if f in row:
                        continue
                    v = _safe_get(src, f)
                    if isinstance(v, (int, long, bool)):
                        row[f] = v

            # ---- 坐标：从 mapPosition / screenPosition 组件里取 .position ----
            for pc_name in ('mapPosition', 'screenPosition'):
                pc = comps.get(pc_name)
                if pc is None:
                    continue
                pos = _safe_get(pc, 'position')
                got = {}
                for holder in (pos, pc):
                    if holder is None:
                        continue
                    for axis in ('x', 'y', 'z'):
                        if axis in got:
                            continue
                        av = _safe_get(holder, axis)
                        if isinstance(av, (int, float, long)):
                            got[axis] = av
                if got:
                    row[pc_name] = got

            # 兜底：如果上面没命中，再从组件/entity 上按候选名抽
            if not any(k in row for k in ('mapPosition', 'screenPosition')):
                for cand in (entity_obj, comp, ent):
                    if cand is None or 'mapPosition' in row:
                        continue
                    vec = _vec_of(cand, POS_FIELDS)
                    if vec:
                        row['_vec_fallback'] = vec
                # 仍然没有 → 把"到底能不能摸到 Entity、Entity 上有哪些组件"
                # 全都记下来。前几轮就是因为看不到这些才反复空跑。
                row['_comps'] = sorted(comps.keys())[:24]
                row['_diag'] = {}
                row['_diag'].update(_diag(comp, 'comp'))
                row['_diag'].update(_diag(ent, 'ent'))

            # 组件字段枚举：getProperties 可能给出完整 schema
            for fn_name in ('getProperties', 'getKeyProperties'):
                fn = _safe_get(comp, fn_name) if comp is not None else None
                if fn is None or not callable(fn):
                    continue
                try:
                    r = fn()
                    if r is not None:
                        row['_' + fn_name] = _dump_obj(r, 0, 80, 3)
                except Exception as e:
                    row['_' + fn_name + '_err'] = repr(e)[:80]

            if row:
                rows.append(row)
        if rows:
            out[name] = {'count': n, 'rows': rows}

    log('probe_positions: %d collections with data' % len(out))
    return out


_battle_tag = 'b0'


def _in_battle():
    """真的在对局里吗？港口里 getPlayersInfo() 返回空，此时探测没意义，
    而且会把上一局的好数据覆盖掉（已经踩过一次）。"""
    b = _get_builtin('battle')
    if b is None:
        return False
    try:
        players = b.getPlayersInfo()
        if not players:
            return False
        try:
            return len(players) > 0
        except Exception:
            return True
    except Exception:
        return False


def probe_players_compact(log):
    """全体玩家的**紧凑**导出：一局所有舰，一行一个。

    为什么单独做这个（而不是用 probe_player_info 的嵌套 dump）：
      · `shipGameData` 里有 **health（当前血量）/ isShipVisible / yaw**，
        这是"谁快死了、谁被点亮、朝哪走"的直接答案；
      · `shipId` 就是 vehicle id，能和 mapPosition 对上 → 位置；
      · `shipComponents` 给实际配置。
    嵌套 dump 只取前 4 人且体积大，不适合做实时看板。

    字段前缀约定：
      gd_* = 来自 shipGameData
      c_*  = 来自 shipComponents（部件配置名）
    """
    b = _get_builtin('battle')
    if b is None:
        return {'rows': []}
    try:
        players = b.getPlayersInfo()
    except Exception:
        return {'rows': []}
    if not players:
        return {'rows': []}

    out = []
    try:
        pids = list(players.keys())[:32]
    except Exception:
        return {'rows': []}

    for pid in pids:
        try:
            p = b.getPlayerInfo(pid)
        except Exception:
            continue
        if p is None:
            continue
        row = {'pid': pid}
        for f in ('id', 'name', 'teamId', 'isBot', 'isOwn', 'isAlive',
                  'shipId', 'maxHealth', 'avatarId', 'shipParamsId', 'clanTag'):
            v = _safe_get(p, f)
            # 2026-11-07 修复：maxHealth 在真实数据里是 float（如 132250.0），
            # 旧白名单只有 int/long/bool/str，于是它被静默丢掉，C# 侧
            # MaxHealth 恒 null → HealthPercent 恒 1.0。
            # 注意 Python2 里 bool 是 int 的子类，这里把 float 一并放行；
            # JSON 会写成 132250.0，C# 的 Num() 用 double 解析，能正常读。
            if isinstance(v, (int, long, bool, float)) or isinstance(v, (str, unicode)):
                row[f] = v
        sc = _safe_get(p, 'shipConfig')
        if sc is not None:
            nm = _safe_get(sc, 'name')
            if isinstance(nm, (str, unicode)):
                row['shipName'] = nm
            lv = _safe_get(sc, 'level')
            if isinstance(lv, (int, long)):
                row['level'] = lv
        gd = _safe_get(p, 'shipGameData')
        if gd is not None:
            for f in ('health', 'isShipVisible', 'isVisible', 'yaw', 'pitch',
                      'regenerationHealth'):
                v = _safe_get(gd, f)
                if isinstance(v, (int, long, float, bool)):
                    row['gd_' + f] = v
        comps = _safe_get(p, 'shipComponents')
        if isinstance(comps, dict):
            for k in ('hull', 'artillery', 'atba', 'airDefense', 'torpedoes',
                      'abilities', 'flightControl', 'radars'):
                try:
                    if k in comps:
                        row['c_' + k] = _decode_bytes(comps[k])
                except Exception, e:
                    # 以前是裸 except: pass —— 配置字段静默消失，排障时完全看不出。
                    # 现在至少留一行日志（_make_logger 在模块加载后一定已定义）。
                    try:
                        _make_logger()('players[%s] component %s decode failed: %r'
                                       % (pid, k, e))
                    except Exception:
                        pass
        out.append(row)

    return {'tag': _battle_tag, 'ts': _now(), 'count': len(out), 'rows': out}


def _run_round(tag, log):
    """跑一轮探测。

    性能约束（血的教训）：这个函数会被主线程同步调用，**期间游戏会卡住**。
    第一版每轮都 dump 全部 datahub（500KB+ JSON、100+ 集合），一局卡三次很明显。
    现在只留最关键的：
      · probe_positions —— 坐标，正是这次要的东西，体积小
      · probe_player_info —— getPlayerInfo 全字段
      · probe_battle —— battle 模块返回值
    datahub 全量 dump 已移除（集合清单在前几轮已经拿到，不需要再抓）。
    """
    prefix = 'p%s_%s' % (_battle_tag, tag)

    if not _in_battle():
        log('[%s] 跳过：不在对局中（players 为空）' % prefix)
        return

    try:
        pos = probe_positions(log)
        if not _write(prefix + '_pos.json', pos):
            log('[%s] pos 写出失败' % prefix)
    except Exception as e:
        log('pos[%s] 失败: %r' % (prefix, e))
    try:
        p = probe_player_info(log)
        _write(prefix + '_player.json', p)
    except Exception as e:
        log('player[%s] 失败: %r' % (prefix, e))
    try:
        b = probe_battle(log)
        _write(prefix + '_battle.json', b)
    except Exception as e:
        log('battle[%s] 失败: %r' % (prefix, e))
    # 全体玩家紧凑导出（实时看板/正式采集都用它）
    try:
        rows = probe_players_compact(log)
        _write(prefix + '_players.json', rows)
        log('[%s] players compact: %d' % (prefix, rows.get('count', 0)))
    except Exception as e:
        log('players[%s] 失败: %r' % (prefix, e))


def _schedule(tag, delay, log):
    """用 callbacks.callback 延迟执行一轮探测。"""
    cb = _get_builtin('callbacks')
    if cb is None:
        return
    try:
        fn = _safe_get(cb, 'callback')
        if fn is None:
            return

        def once(*args, **kwargs):
            try:
                _run_round(tag, log)
            except Exception:
                pass

        fn(delay, once)
    except Exception:
        pass


def on_battle_shown(*args):
    """保留但**不做事**。

    历史上这里用 _schedule 排了 t03/t15/t40 三轮。v6 改成 _poll 驱动
    （t08/t45）后，两套并存会导致同一局重复探测 5 轮：
    既多写文件，又在主线程多做几次 dump → 卡顿。
    现在只让 _poll 一条路径负责，这里仅记录一条日志便于排查。
    """
    global _battle_tag
    log = _make_logger()
    log('onBattleShown fired (%s), driven by _poll only' % _now())


def on_battle_quit(*args):
    global _probe_stage
    try:
        log = _make_logger()
        log('battle quit at %s' % _now())
        _probe_stage = 0
    except Exception:
        pass


_log_lines = []


def _make_logger():
    def log(msg):
        try:
            _log_lines.append(str(msg))
            if len(_log_lines) > 200:
                del _log_lines[:100]
            _log('probe_run.log', '\n'.join(_log_lines))
        except Exception:
            pass
    return log


# ============================================================
#  入口
# ============================================================
def _init():
    log = _make_logger()
    # 版本标记：日志里看到 v4 才说明磁盘上的新代码真的被加载了。
    # （踩过坑：改了文件但游戏没重启，跑的还是旧代码，白等一轮。）
    log('=== WowsBAProbe v14 loaded %s ===' % _now())
    log('mod dir: %s' % _OUT_DIR)
    try:
        _write('probe_env.json', {
            'ts': _now(),
            'mod_dir': _OUT_DIR,
            'builtins': sorted([str(k) for k in __builtins__.keys()
                                if not str(k).startswith('__')])
                        if isinstance(__builtins__, dict) else 'not dict',
            'api_present': dict([(n, _get_builtin(n) is not None) for n in
                                 ('events', 'callbacks', 'battle', 'dataHub', 'utils',
                                  'constants', 'input', 'ui', 'web', 'flash', 'dock',
                                  'replay', 'contentSdk', 'customPorts', 'devmenu')]),
        })
    except Exception as e:
        log('env dump failed: %r' % e)

    # 事件探测：订阅要在对局开始前完成
    try:
        r = probe_events(log)
        _write('probe_events.json', r)
    except Exception as e:
        log('events probe failed: %r' % e)

    try:
        events = _get_builtin('events')
        if events is not None:
            for nm, h in (('onBattleShown', on_battle_shown),
                          ('onBattleStart', on_battle_shown),
                          ('onBattleQuit', on_battle_quit),
                          ('onBattleEnd', on_battle_quit)):
                try:
                    fn = getattr(events, nm)
                    fn(h)
                    log('subscribed ' + nm)
                except Exception:
                    pass
    except Exception as e:
        log('lifecycle subscribe failed: %r' % e)

    # ---- 主驱动：timer + 事件双路（v5）----
    _start_polling(log)
    _hook_tick_events(log)
    _hook_shell_capture(log)
    # 模组加载后立刻探一次：如果这时正好在对局里，能马上开抓
    try:
        _poll('init')
    except Exception:
        pass


# ============================================================
#  坐标标定专用：onReceiveShellInfo 里带**世界坐标**
#
#  实测参数（2026-10-24 20:44 一局）：
#    arg0 = 射手 entity id
#    arg1 = 目标 entity id
#    arg2 = 弹种 id
#    arg3..arg6 = 若干整数
#    arg7 = (x, y, z)  **世界坐标**（水面点上，y 接近 0）
#    arg8 = 浮点（疑似速度/距离）
#    arg9 = ([], n)
#
#  有了它就不必等回放：每次开火事件发生时，顺手把当时所有船的
#  mapPosition 快照下来，就得到 (归一化坐标, 世界坐标) 的对应点对。
#  点对一多，mapPosition→世界的 scale/offset 一次就能解出来。
# ============================================================

SHELL_CAP = 60
_shell_rows = []
_shell_seen = [0]
_dmg_rows = []
# 每 N 个开火事件才快照一次：快照要遍历 dataHub 集合，是有成本的。
# 之前就因为在高频回调里做重活把游戏卡住过（110 个 perTick 那次），这里保守一点。
SHELL_STRIDE = 2

# ---------- shell 事件 booleans 位掩码（ModsAPI 官方文档）----------
# 1=我方舰船受伤 2=装甲穿透 4=水下损伤 8=舰船被毁 16=炮弹穿过
# 32=跳弹 64=溅射 128=主炮被毁 256=鱼雷管被毁 512=副炮被毁
# 来源：Services/WowsModInstaller.cs 内嵌 WowsBAMod 的同一张表（官方文档注释）。
# 探针这边之前完全没导 flags —— 所以"主炮被毁/鱼雷管被毁"上层永远判不出来。
_SHELL_FLAGS = (
    (1, '我方受伤'), (2, '穿透'), (4, '水下'), (8, '被毁'), (16, '过穿'),
    (32, '跳弹'), (64, '溅射'), (128, '主炮被毁'), (256, '鱼雷管被毁'), (512, '副炮被毁'),
)


def _decode_shell_flags(v):
    """把 shell 事件的 booleans 位掩码转成 (mask, [中文名])。

    拿不到/不是整数就返回 (None, [])，绝不抛异常 —— 这个函数在事件回调里跑。
    """
    try:
        fi = int(v)
    except Exception:
        return None, []
    if fi < 0 or fi > 65535:
        # 明显不是位掩码（可能是 id/坐标），不要瞎猜
        return None, []
    try:
        names = [name for bit, name in _SHELL_FLAGS if fi & bit]
    except Exception:
        names = []
    return fi, names


def _reset_capture():
    """新对局开始时要清空捕获缓冲。

    踩过的坑：`_shell_rows` 是模块级的，跨对局不清空，导致
      ① 上一局的数据混进新对局的文件（两局拟合结果一模一样，假象）；
      ② 40 条上限被上一局吃满，新对局一条都记不进来。
    """
    try:
        del _shell_rows[:]
        del _dmg_rows[:]
        _shell_seen[0] = 0
        # 本局标定样本也必须清：跨局混样会让跨度拟合出上一张图的尺寸
        del _cal_samples[:]
        _CAL_LOGGED[0] = False
    except Exception:
        pass


def _snapshot_map():
    """轻量快照：所有舰船的 id + mapPosition/screenPosition。

    覆盖三处来源：
      · vehicle / vehicleInfo —— 组件上**直接带** vehicle id（最准）
      · minimapMarker —— 小地图标记，数量最多（能覆盖全图），
        但它的 id 是"标记实体 id"，不是舰船 id；所以尝试从同一 entity 上
        的 vehicle 组件借 id，借到了就写进 ownerId。
    这样即使我方是潜艇（不开炮、没有 shell 事件），
    只要 AI 舰船开火，也能用它们的 (mapPosition, 世界坐标) 标定。
    """
    dh = _get_builtin('dataHub')
    if dh is None:
        return []
    cc = _safe_get(_get_builtin('constants'), 'UiComponents')
    out = []
    for name in ('vehicle', 'vehicleInfo', 'minimapMarker'):
        try:
            coll = dh.getEntityCollections(name)
        except Exception:
            continue
        if not coll:
            continue
        for ent in coll[:32]:
            comp = None
            try:
                key = _safe_get(cc, name)
                if key is not None:
                    comp = ent[key]
            except Exception:
                pass
            entity_obj = _resolve_entity(comp)
            if entity_obj is comp:
                entity_obj = _resolve_entity(ent)
            comps = _entity_components(entity_obj)

            row = {'src': name}
            for src in (comp, entity_obj, ent):
                if src is None:
                    continue
                for f in ('id', 'playerId', 'teamId'):
                    if f in row:
                        continue
                    v = _safe_get(src, f)
                    if isinstance(v, (int, long)):
                        row[f] = v
            # minimapMarker 的 id 不是舰船 id，借 vehicle 组件的 id
            if name == 'minimapMarker':
                vc = comps.get('vehicle')
                if vc is not None:
                    vid = _safe_get(vc, 'id')
                    if isinstance(vid, (int, long)):
                        row['ownerId'] = vid
            for pc_name in ('mapPosition', 'screenPosition'):
                pc = comps.get(pc_name)
                if pc is None:
                    continue
                pos = _safe_get(pc, 'position')
                got = {}
                for holder in (pos, pc):
                    if holder is None:
                        continue
                    for axis in ('x', 'y', 'z'):
                        if axis in got:
                            continue
                        av = _safe_get(holder, axis)
                        if isinstance(av, (int, float, long)):
                            got[axis] = av
                if got:
                    row[pc_name] = got
            if row.get('id') or row.get('mapPosition'):
                out.append(row)
    return out


def _on_shell(*args, **kwargs):
    """开火事件：记录 id + 世界坐标，并快照当时的 mapPosition。

    注意：本函数会**替换** probe_events 给同一事件挂的通用日志 handler
    （ModsAPI 一个事件只能挂一个 handler），所以 ev_onReceiveShellInfo.log
    之后不再有新内容 —— 但 shell_<tag>.json 里是结构化数据，信息更全。
    """
    try:
        if len(_shell_rows) >= SHELL_CAP:
            return
        _shell_seen[0] = _shell_seen[0] + 1
        if _shell_seen[0] % SHELL_STRIDE != 0:
            return
        rec = {'t': round(_clock(), 2)}
        if len(args) > 0:
            rec['shooter'] = args[0]
        if len(args) > 1:
            rec['target'] = args[1]
        if len(args) > 2:
            rec['ammo'] = args[2]
        # ---- flags（2026-11-07 新增）----
        # ModsAPI 官方 onReceiveShellInfo 参数顺序：
        #   victimID, shooterID, ammoId, matID, shotID, booleans(位掩码),
        #   damage, shotPosition, yaw, hlinfo
        # 所以位掩码在 args[5]，伤害在 args[6]。探针历史注释把前两位记成
        # shooter/target（与官方顺序相反），为避免破标定逻辑这里保持原字段，
        # 只新增 flags/flagsRaw/damage。若实机参数顺序与官方文档不符，
        # probe_run.log / shell 文件里的 flagsRaw 可直接核对。
        if len(args) > 5:
            _fm, _fn = _decode_shell_flags(args[5])
            if _fm is not None:
                rec['flagsRaw'] = _fm
                rec['flags'] = _fn
        if len(args) > 6:
            _dm = args[6]
            if isinstance(_dm, (int, long, float)) and not isinstance(_dm, bool):
                rec['damage'] = _dm
        if len(args) > 7:
            wp = args[7]
            world = []
            for i in range(3):
                try:
                    world.append(wp[i])
                except Exception:
                    break
            if world:
                rec['world'] = world
        if len(args) > 8:
            rec['speedish'] = args[8]
        rec['vehicles'] = _snapshot_map()
        # 顺手收一组本局标定点（mapPosition ↔ 世界坐标），供航速换算求地图跨度
        try:
            _add_calibration_sample(rec.get('shooter'), rec.get('world'),
                                    rec.get('vehicles'))
        except Exception:
            pass
        _shell_rows.append(rec)
        _write('shell_%s.json' % _battle_tag, {'tag': _battle_tag, 'rows': _shell_rows})
        _make_logger()('shell event captured: %d rows' % len(_shell_rows))
    except Exception:
        pass


def _on_damage(*args, **kwargs):
    """伤害事件（onReceiveDamagesOnShip）：**没有世界坐标**，只有 2 个参数。

    单独存、单独限额。踩过的坑：之前把两个事件挂到同一个 handler，
    伤害事件把开火事件的配额吃满了（行动局里全是伤害事件），
    结果一整局一条可标定的开火记录都没有。
    """
    try:
        if len(_dmg_rows) >= 20:
            return
        rec = {'t': round(_clock(), 2)}
        if len(args) > 0:
            rec['victim'] = args[0]
        if len(args) > 1:
            # 形如 [{vehicleID: 1999341, damage: 561.0}]
            lst = []
            try:
                for item in args[1]:
                    d = {}
                    for k in ('vehicleID', 'damage'):
                        try:
                            d[k] = item[k]
                        except Exception:
                            pass
                    if d:
                        lst.append(d)
            except Exception:
                pass
            rec['damages'] = lst
        rec['vehicles'] = _snapshot_map()
        _dmg_rows.append(rec)
        _write('dmg_%s.json' % _battle_tag, {'tag': _battle_tag, 'rows': _dmg_rows})
    except Exception:
        pass


def _hook_shell_capture(log):
    ev = _get_builtin('events')
    if ev is None:
        return
    hooks = (('onReceiveShellInfo', _on_shell),
             ('onReceiveDamagesOnShip', _on_damage))
    for nm, fn_h in hooks:
        try:
            fn = getattr(ev, nm)
            if callable(fn):
                fn(fn_h)
                log('capture hooked: ' + nm)
        except Exception as e:
            log('hook %s failed: %r' % (nm, e))


# ============================================================
#  小地图屏幕矩形（v14 新增）
#
#  为什么加这一段：
#    C# 端现在靠截图猜小地图位置，会把聊天框一起框进去。如果模组能直接报出
#    小地图控件的**屏幕矩形**，C# 就不需要猜了。
#
#  探测顺序（从"最可信"到"兜底"）：
#    1) SpatialUI / ui / flash / dock 里到底有没有"取控件矩形"的接口；
#       有就直接用（source = SpatialUI / ui / flash / ...）。
#    2) 从 UI 根节点往下找名字含 minimap 的节点，读 getRect / getBounds。
#    3) 官方 UI 布局里地图尺寸 = MINIMAP_ASSETS_SIZE(196) * mapScale，
#       而 mapScale 由 dataHub 的 minimapOption(minimapSizeIndex) 决定；
#       小地图锚在屏幕右下角、右下角贴边。用屏幕尺寸 + UI 缩放算出矩形。
#       这一路是"推算"，source/diag 会明确标注，C# 可以据此决定信不信。
#
#  硬约束：
#    * 每 5 秒才写一次 minimap_rect.json（和 live 文件错开，减少 IO）；
#    * 失败也写 ok:false，保证 C# 能判断模组还活着（≤10 秒必有一次）；
#    * 所有 API 调用都 try/except，异常类型+消息进 diag / minimap_probe.json；
#    * 不新增第二个 callbacks 注册，全部挂在现有 _poll 上（0.5 秒驱动）。
# ============================================================

MM_WRITE_INTERVAL = 5.0
MM_ASSET_SIZE = 196.0
MM_MAP_SCALES = (1.0, 1.25, 1.5, 1.75, 2.0, 2.25)
MM_SCALE_STEP = 0.5

# 只读、无副作用的零参候选；只在探测阶段调用一次，绝不放进 5 秒循环里反复调。
MM_SCREEN_FUNCS = ('screenResolution', 'getScreenResolution', 'getScreenSize',
                   'screenSize', 'getWindowSize', 'getViewportSize', 'getResolution')
MM_SCALE_FUNCS = ('getCurrentScale', 'getRecommendedScale', 'getScale', 'getUiScale')

# UI 控件/矩形类候选。名字覆盖 WoWS 的 unbound/GFx 两套命名习惯，
# 以免因为不知道官方公开名而漏掉真正可用的接口。
MM_UI_CANDIDATES = (
    # 屏幕 / 缩放
    'screenResolution', 'getScreenResolution', 'getScreenSize', 'screenSize',
    'getWindowSize', 'getViewportSize', 'getCurrentScale', 'getRecommendedScale',
    'getUiScale', 'uiScale', 'getScale',
    # 矩形 / 控件
    'getRect', 'getBounds', 'getUiElementRect', 'getUiElementBounds',
    'getElementRect', 'getElementBounds', 'getElementScreenRect',
    'getScreenRect', 'getWindowRect', 'getControlRect', 'getComponentRect',
    'getMinimapRect', 'getMinimapBounds', 'getMinimapScreenRect',
    'getMinimapInfo', 'getMinimapPosition', 'getMinimapScreenPosition',
    # 控件查找 / 树
    'getElement', 'getUiElement', 'getUiElements', 'getElementByName',
    'getElementById', 'getElementByPath', 'getElementByType', 'getRoot',
    'getRootElement', 'getUiRoot', 'getLayout', 'getView', 'getWindow',
    'findElement', 'findUiElement', 'find', 'getComponent', 'getComponents',
    'getChildren', 'getChildAt', 'getChildByName', 'getNumChildren',
    'numChildren', 'getStage', 'stage',
    # 坐标 / 可见性
    'getScreenPosition', 'getPosition', 'getSize', 'localToGlobal',
    'globalToLocal', 'local3DToGlobal', 'getVisible', 'visible',
    # 已知的 ui 模块公开方法（用来确认这个模块到底是什么）
    'createUiElement', 'deleteUiElement', 'addDataComponentWithId',
    'updateUiElementData', 'getUserPrefs', 'getUiElementData',
    # 已知的 flash 模块公开方法（ModsAPI v1 文档）
    'call', 'addExternalCallback', 'removeExternalCallback', 'loadFlashMod',
    'loadPyMod', 'reloadMod', 'unloadMod', 'getModsStatus',
)

# SpatialUI 的已知成员（来自 exe 里的 PyModuleMethodLink 注册表 + 官方文档）。
# 全部列出来是为了在运行时确认"它到底在不在、叫什么"，而不是只凭猜测。
MM_SPATIAL_MEMBERS = (
    'Rect', 'Box', 'Lines', 'LineStrip', 'Triangles', 'Ellipse',
    'EllipseContour', 'Regular', 'CurvedQuad', 'SingleMeshFigure',
    'Params', 'System', 'Mesh', 'LineStripBuilder', 'MeshUpdater',
    'EllipseContourBuilder', 'PyBoundingBox',
    'lineWidth', 'outlineWidth', 'outlineColor', 'outlineTransition',
    'roundLineEnds', 'setWired', 'setFrame', 'setFilled',
    'dashLength', 'dashSpeed', 'dashInterval', 'dashFading',
    'dashWorldMeasurement', 'colorFactor', 'alphaFactor',
    'brightnessInfluence', 'ellipseEdgeColor', 'ellipseCenterColor',
    'ellipseInnerRadius', 'borderFading', 'borderInnerFading',
    'spaceMode', 'setPlane', 'setDefault', 'depthTestBox',
    'depthTestDistance', 'depthTestBits', 'setDepthTestBoxFromWorldBox',
    'boxProjection', 'setDepthSorting', 'setTransform', 'setMatrix',
    'setTransformProvider', 'setTransformSource', 'remove', 'visible',
    'setParams', 'computeDepthTestBox',
    'taSetParams', 'taSetTransform', 'taSet', 'taRemove', 'taToggle',
    'taToggleShipsHighlighting', 'taSetShipHighlighterIndex',
    'setPolar', 'setRing', 'sides', 'setColoredPoints', 'setColoredPointsAA',
    'setPointsAA', 'setColoredStripAA', 'setStripAA', 'setBezierPoints',
    'setEnds', 'setProgress', 'setRoute', 'copyMesh',
    'screenToWorldCoords', 'projectPoint', 'reprojectPoint',
    'SM_3D', 'SM_2Dto3D', 'SM_2Dto3D_CLIPPING', 'SM_2D',
    'DT_BIT_ENABLE', 'DT_BIT_OR', 'DT_BIT_CLIP', 'DT_BIT_INVERSE',
    'DT_BIT_FAR_DISTANCE', 'DT_BIT_INSIDE_BOX', 'MAX_MESHES',
)

# 记录状态；rect 缓存住，只有 api_done=False 或缓存为空时才重新探测。
_mm_state = {
    'last': 0.0, 'api_done': False, 'tree_tried': False,
    'tree_attempted': False,
    'rect': None, 'ok': False, 'diag': '', 'probe_written': False,
    'mods': None, 'objs': None, 'n': 0,
}


def _mm_ascii(v, limit=240):
    """把任意值转成**纯 ASCII 的 str**，再截断。

    为什么必须做：_write() 用 Python2 的 open(...,'w') + f.write(str)，
    如果 diag 里混进中文（异常消息、控件名），会抛 UnicodeEncodeError，
    整个文件写不出去 —— 那就失去了"失败也要写文件"的意义。
    """
    try:
        if isinstance(v, unicode):
            s = v.encode('ascii', 'replace')
        elif isinstance(v, str):
            try:
                s = v.decode('utf-8', 'replace').encode('ascii', 'replace')
            except Exception:
                s = v
        else:
            s = str(v)
    except Exception:
        try:
            s = repr(v)
        except Exception:
            s = '<unprintable>'
    # Python2 下 s 一定是 str；这里额外兜一下，避免某些绑定返回 bytes
    # 时把 str/bytes 混拼（Python3 的模拟测试会暴露成 TypeError）。
    if not isinstance(s, str):
        try:
            s = s.decode('ascii', 'replace')
        except Exception:
            try:
                s = str(s)
            except Exception:
                s = '<unprintable>'
    if len(s) > limit:
        s = s[:limit] + '...'
    return s


def _mm_err(e):
    """异常 -> 'Type: message'。类型名很重要：AttributeError 和
    TypeError 往往意味着"接口不存在"和"参数不对"这两种完全不同的结论。"""
    try:
        return '%s: %s' % (type(e).__name__, e)
    except Exception:
        try:
            return repr(e)
        except Exception:
            return 'unknown error'


def _mm_float(v):
    """只接受真正的数字；bool 单独排除（Python2 里 bool 是 int 子类）。"""
    if isinstance(v, bool):
        return None
    if isinstance(v, (int, long, float)):
        try:
            f = float(v)
        except Exception:
            return None
        if f != f or f == float('inf') or f == float('-inf'):
            return None
        return f
    return None


def _mm_short(v, depth=0):
    """给 JSON 用的短表示，避免把 API 对象整个 _dump_obj（又大又可能崩）。"""
    if v is None:
        return 'None'
    if isinstance(v, bool):
        return 'bool:%s' % v
    f = _mm_float(v)
    if f is not None:
        return f
    if isinstance(v, (str, unicode)):
        return _mm_ascii(v, 100)
    if isinstance(v, (tuple, list)):
        out = []
        for i, x in enumerate(v):
            if i >= 8:
                break
            out.append(_mm_short(x, depth + 1))
        return out
    if isinstance(v, dict):
        out = {}
        n = 0
        for k, val in v.items():
            if n >= 10:
                break
            out[_mm_ascii(k, 40)] = _mm_short(val, depth + 1)
            n += 1
        return out
    try:
        return '<%s>' % type(v).__name__
    except Exception:
        return '<obj>'


def _mm_parse_wh(v):
    """把 screenResolution 的各种可能返回值统一成 (width, height)。

    可能形态：tuple/list、dict、带 width/height 的对象、带 x/y 的对象。
    只认 width/height（不把 x/y 当尺寸），避免把坐标误判成分辨率。
    """
    if v is None:
        return None
    try:
        if isinstance(v, (tuple, list)) and len(v) >= 4:
            # 有些 getWindowSize 返回 (x, y, w, h)，先按矩形识别
            x = _mm_float(v[0])
            y = _mm_float(v[1])
            w = _mm_float(v[2])
            h = _mm_float(v[3])
            if (x is not None and y is not None and w is not None and h is not None
                    and w > 0 and h > 0 and 0 <= x < w and 0 <= y < h):
                return (w, h)
        if isinstance(v, (tuple, list)) and len(v) >= 2:
            w = _mm_float(v[0])
            h = _mm_float(v[1])
            if w is not None and h is not None and w > 0 and h > 0:
                return (w, h)
    except Exception:
        pass
    if isinstance(v, dict):
        for wk, hk in (('width', 'height'), ('w', 'h'),
                       ('screenWidth', 'screenHeight'),
                       ('screenW', 'screenH'), ('x', 'y')):
            if wk in v and hk in v:
                w = _mm_float(v.get(wk))
                h = _mm_float(v.get(hk))
                if w is not None and h is not None and w > 0 and h > 0:
                    return (w, h)
        return None
    for wk, hk in (('width', 'height'), ('w', 'h'),
                   ('screenWidth', 'screenHeight'),
                   ('screenW', 'screenH')):
        w = _mm_float(_safe_get(v, wk))
        h = _mm_float(_safe_get(v, hk))
        if w is not None and h is not None and w > 0 and h > 0:
            return (w, h)
    # 有些绑定把分辨率做成 Math.Vector2(x=width, y=height)。
    # 只在数值像分辨率（320..10000）时才采用，避免把坐标当尺寸。
    x = _mm_float(_safe_get(v, 'x'))
    y = _mm_float(_safe_get(v, 'y'))
    if x is not None and y is not None and 320 <= x <= 10000 and 320 <= y <= 10000:
        return (x, y)
    return None


def _mm_rect_of(v):
    """把 Rectangle / dict / tuple 统一成 {x,y,width,height}。

    getRect(targetSpace) / getBounds(targetSpace) 返回的是 AS3 Rectangle，
    在 Python 侧通常能 .x/.y/.width/.height 读到；也兼容 dict 和 4 元组。
    """
    if v is None:
        return None
    d = {}
    if isinstance(v, dict):
        for k in ('x', 'y', 'screenX', 'screenY', 'width', 'height', 'w', 'h',
                  'left', 'top', 'right', 'bottom'):
            if k in v:
                f = _mm_float(v.get(k))
                if f is not None:
                    d[k] = f
    elif isinstance(v, (tuple, list)):
        if len(v) >= 4:
            xs = []
            for i in range(4):
                f = _mm_float(v[i])
                if f is None:
                    xs = []
                    break
                xs.append(f)
            if xs:
                d = {'x': xs[0], 'y': xs[1], 'width': xs[2], 'height': xs[3]}
    else:
        for k in ('x', 'y', 'screenX', 'screenY', 'width', 'height', 'w', 'h',
                  'left', 'top', 'right', 'bottom'):
            f = _mm_float(_safe_get(v, k))
            if f is not None:
                d[k] = f

    if 'x' not in d and 'screenX' in d:
        d['x'] = d['screenX']
    if 'y' not in d and 'screenY' in d:
        d['y'] = d['screenY']
    if 'x' not in d and 'left' in d:
        d['x'] = d['left']
    if 'y' not in d and 'top' in d:
        d['y'] = d['top']
    if 'width' not in d and 'w' in d:
        d['width'] = d['w']
    if 'height' not in d and 'h' in d:
        d['height'] = d['h']
    if 'width' not in d and 'right' in d and 'left' in d:
        d['width'] = d['right'] - d['left']
    if 'height' not in d and 'bottom' in d and 'top' in d:
        d['height'] = d['bottom'] - d['top']

    x = d.get('x')
    y = d.get('y')
    w = d.get('width')
    h = d.get('height')
    if w is None or h is None or w <= 0 or h <= 0:
        return None
    no_xy = (x is None or y is None)
    if x is None:
        x = 0.0
    if y is None:
        y = 0.0
    out = {'x': x, 'y': y, 'width': w, 'height': h}
    if no_xy:
        # 只有 width/height、没有 x/y 的返回值不能直接当屏幕矩形用
        out['_no_xy'] = True
    return out


def _mm_map_scale(idx):
    """minimapSizeIndex -> mapScale。官方定义（UI XML 里抄出来的）：
    [1.0, 1.25, 1.5, 1.75, 2.0, 2.25]，超出后每级 +0.5。"""
    i = _mm_float(idx)
    if i is None:
        return None
    i = int(i)
    if i < 0:
        return None
    if i < len(MM_MAP_SCALES):
        return MM_MAP_SCALES[i]
    return MM_MAP_SCALES[-1] + MM_SCALE_STEP * (i - len(MM_MAP_SCALES) + 1)


def _mm_const_chain(names):
    """按名字链从 constants 里取常量，大小写各试一次。

    为什么不用 dir()：API 对象的 dir() 经常返回 []，只能 getattr 试探。
    """
    o = _get_builtin('constants')
    if o is None:
        return None
    for nm in names:
        nxt = _safe_get(o, nm)
        if nxt is None:
            for alt in (nm.upper(), nm.lower()):
                nxt = _safe_get(o, alt)
                if nxt is not None:
                    break
        if nxt is None:
            return None
        o = nxt
    return o


def _mm_fields(obj, limit=40):
    """枚举组件上的标量字段。只收数字/短字符串，避免把 API 对象写进 JSON。"""
    d = {}
    if obj is None:
        return d
    try:
        names = _field_names(obj)
    except Exception:
        names = []
    n = 0
    for nm in names:
        if n >= limit:
            break
        if nm.startswith('_') or nm in ('CLASS_ID', 'classID', 'entity'):
            continue
        try:
            v = getattr(obj, nm)
        except Exception:
            continue
        if callable(v):
            continue
        if isinstance(v, bool):
            d[nm] = v
            n += 1
            continue
        f = _mm_float(v)
        if f is not None:
            d[nm] = f
            n += 1
            continue
        if isinstance(v, (str, unicode)):
            d[nm] = _mm_ascii(v, 40)
            n += 1
    return d


def _mm_extract_value(obj):
    """从 minimapOption 组件里抽出数值（字段可能叫 value / minimapSizeIndex）。"""
    if obj is None:
        return None, ''
    for field in ('value', 'minimapSizeIndex', 'sizeIndex', 'scaleIndex'):
        holder = _safe_get(obj, field)
        # 有些绑定把整数包成带 .value 的小对象
        for v in (holder, _safe_get(holder, 'value')):
            f = _mm_float(v)
            if f is None and isinstance(v, (str, unicode)):
                try:
                    f = float(v)
                except Exception:
                    f = None
            if f is not None:
                return f, field
    # getData() 是 dataHub 组件的通用入口，可能返回 {'value': 2}
    fn = _safe_get(obj, 'getData')
    if callable(fn):
        try:
            data = fn()
        except Exception:
            data = None
        if isinstance(data, dict):
            for k, v in data.items():
                ks = _mm_ascii(k, 40).lower()
                if 'size' in ks or ks == 'value' or 'scale' in ks:
                    f = _mm_float(v)
                    if f is not None:
                        return f, _mm_ascii(k, 40)
    return None, ''


def _mm_any_key(obj):
    """取 option 实体的 key（数值或短字符串），用于和 constants 里的枚举对表。"""
    if obj is None:
        return None
    for fn_name in ('getKey', 'getId', 'getKeyProperties'):
        fn = _safe_get(obj, fn_name)
        if not callable(fn):
            continue
        try:
            v = fn()
        except Exception:
            continue
        f = _mm_float(v)
        if f is not None:
            return f
        if isinstance(v, (str, unicode)):
            return _mm_ascii(v, 40)
        if isinstance(v, (tuple, list)) and v:
            f = _mm_float(v[0])
            if f is not None:
                return f
    for field in ('key', 'id', 'entityId'):
        f = _mm_float(_safe_get(obj, field))
        if f is not None:
            return f
    return None


def _mm_read_option_entity(ent, key_comp, size_key, diag):
    """读一个"已按枚举 key 选中"的 minimapOption 实体。"""
    if ent is None:
        return None
    comps = []
    for k in (key_comp, 'minimapOption'):
        if k is None:
            continue
        try:
            c = ent[k]
        except Exception:
            c = None
        if c is not None and c is not ent:
            comps.append(c)
    c = _safe_get(ent, 'minimapOption')
    if c is not None and c is not ent:
        comps.append(c)
    comps.append(ent)
    for c in comps:
        v, field = _mm_extract_value(c)
        if v is not None and 0 <= v <= 12:
            return {'index': v, 'field': field, 'key': _mm_short(size_key),
                    'fields': _mm_fields(c)}
    return None


def _mm_dh_option(diag):
    """从 dataHub 读 minimapSizeIndex。

    三条路，按可信度：
      1) constants.Battle.MINIMAP_OPTION.minimapSizeIndex 拿到枚举 key，
         再 dh.getPrimaryEntity(UiComponents.minimapOption, key)；
      2) dh.getSingleEntity('minimapOption')；
      3) 遍历 getEntityCollections('minimapOption')，把所有 option 的
         (key, value) 都记下来，能对上 key 就用，对不上则只在唯一值时采用。
    """
    dh = _get_builtin('dataHub')
    if dh is None:
        diag.append('dataHub: missing')
        return None

    cc = _safe_get(_get_builtin('constants'), 'UiComponents')
    # 组件名不一定就叫 minimapOption；把复数/设置类的常见写法都试一遍，
    # 免得因为一个字母差异整条推算路径作废。
    key_comp = None
    key_name = ''
    for nm in ('minimapOption', 'minimapOptions', 'minimapSetting',
               'minimapSettings', 'minimap'):
        v = _safe_get(cc, nm)
        if v is not None:
            key_comp = v
            key_name = nm
            break
    if key_comp is None:
        try:
            for nm in _field_names(cc):
                if 'minimap' in nm.lower():
                    key_comp = _safe_get(cc, nm)
                    key_name = nm
                    if key_comp is not None:
                        break
        except Exception:
            pass
    if key_comp is None:
        key_comp = _mm_const_chain(('UiComponents', 'minimapOption'))

    size_key = None
    for chain in (('Battle', 'MINIMAP_OPTION', 'minimapSizeIndex'),
                  ('Battle', 'MinimapOption', 'minimapSizeIndex'),
                  ('Battle', 'MINIMAP_OPTION', 'MinimapSizeIndex'),
                  ('Battle', 'MINIMAP_OPTION', 'minimapSize'),
                  ('MINIMAP_OPTION', 'minimapSizeIndex')):
        size_key = _mm_const_chain(chain)
        if size_key is not None:
            break
    diag.append('UiComponents.%s=%s' % (key_name or 'minimapOption', _mm_short(key_comp)))
    diag.append('SC.Battle.MINIMAP_OPTION.minimapSizeIndex=%s' % _mm_short(size_key))

    # 1) 按枚举 key 精确取
    if key_comp is not None and size_key is not None:
        fn = _safe_get(dh, 'getPrimaryEntity')
        if callable(fn):
            try:
                ent = fn(key_comp, size_key)
            except Exception, e:
                ent = None
                diag.append('getPrimaryEntity err %s' % _mm_err(e))
            if ent is not None:
                rec = _mm_read_option_entity(ent, key_comp, size_key, diag)
                if rec is not None:
                    diag.append('option by primary key -> %s' % _mm_short(rec.get('index')))
                    return rec
                diag.append('primary entity has no numeric value')

    # 2) 单例
    fn = _safe_get(dh, 'getSingleEntity')
    if callable(fn):
        for nm in ('minimapOption', 'minimapOptions', 'minimapSetting',
                   'minimapSettings'):
            try:
                ent = fn(nm)
            except Exception, e:
                diag.append('getSingleEntity(%s) err %s' % (nm, _mm_err(e)))
                ent = None
            if ent is not None:
                rec = _mm_read_option_entity(ent, key_comp, nm, diag)
                if rec is not None:
                    diag.append('option by single %s -> %s' % (nm, _mm_short(rec.get('index'))))
                    return rec

    # 3) 遍历集合，记录所有 option
    recs = []
    coll = None
    coll_name = ''
    for nm in ('minimapOption', 'minimapOptions', 'minimapSetting',
               'minimapSettings'):
        try:
            c = dh.getEntityCollections(nm)
        except Exception, e:
            diag.append('getEntityCollections(%s) err %s' % (nm, _mm_err(e)))
            c = None
        if c is not None:
            try:
                cn = len(c)
            except Exception:
                cn = 0
            if cn > 0:
                coll = c
                coll_name = nm
                break
    if coll is not None:
        try:
            total = len(coll)
        except Exception:
            total = 0
        diag.append('%s collection len=%s' % (coll_name, _mm_short(total)))
        take = total if total < 24 else 24
        for i in range(take):
            try:
                ent = coll[i]
            except Exception:
                continue
            comp = None
            for k in (key_comp, 'minimapOption'):
                if k is None:
                    continue
                try:
                    comp = ent[k]
                    if comp is not None:
                        break
                except Exception:
                    comp = None
            if comp is None:
                comp = _safe_get(ent, 'minimapOption')
            v, field = _mm_extract_value(comp if comp is not None else ent)
            recs.append({'key': _mm_any_key(ent), 'value': v, 'field': field,
                         'fields': _mm_fields(comp if comp is not None else ent, 12)})
        diag.append('minimapOption recs=%s' % _mm_short(recs, 1))

        # 3a) key 能对上 constants
        if size_key is not None:
            sf = _mm_float(size_key)
            for r in recs:
                rk = r.get('key')
                rf = _mm_float(rk)
                if (sf is not None and rf is not None and rf == sf) or \
                        (sf is None and rk == size_key):
                    if r.get('value') is not None:
                        diag.append('option by collection key -> %s' % _mm_short(r.get('value')))
                        return {'index': r.get('value'), 'field': r.get('field'),
                                'key': _mm_short(r.get('key')), 'fields': r.get('fields')}

        # 3b) 字段名里带 size 的优先
        for r in recs:
            names = ' '.join([_mm_ascii(k, 30) for k in (r.get('fields') or {}).keys()])
            if 'size' in names.lower() and r.get('value') is not None:
                diag.append('option by field name -> %s' % _mm_short(r.get('value')))
                return {'index': r.get('value'), 'field': r.get('field'),
                        'key': _mm_short(r.get('key')), 'fields': r.get('fields')}

        # 3c) 只有一个不同取值时才敢用
        vals = []
        for r in recs:
            v = r.get('value')
            if v is not None and v not in vals:
                vals.append(v)
        if len(vals) == 1 and 0 <= vals[0] <= 12:
            diag.append('option by unique value -> %s' % _mm_short(vals[0]))
            return {'index': vals[0], 'field': 'value', 'key': 'unique',
                    'fields': recs[0].get('fields') if recs else {}}

    return None


def _mm_find_screen(objs, diag):
    """屏幕像素尺寸。优先 flash.screenResolution（_Scaleform 的公开方法），
    再退到 ui / SpatialUI 的同名方法，最后看 constants 里有没有常量。"""
    for nm in ('flash', 'ui', 'SpatialUI', '_Scaleform'):
        obj = objs.get(nm)
        if obj is None:
            continue
        for fn_name in MM_SCREEN_FUNCS:
            v = _safe_get(obj, fn_name)
            if v is None:
                continue
            try:
                r = v() if callable(v) else v
            except Exception, e:
                diag.append('%s.%s err %s' % (nm, fn_name, _mm_err(e)))
                continue
            wh = _mm_parse_wh(r)
            if wh is not None:
                diag.append('%s.%s -> %s' % (nm, fn_name, _mm_short(wh)))
                return wh
            diag.append('%s.%s ret %s' % (nm, fn_name, _mm_short(r)))
        # 有些模块把 width/height 直接当属性
        w = _mm_float(_safe_get(obj, 'screenWidth'))
        h = _mm_float(_safe_get(obj, 'screenHeight'))
        if w is not None and h is not None and w > 0 and h > 0:
            diag.append('%s.screenWidth/Height -> %s' % (nm, _mm_short((w, h))))
            return (w, h)

    const = _get_builtin('constants')
    for pair in (('SCREEN_WIDTH', 'SCREEN_HEIGHT'),
                 ('screenWidth', 'screenHeight'),
                 ('WINDOW_WIDTH', 'WINDOW_HEIGHT')):
        w = _mm_float(_safe_get(const, pair[0]))
        h = _mm_float(_safe_get(const, pair[1]))
        if w is not None and h is not None and w > 0 and h > 0:
            diag.append('constants.%s/%s -> %s' % (pair[0], pair[1], _mm_short((w, h))))
            return (w, h)
    return None


def _mm_find_scale(objs, diag):
    """UI 全局缩放。地图像素尺寸 = 196 * mapScale * uiScale。
    读不到时由调用方退到 screenH/1080，并在 diag 里说明是推算值。"""
    for nm in ('flash', 'ui', 'SpatialUI', '_Scaleform'):
        obj = objs.get(nm)
        if obj is None:
            continue
        for fn_name in MM_SCALE_FUNCS:
            v = _safe_get(obj, fn_name)
            if v is None:
                continue
            try:
                r = v() if callable(v) else v
            except Exception, e:
                diag.append('%s.%s err %s' % (nm, fn_name, _mm_err(e)))
                continue
            f = _mm_float(r)
            if f is not None and 0.25 <= f <= 4.0:
                diag.append('%s.%s -> %s' % (nm, fn_name, _mm_short(f)))
                return f, '%s.%s' % (nm, fn_name)
            diag.append('%s.%s ret %s' % (nm, fn_name, _mm_short(r)))
        f = _mm_float(_safe_get(obj, 'uiScale'))
        if f is not None and 0.25 <= f <= 4.0:
            diag.append('%s.uiScale -> %s' % (nm, _mm_short(f)))
            return f, nm + '.uiScale'
    return None, ''


def _mm_pref_index(objs, diag):
    """兜底：有些客户端设置能通过 ui.getUserPrefs 读到。
    不知道确切签名，所以只试几种常见参数组合，全部 try/except。"""
    obj = objs.get('ui')
    if obj is None:
        return None
    fn = _safe_get(obj, 'getUserPrefs')
    if not callable(fn):
        return None
    tries = (
        ('battle', 'minimapSizeIndex', 2),
        ('battle', 'minimapSizeIndex'),
        ('battle', 'sizeIndex', 2),
        ('minimap', 'minimapSizeIndex', 2),
        ('minimap', 'minimapSizeIndex'),
        ('minimap', 'sizeIndex', 2),
        ('minimapOptions', 'minimapSizeIndex', 2),
        ('minimapOptions', 'sizeIndex', 2),
        ('minimapSettings', 'minimapSizeIndex', 2),
        ('minimapSizeIndex',),
        ('minimapSizeIndex', 2),
    )
    for args in tries:
        try:
            r = fn(*args)
        except Exception, e:
            diag.append('ui.getUserPrefs%s err %s' % (_mm_short(args), _mm_err(e)))
            continue
        f = _mm_float(r)
        if f is not None and 0 <= f <= 12:
            diag.append('ui.getUserPrefs%s -> %s' % (_mm_short(args), _mm_short(f)))
            return f
        diag.append('ui.getUserPrefs%s ret %s' % (_mm_short(args), _mm_short(r)))
    return None


def _mm_node_name(obj):
    for k in ('name', 'elementName', '_name', 'id', 'className', 'rootElementId'):
        v = _safe_get(obj, k)
        if isinstance(v, (str, unicode)):
            s = _mm_ascii(v, 80)
            if s and s != 'None':
                return s
        f = _mm_float(v)
        if f is not None:
            return str(int(f))
    return ''


def _mm_read_rect(obj, stage):
    """读一个 UI 节点的矩形。先 getRect/getBounds(stage)（屏幕坐标），
    再退化到无参（局部坐标）。失败返回 None，不抛异常。"""
    if obj is None:
        return None
    for fn_name in ('getRect', 'getBounds'):
        fn = _safe_get(obj, fn_name)
        if not callable(fn):
            continue
        args_list = []
        if stage is not None:
            args_list.append((stage,))
        args_list.append((obj,))
        args_list.append(())
        for args in args_list:
            try:
                r = fn(*args)
            except Exception:
                continue
            rect = _mm_rect_of(r)
            if rect is not None and rect.get('_no_xy'):
                continue
            if rect is not None:
                # 只有把 stage 作为 targetCoordinateSpace 传进去，
                # 拿到的才是屏幕像素；否则是父节点局部坐标，不能当 screenX 用。
                if stage is not None and args and args[0] is stage:
                    rect['coords'] = 'screen'
                else:
                    rect['coords'] = 'local'
                return rect
    # 没有 getRect 的节点：读 x/y/width/height
    rect = _mm_rect_of(obj)
    if rect is not None and not rect.get('_no_xy'):
        rect['coords'] = 'local'
        return rect
    return None


def _mm_children(obj):
    """取子节点。numChildren/getChildAt 是 GFx 的公开 API；
    另外再试 children 和 getChildByName('minimap')。"""
    out = []
    if obj is None:
        return out
    n = _mm_float(_safe_get(obj, 'numChildren'))
    if n is None:
        n = _mm_float(_safe_get(obj, 'getNumChildren'))
        if callable(_safe_get(obj, 'getNumChildren')):
            try:
                n = _mm_float(_safe_get(obj, 'getNumChildren')())
            except Exception:
                n = None
    count = 0
    if n is not None and n > 0:
        count = int(n)
        if count > 64:
            count = 64
    get_at = _safe_get(obj, 'getChildAt')
    if callable(get_at):
        for i in range(count):
            try:
                ch = get_at(i)
            except Exception:
                continue
            if ch is not None:
                out.append(ch)
    try:
        chs = _safe_get(obj, 'children')
        if chs is not None:
            i = 0
            for ch in chs:
                if i >= 64:
                    break
                out.append(ch)
                i += 1
    except Exception:
        pass
    by_name = _safe_get(obj, 'getChildByName')
    if callable(by_name):
        for nm in ('minimap', 'Minimap', 'minimapClip', 'map', 'MainMap'):
            try:
                ch = by_name(nm)
            except Exception:
                ch = None
            if ch is not None:
                out.append(ch)
    return out


def _mm_walk(root, stage, diag):
    """广度优先找名字含 minimap 的节点（深度≤4、节点≤250）。

    为什么要限深：UI 树可能有环（父子互引），不限深会卡死主线程。
    每个节点单独 try/except，任何一个节点报错都不影响整轮探测。
    """
    if root is None:
        return None, ''
    q = [(root, 'root', 0)]
    seen = {}
    nodes = 0
    while q and nodes < 250:
        obj, path, depth = q.pop(0)
        nodes += 1
        try:
            oid = id(obj)
        except Exception:
            oid = 0
        if oid and oid in seen:
            continue
        if oid:
            seen[oid] = 1
        try:
            nm = _mm_node_name(obj)
            low = nm.lower()
            # 只有名字命中才读矩形：遍历 250 个节点、每个节点都调
            # getRect/getBounds 会平白制造上千次跨语言调用。
            if 'minimap' in low or low in ('map', 'mainmap'):
                rect = _mm_read_rect(obj, stage)
                if rect is not None and rect.get('coords') == 'screen':
                    diag.append('tree hit %s name=%s rect=%s'
                                % (path, _mm_ascii(nm, 60), _mm_short(rect)))
                    return rect, path + '/' + _mm_ascii(nm, 60)
                if rect is not None:
                    # 局部坐标不能冒充屏幕坐标，记一笔后继续找
                    diag.append('tree local-only %s name=%s rect=%s'
                                % (path, _mm_ascii(nm, 60), _mm_short(rect)))
            if depth < 4:
                for i, ch in enumerate(_mm_children(obj)):
                    if i >= 32:
                        break
                    q.append((ch, path + '/' + str(i), depth + 1))
        except Exception, e:
            diag.append('walk %s err %s' % (path, _mm_err(e)))
    return None, ''


def _mm_find_real_rect(objs, diag, allow_tree):
    """找"官方矩形接口"：先试专用的 getMinimap* / getRect，再（仅一次）爬树。"""
    # 1) 模块级 getMinimapRect / getMinimapInfo ...
    for nm in ('ui', 'flash', 'SpatialUI', 'dock'):
        obj = objs.get(nm)
        if obj is None:
            continue
        for fn_name in ('getMinimapRect', 'getMinimapBounds', 'getMinimapScreenRect',
                        'getMinimapInfo', 'getMinimapPosition',
                        'getMinimapScreenPosition', 'getMinimapSize'):
            fn = _safe_get(obj, fn_name)
            if not callable(fn):
                continue
            try:
                r = fn()
            except Exception, e:
                diag.append('%s.%s err %s' % (nm, fn_name, _mm_err(e)))
                continue
            rect = _mm_rect_of(r)
            if rect is not None and not rect.get('_no_xy'):
                diag.append('%s.%s -> %s' % (nm, fn_name, _mm_short(rect)))
                rect['source'] = nm + '.' + fn_name
                rect['coords'] = 'screen'
                return rect
            # getMinimapInfo 可能返回 {rect:{...}} 或 {x,y,w,h}
            if isinstance(r, dict):
                for key in ('rect', 'screenRect', 'bounds', 'region'):
                    if key in r:
                        rect = _mm_rect_of(r.get(key))
                        if rect is not None and not rect.get('_no_xy'):
                            diag.append('%s.%s[%s] -> %s'
                                        % (nm, fn_name, key, _mm_short(rect)))
                            rect['source'] = nm + '.' + fn_name + '.' + key
                            rect['coords'] = 'screen'
                            return rect
            diag.append('%s.%s ret %s' % (nm, fn_name, _mm_short(r)))

    if not allow_tree:
        return None

    # 2) 找根节点
    roots = []
    for nm in ('ui', 'flash', 'SpatialUI', 'dock'):
        obj = objs.get(nm)
        if obj is None:
            continue
        for fn_name in ('getRoot', 'getUiRoot', 'getRootElement',
                        'getLayout', 'getStage', 'getView'):
            fn = _safe_get(obj, fn_name)
            if not callable(fn):
                continue
            try:
                r = fn()
            except Exception, e:
                diag.append('%s.%s err %s' % (nm, fn_name, _mm_err(e)))
                continue
            if r is not None:
                roots.append((nm + '.' + fn_name, r))
                diag.append('%s.%s -> %s' % (nm, fn_name, _mm_short(r)))
        for attr in ('root', 'uiRoot', 'stage'):
            r = _safe_get(obj, attr)
            if r is not None:
                roots.append((nm + '.' + attr, r))

    for label, root in roots:
        stage = _safe_get(root, 'stage')
        if stage is None:
            stage = _safe_get(objs.get('flash'), 'stage')
        # 只有真的拿到根节点、真的要爬树时才置位；
        # 否则 UI 还没就绪时会把"每局只爬一次"白白用掉。
        _mm_state['tree_attempted'] = True
        rect, path = _mm_walk(root, stage, diag)
        if rect is not None:
            rect['source'] = 'ui-tree'
            diag.append('tree found %s %s' % (label, path))
            return rect
    return None


def _mm_api_discovery():
    """一次性 API 自省：哪些模块在、有哪些候选成员、零参调用返回什么。

    这是给下一次对局"摸底"用的，结果写 minimap_probe.json。
    不做递归、不调用非零参方法，成本可控。
    """
    diag = []
    mods = {}
    objs = {}
    for nm in ('SpatialUI', 'ui', 'flash', 'dock', 'contentSdk', '_Scaleform'):
        obj = None
        err = ''
        if nm == 'SpatialUI':
            try:
                obj = __import__(nm)
            except Exception, e:
                err = _mm_err(e)
        elif nm == '_Scaleform':
            try:
                obj = __import__(nm)
            except Exception, e:
                err = _mm_err(e)
        else:
            obj = _get_builtin(nm)
            if obj is None:
                err = 'not in builtins'
        rec = {'present': obj is not None}
        if err:
            rec['error'] = _mm_ascii(err, 160)
        if obj is not None:
            candidates = list(MM_UI_CANDIDATES)
            if nm == 'SpatialUI':
                candidates = list(MM_SPATIAL_MEMBERS) + candidates
            members = []
            hits = 0
            for cand in candidates:
                try:
                    v = getattr(obj, cand)
                except Exception:
                    continue
                hits += 1
                item = {'name': cand,
                        'kind': 'callable' if callable(v) else type(v).__name__}
                fv = _mm_float(v)
                if fv is not None:
                    item['value'] = fv
                elif isinstance(v, (str, unicode)):
                    item['value'] = _mm_ascii(v, 80)
                # 只对已知零参 getter 做一次调用；其余不碰
                if callable(v) and cand in ('screenResolution', 'getScreenResolution',
                                            'getScreenSize', 'screenSize',
                                            'getWindowSize', 'getViewportSize',
                                            'getCurrentScale', 'getRecommendedScale',
                                            'getUiScale', 'getScale', 'getRoot',
                                            'getRootElement', 'getUiRoot',
                                            'getStage', 'getMinimapRect',
                                            'getMinimapBounds', 'getMinimapInfo'):
                    try:
                        r = v()
                        item['ret'] = _mm_short(r)
                        wh = _mm_parse_wh(r)
                        if wh is not None:
                            rec['screen'] = list(wh)
                        fr = _mm_float(r)
                        if fr is not None:
                            item['retNum'] = fr
                    except Exception, e:
                        item['callErr'] = _mm_ascii(_mm_err(e), 160)
                members.append(item)
            rec['memberCount'] = hits
            rec['members'] = members
            # SpatialUI 额外做一次 dir()，万一它可用就能拿到全量名字
            if nm == 'SpatialUI':
                try:
                    d = dir(obj)
                    if d:
                        rec['dirCount'] = len(d)
                        rec['dir'] = [_mm_ascii(x, 60) for x in d[:80]]
                except Exception, e:
                    rec['dirErr'] = _mm_ascii(_mm_err(e), 120)
        mods[nm] = rec
        objs[nm] = obj
    return mods, objs, diag


def _mm_build_rect(objs, diag, allow_tree):
    """按优先级产出矩形。返回 (rect_dict or None, 说明文字)。"""
    real = _mm_find_real_rect(objs, diag, allow_tree)
    if real is not None:
        real['diag'] = 'direct api: ' + _mm_ascii(real.get('source', '?'), 120)
        return real, 'direct'

    opt = _mm_dh_option(diag)
    screen = _mm_find_screen(objs, diag)
    scale, scale_src = _mm_find_scale(objs, diag)

    idx = None
    if opt is not None:
        idx = opt.get('index')
    if idx is None:
        idx = _mm_pref_index(objs, diag)

    if idx is None:
        return None, 'no minimapSizeIndex (see minimap_probe.json)'
    ms = _mm_map_scale(idx)
    if ms is None:
        return None, 'bad minimapSizeIndex=%s' % _mm_short(idx)
    if screen is None:
        return None, ('got sizeIndex=%s mapScale=%s but no screenResolution'
                      % (_mm_short(idx), _mm_short(ms)))

    if scale is None:
        # 兜底：按 1080p 基准换算。WoWS 的 UI 默认随分辨率缩放，
        # 这个近似在 16:9 下误差很小；diag 会标明是推算值。
        scale = screen[1] / 1080.0
        scale_src = 'screenH/1080 (fallback)'

    size = MM_ASSET_SIZE * ms * scale
    x = screen[0] - size
    y = screen[1] - size
    rect = {
        'screenX': int(round(x)),
        'screenY': int(round(y)),
        'width': int(round(size)),
        'height': int(round(size)),
        'screenW': int(round(screen[0])),
        'screenH': int(round(screen[1])),
        'sizeIndex': int(idx),
        'mapScale': ms,
        'uiScale': scale,
        'source': 'derived:minimapOption',
        'coords': 'screen',
        'diag': ('sizeIndex=%s mapScale=%s uiScale=%.4f(%s) screen=%s anchor=bottom-right'
                 % (_mm_short(idx), _mm_short(ms), scale, scale_src,
                    _mm_short(screen))),
    }
    diag.append('derived rect %s' % _mm_short(rect))
    return rect, 'derived'


def _mm_probe_report(mods, objs, diag, extra):
    """把自省结果落盘一次，方便下一次对局前直接看 API 清单。"""
    try:
        rep = {
            'version': 'v14',
            'ts': _clock(),
            'modules': mods,
            'diag': [_mm_ascii(x, 240) for x in diag[:80]],
        }
        rep.update(extra)
        _write('minimap_probe.json', rep)
    except Exception, e:
        try:
            _log('minimap_err.log', '%s probe_report: %s' % (_now(), _mm_err(e)))
        except Exception:
            pass


def _mm_write_result(ok, rect, diag, ts):
    """按 C# 约定写 minimap_rect.json。失败也必须写，且字段类型要合法。"""
    out = {'ok': bool(ok), 'ts': ts}
    if ok and rect is not None:
        # 官方接口给的是 x/y，推算路径给的是 screenX/screenY，统一成后者
        sx = rect.get('screenX')
        if sx is None:
            sx = rect.get('x')
        sy = rect.get('screenY')
        if sy is None:
            sy = rect.get('y')
        for k, v in (('screenX', sx), ('screenY', sy),
                     ('width', rect.get('width')), ('height', rect.get('height'))):
            try:
                out[k] = int(round(float(v)))
            except Exception:
                out[k] = -1
        out['source'] = _mm_ascii(rect.get('source', '?'), 120)
        out['coords'] = _mm_ascii(rect.get('coords', '?'), 20)
        # 附带推算依据，方便 C# 在分辨率/UI 缩放变化时自行校正
        for k in ('screenW', 'screenH', 'sizeIndex', 'mapScale', 'uiScale'):
            if k in rect:
                try:
                    out[k] = rect[k]
                except Exception:
                    pass
        out['diag'] = _mm_ascii(rect.get('diag', ''), 300)
    else:
        out['diag'] = _mm_ascii(diag, 300)
    _write('minimap_rect.json', out)


def _mm_reset_state():
    _mm_state['last'] = 0.0
    _mm_state['api_done'] = False
    _mm_state['tree_tried'] = False
    _mm_state['tree_attempted'] = False
    _mm_state['rect'] = None
    _mm_state['ok'] = False
    _mm_state['diag'] = ''
    _mm_state['probe_written'] = False
    _mm_state['mods'] = None
    _mm_state['objs'] = None
    _mm_state['n'] = 0


def _mm_tick(log, ctx, inb, force=False):
    """由现有 _poll 每 0.5 秒驱动，但内部节流到 5 秒写一次文件。

    为什么节流：live 文件已经是 5 秒一次，小地图再 5 秒一次，总 IO 仍很低；
    如果每 0.5 秒写，SSD 上也扛不住一整局。
    """
    try:
        now = _clock()
        if not force and now - _mm_state['last'] < MM_WRITE_INTERVAL:
            return
        _mm_state['last'] = now
        _mm_state['n'] = _mm_state['n'] + 1

        # 港口里不探测，只发心跳（让 C# 知道模组在、只是还没进对局）
        if not inb:
            _mm_state['rect'] = None
            _mm_state['ok'] = False
            _mm_state['diag'] = 'not in battle (ctx=%s)' % ctx
            _mm_write_result(False, None, _mm_state['diag'], now)
            return

        diag = []

        # 1) API 自省：每局只做一次（首次进入对局时 dataHub/UI 可能还没就绪，
        #    但接口存在性不受影响；尺寸读取失败会在后面每 5 秒重试）。
        if not _mm_state['api_done']:
            try:
                mods, objs, adiag = _mm_api_discovery()
                _mm_state['mods'] = mods
                _mm_state['objs'] = objs
                _mm_state['api_done'] = True
                diag.extend(adiag)
                # 把关键结论先记日志，方便不开 JSON 也能看到
                try:
                    log('minimap api: SpatialUI=%s ui=%s flash=%s dock=%s'
                        % (_mm_short((mods.get('SpatialUI') or {}).get('present')),
                           _mm_short((mods.get('ui') or {}).get('present')),
                           _mm_short((mods.get('flash') or {}).get('present')),
                           _mm_short((mods.get('dock') or {}).get('present'))))
                    for nm in ('SpatialUI', 'ui', 'flash'):
                        rec = mods.get(nm) or {}
                        if rec.get('memberCount'):
                            log('minimap api %s: %d members present'
                                % (nm, rec.get('memberCount')))
                except Exception:
                    pass
            except Exception, e:
                diag.append('api_discovery err %s' % _mm_err(e))
                _mm_state['api_done'] = True

        objs = _mm_state['objs'] or {}
        mods = _mm_state['mods'] or {}

        # 2) 尝试拿矩形；树遍历每局只试一次（可能很慢），其余每 5 秒重试
        allow_tree = not _mm_state['tree_tried']
        _mm_state['tree_attempted'] = False
        rect, why = _mm_build_rect(objs, diag, allow_tree)
        if _mm_state['tree_attempted']:
            # 只有真的爬到树才标记，避免 UI 未就绪时浪费唯一一次机会
            _mm_state['tree_tried'] = True

        if rect is not None:
            _mm_state['rect'] = rect
            _mm_state['ok'] = True
            _mm_state['diag'] = rect.get('diag', '')
        else:
            _mm_state['rect'] = None
            _mm_state['ok'] = False
            # 失败时把最关键的几条原因压缩成一行，C# 能直接显示
            _mm_state['diag'] = why + ' | ' + '; '.join(diag[-4:])

        if not _mm_state['probe_written']:
            _mm_state['probe_written'] = True
            _mm_probe_report(mods, objs, diag,
                             {'ctx': ctx,
                              'ok': _mm_state['ok'],
                              'diag_last': _mm_ascii(_mm_state['diag'], 240)})

        _mm_write_result(_mm_state['ok'], _mm_state['rect'],
                         _mm_state['diag'], now)
        if force:
            # 和 live 文件错开：进对局时虽然两份都写（保证立刻有数据），
            # 但把下一次小地图写入推迟 2.5 秒，之后就不会每 5 秒同时写两个文件。
            _mm_state['last'] = now - (MM_WRITE_INTERVAL / 2.0)
    except Exception, e:
        # 这一层是最后保险：任何意外都不能让 _poll 挂掉
        try:
            _log('minimap_err.log', '%s tick: %s' % (_now(), _mm_err(e)))
        except Exception:
            pass
        try:
            _mm_write_result(False, None, 'mm_tick error: ' + _mm_err(e), _clock())
        except Exception:
            pass


# ============================================================
#  轮询驱动 —— 为什么不靠事件
#
#  实测：`events.onXxx` **同一个事件只能挂一个 handler，后挂的覆盖先挂的**。
#  17:37 那局我们的 onBattleShown 还能触发；换过模组之后（新模组也订阅了
#  onBattleShown），我们的 handler 就被顶掉，日志里再无 "battle shown"，
#  而 tempArenaInfo.json 明明已经生成 —— 说明对局在跑、只是没收到通知。
#
#  所以改成 poll：每 0.5s 检查 battle.getPlayersInfo() 是否非空，
#  自己判定"进对局/出对局"，不依赖任何人。
#  社区模组 DamageMonitor 用 callbacks.callback(0.1, ...) 做同类事情，
#  PenetrationCalculator 用 callbacks.perTick(...)。
# ============================================================

POLL_INTERVAL = 0.5
# 只留两轮：每轮都会同步阻塞主线程做 dump，轮次越多卡顿越明显。
# t08 拿开局状态，t45 拿交火后的位置。
STAGES = (('t08', 8.0), ('t45', 45.0))

# ---- 持续实时落盘（关键）----
# 踩过的坑：早先只在 t08/t45 各写一次 players/pos，而 C# 端用"文件 20 秒内更新过"
# 判断数据新鲜度 → 对局进行到 ~65 秒之后 HasLiveData 恒为 False，
# 于是实时血量/点亮/船位/叠加层全部静默失效，而且日志里一条都看不出来。
# 现在每 LIVE_INTERVAL 秒写一份轻量 live_<tag>.json，只含"全体玩家 + 坐标"，
# 体积小、开销低（不碰 dataHub 全量 dump）。
LIVE_INTERVAL = 5.0
_live_state = {'last': 0.0, 'n': 0}

# 上一次 live 快照的 (id -> (x,y))，用于差分出航速/航向（需求 1(b) 的航向、航速）
_live_prev_pos = {}
_live_prev_ts = 0.0


def _motion_from_pos(pos):
    """由两次 live 快照的归一化坐标差分出「航速(节)」与「航向(度，0=北)」。

    【为什么要算这个】
    点亮决策要发给 AI 的数据里，"敌舰航向/航速"一直是"未知"——探针的 shipGameData
    只有自己的 speed，敌方没有。但两次快照的 mapPosition 差分可以给出**方向与速度**，
    精度足够支撑"它在往我这开还是横穿"这种判断。

    【单位】mapPosition 是 0~1 归一化坐标，乘地图边长（米）得位移；
    5 秒间隔 → 米/秒 → ×1.94384 = 节。

    【限制】只对**连续两次都出现**的 id 有效（新点亮的船第一次没有速度）。
    """
    global _live_prev_pos, _live_prev_ts
    import time as _t
    now_t = _t.time()
    dt = max(0.5, now_t - (_live_prev_ts if _live_prev_ts else now_t - LIVE_INTERVAL))
    _live_prev_ts = now_t
    cur = {}
    try:
        for e in (pos or []):
            try:
                mp = e.get('mapPosition') or {}
                x = mp.get('x')
                y = mp.get('y')
                # ownerId 才是舰船 id；id 只是小地图标记实体，C# 用 VehicleId 关联
                eid = e.get('ownerId') or e.get('id')
                if x is None or y is None or eid is None:
                    continue
                cur[eid] = (x, y)
            except Exception:
                continue
        if not _live_prev_pos:
            _live_prev_pos = cur
            return []

        # 本局标定跨度（世界单位）。拿不到就**不输出航速**，只给航向。
        # 旧代码用 Lesta.getSpaceSize() 当米：IDA 已确认它必须传 ChunkSpaceID、
        # 返回 (x, z) 二元组，无参调用必失败 → 永远退 12000 的硬编码兜底。
        # 现在改用 shell 事件里 (mapPosition, 世界坐标) 的实测点对做本局最小二乘，
        # 与 C# ProbeDataMonitor 的标定同源；跨度单位 ×10 才是米。
        span_units = _map_span_units()
        size_m = span_units * 10.0 if span_units is not None else None
        out = []
        import math as _m
        for eid, (x, y) in list(cur.items()):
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
                # 疑似缩放跳变：只报航向，省略 v；0 会被 C# 当成真实停船
                out.append({'id': eid, 'hdg': round(hdg, 0)})
                continue
            if size_m is None:
                # 本局还没标定出地图跨度：只给航向，绝不硬塞 12000 猜速度
                out.append({'id': eid, 'hdg': round(hdg, 0)})
                continue
            v_ms = nd * size_m / max(dt, 0.5)
            v_kn = v_ms * 1.94384
            if v_kn > 55.0:
                out.append({'id': eid, 'hdg': round(hdg, 0)})
                continue
            out.append({'id': eid, 'v': round(v_kn, 1), 'hdg': round(hdg, 0)})
        _live_prev_pos = cur
        return out
    except Exception:
        return []


# ---- 本局地图跨度标定（供航速换算用）----
# 为什么不用 Lesta.getSpaceSize()：IDA 反编译确认它必须传 1 个 ChunkSpaceID，
# 返回 (x, z) 二元组；模组里的无参调用必然抛异常，只会走到 12000 的硬编码兜底，
# 与 C# 的 10 m/世界单位不同源（航速会差 10 倍）。
# 改用 shell 事件里"开火方 mapPosition ↔ 炮口世界坐标"的实测点对，
# 每局现解一次最小二乘：world = a*map + b，地图跨度 ≈ |a|（世界单位）。
_cal_samples = []
_CAL_MAX = 240
_CAL_LOGGED = [False]


def _add_calibration_sample(shooter, world, vehicles):
    """记录一组 (mapX, mapY, worldX, worldZ) 标定点，供本局跨度拟合。"""
    try:
        if not shooter or not world or len(world) < 3:
            return
        wx = float(world[0])
        wz = float(world[2])
        for v in (vehicles or []):
            try:
                vid = v.get('ownerId') or v.get('id')
                if vid != shooter:
                    continue
                mp = v.get('mapPosition') or {}
                mx = mp.get('x')
                my = mp.get('y')
                if mx is None or my is None:
                    return
                _cal_samples.append((float(mx), float(my), wx, wz))
                if len(_cal_samples) > _CAL_MAX:
                    del _cal_samples[0:len(_cal_samples) - _CAL_MAX]
                return
            except Exception:
                continue
    except Exception:
        pass


def _fit_line(xs, ys):
    """最小二乘 y = a*x + b，返回 (a, b, rmse)；退化时返回 None。"""
    try:
        n = len(xs)
        if n < 2 or n != len(ys):
            return None
        sx = 0.0
        sy = 0.0
        sxx = 0.0
        sxy = 0.0
        for i in range(n):
            sx += xs[i]
            sy += ys[i]
            sxx += xs[i] * xs[i]
            sxy += xs[i] * ys[i]
        den = n * sxx - sx * sx
        if abs(den) < 1e-12:
            return None
        a = (n * sxy - sx * sy) / den
        b = (sy - a * sx) / n
        ss = 0.0
        for i in range(n):
            d = a * xs[i] + b - ys[i]
            ss += d * d
        return a, b, (ss / n) ** 0.5
    except Exception:
        return None


def _map_span_units():
    """本局地图边长（世界单位）；样本不足/拟合不合理时返回 None。

    与 C# ProbeDataMonitor.ReadCalibration 同一套门槛：
      · 至少 6 组点对；
      · 两轴跨度 |a|/|c| 接近（0.85~1.18，方形地图）；
      · 地图边长 3~60 公里（跨度单位 ×10 米）；
      · 残差 ≤200 米。
    不满足就返回 None —— 上层只给航向、不给航速，绝不猜 12000。
    """
    try:
        xs = []
        wx = []
        ys = []
        wz = []
        seen = {}
        for (mx, my, wxi, wzi) in _cal_samples:
            key = '%.6f|%.6f|%.1f|%.1f' % (mx, my, wxi, wzi)
            if key in seen:
                continue
            seen[key] = 1
            xs.append(mx)
            wx.append(wxi)
            ys.append(my)
            wz.append(wzi)

        if len(xs) < 6:
            return None
        fx = _fit_line(xs, wx)
        fz = _fit_line(ys, wz)
        if fx is None or fz is None:
            return None
        ax, _bx, rx = fx
        az, _bz, rz = fz
        spanx = abs(ax)
        spanz = abs(az)
        if spanx < 1.0 or spanz < 1.0:
            return None
        ratio = spanx / spanz
        if ratio < 0.85 or ratio > 1.18:
            return None
        # 残差单位是世界单位；×10 换成米
        if rx * 10.0 > 200.0 or rz * 10.0 > 200.0:
            return None
        span = (spanx + spanz) / 2.0
        km = span * 10.0 / 1000.0
        if km < 3.0 or km > 60.0:
            return None
        try:
            if not _CAL_LOGGED[0]:
                _CAL_LOGGED[0] = True
                _make_logger()('speed scale: calibrated span=%s world-units (%s km), '
                               'samples=%d, rmse=%.1f/%.1f m; 10 m/unit same as C#'
                               % (round(span, 1), round(km, 1), len(xs),
                                  rx * 10.0, rz * 10.0))
        except Exception:
            pass
        return span
    except Exception:
        return None

_poll_state = {'last': 0.0, 'inb': False, 'tag': None, 't0': 0.0, 'done': {},
               'ticks': 0, 'hb': 0.0, 'src': {}}


_camera_state = {'done': False, 'ok': False}


def _camera_snapshot(log):
    """相机组件快照 → mapSize（社区 speed_indicator.unbound 同款公式）。

    speed_indicator.unbound 的距离/速度全部依赖一个免标定量：
        mapSize = camera.visibilityRange / camera.visibilityRangePerc
    两船距离 = sqrt(ΔnormX² + ΔnormY²) × mapSize（归一化坐标差 × 地图尺寸）。

    我们在 Python 沙箱里没有 getSingleComponent（GFX 层专用），但
    dataHub.getEntityCollections 之前实测可用 —— 尝试按名字拿 camera 集合，
    枚举实体读 visibilityRange / visibilityRangePerc。任何一步失败都只写
    'camera': None，C# 端回落到「地图名 → map_sizes.json 边长」路径。

    首次成功时额外写一份 camera_probe.json（一次性深挖），供校验单位用。
    """
    try:
        dh = _get_builtin('dataHub')
        if dh is None:
            return None
        out = None
        getter = getattr(dh, 'getEntityCollections', None)
        if getter is None:
            return None
        for name in ('camera', 'Camera', 'CAMERA'):
            try:
                col = getter(name)
            except Exception:
                col = None
            if col is None:
                continue
            try:
                ids = list(col)
            except Exception:
                ids = []
            for ent in ids[:3]:
                try:
                    e = col[ent] if not hasattr(col, 'get') else col.get(ent)
                except Exception:
                    try:
                        e = col[ent]
                    except Exception:
                        continue
                vr = _safe_get(e, 'visibilityRange')
                vp = _safe_get(e, 'visibilityRangePerc')
                nv_r = vr if isinstance(vr, (int, long, float)) else None
                nv_p = vp if isinstance(vp, (int, long, float)) else None
                if nv_r and nv_p and nv_p != 0:
                    out = {'visibilityRange': float(nv_r),
                           'visibilityRangePerc': float(nv_p),
                           'mapSizeRaw': float(nv_r) / float(nv_p)}
                    break
            if out:
                break
        if out and not _camera_state['ok']:
            _camera_state['ok'] = True
            try:
                dump = dict(out)
                dump['raw_repr'] = repr(out)
                _write('camera_probe.json', _json(dump))
                log('camera mapSize: %r (vr=%r perc=%r)' % (
                    out.get('mapSizeRaw'), out.get('visibilityRange'),
                    out.get('visibilityRangePerc')))
            except Exception:
                pass
        return out
    except Exception:
        return None


def _run_live(log):
    """写一份轻量实时快照：全员状态 + 坐标。给 C# 的 ProbeDataMonitor 消费。"""
    try:
        players = probe_players_compact(log)
        pos = _snapshot_map()
        motion = _motion_from_pos(pos)
        cam = _camera_snapshot(log)
        _write('live_%s.json' % _battle_tag, {
            'tag': _battle_tag,
            'ts': _now(),
            'count': players.get('count', 0),
            'players': players.get('rows') or [],
            'pos': pos,
            'motion': motion,
            'camera': cam,
        })
        _live_state['n'] = _live_state['n'] + 1
    except Exception as e:
        try:
            log('live write failed: %r' % e)
        except Exception:
            pass


def _players_count():
    b = _get_builtin('battle')
    if b is None:
        return -1
    try:
        p = b.getPlayersInfo()
        return len(p) if p else 0
    except Exception:
        return -1


def _heartbeat(log, src):
    """每 5 秒写一次心跳：证明 _poll 到底有没有被调用、来源是哪个。

    v4 的教训：perTick 在港口注册后跨场景失效，日志里只剩 onBattleQuit，
    完全分不清"timer 没 tick"还是"tick 了但判定失败"。心跳把这两件事分开。
    """
    try:
        now = time.time()
        _poll_state['ticks'] = _poll_state['ticks'] + 1
        s = _poll_state['src']
        s[src] = s.get(src, 0) + 1
        if now - _poll_state['hb'] < 5.0:
            return
        _poll_state['hb'] = now
        parts = ['%s=%d' % (k, v) for k, v in s.items()]
        line = '%s ticks=%d in_battle=%s players=%s src(%s)' % (
            _now(), _poll_state['ticks'], _poll_state['inb'],
            _players_count(), ', '.join(parts))
        _log('probe_heartbeat.log', line)
    except Exception:
        pass


def _poll(*args, **kwargs):
    src = 'timer'
    if args and isinstance(args[0], str):
        src = args[0]
    try:
        now = _clock()
        if now - _poll_state['last'] < POLL_INTERVAL:
            return
        _poll_state['last'] = now

        log = _make_logger()
        _heartbeat(log, src)
        inb = _in_battle()

        if not inb:
            if _poll_state['inb']:
                _poll_state['inb'] = False
                log('battle left at %s (tag=%s, stages=%s)'
                    % (_now(), _poll_state['tag'],
                       ','.join(sorted(_poll_state['done'].keys()))))
                # 下一局重新做 API 自省/尺寸读取；小地图大小可能被玩家改过
                _mm_reset_state()
            # 港口里也每 5 秒写一次 ok:false 心跳，C# 才能判断模组没死
            _mm_tick(log, 'port', False)
            return

        if not _poll_state['inb']:
            _poll_state['inb'] = True
            try:
                _poll_state['tag'] = time.strftime('%H%M%S')
            except Exception:
                _poll_state['tag'] = 'x%d' % int(now)
            # 同步给 _battle_tag：文件名前缀用的是它。
            # 之前只设了 _poll_state['tag']，导致所有对局的文件名都是 pb0_*，
            # 多局之间会互相覆盖（已踩过）。
            global _battle_tag, _live_prev_pos, _live_prev_ts
            _battle_tag = _poll_state['tag']
            # 新对局必须清空捕获缓冲，否则上一局的数据会混进来、配额也会被吃满
            _reset_capture()
            _poll_state['t0'] = now
            _poll_state['done'] = {}
            _live_state['last'] = 0.0          # 新对局立刻写一份 live
            _live_state['n'] = 0
            _live_prev_pos = {}                # 新对局重置差分状态，避免跨局首帧误算航速/航向
            _live_prev_ts = 0.0
            _mm_reset_state()                  # 新对局重探小地图尺寸
            log('battle detected at %s tag=%s (from %s)'
                % (_now(), _poll_state['tag'], src))
            # 进对局立刻写一份 minimap_rect.json（哪怕失败也写），
            # 避免 C# 在开局前几秒读到上一局的旧矩形
            _mm_tick(log, 'enter', True, force=True)

        elapsed = now - _poll_state['t0']
        for stage, at in STAGES:
            if stage in _poll_state['done']:
                continue
            if elapsed >= at:
                _poll_state['done'][stage] = 1
                log('running stage %s at +%.1fs' % (stage, elapsed))
                try:
                    _run_round(stage, log)
                except Exception as e:
                    log('stage %s failed: %r' % (stage, e))

        # 持续实时落盘：保证 C# 端任意时刻都有 5 秒内的新数据
        if now - _live_state['last'] >= LIVE_INTERVAL:
            _live_state['last'] = now
            _run_live(log)

        # 小地图矩形：内部自己节流到 5 秒，和 live 文件错开写
        _mm_tick(log, 'battle', True)
    except Exception, e:
        try:
            _log('probe_poll_err.log', '%s poll error: %r' % (_now(), e))
        except Exception:
            pass


def _start_polling(log):
    """注册轮询 —— **严格只注册一次**。

    这里踩过一个很严重的坑：v5 为了让 timer 在场景切换后"复活"，
    在每次事件里都用 force=True 重新调本函数，结果每按一次键就多一个
    perTick 回调。一局下来累积了 110+ 个每帧回调，游戏直接卡死（CPU 爆，
    GPU 反而上不去）。所以现在：
      · 一旦注册成功就置 _poll_state['registered']，永远不再重复注册；
      · 事件侧只调用 _poll()，绝不调用本函数。
    """
    if _poll_state.get('registered'):
        return

    cb = _get_builtin('callbacks')
    if cb is None:
        log('!! callbacks 不可用')
        return

    ok = []

    # 刻意**不注册 perTick**：perTick 每帧都进一次 Python，
    # 即便立刻 return 也有跨语言调用开销，60fps 下是持续的 CPU 税。
    # 用 0.5s 的 callback 自循环（每秒 2 次）+ 事件触发就够了。
    fn2 = _safe_get(cb, 'callback')
    if fn2 is not None and callable(fn2):
        def loop(*a, **k):
            try:
                _poll('callback-loop')
            except Exception:
                pass
            try:
                fn2(0.5, loop)
            except Exception:
                pass
        try:
            fn2(0.5, loop)
            ok.append('callback-0.5s')
        except Exception as e:
            log('callback 注册失败: %r' % e)

    if ok:
        _poll_state['registered'] = True
        log('timer registered ONCE: ' + ','.join(ok))
    else:
        log('!! timer 注册失败，只能靠事件 tick')


# 可作为 tick 来源的事件。只用来"戳一下"，不注册任何 timer。
TICK_EVENTS = (
    'onKeyEvent', 'onMouseEvent', 'onSFMEvent',
    'onReceiveShellInfo', 'onGotRibbon', 'onReceiveDamagesOnShip',
    'onBattleStatsReceived', 'onReceiveBattleResults', 'onAchievementEarned',
    'onWeaponTypeChanged', 'onArtilleryAmmoChanged',
    'onArtilleryFireModeChanged', 'onSquadronActivated', 'onSquadronDeactivated',
)


_LESTA_PROBED = [False]


def _probe_lesta():
    """一次性探测 Lesta 原生射线/尺寸接口（需求 2「山后射击」的非视觉地基）。

    【为什么必须实机探测】
    exe 里确实有 `py_rayCast` / `RAYCAST_TERRAIN` / `RAYCAST_OBSTACLES` /
    `RAYCAST_BUILDINGS` / `RAYCAST_VEHICLES` / `RAYCAST_WATER` / `HitType` /
    `getHeightAtPos` / `getSpaceSize` 这些符号（`exe_strings.txt` 0x247B340 附近），
    但 **Python 侧签名与返回结构静态读不出来**（PyModuleMethodLink 里没有方法名）。
    所以这里用 try/except 穷举几种最可能的调用形态，把**异常原文**一起落盘——
    报错信息本身就是签名文档（例如 "takes exactly 4 arguments (2 given)"）。

    成功后我们就能做真正的跨山判定：
      弹道采样点 → rayCast(起点 → 采样点, RAYCAST_TERRAIN) → 有命中即被山挡。
    """
    if _LESTA_PROBED[0]:
        return
    _LESTA_PROBED[0] = True

    out = {'ts': _now()}
    L = None
    try:
        import Lesta as _L
        L = _L
        out['import'] = 'ok'
    except Exception, e:
        out['import_error'] = repr(e)

    if L is not None:
        try:
            out['dir'] = list(dir(L))[:120]
        except Exception:
            pass
        for n in ('rayCast', 'getSpaceSize', 'getHeightAtPos', 'getSpatial'):
            try:
                f = getattr(L, n)
                out['type_' + n] = str(type(f))
                out['doc_' + n] = (getattr(f, '__doc__', None) or '')[:800]
            except Exception, e:
                out['err_' + n] = repr(e)
        for n in ('RAYCAST_TERRAIN', 'RAYCAST_OBSTACLES', 'RAYCAST_BUILDINGS',
                  'RAYCAST_VEHICLES', 'RAYCAST_WATER'):
            try:
                out['const_' + n] = getattr(L, n)
            except Exception:
                pass
        try:
            out['spaceSize'] = L.getSpaceSize()
        except Exception, e:
            out['err_spaceSize'] = repr(e)

        # 穷举 rayCast 形态：全部用 (0,0,0) 附近的短线段，只为拿到签名/报错
        a = (0.0, 0.0, 0.0)
        b = (100.0, 0.0, 100.0)
        variants = [
            ('p2_tuple', lambda: L.rayCast(a, b)),
            ('p2_tuple_flags', lambda: L.rayCast(a, b, 1)),
            ('p6', lambda: L.rayCast(0.0, 0.0, 0.0, 100.0, 0.0, 100.0)),
            ('p6_flags', lambda: L.rayCast(0.0, 0.0, 0.0, 100.0, 0.0, 100.0, 1)),
            ('p2_tuple_flags_list', lambda: L.rayCast(a, b, [1])),
            ('p3_vec_flags', lambda: L.rayCast(a, b, {'terrain': True})),
            ('p1_segment', lambda: L.rayCast((a, b))),
        ]
        res = {}
        for name, fn in variants:
            try:
                r = fn()
                res[name] = {'ok': True, 'ret': _dump_scalar(r) if '_dump_scalar' in globals() else repr(r)}
            except Exception, e:
                res[name] = {'ok': False, 'err': repr(e)[:300]}
        out['rayCast_calls'] = res

    # BigWorld 侧的同名能力（有些版本挂在 BigWorld 上）
    try:
        bw = _get_builtin('BigWorld')
        if bw is not None:
            bw_names = [n for n in dir(bw) if 'ay' in n.lower() or 'pace' in n.lower()]
            out['BigWorld_hits'] = bw_names[:40]
            for n in ('rayCast', 'getSpaceSize', 'getHeightAtPos'):
                if hasattr(bw, n):
                    try:
                        out['bw_' + n + '_doc'] = (getattr(getattr(bw, n), '__doc__', None) or '')[:400]
                    except Exception:
                        pass
    except Exception, e:
        out['bw_error'] = repr(e)

    try:
        _write('lesta_probe.json', out)
        log('lesta probe written')
    except Exception, e:
        try:
            log('lesta probe write failed: %r' % (e,))
        except Exception:
            pass


# ---- 结算/绶带/成就捕获（需求 14 收益计算的数据源）----
_RIBBONS = {}
_STATS_STATE = {'tag': None, 'dumped': False}


def _capture_stat_event(name, args):
    """把结算类事件的载荷落盘，供 C# 端做收益拟合与研究。

    这些事件的**参数结构此前只有"存在性"证据，没有字段级证据**（探针的
    `ev_onGotRibbon.log` / `ev_onBattleStatsReceived.log` 只能证明被调用）。
    这里直接把 `_dump_obj` 的结果写出来，一次对局就能拿到真实结构。

    注意：`open(path,'a')` 在沙箱里被拦，只能整写，所以用内存累加 + 覆盖写。
    """
    global _RIBBONS
    try:
        tag = _battle_tag
        if _STATS_STATE['tag'] != tag:
            _STATS_STATE['tag'] = tag
            _STATS_STATE['dumped'] = False
            _RIBBONS = {}

        if name == 'onGotRibbon':
            key = None
            if args:
                a0 = args[0]
                if isinstance(a0, basestring):
                    key = a0
                elif isinstance(a0, (int, long)):
                    key = str(a0)
                else:
                    key = repr(a0)[:60]
            if key is None:
                key = 'unknown'
            _RIBBONS[key] = _RIBBONS.get(key, 0) + 1
            _write('ribbons_%s.json' % tag, {
                'tag': tag, 'ts': _now(), 'counts': _RIBBONS,
                'total': sum(_RIBBONS.values()),
                'last_args': _dump_obj(list(args), max_keys=20, max_depth=3),
            })
        elif name == 'onAchievementEarned':
            _write('achievements_%s.json' % tag, {
                'tag': tag, 'ts': _now(),
                'last_args': _dump_obj(list(args), max_keys=30, max_depth=4),
            })
        elif name == 'onReceiveBattleResults':
            # 结算数据：需求 14 拟合所需的 y（银币/经验/胜负/绶带明细）
            # 结构未知，先整个 dump；一次对局就能看清字段，再抽具体键。
            _write('results_%s.json' % tag, {
                'tag': tag, 'ts': _now(),
                'args': _dump_obj(list(args), max_keys=200, max_depth=6),
            })
        elif name == 'onBattleStatsReceived':
            if not _STATS_STATE['dumped']:
                _STATS_STATE['dumped'] = True
                # 2026-11 实测：args[0] 是完整结算 dict，里面有 me / allies /
                # enemies 等。我方那一条实测就有 200+ 个键（agro_art 仇恨值、
                # damage_tpd_deep、module_* 、cp_* 都在里面）。
                # 原来 max_keys=120 会截掉近一半键，这里放大到 400、深度加到 7。
                _write('stats_%s.json' % tag, {
                    'tag': tag, 'ts': _now(),
                    'args': _dump_obj(list(args), max_keys=400, max_depth=7),
                })
    except Exception:
        pass


def _tick_handler(name):
    def handler(*args, **kwargs):
        # 只推进一次状态机。**不要在这里注册 timer**（那会导致回调泄漏）。
        try:
            _poll('ev:' + name)
        except Exception:
            pass
        # 结算/绶带/成就载荷落盘（需求 14）
        try:
            _capture_stat_event(name, args)
        except Exception:
            pass
        # 第一次进对局后探一次原生射线接口（只在实机里有 spaceID）
        try:
            _probe_lesta()
        except Exception:
            pass
    return handler


def _hook_tick_events(log):
    ev = _get_builtin('events')
    if ev is None:
        return []
    got = []
    for name in TICK_EVENTS:
        try:
            f = getattr(ev, name)
        except Exception:
            continue
        if not callable(f):
            continue
        try:
            f(_tick_handler(name))
            got.append(name)
        except Exception:
            pass
    log('tick events hooked: %d/%d' % (len(got), len(TICK_EVENTS)))
    return got


_INIT_TS = None


try:
    _init()
except Exception, _e:
    try:
        open(_OUT_DIR + '\\probe_fatal.log', 'w').write('init failed: %r' % _e)
    except Exception:
        pass

try:
    print '[WowsBAProbe] loaded, out=%s' % _OUT_DIR
except Exception:
    pass
