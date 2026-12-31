using System.Text.Json.Serialization;

namespace Wait.Cli.Session;

/// <summary>
/// NativeAOT-safe JSON metadata for v2 session JSONL records (header + entry per line) and
/// legacy v1 records used only when reading old sessions.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(SessionHeader))]
[JsonSerializable(typeof(SessionLogEntry))]
[JsonSerializable(typeof(SessionToolStartArgs))]
[JsonSerializable(typeof(LegacySessionLogEntry))]
public sealed partial class SessionJsonContext : JsonSerializerContext
{
}
