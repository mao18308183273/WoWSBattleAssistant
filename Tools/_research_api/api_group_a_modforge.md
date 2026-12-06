# A 组 API 调研：ModForge + AslainsVersionChecker + ModSchemas

> 证据根路径（下文用短名）：
> - `MF` = `Tools\_research_api\_external\ModForge`
> - `AVC` = `Tools\_research_api\_external\AslainsVersionChecker`
> - `MS` = `Tools\_research_api\_external\ModSchemas`
> 时间点：ModForge installer v1.2.0，`installed.xml` buildId=13357822。

---

## 1. 这个插件在做什么

ModForge（作者 TTaro_，`INSTALLER_VERSION='1.2.0'`）是**模组资源注入/构建引擎**：客户端启动时扫描
`res_mods/<build>/ForgeBlueprints/*.xml` 与 `res_mods/<build>/PnFMods/*/manifest.xml`，把声明式 XML
编译合并成对 `gui/unbound/markup.xml`、`gui/unbound/styles.xml`、`gui/uss_settings.xml`、
`gui/battle_elements.xml` 的补丁，并可把 Unbound 表达式编译成 ABC 字节码再打包成 SWF
（`ForgeDefinitions.swf`）注册给客户端。它自己维护 `res_mods/<build>/.installer_cache/installed.xml`
记录哈希/时间戳，用事务写入、可回滚、可还原原版文件，变更需重启时调用引擎重启游戏。

**入口注册方式（重要）**：`Main.py` 共 46 行，**没有** `init`/`destroy`，**没有** `PnFModsLoader`/`ModsAPI`
字样，模块级末尾直接 `_run()`（`MF\Main.py:46`）。即宿主（PnFMods 加载器）在导入模块前注入全局符号
（`utils`/`flash`/`events`/`web`），模块"导入即执行"。旁证：`AVC\Main.py:15` 在模块级直接用 `utils.logInfo`，
`AVC\Main.py:258` 模块级实例化 `aslains_version_checker = AslainsVersionChecker()`。

```
MF\Main.py:3    API_VERSION = 'API_v1.0'
MF\Main.py:12-14  from Installer import runInstaller / Logger / Restart.restartClient
MF\Main.py:24   stats = runInstaller(INSTALLER_VERSION)
MF\Main.py:43-44 if stats.restartFor: restartClient(stats.restartFor)
```

---

## 2. 游戏内部 API 清单

### 2.1 宿主注入的全局对象（ModForge 侧，名字被 Codec 加密）

`MF\Codec.py` 用 LCG+XOR 解出模块名后 `getattr` 取符号，**明文不可得**（见第 6 节）。按调用点判定语义：

| API（静态符号名） | 类型 | 用途 | 证据（文件:行） |
|---|---|---|---|
| `utils.getModDir()` | 函数 | 反推安装目录 → res_mods / game build 目录 | `MF\Paths.py:5-6`、`MF\Paths.py:11-12` |
| `utils.logInfo(...)` / `utils.logError(...)` | 函数 | 日志（`[ModForge] ...`） | `MF\Logger.py:12`、`MF\Logger.py:16` |
| `_u1` ≈ `os` + `os.path` | 模块 | 文件系统全部操作 | `MF\Paths.py:9,51,56,67-72,102,144`；`MF\Resources.py:65,75`；`MF\Validate.py:411` |
| `_u2` ≈ `xml.etree.ElementTree` | 模块 | 解析/生成 XML（manifest、registry、payload） | `MF\Manifest.py:133,491,496`；`MF\Actions.py:23`；`MF\Installer.py:982,1034,1072` |
| `_u3` ≈ zlib 解压器 | 对象 | 解开 CWS 压缩的 SWF 主体 | `MF\SceneClasses.py:45  body = _u3.decompress(str(body))` |
| `_u4` = 引擎/客户端控制对象 | 对象 | 延迟回调 + 重启游戏 | `MF\Restart.py:23  engine.callback(0, lambda: _fire(engine, notify))`；`MF\Restart.py:36  engine.restartGame()` |
| `_u5` = 通知（气泡）对象 | 对象 | 重启前弹提示 | `MF\Restart.py:31-33  notify.isBalloonShown() / hideBalloon() / showBalloon(TITLE, TEXT)` |
| `_m` = 宿主符号表（可 `.get(name)`） | 模块/表 | 按名字取引擎/通知对象，取不到走 `getattr(mod, attr)(name)` | `MF\Codec.py:44`、`MF\Codec.py:48-55` |

