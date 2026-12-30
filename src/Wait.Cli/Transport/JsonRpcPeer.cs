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
/// can be answered or interrupted by session/cancel without deadlocking.
/// </summary>
public sealed class JsonRpcPeer
{
    private readonly NdjsonTransport _transport;
    private readonly TraceLogger _trace;
    private readonly Func<string, JsonElement?, CancellationToken, Task<JsonElement>> _onRequest;
    private readonly Action<string, JsonElement?> _onNotification;

    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonRpcInboundResponse>> _pendingOutbound = new();
    private readonly ConcurrentDictionary<long, Task> _inflightInbound = new();
    private long _nextOutboundId;
    private long _nextInboundKey;

    public JsonRpcPeer(
        NdjsonTransport transport,
        TraceLogger trace,
        Func<string, JsonElement?, CancellationToken, Task<JsonElement>> onRequest,
        Action<string, JsonElement?> onNotification)
    {
        _transport = transport;
        _trace = trace;
        _onRequest = onRequest;
        _onNotification = onNotification;
    }

    public async Task RunAsync(CancellationToken ct = default)
    {
        try
        {
            await foreach (var line in _transport.ReadLinesAsync(ct).ConfigureAwait(false))
            {
                DispatchLine(line, ct);
            }
        }
        finally
        {
            // Unblock any pending reverse requests if the host disconnects.
            foreach (var kv in _pendingOutbound)
            {
                if (_pendingOutbound.TryRemove(kv.Key, out var tcs))
                {
                    tcs.TrySetCanceled(ct);
                }
            }

            var remaining = _inflightInbound.Values.ToArray();
            if (remaining.Length > 0)
            {
                try
                {
                    await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(2), CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort drain on shutdown.
                }
            }
        }
    }

    public async Task<TResult> SendRequestAsync<TParams, TResult>(
        string method,
        TParams parameters,
        JsonTypeInfo<TParams> paramsTypeInfo,
        JsonTypeInfo<TResult> resultTypeInfo,
        CancellationToken ct = default)
    {
        var numericId = Interlocked.Increment(ref _nextOutboundId);
        var idString = $"w8-{numericId}";
        var idElement = JsonSerializer.SerializeToElement(idString, AcpJsonContext.Default.String);
        var paramsElement = JsonSerializer.SerializeToElement(parameters, paramsTypeInfo);

        var tcs = new TaskCompletionSource<JsonRpcInboundResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pendingOutbound.TryAdd(idString, tcs))
        {
            throw new InvalidOperationException($"Duplicate outbound JSON-RPC id: {idString}");
        }

        try
        {
            var envelope = new JsonRpcRequestEnvelope("2.0", idElement, method, paramsElement);
            var json = JsonSerializer.Serialize(envelope, AcpJsonContext.Default.JsonRpcRequestEnvelope);
            await _transport.SendLineAsync(json, ct).ConfigureAwait(false);

            var response = await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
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

    public async ValueTask SendNotificationAsync<TParams>(
        string method,
        TParams parameters,
        JsonTypeInfo<TParams> paramsTypeInfo,
        CancellationToken ct = default)
    {
        var paramsElement = JsonSerializer.SerializeToElement(parameters, paramsTypeInfo);
        var envelope = new JsonRpcNotificationEnvelope("2.0", method, paramsElement);
        var json = JsonSerializer.Serialize(envelope, AcpJsonContext.Default.JsonRpcNotificationEnvelope);
        await _transport.SendLineAsync(json, ct).ConfigureAwait(false);
    }

    private void DispatchLine(string line, CancellationToken peerCt)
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
                JsonElement? clonedParams = root.TryGetProperty("params", out var p) ? p.Clone() : null;

                if (hasId)
                {
                    var clonedId = idProp.Clone();
                    var key = Interlocked.Increment(ref _nextInboundKey);
                    var task = Task.Run(() => HandleInboundRequestAsync(key, clonedId, method, clonedParams, peerCt), peerCt);
                    _inflightInbound[key] = task;
                }
                else
                {
                    // Notifications (especially session/cancel) run immediately on the reader loop
                    // without awaiting, so cancellation is instant.
                    try
                    {
                        _onNotification(method, clonedParams);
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
                    if (root.TryGetProperty("error", out var errProp) && errProp.ValueKind == JsonValueKind.Object)
                    {
                        err = errProp.Deserialize(AcpJsonContext.Default.JsonRpcErrorObject);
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
        CancellationToken ct)
    {
        try
        {
            var result = await _onRequest(method, parameters, ct).ConfigureAwait(false);
            var response = new JsonRpcResponseEnvelope("2.0", id, Result: result);
            var json = JsonSerializer.Serialize(response, AcpJsonContext.Default.JsonRpcResponseEnvelope);
            await _transport.SendLineAsync(json, ct).ConfigureAwait(false);
        }
        catch (JsonRpcException ex)
        {
            await SendErrorAsync(id, ex.Code, ex.Message, ex.ErrorData, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await SendErrorAsync(id, -32800, "Request cancelled.", null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _trace.Log("error", $"Unhandled error in {method}: {ex}");
            var data = AcpJsonContext.ToElement(new DetailsErrorData(ex.Message), AcpJsonContext.Default.DetailsErrorData);
            await SendErrorAsync(id, -32603, ex.Message, data, CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _inflightInbound.TryRemove(key, out _);
        }
    }

    private ValueTask SendErrorAsync(
        JsonElement id,
        int code,
        string message,
        JsonElement? data,
        CancellationToken ct)
    {
        var response = new JsonRpcResponseEnvelope("2.0", id, Error: new JsonRpcErrorObject(code, message, data));
        var json = JsonSerializer.Serialize(response, AcpJsonContext.Default.JsonRpcResponseEnvelope);
        return _transport.SendLineAsync(json, ct);
    }

    private static string IdToKey(JsonElement id)
    {
        return id.ValueKind == JsonValueKind.String
            ? id.GetString()!
            : id.GetRawText();
    }
}
