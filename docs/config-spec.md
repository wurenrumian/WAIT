# 配置规格（OpenCode v2 形状）

- 文件（JSONC：允许注释与尾逗号；`$schema` 指向本仓库的 schema 供编辑器补全/校验：`"$schema": "https://raw.githubusercontent.com/wurenrumian/WAIT/main/config.schema.json"`，或 `w8 config schema > config.schema.json` 后引用本地副本）：
  - 用户级：`~/.config/wait/config.jsonc`
  - 项目级（从 cwd 向上查找每一级目录）：
    - 直接文件：`wait.jsonc`、`wait.json`（同级 `.jsonc` 优先）
    - 目录文件：`.wait/config.jsonc`、`.wait/config.json`（同级 `.jsonc` 优先）
  - overlay：`--config <file>` 或 `WAIT_CONFIG`
  - managed：`WAIT_MANAGED_CONFIG`（若设置且文件存在；v0 最高优先级）
- 合并顺序（低 → 高，后者覆盖前者）：
  1. `omp compat` 只读兼容输入（`models.yml` / `config.yml` 的 `modelRoles.default`）
  2. 用户级 `~/.config/wait/config.jsonc`
  3. 项目直接文件（远 → 近）：`wait.json` → `wait.jsonc`
  4. 项目 `.wait` 目录文件（远 → 近）：`.wait/config.json` → `.wait/config.jsonc`（覆盖直接文件）
  5. overlay（`--config` / `WAIT_CONFIG`）
  6. managed（`WAIT_MANAGED_CONFIG` / `ConfigLoadOptions.ManagedPath`）
  - 对象深合并；普通数组由高层替换；`permissions` 数组按低 → 高追加（见下）。
  - `w8 config dump [--json] [--config <file>] [--cwd <dir>]` 打印最终合并结果、来源（高 → 低）与 warning；`w8 config schema` 打印 JSON Schema（二进制内嵌自仓库根 `config.schema.json`）。
  - dump 已脱敏：`provider.<id>.apiKey`、`websearch.apiKey`，以及 `providers.*.headers` / `mcp.servers.*.{headers,environment}` 中命名含 `auth`/`token`/`secret`/`password`/`apikey`/`access-key`/`private-key`/`cookie` 的值一律打印为 `***`（`{env:...}` 已在加载时解析，故必须脱敏）。
  - `w8 doctor` 打印 `config_warnings: N` 后逐条列出 `config_warning: <text>`。
- 未知键：顶层 `unknown top-level key: <k>`；嵌套节 `unknown key: <dotted> (in <path>)`（覆盖 `compaction.*`、`runtime.*`、`retry.*`、`context.reduction.*`、`models.<id>.*`、`provider.<id>.*`、`agent.<name>.*`、`mcp.servers.<n>.*`、`command.<n>.*`、`tool_output`、`images`、`codeMode`、`websearch`、`sessions`、`shell`、`permissions[i]`、`policies[i]` 等；`models.<id>.options` 内容不校验）。未知键忽略并 warning（`lsp`/`theme` 等 OpenCode 键也会得到顶层 warning，方便直接复制 opencode 配置）。
- 数值越界：钳制到文档范围并 warning（`<label> <value> out of range (min..max) in <path>: clamped to <c>`）；非法类型 warning 并以低层/默认值生效。`NaN` 按下限处理并 warning。
- 权限规则校验：`effect` 非 `allow|ask|deny` → warning（仍按 `ask` 处理）；`action` 为空 → warning；`action` 既非 `*` 通配、也非内置动作（`read|edit|glob|grep|shell|webfetch|websearch|execute|mcp|compact|external_directory|subagent`）、也不含 `_`（MCP `<server>_<tool>`）→ warning（该规则不会匹配，基础策略 `*/* allow` 仍生效）。
- 解析失败 warning：`model`（或 agent 的 `model`、omp 默认模型）匹配不到任何已配置模型 → warning；`default_agent` 指向不存在/hidden/disabled 的 agent → warning；`permissions` 不是数组 → warning。
- 加载时机：配置在每个 w8 进程启动时读取一次（`w8 acp` 与各 CLI 命令各自加载），修改后需重启 w8（新会话）生效。`w8 acp --config <file>` 与 `WAIT_CONFIG` 均作为 overlay 层；`w8 acp --untrusted-project` 单次忽略项目提供的配置、指令、技能、命令与 MCP（用户配置/overlay/managed 仍加载）；未识别的 flag 仍静默忽略（前向兼容）。
- 环境变量覆盖：`WAIT_CONFIG`（overlay 路径）、`WAIT_MANAGED_CONFIG`（managed 路径）、`WAIT_MODEL`（默认模型）；字符串值支持 `{env:NAME}` 插值（未设置会 warning 并替换为空串）。

## v0 顶层键