### 2.2 AslainsVersionChecker 侧（明文，最有价值的一组）

| API | 类型 | 用途 | 证据（文件:行） |
|---|---|---|---|
| `utils.logInfo(str)` | 函数 | 日志 | `AVC\Main.py:16` |
| `utils.getModDir()` | 函数 | 模组目录 | `AVC\Main.py:15` |
| `utils.isPathExists(path)` | 函数 | 判断文件存在 | `AVC\Main.py:41,63,90,108` |
| `utils.jsonDecode(bytes)` | 函数 | 解析 JSON 配置（返回 dict） | `AVC\Main.py:44,66` |
| `utils.getGameVersion()` | 函数 | 取客户端版本串（如 `0,15,6,0,...`） | `AVC\Main.py:131-133` |
| `web.addAllowedUrl(url)` | 函数 | **白名单**：放行要访问的 URL | `AVC\Main.py:136` |
| `web.openUrl(url)` | 函数 | HTTP GET，返回类文件对象 | `AVC\Main.py:139`（`.read()` 于 `:143`） |
| `flash.setUbMarkup(xml, swf, name)` | 函数 | 注册 markup+swf 到 Unbound（UI 注入） | `AVC\Main.py:211` |
| `flash.setUbData(dict)` | 函数 | 向 markup 的 `bind` 推送键值（单向 Python→UI） | `AVC\Main.py:225-243`、`:245` |
| `events.onSFMEvent(callback)` | 函数 | 订阅 Scaleform/窗口事件 | `AVC\Main.py:212` |
| 回调签名 `onSFMEvent(eventName, eventData)` | 回调 | `eventName in ('window.show','window.hide')`，`eventData['windowName']=='Dock'` | `AVC\Main.py:214-218,244` |
| 文件系统访问（非沙箱） | 属性 | 相对路径上溯到 `profile/`、游戏根、`appmanifest_552990.acf` | `AVC\Main.py:12-14`（`CONFIG_PATH`/`APPS_PATH`/`WOW_PATH`） |

### 2.3 游戏资源打包格式（只读解析，无游戏 API，纯文件格式）

| API | 类型 | 用途 | 证据（文件:行） |
|---|---|---|---|
| `res_packages/<pkg>.idx` 头解析 | 自定义二进制 | 读原版资源（idx→节点树→文件偏移） | `MF\PkgMgr.py:5-6,50,64-111` |
| `getFileContents(relPath)` | 方法 | 从 `.pkg` 按 offset/size 取原版文件 | `MF\PkgMgr.py:147-161` |
| `res/<relPath>` 直读 | 文件 | 优先从展开的 `res/` 取原版 | `MF\Resources.py:24-25,32-36` |
| SWF/ABC 解析 | 自定义二进制 | 列出 `consumer_main_scene.swf` 的类名与控制器子类 | `MF\AbcFmt.py:5-55`、`MF\SceneClasses.py:9-10,40-71` |

---

## 3. 回调 / 事件 / 钩子（含只读/可写/需重启）

