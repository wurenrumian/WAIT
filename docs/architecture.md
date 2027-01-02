# 架构

## 形态

单进程 `w8.exe`（.NET 10 NativeAOT，win-x64 起）：

- `w8 acp`：作为 ACP server 在 stdio 上跑 JSON-RPC 2.0（NDJSON：一行一条 UTF-8）。由 Orca 通过「自定义 ACP agent」注册拉起（通用 ACP 方言）。
- 其它子命令：`w8 doctor`（shell/依赖探测）、`w8 config dump|schema`、`w8 memory`（打印工作集/私有字节/GC/JS 堆，供内存门禁）、`w8 bench`（四场景内存基准）、`w8 session <list|show|export|search|rename|rm|prune|check>`、`--version`（打印版本号）。
- 进程模型：一个会话一个子进程（Orca 启动）。stdin/stdout **只走 ACP 帧**，诊断日志只能去 stderr 或文件；stdout 污染 = 协议损坏。协议层采用**全双工异步消息环**（独立 reader loop + pending request map + cancellation），避免 `session/request_permission` 等待审批期间阻塞 `session/cancel` 导致死锁。
- 退出/取消：`session/cancel` 中断在途 HTTP 流与等待中的权限/工具任务；子进程（shell、MCP）经 Job Object 随父进程退出。请求处理器在 reader loop 内**同步启动**（`session/prompt` 先登记 turn 再异步等待），随后才处理下一帧 `session/cancel`，避免取消先于回合登记的竞态。
- 优雅退出：stdin EOF、stdout 断管（EPIPE 写失败）或 Ctrl+C/SIGTERM 均走同一有界关闭路径 —— `JsonRpcPeer` 先标记 closed 并取消在飞请求/处理回调，`SessionManager.ShutdownAsync(3s)` 拒绝新帧、取消活动 turn（含 probe）、限时等待 prompt 处理收敛，再并发 dispose 各 `SessionRuntime`（取消 pre-summary/idle、写一次 `session_exit` 并 flush、释放会话锁、释放 MCP），`w8 acp` 以退出码 0 结束；stdout 写失败不抛未处理异常。
- 后台服务场景：stdin 未 EOF 时进程保持服务（空转 ticker 只做 idle flush/compaction/锁心跳，不主动退出），进行中的 turn 与挂起的 `session/request_permission` 保持等待，供 Orca 后台服务/relay 重连后补发回复。

## 崩溃恢复（T-0035）

- 追加型 v2 条目：`tool_execution_start`（工具执行前写入，含 `toolCallId`/`toolName`/`startedAt` 与脱敏 `args:{command?,path?}`）与 `session_exit`（`reason`/`kind`/`recordedAt`/`pendingToolCalls?`，关闭时写入并 flush 到磁盘）。两类条目只作审计/恢复，`BuildRawMessages` 忽略，不进入模型历史。
- 加载修复：`SessionStore.Open` 保持只读容忍（未知条目/缺失字段/半行跳过）；`SessionRuntime.OpenAsync`（`session/load` 路径）获取锁后调用 `SessionRepair.RepairIfNeeded`：若尾部存在未完成 tool call、未回答的 user 或 toolResult，则 append-only 补合成 `toolResult`（`isError:true`，`[Tool execution interrupted by process exit]`）与 `stopReason:"aborted"` 的合成 assistant 消息（`[Previous w8 process exited before completing the turn.]`），保证 `ReductionReplayer.ValidateInvariants` 通过且不重放已中断工具；修复幂等（完成尾部不再触发）。随后 `SessionRepair.CloseInterruptedRuns` 对已受理（`run_batch`）但无终态（`run_terminal`）的子代理 Run 补一条 `interrupted`/`process_interrupted` 终态，只记录事实、不重派执行。
- 锁与检查：`w8 session check` 报告未完成 turn 与 stale 锁；`check --fix` 调用同一修复逻辑并清理 stale 锁（保留活跃锁）；`prune` 清理 stale 锁；崩溃后死 pid/过期锁由 `session/load` 自动接管。

## 分层

