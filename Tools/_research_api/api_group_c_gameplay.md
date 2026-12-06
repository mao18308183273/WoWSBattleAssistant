# C 组：玩法类小插件群 —— API 深挖报告

探测环境：WoWS 客户端 build 13357822（`J:\Games\World_of_Warships_CN360\bin\13357822`）
游戏 Python 2.7；ModsShell/API_v_1_0 本体为加密 pyc，方法名只能靠实机自省。

## 0. 路径图例

| 短名 | 路径 |
|---|---|
| `HidingTimer/Main.py` | `Tools\_research_api\_external\HidingTimer\Main.py` |
| `PenetrationCalculatorPy/Main.py` | `...\_external\PenetrationCalculatorPy\Main.py` |
| `VisibleAngleOfImpact_Enemy/Main.py` | `...\_external\VisibleAngleOfImpact_Enemy\Main.py` |
| `UnderwaterHitViewer/Main.py` | `...\_external\UnderwaterHitViewer\Main.py` |
| `SEA_FSI_Yamato_2.0/Main.py` | `...\_external\SEA_FSI_Yamato_2.0\Main.py` |
| `SEA_MPS_Scharnhorst_Saber/Main.py` | `...\_external\SEA_MPS_Scharnhorst_Saber\Main.py` |
| `key_facts.json` | `Tools\_research_api\_work\key_facts.json` |
| `minimap_probe.json` | `J:\...\res_mods\PnFMods\WowsBAProbe\minimap_probe.json` |
| `minimap_rect.json` | `J:\...\res_mods\PnFMods\WowsBAProbe\minimap_rect.json` |
| `live_090423.json` | `J:\...\res_mods\PnFMods\WowsBAProbe\live_090423.json` |
| `dmg_093303.json` | `J:\...\res_mods\PnFMods\WowsBAProbe\dmg_093303.json` |
| `WowsBAProbe/Main.py` | `...\_external\WowsBAProbe\Main.py` |
| `MinimapSubPinger.unbound` | `J:\...\res_mods\gui\unbound2\PnFMods\MinimapSubPinger.unbound` |
| `ttaro_codec_decoded.txt` | `...\Tools\_research_api\_work\ttaro_codec_decoded.txt` |

**重要前提（源码可得性）**：本组 10 个插件中只有 6 个有 `.py` 源码；`ThreeDimentionalRadar`、`ThreeDimentionalRadio`、`MinimapSubPingerPy`、`WoWSAchievements` 在安装目录**只有 `.pyc`**（17.62 / 14.46 / 5.68 / 131.11 KB），且历史 dump 尝试失败（`_work\dump_subpinger.txt:30`、`_work\dump_wowsach.txt:36` 均为 `ValueError: bad marshal type 'R'`）。故这 4 个只能给"存在性 + 外围证据"，不编造其调用；**后续 D 组已修复 dump 工具并补全**（见 `api_group_d_pyc.md`）。

---

## 1. 逐个插件精读

### 1.1 HidingTimer（敌方"灭点"计时）

做什么：每 0.25 s 轮询全场玩家，对方 `isShipVisible` 由真变假时开始累加"失联秒数"，用 4 字符名字+船名+秒数刷到自绘 UI。

| API | 类型 | 用途 | 证据 |
|---|---|---|---|
| `flash.setUbMarkup(xml, swf, name)` | 模块函数 | 注册自绘 UI（XML 数据绑定 + SWF 资源） | `HidingTimer/Main.py:10` |
| `flash.setUbData(dict)` | 模块函数 | 向 flash 推数据（键名 `ht_*`） | `:36`, `:42`, `:61`, `:73` |
| `events.onBattleStart` / `onBattleEnd` / `onBattleQuit` | 事件 | 生命周期 | `:21`-`:23` |
| `events.onSFMEvent(name, data)` | 事件 | 捕获 UI 场景事件做显隐 | `:24`, `:71` |
| `callbacks.callback(0.25, fn)` | 定时器 | 轮询 | `:25` |
| `battle.getPlayersInfo()` | 数据 | 取全部 playerId 字典 | `:29`, `:30`, `:47` |
| `battle.getPlayerInfo(pid)` | 数据 | 单玩家结构 | `:49` |
| `battle.getSelfPlayerInfo()` | 数据 | 自己 name / teamId | `:34`, `:35` |
| `utils.logInfo` | 日志 | — | `:12` |