| 钩子点 | 机制 | 读/写 | 生效方式 | 证据 |
|---|---|---|---|---|
| `events.onSFMEvent` | 订阅 `window.show` / `window.hide`（`windowName=='Dock'`），用于"进港口时"初始化 UI | 只读（事件）/ 只写 UI 数据 | 即时 | `AVC\Main.py:212,214-219,244` |
| `flash.setUbData` | 往 markup `bind` 推值；注释指出 `windowVisible` 是**切换语义**，只能发一次 | 可写（内存态） | 即时，无需重启 | `AVC\Main.py:222-243` |
| `flash.setUbMarkup` | 注册 xml + swf 到 Unbound 层 | 可写 | 文件已落盘 → 需重开窗口/重启 | `AVC\Main.py:211` |
| `gui/uss_settings.xml` `<mods><xmlfile>/<swffile>` | 模组注册表（声明的 xml/swf 才会被加载） | 可写 | 需重启（引擎在启动时读） | `MF\Manifest.py:11,459-469`；`MF\Validate.py:116-135` |
| `gui/battle_elements.xml` `<elementList>/<controllers>` | 战斗 HUD 元素注入 + 控制器绑定 | 可写 | 需重启 | `MF\Manifest.py:12,471-523`；`MF\Validate.py:147-176` |
| `gui/unbound/markup.xml` `<block className=>` | Unbound 1 block 定义注入（按 className 合并） | 可写 | 需重启 | `MF\Definitions.py:19-22`；`MF\BlockSlice.py:100-125` |
| `gui/unbound/styles.xml` `<css name=>` | CSS 预置注入 | 可写 | 需重启 | `MF\Definitions.py:19-22` |
| `gui/unbound2/*.unbound` | 只扫描、**禁止改写** `(def element ...)` 名字集合，仅做冲突检测 | 只读 | — | `MF\Validate.py:208-209,303-365,422-444` |
| `engine.restartGame()`（+ `notify.showBalloon`） | 主动重启客户端 | 可写 | 立即重启 | `MF\Restart.py:10-24,26-36` |
| `bind/innerBind/userData/background9Slice` 的 `value=` | USS 表达式注入点（编译进 SWF） | 可写 | 需重启 | `MF\UssXml.py:3`；`MF\Ub1Lint.py:16` |
| `.swf` / `.abc` 类名反查 | 读 `consumer_main_scene.swf` 类表，判断某个 controller 类是否真实存在 | 只读 | — | `MF\SceneClasses.py:9,105-120` |

---

## 4. ModForge 自身 API（写模组用的 DSL）

### 4.1 Manifest（`ForgeBlueprints/*.xml` 或 `PnFMods/<mod>/manifest.xml`）

| 元素/属性 | 含义 | 证据 |
|---|---|---|
| `<mod name= version= priority=>` | 名字仅 `[A-Za-z_]\w*`，version 必需，priority 整数（大者先应用） | `MF\Manifest.py:103,144-164`；`MF\Requires.py:8,14-21` |
| `<requires installer=">=1.2.0">` | 要求 ModForge 版本 | `MF\Manifest.py:213-218` |
| `<requires mods="A>=1.0 and not B">` | 模组依赖表达式（`and`/`or`/`not`/`!`/括号 + `>= <= == > <`） | `MF\Manifest.py:189-227`；`MF\Requires.py:11-12,63-102` |
| 版本比较 | 元组对齐比较，缺位补 0 | `MF\Manifest.py:586-620` |
| `<build file= root= restartOnChange=>` | 目标文件；有 `root=` 则从空文档生成（否则在**原版文件**上打补丁）；`restartOnChange` 变更即重启 | `MF\Manifest.py:229-264,51-63,240-241` |
| `<guard ifExists=\|ifNotExists=>` | 目标文件里选择器存在性前置条件 | `MF\Manifest.py:299-311`；`MF\Actions.py:132-140` |
| `<ubBuildBlock name="BlockName">` | 编辑 markup 里同名 `<block className=>`（vanilla 存在则以其为底，否则新建） | `MF\Manifest.py:175-178,421-450`；`MF\Definitions.py:247-278` |
| `<ubBuildStyle name="CssName">` | 编辑 styles 里同名 `<css name=>` | `MF\Manifest.py:177-178`；`MF\Definitions.py:19-22` |
| `<ubMountInBattle unbound="1\|2" rootElementId name url hitTest before after>` | 往 battle_elements 插 `<element>`（unbound1 加 class `lesta.libs.unbound.UnboundElement` + `controller class=lesta.dialogs.battle_window_controllers.UnboundElementController`；unbound2 用 `lesta.unbound2.UbElement` + `elementName`） | `MF\Manifest.py:15-18,471-523` |
| 已移除动词 `ubBuild/ubCompile/ubRegister` | 报错并给出替代写法 | `MF\Manifest.py:119-129` |

