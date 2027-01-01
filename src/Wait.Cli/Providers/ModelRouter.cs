using System.Net;

namespace Wait.Cli.Providers;

/// <summary>
/// Routes model requests to the protocol client matching the provider API and owns the shared
/// <see cref="HttpClient"/>. Streams are read with cancellation tied to the caller's token.
/// </summary>
public sealed class ModelRouter : IModelClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly IReadOnlyDictionary<string, IModelClient> _clients;
    private bool _disposed;

    public ModelRouter(HttpMessageHandler? handler = null, TimeSpan? timeout = null, TimeProvider? timeProvider = null)
    {
        if (handler is null)
        {
            var socketsHandler = new SocketsHttpHandler
            {
                ConnectTimeout = TimeSpan.FromSeconds(15),
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                EnableMultipleHttp2Connections = true,
                KeepAlivePingDelay = TimeSpan.FromSeconds(30),
                KeepAlivePingTimeout = TimeSpan.FromSeconds(15),
                AutomaticDecompression = DecompressionMethods.All,
            };
            _http = new HttpClient(socketsHandler, disposeHandler: true);
        }
        else
        {
            _http = new HttpClient(handler, disposeHandler: false);
        }

        _http.Timeout = timeout ?? Timeout.InfiniteTimeSpan;
        var retryTime = timeProvider ?? TimeProvider.System;
        _clients = new Dictionary<string, IModelClient>(StringComparer.Ordinal)
        {
            [ProviderAuth.OpenAiCompletionsApi] = new OpenAiCompletionsClient(_http, retryTime),
            [ProviderAuth.OpenAiResponsesApi] = new OpenAiResponsesClient(_http, retryTime),
            [ProviderAuth.AnthropicMessagesApi] = new AnthropicMessagesClient(_http, retryTime),
            [ProviderAuth.GoogleGenAiApi] = new GoogleGenAiClient(_http, retryTime),
        };
    }

    public IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        var api = ProviderAuth.ResolveApi(request);
        if (!_clients.TryGetValue(api, out var client))
        {
            throw new ProviderRequestException($"Unsupported provider api: {api}");
        }

        return client.StreamAsync(request, ct);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _http.Dispose();
    }
}