| 层 | 语言 | 职责 |
|---|---|---|
| 协议 / 编排 / v0 系统原语 | C# (.NET 10, NativeAOT) | ACP 全双工 JSON-RPC 帧层与状态机；配置加载（JSONC、分层合并、`$schema` 校验）；模型客户端（HttpClient + SSE 流式：OpenAI Completions / OpenAI Responses / Anthropic / Google）；上下文策略（截断、冷恢复与手动 shake、compaction、token 预算）；MCP 客户端（stdio + Streamable HTTP，lazy）；权限规则引擎；会话 JSONL + reduction 条目；Orca 方言层与 Magpie 只读兼容导入；v0 系统原语（Win32 `LibraryImport`：Job Object、原子替换、WIC 图片缩放、`SearchValues`/正则 grep）；code-mode（Jint） |
| 可选原生热点（按需下沉） | C++（C ABI 库，按基准触发） | 当四场景内存或延迟压测证明 C# 实现不达标时，再通过既定接口下沉 grep/PCRE2 JIT 或跨平台图片编解码（macOS ImageIO / Linux libjpeg-turbo）；Windows 侧强制使用 MSVC / `clang-cl`，**禁止混用 MSYS2 MinGW 工具链与 NativeAOT MSVC CRT** |

边界规则：若引入 C++ 核心库，只暴露纯 C ABI（UTF-8 `char*` + 长度 + 回调表），不跨层传协议对象；输出走回调/句柄流式回传；C++ 线程回调 C# 经 pinned delegate/GCHandle；每平台按 RID 打包。NativeAOT 不支持 C++/CLI，只走纯 C ABI + `LibraryImport`。

## C# 直调原生 API vs 独立 C++ 核心的取舍

- 全平台采用纯 C# (.NET 10 NativeAOT) + 按 OS 选择的原生/托管原语（`PlatformServices` 工厂，利用 `OperatingSystem.IsWindows()/IsMacOS()` 编译期裁剪，每个 RID 只保留自身后端）：
  - **进程树 (`IProcessRunner`)**：Windows 走 Win32 Job Object（`Win32JobProcessRunner`）；Linux/macOS 走 `posix_spawnp` + `POSIX_SPAWN_SETPGROUP` 独立进程组 + `kill(-pgid, SIGTERM/SIGKILL)`（`PosixProcessRunner`）。
  - **图片编解码 (`IImageCodec`)**：Windows 走 WIC（`Win32WicImageCodec`）；macOS 走原生 `ImageIO` + `CoreGraphics`（`MacImageIoCodec`，零外部依赖）；Linux 走纯托管 `StbImageSharp` + `StbImageWriteSharp` + 区域均值缩放（`StbImageCodec`，零 `.so` 依赖）。
  - **原子写 (`IAtomicFileStore`)** 与 **搜索 (`ISearchEngine`)**：`AtomicFileStore`（Windows 带共享冲突重试，Unix 底层即原子 `rename(2)`）与 `ManagedSearchEngine`（跨平台纯托管）。
- 关键热点统一抽象在 `IProcessRunner`、`ISearchEngine`、`IImageCodec` 接口后；跑完四场景内存/性能基准后，**仅把实测不达标的热点下沉到 C++**（或未来接 ConPTY 时启用）。
- 协议、JSON/YAML、HTTP、策略、编排一律留在 C#。

## 内存纪律

- GC 配置：ServerGC off、ConcurrentGC off、`System.GC.ConserveMemory=5`（数值为起点，实测再调）。
- 流式 JSON：`Utf8JsonReader`/`Utf8JsonWriter` + Source Generator；不整棵树常驻。
- 会话原始 JSONL 在磁盘；内存只留当前窗口 + reduction 元数据；工具输出 >50 KB 立刻落盘（头尾内联）。
- 图片：压缩包存盘，发送时逐张解码（1568² RGBA ≈ 10 MB/张峰值），一次只解一张。
- MCP server 是外部子进程（实测 ~30 MB/个）：按需启动 + 空闲回收；v0 限制同时启用数量。
- Shell：每次起、Job Object 杀进程树、不常驻；实测 Git Bash 8.3 MB、`cmd /c` 9.8 MB、`pwsh` 90.8 MB、`powershell.exe` 74.5 MB。

## Shell 策略

