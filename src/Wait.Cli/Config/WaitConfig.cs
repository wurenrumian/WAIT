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
    /// <summary>OpenCode v2 hard-deny policies: ordered binary statements evaluated after permissions and saved approvals.</summary>
    public List<PolicyRuleConfig>? Policies { get; set; }
    public McpConfig? Mcp { get; set; }
    public CompactionConfig? Compaction { get; set; }
    public List<string>? Instructions { get; set; }
    /// <summary>Effective skill roots (OpenCode <c>skills.paths</c> or the legacy array form).</summary>
    public List<string>? Skills { get; set; }
    /// <summary>OpenCode <c>skills</c> object options: disable/enabled/per-skill overrides.</summary>
    public SkillsOptionsConfig? SkillsOptions { get; set; }
    /// <summary>Legacy custom command directories (wait array form).</summary>
    public List<string>? Commands { get; set; }
    /// <summary>OpenCode custom command map: <c>command.&lt;name&gt;.template</c>.</summary>
    public Dictionary<string, CommandConfig>? Command { get; set; }
    [JsonConverter(typeof(ShellConfigJsonConverter))] public ShellConfig? Shell { get; set; }
    [JsonPropertyName("tool_output")] public ToolOutputConfig? ToolOutput { get; set; }
    public ImagesConfig? Images { get; set; }
    public CodeModeConfig? CodeMode { get; set; }
    public Dictionary<string, ProviderConfig>? Providers { get; set; }
    public Dictionary<string, ModelConfig>? Models { get; set; }
    public WebSearchConfig? Websearch { get; set; }
    public SessionsConfig? Sessions { get; set; }
    /// <summary>wait extension: context-maintenance tuning (<c>context.reduction.*</c>).</summary>
    public ContextConfig? Context { get; set; }
    /// <summary>wait extension: runtime bounds (<c>runtime.*</c>).</summary>
    public RuntimeConfig? Runtime { get; set; }
    /// <summary>wait extension: provider retry policy (<c>retry.*</c>).</summary>
    public RetryConfig? Retry { get; set; }

    /// <summary>Agents that are not hidden or disabled (available for selection / listing).</summary>
    public IReadOnlyDictionary<string, AgentConfig> AvailableAgents()
    {
        var available = new Dictionary<string, AgentConfig>(StringComparer.OrdinalIgnoreCase);
        if (Agents is null)
        {
            return available;
        }

        foreach (var (name, agent) in Agents)
        {
            if (agent is not null && agent.IsAvailable)
            {
                available[name] = agent;
            }
        }

        return available;
    }
}

public sealed class AgentConfig
{
    public string? Description { get; set; }
    /// <summary>primary | subagent | all (OpenCode).</summary>
    public string? Mode { get; set; }
    public string? Model { get; set; }
    /// <summary>Agent prompt (OpenCode <c>prompt</c>, wait legacy <c>system</c>).</summary>
    public string? System { get; set; }
    public List<PermissionRuleConfig>? Permissions { get; set; }
    /// <summary>Legacy wait tool allow-list (array form).</summary>
    public List<string>? Tools { get; set; }
    /// <summary>OpenCode tool switches (map form: tool name → enabled).</summary>
    public Dictionary<string, bool>? ToolSwitches { get; set; }
    public double? Temperature { get; set; }
    /// <summary>Hidden agents are omitted from the available agent list.</summary>
    public bool? Hidden { get; set; }
    /// <summary>Default model variant name for this agent; selects the matching enabled variant as the initial session model.</summary>
    public string? Variant { get; set; }
    /// <summary>Disabled agents are omitted from the available agent list.</summary>
    public bool? Disable { get; set; }

    [JsonIgnore]
    public bool IsAvailable => Disable != true && Hidden != true;
}

public sealed class PermissionRuleConfig
{
    public string Action { get; set; } = "";
    public string Resource { get; set; } = "";
    public string Effect { get; set; } = "ask";

