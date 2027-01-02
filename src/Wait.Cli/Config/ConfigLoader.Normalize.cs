using System.Globalization;

namespace Wait.Cli.Config;

public static partial class ConfigLoader
{
    // ------------------------------------------------------------------ layer normalization (OpenCode v2 keys)

    private static void NormalizeLayer(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        if (TryGetKey(tree, "compaction", out var compactionKey) &&
            tree[compactionKey] is Dictionary<string, object?> compaction)
        {
            NormalizeCompaction(compaction, path, warnings);
        }

        if (TryGetKey(tree, "mcp", out var mcpKey) && tree[mcpKey] is Dictionary<string, object?> mcp)
        {
            NormalizeMcp(mcp, path, warnings);
        }

        if (TryGetKey(tree, "tool_output", out var toolOutputKey) &&
            tree[toolOutputKey] is Dictionary<string, object?> toolOutput)
        {
            NormalizeToolOutput(toolOutput, path, warnings);
        }

        if (TryGetKey(tree, "sessions", out var sessionsKey) && tree[sessionsKey] is not null)
        {
            if (tree[sessionsKey] is Dictionary<string, object?> sessions)
            {
                NormalizeSessions(sessions, path, warnings);
            }
            else
            {
                AddWarning(warnings, $"invalid sessions in {path}: expected object");
                tree.Remove(sessionsKey);
            }
        }

        if (TryGetKey(tree, "context", out var contextKey) && tree[contextKey] is not null)
        {
            if (tree[contextKey] is Dictionary<string, object?> context)
            {
                NormalizeContext(context, path, warnings);
            }
            else
            {
                AddWarning(warnings, $"invalid context in {path}: expected object");
                tree.Remove(contextKey);
            }
        }

        if (TryGetKey(tree, "runtime", out var runtimeKey) && tree[runtimeKey] is not null)
        {
            if (tree[runtimeKey] is Dictionary<string, object?> runtime)
            {
                NormalizeRuntime(runtime, path, warnings);
            }
            else
            {
                AddWarning(warnings, $"invalid runtime in {path}: expected object");
                tree.Remove(runtimeKey);
            }
        }

        if (TryGetKey(tree, "retry", out var retryKey) && tree[retryKey] is not null)
        {
            if (tree[retryKey] is Dictionary<string, object?> retry)
            {
                NormalizeRetry(retry, path, warnings);
            }
            else
            {
                AddWarning(warnings, $"invalid retry in {path}: expected object");
                tree.Remove(retryKey);
            }
        }

        NormalizeProviders(tree, path, warnings);
        NormalizeAgents(tree, path, warnings);
        NormalizeSkills(tree, path, warnings);
        NormalizeCommands(tree, path, warnings);
        NormalizeInstructions(tree, path, warnings);
        ValidateKnownKeys(tree, path, warnings);
    }

    private static readonly string[] SessionNumericKeys =
    [
        "retentionDays", "maxPerDirectory", "maxTotalMB", "trashRetentionDays",
    ];

    private static void NormalizeSessions(Dictionary<string, object?> sessions, string path, List<string> warnings)
    {
        foreach (var key in SessionNumericKeys)
        {
            if (!TryGetKey(sessions, key, out var actualKey) || sessions[actualKey] is null)
            {
                continue;
            }

            if (TryGetLong(sessions[actualKey], out var value))
            {
                if (key == "trashRetentionDays")
                {
                    if (value < 1)
                    {
                        value = 1;
                    }
                }
                else if (value < 0)
                {
                    value = 0;
                }

                sessions[actualKey] = value;
            }
            else
            {
                AddWarning(warnings, $"invalid sessions.{key} in {path}: expected integer");
                sessions[actualKey] = key == "trashRetentionDays" ? 7L : 0L;
            }
        }

        if (TryGetKey(sessions, "pruneOnStart", out var pruneKey) &&
            sessions[pruneKey] is not null &&
            sessions[pruneKey] is not bool)
        {
            AddWarning(warnings, $"invalid sessions.pruneOnStart in {path}: expected boolean");
            sessions[pruneKey] = false;
        }
    }

    private static readonly string[] LegacyCompactionKeys =
    [
        "keepRecentTokens", "reservePercent", "reserveMinTokens", "maxTokens",
        "preSummary", "preSummaryAtPercent", "compactionInstructions",
    ];

