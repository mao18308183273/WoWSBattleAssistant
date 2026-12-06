# -*- coding: utf-8 -*-
API_VERSION = 'API_v1.0'
MOD_NAME = 'WowsProbeUnit'

# ============================================================
#  探针 v6 —— 目标：把「实时事件」找出来，并把结算 dict 完整落盘
#
#  v5 结论（已实测）：
#    · battle / SpatialUI 的 dir() 返回 []（沙箱不给枚举）→ 改用候选名单 hasattr
#    · getSelfHoopRanging() 能拿到对象，但字段全 0（进局 5s 时还没瞄准）
#      → v6 改成「每 2 秒采样一次，直到出现非零」，再在那一刻做投影测试
#    · SpatialUI.projectPoint((x,y,z)) 可以用，返回 3 元组
#      p3_1000 → (2573.87, 540, 1000)  p3_0 → nan
#      → v6 用自己/敌人的真实坐标去投，判断返回值是不是屏幕像素
#    · shipComponents 的值是类型名字符串（38 个组件名已拿到），没有数值
#    · **onBattleStatsReceived 真的会触发**，参数[0] 是完整结算 dict，
#      里面 me.agro_art / agro_air（仇恨值）、damage_tpd_deep、module_* 都是真数据
#      但 v5 用 repr()[:3000] 截断了 → v6 改成结构化深挖，不截断
#
#  v6 要拿的东西（按价值排序）：
#    ① 候选事件名单 hasattr 全扫 → 找到实时事件（这是「数据链路」的关键）
#    ② 结算 dict 结构化深挖（agro / 伤害分项 / 模块 / 占点）
#    ③ hoop 非零快照 + projectPoint 真坐标标定
#    ④ getPlayerInfo 的完整属性表（自己 + 敌人 + 队友各一个）
#    ⑤ battle 模块候选方法名逐个试调
#
#  全部输出到本模组目录。每个阶段独立 try/except，单步失败不影响其它。
# ============================================================

import time

try:
    import events, ui, utils, dataHub, constants, battle
except:
    pass

try:
    import SpatialUI
except:
    pass

try:
    long
except NameError:
    long = int
try:
    basestring
except NameError:
    basestring = str


def log(msg):
    try:
        utils.logInfo('[%s] %s' % (MOD_NAME, msg))
    except:
        pass


def _write(name, text):
    try:
        f = open(name, 'w')
        f.write(text)
        f.close()
        return True
    except Exception, e:
        log('write %s failed: %r' % (name, e))
        return False


def _json(obj, depth=0):
    if obj is None:
        return 'null'
    if obj is True:
        return 'true'
    if obj is False:
        return 'false'
    if isinstance(obj, (int, long)):
        return str(obj)
    if isinstance(obj, float):
        if obj != obj or obj > 1e308 or obj < -1e308:
            return 'null'
        return repr(obj)
    if isinstance(obj, basestring):
        s = obj.replace('\\', '\\\\').replace('"', '\\"')
        s = s.replace('\n', '\\n').replace('\r', '\\r').replace('\t', '\\t')
        return '"' + s + '"'
    if depth > 8:
        return '"<deep>"'
    if isinstance(obj, (list, tuple)):
        return '[' + ','.join([_json(x, depth + 1) for x in list(obj)[:80]]) + ']'
    if isinstance(obj, dict):
        items = list(obj.items())[:300]
        return '{' + ','.join([_json(str(k), depth + 1) + ':' + _json(v, depth + 1)
                               for k, v in items]) + '}'
    return _json(str(obj), depth + 1)


def num(v):
    if isinstance(v, bool):
        return v
    if isinstance(v, (int, long, float)):
        return v
    try:
        inner = getattr(v, 'value')
        if isinstance(inner, (int, long, float, bool)):
            return inner
    except Exception:
        pass
    return None


