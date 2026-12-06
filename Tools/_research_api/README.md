# WoWS 内部 API 全景清单（半成品 · 2026-10-31 冻结）

> **状态：进行中，已冻结。** 结论只覆盖"当前装的 7 个插件 + WowsBAProbe 实测输出"。
> 未完成项集中列在第 6 节，续做时从那里接。
>
> ---
> ### 第二轮补充（2026-10-31 晚）：覆盖 15 个插件 + 4 个 pyc 反编译 + v2 API
>
> 新增产物（同目录）：
> - **`API_全景清单.md`** —— 汇总版：v1/v2 两代 API、模块清单、事件表、组件类型表、能力边界、15 条需求映射
> - `api_group_a_modforge.md` —— ModForge（资源注入引擎）+ AslainsVersionChecker + ModSchemas
> - `api_group_b_ttaro.md` —— TTaroModUtils / TTaroTeamPanel（配置框架 + dataHub 发布）
> - `api_group_c_gameplay.md` —— HidingTimer / PenetrationCalculator / VisibleAngleOfImpact / UnderwaterHitViewer / SEA_*
> - `api_group_d_pyc.md` —— **ThreeDimentionalRadar / Radio / MinimapSubPinger / WoWSAchievements（原 .pyc 已全部反编译）**
>
> 三条会改结论的修正：
> 1. **4 个"读不出"的 pyc 插件其实可读**：根因是 `marshal27.py` 的 `interned` 表没初始化，
>    撞到 `TYPE_STRINGREF('R')` 就抛错被误判成"加密"。补一行后 `uncompyle6` 100% 还原。
> 2. **存在 API v2 模组**（`API_VERSION='API_v2.0'`）：无 `init/destroy`，模块顶层执行，
>    `BWPersonality._mod<Name>` 挂 uninstall 闭包，`onDel()` 卸载。它们用的是
>    `SpatialUI` + `BigWorld.player().spatial.objectsInRange` + `Avatar.Vary`（每帧回调）+ `dh.DataHubStorage`。
> 3. **世界坐标单位 = 30 米/单位**（`ThreeDimentionalRadar/Main.py:40-41` 的 `METER_TO_BW=1/30`），
>    与本项目记录的 10.0 冲突 → 第 6 节第 5 条的口径问题由此可解释，需一次同帧对比定案。
>
> **证据等级说明**
> - `[实测]` = WowsBAProbe 在本机 build `13357822` 上跑出来的 JSON / log（一手、可复现）
> - `[源码]` = 已装插件 `.py` 里的真实调用点（文件:行）
> - `[exe]` = `WorldOfWarships64.exe` 字符串 / RTTI（偏移已给）
> - `[推断]` = 由上面推出来但没直接打到的，一律标注
>
> **重要前提（会改变很多结论）**：`res/scripts.zip` 里的 ModsAPI（`scripts/ModsShell/API_v_1_0/*.pyc`）
> 是 **Lesta 加密格式**：`03f30d0a` 头 + 一个只会 `exec` 水印字符串的 stub + 密文块
> （`events.pyc` 实测：`co_consts[3]` 长 4945 字节的密文，`co_names` 只有 `('locals',)`）。
> 所以 **方法名/字段名不可能静态读出来**，只能靠"插件调用点 + 运行时探针"。
> 上一轮 `_research_20260927/decompiled/` 里那 28 个"反编译产物"每个只有 5 行头、正文为空，
> **不能当资料引用**（uncompyle6 对加密 code object 输出空）。

---

## 1. 模块清单

### 1.1 运行时真实存在的模块（15 个）

`[实测] WowsBAProbe/probe_env.json` → `api_present` 全 true，且出现在 `builtins()` 里：

```
web contentSdk dock utils flash customPorts devmenu callbacks replay
ui battle input dataHub events constants
```

证据：`probe_env.json` 的 `"api_present":{...15 个全 true}` + `"builtins":[...]` 列表并列出现同名项。
同文件里还有 `basestring/cmp/long/unichr/xrange` → **确认游戏内 Python 是 2.7**。

> 注意：`SpatialUI` **不在** `probe_env.json` 的 builtins 里，但 `minimap_probe.json` 里它 `present:true`。
> 说明它是在**进对局后**才注入的（或按需注入），`[推断]` 不可靠，待复核。

### 1.2 逐模块可用方法