| 键 | 类型 | 说明 |
|---|---|---|
| `$schema` | string | schema URL/路径 |
| `model` | string | 默认模型 id（`provider/model` 或模型表中 id） |
| `default_agent` | string | 默认 agent 名（`agent`/`agents` 的键；缺省用 `build`） |
| `agent` | map | OpenCode agent 表（旧别名 `agents` 对象/数组，warning），见下 |
| `permissions` | array | 有序规则：`{ action, resource, effect }`（last-match-wins，见下） |
| `policies` | array | OpenCode v2 硬拒绝策略（最小子集：`tool.use`）：`{ action, resource, effect: allow\|deny }`，在权限规则与保存批准之后求值，只能收紧（见 permissions 节） |
| `mcp` | object | `mcp.servers`（map）+ `mcp.timeout`（对象或旧数字）；兼容直接挂 `mcp.<name>` |
| `compaction` | object | 见下（OpenCode 新键 + 旧 omp 扁平键别名） |
| `instructions` | string[] | 额外指令文件/glob 路径（相对 cwd；支持 `*`/`**`、`{env:VAR}`、`~/`；在自动发现的 `AGENTS.md`/`WAIT.md` 之后追加；缺失/无匹配忽略并 trace warning） |
| `skills` | object/array | OpenCode `{ paths?, disable?, enabled? }` 或旧目录数组；per-skill map 条目与顶层 `skill.<name>.disable` 别名 |
| `command` | map | OpenCode 自定义命令：`command.<name>.{ template, description?, agent?, model?, subtask? }`（模板优先于目录文件） |
| `commands` | array | 旧 wait 自定义命令 markdown 目录（可选，warning） |
| `shell` | string/object | `"auto"`（默认，Windows：`pwsh`→`git-bash`→`powershell`→`cmd`）\| `"cmd"` \| `"powershell"` \| `"pwsh"` \| `"git-bash"` \| 路径；对象可带 `{ path, args, timeoutMs }` |
| `tool_output` | object | `max_lines` / `max_bytes`（OpenCode）+ wait 扩展键，见下 |
| `images` | object | `{ noAutoResize: false, maxDimension: 1568, maxBytes: 524288, evictionStep: 0.25, blockImages: false }` |
| `codeMode` | object | `{ enabled: null, engine: "jint", targets: "mcp", timeoutMs: 30000, memoryLimitMb: 64, maxOutputTokens: 4000, maxDirectToolsPerServer: 12, maxDirectSchemaTokens: 8000 }`；`enabled` 三态：`null`/省略=auto（仅当有 MCP server 被延迟时才注册 `mcp_search`+`code_execute`）、`true`=总是、`false`=从不（MCP 工具一律直接注册） |
| `provider` | object | OpenCode provider 表（旧别名 `providers`）；见下 |
| `models` | object | 顶层模型表（wait 扁平字段或 OpenCode `limit/options/variants/compatibility`） |
| `websearch` | object | 网络搜索配置：`{ enabled?, provider?, apiKey?, endpoint?, maxResults?, timeoutMs? }`；`enabled:false` 时不注册 `websearch` 工具（`webfetch` 仍在） |
| `sessions` | object | 会话保留/清理策略（`w8 session prune` 与 `pruneOnStart`），见下 |
| `context` | object | wait 扩展：上下文维护（`reduction.protectRecentTokens`），见下 |
| `runtime` | object | wait 扩展：运行时边界（`maxToolSteps`/`maxRequestImages`/`incompleteRecoveries`/`shutdownTimeoutMs` + `toolProgress`/`subagents`），见下 |
| `retry` | object | wait 扩展：provider 重试策略（`attempts`/`maxDelayMs`），见下 |

### agents

OpenCode `agent` map（旧 `agents` map/数组仍兼容并 warning）：

```jsonc
"agent": {
  "build": {
    "description": "Default coding agent",
    "mode": "primary",                 // primary | subagent | all（subagent/all 仅在 runtime.subagents 显式启用且列入 allowedAgents 时可被 task 派发）
    "model": "magpie/auto/deepseek-v4.1-flash",
    "prompt": "custom system prompt…", // 替换基础 system prompt 模板（skills/MCP/commands 仍附带）；旧别名 system（warning）
    "temperature": 0.2,
    "tools": { "bash": false, "read": true }, // 开关（bash=shell）；旧别名：字符串数组（allow-list）
    "permission": [ { "action": "edit", "resource": "*", "effect": "ask" } ], // 旧别名 permissions；也接受 { "edit": "ask" } 简写
    "hidden": false,                   // true：不进入可用 agent 列表（AvailableAgents）
    "disable": false,                  // true：不进入可用 agent 列表，也不能被 default_agent 选中
    "variant": "high"                  // agent 默认 variant 名（匹配 models.<id>.variants，作为新会话初始模型）
  }
}
```

- `agent.<name>.permission` 规则进入权限合并的 agent 层（project 之上、managed 之下，见下）。
- `hidden`/`disable` 的 agent 保留在 `WaitConfig.Agents`（供 dump），`WaitConfig.AvailableAgents()` 过滤掉；ACP 目前没有 agent 列表接口。
- `tools`：map 归一化为 `agent.<name>.toolSwitches`（`bash` 归一化为 `shell`）；值为 `false` 的工具从会话工具注册表移除——既不出现在模型工具列表，也不能被顶层调用或经 `code_execute` 以 `<server>/<tool>` 调起；未出现的工具默认启用。旧字符串数组 `tools: [...]` 保留为 allow-list（仅列出的工具可用，MCP 工具名用 `<server>/<tool>`）。
- `temperature`：作为请求 `temperature` 发给 provider（OpenAI Completions / OpenAI Responses / Anthropic / Google）；Anthropic 在 thinking 启用时按 API 约束省略。`mode: subagent|all` 的角色可被 `task` 工具派发（需 `runtime.subagents.enabled` 与 `allowedAgents`；所有权只读约束见下文 `runtime.subagents`）。
- `variant` 选中默认模型上同名且启用的 variant（形如 `<model>:<variant>`，见 providers/models）；不存在或被禁用时忽略，回退到默认模型本身。

### commands

```jsonc
"command": {
  "review": {
    "template": "Review $ARGUMENTS carefully.\n$ARGUMENTS",
    "description": "Review the pending changes",
    "agent": "plan",
    "model": "magpie/auto/deepseek-v4.1-flash",
    "subtask": true
  }
}
```

- config 命令模板优先于目录同名命令（`CommandLoader.ReadTemplate` 读取 `CommandInfo.Template`）；同名目录命令的 `FilePath` 保留，config-only 命令 `FilePath` 为空。
- `description` 缺省取模板首行；`agent`/`model`/`subtask` 保存到 `CommandInfo` 供 `SystemPromptBuilder`/`BuildAvailableCommands` 使用（仅元数据，不改 agent/model）；`AcpHost` 通过 `CommandLoader.DiscoverFromConfig(config)` 加载（`command` map 优先于目录同名命令）。
- 调用：`/<name> [args]` 在会话内展开模板进 prompt（`$ARGUMENTS` 替换为 args；无占位符且 args 非空时附加到模板末尾），展开后的文本写入会话日志；模板不可读时本地回 `Command '/<name>' has no readable template.`。本地内建命令（`/model` `/context` `/shake` `/compact`）优先于同名自定义命令。
- 旧 `commands: string[]` 目录数组保留（warning）；`commands` 写为 map 时作为 `command` 别名并 warning。

### skills

```jsonc
"skills": {
  "paths": ["~/.agents/skills", ".wait/skills"],
  "disable": false,           // true：不再发现任何技能（有效 roots 清空）
  "enabled": ["alpha"],       // 可选 allow-list（skill 名称）
  "beta": { "disable": true } // per-skill map 条目
},
"skill": { "gamma": { "disable": true } } // 顶层别名
```

