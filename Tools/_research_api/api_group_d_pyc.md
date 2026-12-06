# D 组：4 个"只有 .pyc"的插件 —— 反编译 + API 深挖

> 结论先行：这 4 个插件**不是加密，之前是工具缺陷**。修掉 `marshal27.py` 缺的
> `TYPE_STRINGREF('R')` 分支（`interned` 表未初始化 → AttributeError 被误报成
> `bad marshal type 'R'`），再用 `uncompyle6 3.9.3`（支持 Python 2.7 字节码）
> 全部成功反编译，**源码 100% 还原**。
>
> 产出：
> - 反编译源码：`Tools\_research_api\_work\dec\<插件名>\Main.py`
> - 原始 pyc：`Tools\_research_api\_work\pyc\<插件名>\Main.pyc`
> - 复现命令见 §1

---

## 1. 复现步骤（工具链）

```powershell
# 1) 装反编译器（宿主 Python 3.12 可跑，目标字节码是 2.7）
python -m pip install uncompyle6

# 2) 4 个插件在游戏里的位置
#    J:\Games\World_of_Warships_CN360\bin\13357822\res_mods\PnFMods\<插件>\Main.pyc

# 3) 按插件分目录反编译（-o 的目标目录必须先存在）
uncompyle6 -o "_work\dec\ThreeDimentionalRadar" "_work\pyc\ThreeDimentionalRadar\Main.pyc"
```

`Tools\_research_api\marshal27.py` 本次修复点：
```python
def __init__(self, data):
    ...
    self.interned = []   # ← 新增：py2.7 的 interned 字符串表
```
原文件已有 `if code == "R": return self.interned[idx]` 分支，但表从未初始化，
所以历史上第一次撞到 `'R'` 就抛异常，被上层当成"字节码损坏/加密"。

---

## 2. 四个插件的定位

| 插件 | 行数 | 一句话 | 关键价值 |
|---|---|---|---|
| `ThreeDimentionalRadar` | 409 | 用 RLS（雷达）消耗品状态 + `SpatialUI` 在**3D 世界空间**画一个雷达圈，圈内出现敌舰时变色闪烁 | **3D 世界坐标绘制范式**、`BigWorld.player().spatial.objectsInRange` 空间查询、世界单位=30 m |
| `ThreeDimentionalRadio` | 329 | 用 RPF（无线电定位）方位，在 3D 空间画"敌舰方位扇面 + 两条边界线" | **方位扇面绘制**（=用户说的"战术专家罗盘"）、`nearestEnemyIndication` 组件 |
| `MinimapSubPingerPy` | 114 | 在小地图上给"下潜/上浮"打标记点 | **小地图组件注入范式**（`minimapAttentionPoint` + `worldPosition`） |
| `WoWSAchievements` | 1537 | 实时推算成就进度：直伤/火伤/进水伤、按来源统计的受击伤害、击杀、战斗结算解析 | **按攻击者聚合伤害（仇恨值直接可用）**、火/进水伤害读取、战斗结算结构 |

**入口约定（v2 模组，重要）**：4 个全部 `API_VERSION = 'API_v2.0'`，模块顶层直接执行，
末尾统一：

```python
MARKER = '_mod' + MOD_NAME
if not hasattr(BWPersonality, MARKER):
    setattr(BWPersonality, MARKER, install())   # install() 返回 uninstall 闭包
return
```
卸载走模块级 `onDel()`：从 `BWPersonality` 取回 uninstall 闭包并执行。
**没有** `init()`/`destroy()`，也没有 `PnFModsLoader` 字样——与 A 组（ModForge）一致。

---

## 3. 新发现：ModsAPI v2.0 的 4 个"新大陆"

这 4 个插件用的是 **v2 风格 API**（与我们的探针 WowsBAProbe 用的 v1 完全不同）：

### 3.1 `SpatialUI` —— 游戏内 3D 世界空间绘制（本项目此前完全没有）

