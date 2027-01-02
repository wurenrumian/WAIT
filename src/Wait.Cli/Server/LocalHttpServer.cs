using System.Buffers;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Wait.Cli.Transport;

namespace Wait.Cli.Server;

public sealed record LocalHttpRequest(
    string Method,
    string Path,
    IReadOnlyDictionary<string, string> Query,
    IReadOnlyDictionary<string, string> Headers,
    byte[] Body);

/// <summary>
/// Streaming SSE writer over an active HTTP/1.1 connection. Uses chunked transfer encoding so
/// clients receive every event immediately without waiting for connection close.
/// </summary>
public sealed class SseResponseWriter : IDisposable
{
    private static readonly byte[] SseHeaderBytes = Encoding.ASCII.GetBytes(
        "HTTP/1.1 200 OK\r\n" +
        "Content-Type: text/event-stream; charset=utf-8\r\n" +
        "Cache-Control: no-cache\r\n" +
        "Connection: close\r\n" +
        "X-Accel-Buffering: no\r\n" +
        "Transfer-Encoding: chunked\r\n\r\n");

    private static readonly byte[] EndChunk = Encoding.ASCII.GetBytes("0\r\n\r\n");
    private static readonly byte[] Crlf = [(byte)'\r', (byte)'\n'];

    private readonly Stream _stream;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _started;

    internal SseResponseWriter(Stream stream)
    {
        _stream = stream;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_started)
            {
                return;
            }