- `shell: "auto"` 默认：
  - **Windows**：`pwsh`（PATH 中或 `%ProgramFiles%\PowerShell\7\pwsh.exe`）→ Git Bash（固定探测 3 个 Git 路径，`bash --version` 含 `msys`/`cygwin`，排除 `System32\bash.exe` WSL 启动器；设 `MSYS_NO_PATHCONV=1`、`MSYS2_ARG_CONV_EXCL=*`）→ `powershell.exe`（PATH 中或 `%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe`）→ `cmd`（ComSpec）。
  - **Linux / macOS**：优先采用 POSIX 兼容的 `$SHELL`（`bash`/`zsh`/`sh`，自动跳过 `fish`/`csh` 等非 POSIX 交互 shell 以免命令语法炸裂），否则依次回落 `bash` → `zsh` → `/bin/sh`（`-c`）。
- 显式配置可指定 Windows 的 `cmd` / `powershell` / `pwsh` / `git-bash`、Unix 的 `bash` / `zsh` / `sh` / `pwsh` 或任意绝对路径（`git-bash` 用同一套 3 路径探测，找不到报错要求设 `shell.path`）。
- shell 权限规则对复合命令按段求值（见 [config-spec](./config-spec.md) 匹配算法）：在引号外切 `&&` `||` `;` `|` `&` 换行与括号，命令替换 `$(...)`/`@(...)`/`<(...)`/`>(...)`/反引号内的命令也单独求值；取最严（deny > ask > allow），allow 规则不能跨控制运算符整串放行；前导 `NAME=value` 赋值对 deny/ask 规则可见，但不会放宽 allow；无法可靠切分（未闭合引号/替换等）则降级 `Ask`。
- 工具名 `shell`（不叫 bash）；system prompt 里声明当前 shell 种类，模型按对应语法写命令。
- 无 PTY：管道执行一次性命令；PTY 留作以后需要交互式工具时再评估（C++ 核心接 ConPTY）。

## 系统提示（system prompt，对标 omp，T-0043）

- `Session/PromptTemplate.cs`：Jinja 子集模板引擎（`{{ 路径 | filter }}`、`if/elif/else`、`for ... sep`、`and/or/not/in/==/!=`、`??`、`default/join/verbatim`；整行块标签吞换行、渲染后压空行；用户模板宽松、内置模板严格）。
- `Session/Prompts/*.md`（EmbeddedResource）：`system-prompt.md`（工程/性格/技能/内部 URL/工具策略/探索/工作流/交付，内容由 omp 改写为 w8 工具集与能力）、`custom-system-prompt.md`（自定义提示词替换块 0）、`project-prompt.md`（尾部 `<project-context>`）。
- `Session/SystemPromptSources.cs`：指令文件（用户全局 → 项目祖先 → `instructions`）、`@path` 引入、段落包含去重、`SYSTEM.md`/`SYSTEM_TEMPLATE.md`/`APPEND_SYSTEM.md` 覆盖发现。
- `Session/SystemPromptBuilder.cs`：组装数据（OS/cwd/shell/工具名/skills/MCP/commands/内部 URL/上下文文件/append）→ 渲染基础块 + 尾部 `<project-context>`；静态块在前、动态内容在尾以复用跨会话 prompt cache 前缀。优先级：当前 agent `prompt/system` > 发现的 `SYSTEM.md` > `SYSTEM_TEMPLATE.md` > 内置模板；用户模板失败/为空回退内置并记 warning（trace `prompt`）。

## code-mode

