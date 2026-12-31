using System.Text.Json.Serialization;

namespace Wait.Cli.Transport;

/// <summary>One diagnostic trace line written by <see cref="TraceLogger"/>.</summary>
public sealed record TraceRecord(
    string Timestamp,
    string Direction,
    string Message);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(TraceRecord))]
public sealed partial class TransportJsonContext : JsonSerializerContext
{
}
