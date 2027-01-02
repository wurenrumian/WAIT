namespace Wait.Cli.Config;

public static partial class ConfigLoader
{
    // ------------------------------------------------------------------ nested known keys
    //
    // Normalizers above rewrite legacy / OpenCode keys into canonical fields before this pass runs,
    // so these lists describe the post-normalization shape. Unknown keys are otherwise dropped
    // silently by the deserializer, which hid typos inside deep sections (~30 wait-extension keys).

    private static readonly string[] PermissionRuleKnownKeys = ["action", "resource", "effect"];
    private static readonly string[] PolicyRuleKnownKeys = ["action", "resource", "effect"];

    private static readonly string[] AgentKnownKeys =
    [
        "description", "mode", "model", "system", "permissions", "tools", "toolSwitches",
        "temperature", "hidden", "variant", "disable",
    ];

    private static readonly string[] McpKnownKeys = ["servers", "timeout", "idleTimeoutMs"];
    private static readonly string[] McpTimeoutKnownKeys = ["startup", "catalog", "execution"];
    private static readonly string[] McpServerKnownKeys =
    [
        "type", "url", "command", "args", "environment", "headers", "cwd", "disabled", "timeout",
    ];

    private static readonly string[] CompactionKnownKeys =
    [
        "auto", "preSummary", "reservePercent", "reserveMinTokens", "keepRecentTokens", "maxTokens",
        "preSummaryAtPercent", "compactionInstructions", "agentCompactMinRatio", "cooldownSteps",
        "idle", "summaryMaxTokens",
    ];
    private static readonly string[] CompactionIdleKnownKeys = ["thresholdTokens", "afterSeconds"];

    private static readonly string[] ToolOutputKnownKeys =
    [
        "maxLines", "maxLineChars", "inlineMaxBytes", "headBytes", "tailBytes", "tailLines",
        "readDefaultLimit", "readMaxPageBytes", "readMaxLineChars", "globLimit", "grepLimit",
    ];
    private static readonly string[] ImagesKnownKeys =
        ["noAutoResize", "maxDimension", "maxBytes", "evictionStep", "blockImages"];
    private static readonly string[] CodeModeKnownKeys =
    [
        "enabled", "engine", "targets", "timeoutMs", "memoryLimitMb", "maxOutputTokens",
        "maxDirectToolsPerServer", "maxDirectSchemaTokens",
    ];
    private static readonly string[] ProviderKnownKeys =
    [
        "api", "baseUrl", "auth", "apiKeyEnv", "apiKey", "promptCacheSessionHeader", "headers",
        "npm", "name", "timeoutMs",
    ];
    private static readonly string[] ModelKnownKeys =
    [
        "id", "provider", "api", "name", "contextWindow", "maxOutput", "vision", "reasoning", "toolCall",
        "thinking", "variants", "compatibility", "options",
    ];
    private static readonly string[] ModelThinkingKnownKeys = ["mode", "efforts"];
    private static readonly string[] ModelVariantKnownKeys =
        ["effort", "reasoningEffort", "verbosity", "textVerbosity", "thinkingBudget", "disabled"];
    private static readonly string[] ModelCompatibilityKnownKeys =
        [.. ModelCompatibilityBoolKeys, "maxTokensField", "thinkingFormat"];

    private static readonly string[] CommandKnownKeys = ["template", "description", "agent", "model", "subtask"];
    private static readonly string[] SkillsOptionsKnownKeys = ["paths", "disable", "enabled", "entries"];
    private static readonly string[] SkillEntryKnownKeys = ["disable", "enabled"];
    private static readonly string[] WebSearchKnownKeys =
        ["enabled", "provider", "apiKey", "endpoint", "maxResults", "timeoutMs"];
    private static readonly string[] SessionsKnownKeys =
        ["retentionDays", "maxPerDirectory", "maxTotalMB", "trashRetentionDays", "pruneOnStart"];
    private static readonly string[] ContextKnownKeys = ["reduction"];
    private static readonly string[] ReductionKnownKeys =
        ["protectRecentTokens"];
    private static readonly string[] RuntimeKnownKeys =
    [
        "maxToolSteps", "maxRequestImages", "incompleteRecoveries", "shutdownTimeoutMs",
        "toolProgress", "subagents",
    ];
    private static readonly string[] SubagentsKnownKeys =
    [
        "enabled", "allowedAgents", "maxConcurrent", "maxRunsPerTurn", "maxStepsPerRun", "timeoutMs",
    ];
    private static readonly string[] ToolProgressKnownKeys = ["preview", "previewMaxBytes"];
    private static readonly string[] RetryKnownKeys = ["attempts", "maxDelayMs"];
    private static readonly string[] ShellKnownKeys = ["kind", "path", "args", "timeoutMs"];

