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
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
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
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        // Re-check after publishing the pending entry: the read loop may have hit EOF and
        // failed all pending requests just before this entry was added.
        if (_closed)
        {
            _pending.TryRemove(id, out _);
            throw new McpTransportException("MCP stdio server is not running.");
        }

        try
        {
            await SendMessageAsync(id, method, parameters, ct).ConfigureAwait(false);
            return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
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

        await SendMessageAsync(null, method, parameters, ct).ConfigureAwait(false);
    }

    private async Task SendMessageAsync(long? id, string method, JsonElement? parameters, CancellationToken ct)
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
                throw new McpTransportException($"Failed to write to MCP stdio server: {ex.Message}", ex);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        Exception? failure = null;
        try
        {
            using var reader = new StreamReader(
                _process.StandardOutput,
                Utf8NoBom,
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 8192,
                leaveOpen: true);

            while (!_readCts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_readCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                if (_trace.IsEnabled)
                {
                    _trace.Log("mcp:in", line);
                }

                HandleLine(line);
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
            FailAll(new McpTransportException(reason, failure));
        }
    }

    private async Task DrainStderrAsync()
    {
        try
        {
            using var reader = new StreamReader(
                _process.StandardError,
                Utf8NoBom,
                detectEncodingFromByteOrderMarks: false,
                bufferSize: 4096,
                leaveOpen: true);
            while (!_readCts.IsCancellationRequested)
            {
                var line = await reader.ReadLineAsync(_readCts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (_trace.IsEnabled)
                {
                    _trace.Log("mcp:stderr", line);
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

            if (!_pending.TryRemove(id, out var tcs))
            {
                return;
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
                tcs.TrySetException(new McpProtocolException(code, message, data));
                return;
            }

            if (root.TryGetProperty("result", out var resultElement))
            {
                tcs.TrySetResult(resultElement.Clone());
            }
            else
            {
                tcs.TrySetResult(McpJson.Null);
            }
        }
    }

    private async Task RespondMethodNotFoundAsync(JsonElement id, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            var buffer = new ArrayBufferWriter<byte>(128);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WritePropertyName("id");
                id.WriteTo(writer);
                writer.WritePropertyName("error");
                writer.WriteStartObject();
                writer.WriteNumber("code", -32601);
                writer.WriteString("message", "Method not found");
                writer.WriteEndObject();
                writer.WriteEndObject();
            }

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

    private void FailAll(Exception exception)
    {
        foreach (var key in _pending.Keys.ToArray())
        {
            if (_pending.TryRemove(key, out var tcs))
            {
                tcs.TrySetException(exception);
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

        FailAll(new McpTransportException("MCP stdio transport disposed."));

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

        _writeLock.Dispose();
        _readCts.Dispose();
    }
}
