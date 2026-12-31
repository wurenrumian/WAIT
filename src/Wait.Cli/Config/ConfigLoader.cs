using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wait.Cli.Config;

/// <summary>
/// Layered JSONC configuration loader (OpenCode-shaped). Layers high -> low:
/// managed (WAIT_MANAGED_CONFIG / options) > overlay (WAIT_CONFIG / --config) >
/// project (.wait/config.jsonc near -> far, then wait.jsonc/wait.json near -> far) >
/// user (~/.config/wait/config.jsonc) > omp compat (read-only) > defaults.
/// Null values never override lower layers; arrays replace; permissions concatenate low-first
/// (base policy -> user -> project far -> near -> overlay -> agent -> managed) and are
/// evaluated last-match-wins.
/// </summary>
public static partial class ConfigLoader
{
    private static readonly HashSet<string> AllowedTopLevelKeys = new(StringComparer.Ordinal)
    {
        "$schema", "model", "default_agent", "agent", "agents", "permissions", "mcp", "compaction",
        "instructions", "skills", "skill", "command", "commands", "shell", "tool_output", "images", "codeMode",
        "provider", "providers", "models", "websearch", "sessions",
    };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ConfigLoadResult Load(ConfigLoadOptions? options = null)
    {
        options ??= new ConfigLoadOptions();
        var warnings = new List<string>();
        var sources = new List<ConfigSource>();
        var cwd = ResolveCwd(options);

        // Merged tree accumulated high -> low. Lower layers only fill gaps / merge objects.
        var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
        var applied = new List<AppliedLayer>();

        // 1. managed (highest priority; explicit option or WAIT_MANAGED_CONFIG env).
        var managedRaw = !string.IsNullOrWhiteSpace(options.ManagedPath)
            ? options.ManagedPath
            : GetEnv(options, "WAIT_MANAGED_CONFIG");
        if (!string.IsNullOrWhiteSpace(managedRaw))
        {
            var managedPath = ResolvePath(managedRaw!, cwd);
            if (File.Exists(managedPath))
            {
                TryApplyFile(managedPath, "managed", merged, sources, warnings, applied);
            }
            else
            {
                warnings.Add($"managed config not found: {managedPath}");
            }
        }

        // 2. overlay (explicit option or WAIT_CONFIG env).
        var overlayRaw = !string.IsNullOrWhiteSpace(options.OverlayPath)
            ? options.OverlayPath
            : GetEnv(options, "WAIT_CONFIG");
        if (!string.IsNullOrWhiteSpace(overlayRaw))
        {
            var overlayPath = ResolvePath(overlayRaw, cwd);
            if (File.Exists(overlayPath))
            {
                TryApplyFile(overlayPath, "overlay", merged, sources, warnings, applied);
            }
            else
            {
                warnings.Add($"overlay config not found: {overlayPath}");
            }
        }

        // 3. project layer: walk upward, .wait files near -> far, then direct files near -> far.
        foreach (var projectFile in FindProjectConfigs(cwd))
        {
            TryApplyFile(projectFile, "project", merged, sources, warnings, applied);
        }

        // 4. user layer.
        var userHome = ResolveHome(options);
        string? userFile = null;
        if (!string.IsNullOrWhiteSpace(userHome))
        {
            userFile = Path.Combine(userHome, ".config", "wait", "config.jsonc");
            if (File.Exists(userFile))
            {
                TryApplyFile(userFile, "user", merged, sources, warnings, applied);
            }
        }

        // 5. omp compatibility layer (read-only snapshot; never written back).
        var compat = OmpCompatReader.Load(ResolveCompatAgentDir(options));
        MergeInto(merged, BuildCompatTree(compat), isMap: false);

        // 6. interpolate {env:NAME} in string leaves and expand ~/ in instruction paths.
        InterpolateEnv(merged, options, warnings);
        ExpandInstructionHomes(merged, options);

        // 7. deserialize merged tree into WaitConfig.
        var config = DeserializeConfig(merged, warnings);

        // 8. defaults.
        ApplyDefaults(config);

        // 9. permissions (low -> high): base policy -> user -> project far->near ->
        // overlay -> agent -> managed. Evaluated last-match-wins.
        var activeAgent = FindActiveAgent(config);
        var orderedPermissions = BuildOrderedPermissions(applied, activeAgent, options, warnings);
        config.Permissions = orderedPermissions;

        var engine = new PermissionEngine(orderedPermissions.Select(r => r.ToRule()).ToArray(), userHome);

        // 10. env model override + catalog resolution.
        var waitModel = GetEnv(options, "WAIT_MODEL");
        if (!string.IsNullOrWhiteSpace(waitModel))
        {
            config.Model = waitModel.Trim();
        }

        var catalog = BuildCatalog(config, activeAgent, compat);

        return new ConfigLoadResult(config, catalog, engine, sources, warnings);
    }

    // ------------------------------------------------------------------ layers

    private static string ResolveCwd(ConfigLoadOptions options)
    {
        var cwd = !string.IsNullOrWhiteSpace(options.Cwd) ? options.Cwd : Environment.CurrentDirectory;
        try
        {
            return Path.GetFullPath(cwd);
        }
        catch
        {
            return cwd;
        }
    }

    private static string ResolvePath(string path, string cwd)
    {
        try
        {
            return Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(Path.Combine(cwd, path));
        }
        catch
        {
            return path;
        }
    }

    private static string? ResolveHome(ConfigLoadOptions options)
    {
        if (options.Env is not null)
        {
            var home = GetEnv(options, "HOME");
            if (string.IsNullOrWhiteSpace(home))
            {
                home = GetEnv(options, "USERPROFILE");
            }

            return string.IsNullOrWhiteSpace(home) ? null : home;
        }

        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrWhiteSpace(profile))
        {
            profile = GetEnv(options, "HOME") ?? GetEnv(options, "USERPROFILE");
        }

