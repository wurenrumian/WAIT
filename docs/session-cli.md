# 会话 CLI 与只读访问

会话根目录解析：`--root <dir>` > `WAIT_SESSION_DIR` > `~/.config/wait/sessions`。
默认布局：`<root>/<encoded-cwd>/<sessionId>.jsonl`、`<encoded-cwd>/blobs/<sha256>`、`<encoded-cwd>/logs/N.log`、
`<root>/.locks/<sessionId>.lock`、`<root>/.trash/<sessionId>-<timestamp>/`、`<root>/.corrupt/<sessionId>-<timestamp>/`。
会话 JSONL 格式见 [context-policy](./context-policy.md#会话存储格式jsonl-v2)。

## 只读查看

```sh
w8 session list [--json] [--root <dir>] [--cwd <path>] [--limit N]
w8 session show <id> [--json] [--root <dir>] [--limit N] [--raw]
w8 session export <id> [--format json|markdown] [--output <file>] [--root <dir>]
w8 session search <query> [--json] [--root <dir>] [--limit N] [--cwd <path>]
```

- `list`：按 `updatedAt` 降序；列 `id/title/cwd/createdAt/updatedAt/model/messageCount/toolCalls.total/sizeBytes/locked`（TSV 表头 `MSGS\tTOOLS\tBYTES`）。`--json` 输出 `{ root, sessions: [...] }`，每项含 `toolCalls` 统计。
- `show`：人读摘要（header、消息/usage/stopReason/thinking/toolCall/工具结果/compaction/reduction，不打印图片 base64；`ToolCalls`/`ToolKinds` 行汇总工具调用次数）；`--limit` 只显示最后 N 条消息（工具统计始终覆盖整个会话）；`--raw` 打印原 JSONL；`--json` 输出 `{ header, messageCount, sizeBytes, locked, warnings, entries, toolCalls }`。
- 工具调用统计 `toolCalls`：`{ total, byTool: [{ name, count }], byKind: [{ name, count }] }`，按次数降序、同次数按名称序号排序；统计模型发出的工具调用（assistant `toolCall` 内容部件；legacy v1 `toolCalls` 数组同样计入），`byKind` 用与 ACP `tool_call.kind` 一致的五类 `read/edit/execute/search/fetch/other`（`write` 归 `edit`，`glob/grep/websearch` 归 `search`，MCP 与未知工具归 `other`）。
- `export`：只读；`--format json`（默认，`{ header, messages, compactions, reductions, warnings }`）或 `markdown`；`--output` 写文件，否则 stdout。
- `search`：在 title + 文本消息/tool 结果文本中大小写不敏感子串搜索（不搜 thinking/base64）；坏行产生 warning 不崩。
- 坏 JSONL 行不会导致失败：`SessionStore.Open` 的 `LoadWarnings` 出现在 `show`/`export` 的 warnings 与 `search` 的 `warnings` 中。

## 只读选择器 `wait://session/*`

`read` / `grep` 的 `path` 支持：

- `wait://session/current`：当前会话（`ToolInvocation.SessionId`）。
- `wait://session/<id>`：指定会话。

会话 id 必须是单一安全路径段（拒绝 `/`、`\`、`..`、`?`、`#`、控制字符）。`read` 在渲染 transcript 上沿用 offset/limit/行截断/分页；`grep` 在渲染文本上沿用 regex/literal、caseSensitive、context、limit。渲染包含 header、`## message <n> [role]`（text/thinking/toolCall/工具结果/图片占位）、`## compaction`、`## reduction`、`## title_change`/`## model_change`/`## model_usage`。权限 action 保持 `read`/`grep`，`read` 的 resource 保持原始 `wait://...`（不触发 `external_directory`）。

## 管理命令

```sh
w8 session rename <id> <title> [--root <dir>]
w8 session rm <id> [--purge] [--yes] [--root <dir>]
w8 session prune [--dry-run] [--yes] [--json] [--root <dir>] \
  [--retention-days N] [--max-per-directory N] [--max-total-mb N] [--trash-retention-days N]
w8 session check [--fix] [--json] [--root <dir>]
```

- `rename`：向会话追加 `title_change`（source=manual）；标题 trim 后不能为空、最长 200 字符；活跃锁会话 → busy（退出码 1）。
- `rm`：默认软删：`<id>.jsonl` 移入 `<root>/.trash/<id>-<timestamp>/` 并写 `meta.json`（id/originalPath/deletedAt/sizeBytes）；`--purge` 永久删除会话文件并清理锁。未给 `--yes` 时：TTY 交互读 `y/N`，非交互直接报错退出码 2。活跃锁会话拒绝（stale 锁可忽略并清理）。
- `prune`：按配置 `sessions` 与 CLI 覆盖执行：
  - `retentionDays`：超过 N 天（按文件 `updatedAt`）的会话软删到 `.trash/`。
  - `maxPerDirectory`：按 `header.cwd` 分组，最多保留 N 个最新会话（活跃锁会话占名额但不会被删）。
  - `maxTotalMB`：会话文件总字节超过 N MB 时从最旧开始软删直到达标。
  - `.trash/` 超过 `trashRetentionDays` 的条目永久删除；孤儿 blob（无会话引用且 age > 1 天）、孤儿 log（无 `local://N.log` 引用且 age > 1 天）删除。回收站保留期内的日志按 `meta.json.originalPath` 归属原目录并继续计入引用；本次计划软删的会话在移入回收站前也计入引用。任一引用扫描不完整时跳过该目录附件清理并 warning；执行阶段重新扫描引用后才删除 blob/log（锁失败/会话变化/未完成移动不会沿用旧计划）。
  - `--dry-run` 只输出计划（`--json` 字段 `dryRun/freedBytes/trashedBytes/actions/warnings`）；`freedBytes` 是实际释放的磁盘字节（过期回收站/孤儿附件），`trashedBytes` 是移入回收站的逻辑会话字节。非 `--dry-run` 非交互需 `--yes`。
  - `sessions.pruneOnStart=true` 且任一 limit 开启时，`w8 acp` 进入协议前自动执行一次 prune（无需 `--yes`，失败仅 trace）。
- `check`：逐行校验 v2 JSONL（JSON 可解析、首行 header 且 version=2、header id 与文件名一致、条目 id/parentId 链、message role/content、compaction summary）。`--json` 输出 `{ ok, sessions, issues: [{ sessionId, file, line, message }] }`；退出码 0 全好 / 1 有问题。`--fix` 将损坏会话 `.jsonl` 移入 `<root>/.corrupt/<id>-<timestamp>/`（附 `meta.json`），健康会话不动。
- 退出码：0 成功；1 运行错误/not found/busy/check 有问题；2 用法错误/需要确认。

## 会话锁

- 文件：`<root>/.locks/<sessionId>.lock`，JSON `{ pid, startedAt, host, sessionId }`。
- `SessionRuntime.OpenAsync`（new 与 load 分支）获取锁；`DisposeAsync` 仅删除自己写下的锁（pid + sessionId + startedAt 匹配）。
- 争用：持有者 pid 存活且 `startedAt` 在 `DefaultStaleTimeout`（60s）内 → 失败，ACP 抛 `session_busy`（-32003）。
- stale 接管：pid 不存在，或 `startedAt` 超过超时（运行时空闲循环会刷新心跳）→ 原子重置锁。
- 只读命令（`list/show/export/check/search`）不拿锁；`rename`/`rm`/`prune` 检查锁并跳过/拒绝活跃会话。
