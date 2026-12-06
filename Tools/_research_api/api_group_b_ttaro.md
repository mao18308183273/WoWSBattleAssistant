# B 组：TTaro 系列 游戏内 API 研究报告

```
证据根 ROOT = Tools\_research_api\_external
缩写：U/ = TTaroModUtils\    TP/ = TTaroTeamPanel\    MS/ = ModSchemas\
（已全文读取：U/Main.py U/Util.py U/DataHub.py U/EventHandlers.py U/CursorHold.py
  U/Conditions.py U/Validate.py U/PrefsStore.py U/SchemaScanner.py U/Codec.py U/Migrations.py(1-200)
  TP/Main.py TP/EntityController.py MS/ttaro-mod-config.schema.json MS/Data/constants.json）
```

## 0. 结论速览

1. **`TTaroModUtils` 不是数据订阅库，而是一套"Python 侧只供数据、Scaleform/AS3 侧负责画"的配置框架**：所有配置项被发布成 dataHub 组件（`modPrefs.*`），点击/拖动由 AS3 反向发 `mod.setPref` 等事件回调（`U/DataHub.py:22-52`、`U/EventHandlers.py:20-41`）。
2. 它**没有**用 `flash` / `gui` / `SpatialUI` / `BigWorld` / `Settings` / `Account`（全文无调用点，见 §3-D）。真正的"越权"走 `Codec.py` 的混淆沙箱逃逸链，拿到 `sys.modules` → `BWPersonality` / `Avatar`（见 §4）。
3. 唯一的"游戏状态读取"出现在 `CursorHold.py:84`（`battle.getSelfPlayerShip()` 判观察者）和 `U/Util.py:116,139`（`dataHub.getSingleEntity('stage'/'userPrefs')`）。
4. `TTaroTeamPanel` 只在**开战瞬间快照** avatar / shipBattleInfo 并吐成组件数据（`TP/Main.py:226-241, 376-399`），**没有**逐帧逻辑、**没有**航速/瞄准/伤害来源字段（详见 §5.4）。
5. 本项目最值得抄的三件事：**变化即推（无轮询）**、**位置按分辨率键位存储 + 原子落盘**、**组件 key 按 `<base>_<playerId>` 分片**。

## 1. TTaroModUtils 是什么

一个**模组作者侧的框架抽象层**（框架自身也是一条"模组"，slug=`ttaro.ttaro-mod-config`，`U/Main.py:21`；schema 里 `"framework": true`，`MS/ttaro-ttaro-mod-config.schema.json:8`）。它做的事：