    private static readonly HashSet<string> KnownPermissionActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "read", "edit", "glob", "grep", "shell", "webfetch", "websearch", "execute", "mcp", "compact",
        "external_directory", "subagent",
    };

    private static void ValidateKnownKeys(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        ValidateMap(tree, "agents", (name, agent) =>
            WarnUnknownKeys(agent, AgentKnownKeys, $"agent.{name}", path, warnings));

        ValidateListItems(tree, "permissions", (item, prefix) =>
            WarnUnknownKeys(item, PermissionRuleKnownKeys, prefix, path, warnings));

        ValidateListItems(tree, "policies", (item, prefix) =>
            WarnUnknownKeys(item, PolicyRuleKnownKeys, prefix, path, warnings));

        if (TryGetObject(tree, "mcp", out var mcp))
        {
            WarnUnknownKeys(mcp, McpKnownKeys, "mcp", path, warnings);
            if (TryGetObject(mcp, "timeout", out var timeout))
            {
                WarnUnknownKeys(timeout, McpTimeoutKnownKeys, "mcp.timeout", path, warnings);
            }

            ValidateMap(mcp, "servers", (name, server) =>
            {
                var prefix = $"mcp.servers.{name}";
                WarnUnknownKeys(server, McpServerKnownKeys, prefix, path, warnings);
                if (TryGetObject(server, "timeout", out var serverTimeout))
                {
                    WarnUnknownKeys(serverTimeout, McpTimeoutKnownKeys, $"{prefix}.timeout", path, warnings);
                }
            });
        }

        if (TryGetObject(tree, "compaction", out var compaction))
        {
            WarnUnknownKeys(compaction, CompactionKnownKeys, "compaction", path, warnings);
            if (TryGetObject(compaction, "idle", out var idle))
            {
                WarnUnknownKeys(idle, CompactionIdleKnownKeys, "compaction.idle", path, warnings);
            }
        }

        if (TryGetObject(tree, "tool_output", out var toolOutput))
        {
            WarnUnknownKeys(toolOutput, ToolOutputKnownKeys, "tool_output", path, warnings);
        }

        if (TryGetObject(tree, "images", out var images))
        {
            WarnUnknownKeys(images, ImagesKnownKeys, "images", path, warnings);
        }

        if (TryGetObject(tree, "codeMode", out var codeMode))
        {
            WarnUnknownKeys(codeMode, CodeModeKnownKeys, "codeMode", path, warnings);
        }

        ValidateMap(tree, "providers", (name, provider) =>
            WarnUnknownKeys(provider, ProviderKnownKeys, $"provider.{name}", path, warnings));

        ValidateMap(tree, "models", (id, model) =>
        {
            WarnUnknownKeys(model, ModelKnownKeys, $"models.{id}", path, warnings);
            if (TryGetObject(model, "thinking", out var thinking))
            {
                WarnUnknownKeys(thinking, ModelThinkingKnownKeys, $"models.{id}.thinking", path, warnings);
            }

            if (TryGetObject(model, "variants", out var variants))
            {
                foreach (var (variantName, value) in variants)
                {
                    if (value is Dictionary<string, object?> variant)
                    {
                        WarnUnknownKeys(variant, ModelVariantKnownKeys, $"models.{id}.variants.{variantName}", path, warnings);
                    }
                }
            }

            if (TryGetObject(model, "compatibility", out var compatibility))
            {
                WarnUnknownKeys(compatibility, ModelCompatibilityKnownKeys, $"models.{id}.compatibility", path, warnings);
            }
        });

        ValidateMap(tree, "command", (name, command) =>
            WarnUnknownKeys(command, CommandKnownKeys, $"command.{name}", path, warnings));

        if (TryGetObject(tree, "skillsOptions", out var skillsOptions))
        {
            WarnUnknownKeys(skillsOptions, SkillsOptionsKnownKeys, "skillsOptions", path, warnings);
            ValidateMap(skillsOptions, "entries", (name, entry) =>
                WarnUnknownKeys(entry, SkillEntryKnownKeys, $"skillsOptions.entries.{name}", path, warnings));
        }

        if (TryGetObject(tree, "websearch", out var websearch))
        {
            WarnUnknownKeys(websearch, WebSearchKnownKeys, "websearch", path, warnings);
        }

        if (TryGetObject(tree, "sessions", out var sessions))
        {
            WarnUnknownKeys(sessions, SessionsKnownKeys, "sessions", path, warnings);
        }

        if (TryGetObject(tree, "context", out var context))
        {
            WarnUnknownKeys(context, ContextKnownKeys, "context", path, warnings);
            if (TryGetObject(context, "reduction", out var reduction))
            {
                WarnUnknownKeys(reduction, ReductionKnownKeys, "context.reduction", path, warnings);
            }
        }

        if (TryGetObject(tree, "runtime", out var runtime))
        {
            WarnUnknownKeys(runtime, RuntimeKnownKeys, "runtime", path, warnings);
            if (TryGetObject(runtime, "subagents", out var subagents))
            {
                WarnUnknownKeys(subagents, SubagentsKnownKeys, "runtime.subagents", path, warnings);
            }

            if (TryGetObject(runtime, "toolProgress", out var toolProgress))
            {
                WarnUnknownKeys(toolProgress, ToolProgressKnownKeys, "runtime.toolProgress", path, warnings);
            }
        }

        if (TryGetObject(tree, "retry", out var retry))
        {
            WarnUnknownKeys(retry, RetryKnownKeys, "retry", path, warnings);
        }

        if (TryGetObject(tree, "shell", out var shell))
        {
            WarnUnknownKeys(shell, ShellKnownKeys, "shell", path, warnings);
        }
    }

    private static bool TryGetObject(
        Dictionary<string, object?> dict,
        string key,
        out Dictionary<string, object?> value)
    {
        if (TryGetKey(dict, key, out var actualKey) && dict[actualKey] is Dictionary<string, object?> obj)
        {
            value = obj;
            return true;
        }

        value = null!;
        return false;
    }

    private static void ValidateMap(
        Dictionary<string, object?> parent,
        string key,
        Action<string, Dictionary<string, object?>> validate)
    {
        if (!TryGetObject(parent, key, out var map))
        {
            return;
        }

        foreach (var (name, value) in map)
        {
            if (value is Dictionary<string, object?> obj)
            {
                validate(name, obj);
            }
        }
    }

    private static void ValidateListItems(
        Dictionary<string, object?> parent,
        string key,
        Action<Dictionary<string, object?>, string> validate)
    {
        if (!TryGetKey(parent, key, out var actualKey) || parent[actualKey] is not List<object?> list)
        {
            return;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is Dictionary<string, object?> item)
            {
                validate(item, $"{key}[{i}]");
            }
        }
    }

    private static void WarnUnknownKeys(
        Dictionary<string, object?> section,
        string[] known,
        string prefix,
        string path,
        List<string> warnings)
    {
        foreach (var key in section.Keys)
        {
            if (known.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            AddWarning(warnings, $"unknown key: {prefix}.{key} (in {path})");
        }
    }

    // ------------------------------------------------------------------ permission rule validation

    /// <summary>
    /// Warns on ineffective permission rules: an unknown effect silently degrades to <c>ask</c>, and
    /// an unknown action never matches — with the base <c>*/* allow</c> policy that means a mistyped
    /// deny rule silently leaves the action allowed.
    /// </summary>
    private static void ValidatePermissionRule(
        string action,
        string resource,
        string effect,
        string location,
        List<string> warnings)
    {
        _ = resource;
        var trimmedEffect = (effect ?? string.Empty).Trim();
        if (!trimmedEffect.Equals("allow", StringComparison.OrdinalIgnoreCase) &&
            !trimmedEffect.Equals("ask", StringComparison.OrdinalIgnoreCase) &&
            !trimmedEffect.Equals("deny", StringComparison.OrdinalIgnoreCase))
        {
            AddWarning(warnings, $"invalid permission effect '{effect}' in {location}: expected allow|ask|deny (treated as ask)");
        }

        var trimmedAction = (action ?? string.Empty).Trim();
        if (trimmedAction.Length == 0)
        {
            AddWarning(warnings, $"invalid permission rule in {location}: missing action");
            return;
        }

        if (trimmedAction == "*" ||
            trimmedAction.IndexOfAny(['*', '?']) >= 0 ||
            KnownPermissionActions.Contains(trimmedAction))
        {
            return;
        }

        if (trimmedAction.Contains('_', StringComparison.Ordinal))
        {
            return; // MCP tool actions are <server>_<tool>.
        }

        AddWarning(
            warnings,
            $"unknown permission action '{action}' in {location}: expected " +
            "read|edit|glob|grep|shell|webfetch|websearch|execute|mcp|compact|external_directory|subagent, " +
            "'*' wildcard, or an MCP '<server>_<tool>' action");
    }
}