| 模块 | 已证实方法/成员 | 能力分类 | 证据 |
|---|---|---|---|
| `ui` | `createUiElement()`, `deleteUiElement(id)`, `addDataComponentWithId(id, key, dict)`, `updateUiElementData(id, dict)`, `getUserPrefs(section, key, default)`, `getLengthOnMiniMap(bw)` | 写数据到 UI | `[实测] minimap_probe.json` ui=5 members（**dir() 漏报 getLengthOnMiniMap**，见 1.3）；`[源码] TTaroMinimap/EntityController.py:24,25,33,42`、`TTaroMinimap/Main.py:88`、`TTaroModUtils/DataHub.py:27,28,41,50`、`TTaroModUtils/Main.py:1003`、`PenetrationCalculatorPy/Main.py:57,58,118,120`、`TTaroModUtils/Util.py`（getUserPrefs 实测 `('battle','minimapSizeIndex',2.0) -> 2.0`，见 `minimap_probe.json` diag[4]） |
| `flash` | `call`, `addExternalCallback`, `removeExternalCallback`, `loadFlashMod`, `loadPyMod`, `reloadMod`, `unloadMod`, `getModsStatus` —— **只有这 8 个** | 与 AS3 互调 | `[实测] minimap_probe.json` modules.flash.memberCount=8 |
| `SpatialUI` | 61 个成员，见附录 A。要点：`Rect/Box/Lines/LineStrip/Triangles/Ellipse/EllipseContour/Regular/CurvedQuad` 建图元；`setParams/remove/visible/setPlane/spaceMode/setTransform` 控制；`projectPoint`、`reprojectPoint`（3D↔2D 投影）；`taSet/taRemove/taToggle/taToggleShipsHighlighting`；常量 `SM_3D/SM_2Dto3D/SM_2Dto3D_CLIPPING/SM_2D`、`DT_BIT_*`、`MAX_MESHES` | **纯绘制** | `[实测] minimap_probe.json` |
| `events` | 17 个真实事件，见第 3 节 | 事件订阅 | `[实测] probe_events.json` |
| `battle` | 15 个已证方法，见 1.4 | 只读查询 | `[实测] p*_battle.json._methods_present` |
| `dataHub` | `getEntityCollections(name)`, `getSingleEntity(name)` | 只读查询 | `[源码] TTaroMinimap/Main.py:54,138,146,198`、`TTaroModUtils/Util.py:116,139`、`[实测] p*_pos.json` |
| `constants` | 命名空间：`UiComponents`, `WeaponType`, `ProjectileTypes`, `ShipTypes`, `Battle` | 只读常量 | `[源码] PenetrationCalculatorPy/Main.py:111,186,201`、`TTaroMinimap/Main.py:13,14`、`TTaroModUtils/Util.py:119,142`；`[实测] constants.UiComponents.minimapOption == 123`（`minimap_probe.json` diag[0]） |
| `callbacks` | `perTick(fn)`, `callback(delay, fn)`, `cancel(handle)` | 定时/每帧 | `[源码] PenetrationCalculatorPy/Main.py:66,67`、`TTaroModUtils/Main.py:171,765,914`、`PrefsStore.py:376,387` |
| `utils` | `logInfo(msg)`（单参！）, `logError`, `getModDir()`, `jsonDecode(text)`, `jsonEncode(obj)` | 日志/工具 | `[源码] ModForge/Logger.py:12,16`（单参）、`PenetrationCalculatorPy/Main.py:77`（**双参，实测不报错**，说明接受 *args 或第二参被忽略，待验证）、`ModForge/Paths.py:6`、`TTaroModUtils/Util.py:25,29,84` |
| `input` | 未探明（只在 `probe_env.json` 里存在，无任何调用点） | 按键或输入（待验证） | `[实测] probe_env.json` |
| `web` / `dock` / `contentSdk` / `customPorts` / `devmenu` / `replay` | 存在但 `dir()` 返回空（`dock`/`contentSdk` 实测 0 成员） | 未知，本清单不覆盖 | `[实测] minimap_probe.json` modules.dock/contentSdk memberCount=0 |

### 1.3 dir() 不可信（重要教训）

`ui` 的 `dir()` 只给 5 个，但 `TTaroMinimap/Main.py:88` 实打实调了 `ui.getLengthOnMiniMap(bw)`。
→ **`dir()` 会漏报**（`WowsBAProbe/Main.py:22` 注释也记了这条），"dir 里没有" ≠ "不存在"。
反过来 `flash` 只有 8 个、`getRoot` 不在其中，是**候选名单 60+ 名字逐个 probe 过**的否定结论（`WowsBAProbe/Main.py:1512-1539`），可以信。

### 1.4 `battle` 已证方法（15/43 候选命中）

`[实测] p131146_t45_battle.json._methods_present` 全 true：

```
getSelfPlayerInfo()   getPlayersInfo()      getPlayerInfo(pid)
getPlayerShipInfo(pid) getSelfPlayerShip()  getObserverShip()
isObserverMode()      getPlayerByVehicleId() getSelfHoopRanging()
getAmmoParams(ammoId) getAmmoModifiers()    getBulletKrupp(ammo, modifiers)
getAmmoImpactSpeed(ammo, gunPos, gunDir)    getSelectedAmmoId(weaponType)
getBattleStatistics()
```