- `skills.paths` 归一化为 `WaitConfig.Skills`（有效 roots）；`disable`/`enabled`/per-skill 覆盖保存于 `WaitConfig.SkillsOptions`；`disable: true` 时有效 `Skills` 为空，原始路径保存在 `SkillsOptions.Paths`。
- 默认 roots：未配置 `skills.paths` 且未 disable 时，ConfigLoader 追加**存在的** `~/.agents/skills`（omp/Orca 约定）、`<cwd>/.wait/skills`、`<cwd>/.agents/skills`；显式 `paths` 覆盖默认。
- 调用：`/skill:<name> [args]` 展开 `SKILL.md` 正文 + `[Skill directory: <dir>]` 说明 + `User: <args>` 进 prompt（展开文本写入会话日志，重放不丢失）；未知技能本地回 `Unknown skill: <name>`、不调用模型。技能同时以 `skill:<name>` 广告到 ACP `available_commands_update`，带 `input.hint:"[arguments]"` 与 `_meta:{scope:"user"|"repo", path:<SKILL.md 绝对路径>}`；当前 Orca 自定义 ACP 方言不读 `_meta` 判定 skill，菜单选中后的插入/直发行为以实机为准；会话自动标题取原始用户输入而非展开正文。
- `SkillLoader.DiscoverFromConfig(config)` / `Discover(roots, options)` 应用 disable/enabled/条目过滤；旧一参 `Discover(roots)` 保持原行为（不应用开关）。
- 旧 `skills: string[]` 目录数组保留（warning）。

### providers / models

OpenCode shape（`provider` 单数键；旧 `providers` 别名仍可用，扁平字段保持兼容且静默）：

```jsonc
"provider": {
  "openai": {
    "npm": "@ai-sdk/openai",
    "name": "OpenAI",
    "api": "openai-completions",
    "baseURL": "https://api.openai.com/v1",
    "options": {
      "apiKey": "{env:OPENAI_API_KEY}",
      "baseURL": "https://api.openai.com/v1",   // 顶层 baseURL 优先
      "headers": { "X-Custom": "1" },           // 与顶层 headers 合并（顶层同名优先）
      "timeout": 30000                          // ms -> ResolvedProvider.TimeoutMs
    },
    "models": {                                 // map（OpenCode）或 array（旧 wait，带 id）
      "gpt-5": {
        "name": "GPT-5",
        "limit": { "context": 400000, "output": 128000 }, // -> ContextWindow / MaxOutput
        "maxTokens": 128000,                            // 旧别名 -> MaxOutput（warning）
        "toolCall": true,
        "reasoning": true,
        "options": { "temperature": 0.2 },              // 原样保存/暴露
        "variants": {
          "low": { "effort": "low" },
          "high": { "reasoningEffort": "high", "textVerbosity": "low" }
        },
        "compatibility": {
          "supportsStore": false,
          "supportsDeveloperRole": false,
          "supportsReasoningEffort": true,
          "maxTokensField": "max_completion_tokens"
        }
      }
    }
  }
}
```

- `provider.<id>.models`（map 或数组）归一化到顶层 `models` 表，键为 `<provider>/<modelId>`（模型 id 已带 `<provider>/` 前缀时不重复加）；同层显式顶层 `models.<id>` 优先。
- 旧 wait 扁平字段：`providers.<id>.{ api, baseUrl/baseURL, auth, apiKeyEnv, apiKey, promptCacheSessionHeader, headers }` 与 `models.<id>.{ provider, contextWindow, maxOutput, vision, thinking }` 继续工作（静默，避免旧配置 warning 噪音）。
- `options.apiKey` 支持 `{env:VAR}`（缺失时 warning 并替换为空串，同其它字段）。
- `ResolvedProvider` 新增 `Npm`、`DisplayName`、`TimeoutMs`；`ResolvedModel` 新增 `ToolCall`、`Variants`（`IReadOnlyDictionary<string, ModelVariantConfig>`）、`Compatibility`、`Options`。
- `models.<id>.vision` 为三态：省略 = 未声明（允许按原样发送图片）；`true` = 明确支持；`false` = 明确不支持——只在发送请求视图里把图片投影为 `[image omitted: model does not support images]`，不删除会话存储中的原始附件，也不触发图片逐出。omp compat 只贡献正向探测到的 `vision: true`，不再把未知模型硬降级为 false。
- `models.<id>.toolCall`：`false` 时该模型请求不发送 tools schema、系统提示不列工具、工具 token 估算为 0；模型若仍返回 tool call 会被忽略。切换模型时相关缓存（system prompt / tools 估算）重建。
- `models.<id>.variants`：启用的变体若含 `effort` 或 `reasoningEffort`，会在 ACP `models.availableModels` 中以额外条目 `<modelId>:<variant>`（名称 `<model> (<variant>)`）暴露，`session/set_model`、`/model` 与 `agent.variant` 均可选择；选中时把该 effort 作为模型请求的 reasoning effort。切到其它模型或变体时按该选择重建 effort；重复选择同一模型/变体保留用户已选 effort。`disabled: true` 的变体不暴露；仅含 `verbosity`/`textVerbosity`/`thinkingBudget` 的变体暂不暴露。`compatibility` / model `options` 仍仅解析并暴露，不改变协议请求行为。
- 会话 `session/load` 会恢复 header 中保存的模型（含 `<model>:<variant>`）；若该变体/模型已从配置移除，回退到基础模型或默认模型，保存的 effort 若不在回退模型的 `thinking.efforts` 中则重置为供应商默认（有 `model_change` 记录时以记录为准，显式重置写 `null`）。
- `thinking.efforts`（`ResolvedModel.ThinkingEfforts`）非空时，ACP `session/new`/`session/load` 响应带 `configOptions`：一个 `category:"thought_level"`、`id:"effort"`、`type:"select"` 配置项，选项为 `default`（`Provider default`）+ efforts（名称首字母大写，`xhigh`→Extra high）；当前值取会话 effort，未指定时为 `default`（请求不发送 reasoning effort，交给供应商默认，界面与请求一致）。Orca effort 滑块读写该配置项：`session/set_config_option { sessionId, configId:"effort", value }` 更新会话 effort（`default` 清空并写 `model_change.effort: null`）、发 `config_option_update` 并返回更新后的 `configOptions`；非法值/未知 configId 回 `-32602`。切换模型（`session/set_model`）后也发 `config_option_update`。
- `ModelCatalog` 的列出/解析与 `DefaultModelId`（`model` → active agent `model` → omp compat 默认模型）逻辑不变。

### instructions

`instructions: string[]` 相对 cwd 的 glob/路径（支持 `*`、`**`、`{env:VAR}`、`~/` 展开）；在自动发现的指令文件之后追加匹配文件；不存在的文件/无匹配 glob 忽略，并通过 `SystemPromptBuilder.Build(..., onWarning)` 报告。

