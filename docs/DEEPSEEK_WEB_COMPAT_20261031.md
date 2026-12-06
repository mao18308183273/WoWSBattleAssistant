# DeepSeek 网页端（chat.deepseek.com）兼容性与截图链路诊断报告

- 日期：2026-10-31
- 项目：`C:\Users\mao_z\Downloads\WoWSBattleAssistant`
- 抓包来源：`梦想网页资源下载器-chat.deepseek.com-20261031175738.requests.zip` → 解压到 `/tmp/dsreq/`
  - `log.requests.json`（HAR，主数据，key = URL）
  - `POST-chat.deepseek.com/api/...`（各端点独立请求/响应文件）
  - `GET-hif-dliq.deepseek.com` / `GET-hif-leim.deepseek.com`
- 前端权威参照：抓包内附带的官方前端 JS
  - `main.d1d163b7e4.js`（1.58 MB，协议实现全部在这里）
  - `37627.ebf6d8f55d.js`（PoW Worker，sha3 wasm）
  - `sha3_wasm_bg.7b9ca65ddd.wasm`
- 编译结果：`dotnet build` → **0 错误 0 警告**（net10.0-windows10.0.19041.0，SDK 10.0.401）

---

## 0. 结论速览

| # | 问题 | 性质 | 状态 |
|---|---|---|---|
| 1 | **主分析流程根本没截图** —— `ShellWindow.RunAutoAnalysisAsync` 构造请求时既没设 `ImageBase64`/`MinimapImage`，也没调 `CaptureMinimapAsync` | **根因**（截图发不出去的直接原因） | ✅ 已修 |
| 2 | `x-client-bundle-id` 值错误（`com.deepseek.chat-web-prod` → 应为 `com.deepseek.chat`） | 协议不兼容 | ✅ 已修 |
| 3 | `x-client-version` 落后两个版本（`2.5.0` → `2.7.0`） | 协议不兼容 | ✅ 已修 |
| 4 | **完全没发 `x-device-id` / `x-device-model`**（网页端每个 `/api/` 请求都带） | 协议不兼容（风控） | ✅ 已修 |
| 5 | 没做 `POST /api/v0/users/auth_token/check_device` 设备登记 | 协议不兼容 | ✅ 已修 |
| 6 | hif 请求缺 5 个 `x-client-*` 头（抓包 CORS 预检证实网页端会带） | 协议不兼容 | ✅ 已修 |
| 7 | SSE 把 `ready`/`hint`/`toast` 等非 delta 事件也当 patch 解析 | 协议不兼容 | ✅ 已修 |
| 8 | SSE `ready` 事件的 `response_message_id` 没读 → 追问无法续接上下文 | 协议不兼容 | ✅ 已修 |
| 9 | SSE 正文片段按路径下标定位（`response/fragments/N/content`），旧代码一律塞最后一个片段 → 思考链混进正文 | 协议不兼容 | ✅ 已修 |
| 10 | SSE `BATCH` 里只认状态、**正文全丢** | 协议不兼容 | ✅ 已修 |
| 11 | 响应信封字段路径硬编码（`biz_data.id` 等），协议一改就断 | 健壮性 | ✅ 已修 |
| 12 | 没有 DeepSeek Token 时整条链路直接失败 | 可用性 | ✅ 已修（回退官方 API） |
| 13 | 错误码只处理 40003，其余（40002/40029/40300/40301/40303）报原始数字 | 可诊断性 | ✅ 已修 |

> **关于任务描述中「官方 API 后端也在同目录（DeepSeekVisionAnalyzer 里 BaseHost 常量区分）」这一前提：经核实不成立。**
> `BaseHost` 只有一个取值 `https://chat.deepseek.com`（`DeepSeekVisionAnalyzer.cs:30`），全项目 grep `api.deepseek.com` **零命中**，
> 不存在 DeepSeek 官方 API（`api.deepseek.com`）后端。项目里另有两个走官方 API 的**视觉**后端：
> 智谱 GLM（`IAIBattleAnalyzer.cs:504`）与通义千问 VL（`IAIBattleAnalyzer.cs:511`）。
> 因此"没有 Token 也能走官方 API 后端"按此实现：**DeepSeek 网页端不可用时自动回退到 GLM / 千问**（两者只需 API Key，无需登录态）。

---

## 1. 对照表（网页端实际 vs 项目实现）

### 1.1 端点清单

网页端在本次抓包中**实际调用**的 `chat.deepseek.com/api/` 端点（从 `log.requests.json` 的 key 提取，共 9 个）：

