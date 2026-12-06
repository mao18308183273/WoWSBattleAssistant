# 《战舰世界》模组 API 全景清单（需求 6 交付物）

> 生成方式：**从已安装插件反推 + 官方 ModsShell 模块交叉验证**，不是从文档抄的。
> 证据根：`Tools\_research_api\_external\`（游戏内 `res_mods\PnFMods\` 全部 15 个插件的源码/反编译源码）
> 分组详报：
> - `api_group_a_modforge.md` —— ModForge / AslainsVersionChecker / ModSchemas
> - `api_group_b_ttaro.md` —— TTaroModUtils / TTaroTeamPanel（配置框架 + dataHub 发布）
> - `api_group_c_gameplay.md` —— HidingTimer / PenetrationCalculator / VisibleAngleOfImpact / UnderwaterHitViewer / SEA_*
> - `api_group_d_pyc.md` —— ThreeDimentionalRadar / Radio / MinimapSubPinger / WoWSAchievements（**原 .pyc 已全部反编译**）
>
> 标记：✅ 有源码调用证据｜🟡 仅外围/间接证据｜⬜ 未确认（不建议依赖）
> 客户端版本：build **13357822**（`J:\Games\World_of_Warships_CN360`）

---

## 0. 一句话结论

游戏给模组暴露的 API 分**两代**：

| 代 | 特征 | 典型模块 | 我们现状 |
|---|---|---|---|
| **v1（API_v1.0）** | 模块级 `init/destroy`，数据以 JSON 文件落地 | `dataHub` / `events` / `battle` / `flash` / `ui` / `utils` / `web` / `callbacks` / `constants` / `contentSdk` | **探针 WowsBAProbe 用的就是这一代** |
| **v2（API_v2.0）** | 无 `init/destroy`，模块顶层执行 + `BWPersonality._mod<Name>` 挂 uninstall 闭包，`onDel()` 卸载 | `DataHub` / `event` / **`SpatialUI`（3D 世界绘制）** / `BigWorld` / `Avatar.Vary` / `dh.DataHubStorage` | **完全没用**，是最大的能力缺口 |

**v2 的 `SpatialUI` + `BigWorld.player().spatial.objectsInRange` 是本轮最大发现**：
可以在游戏世界里直接画 3D 圆环/线/三角面并每帧跟随，无需截屏、无需算屏幕坐标。

---

## 1. 加载与生命周期

### 1.1 v1 模组

```python
API_VERSION = 'API_v1.0'
def init():
    ...
def destroy():
    ...
```
- 证据：`PenetrationCalculatorPy/Main.py:48-52`（事件订阅）、`HidingTimer/Main.py:21-25`
- 数据落地走 `utils.getModDir()`；跨进程通信走 JSON 文件（我们的探针做法）

### 1.2 v2 模组（4 个 pyc 插件全是这一代）

```python
API_VERSION = 'API_v2.0'
MOD_NAME = 'ThreeDimentionalRadar'
MARKER = '_mod' + MOD_NAME
def install():  ...  return uninstall     # 返回卸载闭包
def onDel():    getattr(BWPersonality, MARKER)()   # 卸载
if not hasattr(BWPersonality, MARKER):
    setattr(BWPersonality, MARKER, install())
