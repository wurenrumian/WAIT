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
        "$schema", "model", "default_agent", "agent", "agents", "permissions", "policies", "mcp", "compaction",
        "instructions", "skills", "skill", "command", "commands", "shell", "tool_output", "images", "codeMode",
        "provider", "providers", "models", "websearch", "sessions", "skillsOptions",
        "context", "runtime", "retry",
    };

    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static ConfigLoadResult Load(ConfigLoadOptions? options = null) =>
        LoadCore(options ?? new ConfigLoadOptions(), includeTrusted: false).Effective;

    /// <summary>
    /// Loads effective configuration once and, when subagents are enabled in a trusted-project
    /// session, derives the project-free trusted snapshot in memory from the already-parsed layers
    /// without re-reading disk or re-parsing OMP compat files.
    /// </summary>
    internal static (ConfigLoadResult Effective, ConfigLoadResult? Trusted) LoadWithTrusted(ConfigLoadOptions? options = null) =>
        LoadCore(options ?? new ConfigLoadOptions(), includeTrusted: true);

    private static (ConfigLoadResult Effective, ConfigLoadResult? Trusted) LoadCore(
        ConfigLoadOptions options,
        bool includeTrusted)
    {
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
        // --untrusted-project skips every project-supplied config (user/overlay/managed still load).
        if (!options.UntrustedProject)
        {
            foreach (var projectFile in FindProjectConfigs(cwd))
            {
                TryApplyFile(projectFile, "project", merged, sources, warnings, applied);
            }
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
        var compat = options.PreloadedCompat ?? OmpCompatReader.Load(ResolveCompatAgentDir(options));
        var effective = MaterializeResult(merged, applied, sources, warnings, options, compat, cwd, userHome);

        ConfigLoadResult? trusted = null;
        if (includeTrusted && effective.Config.Runtime?.Subagents is { Enabled: true })
        {
            if (options.UntrustedProject)
            {
                trusted = effective;
            }
            else
            {
                var trustedApplied = applied
                    .Where(static layer => !string.Equals(layer.Layer, "project", StringComparison.Ordinal))
                    .ToList();
                var trustedSources = sources
                    .Where(static src => !string.Equals(src.Layer, "project", StringComparison.Ordinal))
                    .ToList();
                var trustedMerged = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var layer in trustedApplied)
                {
                    MergeInto(trustedMerged, layer.Tree, isMap: false, concatPermissions: false);
                }

                var trustedOptions = options with { UntrustedProject = true };
                trusted = MaterializeResult(
                    trustedMerged,
                    trustedApplied,
                    trustedSources,
                    warnings: [],
                    trustedOptions,
                    compat,
                    cwd,
                    userHome);
            }
        }

        return (effective, trusted);
    }

    private static ConfigLoadResult MaterializeResult(
        Dictionary<string, object?> merged,
        List<AppliedLayer> applied,
        List<ConfigSource> sources,
        List<string> warnings,
        ConfigLoadOptions options,
        OmpCompatSnapshot compat,
        string cwd,
        string? userHome)
    {
        MergeInto(merged, BuildCompatTree(compat), isMap: false, concatPermissions: false);

        // 6. interpolate {env:NAME} in string leaves and expand ~/ in instruction paths.
        InterpolateEnv(merged, options, warnings);
        ExpandInstructionHomes(merged, options);

        // 7. deserialize merged tree into WaitConfig.
        var config = DeserializeConfig(merged, warnings);

        // 8. defaults.
        ApplyDefaults(config, cwd, userHome, options.UntrustedProject);

        // 9. permissions (low -> high): base policy -> user -> project far->near ->
        // overlay -> agent -> managed. Evaluated last-match-wins.
        var activeAgent = FindActiveAgent(config);
        if (!string.IsNullOrWhiteSpace(config.DefaultAgent) && activeAgent is null)
        {
            var availableAgents = config.Agents is { Count: > 0 } configuredAgents
                ? string.Join(", ", configuredAgents.Where(a => a.Value is { IsAvailable: true }).Select(a => a.Key))
                : string.Empty;
            AddWarning(
                warnings,
                string.IsNullOrEmpty(availableAgents)
                    ? $"default_agent '{config.DefaultAgent}' is not an available agent (no agents defined)"
                    : $"default_agent '{config.DefaultAgent}' is not an available agent (available: {availableAgents})");
        }

        if (config.Agents is not null)
        {
            foreach (var (agentName, agent) in config.Agents)
            {
                if (agent?.Permissions is not { Count: > 0 } agentRules)
                {
                    continue;
                }

                for (var i = 0; i < agentRules.Count; i++)
                {
                    ValidatePermissionRule(
                        agentRules[i].Action,
                        agentRules[i].Resource,
                        agentRules[i].Effect,
                        $"agent.{agentName}.permission[{i}]",
                        warnings);
                }
            }
        }

        var orderedPermissions = BuildOrderedPermissions(applied, activeAgent, options, warnings);
        config.Permissions = orderedPermissions;

        var orderedPolicies = BuildOrderedPolicies(applied, options, warnings);
        config.Policies = orderedPolicies;
        var policyEngine = new PolicyEngine(orderedPolicies.Select(r => r.ToRule()).ToArray(), userHome);
        var engine = new PermissionEngine(orderedPermissions.Select(r => r.ToRule()).ToArray(), userHome, policyEngine);

        // 10. env model override + catalog resolution.
        var waitModel = GetEnv(options, "WAIT_MODEL");
        if (!string.IsNullOrWhiteSpace(waitModel))
        {
            config.Model = waitModel.Trim();
        }

        var catalog = BuildCatalog(config, activeAgent, compat, warnings);

        return new ConfigLoadResult(config, catalog, engine, sources, warnings, compat);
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
    private static readonly string[] WaitDirConfigFileNames = ["config.jsonc", "config.json"];
    private static readonly string[] WaitConfigFileNames = ["wait.jsonc", "wait.json"];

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
            foreach (var name in WaitDirConfigFileNames)
            {
                var candidate = Path.Combine(d, ".wait", name);
                if (File.Exists(candidate))
                {
                    yield return candidate;
                }
            }
        }

        foreach (var d in dirs)
        {
            foreach (var name in WaitConfigFileNames)
            {
                var candidate = Path.Combine(d, name);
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
        MergeInto(merged, parsed, isMap: false, concatPermissions: false);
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
    private static void MergeInto(
        Dictionary<string, object?> acc,
        Dictionary<string, object?> lower,
        bool isMap,
        bool concatPermissions)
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
                // Only agent permission lists participate in the deep merge; the top-level
                // permissions list is rebuilt low -> high from applied layers later.
                var childConcatPermissions = concatPermissions || key.Equals("agents", StringComparison.OrdinalIgnoreCase);
                MergeInto(existingObj, lowerObj, childIsMap, childConcatPermissions);
                continue;
            }

            if (concatPermissions &&
                key.Equals("permissions", StringComparison.OrdinalIgnoreCase) &&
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

    private static void ApplyDefaults(WaitConfig cfg, string cwd, string? userHome, bool untrustedProject = false)
    {
        cfg.Agents ??= new Dictionary<string, AgentConfig>(StringComparer.Ordinal);
        cfg.Permissions ??= [];
        cfg.Policies ??= [];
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
        else if (cfg.Skills.Count == 0 && cfg.SkillsOptions?.Paths is not { Count: > 0 })
        {
            // Default skill roots (only existing directories): user-level ~/.agents/skills
            // (omp/Orca convention) and project .wait/skills + .agents/skills.
            var defaultSkillRoots = new List<string>(3);
            if (!string.IsNullOrWhiteSpace(userHome))
            {
                defaultSkillRoots.Add(Path.Combine(userHome, ".agents", "skills"));
            }

            if (!untrustedProject)
            {
                defaultSkillRoots.Add(Path.Combine(cwd, ".wait", "skills"));
                defaultSkillRoots.Add(Path.Combine(cwd, ".agents", "skills"));
            }

            foreach (var root in defaultSkillRoots)
            {
                try
                {
                    if (Directory.Exists(root))
                    {
                        cfg.Skills.Add(root);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    // Ignore unusable default roots.
                }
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

        if (cfg.Mcp.IdleTimeoutMs < 0)
        {
            cfg.Mcp.IdleTimeoutMs = 0;
        }

        cfg.Compaction ??= new CompactionConfig();
        NormalizeCompactionConfig(cfg.Compaction);

        cfg.Context ??= new ContextConfig();
        cfg.Context.Reduction ??= new ReductionConfig();
        if (cfg.Context.Reduction.ProtectRecentTokens < 0)
        {
            cfg.Context.Reduction.ProtectRecentTokens = 0;
        }

        cfg.Runtime ??= new RuntimeConfig();
        if (cfg.Runtime.MaxToolSteps < 0)
        {
            cfg.Runtime.MaxToolSteps = 0;
        }

        if (cfg.Runtime.MaxRequestImages < 0)
        {
            cfg.Runtime.MaxRequestImages = 0;
        }

        if (cfg.Runtime.IncompleteRecoveries < 0)
        {
            cfg.Runtime.IncompleteRecoveries = 0;
        }

        cfg.Runtime.ShutdownTimeoutMs = cfg.Runtime.ShutdownTimeoutMs <= 0
            ? RuntimeConfig.DefaultShutdownTimeoutMs
            : Math.Clamp(cfg.Runtime.ShutdownTimeoutMs, 100, 60000);

        cfg.Runtime.ToolProgress ??= new ToolProgressConfig();
        cfg.Runtime.ToolProgress.PreviewMaxBytes = Math.Clamp(
            cfg.Runtime.ToolProgress.PreviewMaxBytes,
            0,
            ToolProgressConfig.MaxPreviewMaxBytes);

        if (cfg.Runtime.Subagents is { } subagents)
        {
            subagents.MaxConcurrent = Math.Clamp(
                subagents.MaxConcurrent <= 0 ? SubagentsConfig.DefaultMaxConcurrent : subagents.MaxConcurrent, 1, 16);
            subagents.MaxRunsPerTurn = Math.Clamp(
                subagents.MaxRunsPerTurn <= 0 ? SubagentsConfig.DefaultMaxRunsPerTurn : subagents.MaxRunsPerTurn, 1, 32);
            subagents.MaxStepsPerRun = Math.Clamp(
                subagents.MaxStepsPerRun <= 0 ? SubagentsConfig.DefaultMaxStepsPerRun : subagents.MaxStepsPerRun, 1, 100);
            subagents.TimeoutMs = Math.Clamp(
                subagents.TimeoutMs <= 0 ? SubagentsConfig.DefaultTimeoutMs : subagents.TimeoutMs, 1000, 3_600_000);
        }

        cfg.Retry ??= new RetryConfig();
        cfg.Retry.Attempts = Math.Clamp(cfg.Retry.Attempts < 1 ? RetryConfig.DefaultAttempts : cfg.Retry.Attempts, 1, 10);
        if (cfg.Retry.MaxDelayMs < 0)
        {
            cfg.Retry.MaxDelayMs = 0;
        }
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
        if (cfg.CodeMode.MaxDirectToolsPerServer < 0)
        {
            cfg.CodeMode.MaxDirectToolsPerServer = 0;
        }

        if (cfg.CodeMode.MaxDirectSchemaTokens < 0)
        {
            cfg.CodeMode.MaxDirectSchemaTokens = 0;
        }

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

    private static void NormalizeCompactionConfig(CompactionConfig compaction)
    {
        compaction.Idle ??= new CompactionIdleConfig();
        compaction.AgentCompactMinRatio = Math.Clamp(compaction.AgentCompactMinRatio, 0, 1);
        if (compaction.CooldownSteps < 0)
        {
            compaction.CooldownSteps = 0;
        }

        if (compaction.SummaryMaxTokens <= 0)
        {
            compaction.SummaryMaxTokens = 16384;
        }

        if (compaction.Idle.ThresholdTokens < 0)
        {
            compaction.Idle.ThresholdTokens = 0;
        }

        if (compaction.Idle.AfterSeconds < 0)
        {
            compaction.Idle.AfterSeconds = 0;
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

}