| # | 端点 | 抓包中出现 | 项目实现 | 备注 |
|---|---|---|---|---|
| 1 | `GET /api/v0/client/settings?did=&scope=main\|provider\|web_upgrade\|banner\|model` | ✅ ×5 | ❌ 未实现 | 纯配置下发，不影响对话 |
| 2 | `GET /api/v0/chat_session/fetch_page` | ✅ | ❌ 未实现 | 会话列表分页，本程序不需要 |
| 3 | `GET /api/v0/chat/history_messages` | ✅ | ❌ 未实现 | 历史消息，本程序用本地会话续接替代 |
| 4 | `GET /api/v0/users/current` | ✅ | ✅ 已实现 | 取 token / 验证 token |
| 5 | `POST /api/v0/chat_session/create` | ✅ | ✅ 已实现 | body `{}` |
| 6 | `POST /api/v0/chat/create_pow_challenge` | ✅ | ✅ 已实现 | body `{"target_path":"..."}` |
| 7 | `POST /api/v0/users/auth_token/check_device` | ✅ | ❌ **缺失** → 已补 | 设备登记 |
| 8 | `POST /api/v0/client/settings/report` | ✅ | ❌ 未实现 | 前端遥测上报，本程序不需要 |
| 9 | `GET https://hif-{dliq,leim}.deepseek.com/query` | ✅ ×2 | ✅ 已实现 | 风控令牌 |

**抓包中未出现、但由前端 JS 确认存在且项目已实现的端点**（本次抓包时用户还没发消息，所以没走到）：

| 端点 | 前端 JS 证据 | 项目实现 |
|---|---|---|
| `POST /api/v0/file/upload_file` | `cK="/api/v0/file/upload_file"`，multipart 字段名 `file` | ✅ 一致 |
| `GET /api/v0/file/fetch_files?file_ids=` | `http.get("/api/v0/file/fetch_files",{query:{file_ids:t}})` | ✅ 一致 |
| `POST /api/v0/chat/completion` | `cz="/api/v0/chat/completion"`，SSE | ✅ 一致 |

### 1.2 完整对照表

| 端点 / 特性 | 网页端实际（抓包实证） | 项目实现（修复前） | 请求头差异 | body 差异 | 响应结构差异 | 风险 |
|---|---|---|---|---|---|---|
| **认证头** | `authorization: Bearer <已脱敏>`（**已发送**） | `ApplyCommonHeaders` 里 `Authorization = Bearer {_token}` | ✅ 一致 | — | — | 低（此项**本来就正常**，任务描述里的怀疑不成立） |
| `x-client-bundle-id` | `com.deepseek.chat` | `com.deepseek.chat-web-prod` | ❌ **值错** | — | — | **高** |
| `x-client-version` | `2.7.0` | `2.5.0` | ❌ **落后 2 版** | — | — | **高** |
| `x-device-id` | `314d08d4-d9d1-42d3-bb95-1aaa6f0eec0f` | ❌ **完全没发** | ❌ **缺失** | — | — | **高**（风控） |
| `x-device-model` | 空字符串 | ❌ 没发 | ❌ 缺失 | — | — | 中 |
| `x-client-platform` | `web` | `web` | ✅ | — | — | 低 |
| `x-client-locale` | `zh_CN` | `zh_CN` | ✅ | — | — | 低 |
| `x-client-timezone-offset` | `28800` | 本地时区偏移 | ✅ | — | — | 低 |
| `referer` | `https://chat.deepseek.com/a/chat/s/<session_id>` | `https://chat.deepseek.com/` | ⚠️ 路径短 | — | — | 低 |
| `cookie` | `smidV2=...; .thumbcache_...=...` | 用户配置 | ✅ 机制一致 | — | — | 低 |
| `origin` | POST 有、GET 无 | 一律发 | ⚠️ | — | — | 低 |
| **PoW 头名** | `X-DS-PoW-Response`（前端模块 84212） | `x-ds-pow-response` | ✅ 等价（头名大小写不敏感） | — | — | 低 |
| **PoW 载荷** | `btoa(JSON.stringify({algorithm,challenge,salt,answer,signature,target_path}))` | 同字段同顺序，UTF-8 base64 | — | ✅ **逐字节一致（已实测比对）** | — | 低 |
| **PoW prefix** | `` `${salt}_${expireAt}_` ``（worker 源码） | `` `${salt}_${expireAt}_` `` | — | ✅ 一致 | — | 低 |
| **PoW target_path** | upload → `/api/v0/file/upload_file`；completion → `/api/v0/chat/completion` | 同 | — | ✅ 一致 | — | 低 |
| `create_pow_challenge` body | `{"target_path":"/api/v0/file/upload_file"}` | 同 | — | ✅ 一致 | — | 低 |
| `check_device` body | `{"device_id":"...","device_model":""}` | ❌ 未调用 | ❌ 缺失 | ❌ 缺失 | — | **高** |
| **hif 头** | `x-hif-leim` / `x-hif-dliq`，TTL 来自响应头 `x-hif-ttl: 600` | ✅ 值域/TTL 都对 | — | — | ✅ | 低 |
| **hif 请求自身头** | CORS 预检 `access-control-request-headers: x-client-bundle-id,x-client-locale,x-client-platform,x-client-timezone-offset,x-client-version` | ❌ 这 5 个头没发 | ❌ **缺失** | — | — | 中 |
| **文件上传 multipart** | 字段名 `file`（`o.append("file",n)`） | 字段名 `file` | — | ✅ 一致 | — | 低 |
| **上传额外头** | `x-thinking-enabled` / `x-model-type` / `x-file-size` | 三个都有 | ✅ | — | — | 低 |
| **上传响应取 file_id** | `data.biz_data.id` | `biz_data.id` | — | — | ✅ 一致 | 中（硬编码） |
| **fetch_files 取状态** | `data.biz_data.files[]`（每项含 `id/status/audit_result`） | `biz_data.files[]` | — | — | ✅ 一致 | 中（硬编码） |
| **建会话取 id** | `data.biz_data.chat_session.id` | `biz_data.chat_session.id` | — | — | ✅ 一致 | 中（硬编码） |
| **SSE patch 格式** | `{p,o,v}`，`o ∈ SET/BATCH/APPEND` | `{p,o,v}` | — | ✅ | — | 低 |
| **SSE 路径前缀** | **必须**以 `response` 开头（`Sa` 函数：`if(t[0]!==Ss) throw`） | 归一化后比较 | — | — | ✅ | 低 |
| **SSE 正文路径** | `response/fragments/{idx}/content`（带**下标**） | 一律追加到 `fragments[^1]` | — | — | ❌ **错** | **高**（思考链混进正文） |
| **SSE BATCH** | 子项自带 `{p,o,v}`，路径拼父路径；**可夹正文** | 只看 status，**正文全丢** | — | — | ❌ **错** | **高** |
| **SSE ready 事件** | `event: ready`，data 顶层含 `response_message_id` | 只读 `v.response.message_id` | — | — | ❌ **漏** | **高**（追问断链） |
| **SSE 非 delta 事件** | `hint`/`toast`/`title`/`update_session` 等 data 结构完全不同 | 全部当 patch 解析 | — | — | ❌ **错** | 中 |
| **错误码** | `data.biz_code`（前端模块 21824） | 读 `data.biz_code` ✅，但只特判 40003 | — | — | ⚠️ | 中 |
| `parent_message_id` | 数字（u32） | 转 long ✅ | — | ✅ | — | 低 |
| `chat_session/create` body | `{}` | `{}` | — | ✅ | — | 低 |

