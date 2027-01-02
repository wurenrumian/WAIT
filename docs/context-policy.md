# 上下文节省策略（照搬 omp 的分层）

来源：omp 文档 `docs/compaction.md`、`docs/settings.md` 与本机 config（727 键）核对；分层机制来自 omp，工具侧默认值按 OpenCode v2 口径（见 [配置规格](./config-spec.md) 的 `tool_output` / `images`）。以下默认值以代码与 `w8 config schema` 为准。

核心原则：**原始内容永不改写**。所有修剪都记成会话里的 reduction 条目，回放时生效；历史回退/分支切换不在支持范围（未实现会话树），缩减只作用于当前对话。溢出物可再被 `read` 读回（`local://N.log`）。

## 第 1 层：工具输出进门之前

| 项 | 默认 | 说明 |
|---|---|---|
| `read` 分页 | 2000 行 / 50 KiB / 单行 2000 字符（`tool_output.readDefaultLimit` / `readMaxPageBytes` / `readMaxLineChars`） | 超页给截断提示与继续读的 offset；完整文件可再读指定范围 |
| `read.summarize`（代码结构摘要） | — | **不做**（依赖 tree-sitter，`docs/feature-matrix.md` ❌）；用行数上限代替 |
| shell / 工具输出每行 | ≤768 字符（`tool_output.maxLineChars`） | 超长行截断 |
| 工具输出体积 | >50 KiB 落盘（`tool_output.max_lines=2000` / `max_bytes=51200`） | 内联只留头 20 KiB + 尾 20 KiB / 500 行，中间给 `local://N.log` |
| `grep` / `glob` 默认上限 | 100 条（`tool_output.grepLimit` / `globLimit`） | 超出提示扩大范围/改模式 |
| MCP 工具按需暴露（T-0046） | `codeMode.enabled: null`（auto）；`maxDirectToolsPerServer=12` / `maxDirectSchemaTokens=8000` | 超阈值的 MCP server 不注册顶层工具 schema，只经 `mcp_search` + `code_execute` 暴露；实测 Magpie hub（67 工具）固定开销 44,591 → 6,164 tokens（详见 [配置规格](./config-spec.md) `mcp` 节） |

## 第 2 层：图片

| 项 | 默认 | 说明 |
|---|---|---|
| `images.noAutoResize` | false | 自动缩放 |
| 缩放阈值 | >1568 px 或 >500 KiB | 按 1568 长边等比缩放，编码后 ≤500 KiB（JPEG/WebP，按模型能力） |
| `images.evictionStep` | 0.25 | 超 provider 图片数上限时按 25% 步进**按张**淘汰最旧附件（避免每来一张就破坏 prompt cache）；默认上限 8、步长 25% 时单条 9 图保留最近 6 张；0 = 只丢超出数 |
| `images.blockImages` | false | true 时从不发图给模型 |
| `models.<id>.vision: false` | 未声明 | 显式不支持图片：仅在发送视图把图片替换为 `[image omitted: model does not support images]`，不删原始附件、不触发图片逐出；未声明仍按原样发送 |
| 文本模型图片描述（原 `images.describeForTextModels`） | — | 未实现（无配置键）；v1 可选 |
| `read image?q=` | — | 走 vision 角色（v1 可选） |

图片逐出以 **原始消息 ID + 原始附件序号** 定位（reduction `dropPartKinds: ["image:<n>"]`，`n` 为该消息图片附件 0-based 序号），同一 blob 多次出现按附件位置区分，序号不随已删减视图重编号；旧的整消息 `image`/`images` 淘汰条目仍按整条解释。当前输入本身超限时按最近策略保留，淘汰较早回合优先；发生逐出时在当次请求视图追加 `[image note: N image(s) omitted to fit the request limit; remaining images kept in original order]` 明示省略数与保留顺序（不改写会话存储）。

实现：图片存盘为压缩 blob，发送时逐张解码（1568² RGBA ≈ 10 MB/张峰值，一次一张）。Windows 用 WIC。

## 第 3 层：缓存感知的成批修剪（零模型调用）