return
```
- 证据：`ThreeDimentionalRadar/Main.py:6-7,415-462,465-485`（尾部 `if not hasattr(...)` 段）
- **要点**：v2 是"导入即注册"，没有 `init`；卸载靠 `onDel` + `BWPersonality` 上的闭包

### 1.3 PnF 加载器约定

| 事实 | 证据 |
|---|---|
| 宿主在导入前注入全局 `utils/flash/events/web` 四件套（ModForge 直接裸用） | `api_group_a_modforge.md §1` |
| `API_VERSION` 字符串存在，是否被宿主校验 ⬜ | 同上 §6.4 |
| 模组目录：`res_mods\<build>\PnFMods\<Name>\Main.py[c]` | 磁盘实测 |

---

## 2. v1 API 模块清单

### 2.1 `dataHub` —— 一切只读数据的入口

| API | 说明 | 证据 |
|---|---|---|
| `dataHub.getSingleEntity(name)` | 取单例实体：`stage` / `userPrefs` / `battleInfo` | `TTaroModUtils/Util.py:116,139`；`TTaroTeamPanel/Main.py:248` |
| `dataHub.getEntityCollections(name)` | 取集合：`avatar` / `shipBattleInfo` / `vehicle` / `vehicleInfo` / `minimapMarker` | `TTaroTeamPanel/Main.py:232,378` |
| `dataHub.getEntityByIndex(id, compClass)` | 按 id + 组件类取实体 | `ThreeDimentionalRadar/Main.py:60` |
| `dataHub.getPlayerByVehicleId(vid)` | vehicleId → player 结构 | `VisibleAngleOfImpact_Enemy/Main.py:31,35` |
| `dataHub.getPlayersInfo()` | 全量玩家字典 | `HidingTimer/Main.py:29,47` |
| `dataHub.getPlayerInfo(pid)` | 单玩家 | `HidingTimer/Main.py:49` |
| `dataHub.getSelfPlayerInfo()` | 自己（唯一带 `shipGameData.speed`） | `HidingTimer/Main.py:34` |
| `dataHub.getBattleStatistics()` | 战斗统计（返回结构 ⬜） | `key_facts.json:40` |
| `From ModsShell.API_v_1_0.dataHub import ComponentClass as CC` | 组件类型枚举（见 §4） | `Radar/Main.py:18` 等 4 处 |

### 2.2 `battle`（battleGate）—— 战斗侧数据/计算

| API | 说明 | 证据 |
|---|---|---|
| `battle.getSelfHoopRanging()` | 炮口几何：`hitPos / gunPos / gunDir / pitch / isReady` | `PenetrationCalculatorPy/Main.py:116,154-155` |
| `battle.getAmmoModifiers()` | 全局弹药修正 | `:74,199` |
| `battle.getAmmoParams(ammoId)` | 弹种全参数（穿深/弹重/口径/跳弹角/引信…） | `:182`；`VisibleAngleOfImpact_Enemy:32` |
| `battle.getAmmoImpactSpeed(ammo, gunPos, gunDir)` | 落点存速（引擎级） | `:157` |
| `battle.getBulletKrupp(ammo, mods)` | Krupp 值 | `:103` |
| `battle.getSelectedAmmoId(weaponType)` | 当前选中弹种 | `:187,201` |
| `battle.getSelfPlayerShip()` | 自己的船；`None` = 观察者 | `TTaroModUtils/CursorHold.py:79-86` |
| `PlayersInfo.getPlayerIdByVehicleId(vid)` | vehicleId → playerId | `MinimapSubPingerPy/Main.py:39,75` |

### 2.3 `events` —— v1 事件订阅（**只能挂一个 handler，后挂覆盖先挂**）

| 事件 | 参数 | 证据 |
|---|---|---|
| `onBattleStart` / `onBattleShown` / `onBattleEnd` / `onBattleQuit` | 无 | `HidingTimer:21-23`、`TTaroModUtils/Main.py:497,934-935` |
| `onReceiveShellInfo` | `(victimVid, shooterVid, ammoId, matId, shotId, hitType, damage, shotPos, yaw, hlinfo)` ⚠参数序有两说 | `UnderwaterHitViewer/Main.py:32`；冲突见 `api_group_c §5.1` |
| `onReceiveDamagesOnShip` | `(victimVid, [{'vehicleID':int,'damage':float}])` | `key_facts.json:58`；实测 `dmg_093303.json` |
| `onArtilleryAmmoChanged` / `onArtilleryFireModeChanged` / `onWeaponTypeChanged` | — | `PenetrationCalculatorPy:48-52` |
| `onSquadronActivated` / `onSquadronDeactivated` | — | `:207-208`（**舰载机相关，需求 13 可用**） |
| `onSFMEvent(name, data)` | `window.show/hide`、`input.shipParamsModeIn/Out`、`input.tacticalMapIn/Out`、`input.tabModeIn/Out` | `HidingTimer:24,71-74`；`AslainsVersionChecker:212-218` |
| `onMouseEvent` | `PyMouseEvent(dx,dy,cursorPosition,…)` | `TTaroModUtils/Main.py:495` |
| `onKeyEvent` | `PyKeyEvent(isKeyDown,isCtrlDown,isShiftDown,modifiers,key,character,repeatCount)` | `TTaroModUtils/Main.py:496` |
| `onGotRibbon` / `onAchievementEarned` | 绶带 / 成就（**需求 14 直接相关**） | `key_facts.json:47-48` 🟡 |
| `onTargetLocked` / `onTargetChanged` | **不存在** | `key_facts.json:51`（负证据） |

### 2.4 `flash` —— Unbound UI 注入（v1 自绘）

| API | 说明 | 证据 |
|---|---|---|
| `flash.setUbMarkup(xmlPath, swfPath, name)` | 注册 markup + swf | `HidingTimer:10`、`AslainsVersionChecker:211` |
| `flash.setUbData(dict)` | 单向推数据到 UI 的 `bind`（`windowVisible` 是切换语义） | `HidingTimer:36,42,61,73` |

### 2.5 `ui` —— dataHub 组件写侧（给 AS3/其它模组读）

| API | 说明 | 证据 |
|---|---|---|
| `ui.createUiElement()` / `ui.deleteUiElement(id)` | 建/删实体 | `TTaroModUtils/DataHub.py:27,50` |
| `ui.addDataComponentWithId(id, key, dict)` | 挂组件 | `:28` |
| `ui.updateUiElementData(id, dict)` | 增量更新（可每帧） | `:41`；`TTaroModUtils/Main.py:610-611` |
| `ui.getUserPrefs(section, key, default)` | 读旧配置 | `TTaroModUtils/Main.py:1004-1010` |
| `ui.getLengthOnMiniMap(worldLen)` | 世界长度 → 小地图像素 | `key_facts.json:31` 🟡 |

### 2.6 其它 v1 模块

| 模块 / API | 说明 | 证据 |
|---|---|---|
| `utils.logInfo/logError(msg)` | 日志（v1 单参） | `TTaroModUtils/Util.py:12,16` |
| `utils.getModDir()` / `isFile` / `isPathExists` | 路径与存在性 | `Util.py:84-111`、`AslainsVersionChecker:41` |
| `utils.jsonDecode/jsonEncode` | 沙箱内 JSON | `Util.py:25,29` |
| `utils.getGameVersion()` | 客户端版本串 | `AslainsVersionChecker:131-133` |
| `utils.getTimeFromGameStart()` | 战斗内时间 | `UnderwaterHitViewer:44` |
| `web.addAllowedUrl(url)` + `web.openUrl(url)` | **白名单 HTTP**（不白名单直接拒绝） | `AslainsVersionChecker:136-143` |
| `callbacks.callback(delay, fn)` / `cancel(h)` | 定时器 | `TTaroModUtils/Main.py:171` |
| `callbacks.perTick(fn)` | 帧级定时器 | `PenetrationCalculatorPy:67` |
| `constants.UiComponents.{stage,userPrefs,avatar,battleInfo,shipBattleInfo,minimapOption,camera,…}` | 组件常量 | `TTaroModUtils/Util.py:119-143`、`TTaroTeamPanel/Main.py:233-250` |
| `constants.ShipTypes.{AIRCV,BB,CA,DD,SS}` | 舰种 | `TTaroTeamPanel/Main.py:48-49` |
| `constants.ProjectileTypes.ARTILLERY` / `constants.WeaponType.ARTILLERY` | 弹/武器类型 | `PenetrationCalculatorPy:111,186` |
| `constants.ConsumableStates` | 消耗品三态 | `Radar/Main.py:15,324` |
| `contentSdk.registerShipMod(shipName)` | 船只外观 mod（涂装/模型） | `SEA_FSI_Yamato_2.0/Main.py:3` |
| `ReplaysGate` / `DockGate` / `DevMenu` / `BattleResultUtils` / `BattleStatistics` / `Player` / `Ship` / `customPorts` / `FlashAPIController` / `PlayersNamesAnonymizer` | 官方模块（本次未逐项挖） | ⬜ 待专项 |

---

## 3. v2 API 模块清单（本轮新增能力）

### 3.1 `SpatialUI` —— 世界空间 3D 绘制 ★

| API | 说明 | 证据 |
|---|---|---|
| `SpatialUI.EllipseContour(n, SpatialUI.LDR)` | 3D 椭圆轮廓（雷达圈） | `Radar/Main.py:289` |
| `SpatialUI.Lines(n, LDR)` + `.setEnds(p1,c1,p2,c2)` | 线段（方位边界） | `Radio/Main.py:152-156` |
| `SpatialUI.Triangles(n, LDR)` + `.setStripAA(points, color, aa)` | 三角带（半透明扇面） | `Radio/Main.py:149-150` |
| `SpatialUI.Params()` → `.depthTestBits/.lineWidth/.visible` | 参数块 | `Radar:295-296`、`Radio:158-160` |
| `SpatialUI.setParams(obj 或 [obj...], params)` | 应用参数（支持批量） | `Radar:297`、`Radio:163` |
| `SpatialUI.setTransform(obj, matrix)` | 世界矩阵 | `Radar:338`、`Radio:280` |
| `SpatialUI.DT_BIT_ENABLE` / `DT_BIT_INSIDE_BOX` | 深度测试位（**"会不会被山挡住"**） | `Radar:33`、`Radio:25` |
| `SpatialUI.LDR` | 渲染层常量 | `Radar:289` |
| `obj.lineWidth/.color/.visible/.alphaFactor` | 实例属性 | `Radar:290-292`、`Radio:259,279` |
| `SpatialUI.projectPoint` / `reprojectPoint` | 3D↔2D 投影（做 HUD 贴字的备选） | `README.md 附录 A`（61 成员实测表） |
| **文字/图片原语** | ❌ **61 成员实测表里没有** `Text`/`Billboard`/`Sprite` → 想贴"文字"仍需 Unbound UI 或 WPF 叠加层 | `README.md 附录 A` |

### 3.2 `BigWorld` + 实体事件

| API | 说明 | 证据 |
|---|---|---|
| `BigWorld.player()` | 本地玩家（`.teamId`、`.spatial`） | `Radar:190,388` |
| `BigWorld.player().spatial.objectsInRange(pos, radius, SpatialObjectType.VEHICLE)` | **范围内所有实体**（`.id/.teamId/.position/.isAlive/.components`） | `Radar:388-403` |
| `BigWorld.entities.values()` | 全部实体（`.className` / `.isEnterWorld`） | `Radar:435-437` |
| `Vehicle.gVehicleEnterWorld` / `Building.gBuildingEnterWorld` | 全局进场事件（`.add/.remove`） | `Radar:427-433` |
| `vehicle.evLeaveWorld` | 单实体离场 | `Radar:210-212` |
| `vehicle.components.consumables.consumablesDict.get(ConsumablesTypes.CONSUMABLE_RLS)` | 某船消耗品实例；`.logic.distShip`、`.getCurrentStateId()` | `Radar:194,275,323` |
| `BigWorld.logInfo(name,msg)` / `logError(name,msg)` | v2 日志（两参） | `Radar:21,26` |
| `BigWorld.callback(t,fn)` / `cancelCallback(h)` | 延迟回调 | `WoWSAchievements:954,988` |
| `camera.altVision` | 替代视野状态 | `Radar:239` |

### 3.3 `Avatar` / `Math` / `dh` / 其它

| API | 说明 | 证据 |
|---|---|---|
| `Avatar.Vary.start('Drawer', tick)` / `Vary.stop(v)` | **每帧回调（带 dt）** | `Radar:215,230`、`Radio:189` |
| `Avatar.Event` | 事件对象类型（`.add/.remove`） | `Radio:11` |
| `Math.Matrix()` + `.setPosRotateRPY(pos, rpy)` | 世界矩阵构造 | `Radar:315-318` |
| `Math.Vector3` | 向量 | `MinimapSubPingerPy:13` |
| `dh.DataHubStorage.getDataHub(DataHubStorage.CLIENT_HUB)` | 取 hub（v2 的 DataHub 实例） | `Radar:17,30` |
| `DataHub.getEntityByIndex(key, CC.mods_DataComponent)` | v2 取实体 → `entity[CC.mods_DataComponent].data` | `Radar:60-63` |
| `DataHub.collections[CC.camera].evAdded/.evRemoved` | 集合同步事件 | `Radar:420-425` |
| `DataHub.collections[CC.nearestEnemyIndication]` | **RPF 最近敌舰指示** | `Radio:342-344` |
| `DataHub.collections[CC.selfVehicle].evAdded` | 自己的船 | `Radio:340` |
| `DataHub.createEmptyComponentByID(CC.worldPosition / CC.minimapAttentionPoint / CC.relation)` | 建组件（小地图标记） | `MinimapSubPingerPy:43,47,48` |
| `DataHub.createComponentWith(...)` / `DataHub.createEntity(...)` | 组装实体 | `MinimapSubPingerPy:42,49` |
| `event.add(handler)` / `event.remove(handler)` | v2 统一事件挂/摘（handler 可为 `[(event, fn), …]`） | `Radar:430-433`、`Radio:350` |
| `BattleLogicComponentsConstants.SpatialObjectType.VEHICLE` | 空间查询类型 | `Radar:13,396` |
| `Vehicle.ConsumablesTypes.CONSUMABLE_RLS` | 雷达；另有 `CRASH_CREW` 等 | `Radar:14,32`、`TTaroTeamPanel/Main.py:329` |
| `TeamsDef.OBSERVER_TEAM_ID` | 观察者队伍 | `Radar:16` |
| `Sound.GameEvents` | 播音效 | `MinimapSubPingerPy:12` |
| `WeaponType` | 武器类型枚举 | `WoWSAchievements:759,813` |
| `ResMgr` | 读游戏资源/本地化 | `WoWSAchievements:49` |
| `Keys` | 键码常量（沙箱白名单内） | `minimap_probe.json:1` |
| 沙箱可用标准库：`xml, copy, struct, Keys, Math, datetime, re, math, time, array, SpatialUI` | — | `minimap_probe.json:1` |
| **沙箱不可用**：`os` / `sys`（需 `Codec` 逃逸或 `utils` 代理） | — | `api_group_b §4` |

---

## 4. 组件类型（`ComponentClass as CC`）清单

来自 4 个 v2 插件的实测使用：

| CC 名 | 含义 | 证据 |
|---|---|---|
| `avatar` | 玩家实体（`teamId`、`shipType`、`ship.ref.ship.fullName/level`） | `TTaroTeamPanel:233`、`MinimapSubPingerPy:39` |
| `shipBattleInfo` | 全船消耗品快照（`mainConsumables/altConsumables`） | `TTaroTeamPanel:379,391` |
| `camera` | 相机（`.altVision`） | `Radar:420` |
| `mods_DataComponent` | **模组自定义数据通道**（`data` dict） | `Radar:60`、`Radio:61` |
| `minimapAttentionPoint` | 小地图关注点（打点标记） | `MinimapSubPingerPy:47` |
| `worldPosition` | 世界位置 | `:43` |
| `relation` | 敌我关系（`value=2` 等） | `:48` |
| `nearestEnemyIndication` | RPF 最近敌舰 | `Radio:342` |
| `selfVehicle` | 自己的船实体集合 | `Radio:340` |
| `battleResultsEntry` / `battleResultsStructured` | 战斗结算（单条/结构化） | `WoWSAchievements`（CC 统计） |
| `battleData` | 战斗元数据 | 同上 |
| `health` | 血量组件 | 同上 |
| `damagedModule` | 受损部件 | 同上 |
| `userPrefs` | 用户偏好（**可做隐写通道**） | 同上 |
| `dataComponent` | 通用数据组件 | 同上 |
| `playerAvatar` | 玩家头像/信息 | 同上 |
| `stage` / `battleInfo` / `minimapOption` / `userPrefs`（v1 写法） | 见 §2.6 | `TTaroModUtils/Util.py` |

> 另有 `modPrefs.*` 命名空间（TTaroModUtils 发布）：`modPrefs.registry` / `installedMods` / `framework` / `uiState` / `dragState` / `modPrefs.<author>.<key>` —— C# 端可直接读。见 `api_group_b §3-C`。

---

## 5. 数据能力边界（能不能拿到）

| 我们要的数据 | 结论 | 最佳路径 | 证据 |
|---|---|---|---|
| 敌舰**血量/点亮/朝向我们坐标** | ✅ 能 | `dataHub.getPlayersInfo()` / `live_*.json` | 实测 |
| 敌舰**航速矢量** | 🟡 **无直接字段**，需差分 | 1 s 差分 `mapPosition`；或 `spatial.objectsInRange` + `position` 差分 | `api_group_c §2a` |
| 敌舰**航向** | ✅ 能（`gd_yaw` / `shipGameData.yaw` / `mapPosition.yaw`） | 直接用 | `HidingTimer:53` 等 |
| **当前瞄准/锁定目标 id** | ❌ 拿不到 | `aimLock` 无 target；只能 `getSelfHoopRanging().hitPos` + 最近邻反推，或事后 `onReceiveShellInfo` | `key_facts.json:78,99` |
| **谁在打我 + 每次伤害** | ✅ 能（两条通路） | `onReceiveDamagesOnShip`（已聚合 `[{vehicleID,damage}]`） | `dmg_093303.json`；`WoWSAchievements:330-440` |
| **火/进水伤害与层数** | ✅ 能（结算侧） | `damage_over_time(stats, fire_id, flood_id)` | `WoWSAchievements:220-310` |
| **地形/岛屿高度** | ❌ 零证据 | 无 API；只能用 `SpatialUI` 深度测试位做"被遮挡"近似 | `key_facts.json:106-109` |
| **绶带/成就/结算** | ✅ 能 | `onGotRibbon`/`onAchievementEarned` + `battleResultsStructured` | `key_facts.json:47-48`、`WoWSAchievements` |
| **按键/鼠标事件** | ✅ 能 | `events.onKeyEvent` / `onMouseEvent` + `Keys` | `TTaroModUtils/Main.py:495-496` |
| **世界→屏幕投影** | ✅ 有两个 | `SpatialUI.projectPoint`（61 成员实测存在）、`PyCamera.worldToScreenCoords`；也可**干脆不投影**（用 SpatialUI 直接画） | `README.md 附录 A`、`key_facts.json:126` |
| **小地图矩形** | ❌ 无 API | 只能按 `screenH/1080 × minimapSizeIndex` 推算 | `api_group_c §2d` |
| **网络外发/HTTP** | ✅ 能（需白名单） | `web.addAllowedUrl` + `web.openUrl` | `AslainsVersionChecker:136` |
| **写文件** | ✅ 能 | `utils.getModDir()` + 沙箱 shim（TTaro 的 `Codec` 逃逸等价 `os`） | `api_group_b §4` |
| **世界坐标单位** | 🟡 **1 BW 单位 = 30 米**（官方插件口径） | `METER_TO_BW = 1/30`；与我们记录的 10.0 冲突，需同帧对比定案 | `Radar:40-41,317,394` |

---

## 6. 与 15 条需求的映射

| 需求 | 本清单能直接支撑什么 | 还缺什么 |
|---|---|---|
| 1 点亮提示 | 事件/数据都够 | 无 |
| 2 山后射击 | `SpatialUI` 画弹道曲线 + 深度测试位近似遮挡 | 地形高度（硬缺） |
| 3 小地图超清 | `minimapMarker`/`mapPosition` 已有；`ui.getLengthOnMiniMap` 可换算 | 底图渲染（本地已有 57 张） |
| 4 按键捕获 | `onKeyEvent`/`onMouseEvent` + `Avatar.CursorFlags.BATTLE_FREE_CURSOR` | 输入接管风险高 |
| 5 仇恨值 | `onReceiveDamagesOnShip` + `by_source` 聚合（照 WoWSAchievements） | 无 |
| 6 API 全景 | **本文件** | `SpatialUI` 文字原语 ⬜ |
| 7 DSH 交互 | 与游戏 API 无关 | 无 |
| 8 Nvidia 悬浮窗 | 与游戏 API 无关 | 无 |
| 9 TTK | `getAmmoParams`(穿深/引信/跳弹角) + `damage_over_time` + `getAmmoImpactSpeed` | 装甲模型 ⬜ |
| 10 隐藏数据 | `web` 白名单 + 文件读写 + `userPrefs` 隐写通道 | 抓包方案未验证 |
| 11 语音 | 无关 | 无 |
| 12 截屏给 AI | 与本清单无关（WGC） | 无 |
| 13 舰载机 | `onSquadronActivated`、`SpatialUI` 3D 标记（**精准贴敌舰旁**） | 中队血量/防雷带字段 ⬜ |
| 14 收益 | `battleResultsStructured` + `damage_over_time` + `onGotRibbon` | 官方公式（需拟合） |
| 15 制裁检测 | 结算统计 + 受击来源分布 | 散布模型 |

---

## 7. 下一步建议（按性价比）

1. **做一次"单位量纲定案"探针**：同一帧同时输出 `Vehicle.position`（经 `spatial.objectsInRange`）与现有 `gd_*` 坐标，一次对比即可确定 30 m vs 10 m，并顺手验证 `objectsInRange` 是否含未点亮船。（P0，半天）
2. **定"文字标注"方案**：`SpatialUI` 61 成员实测表里没有文字/贴图原语（只有几何体 + `projectPoint`），
   所以需求 13.3 的"防空伤害数字贴在敌舰名旁"只有两条路：① `projectPoint` 算出屏幕坐标后由 WPF 叠加层画字；
   ② 走 Unbound（v1 `flash.setUbMarkup`）。建议①——我们已有 WPF 叠加层。（P0，半天决策）
3. **把 `spatial.objectsInRange` 接进探针**：替代 5 s 全量 JSON 轮询，敌舰位置/朝向实时性直接提升一个数量级。（P1）
4. **仇恨值落地**：模组侧累加 `by_source`，C# 端做权重打分（需求 5）。（P1）
5. **事件分发器**：所有 v1 事件只挂一次，内部再分发（`events.onXxx` 后挂覆盖先挂，已被多个插件踩过）。（P1，必做）

---

## 8. 证据与复现

| 产物 | 路径 |
|---|---|
| 15 个插件的源码副本 | `Tools\_research_api\_external\` |
| 4 个 pyc 反编译源码 | `Tools\_research_api\_work\dec\<插件>\Main.py` |
| 官方 ModsShell pyc（加密，仅结构） | `Tools\_research_api\_work\ModsShell__*.pyc` |
| 复现命令 | `python -m pip install uncompyle6` → `uncompyle6 -o <out> <Main.pyc>` |
| 修过的 py2.7 marshal 读取器 | `Tools\_research_api\marshal27.py`（补 `interned` 初始化） |
| 结构 dump 工具 | `Tools\_research_api\dump27.py` |
| 历史实测事实库 | `Tools\_research_api\_work\key_facts.json` |

> 注意：`_external\` 被 `.gitignore` 排除，`search_content` 在其下恒返回 0 命中；
> 需要全文检索时请用 `read_file` 或临时在未忽略目录建副本。