- 动机：工具（尤其 MCP）多时逐个暴露 JSON schema 吃上下文；改为 `mcp_search`（按需查工具签名）+ `code_execute`（沙箱里跑 JS，调用注入绑定 `mcp.<server>.<tool>(args)`，支持 await）。
- 引擎：C# 侧 Jint（纯托管解释器，无 `Reflection.Emit`；限额 API：TimeoutInterval / MaxStatements / MemoryLimit / 递归）。接口 `ICodeEngine` 留替换（将来可换子进程 V8/QuickJS）。
- NativeAOT 绑定约束：**禁止把动态 CLR 对象直接通过反射 interop 暴露给 JS**（NativeAOT trimming 易失效）；改用 Jint 原生 `ObjectInstance` / `ClrFunction`（纯 `JsValue`）手工构造 `mcp.<server>.<tool>` 树；并将 `CancellationToken` 透传进每个异步 MCP 调用，防止远端 I/O 挂起绕过语句超时。
- 绑定行为：console.log 截断；输出走同一套溢出/截断管线；每次 MCP 调用发子 `tool_call` 事件。
- 配置：`codeMode: { enabled, engine: "jint", targets: "mcp", timeoutMs: 30000, memoryLimitMb: 64, maxOutputTokens: 4000, maxDirectToolsPerServer: 12, maxDirectSchemaTokens: 8000 }`；`enabled` 三态（`null`=auto：仅当有 MCP 工具被延迟时注册 code-mode 工具；`false`=从不延迟）。
- 按需暴露（T-0046）：超过工具数阈值或 schema token 预算的 MCP server 用 `ToolRegistry.RegisterDeferred` 注册——`TryGet` / code-mode 可调用，但不出现在模型顶层工具列表（`All`/`ToSpecs`）；`ToolExecutionPipeline` 顶层调用只认可见工具，`ExecuteSubToolAsync` 仍走全量注册表并经权限检查。

## 前台工具进度（T-0081）

- `ToolUpdate` 在 Running/Finished 之外新增 `Progress` 快照（`Stage`/`ElapsedMs`/`Lines`/`Bytes`/`Preview`）与标题覆盖；`ToolUpdate.RunningProgress` 只发 `tool_call_update` + `status:"in_progress"`，不伪造 `ToolResult`。
- `ShellTool` 把 `IProcessRunner` 已有的行回调接到 `IToolProgress`：回调只更新计数/有界尾部并调用非阻塞 `Report`；无消费者（宿主未实现 `IToolProgressHost`）时不创建计时器或尾部缓冲，`ToolInvocation.Progress` 为 null。
- `ToolProgressReporter` 在会话侧合并：每 250 ms 最多发一次变化快照，静默 5 s 后只刷新耗时；终态前先停止计时器并丢弃过期快照，保证同一工具卡片的终态是最后一帧。进度不进入模型上下文、不追加 JSONL、不触发用量估算。
- 投影：ACP `AcpToolDisplay` 优先用进度标题（阶段/耗时/行数/字节）并可按 `runtime.toolProgress.preview:true` 带脱敏尾部预览（`ToolProgressRedactor` 处理 Bearer/key=value/常见 token；最多 4 KiB，默认关闭）；HTTP `RuntimeEvent` 在 `tool_call_update` 上附带 `stage/elapsedMs/lines/bytes/preview`。`runtime.toolProgress.previewMaxBytes` 钳制 0..4096。

## 只读子代理（task，T-0082）