def _deep(o, d=0, maxd=4):
    """结构化深挖：转成纯数据，方便 JSON。"""
    if d > maxd:
        return '<maxdepth>'
    if o is None or o is True or o is False:
        return o
    nv = num(o)
    if nv is not None and not isinstance(o, (dict, list, tuple)):
        if isinstance(nv, float) and (nv != nv or nv > 1e308 or nv < -1e308):
            return None
        return nv
    if isinstance(o, basestring):
        return o[:300] if len(o) > 300 else o
    if isinstance(o, dict):
        out = {}
        ks = list(o.keys())
        for k in ks[:300]:
            out[str(k)] = _deep(o[k], d + 1, maxd)
        if len(ks) > 300:
            out['__more__'] = len(ks) - 300
        return out
    if isinstance(o, (list, tuple, set)):
        items = list(o)
        out = [_deep(x, d + 1, maxd) for x in items[:80]]
        if len(items) > 80:
            out.append('<+%d more>' % (len(items) - 80))
        return out
    if d >= 2:
        return {'__type__': type(o).__name__, '__repr__': repr(o)[:200]}
    sub = {}
    try:
        keys = [k for k in dir(o) if not k.startswith('_')]
    except Exception:
        keys = []
    for k in keys[:60]:
        try:
            v = getattr(o, k)
        except Exception:
            continue
        try:
            sub[k] = _deep(v, d + 1, maxd)
        except Exception:
            sub[k] = '<err>'
    if not sub:
        return {'__type__': type(o).__name__, '__repr__': repr(o)[:200]}
    return sub


_R = {}
_T0 = time.time()


def err(at, e):
    _R.setdefault('errors', []).append({'at': at, 'error': '%s: %s' % (type(e).__name__, e)})


def safe(fn, name, default=None):
    try:
        return fn()
    except Exception, e:
        err(name, e)
        return default


def stage(name, fn):
    try:
        fn()
        log('阶段完成: %s' % name)
    except Exception, e:
        err('stage:' + name, e)
        log('阶段失败: %s -> %s: %s' % (name, type(e).__name__, e))


# ============================================================
#  ① 候选事件名单扫描（最关键：找实时事件）
# ============================================================
_CAND_EVENTS = [
    # 对局生命周期
    'onBattleStart', 'onBattleEnd', 'onBattleLoading', 'onBattleResults',
    'onBattleStatsReceived', 'onReceiveBattleResults', 'onBattleFinished',
    'onBattlePaused', 'onBattleLeave', 'onBattleJoin',
    # 玩家 / 实体
    'onPlayerAdded', 'onPlayerRemoved', 'onPlayerSpawned', 'onPlayerDeath',
    'onPlayerRespawned', 'onPlayerDisconnected', 'onPlayerKilled', 'onPlayerStats',
    'onEntityAdded', 'onEntityRemoved', 'onEntityDeath', 'onEntityDestroyed',
    'onEntityVisibilityChanged', 'onShipSpawned', 'onShipDeath', 'onShipDestroyed',
    'onShipLoaded', 'onShipUnloaded', 'onShipDeath', 'onShipAdded', 'onShipRemoved',
    # 伤害 / 命中
    'onDamageReceived', 'onReceiveDamage', 'onDamage', 'onDamageDealt',
    'onDamageEvent', 'onHit', 'onHitEvent', 'onPenetration', 'onOverPenetration',
    'onCitadel', 'onShellHit', 'onBombHit', 'onTorpedoHit', 'onFire', 'onFlood',
    'onModuleDamaged', 'onModuleCritical', 'onModuleDestroyed', 'onModuleBreak',
    'onArmorPenetration', 'onSplashDamage', 'onDestroyed',
    # 点亮
    'onVisibilityChanged', 'onShipVisibilityChanged', 'onEnemySpotted', 'onSpotted',
    'onDetected', 'onHidden', 'onRadarDetected', 'onSonarDetected', 'onSpotting',
    # 击杀 / 成就 / 绶带
    'onKill', 'onKillEvent', 'onAchievement', 'onAchievementEarned', 'onRibbon',
    'onRibbonEarned', 'onGotRibbon', 'onAssist', 'onFirstBlood',
    # 通讯
    'onBattleChatMessage', 'onChatMessage', 'onTeamMessage', 'onReceiveChatMessage',
    'onChatReceive', 'onQuickCommand', 'onSendChat',
    # 帧 / 时钟
    'onTick', 'onFrame', 'onUpdate', 'onRender', 'onGameTick', 'onSecond', 'onTimer',
    # 输入
    'onKeyDown', 'onKeyUp', 'onMouseDown', 'onMouseUp', 'onMouseWheel', 'onMouseMove',
    # 摄像机 / 准星 / 瞄准
    'onCameraChanged', 'onCameraUpdate', 'onCameraMoved', 'onCameraZoom',
    'onCrosshairPositionChanged', 'onAimPositionChanged', 'onAimLock', 'onLockChanged',
    'onTargetLock', 'onTargetChanged', 'onTargetSelected', 'onRanging',
    # 武器
    'onTorpedoLaunched', 'onShotFired', 'onFireWeapon', 'onWeaponFired',
    'onConsumable', 'onConsumableUsed', 'onAbilityUsed', 'onArtilleryFired',
    # 航空
    'onPlaneKilled', 'onPlaneLost', 'onSquadronUpdate', 'onAirDefense',
    'onSquadronSpawned', 'onSquadronAttack', 'onSquadronLost', 'onAirSupport',
    # 团队 / 占点
    'onTeamScoreChanged', 'onScoreChanged', 'onCapturePoint', 'onCapturePointsChanged',
    'onZoneCapture', 'onBaseCapture',
    # 小地图 / UI
    'onMinimapScaleChanged', 'onMinimapUpdate', 'onMinimapResize', 'onHudUpdate',
    'onHUDUpdate', 'onToggleUI', 'onUiUpdate', 'onInterfaceUpdate',
    # 其它
    'onBattleTypeChanged', 'onGameModeChanged', 'onScenarioUpdate', 'onWeatherChanged',
    'onHealthChanged', 'onShipHealthChanged', 'onStatChanged', 'onSpeedChanged',
    'onShipSpeedChanged', 'onShipPositionChanged', 'onSmoke', 'onSmokeScreen',
    'onLogin', 'onLogout', 'onLobby', 'onReplayStart', 'onReplayEnd',
    'onBattleEvent', 'onGameEvent', 'onEvent', 'onGameAction', 'onAction',
    'onUpdateShip', 'onRefresh', 'onSync', 'onStateChanged', 'onTeamChanged',
]