未命中（探针试过、不存在）：`getMinimapInfo` `getTeamInfo` `getDamageStat` `getVisibilityInfo`
`getConsumableInfo` `getShipInfo` `getShips` `getEntities` `getVehicles` `getBattleResult`
`getBattleTimer` `getTeamScore` `getTargetInfo` `getAimInfo` `getLockedTarget` 等
（`WowsBAProbe/Main.py:394-412` 候选表 vs `_methods_present` 差集）。

**返回结构实测**（`p131146_t45_battle.json`）：

```
getSelfPlayerInfo() = {
  id, avatarId, name, clanTag, teamId, isBot, isOwn, isAlive,
  shipId, shipParamsId, maxHealth,
  shipConfig:  { shipId, name('PVSB010_Libertad'), level, exp, shipParams{} },
  crewParams:  [4287800656, [null,null,null,null]],
  shipComponents: { artillery:'A_Artillery', hull:'A_Hull', engine:'A_Engine',
                    torpedoes:'TorpedoesDefault', airDefense:'A_AirDefense',
                    fireControl:'A_FireControl', directors:'A_Directors', ... 共 38 键 },
  shipGameData: { health, isVisible, isShipVisible, teamId, yaw, pitch,
                  regenerationHealth, speed }        # ← speed 只有自己有，见 4.2
}
getAmmoModifiers() = { rocketKruppMultiplier, bombKruppMultiplier,
                       artilleryKruppMultiplier, GMPenetrationCoeffCS, GMPenetrationCoeffHE }
getSelfHoopRanging() = { isReady, hoopH, hoopV, pitch,
                         gunPos{x,y,z,yaw,pitch,...}, gunDir{...},
                         hitPos{...}, hitDir{...} }      # ← 准星落点，见 4.1
getAmmoParams(id) = { id, ammoType('AP'|'HE'|'CS'), alphaPiercingHE, alphaPiercingCS,
                      bulletMass, bulletDiametr, bulletSpeed, bulletRicochetAt,
                      bulletAlwaysRicochetAt, bulletDetonator, bulletDetonatorThreshold,
                      bulletCapNormalizeMaxAngle, typeinfo.species }
```

`getPlayersInfo()` 返回 **dict of dict**（键=playerId），且每个玩家的 `shipGameData`/`shipConfig`/`shipComponents` 都是**空 dict**（远端船无本地游戏数据）；
要拿字段必须先 `getPlayerInfo(pid)` 换成**对象**（属性访问），这是踩过的坑（`[源码] WowsBAProbe/Main.py:1070`）。

### 1.5 exe 侧（C++ 绑定）能证明什么

- `PyDataHub` / `PyCollection` 真实存在，且带方法名字符串 ——
  `[exe] 0x24AA440` 邻域：`createDataHub, createElement, destroyElement, updateStageSize,
  addComponent, createComponent, removeComponent, removeEntity, getCollection, getId,
  createSorting, createFiltering, filterUpdated, createChild, removeChild,
  insertFront, insertFrontById, addById, removeById, createNode, createNodeById,
  deleteNode, removeNodeAt, setNode, setCollection, updateIndexes, updateSorting,
  setAttribute, callEvent, addEventListener`
  → `ui.addDataComponentWithId` 底层就是 `PyCollection::addComponent`。
- `PyKeyEvent` 属性：`isCtrlDown, isShiftDown, isKeyDown, modifiers`（`[exe] 0x2475D38` 邻域）；
  同区还有 `key, cursorPosition, character, repeatCount`、`BigWorld.pushKeyEvent`。
- `PyMouseEvent`：`cursorPosition, character, repeatCount`（`[exe] 0x2475E50`）+ `dx, dy`（`[源码] TTaroModUtils/Main.py:579,582` 实测用到）。
- `PyCamera`/`PyGameplayCamera`：`worldToScreenCoords, getAspectRatio, setActiveCameraWithBlend, setRotateYPR`（`[exe] 0x2498030` 邻域）。
- **`PyModuleMethodLink` 只有 RTTI 名字，没有任何方法名字符串**（`[exe] 0x2B535C8`，全 exe 仅 1 处）。
  → 任务假设的"exe 里 PyModuleMethodLink 注册表字符串"**不存在**；白名单是 Python 侧数据驱动 + 加密的。
  同理 `onReceiveShellInfo` / `UiComponents` / `getLengthOnMiniMap` 在 exe 里 grep 全为 0。

---

## 2. 数据组件清单（`constants.UiComponents.*` + dataHub 实体/组件模型）

### 2.1 组件模型（实测的通用 API）

