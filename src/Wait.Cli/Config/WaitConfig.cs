using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wait.Cli.Config;

/// <summary>
/// Effective WAIT configuration (OpenCode-shaped JSONC). ConfigLoader always returns a fully
/// populated instance: nullable sections/properties are filled with the documented defaults.
/// </summary>
public sealed class WaitConfig
{
    [JsonPropertyName("$schema")] public string? Schema { get; set; }
    public string? Model { get; set; }
    [JsonPropertyName("default_agent")] public string? DefaultAgent { get; set; }
    public Dictionary<string, AgentConfig>? Agents { get; set; }
    public List<PermissionRuleConfig>? Permissions { get; set; }
    public McpConfig? Mcp { get; set; }
    public CompactionConfig? Compaction { get; set; }
    public List<string>? Instructions { get; set; }
    public List<string>? Skills { get; set; }
    public List<string>? Commands { get; set; }
    [JsonConverter(typeof(ShellConfigJsonConverter))] public ShellConfig? Shell { get; set; }
    [JsonPropertyName("tool_output")] public ToolOutputConfig? ToolOutput { get; set; }
    public ImagesConfig? Images { get; set; }
    public CodeModeConfig? CodeMode { get; set; }
    public Dictionary<string, ProviderConfig>? Providers { get; set; }
    public Dictionary<string, ModelConfig>? Models { get; set; }
    public WebSearchConfig? Websearch { get; set; }
    public SessionExportConfig? SessionExport { get; set; }
}

public sealed class AgentConfig
{
    public string? Description { get; set; }
    public string? Mode { get; set; }
    public string? Model { get; set; }
    public string? System { get; set; }
    public List<PermissionRuleConfig>? Permissions { get; set; }
    public List<string>? Tools { get; set; }
}

public sealed class PermissionRuleConfig
{
    public string Action { get; set; } = "";
    public string Resource { get; set; } = "";
    public string Effect { get; set; } = "ask";

    public PermissionRule ToRule()
    {
        var effect = Effect.Trim().ToLowerInvariant() switch
        {
            "allow" => PermissionEffect.Allow,
            "deny" => PermissionEffect.Deny,
            _ => PermissionEffect.Ask,
        };
        return new PermissionRule(Action, Resource, effect);
    }

    public static PermissionRuleConfig FromRule(PermissionRule rule) => new()
    {
        Action = rule.Action,
        Resource = rule.Resource,
        Effect = rule.Effect.ToString().ToLowerInvariant(),
    };
}

public sealed class McpConfig
{
    public int Timeout { get; set; } = 30000;
    public Dictionary<string, McpServerConfig>? Servers { get; set; }
}

public sealed class McpServerConfig
{
    /// <summary>"local" | "stdio" | "remote" | "http".</summary>
    public string? Type { get; set; }
    public string? Url { get; set; }
    [JsonConverter(typeof(StringOrListJsonConverter))]
    public List<string>? Command { get; set; }
    public List<string>? Args { get; set; }
    public Dictionary<string, string>? Environment { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public bool? Enabled { get; set; }
    public int? TimeoutMs { get; set; }

    public bool IsRemote =>
        string.Equals(Type, "remote", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Type, "http", StringComparison.OrdinalIgnoreCase) ||
        (string.IsNullOrEmpty(Type) && !string.IsNullOrEmpty(Url));

    /// <summary>Full argv: command[0] is executable, command[1..] + args are arguments.</summary>
    public List<string> FullCommand()
    {
        var list = new List<string>();
        if (Command is { Count: > 0 })
        {
            list.AddRange(Command);
        }

        if (Args is { Count: > 0 })
        {
            list.AddRange(Args);
        }

        return list;
    }
}

public sealed class CompactionConfig
{
    public bool Auto { get; set; } = true;
    public long KeepRecentTokens { get; set; } = 20000;
    public double ReservePercent { get; set; } = 15;
    public long ReserveMinTokens { get; set; } = 16384;
    public long MaxTokens { get; set; } = 690000;
    public string? CompactionInstructions { get; set; }

