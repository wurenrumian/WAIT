using System.Text;
using System.Text.Json;
using Wait.Cli.Providers;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>Result of streaming one model step, shared by <see cref="SessionRuntime"/> and <see cref="SubagentRunner"/>.</summary>
internal sealed class ModelStepResult
{
    public required string Text { get; init; }
    public string? Thinking { get; init; }
    public string? Signature { get; init; }
    public string? EncryptedJson { get; init; }
    public required SessionUsage Usage { get; init; }
    public bool HasUsage { get; init; }
    public required string StopReason { get; init; }
    public required IReadOnlyList<PendingModelToolCall> RawToolCalls { get; init; }
}

internal sealed class PendingModelToolCall
{
    public int Index { get; init; }
    public string CallId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public StringBuilder Args { get; } = new();
}

/// <summary>
/// Streams a single <see cref="ModelRequest"/> through <see cref="IModelClient"/>, collects text,
/// thinking, normalized token usage and raw tool call buffers, and validates/materializes
/// protocol-confirmed tool calls.
/// </summary>
internal static class ModelStepExecutor
{
    public static async Task<ModelStepResult> StreamAsync(
        IModelClient client,
        ModelRequest request,
        CancellationToken ct,
        Func<string, CancellationToken, ValueTask>? onTextDelta = null,
        Func<string, CancellationToken, ValueTask>? onThoughtDelta = null,
        Func<string, CancellationToken, ValueTask>? onToolArgsDelta = null,
        StringBuilder? textBuffer = null,
        StringBuilder? thinkingBuffer = null,
        Action<string?, string?>? onThinkingCompleted = null)
    {
        var text = textBuffer ?? new StringBuilder();
        var thinking = thinkingBuffer ?? new StringBuilder();
        string? signature = null;
        string? encrypted = null;
        var calls = new List<PendingModelToolCall>();
        var usage = new SessionUsage();
        var hasUsage = false;
        var stopReason = "end_turn";
        var sawCompleted = false;

        await foreach (var ev in client.StreamAsync(request, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            switch (ev)
            {
                case TextDeltaEvent td:
                    text.Append(td.Text);
                    if (onTextDelta is not null)
                    {
                        await onTextDelta(td.Text, ct).ConfigureAwait(false);
                    }

                    break;
                case ThoughtDeltaEvent th:
                    thinking.Append(th.Text);
                    if (onThoughtDelta is not null)
                    {
                        await onThoughtDelta(th.Text, ct).ConfigureAwait(false);
                    }

                    break;
                case ThinkingCompletedEvent tc:
                    signature = tc.Signature ?? signature;
                    encrypted = tc.EncryptedJson ?? encrypted;
                    onThinkingCompleted?.Invoke(signature, encrypted);
                    break;
                case ToolCallStartEvent ts:
                {
                    var call = EnsureCall(calls, ts.Index);
                    call.CallId = ts.CallId;
                    call.Name = ts.Name;
                    break;
                }
                case ToolCallArgsDeltaEvent ta:
                    EnsureCall(calls, ta.Index).Args.Append(ta.ArgumentsDelta);
                    if (onToolArgsDelta is not null)
                    {
                        await onToolArgsDelta(ta.ArgumentsDelta, ct).ConfigureAwait(false);
                    }

                    break;
                case ToolCallEndEvent:
                    break;
                case UsageEvent u:
                {
                    hasUsage = true;
                    var cacheRead = u.CacheReadTokens ?? 0;
                    var cacheWrite = u.CacheWriteTokens ?? 0;
                    // Normalized usage: Input already includes cache tokens; cache values are a
                    // breakdown and never added to TotalTokens a second time.
                    usage = new SessionUsage
                    {
                        Input = u.InputTokens,
                        Output = u.OutputTokens,
                        CacheRead = cacheRead,
                        CacheWrite = cacheWrite,
                        TotalTokens = u.InputTokens + u.OutputTokens,
                    };
                    break;
                }
                case CompletedEvent done:
                    stopReason = done.StopReason;
                    sawCompleted = true;
                    break;
            }
        }

        if (!sawCompleted)
        {
            throw new ProviderRequestException(
                "Provider stream ended without a completion event",
                retryable: true);
        }

        return new ModelStepResult
        {
            Text = text.ToString(),
            Thinking = thinking.Length > 0 ? thinking.ToString() : null,
            Signature = signature,
            EncryptedJson = encrypted,
            Usage = usage,
            HasUsage = hasUsage,
            StopReason = stopReason,
            RawToolCalls = calls,
        };
    }

    /// <summary>
    /// Protocol-confirmed tool calls only: stop reason must be <c>tool_use</c> and every call
    /// must carry a name and complete JSON-object arguments.
    /// </summary>
    public static List<SessionToolCall> BuildExecutableToolCalls(
        string stopReason,
        IReadOnlyList<PendingModelToolCall> calls,
        int stepNumber,
        TraceLogger? trace = null)
    {
        if (calls.Count == 0)
        {
            return [];
        }

        if (!string.Equals(stopReason, "tool_use", StringComparison.Ordinal))
        {
            trace?.Log(
                "provider",
                $"ignoring {calls.Count} tool call(s): stream ended with stop reason '{stopReason}'");
            return [];
        }

        var result = new List<SessionToolCall>(calls.Count);
        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.Name))
            {
                throw new ProviderRequestException(
                    "Provider returned an incomplete tool call (missing name).",
                    retryable: true);
            }

            var argumentsJson = call.Args.Length == 0 ? "{}" : call.Args.ToString();
            try
            {
                using var document = JsonDocument.Parse(argumentsJson);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new ProviderRequestException(
                        $"Provider returned invalid arguments for tool '{call.Name}': expected a JSON object.",
                        retryable: true);
                }
            }
            catch (JsonException ex)
            {
                throw new ProviderRequestException(
                    $"Provider returned incomplete arguments for tool '{call.Name}': {ex.Message}",
                    retryable: true,
                    inner: ex);
            }

            result.Add(new SessionToolCall
            {
                CallId = string.IsNullOrEmpty(call.CallId) ? $"call_{stepNumber}_{call.Index}" : call.CallId,
                Name = call.Name,
                ArgumentsJson = argumentsJson,
            });
        }

        return result;
    }

    private static PendingModelToolCall EnsureCall(List<PendingModelToolCall> calls, int index)
    {
        while (calls.Count <= index)
        {
            calls.Add(new PendingModelToolCall { Index = calls.Count });
        }

        return calls[index];
    }
}