    public PermissionRule ToRule()
    {
        var effect = (Effect ?? string.Empty).Trim().ToLowerInvariant() switch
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

public sealed class PolicyRuleConfig
{
    public string Action { get; set; } = "";
    public string Resource { get; set; } = "";
    public string Effect { get; set; } = "";

    public PolicyRule ToRule()
    {
        var effect = (Effect ?? string.Empty).Trim().Equals("allow", StringComparison.OrdinalIgnoreCase)
            ? PolicyEffect.Allow
            : PolicyEffect.Deny;
        return new PolicyRule(Action, Resource, effect);
    }

    public static PolicyRuleConfig FromRule(PolicyRule rule) => new()
    {
        Action = rule.Action,
        Resource = rule.Resource,
        Effect = rule.Effect.ToString().ToLowerInvariant(),
    };
}

public sealed class McpTimeoutConfig
{
    /// <summary>Connection/startup timeout in milliseconds (default 30000).</summary>
    public int? Startup { get; set; }

    /// <summary>Catalog (tools/list) timeout in milliseconds; falls back to the execution timeout when unset.</summary>
    public int? Catalog { get; set; }

    /// <summary>Tool call execution timeout in milliseconds (default 30000).</summary>
    public int? Execution { get; set; }
}

/// <summary>Accepts either the legacy integer timeout (maps startup + execution) or an object.</summary>
public sealed class McpTimeoutJsonConverter : JsonConverter<McpTimeoutConfig>
{
    public override McpTimeoutConfig Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var ms))
        {
            return new McpTimeoutConfig { Startup = ms, Execution = ms };
        }

        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var config = new McpTimeoutConfig();
            while (reader.Read())
            {
                if (reader.TokenType == JsonTokenType.EndObject)
                {
                    return config;
                }

                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                var name = reader.GetString() ?? string.Empty;
                reader.Read();
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var value))
                {
                    if (name.Equals("startup", StringComparison.OrdinalIgnoreCase))
                    {
                        config.Startup = value;
                    }
                    else if (name.Equals("catalog", StringComparison.OrdinalIgnoreCase))
                    {
                        config.Catalog = value;
                    }
                    else if (name.Equals("execution", StringComparison.OrdinalIgnoreCase))
                    {
                        config.Execution = value;
                    }
                }
                else
                {
                    reader.Skip();
                }
            }

            return config;
        }

        reader.Skip();
        return new McpTimeoutConfig();
    }

    public override void Write(Utf8JsonWriter writer, McpTimeoutConfig value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        if (value.Startup.HasValue)
        {
            writer.WriteNumber("startup", value.Startup.Value);
        }

        if (value.Catalog.HasValue)
        {
            writer.WriteNumber("catalog", value.Catalog.Value);
        }

        if (value.Execution.HasValue)
        {
            writer.WriteNumber("execution", value.Execution.Value);
        }

        writer.WriteEndObject();
    }
}

public sealed class McpConfig
{
    /// <summary>Top-level MCP timeouts; legacy integer form maps startup + execution.</summary>
    [JsonConverter(typeof(McpTimeoutJsonConverter))]
    public McpTimeoutConfig Timeout { get; set; } = new() { Startup = 30000, Execution = 30000 };

    /// <summary>wait extension: idle threshold (ms) before an idle stdio MCP server process is reaped (0 = disabled; HTTP servers are never reaped).</summary>
    public int IdleTimeoutMs { get; set; } = 300_000;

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
    public string? Cwd { get; set; }

    /// <summary>OpenCode v2: disabled servers are not loaded.</summary>
    public bool? Disabled { get; set; }

    /// <summary>Per-server timeouts (startup = connect/initialize, catalog = tools/list, execution = tools/call).</summary>
    [JsonConverter(typeof(McpTimeoutJsonConverter))]
    public McpTimeoutConfig? Timeout { get; set; }

    /// <summary>Deprecated alias for <see cref="Disabled"/> (inverted).</summary>
    public bool? Enabled { get; set; }

    /// <summary>Deprecated flat timeout alias (maps startup + execution).</summary>
    public int? TimeoutMs { get; set; }

    public bool IsDisabled => Disabled ?? (Enabled == false);

