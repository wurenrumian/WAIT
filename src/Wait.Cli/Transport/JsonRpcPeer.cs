using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Wait.Cli.Protocol;

namespace Wait.Cli.Transport;

public sealed class JsonRpcException : Exception
{
    public int Code { get; }
    public JsonElement? ErrorData { get; }

    public JsonRpcException(int code, string message, JsonElement? errorData = null)
        : base(message)
    {
        Code = code;
        ErrorData = errorData;
    }
}

public sealed record JsonRpcInboundResponse(
    JsonElement? Result,
    JsonRpcErrorObject? Error);

/// <summary>
/// Full-duplex JSON-RPC 2.0 peer.
/// The stdin reader loop never awaits request handlers, so reverse requests (e.g. session/request_permission)
/// can be answered or interrupted by session/cancel without deadlocking. Closing (stdin EOF, caller
/// cancellation, or an outbound stdout write failure) is idempotent: pending outbound requests are
/// cancelled, handlers observe cancellation, and <see cref="Closed"/>/<see cref="ClosedToken"/> fire.
/// </summary>
public sealed class JsonRpcPeer : IDisposable
{
    private readonly IFrameTransport _transport;
    private readonly ITraceSink _trace;
    private readonly Func<string, JsonElement?, CancellationToken, Task<JsonElement>> _onRequest;
    private readonly Action<string, JsonElement?> _onNotification;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonRpcInboundResponse>> _pendingOutbound = new();
    private readonly ConcurrentDictionary<long, Task> _inflightInbound = new();
    private readonly CancellationTokenSource _closedCts = new();
    private readonly TaskCompletionSource _closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? _closeError;
    private int _closed;
    private long _nextOutboundId;
    private long _nextInboundKey;

    public JsonRpcPeer(
        NdjsonTransport transport,
        TraceLogger trace,
        Func<string, JsonElement?, CancellationToken, Task<JsonElement>> onRequest,
        Action<string, JsonElement?> onNotification)
        : this(
            new NdjsonFrameTransport(transport),
            new TraceLoggerTraceSink(trace),
            onRequest,
            onNotification)
    {
    }

    public JsonRpcPeer(
        IFrameTransport transport,
        ITraceSink trace,
        Func<string, JsonElement?, CancellationToken, Task<JsonElement>> onRequest,
        Action<string, JsonElement?> onNotification)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(trace);
        ArgumentNullException.ThrowIfNull(onRequest);
        ArgumentNullException.ThrowIfNull(onNotification);
        _transport = transport;
        _trace = trace;
        _onRequest = onRequest;
        _onNotification = onNotification;