关键片段：
```python
if player['shipGameData']['isShipVisible']:      # :53  ← 点亮/灭点判定
    self.players_start[p_id]['hidingTime'] = time.time() - ...
display_text += str(player['name'][:4]) + '..  ' + str(player['shipConfig']['name'][8:])  # :58
```
数据点：`player['teamId']`(:50)、`player['isAlive']`(:64)、`player['shipGameData']['isShipVisible']`(:53)、`player['shipConfig']['name']`(:58)。SFM 事件名枚举见 `:72`/`:74`（`window.show/hide`、`input.shipParamsModeIn/Out`、`input.tacticalMapIn/Out`、`input.tabModeIn/Out`）。

### 1.2 PenetrationCalculatorPy（穿深实时计算）

做什么：每 tick 读当前弹种 + 抬高（hoop ranging），按 Krupp/存速算 AP 穿深、跳弹角、引信、过穿（overmatch），推给自定义 dhcomponent。

| API | 类型 | 用途 | 证据 |
|---|---|---|---|
| `battle.getAmmoModifiers()` | 数据 | 全局弹药修正系数 | `:74`, `:199` |
| `battle.getSelfHoopRanging()` | 数据 | 炮口位/炮向/俯仰/是否就绪 | `:116` |
| `battle.getBulletKrupp(ammo, mods)` | 计算 | Krupp 值 | `:103` |
| `battle.getAmmoImpactSpeed(ammo, gunPos, gunDir)` | 计算 | 落点存速（引擎级） | `:157` |
| `battle.getAmmoParams(ammoId)` | 数据 | 弹种全参数 | `:182` |
| `battle.getSelectedAmmoId(weaponType)` | 数据 | 当前选中弹 | `:187`, `:201` |
| `ui.createUiElement` / `addDataComponentWithId` / `updateUiElementData` / `deleteUiElement` | UI | 自定义数据组件（key=`modPenetrationCalculator`） | `:57`,`:58`,`:120`,`:56` |
| `callbacks.perTick` / `callbacks.cancel` | 定时器 | 帧级更新 | `:67`, `:66` |
| `constants.ProjectileTypes.ARTILLERY` / `constants.WeaponType.ARTILLERY` | 枚举 | 类型判定 | `:111`, `:186` |
| `event.onArtilleryAmmoChanged / onArtilleryFireModeChanged / onWeaponTypeChanged / onSquadronActivated / onSquadronDeactivated / onBattleShown / onBattleQuit` | 事件 | 状态同步 | `:48`-`:52`, `:207`-`:208` |

关键片段：
```python
self.hoopRanging = battle.getSelfHoopRanging()        # :116
impactAgnle = self.hoopRanging.pitch                  # :126
gunPos = hoopRanging.gunPos; gunDir = hoopRanging.gunDir   # :154-155
impactSpeed = battle.getAmmoImpactSpeed(ammo, gunPos, gunDir)  # :157
```
暴露字段（可复用）：ammo `ammoType`(:124)、`alphaPiercingHE`(:113)、`alphaPiercingCS`(:96)、`bulletMass`/`bulletDiametr`(:104)、`bulletRicochetAt`(:131)、`bulletAlwaysRicochetAt`(:132)、`bulletDetonator`(:133)、`bulletDetonatorThreshold`(:134)、`bulletCapNormalizeMaxAngle`(:145)、`bulletSpeed`(:151)、`typeinfo.species`(:111)；hoopRanging `isReady`(:117)、`pitch`(:126,146)、`gunPos`(:154)、`gunDir`(:155)。**注意此处无任何目标 id —— 这是问题 (b) 的直接旁证。**

### 1.3 VisibleAngleOfImpact_Enemy（命中角显示）

做什么：订阅命中回调，只处理"自己打出去"的炮弹，用弹道 yaw 减去受害舰 yaw 得命中角，显示目标名/船名/伤害/角度。