_EV = {'present': [], 'fired': {}, 't0': _T0}
_EV_COUNT = {}
_EV_LAST_WRITE = [0.0]


def _mk_handler(name):
    def h(*a, **kw):
        try:
            n = _EV_COUNT.get(name, 0)
            _EV_COUNT[name] = n + 1
            if n < 3:
                payload = {'event': name, 'argc': len(a), 'n': n}
                if kw:
                    payload['kwargs'] = repr(kw)[:300]
                for i, x in enumerate(list(a)[:4]):
                    payload['arg%d' % i] = _deep(x, 0, 4)
                payload['arg_repr'] = repr(a)[:800]
                _write('ev_%s_%d.json' % (name, n), _json(payload))
            now = time.time()
            if now - _EV_LAST_WRITE[0] > 2.0:
                _EV_LAST_WRITE[0] = now
                _EV['fired'] = dict(_EV_COUNT)
                _write('events_fired.json', _json(_EV))
        except Exception, e:
            log('ev %s handler err: %r' % (name, e))
    return h


def s_events_scan():
    out = _EV
    for name in _CAND_EVENTS:
        try:
            has = hasattr(events, name)
        except Exception:
            has = False
        if not has:
            continue
        out['present'].append(name)
        try:
            getattr(events, name)(_mk_handler(name))
            out.setdefault('hooked', []).append(name)
        except Exception, e:
            out.setdefault('hook_failed', []).append('%s: %r' % (name, e))
    _write('events_present.json', _json(out))
    _R['events'] = {'present_count': len(out['present']),
                    'present': out['present'][:120]}


# ============================================================
#  ② 结算 dict 结构化深挖（不截断）
# ============================================================
_STATS = {'fires': 0}


def s_stats_event():
    out = {'hooked': False}
    _STATS['fires'] = 0

    def _on_stats(*args, **kwargs):
        try:
            _STATS['fires'] += 1
            n = _STATS['fires'] - 1
            payload = {'fire': _STATS['fires'], 'argc': len(args),
                       't': round(time.time() - _T0, 1)}
            if kwargs:
                payload['kwargs'] = _deep(kwargs, 0, 3)
            payload['args'] = [_deep(a, 0, 6) for a in list(args)[:6]]
            _write('stats_full_%d.json' % n, _json(payload))
            _write('stats_full.json', _json(payload))
            log('结算事件 #%d 已落盘' % _STATS['fires'])
        except Exception, e:
            log('stats handler error: %r' % e)

    for evname in ('onBattleStatsReceived', 'onBattleResults', 'onReceiveBattleResults'):
        if hasattr(events, evname):
            try:
                getattr(events, evname)(_on_stats)
                out[evname] = 'hooked'
                out['hooked'] = True
            except Exception, e:
                out[evname] = 'hook failed: %s' % e
        else:
            out[evname] = 'not present'
    _R['stats_event'] = out