### 4.2 动作动词（payload 语言）

| 动词 / 属性 | 语义 | 证据 |
|---|---|---|
| `<insert into= before= after=>` | 插入子元素（同内容去重） | `MF\Manifest.py:313-326`；`MF\Actions.py:98-111,142-146` |
| `<remove select=>` | 删除匹配节点（0 命中报错） | `MF\Manifest.py:328-334`；`MF\Actions.py:148-154` |
| `<replace select=>` | 整节点替换 | `MF\Manifest.py:336-343`；`MF\Actions.py:156-168` |
| `<setAttribute select= attribute= from= to=>` | 改属性；有 `from=` 则做子串替换（幂等） | `MF\Manifest.py:345-356`；`MF\Actions.py:170-199` |
| `<copy select= from= into=/before=/after=>` | 从**原版文件**拷节点过来，可嵌动作 | `MF\Manifest.py:358-373`；`MF\Actions.py:201-234` |
| 引用文件 `<xmlfile>`/`<swffile>` | 必须能解析到 res_mods 或原版包内文件，否则整模组跳过 | `MF\Planner.py:160-181` |
| 选择器语法 | `tag[@a='v']/child[1]`、`//` 后代、`.`/`..`、`text()`、`contains(@a,'x')`、`[last()]` | `MF\Selector.py:5-18,103-156` |

### 4.3 合并 / 冲突 / 事务 / 生命周期语义

| 语义 | 说明 | 证据 |
|---|---|---|
| 属性级占用 | 写入时打 `_forgeClaim-<attr>="<modName>"` 标记，别人先占且 priority 更高则拒绝（有冲突日志） | `MF\Actions.py:14-18,113-130`；`MF\Definitions.py:52-84` |
| 同名 block/css 多人编辑 → 合并 | 依次贡献、失败回滚到快照、相同编辑去重（"twin"检测） | `MF\Definitions.py:97-169,171-192` |
| 安装顺序 | priority 降序 + 文件名，拓扑排序满足 `<requires mods=>` | `MF\Planner.py:267-299` |
| 事务写入 | `stage()` 快照旧内容 → `commit()` 写 `*.new` 再 `rename` 原子替换 → 失败 `_rollback` / `revertCommitted` | `MF\Transaction.py:15-23,25-48,50-79` |
| 原版基线 | 优先 `.installer_cache/originals/`，其次 `res/`，最后从 `.idx/.pkg` 抽，并缓存 | `MF\Resources.py:10-51` |
| 漂移检测 | 记录 (size, mtime)；若 mtime 距今 >2s 且哈希不符 → 判"被别人改过"，从原版重建并备份 | `MF\Guard.py:12,34-43,45-68`；`MF\Installer.py:304-327` |
| 卸载/残留清理 | manifest 消失 → 用原版还原 `output`，删除 `compiled` 产物 | `MF\Installer.py:817-842,844-860` |
| 注册表 | `.installer_cache/installed.xml`：`buildId` / `<mod name version hash>` / `<output path hash>` / `<compiled path hash mod>` / `<stamp size mtime>` / `<linted>` / `<restart>` | `MF\Installer.py:977-1073`；`MF\.installer_cache\installed.xml:1` |
| 游戏 build 变化 | buildId 变了 → 清空原版缓存重来 | `MF\Installer.py:46-49` |
| 坏引用兜底 | `uss_settings.xml` 里加载不了的 xml/swf 改成 stub（`__forge_stub.xml/.swf`），避免整个客户端卡 LOGIN | `MF\Validate.py:465-541` |