一个 dataHub 实体 = 若干"组件"，组件通用成员（`[实测] p131146_t45_pos.json` gunTarget._diag.comp_fields）：

```
CLASS_ID, classID, className, IS_SYNCHRONIZED, synchronized, synchronize,
entity, getData(), getKey(), getKeyProperties(), getProperties(), sfc, fini, toString
+ 每个组件自己的 ev*Changed 事件（.add/.remove）
```

Entity 通用成员（同文件 `comp_entity_fields`）：
`id, add, remove, safeRemove, updateOrCreate, has, refs, sfe, listComponentIds, isEmpty, fini, toString`，
私有 `_Entity__components / _Entity__hub / _Entity__refs`。

取法（固定两段）：
```python
coll = dataHub.getEntityCollections('shipBattleInfo')     # 集合
ent  = coll[0]                                            # 元素就是组件
comp = ent[constants.UiComponents.shipBattleInfo]         # 或 ent['shipBattleInfo']?
ship = ent[constants.UiComponents.<name>]
entity = ship.entity                                      # 组件→实体
pos    = entity.mapPosition.position                      # x/y/z 在 .position 上
```

### 2.2 实际有数据的集合（`[实测] p*_pos.json`，14 个）

| 集合名 | 条数(样例) | 已证字段（`getProperties()`） | 用途 |
|---|---|---|---|
| `shipBattleInfo` | 18 | `playerId, shipId, cloneShipId, isRealParams, shipTTX, condensedTTX, altFireMode, rageFireMode, armaments, mainConsumables, altConsumables, tacticalConsumables, …(共13+)` | 全船消耗品/装备（`TTaroMinimap` 靠它算雷达/水听距离） |
| `mods_ShipParamsInBattle` | 18 | `avatarId, teamId, isBot, levelRome, shipTTX` | 玩家↔船映射 |
| `vehicle` | 8~9 | `id, isObserved, appearing, visibilityFlags` | 载具本体 + mapPosition/screenPosition |
| `vehicleInfo` | 8~9 | `id, shipInfoEntityId` | 载具→船信息 |
| `minimapMarker` | 7~14 | `layer, zindex` | 小地图标记（**id 不是船 id**，要借 vehicle 组件，见 `WowsBAProbe/Main.py:1356-1362`） |
| `worldMarker` | 4~11 | `layer, zindex` | 世界标记 |
| `circle` | 23~25 | `radius, innerRadius` | 圈（烟/占点/水听），组合件含 `circle,distance,interactiveZone,progress,quickCommand,relation,worldPosition` |
| `interactiveZone` | 2~3 | `id, name, type, tag, state, radius, visualId, ownerId, visualType` | 交互区（占点/维修圈） |
| `gunTarget` | 6~9 | `azimuth, offset, invalid, unreachable, rotated` + `evAzimuthChanged/evOffsetChanged/evRotatedChanged/evInvalidChanged/evUnreachableChanged` | **炮塔指向**（见 4.1） |
| `aimLock` | 1（单例） | `cameraDiffYaw, lockRelativeShipYaw, angleLock, sectorLock, observeLock` | **镜头/锁定**（见 4.1） |
| `nearestEnemyIndication` | 1（单例） | `yawToNearestEnemy, showNearestEnemy` + `evYawToNearestEnemyChanged` / `evShowNearestEnemyChanged` | RPF 最近敌人方位 |
| `weatherIndication` | 1 | `weatherState, weatherTimeLeft` | 天气/气旋 |
| `battleTimer` | 1 | `battleTime`（同实体还有 `battleDamage,battleData,battleInfo,battleState,customElementsVisibility`） | 对局时间 |
| `smokeIndication` | 1 | 未取到 | 烟幕 |

### 2.3 单例集合（`getSingleEntity`）

| 名字 | 字段 | 证据 |
|---|---|---|
| `stage` | `width`, `height` | `[源码] TTaroModUtils/Util.py:116-124`（**这就是"屏幕尺寸"的正解**，比 `flash.screenResolution` 靠谱——后者不存在） |
| `userPrefs` | `.userPrefs` → dict，含 `chatBoxWidth` 等分区 | `[源码] TTaroModUtils/Util.py:139-144` |
| `minimapOption` | 记录形如 `{className:'minimapOption', field:'value', key:29972, value:100, category, synchronized}`，`len=9` | `[实测] minimap_probe.json` diag[2],[3] |
| `battleChatAndLog` | `evMessageReceived`（.add/.remove） | `[源码] TTaroMinimap/Main.py:142-143` |
| `battleChatAndLogMessage` | `playerId`, `message` | `[源码] TTaroMinimap/Main.py:198-205` |

### 2.4 自定义组件（写数据给 UI / 给外部读）

