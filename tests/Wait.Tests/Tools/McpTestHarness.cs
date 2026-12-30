using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Protocol;
using Wait.Cli.Tools;

namespace Wait.Tests.Tools;

internal sealed class ChannelStream : Stream
{
    private readonly Channel<byte[]> _inbound;
    private readonly Channel<byte[]>? _outbound;
    private byte[]? _current;
    private int _offset;

    public ChannelStream(Channel<byte[]> inbound, Channel<byte[]>? outbound)
    {
        _inbound = inbound;
        _outbound = outbound;
    }

    public override bool CanRead => true;
    public override bool CanWrite => true;
    public override bool CanSeek => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush()
    {
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (_current is not null && _offset < _current.Length)
            {
                var count = Math.Min(buffer.Length, _current.Length - _offset);
                _current.AsSpan(_offset, count).CopyTo(buffer.Span);
                _offset += count;
                return count;
            }

            _current = null;
            _offset = 0;

            bool available;
            try
            {
                available = await _inbound.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return 0;
            }

            if (!available)
            {
                return 0;
            }

            if (_inbound.Reader.TryRead(out var chunk))
            {
                _current = chunk;
                _offset = 0;
            }
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) =>
        ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_outbound is null || !_outbound.Writer.TryWrite(buffer.ToArray()))
        {
            throw new IOException("Pipe is closed.");
        }

        return ValueTask.CompletedTask;
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (_outbound is null || !_outbound.Writer.TryWrite(buffer.AsSpan(offset, count).ToArray()))
        {
            throw new IOException("Pipe is closed.");
        }
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

internal sealed class FakeChildProcess : IChildProcess
{
    private static int _nextPid = 1000;

    private readonly Channel<byte[]> _clientToServer = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte[]> _serverToClient = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte[]> _stderr = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte[]> _unusedIn = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<byte[]> _unusedIn2 = Channel.CreateUnbounded<byte[]>();
    private readonly TaskCompletionSource _exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _killCount;
    private int _exited;
    private int _disposed;

    public FakeChildProcess()
    {
        ProcessId = Interlocked.Increment(ref _nextPid);
        StandardInput = new ChannelStream(_unusedIn, _clientToServer);
        StandardOutput = new ChannelStream(_serverToClient, null);
        StandardError = new ChannelStream(_stderr, null);
        ServerInput = new ChannelStream(_clientToServer, null);
        ServerOutput = new ChannelStream(_unusedIn2, _serverToClient);
    }

    public int ProcessId { get; }
    public Stream StandardInput { get; }
    public Stream StandardOutput { get; }
    public Stream StandardError { get; }
    public ChannelStream ServerInput { get; }
    public ChannelStream ServerOutput { get; }

    public int KillCount => Volatile.Read(ref _killCount);
    public bool Killed => KillCount > 0;
    public bool Disposed => Volatile.Read(ref _disposed) != 0;
    public bool HasExited => Killed || Volatile.Read(ref _exited) != 0;
    public int? ExitCode => HasExited ? 0 : null;

    public void SimulateExit()
    {
        Volatile.Write(ref _exited, 1);
        CompletePipes();
        _exit.TrySetResult();
    }

    public void Kill()
    {
        Interlocked.Increment(ref _killCount);
        Volatile.Write(ref _exited, 1);
        CompletePipes();
        _exit.TrySetResult();
    }

    public Task WaitForExitAsync(CancellationToken ct) => _exit.Task.WaitAsync(ct);

    public ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _disposed, 1);
        CompletePipes();
        return ValueTask.CompletedTask;
    }

    public async Task WriteServerLineAsync(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await ServerOutput.WriteAsync(bytes).ConfigureAwait(false);
        await ServerOutput.FlushAsync().ConfigureAwait(false);
    }

    private void CompletePipes()
    {
        _clientToServer.Writer.TryComplete();
        _serverToClient.Writer.TryComplete();
        _stderr.Writer.TryComplete();
    }
}

internal sealed class FakeProcessRunner : IProcessRunner
{
    private readonly Func<FakeChildProcess, int, Task> _script;
    private readonly List<FakeChildProcess> _processes = new();

    public FakeProcessRunner(Func<FakeChildProcess, int, Task> script)
    {
        _script = script;
    }

    public int StartCount
    {
        get
        {
            lock (_processes)
            {
                return _processes.Count;
            }
        }
    }