**缓存门禁（Cache-Aware Gate）**：任何会改写已发送历史前缀的 reduction 都会导致该点之后的 LLM prefix prompt cache 失效。因此第 3 层的全部三项策略**不在缓存热态下每轮改写前缀**，而是统一受同一门禁控制：仅当估算缓存已自然过期（TTL 失效）、刚切换模型/系统提示、接近上下文阈值，或用户显式触发 `/shake` 时成批执行一次；热态轮次只依赖第 1 层进门前截断与第 2 层图片预处理。

| 机制 | 触发 | 行为 |
|---|---|---|
| `supersedeReads` | 同一文件被重读（且旧读取已过期，通过缓存门禁） | 清掉旧副本，只留最新 |
| `dropUseless` | 空搜索结果、超时 wait 等（通过缓存门禁，或入账前直接精简） | 替换为 `[Uneventful result elided]`（占位，不删记录） |
| `pruneToolOutputs` | 工具输出过时且可省（通过缓存门禁） | 保护最近 40k tokens（`context.reduction.protectRecentTokens`）、至少省 8k（`context.reduction.minSavingTokens`）才动手、<50 token 不动；占位 `[Output stored at local://N.log - use read to retrieve]` |

逐轮后缀守卫与 usage 锚定（T-0025）：

- **usage 归一化**：`UsageEvent.InputTokens` 在协议边界归一化为**输入总数（已含缓存）**：OpenAI Completions/Responses 的 `prompt_tokens`/`input_tokens` 本身含缓存；Anthropic 的 `input_tokens + cache_read_input_tokens + cache_creation_input_tokens` 合并为总数；Google `promptTokenCount` 已含缓存。`CacheReadTokens`/`CacheWriteTokens` 只作明细，不再二次相加；`SessionUsage.TotalTokens = input + output`（例：输入 10 含缓存 3 → total 15；非缓存 7 + 读 3 + 写 2 → 归一化 input 12、total 17）。旧 JSONL 保留历史数字不重写。
- **usage 锚定估算**：每个模型请求记录归一化输入总数（不含 output）和该请求视图最后一条消息的锚点；返回后的输出作为本轮新追加消息计入增量，后续增量不重复计算同一段输出。纯追加时 `estimate = anchor + estimate(锚点之后新增消息) + (system/tools 变化)`；compaction/reduction/图片逐出/模型切换使锚点失效，回退 `TokenEstimator.EstimateMessages(view, system) + tools`。`usage_update`、`/context`、自动压缩阈值、预摘要与 idle compaction 共用同一估算；实时 `usage_update` 用归一化 `input + output`，无实报时退回估算。
- **流完整性**：SSE 正常结束只有在协议终止信号出现时才算完成——Completions 需 `finish_reason`（`[DONE]` 后可能还有 usage 尾帧，需保留）、Responses 需 `response.completed`/`response.incomplete`、Anthropic 需 `message_delta`/`message_stop`、Google 需 `finishReason`。普通 EOF 无终止信号视为不完整流并报错，不伪造成功、不执行截断/不完整工具参数；`max_tokens` 截断时的 tool call 不执行。流已展示的文本/thinking 会以 `aborted` assistant 记录，避免重载后重复补写。等待预算区分响应头（provider timeout）与首事件（5 分钟）/流空闲（2 分钟，内部常量）；每次上游 read 单独计时，宿主写入耗时不计入空闲，用户取消优先。内部明细见 `ProviderStreamTimeoutStream.cs` 与 `SseProviderClientBaseTests`。
- **缓存后缀守卫**：比较当前视图与上次请求视图的消息指纹公共前缀；纯追加且上下文未变时跳过自动 reduction（保护 prompt cache）；仅在前缀被改写、compaction/reduction/图片逐出/模型切换后允许。自动 reduction 需预计节省 ≥ 8000 tokens（`CacheAwareGate.MinReductionSavingTokens`，可由 `context.reduction.minSavingTokens` 覆盖），且上一次自动 reduction 节省不足 8000 时不连续空转；缓存 TTL 默认 5 分钟（`context.reduction.cacheTtlSeconds`）；用户显式 `/shake` 不受限。
- **空闲 30min flush**：`TimeProvider` 可注入；空闲且无活跃 turn 满 30 分钟清理 pre-summary 缓存、丢弃 usage 锚点与上次请求指纹，下一次 turn 重新计算估算（后台 ticker 与下一轮入口惰性触发，重复 tick 只触发一次）。

