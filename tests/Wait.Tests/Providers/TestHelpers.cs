using System.Net;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Providers;

namespace Wait.Tests.Providers;

internal sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
{
    public List<CapturedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in request.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
        }

        Requests.Add(new CapturedRequest(request.Method, request.RequestUri!, headers, body));
        return responder(request);
    }
}

internal sealed record CapturedRequest(
    HttpMethod Method,
    Uri Uri,
    IReadOnlyDictionary<string, string> Headers,
    string Body)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public JsonElement Json()
    {
        using var document = JsonDocument.Parse(Body);
        return document.RootElement.Clone();
    }
}

internal static class TestHttp
{
    public static HttpResponseMessage Sse(string payload, HttpStatusCode status = HttpStatusCode.OK, Action<HttpResponseMessage>? configure = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(payload, Encoding.UTF8, "text/event-stream"),
        };
        configure?.Invoke(response);
        return response;
    }

    public static HttpResponseMessage Json(string payload, HttpStatusCode status, Action<HttpResponseMessage>? configure = null)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json"),
        };
        configure?.Invoke(response);
        return response;
    }

    public static string SseData(params string[] dataLines)
    {
        var builder = new StringBuilder();
        foreach (var line in dataLines)
        {
            builder.Append("data: ").Append(line).Append("\n\n");
        }

        return builder.ToString();
    }
}

internal static class ProviderFixtures
{
    public const string ProviderName = "test-provider";
    public const string ModelId = "test-provider/model-1";

    public static ResolvedProvider Provider(
        string api,
        string? baseUrl = "https://api.test/v1",
        string? auth = "none",
        string? apiKey = null,
        string? apiKeyEnv = null,
        string? sessionHeader = null,
        IReadOnlyDictionary<string, string>? headers = null)
        => new(ProviderName, api, baseUrl, auth, apiKeyEnv, apiKey, sessionHeader, headers);

    public static ResolvedModel Model(string api, string id = ModelId, long maxOutput = 0)
        => new(id, ProviderName, api, "Test Model", 1_000_000, maxOutput, false, false, []);

    public static ModelRequest Request(
        string api,
        IReadOnlyList<ChatMessage> messages,
        string systemPrompt = "You are a test.",
        IReadOnlyList<ToolSpec>? tools = null,
        string? sessionId = null,
        string? effort = null,
        long? maxOutputTokens = null,
        ResolvedProvider? provider = null,
        string id = ModelId)
        => new(
            Model(api, id),
            provider ?? Provider(api),
            systemPrompt,
            messages,
            tools ?? [],
            sessionId,
            effort,
            maxOutputTokens);

    public static ChatMessage User(string text, params ContentPart[] extra)
    {
        var parts = new List<ContentPart> { new TextPart(text) };
        parts.AddRange(extra);
        return new ChatMessage("u", ChatRole.User, parts);
    }

    public static ChatMessage Assistant(params ContentPart[] parts)
        => new("a", ChatRole.Assistant, parts);

    public static ChatMessage Tool(string callId, string content, bool isError = false, IReadOnlyList<ImagePart>? images = null)
        => new("t", ChatRole.Tool, [new ToolResultPart(callId, content, isError, images)]);

    public static async Task<List<ModelStreamEvent>> CollectAsync(IAsyncEnumerable<ModelStreamEvent> stream, CancellationToken ct = default)
    {
        var events = new List<ModelStreamEvent>();
        await foreach (var ev in stream.WithCancellation(ct))
        {
            events.Add(ev);
        }

        return events;
    }
}

/// <summary>Completes provider retry timers immediately so retry tests do not sleep on Retry-After.</summary>
internal sealed class ImmediateTimeProvider : TimeProvider
{
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        callback(state);
        return new StubTimer();
    }

    private sealed class StubTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
