using System.Buffers;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Wait.Cli.Platform;
using Wait.Cli.Transport;

namespace Wait.Cli.Tools.Mcp;

/// <summary>
/// MCP stdio transport: NDJSON over a supervised child process. Requests carry incrementing
/// ids; a background read loop dispatches responses and ignores server notifications.
/// </summary>
public sealed class StdioMcpClient : IMcpTransport
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly byte[] Newline = [(byte)'\n'];

    private readonly IChildProcess _process;
    private readonly TraceLogger _trace;
    private readonly ConcurrentDictionary<long, PendingRequest> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _readCts = new();
    private readonly Task _readTask;
    private readonly Task? _stderrTask;
    private long _nextId;
    private volatile bool _closed;
    private int _disposed;

    public StdioMcpClient(IChildProcess process, TraceLogger trace)
    {
        _process = process;
        _trace = trace;
        _readTask = Task.Run(ReadLoopAsync);
        try
        {
            _stderrTask = Task.Run(DrainStderrAsync);
        }
        catch
        {
            _stderrTask = null;
        }
    }

    public bool IsAlive => !_closed && _disposed == 0 && !_process.HasExited;

    /// <summary>Starts the configured stdio server through the platform process runner.</summary>
    public static StdioMcpClient Start(McpServerSpec spec, IProcessRunner runner, TraceLogger trace)
    {
        if (spec.Args.Count == 0 || string.IsNullOrWhiteSpace(spec.Args[0]))
        {
            throw new McpTransportException($"MCP server '{spec.Name}' has no command configured.");
        }

        var arguments = new string[Math.Max(0, spec.Args.Count - 1)];
        for (var i = 1; i < spec.Args.Count; i++)
        {
            arguments[i - 1] = spec.Args[i];
        }

        IChildProcess process;
        try
        {
            process = runner.StartProcess(
                spec.Args[0],
                arguments,
                workingDirectory: spec.Cwd,
                environment: spec.Environment.Count == 0 ? null : spec.Environment);
        }
        catch (Exception ex)
        {
            throw new McpTransportException($"Failed to start MCP server '{spec.Name}': {ex.Message}", ex);
        }

        return new StdioMcpClient(process, trace);
    }

    public async Task<JsonElement> RequestAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        if (!IsAlive)
        {
            throw new McpTransportException("MCP stdio server is not running.");
        }

        var id = Interlocked.Increment(ref _nextId);
        var pending = new PendingRequest();
        _pending[id] = pending;

        // Re-check after publishing the pending entry: the read loop may have hit EOF and
        // failed all pending requests just before this entry was added.
        if (_closed)
        {
            _pending.TryRemove(id, out _);
            throw new McpTransportException("MCP stdio server is not running.");
        }

        try
        {
            await SendMessageAsync(id, method, parameters, pending, ct).ConfigureAwait(false);
            return await pending.Tcs.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
    }

    public async Task NotifyAsync(string method, JsonElement? parameters, CancellationToken ct)
    {
        if (!IsAlive)
        {
            throw new McpTransportException("MCP stdio server is not running.");
        }

        await SendMessageAsync(null, method, parameters, pending: null, ct).ConfigureAwait(false);
    }

    private async Task SendMessageAsync(
        long? id,
        string method,
        JsonElement? parameters,
        PendingRequest? pending,
        CancellationToken ct)
    {
        var buffer = McpJson.BuildRequest(id, method, parameters);

        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_closed)
            {
                throw new McpTransportException("MCP stdio server is not running.");
            }

            if (_trace.IsEnabled)
            {
                _trace.Log("mcp:out", Encoding.UTF8.GetString(buffer.WrittenSpan));
            }

            try
            {
                var stdin = _process.StandardInput;
                // From this point on the request may have reached the server; failures below
                // must not be classified as "never sent".
                pending?.MarkSent();
                await stdin.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
                await stdin.WriteAsync(Newline, ct).ConfigureAwait(false);
                await stdin.FlushAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or NotSupportedException)
            {
                _closed = true;
                throw new McpTransportException(
                    $"Failed to write to MCP stdio server: {ex.Message}",
                    ex,
                    pending?.Sent ?? false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private const int MaxStdoutLineBytes = 16 * 1024 * 1024;
    private const int MaxStderrLineBytes = 16 * 1024;

    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        try
        {
            var chunk = new byte[8192];
            var lineBuffer = new ArrayBufferWriter<byte>(1024);
            while (!_readCts.IsCancellationRequested)
            {
                var read = await _process.StandardOutput.ReadAsync(chunk, _readCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    if (lineBuffer.WrittenCount > 0)
                    {
                        ProcessStdoutLine(lineBuffer.WrittenSpan);
                        lineBuffer.Clear();
                    }

                    break;
                }

                var offset = 0;
                while (offset < read)
                {
                    var slice = chunk.AsSpan(offset, read - offset);
                    var nl = slice.IndexOf((byte)'\n');
                    if (nl < 0)
                    {
                        if (lineBuffer.WrittenCount + slice.Length > MaxStdoutLineBytes)
                        {
                            throw new InvalidDataException(
                                $"MCP stdio message exceeded the {MaxStdoutLineBytes} byte line limit.");
                        }

                        lineBuffer.Write(slice);
                        break;
                    }

                    if (lineBuffer.WrittenCount + nl > MaxStdoutLineBytes)
                    {
                        throw new InvalidDataException(
                            $"MCP stdio message exceeded the {MaxStdoutLineBytes} byte line limit.");
                    }

                    lineBuffer.Write(slice[..nl]);
                    ProcessStdoutLine(lineBuffer.WrittenSpan);
                    if (lineBuffer.Capacity > 64 * 1024)
                    {
                        lineBuffer = new ArrayBufferWriter<byte>(1024);
                    }
                    else
                    {
                        lineBuffer.Clear();
                    }

                    offset += nl + 1;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            failure = ex;
            _trace.Log("mcp", $"stdio read loop failed: {ex.Message}");
        }
        finally
        {
            _closed = true;
            var reason = failure is null
                ? "MCP stdio server closed its stdout."
                : $"MCP stdio read failed: {failure.Message}";
            FailAll(reason, failure);
        }
    }

    private void ProcessStdoutLine(ReadOnlySpan<byte> rawLine)
    {
        if (rawLine.Length > 0 && rawLine[^1] == (byte)'\r')
        {
            rawLine = rawLine[..^1];
        }

        if (rawLine.Length == 0)
        {
            return;
        }

        var line = Utf8NoBom.GetString(rawLine);
        if (_trace.IsEnabled)
        {
            _trace.Log("mcp:in", line);
        }

        HandleLine(line);
    }

    private async Task DrainStderrAsync()
    {
        try
        {
            var chunk = new byte[4096];
            var lineBuffer = new ArrayBufferWriter<byte>(512);
            var truncated = false;
            while (!_readCts.IsCancellationRequested)
            {
                var read = await _process.StandardError.ReadAsync(chunk, _readCts.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    if (lineBuffer.WrittenCount > 0)
                    {
                        LogStderrLine(lineBuffer.WrittenSpan, truncated);
                    }

                    break;
                }

                var offset = 0;
                while (offset < read)
                {
                    var slice = chunk.AsSpan(offset, read - offset);
                    var nl = slice.IndexOf((byte)'\n');
                    var segment = nl < 0 ? slice : slice[..nl];
                    var remaining = MaxStderrLineBytes - lineBuffer.WrittenCount;
                    if (remaining > 0)
                    {
                        var toCopy = Math.Min(remaining, segment.Length);
                        lineBuffer.Write(segment[..toCopy]);
                        if (toCopy < segment.Length)
                        {
                            truncated = true;
                        }
                    }
                    else if (segment.Length > 0)
                    {
                        truncated = true;
                    }

                    if (nl < 0)
                    {
                        break;
                    }

                    LogStderrLine(lineBuffer.WrittenSpan, truncated);
                    lineBuffer.Clear();
                    truncated = false;
                    offset += nl + 1;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
        catch (NotSupportedException)
        {
        }
    }

    private void LogStderrLine(ReadOnlySpan<byte> rawLine, bool truncated)
    {
        if (rawLine.Length > 0 && rawLine[^1] == (byte)'\r')
        {
            rawLine = rawLine[..^1];
        }

        if (rawLine.Length == 0 || !_trace.IsEnabled)
        {
            return;
        }

        var line = Utf8NoBom.GetString(rawLine);
        _trace.Log("mcp:stderr", truncated ? line + " [truncated]" : line);
    }

    private void HandleLine(string line)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException)
        {
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            var hasId = root.TryGetProperty("id", out var idElement) &&
                        (idElement.ValueKind is JsonValueKind.Number or JsonValueKind.String);
            var hasMethod = root.TryGetProperty("method", out var methodElement) &&
                            methodElement.ValueKind == JsonValueKind.String;

            if (hasMethod)
            {
                if (hasId)
                {
                    // Server-initiated request (roots/list, sampling, ...): answer with an error
                    // so the server does not block waiting on us.
                    _ = RespondMethodNotFoundAsync(idElement.Clone(), _readCts.Token);
                }

                return;
            }

            if (!hasId || idElement.ValueKind != JsonValueKind.Number || !idElement.TryGetInt64(out var id))
            {
                return;
            }

            if (!_pending.TryRemove(id, out var pending))
            {
                return;
            }

            if (McpJson.TryReadProtocolError(root, out var protocolError))
            {
                pending.Tcs.TrySetException(protocolError);
                return;
            }

            if (root.TryGetProperty("result", out var resultElement))
            {
                pending.Tcs.TrySetResult(resultElement.Clone());
            }
            else
            {
                pending.Tcs.TrySetResult(McpJson.Null);
            }
        }
    }

    private async Task RespondMethodNotFoundAsync(JsonElement id, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var buffer = McpJson.BuildMethodNotFoundResponse(id);

            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_closed)
                {
                    return;
                }

                var stdin = _process.StandardInput;
                await stdin.WriteAsync(buffer.WrittenMemory, ct).ConfigureAwait(false);
                await stdin.WriteAsync(Newline, ct).ConfigureAwait(false);
                await stdin.FlushAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch
        {
            // Best effort only; the server may already be gone.
        }
    }

    private void FailAll(string reason, Exception? failure)
    {
        foreach (var key in _pending.Keys.ToArray())
        {
            if (_pending.TryRemove(key, out var pending))
            {
                var exception = new McpTransportException(reason, failure, pending.Sent);
                pending.Tcs.TrySetException(exception);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _closed = true;
        try
        {
            _readCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        FailAll("MCP stdio transport disposed.", failure: null);

        try
        {
            _process.Kill();
        }
        catch
        {
            // Already exited.
        }

        try
        {
            await _process.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
            // Best effort cleanup.
        }

        try
        {
            await _readTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Read loop did not converge in time; disposal proceeds.
        }

        if (_stderrTask is not null)
        {
            try
            {
                await _stderrTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        var readDone = _readTask.IsCompleted;
        var stderrDone = _stderrTask is null || _stderrTask.IsCompleted;
        if (readDone && stderrDone)
        {
            try
            {
                _readCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        else
        {
            var waitAll = _stderrTask is null ? _readTask : Task.WhenAll(_readTask, _stderrTask);
            _ = waitAll.ContinueWith(
                static (_, state) =>
                {
                    try
                    {
                        ((CancellationTokenSource)state!).Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                },
                _readCts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    private sealed class PendingRequest
    {
        private int _sent;

        public TaskCompletionSource<JsonElement> Tcs { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool Sent => Volatile.Read(ref _sent) != 0;

        public void MarkSent() => Volatile.Write(ref _sent, 1);
    }
}