### 1.3 关键证据原文

**认证头（本来就正常）** — 抓包 `POST-chat.deepseek.com/api/v0/chat/create_pow_challenge.json`：
```
authorization : Bearer <已脱敏>
x-client-bundle-id : com.deepseek.chat
x-client-version : 2.7.0
x-device-id : 314d08d4-d9d1-42d3-bb95-1aaa6f0eec0f
x-device-model :
content-type : application/json
```
body 原文：
```json
{"target_path":"/api/v0/file/upload_file"}
```
响应原文：
```json
{"code":0,"msg":"","data":{"biz_code":0,"biz_msg":"","biz_data":{"challenge":{"algorithm":"DeepSeekHashV1","challenge":"1d6b8d35adad3f737490d894091fe9173441083d2bcfd5c099fdb0fc522b0d07","salt":"963c89553a59a238d580","signature":"263d749ac9e482e3d4b024fb743dfd1c7d08b49b670877ee7358831b7b698205","difficulty":144000,"expire_at":1793440910608,"expire_after":300000,"target_path":"/api/v0/file/upload_file"}}}}
```
→ 印证：**PoW 载荷字段与 target_path 规则正确**，`difficulty=144000`、`expire_after=300000`。

**设备登记** — 抓包 `POST-chat.deepseek.com/api/v0/users/auth_token/check_device.json`：
```
authorization : Bearer Xulatlr8NmRc...
x-device-id : 314d08d4-d9d1-42d3-bb95-1aaa6f0eec0f
x-device-model :
```
body 原文：
```json
{"device_id":"314d08d4-d9d1-42d3-bb95-1aaa6f0eec0f","device_model":""}
```
响应原文：
```json
{"code":0,"msg":"","data":{"biz_code":0,"biz_msg":"","biz_data":{"rotate":null}}}
```

**hif 令牌** — 抓包 `GET-hif-dliq.deepseek.com/query.json`：
```json
{"code":0,"msg":"","data":{"biz_code":0,"biz_msg":"","biz_data":{"value":"Pf0kCwF332QJDvQ6AAxQDsQxS+6EzScDjmgrUqY5HDsePTaA2K4Iamc=.H9ByqQMZZFS/ZZWn"}}}
```
响应头含 `x-hif-ttl : 600`。OPTIONS 预检含
`access-control-request-headers: x-client-bundle-id,x-client-locale,x-client-platform,x-client-timezone-offset,x-client-version`。

