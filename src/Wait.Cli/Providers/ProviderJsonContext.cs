using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wait.Cli.Providers;

/// <summary>
/// Source-generated JSON context for provider error payloads (trim/AOT safe, no reflection).
/// </summary>
internal sealed class ProviderErrorEnvelope
{
    [JsonPropertyName("error")]
    public ProviderErrorDetail? Error { get; set; }

    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("code")]
    public JsonElement? Code { get; set; }
}

internal sealed class ProviderErrorDetail
{
    [JsonPropertyName("message")]
    public string? Message { get; set; }

    [JsonPropertyName("type")]
    public string? Type { get; set; }

    [JsonPropertyName("code")]
    public JsonElement? Code { get; set; }

    [JsonPropertyName("status")]
    public string? Status { get; set; }
}

[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ProviderErrorEnvelope))]
internal sealed partial class ProviderJsonContext : JsonSerializerContext
{
}
