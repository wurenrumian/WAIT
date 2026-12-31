using System.Buffers;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Wait.Cli.Transport;

namespace Wait.Cli.Tools.Mcp;

/// <summary>
/// MCP Streamable HTTP transport: JSON-RPC 2.0 POSTs with optional SSE responses and
/// Mcp-Session-Id propagation.
/// </summary>
public sealed class HttpMcpClient : IMcpTransport
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const int MaxResponseBytes = 16 * 1024 * 1024;
    private const int MaxErrorSnippetBytes = 4096;

    private readonly string _url;
    private readonly IReadOnlyDictionary<string, string> _headers;
    private readonly HttpClient _httpClient;
    private readonly TraceLogger _trace;
    private long _nextId;
    private string? _sessionId;
    private int _disposed;

    public HttpMcpClient(
        string url,
        IReadOnlyDictionary<string, string> headers,
        HttpClient httpClient,
        TraceLogger trace)
    {
        _url = url;
        _headers = headers;
        _httpClient = httpClient;
        _trace = trace;
    }

    public bool IsAlive => Volatile.Read(ref _disposed) == 0;

    public async Task<JsonElement> RequestAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        if (!IsAlive)
        {
            throw new McpTransportException("MCP HTTP transport is disposed.");
        }

        var id = Interlocked.Increment(ref _nextId);
        var body = BuildBody(id, method, parameters);
        using var request = CreateRequest(body);
        using var response = await SendAsync(request, ct).ConfigureAwait(false);

        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (mediaType.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            return await ReadSseResponseAsync(response, id, ct).ConfigureAwait(false);
        }

        var text = await ReadBodyCappedAsync(response.Content, MaxResponseBytes, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new McpTransportException($"MCP HTTP response for '{method}' had an empty body.");
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            return InterpretResponse(doc.RootElement);
        }
        catch (JsonException ex)
        {
            throw new McpTransportException($"MCP HTTP response for '{method}' was not valid JSON: {ex.Message}", ex);
        }
    }

    public async Task NotifyAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        if (!IsAlive)
        {
            throw new McpTransportException("MCP HTTP transport is disposed.");
        }

        var body = BuildBody(null, method, parameters);
        using var request = CreateRequest(body);
        using var response = await SendAsync(request, ct).ConfigureAwait(false);

        // Notifications commonly return 202 Accepted with an empty body.
        try
        {
            await ReadBodyCappedAsync(response.Content, MaxResponseBytes, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // Body is irrelevant for notifications.
        }
    }

    private static byte[] BuildBody(long? id, string method, JsonElement? parameters)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            if (id.HasValue)
            {
                writer.WriteNumber("id", id.Value);
            }

            writer.WriteString("method", method);
            if (parameters.HasValue)
            {
                writer.WritePropertyName("params");
                parameters.Value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private HttpRequestMessage CreateRequest(byte[] body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, _url);
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Content = content;

        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");

        foreach (var (name, value) in _headers)
        {
            if (string.IsNullOrEmpty(name))
            {
                continue;
            }

            if (!request.Headers.TryAddWithoutValidation(name, value))
            {
                content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        var sessionId = Volatile.Read(ref _sessionId);
        if (!string.IsNullOrEmpty(sessionId))
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        return request;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            if (_trace.IsEnabled)
            {
                _trace.Log("mcp:http", $"POST {_url}");
            }

            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or NotSupportedException)
        {
            throw new McpTransportException($"MCP HTTP request to {_url} failed: {ex.Message}", ex);
        }

        var sessionId = GetSessionId(response);
        if (!string.IsNullOrEmpty(sessionId))
        {
            Volatile.Write(ref _sessionId, sessionId);
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // Session expired on the server: clear the cached session id.
            Volatile.Write(ref _sessionId, null);
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            var reason = response.ReasonPhrase ?? "error";
            string snippet = string.Empty;
            try
            {
                var text = await ReadBodyCappedAsync(response.Content, MaxErrorSnippetBytes, ct).ConfigureAwait(false);
                if (text.Length > 0)
                {
                    snippet = text.Length > 300 ? text[..300] : text;
                }
            }
            catch (OperationCanceledException)
            {
                response.Dispose();
                throw;
            }
            catch
            {
                // Ignore unreadable error bodies.
            }

            response.Dispose();
            throw new McpTransportException(
                $"MCP HTTP server returned {status} {reason}{(snippet.Length > 0 ? ": " + snippet : string.Empty)}");
        }

        return response;
    }

    private static string? GetSessionId(HttpResponseMessage response)
    {
        if (response.Headers.TryGetValues("Mcp-Session-Id", out var values))
        {
            foreach (var value in values)
            {
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }
        }

        return null;
    }

    private static async Task<string> ReadBodyCappedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        await using var raw = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var capped = new CappedReadStream(raw, maxBytes);
        using var reader = new StreamReader(capped, Utf8NoBom, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        return await reader.ReadToEndAsync(ct).ConfigureAwait(false);
    }

    private sealed class CappedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _total;

        public CappedReadStream(Stream inner, long maxBytes)
        {
            _inner = inner;
            _maxBytes = maxBytes;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            Account(read);
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            Account(read);
            return read;
        }

        private void Account(int read)
        {
            _total += read;
            if (_total > _maxBytes)
            {
                throw new McpTransportException($"MCP HTTP response exceeded the {_maxBytes} byte limit.");
            }
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            // Underlying stream is owned by the HttpResponseMessage content.
            base.Dispose(disposing);
        }
    }

    private static async Task<JsonElement> ReadSseResponseAsync(
        HttpResponseMessage response,
        long expectedId,
        CancellationToken ct)
    {
        await using var raw = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var stream = new CappedReadStream(raw, MaxResponseBytes);
        using var reader = new StreamReader(
            stream,
            Utf8NoBom,
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);

        var dataLines = new List<string>();
        while (true)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                if (TryTakeMatchingEvent(dataLines, expectedId, out var tailResult))
                {
                    return tailResult;
                }

                break;
            }

            if (line.Length == 0)
            {
                if (TryTakeMatchingEvent(dataLines, expectedId, out var result))
                {
                    return result;
                }

                dataLines.Clear();
                continue;
            }

            if (line[0] == ':')
            {
                continue;
            }

            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? string.Empty : line[(colon + 1)..];
            if (value.StartsWith(' '))
            {
                value = value[1..];
            }

            if (field == "data")
            {
                dataLines.Add(value);
            }
        }

        throw new McpTransportException($"MCP SSE stream ended without a response to request id {expectedId}.");
    }

    private static bool TryTakeMatchingEvent(List<string> dataLines, long expectedId, out JsonElement result)
    {
        result = default;
        if (dataLines.Count == 0)
        {
            return false;
        }

        var json = dataLines.Count == 1 ? dataLines[0] : string.Join('\n', dataLines);
        dataLines.Clear();

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (!root.TryGetProperty("id", out var idElement) ||
                idElement.ValueKind != JsonValueKind.Number ||
                !idElement.TryGetInt64(out var id) ||
                id != expectedId)
            {
                return false;
            }

            result = InterpretResponse(root);
            return true;
        }
    }

    private static JsonElement InterpretResponse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new McpTransportException("MCP HTTP response was not a JSON object.");
        }

        if (root.TryGetProperty("error", out var errorElement) && errorElement.ValueKind == JsonValueKind.Object)
        {
            var code = errorElement.TryGetProperty("code", out var codeElement) && codeElement.TryGetInt32(out var parsedCode)
                ? parsedCode
                : -32603;
            var message = errorElement.TryGetProperty("message", out var messageElement) &&
                          messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString() ?? "MCP error"
                : "MCP error";
            JsonElement? data = errorElement.TryGetProperty("data", out var dataElement)
                ? dataElement.Clone()
                : null;
            throw new McpProtocolException(code, message, data);
        }

        if (root.TryGetProperty("result", out var resultElement))
        {
            return resultElement.Clone();
        }

        throw new McpTransportException("MCP HTTP response contained neither result nor error.");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        var sessionId = Volatile.Read(ref _sessionId);
        if (string.IsNullOrEmpty(sessionId))
        {
            return;
        }

        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var request = new HttpRequestMessage(HttpMethod.Delete, _url);
            foreach (var (name, value) in _headers)
            {
                if (!string.IsNullOrEmpty(name))
                {
                    request.Headers.TryAddWithoutValidation(name, value);
                }
            }

            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
            using var response = await _httpClient.SendAsync(request, cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort session termination.
        }
    }
}
