using System.Text.Json;
using System.Text.Json.Serialization;
using Wait.Cli.Session;

namespace Wait.Cli.Config;

/// <summary>
/// Source-generated JSON metadata for config loading, dumping and CLI JSON output.
/// Zero reflection: every serialized/deserialized type is registered below.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(WaitConfig))]
[JsonSerializable(typeof(AgentConfig))]
[JsonSerializable(typeof(PermissionRuleConfig))]
[JsonSerializable(typeof(PolicyRuleConfig))]
[JsonSerializable(typeof(McpConfig))]
[JsonSerializable(typeof(McpTimeoutConfig))]
[JsonSerializable(typeof(McpServerConfig))]
[JsonSerializable(typeof(CompactionConfig))]
[JsonSerializable(typeof(CompactionIdleConfig))]
[JsonSerializable(typeof(ContextConfig))]
[JsonSerializable(typeof(ReductionConfig))]
[JsonSerializable(typeof(RuntimeConfig))]
[JsonSerializable(typeof(RetryConfig))]
[JsonSerializable(typeof(ShellConfig))]
[JsonSerializable(typeof(ToolOutputConfig))]
[JsonSerializable(typeof(ImagesConfig))]
[JsonSerializable(typeof(CodeModeConfig))]
[JsonSerializable(typeof(ProviderConfig))]
[JsonSerializable(typeof(ProviderOptionsConfig))]
[JsonSerializable(typeof(ModelConfig))]
[JsonSerializable(typeof(ModelLimitConfig))]
[JsonSerializable(typeof(ModelVariantConfig))]
[JsonSerializable(typeof(ModelCompatibilityConfig))]
[JsonSerializable(typeof(CommandConfig))]
[JsonSerializable(typeof(SkillsOptionsConfig))]
[JsonSerializable(typeof(SkillEntryConfig))]
[JsonSerializable(typeof(ThinkingConfig))]
[JsonSerializable(typeof(WebSearchConfig))]
[JsonSerializable(typeof(ModelCatalog))]
[JsonSerializable(typeof(ResolvedProvider))]
[JsonSerializable(typeof(ResolvedModel))]
[JsonSerializable(typeof(ConfigSource))]
[JsonSerializable(typeof(ConfigLoadResult))]
[JsonSerializable(typeof(ConfigLoadOptions))]
[JsonSerializable(typeof(SessionsConfig))]
[JsonSerializable(typeof(OmpMcpFile))]
[JsonSerializable(typeof(OmpMcpEntry))]
[JsonSerializable(typeof(PermissionRule))]
[JsonSerializable(typeof(PolicyRule))]
[JsonSerializable(typeof(AlwaysAllowEntry))]
[JsonSerializable(typeof(AlwaysAllowFile))]
[JsonSerializable(typeof(ShellPlan))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, bool>))]
[JsonSerializable(typeof(Dictionary<string, JsonElement>))]
[JsonSerializable(typeof(Dictionary<string, ModelVariantConfig>))]
[JsonSerializable(typeof(Dictionary<string, CommandConfig>))]
[JsonSerializable(typeof(Dictionary<string, SkillEntryConfig>))]
public sealed partial class WaitJsonContext : JsonSerializerContext
{
    private static JsonSerializerOptions CreateOptions(bool indented) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = indented,
    };

    /// <summary>Compact output / config parsing context.</summary>
    public static readonly WaitJsonContext Compact = new(CreateOptions(indented: false));

    /// <summary>Indented output context (human-readable dumps).</summary>
    public static readonly WaitJsonContext Indented = new(CreateOptions(indented: true));
}