| API | 类型 | 用途 | 证据 |
|---|---|---|---|
| `events.onReceiveShellInfo` | 事件 | **命中回调（核心）** | `:18`, `:30` |
| `battle.getPlayerByVehicleId(vid)` | 数据 | vehicleId → 玩家对象 | `:31`, `:35` |
| `battle.getAmmoParams(ammoId)` | 数据 | 弹种信息 | `:32` |
| `battle.getPlayersInfo` / `getSelfPlayerInfo` | 数据 | 判"是不是我打的" | `:22`, `:23` |
| `flash.setUbMarkup` / `setUbData` | UI | 自绘文本 | `:12`, `:45` |
| `events.onSFMEvent` | 事件 | 显隐 | `:19` |

关键片段：
```python
shooter = battle.getPlayerByVehicleId(args[1])   # :31  args[1] = 射击者
victim  = battle.getPlayerByVehicleId(args[0])   # :35  args[0] = 被击中者
angle = args[8] - victim['shipGameData']['yaw']  # :39  args[8] = 弹道 yaw
```
→ `onReceiveShellInfo` 参数位：`args[0]`=victim vehicleId、`args[1]`=shooter vehicleId、`args[2]`=ammoId、`args[6]`=damage、`args[8]`=命中方向 yaw。`victim['shipInfo']['nameIDS']`(:36)、`victim['shipGameData']['yaw']`(:38)、`ammo_info['alphaDamage']`(:70)。

### 1.4 UnderwaterHitViewer（水下命中提示）

做什么：命中回调里按 `hitType` 位掩码筛"水下命中"，生成 5 s 后自动销毁的 UI 实体。

| API | 类型 | 用途 | 证据 |
|---|---|---|---|
| `events.onReceiveShellInfo(victimId, shooterId, ammoId, matId, shotId, hitType, damage, shotPosition, yaw, hlinfo)` | 事件 | **完整签名（本组最有价值的一行）** | `:32` |
| `ui.createUiElement` / `addDataComponent` / `addDataComponentWithId` / `updateUiElementData` / `deleteUiElement` | UI | 实体池 | `:69`,`:85`,`:70`,`:66`,`:77` |
| `callbacks.callback(5.0, ...)` / `callbacks.cancel` | 定时器 | TTL 回收 | `:54`, `:62` |
| `utils.getTimeFromGameStart()` | 时间 | 命中时刻 | `:44` |
| `events.onBattleStart` / `onBattleQuit` | 事件 | 清池 | `:14`, `:15` |

关键片段：
```python
isUnderwater    = hitType & 4        # :33  位掩码：水下
isIncomingDamage = hitType & 0b1     # :34  位掩码：我挨打 ← 谁在打我直接可用
```
→ 额外拿到 `matId`(材质id)、`shotId`、`shotPosition`(命中点世界坐标)、`hlinfo`。

### 1.5 / 1.6 SEA_FSI_Yamato_2.0 / SEA_MPS_Scharnhorst_Saber（涂装/模型替换）

各 3 行，只调用一个 API：

| API | 类型 | 用途 | 证据 |
|---|---|---|---|
| `contentSdk.registerShipMod(shipName)` | 模块函数 | 注册船只外观 mod（`JSB018_Yamato_1944` / `GSB507_Scharnhorst`） | `SEA_FSI_Yamato_2.0/Main.py:3`、`SEA_MPS_Scharnhorst_Saber/Main.py:3` |

### 1.7 ThreeDimentionalRadar（.pyc 17.62 KB）

在 `res_mods\PnFMods\ThreeDimentionalRadar\Main.pyc`，**无 .py、无 .unbound**。源码当时未读出（`dump27.py` 报 `bad marshal type 'R'`）。→ 已于 D 组修复并全部读出（`api_group_d_pyc.md`）。

### 1.8 ThreeDimentionalRadio（.pyc 14.46 KB）

同上，已于 D 组读出。

### 1.9 MinimapSubPingerPy（.pyc 5.68 KB）

Python 侧当时不可读，但**有 AS3 侧**（`MinimapSubPinger.unbound`），可反推其数据契约：

| API / 组件 | 类型 | 用途 | 证据 |
|---|---|---|---|
| `CC.mods_DataComponent` → `data.vehicleYaw` | dhcomponent | Python 侧把**船体 yaw** 推给 AS3 | `MinimapSubPinger.unbound:51`, `:53` |
| `mapPosition` 组件 → `.yaw` | dhcomponent | 地图位置组件自带 yaw | `:47`, `:52` |
| `CC.relation` → `value` / `SC.Battle.PLAYER_RELATION.*` | dhcomponent | 敌我判定 | `:36`-`:38` |
| `CC.timeToLive` → `lifeTime`/`deathTime` | dhcomponent | 动画生命周期 | `:14`-`:15` |
| `mapPosition.avatarId` | dhcomponent | 标记归属 | `:5` |