### 系统提示（system prompt；对标 omp，T-0043）

- **模板化渲染**：内置模板（`Session/Prompts/*.md`，EmbeddedResource）由 Jinja 子集引擎渲染（`{{ 路径 | default/join }}`、`{% if/elif/else %}`、`{% for %}`、`and/or/not/in`、`??`）；基础块在前，尾部固定追加 `<project-context>` 块（workstation / `<repo-rules>` 指令文件 / 用户 APPEND 指令 / `<critical>`），使不同目录的会话共享静态前缀（prompt cache 友好）。
- **指令文件发现顺序**（渲染进 `<repo-rules>`，按文件路径 + 段落包含去重）：
  1. 用户全局 `~/.config/wait/AGENTS.md`；
  2. 项目逐层祖先目录（`cwd` 向上至 home 边界/盘根，远→近）：`AGENTS.md`、`WAIT.md`、`.wait/AGENTS.md`；
  3. `instructions` 配置的 glob/路径（配置顺序）。
  文件内容支持 Claude Code 风格 `@path` 引入（相对引用文件目录、`~/`、围栏/行内代码内不展开、深度 ≤5、单文档 ≤256 次、环不展开、缺失保留原 token）。
- **覆盖优先级**：
  - `SYSTEM.md`（字面）/ `SYSTEM_TEMPLATE.md`（模板）：项目 `.wait/`（由近及远）优先于用户 `~/.config/wait/`；同一作用域 `SYSTEM.md` 优先于模板；`SYSTEM.md` 支持 `@path` 引入，替换基础模板（改用 custom 模板，skills/MCP/commands 仍附带）。
  - `agent.<name>.prompt/system`（当前 agent）> 发现的 `SYSTEM.md`。上下文文件与 APPEND 始终追加。
  - 用户模板语法错误或渲染为空：warning（trace `prompt`）并回退内置模板。
  - `APPEND_SYSTEM.md`：项目 `.wait/`（就近）优先于用户 `~/.config/wait/`，支持 `@path`，渲染进 `<project-context>` 的 User Instructions 段。

## permissions（OpenCode v2 语义）

### 合并顺序与求值

- 规则合并为**低优先级在先、高优先级在后追加**：
  `base policy → user → project(远→近，直接文件→.wait) → overlay → agent（当前 activeAgent.permissions） → managed`
  - OpenCode 中 managed 通过独立 policies 强制生效；WAIT 保留 managed 在规则列表最高优先级（最后），并实现 `policies` 最小子集（`tool.use`），见下节。
- 求值：**last-match-wins**（从规则列表末尾往前找第一条匹配）；无任何匹配 → `Ask`。
- 多资源操作：`PermissionEngine.EvaluateMany(action, resources)` — 任一 `deny` → `deny`；否则任一 `ask` → `ask`；否则 `allow`（空集合 → `allow`）。
- 虚拟路径例外：当前会话自身的溢出日志 `local://<N>.log` 由 `read` 内置沙箱校验（仅 `^\d+\.log$`），放行且不弹窗；非法 `local://` 直接 deny。

### 基础策略（base policy，最低优先级注入）

```jsonc
[
  { "action": "*",     "resource": "*",           "effect": "allow" },
  { "action": "read",  "resource": "*.env",       "effect": "ask"   },
  { "action": "read",  "resource": "*.env.*",     "effect": "ask"   },
  { "action": "read",  "resource": "*.env.example","effect": "allow" }
]
```

即默认实际为 allow（用户任何规则可覆盖）；未匹配默认 `Ask` 仍作为引擎兜底。`config.Permissions` 包含基础策略 + 用户/项目/agent/managed 规则（低 → 高）。

### 匹配算法

- `action` 与 `resource` 都按**整值通配**：`*` = 任意字符（含 `/`），`?` = 单个字符，其他为字面量（不再有 `**` 路径段语义；旧 `**` 等价于 `*`）。
- 反斜杠归一化为 `/`；Windows 下大小写不敏感，其他平台大小写敏感。
- `shell` 规则 resource 以 ` *` 结尾时也匹配无参数命令：`git status *` 匹配 `git status`。
- `resource` 在 `read` / `edit` / `external_directory` 开头为 `~`、`~/`、`$HOME`、`$HOME/` 时在加载时展开为用户目录一次。
- 独立工具函数：`PermissionEngine.WildcardMatch(pattern, text)`；旧的 `PermissionEngine.GlobMatch`（支持 `**` 路径段）保留为通用路径工具。
- **shell 复合命令按段求值**：未加引号的 `&&` `||` `;` `|` `&` 换行与括号切段（引号内不切；`>`/`<` 重定向与 `2>&1` 不算分隔）；每段各自走 last-match-wins，取最严（任一段或整串 Deny → Deny，否则任一 Ask → Ask，全部 Allow 才 Allow）。**allow 规则不能靠跨控制运算符的通配整串放行**（`git status *` allow 不放行 `git status && rm -rf /`；`git status` 段 itself 仍按规则放行）。命令替换 `$(...)` / `@(...)` / `<(...)` / `>(...)` / 反引号内的命令作为独立段同样求值；反引号按不透明替换处理。deny/ask 规则另外检查去掉前导 `NAME=value` 赋值后的命令（`FOO=1 rm -rf x` 命中 `rm -rf *` deny；allow 不放宽，`FOO=1 npm test` 不因 `npm *` allow 自动放行）。无法可靠切分（未闭合引号/替换、嵌套超限）时结果不高于 `Ask`。
- `allow_always` 持久化（用户侧）：full 模式配置规则求值为 `ask` 时选择 `allow_always`，按规范化工作区 + (action, tool) 写入用户目录 `~/.config/wait/always-allow.json`（格式 `{ "version": 2, "entries": [{ "workspace": "...", "action": "...", "tool": "..." }] }`）；新会话自动加载同工作区条目，多次写入按磁盘现有条目合并（保留其它工作区）；读写失败只记 trace 不阻断放行；删除条目或该文件即撤销持久授权。仓库内旧的 `.wait/always-allow.json` 不再读取（不自动生效，可保留供参考）。`reject_always` 不持久化（仅会话内存缓存）。
- **审批模式（ACP modes）**：`full`（默认）按规则求值；`ask` 模式对非只读动作（`edit`/`shell`/`execute`/MCP `<server>_<tool>`/`external_directory` 等）**强制 `Ask`**，即使规则为 `allow`；`read`/`glob`/`grep`/`mcp_search`/`webfetch`/`websearch`/`compact` 保持自动放行；显式 `deny` 规则与 `policies` 硬拒绝始终优先。`ask` 模式的强制审批不认跨会话持久批准，也不认 full 模式产生的会话批准；该模式下的 `allow_always` 只缓存到当前会话（选项名显示 `Always allow (this session)`）。
- **`policies`（硬拒绝，OpenCode v2 最小子集）**：仅支持 `action: "tool.use"`，`resource` 为 `<权限 action>:<资源>`（如 `shell:git push *`、`edit:*.env`、`external_directory:*`、`*`；匹配权限相同的整值通配，shell 末尾 ` *` 也匹配无参数命令）。求值在权限规则与保存批准之后、只能收紧：`deny` 将 `allow`/`ask` 变成拒绝，`allow` 仅用于抬升同层/更早的策略 `deny`，不直接授权。层序与普通配置相反（更宽/更高权威在后）：`project（近→远 .wait、近→远直接文件）→ user → overlay → managed`，同层内后出现者胜出；managed 与 user 的 `deny` 不能被项目配置或批准放宽。shell 复合命令逐段、剥离前导 `NAME=value` 后同样检查策略。不支持的 policy action/缺失字段/非法 effect 产生 warning 并忽略该条。
- `external_directory`：路径在 cwd/worktree 内直接 `Allow`，否则按 `external_directory` 规则评估（base policy 默认 allow；`policies` 仍可硬拒绝）；已接入 `read`/`edit` 工具前置检查（`wait://`、`local://` 不算外部目录）。