任意 key 都能建：
```python
uiID = ui.createUiElement()
ui.addDataComponentWithId(uiID, 'modPenetrationCalculator', {'penetration': -1})
ui.updateUiElementData(uiID, {...})
ui.deleteUiElement(uiID)
```
`[源码] PenetrationCalculatorPy/Main.py:57-58,118-120`、`TTaroModUtils/DataHub.py:27-50`（`modPrefs.*` 命名空间，`REGISTRY_KEY='modPrefs.registry'`）。
→ **这是模组向外部程序（我们的 C# 端）吐数据的主通道**。

---

## 3. 事件清单

### 3.1 实测存在（17 个）+ 参数形态

`[实测] probe_events.json`：65 个候选，只有以下 17 个 `subscribed`，其余全 `NO ATTR`。

| 事件 | 参数（实测） | 证据 |
|---|---|---|
| `onReceiveShellInfo` | `(shooterVehicleId, targetVehicleId, ammoId, …, args[7]=世界坐标(x,y,z), args[8]=float)`；实测样本 `shooter=1265368, target=1265359, ammo=4278174032, world=(-435.63,0.56,198.82), speedish=6.086` | `shell_131146.json` + `[源码] WowsBAProbe/Main.py:1385-1419`；args[3..6] **未探明** |
| `onReceiveDamagesOnShip` | `(victimVehicleId, [{'vehicleID':int,'damage':float}, …])` | `dmg_131146.json` + `Main.py:1425-1456` |
| `onBattleShown` | `()` 无参 | `ev_onBattleShown.log` |
| `onBattleQuit` | `()` | `[源码] PenetrationCalculatorPy/Main.py:208` |
| `onBattleStart` / `onBattleEnd` | `()` | `ev_onBattleStart.log` / `ev_onBattleEnd.log` |
| `onBattleStatsReceived` | 未记录到触发 | `probe_events.json` |
| `onArtilleryAmmoChanged` | `(ammoId:int/long)` 实测 `arg0=4256153936L` | `ev_onArtilleryAmmoChanged.log` |
| `onWeaponTypeChanged` | `(weaponType:int)` 实测 6 / 2 | `ev_onWeaponTypeChanged.log` |
| `onArtilleryFireModeChanged` | `(*args)` 插件不读参 | `[源码] PenetrationCalculatorPy/Main.py:198` |
| `onSquadronActivated` | `(bombParamsId)` | `[源码] PenetrationCalculatorPy/Main.py:190` |
| `onSquadronDeactivated` | `(…)` | 同上 :194 |
| `onKeyEvent` | `(PyKeyEvent)` —— `.isShiftDown()` 被当**方法**调、`.isKeyDown`/`.isCtrlDown`/`.modifiers` 见 exe | `ev_onKeyEvent.log`、`[源码] TTaroModUtils/Main.py:614` |
| `onMouseEvent` | `(PyMouseEvent)` —— `.dx`, `.dy`, `.cursorPosition`（归一化 x∈[-1,1], y 向上） | `ev_onMouseEvent.log`、`[源码] TTaroModUtils/Main.py:579-587` |
| `onSFMEvent` | 未记录到参数 | `ev_onSFMEvent.log` |
| `onGotRibbon` | 未记录到参数 | `ev_onGotRibbon.log` |
| `onAchievementEarned` | 未记录到参数 | 归档 `ev_onAchievement...log` |

**不存在**（探过、NO ATTR，重要）：`onTargetLocked` `onTargetChanged` `onShipDamage` `onVehicleKilled`
`onConsumableUsed` `onReloadChanged` `onChatMessage` `onTeamScore` `onCapturePoint`
`onMinimapUpdate` `onVisionChanged` `onSmokeCreated` **`onEntityUpdated`**（**根本没有这个事件**）。

### 3.2 单 handler 限制

`[源码] WowsBAProbe/Main.py:1388-1390` 明确记录：同一事件**只能挂一个 handler**，后挂的会**替换**前一个
（现象：`ev_onReceiveShellInfo.log` 在 `_hook_shell_capture` 之后不再增长）。
→ 我们多个功能要共用同一事件时，必须在模组侧自己做**分发器**，不能各自 `events.onXxx`。
（`[源码]` 佐证：TTaroMinimap 对组件事件用 `.add()/.remove()` 是**多播**，与模块级 `events.onXxx` 不同——
组件事件 `evMessageReceived.add(fn)` 支持多订阅，见 `TTaroMinimap/Main.py:143,158`。）

### 3.3 高频驱动