# ============================================================
#  ③ hoop 采样 + projectPoint 标定
# ============================================================
_HOOP = {'samples': 0, 'nonzero': None, 'ok': False}


def _hoop_nonzero(d):
    if not isinstance(d, dict):
        return False
    for k in ('hoopH', 'hoopV', 'pitch'):
        v = d.get(k)
        if isinstance(v, (int, long, float)) and not isinstance(v, bool) and abs(v) > 1e-6:
            return True
    for k in ('hitPos', 'gunPos', 'hitDir', 'gunDir'):
        v = d.get(k)
        if isinstance(v, dict):
            for kk in list(v.keys()):
                if isinstance(v[kk], (int, long, float)) and abs(v[kk]) > 1e-6:
                    return True
    return False


def _self_info():
    try:
        ids = battle.getPlayersInfo()
    except Exception:
        return None, []
    ids = list(ids)
    me = None
    for pid in ids[:40]:
        info = safe(lambda p=pid: battle.getPlayerInfo(p), 'getPlayerInfo')
        if info is not None and safe(lambda i=info: getattr(i, 'isOwn'), 'isOwn') is True:
            me = info
            break
    return me, ids


def _pos_of(info):
    """尽量拿到世界坐标 (x, y, z)。"""
    if info is None:
        return None
    cands = []
    for path in ('position', 'worldPosition', 'pos'):
        cands.append(lambda p=path: getattr(info, p))
    for path in ('position', 'worldPosition', 'pos'):
        cands.append(lambda p=path: getattr(getattr(info, 'shipGameData'), p))
    for fn in cands:
        v = safe(fn, 'pos')
        if v is None:
            continue
        x = safe(lambda v=v: getattr(v, 'x'), 'pos.x')
        y = safe(lambda v=v: getattr(v, 'y'), 'pos.y')
        z = safe(lambda v=v: getattr(v, 'z'), 'pos.z')
        if x is None and isinstance(v, (list, tuple)) and len(v) >= 3:
            x, y, z = v[0], v[1], v[2]
        nx, ny, nz = num(x), num(y), num(z)
        if nx is not None and nz is not None:
            return (nx, ny if ny is not None else 0.0, nz)
    return None


def _proj_test(tag):
    out = {'tag': tag}
    try:
        import SpatialUI
    except Exception, e:
        out['import'] = '%r' % (e,)
        return out
    me, ids = _self_info()
    pts = {}
    sp = _pos_of(me)
    if sp:
        pts['self'] = sp
    for pid in ids[:8]:
        info = safe(lambda p=pid: battle.getPlayerInfo(p), 'getPlayerInfo')
        p = _pos_of(info)
        if p:
            pts['p%d' % pid] = p
    res = {}
    for nm in pts.keys():
        t = pts[nm]
        r = safe(lambda t=t: SpatialUI.projectPoint(t), 'pp.' + nm)
        res[nm] = {'in': [_round(v) for v in t], 'out': repr(r)[:160]}
    if sp:
        res['self_reproj'] = repr(safe(lambda: SpatialUI.reprojectPoint(sp), 'reproj'))[:160]
        res['self_3args'] = repr(safe(lambda: SpatialUI.projectPoint(sp[0], sp[1], sp[2]), 'pp3'))[:160]
        # 从自己往正前方 1000 米投一个点，看输出是否随视角变化
        fwd = (sp[0], sp[1], sp[2] + 1000.0)
        res['self_fwd1000'] = {'in': [_round(v) for v in fwd],
                               'out': repr(safe(lambda: SpatialUI.projectPoint(fwd), 'ppf'))[:160]}
    out['points'] = res
    # 屏幕尺寸推断
    out['screen_guess'] = {'w': 2560, 'h': 1440}
    return out


def _round(v):
    try:
        return round(float(v), 2)
    except Exception:
        return None