    private static void NormalizeCompaction(Dictionary<string, object?> compaction, string path, List<string> warnings)
    {
        foreach (var key in LegacyCompactionKeys)
        {
            if (TryGetKey(compaction, key, out var actualKey) && compaction[actualKey] is not null)
            {
                AddWarning(warnings, $"compaction.{key} is deprecated (in {path})");
            }
        }

        if (TryGetKey(compaction, "background", out var backgroundKey) && compaction[backgroundKey] is not null)
        {
            if (compaction[backgroundKey] is bool background)
            {
                SetKey(compaction, "preSummary", background);
            }
            else
            {
                AddWarning(warnings, $"invalid compaction.background in {path}: expected boolean");
            }

            RemoveKey(compaction, "background");
        }

        if (TryGetKey(compaction, "buffer", out var bufferKey) && compaction[bufferKey] is not null)
        {
            var buffer = compaction[bufferKey];
            if (buffer is string percentText)
            {
                var trimmed = percentText.Trim();
                if (trimmed.EndsWith('%') &&
                    double.TryParse(trimmed[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var percent))
                {
                    SetKey(compaction, "reservePercent", percent);
                }
                else
                {
                    AddWarning(warnings, $"invalid compaction.buffer in {path}: expected \"<percent>%\" or token count");
                }
            }
            else if (TryGetLong(buffer, out var tokens) && tokens >= 0)
            {
                SetKey(compaction, "reserveMinTokens", tokens);
                SetKey(compaction, "reservePercent", 0L);
            }
            else
            {
                AddWarning(warnings, $"invalid compaction.buffer in {path}: expected \"<percent>%\" or token count");
            }

            RemoveKey(compaction, "buffer");
        }

        if (TryGetKey(compaction, "keep", out var keepKey) && compaction[keepKey] is not null)
        {
            if (compaction[keepKey] is Dictionary<string, object?> keep &&
                TryGetKey(keep, "tokens", out var tokensKey) &&
                TryGetLong(keep[tokensKey], out var keepTokens))
            {
                SetKey(compaction, "keepRecentTokens", keepTokens);
            }
            else
            {
                AddWarning(warnings, $"invalid compaction.keep in {path}: expected {{ \"tokens\": <int> }}");
            }

            RemoveKey(compaction, "keep");
        }

        if (TryGetKey(compaction, "reserved", out var reservedKey) && compaction[reservedKey] is not null)
        {
            if (TryGetLong(compaction[reservedKey], out var reservedTokens))
            {
                SetKey(compaction, "reserveMinTokens", reservedTokens);
            }
            else
            {
                AddWarning(warnings, $"invalid compaction.reserved in {path}: expected integer");
            }

            RemoveKey(compaction, "reserved");
        }

        if (TryGetKey(compaction, "preserve_recent_tokens", out var preserveKey) &&
            compaction[preserveKey] is not null)
        {
            if (TryGetLong(compaction[preserveKey], out var preservedTokens))
            {
                SetKey(compaction, "keepRecentTokens", preservedTokens);
            }
            else
            {
                AddWarning(warnings, $"invalid compaction.preserve_recent_tokens in {path}: expected integer");
            }

            RemoveKey(compaction, "preserve_recent_tokens");
        }

        if (RemoveKey(compaction, "tail_turns"))
        {
            AddWarning(warnings, $"compaction.tail_turns is not supported and was ignored (in {path})");
        }

        if (RemoveKey(compaction, "prune"))
        {
            AddWarning(warnings, $"compaction.prune is deprecated and was ignored (in {path})");
        }

        NormalizeRangedDouble(compaction, "agentCompactMinRatio", "compaction.agentCompactMinRatio", path, warnings, 0, 1);
        NormalizeRangedLong(compaction, "cooldownSteps", "compaction.cooldownSteps", path, warnings, 0, 100);
        NormalizeRangedLong(compaction, "summaryMaxTokens", "compaction.summaryMaxTokens", path, warnings, 1, int.MaxValue);

        if (TryGetKey(compaction, "idle", out var idleKey) && compaction[idleKey] is not null)
        {
            if (compaction[idleKey] is Dictionary<string, object?> idle)
            {
                NormalizeRangedLong(idle, "thresholdTokens", "compaction.idle.thresholdTokens", path, warnings, 0, int.MaxValue);
                NormalizeRangedLong(idle, "afterSeconds", "compaction.idle.afterSeconds", path, warnings, 0, int.MaxValue);
            }
            else
            {
                AddWarning(warnings, $"invalid compaction.idle in {path}: expected object {{thresholdTokens,afterSeconds}}");
                compaction.Remove(idleKey);
            }
        }
    }

    private static void NormalizeMcp(Dictionary<string, object?> mcp, string path, List<string> warnings)
    {
        // Direct mcp.<name> entries are aliases for mcp.servers.<name> (OpenCode compatible).
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "servers", "timeout", "idleTimeoutMs" };
        var aliasEntries = new List<KeyValuePair<string, object?>>();
        foreach (var (key, value) in mcp.ToArray())
        {
            if (!reserved.Contains(key) && value is Dictionary<string, object?>)
            {
                aliasEntries.Add(new KeyValuePair<string, object?>(key, value));
            }
        }

        if (TryGetKey(mcp, "timeout", out var timeoutKey) && mcp[timeoutKey] is not null)
        {
            NormalizeTimeoutValue(mcp, timeoutKey, "mcp.timeout", path, warnings);
        }

        NormalizeRangedLong(mcp, "idleTimeoutMs", "mcp.idleTimeoutMs", path, warnings, 0, int.MaxValue);

        var hasServers = false;
        Dictionary<string, object?> servers;
        if (TryGetKey(mcp, "servers", out var serversKey) &&
            mcp[serversKey] is Dictionary<string, object?> existingServers)
        {
            hasServers = true;
            servers = existingServers;
        }
        else
        {
            servers = new Dictionary<string, object?>(StringComparer.Ordinal);
        }

        foreach (var (name, value) in aliasEntries)
        {
            RemoveKey(mcp, name);
            if (!servers.ContainsKey(name))
            {
                servers[name] = Clone(value);
            }
        }

        if (hasServers || aliasEntries.Count > 0)
        {
            SetKey(mcp, "servers", servers);
        }

        foreach (var (name, value) in servers)
        {
            if (value is Dictionary<string, object?> server)
            {
                NormalizeMcpServer(name, server, path, warnings);
            }
        }
    }