- 配置：`runtime.subagents`（默认关闭）显式启用并给出 `allowedAgents`；只有 `mode: subagent|all` 的可用角色可派发。启用/角色清单/角色定义/模型与上限取受信层（user/overlay/managed，项目层被排除后加载的受信快照），有效配置只能收窄（更小的 allowedAgents/上限/禁用）；项目层无法启用、改写角色提示/工具/模型或切换数据接收方。未指定模型的角色继承父当前模型；显式模型不可用则派发失败，不静默换供应商。
- 固定只读边界：子代理最终工具集 = `{read,glob,grep}` ∩ 父当前可见 ∩ 角色允许（空集不回退，不因写入工具参数或角色列出写入而放宽）。独立 `SubagentSandboxTool` 拒绝虚拟 URI（`wait://`/`local://`/`skill://` 等）、工作区外路径（含链接解析后越界）、会话存储/审批文件/`~/.config/wait`/`~/.omp`/`~/.ssh`/`~/.aws`/`~/.gnupg` 与工作区 `.wait`、不安全 search 模式；未知工具名（含 write/edit/shell/MCP/task）在派发前与每次调用前都被拒绝，不进入审批。子代理没有进程启动、Code Mode、MCP 延迟绑定、网络请求、持久授权或再派发能力；只有父代理可以写入。
- 上下文隔离：子代理是自己的独立内存模型循环（不建会话文件/锁/顶层会话记录），系统提示只有固定只读约束 + 角色 `prompt`，用户消息只含共享 `context` 与本项 `task`；不复制父历史/思考/图片/凭据/技能目录；工具结果截断到有界长度，图片丢弃并注明；独立压缩不适用（步骤/超时封顶）。
- 两道权限门：`task` 工具在整批校验通过后按 `subagent` 动作 + 角色名逐项请求父权限（`task: <role> (<name>) · model=<id> · read-only workspace`，审批参数只含 name/agent/model/scope/任务摘要），被拒或预算不足时零启动。每个实际工具调用分别按父权限引擎与角色权限引擎裁决后取更严（deny > ask > allow）；`ask` 直接返回 `approval_required` 错误结果，不等待宿主或父模型。
- 调度与等待：`RunSupervisor` 每回合一个作用域（新 turnId），`StartBatch` 先写 `run_batch` 受理记录再登记并启动；`SubagentScheduler` 同时授予进程级（4）与每会话（`maxConcurrent`）名额，等待者不占名额并按会话轮转；`maxRunsPerTurn` 计数包含排队/取消。终态只提交一次：取消先到则迟到成功仍记 `cancelled`，完成先到则取消返回原终态；取消宽限期仍未退出记 `interrupted` 且继续占用名额直至执行体真正结束。`join` 模式并行执行，父调用等待全部并在输入顺序返回聚合结果（单项 2 KiB、整批 8 KiB；超出把完整结果写入父溢出 `local://N.log`，始终保留每项身份/状态/用量/错误）。`mode:"background"` 尚未开放。
- 日志与事件：根会话 JSONL 追加 `run_batch`（批次/回合/run 身份）与 `run_terminal`（状态/原因/错误/有界摘要/用量）；进度不落盘。`SessionStore.Open`/`SessionAdmin` 识别这两类条目，加载时未终态 Run 补 `interrupted`。HTTP 宿主通过 `ISessionRunEventSink` 发布 `run_started`/`run_progress`/`run_finished`（`runId/batchId/turnId/agent/status/revision/stage/error/reason/usage`），ACP 通过父 `task` 工具卡片的进度标题显示聚合进度，不发子代理独立卡片（join 首版）。

## 模型与 HTTP

- `HttpClient` / `SocketsHttpHandler`（TLS 用系统 Schannel），SSE 逐段解析，流式映射到 ACP `session/update`。
- 多协议适配器（按模型的 `api` 字段路由，覆盖本机 Magpie gateway `http://127.0.0.1:3425/v1` 实测的 4 种接口）：
  - `openai-completions`（`/v1/chat/completions`）
  - `openai-responses`（`/v1/responses`，Magpie 下多款主力模型依赖）
  - `anthropic-messages`（`/v1/messages`）
  - `google-generative-ai`（按需支持）
- 透传 provider 级兼容选项：无鉴权模式（`auth: "none"`）、`promptCacheSessionHeader`（如 Magpie 的 `x-session-affinity`，保证网关路由与 prompt cache 亲和）、`thinking.effort` 映射；需要密钥时走环境变量。
- 模型列表与 Orca：Orca 通过 ACP `session/new` 返回的 `models` 字段获取模型列表；运行时**只读导入** `~/.omp/agent/models.yml` 与 `config.yml`（Magpie 维护）作为兼容输入源，不再覆写 `models.yml`（见 [Orca 兼容](./orca-compat.md)）。

## 工作区与展示边界

- **工作区快照**：`AcpHost` 按 session cwd 为每个 `session/new`/`session/load` 构建独立配置快照（配置层、catalog、permissions、shell 计划、skills、commands、内置工具注册表）；共享传输、HTTP 连接池、原子文件与进程原语。`SessionServices` 由 `SessionManager` 的 workspace factory 按规范化 cwd 提供；第一版不缓存快照。`session/load` 请求的 `cwd` 与会话 header 的 `cwd` 不一致时返回 `-32602` 诊断，不混用两者。
- **工具展示预算**：模型视图、会话存储与宿主展示分离。ACP `tool_call_update` 与 `session/request_permission` 在发送前按最终 JSON 帧字节预算（`ToolDisplayBudget`，12 MiB，留出 16 MiB 传输硬上限余量）检查；超限时依次省略图片、`rawOutput`、截断文本/diff，最后只剩身份/状态/摘要并 trace `display`。权限预览缺省时保留明确截断提示，不伪装完整预览。顶层与 Code Mode 子调用共用 `ImagePipeline.Prepare`（`blockImages`/缩放一致）。

## MCP 客户端

