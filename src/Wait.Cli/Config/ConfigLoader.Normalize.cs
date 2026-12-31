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

        NormalizeProviders(tree, path, warnings);
        NormalizeAgents(tree, path, warnings);
        NormalizeSkills(tree, path, warnings);
        NormalizeCommands(tree, path, warnings);
        NormalizeInstructions(tree, path, warnings);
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
    }

    private static void NormalizeMcp(Dictionary<string, object?> mcp, string path, List<string> warnings)
    {
        // Direct mcp.<name> entries are aliases for mcp.servers.<name> (OpenCode compatible).
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "servers", "timeout" };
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

    private static void ValidateLongField(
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

        if (TryGetLong(dict[key], out var value))
        {
            dict[key] = value;
            return;
        }

        AddWarning(warnings, $"invalid {label} in {path}: expected integer");
        dict.Remove(key);
    }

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

}
