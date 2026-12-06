# DeepSeek 官方 API 全景 · 与本次改造方案（2026-11-14）

> 依据：api-docs.deepseek.com 当日文档。**官方 API 已经覆盖我们所有需求**，现有「网页版逆向 + PoW 求解」那套可以整体退役。
> 所有 Base URL：`https://api.deepseek.com`，鉴权 `Authorization: Bearer <API_KEY>`（OpenAI 兼容）。

---

## 一、能力清单（都是官方端点，不是逆向）

| 能力 | 端点 | 关键约束 | 价格 |
|---|---|---|---|
| 对话/视觉/工具 | `POST /chat/completions` | 模型 `deepseek-flash`（支持图片+工具+思考）、`deepseek-v4-pro`（支持内置 web_search） | 按 token |
| 上传文件 | `POST /files` | `purpose` = `user_data`(图片) / `text_recognition` / `rich_layout_recognition`(文档) | 存储配额 |
| 网页搜索 | `POST /v1/tools/search` | `{query,count,need_content}`，count 1~50，支持 `site:` `lang:` `after:` 等语法 | 5 元/1000 次 |
| 网页抓取 | `POST /v1/tools/fetch` | `{url}` → Markdown | 5 元/1000 次 |
| OCR | `POST /v1/tools/ocr` | multipart `file`+`purpose`；返回每页 `text` + `<｜box｜>[[x1,y1,x2,y2]]<｜/box｜>` 坐标(0~1000 归一化) | 1.5 元/1000 页 |
| 语音识别 | `POST /v1/tools/asr` | multipart `file`；16bit PCM WAV 或 Ogg Opus；≤8 MiB、≤120 s、非流式、自动识别语种 | 0.78 元/小时（限时 0.39） |
| 语音合成 | `POST /v1/tools/tts` | JSON `{text,voice_id,format,filter_markdown}`；音色 `stella`(女,默认)/`tide`(男)；也支持 WebSocket 流式 | 3 元/万字（限时 1.5） |
| 联网工具(模型内) | 同上，作为 tool 传给对话 | `web_search`（仅 deepseek-v4-pro）、`deepseek_web_search`、`deepseek_read_url` | 同 search/fetch |

### 图片三种传法（用户提的「三种调用方式」）
1. **Base64 内联**：`{"type":"image_url","image_url":{"url":"data:image/jpeg;base64,..."}}`，计入 48 MiB 请求体限制，单图 ≤32 MiB
2. **外部 URL**：`{"type":"image_url","image_url":{"url":"https://..."}}`，URL ≤8192 字符，单图 ≤32 MiB，60 s 内需可下载
3. **Files API 复用**：先 `POST /files` 拿 `file_id`（形如 `file-api-xxx`），请求里 `{"type":"file","file_id":"file-api-xxx"}`，单图可到 64 MiB，多轮复用不重复上传
   - 另有 `{"type":"file","file_data":"data:image/jpeg;base64,...","filename":"x.jpg"}` 变体

细节：
- `detail`：`low`(缩到 512×512, 更快更省) / `high`≡`original` / `auto`≡`original`。**小地图这种细线图用 `original`，全屏战斗画面用 `low` 省 token**
- 每张图 token 上限 **1024**，多图各自独立计算，单请求最多 600 张
- 图片可出现在 `user` / `system` / `tool` 消息里；`assistant` 消息带图 → 400

### 思考模式（用户提的「思考深度选择」）
- 开关：OpenAI 格式 `extra_body={"thinking":{"type":"enabled"|"disabled"}}`，**默认开启**，effort 默认 `high`
- 强度：`reasoning_effort` = `low` / `high` / `max`（映射表：minimal→low, medium→high, xhigh→high, ultra→max）
- 思考模式下 `temperature` / `presence_penalty` / `frequency_penalty` **不生效**（不报错）
- `deepseek-flash` 的 `top_p` 仅思考模式生效，取值 0.95~1.0
- 思维链在 `reasoning_content` 字段返回，与 `content` 同级
- ⚠️ **带 `tools` 的请求，后续每一轮都必须把历史 `reasoning_content` 原样回传**，否则 400

### 工具调用（用户提的「标准格式解析 + 子智能体」）
- 标准 OpenAI tools 格式；可用 `strict: true`（Beta，需 `base_url=https://api.deepseek.com/beta`）保证输出严格符合 JSON Schema
- 流程：模型返回 `tool_calls` → 宿主执行 → 追加 `{"role":"tool","tool_call_id":...,"content":"..."}` → 再请求，直到 `tool_calls == null`
- `strict` 支持的 schema：object/string/number/integer/boolean/array/enum/anyOf/$ref，object 必须 `additionalProperties:false` 且所有属性 `required`
- **Chat Completions 接口不支持在对话中间插入 tool 调用**（可插 system 消息）；需要中途插工具调用要用 Responses API 或 Anthropic API
- 联网工具不能与 `web_search` 同时声明