→ 说明该插件的做法：**Python 只负责把 `vehicleYaw` 塞进 `mods_DataComponent`，贴图/旋转全在 AS3 用 `mapPosition` 完成**。这是"精准贴图标"的官方范式（见 §2d）。

### 1.10 WoWSAchievements（.pyc 131.11 KB）

当时未读出。外围旁证：`events.onAchievementEarned` 与 `events.onGotRibbon` 均为**已确认存在**的事件（`key_facts.json:47-48`）。已于 D 组读出。

---

## 2. 六个具体问题

### a. 能不能拿到敌舰航速 / 航速矢量？

**不能直接拿。** 证据：
- 全量玩家结构里没有任何 speed 字段：`live_090423.json:1` 的每个 player 只有 `shipParamsId / isAlive / name / gd_isVisible / level / gd_yaw / pid / teamId / gd_pitch / shipName / maxHealth / gd_isShipVisible / clanTag / shipId / avatarId / isOwn / gd_regenerationHealth / gd_health`。
- `key_facts.json:103`："others：无。shipGameData 仅 regenerationHealth/yaw/isVisible/isShipVisible/teamId/health/pitch"。
- 只有**自己**有速度：`battle.getSelfPlayerInfo().shipGameData.speed`，实测 5.31/39.28/32.13/44.79/33.16，**单位待标定**（`key_facts.json:102`）。

**可替代（有证据）**：航向 `yaw` 齐全（`gd_yaw`；`VisibleAngleOfImpact_Enemy/Main.py:38`；AS3 侧 `mapPosition.yaw`，`MinimapSubPinger.unbound:52`），位置齐全（`mapPosition` 归一化 0..1）。所以**位置差分算速度矢量可行**：探针以 5 s 间隔采样（`WowsBAProbe/Main.py:2779` `LIVE_INTERVAL = 5.0`）。精度受 5 s 粒度 + 归一化坐标量化限制，且只能对"被点亮"的船算。
- `key_facts.json:105` 同结论："fallback：位置差分，或 yaw + 船型最大航速估算"。

### b. 能不能拿到"我当前瞄准/锁定的敌舰 id"？

**未发现直接 API。** 证据：
- `aimLock` 组件全部字段只有 `cameraDiffYaw / lockRelativeShipYaw / angleLock / sectorLock / observeLock`，**没有 target/entity/vehicleId**（`key_facts.json:78`），且 `key_facts.json:99` 明确写：`missing: 当前锁定的敌舰 id —— aimLock 无 target/entity 字段（实测 getProperties 全量）`。
- 瞄准相关的只有"炮口几何"，不是"目标"：`getSelfHoopRanging()` → `hitPos / gunDir / pitch / isReady`（`key_facts.json:94`；`PenetrationCalculatorPy/Main.py:116,126,154-155`）。
- 事件侧也没目标事件：`onTargetLocked / onTargetChanged` 实测**不存在**（`key_facts.json:51`）。

**可行的三条间接路径**：
1. `onReceiveShellInfo` 的 `shooterId`/`victimId` —— 但只在**命中瞬间**给（`UnderwaterHitViewer/Main.py:32`），不是"当前瞄准"。
2. `nearestEnemyIndication.yawToNearestEnemy` + `showNearestEnemy`（RPF 方位，`key_facts.json:79`）→ 只能给"最近敌人方位角"，需与 `vehicle/info` 的 mapPosition 做角度匹配反推 id。
3. 自己算：`getSelfHoopRanging().hitPos` 落点 + 各船 `mapPosition` 求最近邻（可行性中等，需世界↔地图坐标标定）。

### c. 能不能拿到"谁在打我"的攻击者 id 与累计伤害？

**能，两条独立通路，均有实证。**

| 通路 | 结构 | 证据 |
|---|---|---|
| `events.onReceiveDamagesOnShip` | `(victimVehicleId, [{'vehicleID': int, 'damage': float}])` | `key_facts.json:58`；实测落盘 `dmg_093303.json:1` → `"victim":1014156, "damages":[{"damage":590.0,"vehicleID":1014148}]` |
| `events.onReceiveShellInfo` | 单次命中：victim=args[0]、shooter=args[1]、damage=args[6]、`hitType & 0b1` = 我来挨打 | `UnderwaterHitViewer/Main.py:32,34`；`VisibleAngleOfImpact_Enemy/Main.py:31,35,44` |

