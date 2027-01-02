using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Wait.Tests.Support;

/// <summary>
/// Minimal local HTTP/1.1 server (TcpListener-based, no admin URL ACL needed) that scripts
/// OpenAI-completions SSE responses for integration tests.
/// </summary>
public sealed class FakeModelServer : IAsyncDisposable
{
    public sealed record RecordedRequest(string Method, string Path, string Body);

    private sealed record SseScript(
        string[] Chunks,
        Action<int>? AfterChunk = null,
        Func<int, CancellationToken, Task>? AfterChunkAsync = null);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;
    private readonly Queue<SseScript> _queuedSse = new();
    private readonly Lock _gate = new();

    public int Port { get; }
    public string BaseUrl => $"http://127.0.0.1:{Port}/v1";
    public List<RecordedRequest> Requests { get; } = [];

    /// <summary>
    /// Optional conditional responder invoked with the request body before the queued SSE scripts;
    /// returning a non-null SSE body serves that response without consuming the queue (lets
    /// concurrent subagent requests be matched deterministically by their task text).
    /// </summary>
    public Func<string, string?>? BodyResponder { get; set; }

    public FakeModelServer()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public void EnqueueSse(string sseBody)
    {
        lock (_gate)
        {
            _queuedSse.Enqueue(new SseScript([sseBody]));
        }
    }

    public void ClearQueuedSse()
    {
        lock (_gate)
        {
            _queuedSse.Clear();
        }
    }

    /// <summary>
    /// Enqueues an SSE response delivered as separate flushed chunks. <paramref name="afterChunk"/>
    /// runs after chunk <c>i</c> is flushed, letting a test advance a manual TimeProvider between
    /// streamed deltas without real sleeps.
    /// </summary>
    public void EnqueueSseChunks(string[] chunks, Action<int>? afterChunk = null)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        lock (_gate)
        {
            _queuedSse.Enqueue(new SseScript(chunks, afterChunk));
        }
    }

    /// <summary>
    /// Enqueues chunked SSE frames with an async gate after each flushed chunk so tests can
    /// hold a response open deterministically without sleeps.
    /// </summary>
    public void EnqueueSseChunksAsync(string[] chunks, Func<int, CancellationToken, Task> afterChunkAsync)
    {
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(afterChunkAsync);
        lock (_gate)
        {
            _queuedSse.Enqueue(new SseScript(chunks, AfterChunkAsync: afterChunkAsync));
        }
    }

    public static string Sse(params string[] dataLines) =>
        string.Concat(dataLines.Select(d => $"data: {d}\n\n")) + "data: [DONE]\n\n";

    public static string TextResponse(string text, int? promptTokens = null, int completionTokens = 5)
    {
        var delta = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            @object = "chat.completion.chunk",
            choices = new[] { new { index = 0, delta = new { content = text }, finish_reason = (string?)null } },
        });
        var finish = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = new[] { new { index = 0, delta = new { }, finish_reason = "stop" } },
        });
        var usage = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = promptTokens ?? -1, completion_tokens = completionTokens },
        });
        return Sse(delta, finish, usage);
    }

    public static string ToolCallResponse(string callId, string toolName, string argumentsJson, int? promptTokens = null)
    {
        var call = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = new[]
            {
                new
                {
                    index = 0,
                    delta = new
                    {
                        tool_calls = new[]
                        {
                            new
                            {
                                index = 0,
                                id = callId,
                                type = "function",
                                function = new { name = toolName, arguments = argumentsJson },
                            },
                        },
                    },
                    finish_reason = (string?)null,
                },
            },
        });
        var finish = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = new[] { new { index = 0, delta = new { }, finish_reason = "tool_calls" } },
        });
        var usage = JsonSerializer.Serialize(new
        {
            id = "chatcmpl-test",
            choices = Array.Empty<object>(),
            usage = new { prompt_tokens = promptTokens ?? -1, completion_tokens = 8 },
        });
        return Sse(call, finish, usage);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var reader = new StreamReader(stream, new UTF8Encoding(false), false, 8192, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                if (string.IsNullOrEmpty(requestLine))
                {
                    return;
                }

                var parts = requestLine.Split(' ');
                var method = parts.Length > 0 ? parts[0] : "GET";
                var path = parts.Length > 1 ? parts[1] : "/";

                var contentLength = 0;
                string? line;
                while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().ConfigureAwait(false)))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(line["Content-Length:".Length..].Trim(), out var parsedLength))
                    {
                        contentLength = parsedLength;
                    }
                }

                var body = string.Empty;
                if (contentLength > 0)
                {
                    var buffer = new char[contentLength];
                    var read = 0;
                    while (read < contentLength)
                    {
                        var n = await reader.ReadAsync(buffer.AsMemory(read, contentLength - read)).ConfigureAwait(false);
                        if (n <= 0)
                        {
                            break;
                        }

                        read += n;
                    }

                    body = new string(buffer, 0, read);
                }

                lock (_gate)
                {
                    Requests.Add(new RecordedRequest(method, path, body));
                }

                if (method == "POST" && path.EndsWith("/chat/completions", StringComparison.Ordinal))
                {
                    var custom = BodyResponder?.Invoke(body);
                    SseScript script;
                    lock (_gate)
                    {
                        script = custom is not null
                            ? new SseScript([custom])
                            : _queuedSse.Count > 0 ? _queuedSse.Dequeue() : new SseScript([TextResponse("")]);
                    }

                    const string placeholder = "\"prompt_tokens\":-1";
                    var payloads = new byte[script.Chunks.Length][];
                    var totalLength = 0;
                    for (var i = 0; i < script.Chunks.Length; i++)
                    {
                        var chunk = script.Chunks[i];
                        if (chunk.Contains(placeholder, StringComparison.Ordinal))
                        {
                            // Approximate real provider usage from the request body (ascii ≈ 4 chars/token).
                            var approx = Math.Max(1, body.Length / 4);
                            chunk = chunk.Replace(placeholder, $"\"prompt_tokens\":{approx}", StringComparison.Ordinal);
                        }

                        payloads[i] = Encoding.UTF8.GetBytes(chunk);
                        totalLength += payloads[i].Length;
                    }

                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {totalLength}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header).ConfigureAwait(false);
                    for (var i = 0; i < payloads.Length; i++)
                    {
                        await stream.WriteAsync(payloads[i]).ConfigureAwait(false);
                        await stream.FlushAsync().ConfigureAwait(false);
                        script.AfterChunk?.Invoke(i);
                        if (script.AfterChunkAsync is not null)
                        {
                            await script.AfterChunkAsync(i, _cts.Token).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    var payload = Encoding.UTF8.GetBytes("{\"data\":[]}");
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 404 Not Found\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header).ConfigureAwait(false);
                    await stream.WriteAsync(payload).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                // Best-effort test server.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            _listener.Stop();
        }
        catch
        {
        }

        try
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }

        _cts.Dispose();
    }
}