`[源码] WowsBAProbe/Main.py:2964-2971` 用下面 13 个事件当"心跳"来驱动 0.5s 轮询（13/13 全部成功挂上）：
`onKeyEvent, onMouseEvent, onSFMEvent, onReceiveShellInfo, onGotRibbon, onReceiveDamagesOnShip,
onBattleStatsReceived, onAchievementEarned, onWeaponTypeChanged, onArtilleryAmmoChanged,
onArtilleryFireModeChanged, onSquadronActivated, onSquadronDeactivated`
→ **没有 `onTick`/`onFrame`**（候选表里就没有，也没人用过）。

---

## 4. 三个重点缺口

### 4.1 当前瞄准 / 选中敌舰 → **能拿到"炮口指向 + 准星落点 + 锁定状态"，拿不到"锁定的是哪条船"**

已有的三块拼图（都实测存在）：

1. **`battle.getSelfHoopRanging()`** → `isReady, hoopH, hoopV, pitch, gunPos{x,y,z}, gunDir{...}, hitPos{x,y,z}, hitDir`
   —— `hitPos` 就是**准星落点世界坐标**，`pitch` 是落角（`PenetrationCalculatorPy/Main.py:116,126,146` 拿它算入射角）。
2. **`gunTarget` 组件**（每个炮塔一个）→ `azimuth`（炮塔方位角）、`offset`、`rotated/unreachable/invalid`，
   且带 `evAzimuthChanged` 等 5 个事件 —— **炮口实际指向**，可做"是否已转到位"判断。
3. **`aimLock` 组件（单例）** → `cameraDiffYaw, lockRelativeShipYaw, angleLock, sectorLock, observeLock`
   —— 这是**镜头/锁定**那一层；名字很像"锁定了谁"，但实测 `getProperties()` **没有任何 target/entity id 字段**。
   另有 `nearestEnemyIndication.yawToNearestEnemy`（RPF，最近敌人**方位**，非目标 id）。

**结论**：目标 id 只能从两个侧面拿：
- `onReceiveShellInfo` 的 `args[1]`（= 该发炮弹的 target vehicle id）—— **开火时刻**的目标，不是"当前锁定"；
- `gunTarget.azimuth` + 自己船位/朝向 → 反推"炮口射线"，与敌舰位置求交，**间接**得目标（几何推断，有误差）。

**待验证**：`aimLock` 的 5 个字段里 `lockRelativeShipYaw` 是否等价于"相对被锁定船的艏向差"（若是，配合已知敌舰 yaw 可反解 id）；
以及 `WowsBAProbe` 的候选集合名 `mapSector / pointOfInterest / keyTargetMarkerBattle / aimPosition / terrainAim` 是否存在（**没探过**，第 6 节）。

### 4.2 航速 → **自己的船有直接字段；敌舰没有**

- **自己的船**：`battle.getSelfPlayerInfo().shipGameData.speed` —— `[实测]`
  多局采样：`5.31 / 39.28 / 32.13 / 44.79 / 33.16`（t08 全为 `0.0`，t45 有值）。
  证据：`p090423_t45_battle.json`、`p090943_t45_battle.json`、`p092003_t45_battle.json` 等 7 份。
  **单位未标定**（`44.79` 若为 kn 对战列舰偏大，更像 km/h；待用同一帧位置差分标定）。
- **其他船（含敌舰）**：`getPlayerInfo(pid).shipGameData` 的键**只有**
  `regenerationHealth, yaw, isVisible, isShipVisible, teamId, health, pitch` —— **没有 `speed`**。
  证据：`p131146_t45_player.json._players_detail` 四个玩家全部同构；`_dump_obj` 未截断（仅 7 键）。
- 因此敌舰航速仍只能**位置差分**，或用 `yaw` + 已知船型最大航速**估**。
- `[推断]` `gunTarget`/`vehicle` 组件里可能另有速度字段，**未验证**（`getProperties()` 已给全量字段名，里面没有 speed；
  但 `getProperties()` 是"可同步属性"，`getData()` 可能更多 —— 待验证）。

### 4.3 地形 / 岛屿 → **零证据，目前拿不到**

- dataHub 候选名里 `mapBorder / mapInfo / mapProjection / heightOffset / screenOffset / terrainAim`
  **全部没被确认有数据**：实测只有 14 个集合有数据（2.2 表），没有一个是地形类。
- `battle` 15 个已证方法里**没有任何地形/高度类方法**（`getMinimapInfo` 也不存在）。
- `SpatialUI` 只有绘制 + `projectPoint/reprojectPoint`，**没有 `getTerrainHeight`/`getMapInfo`/射线检测**。
- 现有能用的替代：`mapPosition`（归一化 0..1 的平面坐标）+ `ui.getLengthOnMiniMap(bw)` 做尺度换算；
  世界坐标↔屏幕可走 `SpatialUI.projectPoint` 或 `PyCamera.worldToScreenCoords`。