| 层 | 组件 | 职责 | 证据 |
|---|---|---|---|
| 入口 | `Framework` | 扫描 schema → 装载偏好 → 注册事件 → 发布组件 | `U/Main.py:90-149` |
| 声明 | `SchemaScanner` + `ModSchemas\*.schema.json` | 从 `ModSchemas\` 目录扫描所有模组的 UI 声明（控件树/默认值/条件/迁移） | `U/SchemaScanner.py:29-64, 186-234` |
| 状态 | `PrefsStore` | 每模组一个 `ModPrefs\<id>.json`，含版本号、迁移、原子写、.bak | `U/PrefsStore.py:15-30, 276-296, 412-436` |
| 迁移 | `Migrations` | rename/drop/transform（stepIndex/paletteIndex/packRgba/clamp/compose） | `U/SchemaScanner.py:18-22`、`U/Migrations.py:93-104` |
| 条件 | `Conditions` | `compare`(eq/neq/in/gt/gte/lt/lte) + `installed` + 组 all/any | `U/Conditions.py:16-71` |
| 发布 | `DataHub` | `ui.createUiElement` + `addDataComponentWithId` / `updateUiElementData` | `U/DataHub.py:22-43` |
| 回写 | `EventHandlers` | 向 UI 侧对象注册 18 个 `mod.*` 回调 | `U/EventHandlers.py:20-41` |
| 校验 | `Validate` | 按 control 类型夹取/取整/去控制字符/位置格式校验 | `U/Validate.py:44-73, 167-182` |
| 拖拽 | `Framework.startDrag/_onDragMouse` | 鼠标事件 → 屏幕坐标 → 写位置组件 | `U/Main.py:499-613` |
| 光标 | `CursorHold` | 强制自由鼠标 + 屏蔽 `input.chatIn/Out` | `U/CursorHold.py:88-111` |

## 2. 向模组作者提供的能力（API 面）

| 能力 | 用什么 | 证据 |
|---|---|---|
| 声明式配置 UI | 写 `ModSchemas\*.schema.json`（不写代码） | `U/SchemaScanner.py:34-43, 67-92`；`MS/ttaro-team-panel.schema.json:10-80`（toggle/slider/number/dropdown） |
| 自动持久化 | key 自动加 author 前缀 → `modPrefs.<author>.<key>` | `U/Main.py:876-877`、`U/SchemaScanner.py:235-236, 278-279` |
| 联动隐藏 | `enabledWhen` 条件 + 反向依赖索引，值变即重算可见性 | `U/SchemaScanner.py:287-296`、`U/Main.py:895-908` |
| 位置记忆（多分辨率） | `control:"position"`，存 `{ "1920x1080": {x,y} }` | `U/Main.py:375-392`、`U/PrefsStore.py:236-270` |
| 拖拽定位 | 模组调 `mod.startDragging/reportGeometry/stopDragging` | `U/EventHandlers.py:32-34`、`U/Main.py:457-472, 499-536` |
| 颜色控件 | `mod.setPrefHsv/setPrefRgb/setColorChannel` + HSV 保留 | `U/EventHandlers.py:22-24`、`U/Main.py:647-687` |
| 热重载 | `ttModConfig.hotReloadEnabled` + `reloadSchemas()` | `U/Main.py:853-870`、`MS/ttaro-ttaro-mod-config.schema.json:28-34` |
| 光标/滚轮接管 | `mod.setCursorHold` / `mod.setWheelHover` | `U/EventHandlers.py:36-37`、`U/CursorHold.py:64-77` |
| 数据发布（给 C# 等外部读） | 任意 `modPrefs.*` key 都是独立组件 | `U/DataHub.py:5-14` |

## 3. 游戏 API 使用清单

### 3-A 直接引用的官方模块

| API | 类型 | 用途 | 证据 |
|---|---|---|---|
| `ui.createUiElement()` | 函数 | 建 dataHub 实体（每条配置/每条船一个） | `U/DataHub.py:27`、`TP/EntityController.py:24` |
| `ui.addDataComponentWithId(id, key, dict)` | 函数 | 挂组件数据（key 即 `modPrefs.*` / `modTTaro*`） | `U/DataHub.py:28`、`TP/EntityController.py:25` |
| `ui.updateUiElementData(id, dict)` | 函数 | 增量推数据（每帧拖拽也走这条） | `U/DataHub.py:41`、`U/Main.py:610-611`、`TP/EntityController.py:42` |
| `ui.deleteUiElement(id)` | 函数 | 删除实体（战斗结束清理） | `U/DataHub.py:50`、`TP/EntityController.py:33` |
| `ui.getUserPrefs(section, key, default)` | 函数 | 读**旧版**配置：`getUserPrefs('chatBoxWidth', key, d)` | `U/Main.py:1004-1010` |
| `dataHub.getSingleEntity(name)` | 函数 | 读单例：`stage` / `userPrefs` / `battleInfo` | `U/Util.py:116, 139`、`TP/Main.py:248` |
| `dataHub.getEntityCollections(name)` | 函数 | 读集合：`avatar` / `shipBattleInfo` | `TP/Main.py:232, 378` |
| `constants.UiComponents.stage` | 常量 | 取 `width/height`（屏幕尺寸正解） | `U/Util.py:119-121` |
| `constants.UiComponents.userPrefs` | 常量 | `entity[..].userPrefs` → dict | `U/Util.py:142-143` |
| `constants.UiComponents.avatar` | 常量 | `entity[CC.avatar].teamId` | `TP/Main.py:47, 233` |
| `constants.UiComponents.battleInfo` | 常量 | `.battleType == 'TrainingBattle'` | `TP/Main.py:250` |
| `constants.UiComponents.shipBattleInfo` | 常量 | 全船消耗品快照 | `TP/Main.py:379, 391` |
| `constants.ShipTypes.*` | 常量 | AIRCV/BB/CA/DD/SS 分舰种统计 | `TP/Main.py:48-49` |
| `events.onBattleShown(fn)` | 订阅 | 开局/战斗界面显示（无参） | `U/Main.py:497`、`TP/Main.py:223, 373` |
| `events.onBattleQuit(fn)` | 订阅 | 退出战斗（无参） | `U/Main.py:935`、`TP/Main.py:224, 374` |
| `events.onBattleEnd(fn)` | 订阅 | 战斗结束（无参） | `U/Main.py:934` |
| `events.onMouseEvent(fn)` | 订阅 | `PyMouseEvent`：`.dx/.dy/.cursorPosition` | `U/Main.py:495, 582-591` |
| `events.onKeyEvent(fn)` | 订阅 | `PyKeyEvent`：`.isShiftDown()` | `U/Main.py:496, 618` |
| `callbacks.callback(delay, fn)` | 函数 | 定时器：重试注册、防抖写盘、位置折叠重试 | `U/Main.py:171, 769, 918`、`U/PrefsStore.py:376` |
| `callbacks.cancel(handle)` | 函数 | 取消定时器 | `U/Main.py:155`、`U/PrefsStore.py:387, 405` |
| `utils.logInfo/logError(msg)` | 函数 | 日志（**单参**，U/Util.py 内部先 format） | `U/Util.py:12, 16` |
| `utils.jsonDecode/jsonEncode` | 函数 | JSON（沙箱无 json 时用这个） | `U/Util.py:25, 29` |
| `utils.getModDir()` | 函数 | 定位 mods 目录 → 推导 `ModPrefs/`、`ModSchemas/` | `U/Util.py:84, 93-111`、`TP/Main.py:51` |
| `utils.isFile(path)` | 函数 | 存在性检查 | `TP/Main.py:192`、`U/Util.py:65-69` |
| `battle.getSelfPlayerShip()` | 函数 | 返回 `None` → 判定观察者（观察者不屏蔽输入） | `U/CursorHold.py:79-86, 101` |

### 3-B 数组/对象字段（来自 TP 的实测用法，可直接复用字段名）

| 字段路径 | 含义 | 证据 |
|---|---|---|
| `avatar.teamId` | 阵营 0/1 | `TP/Main.py:233, 237` |
| `avatar.shipType` | 舰种字符串（`'Battleship'`…） | `TP/Main.py:95, 102` |
| `avatar.ship.ref.ship.fullName` | 全名（`PJSB018_Yamato_1944`） | `TP/Main.py:71, 84, 103` |
| `avatar.ship.ref.ship.level` | 等级（1..11） | `TP/Main.py:154, 165` |
| `shipBattleInfo.playerId` | 玩家 id（用作组件 key 分片！） | `TP/Main.py:382` |
| `shipBattleInfo.mainConsumables` / `altConsumables` | 消耗品列表（主 + 备选分组） | `TP/Main.py:391` |
| `consumable.title` | 消耗品名（`'RLSSearch'` 等关键字匹配） | `TP/Main.py:329` |
| `consumable.activeAttributes.neutral[*].paramName / .measuredValue` | 参数名/数值（雷达距离、水听半径、发烟时间…） | `TP/Main.py:263-266, 332-339` |
| `battleInfo.battleType` | 战斗类型（`'TrainingBattle'`） | `TP/Main.py:250` |
| `stage.width/height` | 逻辑分辨率 → `resKey='WxH'` | `U/Util.py:114-134` |

### 3-C 写侧组件命名空间（我们 C# 端可直接读的 key）

| key | 内容 | 证据 |
|---|---|---|
| `modPrefs.registry` | `{mods:[{slug,modName,tree,pages}]}` 全部模组控件树 | `U/DataHub.py:6`、`U/Main.py:193` |
| `modPrefs.installedMods` | 已装模组 slug 列表 | `U/DataHub.py:7`、`U/Main.py:194` |
| `modPrefs.framework` | 框架自身树 | `U/DataHub.py:8`、`U/Main.py:199` |
| `modPrefs.uiState` | `{selectedTab,selectedTabIndex,collapsed,selectedPage}` | `U/DataHub.py:9`、`U/Main.py:256-270` |
| `modPrefs.dragState` | `{isDragging,isSnapMode}` | `U/DataHub.py:10`、`U/Main.py:570-576` |
| `modPrefs.<author>.<settingKey>` | 单条设置：`{value,visible}` | `U/DataHub.py:13-14`、`U/Main.py:360-373` |
| `modTTaroTeamPanelBannedShips` | `{bannedShipsByTeam:{'0':[...],'1':[...]}}` | `TP/Main.py:219, 237-240` |
| `modTTaroTeamPanelConsumableData_<playerId>` | 每船：`{rls:{range},sonar:{range},submarineLocator:{range},hydrophone:{range},crashCrew:{workTime,reloadTime}}` | `TP/Main.py:256-323, 369, 382`、`TP/EntityController.py:84` |

### 3-D 明确"未使用"（重要，避免后续误判）

全文读取范围内，`U/` 与 `TP/` **没有**任何 `flash.*`、`gui.*`、`Scaleform`、`BigWorld.events`、`SpatialUI.*`、`Settings`、`Account`、`input.*`(直接)、`g_instance` 的调用点。
（`U/Main.py` 全文 1037 行、`U/Util.py` 全文、`TP/Main.py` 全文均已核对；唯一的 `sfm` 出现是 Codec 解码出的对象，见 §4。）

## 4. Codec.py：沙箱逃逸链（TTaro 唯一的"非官方 API"）

`Codec.py` 用 `import xml` 当跳板，把 16 段名字用 LCG+XOR 混淆后拼成属性路径（`U/Codec.py:5-43`）：
`_S=0xB5297A4D`、`_P=0x53`、`ks: x=(x*1103515245+12345)&0xFFFFFFFF; k=(x>>16)&255; byte=((raw^k)-i*0x53)&255`（`U/Codec.py:29-31`）。
解码结果（前人已解，见 `_work/ttaro_codec_decoded.txt:13-29`）：

| 混淆符号 | 实际对象/方法 | 在 TTaro 中的用途 | 证据 |
|---|---|---|---|
| `_u1` | `xml.sax.saxutils`（**运行时等价 os**：open/read/close/path/listdir/makedirs/O_RDONLY） | 文件读写、目录枚举、`ModPrefs` 落盘 | `U/Codec.py:42`、`U/Util.py:34-49, 152-153, 74`、`U/PrefsStore.py:419-434` |
| `_reg` | `sys.modules` | 取内部模块 | `U/Codec.py:43-55` |
| `_u2()` | `sys.modules['BWPersonality']` | UI 管理器根 | `U/Codec.py:46-47` |
| `_u3()` | `sys.modules['Avatar']` | 玩家/Avatar 全局 | `U/Codec.py:50-51` |
| `_u5()` | `BWPersonality.uiManager.main` | UI 主对象 | `U/Codec.py:58-61` |
| `_u6()` | `…uiManager.main.direct` | **回写事件通道**（`direct.addEventListener`） | `U/Codec.py:65-71`、`U/EventHandlers.py:14, 41` |
| `_u7()` | `…uiManager.main.sfm` | Scaleform 管理器（`sfm.addEvent('input.chatIn'/'chatOut')`） | `U/Codec.py:75-81, 104-105`、`U/CursorHold.py:43-44, 56` |
| `_u8()` | `(Avatar.g_cursorDelegator, Avatar.CursorFlags.BATTLE_FREE_CURSOR)` | 光标句柄 | `U/Codec.py:85-97`、`U/CursorHold.py:30` |
| `_u9(h,on)` | `g_cursorDelegator.setFlag(CursorFlags.BATTLE_FREE_CURSOR, on)` | 强制自由鼠标（拖拽配置面板时） | `U/Codec.py:100-101`、`U/CursorHold.py:37` |
| `_u10/_u12(node,on)` | `node.addEvent('input.chatIn' / 'input.chatOut' / <未解>)` | 屏蔽/恢复聊天与滚轮输入 | `U/Codec.py:104-109`、`U/CursorHold.py:50-56, 69-74` |
| `_u11(node,name,fn)` | `node.addEventListener(name, fn)` | 注册 `mod.setPref` 等 18 个回调 | `U/Codec.py:112-113`、`U/EventHandlers.py:40-41` |

## 5. 回调与事件清单

### 5.1 Python → AS3：dataHub 组件（推）

变化即 `update`，无轮询：`_updateComponent()`（`U/Main.py:890-893`）与 `_recomputeDependents()`（`:895-908`）在每次 `setPref/setPrefs/resetPref` 后被调用（`:636-645, 698-722`）。拖拽期间每次鼠标移动推一次（`:610-611`）。

### 5.2 AS3 → Python：18 个 `mod.*` 事件（收）

| 事件名 | 参数 | 触发时机 | 证据 |
|---|---|---|---|
| `mod.setPref` | `(fullKey, value)` | 控件改值 | `U/EventHandlers.py:50-54` |
| `mod.setPrefs` | `(slug, {k:v})` | 批量改 | `:80-84` |
| `mod.setPrefHsv` / `mod.setPrefRgb` | `(fullKey,h,s,v,a)` / `(fullKey,r,g,b,a)` | 取色器 | `:56-66` |
| `mod.setColorChannel` | `(fullKey,channel,value,typed)` | 单通道微调 | `:68-72` |
| `mod.openColorPicker` / `mod.closeColorPicker` | `(fullKey)` | 取色器开关（HSV 记忆复位） | `:74-78`、`U/Main.py:689-696` |
| `mod.resetPref` / `mod.resetPosition` / `mod.resetAll` | `(fullKey)` / `(slug)` | 重置 | `:86-102` |
| `mod.setPosition` | `(fullKey,resKey,x,y)` | AS3 端算好的落点回写 | `:104-108` |
| `mod.startDragging` / `mod.stopDragging` | `(fullKey, geom)` / `(fullKey)` | 拖拽开始/结束 | `:116-126` |
| `mod.reportGeometry` | `(fullKey,{w,h,pox,poy})` | AS3 上报控件尺寸（用于边界夹取） | `:110-114`、`U/Main.py:457-472` |
| `mod.setUiState` | `(path,value)` | 折叠/选中页 | `:128-132` |
| `mod.setCursorHold` / `mod.setWheelHover` | `(bool)` | 需要鼠标/滚轮时 | `:134-144` |
| `mod.reloadSchemas` | `()` | 热重载 | `:146-150` |

### 5.3 游戏事件（TTaro 只用了 5 个）

| 事件 | 参数 | 时机 | TTaro 用来做什么 | 证据 |
|---|---|---|---|---|
| `onBattleShown` | 无 | 进战斗界面 | ① 重发所有位置（分辨率可能变了）② TP 快照舰船 | `U/Main.py:497, 623-629`、`TP/Main.py:223` |
| `onBattleEnd` | 无 | 战斗结束 | 释放光标 + 强制落盘 | `U/Main.py:934, 937-946` |
| `onBattleQuit` | 无 | 退出战斗 | 同上 + TP 删组件 | `U/Main.py:935`、`TP/Main.py:224, 244-245` |
| `onMouseEvent` | `PyMouseEvent(dx,dy,cursorPosition)` | 每帧鼠标 | 拖拽位移（`cursorPosition` 归一化 x∈[-1,1]） | `U/Main.py:578-613` |
| `onKeyEvent` | `PyKeyEvent` | 按键 | Shift = 吸附网格 | `U/Main.py:615-621` |

### 5.4 我们最缺的三个字段 —— 在 B 组源码里的结论

| 缺口 | B 组能否拿到 | 证据 / 说明 |
|---|---|---|
| **敌舰实时航速** | **未发现** | `TP` 只在开战快照 `avatar`/`shipBattleInfo`（`TP/Main.py:226-241, 376-399`），字段表里**无 speed/velocity**；`CursorHold` 只用 `battle.getSelfPlayerShip()` 判空（`U/CursorHold.py:84`），没有 `getPlayerInfo/getPlayersInfo` 调用。与 `README.md §4.2`（敌舰 `shipGameData` 无 `speed` 键）一致 → 仍需位置差分。 |
| **当前瞄准/锁定目标** | **未发现** | `U/`+`TP/` 全文无 `gunTarget` / `aimLock` / `getSelfHoopRanging` / `aimPosition` 任何字样（已全文核对）。 |
| **伤害来源** | **未发现** | 未订阅 `onReceiveShellInfo` / `onReceiveDamagesOnShip`；TP 只读消耗品与舰种（`TP/Main.py:389-399`）。事件本身存在（`README.md:203-204`），只是这两个模组不用。 |

## 6. UI / 渲染机制

1. **Python 不在游戏内画任何东西。** 它只 `ui.createUiElement()` + `addDataComponentWithId(key, dict)`（`U/DataHub.py:22-33`），控件（toggle/slider/number/dropdown/text/color/button/position）在 schema 里声明（`MS/ttaro-team-panel.schema.json:17-80`；`MS/ttaro-ttaro-mod-config.schema.json:11-53` 含 `control:"position"`），**由 AS3/Scaleform 侧读取组件后绘制**。
2. **交互走 Scaleform 回灌**：`direct.addEventListener('mod.setPref', fn)`（`U/EventHandlers.py:14, 41` + Codec 解码 `_u6`=`uiManager.main.direct`）证明 UI 侧发事件、Python 侧改数据、再 push 回去。
3. **没有 uss / flash.loadFlashMod / gui 注入**：`U/`+`TP/` 无相关调用；`flash` 模块只在前人实测里存在（`README.md:43`），TTaro 不用。
4. **文字定位：只能"贴面板"，不能"贴某艘船"**。可用手段只有两类：
   - 绝对屏幕坐标 + 分辨率桶：`{'1920x1080': {x,y}}`（`U/Main.py:375-392`、`U/PrefsStore.py:236-246`、`U/Validate.py:167-182`），锚点/偏移由 schema 描述（`U/Main.py:394-426`）；
   - 每船一个组件 key：`modTTaroTeamPanelConsumableData_<playerId>`（`TP/EntityController.py:84`、`TP/Main.py:382`）→ AS3 侧按 playerId 排成表格行，**不是 3D 贴图/贴船名**。
   - 想把文字贴到某艘船名旁，需要 `SpatialUI.projectPoint` 或 `PyCamera.worldToScreenCoords`（`README.md:283, 355`）——**B 组源码里没有任何使用示例**。

## 7. 对本项目的可借鉴点

| # | 借鉴点 | 落法 | 可行性 / 风险 |
|---|---|---|---|
| 1 | **变化即推，替掉 5s 轮询** | 学 `U/Main.py:890-908`：值变才 `updateUiElementData`；C# 端改为"读一次 + 等下一次变更"，或至少把轮询周期与组件版本号绑定 | 可行性高（`ui.updateUiElementData` 已实测可用）；风险低，仅需我方模组侧加推点 |
| 2 | **防抖 + 定时器合并写盘** | `callbacks.callback(0.5, flush)` + `_flushScheduled` 去重（`U/Main.py:911-930`、`U/PrefsStore.py:363-409`） | 可行；`callbacks` 已证存在（`README.md:49`） |
| 3 | **原子落盘（tmp→fsync→rename→.bak）+ 重试** | 直接照抄 `U/PrefsStore.py:412-449`（含 `time.sleep` 退避、启动清理 `.tmp`：`:309-315`） | 可行，纯 Python 文件操作 |
| 4 | **位置按分辨率键位存 + 屏外夹取** | `resKey='WxH'`（`U/Util.py:130-134`）+ `_clampOnScreen`（`U/Main.py:430-455`）+ 锚点/偏移语义（`:409-426`） | 高价值：我们 overlay 布局持久化可直接复用；注意 `stage.width/height` 单位未标定 |
| 5 | **组件 key 分片 `<base>_<playerId>`** | `EntityControllersCollection`（`TP/EntityController.py:45-84`）→ 每船一条、可独立增删 | 高价值：C# 端可做增量 diff，不必整表刷新；注意 TP 里 `updateController` 有反逻辑 bug（`:71-76`），别抄错 |
| 6 | **条件可见性 + 反向依赖索引** | `enabledWhen` → `_reverse` 索引 → 只重算受影响项（`U/SchemaScanner.py:287-296`、`U/Conditions.py:16-71`） | 中价值：适合"某功能开启才显示某面板" |
| 7 | **同一游戏事件只挂一次，内部做分发** | TTaro 全局只挂 3 个 UI 事件（`U/Main.py:495-497`），配合单 handler 限制 → 必须自建 dispatcher | 必做项（否则多功能互相顶掉），风险低 |
| 8 | **自由鼠标 + 输入屏蔽（做可点击 overlay）** | `CursorHold.request(True)`（`U/CursorHold.py:88-111`）：`setFlag(BATTLE_FREE_CURSOR)` + `addEvent('input.chatIn')`；观察者模式自动跳过输入抑制（`:101`） | 价值高但**风险高**：依赖 `BWPersonality/Avatar` 内部对象，版本更新即断；必须 try/except 降级 + 开关 |

## 8. 未确认项

1. `Codec.py` 里 `_parts[16]` / `_parts[17]`（`U/Codec.py:109`，`_u12` 滚轮 hover 用）**未解码**——解码档案只给到 16 段，本版本比档案多 2 段；推测是 `input.wheelOver/Out` 一类，**不作结论**。
2. `_u1` 静态链指向 `xml.sax.saxutils`，但 `Util.py` 把它当 `os` 用（`open/read/close/path.*/listdir/makedirs/O_RDONLY`，`U/Util.py:34-76, 152`）→ 疑为沙箱 shim，**语义未实机确认**。
3. `uiManager.main.direct` 的成员表未知（只知道有 `addEventListener`）；`sfm` 除 `addEvent` 外还有什么能力未知。
4. TTaroTeamPanel 的**实际绘制方**（AS3 swf 或另一个 py 模块）不在 `_external\`，team panel 的视觉呈现、行高、排序规则均**未发现**。
5. schema 里的 `IDS_TT_*` 标签文本来源（本地化资源 / `contentSdk`）**未发现**。
6. `U/ColorMath.py`（5KB）未逐行读，按其导入点判断为纯颜色数学，**未核**是否有游戏 API 调用。
7. `U/Migrations.py` 仅核对 1-200 行，其余为数据变换辅助函数，未见游戏 API；**未逐行核 200 行以后**。
8. `MS/Migrations/*.migrations.json`（尤其 `ttaro-team-panel.migrations.json` 28.8KB）未展开——里面可能有旧版本 key → 新 key 的映射表。
9. `ttaro-3d-radar` / `ttaro-3d-radio` / `ttaro-pen-calculator` / `ttaro-regen-assistant` 的主体（`ThreeDimentionalRadar/`、`ThreeDimentionalRadio/`、`PenetrationCalculatorPy/`）**不在 B 组范围**——见 C 组报告。
10. C# 端能否感知 `ui.updateUiElementData` 的推送时机（是否有回调/只能轮询读）**未验证**，这是"替代 5s 轮询"能否落地的关键前提。
