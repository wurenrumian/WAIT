using System.Net;

namespace Wait.Cli.Providers;

/// <summary>
/// Routes model requests to the protocol client matching the provider API and owns the shared
/// <see cref="HttpClient"/>. Streams are read with cancellation tied to the caller's token.
/// </summary>
public sealed class ModelRouter : IModelClient, IDisposable
{
    private readonly HttpClient _http;
    private readonly OpenAiCompletionsClient _openAiCompletions;
    private readonly OpenAiResponsesClient _openAiResponses;
    private readonly AnthropicMessagesClient _anthropicMessages;
    private readonly GoogleGenAiClient _googleGenAi;
    private bool _disposed;

    public ModelRouter(HttpMessageHandler? handler = null, TimeSpan? timeout = null)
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
        _openAiCompletions = new OpenAiCompletionsClient(_http);
        _openAiResponses = new OpenAiResponsesClient(_http);
        _anthropicMessages = new AnthropicMessagesClient(_http);
        _googleGenAi = new GoogleGenAiClient(_http);
    }

    public IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelRequest request, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(request);

        var api = ProviderHttp.ResolveApi(request);
        return api switch
        {
            ProviderHttp.OpenAiCompletionsApi => _openAiCompletions.StreamAsync(request, ct),
            ProviderHttp.OpenAiResponsesApi => _openAiResponses.StreamAsync(request, ct),
            ProviderHttp.AnthropicMessagesApi => _anthropicMessages.StreamAsync(request, ct),
            ProviderHttp.GoogleGenAiApi => _googleGenAi.StreamAsync(request, ct),
            _ => throw new ProviderRequestException($"Unsupported provider api: {api}"),
        };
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