| API | 签名/用法 | 用途 | 证据 |
|---|---|---|---|
| `SpatialUI.EllipseContour(n, SpatialUI.LDR)` | 构造器 → 网格对象 | 画 3D 椭圆轮廓（雷达圈） | `ThreeDimentionalRadar/Main.py:289` |
| `obj.set(pos, w, h)` | 设置位置与尺寸 | 圈的直径 = 2×雷达距离 | `:294` |
| `obj.lineWidth` / `.color` / `.visible` | 属性 | 线宽/颜色/显隐 | `:290-292`、`:326` |
| `SpatialUI.Params()` | 构造参数块 | `params.depthTestBits` / `params.lineWidth` / `params.visible` | `:295-296`、`ThreeDimentionalRadio/Main.py:158-160` |
| `SpatialUI.setParams(obj, params)` | 应用参数 | 深度测试位控制"是否被山体遮挡" | `:297`、`Radio:163` |
| `SpatialUI.setTransform(obj, matrix)` | 世界矩阵 | 把网格放到船上 | `:338`、`Radio:280` |
| `SpatialUI.Lines(n, LDR)` + `.setEnds(p1,c1,p2,c2)` | 线段 | 方位扇面两条边界 | `Radio:152-156` |
| `SpatialUI.Triangles(n, LDR)` + `.setStripAA(...)` | 三角带 | 半透明扇面填充 | `Radio:149-150` |
| `SpatialUI.DT_BIT_ENABLE` / `DT_BIT_INSIDE_BOX` | 常量 | 深度测试开关（**决定"会不会被山挡住"**） | `Radar:33`、`Radio:25` |
| `SpatialUI.LDR` | 常量 | 低动态范围渲染层 | `Radar:289`、`Radio:149` |
| `obj.alphaFactor` / `obj.visible` | 属性 | 闪烁动画/显隐 | `Radio:259,279` |
| `Math.Matrix().setPosRotateRPY(pos, (0, pi/2, 0))` | 矩阵 | 世界坐标 + 欧拉角 | `Radar:315-318` |

→ **这就是需求 13.3「文字/图标精准贴到敌舰旁」与需求 2「弹道可视化」的官方正解**：
不用截屏、不用算屏幕像素，直接把几何体放进世界空间，由引擎负责投影。

### 3.2 `BigWorld.player().spatial.objectsInRange(...)` —— 空间范围查询

```python
spatial = BigWorld.player().spatial                       # Radar:388
for ship in spatial.objectsInRange(ownPosition, radius,
                                   SpatialObjectType.VEHICLE):   # :396
    if ship.teamId == ownVehicle.teamId: ...               # :397
```
- 入参：世界坐标 `position`、半径（**BigWorld 单位**）、`SpatialObjectType.VEHICLE`（`BattleLogicComponentsConstants`）
- 返回实体：`.id` / `.teamId` / `.position` / `.isAlive` / `.className` / `.components.consumables`
- 意义：**一次调用拿到"范围内所有船"**，比我们 5 秒轮询全量 JSON 实时得多，也不依赖点亮状态（是否可见需自行过滤）。

### 3.3 实体与事件（`BigWorld.entities` + 持久事件）

| API | 用途 | 证据 |
|---|---|---|
| `BigWorld.entities.values()` | 遍历当前所有实体（含 `className` / `isEnterWorld`） | `Radar:435-437` |
| `Vehicle.gVehicleEnterWorld` / `Building.gBuildingEnterWorld` | **全局"实体进场"事件**（`.add/.remove`） | `Radar:427,432`、`Radio:340` |
| `vehicle.evLeaveWorld` | 单船离场事件 | `Radar:210-212` |
| `DataHub.collections[CC.camera]` + `.evAdded/.evRemoved` | 相机集合的增删事件 | `Radar:420-425`、`Radio:346-348` |
| `DataHub.collections[CC.selfVehicle].evAdded` | 自己的船进场 | `Radio:340` |
| `DataHub.collections[CC.nearestEnemyIndication].evAdded/.evRemoved` | **RPF 最近敌人指示（方位角）** | `Radio:342-344` |
| `event.add(handler)` / `event.remove(handler)` | 统一事件挂/摘（handler 形如 `[(event, fn), ...]`） | `Radar:430-433,448-454`、`Radio:350`、`MinimapSubPinger:106,113` |
| `Avatar.Vary.start('Drawer', tick)` / `Vary.stop(v)` | **每帧回调**（带 dt） | `Radar:215,230`、`Radio:189` |
| `vehicle.components.consumables.consumablesDict.get(ConsumablesTypes.CONSUMABLE_RLS)` | 取某船消耗品实例 | `Radar:194` |
| `consumable.getCurrentStateId()` / `.logic.distShip` | 消耗品状态 / 参数距离 | `Radar:323,275` |
| `camera.altVision` | 是否在"替代视野" | `Radar:239` |
| `BigWorld.logInfo(name, msg)` / `logError` | 日志（v2 用 BigWorld，单条两参） | `Radar:21,26` |