**PoW 头构造** — 前端 `main.d1d163b7e4.js` 模块 84212：
```js
d=(e,t,n)=>["X-DS-PoW-Response",n(JSON.stringify({algorithm:e.algorithm,challenge:e.challenge,salt:e.salt,answer:e.answer,signature:e.signature,target_path:t}))];
```
**PoW prefix** — 前端 `37627.ebf6d8f55d.js` Worker：
```js
let a="".concat(r,"_").concat(o,"_")   // r=salt, o=expireAt
... wasm_solve(stack, challenge_ptr, challenge_len, prefix_ptr, prefix_len, difficulty)
```
**SSE 路径前缀** — 前端模块 84212：
```js
Sa=e=>{let t=e.split("/").filter(Boolean);if(t[0]!==Ss)throw Error("路径必须以 response 开头，当前值："+t[0]);return t.slice(1)};
```
**SSE 正文下标路径** — 前端 `Sn.write` 按 `/` 拆路径解析，数字段是数组下标。
**SSE ready 事件** — 前端 `ST.onServerEvent`：
```js
case"ready":this.onEvent({event:Sk.ready,data:{responseMessageId:e.data.response_message_id,requestMessageId:e.data.request_message_id,modelType:e.data.model_type||null}},this.context);break;
```
**SSE BATCH 语义** — 前端 `SI.parse`：
```js
if("BATCH"===r){let t=new SI,{v:n}=e,r=[];if(!Array.isArray(n))throw Error("expect batch op with v array");
for(let e of n){let n=t.parse(e);for(let e of n)e.path=(s?"".concat(s,"/"):"")+e.path;r.push(...n)}return r}
```

---

## 2. 根因判断

### 2.1 「小地图截图发不出去」—— 根因 (d)，且是**唯一**的直接原因

**结论：整条链路被"没截图"卡死 —— 截图在调用方（UI 层）就没产出。**

按可能性排序（**不是罗列，是排查后的判定**）：

| 排序 | 假设 | 判定 | 证据 |
|---|---|---|---|
| **1** | **(d) 调用方没产出截图** | ✅ **成立，且是根因** | `Views/ShellWindow.xaml.cs:1335`（修复前）构造 `BattleAnalysisRequest` 时只填了 `MyShip/AllShips/KnowledgeBaseText/PlayerThreatText/LiveBattleDataText/SystemPrompt/BattleMode/LineupFromAutoDetect/Conversation/BattleContextText/OnStreamChunk` —— **没有 `ImageBase64`，没有 `MinimapImage`**。全文件 grep `CaptureMinimapAsync` 只有 **1 个调用点**（`RunRealtimeVisionAsync`，实时气泡功能），主分析流程 `RunAutoAnalysisAsync` **从不调用** |
| 2 | (b) 上传失败 | ❌ 不成立（是后果不是原因） | `DeepSeekVisionAnalyzer.cs:130-131` 有降级分支 `AppLog.Warn("DeepSeek：未提供小地图截图，本次为纯文本分析…")`。既然截图压根没进请求，上传代码一次都没执行，**日志里也不会有任何上传错误** —— 这正是用户"看不出问题在哪"的原因 |
| 3 | (c) file_id 没被引用 | ❌ 不成立 | `DeepSeekVisionAnalyzer.cs:248` `ref_file_ids = fileIds` 正确传了 |
| 4 | (a) 截图没抓到 | ⚠️ 部分成立，但是**次要** | `MinimapCaptureService` 本身实现完整（放大/Alt/多帧挑优/质量闸门/异常恢复都在）。但 `CaptureMinimapAsync` 根本没被主分析流程调用，所以谈不上"抓不到" |

**为什么老界面能用、新界面不能**：
- `App.xaml:5` → `StartupUri="Views/ShellWindow.xaml"`，**实际启动的是 ShellWindow**。
- 老 `MainWindow.xaml.cs:1605,1614-1615` **有**截图：`var minimapBase64 = ScreenCaptureService.EncodeToBase64(_minimapImage); ... MinimapImage = _minimapImage, ImageBase64 = minimapBase64,`
- 换界面重写时，这一步**漏掉了**。

**第二个根因（叠加在上面）**：`ShellWindow` 走的是 `LineupFromAutoDetect = true`（阵容来自游戏内部文件，不需要阵容图），
所以**小地图图是唯一的视觉输入**。截图一丢，AI 就退化成纯文本，等于完全看不到战场。

### 2.2 「项目不兼容 chat.deepseek.com 网页端」—— 5 处协议漂移

按风险排序：