### 动作与工具对应

| 工具 / 场景 | action | resource |
|---|---|---|
| `read` | `read` | 文件路径 / `local://N.log` |
| `write` / `edit` | `edit` | 文件路径（`write`/`edit` 共用 `edit`） |
| `glob` | `glob` | glob pattern |
| `grep` | `grep` | pattern |
| `shell` | `shell` | 整条命令（复合命令按段求值，见匹配算法） |
| MCP 工具 `<server>/<tool>` | `<server>_<tool>`（非 `[A-Za-z0-9_-]` 字符替换为 `_`，保留 `-`） | `*` |
| `mcp_search`（CodeMode） | `read` | `query` |
| `code_execute`（CodeMode 外层） | `execute` | `*` |
| `webfetch` | `webfetch` | URL |
| `websearch` | `websearch` | 查询串 |
 | `compact`（agent 主动压缩上下文） | `compact` | 空串 |
 | `task`（只读子代理派发，逐项检查） | `subagent` | 角色名（`agent.<name>` 的 name） |
 | 工作区外路径 | `external_directory` | 完整路径（read/edit 前置检查） |

### 权限配置示例

```jsonc
"permissions": [
  { "action": "read",  "resource": "*",              "effect": "allow" },
  { "action": "read",  "resource": "~/secrets/*",    "effect": "deny"  },
  { "action": "edit",  "resource": "*",              "effect": "ask"   },
  { "action": "shell", "resource": "rm -rf *",       "effect": "deny"  },
  { "action": "shell", "resource": "git status *",   "effect": "allow" },
  { "action": "github_*", "resource": "*",           "effect": "allow" }
]
```

## mcp

```jsonc
"mcp": {
  "timeout": { "startup": 30000, "catalog": 30000, "execution": 30000 }, // 或旧数字：同时映射 startup + execution
  "servers": {
    "github": {
      "type": "local",
      "command": ["npx", "-y", "@modelcontextprotocol/server-github"],
      "environment": { "GITHUB_TOKEN": "{env:GITHUB_TOKEN}" },
      "cwd": "C:/work",
      "timeout": { "startup": 10000, "execution": 60000 },
      "disabled": false
    },
    "magpie": { "type": "remote", "url": "http://127.0.0.1:3425/mcp/magpie/hub/omp", "disabled": false }
  },
  "docs": { "type": "remote", "url": "https://example.com/mcp", "disabled": true } // 兼容别名：mcp.<name> = mcp.servers.<name>
}
```

- 传输：`local`/`stdio`（子进程）与 `remote`/`http`（Streamable HTTP）。`command`/`url`/`environment`/`headers`/`cwd` 支持 `{env:NAME}` 插值。
- `disabled: true` 不加载；旧键 `enabled` 作为反义别名并 warning（`enabled is deprecated, use disabled`），两者同时存在时 `disabled` 优先。
- `timeout`：
  - 顶层 `mcp.timeout` 接受对象 `{ startup, catalog, execution }` 或旧数字；旧数字映射 `startup` 与 `execution`（默认均 30000ms）。
  - 每个 server 的 `timeout: { startup?, catalog?, execution? }`：`startup` → 连接/初始化超时；`catalog` → `tools/list` 超时（未设置时回退 `execution`）；`execution` → 工具调用超时。缺省回退顶层值。
  - 旧 per-server `timeoutMs` 作为别名（映射 startup + execution）并 warning；同层出现 `timeout` 时新键优先。
- 兼容别名 `mcp.<name>` 直接挂在 `mcp` 下：合并进 `mcp.servers.<name>`；同名时显式 `mcp.servers.<name>` 优先。
- 多源合并优先级（按 server 名称去重，disabled 条目在去重后跳过并遮蔽低源同名条目）：
  `config.jsonc`（`mcp.servers` / `mcp.<name>`） > ACP `session/new` 的 `mcpServers` > omp `~/.omp/agent/mcp.json` 只读兼容输入。
- 工具按需暴露（对齐 omp namespace 折叠 / OpenCode Code Mode）：server 的工具数 > `codeMode.maxDirectToolsPerServer`（默认 12）或累计顶层 schema token 预算 > `codeMode.maxDirectSchemaTokens`（默认 8000，估算口径 `TokenEstimator`：name+description+inputSchema）时，该 server 的工具**不注册为顶层模型工具**，只保留在 `mcp_search` / `code_execute`（`mcp.<server>.<tool>()`）后面；模型直接调未声明的 `<server>/<tool>` 返回 `Unknown tool`。`codeMode.enabled: false` 时不做延迟（全部直接注册）；阈值设为 0 表示无限制。按 server 解析顺序贪心分配预算，结果确定。

## compaction

默认值不变：`auto=true, keepRecentTokens=20000, reservePercent=15, reserveMinTokens=16384, maxTokens=690000, preSummary=true, preSummaryAtPercent=0.8`。

OpenCode v2 新键（推荐）：