- 累计伤害：`onReceiveDamagesOnShip` 给的是**每帧/每次结算的增量列表**（`dmg_093303.json:1` 的 `rows` 每条含 `t` 时间戳 + `victim` + `damages`），自己按 `vehicleID` 累加即可。
- 现成聚合：`battle.getBattleStatistics()` 已确认存在（`key_facts.json:40`），**返回结构未确认**。
- 注意：`dmg_*.json` 里 `victim` 是**全场任意船**（如 1014156、1014148 都不是自己），说明该事件是全图广播，用时要按自己 vehicleId 过滤。

### d. 能不能在小地图/HUD 上精准贴文字/图标？怎么算屏幕坐标？

分三层，**结论：小地图层可精准，HUD 像素层有坑**。

1. **归一化地图坐标（最可靠）**：`mapPosition {x,y}` ∈ [0,1]。实测三个集合都带：`src=vehicle` / `vehicleInfo` / `minimapMarker`（`live_090423.json:1` 的 `pos` 数组，例 `{"mapPosition":{"y":0.4847,"x":0.6502},"src":"vehicle","id":959494}`）。`minimapMarker` 还带 `ownerId`（可映射回 vehicleId）与 `layer`/`zindex`（`key_facts.json:73`）。
2. **地图像素换算**：`ui.getLengthOnMiniMap(worldLen)` 可把世界长度换成小地图长度（`key_facts.json:31`；用法 `TTaroMinimap/Main.py:88`：`data = {'world': attr.numericValue, 'map': ui.getLengthOnMiniMap(bw)}`）。
3. **小地图矩形拿不到 → 只能推算**：`minimap_rect.json:1` = `{"diag":"not in battle (ctx=port)","ok":false}`；`minimap_probe.json:1` 显示 `ui` 仅 5 个方法（无 getRect/getBounds）、`flash` 仅 8 个（无 getRoot）、候选 `getMinimapRect/getMinimapBounds/...` 全未命中。探针的兜底推算路径（可照抄）：`WowsBAProbe/Main.py:2539-2591`，核心三行：
```python
scale = screen[1] / 1080.0                       # :2568  16:9 下近似
size  = MM_ASSET_SIZE * ms * scale               # :2571  ms = minmapSizeIndex→mapScale
x = screen[0] - size; y = screen[1] - size       # :2572-2573  锚在右下角
```
   其中 `minimapSizeIndex` 读取（`minimap_probe.json:1`）：`ui.getUserPrefs('battle','minimapSizeIndex',2.0) -> 2.0`；`constants.UiComponents.minimapOption` 亦可（`WowsBAProbe/Main.py:2546`）。
4. **HUD 尺寸基准**：`dataHub.getSingleEntity('stage')` → `constants.UiComponents.stage` 的 `width/height`（`TTaroModUtils/Util.py:114-127`）。
5. **世界→屏幕像素的两个候选 API**：`PyCamera.worldToScreenCoords`（exe RTTI 导出，`key_facts.json:126`）、`SpatialUI.projectPoint` / `reprojectPoint`（`minimap_probe.json:1` 的 61 成员列表）。**另实测字段**：`live_*.json` / `dmg_*.json` 每个实体同时带 `screenPosition`（如 `{"y":394.64,"x":798.75}`），但**存在 -100,-100 哨兵值与上万越界值**（`dmg_093303.json:1` 有 `x:5444.5`、`live_090423.json:1` 有 `x:-12848.4`）→ 必须 clamp，且来源未定位。
6. **不算坐标也能贴**：把 `vehicleYaw` 推进 `mods_DataComponent`，让 AS3 用 `mapPosition` 自己摆（`MinimapSubPinger.unbound:51-53`、渲染器 `MapMarkerDirectionalLine` `:78-85`）——**风险最低、最贴近官方**。

### e. 有没有"地形/岛屿高度"可读？