    /// <summary>Start a background pre-summary once the context reaches the warning level (default true).</summary>
    public bool PreSummary { get; set; } = true;

    /// <summary>Warning level as a fraction of the auto-compact trigger (0..1, default 0.8).</summary>
    public double PreSummaryAtPercent { get; set; } = 0.8;
}

/// <summary>Optional export of w8 sessions in omp/Orca-compatible JSONL format.</summary>
public sealed class SessionExportConfig
{
    /// <summary>Write an omp-compatible JSONL copy after each turn. Off by default.</summary>
    public bool Omp { get; set; }

    /// <summary>Optional ~/.omp/agent override (else OMP_AGENT_DIR / PI_CODING_AGENT_DIR / ~/.omp/agent).</summary>
    public string? Root { get; set; }
}

public sealed class ShellConfig
{
    /// <summary>auto | cmd | powershell | pwsh | git-bash | path</summary>
    public string? Kind { get; set; } = "auto";
    public string? Path { get; set; }
    public List<string>? Args { get; set; }
    public int TimeoutMs { get; set; } = 120000;
}

public sealed class ToolOutputConfig
{
    public int MaxLineChars { get; set; } = 768;
    public int InlineMaxBytes { get; set; } = 51200;
    public int HeadBytes { get; set; } = 20480;
    public int TailBytes { get; set; } = 20480;
    public int TailLines { get; set; } = 500;
    public int ReadDefaultLimit { get; set; } = 2000;
    public int ReadMaxPageBytes { get; set; } = 51200;
    public int ReadMaxLineChars { get; set; } = 2000;
    public int GlobLimit { get; set; } = 100;
    public int GrepLimit { get; set; } = 100;
}

public sealed class ImagesConfig
{
    public bool NoAutoResize { get; set; }
    public int MaxDimension { get; set; } = 1568;
    public int MaxBytes { get; set; } = 524288;
    public double EvictionStep { get; set; } = 0.25;
    public bool BlockImages { get; set; }
    public bool DescribeForTextModels { get; set; }
}

public sealed class CodeModeConfig
{
    public bool Enabled { get; set; }
    public string Engine { get; set; } = "jint";
    public string Targets { get; set; } = "mcp";
    public int TimeoutMs { get; set; } = 30000;
    public int MemoryLimitMb { get; set; } = 64;
    public int MaxOutputTokens { get; set; } = 4000;
}

public sealed class ProviderConfig
{
    public string? Api { get; set; }
    public string? BaseUrl { get; set; }
    public string? Auth { get; set; }
    public string? ApiKeyEnv { get; set; }
    public string? ApiKey { get; set; }
    public string? PromptCacheSessionHeader { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
}

public sealed class ModelConfig
{
    public string? Provider { get; set; }
    public string? Api { get; set; }
    public string? Id { get; set; }
    public string? Name { get; set; }
    public long? ContextWindow { get; set; }
    public long? MaxOutput { get; set; }
    public bool? Vision { get; set; }
    public ThinkingConfig? Thinking { get; set; }
}

public sealed class ThinkingConfig
{
    public string? Mode { get; set; }
    public List<string>? Efforts { get; set; }
}

public sealed class WebSearchConfig
{
    public bool? Enabled { get; set; }
}

public sealed class ShellConfigJsonConverter : JsonConverter<ShellConfig>
{
    public override ShellConfig Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return new ShellConfig { Kind = reader.GetString() ?? "auto" };
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            var root = doc.RootElement;
            var cfg = new ShellConfig();
            if (root.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String)
            {
                cfg.Kind = kind.GetString();
            }

            if (root.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String)
            {
                cfg.Path = path.GetString();
            }

            if (root.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Array)
            {
                cfg.Args = args.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!).ToList();
            }