            await _stream.WriteAsync(SseHeaderBytes, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
            _started = true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task WriteEventAsync(string? eventType, string? id, string jsonData, CancellationToken ct)
    {
        var sb = new StringBuilder(jsonData.Length + 64);
        if (!string.IsNullOrEmpty(id))
        {
            sb.Append("id: ").Append(id).Append('\n');
        }

        if (!string.IsNullOrEmpty(eventType))
        {
            sb.Append("event: ").Append(eventType).Append('\n');
        }

        sb.Append("data: ").Append(jsonData).Append("\n\n");
        await WriteChunkAsync(Encoding.UTF8.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
    }

    public Task WriteCommentAsync(string comment, CancellationToken ct) =>
        WriteChunkAsync(Encoding.UTF8.GetBytes($": {comment}\n\n"), ct);

    public async Task CompleteAsync(CancellationToken ct)
    {
        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_started)
            {
                return;
            }

            await _stream.WriteAsync(EndChunk, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task WriteChunkAsync(byte[] payload, CancellationToken ct)
    {
        if (payload.Length == 0)
        {
            return;
        }

        await _writeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!_started)
            {
                await _stream.WriteAsync(SseHeaderBytes, ct).ConfigureAwait(false);
                _started = true;
            }

            var prefix = Encoding.ASCII.GetBytes(payload.Length.ToString("X", CultureInfo.InvariantCulture) + "\r\n");
            await _stream.WriteAsync(prefix, ct).ConfigureAwait(false);
            await _stream.WriteAsync(payload, ct).ConfigureAwait(false);
            await _stream.WriteAsync(Crlf, ct).ConfigureAwait(false);
            await _stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public void Dispose() => _writeGate.Dispose();
}

public sealed class LocalHttpContext
{
    private readonly Stream _stream;

    internal LocalHttpContext(LocalHttpRequest request, Stream stream)
    {
        Request = request;
        _stream = stream;
    }

    public LocalHttpRequest Request { get; }

    public bool ResponseStarted { get; private set; }

    public async Task WriteJsonAsync(int statusCode, byte[] utf8Json, CancellationToken ct)
    {
        ResponseStarted = true;
        var header = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {statusCode} {ReasonPhrase(statusCode)}\r\n" +
            "Content-Type: application/json; charset=utf-8\r\n" +
            $"Content-Length: {utf8Json.Length}\r\n" +
            "Connection: close\r\n" +
            (statusCode == 401 ? "WWW-Authenticate: Bearer\r\n" : string.Empty) +
            "\r\n");
        await _stream.WriteAsync(header, ct).ConfigureAwait(false);
        if (utf8Json.Length > 0)
        {
            await _stream.WriteAsync(utf8Json, ct).ConfigureAwait(false);
        }

        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task WriteNoContentAsync(CancellationToken ct)
    {
        ResponseStarted = true;
        var header = Encoding.ASCII.GetBytes(
            "HTTP/1.1 204 No Content\r\n" +
            "Content-Length: 0\r\n" +
            "Connection: close\r\n\r\n");
        await _stream.WriteAsync(header, ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public async Task<SseResponseWriter> StartSseAsync(CancellationToken ct)
    {
        ResponseStarted = true;
        var writer = new SseResponseWriter(_stream);
        try
        {
            await writer.StartAsync(ct).ConfigureAwait(false);
            return writer;
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    private static string ReasonPhrase(int code) => code switch
    {
        200 => "OK",
        201 => "Created",
        204 => "No Content",
        400 => "Bad Request",
        401 => "Unauthorized",
        404 => "Not Found",
        405 => "Method Not Allowed",
        408 => "Request Timeout",
        409 => "Conflict",
        413 => "Payload Too Large",
        431 => "Request Header Fields Too Large",
        500 => "Internal Server Error",
        502 => "Bad Gateway",
        503 => "Service Unavailable",
        _ => "Error",
    };
}

/// <summary>
/// Minimal, zero-dependency, NativeAOT-clean HTTP/1.1 + SSE server backed by <see cref="TcpListener"/>.
/// Supports ephemeral port binding (<c>127.0.0.1:0</c>), constant-time Bearer token auth (checked
/// before reading request bodies), bounded concurrent connections, 64 KiB header limit, 16 MiB body
/// cap with incremental reads and body timeout, chunked requests and flushed chunked SSE streams.
/// </summary>
public sealed class LocalHttpServer : IAsyncDisposable
{
    public const int MaxHeaderBytes = 64 * 1024;
    public const int MaxBodyBytes = 16 * 1024 * 1024;
    public const int DefaultMaxConcurrentConnections = 256;
    public static readonly TimeSpan DefaultHeaderReadTimeout = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan DefaultBodyReadTimeout = TimeSpan.FromSeconds(30);

    private readonly TcpListener _listener;
    private readonly Func<LocalHttpContext, CancellationToken, Task> _handler;
    private readonly byte[]? _bearerTokenBytes;
    private readonly TraceLogger _trace;
    private readonly SemaphoreSlim _connectionSlots;
    private readonly TimeSpan _headerReadTimeout;
    private readonly TimeSpan _bodyReadTimeout;
    private readonly CancellationTokenSource _stopCts = new();
    private readonly ConcurrentDictionary<long, Task> _activeClients = new();
    private long _clientSeq;
    private Task? _acceptTask;
    private int _disposed;

    public LocalHttpServer(
        IPAddress bindAddress,
        int port,
        Func<LocalHttpContext, CancellationToken, Task> handler,
        string? bearerToken = null,
        TraceLogger? trace = null,
        int maxConcurrentConnections = DefaultMaxConcurrentConnections,
        TimeSpan? headerReadTimeout = null,
        TimeSpan? bodyReadTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        ArgumentNullException.ThrowIfNull(handler);
        _listener = new TcpListener(bindAddress, port);
        _handler = handler;
        _bearerTokenBytes = string.IsNullOrEmpty(bearerToken) ? null : Encoding.UTF8.GetBytes(bearerToken);
        _trace = trace ?? new TraceLogger(null);
        var limit = Math.Max(1, maxConcurrentConnections);
        _connectionSlots = new SemaphoreSlim(limit, limit);
        _headerReadTimeout = headerReadTimeout is { } ht && ht > TimeSpan.Zero ? ht : DefaultHeaderReadTimeout;
        _bodyReadTimeout = bodyReadTimeout is { } bt && bt > TimeSpan.Zero ? bt : DefaultBodyReadTimeout;
    }

    public IPEndPoint BoundEndPoint { get; private set; } = new(IPAddress.Loopback, 0);

    public string BaseUrl =>
        BoundEndPoint.AddressFamily == AddressFamily.InterNetworkV6
            ? $"http://[{BoundEndPoint.Address}]:{BoundEndPoint.Port}"
            : $"http://{BoundEndPoint.Address}:{BoundEndPoint.Port}";

    public void Start()
    {
        _listener.Start();
        BoundEndPoint = (IPEndPoint)_listener.LocalEndpoint;
        _acceptTask = Task.Run(() => AcceptLoopAsync(_stopCts.Token));
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _stopCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        try
        {
            _listener.Stop();
        }
        catch
        {
        }

        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var active = _activeClients.Values.ToArray();
        if (active.Length > 0)
        {
            try
            {
                await Task.WhenAll(active).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        _stopCts.Dispose();
        _connectionSlots.Dispose();
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                continue;
            }

            if (!_connectionSlots.Wait(0, CancellationToken.None))
            {
                _ = RejectOverloadedClientAsync(client);
                continue;
            }

            var id = Interlocked.Increment(ref _clientSeq);
            var task = Task.Run(() => HandleClientAsync(client, ct), CancellationToken.None);
            _activeClients[id] = task;
            _ = task.ContinueWith(
                static (_, state) =>
                {
                    if (state is ValueTuple<ConcurrentDictionary<long, Task>, long> item)
                    {
                        item.Item1.TryRemove(item.Item2, out Task? _);
                    }
                },
                (_activeClients, id),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private static async Task RejectOverloadedClientAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                using var stream = client.GetStream();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
                var ctx = new LocalHttpContext(
                    new LocalHttpRequest("", "", new Dictionary<string, string>(), new Dictionary<string, string>(), []),
                    stream);
                var payload = Encoding.UTF8.GetBytes("""{"code":"server_busy","message":"Too many concurrent connections."}""");
                await ctx.WriteJsonAsync(503, payload, cts.Token).ConfigureAwait(false);
                try
                {
                    client.Client.Shutdown(SocketShutdown.Send);
                    using var drainCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                    var discard = new byte[512];
                    while (await stream.ReadAsync(discard, drainCts.Token).ConfigureAwait(false) > 0)
                    {
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken serverCt)
    {
        try
        {
            using (client)
            {
                client.NoDelay = true;
                using var stream = client.GetStream();
                using var connCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                try
                {
                    var head = await ReadRequestHeadAsync(stream, _headerReadTimeout, connCts.Token).ConfigureAwait(false);
                    if (head.ErrorStatus is { } headError)
                    {
                        var errCtx = new LocalHttpContext(
                            new LocalHttpRequest("", "", new Dictionary<string, string>(), new Dictionary<string, string>(), []),
                            stream);
                        var msg = Encoding.UTF8.GetBytes(
                            $$"""{"code":"http_error","message":"{{head.ErrorMessage ?? "Malformed HTTP request"}}"}""");
                        await errCtx.WriteJsonAsync(headError, msg, connCts.Token).ConfigureAwait(false);
                        return;
                    }

                    // Enforce bearer authentication BEFORE reading or allocating any request body.
                    if (_bearerTokenBytes is not null && !IsAuthorized(head.Headers!, _bearerTokenBytes))
                    {
                        var authCtx = new LocalHttpContext(
                            new LocalHttpRequest(head.Method!, head.Path!, head.Query!, head.Headers!, []),
                            stream);
                        var unauthorized = Encoding.UTF8.GetBytes("""{"code":"unauthorized","message":"Missing or invalid bearer token."}""");
                        await authCtx.WriteJsonAsync(401, unauthorized, connCts.Token).ConfigureAwait(false);
                        return;
                    }

                    var bodyResult = await ReadRequestBodyAsync(stream, head.Headers!, head.Leftover!, _bodyReadTimeout, connCts.Token)
                        .ConfigureAwait(false);
                    if (bodyResult.ErrorStatus is { } bodyError)
                    {
                        var errCtx = new LocalHttpContext(
                            new LocalHttpRequest(head.Method!, head.Path!, head.Query!, head.Headers!, []),
                            stream);
                        var msg = Encoding.UTF8.GetBytes(
                            $$"""{"code":"http_error","message":"{{bodyResult.ErrorMessage ?? "Failed to read HTTP request body"}}"}""");
                        await errCtx.WriteJsonAsync(bodyError, msg, connCts.Token).ConfigureAwait(false);
                        return;
                    }

                    var request = new LocalHttpRequest(head.Method!, head.Path!, head.Query!, head.Headers!, bodyResult.Body!);
                    var ctx = new LocalHttpContext(request, stream);

                    var handling = _handler(ctx, connCts.Token);
                    if (handling.IsCompleted)
                    {
                        await handling.ConfigureAwait(false);
                        return;
                    }

                    // One request per connection. Only start reading for EOF after the entire
                    // body (including chunk framing) has been consumed.
                    var disconnect = WatchDisconnectAsync(stream, connCts);
                    try
                    {
                        await handling.ConfigureAwait(false);
                    }
                    finally
                    {
                        await connCts.CancelAsync().ConfigureAwait(false);
                        await disconnect.ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
                catch (SocketException)
                {
                }
                catch (Exception ex)
                {
                    _trace.Log("serve", $"unhandled HTTP connection error: {ex.Message}");
                }
            }
        }
        finally
        {
            try
            {
                _connectionSlots.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private static async Task WatchDisconnectAsync(NetworkStream stream, CancellationTokenSource connection)
    {
        try
        {
            var buffer = new byte[256];
            while (await stream.ReadAsync(buffer, connection.Token).ConfigureAwait(false) != 0)
            {
                // Pipelining is unsupported; extra input is not a disconnect.
            }
        }
        catch (OperationCanceledException) when (connection.IsCancellationRequested)
        {
            return;
        }
        catch (IOException)
        {
            // A reset has the same lifetime semantics as orderly EOF.
        }

        await connection.CancelAsync().ConfigureAwait(false);
    }

    private static bool IsAuthorized(Dictionary<string, string> headers, byte[] expectedToken)
    {
        if (!headers.TryGetValue("authorization", out var auth) || string.IsNullOrWhiteSpace(auth))
        {
            return false;
        }

        const string prefix = "Bearer ";
        if (!auth.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var provided = Encoding.UTF8.GetBytes(auth[prefix.Length..].Trim());
        return provided.Length == expectedToken.Length &&
               CryptographicOperations.FixedTimeEquals(provided, expectedToken);
    }

    private readonly record struct ParsedRequestHead(
        string? Method,
        string? Path,
        Dictionary<string, string>? Query,
        Dictionary<string, string>? Headers,
        byte[]? Leftover,
        int? ErrorStatus,
        string? ErrorMessage);

    private static async Task<ParsedRequestHead> ReadRequestHeadAsync(
        Stream stream,
        TimeSpan headerReadTimeout,
        CancellationToken ct)
    {
        using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        headerCts.CancelAfter(headerReadTimeout);

        var buffer = new ArrayBufferWriter<byte>(2048);
        var chunk = new byte[4096];
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            int read;
            try
            {
                read = await stream.ReadAsync(chunk, headerCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new ParsedRequestHead(null, null, null, null, null, 408, "Timed out waiting for HTTP headers.");
            }

            if (read == 0)
            {
                return new ParsedRequestHead(null, null, null, null, null, 400, "Connection closed before HTTP headers completed.");
            }

            if (buffer.WrittenCount + read > MaxHeaderBytes + 4096)
            {
                return new ParsedRequestHead(null, null, null, null, null, 431, "HTTP headers exceed 64 KiB limit.");
            }

            buffer.Write(chunk.AsSpan(0, read));
            headerEnd = IndexOfHeaderEnd(buffer.WrittenSpan);
            if (headerEnd < 0 && buffer.WrittenCount > MaxHeaderBytes)
            {
                return new ParsedRequestHead(null, null, null, null, null, 431, "HTTP headers exceed 64 KiB limit.");
            }
        }

        var headerText = Encoding.ASCII.GetString(buffer.WrittenSpan[..headerEnd]);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return new ParsedRequestHead(null, null, null, null, null, 400, "Empty HTTP request.");
        }

        var requestLine = lines[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
        {
            return new ParsedRequestHead(null, null, null, null, null, 400, "Malformed HTTP request line.");
        }

        var method = requestLine[0].ToUpperInvariant();
        var rawTarget = requestLine[1];
        string path;
        Dictionary<string, string> query;
        try
        {
            ParseTarget(rawTarget, out path, out query);
        }
        catch (UriFormatException)
        {
            return new ParsedRequestHead(null, null, null, null, null, 400, "Malformed request target.");
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers[name] = value;
        }

        var bodyStart = headerEnd + 4;
        var leftover = buffer.WrittenSpan[bodyStart..].ToArray();
        return new ParsedRequestHead(method, path, query, headers, leftover, null, null);
    }

    private static async Task<(byte[]? Body, int? ErrorStatus, string? ErrorMessage)> ReadRequestBodyAsync(
        Stream stream,
        Dictionary<string, string> headers,
        byte[] leftover,
        TimeSpan bodyReadTimeout,
        CancellationToken ct)
    {
        using var bodyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bodyCts.CancelAfter(bodyReadTimeout);

        try
        {
            if (headers.TryGetValue("transfer-encoding", out var te) &&
                te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
            {
                return await ReadChunkedBodyAsync(stream, leftover, bodyCts.Token).ConfigureAwait(false);
            }

            long contentLength = 0;
            if (headers.TryGetValue("content-length", out var clText))
            {
                if (!long.TryParse(clText, NumberStyles.Integer, CultureInfo.InvariantCulture, out contentLength) ||
                    contentLength < 0)
                {
                    return (null, 400, "Invalid Content-Length header.");
                }

                if (contentLength > MaxBodyBytes)
                {
                    return (null, 413, $"Request body exceeds {MaxBodyBytes} byte limit.");
                }
            }

            if (contentLength == 0)
            {
                return ([], null, null);
            }

            var expected = (int)contentLength;
            // Grow incrementally instead of preallocating up to 16 MiB before data arrives.
            using var bodyStream = new MemoryStream(Math.Min(expected, 16 * 1024));
            var initial = Math.Min(leftover.Length, expected);
            if (initial > 0)
            {
                bodyStream.Write(leftover, 0, initial);
            }

            var remaining = expected - initial;
            if (remaining > 0)
            {
                var scratch = new byte[Math.Min(remaining, 16 * 1024)];
                while (remaining > 0)
                {
                    var toRead = Math.Min(remaining, scratch.Length);
                    var read = await stream.ReadAsync(scratch.AsMemory(0, toRead), bodyCts.Token).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return (null, 400, "Unexpected EOF while reading HTTP request body.");
                    }

                    bodyStream.Write(scratch, 0, read);
                    remaining -= read;
                }
            }

            return (bodyStream.ToArray(), null, null);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (null, 408, "Timed out reading HTTP request body.");
        }
    }

    private static async Task<(byte[]? Body, int? ErrorStatus, string? ErrorMessage)> ReadChunkedBodyAsync(
        Stream stream,
        byte[] leftover,
        CancellationToken ct)
    {
        var raw = new List<byte>(leftover);
        var result = new MemoryStream();
        var scratch = new byte[4096];

        async Task<bool> FillMoreAsync()
        {
            var read = await stream.ReadAsync(scratch, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return false;
            }

            for (var i = 0; i < read; i++)
            {
                raw.Add(scratch[i]);
            }

            return true;
        }

        var pos = 0;
        while (true)
        {
            int crlf;
            while ((crlf = FindCrlf(raw, pos)) < 0)
            {
                if (raw.Count - pos > 1024)
                {
                    return (null, 400, "Invalid chunked encoding size line.");
                }

                if (!await FillMoreAsync().ConfigureAwait(false))
                {
                    return (null, 400, "Unexpected EOF in chunked request.");
                }
            }

            var sizeLine = Encoding.ASCII.GetString(raw.GetRange(pos, crlf - pos).ToArray());
            var semi = sizeLine.IndexOf(';');
            if (semi >= 0)
            {
                sizeLine = sizeLine[..semi];
            }

            if (!int.TryParse(sizeLine.Trim(), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var chunkSize) ||
                chunkSize < 0)
            {
                return (null, 400, "Invalid chunk size.");
            }

            pos = crlf + 2;
            if (chunkSize == 0)
            {
                return (result.ToArray(), null, null);
            }

            if (result.Length + chunkSize > MaxBodyBytes)
            {
                return (null, 413, $"Request body exceeds {MaxBodyBytes} byte limit.");
            }

            while (raw.Count - pos < chunkSize + 2)
            {
                if (!await FillMoreAsync().ConfigureAwait(false))
                {
                    return (null, 400, "Unexpected EOF in chunked payload.");
                }
            }

            result.Write(raw.GetRange(pos, chunkSize).ToArray(), 0, chunkSize);
            pos += chunkSize + 2;
        }
    }

    private static int FindCrlf(List<byte> data, int start)
    {
        for (var i = start; i + 1 < data.Count; i++)
        {
            if (data[i] == (byte)'\r' && data[i + 1] == (byte)'\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static int IndexOfHeaderEnd(ReadOnlySpan<byte> data)
    {
        for (var i = 0; i + 3 < data.Length; i++)
        {
            if (data[i] == (byte)'\r' &&
                data[i + 1] == (byte)'\n' &&
                data[i + 2] == (byte)'\r' &&
                data[i + 3] == (byte)'\n')
            {
                return i;
            }
        }

        return -1;
    }

    private static void ParseTarget(string rawTarget, out string path, out Dictionary<string, string> query)
    {
        query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var qIndex = rawTarget.IndexOf('?');
        var rawPath = qIndex >= 0 ? rawTarget[..qIndex] : rawTarget;
        path = Uri.UnescapeDataString(rawPath);
        if (qIndex < 0 || qIndex + 1 >= rawTarget.Length)
        {
            return;
        }

        var pairs = rawTarget[(qIndex + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries);
        foreach (var pair in pairs)
        {
            var eq = pair.IndexOf('=');
            if (eq < 0)
            {
                query[Uri.UnescapeDataString(pair)] = string.Empty;
            }
            else
            {
                var key = Uri.UnescapeDataString(pair[..eq]);
                var val = Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' '));
                query[key] = val;
            }
        }
    }
}