def tick_hoop():
    """每 2 秒采样一次 hoop，直到拿到非零值。"""
    if _HOOP['ok']:
        return
    try:
        ids = battle.getPlayersInfo()
        if not ids:
            return
    except Exception:
        return
    if not hasattr(battle, 'getSelfHoopRanging'):
        _HOOP['ok'] = True
        _R['hoop_missing'] = 'battle 没有 getSelfHoopRanging'
        return
    r = safe(lambda: battle.getSelfHoopRanging(), 'hoop')
    if r is None:
        return
    d = _deep(r, 0, 3)
    _HOOP['samples'] += 1
    nz = _hoop_nonzero(d)
    _R['hoop_samples'] = _HOOP['samples']
    _R['hoop_last'] = d
    if nz and _HOOP['nonzero'] is None:
        _HOOP['nonzero'] = d
        _R['hoop_nonzero'] = d
        _R['hoop_nonzero_t'] = round(time.time() - _T0, 1)
        _R['project_after_hoop'] = _proj_test('after_hoop_nonzero')
        _write('hoop_nonzero.json', _json(d))
        _write('unit_probe6.json', _json(_R))
        log('hoop 出现非零值，投影测试已落盘')
    if _HOOP['samples'] >= 60:
        _HOOP['ok'] = True
        _write('unit_probe6.json', _json(_R))


# ============================================================
#  ④ getPlayerInfo 完整属性表（自己 / 敌人 / 队友）
# ============================================================
def s_player_fields():
    out = {}
    me, ids = _self_info()
    picked = []
    if me is not None:
        picked.append(('self', me))
    others = 0
    for pid in ids[:30]:
        info = safe(lambda p=pid: battle.getPlayerInfo(p), 'getPlayerInfo')
        if info is None or info is me:
            continue
        if others >= 2:
            break
        others += 1
        picked.append(('other%d' % others, info))
    for nm, info in picked:
        entry = {}
        try:
            entry['dir'] = [k for k in dir(info) if not k.startswith('_')][:120]
        except Exception, e:
            entry['dir'] = '%r' % (e,)
        entry['deep'] = _deep(info, 0, 3)
        out[nm] = entry
    _R['player_fields'] = out


# ============================================================
#  ⑤ battle 模块候选方法
# ============================================================
_CAND_METHODS = [
    'getSelfHoopRanging', 'getSelfPlayerInfo', 'getPlayerInfo', 'getPlayersInfo',
    'getCamera', 'getCameraInfo', 'getCrosshairPosition', 'getLockedTarget',
    'getTargetInfo', 'getBattleTime', 'getTimeLeft', 'getTeamScore', 'getPlayersList',
    'getSelfShipInfo', 'getShipParams', 'getAmmoParams', 'getAmmoModifiers',
    'getEntities', 'getEntity', 'getMinimap', 'getMapInfo', 'getSpaceInfo',
    'getBattleState', 'getBattleType', 'getGameMode', 'getWeather', 'getVisibility',
    'getDistance', 'getRanging', 'getAimPoint', 'getFireControl', 'getSelfYaw',
    'getSelfPosition', 'getSelfSpeed', 'getSelfHealth', 'getSelfVisibility',
    'getSelfConsumables', 'getSelfTorpedoes', 'getSelfArtillery', 'getSelfAirDefense',
    'isAlive', 'isBattleActive', 'getTeamsInfo', 'getSquadronsInfo', 'getPlanesInfo',
    'getCapturePoints', 'getBattleResults', 'getStats', 'getScore', 'getReplayInfo',
]


def s_battle_methods():
    out = {}
    for m in _CAND_METHODS:
        try:
            has = hasattr(battle, m)
        except Exception:
            has = False
        if not has:
            continue
        fn = safe(lambda n=m: getattr(battle, n), 'getattr.' + m)
        entry = {'present': True, 'callable': callable(fn)}
        if callable(fn):
            r = safe(lambda f=fn: f(), 'call.' + m)
            if r is not None:
                entry['noarg'] = repr(r)[:200]
                try:
                    entry['noarg_deep'] = _deep(r, 0, 2)
                except Exception:
                    pass
            else:
                entry['noarg'] = None
        out[m] = entry
    _R['battle_methods'] = out


# ============================================================
#  ⑥ 血量专项：C# 侧一直报「满血 77200 却显示 0 血」，
#     说明某个 accessor 读到的不是数值（或是 SafeClass 包装）。
#     把能想到的血量访问路径全试一遍，记录类型/repr/数值。
# ============================================================
_HEALTH_PATHS = [
    ('p.health', lambda p: getattr(p, 'health')),
    ('p.maxHealth', lambda p: getattr(p, 'maxHealth')),
    ('p.hp', lambda p: getattr(p, 'hp')),
    ('p.currentHealth', lambda p: getattr(p, 'currentHealth')),
    ('gd.health', lambda p: getattr(getattr(p, 'shipGameData'), 'health')),
    ('gd.healthMax', lambda p: getattr(getattr(p, 'shipGameData'), 'healthMax')),
    ('gd.maxHealth', lambda p: getattr(getattr(p, 'shipGameData'), 'maxHealth')),
    ('gd.currentHealth', lambda p: getattr(getattr(p, 'shipGameData'), 'currentHealth')),
    ('gd.hp', lambda p: getattr(getattr(p, 'shipGameData'), 'hp')),
    ('gd.regenerationHealth', lambda p: getattr(getattr(p, 'shipGameData'), 'regenerationHealth')),
    ('gd.health.value', lambda p: getattr(getattr(getattr(p, 'shipGameData'), 'health'), 'value')),
    ('gd.health()', lambda p: getattr(getattr(p, 'shipGameData'), 'health')()),
]