### 3.4 世界坐标单位 = **30 米/单位**（可能直接解释我们的"19 km 报成 2.x km"）

```python
METER_TO_BW = 1.0 / 30.0      # Radar:40
KM_TO_BW    = 1000.0 * METER_TO_BW   # :41  → 1 km = 33.333 BW 单位
radius = self.distShip + self.offsetPref.data['value'] * KM_TO_BW   # :394
m.setPosRotateRPY(self.vehicle.position, (0, HALF_PI, 0))           # :317
```
`vehicle.position` 是 BigWorld 世界坐标；官方插件自己换算时按 **1 单位 = 30 米**。
本项目 `README` 记录的标定是"世界单位→米：10.0"，二者相差 3 倍。
**待验证**：`live_*.json` 里的 `gd_*` 坐标是否与 `vehicle.position` 同一量纲。
若同一量纲，则我们现有的 10.0 系数会把 19 km 算成 6.3 km，方向与"19 km 报成 2.x km"一致（量级仍差，需实测）。
→ 建议做一次"同一帧既读 `Vehicle.position` 又读 `gd_*`"的对比探针，一次定案。

---

## 4. 逐插件 API 清单

### 4.1 ThreeDimentionalRadar（RLS 3D 雷达圈）

| API | 类型 | 用途 | 证据 |
|---|---|---|---|
| `from BattleLogicComponentsConstants import SpatialObjectType` | 常量 | `SpatialObjectType.VEHICLE` | `:13`、`:396` |
| `from Vehicle import ConsumablesTypes` | 常量 | `CONSUMABLE_RLS`（雷达） | `:14`、`:32` |
| `from ModsShell.API_v_1_0.constantsGate import ConsumableStates` | 常量 | 就绪/装填/激活三态 → 颜色桶 | `:15`、`:324-334` |
| `from TeamsDef import OBSERVER_TEAM_ID` | 常量 | 观察者视角放行 | `:16`、`:196` |
| `from dh import DataHubStorage` | 模块 | `DataHubStorage.getDataHub(CLIENT_HUB)` 取 hub | `:17`、`:30` |
| `from ModsShell.API_v_1_0.dataHub import ComponentClass as CC` | 常量 | `CC.mods_DataComponent` / `CC.camera` | `:18`、`:60,420` |
| `DataHub.getEntityByIndex(key, CC.mods_DataComponent)` | 函数 | 按 key 取实体 → `entity[CC.mods_DataComponent].data` 读配置 | `:60-63`、`:80` |
| `comp.evDataChanged.add/remove(handler)` | 事件 | 配置项热更新（改颜色即时生效） | `:154-156` |
| `prefs['ttaro.3dRadar.*.color'].data['value']` | 数据 | 读取 TTaroModUtils 发布的配置 | `:42-48`、`:80` |

### 4.2 ThreeDimentionalRadio（RPF 3D 方位扇面 = "战术专家罗盘"）

