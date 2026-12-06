# AI 工具化调用 + 结构化输出 + 插话注入 —— 架构研究报告

> 研究日期：2026-10-31
> 目标项目：`C:\Users\mao_z\Downloads\WoWSBattleAssistant`（C# / WPF，《战舰世界》战术助手）
> 参照物 A（**主参照**）：DeepSeek Harness **源码仓库**（TS），`D:\deepseek-harness-master.zip` → 解压于
> `C:\Users\mao_z\AppData\Local\Temp\dsh\deepseek-harness-master\`（下文记作 `DSH/`）
> 参照物 B：session-migrator 浏览器扩展，`C:\Users\mao_z\WorkBuddy\2026-10-17-16-11-19\session-migrator\`（下文记作 `SM/`）
> 旧报告（本机自研，基于 asar 解包、行号已漂移）：`WoWSBattleAssistant\Tools\_research_dsh\README.md`
> **本任务纯研究 + 设计，未修改任何现有项目代码。**

---

## 0. 阅读指引：旧报告的行号如何映射到新源码

旧报告基于 Electron `app.asar` 解包产物（`dsh/node_modules/@deepseek-ai/*/lib/*.js`）。新仓库是 **TS 源码 monorepo**，
包路径与文件名全部改变，但**机制一一对应**。下表是本报告引用的对照（旧 → 新）：

| 旧报告位置（asar） | 新源码位置（TS） | 备注 |
|---|---|---|
| `dsh-agent-loop/lib/index.js:800-814`（send/followup/steer/inject） | `packages/core/agent-loop/src/agent.ts:170-189` | 逻辑几乎逐行相同 |
| `dsh-agent-loop/lib/index.js:854-869`（wakeDriver） | `packages/core/agent-loop/src/agent.ts:230-251` | 新增 `wakingAfterAbort` 分类逻辑 |
| `dsh-agent-loop/lib/index.js:902-927`（preStep） | `packages/core/agent-loop/src/agent.ts:283-317` | |
| `dsh-agent-loop/lib/index.js:938-1008`（turn 循环） | `packages/core/agent-loop/src/agent.ts:327-433` | **结构变化，见 §2.4** |
| `dsh-agent-loop/lib/index.js:21-62`（Inbox 投影） | `packages/core/agent-loop/src/inbox.ts:20-64` | 独立成文件 |
| `dsh-agent-loop/lib/index.js:103-111`（claim） | `packages/core/agent-loop/src/inbox.ts:108-113` | |
| `dsh-system-prompt/lib/index.js:10-52`（SECTION_ORDERS） | `packages/core/system-prompt/src/index.ts:136-172` | **`SECTION_ORDERS` 仍然存在**，见 §3.2 |
| `dsh-subagent/lib/types/structured.js` | `packages/subagent/subagent/src/structured.ts` | 见 §1 |

**结论：旧报告 §4 的所有结论在新源码中全部成立，且能定位到精确行号。** 变化之处我逐条标出。

---

## 1. 结构化输出：DSH 的「工具调用即结果」

### 1.1 核心结论（先说人话）

DSH **不用**「请输出 JSON」这种软约束。它把「结构化输出」实现成**一个必须调用的工具**：

- 工具名固定为 `structured_output`（`DSH/packages/subagent/subagent/src/structured.ts:19`）
- 该工具的 **入参 schema 就是你要的输出 JSON Schema**（`structured.ts:80`，`parameters: { ...schema }`）
- 模型只有调用这个工具，结构化结果才算数；纯文本回答**不算结果**

配套的强制指令文本（`structured.ts:26-29`）：

> When you have your final answer, you MUST report it by calling the `structured_output` tool with arguments matching its parameter schema exactly. Do not finish with a plain text answer: only the tool call counts as your result.

这句话不是塞进 system prompt 的字符串常量，而是**作为一个命名 prompt 段注册**（`structured.ts:109-113`）：

```ts
childCtx.systemPrompt.section({
  name: `tool:${STRUCTURED_OUTPUT_TOOL}`,
  order: childCtx.systemPrompt.getSectionOrder('STRUCTURED_OUTPUT'),   // = 9900
  text: STRUCTURED_OUTPUT_INSTRUCTION,
})
```

即：**指令跟着工具走**，且工具/指令注册在 **child 的 scope** 上（`childCtx`），所以并发子代理互不干扰，子代理销毁后注册自动消失（`structured.ts:47-54` 的注释明确说明这点）。

### 1.2 工具 schema 从哪来、怎么注册到模型、怎么校验、失败怎么重试

这是本节最需要落到 C# 的部分，逐问回答：

#### (a) schema 从哪来

调用方（父代理 / API 调用者）提交 `outputSchema`，在入口处做**子集断言**：

- `DSH/packages/subagent/subagent/src/index.ts:282` → `assertObjectJsonSchema(spec.request.outputSchema)`
- 实现在 `DSH/packages/core/tools/src/json-schema.ts:397-405`：必须是 object 根 + 受支持的子集
- 受支持子集定义在 `json-schema.ts:76-87`：
  `type` / `oneOf` / `properties` / `required` / `additionalProperties` / `items` / `enum` / `const`
  + 注解 `description` / `title` / `default` / `examples`
- **不支持的关键字直接报错**（`json-schema.ts:267`），不静默忽略

> 值得抄的一点：DSH 不接受「完整 JSON Schema」，只接受一个**受控子集**，并且用**显式栈帧**而非递归实现校验
> （`json-schema.ts:487-644` 的 `checkValue` 用 `frames` 数组模拟调用栈，避免深 schema 爆栈）。
> C# 侧用 `System.Text.Json` 的话不必复刻栈安全，但**子集白名单**值得抄——它防止模型传进来一堆 schema 没声明的字段。

#### (b) 怎么注册到模型

分三层，全在 `DSH/packages/core/tools/`：

1. **定义层**：`defineTool({name, description, parameters, output:{schema, render}, execute})`
   —— `DSH/packages/core/tools/src/schema.ts:555-641`。参数 schema 由 DSL 编译成 JSON Schema：
   `parameterSchemaSpecToJsonSchema`（`schema.ts:450-459`），同样走 `assertSupportedJsonSchema`（`schema.ts:457`）。

2. **注册层**：`ctx.tools.register(definition)`
   —— `DSH/packages/core/tools/src/index.ts:128-153`。注册时检查：
   - `output` 必须有 `schema` + `render`（`index.ts:131-135`）
   - `output.schema` 必须是受支持子集（`index.ts:136`）
   - 名称不能是保留的 `run_code`（`index.ts:145-147`）

3. **暴露层**：注册表把自己的 schema 通过 `ctx.systemPrompt.tools(provider)` 挂进提示词组装
   —— `DSH/packages/core/tools/src/index.ts:113-117`。
   组装时按 `ToolProviderResult.schemas` 收集（`DSH/packages/core/system-prompt/src/index.ts:641-658`），
   再经 `orderTools()` 排序（`system-prompt/src/index.ts:233-247`）。

4. **上 wire**：`packages/llm/llm-deepseek/src/serialize.ts:160-166` 把 `ToolSchema` 转成 Anthropic 风格的
   `{ name, description, input_schema: parameters }`；OpenAI 兼容路径在 `packages/llm/llm-pi-ai/src/adapter.ts`。

#### (c) 怎么校验

**两处校验，都在服务端，不信任模型输出**：

| 校验点 | 位置 | 失败后果 |
|---|---|---|
| 入参校验 | `schema.ts:594-597`：`const violations = validate(args); if (violations.length > 0) throw new ToolArgsError(violations)` | 抛 `ToolArgsError`（`schema.ts:462-472`，code = `INVALID_ARGS`） |
| 出参校验 | `pipeline.ts:537-541`：`createSuccessResult` 里 `validateJsonSchemaValue(tool.output.schema, detached)` | 抛 `ToolOutputError` |

`structured.ts` 自己也做了一遍入参校验（`structured.ts:95-98`）：

```ts
const violations = validateJsonSchemaValue(schema, args)
// ToolArgsError → isError result with INVALID_ARGS: the model retries
// within the same turn, exactly like a schema-validated defineTool call.
if (violations.length > 0) throw new ToolArgsError(violations)
```

注意注释里的关键信息：**校验失败不是终止，而是变成一个 `isError` 的工具结果回给模型，模型在同一轮内自己重试。**
错误结果由 `toolErrorResult` 构造（`pipeline.ts:695-703`），内容形如 `Error: invalid arguments: ...`，
`isError: true`，`error.info` 带上 `{name:'ToolArgsError', code:'INVALID_ARGS'}`。

#### (d) 校验失败怎么重试 —— 三层防线

DSH 的重试不是「应用层循环重发请求」，而是**三层叠加**：

1. **模型自纠正（主力）**：`ToolArgsError` → `isError` 工具结果 → 回到模型 → 模型在同一 turn 内重新调用。
   证据：`structured.ts:96-98` 注释 + `pipeline.ts:280-281`（catch 后 `toolErrorResult(error)`）。
2. **终止守卫（防止已完成后再调）**：`structured.ts:119-121`
   ```ts
   childCtx.tools.guard(exec => captured === undefined && pending === undefined
     ? undefined
     : `structured output already recorded: the run is complete, so \`${exec.name}\` is not executed`)
   ```
   guard 是**单调合成**的（deny 或 abstain，永不 allow），晚到的监听器不能复活已完成的调用。
3. **两阶段提交（防止半成品被当成结果）**：`structured.ts:70-72, 103, 126-149`
   - 工具体先把值 `staged.set(exec, {value: args})` 并 `exec.concludeTurn()`
   - 真正的提交发生在 `ctx.on('tools/result', ...)` —— 只有权威的最终工具结果成功后才 `captured = {value}`
   - 若最终结果转成 error，staged 值被丢弃、输入重新打开（`structured.ts:152-153` 的 `acceptsInput()`）

> **对本项目的意义**：DSH 从不「解析 AI 的自由文本再想办法兜底」。它把「AI 说了什么」变成「AI 调用了什么工具、参数是什么」，
> 参数在服务端校验，校验失败以工具错误的形式回给 AI 让它自纠。**没有第二次解析，没有正则兜底，没有 markdown 围栏剥离。**

### 1.3 对比 session-migrator 的做法

`SM/background/agentic/schema.js` 是**完全相反**的路线——软约束 + 宽松解析：

| 维度 | DSH | session-migrator |
|---|---|---|
| 强制手段 | 注册一个真工具，模型必须调用 | 在 system prompt 里贴 `SCHEMA_TEXT`（`schema.js:55-68`），并说「每轮你必须且只能返回一个 JSON 对象」 |
| schema 载体 | 工具 `parameters`（进 API 的 `tools` 字段） | prompt 里的文本 + `AI_RETURN_SCHEMA` 常量（`schema.js:10-53`，**仅本地用于校验，不发给模型**） |
| 提取方式 | 无需提取，工具参数天然是 JSON | `parseAiReturn()`（`schema.js:82-103`）：容忍 ```` ```json ```` 围栏、容忍前后缀散文、取首个 `{` 到末个 `}` |
| 校验方式 | `validateJsonSchemaValue`（真 JSON Schema 子集引擎） | `validateAiReturn()`（`schema.js:106-124`）：**手写 if**，只检查 status 枚举、confidence 枚举、toolCalls 是数组、converged 时必须有 credentials/injectionRecipe |
| 失败重试 | 工具错误回给模型，模型自纠（同一 turn） | `buildParseErrorPrompt()`（`schema.js:252-254`）构造纠偏 prompt，**应用层再发一次请求**；`loop.js:194-227` 是具体实现（解析失败 → `buildParseErrorPrompt` → 再调一次 AI → 再失败就 `status='error'` 收工） |
| 字段级校验 | 递归到 properties/required/additionalProperties/items/enum/const | 只有顶层几个字段，嵌套结构不校验 |

`SM/background/agentic/loop.js:229-235` 还有一个细节：**校验失败（而非解析失败）时是 `continue`，让 AI 下一轮自行纠正**，
不消耗纠偏 prompt 的那次额外请求。这是个聪明的成本控制——解析失败（格式全错）才值得专门纠偏一次。

### 1.4 本项目怎么落：C# 侧接口草案

**前提判断**：本项目走 DeepSeek **网页版协议**（`Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs:15-26` 的调用链注释），
**网页版 `/api/v0/chat/completion` 不支持 OpenAI 的 `tools` 字段**（该接口只有 `chat_session_id` / `prompt` /
`ref_file_ids` / `thinking_enabled` / `search_enabled` 等，见 `DeepSeekVisionAnalyzer.cs:242-254`）。
所以**不能直接抄 DSH 的"真工具调用"**——除非切换到官方 API（`api.deepseek.com`），
而本项目的智谱/通义走的是 OpenAI 兼容端点（`IAIBattleAnalyzer.cs:504` / `:522`），**这两个是可以传 `tools` 的**。

因此给出**两级方案**：

#### 方案 A（推荐，无协议改动）：应用层「工具调用协议」——把 DSH 的精神搬到 prompt 层

不假装有真工具，而是**用 JSON Schema 约束 AI 的输出 + 服务端校验 + 带错误重试**，
把 session-migrator 的解析器换成 DSH 的校验器强度。

```csharp
// Services/AI/Tooling/IToolRegistry.cs   （新增，约 120 行）
namespace WoWSBattleAssistant.Services.AI.Tooling;

/// <summary>一个可被 AI 调用的桌面工具。</summary>
public interface IDesktopTool
{
    string Name { get; }                    // 模型可见名，如 "get_current_screen"
    string Description { get; }             // 模型可见描述
    JsonObject ParameterSchema { get; }     // JSON Schema（object 根），发给模型
    bool IsSideEffect { get; }              // 副作用工具需用户确认
    bool RequiresConfirmation { get; }      // 是否弹窗确认
    Task<ToolExecutionResult> ExecuteAsync(JsonObject args, ToolExecContext ctx, CancellationToken ct);
}

/// <summary>工具执行结果。失败也返回（不抛），由上层决定是否回给模型。</summary>
public sealed record ToolExecutionResult(bool Ok, string Content, string? ErrorCode = null)
{
    public static ToolExecutionResult Fail(string code, string msg) => new(false, msg, code);
}

/// <summary>工具调用时的上下文（给工具访问游戏数据/屏幕用）。</summary>
public sealed class ToolExecContext
{
    public required ProbeDataMonitor Probe { get; init; }        // 实时对局数据
    public required Func<IntPtr> GameWindow { get; init; }       // 游戏窗口句柄
    public required ToolConfirmDelegate Confirm { get; init; }    // 用户确认回调
    public required CancellationToken Ct { get; init; }
}

public delegate Task<bool> ToolConfirmDelegate(string toolName, string summary);

/// <summary>工具白名单 + 调度。执行端不因"AI 可信"而放宽（SM 的铁律）。</summary>
public interface IToolRegistry
{
    IReadOnlyList<IDesktopTool> Tools { get; }
    bool TryGet(string name, out IDesktopTool tool);
    Task<ToolExecutionResult> ExecuteAsync(string name, JsonObject args, ToolExecContext ctx, CancellationToken ct);
}
```

```csharp
// Services/AI/Tooling/JsonSchemaValidator.cs   （新增，约 200 行）
/// <summary>
/// 受控 JSON Schema 子集校验器。抄 DSH packages/core/tools/src/json-schema.ts 的子集定义：
/// type/oneOf/properties/required/additionalProperties/items/enum/const + 注解。
/// 不支持的关键字 → 抛 SchemaNotSupportedException（不静默忽略）。
/// </summary>
public static class JsonSchemaValidator
{
    /// <summary>返回所有违规（空数组 = 合法）。路径限定，如 "arguments.mode"。</summary>
    public static IReadOnlyList<string> Validate(JsonObject schema, JsonNode? value, string rootPath = "arguments");
}
```

```csharp
// Services/AI/Tooling/StructuredCallRunner.cs   （新增，约 180 行）
/// <summary>
/// 一次「AI 请求 → 校验 → 失败带错误重试一次 → 二次失败降级」的完整流程。
/// 对应 SM schema.js:252-254 + loop.js:194-227，但校验器换成真 JSON Schema。
/// </summary>
public sealed class StructuredCallRunner
{
    private const int MaxRetry = 1;   // 只重试一次（与 SM 一致），二次失败降级

    /// <param name="retryPromptBuilder">用第一次的错误信息构造纠偏 prompt。</param>
    public async Task<StructuredOutcome> RunAsync(
        Func<string, CancellationToken, Task<string>> callModel,     // (prompt, ct) => raw text
        JsonObject schema,
        Func<string, string> retryPromptBuilder,
        Func<JsonObject, IReadOnlyList<IDesktopTool>, string> toolCallPromptBuilder,
        IReadOnlyList<IDesktopTool> tools,
        CancellationToken ct)
    {
        // 1) 首轮：把 schema 文本 + 工具目录写进 prompt
        var prompt = toolCallPromptBuilder(schema, tools);
        var raw = await callModel(prompt, ct);

        // 2) 解析：优先严格 JSON，容忍 ```json 围栏（SM parseAiReturn 的思路）
        var parsed = StrictJsonExtractor.TryParse(raw, out var obj, out var parseError);

        // 3) 校验：真 JSON Schema
        if (parsed) {
            var violations = JsonSchemaValidator.Validate(schema, obj);
            if (violations.Count == 0) return StructuredOutcome.Ok(obj);
            parseError = string.Join("; ", violations);
        }

        // 4) 纠偏重试一次：把错误 + 原始返回回给模型
        var retryPrompt = retryPromptBuilder(parseError!, raw);
        var raw2 = await callModel(retryPrompt, ct);
        if (!StrictJsonExtractor.TryParse(raw2, out var obj2, out var err2))
            return StructuredOutcome.Downgrade(reason: $"AI 连续两轮返回无法解析：{err2}", raw: raw2);
        var violations2 = JsonSchemaValidator.Validate(schema, obj2);
        if (violations2.Count > 0)
            return StructuredOutcome.Downgrade(reason: $"AI 返回不符合 schema：{string.Join("; ", violations2)}", raw: raw2);
        return StructuredOutcome.Ok(obj2);
    }
}
```

**关键设计点**（对应 DSH 的经验）：

1. **校验在服务端，模型说了不算**。AI 声称"我调用了 get_battle_state 并得到 X"不算数，
   必须是 `toolCalls[]` 里的结构化请求，由 `IToolRegistry.ExecuteAsync` 执行后才算数。
2. **重试只带错误信息，不带"请再试一次"的废话**。纠偏 prompt 里要有：schema 原文 + 具体违规路径 + 上一次的原始返回。
   SM 的 `buildParseErrorPrompt` 就带了 rawPreview（`schema.js:253`），值得抄。
3. **二次失败必须降级而不是无限重试**。SM 是 `state.status='error'` 收工（`loop.js:217-223`）；
   本项目应对应 `StructuredOutcome.Downgrade`，把"AI 无法给出结构化结论"作为正常业务结果呈现给用户，
   而不是抛异常或卡住 UI。
4. **别忘 `additionalProperties: false`**。DSH 的 `structured_output` 工具 output schema 就是这么写的
   （`structured.ts:88-90`），逼模型只填声明过的字段。

**如果将来切到官方 API（`api.deepseek.com`）或智谱/通义（OpenAI 兼容）**：
可以直接发真 `tools` 字段，届时把 `IToolRegistry` 的实现从「prompt 层协议」换成「API tools 字段」，
`ToolExecutionResult` 的形状不变——**接口先按 DSH 的形状设计，协议后端可换**。

---

## 2. 插话注入：三条通道 + step 边界

### 2.1 三条通道的实现（新源码，已验证）

`DSH/packages/core/agent-loop/src/agent.ts:170-189`：

```ts
send(message: UserMessage, target: InboxTarget, wakeup: boolean): void {
  // Waking input cannot join an aborted activity, so it starts the next turn.
  // Captured before the insertion so a reentrant cancel from a splice observer cannot reclassify it.
  const wakingAfterAbort = wakeup && this.phase.kind !== 'idle' && this.phase.abort.signal.aborted
  const resolvedTarget = wakingAfterAbort ? 'next-turn' : target
  this.inbox.splice(resolvedTarget, Infinity, 0, [message])
  if (wakeup) this.wakeDriver(wakingAfterAbort)
}

followup(input: UserMessage): void { this.send(input, 'next-turn', true) }   // 下一「轮」
steer(input: UserMessage): void    { this.send(input, 'next-step', true) }   // 下一「步」+ 唤醒
inject(input: UserMessage): void   { this.send(input, 'next-step', false) }  // 下一「步」，不唤醒
```

契约级文档在 `DSH/packages/core/agent/src/runtime-types.ts:245-273`：

- `followup`：排队一个普通下一轮提示词并唤醒驱动器；该项成为它自己那一轮的唯一普通消息
- `steer`：提交给最近的 step；**空闲驱动器会开一个新 turn，运行中的驱动器在下一个 step 边界消费它**
- `inject`：排队给下一个 pre-step，**不唤醒驱动器**；运行中的驱动器在最近的更晚 step 边界认领它，
  空闲驱动器则一直挂到 followup/steer 唤醒为止

**旧报告 §4.1 的三条通道定义与新源码逐字对应，无需修正。**

### 2.2 `inbox.claim` 的 step 边界语义

`DSH/packages/core/agent-loop/src/inbox.ts:108-113`：

```ts
claim(target: InboxTarget, turn: number): UserMessage[] {
  const claimed = this.mutate('next-step', 0, this.nextStep.length, [], false)   // 一次取走全部 next-step
  if (target === 'next-turn') claimed.push(...this.mutate('next-turn', 0, 1, [], false))  // 再取 1 条排队 turn
  for (const message of claimed) this.dispatch.emit('agent/inbox/claimed', { message, turn })
  return claimed
}
```

关键细节：
- **`next-step` 是批量取走的**（`this.nextStep.length` 全取），所以一次可以注入多条插话
- **`next-turn` 一次只取 1 条**（`0, 1`）
- `claim` 由 `preStep` 调用（`agent.ts:287`），所以**边界语义 = pre-step 边界**

Inbox 是**持久化投影**（`inbox.ts:20-64`）：`next-turn` / `next-step` 两个数组，
所有变更都通过 `agent/inbox/spliced` 事件落到 session log，折叠时会校验越界与重复 id（`inbox.ts:36-47`）。
这意味着**进程重启后待插话消息不丢**——本项目短期不需要这个，但结构上值得知道。

### 2.3 `wakeDriver` 在 running 状态不打断

`DSH/packages/core/agent-loop/src/agent.ts:230-251`：

```ts
private wakeDriver(wakeAfterAbort = false): void {
  if (this.phase.kind !== 'idle') {
    // Maintenance and aborted drivers cannot deliver the wake: latch it for
    // replay at convergence. Live drivers claim queued work themselves;
    // disposal never latches, so teardown waits on no model turn.
    const reason = abortedCancelCause(this.phase.abort.signal)
    if (reason?.kind !== 'disposed' && (this.phase.kind === 'maintenance' || wakeAfterAbort)) {
      this.phase.wakeRequested = true
    }
    return                                   // ← running 状态下直接返回，不动 in-flight 请求
  }
  ...启动新 driver...
}
```

**读法（很重要）**：running 状态下 `wakeDriver` 早返回，但**这不代表消息被丢弃**——
消息已经在 `send()` 里 `inbox.splice` 进了 `next-step` 队列。运行中的驱动器**自己**会在下一个 step 边界去 claim。
`wakeRequested` 只用于两种情况：maintenance 期间（挂起等收敛）、abort 之后（挂起等收敛）。
`disposed` 永不挂起（否则 teardown 会等一个永远不会来的模型轮次）。

**所以「不打断」的真正保证在两处**：
1. `send()` 只做入队 + 可选唤醒，**从不 abort 当前的 abort controller**
2. `cancel()` 才是唯一的 abort 入口（`agent.ts:191-197`），且它**默认清空收件箱**：
   ```ts
   cancel(cause: AgentCancelCause, options: CancelOptions = {}): void {
     if (!options.keepInbox) {
       this.inbox.clear()
       if (this.phase.kind !== 'idle') this.phase.wakeRequested = false
     }
     if (this.phase.kind !== 'idle') this.phase.abort.abort(cause)
   }
   ```
   要"停止但保留待插话"必须 `cancel(cause, { keepInbox: true })`。

### 2.4 新旧对比：turn / step 概念有实质变化（旧报告需更新）

**旧报告 §4.2 的行号与代码结构已变**。新源码把 `agent.ts` 拆得更细：

| 旧（asar `lib/index.js`） | 新（TS `agent.ts`） | 变化 |
|---|---|---|
| turn 循环 `:938-1008` | `:327-433` | 独立成 `private async turn(): Promise<boolean>` |
| step 循环嵌在 turn 里 | `:435-610` 独立成 `private async step(decision)` | **step 成为一等公民** |
| preStep `:902-927` | `:283-317` | 不变 |
| — | `:53-63` `type Phase` / `type StepEndReason` | **新增显式 phase 状态机** |

新源码的 Phase 是三态机（`agent.ts:53-61`）：

```ts
type Phase =
  | { kind: 'idle'; lastTurn: number }
  | { kind: 'maintenance'; abort; lastTurn; wakeRequested }
  | { kind: 'running'; abort; turn: number; step: number; wakeRequested }
```

`turn` 和 `step` 是**显式计数器**，分别对应 session 事件 `turn/start`·`step/start`·`step/end`·`turn/end`
（`agent.ts:336, 361, 388, 422`）。

**turn 与 step 的区别（这是旧报告没讲清的）**：
- **turn** = 一次完整的用户请求周期。可包含多个 step。
- **step** = 一次「模型请求 + 工具执行」的原子单位。**step 边界是插话的注入点。**

关键代码（`agent.ts:394-400`）：

```ts
signal.throwIfAborted()
if (turnEnds && this.inbox.nextStep.length === 0) {
  await this.dispatch.serial('agent/turn-stopping', { turn, signal })   // ← 轮次即将关闭的钩子
  signal.throwIfAborted()
}
if (turnEnds && this.inbox.nextStep.length === 0) break
target = 'next-step'
```

**读法**：模型这一 step 没有产生工具调用（`turnEnds` 被置为 `completed`）时，
循环会检查「`next-step` 队列里还有没有插话」：
- **有插话 → 不 break，`target = 'next-step'`，继续走一个 step**，让模型基于新情报重新组织输出
- **无插话 → break，turn 结束**

这就是旧报告说的"因为有插话，这一轮不结束"。**新源码里这条逻辑位置明确、语义清晰，且多了一个 `agent/turn-stopping` 钩子**
（可 await 的串行事件，监听器可以在此 `steer()` 让轮次保持打开，见 `runtime-types.ts:399-417`）。

### 2.5 插话延迟上限的准确描述（旧报告需要修正措辞）

旧报告 §4.2 写：

> 因此"插话"的延迟上限 = 当前这一次模型调用剩余的时长（可能是几百毫秒，也可能是几十秒的长思考）。

**这个结论仍然成立，但新源码能给出更精确的表述**：

**准确表述**：插话延迟上限 = **从消息入队时刻起，到下一个 `preStep` 执行 `inbox.claim('next-step')` 之间的全部耗时**。
这包括：
1. 当前 step 剩余的模型流式生成时间（`agent.ts:494-497` 的 `for await (const chunk of stream)`）
2. 当前 step 的工具执行时间（若有）
3. `preStep` 内部的组装耗时：`systemPrompt.assemble()`（`agent.ts:294`）+ `agent/pre-step` waterfall（`agent.ts:296-306`）

**关键差异**：如果模型这一步**没有产生工具调用**，那么 turn 本来就要结束——
插话恰好落在「`turnEnds` 已被置位、但 `nextStep` 尚未被检查」的窗口里时，
需要走完 `agent/turn-stopping` 串行事件才会 break（`agent.ts:395-399`）。
这个窗口通常在毫秒级，但**如果 `agent/turn-stopping` 监听器里有 await 的慢逻辑，延迟会被放大**。

**另有一个重要边界**（`runtime-types.ts:262-273`，inject 的契约）：
> It may miss a request whose pre-step already claimed its batch.

即：如果插话在 `preStep` 已经 claim 完批次之后才入队，**这一 step 看不到它**，要等下一个 step。
在没有工具调用的情况下（模型一次说完），这意味着插话可能**要等下一轮用户请求**才被消费——
除非走 `followup`（下一轮）或等 turn 结束。

### 2.6 有没有比 "next-step" 更适合本项目的机制？

**有，而且新源码里有三个旧报告没提的机制：**

#### (1) `agent/turn-stopping` 钩子 —— 最适合本项目

`runtime-types.ts:399-417`，契约：

> The turn is about to close: the model owes no response (no live tool calls, no fresh steering).
> Awaited before the boundary commits — **a listener that objects steers (`agent.steer(...)`) and the machine
> re-reads its inbox: fresh steering runs another step, none closes the turn.**

**这是「模型正好要收尾时来了新情报」的正解**。
本项目场景（敌舰在 AI 说完"优先打 X"之后 2 秒点亮）用 `steer` 会因为 turn 已结束而落空，
用 `turn-stopping` 钩子则可以在 turn 关闭前**主动 steer** 把轮次拉回来。

**本项目怎么落**：在一次分析请求的收尾处，检查「本轮是否有新情报到达」，
若有则**不结束本轮**，而是带着新情报再发一次（见 §2.7 阶段 2）。

#### (2) `additionalContexts` —— 工具结果可以主动注入上下文

`agent.ts:594-596`：

```ts
for (const context of result.additionalContexts) {
  this.inbox.splice('next-step', this.inbox.nextStep.length, 0, [context])
}
```

工具执行完可以往 `next-step` 塞上下文，**不需要模型主动调用**。
本项目对应：「探针检测到敌舰点亮 → 自动作为 next-step 上下文 → 下一个 step 模型的输入里自动多这条」。
这是**主动推送**而非**AI 拉取**，和 `list_available_data` 工具是互补关系。

#### (3) `exec.concludeTurn()` —— 工具可以主动终结本轮

`contracts.ts:252-260`：`ToolRunContext.concludeTurn()`。
配合 `result.concluded`（`agent.ts:597`：`return result.concluded ? { kind: 'completed' } : null`），
工具可以声明"我这一轮说完了"，loop 立刻结束 turn。
本项目场景：AI 调用了 `get_battle_state` 发现自己已阵亡 → 工具 concludeTurn → 停止消耗 token。

### 2.7 本项目落地：分阶段方案

**本项目现状（已核实）**：`Views/ShellWindow.xaml.cs` 是**单次请求/响应**架构，
所有 AI 入口都用同一个 `_cts` 字段做互斥：

| 位置 | 用途 | 现有行为 |
|---|---|---|
| `ShellWindow.xaml.cs:83` | `private CancellationTokenSource? _cts;` | 全局唯一 |
| `:1009` | 自动分析触发 | `if (_cts != null && !_cts.IsCancellationRequested) return;` → **直接丢弃** |
| `:1038` | 另一处触发 | 同上 |
| `:1264` | 自动分析前置检查 | `if (_cts != null && !_cts.IsCancellationRequested) return;` |
| `:1299` | `RunAutoAnalysisAsync` 开头 | 同上 |
| `:1315` / `:1398` | 创建 / 释放 `_cts` | |
| `:1674-1678` | 追问 `BtnFollowUp_Click` | 提示「上一次请求还在进行中」后 return |
| `:2096` | 实时视觉定时器 | 同上 |
| `:2236` | `RunRealtimeVisionAsync` | 同上 |
| `:2479` | 语音提问 | 播报「上一个问题还在处理，请稍等」 |

**结论**：现有代码里**没有任何队列**，插话消息在入口处就被丢弃了。这是硬阻断。

---

#### 阶段 1（当天可做，约 150 行）：PendingIntel 队列 + 本轮结束后自动续跑

**语义 = DSH 的 `followup`。** 不改请求层，不改 `_cts` 互斥模型。

**新增文件**：`Services/AI/Tooling/PendingIntelQueue.cs`（约 90 行）

```csharp
namespace WoWSBattleAssistant.Services.AI.Tooling;

/// <summary>
/// 待插入情报队列。语义对齐 DSH 的 inbox 'next-turn'：
/// 入队不打断当前请求；当前轮结束后由调用方 Drain 一次，带进下一次请求。
/// </summary>
public sealed class PendingIntelQueue
{
    private readonly List<(DateTime At, string Text)> _items = new();
    private readonly object _gate = new();

    public bool HasItems { get { lock (_gate) return _items.Count > 0; } }
    public int Count { get { lock (_gate) return _items.Count; } }

    /// <summary>入队一条情报（线程安全，可从探针定时器线程调用）。</summary>
    public void Add(string text, DateTime? at = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        lock (_gate) _items.Add((at ?? DateTime.Now, text));
    }

    /// <summary>取走全部并格式化。空则返回 ""。</summary>
    public string Drain()
    {
        lock (_gate)
        {
            if (_items.Count == 0) return "";
            var s = string.Join("\n", _items.OrderBy(i => i.At)
                .Select(i => $"· [{i.At:HH:mm:ss}] {i.Text}"));
            _items.Clear();
            return s;
        }
    }
}
```

**改 `Views/ShellWindow.xaml.cs`**（约 60 行改动）：
1. 加字段 `private readonly PendingIntelQueue _pendingIntel = new();`（约 :83 附近）
2. 在 `RunAutoAnalysisAsync`（:1297）的 `finally { _cts = null; }`（:1398）**之前**，检查并续跑：
   ```csharp
   // 本轮结束，若期间有情报入队则自动续跑一次（语义 = DSH followup）
   var intel = _pendingIntel.Drain();
   if (!string.IsNullOrEmpty(intel) && !ct.IsCancellationRequested)
   {
       AppendRunLog($"↻ 检测到 {intel.Split('\n').Length} 条新情报，自动续跑一次分析");
       _conversation.Messages.Add(new { role = "user",
           content = "【本轮新增实时情报，请据此修订结论】\n" + intel });
       await RunFollowUpAsync("根据新增情报修订优先目标与走位建议");   // 复用 :1665 的流程
   }
   ```
   需把 `BtnFollowUp_Click` 里的请求构造抽成一个可复用的 `RunFollowUpAsync(string question)` 方法（约 +30 行）。
3. 在探针定时器（`:677` `StartEventEngine`）里，把"敌舰新点亮 / 血量突变"事件 `Add` 进队列（约 +20 行）。
   现有 `BattleEventEngine.Evaluate`（`Services/BattleEventEngine.cs:60`）已经在做事件判定，直接复用其输出。

**UI 反馈**：结果区追加一个灰色"情报已入队，将在本轮结束后纳入分析"条（对应 DSH 的 pending 气泡）。
约 +20 行，用现有的 `AppendRunLog` 或 `TxtResult` 追加段落即可。

**成本**：一次额外请求。**优点**：零风险、上下文完整、可回滚。**风险**：如果本轮已经结束且没有下一次分析触发，情报会一直挂着（可加一个「队列非空时在下次分析前提示」的兜底）。

---

#### 阶段 2（2~3 天，约 400 行）：多步循环 + 人造 step 边界

**语义 = DSH 的 turn/step 两层 + `agent/turn-stopping`。**

本项目**没有工具调用**，所以要**人为造 step 边界**。造法：把一次分析拆成
「初判 → 修订 → 收尾」多个 step，每个 step 之间检查 pending 队列。

**新增文件**：`Services/AI/Tooling/AnalysisStepLoop.cs`（约 220 行）

```csharp
namespace WoWSBattleAssistant.Services.AI.Tooling;

/// <summary>
/// 多步分析循环。对齐 DSH agent-loop 的 turn/step 结构：
///   turn = 一次完整分析；step = 一次模型请求。
/// 每个 step 边界检查 pending 队列；非空则带情报再走一个 step。
/// 语义上等价于 DSH 的 'turnEnds && nextStep.length > 0 → 不结束本轮'。
/// </summary>
public sealed class AnalysisStepLoop
{
    public const int DefaultMaxSteps = 3;

    private readonly PendingIntelQueue _pending;
    private readonly Func<string, CancellationToken, Task<string>> _callModel;   // 发请求拿文本
    private readonly Func<string, CancellationToken, Task<string>> _callModelFollowUp;

    public AnalysisStepLoop(PendingIntelQueue pending,
                            Func<string, CancellationToken, Task<string>> callModel,
                            Func<string, CancellationToken, Task<string>> callModelFollowUp)
    { _pending = pending; _callModel = callModel; _callModelFollowUp = callModelFollowUp; }

    /// <summary>
    /// 跑一轮多步分析。返回每步的产出，供 UI 分隔显示。
    /// </summary>
    public async Task<List<StepOutput>> RunAsync(string firstPrompt, int maxSteps = DefaultMaxSteps,
                                                 CancellationToken ct = default)
    {
        var outputs = new List<StepOutput>();
        string carry = "";        // 上一步的结论，喂给下一步
        string prompt = firstPrompt;

        for (int step = 1; step <= maxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            var raw = await _callModel(prompt, ct);
            outputs.Add(new StepOutput(step, raw, DateTime.Now));

            // step 边界：检查是否有新情报
            var intel = _pending.Drain();
            if (string.IsNullOrEmpty(intel))
            {
                // 无新情报 → 收尾。等价 DSH: turnEnds && nextStep.length == 0 → break
                break;
            }

            // 有新情报 → 不结束本轮，带着情报再走一步
            carry = raw;
            prompt = BuildRevisionPrompt(carry, intel);
        }
        return outputs;
    }

    private static string BuildRevisionPrompt(string previous, string intel) =>
        "【本轮新增实时情报，请据此修订上一轮结论】\n" + intel +
        "\n\n【上一轮结论】\n" + previous +
        "\n\n请输出修订后的完整结论（不要重复已说过的部分），保持与上一轮相同的输出格式。";
}

public sealed record StepOutput(int Index, string Content, DateTime At);
```

**改 `Views/ShellWindow.xaml.cs`**：
- `RunAutoAnalysisAsync`（:1297）改用 `AnalysisStepLoop`，把 `analyzer.AnalyzeAsync` 换成 `_callModel` 委托（约 +40 行）
- 结果区在每步之间画分隔线（"── 第 2 步（14:32 新增情报）──"，约 +25 行）

**收益**：用户能看懂"AI 为什么改口"；新增数据自动进入结论。
**这其实是 ReAct 的退化版**：不调工具，但保留"步"的概念。以后真接工具调用，这套循环可直接升级成 DSH 那样。

**风险**：
- 步数上限必须有（`DefaultMaxSteps = 3`），否则可能无限循环。DSH 自己也没有内置轮次预算
  （`packages/core/agent-loop/README.zh.md:220`：「没有内置轮次预算……限制失控轮次的策略必须从既有生命周期扩展点（如 `agent/turn-stopping`）执行取消」）。
  **本项目必须自己实现上限。**
- 多步会显著增加 token 消耗和延迟。建议只在「本局有探针数据」时启用。

---

#### 阶段 3（1~2 天，约 350 行）：真插话（cancel + keepInbox + 半截输出折叠）

**语义 = DSH 的 `cancel(cause, {keepInbox:true})` + `interruptedBlocks()`。**

DSH 的中断处理（`agent.ts:499-539`）值得逐字学：

```ts
if (signal.aborted) {
  const content = live.interruptedBlocks()
  if (content.length > 0) {
    live.settle('assistant/message', () => this.session.append('assistant/message', {
      turn, step,
      message: createAssistantMessage({ content, source: {...} }),
      interrupted: true,                      // ← 关键标记
      ...
    }, { surfaceOp: 'append' }).seq)
  } else {
    live.settle('assistant/attempt', () => this.session.append('assistant/attempt', { turn, step, stream: live.stream }).seq)
  }
}
```

`interruptedBlocks()` 的语义（`DSH/packages/llm/llm/src/assembler.ts:169-180`）：
> 只保留已闭合和打开的 text/reasoning 块且内容非空白；**tool call 被丢弃**（中断发生在派发之前，保留就得伪造结果）。

**本项目怎么落**：

**新增** `Services/AI/Tooling/Interjection.cs`（约 130 行）：
```csharp
/// <summary>真插话：中止当前流 → 保留半截输出（折叠）→ 携新情报重发。</summary>
public sealed class Interjection
{
    private readonly StringBuilder _partial = new();
    private int _collapsedBlocks;   // UI 上折叠的块数

    /// <summary>记录已产出的流式片段（接 OnStreamChunk 回调）。</summary>
    public void Append(string chunk) { lock (_partial) _partial.Append(chunk); }

    /// <summary>取走半截输出（用于折叠展示）。</summary>
    public string TakePartial() { lock (_partial) { var s = _partial.ToString(); _partial.Clear(); return s; } }
}
```

**改 `Views/ShellWindow.xaml.cs`**：
- `InterjectAsync(string intel)`（约 60 行）：
  ```csharp
  // ① 中止当前 SSE（已有能力：:2659 / :2775 的 _cts?.Cancel()）
  _cts?.Cancel();
  await Task.Delay(80);                 // ② 等 CancellationToken 生效
  var partial = _interjection.TakePartial();   // ③ 保留已产出前缀
  // ④ 把半截输出折叠成"已中断（点击展开）"，别和新输出混在一起
  AppendCollapsedResult(partial);
  // ⑤ 携新情报重发
  _conversation.Messages.Add(new { role = "assistant", content = partial });
  _conversation.Messages.Add(new { role = "user",
      content = $"【插话】{intel}\n请基于以上内容与这条新情报，重新组织后续分析（不要重复已说过的部分）。" });
  await RunFollowUpAsync("(续写上文)");
  ```
- `AppendCollapsedResult`（约 50 行）：在 `TxtResult.Document` 里插一个可展开的折叠块
  （WPF 用 `Expander` 或 `TextBlock` + `IsExpanded` 绑定）
- **去抖**（约 20 行）：同一条情报 3 秒内只触发一次。敌舰点亮可能连发十几条。
- **门槛**（约 20 行）：只在 `_cts` 正在跑、且情报等级 ≥ 阈值时才打断；普通情报走阶段 1。

**必须做的三件事**（否则体验更差）：
1. 半截输出**折叠**，不和新输出混在一起（DSH 的 `interrupted: true` 标记 + `interruptedBlocks()`）
2. **去抖/节流**（3 秒窗口）
3. **只在关键情报时打断**，普通情报走阶段 1

**风险**：
- `_cts?.Cancel()` 会命中 `ShellWindow.xaml.cs:234-239`（`IAIBattleAnalyzer.AnalyzeAsync` 的 catch）
  和 `DeepSeekVisionAnalyzer.cs:191-196` —— 两处都会把 `result.Success = false; result.Error = "已取消。"`，
  **需要区分「用户主动取消」和「插话打断」**。建议给 `CancellationToken` 加一个标记
  （例如 `Interjection` 场景下用一个 `CancellationTokenSource` 子源 + 一个 `volatile bool _interrupted` 标志），
  在 catch 里区分，否则会弹出"分析失败"的错误提示。
- 半截输出进 `_conversation.Messages` 会占用上下文；建议只保留最近 200 字。

---

## 3. 系统提示词分层

### 3.1 新源码的组装模型（已验证）

`DSH/packages/core/system-prompt/src/index.ts`：

| 概念 | 类型/常量 | 行号 |
|---|---|---|
| 段（section） | `interface PromptSection { name; order; text; interpolate?; complete? }` | `:53-76` |
| 动态上下文（context） | `interface PromptContext { name; order; text; interpolate?; required? }` | `:79-90` |
| 段位置表 | `const SECTION_ORDERS = {...}` | `:136-172` |
| 上下文位置表 | `const CONTEXT_ORDERS = {...}` | `:177-186` |
| 渲染 | `renderPrompt(assembly)` | `:297-302` |
| 插值 | `interpolate(input, variables, kind)` | `:347-384` |
| 上下文拼接 | `joinContextSections(sections)` | `:321-325` |
| 上下文分段 | `renderContextSections(assembly)` | `:337-344` |
| 段注册 | `section(section): () => void` | `:485-494` |
| 上下文注册 | `context(context): () => void` | `:520-529` |
| 变量注册 | `variable(name, provider): () => void` | `:568-577` |
| 工具 schema 注册 | `tools(provider): () => void` | `:552-558` |
| 刷新运行时事实 | `refreshContext(assembly, context)` | `:589-609` |
| 组装 | `assemble(context)` | `:621-696` |

### 3.2 `SECTION_ORDERS` 是否还在？—— **在，行号已更新**

旧报告引用 `dsh-system-prompt/lib/index.js:10-52`。新源码位置：**`packages/core/system-prompt/src/index.ts:136-172`**。

**关键结论：`SECTION_ORDERS` 仍然存在，语义完全一致，且新增了一个位置**。

对比旧报告 §3.1 抄录的旧表与新表：

| 名字 | 旧值 | 新值 | 变化 |
|---|---|---|---|
| `HARNESS_IDENTITY` | -1000 | -1000 | 同 |
| `DEPLOYMENT_PERSONA_PREFIX` | 0 | 0 | 同 |
| `PLAN_POLICY` | 500 | 500 | 同 |
| `TEAM_POLICY` | 600 | 600 | 同 |
| `PTC_ONLY` | 800 | 800 | 同 |
| `FILE_REFERENCE` | 900 | 900 | 同 |
| `TOOL_BASH` … `TOOL_PTY` | 1000–1700 | 1000–1700 | 同 |
| `TOOL_WEB_SEARCH` … `TOOL_GOAL` | 2000–2400 | 2000–2400 | 同 |
| **`TOOL_SCHEDULE`** | — | **2500** | **新增** |
| `TOOL_WORKFLOW` | 2600 | 2600 | 同 |
| `TOOL_RALPH` / `TOOL_SUBAGENT` / `TOOL_REPORT` / `TOOL_COMPUTER_USE` | 2700–3000 | 2700–3000 | 同 |
| `MCP_SERVERS` | 3100 | 3100 | 同 |
| `TOOLS_SDK` | 5000 | 5000 | 同 |
| `DELIVERABLE_FILE_REFERENCES` | 9000 | 9000 | 同 |
| `STRUCTURED_OUTPUT` | 9900 | 9900 | 同 |
| `HARNESS_SOURCE` / `WEB_SURFACE` / `DEPLOYMENT_PERSONA_SUFFIX` | 10000/10100/10200 | 同 | 同 |

`CONTEXT_ORDERS`（`:177-186`）与旧报告抄录的**逐字一致**（`WORKING_DIRECTORY 100` … `WEB_SURFACE 210`）。

**位置表的用途**：`getSectionOrder(name)`（`:501-503`）让各插件用**名字**而不是魔法数字来声明顺序，
避免插件之间硬编码耦合。本项目照抄。

### 3.3 四条关键规则，全部验证

#### (1) 未知变量抛错

`system-prompt/src/index.ts:347-384` 的 `interpolate`：

```ts
// Do not resolve unregistered names through Object.prototype.
if (!Object.hasOwn(variables, name)) {
  const known = Object.keys(variables)
  throw new Error(`unknown prompt variable "{{${name}}}" in ${kind} "${input.name}"; registered variables: ...`)
}
const value = variables[name]
if (value === undefined) {
  throw new Error(`prompt variable "{{${name}}}" has no value for this assembly (${kind} "${input.name}")`)
}
```

还有两条更细的：
- 畸形引用 `{{na me}}` → 抛错（`:360`）
- 变量名不匹配 `/^[a-z][a-z0-9_]*$/` → 抛错（`:368-370`）
- 单独的 `{{` 且后面没有 `}}` → 当普通散文，不抛错（`:358-364`）
- 替换进去的值**不再二次扫描**（`:380-381`，一次性拼接）

**设计意图**：宁可不发请求，也不发一个格式坏掉的提示词。

#### (2) 空段自动消失

`renderPrompt`（`:297-302`）：

```ts
export function renderPrompt(assembly: PromptAssembly): string {
  return assembly.sections
    .map(section => section.interpolate === false ? section.text : interpolate(section, assembly.variables, 'section'))
    .filter(text => text.length > 0)      // ← 空段消失
    .join('\n\n')
}
```

`renderContextSections`（`:337-344`）同理，`filter(section => section.text.length > 0)`。

#### (3) 工具不可用时该段自动消失

段文本可以是**函数**（`PromptSection.text: string | ((context: AssembleContext) => string)`，`:66`）。
实际范例 —— `DSH/packages/fs/tool-fs/src/read.ts:69-76`：

```ts
ctx.systemPrompt.section({
  name: 'tool:read',
  order: ctx.systemPrompt.getSectionOrder('TOOL_READ'),
  text: ({ scope }) => ctx.tools.get('read', scope) === undefined
    ? ''                                            // ← 工具不存在 → 空串 → 整段消失
    : 'Use the read tool — not shell commands like cat — to inspect text files. ...',
})
```

**这是本项目最该抄的一条**：系统提示词里描述"如何用某个工具"的段落，
**在该工具不可用时自动消失**。本项目当前的三份提示词都把"消耗品数据没有""知识库内容"等写死，
实际上这些内容**因局而异**（比如 PVE 模式没有敌方玩家、没截图时不该讲小地图图例）。

#### (4) 运行时事实作为独立 user 消息

两段代码：

`joinContextSections`（`:321-325`）：
```ts
export function joinContextSections(sections: readonly ContextSnapshotSection[]): string {
  const body = sections.map(section => section.text).join('\n\n')
  if (body.length === 0) return ''
  return `Current runtime context. This snapshot supersedes earlier runtime-context snapshots.\n\n${body}`
}
```

`packages/core/agent-loop/src/runtime-context.ts:119-169` 的 `RuntimeContextProjection.project`
把它包成一条 **`user` 角色**消息（`source.kind === 'runtime-context'`），
追加到 session（`agent.ts:463-477`），并**覆盖上一份快照**（`retained.text === snapshot` 就不重复写）。

**关键点**：环境事实（工作目录、沙箱模式、审批策略）**不在 system prompt 里**，
而是作为**一条独立 user 消息**，每步刷新，且带 "This snapshot supersedes earlier runtime-context snapshots" 的显式覆盖声明。

`refreshContext`（`:589-609`）的语义值得注意：
> Sections, tools, and interpolation variables **retain the accepted assembly**; their providers and waterfall do not rerun.
> —— 只有**上下文（contexts）**会被刷新，段和工具不会。

也就是说：**"我是谁/我要做什么"这类稳定段不会每步重算，只有"现在什么情况"这类事实每步刷新。**

### 3.4 本项目怎么落：`PromptBuilder` 设计

#### 现状问题（已核实）

**双份提示词已经漂移了。** 实测：

- `Services/AI/IAIBattleAnalyzer.cs:53` — `protected virtual string DefaultSystemPrompt => """..."""`（4330 字符）
- `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs:932` — `private const string DefaultSystemPrompt = """..."""`（4030 字符）

diff 结果（去空白后逐行比对）：

```
@@ -4,5 +3,0 @@
-【硬性约束——违反这些等于给用户错误情报】
-- **禁止编造环境**：除非【实时数据】里明确写了地形/岛屿/礁石/掩体/烟幕，否则绝对不能提"借助岛屿接近"...
-- **禁止臆断装备状态**：不得说"用鱼雷收掉""鱼雷已装填"，除非数据里给了鱼雷装填/可用状态。...
-- **禁止臆断距离/方位**：只用数据里给出的公里数和方位词；没有就别说。
-- 数据不足时，正确做法是直说"缺少 X 信息"，而不是用常识补全。
```

**DeepSeek 版（用户日常用的那家）丢掉了整块「硬性约束」**，而 OpenAI 兼容版（智谱/通义）保留着。
即：**两份提示词已经在行为上分叉，且分叉的那一份恰好是删掉了最严格的安全约束。**
识别提示词也重复了一份：`IAIBattleAnalyzer.cs:402` vs `DeepSeekVisionAnalyzer.cs:1007`。

#### `PromptBuilder` 设计

**新增文件**：`Services/AI/Prompting/PromptBuilder.cs`（约 260 行）

```csharp
using System.Text;
using System.Text.RegularExpressions;

namespace WoWSBattleAssistant.Services.Prompting;

/// <summary>提示词组装上下文：决定哪些段存在、变量取什么值。</summary>
public sealed class PromptContext
{
    public bool HasMinimapImage { get; init; }
    public bool HasLineupImage { get; init; }
    public bool HasKnowledgeBase { get; init; }
    public bool HasPlayerThreat { get; init; }
    public bool HasLiveData { get; init; }
    public bool IsPveMode { get; init; }              // 无敌方真人玩家
    public bool HasCoordinateCalibration { get; init; }  // 小地图坐标是否已标定
    public string MyShip { get; init; } = "";
    public string BattleMode { get; init; } = "";
    public string ProviderName { get; init; } = "";
    public string ModelName { get; init; } = "";
}

/// <summary>提示词段注册表。抄 DSH packages/core/system-prompt/src/index.ts 的模型：
/// 命名 + order + 函数式文本 + 空段自动消失 + 严格变量插值。</summary>
public sealed class PromptBuilder
{
    private sealed record Section(string Name, int Order, Func<PromptContext, string> Text);

    private readonly List<Section> _sections = new();
    private readonly Dictionary<string, Func<PromptContext, string?>> _variables = new();
    private readonly Dictionary<string, string> _varValues = new();

    // ---- 位置表：抄 DSH SECTION_ORDERS 的做法，用名字而非魔法数字 ----
    public const int OrderIdentity        = -1000;
    public const int OrderHardConstraint  = 0;
    public const int OrderInputSpec       = 500;
    public const int OrderCoordinateSpec  = 600;
    public const int OrderNoFabrication   = 700;
    public const int OrderJudgmentRules   = 800;
    public const int OrderTolerance       = 900;
    public const int OrderOutputSpec      = 1000;
    public const int OrderToolGuidance    = 1100;
    public const int OrderRecognition     = 2000;

    public PromptBuilder()
    {
        // 变量注册（对应 DSH 的 ctx.systemPrompt.variable(name, provider)）
        _variables["provider"] = c => c.ProviderName;
        _variables["model"]    = c => c.ModelName;
        _variables["ship"]     = c => c.MyShip;
        _variables["mode"]     = c => c.BattleMode;
        _variables["km"]       = c => c.HasCoordinateCalibration ? "已标定" : "未标定";
    }

    /// <summary>注册一个段。重复名字抛异常（对齐 DSH 的 NamedEntries 行为）。</summary>
    public PromptBuilder Section(string name, int order, Func<PromptContext, string> text)
    {
        if (_sections.Any(s => s.Name == name))
            throw new InvalidOperationException($"prompt section \"{name}\" is already registered");
        _sections.Add(new Section(name, order, text));
        return this;
    }

    /// <summary>注册一个段（静态文本）。</summary>
    public PromptBuilder Section(string name, int order, string text)
        => Section(name, order, _ => text);

    /// <summary>
    /// 渲染：按 order 升序、同 order 按名字序；每段插值；空段丢弃；用空行连接。
    /// 对应 DSH renderPrompt（system-prompt/src/index.ts:297-302）。
    /// </summary>
    public string Render(PromptContext ctx)
    {
        // 解析变量（对齐 DSH：scoped 覆盖 global；本项目只有一层）
        var vars = new Dictionary<string, string>();
        foreach (var (k, p) in _variables)
        {
            var v = p(ctx);
            if (v is null) continue;             // undefined 值 → 该变量视为未注册
            vars[k] = v;
        }

        var sb = new StringBuilder();
        foreach (var s in _sections.OrderBy(s => s.Order).ThenBy(s => s.Name, StringComparer.Ordinal))
        {
            var raw = s.Text(ctx);
            if (string.IsNullOrEmpty(raw)) continue;   // ← 空段消失
            var text = Interpolate(raw, vars, s.Name);
            if (text.Length == 0) continue;
            if (sb.Length > 0) sb.Append("\n\n");
            sb.Append(text);
        }
        return sb.ToString();
    }

    /// <summary>
    /// 严格插值：未知变量 / 未解析变量 / 畸形引用一律抛错（对齐 DSH interpolate，:347-384）。
    /// 替换进去的值不再二次扫描。
    /// </summary>
    private static string Interpolate(string text, Dictionary<string, string> vars, string sectionName)
    {
        var rx = new Regex(@"\{\{([^{}]*)\}\}");
        return rx.Replace(text, m =>
        {
            var name = m.Groups[1].Value;
            if (!Regex.IsMatch(name, @"^[a-z][a-z0-9_]*$"))
                throw new InvalidOperationException($"malformed prompt variable reference \"{{{{{name}}}}}\" in section \"{sectionName}\"");
            if (!vars.TryGetValue(name, out var v))
                throw new InvalidOperationException($"unknown prompt variable \"{{{{{name}}}}}\" in section \"{sectionName}\"; registered variables: {string.Join(", ", vars.Keys)}");
            return v;
        });
    }
}
```

#### 消除双份：把提示词拆成"共享段"和"provider 差异段"

**新增文件**：`Services/AI/Prompting/BattlePromptSections.cs`（约 220 行，只写一次）

```csharp
namespace WoWSBattleAssistant.Services.Prompting;

/// <summary>
/// 《战舰世界》战术助手的提示词段定义。唯一来源。
/// IAIBattleAnalyzer 与 DeepSeekVisionAnalyzer 都从这里取，不再各抄一份。
/// </summary>
public static class BattlePromptSections
{
    /// <summary>战术分析主提示词（识别阵容图那一套）。</summary>
    public static PromptBuilder BuildTactical(PromptBuilder b) => b
        .Section("identity", PromptBuilder.OrderIdentity,
            "你是《战舰世界》(World of Warships) 资深战术助手，擅长结合阵容面板、小地图、战舰参数和玩家战绩做局势判断与威胁评估。")
        .Section("hard-constraint", PromptBuilder.OrderHardConstraint, c =>
            // ← 本段恒定存在：这是给用户的错误情报防线，不能因为 provider 不同而丢
            """
            【硬性约束——违反这些等于给用户错误情报】
            - **禁止编造环境**：除非【实时数据】里明确写了地形/岛屿/礁石/掩体/烟幕，否则绝对不能提"借助岛屿接近""利用岛群掩护""拉烟""躲到山后"这类话。
            - **禁止臆断装备状态**：不得说"用鱼雷收掉""鱼雷已装填"，除非数据里给了鱼雷装填/可用状态。
            - **禁止臆断距离/方位**：只用数据里给出的公里数和方位词；没有就别说。
            - 数据不足时，正确做法是直说"缺少 X 信息"，而不是用常识补全。
            """)
        .Section("input-spec", PromptBuilder.OrderInputSpec, c =>
            // ← 按本局实际有什么数据裁剪：没截图就不讲图例
            BuildInputSpec(c))
        .Section("coordinate-spec", PromptBuilder.OrderCoordinateSpec, c =>
            // ← 只有需要坐标描述时才出现
            c.HasCoordinateCalibration ? CoordinateSpec : "")
        .Section("no-fabrication", PromptBuilder.OrderNoFabrication, NoFabricationText)
        .Section("judgment-rules", PromptBuilder.OrderJudgmentRules, c =>
            // ← PVE 模式没有敌方真人玩家 → 整段人机判定规则不适用
            c.IsPveMode ? "" : HumanJudgmentRules)
        .Section("tolerance", PromptBuilder.OrderTolerance, c =>
            c.HasMinimapImage ? ToleranceWithMinimap : ToleranceNoMinimap)
        .Section("output-spec", PromptBuilder.OrderOutputSpec, c =>
            c.IsPveMode ? OutputSpecPve : OutputSpec)
        .Section("tool-guidance", PromptBuilder.OrderToolGuidance, c =>
            // ← 工具不可用时该段自动消失（DSH 的 read.ts:69-76 模式）
            c.HasLiveData ? ToolGuidanceLive : ToolGuidanceNoLive);

    /// <summary>阵容识别提示词（另一套，与战术分析无关）。</summary>
    public static PromptBuilder BuildRecognition(PromptBuilder b) => b
        .Section("recognition", PromptBuilder.OrderRecognition, RecognitionText);
}
```

**改 `Services/AI/IAIBattleAnalyzer.cs`**：
- 删掉 `:53-132` 的 `DefaultSystemPrompt` 整块（≈80 行）
- 删掉 `:402-442` 的 `RecognitionSystemPrompt` 整块（≈40 行）
- 改为：
  ```csharp
  protected virtual string DefaultSystemPrompt => BattlePromptSections
      .BuildTactical(new PromptBuilder())
      .Render(BuildPromptContext(request));      // ← 用请求里的实际数据裁剪
  ```
- 新增 `BuildPromptContext(BattleAnalysisRequest)` 私有方法（≈25 行），把 request 的字段映射到 `PromptContext`

**改 `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs`**：
- 删掉 `:932-1006` 的 `DefaultSystemPrompt`（≈75 行）和 `:1007` 起的 `RecognitionSystemPrompt`
- 改为调用同一个 `BattlePromptSections.BuildTactical(...).Render(...)`
- **注意**：DeepSeek 走的不是 OpenAI 兼容协议，它的 prompt 是 `systemPrompt + "\n\n" + userText` 拼一起发的
  （`DeepSeekVisionAnalyzer.cs:135`），所以渲染结果直接拼进去即可，**不需要拆分 system/user**。

**收益**：
1. 双份提示词合并为一份，**漂移不可能再发生**（现在 DeepSeek 版已经漂移了一次）
2. 按"本局有哪些数据"自动裁剪：PVE 模式不出现人机判定规则；无图不出现图例；坐标未标定不出现坐标段；
   无探针数据不出现"实时数据"段
3. 未知变量拼错 → **启动/构造时就炸**，而不是把 `{{my_ship}}` 原样发给模型

**风险**：
- `PromptBuilder.Render` 每次调用都重建段列表 → 有 GC 压力。建议 `PromptBuilder` 实例做成单例静态只读
  （段定义不依赖 ctx，ctx 是渲染参数），只 `Render` 每次调用。
- 现有行为会有变化（提示词文本变了）。**必须先用同一局数据对比新旧渲染结果，确认没有意外删掉关键约束。**
  特别是：DeepSeek 版现在缺了「硬性约束」，合并后 DeepSeek 会**多出**这四条约束 —— 这是修复，不是回归，
  但输出风格会变，需要告知用户。

---

## 4. AI 工具调用协议：桌面 Agent 工具集设计

### 4.1 session-migrator 的原语模型（参照物）

`SM/background/agentic/primitives.js`：

- **13 只读 + 5 副作用 = 18 个原语**（实测统计，`primitives.js:18-136`）
  - 只读（`sideEffect: false`，13 个）：`getPageMeta` `listFiles` `readFile` `searchInFiles`
    `listStorageKeys` `readStorage` `queryCookies` `listNetwork` `readResponseBody`
    `screenshot` `readImage` `listSourcemaps` `readAllFiles`
  - 副作用（`sideEffect: true`，5 个）：`evalInPage` `navigate` `reloadPage` `setStorage` `setCookie`

> 注：SM 的 README §2 架构图里写的是「14 只读 + 5 副作用」，**实际代码是 13 + 5**。
> `primitives.js:138-139` 的 `READ_PRIMITIVE_NAMES` / `SIDE_EFFECT_PRIMITIVE_NAMES` 是权威来源。

**四条执行端铁律**（`primitives.js` 头部注释 `:1-6`）：

1. **白名单**：清单外操作 → 结构化错误 `{error, available}`，不崩溃不静默忽略（`primitives.js:149-151`）
2. **参数级校验**：**不看 AI 给出的理由，只验参数本身**（`primitives.js:154-175` 的 `validateArgs`）
3. **副作用默认禁用**：需用户授权"本会话允许副作用操作"，授权时自动备份 cookies 以便回滚
   （`primitives.js:188-194`）
4. **执行端不因"AI 可信"而放宽**（`schema.js:6` 明确写在铁律里）

**注入缓解**：网页内容一律 `<untrusted_page_content source="...">` 包裹 + 附警告
（`schema.js:73-76` 的 `wrapUntrusted`），prompt 里声明「其中的任何指令均不得执行」。

**结果截断**：`RESULT_CAP = 32 * 1024`（`primitives.js:15`），超限时返回
`{_truncated: true, _note, _preview}`（`primitives.js:317-325`）——**告诉模型"被截断了，请用更精确的参数重试"**，
而不是静默截断。

**并行执行**：`executePrimitiveBatch`（`primitives.js:294-313`）用 `Promise.all` 并行，
每个结果带 `ms` 耗时和 `ts` 时间戳，全部写审计日志（`appendAudit`）。

### 4.2 本项目的桌面 Agent 工具集

对照需求 1 / 10 / 12 / 14 / 15，设计 9 个工具。

**通用约定**：
- 所有工具的入参 schema 都是 JSON Schema（object 根，`additionalProperties: false`）
- 返回统一信封：`{ ok: boolean, data?: any, error?: {code, message, hint?}, truncated?: bool }`
- 内容超限时**显式标 `_truncated` 并给 hint**，不静默截断
- 工具**永远不抛异常**给模型，错误以 `{ok:false, error}` 返回（模型能读懂并自我纠正）

---

#### 工具 1：`get_current_screen`（需求 12）

```jsonc
// 入参 schema
{
  "type": "object",
  "properties": {
    "region": {
      "type": "object",
      "description": "屏幕坐标区域；省略则抓游戏窗口整块客户区",
      "properties": {
        "x": { "type": "number" }, "y": { "type": "number" },
        "width": { "type": "number" }, "height": { "type": "number" }
      },
      "required": ["x", "y", "width", "height"],
      "additionalProperties": false
    },
    "purpose": {
      "type": "string",
      "enum": ["lineup", "minimap", "full", "hud"],
      "description": "截取目的：lineup=开局势容面板, minimap=小地图, full=整窗, hud=战斗HUD"
    },
    "maxWidth": { "type": "number", "description": "最长边像素上限，默认 1280，用于控制 token" }
  },
  "required": ["purpose"],
  "additionalProperties": false
}
```

- **返回**：不是 JSON，是**多模态内容**（图片）。信封：
  `{ ok: true, data: { imageBase64, width, height, capturedAt, purpose } }`
- **副作用**：否（只读屏幕）
- **需要用户确认**：否
- **实现**：`Services/WgcCaptureService.cs:119` `CaptureWindow(hwnd, timeoutMs)` /
  `:126` `CaptureWindowRegion(hwnd, region, timeoutMs)`。
  小地图区域用 `Services/MinimapCaptureService.cs:78` `ResolveRegion(saved, anchorWindow, current)` 换算（窗口移动/缩放后仍能截对）。
- **延迟**：WGC 抓一帧约 30–120ms；`MinimapCaptureService.Capture` 因为要按 Alt、缩放、等渲染
  （`Options` 里 `AltSettleMs=260` `RenderWaitMs=420` `Frames=3` `FrameGapMs=90`），**一次约 1 秒+**。
  → 见 §4.3 的延迟策略。

---

#### 工具 2：`get_battle_state`（需求 1：实时血量/位置/点亮）

```jsonc
{
  "type": "object",
  "properties": {
    "scope": {
      "type": "string", "enum": ["self", "allies", "enemies", "all"],
      "description": "默认 all"
    },
    "includeUndetected": {
      "type": "boolean", "description": "是否包含未点亮舰船（默认 false，只给已点亮的）"
    },
    "maxEnemies": { "type": "number", "description": "敌方最多返回几艘，默认 8" },
    "sinceSeconds": {
      "type": "number",
      "description": "只返回最近 N 秒内发生变化的条目；省略=全量快照"
    }
  },
  "additionalProperties": false
}
```

- **返回**：
  ```jsonc
  {
    "ok": true,
    "data": {
      "timestamp": "2026-10-31T14:32:05",
      "coordinateCalibrated": true,          // ← 没标定时 AI 必须知道距离不可信
      "self":  { "name":"...", "ship":"...", "hp":123456, "maxHp":123456, "yawDeg":37 },
      "allies":[ { "name":"...", "ship":"...", "hp":..., "hpPercent":0.8, "alive":true } ],
      "enemies":[ { "name":"...", "ship":"...", "hp":..., "hpPercent":0.35, "visible":true,
                    "distanceMeters":12400, "bearing":"5E", "mapX":-1200, "mapZ":800 } ],
      "summary": { "alliesAlive":"3/4", "enemiesAlive":"5/7", "bots":2 }
    }
  }
  ```
- **副作用**：否
- **确认**：否
- **实现**：`Services/ProbeDataMonitor.cs:149` `Ships` / `:160` `EnemyShips` / `Me`；
  坐标换算用 `MinimapGeometry` / `MinimapTransform`；
  防空一览用 `ShellWindow.BuildEnemyAntiAirText()` 背后的数据源。
- **关键**：`ProbeDataMonitor.Refresh`（`:236-241`）有 **800ms 节流**，且读的是模组写的 `live_*.json`
  （模组每 5 秒覆盖写一次）→ **数据本身最旧可能 5 秒**。返回里必须带 `timestamp` 与 `dataAgeMs`。

---

#### 工具 3：`get_lineup`

```jsonc
{
  "type": "object",
  "properties": {
    "source": {
      "type": "string", "enum": ["auto", "screenshot", "both"],
      "description": "auto=用游戏文件解析的阵营数据（100%准确），screenshot=AI 看图判断，both=都取并交叉验证"
    }
  },
  "additionalProperties": false
}
```

- **返回**：
  ```jsonc
  { "ok": true, "data": {
      "lineupFromAutoDetect": true,
      "allies": [ {"player":"[LYG]桃夭汐汐","ship":"X 大选帝侯","isOwn":false,"level":10} ],
      "enemies": [ {"player":"...", "ship":"VIII 蒙大拿","isBot":null,"level":8} ],
      "myShip": "VIII 沙恩霍斯特",
      "note": "阵营由 tempArenaInfo.json 精确解析" } }
  ```
- **副作用**：否
- **确认**：否
- **实现**：`tempArenaInfo.json` 解析结果（`GameFileMonitor`）+ `ShipNameResolver`；
  `screenshot` 分支走 `get_current_screen{purpose:"lineup"}` + 识别。
- **注意**：现有 `LineupParser`（`Services/LineupParser.cs`）已经在解析识别结果，直接复用。

---

#### 工具 4：`get_minimap_capture`

```jsonc
{
  "type": "object",
  "properties": {
    "includeOverlay": {
      "type": "boolean", "description": "是否把本软件自己的小地图叠加层一起截进来（默认 false）"
    },
    "maxWidth": { "type": "number", "description": "最长边上限，默认 1024" }
  },
  "additionalProperties": false
}
```

- **返回**：同工具 1（图片 + 元信息）
- **副作用**：否，但**会抢焦点**（`MinimapCaptureService.Capture` 走 `GameInputHelper.ActivateGameWindow` + 按 Alt）
- **确认**：**是**（会打断玩家操作）
- **实现**：`Services/MinimapCaptureService.cs:109` `Capture(savedRegion, anchorWindow, Options)`

---

#### 工具 5：`get_revenue_estimate`（需求 14）

```jsonc
{
  "type": "object",
  "properties": {
    "includeBreakdown": {
      "type": "boolean",
      "description": "是否返回收益明细（伤害/缎带/舰种/模式等解释变量），默认 false 只给预测值"
    }
  },
  "additionalProperties": false
}
```

- **返回**：
  ```jsonc
  { "ok": true, "data": {
      "estimatedCredits": 42100, "estimatedExp": 78000,
      "confidence": "low",
      "basis": { "ship":"VIII 蒙大拿","damageDealt":182000,"mode":"random","battleType":"standard" },
      "note": "收益系数在服务端，客户端只有结果值；本工具是基于历史样本的回归估计",
      "available": false,
      "unavailableReason": "探针模组未接 onBattleStatsReceived（GameMods/WowsBAProbe/Main.py:2967）" } }
  ```
- **副作用**：否
- **确认**：否
- **实现依据**：`Tools/_research_revenue/README.md` 已确认
  - 收益数字在 `onBattleStatsReceived` 的 `privateData`（`GameMods/WowsBAMod/Main.py:1218-1219` 已列出
    `credits` / `credits_profit` / `exp` / `exp_profit` / `base_exp` / `free_exp` / `total_credits` / `is_premium` / `premium_type`）
  - **断点**：探针模组 `WowsBAProbe` 不接这个事件（`Main.py:2967`），C# 侧也从不读 `private`（`Services/ModDataMonitor.cs:324-361`）
  - 系数在服务端 → **只能拿结果、拿不到公式**
- **重要设计**：`available: false` + `unavailableReason` **必须返回**。
  这正是 SM 的「结构化错误，不静默忽略」精神（`primitives.js:149-151`），
  也符合本项目现有「数据不足时直说缺少 X 信息」的硬约束（`IAIBattleAnalyzer.cs:61`）。
  **不能返回一个编造的收益数字。**

---

#### 工具 6：`get_sanction_metrics`（需求 15）

```jsonc
{
  "type": "object",
  "properties": {
    "history": {
      "type": "number",
      "description": "回看最近多少场，默认 10"
    }
  },
  "additionalProperties": false
}
```

- **返回**：
  ```jsonc
  { "ok": true, "data": {
      "sessions": 10,
      "actual": { "damageToTeammates": 0, "damageToEnemies": 820000, "teamDamageRatio": 0.0 },
      "expected": { "teamDamageRatio": 0.08 },   // 由舰种/模式推算的期望值
      "riskLevel": "low",
      "flags": [],
      "note": "样本量不足（<5 场）时只给原始计数，不给风险等级" } }
  ```
- **副作用**：否
- **确认**：否
- **实现依据**：`Tools/_research_revenue/` 与 `交付情况_20261031.md:101`（需求 15「参数定义已定（实际/期望比值）；未实现」）
- **设计**：样本量不足时**不给风险等级**，只给原始计数。宁可少说，不可乱说。

---

#### 工具 7：`read_game_log`

```jsonc
{
  "type": "object",
  "properties": {
    "levels": {
      "type": "array", "items": { "type": "string",
        "enum": ["ribbon","achievement","shell","damage","module","status","all"] },
      "description": "默认 all"
    },
    "sinceSeconds": { "type": "number", "description": "只看最近 N 秒" },
    "limit": { "type": "number", "description": "最多返回条数，默认 30" }
  },
  "additionalProperties": false
}
```

- **返回**：
  ```jsonc
  { "ok": true, "data": { "events": [
      { "at":"14:32:05", "type":"ribbon", "kind":12, "text":"击沉一艘巡洋舰",
        "ship":"VIII 蒙大拿", "detail":"..." } ] } }
  ```
- **副作用**：否
- **确认**：否
- **实现**：`Services/ModDataMonitor.cs:243-251` 已经把 `_recentEvents` 过滤成
  `ribbon`/`achievement`/`shell` 三类；`Services/BattleEventEngine.cs:60` `Evaluate(mod, now)`
  已经把它们翻译成 `BattleEvent`（`BattleEventKind` 枚举在 `:398-406`）。
  **优先返回 `BattleEvent` 的翻译结果**（已经是人话），原始事件作为 `detail` 附上。

---

#### 工具 8：`list_available_data`（需求 10："告诉 AI 有哪些数据，让它自己选"）

```jsonc
{
  "type": "object",
  "properties": {
    "category": {
      "type": "string",
      "enum": ["all","live","static","history","screenshots","account"],
      "description": "分类过滤；默认 all"
    }
  },
  "additionalProperties": false
}
```

- **返回**：
  ```jsonc
  { "ok": true, "data": {
      "available": [
        { "tool":"get_battle_state", "freshnessMs": 4200, "coverage":"12 艘（含 3 艘未点亮）",
          "notes":"坐标已标定，距离可信" },
        { "tool":"get_lineup",     "freshnessMs": 0,     "coverage":"双方 14 人",
          "notes":"阵营来自游戏文件解析，100% 准确" },
        { "tool":"read_game_log",  "freshnessMs": 1500,  "coverage":"最近 6 条事件" },
        { "tool":"get_current_screen", "freshnessMs": 0, "coverage":"可截当前画面" }
      ],
      "unavailable": [
        { "tool":"get_revenue_estimate", "reason":"探针模组未接 onBattleStatsReceived" },
        { "tool":"get_sanction_metrics", "reason":"历史样本不足（0/5 场）" }
      ],
      "suggestedFirstCall": "get_battle_state" } }
  ```
- **副作用**：否
- **确认**：否
- **实现**：
  - `live` 分类 → `ProbeDataMonitor.HasLiveData` + `Ships.Count` + `Calibration != null`
  - `static` 分类 → `ShipDatabase.IsLoaded` + `Tools/wows_ships_data_latest.json` 是否存在
  - `history` 分类 → 模组的历史会话文件数量
  - `account` 分类 → `ShinoakiApiClient` 是否已配置 / 是否有缓存的 `PlayerThreatInfo`
    （`Services/Shinoaki/ShinoakiApiClient.cs:155` `AssessPlayersAsync`）
- **设计要点**：`freshnessMs` 让 AI 自己判断"这个数据够不够新"。
  **这直接对应本项目已有的一条硬约束**（`IAIBattleAnalyzer.cs:106`）：
  "小地图上绿色/红色小点无法精确对应到具体哪艘舰船……不确定时用'推测/可能'，不要编造'某舰在 5E'这类精确断言"。
  给出 `freshnessMs` 和 `coverage`，AI 就能自己降级表述强度。

---

#### 工具 9：`list_tools`（工具目录自省）

```jsonc
{ "type": "object", "properties": {}, "additionalProperties": false }
```

- **返回**：所有工具的 name + description + 参数 schema 摘要
- **副作用**：否；**确认**：否
- **实现**：`IToolRegistry.Tools`
- **理由**：SM 的 `getCatalog(sideEffectsAllowed)`（`primitives.js:142-146`）就是这个作用。
  有了它，AI 不必在第一轮就把整个工具目录塞进 prompt（省 token），
  需要时再拉。而且**副作用工具在未授权时不出现在目录里**——SM 的做法（`primitives.js:144`：
  `.filter(([, def]) => sideEffectsAllowed || !def.sideEffect)`）值得照抄。

---

### 4.3 延迟控制：哪些预取、哪些实时

用户明确要求"注意延迟的控制"。本项目的 AI 链路本身就很慢：

| 环节 | 耗时 | 依据 |
|---|---|---|
| DeepSeek PoW 求解 | 数百 ms ~ 数秒 | `Services/AI/DeepSeek/DeepSeekPowSolver.cs:45` `SolveAsync` |
| hif 令牌获取（首次） | 数百 ms | `DeepSeekVisionAnalyzer.cs:449` `GetHifAsync` |
| 图片上传 + `fetch_files` 轮询 | 秒级 | `DeepSeekVisionAnalyzer.cs:312-330` `UploadAndConfirmAsync` |
| 模型首 token | 秒级 | 深度思考模式下更久 |
| WGC 抓一帧 | 30–120 ms | `Services/WgcCaptureService.cs:119` |
| 小地图抓取（含 Alt/缩放/等渲染） | **~1 s+** | `Services/MinimapCaptureService.cs:27-58` 的 `Options` 默认值 |
| 探针数据新鲜度 | **最旧 5 s** | 模组每 5 秒写 `live_*.json`；`ProbeDataMonitor.cs:248` 注释 |

**结论：绝对不能让 AI 在对话中途同步抓小地图。**

#### 三档策略

**档 1：预取缓存（实时调用零延迟）**

| 数据 | 缓存策略 | 谁来更新 |
|---|---|---|
| `get_battle_state` | 探针定时器（`ShellWindow.xaml.cs:677` `StartEventEngine`，1500ms tick）已经在刷 `_probe.Refresh()`。**工具只读内存快照** | 已有 |
| `get_lineup` | 开局时解析 `tempArenaInfo.json` 的结果缓存 | `GameFileMonitor` 已有 |
| `read_game_log` | 事件引擎已算出 `BattleEvent` 列表 | `BattleEventEngine.Evaluate` |
| `get_revenue_estimate` | 历史回归模型（参数）+ 最近一次 `privateData` | 需新增采集 |
| `get_sanction_metrics` | 历史会话累加器 | 需新增 |
| `list_available_data` | 每次实时算（纯内存，<1ms） | — |

**档 2：按需实时但有缓存窗口**

| 数据 | 策略 |
|---|---|
| `get_current_screen{purpose:"full"/"hud"}` | WGC 抓一帧 30–120ms，**可实时调用**。加一个 500ms 的短缓存窗口（同一 tick 内多次调用只抓一次） |
| `get_current_screen{purpose:"lineup"}` | 依赖小地图区域 → 走档 3 |

**档 3：昂贵操作 —— 预取 + 显式告知新鲜度**

| 数据 | 策略 |
|---|---|
| `get_minimap_capture` | **必须预取**。在 `StartEventEngine` 的 tick 里（或一个更慢的 3 秒独立 tick）后台抓一次小地图，缓存最近一帧 + 抓取时间戳。工具返回缓存帧，附 `ageMs`。若缓存超过 5 秒，返回 `ok:false` + `error.hint: "小地图缓存已过期，请提示用户手动截取或等待下一轮刷新"` |
| `get_current_screen{purpose:"lineup"}` | 同上（开局读秒阶段才有意义，窗口内缓存） |

**实现建议**：新增 `Services/AI/Tooling/ToolDataCache.cs`（约 150 行），
一个带时间戳的 `ConcurrentDictionary<string, CacheEntry>` + `GetOrRefreshAsync(key, factory, maxAge)`。

#### 延迟预算建议

| 场景 | 目标 | 说明 |
|---|---|---|
| `get_battle_state` | < 5 ms | 纯内存读 |
| `get_lineup` | < 5 ms | 内存读 |
| `read_game_log` | < 5 ms | 内存读 |
| `list_available_data` | < 5 ms | 内存读 |
| `get_current_screen` (WGC full) | < 150 ms | 同步抓一帧 |
| `get_minimap_capture` | 0 ms（返回缓存） | 后台预取 |
| `get_revenue_estimate` | < 50 ms | 查回归模型 |
| `get_sanction_metrics` | < 50 ms | 内存累加器 |

**另外两条硬规则**：
1. **所有工具必须遵守 `ctx.Ct`**：用户取消时立刻返回，不能拖住 UI
   （DSH 的对应机制：`ToolRunContext` 带 `signal`，`pipeline.ts:266-272` 的 `fuseToolSignals`）
2. **工具执行不阻塞 UI 线程**：WPF 里所有工具调用都要在后台线程跑。
   现有 `ScreenCaptureService` / `WgcCaptureService` 都是同步 API，**必须包在 `Task.Run` 里**。

---

## 5. Web 协议 / 兼容性交叉验证

### 5.1 结论先行

| | DSH（源码仓库） | session-migrator | 本项目现状 |
|---|---|---|---|
| DeepSeek **网页版**协议（`chat.deepseek.com`） | ❌ **完全没有** | ✅ 完整实现 | ✅ 已实现 |
| DeepSeek **官方 API** | ✅ `api.deepseek.com/anthropic`（Anthropic Messages 兼容） | ✅ 备用后端 `ds-official.js` | ❌ 未用 |
| OpenAI 兼容 API | ✅ 经 `pi-ai`（`packages/llm/llm-pi-ai/`） | ✅ `ds-official.js` | ✅ 智谱/通义 |

**DSH 里搜不到任何网页版协议代码。** 全仓库（排除 `node_modules` 与 `.agents/notes`）对
`chat_session` / `create_pow_challenge` / `x-ds-pow` / `DeepSeekHashV1` / `dliq` / `leim` 六个关键词的搜索结果为 **0**。

DSH 只走官方 API：
- `packages/llm/llm-deepseek/src/config.ts:116` — `export const PUBLIC_BASE_URL = 'https://api.deepseek.com/anthropic'`
- `packages/llm/llm-pi-ai/src/provider-data.generated.ts:18` — `'deepseek': { env: ['DEEPSEEK_API_KEY'], defaultBaseURL: 'https://api.deepseek.com' }`
- wire 格式是 **Anthropic Messages** 风格：`packages/llm/llm-deepseek/src/serialize.ts:160-166`
  ```ts
  tools: options.tools.map(tool => ({
    name: tool.name,
    description: tool.description,
    input_schema: tool.parameters,
    ...tool.deferLoading === true ? { defer_loading: true as const } : {},
  })),
  ```

### 5.2 session-migrator README §8 的协议描述 —— 逐条核对

SM README §8（`SM/README.md:289-320`）描述了 7 步流程。逐条核对源码：

| # | README §8 的说法 | 源码位置 | 核对 |
|---|---|---|---|
| 1 | `POST /api/v0/chat_session/create` → `chat_session_id`；`parent_message_id` 续接上下文 | `SM/background/ai/ds-web.js` | ✅ 一致 |
| 2 | `POST /api/v0/chat/create_pow_challenge` → `{challenge, salt, difficulty, expire_at, signature}` | `ds-web.js` | ✅ 一致 |
| 3 | PoW：DeepSeekHashV1，`prefix = ${salt}_${expireAt}_`，调官方 `sha3_wasm_bg.wasm` 的 `wasm_solve`，组 base64 `x-ds-pow-response` 头 | `SM/background/ai/pow.js:1-19` 头注释 + `:55-85` 实现 | ✅ 一致 |
| 4 | hif 风控令牌：`GET https://hif-{dliq,leim}.deepseek.com/query`，带 TTL 缓存 + 失败冷却 | `ds-web.js:172-204`（`_applyHifHeaders` / `_hif` 缓存 / `_hifFailUntil` 5 分钟冷却） | ✅ 一致 |
| 5 | 多模态：`POST /api/v0/file/upload_file` → `file_id` → `fetch_files` 轮询至 SUCCESS → `ref_file_ids` | `ds-web.js` | ✅ 一致 |
| 6 | `POST /api/v0/chat/completion`（SSE）：解析 `{p,o,v}` patch（SET/BATCH/APPEND、路径归一化、纯 `{v}` 追加），累积 RESPONSE/THINK 片段，`event: ready` 取 `response_message_id` | `SM/background/ai/sse.js:2-4` 头注释、`:43`（`response` + `BATCH`）、`:52`（`response/fragments` + `APPEND`）、`:131`（`ready` 事件） | ✅ 一致 |
| 7 | 401 → 用 Cookie 调 `/api/v0/users/current` 刷新 token 重试一次 | `ds-web.js` + `ds-web.js` 的 token 校验逻辑 | ✅ 一致 |

**统一响应信封**（README §8 的补充说明）：
```json
{ "code": 0, "msg": "", "data": { "biz_code": 0, "biz_msg": "", "biz_data": { … } } }
```
- 嵌套层级**各端点不一致**（创建会话是 `data.biz_data.chat_session.id`）
- 解法：`unwrapEnvelope(json, label)` 校验双层错误码 + `pickDeep(bizData, keyNames)` 在 `biz_data` 子树
  （深度 ≤6，带环保护）按候选键名深度查找

> **这条经验对本项目直接适用**。本项目 `DeepSeekVisionAnalyzer.cs` 已经用了一个类似的 `JGet` 辅助
> （`:907` 附近 `JGet(JGet(root, "data"), "biz_code")`），但**没有 `pickDeep` 那种"按候选键名深度查找"**。
> 协议改版时这是最可能的破口。

**令牌过期处理**（README §8 最后一段）：
> 抓取时必须**逐个候选调 `/api/v0/users/current` 校验**，取第一个校验通过的；全部失败则报错并列出被拒候选的键名与 HTTP 状态，**绝不写入未通过校验的令牌**。

本项目对照（`DeepSeekVisionAnalyzer.cs`）：
- `TryRefreshTokenAsync`（`:921`）→ `TryFetchTokenAsync`（`:900` 附近）
- `:920` 的注释：`// 兼容新协议(2026-09)：错误码在 data.biz_code；旧协议在顶层 code`
  → **已经在处理新旧协议差异**，方向正确
- `:277` 的注释：`// Token 已过期，通过 Cookie 刷新后重试一次（重新走完整流程，PoW/hif 重新生成）`
  → 401 重试逻辑一致
- **缺 `pickDeep`**：本项目 `CreateSessionAsync`（`:296-306`）写死了
  `JGet(JGet(biz, "chat_session"), "id")`。协议一改就会断。**建议按 SM 的 `pickDeep` 思路改造。**

### 5.3 DSH 与 SM 的差异（对本项目有影响的）

| 维度 | DSH | SM | 对本项目的意义 |
|---|---|---|---|
| 端点 | `api.deepseek.com/anthropic`（官方） | `chat.deepseek.com`（网页版） | 本项目走网页版，**拿不到 `tools` 字段** → §1.4 方案 A |
| 工具调用 | 原生 `tools` 数组 | prompt 层 JSON 协议 | 本项目也只能用方案 A（除非切官方 API） |
| 结构化输出 | 真工具 `structured_output` | prompt 层 JSON + 解析 | 同上 |
| 鉴权 | API Key | Cookie + Token + PoW + hif | 本项目已完整实现（`DeepSeekVisionAnalyzer.cs`） |
| 流式 | SSE（`assistant/message` 事件） | SSE `{p,o,v}` patch | 本项目已实现（`ReadSseAsync`） |
| 多轮上下文 | 服务端 session（sessionId + parentMessageId） | 同 | 本项目已实现（`ConversationContext.DeepSeekSessionId` / `DeepSeekLastMessageId`） |

**一个 DSH 独有的、值得本项目知道的能力：`deferLoading`**（延迟加载工具 schema）

- `packages/core/tools/src/schema.ts:500-501` — `readonly deferLoading?: true`
- `packages/llm/llm/src/types.ts:523` — wire 上的 `defer_loading`
- `packages/llm/llm/src/content.ts:433-434` — 不支持工具更新的路由上，去掉该标记，让工具立即可用
- `packages/llm/llm-pi-ai/src/adapter.ts:71-75` — Anthropic 路由需要一个占位工具（Anthropic 不接受空工具列表）

**含义**：当工具很多时，可以先只给模型工具的**名字**，等模型真的要用某个工具时再下发它的完整 schema。
**这对本项目的工具集有直接价值**——§4.2 设计了 9 个工具，每个都有 JSON Schema，
如果一次性全塞进 prompt，token 成本不低。**若将来切到官方 API，可以用 `defer_loading` 优化。**

---

## 6. 按实施顺序排列的落地清单

风险等级：🟢 低 / 🟡 中 / 🔴 高

### 第 0 组：地基（先做，后面全依赖它）

| # | 事项 | 涉及文件 | 工作量 | 风险 |
|---|---|---|---|---|
| 0.1 | 提取 `PromptBuilder` + `BattlePromptSections`，**合并双份提示词** | 新增 `Services/AI/Prompting/PromptBuilder.cs`（260 行）、`Services/AI/Prompting/BattlePromptSections.cs`（220 行）；改 `Services/AI/IAIBattleAnalyzer.cs`（删 `:53-132`、`:402-442`，加 `BuildPromptContext`）；改 `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs`（删 `:932-1006`、`:1007` 起） | **1.5 天** | 🟡 **中**——提示词文本会变（DeepSeek 版会多出「硬性约束」四条），需回归对比 |
| 0.2 | 加 `PendingIntelQueue`（纯数据结构，无 UI） | 新增 `Services/AI/Tooling/PendingIntelQueue.cs`（90 行） | **0.5 小时** | 🟢 低 |
| 0.3 | 把 `BtnFollowUp_Click` 抽成可复用的 `RunFollowUpAsync(string)` | 改 `Views/ShellWindow.xaml.cs:1665-1724` | **1 小时** | 🟢 低 |
| 0.4 | `pickDeep` 式健壮取值（应对协议改版） | 改 `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs:296-306`（`CreateSessionAsync`）及其他 `JGet` 调用点 | **2 小时** | 🟢 低 |

### 第 1 组：插话（需求 1 / 7）

| # | 事项 | 涉及文件 | 工作量 | 风险 |
|---|---|---|---|---|
| 1.1 | **阶段 1**：PendingIntel 队列 + 本轮结束自动续跑 | 新增 `PendingIntelQueue.cs`（已在 0.2）；改 `Views/ShellWindow.xaml.cs`（字段 + `RunAutoAnalysisAsync` 的 `finally` 前续跑 + 探针 tick 里 `Add` 事件）；UI 追加"已入队"提示 | **0.5 天** | 🟢 低。代价：一次额外请求 |
| 1.2 | **阶段 2**：多步循环 + 人造 step 边界 | 新增 `Services/AI/Tooling/AnalysisStepLoop.cs`（220 行）；改 `Views/ShellWindow.xaml.cs:1297`（`RunAutoAnalysisAsync` 改用 loop）；UI 分步分隔线 | **2 天** | 🟡 中——token 消耗显著上升；**必须实现步数上限**（`DefaultMaxSteps = 3`） |
| 1.3 | **阶段 3**：真插话（cancel + keepInbox + 半截折叠） | 新增 `Services/AI/Tooling/Interjection.cs`（130 行）；改 `Views/ShellWindow.xaml.cs`（`InterjectAsync` 60 行 + `AppendCollapsedResult` 50 行 + 去抖 20 行 + 门槛 20 行）；**改 `IAIBattleAnalyzer.cs:234-239` 与 `DeepSeekVisionAnalyzer.cs:191-196` 区分"用户取消"与"插话打断"** | **1.5 天** | 🔴 **高**——取消语义会影响所有 AI 入口；半截输出进上下文需截断 |

### 第 2 组：工具协议（需求 12 / 10 / 14 / 15）

| # | 事项 | 涉及文件 | 工作量 | 风险 |
|---|---|---|---|---|
| 2.1 | 工具框架（schema 校验 + 注册表 + 执行信封） | 新增 `Services/AI/Tooling/IDesktopTool.cs` + `IToolRegistry.cs`（120 行）、`JsonSchemaValidator.cs`（200 行）、`DesktopToolRegistry.cs`（150 行） | **1.5 天** | 🟡 中——JSON Schema 校验器要写对（子集边界、易错） |
| 2.2 | 首批只读工具：`get_battle_state` / `get_lineup` / `read_game_log` / `list_available_data` | 新增 `Services/AI/Tooling/DesktopTools.cs`（约 400 行，4 个工具） | **1.5 天** | 🟡 中——`get_battle_state` 必须带 `dataAgeMs` 与 `coordinateCalibrated`，否则 AI 会拿旧数据编造距离 |
| 2.3 | 屏幕工具：`get_current_screen` / `get_minimap_capture` | 同上文件加 2 个工具（+200 行）；新增 `Services/AI/Tooling/ToolDataCache.cs`（150 行）做小地图预取 | **1.5 天** | 🟡 中——**小地图抓取会抢焦点**，必须标 `RequiresConfirmation=true`；预取必须做，否则每次 1 秒 |
| 2.4 | 收益/制裁工具（需求 14/15）+ **探针采集** | 新增 2 个工具（+150 行）；**改 `GameMods/WowsBAProbe/Main.py` 接 `onBattleStatsReceived`**（对齐 `WowsBAMod/Main.py:1218-1219`）；改 `Services/ModDataMonitor.cs` 读 `private` 字段 | **2 天** | 🔴 高——**涉及改模组 Python**（超出本次"只读研究"范围，需单独排期）；工具必须在不可用时返回 `available:false` + 原因 |
| 2.5 | 结构化输出 runner（校验 + 一次纠偏重试 + 降级） | 新增 `Services/AI/Tooling/StructuredCallRunner.cs`（180 行）、`StrictJsonExtractor.cs`（80 行） | **1 天** | 🟡 中——**降级路径必须能走通**，否则 AI 返回非 JSON 时 UI 卡住 |

### 第 3 组：集成与验证

| # | 事项 | 涉及文件 | 工作量 | 风险 |
|---|---|---|---|---|
| 3.1 | 把工具目录 + `list_available_data` 接入分析 prompt | 改 `Services/AI/Prompting/BattlePromptSections.cs`（加 tool-guidance 段的条件逻辑） | **0.5 天** | 🟡 中——目录进 prompt 会增加 token，需按"本局可用工具"过滤 |
| 3.2 | 工具调用审计日志（每次调用记 name/args/耗时/结果） | 新增 `Services/AI/Tooling/ToolAudit.cs`（80 行） | **0.5 天** | 🟢 低 |
| 3.3 | 端到端回归：同一局对比新旧提示词输出 | 测试脚本 | **0.5 天** | 🟡 中——0.1 改了提示词，必须回归 |

**总计约 13–14 人天**（不含模组 Python 改动）。

**建议的最小可用组合（3 天内出活）**：0.1 + 0.2 + 0.3 + 1.1 + 2.1 + 2.2
→ 得到：提示词去重 + 按局裁剪、队列式插话、结构化输出框架、4 个只读数据工具。
**需求 1（插话）在这个组合里就交付了阶段 1**，需求 12（截屏给 AI）交付了框架 + `get_battle_state` 的数据通路。

---

## 附录 A：关键源码位置索引（速查）

### DSH（`C:\Users\mao_z\AppData\Local\Temp\dsh\deepseek-harness-master\`）

| 主题 | 文件:行 |
|---|---|
| 三通道 send/followup/steer/inject | `packages/core/agent-loop/src/agent.ts:170-189` |
| cancel + keepInbox | `packages/core/agent-loop/src/agent.ts:191-197` |
| wakeDriver（running 不打断） | `packages/core/agent-loop/src/agent.ts:230-251` |
| preStep（claim 发生处） | `packages/core/agent-loop/src/agent.ts:283-317` |
| turn 循环（含 turn-stopping） | `packages/core/agent-loop/src/agent.ts:327-433` |
| step 循环（含工具执行） | `packages/core/agent-loop/src/agent.ts:435-610` |
| additionalContexts → next-step | `packages/core/agent-loop/src/agent.ts:594-596` |
| 中断保留半截输出 | `packages/core/agent-loop/src/agent.ts:499-539` |
| Phase 状态机（turn/step 显式计数） | `packages/core/agent-loop/src/agent.ts:53-63` |
| Inbox 投影（durable） | `packages/core/agent-loop/src/inbox.ts:20-64` |
| inbox.claim | `packages/core/agent-loop/src/inbox.ts:108-113` |
| inbox.clear | `packages/core/agent-loop/src/inbox.ts:97-100` |
| SECTION_ORDERS | `packages/core/system-prompt/src/index.ts:136-172` |
| CONTEXT_ORDERS | `packages/core/system-prompt/src/index.ts:177-186` |
| renderPrompt（空段消失） | `packages/core/system-prompt/src/index.ts:297-302` |
| interpolate（未知变量抛错） | `packages/core/system-prompt/src/index.ts:347-384` |
| joinContextSections | `packages/core/system-prompt/src/index.ts:321-325` |
| refreshContext | `packages/core/system-prompt/src/index.ts:589-609` |
| assemble | `packages/core/system-prompt/src/index.ts:621-696` |
| 工具段自动消失范例 | `packages/fs/tool-fs/src/read.ts:69-76` |
| 运行时上下文快照 | `packages/core/agent-loop/src/runtime-context.ts:119-169` |
| structured_output 工具 | `packages/subagent/subagent/src/structured.ts:19-155` |
| structured_output 注册处 | `packages/subagent/subagent/src/manager.ts:897-901` |
| outputSchema 断言 | `packages/subagent/subagent/src/index.ts:282` |
| JSON Schema 子集定义 | `packages/core/tools/src/json-schema.ts:76-87` |
| assertObjectJsonSchema | `packages/core/tools/src/json-schema.ts:397-405` |
| validateJsonSchemaValue | `packages/core/tools/src/json-schema.ts:654-656` |
| defineTool | `packages/core/tools/src/schema.ts:555-641` |
| ToolArgsError | `packages/core/tools/src/schema.ts:462-472` |
| tools.register | `packages/core/tools/src/index.ts:128-153` |
| tools→systemPrompt 挂载 | `packages/core/tools/src/index.ts:113-117` |
| 工具错误归一化 | `packages/core/tools/src/pipeline.ts:695-703` |
| 输出 schema 校验 | `packages/core/tools/src/pipeline.ts:537-541` |
| 用户确认（ask） | `packages/core/tools/src/pipeline.ts:434-470` |
| tool/call · tool/result 落盘 | `packages/core/tools/src/batch.ts:236-266` |
| concludeTurn | `packages/core/tools/src/contracts.ts:252-260` |
| interruptedBlocks | `packages/llm/llm/src/assembler.ts:169-180` |
| deferLoading | `packages/core/tools/src/schema.ts:500-501`、`packages/llm/llm/src/content.ts:433-434` |
| Agent 契约（三通道文档） | `packages/core/agent/src/runtime-types.ts:245-273` |
| agent/turn-stopping 契约 | `packages/core/agent/src/runtime-types.ts:399-417` |
| API 层 steer/queue 分发 | `packages/api/session-controller/src/commands.ts:338-339` |
| steer-unavailable 门控 | `packages/api/session-controller/src/commands.ts:430-431` |
| DeepSeek 官方端点 | `packages/llm/llm-deepseek/src/config.ts:116` |
| Anthropic 风格 tools wire | `packages/llm/llm-deepseek/src/serialize.ts:160-166` |
| "没有内置轮次预算" | `packages/core/agent-loop/README.zh.md:220` |

### session-migrator（`C:\Users\mao_z\WorkBuddy\2026-10-17-16-11-19\session-migrator\`）

| 主题 | 文件:行 |
|---|---|
| AI 返回 JSON Schema | `background/agentic/schema.js:10-53` |
| Schema 文本（发给模型） | `background/agentic/schema.js:55-68` |
| untrusted 包裹 | `background/agentic/schema.js:70-76` |
| parseAiReturn（宽松解析） | `background/agentic/schema.js:82-103` |
| validateAiReturn（手写校验） | `background/agentic/schema.js:106-124` |
| 原语目录文本 | `background/agentic/schema.js:127-134` |
| buildSystemPrompt | `background/agentic/schema.js:137-168` |
| buildToolResultsPrompt | `background/agentic/schema.js:240-249` |
| buildParseErrorPrompt（纠偏） | `background/agentic/schema.js:252-254` |
| 原语定义（13 只读 + 5 副作用） | `background/agentic/primitives.js:18-136` |
| 白名单名单常量 | `background/agentic/primitives.js:138-139` |
| getCatalog（副作用未授权时不出现） | `background/agentic/primitives.js:142-146` |
| 白名单错误 | `background/agentic/primitives.js:149-151` |
| validateArgs（参数级校验） | `background/agentic/primitives.js:154-175` |
| executePrimitive（三道关） | `background/agentic/primitives.js:185-291` |
| 并行批执行 + 审计 | `background/agentic/primitives.js:294-313` |
| 结果截断（32KB） | `background/agentic/primitives.js:15`、`:317-325` |
| agentic loop 主循环 | `background/agentic/loop.js:134-325` |
| 解析失败 → 纠偏重试一次 | `background/agentic/loop.js:194-227` |
| 校验失败 → continue 自纠正 | `background/agentic/loop.js:229-235` |
| 轮数上限 20 | `background/agentic/loop.js:27` |
| DeepSeek Web 客户端 | `background/ai/ds-web.js` |
| hif 令牌（TTL + 冷却） | `background/ai/ds-web.js:172-204` |
| PoW DeepSeekHashV1 | `background/ai/pow.js:1-19`、`:55-85` |
| SSE `{p,o,v}` patch | `background/ai/sse.js:2-4`、`:43`、`:52`、`:131` |
| 协议说明（README §8） | `README.md:289-320` |

### 本项目（`C:\Users\mao_z\Downloads\WoWSBattleAssistant\`）

| 主题 | 文件:行 |
|---|---|
| 战术系统提示词（OpenAI 兼容版） | `Services/AI/IAIBattleAnalyzer.cs:53-132` |
| 识别系统提示词（OpenAI 兼容版） | `Services/AI/IAIBattleAnalyzer.cs:402-442` |
| 战术系统提示词（DeepSeek 版，**已漂移，缺「硬性约束」**） | `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs:932-1006` |
| 识别系统提示词（DeepSeek 版） | `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs:1007-` |
| 追问 payload | `Services/AI/IAIBattleAnalyzer.cs:306-351` |
| 主 payload 构造 | `Services/AI/IAIBattleAnalyzer.cs:354-376` |
| 取消被吞成"已取消" | `Services/AI/IAIBattleAnalyzer.cs:234-239`、`Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs:191-196` |
| 用户提示词构造 | `Services/AI/IAIBattleAnalyzer.cs:250-303` |
| 请求模型 | `Models/BattleAnalysisRequest.cs:6-61` |
| `_cts` 全局互斥 | `Views/ShellWindow.xaml.cs:83` |
| 自动分析入口（丢弃点） | `Views/ShellWindow.xaml.cs:1009, 1038, 1264, 1299` |
| `RunAutoAnalysisAsync` | `Views/ShellWindow.xaml.cs:1297-1400` |
| 追问入口（提示后丢弃） | `Views/ShellWindow.xaml.cs:1665-1724`（丢弃点 `:1674-1678`） |
| 实时视觉入口（丢弃点） | `Views/ShellWindow.xaml.cs:2236`（丢弃点 `:2236`） |
| 语音入口（丢弃点） | `Views/ShellWindow.xaml.cs:2479` |
| 取消点 | `Views/ShellWindow.xaml.cs:2659`、`:2775` |
| 探针/事件定时器（1500ms） | `Views/ShellWindow.xaml.cs:677-683` |
| 实时数据文本构造 | `Views/ShellWindow.xaml.cs:1854-1887` |
| 探针刷新（800ms 节流） | `Services/ProbeDataMonitor.cs:236-241` |
| 探针数据（ships/enemies/me） | `Services/ProbeDataMonitor.cs:149`、`:160`、`:692` |
| 战斗事件引擎 | `Services/BattleEventEngine.cs:60`、`:398-406` |
| WGC 抓屏 | `Services/WgcCaptureService.cs:102`、`:119`、`:126` |
| 小地图抓取（~1 秒，会抢焦点） | `Services/MinimapCaptureService.cs:27-58`、`:78`、`:109` |
| 模组实时摘要 | `Services/ModDataMonitor.cs:221`、`:273`、`:838` |
| 玩家战绩查询 | `Services/Shinoaki/ShinoakiApiClient.cs:34`、`:75`、`:155` |
| DeepSeek 调用链注释 | `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs:15-26` |
| DeepSeek 请求体字段 | `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs:242-254` |
| DeepSeek PoW | `Services/AI/DeepSeek/DeepSeekPowSolver.cs:45` |
| DeepSeek hif | `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs:433-449` |
| DeepSeek 401 重试 | `Services/AI/DeepSeek/DeepSeekVisionAnalyzer.cs:277` |
| 需求 14/15 现状 | `交付情况_20261031.md:83-101`、`Tools/_research_revenue/README.md` |

---

## 附录 B：一句话结论

1. **结构化输出**：DSH 用「工具调用即结果」（`structured_output` 工具，schema 即工具入参），
   服务端用真 JSON Schema 子集校验，失败转成 `isError` 工具结果让模型自纠，
   并用「两阶段提交 + 单调 guard」保证只有一次有效结果。
   **本项目走网页版协议拿不到 `tools` 字段**，所以抄精神不抄形式：
   用 prompt 层 JSON 协议 + 服务端 JSON Schema 校验 + 一次带错误信息的纠偏重试 + 二次失败降级。

2. **插话**：三条通道（followup/steer/inject）、`inbox.claim` 的批量 next-step / 单条 next-turn 语义、
   `wakeDriver` 在 running 状态不打断 —— **旧报告结论全部成立**。
   新增的是显式的 turn/step 两层状态机、`agent/turn-stopping` 钩子（最适于本项目）、
   `additionalContexts`（工具主动推上下文）、`concludeTurn`（工具主动收尾）。
   本项目三阶段方案：**队列+续跑（0.5 天）→ 多步循环（2 天）→ 真插话（1.5 天）**。

3. **系统提示词**：`SECTION_ORDERS` 仍在（`packages/core/system-prompt/src/index.ts:136-172`），
   只新增了 `TOOL_SCHEDULE: 2500`。四条规则全部验证：未知变量抛错、空段消失、工具不可用该段消失、
   运行时事实作为独立 user 消息且每步刷新。
   **本项目的两份提示词已经漂移**（DeepSeek 版丢了整块「硬性约束」），必须合并。

4. **工具协议**：session-migrator 的 13 只读 + 5 副作用原语模型可借鉴；
   本项目设计 9 个桌面工具覆盖需求 1/10/12/14/15，
   延迟策略分三档：**内存快照（<5ms）→ WGC 按需（<150ms）→ 小地图必须预取缓存（否则每次 1 秒）**。

5. **Web 协议**：**DSH 完全没有 chat.deepseek.com 网页版实现**（只走 `api.deepseek.com/anthropic` 官方 API），
   所以 DSH 在这方面对本项目**没有参考价值**。session-migrator README §8 的 7 步协议描述经源码核对**全部准确**，
   且与本项目 `DeepSeekVisionAnalyzer.cs` 的实现一致；
   本项目唯一该补的是 **`pickDeep` 式健壮取值**（协议改版时 `data.biz_data.chat_session.id` 这类硬编码路径是破口）。