## 第 4 层：shake（零模型调用，渐进）

- 顺序：先删 dead-weight（无用内容）→ 大工具输出 → 大代码/XML 块 → 旧 reasoning（thinking）块，替换为可恢复的 `local://N.log` 溢出引用（必要处带“可用 read 取回”提示）。
- 保护：最近 20k tokens、ask/技能结果；自动 shake 同样走缓存门禁，节省不足时跳过（不制造碎片）。
- 手动：`/shake [elide|images|thinking|16k|4k]` 强制执行（忽略缓存门禁）；`16k` / `4k` 预设把最近保护设为 16000 / 4000 tokens；`/shake` 在自动方法列表里排第 4。
- 增强（T-0027）：大工具入参（序列化 > 2000 字节）折叠为 `[tool args omitted: N bytes]`；长 fenced code block（> 4000 字节）折叠保留首尾 1000 字节 + `[… N bytes elided …]`（均限 elide / 默认模式）；自动模式按消息与最新用户消息的词项重叠 + recency 评分排序，优先改写相关性最低的旧消息。
- 保护：`skill://` 资源读取结果带 `<!-- skill:<name> -->` 标记，L1 截断与 reduction 计划（含大入参/大输出折叠）一律跳过。
- 记录：以 reduction 条目追加到当前分支，会话原文不动。

### 跨 Provider 回放不变量（防止上游 400）

回放 reduction 生成发往模型的消息序列时，必须强制满足：
1. **工具调用成对合法**：绝不删除带对应 `tool_result` 的 `tool_use`（反之亦然）；修剪只替换 `tool_result` 正文为占位文本或 `local://N.log` 引用。
2. **思考块安全边界**：Anthropic 启用 extended thinking 时的签名 `thinking`/`redacted_thinking` 块与 OpenAI Responses API 的 encrypted reasoning item，仅允许在**已完成的历史 assistant turn** 上整段剥离，绝不在当前工具循环的未完成 turn 中截断或局部修改。

## 第 5 层：soft compaction（调模型一次）

| 参数 | 默认 | 说明 |
|---|---|---|
| `compaction.auto` | true | 自动触发 |
| `compaction.keepRecentTokens` | 20000 | 保留最近原文 |
| 触发阈值 | `window − max(16384, 15% of window)` | 封顶 690,000 tokens（`maxTokens`） |
| 预留 | `reserveMinTokens: 16384`, `reservePercent: 15` | 对应 `Auto-compact buf` |
| 时机 | 工具循环内部阶段也检查；可后台预启动摘要，到阈值接入 | |
| 配置指令 | `compactionInstructions`（omp 有） | 摘要提示 |
| 预摘要 | `compaction.preSummary: true`, `preSummaryAtPercent: 0.8` | turn 结束空闲时达到阈值 80% 即后台摘要缓存；下一轮到阈值直接落 `compaction` 条目（不再调模型），上下文变化则丢弃缓存 |
| idle compaction | `compaction.auto: true` | 无活跃 turn、距上次模型请求 ≥ 300s（`compaction.idle.afterSeconds`）且估算上下文 ≥ `min(window, 200_000)`（`compaction.idle.thresholdTokens`）时触发一次 `method: "idle"` 压缩（受冷却约束，失败只记 trace；下一轮入口或空闲 ticker 触发；两个键任一为 0 即关闭） |
| agent 主动压缩 | 内置工具 `compact` | 模型在上下文约 60%+ 或有任务边界时主动调用：`compact({focus?, keep?, forNext?, notes?})`；工具只登记请求并返回 ack，压缩在**下一模型步开头**（本批工具结果全部落盘后）以 `method: "agent"` 执行，每 turn 最多一次；估算用量低于 `trigger × compaction.agentCompactMinRatio`（默认 0.5）时**直接跳过**并返回非错误提示让模型继续，不调摘要模型（提示文案按实际比率与 trigger 值渲染）。`keep` 喂给摘要器“必须原样保留”；`forNext` 给摘要加权；`notes` 原样放在摘要消息后（`## Notes for next steps`），下次压缩时作为 `<previous-notes>` 传给摘要器吸收；请求尾部附 `<context-usage>` 临时消息（不入库、不进锚点/指纹）；system prompt 与工具描述明确“何时不要调用”（低用量、增量小修改中途、同一任务反复调用）；`ask` 模式下 `compact` 动作自动放行 |
| 冷却与摘要上限 | `compaction.cooldownSteps: 3`、`compaction.summaryMaxTokens: 16384` | 自动压缩（含失败/进度不足/被拒）后跳过后续自动压缩的步数；摘要输出上限（`min(floor(0.8 × reserve), summaryMaxTokens)`） |