### 插话发送（用户需求 3a）
- Chat Completions 允许**在对话中间插入 `system` 消息** → 这就是「插话」的正规做法：
  在下一轮 messages 里插入 `{"role":"system","content":"【新的实时情报】敌舰 X 刚被点亮，距离 9.2km"}`，模型会重排后续输出
- 单条 SSE 流不可中途插入；要么等本轮结束再插，要么中止流重开一轮（AbortType）

---

## 二、本次改造的架构决定

### 决定 1：全部走官方 API，网页逆向保留为「离线兜底」
- 理由：官方有 vision / tools / usage / 稳定版本；网页逆向要维护 PoW、指纹头、bundle-id 版本（历史上已追过 2.5.0→2.7.0、`com.deepseek.chat-web-prod`→`com.deepseek.chat`）
- 代码上：新增 `DeepSeekApiClient`（官方），`DeepSeekVisionAnalyzer`（网页）降级为可选；`AiProvider.DeepSeekApi` 成为默认推荐

### 决定 2：一局两个会话，共用一套工具协议
| 会话 | 角色 | 权限 |
|---|---|---|
| **智驾会话** `PilotAiSession` | 驾驶游戏 | 读全部数据 + 执行操作（油门/舵/武器/消耗品） |
| **辅助会话** `AssistantAiSession` | 回答提问 + 操作本软件 | 读全部数据 + 开关本软件功能 + 联网搜索 + 计算 |

- 两个会话各自独立的 messages 历史，互不污染；共用同一个 `AiToolRegistry`（工具执行器）
- 智驾会话的 system prompt 每次请求都带「当前状态快照」（结构化 JSON + 截图/小地图附件）

### 决定 3：工具协议用官方 function calling（不再用「让模型输出 JSON」的土办法）
```csharp
// 统一注册
AiToolRegistry.Register("get_snapshot", "取当前战况快照",
    schema: new { type="object", properties=new { scope=new { type="string", @enum=new[]{"self","enemies","allies","all"} } } },
    handler: args => ...);
```
分类：
- **读**：`get_snapshot` / `get_self` / `get_enemies` / `get_minimap_image` / `get_screen_image` / `get_players` / `get_damage_sources` / `get_priority` / `get_cross_mountain` / `get_ship_info` / `get_economy` / `get_sanction` / `get_ammo` / `get_consumables` / `get_map_info` / `get_time`
- **写（智驾专用，白名单）**：`set_throttle(gear)` / `set_rudder(dir)` / `fire_main_gun` / `select_ammo(type)` / `launch_torpedo(spread)` / `use_consumable(slot)` / `look_at(bearing)` / `lock_target(id)`
- **本软件（辅助专用）**：`set_feature(name,on)` / `run_calculation(expr)` / `web_search(query)`

安全闸门：所有写操作必须过 `InputSafety` 校验（游戏中才允许、不在菜单、限频、紧急停止 F12、连续失败自动停）。

### 决定 4：数据侧补齐
- `get_snapshot` 一次返回结构化战况（自己/敌/友/时间/地图/可见性），避免模型多次往返
- 截图：全屏（`WgcCaptureService`）+ 小地图裁剪（`MinimapGeometry` 给的矩形），两路各自缓存 1 秒
- OCR 兜底：准星距离/血条数字这类探针拿不到的，用 `/v1/tools/ocr` 或视觉模型直接读

### 决定 5：语音改官方
- **STT**：`/v1/tools/asr`（16 kHz 16bit WAV，≤120 s）→ 替代「微信输入法逆向」和本地 sherpa 作为**首选**，本地 sherpa 保留做**离线兜底**（无网/超时）
- **TTS**：官方 `/v1/tools/tts`（stella/tide）→ 作为首选音色，本地 SAPI 兜底
- 唤醒词仍在本地（sherpa 关键词），唤醒后才走云端

---

## 三、必须明确的红线

- ❌ **不做「仿游戏向服务器发数据」**：那是伪造协议包，属于作弊且必被检测（CBC 加密 + 帧序号 + 校验，重放/构造极易识别），封号风险实打实，不是「无风险」。
- ✅ 代替方案：**输入注入**（`SendInput` 键鼠，与真人完全同源，游戏服务端看到的是合法输入流）。这也是「智驾」唯一的实现路径。
- ✅ 读数据只走**官方模组 API**（只读、沙箱内），不读内存、不碰网络包。

---

## 四、落地顺序

1. `DeepSeekApiClient`（对话/视觉/工具/思考/用量/流式）+ `DeepSeekToolsClient`（search/fetch/ocr/asr/tts）+ `DeepSeekFilesClient`
2. `AiToolRegistry` + 读类工具（快照/敌人/图片/小地图）
3. 双会话 `PilotAiSession` / `AssistantAiSession` + 两个聊天窗口 + 插话（mid-conversation system message）
4. 智驾写类工具（油门/舵/开火）+ 安全闸门 + 方向控制完善
5. 语音切官方 ASR/TTS（本地兜底）
6. 导航切换性能、单文件增强插件导入框架
