# 架构

## 形态

单进程 `w8.exe`（.NET 10 NativeAOT，win-x64 起）：

- `w8 acp`：作为 ACP server 在 stdio 上跑 JSON-RPC 2.0（NDJSON：一行一条 UTF-8）。被 Orca 以 omp 身份拉起。
- 其它子命令：`w8 doctor`（shell/依赖探测）、`w8 config dump`、`w8 memory`（打印工作集/私有字节/GC/JS 堆，供内存门禁）、`--version`（伪装成 omp 19.x）。
- 进程模型：一个会话一个子进程（Orca 启动）。stdin/stdout **只走 ACP 帧**，诊断日志只能去 stderr 或文件；stdout 污染 = 协议损坏。
- 退出/取消：session/cancel 中断在途 HTTP 流；子进程（shell、MCP）经 Job Object 随父进程退出。

## 分层

| 层 | 语言 | 职责 |
|---|---|---|
| 协议 / 编排 | C# (.NET 10, NativeAOT) | ACP JSON-RPC 帧层与状态机；配置加载（JSONC、分层合并、`$schema` 校验）；模型客户端（HttpClient + SSE 流式）；上下文策略（截断、shake、prune、compaction、token 预算）；MCP 客户端（子进程 stdio JSON-RPC，lazy）；权限规则引擎；会话 JSONL + reduction 条目；Orca / Magpie 投影（models.yml、方言文本）；code-mode（Jint） |
| 系统原语 | C++（C ABI 库，约 10–15 个导出） | 进程创建与进程树杀掉（Windows Job Object；Unix `setsid`/`killpg`）；文件锁与原子替换；大文件流式读 / 编码探测；grep/glob 遍历 + PCRE2 JIT；图片解码/缩放/编码（Windows WIC；macOS ImageIO；Linux libjpeg-turbo/可选 stb）；可选 QuickJS-ng 引擎 |

边界规则：C++ 只暴露 C ABI（UTF-8 `char*` + 长度 + 回调表），不跨层传协议对象；输出走回调/句柄流式回传；C++ 线程回调 C# 经 pinned delegate/GCHandle；每平台编一份核心库，按 RID 打包。NativeAOT 不支持 C++/CLI，只走纯 C ABI + `LibraryImport`。

## C++ 核心 vs 纯 C# 的取舍

- C# 全托管也能做（`Process.Kill(entireProcessTree)`、`FileSystemEnumerable` + GeneratedRegex、ImageSharp），但热点（grep、图片解码、进程树）系统调用密集，放 C++ 更稳更可控，也方便以后接 ConPTY。
- 接口留替换点：`IProcessRunner`、`ISearchEngine`、`IImageCodec`；哪块成瓶颈就换实现。
- 不做的部分（含 JSON/YAML/HTTP/编排）一律在 C#；C++ 核心保持无状态、只做系统原语和高频计算。

## 内存纪律

- GC 配置：ServerGC off、ConcurrentGC off、`System.GC.ConserveMemory=5`（数值为起点，实测再调）。
- 流式 JSON：`Utf8JsonReader`/`Utf8JsonWriter` + Source Generator；不整棵树常驻。
- 会话原始 JSONL 在磁盘；内存只留当前窗口 + reduction 元数据；工具输出 >50 KB 立刻落盘（头尾内联）。
- 图片：压缩包存盘，发送时逐张解码（1568² RGBA ≈ 10 MB/张峰值），一次只解一张。
- MCP server 是外部子进程（实测 ~30 MB/个）：按需启动 + 空闲回收；v0 限制同时启用数量。
- Shell：每次起、Job Object 杀进程树、不常驻；实测 Git Bash 8.3 MB、`cmd /c` 9.8 MB、`pwsh` 90.8 MB、`powershell.exe` 74.5 MB。

## Shell 策略