        // A broken stdout pipe must unwind the peer like a normal close, never crash the process.
        _ = _transport.Faulted.ContinueWith(
            static (task, state) =>
            {
                var peer = (JsonRpcPeer)state!;
                var fault = task.IsCompletedSuccessfully ? task.Result : null;
                if (fault is not null)
                {
                    peer.MarkClosed(fault);
                }
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>Fires exactly once when the peer closes (stdin EOF, stdout failure or cancellation).</summary>
    public event Action? Closed;

    /// <summary>Canceled when the peer closes; handlers receive a linked token and unwind promptly.</summary>
    public CancellationToken ClosedToken => _closedCts.Token;

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    /// <summary>Non-null when the peer closed because of a transport/write failure.</summary>
    public Exception? CloseError => Volatile.Read(ref _closeError);

    public void Dispose()
    {
        // _closedCts has no OS handle and concurrent senders/handlers still read its Token;
        // disposing it here would surface ObjectDisposedException on the close path.
        MarkClosed(null);
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _closedCts.Token);
        var peerCt = linked.Token;
        var readTask = ReadLoopAsync(peerCt);
        try
        {
            await Task.WhenAny(readTask, _closedTcs.Task).ConfigureAwait(false);
            if (readTask.IsCompleted)
            {
                try
                {
                    await readTask.ConfigureAwait(false);
                }
                catch
                {
                    // ReadLoopAsync already logs transport errors.
                }
            }
        }
        finally
        {
            MarkClosed(null);
            CancelPendingOutbound();
        }

        // Best-effort bounded drain of in-flight reverse/inbound request handlers. Their tokens
        // were linked to the closed CTS, so cooperative handlers settle quickly.
        var remaining = _inflightInbound.Values.ToArray();
        if (remaining.Length > 0)
        {
            try
            {
                await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort drain on shutdown.
            }
        }

        if (!readTask.IsCompleted)
        {
            _ = readTask.ContinueWith(
                static t => _ = t.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    public async Task<TResult> SendRequestAsync<TParams, TResult>(
        string method,
        TParams parameters,
        JsonTypeInfo<TParams> paramsTypeInfo,
        JsonTypeInfo<TResult> resultTypeInfo,
        CancellationToken ct = default)
    {
        if (IsClosed)
        {
            throw new OperationCanceledException("JSON-RPC peer is closed.", _closedCts.Token);
        }

        var numericId = Interlocked.Increment(ref _nextOutboundId);
        var idString = $"w8-{numericId}";

        var tcs = new TaskCompletionSource<JsonRpcInboundResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pendingOutbound.TryAdd(idString, tcs))
        {
            throw new InvalidOperationException($"Duplicate outbound JSON-RPC id: {idString}");
        }

        try
        {
            // Close can race between the IsClosed check above and TryAdd. If MarkClosed already
            // swept pending requests, this entry would never be cancelled: detect and unwind it.
            if (IsClosed)
            {
                _pendingOutbound.TryRemove(idString, out _);
                throw new OperationCanceledException("JSON-RPC peer is closed.", _closedCts.Token);
            }

            var frame = BuildRequestFrame(idString, method, parameters, paramsTypeInfo);
            try
            {
                await _transport.SendUtf8FrameAsync(frame, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TransportClosedException or IOException or ObjectDisposedException or System.Threading.Channels.ChannelClosedException)
            {
                MarkClosed(ex);
                throw new OperationCanceledException("JSON-RPC peer closed while sending request.", ex, _closedCts.Token);
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, ClosedToken);
            var response = await tcs.Task.WaitAsync(linked.Token).ConfigureAwait(false);
            if (response.Error is not null)
            {
                throw new JsonRpcException(response.Error.Code, response.Error.Message, response.Error.Data);
            }

            if (response.Result is null)
            {
                throw new JsonRpcException(-32603, $"Empty result for outbound request {method}.");
            }

            var typed = response.Result.Value.Deserialize(resultTypeInfo);
            return typed ?? throw new JsonRpcException(-32603, $"Failed to deserialize result for {method}.");
        }
        finally
        {
            _pendingOutbound.TryRemove(idString, out _);
        }
    }

    public ValueTask SendNotificationAsync<TParams>(
        string method,
        TParams parameters,
        JsonTypeInfo<TParams> paramsTypeInfo,
        CancellationToken ct = default)
    {
        // Non-async wrapper so the closed fast path completes without allocating a state machine.
        if (IsClosed)
        {
            return ValueTask.CompletedTask;
        }

        return SendNotificationCoreAsync(method, parameters, paramsTypeInfo, ct);
    }

    private async ValueTask SendNotificationCoreAsync<TParams>(
        string method,
        TParams parameters,
        JsonTypeInfo<TParams> paramsTypeInfo,
        CancellationToken ct)
    {
        var frame = BuildNotificationFrame(method, parameters, paramsTypeInfo);
        await SendFrameSafeAsync(frame, ct).ConfigureAwait(false);
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var line in _transport.ReadUtf8LinesAsync(ct).ConfigureAwait(false))
            {
                if (ct.IsCancellationRequested || IsClosed)
                {
                    break;
                }

                DispatchLine(line, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal close/cancellation.
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            _trace.Log("warn", $"stdin read loop ended: {ex.Message}");
            MarkClosed(ex);
        }
        finally
        {
            MarkClosed(null);
        }
    }

    private void MarkClosed(Exception? error)
    {
        if (error is not null)
        {
            Interlocked.CompareExchange(ref _closeError, error, null);
        }

        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }

        try
        {
            _closedCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        CancelPendingOutbound();
        _closedTcs.TrySetResult();

        try
        {
            Closed?.Invoke();
        }
        catch (Exception ex)
        {
            _trace.Log("warn", $"Closed handler failed: {ex.Message}");
        }
    }

    private void CancelPendingOutbound()
    {
        foreach (var kv in _pendingOutbound)
        {
            if (_pendingOutbound.TryRemove(kv.Key, out var tcs))
            {
                tcs.TrySetCanceled(_closedCts.Token);
            }
        }
    }

    private void DispatchLine(ReadOnlyMemory<byte> line, CancellationToken peerCt)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            _trace.Log("error", $"Invalid JSON-RPC frame: {ex.Message}");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                _trace.Log("error", "Ignored non-object JSON-RPC frame.");
                return;
            }

            var hasMethod = root.TryGetProperty("method", out var methodProp) && methodProp.ValueKind == JsonValueKind.String;
            var hasId = root.TryGetProperty("id", out var idProp) && idProp.ValueKind is JsonValueKind.String or JsonValueKind.Number;

            if (hasMethod)
            {
                var method = methodProp.GetString()!;
                var hasParams = root.TryGetProperty("params", out var p);

                if (hasId)
                {
                    JsonElement? clonedParams = hasParams ? p.Clone() : null;
                    var clonedId = idProp.Clone();
                    var key = Interlocked.Increment(ref _nextInboundKey);
                    // Reserve the slot before scheduling the handler: a fast handler removes the
                    // slot in its finally, so registering afterwards would leak the entry forever.
                    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _inflightInbound[key] = done.Task;
                    _ = Task.Run(
                        async () =>
                        {
                            try
                            {
                                await HandleInboundRequestAsync(key, clonedId, method, clonedParams, done, peerCt).ConfigureAwait(false);
                            }
                            finally
                            {
                                if (_inflightInbound.TryRemove(key, out _))
                                {
                                    done.TrySetResult();
                                }
                            }
                        },
                        CancellationToken.None);
                }
                else
                {
                    // Notifications (especially session/cancel) run immediately on the reader loop
                    // without awaiting, so cancellation is instant.
                    try
                    {
                        // Notifications run synchronously inside the parse scope, so passing the
                        // element without Clone() is safe and avoids an allocation per frame.
                        JsonElement? notificationParams = hasParams ? p : null;
                        _onNotification(method, notificationParams);
                    }
                    catch (Exception ex)
                    {
                        _trace.Log("error", $"Notification handler error for {method}: {ex.Message}");
                    }
                }

                return;
            }

            if (hasId)
            {
                var idKey = IdToKey(idProp);
                if (_pendingOutbound.TryRemove(idKey, out var tcs))
                {
                    JsonRpcErrorObject? err = null;
                    if (root.TryGetProperty("error", out var errProp))
                    {
                        if (errProp.ValueKind == JsonValueKind.Object)
                        {
                            try
                            {
                                err = errProp.Deserialize(AcpJsonContext.Default.JsonRpcErrorObject);
                            }
                            catch (JsonException ex)
                            {
                                _trace.Log("error", $"Malformed JSON-RPC error object: {ex.Message}");
                            }

                            err ??= new JsonRpcErrorObject(-32603, "Malformed JSON-RPC error object.");
                        }
                        else
                        {
                            err = new JsonRpcErrorObject(-32603, "Malformed JSON-RPC error payload.");
                        }
                    }

                    JsonElement? res = root.TryGetProperty("result", out var resProp) ? resProp.Clone() : null;
                    tcs.TrySetResult(new JsonRpcInboundResponse(res, err));
                }
                else
                {
                    _trace.Log("warn", $"Received response for unknown or already-cancelled id: {idKey}");
                }
            }
        }
    }

    private async Task HandleInboundRequestAsync(
        long key,
        JsonElement id,
        string method,
        JsonElement? parameters,
        TaskCompletionSource done,
        CancellationToken ct)
    {
        try
        {
            var result = await _onRequest(method, parameters, ct).ConfigureAwait(false);
            var frame = BuildResponseFrame(id, result);
            await SendFrameSafeAsync(frame, ct).ConfigureAwait(false);
        }
        catch (JsonRpcException ex)
        {
            await SendErrorAsync(id, ex.Code, ex.Message, ex.ErrorData, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || IsClosed)
        {
            await SendErrorAsync(id, -32800, "Request cancelled.", null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Includes OperationCanceledException raised by an internal timeout (e.g. HTTP):
            // the peer/turn itself was not cancelled, so report an internal error, not -32800.
            if (!IsClosed)
            {
                _trace.Log("error", $"Unhandled error in {method}: {ex}");
            }

            var data = AcpJsonContext.ToElement(new DetailsErrorData(ex.Message), AcpJsonContext.Default.DetailsErrorData);
            await SendErrorAsync(id, -32603, ex.Message, data, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _inflightInbound.TryRemove(key, out _);
            done.TrySetResult();
        }
    }

    private ValueTask SendErrorAsync(
        JsonElement id,
        int code,
        string message,
        JsonElement? data,
        CancellationToken ct)
    {
        var frame = BuildErrorFrame(id, code, message, data);
        return SendFrameSafeAsync(frame, ct);
    }

    private async ValueTask SendFrameSafeAsync(PooledByteBufferWriter frame, CancellationToken ct)
    {
        if (IsClosed)
        {
            frame.Dispose();
            return;
        }

        try
        {
            await _transport.SendUtf8FrameAsync(frame, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancelled mid-send (turn cancellation / shutdown); frame dropped (transport disposes it).
        }
        catch (Exception ex) when (ex is TransportClosedException or IOException or ObjectDisposedException or System.Threading.Channels.ChannelClosedException)
        {
            MarkClosed(ex);
        }
    }

    private static PooledByteBufferWriter BuildRequestFrame<TParams>(
        string id,
        string method,
        TParams parameters,
        JsonTypeInfo<TParams> paramsTypeInfo)
    {
        var frame = new PooledByteBufferWriter(512);
        try
        {
            using (var writer = new Utf8JsonWriter(frame))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteString("id", id);
                writer.WriteString("method", method);
                writer.WritePropertyName("params");
                JsonSerializer.Serialize(writer, parameters, paramsTypeInfo);
                writer.WriteEndObject();
            }

            frame.WriteByte((byte)'\n');
            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    private static PooledByteBufferWriter BuildNotificationFrame<TParams>(
        string method,
        TParams parameters,
        JsonTypeInfo<TParams> paramsTypeInfo)
    {
        var frame = new PooledByteBufferWriter(512);
        try
        {
            using (var writer = new Utf8JsonWriter(frame))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WriteString("method", method);
                writer.WritePropertyName("params");
                JsonSerializer.Serialize(writer, parameters, paramsTypeInfo);
                writer.WriteEndObject();
            }

            frame.WriteByte((byte)'\n');
            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    private static PooledByteBufferWriter BuildResponseFrame(JsonElement id, JsonElement result)
    {
        var frame = new PooledByteBufferWriter(512);
        try
        {
            using (var writer = new Utf8JsonWriter(frame))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WritePropertyName("id");
                id.WriteTo(writer);
                writer.WritePropertyName("result");
                result.WriteTo(writer);
                writer.WriteEndObject();
            }

            frame.WriteByte((byte)'\n');
            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    private static PooledByteBufferWriter BuildErrorFrame(JsonElement id, int code, string message, JsonElement? data)
    {
        var frame = new PooledByteBufferWriter(512);
        try
        {
            using (var writer = new Utf8JsonWriter(frame))
            {
                writer.WriteStartObject();
                writer.WriteString("jsonrpc", "2.0");
                writer.WritePropertyName("id");
                id.WriteTo(writer);
                writer.WriteStartObject("error");
                writer.WriteNumber("code", code);
                writer.WriteString("message", message);
                if (data is { } errorData)
                {
                    writer.WritePropertyName("data");
                    errorData.WriteTo(writer);
                }

                writer.WriteEndObject();
                writer.WriteEndObject();
            }

            frame.WriteByte((byte)'\n');
            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    private static string IdToKey(JsonElement id)
    {
        return id.ValueKind == JsonValueKind.String
            ? id.GetString()!
            : id.GetRawText();
    }
}

/// <summary>Adapts the stdio <see cref="NdjsonTransport"/> to <see cref="IFrameTransport"/>.</summary>
internal sealed class NdjsonFrameTransport : IFrameTransport
{
    private readonly NdjsonTransport _inner;

    public NdjsonFrameTransport(NdjsonTransport inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    public Task<Exception?> Faulted => _inner.Faulted;

    public ValueTask SendUtf8FrameAsync(PooledByteBufferWriter frame, CancellationToken ct = default) =>
        _inner.SendUtf8FrameAsync(frame, ct);

    public IAsyncEnumerable<ReadOnlyMemory<byte>> ReadUtf8LinesAsync(CancellationToken ct = default) =>
        _inner.ReadUtf8LinesAsync(ct);
}

/// <summary>Adapts the file/stderr <see cref="TraceLogger"/> to <see cref="ITraceSink"/>.</summary>
internal sealed class TraceLoggerTraceSink : ITraceSink
{
    private readonly TraceLogger _inner;

    public TraceLoggerTraceSink(TraceLogger inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    public bool IsEnabled => _inner.IsEnabled;

    public void Log(string direction, string message) => _inner.Log(direction, message);
}