- 传输：v0 同时支持 **stdio 子进程** 与 **Streamable HTTP**（覆盖 Magpie 本地 hub `http://127.0.0.1:3425/mcp/magpie/hub/omp`）。
- 能力声明：`initialize` 返回 `agentCapabilities.mcpCapabilities: { http: true }`，避免 Orca 过滤掉 HTTP MCP。
- 生命周期：**MCP 延迟到首个真实模型回合才连接**（`session/new`、本地 slash 命令、Orca 的临时探测会话不启动 MCP 子进程）；stdio server lazy 启动 + 空闲回收 + Job Object 托管；HTTP server 按需建连与超时控制；合并来源详见 [配置规格](./config-spec.md)。懒初始化后重建可见工具、`mcp_search`/`code_execute`、system prompt 与 token 估算；发现失败按 server 隔离，取消/关闭可终止等待，trace 记录连接耗时/工具数。`session/new`/`load` trace 记录 `elapsedMs`。
- 工具暴露：小 server 直接注册 `<server>/<tool>`；工具数 > 12 或累计 schema token 预算 > 8000 的 server 经 `ToolRegistry.RegisterDeferred` 延迟，只通过 `mcp_search` + `code_execute` 使用（T-0046，见下节 code-mode）。
- 结构化结果：`tools/call` 的 `structuredContent` 保留在 `ToolResult.RawOutput`；纯结构化响应另生成受 16 KiB 上限的文本回退（超限带省略提示），现有字符串返回契约不变。

## 对标基线（每个维度只认一个权威源）

| 维度 | 权威源 | 说明 |
|---|---|---|
| 配置格式/键名/合并、权限规则与审批语义 | **OpenCode v2**（`https://opencode.ai/config.json`） | JSONC + `$schema`；`permissions` last-match-wins、`*`/`?`、基础 allow 策略；`policies` 最小子集（`tool.use` 硬拒绝，broader/user/managed 优先）；审批缓存用户侧按工作区保存；`--untrusted-project` 单次忽略项目输入；`mcp.servers`（local/remote、`disabled`、timeout 对象）；`compaction.buffer/keep.tokens`；`providers` package+settings 形状 |
| 工具名/参数/分页与截断口径 | **OpenCode v2**（docs/tools） | read/write/edit/glob/grep/shell/execute；edit 用 camelCase；read 2000 行/50 KiB；权限 action 与工具对应 |
| 指令/技能/命令发现 | **OpenCode v2**（系统提示模板/覆盖文件对标 omp） | `AGENTS.md`/`WAIT.md` 逐层发现、`instructions`、`skills`（SKILL.md）、`commands`（config map + 文件）；`SYSTEM.md`/`SYSTEM_TEMPLATE.md`/`APPEND_SYSTEM.md` 与 `@path` 引入 |
| 上下文管理/压缩/剪枝/恢复 | **omp**（见 [`docs/context-policy.md`](./context-policy.md) 与移植计划） | 只搬机制，不搬 omp 的额外工具/路由 |
| 协议/宿主交互 | **ACP 标准 + Orca 自定义 ACP 通用方言** | 自定义 ACP 唯一接入；omp 壳/方言退役 |
| 会话存储 | **自定**（append-only JSONL） | 无外部标准；只读访问走 CLI/`wait://` 选择器 |
| CLI 与自身命名 | **自定**（`w8`） | 不对外套用其他 CLI |

## 交互入口

- **主入口：ACP over stdio（`w8 acp`）**——NDJSON JSON-RPC 2.0，Orca 与任意 ACP 客户端均可直接拉起；核心逻辑与协议无关，全部在 `SessionManager`/`SessionRuntime` 里。
- **Orca 接入**：
  - Orca「自定义 ACP agent」注册（`customAcpAgents`: `command=<w8.exe 绝对路径>`、`args=["acp"]`，Orca 用通用 ACP 方言 `WIt`；不注入任何额外 argv/env）。
  - 方言实现：`Dialect/OrcaAcpDialect.cs`。不再提供 omp 借壳专用 argv（`--plugin-dir`/`--append-system-prompt`/`--session-dir`/`--model`）、`_meta.steering` / `_session/steering` 或 `planEndsReply` 等分支；`~/.omp/agent` 仅作为 Magpie 模型/MCP 配置的只读兼容输入保留。