    public IReadOnlyList<FakeChildProcess> Processes
    {
        get
        {
            lock (_processes)
            {
                return _processes.ToArray();
            }
        }
    }

    public List<(string FileName, string[] Args, IReadOnlyDictionary<string, string>? Environment)> Starts { get; } = new();

    public IChildProcess StartProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var process = new FakeChildProcess();
        int index;
        lock (_processes)
        {
            _processes.Add(process);
            index = _processes.Count - 1;
            Starts.Add((fileName, arguments.ToArray(), environment is null ? null : new Dictionary<string, string>(environment)));
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await _script(process, index).ConfigureAwait(false);
            }
            catch
            {
                // Test script ended (process killed/disposed).
            }
        });
        return process;
    }

    public Task<ProcessRunResult> RunShellAsync(
        ShellPlan shell,
        string command,
        string? workingDirectory,
        CancellationToken ct,
        int? timeoutMs = null,
        Action<string>? onStdout = null,
        Action<string>? onStderr = null) => throw new NotSupportedException();
}

internal static class TestStdioServer
{
    public static async Task RunAsync(
        FakeChildProcess process,
        Func<int, string, JsonElement?, JsonElement?, string?> handler)
    {
        var reader = new StreamReader(
            process.ServerInput,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            detectEncodingFromByteOrderMarks: false,
            bufferSize: 4096,
            leaveOpen: true);
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement.Clone();
                var method = root.TryGetProperty("method", out var methodElement)
                    ? methodElement.GetString() ?? string.Empty
                    : string.Empty;
                JsonElement? id = root.TryGetProperty("id", out var idElement) ? idElement : null;
                JsonElement? parameters = root.TryGetProperty("params", out var paramsElement) ? paramsElement : null;

                var response = handler(0, method, parameters, id);
                if (response is not null)
                {
                    await process.WriteServerLineAsync(response).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // Connection torn down.
        }
    }

    public static string Result(JsonElement? id, string resultJson) =>
        "{\"jsonrpc\":\"2.0\",\"id\":" +
        (id.HasValue ? id.Value.GetRawText() : "null") +
        ",\"result\":" + resultJson + "}";

    public static string Error(JsonElement? id, int code, string message) =>
        "{\"jsonrpc\":\"2.0\",\"id\":" +
        (id.HasValue ? id.Value.GetRawText() : "null") +
        ",\"error\":{\"code\":" + code + ",\"message\":\"" + message + "\"}}";
}

internal sealed record CapturedHttpRequest(
    string Method,
    string Url,
    string? Body,
    IReadOnlyDictionary<string, string> Headers);

internal sealed class FakeHttpHandler : HttpMessageHandler
{
    private readonly Func<CapturedHttpRequest, HttpResponseMessage> _responder;
    private readonly List<CapturedHttpRequest> _requests = new();

    public FakeHttpHandler(Func<CapturedHttpRequest, HttpResponseMessage> responder)
    {
        _responder = responder;
    }

    public IReadOnlyList<CapturedHttpRequest> Requests
    {
        get
        {
            lock (_requests)
            {
                return _requests.ToArray();
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null
            ? null
            : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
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

        var captured = new CapturedHttpRequest(request.Method.Method, request.RequestUri!.ToString(), body, headers);
        lock (_requests)
        {
            _requests.Add(captured);
        }

        return _responder(captured);
    }
}

internal static class McpTestData
{
    public static OmpCompatSnapshot EmptyCompat() =>
        new(null, null, [], [], new Dictionary<string, OmpMcpEntry>());

    public static ToolInvocation Invocation(string argsJson = "{}") => new()
    {
        CallId = "call-1",
        Arguments = JsonDocument.Parse(argsJson).RootElement.Clone(),
        SessionId = "session-1",
        Cwd = ".",
        LogsDirectory = ".",
    };

    public static HttpResponseMessage JsonResponse(string json, string? sessionId = null, HttpStatusCode status = HttpStatusCode.OK)
    {
        var response = new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
        if (sessionId is not null)
        {
            response.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        return response;
    }

    public static HttpResponseMessage SseResponse(string sse, string? sessionId = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        };
        if (sessionId is not null)
        {
            response.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        return response;
    }

    public static HttpResponseMessage EmptyResponse(HttpStatusCode status = HttpStatusCode.Accepted) =>
        new(status) { Content = new StringContent(string.Empty) };
}