    private static void NormalizeMcpServer(
        string name,
        Dictionary<string, object?> server,
        string path,
        List<string> warnings)
    {
        if (TryGetKey(server, "enabled", out var enabledKey) && server[enabledKey] is not null)
        {
            if (server[enabledKey] is bool enabled && !TryGetKey(server, "disabled", out _))
            {
                SetKey(server, "disabled", !enabled);
            }

            RemoveKey(server, "enabled");
            AddWarning(warnings, $"mcp.servers.{name}.enabled is deprecated, use disabled (in {path})");
        }

        if (TryGetKey(server, "timeoutMs", out var timeoutMsKey) && server[timeoutMsKey] is not null)
        {
            if (TryGetLong(server[timeoutMsKey], out var timeoutMs) &&
                timeoutMs > 0 &&
                !TryGetKey(server, "timeout", out _))
            {
                SetKey(server, "timeout", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["startup"] = timeoutMs,
                    ["execution"] = timeoutMs,
                });
            }

            RemoveKey(server, "timeoutMs");
            AddWarning(warnings, $"mcp.servers.{name}.timeoutMs is deprecated, use timeout (in {path})");
        }

        if (TryGetKey(server, "timeout", out var timeoutKey) && server[timeoutKey] is not null)
        {
            NormalizeTimeoutValue(server, timeoutKey, $"mcp.servers.{name}.timeout", path, warnings);
        }
    }

    private static void NormalizeTimeoutValue(
        Dictionary<string, object?> owner,
        string timeoutKey,
        string label,
        string path,
        List<string> warnings)
    {
        var value = owner[timeoutKey];
        if (TryGetLong(value, out var milliseconds))
        {
            owner[timeoutKey] = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["startup"] = milliseconds,
                ["execution"] = milliseconds,
            };
            return;
        }

        if (value is not Dictionary<string, object?> timeoutObj)
        {
            AddWarning(warnings, $"invalid {label} in {path}: expected integer or object {{startup,catalog,execution}}");
            RemoveKey(owner, timeoutKey);
            return;
        }

        foreach (var key in timeoutObj.Keys.ToArray())
        {
            var raw = timeoutObj[key];
            if (raw is null)
            {
                continue;
            }

            if (TryGetLong(raw, out var ms) && ms > 0)
            {
                timeoutObj[key] = ms;
                continue;
            }

            AddWarning(warnings, $"invalid {label}.{key} in {path}: expected positive integer");
            timeoutObj.Remove(key);
        }
    }

    private static void NormalizeToolOutput(Dictionary<string, object?> toolOutput, string path, List<string> warnings)
    {
        if (TryGetKey(toolOutput, "max_lines", out var maxLinesKey) && toolOutput[maxLinesKey] is not null)
        {
            if (TryGetLong(toolOutput[maxLinesKey], out var maxLines) && maxLines > 0)
            {
                SetKey(toolOutput, "maxLines", maxLines);
            }
            else
            {
                AddWarning(warnings, $"invalid tool_output.max_lines in {path}: expected positive integer");
            }

            RemoveKey(toolOutput, "max_lines");
        }

        if (TryGetKey(toolOutput, "max_bytes", out var maxBytesKey) && toolOutput[maxBytesKey] is not null)
        {
            if (TryGetLong(toolOutput[maxBytesKey], out var maxBytes) && maxBytes > 0)
            {
                SetKey(toolOutput, "inlineMaxBytes", maxBytes);
            }
            else
            {
                AddWarning(warnings, $"invalid tool_output.max_bytes in {path}: expected positive integer");
            }

            RemoveKey(toolOutput, "max_bytes");
        }
    }

    // ------------------------------------------------------------------ providers / models normalization

    private static bool HasNonNullKey(Dictionary<string, object?> dict, string name) =>
        TryGetKey(dict, name, out var key) && dict[key] is not null;

    private static void ValidatePositiveLongField(
        Dictionary<string, object?> dict,
        string name,
        string label,
        string path,
        List<string> warnings)
    {
        if (!TryGetKey(dict, name, out var key) || dict[key] is null)
        {
            return;
        }

        if (TryGetLong(dict[key], out var value) && value > 0)
        {
            dict[key] = value;
            return;
        }

        AddWarning(warnings, $"invalid {label} in {path}: expected positive integer");
        dict.Remove(key);
    }

    private static void ValidateBoolField(
        Dictionary<string, object?> dict,
        string name,
        string label,
        string path,
        List<string> warnings)
    {
        if (!TryGetKey(dict, name, out var key) || dict[key] is null)
        {
            return;
        }

        if (dict[key] is bool)
        {
            return;
        }

        AddWarning(warnings, $"invalid {label} in {path}: expected boolean");
        dict.Remove(key);
    }

    private static void ValidateStringField(
        Dictionary<string, object?> dict,
        string name,
        string label,
        string path,
        List<string> warnings)
    {
        if (!TryGetKey(dict, name, out var key) || dict[key] is null)
        {
            return;
        }

        if (dict[key] is string)
        {
            return;
        }

        AddWarning(warnings, $"invalid {label} in {path}: expected string");
        dict.Remove(key);
    }

    private static void ValidateDoubleField(
        Dictionary<string, object?> dict,
        string name,
        string label,
        string path,
        List<string> warnings)
    {
        if (!TryGetKey(dict, name, out var key) || dict[key] is null)
        {
            return;
        }

        if (dict[key] is double or long)
        {
            dict[key] = Convert.ToDouble(dict[key], CultureInfo.InvariantCulture);
            return;
        }

        AddWarning(warnings, $"invalid {label} in {path}: expected number");
        dict.Remove(key);
    }

    // ------------------------------------------------------------------ wait extension knobs (context / runtime / retry)

    private static void NormalizeContext(Dictionary<string, object?> context, string path, List<string> warnings)
    {
        if (!TryGetKey(context, "reduction", out var reductionKey) || context[reductionKey] is null)
        {
            return;
        }

        if (context[reductionKey] is not Dictionary<string, object?> reduction)
        {
            AddWarning(warnings, $"invalid context.reduction in {path}: expected object");
            context.Remove(reductionKey);
            return;
        }

        NormalizeRangedLong(reduction, "protectRecentTokens", "context.reduction.protectRecentTokens", path, warnings, 0, long.MaxValue);
    }

    private static void NormalizeRuntime(Dictionary<string, object?> runtime, string path, List<string> warnings)
    {
        NormalizeRangedLong(runtime, "maxToolSteps", "runtime.maxToolSteps", path, warnings, 0, int.MaxValue);
        NormalizeRangedLong(runtime, "maxRequestImages", "runtime.maxRequestImages", path, warnings, 0, 1000);
        NormalizeRangedLong(runtime, "incompleteRecoveries", "runtime.incompleteRecoveries", path, warnings, 0, 100);
        NormalizeRangedLong(runtime, "shutdownTimeoutMs", "runtime.shutdownTimeoutMs", path, warnings, 100, 60000);

        if (TryGetKey(runtime, "subagents", out var subagentsKey) && runtime[subagentsKey] is not null)
        {
            if (runtime[subagentsKey] is Dictionary<string, object?> subagents)
            {
                NormalizeSubagents(subagents, path, warnings);
            }
            else
            {
                AddWarning(warnings, $"invalid runtime.subagents in {path}: expected object");
                runtime.Remove(subagentsKey);
            }
        }

        if (TryGetKey(runtime, "toolProgress", out var progressKey) && runtime[progressKey] is not null)
        {
            if (runtime[progressKey] is Dictionary<string, object?> progress)
            {
                NormalizeToolProgress(progress, path, warnings);
            }
            else
            {
                AddWarning(warnings, $"invalid runtime.toolProgress in {path}: expected object");
                runtime.Remove(progressKey);
            }
        }
    }

    private static void NormalizeSubagents(Dictionary<string, object?> subagents, string path, List<string> warnings)
    {
        ValidateBoolField(subagents, "enabled", "runtime.subagents.enabled", path, warnings);
        NormalizeRangedLong(subagents, "maxConcurrent", "runtime.subagents.maxConcurrent", path, warnings, 1, 16);
        NormalizeRangedLong(subagents, "maxRunsPerTurn", "runtime.subagents.maxRunsPerTurn", path, warnings, 1, 32);
        NormalizeRangedLong(subagents, "maxStepsPerRun", "runtime.subagents.maxStepsPerRun", path, warnings, 1, 100);
        NormalizeRangedLong(subagents, "timeoutMs", "runtime.subagents.timeoutMs", path, warnings, 1000, 3_600_000);

        if (!TryGetKey(subagents, "allowedAgents", out var allowedKey) || subagents[allowedKey] is null)
        {
            return;
        }

        if (subagents[allowedKey] is not List<object?> raw)
        {
            AddWarning(warnings, $"invalid runtime.subagents.allowedAgents in {path}: expected array of strings");
            subagents.Remove(allowedKey);
            return;
        }

        var normalized = new List<object?>(raw.Count);
        foreach (var item in raw)
        {
            if (item is string name && !string.IsNullOrWhiteSpace(name))
            {
                normalized.Add(name.Trim());
            }
            else if (item is not null)
            {
                AddWarning(warnings, $"invalid runtime.subagents.allowedAgents entry in {path}: expected non-empty string");
            }
        }

        subagents[allowedKey] = normalized;
    }

    private static void NormalizeToolProgress(Dictionary<string, object?> progress, string path, List<string> warnings)
    {
        ValidateBoolField(progress, "preview", "runtime.toolProgress.preview", path, warnings);
        NormalizeRangedLong(
            progress,
            "previewMaxBytes",
            "runtime.toolProgress.previewMaxBytes",
            path,
            warnings,
            0,
            ToolProgressConfig.MaxPreviewMaxBytes);
    }

    private static void NormalizeRetry(Dictionary<string, object?> retry, string path, List<string> warnings)
    {
        NormalizeRangedLong(retry, "attempts", "retry.attempts", path, warnings, 1, 10);
        NormalizeRangedLong(retry, "maxDelayMs", "retry.maxDelayMs", path, warnings, 0, 600000);
    }

    private static void NormalizeRangedLong(
        Dictionary<string, object?> dict,
        string key,
        string label,
        string path,
        List<string> warnings,
        long min,
        long max)
    {
        if (!TryGetKey(dict, key, out var actualKey) || dict[actualKey] is null)
        {
            return;
        }

        if (!TryGetLong(dict[actualKey], out var value))
        {
            AddWarning(warnings, $"invalid {label} in {path}: expected integer");
            dict.Remove(actualKey);
            return;
        }

        var clamped = Math.Clamp(value, min, max);
        if (clamped != value)
        {
            AddWarning(warnings, $"{label} {value} out of range ({min}..{max}) in {path}: clamped to {clamped}");
        }

        dict[actualKey] = clamped;
    }

    private static void NormalizeRangedDouble(
        Dictionary<string, object?> dict,
        string key,
        string label,
        string path,
        List<string> warnings,
        double min,
        double max)
    {
        if (!TryGetKey(dict, key, out var actualKey) || dict[actualKey] is null)
        {
            return;
        }

        if (dict[actualKey] is not (double or long))
        {
            AddWarning(warnings, $"invalid {label} in {path}: expected number");
            dict.Remove(actualKey);
            return;
        }

        var value = Convert.ToDouble(dict[actualKey], CultureInfo.InvariantCulture);
        if (double.IsNaN(value))
        {
            AddWarning(warnings, $"invalid {label} in {path}: NaN (clamped to {min})");
            dict[actualKey] = min;
            return;
        }

        var clamped = Math.Clamp(value, min, max);
        if (clamped != value)
        {
            AddWarning(warnings, $"{label} {value} out of range ({min}..{max}) in {path}: clamped to {clamped}");
        }

        dict[actualKey] = clamped;
    }

}