- **可选入口（不提供 TUI/GUI；MCP 套壳明确不做）**：
  - `w8 serve` 提供 `/v1/*` HTTP/SSE 接口，默认仅绑定 loopback，支持 bearer token。`w8 run --attach` 连接已有服务；不指定时使用进程内临时服务。
  - `POST /v1/sessions/{id}/prompt` 的发起连接持有本轮任务。无论 JSON 还是 SSE，在途断连（含 TCP 写端 EOF 或连接重置）都会取消任务和待审批请求、封存会话并释放锁。客户端应保持连接双向打开直到回合结束。收到 `session_closed` 后可 `POST /v1/sessions/{id}/load` 恢复，不重放中断的工具。
  - 只想停止当前回合、保留已打开的会话，用 `POST /v1/sessions/{id}/cancel`。关闭独立的 `GET /v1/events` 或 `GET /v1/sessions/{id}/events` 订阅不会停止任务。并发提交同一会话的 prompt 返回 `409 session_busy`。
  - 不把自身包装成 MCP server（不做的原因：agent 宿主本身已具备 MCP 能力，w8 已作为 MCP 客户端消费外部 MCP 工具，无需再反向套一层）。
  - 方案见 `./tmp/docs/plans/network-entry-points.md`；仍遵守「stdout 仅 ACP 帧、日志只走 stderr/文件」。
- 具体 Orca 契约见 [Orca 兼容](./orca-compat.md)。
- **会话数据访问**：会话 JSONL 落盘在 `~/.config/wait/sessions/`（`WAIT_SESSION_DIR` 可覆盖），可按需用 `read` 直接读绝对路径；只读入口已提供：`w8 session list/show/export/search` CLI 与 `read`/`grep` 内的 `wait://session/current` / `wait://session/<id>` 选择器（见 [Session CLI](./session-cli.md)），不新增工具。

## 启动 / 宿主接口（Orca 侧，供参考）

- 自定义 ACP：`command` + `args` 固定；不传 `--session-dir`，会话落 `~/.config/wait/sessions`（`WAIT_SESSION_DIR` 可覆盖）；模型切换走 `session/set_model`。
- `~/.omp/agent` 只作为 Magpie 模型/MCP 配置的只读兼容输入，与 Orca 接入无关（`OmpCompatReader`）；不再有 omp 壳 argv 兼容。
- 方言差异见 [Orca 兼容](./orca-compat.md)。

## 内存测量口径与预算

- 口径：`w8 memory` / 任务管理器专用工作集；不含 shell/MCP 子进程（单独列）。
- 对照基线：omp 本机 4 进程 879 MB WS / 1.25 GB 私有；`omp.exe` 388 MB，`pi_natives` 174 MB。
- 预算（已实测校准，`R-10`）：空载 ≤ 40 MB；常规文本回合 ≤ 200 MB；含 5 图回合 ≤ 120 MB；code-mode 相对空载增量 ≤ 30 MB（Jint）；MCP 每实例 +~30 MB（子进程，不计入）。最新实测（`scripts/bench-memory.ps1` 四场景，见 [EXP-0001](../tmp/experiments/EXP-0001-memory-bench/README.md)）：idle 17.57 / text 28.38 / images 61.93 / codemode 增量 23.86 MB（峰值）。
- 门禁：`w8 bench <idle|text|images|codemode> [--json] [--quick]` 与 `scripts/verify.ps1` 回归。

## 依赖清单（候选）

- C#（v0 必需）：.NET 10 SDK、System.Text.Json（源生成）、Win32 `LibraryImport`（Job Object / 原子替换 / WIC COM）、轻量 YAML 读取器（用于只读解析 Magpie `models.yml`/`config.yml`，无反射/AOT 兼容）、Jint（M3 `codeMode`）
- C++（按需下沉，v0 不强制）：MSVC / `clang-cl` 工具链 + PCRE2（仅当 C# grep 实测不达标时）；v1 跨平台按需引入 ImageIO / libjpeg-turbo
- 不引入：ImageSharp（Split License）、MSYS2/MinGW 混链、vcpkg 全家桶、SQLite、tree-sitter（v0）、任何 V8/Node/Bun 运行时
