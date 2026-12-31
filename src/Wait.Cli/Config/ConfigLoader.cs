using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Wait.Cli.Config;

/// <summary>
/// Layered JSONC configuration loader (OpenCode-shaped). Layers high -> low:
/// managed > overlay (WAIT_CONFIG / --config) > project (.wait/config.jsonc, near -> far) >
/// user (~/.config/wait/config.jsonc) > omp compat (read-only) > defaults.
/// Null values never override lower layers; arrays replace; permissions concatenate high-first.
/// </summary>
public static partial class ConfigLoader
{
    private static readonly HashSet<string> AllowedTopLevelKeys = new(StringComparer.Ordinal)
    {
        "$schema", "model", "default_agent", "agents", "permissions", "mcp", "compaction",
        "instructions", "skills", "commands", "shell", "tool_output", "images", "codeMode",
        "providers", "models", "websearch", "sessionExport",
    };

    // Known OpenCode/omp keys we tolerate silently (explicitly ignored).
    private static readonly HashSet<string> IgnoredTopLevelKeys = new(StringComparer.Ordinal)
    {
        "lsp", "plugins", "plugin", "formatter", "snapshots", "watcher", "share", "policies",
        "provider", "small_model", "theme", "keybinds", "tui",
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

        // 1. managed (placeholder layer; only read when explicitly provided and present).
        if (!string.IsNullOrWhiteSpace(options.ManagedPath))
        {
            TryApplyFile(ResolvePath(options.ManagedPath, cwd), "managed", merged, sources, warnings);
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
                TryApplyFile(overlayPath, "overlay", merged, sources, warnings);
            }
            else
            {
                warnings.Add($"overlay config not found: {overlayPath}");
            }
        }

        // 3. project layer: walk upward, nearest first.
        foreach (var projectFile in FindProjectConfigs(cwd))
        {
            TryApplyFile(projectFile, "project", merged, sources, warnings);
        }

        // 4. user layer.
        var userHome = ResolveHome(options);
        string? userFile = null;
        if (!string.IsNullOrWhiteSpace(userHome))
        {
            userFile = Path.Combine(userHome, ".config", "wait", "config.jsonc");
            if (File.Exists(userFile))
            {
                TryApplyFile(userFile, "user", merged, sources, warnings);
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

        // 9. permissions: [activeAgent.permissions, merged layer rules].
        var activeAgent = FindActiveAgent(config);
        var layerPermissions = config.Permissions ?? [];
        var agentPermissions = activeAgent?.Permissions;
        var orderedPermissions = new List<PermissionRuleConfig>(
            layerPermissions.Count + (agentPermissions?.Count ?? 0));
        if (agentPermissions is { Count: > 0 })
        {
            orderedPermissions.AddRange(agentPermissions);
        }

        orderedPermissions.AddRange(layerPermissions);
        config.Permissions = orderedPermissions;

        var engine = new PermissionEngine(orderedPermissions.Select(r => r.ToRule()).ToArray());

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

    private static IEnumerable<string> FindProjectConfigs(string cwd)
    {
        var dir = cwd;
        while (!string.IsNullOrEmpty(dir))
        {
            var candidate = Path.Combine(dir, ".wait", "config.jsonc");
            if (File.Exists(candidate))
            {
                yield return candidate;
            }

            var parent = Directory.GetParent(dir);
            if (parent is null || parent.FullName == dir)
            {
                yield break;
            }

            dir = parent.FullName;
        }
    }

    private static void TryApplyFile(
        string path,
        string layer,
        Dictionary<string, object?> merged,
        List<ConfigSource> sources,
        List<string> warnings)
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
            if (!AllowedTopLevelKeys.Contains(key) && !IgnoredTopLevelKeys.Contains(key))
            {
                var warning = $"unknown top-level key: {key}";
                if (!warnings.Contains(warning))
                {
                    warnings.Add(warning);
                }
            }
        }

        sources.Add(new ConfigSource(layer, path));
        MergeInto(merged, parsed, isMap: false);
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
                // High-priority layer rules already present; append lower priority after.
                existingPerms.AddRange(lowerPerms.Select(Clone));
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
        cfg.Mcp.Timeout = cfg.Mcp.Timeout > 0 ? cfg.Mcp.Timeout : 30000;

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
        cfg.SessionExport ??= new SessionExportConfig();
    }

    private static void NormalizeToolOutput(ToolOutputConfig output)
    {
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
              "items": { "$ref": "#/$defs/permissionRule" }
            },
            "mcp": {
              "type": "object",
              "properties": {
                "timeout": { "type": "integer", "minimum": 1, "default": 30000 },
                "servers": {
                  "type": "object",
                  "additionalProperties": { "$ref": "#/$defs/mcpServer" }
                }
              }
            },
            "compaction": {
              "type": "object",
              "properties": {
                "auto": { "type": "boolean", "default": true },
                "keepRecentTokens": { "type": "integer", "default": 20000 },
                "reservePercent": { "type": "number", "default": 15 },
                "reserveMinTokens": { "type": "integer", "default": 16384 },
                "maxTokens": { "type": "integer", "default": 690000 },
                "compactionInstructions": { "type": "string" },
                "preSummary": { "type": "boolean", "default": true },
                "preSummaryAtPercent": { "type": "number", "default": 0.8, "minimum": 0, "maximum": 1 }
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
            },
            "sessionExport": {
              "type": "object",
              "properties": {
                "omp": { "type": "boolean", "default": false, "description": "Write an omp-compatible JSONL copy under ~/.omp/agent/sessions after each turn" },
                "root": { "type": "string", "description": "Override the omp agent dir (default: OMP_AGENT_DIR / PI_CODING_AGENT_DIR / ~/.omp/agent)" }
              }
            }
          },
          "$defs": {
            "permissionRule": {
              "type": "object",
              "properties": {
                "action": { "type": "string", "examples": ["read", "edit", "shell", "webfetch", "mcp"] },
                "resource": { "type": "string" },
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
                "headers": { "type": "object", "additionalProperties": { "type": "string" } },
                "enabled": { "type": "boolean" },
                "timeoutMs": { "type": "integer" }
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