- `shell: "auto"` 默认：Windows 上探测到 Git Bash（`C:\Program Files\Git\bin\bash.exe` 等；`bash --version` 含 msys；注意 `C:\Windows\System32\bash.exe` 是 WSL 启动器，不算）就用它，需设 `MSYS_NO_PATHCONV=1`；没有则 `cmd /c`。Linux/macOS 用 `/bin/sh -c`。
- 显式配置可指定 `cmd` / `powershell` / `pwsh` / `git-bash` / 绝对路径；`pwsh` 仅在显式配置时使用。
- 工具名 `shell`（不叫 bash）；system prompt 里声明当前 shell 种类，模型按对应语法写命令。
- 无 PTY：管道执行一次性命令；PTY 留作以后需要交互式工具时再评估（C++ 核心接 ConPTY）。

## code-mode

- 动机：工具（尤其 MCP）多时逐个暴露 JSON schema 吃上下文；改为 `mcp_search`（按需查工具签名）+ `code_execute`（沙箱里跑 JS，调用注入绑定 `mcp.<server>.<tool>(args)`，支持 await）。
- 引擎：C# 侧 Jint（纯托管；限额 API：TimeoutInterval / MaxStatements / MemoryLimit / 递归；无原生依赖；核心包已验证 NativeAOT）。接口 `ICodeEngine` 留替换（将来可换子进程 V8/QuickJS）。
- 绑定：启动注入每个 MCP 工具的包装函数；console.log 截断；输出走同一套溢出/截断管线；每次 MCP 调用发子 `tool_call` 事件。
- 配置：`codeMode: { enabled, engine: "jint", targets: "mcp", timeoutMs: 30000, memoryLimitMb: 64, maxOutputTokens: 4000 }`。

## 模型与 HTTP

- `HttpClient` / `SocketsHttpHandler`（TLS 用系统 Schannel），SSE 逐段解析，流式映射到 ACP `session/update`。
- Provider：OpenAI-compatible（默认接 Magpie gateway 的 `/v1`）+ Anthropic 原生；密钥走环境变量。
- 模型列表与 Orca：Orca 读 omp 的 `~/.omp/agent/models.yml` / `config.yml` 作为模型配置；运行时从自己的配置投影出这份文件（见 [Orca 兼容](./orca-compat.md)）。

## 启动 / 宿主接口（Orca 侧）

- Orca 设置：`agentCmdOverrides.omp` = `w8.exe` 绝对路径；必要时配 `agentDefaultEnv.omp` / `agentDefaultArgs.omp`。
- 实际 argv（来自 orcad-server.js）：`omp acp [--plugin-dir <dir>]... [--model <m>]`；`--plugin-dir` 可能是 Orca 插件或技能目录（v0 忽略/按技能目录读）；指令用 `--append-system-prompt=<file>`；env `PI_NO_PTY=1`、`PI_CODING_AGENT_DIR`；模型发现可能带 `--session-dir <dir>`。
- 具体方言要求见 [Orca 兼容](./orca-compat.md)。

## 内存测量口径与预算

- 口径：`w8 memory` / 任务管理器专用工作集；不含 shell/MCP 子进程（单独列）。
- 对照基线：omp 本机 4 进程 879 MB WS / 1.25 GB 私有；`omp.exe` 388 MB，`pi_natives` 174 MB。
- 预算（[推断]，spike 后实测校准）：C#+C++ 空载 20–35 MB；常规文本回合 45–70 MB；含 5 图 70–110 MB；code-mode +10–30 MB（Jint）；MCP 每实例 +~30 MB。
- 发布门禁（建议，校准后写死）：空载 ≤ 40 MB；带 5 图回合 ≤ 120 MB；单进程峰值 ≤ 200 MB；`w8 memory` 四场景回归。

## 依赖清单（候选）

- C#：.NET 10 SDK、System.Text.Json（源生成）、Jint、ImageSharp（备选：WIC P/Invoke）
- C++：Win32（Job Object、重叠 IO、WIC、锁）；PCRE2；wildmatch（或自写 glob）；nlohmann/json 或 Glaze；libcurl（仅当 C++ 需要 HTTP 时，否则不用）；PCRE2/RE2 二选一；utf8proc/uni-algo（可选）
- 不引入：vcpkg 全家桶、SQLite、tree-sitter（v0）、任何 JS 运行时（除 Jint）