    public int ResolveStartupTimeout(int fallback) =>
        Timeout?.Startup is > 0 ? Timeout.Startup.Value : TimeoutMs is > 0 ? TimeoutMs.Value : fallback;

    public int ResolveExecutionTimeout(int fallback) =>
        Timeout?.Execution is > 0 ? Timeout.Execution.Value : TimeoutMs is > 0 ? TimeoutMs.Value : fallback;

    public int ResolveCatalogTimeout(int fallback) =>
        Timeout?.Catalog is > 0 ? Timeout.Catalog.Value : ResolveExecutionTimeout(fallback);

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

    /// <summary>wait extension: floor for agent-initiated <c>compact</c> as a fraction of the auto-compact trigger (0..1, default 0.5; 0 = never skip).</summary>
    public double AgentCompactMinRatio { get; set; } = 0.5;

    /// <summary>wait extension: steps to skip automatic compaction after one was attempted (default 3; 0 = no cooldown).</summary>
    public int CooldownSteps { get; set; } = 3;

    /// <summary>wait extension: cold-resume shake (default 200k tokens after 300s or on a cold model switch).</summary>
    public CompactionIdleConfig? Idle { get; set; } = new();

    /// <summary>wait extension: cap on summary output tokens (default 16384).</summary>
    public int SummaryMaxTokens { get; set; } = 16384;

    [JsonIgnore]
    public long IdleThresholdTokens => Idle?.ThresholdTokens ?? CompactionIdleConfig.DefaultThresholdTokens;

    [JsonIgnore]
    public int IdleAfterSeconds => Idle?.AfterSeconds ?? CompactionIdleConfig.DefaultAfterSeconds;

    /// <summary>Auto-compact trigger: <c>min(maxTokens, window - max(reserveMinTokens, window * reservePercent / 100))</c>.</summary>
    public long TriggerTokens(long contextWindow) =>
        Math.Min(MaxTokens, contextWindow - Math.Max(ReserveMinTokens, (long)(contextWindow * ReservePercent / 100.0)));
}

public sealed class CompactionIdleConfig
{
    public const long DefaultThresholdTokens = 200_000;
    public const int DefaultAfterSeconds = 300;

    /// <summary>Minimum context for cold-resume shake (0 = disabled).</summary>
    public long ThresholdTokens { get; set; } = DefaultThresholdTokens;

    /// <summary>Seconds since a request to the target model before treating it as cold (0 = disabled).</summary>
    public int AfterSeconds { get; set; } = DefaultAfterSeconds;
}

/// <summary>wait extension: context-maintenance tuning (<c>context.reduction.*</c>).</summary>
public sealed class ContextConfig
{
    public ReductionConfig? Reduction { get; set; } = new();
}

public sealed class ReductionConfig
{
    public const long DefaultProtectRecentTokens = 40000;

    /// <summary>Most recent tokens automatic reductions must never touch.</summary>
    public long ProtectRecentTokens { get; set; } = DefaultProtectRecentTokens;
}

/// <summary>wait extension: runtime bounds (<c>runtime.*</c>).</summary>
public sealed class RuntimeConfig
{
    /// <summary>0 = unlimited; a positive value caps model↔tool loop steps in one turn.</summary>
    public const int DefaultMaxToolSteps = 0;
    public const int DefaultMaxRequestImages = 8;
    public const int DefaultIncompleteRecoveries = 3;
    public const int DefaultShutdownTimeoutMs = 3000;

    /// <summary>Maximum model↔tool loop steps in one turn.</summary>
    public int MaxToolSteps { get; set; } = DefaultMaxToolSteps;

    /// <summary>Maximum images attached to one model request; images beyond it are evicted.</summary>
    public int MaxRequestImages { get; set; } = DefaultMaxRequestImages;

    /// <summary>Compaction retries after an empty/incomplete model response.</summary>
    public int IncompleteRecoveries { get; set; } = DefaultIncompleteRecoveries;

    /// <summary>Graceful shutdown budget in milliseconds (100..60000).</summary>
    public int ShutdownTimeoutMs { get; set; } = DefaultShutdownTimeoutMs;