```jsonc
"compaction": {
  "auto": true,
  "background": true,             // → preSummary（后台预摘要）
  "buffer": "45%",                // 字符串 "<百分比>%" → reservePercent；整数 → reserveMinTokens，同时 reservePercent=0
  "keep": { "tokens": 20000 },    // → keepRecentTokens
  "reserved": 16384,              // → reserveMinTokens
  "preserve_recent_tokens": 20000 // → keepRecentTokens 别名（与 keep.tokens 同义）
}
```

| 输入键 | 映射 | 备注 |
|---|---|---|
| `auto` | `Auto` | 同义 |
| `background` | `PreSummary` | 新键，优先于 `preSummary` |
| `buffer: "45%"` | `ReservePercent = 45` | `ReserveMinTokens` 保持默认/原值（生效值为二者最大） |
| `buffer: 7000` | `ReserveMinTokens = 7000`, `ReservePercent = 0` | 整数按 token 数 |
| `keep.tokens` | `KeepRecentTokens` | 新键 |
| `reserved` | `ReserveMinTokens` | 新键 |
| `preserve_recent_tokens` | `KeepRecentTokens` | OpenCode 别名 |
| `tail_turns` | 接受并忽略 | warning |
| `prune` | 接受并忽略（deprecated） | warning |
| `keepRecentTokens` / `reservePercent` / `reserveMinTokens` / `maxTokens` / `preSummary` / `preSummaryAtPercent` / `compactionInstructions` | 旧键别名，继续生效 | 出现即 warning；同层有新键时新键优先；每层先归一化再合并，跨层按文件优先级正常覆盖 |

## tool_output

```jsonc
"tool_output": {
  "max_lines": 2000,        // OpenCode v2：超过行数触发截断/落盘（新字段 MaxLines，默认 2000；ToolOutputTruncator 已接线）
  "max_bytes": 51200,       // OpenCode v2：→ inlineMaxBytes（超过后落盘 local://N.log）
  "maxLineChars": 768,      // wait 扩展
  "inlineMaxBytes": 51200,  // wait 扩展（max_bytes 的新键优先于此键）
  "headBytes": 20480,
  "tailBytes": 20480,
  "tailLines": 500,
  "readDefaultLimit": 2000,
  "readMaxPageBytes": 51200,
  "readMaxLineChars": 2000,
  "globLimit": 100,
  "grepLimit": 100
}
```

### providers / models 兼容说明

- 只读兼容输入：从 `PI_CODING_AGENT_DIR`（默认 `~/.omp/agent`）只读导入 `models.yml` 与 `config.yml` 的 `modelRoles.default`；`config.jsonc` 同名 provider/model/default 优先生效；`w8` 不回写。
- 旧 wait `models` 示例仍可继续使用：
  ```jsonc
  "providers": {
    "magpie": {
      "api": "openai-completions",
      "baseURL": "http://127.0.0.1:3425/v1",
      "auth": "none",
      "promptCacheSessionHeader": "x-session-affinity"
    },
    "anthropic": { "api": "anthropic-messages", "apiKeyEnv": "ANTHROPIC_API_KEY" }
  },
  "models": {
    "magpie/auto/deepseek-v4.1-flash": {
      "provider": "magpie",
      "api": "openai-completions",
      "name": "DeepSeek V4.1 Flash",
      "contextWindow": 1048576,
      "maxOutput": 393216,
      "vision": true,
      "thinking": { "mode": "effort", "efforts": ["low", "high", "max"] }
    }
  }
  ```

## shell

```jsonc
"shell": "auto"   // 或 "cmd" | "powershell" | "pwsh" | "git-bash" | "/bin/sh" 或 { "path": "…", "args": ["-c"], "timeoutMs": 120000 }
```

- `auto`（默认，Windows）：PATH 中或 `%ProgramFiles%\PowerShell\7\pwsh.exe` 的 `pwsh` → Git Bash → PATH 中或 `%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe` 的 `powershell` → `cmd`（ComSpec）。
- Git Bash（auto 探测或显式 `git-bash`）：固定探测 `C:\Program Files\Git\bin\bash.exe`、`C:\Program Files\Git\usr\bin\bash.exe`、`C:\Program Files (x86)\Git\bin\bash.exe`（`bash --version` 含 `msys`/`cygwin`，排除 `C:\Windows\System32\bash.exe` WSL 启动器），并设 `MSYS_NO_PATHCONV=1`、`MSYS2_ARG_CONV_EXCL=*`；显式 `git-bash` 找不到时报错要求设 `shell.path`。
- `pwsh` / `powershell` 参数 `-NoProfile -NonInteractive -Command`；`cmd` 参数 `/d /s /c`；`timeoutMs` 默认 120000。

## sessions

```jsonc
"sessions": {
  "retentionDays": 0,        // 超过 N 天的会话软删到 .trash/（0 = 关闭）
  "maxPerDirectory": 0,      // 每个 cwd 目录最多保留 N 个（按 updatedAt 保留最新，0 = 关闭）
  "maxTotalMB": 0,           // 会话文件总大小超过 N MB 时从最旧开始软删直到达标（0 = 关闭）
  "trashRetentionDays": 7,   // .trash/ 中超过 N 天的条目永久删除（最小 1）
  "pruneOnStart": false      // w8 acp 启动前，若开启且任一 limit 开启，自动执行一次 prune
}
```

- 归一化：`retentionDays` / `maxPerDirectory` / `maxTotalMB` 非正数 → 0；`trashRetentionDays` 小于 1 → 1；未知键忽略；非法类型给 warning 并回退（数字 0，`pruneOnStart` false）。
- `pruneOnStart` 的自动 prune 不需要 `--yes`；失败只写 trace，不阻塞 ACP 启动。CLI 手动 `w8 session prune`（非 `--dry-run`）在非交互环境需要 `--yes`。
- 活跃锁（非 stale）会话始终跳过；stale 锁（pid 不存在或心跳超过 60s）可被接管。
- 命令用法见 [session-cli](./session-cli.md)。

## wait 扩展：内部阈值（T-0056）

OpenCode v2 没有对应键；全部经 `ConfigLoader.Normalize` 归一化（越界钳制，非法类型 warning 并丢弃该层值让低层/默认值生效）。

