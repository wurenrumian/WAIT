using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Wait.Cli.Providers;

/// <summary>Per-stream protocol state: consumes decoded JSON SSE events and emits protocol events.</summary>
internal interface IProviderStreamSession
{
    void ProcessSseEvent(SseEvent sse, JsonElement root, List<ModelStreamEvent> events);

    /// <summary>
    /// Called when the transport ended cleanly (EOF or explicit <c>[DONE]</c>). Must emit protocol
    /// completion events only when this protocol's own terminal signal was observed, otherwise
    /// throw <see cref="ProviderRequestException"/> so a truncated stream is never treated as success.
    /// </summary>
    void Complete(List<ModelStreamEvent> events, bool sawDoneMarker);
}

/// <summary>
/// Shared streaming pipeline for the provider protocols: endpoint and API-key resolution,
/// auth header application, retrying/timeout-bounded HTTP send, SSE frame loop, mid-stream
/// IOException wrapping and secret scrubbing. Clients only supply their request body writer,
/// endpoint/auth specifics and per-stream SSE event processing.
/// </summary>
internal abstract class SseProviderClientBase(HttpClient http, TimeProvider timeProvider) : IModelClient
{
    private readonly HttpClient _http = http ?? throw new ArgumentNullException(nameof(http));
    private readonly TimeProvider _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));

    protected abstract string Api { get; }

    protected abstract string DefaultBaseUrl { get; }

    protected abstract string BuildEndpoint(ModelRequest request, string baseUrl);

    protected abstract void ApplyAuth(HttpRequestMessage request, HttpContent content, string? apiKey);

    protected abstract void WriteRequestBody(Utf8JsonWriter writer, ModelRequest request);

    protected abstract IProviderStreamSession CreateSession();

    public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(
        ModelRequest request,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var apiKey = ProviderAuth.ResolveApiKey(request, Api);
        var baseUrl = ProviderAuth.ResolveBaseUrl(request.Provider, DefaultBaseUrl);
        var uri = ProviderTransport.ParseUri(BuildEndpoint(request, baseUrl));
        using var response = await ProviderTransport.SendAsync(
            _http,
            request,
            apiKey,
            uri,
            writer => WriteRequestBody(writer, request),
            (req, content) => ApplyAuth(req, content, apiKey),
            _time,
            ct).ConfigureAwait(false);
        var stream = await ProviderTransport.OpenSseStreamAsync(response, ct).ConfigureAwait(false);
        await using var timedStream = new ProviderStreamTimeoutStream(
            stream,
            _time,
            ProviderStreamTimeouts.FirstEvent,
            ProviderStreamTimeouts.Idle);

        var providerLabel = ProviderAuth.ProviderLabel(request);
        var reader = new SseReader(timedStream);
        var session = CreateSession();
        var events = new List<ModelStreamEvent>(4);

        await foreach (var sse in reader.ReadEventsAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (ProviderJsonHelpers.IsNullOrWhiteSpaceUtf8(sse.DataUtf8))
            {
                continue;
            }

            using var document = ProviderJsonHelpers.ParseSseJson(sse.DataUtf8, providerLabel);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            session.ProcessSseEvent(sse, root, events);
            timedStream.MarkFirstEvent();
            foreach (var ev in events)
            {
                yield return ev;
            }

            events.Clear();
        }

        session.Complete(events, reader.SawDoneMarker);
        foreach (var ev in events)
        {
            yield return ev;
        }
    }

    protected static long? ResolveMaxTokens(ModelRequest request)
        => OutputBudget.FitMaxTokens(request);

    protected static bool TryGetReasoningEffort(ModelRequest request, out string effort)
    {
        effort = request.Effort?.Trim() ?? string.Empty;
        return effort.Length > 0
            && !effort.Equals("none", StringComparison.OrdinalIgnoreCase)
            && !effort.Equals("off", StringComparison.OrdinalIgnoreCase);
    }

    protected static string ToolResultText(ToolResultPart result)
    {
        var content = result.Content ?? string.Empty;
        if (!result.IsError)
        {
            return content;
        }

        return content.Length == 0 ? "Error" : "Error: " + content;
    }
}