| 排序 | 问题 | 后果 |
|---|---|---|
| **1** | `x-client-bundle-id` 值错（`com.deepseek.chat-web-prod`） | 服务端按客户端标识做策略/灰度路由，标识不存在可能直接降级或拒绝 |
| **2** | 缺 `x-device-id` / `x-device-model` | 网页端**每个** `/api/` 请求都带（前端模块 55652 无条件注入到 `/api/` 开头的同源请求）。缺设备标识 = 典型"无头客户端"特征，命中风控 |
| **3** | `x-client-version` = `2.5.0`（实际 `2.7.0`） | 版本过旧，协议差异（如 SSE 事件结构）不被支持 |
| **4** | 没做 `check_device` 设备登记 | 令牌与设备的绑定关系没建立，风控侧看不到"这台设备用过这个 token" |
| **5** | SSE 解析的多处偏差 | 表现为"能连上但输出残缺/串味/追问断链"，而不是连不上 |

**已排除的怀疑项**（避免误导后续排查）：
- ❌ **PoW 头名**：`x-ds-pow-response` vs `X-DS-PoW-Response` —— HTTP 头名大小写不敏感，**等价，不是故障点**。
- ❌ **PoW 载荷 / prefix / target_path**：逐字节比对**完全一致**（见 §1.3 + §3 验证）。
- ❌ **认证头缺失**：项目**本来就有**发 `Authorization: Bearer`，**不是**故障点。
- ❌ **响应信封 `biz_data.id` 硬编码**：对 `upload_file` 而言层级确实是扁平的，项目**当前是对的**（但硬编码本身脆弱，已加固）。
- ❌ **PoW 求解器**：用抓包里的**真实 challenge** 实测，78ms 求出答案 `105075`，与 wasm 行为一致，**求解器是正确的**。

---

## 3. 已做的修改清单

### 3.1 `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs`

| 行 | 改了什么 | 为什么 |
|---|---|---|
| 38 | `ClientBundleId = "com.deepseek.chat"`（原 `com.deepseek.chat-web-prod`） | 对齐抓包实测值 + 前端模块 40093 的品牌映射 |
| 40 | `ClientVersion = "2.7.0"`（原 `2.5.0`） | 对齐抓包实测值 |
| 49 | 新增 `PowHeaderName = "X-DS-PoW-Response"` 常量，两处调用点改用它（333、454） | 与前端逐字一致，便于与抓包对照（大小写等价，非故障修复） |
| 52-108 | 新增 `DeviceId` / `DeviceModel` / `IsValidDeviceId`（64-107 行），device_id 从设置读取、为空则生成 UUID v4 并回写 | device_id 必须**稳定**（网页端存 IndexedDB 长期复用），不能每次随机 |
| 298 | `ChatWithImagesAsync` 开头调用 `await ReportDeviceAsync(ct)` | 网页端在建立会话前先做设备登记 |
| 379-425 | 新增 `ReportDeviceAsync()`：`POST /api/v0/users/auth_token/check_device`，body `{"device_id","device_model"}`，带 `Authorization` + `x-device-id` + `x-device-model`；**失败不阻断**（best-effort），每进程只做一次 | 对齐抓包；失败不该阻断主链路 |
| 433 | 建会话取 id 改用 `PickDeep(biz, "id","chat_session_id","session_id")` | session-migrator README §8 的教训：不要硬编码 `biz_data.id` |
| 464 | 上传取 file_id 改用 `PickDeep(biz, "id","file_id")` | 同上，兼容 `biz_data.file.id` 等变体 |
| 466-469 | 新增 `GetBizData()` 统一取 `data.biz_data` | 消除重复的 `data?["biz_data"]` 写法 |
| 619-623 | hif 请求补 `x-client-bundle-id` / `x-client-locale` / `x-client-platform` / `x-client-timezone-offset` / `x-client-version` | 抓包 CORS 预检证实网页端会带这 5 个头 |
| 705,717,731-741 | SSE 按 `event:` 名分流：只有 `delta`（或无 event 名）才做 patch 解析；`ready` 事件单独处理 | `hint`/`toast`/`title` 等事件 data 结构与 patch 完全不同，混着解析会把提示文本当正文 |
| 811-826 | 新增 `ExtractReadyMessageId()`：从 `ready` 事件读顶层 `response_message_id` | 这是追问续接 `parent_message_id` 的权威来源；旧代码只读 `v.response.message_id`，取不到 → 每次追问都另起分支、上下文断链 |
| 918-967 | 新增 `ApplyFragmentPatch()`：把片段相关 patch 逻辑集中 | 可读性 + 单一出口 |
| 936-947 | 正文按路径**下标**定位：`response/fragments/{idx}/content` → `fragments[idx]`；下标越界自动补占位片段 | 思考链片段(0)与回答片段(1) 是分开的；旧代码一律塞最后一个 → **思考链混进正文** |
| 969-977 | 新增 `ParseFragmentIndex()` | 同上 |
| 888-910 | SSE `BATCH` 分支（881-909 行）改为**逐项递归应用**（子路径拼父路径），不再只认状态 | 旧代码把 BATCH 里的正文**全丢了** → "模型明明在回答，界面只拿到零星几个字" |
| 1067-1090 | `SendAndReadAsync` 增加 40002 / 40029 / 40300 / 40301 / 40303 / 40304 的专门中文提示 | 原来只特判 40003，其余只报裸数字，无法定位 |
| 1028-1030, 1128-1130, 1171-1173 | `ApplyCommonHeaders` / `TryFetchTokenAsync` / `VerifyTokenAsync` 三处统一带上 `x-client-*` 头 | 之前这三个方法各自手搓请求头、漏了 client 头 |
| 1033-1037 | `ApplyCommonHeaders` 增加 `x-device-id` / `x-device-model` | 核心修复 |
| 1149 | `TryFetchTokenAsync` 取 token 改用 `PickDeep(data, "token")` | 兼容 `data.biz_data.token` / `data.user.token` / `data.token` |
| 1446-1480 | 新增 `PickDeep()`（1446 行）+ `FindKeyDeep()`（1458 行，深度 ≤6，带环保护） | session-migrator README §8 的 `pickDeep` 等价实现 |
| 1099-1107 | `EnsureToken()` 的提示改得更具体（本地存储路径 → `chat.deepseek.com` → `userToken`，并说明"不要带引号"） | 可操作性 |
| 1106 | 补一句"也可切换到 GLM / 千问，只需 API Key" | 与 §3.3 的回退行为一致 |