| API | 类型 | 用途 | 证据 |
|---|---|---|---|
| `DataHub.collections[CC.nearestEnemyIndication]` | 集合 | RPF 最近敌舰指示 | `:342-344` |
| `nearestEnemyIndication.yaw`（经 `entity` 读取，见 `:237` 附近 `BigWorld.player()` 分支） | 字段 | **敌舰相对方位角** | 见 `:230-260` 绘制段 |
| `SpatialUI.Triangles/Lines` + `.setStripAA/.setEnds` | 绘制 | 扇面 + 两条边界线 | `:149-157` |
| `SpatialUI.setParams([...], params)` | 绘制 | 一次给多个网格设参数 | `:163` |
| `Avatar.Vary.start('Drawer', self.draw)` | 每帧 | 扇面跟随视角实时更新 | `:189` |
| `event.add([(集合事件, 回调), ...])` | 事件 | 批量订阅/退订 | `:350`、`:357` |

### 4.3 MinimapSubPingerPy（小地图标记）

| API | 类型 | 用途 | 证据 |
|---|---|---|---|
| `from ModsShell.API_v_1_0.battleGate import PlayersInfo` | 模块 | `PlayersInfo.getPlayerIdByVehicleId(vehicleId)` | `:10`、`:39,75` |
| `DataHub.getEntityByIndex(playerId, CC.avatar)` | 函数 | vehicleId → 玩家实体 | `:39,75` |
| `DataHub.createEmptyComponentByID(CC.worldPosition)` | 函数 | 建"世界位置"组件（**标记锚点**） | `:43,77` |
| `DataHub.createEmptyComponentByID(CC.minimapAttentionPoint)` | 函数 | 建"小地图关注点"组件 | `:47,81` |
| `DataHub.createEmptyComponentByID(CC.relation, value=2)` | 函数 | 敌我/中立关系 | `:48,82` |
| `DataHub.createComponentWith(...)` / `DataHub.createEntity(...)` | 函数 | 组装并注册实体 | `:42`、`:49,83` |
| `from Sound import GameEvents` | 模块 | 播放下潜音效 | `:12` |
| `from Math import Vector3` | 模块 | 位置向量 | `:13` |
| `event.add/remove(handler)` | 事件 | 生命周期 | `:106,113` |

### 4.4 WoWSAchievements（成就/伤害/结算 —— 数据金矿）

**订阅的事件**（`:1116-1125`）：

| 事件 | 用途 |
|---|---|
| `events.onBattleStart` / `onBattleEnd` / `onBattleQuit` | 生命周期（`:1116-1118`） |
| `events.onReceiveShellInfo` | 每次命中（判直伤/火/进水及其归属） |
| `events.onReceiveDamagesOnShip` | **按攻击者聚合的受击伤害** |

**按攻击者聚合受击伤害**（`ReceivedDamageObservation`，`:330-440`）：

```python
attacker = ... self._read(row, 'damage') / rows ...
self.total += damage
self.by_source[source] = self.by_source.get(source, 0.0) + damage   # :414
# 输出：{'dreadnoughtDamage': total, 'dreadnoughtAttackers': sources, ...}  # :440
```
→ **需求 5「仇恨值」的实现可以直接照这个来**：数据源 `onReceiveDamagesOnShip`，
累加键是攻击者 id，输出"总受击 + 攻击者数 + 每来源伤害"。

**火/进水伤害读取**（`:220-310`）：

| API | 用途 | 证据 |
|---|---|---|
| `damage_over_time(stats, fire_id, flood_id, enemy_kind)` | 从结算统计里取"火/进水伤害+次数" | `:220-234` |
| `enemy_damage_for_weapon(stats, weapon_id)` | 按武器类型取对敌伤害 | `:236-250` |
| 列序解析（`amount(columns[0])` 当伤害、`columns[1]` 当次数） | **不猜列序**：只投影已知标签 | `:251-310` |

**战斗结算组件**（`CC` 使用统计）：`battleResultsEntry`(1)、`battleResultsStructured`(3)、`battleData`(1)、`battleResultsEntry.health`(4)、`damagedModule`(2)、`playerAvatar`(1)、`userPrefs`(12)。