- `[推断]` 地形数据只可能在**客户端资源**（`res_packages` 里的地图/物理数据）而不在 ModsAPI 上，
  这条要单独立项验证，不要指望 API。

---

## 5. 做不到的事（含证据）

| 做不到 | 证据 |
|---|---|
| **取任意 UI 控件的屏幕矩形**（如小地图 rect） | `[实测] flash` 只有 8 个方法、无 `getRoot`/`getStage`；`ui` 只有 5 个（无任何 `getRect/getBounds/getElement*`）；`SpatialUI` 61 成员纯绘制无控件查询。候选名单 `WowsBAProbe/Main.py:1512-1539`（60+ 名字）逐个 probe 全灭；`minimap_rect.json` = `{"ok":false,"diag":"not in battle (ctx=port)"}`（这条 hunt 至今**没跑成功过一次**） |
| **通过 flash 拿 AS3 根节点/遍历显示树** | 同上，`flash` 无 `getRoot`；只有 `call/addExternalCallback/loadFlashMod/loadPyMod/reloadMod/unloadMod/getModsStatus` |
| **读 ModsAPI 自己的实现/字段表** | `scripts.zip` 加密（1.1 前提段，`events.pyc` 解密后 `co_names=('locals',)`）；`_research_20260927/decompiled/*` 全是空壳 |
| **从 exe 拿 ModsAPI 方法名注册表** | `[exe]` 全 exe 只有 1 处 `PyModuleMethodLink`（RTTI，`0x2B535C8`），无方法名字符串；`onReceiveShellInfo/UiComponents/getLengthOnMiniMap/minimapOption/shipBattleInfo` grep 全 0 |
| **拿到"当前锁定的敌舰 id"** | 见 4.1，`aimLock` 无 target 字段 |
| **拿到敌舰实时航速** | 见 4.2，`shipGameData` 无 speed |
| **拿到地形/岛屿/高度** | 见 4.3 |
| **直接 `import os/sys/json/threading`** | `[源码] WowsBAProbe/Main.py:20-21` 注释：禁 `os/json/sys/threading`；`Main.py:37-40` 实测 `import time` 必须显式、否则 `NameError` |
| **追加写文件** | `[源码] WowsBAProbe/Main.py:121-128`：`open(path,'a')` 被拦，只能 `'w'` 整写 |
| **多插件共享同一 `events.onXxx`** | 见 3.2（后挂替换先挂） |

### 5.1 附：沙箱里其实能拿到 os（灰色，风险自负）

`TTaroModUtils/Codec.py` 用 `xml` 当跳板绕过白名单。我把它的混淆串**解码成功**：

```
xml.sax.saxutils  →  .sys.modules        （即 sys.modules 字典）
  sys.modules['BWPersonality']  →  .uiManager.main  →  .direct  /  .sfm
  sys.modules['Avatar']         →  .g_cursorDelegator, .CursorFlags.BATTLE_FREE_CURSOR
  sys.modules['json']
动作名：setFlag / addEvent / addEventListener / 'input.chatIn' / 'input.chatOut'
```
用法（`[源码]`）：
- `Codec._u8()` 取 `(g_cursorDelegator, CursorFlags.BATTLE_FREE_CURSOR)`，`_u9(h,on)` = `h[0].setFlag(h[1], on)` → **强制自由鼠标**（`CursorHold.py:28-58`）
- `_u10(node,on)` = `node.addEvent('input.chatIn' if on else 'input.chatOut')` → **屏蔽/恢复输入**
- `_u11(node,name,fn)` = `addEventListener`
- `Util.py:34-49,152-153` 用 `_u1.open/read/close`、`_u1.path.*`、`_u1.listdir`、`_u1.makedirs` → **等价 os 全权限**
- 解码脚本与结果：`_work/ttaro_codec_decoded.txt`

⚠️ 这条链路是**非官方行为**，随版本极易失效；要用必须先做 try/except 降级。

---

## 6. 待实机验证清单（续做入口）

1. `aimLock` 的 `lockRelativeShipYaw/cameraDiffYaw/angleLock/sectorLock/observeLock` 具体语义（打一局、锁/不锁各采样）。
2. 是否存在这些集合：`aimPosition`、`terrainAim`、`mapSector`、`mapSectorState`、`mapInfo`、`mapBorder`、
   `mapProjection`、`pointOfInterest`、`keyTargetMarkerBattle`、`heightOffset`、`screenOffset`、`ammo`、`shootRange`、`reloadBar`
   （**只探了 16 个，这批一个都没探**）。