### 3.2 `Views/ShellWindow.xaml.cs`

| 行 | 改了什么 | 为什么 |
|---|---|---|
| 1345 | `RunAutoAnalysisAsync` 中新增 `var minimapShot = await CaptureMinimapForAnalysisAsync(ct);` | **根因修复**：主分析流程开始真的截图了 |
| 1346-1347 | 计算 `minimapBase64 = ScreenCaptureService.EncodeToBase64(minimapShot)` | 填 `ImageBase64` |
| 1364-1365 | `BattleAnalysisRequest` 新增 `MinimapImage = minimapShot, ImageBase64 = minimapBase64` | **核心**：截图真正进入请求 |
| 1372-1374 | 新增日志：`小地图截图已就绪（N 字节 base64）` / `未取到小地图截图，本次为纯文本分析` | 一眼看出截图有没有进请求 |
| 2148-2210 | 新增 `CaptureMinimapForAnalysisAsync()` | 见下 |

**`CaptureMinimapForAnalysisAsync()` 的设计取舍**：

| 设计点 | 理由 |
|---|---|
| **只做纯抓屏，不模拟 Alt / "+" "-" 按键** | 增强流程会按住 Alt（全局热键匹配失效、鼠标状态变化）并连按 8 次加减号。实时视觉是 30~600 秒一次，干扰可接受；但主分析可能在对局中被用户手动触发，此时干扰不可接受。纯抓屏同样能让 AI 看到舰位与红绿点 |
| 游戏在后台 → 走 `WgcCaptureService`（系统合成层，被遮挡也能抓） | 与 `CaptureMinimapAsync` 的既有策略一致；后台时纯抓屏会截到前台别的程序 |
| 游戏在前台 → `ScreenCaptureService.CaptureRegion` | 零按键干扰 |
| 区域按游戏窗口锚点换算 | 窗口移动/缩放后仍截对位置（复用 `MinimapCaptureService.ResolveRegion`） |
| 区域无效 / 抓不到 → 返回 `null`，**不抛异常** | 降级为纯文本分析，不中断分析 |
| 失败写 `AppLog.Warn` 且带原因 | 可定位 |

### 3.3 `Services/AI/AIAnalyzerFactory.cs`

| 行 | 改了什么 | 为什么 |
|---|---|---|
| 30 | `CreateDeepSeekAsync` 返回类型 `Task<DeepSeekVisionAnalyzer>` → `Task<IAIBattleAnalyzer>` | 要能回退到别的后端 |
| 53-55 | 有 token → 照旧用 DeepSeek 网页端 | 不改变现有行为 |
| 59-84 | **无 token → 自动回退**：优先 GLM（已配 GLM Key），其次通义千问（已配千问 Key），都没有才抛带操作指引的异常 | 满足"有 Token 就用、没有也能走官方 API 后端"，且**不删除现有功能** |
| 66,70,75 | 回退时写清晰日志（`AppLog.Warn` / `AppLog.Info`） | 用户能看出实际用了哪个后端 |

### 3.4 `Models/AppSettings.cs`

| 行 | 改了什么 | 为什么 |
|---|---|---|
| 28-32 | 新增 `DeepSeekDeviceId`（默认空） | device_id 需要持久化；空则自动生成并回写 |
| — | 未新增 UI 字段 | 减少改动面；device_id 由程序自动管理，用户不需要知道 |