| API | 用途 | 证据 |
|---|---|---|
| `_hub.getSingleEntity(CC.userPrefs)` + `entity[CC.userPrefs].userPrefs` | 读取用户偏好（含"隐写通道"，见下） | 结尾段 |
| `entity.has(CC.userPrefs)` | 组件存在性判断 | 结尾段 |
| `BigWorld.callback(delay, fn)` / `BigWorld.cancelCallback(h)` | 延迟回调（替代 v1 的 `callbacks`） | `:954,988,1266,1253,1331` |
| `import ResMgr` | 读游戏资源（本地化文本） | `:49` |
| `import WeaponType` | 武器类型枚举 | `:759,813` |
| `from ModsShell.API_v_1_0 import battleGate / utilsGate` | 战斗数据 / 日志 | `:833,857` |
| `json.loads(<内嵌多语言字符串>)` | 自带 12 种语言词表 | `:10` |

**隐藏数据通道（对需求 10 有直接参考价值）**：它把状态写进 `chatBoxWidth` 里
`wowsAchievements_naturalSlot<N>` 这样的"看似无关"的用户偏好键，码值经
`code = int(value) - _dot_probe_token * 4` 还原，只接受 `0/1/2`。
即**用 userPrefs 做跨模组隐写通信**，比写临时文件更隐蔽、无 IO 抖动。

---

## 5. 对 15 条需求的直接价值

| 需求 | 本组给出的可行路径 | 置信度 |
|---|---|---|
| 2 山后射击 | `SpatialUI` 可在世界空间画弹道曲线；`DT_BIT_ENABLE/INSIDE_BOX` 的深度测试语义可用于"被山遮挡"判定（近似）；地形高度仍无 API | 中 |
| 5 仇恨值 | `onReceiveDamagesOnShip` + `by_source` 聚合，照 `WoWSAchievements:330-440` | **高** |
| 9 TTK | `PenetrationCalculatorPy`（C 组）+ `damage_over_time`（火/进水精确到数量）+ 结算列序解析 | 高 |
| 13 舰载机/标注 | **`SpatialUI` 世界空间标记 = 精准贴到敌舰旁**，不用算屏幕坐标；`Vary` 每帧跟随 | **高** |
| 14 收益 | `battleResultsStructured/Entry` + `damage_over_time` + `enemy_damage_for_weapon` + `onGotRibbon/onAchievementEarned` | 中高 |
| 15 制裁检测 | 结算统计（期望值可由弹道/散布算）+ 受击来源分布（PVE 集火判定） | 中 |
| 修复坐标 | 世界单位 30 m vs 我们 10 m 的冲突，需一次同帧对比 | 待验 |
| 2/13 绘制 | 不再依赖 C# WPF 叠加层算像素；直接把几何体喂给 `SpatialUI` | 高 |

---

## 6. 未确认项

1. **`SpatialUI` 完整成员表**未知——本组只见到 `EllipseContour / Lines / Triangles / Params / setParams / setTransform / LDR / DT_BIT_*` 与 `lineWidth/color/visible/alphaFactor`。是否有 `Text/Billboard/Sprite`（**贴文字**必需）**未确认**；若没有文字原语，需求 13.3 的"文字标注"仍需 WPF 叠加层或 Unbound UI。
2. `spatial.objectsInRange` 的返回是否包含**未点亮**敌舰、以及 `radius` 上限，未验证。
3. `nearestEnemyIndication` 的字段名（`yaw`? `yawToNearestEnemy`?）本组未逐字确认，需在 `Radio` 的 `:230-260` 段复核。
4. `Vehicle.position` 与 `live_*.json` 的 `gd_*` 坐标是否同量纲——**未验证**（决定 30 m vs 10 m 之争）。
5. v2 模组的 `onDel()` 由谁调用（PnF 加载器还是热重载器）——本组只有"存在这个函数"的证据。
6. `WoWSAchievements` 的 `battleResultsStructured` 具体字段名未逐一列出（只在 `field(...)` 反射里出现），要用需再读 `:250-330`。
7. 4 个插件的 `Main.pyc` 编译时间 2026-10-01，内嵌路径显示作者用 `MOD_API_2` 编译；与当前客户端 build 13357822 的兼容性由实机运行保证，非静态可证。