3. `shipGameData.speed` 的**单位**与符号约定（与位置差分对齐标定）。
4. 敌舰速度是否有别的来源：`vehicle.getData()`、`mods_ShipParamsInBattle.shipTTX`、`circle` 组合件里的 `worldPosition`。
5. `ui.getLengthOnMiniMap(bw)` 的入参单位（`TTaroMinimap` 里 `bw = 米 * 1000/30`，换算系数来源不明）。
   → **第二轮已部分解答**：`ThreeDimentionalRadar/Main.py:40-41` 明写 `METER_TO_BW = 1.0/30.0`、
   `KM_TO_BW = 1000*METER_TO_BW`，即官方插件的口径是 **1 BigWorld 单位 = 30 米**。
   与我们记录的"世界单位→米 = 10.0"冲突，需同帧对比 `Vehicle.position` 与 `gd_*` 坐标定案（见 `api_group_d_pyc.md §3.4`）。
6. `battle` 剩余 28 个候选方法（`Main.py:394-412` 后半段）。
7. `input` 模块到底有什么（当前只知存在）。
8. `SpatialUI.projectPoint/reprojectPoint` 的签名与坐标系（做世界→屏幕 overlay 的关键）。
9. `stage.width/height` 是**像素**还是**逻辑单位**（有 DPI/缩放时要测）。
10. 小地图 rect 推算链路（`minimap_probe.json` 已拿到 `ui.getUserPrefs('battle','minimapSizeIndex')→2.0` 与
    `minimapOption` 记录，差最后一步 `MM_ASSET_SIZE(196)*mapScale` 的落点校验）。

---

## 附录 A：`SpatialUI` 61 个实测成员

```
Rect Box Lines LineStrip Triangles Ellipse EllipseContour Regular CurvedQuad Params
lineWidth outlineWidth outlineColor outlineTransition roundLineEnds
dashLength dashSpeed dashInterval dashFading
colorFactor alphaFactor brightnessInfluence
ellipseEdgeColor ellipseCenterColor ellipseInnerRadius borderFading borderInnerFading
spaceMode setPlane depthTestBox depthTestDistance depthTestBits boxProjection
setDepthSorting setTransform setTransformSource remove visible setParams computeDepthTestBox
taSetParams taSetTransform taSet taRemove taToggle taToggleShipsHighlighting taSetShipHighlighterIndex
projectPoint reprojectPoint
SM_3D SM_2Dto3D SM_2Dto3D_CLIPPING SM_2D
DT_BIT_ENABLE DT_BIT_OR DT_BIT_CLIP DT_BIT_INVERSE DT_BIT_FAR_DISTANCE DT_BIT_INSIDE_BOX
MAX_MESHES
```
（`dir()` 实测值；`WowsBAProbe/Main.py:1543-1568` 的候选表里 `screenToWorldCoords / setRing / setPolar /
setRoute / System / Mesh / LineStripBuilder / PyBoundingBox / setWired / setFrame / setFilled` **未出现**，
说明候选表**过度声称**，以本表为准。但仍受 1.3 的"dir 会漏报"警告约束。）

---

## 附录 B：本目录工具

| 文件 | 作用 |
|---|---|
| `marshal27.py` | Python 2.7 marshal 读取器（py3 的 marshal 读不了 py2 pyc） |
| `pyc_dump.py` / `dump27.py` | pyc → 代码对象树 / 名字 / 字符串常量 的转储 |
| `exestr.py` | exe ASCII(+UTF-16) 字符串抽取，支持 `grep <regex> before after` 上下文 |
| `grep_calls.py` | 扫所有插件 `.py`，输出 `文件:行: 源码` 的调用点清单 |
| `peek.py` / `inspect1.py` / `decode_tt.py` / `decode_tt2.py` / `chk_*.py` | 一次性排查脚本 |
| `_work/exe_strings.txt` | exe 全量 ASCII 字符串（557,370 条，带偏移） |
| `_work/exe_strings_u16.txt` | 同上 UTF-16 版（16,186 条） |
| `_work/calls_nonprobe.txt` / `calls_all.txt` | 插件调用点清单（125 / 146 行） |
| `_work/ttaro_codec_decoded.txt` | `xml` 沙箱逃逸链解码结果 |
| `_work/dec/<插件>/Main.py` | **4 个 pyc 插件的反编译源码**（uncompyle6 3.9.3，py2.7 字节码） |
| `_work/pyc/<插件>/Main.pyc` | 上述 4 个插件的原始 pyc 副本 |

### 复现"pyc → 源码"

```powershell
python -m pip install uncompyle6
# -o 的目标目录必须先存在，否则 CLI 直接报错
uncompyle6 -o "_work\dec\ThreeDimentionalRadar" "_work\pyc\ThreeDimentionalRadar\Main.pyc"
```

> 前提：`marshal27.py` 必须已补 `self.interned = []`（本轮修复）。否则读 py2.7 pyc
> 时撞到 `TYPE_STRINGREF('R')` 会抛 AttributeError，被误判成"Lesta 加密"。