```jsonc
{
  "compaction": {
    "agentCompactMinRatio": 0.5,      // agent 调 compact 的门槛 = trigger × ratio（0..1；0 = 永不跳过）
    "cooldownSteps": 3,               // 自动压缩尝试后的冷却步数（0..100；0 = 无冷却）
    "idle": { "thresholdTokens": 200000, "afterSeconds": 300 }, // 冷恢复 shake：二者任一为 0 即关闭
    "summaryMaxTokens": 16384         // 摘要输出上限（>=1）
  },
  "context": {
    "reduction": {
      "protectRecentTokens": 40000    // 冷恢复时保护最近 N tokens
    }
  },
  "runtime": {
    "maxToolSteps": 0,                // 单 turn 工具循环步数上限（0 = 不限制）
    "maxRequestImages": 8,            // 单请求图片上限（超出逐出）
    "incompleteRecoveries": 3,        // 模型空/未完成响应后的压缩重试次数
    "shutdownTimeoutMs": 3000,        // 有界优雅关闭预算（100..60000）
    "toolProgress": {
      "preview": false,               // 显式启用脱敏尾部预览（默认只显示阶段/耗时/行数/字节）
      "previewMaxBytes": 4096         // 预览上限（0..4096）
    },
    "subagents": {                    // 默认关闭；未启用时不注册 task 工具
      "enabled": false,
      "allowedAgents": ["scout"],     // 允许派发的角色名（还需 agent mode 为 subagent/all）
      "maxConcurrent": 2,             // 每根会话并发子代理（1..16；进程级另有 4 上限）
      "maxRunsPerTurn": 4,            // 每回合受理上限（1..32；排队/取消也计入）
      "maxStepsPerRun": 12,           // 每项模型步数上限（1..100）
      "timeoutMs": 180000             // 每项总预算（1000..3600000，含排队与工具时间）
    }
  },
  "retry": {
    "attempts": 3,                    // provider 请求总尝试次数（1..10）
    "maxDelayMs": 30000               // 重试延迟与 Retry-After 上限（0..600000）
  },
  "mcp": { "idleTimeoutMs": 300000 }  // stdio MCP 空闲回收阈值（0 = 关闭；HTTP 不回收）
}
```

| 键 | 默认 | 行为 |
|---|---|---|
| `compaction.agentCompactMinRatio` | `0.5` | `compact` 工具的最低上下文门槛 = `trigger × ratio`（`trigger = min(maxTokens, window − max(reserveMinTokens, window × reservePercent/100))`）；低于门槛时返回 tool 文本「Compaction skipped … below {N}% threshold of the auto-compact trigger ({trigger} tokens)」并让模型继续，实际不压缩 |
| `compaction.cooldownSteps` | `3` | 自动压缩（含失败/进度不足/被拒）后跳过后续自动压缩的步数 |
| `compaction.idle.thresholdTokens` / `afterSeconds` | `200000` / `300` | 下一条用户消息前，距目标模型上次请求至少指定秒数或换到未用过的模型，且已有上下文达到阈值、预计净省至少当前用量的 40%，才回收旧工具输出。两项任一为 0 或 `compaction.auto: false` 关闭；不在空闲时发起摘要 |
| `compaction.summaryMaxTokens` | `16384` | 摘要输出上限；实际值 = `min(floor(0.8 × reserve), summaryMaxTokens)`，并联动 `inputBudget` |
| `context.reduction.protectRecentTokens` | `40000` | 冷恢复保护最近 N tokens；手动 `/shake` 仍按命令参数（默认 20000，`16k`/`4k`） |
| `runtime.maxToolSteps` | `0`（不限制） | 单 turn 模型↔工具循环上限；`0` 不封顶（长任务可一直跑），正数超过后追加 `[Stopped: maximum tool steps reached.]` 并以 `max_turn_requests` 结束本 turn |
| `runtime.maxRequestImages` | `8` | 单请求图片计数（含 tool_result 图片）超过时逐出最旧图片并写 reduction |
| `runtime.incompleteRecoveries` | `3` | 空/未完成响应触发的压缩重试上限，超过报错 |
| `runtime.shutdownTimeoutMs` | `3000` | ACP 有界关闭、`SessionManager.DisposeAsync` 的等待预算（≤ 该值收敛） |
| `runtime.toolProgress.preview` / `previewMaxBytes` | `false` / `4096` | 前台工具运行进度（`ToolUpdate` 进度快照，250 ms 合并、静默 5 s 刷新耗时，不落盘不进模型）：默认只显示阶段/耗时/输出量；`preview:true` 才带脱敏尾部预览（最多 4 KiB），`previewMaxBytes` 钳制 0..4096 |
| `runtime.subagents.*` | `enabled:false`、`allowedAgents:[]`、`maxConcurrent:2`、`maxRunsPerTurn:4`、`maxStepsPerRun:12`、`timeoutMs:180000` | 只读 `task` 子代理（join）：启用/角色清单/模型取受信层（user/overlay/managed），项目层只能收窄不能扩权；子代理最终工具集恒为 `{read,glob,grep}` ∩ 父可见 ∩ 角色允许（空集不回退），禁止写入/shell/MCP/code-mode/网络/再派发/虚拟 URI/工作区外路径/会话存储与凭据目录；每次调用按父子权限分别裁决取更严（`ask` 返回 `approval_required`，不等待宿主） |
| `retry.attempts` / `maxDelayMs` | `3` / `30000` | provider HTTP 请求尝试次数（含首次）与重试延迟上限（`Retry-After` 也受 `maxDelayMs` 截断） |
| `mcp.idleTimeoutMs` | `300000` | 空闲 stdio MCP server 进程回收阈值；reaper cadence 取其一半（0 = 停用回收） |

## 新旧键别名表（汇总）

