using Wait.Cli.Config;

namespace Wait.Cli.Providers;

public enum ChatRole
{
    System,
    User,
    Assistant,
    Tool,
}

public abstract record ContentPart;

public sealed record TextPart(string Text) : ContentPart;

/// <summary>
/// Thinking/reasoning content. Signature is Anthropic's thinking signature; EncryptedData is the
/// opaque JSON item to echo back on OpenAI Responses (encrypted reasoning).
/// </summary>
public sealed record ThinkingPart(string Text, string? Signature = null, string? EncryptedData = null) : ContentPart;

public sealed record ImagePart(string MimeType, byte[] Data, string? Ref = null) : ContentPart;

public sealed record ToolUsePart(string CallId, string Name, string ArgumentsJson) : ContentPart;

public sealed record ToolResultPart(string CallId, string Content, bool IsError = false, IReadOnlyList<ImagePart>? Images = null) : ContentPart;

public sealed record ChatMessage(string Id, ChatRole Role, IReadOnlyList<ContentPart> Parts)
{
    public string PlainText()
    {
        var texts = new List<string>();
        foreach (var part in Parts)
        {
            if (part is TextPart t)
            {
                texts.Add(t.Text);
            }
        }

        return string.Join("\n", texts);
    }

    public IEnumerable<ToolUsePart> ToolUses() => Parts.OfType<ToolUsePart>();

    public IEnumerable<ToolResultPart> ToolResults() => Parts.OfType<ToolResultPart>();
}

public sealed record ToolSpec(string Name, string Description, string ParametersJsonSchema);

public sealed record ModelRequest(
    ResolvedModel Model,
    ResolvedProvider Provider,
    string SystemPrompt,
    IReadOnlyList<ChatMessage> Messages,
    IReadOnlyList<ToolSpec> Tools,
    string? SessionId = null,
    string? Effort = null,
    long? MaxOutputTokens = null,
    double? Temperature = null);

public abstract record ModelStreamEvent;

public sealed record TextDeltaEvent(string Text) : ModelStreamEvent;

public sealed record ThoughtDeltaEvent(string Text) : ModelStreamEvent;

public sealed record ThinkingCompletedEvent(string? Signature = null, string? EncryptedJson = null) : ModelStreamEvent;

public sealed record ToolCallStartEvent(int Index, string CallId, string Name) : ModelStreamEvent;

public sealed record ToolCallArgsDeltaEvent(int Index, string ArgumentsDelta) : ModelStreamEvent;

public sealed record ToolCallEndEvent(int Index) : ModelStreamEvent;

/// <summary>
/// Normalized usage. <paramref name="InputTokens"/> is the protocol-normalized total input
/// (cached tokens are a breakdown, never additive). Total tokens = input + output.
/// </summary>
public sealed record UsageEvent(
    long InputTokens,
    long OutputTokens,
    long? CacheReadTokens = null,
    long? CacheWriteTokens = null) : ModelStreamEvent;

/// <summary>StopReason: "end_turn" | "tool_use" | "max_tokens".</summary>
public sealed record CompletedEvent(string StopReason) : ModelStreamEvent;

public interface IModelClient
{
    IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelRequest request, CancellationToken ct = default);
}

/// <summary>Upstream model/HTTP failure (mapped by the dialect to "Provider request failed: ...").</summary>
public sealed class ProviderRequestException : Exception
{
    public int? StatusCode { get; }
    public string? ErrorCode { get; }
    public bool Retryable { get; }
    public int? RetryAfterMs { get; }
    public bool IsAuthenticationFailure { get; }

    public ProviderRequestException(
        string message,
        int? statusCode = null,
        string? errorCode = null,
        bool retryable = false,
        int? retryAfterMs = null,
        bool isAuthenticationFailure = false,
        Exception? inner = null)
        : base(message, inner)
    {
        StatusCode = statusCode;
        ErrorCode = errorCode;
        Retryable = retryable;
        RetryAfterMs = retryAfterMs;
        IsAuthenticationFailure = isAuthenticationFailure;
    }
}

public sealed class MissingApiKeyException : Exception
{
    public string ProviderName { get; }
    public string EnvVar { get; }

    public MissingApiKeyException(string providerName, string envVar)
        : base($"No API key found for {providerName} (set {envVar})")
    {
        ProviderName = providerName;
        EnvVar = envVar;
    }
}