### 4.4 UB1 / USS 语言要点（可当"表达式手册"用）

| 事实 | 证据 |
|---|---|
| UB1 动词共 86 个：`action/actionIsDisplay/appear/atlasText/blockProperty/catch/changeDispatch/child/class/clock/collectionDH/collectionRepeatDH/concat/contains/controller/countdown/dispatch/event/eventSequence/fade/file/generator/gui/indexOf/input/instance/keyboard/lag/mc/menu/pluralText/popup/repeat/repeatCache/repeatObject/request/resize/scrollController/serverTime/soundOn/stageSize/style/substitute/sync/timeFormat/timeline/timestampTween/tooltip/transition/var/visible/watch/watchDH/...` | `MF\Ub1Vocab.py:5` |
| 每个动词的参数个数区间（2..n） | `MF\Ub1Verbs.py:5-89`（`MIN_PARTS`）、`:91-94`（`NEEDED`）、`:96+`（`MAX_READ`） |
| 元素类型：`block/element/gblock/native/text/ublock` | `MF\Ub1Vocab.py:7-15` |
| 顶层标签仅 `block`/`css`；子标签 `bind/block/default_text/innerBind/params/style/styleClass` | `MF\Ub1Vocab.py:18-20`、`:40-50` |
| style 可写属性全集（align/alpha/backgroundColor/backgroundImage/flow/fontSize/hitTest/layout/margin*/padding*/scrollArea/text/textColor/width/height/...） | `MF\Ub1Vocab.py:52-126` |
| Unbound 类的**可读/可写属性名 + 方法白名单**（`addStyleClass`/`removeStyleClass`/`setElementName`/`playSound`/`invalidate`/`setUIStatisticsCallback`…） | `MF\Ub1Vocab.py:128-134`（`TARGETS['block']` 与 `['element']`） |
| USS 表达式：`;` 分隔多语句，含 `'字符串'`、`.prop`、`text()`、算术/比较/正则 | `MF\UssTrans.py:8-32`；`MF\UssXml.py:3`；`MF\UssParse.py:3-11` |
| 表达式 → ABC 字节码（类 `lesta.unbound.expression.ExpressionsDict` / `USSExpressions.doInitializeStatic`，ABC 46.16） | `MF\UssBuild.py:14,46-68` |
| ABC → CWS SWF（含 adler32 + stored zlib + DoABC2 tag） | `MF\UssSwf.py:26-76` |
| SWF 属性顺序按 CPython dict 顺序复现（`strhash` 移植） | `MF\UssSet.py:7-45` |
| 屏蔽名单：`ExternalInterface/GameDelegate/GameInfoHolder/InputDelegate/gameInfoHolder/getDefinitionByName`（未签名 SWF 里会被客户端清空，命中即拒绝编译） | `MF\UssCompile.py:6-7,73-78` |
| Lint 严重级 `stall/throw/compile/dead/warn`，仅拦有证据的（进 LOGIN 卡死/抛异常） | `MF\Ub1Lint.py:9-14,41-58,79-80` |
| 词汇表对应游戏 build `13187581` | `MF\Ub1Vocab.py:3`；`MF\Ub1Verbs.py:3` |

### 4.5 资源操作能力边界（重要）

- **支持**：XML 节点级改写（markup/styles/battle_elements/uss_settings）、文本/`bind` 表达式、SWF(ABC) 生成并注册、`xmlfile/swffile` 引用替换、stub 兜底。
- **未发现**：贴图（dds/tga/png）、动画/时间轴、粒子、音效等**二进制资源替换**能力。`PkgMgr` 只读（`MF\PkgMgr.py:147-161`），全仓无任何图像/音频解码代码（已通读全部 37 个 .py 清单，无 PIL/zlib-image/audio 相关）。

---

## 5. 对 C# 项目可直接借鉴（可行性与风险）

1. **`installed.xml` 式注册表 + `buildId` 失效策略**（`MF\Installer.py:46-49,977-1073`）：用"游戏版本号 + 每文件哈希"做安装态记账，版本一变就整体失效。
   可行性：高（纯 JSON/XML + SHA/FNV）。风险：低。