### 3.5 `Models/BattleAnalysisRequest.cs`

| 行 | 改了什么 | 为什么 |
|---|---|---|
| 8-9 | `MinimapImage` 从 `BitmapSource`（`= null!`）改为 `BitmapSource?` | 它**本来就是可选的**（抓不到图时为 null）。之前用 `null!` 强行压制可空性，导致 `MinimapImage = minimapShot`（可能为 null）产生 CS8601 警告。改后语义正确且**零警告** |

### 3.6 验证

```
$ dotnet build -v q --nologo
已成功生成。
    0 个警告
    0 个错误
```

**PoW 头逐字节比对**（C# 复刻 `BuildPowHeaderAsync` 的序列化 vs JS `btoa(JSON.stringify(...))`）：

```
C#: eyJhbGdvcml0aG0iOiJEZWVwU2Vha0hhc2hWMSIsImNoYWxsZW5nZSI6IjFkNmI4ZDM1YWRhZDNmNzM3NDkwZDg5NDA5MWZlOTE3MzQ0MTA4M2QyYmNmZDVjMDk5ZmRiMGZjNTIyYjBkMDciLCJzYWx0IjoiOTYzYzg5NTUzYTU5YTIzOGQ1ODAiLCJhbnN3ZXIiOjEwNTA3NSwic2lnbmF0dXJlIjoiMjYzZDc0OWFjOWU0ODJlM2Q0YjAyNGZiNzQzZGZkMWM3ZDA4YjQ5YjY3MDg3N2VlNzM1ODgzMWI3YjY5ODIwNSIsInRhcmdldF9wYXRoIjoiL2FwaS92MC9maWxlL3VwbG9hZF9maWxlIn0=
JS: eyJhbGdvcml0aG0iOiJEZWVwU2Vha0hhc2hWMSIsImNoYWxsZW5nZSI6IjFkNmI4ZDM1YWRhZDNmNzM3NDkwZDg5NDA5MWZlOTE3MzQ0MTA4M2QyYmNmZDVjMDk5ZmRiMGZjNTIyYjBkMDciLCJzYWx0IjoiOTYzYzg5NTUzYTU5YTIzOGQ1ODAiLCJhbnN3ZXIiOjEwNTA3NSwic2lnbmF0dXJlIjoiMjYzZDc0OWFjOWU0ODJlM2Q0YjAyNGZiNzQzZGZkMWM3ZDA4YjQ5YjY3MDg3N2VlNzM1ODgzMWI3YjY5ODIwNSIsInRhcmdldF9wYXRoIjoiL2FwaS92MC9maWxlL3VwbG9hZF9maWxlIn0=
```
✅ 完全一致（upload_file 与 completion 两个 target_path 均验证通过）。

**PoW 求解器实测**（用抓包里的真实 challenge）：
```
$ echo '{"challenge":"1d6b8d35...","salt":"963c89553a59a238d580","difficulty":144000,"expireAt":1793440910608}' | node pow_solver.js sha3_wasm_bg.wasm
{"answer":105075,"ms":78}
```
✅ 求解器正确。

---

## 4. 仍需用户配合的事项

| # | 事项 | 为什么需要 | 不配合会怎样 |
|---|---|---|---|
| 1 | **DeepSeek Token（推荐）**：浏览器登录 `chat.deepseek.com` → F12 → 应用/Application → 本地存储/Local Storage → `chat.deepseek.com` → 复制 **`userToken`** 的值（**不要带引号**）→ 粘贴到「设置 → AI」 | DeepSeek 网页端**必须**带 `Authorization: Bearer <userToken>`，否则服务端返回 40002/40003。项目无法代替用户登录 | 自动回退到 GLM/千问（若已配 Key）；三者都没配则明确报错并给出操作指引 |
| 2 | **Cookie（可选）**：`chat.deepseek.com` 的 Cookie 整行 | 辅助通过 WAF / 允许用 Cookie 换 Token | 无 Cookie 时若 Token 有效仍可正常调用（认证靠 Bearer） |
| 3 | **Node.js 18+**（DeepSeek 网页端必需）：`node --version` 有输出 | PoW 求解依赖 Node + 官方 `sha3_wasm_bg.wasm` | 报 `DeepSeek PoW 求解失败` 类错误；已给出明确指引 |
| 4 | **框选小地图区域**（或依赖自动定位）：「设置 → 主要设置」 | 截图区域未设置时无法截图 → 退化为纯文本分析 | 日志出现"小地图区域未设置，无法截图"，AI 看不到战场 |
| 5 | 若 DeepSeek 报 40029（IP 风控） | 出口 IP 被拦 | 换网络（手机热点）/ 关代理 / 换 provider |