**未发现，零证据。** 证据：
- `key_facts.json:106-109`：`terrain.status = "零证据"`，理由：14 个有数据的集合中无地形类；battle 15 个已证方法无地形类；SpatialUI 无 getTerrainHeight/射线检测；`mapBorder / mapInfo / mapProjection / heightOffset` 均未确认。
- `SpatialUI` 61 个成员全表已落盘（`minimap_probe.json:1`），只有绘制/变换/深度测试，无任何地形查询。
→ **跨山判定在本 API 面上不可行**；若要近似，只能用弹道落点 `hitPos` + 命中结果反推（不可靠）。

### f. 有没有按键/输入捕获 API（inputGate / BigWorld 按键回调）？

- **按键/鼠标事件：有，已确认。** `events.onKeyEvent` / `events.onMouseEvent`（`key_facts.json:46-47`）；参数对象 `PyKeyEvent: isKeyDown/isCtrlDown/isShiftDown/modifiers/key/cursorPosition/character/repeatCount`（`key_facts.json:62,124`），`PyMouseEvent: cursorPosition/character/repeatCount/dx/dy`（`key_facts.json:63,125`）。现成用法：`TTaroModUtils/Main.py:491-492`。
- **`Keys` 模块可用**：沙箱 ImportError 文案里列出白名单 `xml, copy, struct, Keys, Math, datetime, re, math, time, array, SpatialUI`（`minimap_probe.json:1`）。
- **`inputGate` 这个名字：未发现。** 对 `_external\` 全树检索 `inputGate` 零命中。
- **等价的"输入屏蔽/接管"（非常规但真实存在）**：`Avatar.g_cursorDelegator.setFlag(Avatar.CursorFlags.BATTLE_FREE_CURSOR, on)` 强制自由鼠标；`node.addEvent('input.chatIn'/'input.chatOut')` 屏蔽/恢复输入（`TTaroModUtils/Codec.py:29-31`；封装 `TTaroModUtils/CursorHold.py:32-41`、`:46-61`、`:88-104`）。
- `BigWorld` 按键回调：**未发现**（`sys.modules` 链路只解出 `BWPersonality` / `Avatar` / `json`）。

---

## 3. 可复用注入点与数据点清单（按"我们缺的数据"归类）

### 3.1 航速 / 运动矢量
- 注入点：`battle.getPlayersInfo()` + `battle.getPlayerInfo(pid)['shipGameData']`（`HidingTimer/Main.py:47,49`）；或 `dataHub.getEntityCollections('vehicle')` / `'vehicleInfo'` 的 `mapPosition`。
- 现成字段：`yaw`（航向）、`mapPosition.x/y`（位置）、`isVisible/isShipVisible`（点亮态）。
- 缺失：speed/velocity —— 必须自采样差分（推荐 1 s，比探针的 5 s 细）。

### 3.2 瞄准目标
- 注入点：`battle.getSelfHoopRanging()`（`hitPos/gunDir/pitch/isReady`，`PenetrationCalculatorPy/Main.py:116,154-155`）；`dataHub.getSingleEntity('aimLock')`（**无 target**）；`nearestEnemyIndication`。
- 判定用的几何输入：`stage` 宽高 + `PyCamera.worldToScreenCoords`。
- 结论：**目标 id 需自己反推**（落点/方位 + mapPosition 最近邻）。

### 3.3 伤害来源
- 注入点 A（推荐）：`events.onReceiveShellInfo` —— `args[0]`=victim、`args[1]`=shooter、`args[6]`=damage、`args[7]`=shotPosition、`hitType&0b1`=我受伤。
- 注入点 B（聚合）：`events.onReceiveDamagesOnShip(victimId, [{'vehicleID','damage'}])`。
- 现成聚合器：`battle.getBattleStatistics()`（结构待探）。

### 3.4 地形
- **无可复用注入点**（`key_facts.json:106-109`、`minimap_probe.json:1`）。建议立项单独探测（候选名：`mapBorder/mapInfo/mapProjection/heightOffset`，均未确认）。

### 3.5 按键 / 输入
- 注入点：`events.onKeyEvent` / `events.onMouseEvent` + `Keys` 模块。
- 接管鼠标：`Avatar.g_cursorDelegator.setFlag(...)` + `addEvent('input.chatIn'/'input.chatOut')`。
- 交互层（若需精确命中/悬停）：`BWPersonality.uiManager.main.direct`，**未验证**。

### 3.6 UI 承载
- 轻量：`flash.setUbMarkup` + `flash.setUbData`。
- 结构化：`ui.createUiElement` + `addDataComponentWithId` + `updateUiElementData`。
- 实体池模式（大量临时标记）：`UnderwaterHitViewer/Main.py:66-89`。

---

## 4. 对本项目的可借鉴点

1. **用 `onReceiveDamagesOnShip` 做"伤害来源"面板，而不是 `onReceiveShellInfo`。** 前者直接给 `[{vehicleID, damage}]` 聚合列表，无需自己解析参数位。可行性：高。风险：该事件是全场广播，须按 self vehicleId 过滤；单 handler 限制见 #6。
2. **`onReceiveShellInfo` 参数位直接照抄 `UnderwaterHitViewer/Main.py:32` 的命名签名**。可行性：高。风险：与 `key_facts.json:57` 记录的顺序（shooter, target）**冲突**，上线前必须打日志确认。
3. **航速只能自算：1 s 差分 `mapPosition` + 用 `ui.getLengthOnMiniMap` 标定比例。** 可行性：中（仅对点亮目标）。风险：归一化坐标量化误差、提频会增加跨语言调用。
4. **小地图贴图走"Python 推 yaw + AS3 用 mapPosition 摆"**，照 `MinimapSubPinger.unbound:51-53`：零坐标换算、零矩形依赖。可行性：高。风险：需要写 `.unbound`（本项目已有 ModForge/UssBuild 工具链）。
5. **HUD 像素定位不要指望拿到小地图矩形**：`getMinimapRect/getMinimapBounds/getRoot` 全部未命中，只能用 `screenResolution + minimapSizeIndex + screenH/1080` 推算。风险：玩家改小地图大小/UI 缩放即失效，必须每局重探 `minimapSizeIndex`。
6. **事件只能挂一个 handler**：`events.onXxx` 后挂覆盖先挂（`WowsBAProbe/Main.py:2757-2760`、`key_facts.json:119`）。→ 本项目应统一走**单一事件分发器 + 内部订阅表**，否则与用户其他插件互相顶掉。可行性：高（纯架构）。风险：无，但不做必踩。
7. **进/出对局判定别依赖 `onBattleShown`，改轮询 `battle.getPlayersInfo()`**（`WowsBAProbe/Main.py:2762`，`POLL_INTERVAL=0.5`）。可行性：高。风险：跨语言开销，建议 ≤2 Hz。
8. **4 个 .pyc 插件其实可读，是工具缺陷不是加密**：`dump27.py` 报 `bad marshal type 'R'`，而 `'R'` 是 CPython 标准 marshal 类型 `TYPE_STRINGREF` → 给 `marshal27.py` 的 `r_object` 补分支即可解出。可行性：高（改 5~10 行）。→ D 组已完成。

---

## 5. 未确认项

1. **`onReceiveShellInfo` 参数顺序存在文献冲突**：两个插件源码说 `(victim, shooter, ...)`，而 `key_facts.json:57` 记的是 `(shooterVehicleId, targetVehicleId, ...)`，`key_facts.json:98` 又说 "args[1] = 开火时刻的 target vehicle id"。**必须以源码为准做一次实测打印确认。**
2. **`screenPosition` 的来源未定位**：JSON 里每实体都带，但未确认它是原生字段还是探针算出来的；且实测值含 `-100,-100` 哨兵与越界值，可信度存疑。
3. **`battle.getBattleStatistics()` 返回结构**：仅确认方法存在，无字段证据。
4. **`battle.getSelfHoopRanging().hitPos` 的语义**：两个插件都没用它（只用 `pitch/gunPos/gunDir`），是"瞄准点世界坐标"还是"炮口射线交点"未证实。
5. **4 个 .pyc 插件的实际 API 面**：见 D 组。
6. **`self shipGameData.speed` 的单位**：实测 5.31/39.28/32.13/44.79/33.16，疑似节但未标定。
7. **`minimapMarker.ownerId` 的完整性**：部分条目有，部分没有 → ownerId→vehicleId 映射不保证 100%。
8. **`ui.getLengthOnMiniMap` 是否真在 `ui` 上**：`key_facts.json:31` 归为 extra_used，但 `minimap_probe.json:1` 的 `ui.memberCount = 5`（仅 create/delete/addData/updateData/getUserPrefs），二者矛盾。