| 旧 / wait 键 | 新 / OpenCode 键 | 行为 |
|---|---|---|
| `mcp.servers.<n>.enabled` | `mcp.servers.<n>.disabled` | 反义映射 + warning；两者同在 `disabled` 优先 |
| `mcp.servers.<n>.timeoutMs` | `mcp.servers.<n>.timeout` | 映射 startup + execution + warning；同层 `timeout` 优先 |
| `mcp.<n>` | `mcp.servers.<n>` | 直接别名，合并进 servers；显式 servers 同名优先 |
| `mcp.timeout: 30000` | `mcp.timeout: {startup,execution}` | 数字映射两者 |
| `compaction.preSummary` | `compaction.background` | warning，新键优先 |
| `compaction.keepRecentTokens` | `compaction.keep.tokens` / `preserve_recent_tokens` | warning，新键优先 |
| `compaction.reservePercent` | `compaction.buffer: "N%"` | warning，新键优先 |
| `compaction.reserveMinTokens` | `compaction.reserved` / `buffer: N` | warning，新键优先 |
| `compaction.maxTokens`, `preSummaryAtPercent`, `compactionInstructions` | 无（wait 扩展） | 保留功能 + warning |
| `tool_output.inlineMaxBytes` | `tool_output.max_bytes` | 新键优先；旧键保留扩展能力 |
| `tool_output.max_lines` | `tool_output.maxLines` | 解析时归一化 |
| `providers`（顶层） | `provider`（顶层） | 两者均接受，内部归一到 `providers`（静默） |
| `providers.<id>.baseUrl` / `apiKey` / `headers` 等扁平字段 | `provider.<id>.baseURL` / `options.{apiKey,baseURL,headers,timeout}` | 扁平字段继续生效（静默；规范化后 `options` 被展开合并） |
| `providers.<id>.models[]`（数组，带 `id`） | `provider.<id>.models` map（OpenCode） | 两者均支持；数组 `id` 提升为 `<provider>/<id>` |
| `models.<id>.contextWindow` / `maxOutput` / `maxTokens` | `models.<id>.limit.{context,output}` | `limit` 映射到扁平字段；`maxTokens` 旧别名 warning |
| `agents`（map/数组） | `agent`（map） | warning，仍生效；同层 `agent` 优先 |
| `agent.<n>.system` / `permissions` / `tools[]` | `agent.<n>.prompt` / `permission` / `tools{}` | warning（`tools[]` 静默），仍生效；同层新键优先 |
| `commands`（数组/目录） | `command.<n>.template` map | 数组 warning；map 作为 `command` 别名 warning |
| `skills`（字符串数组） | `skills: { paths, disable, enabled }` | warning；目录发现逻辑不变 |

## 默认值（关键项）

- `model`: 无（必须配置或 `WAIT_MODEL`）
- `mcp.timeout.startup` / `execution`: 30000
- `compaction.auto`: true；`keepRecentTokens`: 20000；`reservePercent`: 15；`reserveMinTokens`: 16384；`maxTokens`: 690000；`preSummary`: true；`preSummaryAtPercent`: 0.8
- `shell`: auto / timeoutMs 120000
- `tool_output.max_lines`: 2000；`max_bytes`: 51200；其余见上
- `images.noAutoResize`: false；`maxDimension`: 1568；`maxBytes`: 524288；`evictionStep`: 0.25；`blockImages`: false
- `codeMode.enabled`: null（auto）；`maxDirectToolsPerServer`: 12；`maxDirectSchemaTokens`: 8000
- `sessions`: `retentionDays` 0；`maxPerDirectory` 0；`maxTotalMB` 0；`trashRetentionDays` 7；`pruneOnStart` false
- `permissions`: base policy 见上
- 冷恢复配置迁移：移除 `context.reduction.minSavingTokens`（改为当前用量的 40%）和 `context.reduction.cacheTtlSeconds`（改用 `compaction.idle.afterSeconds`，0 关闭）。旧键按未知键提示并忽略。
- wait 扩展阈值：`compaction.agentCompactMinRatio` 0.5；`compaction.cooldownSteps` 3；`compaction.idle` 200000/300；`compaction.summaryMaxTokens` 16384；`context.reduction.protectRecentTokens` 40000；`runtime` 50/8/3/3000 + `toolProgress` 250ms/5s/4096 字节（内部常量）与 `subagents` 2/4/12/180000（进程级并发 4）；`retry` 3/30000；`mcp.idleTimeoutMs` 300000

## 会话存储

会话 JSONL 为 w8 自有 v2 格式（首行 `session` header + 统一信封条目，图片外置到 `<sessionDir>/blobs/<sha256>`），详见 [上下文策略](./context-policy.md#会话存储格式jsonl-v2)。配置中不再有会话导出选项。只读查看/导出与管理命令（`w8 session list/show/export/rename/rm/prune/check/search`、`wait://session/*`）见 [session-cli](./session-cli.md)；会话锁文件位于 `<root>/.locks/<sessionId>.lock`。

## 与 OpenCode 的字段对照（已核对 `https://opencode.ai/config.json` v2）

- 沿用：`$schema`、`model`、`default_agent`、`agent`（旧 `agents`）、`permissions`（last-match-wins + 基础策略）、`policies`（仅 `tool.use` 子集）、`mcp.servers` + `mcp.<name>` + `disabled` + `timeout{startup,catalog,execution}`、`compaction`（`auto/background/buffer/keep/reserved/preserve_recent_tokens`）、`tool_output.max_lines/max_bytes`、`instructions`、`command`（旧 `commands`）、`skills`（object/array）、`shell`、`provider`/`providers` + `models`、`websearch`。
- OpenCode v2 里已弃用/我们忽略并 warning：`plugin`、`small_model`、`theme`、`keybinds`、`tui`、`formatter`、`lsp`、`share`、`watcher`、`snapshots`、`tail_turns`、`prune`（`provider` 现已支持）。`policies` 中 `tool.use` 之外的 action（`provider.use`/`mcp.use`/`skill.use` 等）仅解析并 warning 忽略。
- wait 扩展（OpenCode 没有）：`codeMode`（含 `maxDirectToolsPerServer` / `maxDirectSchemaTokens` 与三态 `enabled`，T-0046）、`runtime.toolProgress`、`runtime.subagents`（只读 `task` 子代理）与 `subagent` 权限动作、`images`（omp 语义照搬）、`tool_output` 的 wait 键、`compaction.maxTokens/preSummaryAtPercent/compactionInstructions` 与 `compaction.{agentCompactMinRatio,cooldownSteps,idle,summaryMaxTokens}`、`context.reduction.*`、`runtime.*`、`retry.*`、`mcp.idleTimeoutMs`、`provider.auth/apiKeyEnv/promptCacheSessionHeader`、`agent.toolSwitches` 落盘键。
- 已知差异：managed 层同时作为 permissions 最高优先级与 policies 最高层；`policies` 仅实现 `tool.use` 子集（无 Console/system 配置源、无 provider/mcp/skill/plugin 策略）；shell 权限规则与 `tool.use` 策略在复合命令上按段保守求值（OpenCode 的 permissions 无分段语义；policies 逐段检查为 wait 的保守补充）；`allow_always` 写入用户目录 `~/.config/wait/always-allow.json`（按工作区绑定）而不是写回 `config.jsonc` 规则，且 `ask` 模式不读取持久批准；`models.variants` 仅 `effort`/`reasoningEffort` 生效（`verbosity`/`textVerbosity`/`thinkingBudget` 与 `compatibility`/`options` 仍仅解析保存/暴露）；`websearch` 的 API key 仅来自配置/`{env:}`（无 keyring）。