def _probe_health_of(tag, info):
    out = {'tag': tag}
    for nm, fn in _HEALTH_PATHS:
        try:
            v = fn(info)
        except Exception, e:
            out[nm] = {'err': '%s' % (type(e).__name__,)}
            continue
        entry = {'type': type(v).__name__, 'repr': repr(v)[:120]}
        nv = num(v)
        if nv is not None:
            entry['num'] = nv
        # 若是个对象，看它自己有没有数值型字段
        if nv is None and v is not None:
            sub = {}
            for k in safe(lambda v=v: [x for x in dir(v) if not x.startswith('_')], 'dir', [])[:20]:
                v2 = safe(lambda v=v, k=k: getattr(v, k), 'sub')
                n2 = num(v2)
                if n2 is not None:
                    sub[k] = n2
            if sub:
                entry['fields'] = sub
        out[nm] = entry
    # shipGameData 的完整键（含非数值），看血量到底藏在哪个名字下
    gd = safe(lambda: getattr(info, 'shipGameData'), 'gd')
    if gd is not None:
        try:
            keys = [k for k in dir(gd) if not k.startswith('_')]
        except Exception:
            keys = []
        out['gd_keys'] = keys[:120]
        out['gd_keys_health'] = [k for k in keys
                                 if ('health' in k.lower() or 'hp' in k.lower()
                                     or 'damage' in k.lower())][:40]
    return out


def s_health():
    out = {}
    me, ids = _self_info()
    if me is not None:
        out['self'] = _probe_health_of('self', me)
    n = 0
    for pid in ids[:30]:
        info = safe(lambda p=pid: battle.getPlayerInfo(p), 'getPlayerInfo')
        if info is None or info is me:
            continue
        n += 1
        out['other%d' % n] = _probe_health_of('other%d' % n, info)
        if n >= 2:
            break
    _R['health'] = out


# ============================================================
#  驱动
# ============================================================
_LAST = {'t': 0.0, 'done': False, 'started': False, 'hb': 0.0}


def _heartbeat():
    now = time.time()
    if now - _LAST['hb'] < 10.0:
        return
    _LAST['hb'] = now
    try:
        ids = battle.getPlayersInfo()
        npid = len(list(ids)) if ids else 0
    except Exception:
        npid = -1
    _write('unit_v6_status.json', _json({
        't': round(now - _T0, 1),
        'players': npid,
        'events_present': len(_EV.get('present') or []),
        'events_fired': len(_EV_COUNT),
        'hoop_samples': _HOOP['samples'],
        'stats_fires': _STATS['fires'],
        'stages_done': _LAST['done'],
    }))


def tick():
    _heartbeat()

    # 事件扫描尽早做（进不进对局都扫一次就够）
    if not _LAST['started']:
        _LAST['started'] = True
        stage('events_scan', s_events_scan)
        stage('stats_event', s_stats_event)

    tick_hoop()

    if _LAST['done']:
        return
    now = time.time()
    if now - _LAST['t'] < 5.0:
        return
    try:
        ids = battle.getPlayersInfo()
        if not ids:
            return
    except Exception:
        return
    _LAST['t'] = now
    _LAST['done'] = True
    log('开始探测 v6')

    stage('player_fields', s_player_fields)
    stage('health', s_health)
    stage('battle_methods', s_battle_methods)
    stage('project', lambda: _R.__setitem__('project_early', _proj_test('early')))

    _R['ts'] = now - _T0
    ok = _write('unit_probe6.json', _json(_R))
    log('探测 v6 完成，写文件=%r' % ok)


def loop():
    try:
        tick()
    except Exception, e:
        log('tick error: %r' % (e,))
    callbacks.callback(1.0, loop)


try:
    import callbacks
except:
    pass

log('WowsProbeUnit v6 loaded')
callbacks.callback(1.0, loop)
