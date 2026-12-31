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
        "$schema", "model", "default_agent", "agents", "permissions", "mcp", "compaction",
        "instructions", "skills", "commands", "shell", "tool_output", "images", "codeMode",
        "providers", "models", "websearch",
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

        // 6. interpolate {env:NAME} in string leaves.
        InterpolateEnv(merged, options, warnings);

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
        "providers", "models", "agents", "servers", "headers", "environment",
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
            case double d when Math.Abs(d % 1) < double.Epsilon:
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
                rule.Resource = PermissionEngine.ExpandHome(rule.Action, rule.Resource, home);
                rules.Add(rule);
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
            return new WaitConfig();
        }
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
        cfg.Providers ??= new Dictionary<string, ProviderConfig>(StringComparer.Ordinal);
        cfg.Models ??= new Dictionary<string, ModelConfig>(StringComparer.Ordinal);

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

        if (agents.TryGetValue(name, out var exact))
        {
            return exact;
        }

        foreach (var (key, value) in agents)
        {
            if (key.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return value;
            }
        }

        return null;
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
            if (pc.Api is not null) acc.Api = pc.Api;
            if (pc.BaseUrl is not null) acc.BaseUrl = pc.BaseUrl;
            if (pc.Auth is not null) acc.Auth = pc.Auth;
            if (pc.ApiKeyEnv is not null) acc.ApiKeyEnv = pc.ApiKeyEnv;
            if (pc.ApiKey is not null) acc.ApiKey = pc.ApiKey;
            if (pc.PromptCacheSessionHeader is not null) acc.PromptCacheSessionHeader = pc.PromptCacheSessionHeader;
            if (pc.Headers is not null) acc.Headers = pc.Headers;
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
                Headers: acc.Headers);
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

            var reasoning = DeriveReasoning(mc);
            var efforts = mc.Thinking?.Efforts is { Count: > 0 } list
                ? (IReadOnlyList<string>)list.ToArray()
                : [];

            models.Add(new ResolvedModel(
                Id: id,
                Provider: providerName,
                Api: !string.IsNullOrWhiteSpace(mc.Api) ? mc.Api! : providerApi,
                Name: string.IsNullOrWhiteSpace(mc.Name) ? id : mc.Name!,
                ContextWindow: mc.ContextWindow is > 0 ? mc.ContextWindow.Value : 200000,
                MaxOutput: mc.MaxOutput is > 0 ? mc.MaxOutput.Value : 8192,
                Vision: mc.Vision ?? false,
                Reasoning: reasoning,
                ThinkingEfforts: efforts));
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
            "agents": {
              "type": "object",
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
            "instructions": { "type": "array", "items": { "type": "string" } },
            "skills": { "type": "array", "items": { "type": "string" } },
            "commands": { "type": "array", "items": { "type": "string" } },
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
            "providers": {
              "type": "object",
              "additionalProperties": { "$ref": "#/$defs/provider" }
            },
            "models": {
              "type": "object",
              "additionalProperties": { "$ref": "#/$defs/model" }
            },
            "websearch": {
              "type": "object",
              "properties": {
                "enabled": { "type": "boolean" }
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
                "mode": { "type": "string", "enum": ["primary", "subagent"], "default": "primary" },
                "model": { "type": "string" },
                "system": { "type": "string" },
                "permissions": { "type": "array", "items": { "$ref": "#/$defs/permissionRule" } },
                "tools": { "type": "array", "items": { "type": "string" } }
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
                "baseURL": { "type": "string" },
                "auth": { "type": "string", "examples": ["none", "bearer"] },
                "apiKeyEnv": { "type": "string" },
                "apiKey": { "type": "string" },
                "promptCacheSessionHeader": { "type": "string" },
                "headers": { "type": "object", "additionalProperties": { "type": "string" } }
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
                "vision": { "type": "boolean", "default": false },
                "thinking": { "$ref": "#/$defs/thinking" }
              }
            }
          }
        }
        """;
}
