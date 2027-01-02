using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wait.Cli.Config;
using Wait.Cli.Session;

namespace Wait.Cli.Cli;

public sealed class ConfigDumpDto
{
    public IReadOnlyList<ConfigSource> Sources { get; init; } = [];
    public IReadOnlyList<string> Warnings { get; init; } = [];
    public WaitConfig Config { get; init; } = new();
    public CatalogDumpDto Catalog { get; init; } = new();
}

public sealed class CatalogDumpDto
{
    public string? DefaultModelId { get; init; }
    public IReadOnlyList<ResolvedModel> Models { get; init; } = [];
    public IReadOnlyList<ResolvedProvider> Providers { get; init; } = [];
}

public sealed class MemoryInfoDto
{
    [JsonPropertyName("pid")] public int Pid { get; init; }
    [JsonPropertyName("working_set_mb")] public double WorkingSetMb { get; init; }
    [JsonPropertyName("private_bytes_mb")] public double PrivateBytesMb { get; init; }
    [JsonPropertyName("managed_heap_mb")] public double ManagedHeapMb { get; init; }
    [JsonPropertyName("gc_committed_mb")] public double GcCommittedMb { get; init; }
    [JsonPropertyName("gc_gen0")] public int GcGen0 { get; init; }
    [JsonPropertyName("gc_gen1")] public int GcGen1 { get; init; }
    [JsonPropertyName("gc_gen2")] public int GcGen2 { get; init; }
}

public sealed class BenchImageMetricDto
{
    public int Index { get; init; }
    public int Width { get; init; }
    public int Height { get; init; }
    public int Bytes { get; init; }
}

public sealed class BenchMetricsDto
{
    public static readonly BenchMetricsDto Empty = new();

    public long? Messages { get; init; }
    public long? EstimatedTokens { get; init; }
    public long? RawEstimatedTokens { get; init; }
    public int? OverflowFiles { get; init; }
    public int? Reductions { get; init; }
    public long? TargetTokens { get; init; }
    public int? SourceWidth { get; init; }
    public int? SourceHeight { get; init; }
    public List<BenchImageMetricDto>? Images { get; init; }
    public long? TotalOutputBytes { get; init; }
    public long? Statements { get; init; }
    public int? CodeCalls { get; init; }

    [JsonConverter(typeof(Fixed2NullableDoubleConverter))]
    public double? BaselineWorkingSetMb { get; init; }
}

public sealed class BenchReportDto
{
    public string Scenario { get; init; } = "";
    public string Status { get; init; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Reason { get; init; }

    [JsonConverter(typeof(Fixed2DoubleConverter))]
    public double WorkingSetMb { get; init; }

    [JsonConverter(typeof(Fixed2DoubleConverter))]
    public double PeakWorkingSetMb { get; init; }

    [JsonConverter(typeof(Fixed2DoubleConverter))]
    public double PrivateMb { get; init; }

    [JsonConverter(typeof(Fixed2DoubleConverter))]
    public double ManagedHeapMb { get; init; }

    [JsonConverter(typeof(Fixed2DoubleConverter))]
    public double GcCommittedMb { get; init; }

    public long DurationMs { get; init; }
    public BenchMetricsDto Metrics { get; init; } = BenchMetricsDto.Empty;
    public int BudgetMb { get; init; }
    public bool Pass { get; init; }
}

/// <summary>Writes doubles with exactly two decimal places (invariant culture), preserving CLI JSON text.</summary>
public sealed class Fixed2DoubleConverter : JsonConverter<double>
{
    public override double Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.GetDouble();

    public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) =>
        writer.WriteRawValue(value.ToString("F2", CultureInfo.InvariantCulture), skipInputValidation: true);
}

/// <summary>Nullable companion for <see cref="Fixed2DoubleConverter"/>.</summary>
public sealed class Fixed2NullableDoubleConverter : JsonConverter<double?>
{
    public override double? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.Null ? null : reader.GetDouble();

    public override void Write(Utf8JsonWriter writer, double? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteRawValue(value.Value.ToString("F2", CultureInfo.InvariantCulture), skipInputValidation: true);
    }
}

/// <summary>Source-generated JSON metadata for config/memory/bench CLI output (NativeAOT-safe).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ConfigDumpDto))]
[JsonSerializable(typeof(CatalogDumpDto))]
[JsonSerializable(typeof(WaitConfig))]
[JsonSerializable(typeof(MemoryInfoDto))]
[JsonSerializable(typeof(BenchReportDto))]
[JsonSerializable(typeof(BenchMetricsDto))]
[JsonSerializable(typeof(BenchImageMetricDto))]
public sealed partial class CliJsonContext : JsonSerializerContext
{
    private static JsonSerializerOptions CreateOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    /// <summary>Compact output context.</summary>
    public static readonly CliJsonContext Compact = new(CreateOptions());
}

/// <summary>Source-generated JSON metadata for w8 session CLI output (NativeAOT-safe, zero reflection).</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = true)]
[JsonSerializable(typeof(SessionListReportDto))]
[JsonSerializable(typeof(SessionShowData))]
[JsonSerializable(typeof(ToolCallStats))]
[JsonSerializable(typeof(SessionExportData))]
[JsonSerializable(typeof(SessionCheckReportDto))]
[JsonSerializable(typeof(SessionSearchReportDto))]
[JsonSerializable(typeof(SessionPruneReportDto))]
[JsonSerializable(typeof(SessionHeader))]
[JsonSerializable(typeof(SessionLogEntry))]
public sealed partial class SessionCliJsonContext : JsonSerializerContext
{
}