            if (root.TryGetProperty("timeoutMs", out var timeout) && timeout.TryGetInt32(out var ms))
            {
                cfg.TimeoutMs = ms;
            }

            return cfg;
        }

        // Tolerate null/garbage: defaults.
        reader.Skip();
        return new ShellConfig();
    }

    public override void Write(Utf8JsonWriter writer, ShellConfig value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", value.Kind ?? "auto");
        if (value.Path is not null)
        {
            writer.WriteString("path", value.Path);
        }

        if (value.Args is not null)
        {
            writer.WritePropertyName("args");
            writer.WriteStartArray();
            foreach (var arg in value.Args)
            {
                writer.WriteStringValue(arg);
            }

            writer.WriteEndArray();
        }

        writer.WriteNumber("timeoutMs", value.TimeoutMs);
        writer.WriteEndObject();
    }
}

/// <summary>Accepts either a single string or an array of strings (MCP command forms).</summary>
public sealed class StringOrListJsonConverter : JsonConverter<List<string>>
{
    public override List<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return [reader.GetString() ?? ""];
        }

        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var list = new List<string>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.String)
                {
                    list.Add(reader.GetString() ?? "");
                }
            }

            return list;
        }

        reader.Skip();
        return null;
    }

    public override void Write(Utf8JsonWriter writer, List<string> value, JsonSerializerOptions options)
    {
        writer.WriteStartArray();
        foreach (var item in value)
        {
            writer.WriteStringValue(item);
        }

        writer.WriteEndArray();
    }
}

/// <summary>Effective provider after merging config.jsonc with read-only omp compat input.</summary>
public sealed record ResolvedProvider(
    string Name,
    string Api,
    string? BaseUrl,
    string? Auth,
    string? ApiKeyEnv,
    string? ApiKey,
    string? PromptCacheSessionHeader,
    IReadOnlyDictionary<string, string>? Headers);

/// <summary>Effective model entry.</summary>
public sealed record ResolvedModel(
    string Id,
    string Provider,
    string Api,
    string Name,
    long ContextWindow,
    long MaxOutput,
    bool Vision,
    bool Reasoning,
    IReadOnlyList<string> ThinkingEfforts);

public sealed class ModelCatalog
{
    public IReadOnlyList<ResolvedModel> Models { get; init; } = [];
    public IReadOnlyDictionary<string, ResolvedProvider> Providers { get; init; } =
        new Dictionary<string, ResolvedProvider>(StringComparer.OrdinalIgnoreCase);
    public string? DefaultModelId { get; init; }

    public ResolvedModel? Find(string? idOrSuffix)
    {
        if (string.IsNullOrWhiteSpace(idOrSuffix))
        {
            return null;
        }

        var exact = Models.FirstOrDefault(m => m.Id.Equals(idOrSuffix, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
        {
            return exact;
        }

        return Models.FirstOrDefault(m => m.Id.EndsWith("/" + idOrSuffix, StringComparison.OrdinalIgnoreCase));
    }

    public ResolvedProvider? ProviderFor(ResolvedModel model) =>
        Providers.TryGetValue(model.Provider, out var p) ? p : null;
}

/// <summary>Resolved shell invocation: full argv = PrefixArgs + [command].</summary>
public sealed record ShellPlan(
    string Kind,
    string FileName,
    IReadOnlyList<string> PrefixArgs,
    int TimeoutMs,
    IReadOnlyDictionary<string, string>? Environment = null);

public sealed record ConfigLoadOptions(
    string? Cwd = null,
    string? OverlayPath = null,
    string? OmpAgentDir = null,
    IReadOnlyDictionary<string, string>? Env = null,
    string? ManagedPath = null);

public sealed record ConfigSource(string Layer, string Path);

public sealed record ConfigLoadResult(
    WaitConfig Config,
    ModelCatalog Catalog,
    PermissionEngine Permissions,
    IReadOnlyList<ConfigSource> Sources,
    IReadOnlyList<string> Warnings);
