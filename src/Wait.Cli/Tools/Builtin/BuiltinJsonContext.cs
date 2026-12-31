using System.Text.Json.Serialization;

namespace Wait.Cli.Tools.Builtin;

/// <summary>Structured ACP rawOutput payload for the shell tool.</summary>
public sealed record ShellRawOutput(
    string Stdout,
    string Stderr,
    int ExitCode);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(ShellRawOutput))]
public sealed partial class BuiltinJsonContext : JsonSerializerContext
{
}