> **不需要用户做的事**：不需要手动填 device_id（程序自动生成并持久化）；不需要改任何代码。

---

## 5. 手工验证清单

按顺序做，每步都对应日志里的一行，可精确定位卡在哪一步。

### 5.1 前置

- [ ] Node.js 18+：`node --version` → 输出 `v18.x` 以上
- [ ] 「设置 → AI」选 DeepSeek，填入 Token（`userToken`，不带引号）
- [ ] 「设置 → 主要设置」框选小地图区域（游戏里的小地图位置）

### 5.2 Token 与设备（打开设置页点「验证」按钮）

- [ ] 验证按钮 → 提示 Token 有效，能显示用户 ID
- [ ] 日志出现：`DeepSeek 设备登记成功。`

### 5.3 截图进请求（**最关键** —— 直接验证根因已修）

进入对局 → 点「分析」：

- [ ] 日志出现：`分析用小地图截图：前台纯抓屏成功。`
      或（游戏在后台）`分析用小地图截图：WGC 后台抓取成功。`
- [ ] 日志紧接着出现：`DeepSeek 分析输入：小地图截图已就绪（N 字节 base64）。`
      —— **N 必须 > 0**。若显示"未取到小地图截图，本次为纯文本分析"，说明截图仍没进请求（回去查小地图区域设置）
- [ ] 日志出现：`DeepSeek 会话就绪: xxxxxxxx`
- [ ] 日志出现：`DeepSeek 上传 PoW 求解完成` → `DeepSeek 图片上传完成: 1 张`
      —— **"1 张"** = 图片真的上传了。修复前这里会是 `0 张`
- [ ] 日志出现：`DeepSeek hif 令牌就绪（dliq=True, leim=True）`
- [ ] 日志出现：`DeepSeek completion PoW 求解完成`
- [ ] 日志出现：`DeepSeek completion 请求已发送,等待流式响应...`
- [ ] 日志出现：`DeepSeek SSE 完成: N 行 data,用时 Xms`
- [ ] 日志出现：`DeepSeek completion 正文预览: ...`（**正文非空、且不含思考链文字**）
- [ ] 界面结果区出现四部分完整分析（怎么玩这艘船 / 敌方威胁评估 / 优先攻击目标 / 整局局势与策略）

### 5.4 追问续接（验证 SSE `ready` 修复）

- [ ] 分析完成后，在追问框输入"敌方哪艘最危险？"
- [ ] 日志出现 `DeepSeek 会话就绪: <与上次相同的会话 id>`
      —— **会话 id 相同** = 复用了同一段对话（`ready` 事件的 `response_message_id` 生效了）
- [ ] 回答能引用上一次分析里的信息（而不是"我不知道你的战舰"）

### 5.5 降级路径（无 Token 也能用）

- [ ] 清空 DeepSeek Token，保留 GLM API Key → 点「分析」
- [ ] 日志出现：`未配置 DeepSeek Token，DeepSeek 网页端无法以登录态调用，尝试回退到其它官方 API 后端。`
- [ ] 日志出现：`已回退到【智谱 GLM】官方 API（设置里已配置 GLM API Key）。`
- [ ] 分析照常完成，界面右下角显示提供方为 GLM

### 5.6 抓包对照（进阶）

浏览器开发者工具 Network 过滤 `chat.deepseek.com/api`，与本程序日志对照：

- [ ] 本程序发出的请求头含 `x-client-bundle-id: com.deepseek.chat`（与网页端一致）
- [ ] 含 `x-client-version: 2.7.0`
- [ ] 含 `x-device-id: <UUID>` 与 `x-device-model:`
- [ ] 含 `X-DS-PoW-Response`
- [ ] `POST /api/v0/users/auth_token/check_device` 出现在会话创建之前

---

## 6. 未做 / 待确认

| 项 | 原因 |
|---|---|
| 没有真实 `POST /api/v0/chat/completion` 的抓包样本 | 本次抓包时用户尚未发送消息，SSE 流未产生。SSE 相关结论（`ready` 事件、路径下标、BATCH 语义）全部来自**同一次抓包内的官方前端 JS 源码**（`main.d1d163b7e4.js`），属于权威一手依据，但**未经真实 SSE 流端到端验证**。§5.4 提供了验证方法 |
| 未新增 DeepSeek 官方 API（`api.deepseek.com`）后端 | 该后端在本项目中**不存在**（`BaseHost` 单值、grep 零命中），新建属于新功能而非本次兼容修复。当前"官方 API 后端"= 项目已有的 GLM / 通义千问 VL，已实现自动回退 |
| 未改 AI 提示词业务逻辑 | 按要求，提示词与四部分输出格式一字未动 |
| 未改 `_research_*` 目录 | 按要求 |
| 未 git commit | 按要求，交由主控统一处理 |