2. **FNV-1a 64 位文件指纹 + `(size, mtime)` 快路径**（`MF\Paths.py:118-138`；`MF\Guard.py:34-43,45-68`）：先用 stat 判"没动过"，再看 mtime 是否稳定 2 秒，最后才哈希。
   可行性：高，能显著减少扫描 IO。风险：FNV 非密码学，只适合一致性校验，不适合完整性校验。
3. **原子写入 + 事务回滚**（`MF\Transaction.py:69-95`）：写 `path.new` → `flush` → `rename`；失败按快照回滚。
   C# 对应 `File.Replace`/`MoveFileEx`。可行性：高。风险：低（杀软占用时需重试）。
4. **原版文件三级基线（缓存 → `res/` → `.idx/.pkg`）+ 一键还原**（`MF\Resources.py:10-51`；`MF\PkgMgr.py:64-111`）：做"游戏文件体检/还原"功能的完整可行路径。
   可行性：中（idx 格式需自己解析）。风险：中——idx 结构随版本可能变，`installed.xml` 旁残留的 `unbound2Names.txt` 就是版本耦合证据。
5. **Manifest 依赖表达式**（`MF\Requires.py` 全文 + `MF\Manifest.py:598-620`）：`and/or/not` + `>=1.0` 的小型 DSL，可直接移植成 C# 的模组依赖/版本约束。
   可行性：高（~150 行）。风险：低。
6. **属性级 claim + priority 合并冲突可视化**（`MF\Actions.py:14-18,113-130`；`MF\Definitions.py:52-84`）：多来源配置（用户配置 / 预设 / 云同步）合并时，记录"谁先写"，冲突给明确日志而不是静默覆盖。
   可行性：高。风险：低。
7. **SWF 类名反查做"UI 元素是否存在"校验**（`MF\AbcFmt.py` + `MF\SceneClasses.py:40-120`）：读取 `consumer_main_scene.swf` 的 ABC，导出类/控制器集合，用来校验我们注入的 `class=`/`elementName=` 是否真实存在。
   可行性：中（需移植 ABC 解析，但代码逻辑清晰、只有 ~600 行）。风险：中（Lesta 改 ABC 版本会失效；`SOURCE_BUILD=13187581` vs 实际 `13357822` 已有偏差）。
8. **坏引用 stub 兜底**（`MF\Validate.py:465-541`）：任何"指向不存在文件"的注入项改为空 stub 或直接删条目，保证客户端还能启动。
   可行性：高。风险：低——但会静默降级，必须同步落日志。

---

## 6. 可疑 / 未确认项（不猜）

