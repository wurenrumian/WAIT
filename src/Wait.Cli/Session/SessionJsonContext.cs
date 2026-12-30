using System.Text.Json.Serialization;

namespace Wait.Cli.Session;

/// <summary>
/// NativeAOT-safe JSON metadata for session JSONL records (one <see cref="SessionLogEntry"/> per line).
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(SessionLogEntry))]
public sealed partial class SessionJsonContext : JsonSerializerContext
{
}
