namespace Wait.Cli.Config;

public static partial class ConfigLoader
{
    // ------------------------------------------------------------------ schema

    public static string GenerateSchema() => SchemaJson;

    private const string SchemaJson = """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "$id": "https://wait.local/schemas/config.json",
          "title": "WAIT (w8) configuration",
          "type": "object",
          "additionalProperties": true,
          "properties": {
            "$schema": { "type": "string" },
            "model": { "type": "string", "description": "Default model id (provider/model or models key)" },
            "default_agent": { "type": "string", "description": "Default agent name (key of agents)" },
            "agent": {
              "type": "object",
              "description": "OpenCode agent map (wait alias: agents).",
              "additionalProperties": { "$ref": "#/$defs/agent" }
            },
            "agents": {
              "type": "object",
              "deprecated": true,
              "description": "Deprecated alias for agent (object map or array of { name, ... }).",
              "additionalProperties": { "$ref": "#/$defs/agent" }
            },
            "permissions": {
              "type": "array",
              "description": "OpenCode v2 permission rules, merged low -> high priority (base policy -> user -> project far->near -> overlay -> agent -> managed) and evaluated last-match-wins. Built-in base policy: */* allow, read *.env ask, read *.env.* ask, read *.env.example allow.",
              "items": { "$ref": "#/$defs/permissionRule" }
            },
            "mcp": {
              "type": "object",
              "description": "MCP servers. Servers may be declared under mcp.servers or directly under mcp.<name> (legacy alias).",
              "properties": {
                "timeout": {
                  "description": "Global MCP timeouts. Legacy integer maps to both startup and execution.",
                  "oneOf": [
                    { "type": "integer", "minimum": 1, "default": 30000 },
                    { "$ref": "#/$defs/mcpTimeout" }
                  ]
                },
                "idleTimeoutMs": {
                  "type": "integer",
                  "minimum": 0,
                  "default": 300000,
                  "description": "wait extension: idle threshold (ms) before an idle stdio MCP server process is reaped; 0 = disabled; HTTP servers are never reaped"
                },
                "servers": {
                  "type": "object",
                  "additionalProperties": { "$ref": "#/$defs/mcpServer" }
                }
              },
              "additionalProperties": { "$ref": "#/$defs/mcpServer" }
            },
            "compaction": {
              "type": "object",
              "properties": {
                "auto": { "type": "boolean", "default": true },
                "background": { "type": "boolean", "default": true, "description": "OpenCode v2 alias for preSummary (background pre-summary)" },
                "buffer": {
                  "description": "Reserved context buffer: \"<percent>%\" maps to reservePercent; an integer maps to reserveMinTokens (reservePercent = 0)",
                  "oneOf": [
                    { "type": "string", "pattern": "^[0-9]+(\\.[0-9]+)?%$" },
                    { "type": "integer", "minimum": 0 }
                  ]
                },
                "keep": {
                  "type": "object",
                  "properties": {
                    "tokens": { "type": "integer", "minimum": 0, "description": "Keep recent tokens (maps to keepRecentTokens)" }
                  }
                },
                "reserved": { "type": "integer", "minimum": 0, "description": "OpenCode v2 alias mapping to reserveMinTokens" },
                "preserve_recent_tokens": { "type": "integer", "minimum": 0, "description": "OpenCode v2 alias mapping to keepRecentTokens" },
                "tail_turns": { "description": "Accepted and ignored (warning)" },
                "prune": { "description": "Deprecated OpenCode key; accepted and ignored (warning)" },
                "keepRecentTokens": { "type": "integer", "default": 20000, "deprecated": true },
                "reservePercent": { "type": "number", "default": 15, "deprecated": true },
                "reserveMinTokens": { "type": "integer", "default": 16384, "deprecated": true },
                "maxTokens": { "type": "integer", "default": 690000, "deprecated": true },
                "compactionInstructions": { "type": "string", "deprecated": true },
                "preSummary": { "type": "boolean", "default": true, "deprecated": true },
                "preSummaryAtPercent": { "type": "number", "default": 0.8, "minimum": 0, "maximum": 1, "deprecated": true },
                "agentCompactMinRatio": {
                  "type": "number",
                  "minimum": 0,
                  "maximum": 1,
                  "default": 0.5,
                  "description": "wait extension: floor for agent-initiated compact as a fraction of the auto-compact trigger (0 = never skip)"
                },
                "cooldownSteps": {
                  "type": "integer",
                  "minimum": 0,
                  "maximum": 100,
                  "default": 3,
                  "description": "wait extension: steps to skip automatic compaction after an attempt (0 = no cooldown)"
                },
                "idle": {
                  "type": "object",
                  "description": "wait extension: idle compaction gating (default 200k tokens after 300s without a model request)",
                  "properties": {
                    "thresholdTokens": { "type": "integer", "minimum": 0, "default": 200000, "description": "Context tokens (capped by the model window) that enable idle compaction; 0 = disabled" },
                    "afterSeconds": { "type": "integer", "minimum": 0, "default": 300, "description": "Seconds without a model request before idle compaction may run; 0 = disabled" }
                  }
                },
                "summaryMaxTokens": {
                  "type": "integer",
                  "minimum": 1,
                  "default": 16384,
                  "description": "wait extension: cap on summary output tokens"
                }
              }
            },
            "instructions": {
              "type": "array",
              "description": "Extra instruction files/globs relative to cwd; supports * / **, {env:VAR} and ~/ expansion. Missing patterns are ignored (warning via trace).",
              "items": { "type": "string" }
            },
            "skills": {
              "description": "OpenCode skills object { paths?, disable?, enabled? } (plus per-skill map entries) or the legacy array of roots.",
              "oneOf": [
                { "type": "array", "items": { "type": "string" } },
                { "$ref": "#/$defs/skillsConfig" }
              ]
            },
            "skill": {
              "type": "object",
              "description": "Per-skill switches alias: skill.<name>.disable = true.",
              "additionalProperties": {
                "oneOf": [
                  { "type": "boolean" },
                  { "type": "object", "properties": { "disable": { "type": "boolean" }, "enabled": { "type": "boolean" } } }
                ]
              }
            },
            "command": {
              "type": "object",
              "description": "OpenCode custom command map: command.<name>.template overrides same-name directory commands.",
              "additionalProperties": { "$ref": "#/$defs/command" }
            },
            "commands": {
              "type": "array",
              "deprecated": true,
              "description": "Legacy custom command directories (markdown files).",
              "items": { "type": "string" }
            },
            "shell": {
              "oneOf": [
                { "type": "string" },
                { "$ref": "#/$defs/shellObject" }
              ]
            },
            "tool_output": {
              "type": "object",
              "properties": {
                "max_lines": { "type": "integer", "minimum": 1, "default": 2000, "description": "OpenCode v2: spill/truncate output exceeding this many lines (maps to maxLines)" },
                "max_bytes": { "type": "integer", "minimum": 1, "default": 51200, "description": "OpenCode v2: inline size limit before spilling to local://N.log (maps to inlineMaxBytes)" },
                "maxLines": { "type": "integer", "default": 2000 },
                "maxLineChars": { "type": "integer", "default": 768 },
                "inlineMaxBytes": { "type": "integer", "default": 51200 },
                "headBytes": { "type": "integer", "default": 20480 },
                "tailBytes": { "type": "integer", "default": 20480 },
                "tailLines": { "type": "integer", "default": 500 },
                "readDefaultLimit": { "type": "integer", "default": 2000 },
                "readMaxPageBytes": { "type": "integer", "default": 51200 },
                "readMaxLineChars": { "type": "integer", "default": 2000 },
                "globLimit": { "type": "integer", "default": 100 },
                "grepLimit": { "type": "integer", "default": 100 }
              }
            },
            "images": {
              "type": "object",
              "properties": {
                "noAutoResize": { "type": "boolean", "default": false },
                "maxDimension": { "type": "integer", "default": 1568 },
                "maxBytes": { "type": "integer", "default": 524288 },
                "evictionStep": { "type": "number", "default": 0.25 },
                "blockImages": { "type": "boolean", "default": false }
              }
            },
            "codeMode": {
              "type": "object",
              "properties": {
                "enabled": {
                  "type": ["boolean", "null"],
                  "default": null,
                  "description": "true = always expose mcp_search/code_execute; false = never (MCP tools stay direct); null/omitted = auto (only when oversized MCP servers are deferred to code-mode)"
                },
                "engine": { "type": "string", "default": "jint" },
                "targets": { "type": "string", "default": "mcp" },
                "timeoutMs": { "type": "integer", "default": 30000 },
                "memoryLimitMb": { "type": "integer", "default": 64 },
                "maxOutputTokens": { "type": "integer", "default": 4000 },
                "maxDirectToolsPerServer": {
                  "type": "integer",
                  "minimum": 0,
                  "default": 12,
                  "description": "MCP servers with more tools than this are registered only through mcp_search/code_execute (0 = no limit)"
                },
                "maxDirectSchemaTokens": {
                  "type": "integer",
                  "minimum": 0,
                  "default": 8000,
                  "description": "Estimated-token budget for top-level MCP tool specs; servers past it are deferred to code-mode (0 = no limit)"
                }
              }
            },
            "provider": {
              "type": "object",
              "description": "OpenCode provider map (wait alias: providers).",
              "additionalProperties": { "$ref": "#/$defs/provider" }
            },
            "providers": {
              "type": "object",
              "deprecated": true,
              "description": "Wait alias for provider (flat fields and/or OpenCode options/models shapes).",
              "additionalProperties": { "$ref": "#/$defs/provider" }
            },
            "models": {
              "type": "object",
              "additionalProperties": { "$ref": "#/$defs/model" }
            },
            "websearch": {
              "type": "object",
              "properties": {
                "enabled": { "type": "boolean", "description": "When false, the websearch tool is not registered (webfetch stays available)" },
                "provider": { "type": "string", "enum": ["duckduckgo", "exa", "tavily"], "default": "duckduckgo", "description": "Search provider (default duckduckgo, no API key)" },
                "apiKey": { "type": "string", "description": "API key for exa/tavily (supports {env:VAR})" },
                "endpoint": { "type": "string", "description": "Optional endpoint override for the active provider" },
                "maxResults": { "type": "integer", "minimum": 1, "maximum": 10, "default": 5 },
                "timeoutMs": { "type": "integer", "minimum": 1, "default": 20000 }
              }
            },
            "sessions": {
              "type": "object",
              "description": "Session retention/prune policy (w8 session prune and pruneOnStart). Zero disables a limit.",
              "properties": {
                "retentionDays": { "type": "integer", "minimum": 0, "default": 0, "description": "Soft-delete sessions older than N days (0 = disabled)" },
                "maxPerDirectory": { "type": "integer", "minimum": 0, "default": 0, "description": "Keep at most N newest sessions per cwd directory (0 = disabled)" },
                "maxTotalMB": { "type": "integer", "minimum": 0, "default": 0, "description": "Soft-delete oldest sessions until total size fits N MB (0 = disabled)" },
                "trashRetentionDays": { "type": "integer", "minimum": 1, "default": 7, "description": "Permanently delete .trash entries older than N days" },
                "pruneOnStart": { "type": "boolean", "default": false, "description": "Run prune once before entering ACP when any limit is enabled" }
              }
            },
            "context": {
              "type": "object",
              "description": "wait extension: context-maintenance tuning (prompt-cache-aware automatic reduction)",
              "properties": {
                "reduction": {
                  "type": "object",
                  "properties": {
                    "minSavingTokens": { "type": "integer", "minimum": 0, "default": 8000, "description": "Minimum tokens an automatic reduction must save to break the prompt cache (0 = any saving)" },
                    "protectRecentTokens": { "type": "integer", "minimum": 0, "default": 40000, "description": "Most recent tokens automatic reductions must never touch" },
                    "cacheTtlSeconds": { "type": "integer", "minimum": 0, "default": 300, "description": "Seconds after which a prior model request counts as a cold prompt cache (0 = always cold)" }
                  }
                }
              }
            },
            "runtime": {
              "type": "object",
              "description": "wait extension: runtime bounds",
              "properties": {
                "maxToolSteps": { "type": "integer", "minimum": 0, "maximum": 2147483647, "default": 0, "description": "Maximum model-tool loop steps in one turn; 0 = unlimited, a positive value caps the loop" },
                "maxRequestImages": { "type": "integer", "minimum": 0, "maximum": 1000, "default": 8, "description": "Maximum images attached to one model request; images beyond it are evicted" },
                "incompleteRecoveries": { "type": "integer", "minimum": 0, "maximum": 100, "default": 3, "description": "Compaction retries after an empty/incomplete model response" },
                "shutdownTimeoutMs": { "type": "integer", "minimum": 100, "maximum": 60000, "default": 3000, "description": "Graceful shutdown budget in milliseconds" }
              }
            },
            "retry": {
              "type": "object",
              "description": "wait extension: provider retry policy",
              "properties": {
                "attempts": { "type": "integer", "minimum": 1, "maximum": 10, "default": 3, "description": "Maximum provider attempts per request" },
                "maxDelayMs": { "type": "integer", "minimum": 0, "maximum": 600000, "default": 30000, "description": "Cap on retry delay in milliseconds, including Retry-After" }
              }
            }
          },
          "$defs": {
            "permissionRule": {
              "type": "object",
              "description": "Whole-value wildcard rule: '*' matches any characters (including '/'), '?' matches one character, backslashes normalize to '/'. Rules are last-match-wins; no match -> ask.",
              "properties": {
                "action": {
                  "type": "string",
                  "description": "Wildcard or action name: read, edit, glob, grep, shell, execute, external_directory, webfetch, websearch, <server>_<tool> (MCP; non [A-Za-z0-9_-] chars replaced by '_').",
                  "examples": ["read", "edit", "glob", "grep", "shell", "execute", "external_directory", "github_get_issue"]
                },
                "resource": {
                  "type": "string",
                  "description": "Resource to match: path (read/edit/external_directory expand leading ~, ~/, $HOME, $HOME/), command (shell trailing ' *' also matches the bare command), query, or '*' for MCP tools."
                },
                "effect": { "type": "string", "enum": ["allow", "ask", "deny"], "default": "ask" }
              },
              "required": ["action", "resource"]
            },
            "agent": {
              "type": "object",
              "properties": {
                "description": { "type": "string" },
                "mode": { "type": "string", "enum": ["primary", "subagent", "all"], "default": "primary" },
                "model": { "type": "string" },
                "prompt": { "type": "string", "description": "OpenCode agent prompt (wait alias: system)" },
                "system": { "type": "string", "deprecated": true },
                "temperature": { "type": "number" },
                "permission": {
                  "description": "OpenCode permission rules (array of {action,resource,effect}) or shorthand map.",
                  "oneOf": [
                    { "type": "array", "items": { "$ref": "#/$defs/permissionRule" } },
                    { "type": "object" }
                  ]
                },
                "permissions": {
                  "type": "array",
                  "deprecated": true,
                  "items": { "$ref": "#/$defs/permissionRule" }
                },
                "tools": {
                  "description": "OpenCode tool switches map { <tool>: boolean } (legacy wait: array of tool names).",
                  "oneOf": [
                    { "type": "array", "items": { "type": "string" } },
                    { "type": "object", "additionalProperties": { "type": "boolean" } }
                  ]
                },
                "hidden": { "type": "boolean", "description": "Hidden agents are excluded from the available agent list" },
                "disable": { "type": "boolean", "description": "Disabled agents are excluded from the available agent list" },
                "variant": { "type": "string", "description": "Default model variant name; selects the matching enabled model variant as the initial session model" }
              }
            },
            "command": {
              "type": "object",
              "properties": {
                "template": { "type": "string" },
                "description": { "type": "string" },
                "agent": { "type": "string" },
                "model": { "type": "string" },
                "subtask": { "type": "boolean" }
              },
              "required": ["template"]
            },
            "skillsConfig": {
              "type": "object",
              "properties": {
                "paths": { "type": "array", "items": { "type": "string" } },
                "disable": { "type": "boolean", "description": "When true no skills are discovered" },
                "enabled": { "type": "array", "items": { "type": "string" }, "description": "Allow-list of skill names" }
              },
              "additionalProperties": {
                "oneOf": [
                  { "type": "boolean" },
                  { "type": "object", "properties": { "disable": { "type": "boolean" }, "enabled": { "type": "boolean" } } }
                ]
              }
            },
            "mcpTimeout": {
              "type": "object",
              "properties": {
                "startup": { "type": "integer", "minimum": 1, "default": 30000, "description": "Connect/startup timeout (ms)" },
                "catalog": { "type": "integer", "minimum": 1, "description": "tools/list (catalog) timeout (ms); falls back to the execution timeout" },
                "execution": { "type": "integer", "minimum": 1, "default": 30000, "description": "Tool call timeout (ms)" }
              }
            },
            "mcpServer": {
              "type": "object",
              "properties": {
                "type": { "type": "string", "enum": ["local", "stdio", "remote", "http"] },
                "url": { "type": "string" },
                "command": {
                  "oneOf": [
                    { "type": "string" },
                    { "type": "array", "items": { "type": "string" } }
                  ]
                },
                "args": { "type": "array", "items": { "type": "string" } },
                "environment": { "type": "object", "additionalProperties": { "type": "string" } },
                "cwd": { "type": "string", "description": "Working directory for local stdio servers" },
                "headers": { "type": "object", "additionalProperties": { "type": "string" } },
                "disabled": { "type": "boolean", "default": false, "description": "OpenCode v2: disabled servers are not loaded" },
                "timeout": {
                  "oneOf": [
                    { "type": "integer", "minimum": 1 },
                    { "$ref": "#/$defs/mcpTimeout" }
                  ]
                },
                "enabled": { "type": "boolean", "deprecated": true, "description": "Deprecated alias for !disabled (warning)" },
                "timeoutMs": { "type": "integer", "deprecated": true, "description": "Deprecated alias mapping to timeout.startup and timeout.execution (warning)" }
              }
            },
            "shellObject": {
              "type": "object",
              "properties": {
                "kind": { "type": "string", "default": "auto" },
                "path": { "type": "string" },
                "args": { "type": "array", "items": { "type": "string" } },
                "timeoutMs": { "type": "integer", "default": 120000 }
              }
            },
            "provider": {
              "type": "object",
              "properties": {
                "api": {
                  "type": "string",
                  "enum": ["openai-completions", "openai-responses", "anthropic-messages", "google-generative-ai"],
                  "default": "openai-completions"
                },
                "npm": { "type": "string", "description": "OpenCode provider package name (parsed only)" },
                "name": { "type": "string" },
                "baseURL": { "type": "string", "description": "OpenCode-style base URL; legacy alias baseUrl is also accepted." },
                "auth": { "type": "string", "examples": ["none", "bearer"] },
                "apiKeyEnv": { "type": "string" },
                "apiKey": { "type": "string" },
                "promptCacheSessionHeader": { "type": "string" },
                "headers": { "type": "object", "additionalProperties": { "type": "string" } },
                "timeoutMs": { "type": "integer", "minimum": 1 },
                "options": {
                  "type": "object",
                  "description": "OpenCode provider options: apiKey ({env:VAR}), baseURL, headers, timeout (ms). Flattened into provider fields by ConfigLoader.",
                  "properties": {
                    "apiKey": { "type": "string" },
                    "baseURL": { "type": "string" },
                    "headers": { "type": "object", "additionalProperties": { "type": "string" } },
                    "timeout": { "type": "integer", "minimum": 1 }
                  }
                },
                "models": {
                  "description": "OpenCode model map (<modelId> -> model) or legacy array of { id, ... } entries; hoisted into the top-level models table as provider/modelId.",
                  "oneOf": [
                    { "type": "object", "additionalProperties": { "$ref": "#/$defs/model" } },
                    { "type": "array", "items": { "$ref": "#/$defs/model" } }
                  ]
                }
              }
            },
            "thinking": {
              "type": "object",
              "properties": {
                "mode": { "type": "string", "examples": ["effort"] },
                "efforts": { "type": "array", "items": { "type": "string" } }
              }
            },
            "model": {
              "type": "object",
              "properties": {
                "provider": { "type": "string" },
                "api": { "type": "string" },
                "id": { "type": "string" },
                "name": { "type": "string" },
                "contextWindow": { "type": "integer", "default": 200000 },
                "maxOutput": { "type": "integer", "default": 8192 },
                "maxTokens": { "type": "integer", "deprecated": true, "description": "Alias for limit.output" },
                "limit": {
                  "type": "object",
                  "properties": {
                    "context": { "type": "integer", "minimum": 1, "description": "Maps to contextWindow" },
                    "output": { "type": "integer", "minimum": 1, "description": "Maps to maxOutput" }
                  }
                },
                "vision": { "type": "boolean", "default": false },
                "reasoning": { "type": "boolean" },
                "toolCall": { "type": "boolean", "default": true },
                "thinking": { "$ref": "#/$defs/thinking" },
                "variants": {
                  "type": "object",
                  "description": "OpenCode model variants. Enabled variants with effort/reasoningEffort are exposed as ACP models '<model>:<variant>' and applied to requests; other keys are parsed only",
                  "additionalProperties": {
                    "type": "object",
                    "properties": {
                      "effort": { "type": "string" },
                      "reasoningEffort": { "type": "string" },
                      "verbosity": { "type": "string" },
                      "textVerbosity": { "type": "string" },
                      "thinkingBudget": { "type": "integer" },
                      "disabled": { "type": "boolean" }
                    }
                  }
                },
                "options": { "type": "object", "description": "OpenCode model options (parsed and exposed only; not applied to requests)" },
                "compatibility": {
                  "type": "object",
                  "description": "OpenCode provider compatibility hints (parsed and exposed only; protocol behavior unchanged)",
                  "properties": {
                    "supportsStore": { "type": "boolean" },
                    "supportsDeveloperRole": { "type": "boolean" },
                    "supportsReasoningEffort": { "type": "boolean" },
                    "supportsUsageInStreaming": { "type": "boolean" },
                    "supportsStrictTools": { "type": "boolean" },
                    "supportsToolChoice": { "type": "boolean" },
                    "supportsTools": { "type": "boolean" },
                    "supportsSystemMessage": { "type": "boolean" },
                    "requiresToolsAfterSystem": { "type": "boolean" },
                    "requiresAssistantAfterToolResult": { "type": "boolean" },
                    "requiresReasoningContentOnAssistantMessages": { "type": "boolean" },
                    "maxTokensField": { "type": "string" },
                    "thinkingFormat": { "type": "string" }
                  }
                }
              }
            }
          }
        }
        """;
}