1. **`Codec.py` 的加密符号名未能解出**：`_T` 是密文 hex，`_ks/_dec` 为 LCG(`x*1103515245+12345`) 生成密钥流 + `(b^k[i]-i*0x3B) & 255`（`MF\Codec.py:4-28,36`）。静态只能读到语义（见 2.1），**`_u1.._u5`、`_m`、`_parts[]` 的真实名字未确认**。
2. **`_at()` 与 `_u1/_u2` 的矛盾**：`_at` 从 `import xml` 的模块对象出发做 `getattr` 链（`MF\Codec.py:30-34`），但 `_parts[0]`/`_parts[1]` 解出的对象被当作 `os`、`ElementTree` 使用。推测宿主对 `import xml` 做了符号重定向，**未证实**。
3. **`_u4`/`_u5` 是否就是 `BigWorld`/`g_instance` 上的对象**：`engine` 具备 `.callback(int, fn)`+`.restartGame()`，`notify` 具备 `.showBalloon(title,text)`/`.hideBalloon()`/`.isBalloonShown()`（`MF\Restart.py:23-36`）。名字层面**未确认**。
4. **PnFMods 注册约定**：`MF\Main.py` 与 `AVC\Main.py` 均**无** `init/destroy/PnFModsLoader/ModsAPI`，只有"顶层即执行"。是否由宿主统一提供 `utils/flash/events/web` 四件套，以及 `API_VERSION='API_v1.0'` 是否被宿主校验，**未确认**（本组文件内无相关字符串）。
5. **ModSchemas 无任何代码**：目录内仅 6 个 `*.schema.json` + 6 个 `*.migrations.json` + `Data/constants.json`，**未发现** Python 加载器；`schemaVersion:5`、`opVocabularyVersion:3`、迁移算子（`rename`/`transform compose` + `add/mul/round/src`）看起来由别的模组（很可能 TTaroModUtils）消费，**本组证据不足，未确认**。
6. **flash→Python 回调受限**：`AVC\Main.py:158-160` 注释称"request binds from the setUbMarkup layer never reach Python, so a click-driven skip is impossible"，即 markup 里声明的 request/bind 请求到不了 Python 侧，只能靠 `onSFMEvent`。具体限制范围（是否全部绑定点都不可用）**未确认**。
7. **词汇表版本落后**：`Ub1Vocab.Ub1Verbs.SOURCE_BUILD='13187581'` 而 `installed.xml buildId="13357822"`。UB1 动词/属性表是否仍与当前客户端一致，**未确认**；Lint 只对"有证据的码"拒绝（`Ub1Lint.py:79-80`），所以新版本新增/删除的动词不会被拦住。
8. **`_coverageByTheSwf` 的语义**：`MF\Installer.py:657-682` 用"编译后的 SWF 是否包含该表达式"来决定是否注册，注释称"rather than shipping a block that throws"，但对"表达式被多个 definition 共享"时的判定**未完全确认**（代码逻辑依赖 `UssCompile.expressionKeys` 的集合差）。
9. **`_fire` 里的 `notify` 失败仅记日志**（`MF\Restart.py:29-35`），若宿主无通知对象则重启无提示；实际是否静默重启**未确认**。
10. **能力缺口（明确写死，避免误期待）**：未发现贴图/粒子/音效/动画时间轴的替换 API，与"资源注入引擎"的常见预期不同——ModForge 只注入 XML 与 SWF。

---

## 附：文件 → 职责速查

| 文件 | 职责 |
|---|---|
| `MF\Main.py` | 入口：`_run()` → `runInstaller(1.2.0)` → 可选 `restartClient` |
| `MF\Codec.py` | 加密符号表 → `_u1.._u5` |
| `MF\Paths.py` / `MF\Logger.py` / `MF\Restart.py` / `MF\Resources.py` / `MF\PkgMgr.py` | 路径、日志、重启、原版资源、idx/pkg 读取 |
| `MF\Manifest.py` / `MF\Requires.py` / `MF\Selector.py` | DSL 解析、依赖表达式、选择器 |
| `MF\Actions.py` / `MF\Definitions.py` / `MF\Fragment.py` / `MF\BlockSlice.py` / `MF\Build.py` | 补丁执行、定义合并、原版切片索引、序列化 |
| `MF\Planner.py` / `MF\Installer.py` / `MF\Transaction.py` / `MF\Guard.py` / `MF\Validate.py` | 发现/排序/跳过、主编排、事务、漂移、校验与 stub |
| `MF\SceneClasses.py` / `MF\AbcFmt.py` / `MF\StubAssets.py` | SWF 类表、ABC 读写、桩 SWF |
| `MF\Ub1Vocab.py` / `MF\Ub1Verbs.py` / `MF\Ub1Lint.py` | UB1 词汇/参数/静态检查 |
| `MF\Uss*.py`（Lex/Parse/Ast/OrTable/Trans/Build/Abc/Fmt/Swf/Compile/Set/Xml） | USS 表达式 → ABC → SWF 全链路 |
| `AVC\Main.py` | 版本检查器：单文件 259 行，含全部明文宿主 API |
| `MS\*.schema.json` / `Migrations\*.json` / `Data\constants.json` | 模组配置 UI 树 + 配置迁移脚本（无代码） |