        return string.IsNullOrWhiteSpace(profile) ? null : profile;
    }

    private static string? ResolveCompatAgentDir(ConfigLoadOptions options)
    {
        if (!string.IsNullOrWhiteSpace(options.OmpAgentDir))
        {
            return options.OmpAgentDir;
        }

        if (options.Env is not null)
        {
            var envDir = GetEnv(options, "PI_CODING_AGENT_DIR");
            if (!string.IsNullOrWhiteSpace(envDir))
            {
                return envDir;
            }

            // Injected env fully isolates tests: point at a guaranteed-absent dir.
            var baseDir = ResolveHome(options) ?? Path.GetTempPath();
            return Path.Combine(baseDir, ".wait-no-omp-compat");
        }

        var realEnvDir = Environment.GetEnvironmentVariable("PI_CODING_AGENT_DIR");
        return string.IsNullOrWhiteSpace(realEnvDir) ? null : realEnvDir;
    }

    private sealed record AppliedLayer(string Layer, string Path, Dictionary<string, object?> Tree);

    /// <summary>
    /// Project configs in merge-apply order (high -> low):
    /// per directory from near to far, .wait/config.jsonc (then config.json) first,
    /// then direct wait.jsonc (then wait.json). Reversing gives OpenCode's merge order:
    /// all direct files far -> near, then all .wait files far -> near (.wait wins).
    /// </summary>
    private static IEnumerable<string> FindProjectConfigs(string cwd)
    {
        var dirs = new List<string>();
        var dir = cwd;
        while (!string.IsNullOrEmpty(dir))
        {
            dirs.Add(dir);
            var parent = Directory.GetParent(dir);
            if (parent is null || parent.FullName == dir)
            {
                break;
            }

            dir = parent.FullName;
        }

        foreach (var d in dirs)
        {
            foreach (var candidate in new[]
                     {
                         Path.Combine(d, ".wait", "config.jsonc"),
                         Path.Combine(d, ".wait", "config.json"),
                     })
            {
                if (File.Exists(candidate))
                {
                    yield return candidate;
                }
            }
        }

        foreach (var d in dirs)
        {
            foreach (var candidate in new[]
                     {
                         Path.Combine(d, "wait.jsonc"),
                         Path.Combine(d, "wait.json"),
                     })
            {
                if (File.Exists(candidate))
                {
                    yield return candidate;
                }
            }
        }
    }

    private static void TryApplyFile(
        string path,
        string layer,
        Dictionary<string, object?> merged,
        List<ConfigSource> sources,
        List<string> warnings,
        List<AppliedLayer>? applied = null)
    {
        if (!File.Exists(path))
        {
            return;
        }

        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warnings.Add($"config read error in {path}: {ex.Message}");
            return;
        }

        var parsed = ParseJsonc(text, path, warnings);
        if (parsed is null)
        {
            return;
        }

        foreach (var key in parsed.Keys)
        {
            if (!AllowedTopLevelKeys.Contains(key))
            {
                AddWarning(warnings, $"unknown top-level key: {key}");
            }
        }

        NormalizeLayer(parsed, path, warnings);
        sources.Add(new ConfigSource(layer, path));
        applied?.Add(new AppliedLayer(layer, path, parsed));
        MergeInto(merged, parsed, isMap: false);
    }

    private static void AddWarning(List<string> warnings, string warning)
    {
        if (!warnings.Contains(warning))
        {
            warnings.Add(warning);
        }
    }

    private static Dictionary<string, object?>? ParseJsonc(string text, string path, List<string> warnings)
    {
        if (IsEffectivelyEmptyJsonc(text))
        {
            return [];
        }

        try
        {
            using var doc = JsonDocument.Parse(text, DocumentOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                warnings.Add($"config root must be an object in {path}");
                return null;
            }

            return (Dictionary<string, object?>)FromElement(doc.RootElement)!;
        }
        catch (JsonException ex)
        {
            warnings.Add($"config parse error in {path}: {ex.Message}");
            return null;
        }
    }

    private static bool IsEffectivelyEmptyJsonc(string text)
    {
        var i = 0;
        while (i < text.Length)
        {
            var ch = text[i];
            if (ch is ' ' or '\t' or '\r' or '\n' or '\uFEFF')
            {
                i++;
                continue;
            }

            if (ch == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                i += 2;
                while (i < text.Length && text[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (ch == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                var closed = false;
                while (i + 1 < text.Length)
                {
                    if (text[i] == '*' && text[i + 1] == '/')
                    {
                        i += 2;
                        closed = true;
                        break;
                    }

                    i++;
                }

                if (!closed)
                {
                    return false;
                }

                continue;
            }

            return false;
        }

        return true;
    }

    // ------------------------------------------------------------------ tree

    private static object? FromElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var dict = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var prop in element.EnumerateObject())
                {
                    dict[prop.Name] = FromElement(prop.Value);
                }

                return dict;
            }

            case JsonValueKind.Array:
            {
                var list = new List<object?>();
                foreach (var item in element.EnumerateArray())
                {
                    list.Add(FromElement(item));
                }

                return list;
            }

            case JsonValueKind.String:
                return element.GetString();

            case JsonValueKind.Number:
                return element.TryGetInt64(out var l) ? l : element.GetDouble();

            case JsonValueKind.True:
                return true;

            case JsonValueKind.False:
                return false;

            default:
                return null;
        }
    }

    private static readonly HashSet<string> MapValueKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "providers", "models", "agents", "command", "servers", "headers", "environment",
        "entries", "variants", "options", "toolSwitches",
    };

    /// <summary>
    /// Merges a lower-priority tree into the accumulator (null never overrides).
    /// Schema object property names match case-insensitively (matching System.Text.Json behavior);
    /// map objects (providers/models/agents/servers/headers/environment) keep case-sensitive keys.
    /// </summary>
    private static void MergeInto(Dictionary<string, object?> acc, Dictionary<string, object?> lower, bool isMap)
    {
        foreach (var (lowerKey, value) in lower)
        {
            if (value is null)
            {
                continue;
            }

            var key = ResolveKey(acc, lowerKey, isMap);
            if (!acc.TryGetValue(key, out var existing) || existing is null)
            {
                // Copy containers so later tree mutation never touches cached compat data.
                acc[key] = Clone(value);
                continue;
            }

            var childIsMap = MapValueKeys.Contains(key);
            if (existing is Dictionary<string, object?> existingObj && value is Dictionary<string, object?> lowerObj)
            {
                MergeInto(existingObj, lowerObj, childIsMap);
                continue;
            }

            if (key.Equals("permissions", StringComparison.OrdinalIgnoreCase) &&
                existing is List<object?> existingPerms && value is List<object?> lowerPerms)
            {
                // Rules concatenate low priority first -> high priority appended last
                // (last-match-wins). Existing list holds higher-priority layers, so the
                // lower layer is prepended.
                existingPerms.InsertRange(0, lowerPerms.Select(Clone));
                continue;
            }

            // Arrays and scalars: higher-priority value wins; keep existing.
        }
    }

    private static string ResolveKey(Dictionary<string, object?> acc, string key, bool isMap)
    {
        if (isMap || acc.ContainsKey(key))
        {
            return key;
        }

        foreach (var existingKey in acc.Keys)
        {
            if (existingKey.Equals(key, StringComparison.OrdinalIgnoreCase))
            {
                return existingKey;
            }
        }

        return key;
    }

    private static object? Clone(object? value)
    {
        return value switch
        {
            Dictionary<string, object?> dict => dict.ToDictionary(kv => kv.Key, kv => Clone(kv.Value), StringComparer.Ordinal),
            List<object?> list => list.Select(Clone).ToList(),
            _ => value,
        };
    }

    private static Dictionary<string, object?> BuildCompatTree(OmpCompatSnapshot compat)
    {
        var providers = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in compat.Providers)
        {
            var node = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["api"] = p.DefaultApi,
            };
            if (p.BaseUrl is not null) node["baseUrl"] = p.BaseUrl;
            if (p.Auth is not null) node["auth"] = p.Auth;
            if (p.PromptCacheSessionHeader is not null) node["promptCacheSessionHeader"] = p.PromptCacheSessionHeader;
            providers[p.Name] = node;
        }

        var models = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var m in compat.Models)
        {
            var node = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["provider"] = m.Provider,
                ["api"] = m.Api,
                ["name"] = m.Name,
                ["contextWindow"] = m.ContextWindow,
                ["maxOutput"] = m.MaxTokens,
                ["vision"] = m.Vision,
                ["reasoning"] = m.Reasoning,
            };
            if (m.ThinkingEfforts.Count > 0 || m.Reasoning)
            {
                var thinking = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["mode"] = "effort",
                };
                if (m.ThinkingEfforts.Count > 0)
                {
                    thinking["efforts"] = m.ThinkingEfforts.Select(e => (object?)e).ToList();
                }

                node["thinking"] = thinking;
            }

            models[m.FullId] = node;
        }

        return new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["providers"] = providers,
            ["models"] = models,
        };
    }

    // ------------------------------------------------------------------ layer normalization (OpenCode v2 keys)

    private static bool TryGetKey(Dictionary<string, object?> dict, string name, out string actualKey)
    {
        if (dict.ContainsKey(name))
        {
            actualKey = name;
            return true;
        }

        foreach (var key in dict.Keys)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                actualKey = key;
                return true;
            }
        }

        actualKey = name;
        return false;
    }

    private static void SetKey(Dictionary<string, object?> dict, string name, object? value)
    {
        if (TryGetKey(dict, name, out var actualKey))
        {
            dict[actualKey] = value;
            return;
        }

        dict[name] = value;
    }

    private static bool RemoveKey(Dictionary<string, object?> dict, string name)
    {
        if (TryGetKey(dict, name, out var actualKey))
        {
            return dict.Remove(actualKey);
        }

        return false;
    }

    private static bool TryGetLong(object? value, out long number)
    {
        switch (value)
        {
            case long l:
                number = l;
                return true;
            case int i:
                number = i;
                return true;
            case double d when double.IsFinite(d) &&
                               d >= long.MinValue &&
                               d < 9223372036854775808.0 &&
                               Math.Abs(d % 1) < double.Epsilon:
                number = (long)d;
                return true;
            default:
                number = 0;
                return false;
        }
    }

    private static string? GetStringValue(Dictionary<string, object?> dict, string name)
    {
        return TryGetKey(dict, name, out var key) && dict[key] is string value ? value : null;
    }

    private static bool TryGetLongValue(Dictionary<string, object?> dict, string name, out long number)
    {
        number = 0;
        return TryGetKey(dict, name, out var key) && TryGetLong(dict[key], out number);
    }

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

    private static void NormalizeProviders(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        // OpenCode uses the singular top-level `provider`; wait used `providers`. Both are accepted.
        if (TryGetKey(tree, "provider", out var providerKey))
        {
            if (tree[providerKey] is Dictionary<string, object?> singular)
            {
                RemoveKey(tree, "provider");
                if (TryGetKey(tree, "providers", out var existingKey) &&
                    tree[existingKey] is Dictionary<string, object?> existing)
                {
                    foreach (var (name, value) in singular)
                    {
                        existing[name] = value;
                    }

                    SetKey(tree, "providers", existing);
                }
                else
                {
                    SetKey(tree, "providers", singular);
                }
            }
            else if (tree[providerKey] is not null)
            {
                AddWarning(warnings, $"invalid provider in {path}: expected an object map");
                RemoveKey(tree, "provider");
            }
        }

        if (TryGetKey(tree, "providers", out var providersKey))
        {
            if (tree[providersKey] is Dictionary<string, object?> providers)
            {
                foreach (var (name, value) in providers)
                {
                    if (value is Dictionary<string, object?> provider)
                    {
                        NormalizeProvider(tree, name, provider, path, warnings);
                    }
                    else if (value is not null)
                    {
                        AddWarning(warnings, $"invalid providers.{name} in {path}: expected an object");
                    }
                }
            }
            else if (tree[providersKey] is not null)
            {
                AddWarning(warnings, $"invalid providers in {path}: expected an object map");
                RemoveKey(tree, "providers");
            }
        }

        NormalizeModelsMap(tree, path, warnings);
    }

    private static void NormalizeProvider(
        Dictionary<string, object?> tree,
        string name,
        Dictionary<string, object?> provider,
        string path,
        List<string> warnings)
    {
        // OpenCode options: { apiKey, baseURL, headers, timeout } -> flat provider fields.
        if (TryGetKey(provider, "options", out var optionsKey))
        {
            if (provider[optionsKey] is Dictionary<string, object?> options)
            {
                ValidateStringField(options, "apiKey", $"providers.{name}.options.apiKey", path, warnings);
                ValidateStringField(options, "baseURL", $"providers.{name}.options.baseURL", path, warnings);
                ValidatePositiveLongField(options, "timeout", $"providers.{name}.options.timeout", path, warnings);

                if (GetStringValue(options, "apiKey") is { } optionApiKey && !HasNonNullKey(provider, "apiKey"))
                {
                    provider["apiKey"] = optionApiKey;
                }

                if (GetStringValue(options, "baseURL") is { } optionBaseUrl &&
                    !HasNonNullKey(provider, "baseURL") &&
                    !HasNonNullKey(provider, "baseUrl"))
                {
                    provider["baseUrl"] = optionBaseUrl;
                }

                if (TryGetLongValue(options, "timeout", out var optionTimeout) &&
                    optionTimeout > 0 &&
                    !HasNonNullKey(provider, "timeoutMs"))
                {
                    provider["timeoutMs"] = optionTimeout;
                }

                if (TryGetKey(options, "headers", out var optionHeadersKey) &&
                    options[optionHeadersKey] is Dictionary<string, object?> optionHeaders)
                {
                    var merged = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var (headerName, headerValue) in optionHeaders)
                    {
                        if (headerValue is string)
                        {
                            merged[headerName] = headerValue;
                        }
                    }

                    if (TryGetKey(provider, "headers", out var providerHeadersKey) &&
                        provider[providerHeadersKey] is Dictionary<string, object?> providerHeaders)
                    {
                        foreach (var (headerName, headerValue) in providerHeaders)
                        {
                            if (headerValue is string)
                            {
                                merged[headerName] = headerValue;
                            }
                        }
                    }

                    provider["headers"] = merged;
                }
            }
            else if (provider[optionsKey] is not null)
            {
                AddWarning(warnings, $"invalid providers.{name}.options in {path}: expected an object");
            }

            RemoveKey(provider, "options");
        }

        // Canonicalize baseURL / baseUrl into one `baseUrl` key.
        string? baseUrl = null;
        if (TryGetKey(provider, "baseURL", out var upperBaseKey) && provider[upperBaseKey] is string upperBase)
        {
            baseUrl = upperBase;
        }

        if (TryGetKey(provider, "baseUrl", out var lowerBaseKey) && provider[lowerBaseKey] is string lowerBase)
        {
            baseUrl ??= lowerBase;
        }

        var upperExists = TryGetKey(provider, "baseURL", out _);
        var lowerExists = TryGetKey(provider, "baseUrl", out _);
        if (upperExists)
        {
            RemoveKey(provider, "baseURL");
        }

        if (lowerExists)
        {
            RemoveKey(provider, "baseUrl");
        }

        if (baseUrl is not null)
        {
            provider["baseUrl"] = baseUrl;
        }

        ValidateStringField(provider, "api", $"providers.{name}.api", path, warnings);
        ValidateStringField(provider, "auth", $"providers.{name}.auth", path, warnings);
        ValidateStringField(provider, "apiKeyEnv", $"providers.{name}.apiKeyEnv", path, warnings);
        ValidateStringField(provider, "apiKey", $"providers.{name}.apiKey", path, warnings);
        ValidateStringField(provider, "promptCacheSessionHeader", $"providers.{name}.promptCacheSessionHeader", path, warnings);
        ValidateStringField(provider, "npm", $"providers.{name}.npm", path, warnings);
        ValidateStringField(provider, "name", $"providers.{name}.name", path, warnings);
        ValidatePositiveLongField(provider, "timeoutMs", $"providers.{name}.timeoutMs", path, warnings);

        if (TryGetKey(provider, "headers", out var headersKey) && provider[headersKey] is Dictionary<string, object?> headers)
        {
            var invalid = headers.Keys.Where(k => headers[k] is not string).ToArray();
            foreach (var key in invalid)
            {
                AddWarning(warnings, $"invalid providers.{name}.headers.{key} in {path}: expected string");
                headers.Remove(key);
            }
        }
        else if (TryGetKey(provider, "headers", out var headersKey2) && provider[headersKey2] is not null)
        {
            AddWarning(warnings, $"invalid providers.{name}.headers in {path}: expected an object");
            RemoveKey(provider, "headers");
        }

        // Nested OpenCode models: map or legacy array, hoisted into the top-level models table.
        if (TryGetKey(provider, "models", out var modelsKey))
        {
            var rawModels = provider[modelsKey];
            RemoveKey(provider, "models");
            if (rawModels is null)
            {
                return;
            }

            var entries = new List<(string Id, Dictionary<string, object?> Def)>();
            if (rawModels is Dictionary<string, object?> modelMap)
            {
                foreach (var (modelId, modelValue) in modelMap)
                {
                    if (string.IsNullOrWhiteSpace(modelId))
                    {
                        continue;
                    }

                    if (modelValue is Dictionary<string, object?> def)
                    {
                        entries.Add((modelId, def));
                    }
                    else if (modelValue is not null)
                    {
                        AddWarning(warnings, $"invalid providers.{name}.models.{modelId} in {path}: expected an object");
                    }
                }
            }
            else if (rawModels is List<object?> modelList)
            {
                foreach (var item in modelList)
                {
                    if (item is not Dictionary<string, object?> def)
                    {
                        if (item is not null)
                        {
                            AddWarning(warnings, $"invalid providers.{name}.models entry in {path}: expected an object");
                        }

                        continue;
                    }

                    var modelId = GetStringValue(def, "id");
                    RemoveKey(def, "id");
                    if (string.IsNullOrWhiteSpace(modelId))
                    {
                        AddWarning(warnings, $"invalid providers.{name}.models entry in {path}: missing id");
                        continue;
                    }

                    entries.Add((modelId!, def));
                }
            }
            else
            {
                AddWarning(warnings, $"invalid providers.{name}.models in {path}: expected map or array");
            }

            if (entries.Count == 0)
            {
                return;
            }

            if (!TryGetKey(tree, "models", out var topModelsKey) ||
                tree[topModelsKey] is not Dictionary<string, object?> topModels)
            {
                topModels = new Dictionary<string, object?>(StringComparer.Ordinal);
                SetKey(tree, "models", topModels);
            }

            foreach (var (modelId, def) in entries)
            {
                var fullId = modelId.StartsWith(name + "/", StringComparison.OrdinalIgnoreCase)
                    ? modelId
                    : name + "/" + modelId;
                if (topModels.ContainsKey(fullId))
                {
                    continue; // explicit top-level wait model entry wins within the same layer
                }

                if (!HasNonNullKey(def, "provider"))
                {
                    def["provider"] = name;
                }

                topModels[fullId] = def;
            }
        }
    }

    private static void NormalizeModelsMap(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        if (!TryGetKey(tree, "models", out var modelsKey))
        {
            return;
        }

        if (tree[modelsKey] is null)
        {
            RemoveKey(tree, "models");
            return;
        }

        if (tree[modelsKey] is not Dictionary<string, object?> models)
        {
            AddWarning(warnings, $"invalid models in {path}: expected an object map");
            RemoveKey(tree, "models");
            return;
        }

        foreach (var (id, value) in models)
        {
            if (value is Dictionary<string, object?> model)
            {
                NormalizeModel(id, model, path, warnings);
            }
            else if (value is not null)
            {
                AddWarning(warnings, $"invalid models.{id} in {path}: expected an object");
            }
        }
    }

    private static void NormalizeModel(
        string id,
        Dictionary<string, object?> model,
        string path,
        List<string> warnings)
    {
        // OpenCode limit: { context, output } -> ContextWindow / MaxOutput.
        if (TryGetKey(model, "limit", out var limitKey))
        {
            if (model[limitKey] is Dictionary<string, object?> limit)
            {
                if (TryGetKey(limit, "context", out var contextKey) && limit[contextKey] is not null)
                {
                    if (TryGetLong(limit[contextKey], out var context) && context > 0)
                    {
                        if (!HasNonNullKey(model, "contextWindow"))
                        {
                            model["contextWindow"] = context;
                        }
                    }
                    else
                    {
                        AddWarning(warnings, $"invalid models.{id}.limit.context in {path}: expected positive integer");
                    }
                }

                if (TryGetKey(limit, "output", out var outputKey) && limit[outputKey] is not null)
                {
                    if (TryGetLong(limit[outputKey], out var output) && output > 0)
                    {
                        if (!HasNonNullKey(model, "maxOutput"))
                        {
                            model["maxOutput"] = output;
                        }
                    }
                    else
                    {
                        AddWarning(warnings, $"invalid models.{id}.limit.output in {path}: expected positive integer");
                    }
                }
            }
            else if (model[limitKey] is not null)
            {
                AddWarning(warnings, $"invalid models.{id}.limit in {path}: expected an object");
            }

            RemoveKey(model, "limit");
        }

        if (TryGetKey(model, "maxTokens", out var maxTokensKey))
        {
            if (model[maxTokensKey] is not null)
            {
                if (TryGetLong(model[maxTokensKey], out var maxTokens) && maxTokens > 0)
                {
                    if (!HasNonNullKey(model, "maxOutput"))
                    {
                        model["maxOutput"] = maxTokens;
                    }

                    AddWarning(warnings, $"models.{id}.maxTokens is deprecated, use limit.output (in {path})");
                }
                else
                {
                    AddWarning(warnings, $"invalid models.{id}.maxTokens in {path}: expected positive integer");
                }
            }

            RemoveKey(model, "maxTokens");
        }

        ValidatePositiveLongField(model, "contextWindow", $"models.{id}.contextWindow", path, warnings);
        ValidatePositiveLongField(model, "maxOutput", $"models.{id}.maxOutput", path, warnings);
        ValidateBoolField(model, "vision", $"models.{id}.vision", path, warnings);
        ValidateBoolField(model, "reasoning", $"models.{id}.reasoning", path, warnings);
        ValidateBoolField(model, "toolCall", $"models.{id}.toolCall", path, warnings);
        ValidateStringField(model, "name", $"models.{id}.name", path, warnings);
        ValidateStringField(model, "provider", $"models.{id}.provider", path, warnings);
        ValidateStringField(model, "api", $"models.{id}.api", path, warnings);

        if (TryGetKey(model, "variants", out var variantsKey))
        {
            if (model[variantsKey] is Dictionary<string, object?> variants)
            {
                foreach (var (variantName, variantValue) in variants)
                {
                    if (variantValue is not Dictionary<string, object?> variant)
                    {
                        if (variantValue is not null)
                        {
                            AddWarning(warnings, $"invalid models.{id}.variants.{variantName} in {path}: expected an object");
                        }

                        continue;
                    }

                    var label = $"models.{id}.variants.{variantName}";
                    ValidateStringField(variant, "effort", $"{label}.effort", path, warnings);
                    ValidateStringField(variant, "reasoningEffort", $"{label}.reasoningEffort", path, warnings);
                    ValidateStringField(variant, "verbosity", $"{label}.verbosity", path, warnings);
                    ValidateStringField(variant, "textVerbosity", $"{label}.textVerbosity", path, warnings);
                    ValidatePositiveLongField(variant, "thinkingBudget", $"{label}.thinkingBudget", path, warnings);
                    ValidateBoolField(variant, "disabled", $"{label}.disabled", path, warnings);
                }
            }
            else if (model[variantsKey] is not null)
            {
                AddWarning(warnings, $"invalid models.{id}.variants in {path}: expected an object");
                RemoveKey(model, "variants");
            }
        }

        if (TryGetKey(model, "options", out var optionsKey) && model[optionsKey] is not null and not Dictionary<string, object?>)
        {
            AddWarning(warnings, $"invalid models.{id}.options in {path}: expected an object");
            RemoveKey(model, "options");
        }

        if (TryGetKey(model, "compatibility", out var compatibilityKey))
        {
            if (model[compatibilityKey] is Dictionary<string, object?> compatibility)
            {
                var label = $"models.{id}.compatibility";
                foreach (var boolKey in new[]
                         {
                             "supportsStore", "supportsDeveloperRole", "supportsReasoningEffort",
                             "supportsUsageInStreaming", "supportsStrictTools", "supportsToolChoice",
                             "supportsTools", "supportsSystemMessage", "requiresToolsAfterSystem",
                             "requiresAssistantAfterToolResult", "requiresReasoningContentOnAssistantMessages",
                         })
                {
                    ValidateBoolField(compatibility, boolKey, $"{label}.{boolKey}", path, warnings);
                }

                ValidateStringField(compatibility, "maxTokensField", $"{label}.maxTokensField", path, warnings);
                ValidateStringField(compatibility, "thinkingFormat", $"{label}.thinkingFormat", path, warnings);
            }
            else if (model[compatibilityKey] is not null)
            {
                AddWarning(warnings, $"invalid models.{id}.compatibility in {path}: expected an object");
                RemoveKey(model, "compatibility");
            }
        }
    }

    // ------------------------------------------------------------------ agents normalization

    private static Dictionary<string, object?> ConvertAgentList(
        List<object?> list,
        string path,
        List<string> warnings)
    {
        AddWarning(warnings, $"agent array form is deprecated, use an agent map (in {path})");
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var item in list)
        {
            if (item is not Dictionary<string, object?> entry)
            {
                if (item is not null)
                {
                    AddWarning(warnings, $"invalid agent entry in {path}: expected an object");
                }

                continue;
            }

            var name = GetStringValue(entry, "name") ?? GetStringValue(entry, "id");
            RemoveKey(entry, "name");
            RemoveKey(entry, "id");
            if (string.IsNullOrWhiteSpace(name))
            {
                AddWarning(warnings, $"invalid agent entry in {path}: missing name");
                continue;
            }

            map[name!] = entry;
        }

        return map;
    }

    private static void NormalizeAgents(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        Dictionary<string, object?>? agents = null;

        if (TryGetKey(tree, "agents", out var legacyKey))
        {
            var legacyValue = tree[legacyKey];
            if (legacyValue is Dictionary<string, object?> legacyMap)
            {
                agents = legacyMap;
            }
            else if (legacyValue is List<object?> legacyList)
            {
                agents = ConvertAgentList(legacyList, path, warnings);
            }
            else if (legacyValue is not null)
            {
                AddWarning(warnings, $"invalid agents in {path}: expected an object map or array");
            }

            if (legacyValue is not null)
            {
                AddWarning(warnings, $"agents is deprecated, use agent (in {path})");
            }

            RemoveKey(tree, "agents");
        }

        if (TryGetKey(tree, "agent", out var agentKey))
        {
            var agentValue = tree[agentKey];
            Dictionary<string, object?>? incoming = null;
            if (agentValue is Dictionary<string, object?> agentMap)
            {
                incoming = agentMap;
            }
            else if (agentValue is List<object?> agentList)
            {
                incoming = ConvertAgentList(agentList, path, warnings);
            }
            else if (agentValue is not null)
            {
                AddWarning(warnings, $"invalid agent in {path}: expected an object map");
            }

            if (incoming is not null)
            {
                agents ??= new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (name, value) in incoming)
                {
                    agents[name] = value; // OpenCode `agent` wins over legacy `agents` in the same layer
                }
            }

            RemoveKey(tree, "agent");
        }

        if (agents is null)
        {
            return;
        }

        foreach (var (name, value) in agents)
        {
            if (value is Dictionary<string, object?> agent)
            {
                NormalizeAgent(name, agent, path, warnings);
            }
            else if (value is not null)
            {
                AddWarning(warnings, $"invalid agent.{name} in {path}: expected an object");
            }
        }

        SetKey(tree, "agents", agents);
    }

    private static void NormalizeAgent(
        string name,
        Dictionary<string, object?> agent,
        string path,
        List<string> warnings)
    {
        var hadLegacySystem = TryGetKey(agent, "system", out var systemKey) && agent[systemKey] is not null;
        if (TryGetKey(agent, "prompt", out var promptKey))
        {
            if (agent[promptKey] is string prompt)
            {
                SetKey(agent, "system", prompt);
            }
            else if (agent[promptKey] is not null)
            {
                AddWarning(warnings, $"invalid agent.{name}.prompt in {path}: expected string");
            }

            RemoveKey(agent, "prompt");
        }

        if (hadLegacySystem)
        {
            AddWarning(warnings, $"agent.{name}.system is deprecated, use prompt (in {path})");
        }

        var hadLegacyPermissions = TryGetKey(agent, "permissions", out var legacyPermissionsKey) &&
                                   agent[legacyPermissionsKey] is not null;
        if (TryGetKey(agent, "permission", out var permissionKey))
        {
            var converted = ConvertAgentPermissions(agent[permissionKey], name, path, warnings);
            RemoveKey(agent, "permission");
            if (converted is not null)
            {
                SetKey(agent, "permissions", converted);
            }
        }

        if (hadLegacyPermissions)
        {
            AddWarning(warnings, $"agent.{name}.permissions is deprecated, use permission (in {path})");
        }

        if (TryGetKey(agent, "tools", out var toolsKey) && agent[toolsKey] is not null)
        {
            var toolsValue = agent[toolsKey];
            if (toolsValue is Dictionary<string, object?> toolMap)
            {
                var switches = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (toolName, toolValue) in toolMap)
                {
                    if (toolValue is bool)
                    {
                        switches[toolName] = toolValue;
                    }
                    else if (toolValue is not null)
                    {
                        AddWarning(warnings, $"invalid agent.{name}.tools.{toolName} in {path}: expected boolean");
                    }
                }

                RemoveKey(agent, "tools");
                SetKey(agent, "toolSwitches", switches);
            }
            else if (toolsValue is List<object?> toolList)
            {
                var normalized = new List<object?>(toolList.Count);
                foreach (var tool in toolList)
                {
                    if (tool is string)
                    {
                        normalized.Add(tool);
                    }
                    else if (tool is not null)
                    {
                        AddWarning(warnings, $"invalid agent.{name}.tools entry in {path}: expected string");
                    }
                }

                SetKey(agent, "tools", normalized);
            }
            else
            {
                AddWarning(warnings, $"invalid agent.{name}.tools in {path}: expected map or array");
                RemoveKey(agent, "tools");
            }
        }

        ValidateStringField(agent, "description", $"agent.{name}.description", path, warnings);
        ValidateStringField(agent, "mode", $"agent.{name}.mode", path, warnings);
        ValidateStringField(agent, "model", $"agent.{name}.model", path, warnings);
        ValidateStringField(agent, "variant", $"agent.{name}.variant", path, warnings);
        ValidateStringField(agent, "system", $"agent.{name}.system", path, warnings);
        ValidateDoubleField(agent, "temperature", $"agent.{name}.temperature", path, warnings);
        ValidateBoolField(agent, "hidden", $"agent.{name}.hidden", path, warnings);
        ValidateBoolField(agent, "disable", $"agent.{name}.disable", path, warnings);
    }

    private static List<object?>? ConvertAgentPermissions(
        object? value,
        string agentName,
        string path,
        List<string> warnings)
    {
        if (value is null)
        {
            return null;
        }

        if (value is List<object?> list)
        {
            var rules = new List<object?>(list.Count);
            foreach (var item in list)
            {
                if (item is not Dictionary<string, object?> ruleMap)
                {
                    if (item is not null)
                    {
                        AddWarning(warnings, $"invalid permission rule in agent.{agentName} ({path}): expected an object");
                    }

                    continue;
                }

                ValidateStringField(ruleMap, "action", $"agent.{agentName}.permission.action", path, warnings);
                ValidateStringField(ruleMap, "resource", $"agent.{agentName}.permission.resource", path, warnings);
                ValidateStringField(ruleMap, "effect", $"agent.{agentName}.permission.effect", path, warnings);
                rules.Add(ruleMap);
            }

            return rules;
        }

        if (value is Dictionary<string, object?> map)
        {
            // OpenCode shorthand: { "edit": "allow", "shell": { "git *": "allow" } }
            var rules = new List<object?>();
            foreach (var (action, ruleValue) in map)
            {
                if (ruleValue is string effect)
                {
                    rules.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["action"] = action,
                        ["resource"] = "*",
                        ["effect"] = effect,
                    });
                }
                else if (ruleValue is bool allowed)
                {
                    rules.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                    {
                        ["action"] = action,
                        ["resource"] = "*",
                        ["effect"] = allowed ? "allow" : "deny",
                    });
                }
                else if (ruleValue is Dictionary<string, object?> patterns)
                {
                    foreach (var (resource, patternEffect) in patterns)
                    {
                        if (patternEffect is string patternEffectString)
                        {
                            rules.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["action"] = action,
                                ["resource"] = resource,
                                ["effect"] = patternEffectString,
                            });
                        }
                        else
                        {
                            AddWarning(warnings, $"invalid permission rule in agent.{agentName}.permission.{action}.{resource} ({path}): expected allow|ask|deny");
                        }
                    }
                }
                else
                {
                    AddWarning(warnings, $"invalid agent.{agentName}.permission.{action} in {path}: expected string, boolean, or pattern map");
                }
            }

            return rules;
        }

        AddWarning(warnings, $"invalid agent.{agentName}.permission in {path}: expected array of rules");
        return null;
    }

    // ------------------------------------------------------------------ commands normalization

    private static void NormalizeCommands(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        Dictionary<string, object?>? commandMap = null;

        if (TryGetKey(tree, "commands", out var commandsKey))
        {
            var value = tree[commandsKey];
            if (value is List<object?> list)
            {
                var normalized = new List<object?>(list.Count);
                foreach (var item in list)
                {
                    if (item is string)
                    {
                        normalized.Add(item);
                    }
                    else if (item is not null)
                    {
                        AddWarning(warnings, $"invalid commands entry in {path}: expected string directory");
                    }
                }

                SetKey(tree, "commands", normalized);
                AddWarning(warnings, $"commands (array) is deprecated, use command map (in {path})");
            }
            else if (value is Dictionary<string, object?> map)
            {
                commandMap = map;
                RemoveKey(tree, "commands");
                AddWarning(warnings, $"commands (map) is deprecated, use command (in {path})");
            }
            else if (value is not null)
            {
                AddWarning(warnings, $"invalid commands in {path}: expected array or map");
                RemoveKey(tree, "commands");
            }
        }

        if (TryGetKey(tree, "command", out var commandKey))
        {
            var value = tree[commandKey];
            if (value is Dictionary<string, object?> map)
            {
                if (commandMap is null)
                {
                    commandMap = map;
                }
                else
                {
                    foreach (var (name, def) in map)
                    {
                        commandMap[name] = def; // OpenCode `command` wins over legacy `commands` map
                    }
                }
            }
            else if (value is not null)
            {
                AddWarning(warnings, $"invalid command in {path}: expected an object map");
                RemoveKey(tree, "command");
            }
        }

        if (commandMap is null)
        {
            return;
        }

        foreach (var (name, value) in commandMap.ToArray())
        {
            if (value is not Dictionary<string, object?> def)
            {
                if (value is not null)
                {
                    AddWarning(warnings, $"invalid command.{name} in {path}: expected an object");
                }

                commandMap.Remove(name);
                continue;
            }

            ValidateStringField(def, "template", $"command.{name}.template", path, warnings);
            if (!HasNonNullKey(def, "template"))
            {
                AddWarning(warnings, $"invalid command.{name} in {path}: missing template");
                commandMap.Remove(name);
                continue;
            }

            ValidateStringField(def, "description", $"command.{name}.description", path, warnings);
            ValidateStringField(def, "agent", $"command.{name}.agent", path, warnings);
            ValidateStringField(def, "model", $"command.{name}.model", path, warnings);
            ValidateBoolField(def, "subtask", $"command.{name}.subtask", path, warnings);
        }

        SetKey(tree, "command", commandMap);
    }

    // ------------------------------------------------------------------ skills normalization

    private static Dictionary<string, object?>? NormalizeSkillEntryValue(
        string name,
        object? value,
        string path,
        List<string> warnings)
    {
        if (value is bool disabled)
        {
            return new Dictionary<string, object?>(StringComparer.Ordinal) { ["disable"] = disabled };
        }

        if (value is Dictionary<string, object?> entry)
        {
            ValidateBoolField(entry, "disable", $"skills.{name}.disable", path, warnings);
            ValidateBoolField(entry, "enabled", $"skills.{name}.enabled", path, warnings);
            return entry;
        }

        if (value is not null)
        {
            AddWarning(warnings, $"invalid skills.{name} in {path}: expected boolean or object");
        }

        return null;
    }

    private static void MergeSkillEntry(
        Dictionary<string, object?> entries,
        string name,
        Dictionary<string, object?>? entry,
        bool overwrite)
    {
        if (entry is null)
        {
            return;
        }

        if (!overwrite && entries.ContainsKey(name))
        {
            return;
        }

        entries[name] = entry;
    }

    private static void NormalizeSkills(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        Dictionary<string, object?>? entries = null;

        // Top-level `skill.<name>.disable` alias.
        if (TryGetKey(tree, "skill", out var skillAliasKey))
        {
            var aliasValue = tree[skillAliasKey];
            if (aliasValue is Dictionary<string, object?> aliasMap)
            {
                entries = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (name, value) in aliasMap)
                {
                    MergeSkillEntry(entries, name, NormalizeSkillEntryValue(name, value, path, warnings), overwrite: true);
                }
            }
            else if (aliasValue is not null)
            {
                AddWarning(warnings, $"invalid skill in {path}: expected an object map");
            }

            RemoveKey(tree, "skill");
        }

        if (TryGetKey(tree, "skills", out var skillsKey))
        {
            var value = tree[skillsKey];
            if (value is List<object?> legacyList)
            {
                var normalized = new List<object?>(legacyList.Count);
                foreach (var item in legacyList)
                {
                    if (item is string)
                    {
                        normalized.Add(item);
                    }
                    else if (item is not null)
                    {
                        AddWarning(warnings, $"invalid skills entry in {path}: expected string directory");
                    }
                }

                SetKey(tree, "skills", normalized);
                AddWarning(warnings, $"skills (array) is deprecated, use skills.paths (in {path})");
            }
            else if (value is Dictionary<string, object?> obj)
            {
                var options = new Dictionary<string, object?>(StringComparer.Ordinal);
                var paths = new List<object?>();
                var hasPaths = false;

                foreach (var (key, item) in obj)
                {
                    if (key.Equals("paths", StringComparison.OrdinalIgnoreCase))
                    {
                        hasPaths = true;
                        if (item is List<object?> pathList)
                        {
                            foreach (var pathItem in pathList)
                            {
                                if (pathItem is string)
                                {
                                    paths.Add(pathItem);
                                }
                                else if (pathItem is not null)
                                {
                                    AddWarning(warnings, $"invalid skills.paths entry in {path}: expected string");
                                }
                            }
                        }
                        else if (item is string singlePath)
                        {
                            paths.Add(singlePath);
                        }
                        else if (item is not null)
                        {
                            AddWarning(warnings, $"invalid skills.paths in {path}: expected array of strings");
                        }
                    }
                    else if (key.Equals("disable", StringComparison.OrdinalIgnoreCase))
                    {
                        if (item is bool disable)
                        {
                            options["disable"] = disable;
                        }
                        else if (item is not null)
                        {
                            AddWarning(warnings, $"invalid skills.disable in {path}: expected boolean");
                        }
                    }
                    else if (key.Equals("enabled", StringComparison.OrdinalIgnoreCase))
                    {
                        if (item is List<object?> enabledList)
                        {
                            var normalizedEnabled = new List<object?>();
                            foreach (var enabledItem in enabledList)
                            {
                                if (enabledItem is string)
                                {
                                    normalizedEnabled.Add(enabledItem);
                                }
                                else if (enabledItem is not null)
                                {
                                    AddWarning(warnings, $"invalid skills.enabled entry in {path}: expected string");
                                }
                            }

                            options["enabled"] = normalizedEnabled;
                        }
                        else if (item is not null)
                        {
                            AddWarning(warnings, $"invalid skills.enabled in {path}: expected array of strings");
                        }
                    }
                    else
                    {
                        var entry = NormalizeSkillEntryValue(key, item, path, warnings);
                        if (entry is not null)
                        {
                            entries ??= new Dictionary<string, object?>(StringComparer.Ordinal);
                            entries[key] = entry; // skills map entries win over top-level skill.* alias
                        }
                    }
                }

                if (hasPaths)
                {
                    SetKey(tree, "skills", paths);
                }
                else
                {
                    RemoveKey(tree, "skills");
                }

                if (options.Count > 0)
                {
                    if (TryGetKey(tree, "skillsOptions", out var existingOptionsKey) &&
                        tree[existingOptionsKey] is Dictionary<string, object?> existingOptions)
                    {
                        foreach (var (optionKey, optionValue) in options)
                        {
                            existingOptions[optionKey] = optionValue;
                        }

                        SetKey(tree, "skillsOptions", existingOptions);
                    }
                    else
                    {
                        SetKey(tree, "skillsOptions", options);
                    }
                }
            }
            else if (value is not null)
            {
                AddWarning(warnings, $"invalid skills in {path}: expected array or object");
                RemoveKey(tree, "skills");
            }
        }

        if (entries is { Count: > 0 })
        {
            if (TryGetKey(tree, "skillsOptions", out var optionsKey) &&
                tree[optionsKey] is Dictionary<string, object?> optionsMap)
            {
                if (TryGetKey(optionsMap, "entries", out var existingEntriesKey) &&
                    optionsMap[existingEntriesKey] is Dictionary<string, object?> existingEntries)
                {
                    foreach (var (name, entry) in entries)
                    {
                        if (!existingEntries.ContainsKey(name))
                        {
                            existingEntries[name] = entry;
                        }
                    }

                    optionsMap["entries"] = existingEntries;
                }
                else
                {
                    optionsMap["entries"] = entries;
                }

                SetKey(tree, "skillsOptions", optionsMap);
            }
            else
            {
                SetKey(tree, "skillsOptions", new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["entries"] = entries,
                });
            }
        }
    }

    // ------------------------------------------------------------------ instructions normalization

    private static void NormalizeInstructions(Dictionary<string, object?> tree, string path, List<string> warnings)
    {
        if (!TryGetKey(tree, "instructions", out var key))
        {
            return;
        }

        var value = tree[key];
        if (value is null)
        {
            return;
        }

        if (value is string single)
        {
            SetKey(tree, "instructions", new List<object?> { single });
            return;
        }

        if (value is List<object?> list)
        {
            var normalized = new List<object?>(list.Count);
            foreach (var item in list)
            {
                if (item is string text)
                {
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        normalized.Add(text);
                    }
                }
                else if (item is not null)
                {
                    AddWarning(warnings, $"invalid instructions entry in {path}: expected string");
                }
            }

            SetKey(tree, "instructions", normalized);
            return;
        }

        AddWarning(warnings, $"invalid instructions in {path}: expected array of strings");
        RemoveKey(tree, "instructions");
    }

    // ------------------------------------------------------------------ permissions assembly

    private static List<PermissionRuleConfig> BuildOrderedPermissions(
        List<AppliedLayer> applied,
        AgentConfig? activeAgent,
        ConfigLoadOptions options,
        List<string> warnings)
    {
        var home = ResolveHome(options);
        var rules = new List<PermissionRuleConfig>();
        foreach (var baseRule in PermissionEngine.BasePolicy)
        {
            rules.Add(PermissionRuleConfig.FromRule(baseRule));
        }

        foreach (var layer in applied)
        {
            if (layer.Layer == "user")
            {
                AddLayerPermissionRules(rules, layer, options, warnings, home);
            }
        }

        // Reverse apply order: direct files far -> near, then .wait far -> near (.wait wins).
        for (var i = applied.Count - 1; i >= 0; i--)
        {
            if (applied[i].Layer == "project")
            {
                AddLayerPermissionRules(rules, applied[i], options, warnings, home);
            }
        }

        foreach (var layer in applied)
        {
            if (layer.Layer == "overlay")
            {
                AddLayerPermissionRules(rules, layer, options, warnings, home);
            }
        }

        if (activeAgent?.Permissions is { Count: > 0 } agentRules)
        {
            foreach (var rule in agentRules)
            {
                // Copy: never mutate the agent's parsed rule objects in place.
                rules.Add(new PermissionRuleConfig
                {
                    Action = rule.Action,
                    Resource = PermissionEngine.ExpandHome(rule.Action, rule.Resource, home),
                    Effect = rule.Effect,
                });
            }
        }

        foreach (var layer in applied)
        {
            if (layer.Layer == "managed")
            {
                AddLayerPermissionRules(rules, layer, options, warnings, home);
            }
        }

        return rules;
    }

    private static void AddLayerPermissionRules(
        List<PermissionRuleConfig> output,
        AppliedLayer layer,
        ConfigLoadOptions options,
        List<string> warnings,
        string? home)
    {
        if (!TryGetKey(layer.Tree, "permissions", out var key) || layer.Tree[key] is not List<object?> raw)
        {
            return;
        }

        var list = InterpolateValue(raw, options, warnings) as List<object?> ?? raw;
        foreach (var item in list)
        {
            if (item is not Dictionary<string, object?> ruleMap)
            {
                AddWarning(warnings, $"invalid permission rule in {layer.Path}: expected an object");
                continue;
            }

            var action = GetStringValue(ruleMap, "action") ?? string.Empty;
            var resource = GetStringValue(ruleMap, "resource") ?? string.Empty;
            var effect = GetStringValue(ruleMap, "effect") ?? "ask";

            output.Add(new PermissionRuleConfig
            {
                Action = action,
                Resource = PermissionEngine.ExpandHome(action, resource, home),
                Effect = effect,
            });
        }
    }

    // ------------------------------------------------------------------ env

    private static string? GetEnv(ConfigLoadOptions options, string name)
    {
        if (options.Env is null)
        {
            return Environment.GetEnvironmentVariable(name);
        }

        if (options.Env.TryGetValue(name, out var exact))
        {
            return exact;
        }

        foreach (var (key, value) in options.Env)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
    }

    private static void ExpandInstructionHomes(Dictionary<string, object?> tree, ConfigLoadOptions options)
    {
        if (!TryGetKey(tree, "instructions", out var key) || tree[key] is not List<object?> list)
        {
            return;
        }

        var home = ResolveHome(options);
        if (string.IsNullOrWhiteSpace(home))
        {
            return;
        }

        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] is string pattern && TryExpandHomePath(pattern, home!, out var expanded))
            {
                list[i] = expanded;
            }
        }
    }

    private static bool TryExpandHomePath(string path, string home, out string expanded)
    {
        expanded = path;
        if (path == "~")
        {
            expanded = home;
            return true;
        }

        if (path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal))
        {
            expanded = home.TrimEnd('/', '\\') + "/" + path[2..].Replace('\\', '/');
            return true;
        }

        return false;
    }

    private static void InterpolateEnv(Dictionary<string, object?> tree, ConfigLoadOptions options, List<string> warnings)
    {
        foreach (var key in tree.Keys.ToArray())
        {
            tree[key] = InterpolateValue(tree[key], options, warnings);
        }
    }

    private static object? InterpolateValue(object? value, ConfigLoadOptions options, List<string> warnings)
    {
        switch (value)
        {
            case string s when s.Contains("{env:", StringComparison.Ordinal):
                return EnvPlaceholderRegex().Replace(s, match =>
                {
                    var name = match.Groups[1].Value;
                    var resolved = GetEnv(options, name);
                    if (resolved is null)
                    {
                        var warning = $"env var not set: {name}";
                        if (!warnings.Contains(warning))
                        {
                            warnings.Add(warning);
                        }

                        return string.Empty;
                    }

                    return resolved;
                });

            case Dictionary<string, object?> dict:
                foreach (var key in dict.Keys.ToArray())
                {
                    dict[key] = InterpolateValue(dict[key], options, warnings);
                }

                return dict;

            case List<object?> list:
                for (var i = 0; i < list.Count; i++)
                {
                    list[i] = InterpolateValue(list[i], options, warnings);
                }

                return list;

            default:
                return value;
        }
    }

    [GeneratedRegex(@"\{env:([A-Za-z_][A-Za-z0-9_]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex EnvPlaceholderRegex();

    // ------------------------------------------------------------------ deserialize / defaults

    private static WaitConfig DeserializeConfig(Dictionary<string, object?> merged, List<string> warnings)
    {
        try
        {
            var buffer = new ArrayBufferWriter<byte>();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                WriteValue(writer, merged);
            }

            var parsed = JsonSerializer.Deserialize(buffer.WrittenSpan, WaitJsonContext.Compact.WaitConfig);
            return parsed ?? new WaitConfig();
        }
        catch (JsonException ex)
        {
            warnings.Add($"invalid config: {ex.Message}");
            return DeserializeSections(merged, warnings);
        }
    }

    private static WaitConfig DeserializeSections(Dictionary<string, object?> merged, List<string> warnings)
    {
        var result = new WaitConfig();
        foreach (var (key, value) in merged)
        {
            try
            {
                var buffer = new ArrayBufferWriter<byte>();
                using (var writer = new Utf8JsonWriter(buffer))
                {
                    writer.WriteStartObject();
                    writer.WritePropertyName(key);
                    WriteValue(writer, value);
                    writer.WriteEndObject();
                }

                var section = JsonSerializer.Deserialize(buffer.WrittenSpan, WaitJsonContext.Compact.WaitConfig);
                if (section is not null)
                {
                    MergeSection(result, section);
                }
            }
            catch (JsonException ex)
            {
                AddWarning(warnings, $"invalid config section '{key}': {ex.Message}");
            }
        }

        return result;
    }

    private static void MergeSection(WaitConfig target, WaitConfig section)
    {
        target.Schema ??= section.Schema;
        target.Model ??= section.Model;
        target.DefaultAgent ??= section.DefaultAgent;
        target.Agents ??= section.Agents;
        target.Permissions ??= section.Permissions;
        target.Mcp ??= section.Mcp;
        target.Compaction ??= section.Compaction;
        target.Instructions ??= section.Instructions;
        target.Skills ??= section.Skills;
        target.SkillsOptions ??= section.SkillsOptions;
        target.Commands ??= section.Commands;
        target.Command ??= section.Command;
        target.Shell ??= section.Shell;
        target.ToolOutput ??= section.ToolOutput;
        target.Images ??= section.Images;
        target.CodeMode ??= section.CodeMode;
        target.Providers ??= section.Providers;
        target.Models ??= section.Models;
        target.Websearch ??= section.Websearch;
        target.Sessions ??= section.Sessions;
    }

    private static void WriteValue(Utf8JsonWriter writer, object? value)
    {
        switch (value)
        {
            case null:
                writer.WriteNullValue();
                break;
            case Dictionary<string, object?> dict:
                writer.WriteStartObject();
                foreach (var (key, child) in dict)
                {
                    writer.WritePropertyName(key);
                    WriteValue(writer, child);
                }

                writer.WriteEndObject();
                break;
            case List<object?> list:
                writer.WriteStartArray();
                foreach (var item in list)
                {
                    WriteValue(writer, item);
                }

                writer.WriteEndArray();
                break;
            case string s:
                writer.WriteStringValue(s);
                break;
            case bool b:
                writer.WriteBooleanValue(b);
                break;
            case long l:
                writer.WriteNumberValue(l);
                break;
            case int i:
                writer.WriteNumberValue(i);
                break;
            case double d:
                writer.WriteNumberValue(d);
                break;
            case decimal m:
                writer.WriteNumberValue(m);
                break;
            default:
                writer.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                break;
        }
    }

    private static void ApplyDefaults(WaitConfig cfg)
    {
        cfg.Agents ??= new Dictionary<string, AgentConfig>(StringComparer.Ordinal);
        cfg.Permissions ??= [];
        cfg.Instructions ??= [];
        cfg.Skills ??= [];
        cfg.Commands ??= [];
        cfg.Command ??= new Dictionary<string, CommandConfig>(StringComparer.Ordinal);
        cfg.Providers ??= new Dictionary<string, ProviderConfig>(StringComparer.Ordinal);
        cfg.Models ??= new Dictionary<string, ModelConfig>(StringComparer.Ordinal);

        // OpenCode skills.disable: effective roots become empty so existing callers
        // (Program passes config.Skills straight to SkillLoader.Discover) honor it.
        if (cfg.SkillsOptions?.Disable == true)
        {
            if (cfg.Skills.Count > 0)
            {
                cfg.SkillsOptions.Paths ??= new List<string>(cfg.Skills);
                cfg.Skills = [];
            }
        }

        cfg.Mcp ??= new McpConfig();
        cfg.Mcp.Servers ??= new Dictionary<string, McpServerConfig>(StringComparer.Ordinal);
        cfg.Mcp.Timeout ??= new McpTimeoutConfig();
        if (cfg.Mcp.Timeout.Startup is not > 0)
        {
            cfg.Mcp.Timeout.Startup = 30000;
        }

        if (cfg.Mcp.Timeout.Execution is not > 0)
        {
            cfg.Mcp.Timeout.Execution = 30000;
        }

        cfg.Compaction ??= new CompactionConfig();

        cfg.Shell ??= new ShellConfig();
        if (string.IsNullOrWhiteSpace(cfg.Shell.Kind))
        {
            cfg.Shell.Kind = "auto";
        }

        if (cfg.Shell.TimeoutMs <= 0)
        {
            cfg.Shell.TimeoutMs = 120000;
        }

        cfg.ToolOutput ??= new ToolOutputConfig();
        NormalizeToolOutput(cfg.ToolOutput);
        cfg.Images ??= new ImagesConfig();
        cfg.CodeMode ??= new CodeModeConfig();
        cfg.Sessions ??= new SessionsConfig();
        if (cfg.Sessions.RetentionDays < 0)
        {
            cfg.Sessions.RetentionDays = 0;
        }

        if (cfg.Sessions.MaxPerDirectory < 0)
        {
            cfg.Sessions.MaxPerDirectory = 0;
        }

        if (cfg.Sessions.MaxTotalMB < 0)
        {
            cfg.Sessions.MaxTotalMB = 0;
        }

        if (cfg.Sessions.TrashRetentionDays < 1)
        {
            cfg.Sessions.TrashRetentionDays = 1;
        }
    }

    private static void NormalizeToolOutput(ToolOutputConfig output)
    {
        if (output.MaxLines <= 0)
        {
            output.MaxLines = 2000;
        }

        if (output.ReadDefaultLimit <= 0)
        {
            output.ReadDefaultLimit = 2000;
        }

        if (output.ReadMaxPageBytes <= 0)
        {
            output.ReadMaxPageBytes = 51200;
        }

        if (output.ReadMaxLineChars <= 0)
        {
            output.ReadMaxLineChars = 2000;
        }

        if (output.GlobLimit <= 0)
        {
            output.GlobLimit = 100;
        }

        if (output.GrepLimit <= 0)
        {
            output.GrepLimit = 100;
        }
    }

    private static AgentConfig? FindActiveAgent(WaitConfig cfg)
    {
        if (!string.IsNullOrWhiteSpace(cfg.DefaultAgent))
        {
            return FindAgent(cfg.Agents, cfg.DefaultAgent);
        }

        return FindAgent(cfg.Agents, "build");
    }

    private static AgentConfig? FindAgent(Dictionary<string, AgentConfig>? agents, string? name)
    {
        if (agents is null || string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        AgentConfig? match = null;
        if (agents.TryGetValue(name, out var exact))
        {
            match = exact;
        }
        else
        {
            foreach (var (key, value) in agents)
            {
                if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    match = value;
                    break;
                }
            }
        }

        return match is { IsAvailable: true } ? match : null;
    }

    // ------------------------------------------------------------------ catalog

    private sealed class ProviderAcc
    {
        public string Name = "";
        public string? Api;
        public string? BaseUrl;
        public string? Auth;
        public string? ApiKeyEnv;
        public string? ApiKey;
        public string? PromptCacheSessionHeader;
        public Dictionary<string, string>? Headers;
        public string? Npm;
        public string? DisplayName;
        public long? TimeoutMs;
    }

    private static ModelCatalog BuildCatalog(WaitConfig cfg, AgentConfig? activeAgent, OmpCompatSnapshot compat)
    {
        var providerAccs = new Dictionary<string, ProviderAcc>(StringComparer.OrdinalIgnoreCase);
        var providerOrder = new List<string>();

        ProviderAcc GetProviderAcc(string name)
        {
            if (!providerAccs.TryGetValue(name, out var acc))
            {
                acc = new ProviderAcc { Name = name };
                providerAccs[name] = acc;
                providerOrder.Add(name);
            }

            return acc;
        }

        foreach (var (name, pc) in cfg.Providers!)
        {
            var acc = GetProviderAcc(name);
            var options = pc.Options;
            if (pc.Api is not null) acc.Api = pc.Api;
            if (pc.BaseUrl is not null)
            {
                acc.BaseUrl = pc.BaseUrl;
            }
            else if (options?.BaseUrl is not null)
            {
                acc.BaseUrl = options.BaseUrl;
            }

            if (pc.Auth is not null) acc.Auth = pc.Auth;
            if (pc.ApiKeyEnv is not null) acc.ApiKeyEnv = pc.ApiKeyEnv;
            if (pc.ApiKey is not null)
            {
                acc.ApiKey = pc.ApiKey;
            }
            else if (options?.ApiKey is not null)
            {
                acc.ApiKey = options.ApiKey;
            }

            if (pc.PromptCacheSessionHeader is not null) acc.PromptCacheSessionHeader = pc.PromptCacheSessionHeader;
            if (pc.Npm is not null) acc.Npm = pc.Npm;
            if (pc.Name is not null) acc.DisplayName = pc.Name;
            if (pc.TimeoutMs is not null)
            {
                acc.TimeoutMs = pc.TimeoutMs;
            }
            else if (options?.Timeout is > 0)
            {
                acc.TimeoutMs = options.Timeout;
            }

            if (options?.Headers is { Count: > 0 } || pc.Headers is not null)
            {
                var merged = new Dictionary<string, string>(StringComparer.Ordinal);
                if (options?.Headers is not null)
                {
                    foreach (var (headerName, headerValue) in options.Headers)
                    {
                        merged[headerName] = headerValue;
                    }
                }

                if (pc.Headers is not null)
                {
                    foreach (var (headerName, headerValue) in pc.Headers)
                    {
                        merged[headerName] = headerValue;
                    }
                }

                acc.Headers = merged;
            }
        }

        var providers = new Dictionary<string, ResolvedProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in providerOrder)
        {
            var acc = providerAccs[name];
            providers[name] = new ResolvedProvider(
                Name: name,
                Api: string.IsNullOrWhiteSpace(acc.Api) ? "openai-completions" : acc.Api!,
                BaseUrl: TrimTrailingSlash(acc.BaseUrl),
                Auth: acc.Auth,
                ApiKeyEnv: acc.ApiKeyEnv,
                ApiKey: acc.ApiKey,
                PromptCacheSessionHeader: acc.PromptCacheSessionHeader,
                Headers: acc.Headers,
                Npm: acc.Npm,
                DisplayName: acc.DisplayName,
                TimeoutMs: acc.TimeoutMs);
        }

        var models = new List<ResolvedModel>();
        foreach (var (id, mc) in cfg.Models!)
        {
            var providerName = mc.Provider;
            if (string.IsNullOrWhiteSpace(providerName))
            {
                var slash = id.IndexOf('/');
                if (slash > 0)
                {
                    var prefix = id[..slash];
                    if (providerAccs.ContainsKey(prefix))
                    {
                        providerName = prefix;
                    }
                }

                providerName ??= "";
            }

            var providerApi = providers.TryGetValue(providerName, out var resolvedProvider) && !string.IsNullOrWhiteSpace(resolvedProvider.Api)
                ? resolvedProvider.Api
                : "openai-completions";

            var reasoning = mc.Reasoning ?? DeriveReasoning(mc);
            var efforts = mc.Thinking?.Efforts is { Count: > 0 } list
                ? (IReadOnlyList<string>)list.ToArray()
                : [];
            var contextWindow = mc.ContextWindow ?? mc.Limit?.Context;
            var maxOutput = mc.MaxOutput ?? mc.Limit?.Output ?? mc.MaxTokens;
            var variants = mc.Variants is { Count: > 0 }
                ? new Dictionary<string, ModelVariantConfig>(mc.Variants, StringComparer.OrdinalIgnoreCase)
                : null;

            models.Add(new ResolvedModel(
                Id: id,
                Provider: providerName,
                Api: !string.IsNullOrWhiteSpace(mc.Api) ? mc.Api! : providerApi,
                Name: string.IsNullOrWhiteSpace(mc.Name) ? id : mc.Name!,
                ContextWindow: contextWindow is > 0 ? contextWindow.Value : 200000,
                MaxOutput: maxOutput is > 0 ? maxOutput.Value : 8192,
                Vision: mc.Vision ?? false,
                Reasoning: reasoning,
                ThinkingEfforts: efforts,
                ToolCall: mc.ToolCall ?? true,
                Variants: variants,
                Compatibility: mc.Compatibility,
                Options: mc.Options));
        }

        string? defaultModelId = null;
        var candidate = FirstNonEmpty(cfg.Model, activeAgent?.Model, compat.DefaultModelId);
        if (candidate is not null)
        {
            var matched = models.FirstOrDefault(m => m.Id.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                ?? models.FirstOrDefault(m => m.Id.EndsWith("/" + candidate, StringComparison.OrdinalIgnoreCase));
            defaultModelId = matched?.Id;
        }

        return new ModelCatalog
        {
            Models = models,
            Providers = providers,
            DefaultModelId = defaultModelId,
        };
    }

    private static bool DeriveReasoning(ModelConfig mc)
    {
        var thinking = mc.Thinking;
        if (thinking is null)
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(thinking.Mode))
        {
            return !thinking.Mode.Equals("none", StringComparison.OrdinalIgnoreCase) &&
                   !thinking.Mode.Equals("off", StringComparison.OrdinalIgnoreCase);
        }

        return thinking.Efforts is { Count: > 0 };
    }

    private static string? TrimTrailingSlash(string? value)
    {
        if (value is null)
        {
            return null;
        }

        return value.Length > 1 ? value.TrimEnd('/') : value;
    }

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }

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
                "preSummaryAtPercent": { "type": "number", "default": 0.8, "minimum": 0, "maximum": 1, "deprecated": true }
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
                "blockImages": { "type": "boolean", "default": false },
                "describeForTextModels": { "type": "boolean", "default": false }
              }
            },
            "codeMode": {
              "type": "object",
              "properties": {
                "enabled": { "type": "boolean", "default": false },
                "engine": { "type": "string", "default": "jint" },
                "targets": { "type": "string", "default": "mcp" },
                "timeoutMs": { "type": "integer", "default": 30000 },
                "memoryLimitMb": { "type": "integer", "default": 64 },
                "maxOutputTokens": { "type": "integer", "default": 4000 }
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
                "variant": { "type": "string", "description": "Default model variant name (parsed; not wired to ACP model list yet)" }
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
                "catalog": { "type": "integer", "minimum": 1, "description": "Accepted for OpenCode compatibility and ignored" },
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
                "options": { "type": "object", "description": "OpenCode model options (parsed and exposed only)" },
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
