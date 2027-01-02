using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Wait.Cli.Runtime;

namespace Wait.Cli.Server;

/// <summary>
/// Thin HTTP/1.1 + SSE client for <see cref="WaitControlServer"/> (<c>w8 serve</c>).
/// Used by <c>w8 run --attach &lt;url&gt;</c> and standalone <c>w8 run</c> (against an ephemeral
/// in-process loopback server) so every runtime execution path shares the exact same network contract.
/// </summary>
public sealed class WaitControlClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly bool _ownsHttp;

    public WaitControlClient(string baseUrl, string? bearerToken = null, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            throw new ArgumentException("Server URL is required.", nameof(baseUrl));
        }

        var normalized = baseUrl.Trim().TrimEnd('/') + "/";
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var baseUri) ||
            (baseUri.Scheme != Uri.UriSchemeHttp && baseUri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Invalid server URL '{baseUrl}': expected http:// or https://.", nameof(baseUrl));
        }

        if (httpClient is not null)
        {
            _http = httpClient;
            _ownsHttp = false;
        }
        else
        {
            var handler = new SocketsHttpHandler
            {
                UseProxy = false,
            };
            _http = new HttpClient(handler, disposeHandler: true)
            {
                BaseAddress = baseUri,
                Timeout = Timeout.InfiniteTimeSpan,
            };
            _ownsHttp = true;
        }

        if (_http.BaseAddress is null)
        {
            _http.BaseAddress = baseUri;
        }

        if (!string.IsNullOrEmpty(bearerToken))
        {
            _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);
        }
    }

    public Task<SessionSnapshotDto> OpenSessionAsync(OpenSessionRequestDto request, CancellationToken ct = default) =>
        SendJsonAsync(
            HttpMethod.Post,
            "v1/sessions",
            request,
            RuntimeJsonContext.Default.OpenSessionRequestDto,
            RuntimeJsonContext.Default.SessionSnapshotDto,
            ct);

    public Task<SessionSnapshotDto> LoadSessionAsync(string sessionId, LoadSessionRequestDto request, CancellationToken ct = default) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"v1/sessions/{Uri.EscapeDataString(sessionId)}/load",
            request,
            RuntimeJsonContext.Default.LoadSessionRequestDto,
            RuntimeJsonContext.Default.SessionSnapshotDto,
            ct);

    public Task<SessionSnapshotDto> SetModeAsync(string sessionId, string mode, CancellationToken ct = default) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"v1/sessions/{Uri.EscapeDataString(sessionId)}/mode",
            new SetModeRequestDto { Mode = mode },
            RuntimeJsonContext.Default.SetModeRequestDto,
            RuntimeJsonContext.Default.SessionSnapshotDto,
            ct);

    public Task<SessionSnapshotDto> SetModelAsync(string sessionId, string model, CancellationToken ct = default) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"v1/sessions/{Uri.EscapeDataString(sessionId)}/model",
            new SetModelRequestDto { Model = model },
            RuntimeJsonContext.Default.SetModelRequestDto,
            RuntimeJsonContext.Default.SessionSnapshotDto,
            ct);

    public Task<SessionSnapshotDto> SetEffortAsync(string sessionId, string effort, CancellationToken ct = default) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"v1/sessions/{Uri.EscapeDataString(sessionId)}/effort",
            new SetEffortRequestDto { Effort = effort },
            RuntimeJsonContext.Default.SetEffortRequestDto,
            RuntimeJsonContext.Default.SessionSnapshotDto,
            ct);

    public Task<ActionResultDto> ResolvePermissionAsync(
        string sessionId,
        string requestId,
        string decision,
        CancellationToken ct = default) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"v1/sessions/{Uri.EscapeDataString(sessionId)}/permissions/{Uri.EscapeDataString(requestId)}",
            new PermissionDecisionRequestDto { Decision = decision },
            RuntimeJsonContext.Default.PermissionDecisionRequestDto,
            RuntimeJsonContext.Default.ActionResultDto,
            ct);

    public Task<ActionResultDto> CancelTurnAsync(string sessionId, CancellationToken ct = default) =>
        SendJsonAsync(
            HttpMethod.Post,
            $"v1/sessions/{Uri.EscapeDataString(sessionId)}/cancel",
            new ActionResultDto { Ok = true },
            RuntimeJsonContext.Default.ActionResultDto,
            RuntimeJsonContext.Default.ActionResultDto,
            ct);

    public Task<ActionResultDto> CloseSessionAsync(string sessionId, CancellationToken ct = default) =>
        SendEmptyAsync(
            HttpMethod.Delete,
            $"v1/sessions/{Uri.EscapeDataString(sessionId)}?closeOnly=true",
            RuntimeJsonContext.Default.ActionResultDto,
            ct);

    /// <summary>
    /// Invokes <c>POST /v1/sessions/{id}/prompt</c> in SSE streaming mode, forwarding every
    /// <see cref="RuntimeEvent"/> to <paramref name="onEvent"/> and resolving interactive permission
    /// prompts back over <c>POST /v1/sessions/{id}/permissions/{requestId}</c>.
    /// </summary>
    public async Task<PromptResponseDto> StreamPromptAsync(
        string sessionId,
        PromptRequestDto request,
        Action<RuntimeEvent>? onEvent,
        Func<RuntimeEvent, CancellationToken, Task<string>>? onPermissionRequest,
        CancellationToken ct = default)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(request, RuntimeJsonContext.Default.PromptRequestDto);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, $"v1/sessions/{Uri.EscapeDataString(sessionId)}/prompt")
        {
            Content = new ByteArrayContent(payload),
        };
        httpRequest.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var response = await _http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowHttpErrorAsync(response, ct).ConfigureAwait(false);
        }

        var text = new StringBuilder();
        var stopReason = "end_turn";
        var sawTerminal = false;
        string? model = null;
        long? usedTokens = null;
        long? contextWindow = null;
        var toolCalls = 0;

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var dataBuilder = new StringBuilder();
        while (!ct.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }

            if (line.Length == 0)
            {
                if (dataBuilder.Length == 0)
                {
                    continue;
                }

                var rawJson = dataBuilder.ToString();
                dataBuilder.Clear();
                var evt = JsonSerializer.Deserialize(rawJson, RuntimeJsonContext.Default.RuntimeEvent);
                if (evt is null)
                {
                    continue;
                }

                onEvent?.Invoke(evt);
                switch (evt.Type)
                {
                    case "text_delta" when !string.IsNullOrEmpty(evt.Text):
                        text.Append(evt.Text);
                        break;
                    case "tool_call":
                        toolCalls++;
                        break;
                    case "usage":
                        usedTokens = evt.UsedTokens ?? usedTokens;
                        contextWindow = evt.ContextWindow ?? contextWindow;
                        break;
                    case "permission_request" when !string.IsNullOrEmpty(evt.RequestId) && onPermissionRequest is not null:
                    {
                        var decision = await onPermissionRequest(evt, ct).ConfigureAwait(false);
                        try
                        {
                            await ResolvePermissionAsync(sessionId, evt.RequestId, decision, ct).ConfigureAwait(false);
                        }
                        catch (RuntimeControlException ex) when (ex.StatusCode == 404 && string.Equals(ex.Code, "permission_not_found", StringComparison.Ordinal))
                        {
                            // Permission request was already cancelled/resolved server-side (e.g. /cancel
                            // or session close); continue consuming SSE so turn_completed arrives.
                        }

                        break;
                    }
                    case "turn_completed":
                        stopReason = evt.StopReason ?? "end_turn";
                        model = evt.Model ?? model;
                        usedTokens = evt.UsedTokens ?? usedTokens;
                        contextWindow = evt.ContextWindow ?? contextWindow;
                        sawTerminal = true;
                        goto Done;
                    case "turn_failed":
                        sawTerminal = true;
                        throw new RuntimeControlException(
                            502,
                            string.IsNullOrWhiteSpace(evt.Reason) ? "turn_failed" : evt.Reason,
                            evt.Error ?? "Turn failed.");
                }

                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var value = line.Length > 5 && line[5] == ' ' ? line[6..] : line[5..];
                if (dataBuilder.Length > 0)
                {
                    dataBuilder.Append('\n');
                }

                dataBuilder.Append(value);
            }
        }

    Done:
        ct.ThrowIfCancellationRequested();
        if (!sawTerminal)
        {
            throw new RuntimeControlException(
                502,
                "stream_truncated",
                "Event stream ended before receiving a terminal turn_completed or turn_failed event.");
        }

        return new PromptResponseDto
        {
            SessionId = sessionId,
            StopReason = stopReason,
            Text = text.ToString(),
            Model = model,
            UsedTokens = usedTokens,
            ContextWindow = contextWindow,
            ToolCalls = toolCalls,
        };
    }

    private async Task<TResponse> SendEmptyAsync<TResponse>(
        HttpMethod method,
        string relativeUrl,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, relativeUrl);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowHttpErrorAsync(response, ct).ConfigureAwait(false);
        }

        var responseBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(responseBytes, responseTypeInfo)
               ?? throw new RuntimeControlException(502, "invalid_response", "Server returned empty JSON response.");
    }

    private async Task<TResponse> SendJsonAsync<TRequest, TResponse>(
        HttpMethod method,
        string relativeUrl,
        TRequest body,
        JsonTypeInfo<TRequest> requestTypeInfo,
        JsonTypeInfo<TResponse> responseTypeInfo,
        CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(body, requestTypeInfo);
        using var request = new HttpRequestMessage(method, relativeUrl)
        {
            Content = new ByteArrayContent(bytes),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            await ThrowHttpErrorAsync(response, ct).ConfigureAwait(false);
        }

        var responseBytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize(responseBytes, responseTypeInfo)
               ?? throw new RuntimeControlException(502, "invalid_response", "Server returned empty JSON response.");
    }

    private static async Task ThrowHttpErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var status = (int)response.StatusCode;
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        try
        {
            var err = JsonSerializer.Deserialize(body, RuntimeJsonContext.Default.ErrorResponseDto);
            if (err is not null && !string.IsNullOrWhiteSpace(err.Message))
            {
                throw new RuntimeControlException(status, string.IsNullOrWhiteSpace(err.Code) ? "http_error" : err.Code, err.Message);
            }
        }
        catch (JsonException)
        {
        }

        throw new RuntimeControlException(status, "http_error", string.IsNullOrWhiteSpace(body) ? $"HTTP {status}" : body);
    }

    public void Dispose()
    {
        if (_ownsHttp)
        {
            _http.Dispose();
        }
    }
}