    /// <summary>wait extension: foreground tool progress display (throttled coalesced updates).</summary>
    public ToolProgressConfig ToolProgress { get; set; } = new();

    /// <summary>wait extension: read-only subagent dispatch (<c>task</c> tool); disabled by default.</summary>
    public SubagentsConfig? Subagents { get; set; }
}

/// <summary>wait extension: foreground tool progress options (<c>runtime.toolProgress.*</c>).</summary>
public sealed class ToolProgressConfig
{
    public const int DefaultPreviewMaxBytes = 4096;
    public const int MaxPreviewMaxBytes = 4096;

    /// <summary>Emit a redacted tail preview of shell output; off by default.</summary>
    public bool Preview { get; set; }

    /// <summary>Upper bound in bytes for the redacted tail preview (0..4096).</summary>
    public int PreviewMaxBytes { get; set; } = DefaultPreviewMaxBytes;
}

/// <summary>wait extension: read-only subagent limits (<c>runtime.subagents.*</c>).</summary>
public sealed class SubagentsConfig
{
    public const int DefaultMaxConcurrent = 2;
    public const int DefaultMaxRunsPerTurn = 4;
    public const int DefaultMaxStepsPerRun = 12;
    public const int DefaultTimeoutMs = 180_000;

    /// <summary>Explicit opt-in; when false (default) the task tool is not registered.</summary>
    public bool Enabled { get; set; }

    /// <summary>Authorized subagent role names (must also have agent mode subagent/all).</summary>
    public List<string>? AllowedAgents { get; set; }

    /// <summary>Concurrent subagent runs per root session.</summary>
    public int MaxConcurrent { get; set; } = DefaultMaxConcurrent;

    /// <summary>Maximum subagent runs accepted per root turn (queued/cancelled runs count).</summary>
    public int MaxRunsPerTurn { get; set; } = DefaultMaxRunsPerTurn;

    /// <summary>Maximum model steps per subagent run.</summary>
    public int MaxStepsPerRun { get; set; } = DefaultMaxStepsPerRun;

    /// <summary>Total wall-clock budget per run in milliseconds, including queue wait and tools.</summary>
    public int TimeoutMs { get; set; } = DefaultTimeoutMs;
}

/// <summary>wait extension: provider retry policy (<c>retry.*</c>).</summary>
public sealed class RetryConfig
{
    public const int DefaultAttempts = 3;
    public const int DefaultMaxDelayMs = 30_000;

    /// <summary>Maximum provider attempts per request (1..10).</summary>
    public int Attempts { get; set; } = DefaultAttempts;

    /// <summary>Cap on retry delay in milliseconds, including Retry-After.</summary>
    public int MaxDelayMs { get; set; } = DefaultMaxDelayMs;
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
    /// <summary>OpenCode v2 max_lines: outputs with more lines are truncated/spilled (default 2000).</summary>
    public int MaxLines { get; set; } = 2000;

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
}

public sealed class CodeModeConfig
{
    /// <summary>
    /// true = always register <c>mcp_search</c>/<c>code_execute</c>; false = never (MCP tools stay direct);
    /// null/omitted = auto: register them only when oversized MCP servers are deferred to code-mode.
    /// </summary>
    public bool? Enabled { get; set; }
    public string Engine { get; set; } = "jint";
    public string Targets { get; set; } = "mcp";
    public int TimeoutMs { get; set; } = 30000;
    public int MemoryLimitMb { get; set; } = 64;
    public int MaxOutputTokens { get; set; } = 4000;

    public const int DefaultMaxDirectToolsPerServer = 12;
    public const int DefaultMaxDirectSchemaTokens = 8000;

    /// <summary>Servers with more tools than this are exposed only through code-mode (0 = no limit).</summary>
    public int MaxDirectToolsPerServer { get; set; } = DefaultMaxDirectToolsPerServer;

    /// <summary>Budget of estimated tokens for top-level MCP tool specs; servers past it are deferred (0 = no limit).</summary>
    public int MaxDirectSchemaTokens { get; set; } = DefaultMaxDirectSchemaTokens;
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