- Orca 侧事件：`compaction_update`（开始/结束）与 `compaction_summary_chunk`（摘要流）；回执文本格式见 orca-compat（`compaction failed:`、`tokensBefore/tokensAfter`）。

## 第 6 层：不实现（留档）

- **snapcompact**：把旧历史渲染成密集位图喂给视觉模型 — 需要字体渲染 + 视觉模型成本，不做。
- **remote / provider 原生压缩**：依赖 provider 特性，不做。
- **Stencil Spotlight**：云服务，不做。
- **read.summarize / tree-sitter 结构摘要**：v0 不做；如以后做，只做读文件时的结构摘要（不引入 LSP）。

## 会话存储格式（JSONL v2）

```
~/.config/wait/sessions/<encoded-cwd>/<sessionId>.jsonl
~/.config/wait/sessions/<encoded-cwd>/blobs/<sha256>
~/.config/wait/sessions/<encoded-cwd>/logs/N.log
```

- **首行 header**：`{"type":"session","version":2,"id","timestamp","cwd","title","titleSource","model"}`；`timestamp` 为 ISO-8601 UTC。
- **后续条目统一信封**：`{ "type", "id", "parentId", "timestamp" }`，`parentId` 指向上一条条目（首条为 `null`）；每行 `utf8\n` 单次追加写入。
- **条目类型**：
  - `message`：`role` 为 `user` / `assistant` / `toolResult`；`content` 为 parts 数组（`text`、`thinking`、`toolCall`、`image`）。`toolResult` 是独立 message（带 `toolCallId`/`toolName`/`isError`），不是 part。assistant 额外带 `api`、`provider`、`model`、`usage`（`input`/`output`/`cacheRead`/`cacheWrite`/`totalTokens`）与 `stopReason`（`stop` / `toolUse` / `aborted` / `length` / `error`）。
  - `model_change`：`{ "model", "effort" }`；`title_change`：`{ "title", "source":"auto"|"user" }`；`model_usage`：侧调用审计（`purpose`、`model`、`usage`、`durationMs`），重建对话时忽略。
  - `compaction`：`{ "summary", "notes"?, "firstKeptEntryId", "targetEventIds", "tokensBefore", "tokensAfter", "method":"manual"|"auto"|"pre-summary"|"idle"|"overflow"|"agent" }`；历史视图 = 摘要消息（+ 可选 `## Notes for next steps` 原文）+ 从 `firstKeptEntryId` 起的保留尾部。
  - `reduction`：`kind`/`targetEventIds`/`replacementText`/`replacementRef`/`dropPartKinds`/`tokensBefore`/`tokensAfter`；回放时按序重写当前窗口。
- **图片外置**：`image` part 只存 `mimeType`/`blob`（sha256）/`bytes`，字节存于 `<sessionDir>/blobs/<sha256>`（内容寻址、写一次、同内容去重）；加载消息时按 sha256 读回。
- **容错**：未知 `type`、坏 JSON / 半行跳过并记入 `LoadWarnings`；文末缺换行时追加前自动补 `\n`。
- **向后兼容**：首行为旧 v1 `{"type":"meta",...}` 的会话仍可 `Open`/`session/load`，旧平铺 `message`/`tool_result` 在内存中转换为 v2 模型；新写入一律为 v2。
- 溢出日志 `logs/N.log`（`local://N.log` 对应）只增不改；`read` 解析 `local://` 时强制校验文件名匹配 `^\d+\.log$`（拒绝 `..` 与任何路径分隔符），仅限读当前会话目录，且默认免权限弹窗。

## Token 估算

- 优先用模型返回的 usage；没有时按 `chars/4`（英文）与 UTF-8 字符数混合估算；`countTokens` 类精确分词 v0 不做（不引 heavy tokenizer）。
