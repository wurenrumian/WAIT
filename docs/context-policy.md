# 上下文节省策略（照搬 omp 的分层）

来源：omp 文档 `docs/compaction.md`、`docs/settings.md` 与本机 config（727 键）核对；默认值均为 omp 默认。

核心原则：**原始内容永不改写**。所有修剪都记成会话里的 reduction 条目，回放时生效；切到旧分支（如 `/tree`）时缩减自然不生效。溢出物可再被 `read` 读回（`local://N.log`）。

## 第 1 层：工具输出进门之前

| 项 | 默认 | 说明 |
|---|---|---|
| `read` 默认行数 | 300 行 | 超过只给前 300 行 + 提示；完整文件可再读指定范围 |
| `read.summarize`（代码结构摘要） | omp 开 | **v0 不做**（依赖 tree-sitter）；用行数上限代替 |
| shell 输出每行 | ≤768 字符 | 超长行截断 |
| shell 输出体积 | >50 KB 落盘 | 内联只留头 20 KB + 尾 20 KB / 500 行，中间给 `local://N.log` |
| grep 默认上限 | 300 条（omp 默认） | 超出提示扩大范围/改模式 |

## 第 2 层：图片

| 项 | 默认 | 说明 |
|---|---|---|
| `images.noAutoResize` | false | 自动缩放 |
| 缩放阈值 | >1568 px 或 >500 KiB | 按 1568 长边等比缩放，编码后 ≤500 KiB（JPEG/WebP，按模型能力） |
| `images.evictionStep` | 0.25 | 超 provider 图片数上限时按 25% 步进淘汰最旧图片（避免每来一张就破坏 prompt cache）；0 = 只丢超出数 |
| `images.blockImages` | false | true 时从不发图给模型 |
| `images.describeForTextModels` | — | 文本模型：用 vision 模型先描述再喂；v1 可选 |
| `read image?q=` | — | 走 vision 角色（v1 可选） |

实现：图片存盘为压缩 blob，发送时逐张解码（1568² RGBA ≈ 10 MB/张峰值，一次一张）。Windows 用 WIC。

## 第 3 层：缓存感知的成批修剪（零模型调用）

**缓存门禁（Cache-Aware Gate）**：任何会改写已发送历史前缀的 reduction 都会导致该点之后的 LLM prefix prompt cache 失效。因此第 3 层的全部三项策略**不在缓存热态下每轮改写前缀**，而是统一受同一门禁控制：仅当估算缓存已自然过期（TTL 失效）、刚切换模型/系统提示、接近上下文阈值，或用户显式触发 `/shake` 时成批执行一次；热态轮次只依赖第 1 层进门前截断与第 2 层图片预处理。

| 机制 | 触发 | 行为 |
|---|---|---|
| `supersedeReads` | 同一文件被重读（且旧读取已过期，通过缓存门禁） | 清掉旧副本，只留最新 |
| `dropUseless` | 空搜索结果、超时 wait 等（通过缓存门禁，或入账前直接精简） | 替换为 `[Uneventful result elided]`（占位，不删记录） |
| `pruneToolOutputs` | 工具输出过时且可省（通过缓存门禁） | 保护最近 40k tokens、至少省 20k 才动手、<50 token 不动；占位 `[Output truncated - N tokens]` |

## 第 4 层：shake（零模型调用，渐进）

- 顺序：先删 dead-weight（无用内容）→ 大工具输出 → 大代码/XML 块 → 旧 reasoning（thinking）块，替换为可恢复的 `local://N.log` 溢出引用（必要处带“可用 read 取回”提示）。
- 保护：最近 20k tokens、ask/技能结果；自动 shake 同样走缓存门禁，节省不足时跳过（不制造碎片）。
- 手动：`/shake [elide|images|thinking]` 强制执行（忽略缓存门禁）；`/shake` 在自动方法列表里排第 4。
- 记录：以 reduction 条目追加到当前分支，会话原文不动。

### 跨 Provider 回放不变量（防止上游 400）

回放 reduction 生成发往模型的消息序列时，必须强制满足：
1. **工具调用成对合法**：绝不删除带对应 `tool_result` 的 `tool_use`（反之亦然）；修剪只替换 `tool_result` 正文为占位文本或 `local://N.log` 引用。
2. **思考块安全边界**：Anthropic 启用 extended thinking 时的签名 `thinking`/`redacted_thinking` 块与 OpenAI Responses API 的 encrypted reasoning item，仅允许在**已完成的历史 assistant turn** 上整段剥离，绝不在当前工具循环的未完成 turn 中截断或局部修改。

## 第 5 层：soft compaction（v1，调模型一次）

| 参数 | 默认 | 说明 |
|---|---|---|
| `compaction.auto` | true | 自动触发 |
| `compaction.keepRecentTokens` | 20000 | 保留最近原文 |
| 触发阈值 | `window − max(16384, 15% of window)` | 封顶 690,000 tokens（`maxTokens`） |
| 预留 | `reserveMinTokens: 16384`, `reservePercent: 15` | 对应 `Auto-compact buf` |
| 时机 | 工具循环内部阶段也检查；可后台预启动摘要，到阈值接入 | |
| 配置指令 | `compactionInstructions`（omp 有） | 摘要提示 |
| 预摘要 | `compaction.preSummary: true`, `preSummaryAtPercent: 0.8` | turn 结束空闲时达到阈值 80% 即后台摘要缓存；下一轮到阈值直接落 `compaction` 条目（不再调模型），上下文变化则丢弃缓存 |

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
  - `compaction`：`{ "summary", "firstKeptEntryId", "targetEventIds", "tokensBefore", "tokensAfter", "method":"manual"|"auto"|"pre-summary"|"idle"|"overflow" }`；历史视图 = 摘要消息 + 从 `firstKeptEntryId` 起的保留尾部。
  - `reduction`：`kind`/`targetEventIds`/`replacementText`/`replacementRef`/`dropPartKinds`/`tokensBefore`/`tokensAfter`；回放时按序重写当前窗口。
- **图片外置**：`image` part 只存 `mimeType`/`blob`（sha256）/`bytes`，字节存于 `<sessionDir>/blobs/<sha256>`（内容寻址、写一次、同内容去重）；加载消息时按 sha256 读回。
- **容错**：未知 `type`、坏 JSON / 半行跳过并记入 `LoadWarnings`；文末缺换行时追加前自动补 `\n`。
- **向后兼容**：首行为旧 v1 `{"type":"meta",...}` 的会话仍可 `Open`/`session/load`，旧平铺 `message`/`tool_result` 在内存中转换为 v2 模型；新写入一律为 v2。
- 溢出日志 `logs/N.log`（`local://N.log` 对应）只增不改；`read` 解析 `local://` 时强制校验文件名匹配 `^\d+\.log$`（拒绝 `..` 与任何路径分隔符），仅限读当前会话目录，且默认免权限弹窗。

## Token 估算

- 优先用模型返回的 usage；没有时按 `chars/4`（英文）与 UTF-8 字符数混合估算；`countTokens` 类精确分词 v0 不做（不引 heavy tokenizer）。