    /// <summary>OpenCode provider package name (parsed and exposed on ResolvedProvider; not used for routing).</summary>
    public string? Npm { get; set; }

    /// <summary>OpenCode provider display name.</summary>
    public string? Name { get; set; }

    /// <summary>Provider request timeout in milliseconds (OpenCode <c>options.timeout</c>).</summary>
    public long? TimeoutMs { get; set; }

    /// <summary>Raw OpenCode <c>options</c> object (ConfigLoader flattens it into the fields above).</summary>
    public ProviderOptionsConfig? Options { get; set; }
}

public sealed class ProviderOptionsConfig
{
    public string? ApiKey { get; set; }
    [JsonPropertyName("baseURL")] public string? BaseUrl { get; set; }
    public Dictionary<string, string>? Headers { get; set; }
    public long? Timeout { get; set; }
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
    public bool? Reasoning { get; set; }
    public bool? ToolCall { get; set; }
    public ThinkingConfig? Thinking { get; set; }

    /// <summary>OpenCode <c>limit: { context, output }</c> (normalized into ContextWindow/MaxOutput by ConfigLoader).</summary>
    public ModelLimitConfig? Limit { get; set; }

    /// <summary>OpenCode alias for output tokens (normalized into MaxOutput by ConfigLoader).</summary>
    public long? MaxTokens { get; set; }

    /// <summary>OpenCode model variants (e.g. low/high effort presets).</summary>
    public Dictionary<string, ModelVariantConfig>? Variants { get; set; }

    /// <summary>OpenCode model options (provider-specific request options; parsed and exposed only).</summary>
    public Dictionary<string, JsonElement>? Options { get; set; }

    /// <summary>OpenCode provider compatibility hints (parsed and exposed only; protocol behavior unchanged).</summary>
    public ModelCompatibilityConfig? Compatibility { get; set; }
}

public sealed class ModelLimitConfig
{
    public long? Context { get; set; }
    public long? Output { get; set; }
}

public sealed class ModelVariantConfig
{
    public string? Effort { get; set; }
    public string? ReasoningEffort { get; set; }
    public string? Verbosity { get; set; }
    public string? TextVerbosity { get; set; }
    public long? ThinkingBudget { get; set; }
    public bool? Disabled { get; set; }
}

public sealed class ModelCompatibilityConfig
{
    public bool? SupportsStore { get; set; }
    public bool? SupportsDeveloperRole { get; set; }
    public bool? SupportsReasoningEffort { get; set; }
    public bool? SupportsUsageInStreaming { get; set; }
    public bool? SupportsStrictTools { get; set; }
    public bool? SupportsToolChoice { get; set; }
    public bool? SupportsTools { get; set; }
    public bool? SupportsSystemMessage { get; set; }
    public bool? RequiresToolsAfterSystem { get; set; }
    public bool? RequiresAssistantAfterToolResult { get; set; }
    public bool? RequiresReasoningContentOnAssistantMessages { get; set; }
    public string? MaxTokensField { get; set; }
    public string? ThinkingFormat { get; set; }
}

public sealed class CommandConfig
{
    public string Template { get; set; } = "";
    public string? Description { get; set; }
    public string? Agent { get; set; }
    public string? Model { get; set; }
    public bool? Subtask { get; set; }
}

public sealed class SkillsOptionsConfig
{
    /// <summary>OpenCode <c>skills.disable</c>: when true no skills are discovered.</summary>
    public bool? Disable { get; set; }

    /// <summary>Optional allow-list of skill names (empty/absent = all discovered skills).</summary>
    public List<string>? Enabled { get; set; }

    /// <summary>Original configured skill paths preserved when <see cref="Disable"/> empties the effective list.</summary>
    public List<string>? Paths { get; set; }

    /// <summary>Per-skill overrides (<c>skills.&lt;name&gt;</c> map entries or top-level <c>skill.&lt;name&gt;</c>).</summary>
    public Dictionary<string, SkillEntryConfig>? Entries { get; set; }
}

public sealed class SkillEntryConfig
{
    public bool? Disable { get; set; }
    public bool? Enabled { get; set; }

    [JsonIgnore]
    public bool IsDisabled => Disable == true || Enabled == false;
}

public sealed class ThinkingConfig
{
    public string? Mode { get; set; }
    public List<string>? Efforts { get; set; }
}

public sealed class WebSearchConfig
{
    /// <summary>When false, the websearch tool is not registered (webfetch stays available).</summary>
    public bool? Enabled { get; set; }

    /// <summary>Search provider: duckduckgo (default, no key), exa, or tavily.</summary>
    public string? Provider { get; set; }

    /// <summary>API key for exa/tavily (supports {env:VAR} interpolation).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Optional endpoint override for the active provider.</summary>
    public string? Endpoint { get; set; }

    /// <summary>Default number of results (1-10, default 5).</summary>
    public int? MaxResults { get; set; }

    /// <summary>Request timeout in milliseconds (default 20000).</summary>
    public int? TimeoutMs { get; set; }
}

/// <summary>Session retention/prune policy (top-level <c>sessions</c>). Zero disables a limit.</summary>
public sealed class SessionsConfig
{
    /// <summary>Soft-delete sessions older than N days (0 = disabled).</summary>
    public int RetentionDays { get; set; }

    /// <summary>Keep at most N newest sessions per cwd directory (0 = disabled).</summary>
    public int MaxPerDirectory { get; set; }

    /// <summary>Soft-delete oldest sessions until total session bytes fit N MB (0 = disabled).</summary>
    public long MaxTotalMB { get; set; }

    /// <summary>Permanently delete .trash entries older than N days (minimum 1, default 7).</summary>
    public int TrashRetentionDays { get; set; } = 7;

    /// <summary>Run prune once before entering ACP when any limit is enabled.</summary>
    public bool PruneOnStart { get; set; }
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
            if (TryGetPropertyIgnoreCase(root, "kind", out var kind) && kind.ValueKind == JsonValueKind.String)
            {
                cfg.Kind = kind.GetString();
            }

            if (TryGetPropertyIgnoreCase(root, "path", out var path) && path.ValueKind == JsonValueKind.String)
            {
                cfg.Path = path.GetString();
            }

            if (TryGetPropertyIgnoreCase(root, "args", out var args) && args.ValueKind == JsonValueKind.Array)
            {
                cfg.Args = args.EnumerateArray().Where(a => a.ValueKind == JsonValueKind.String).Select(a => a.GetString()!).ToList();
            }

            if (TryGetPropertyIgnoreCase(root, "timeoutMs", out var timeout) && timeout.TryGetInt32(out var ms))
            {
                cfg.TimeoutMs = ms;
            }

            return cfg;
        }

        // Tolerate null/garbage: defaults.
        reader.Skip();
        return new ShellConfig();
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in obj.EnumerateObject())
        {
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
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
                else if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray)
                {
                    reader.Skip();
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
    IReadOnlyDictionary<string, string>? Headers,
    string? Npm = null,
    string? DisplayName = null,
    long? TimeoutMs = null,
    int? RetryAttempts = null,
    int? RetryMaxDelayMs = null);

/// <summary>Effective model entry.</summary>
public sealed record ResolvedModel(
    string Id,
    string Provider,
    string Api,
    string Name,
    long ContextWindow,
    long MaxOutput,
    bool? Vision,
    bool Reasoning,
    IReadOnlyList<string> ThinkingEfforts,
    bool ToolCall = true,
    IReadOnlyDictionary<string, ModelVariantConfig>? Variants = null,
    ModelCompatibilityConfig? Compatibility = null,
    IReadOnlyDictionary<string, JsonElement>? Options = null);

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
    string? ManagedPath = null,
    bool UntrustedProject = false,
    OmpCompatSnapshot? PreloadedCompat = null);

public sealed record ConfigSource(string Layer, string Path);

public sealed record ConfigLoadResult(
    WaitConfig Config,
    ModelCatalog Catalog,
    PermissionEngine Permissions,
    IReadOnlyList<ConfigSource> Sources,
    IReadOnlyList<string> Warnings,
    OmpCompatSnapshot Compat);
