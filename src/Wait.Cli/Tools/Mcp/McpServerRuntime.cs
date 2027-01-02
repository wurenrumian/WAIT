using System.Text.Json;
using Wait.Cli.Platform;
using Wait.Cli.Transport;

namespace Wait.Cli.Tools.Mcp;

/// <summary>
/// One MCP server connection lifecycle: lazy connect/reconnect, per-call timeout/retry policy and
/// idle stdio reaping.
/// </summary>
internal sealed class McpServerRuntime : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly HttpClient _httpClient;
    private readonly IProcessRunner _processRunner;
    private readonly TraceLogger _trace;
    private readonly Func<DateTimeOffset> _clock;
    private readonly int _idleTimeoutMs;
    private readonly int _maxListPages;
    private readonly int _timeoutMs;
    private readonly int _startupTimeoutMs;
    private readonly int _catalogTimeoutMs;
    private McpConnection? _connection;
    private long _lastUsedTicks;
    private int _activeCalls;
    private int _disposed;

    public McpServerSpec Spec { get; }

    public McpServerRuntime(
        McpServerSpec spec,
        HttpClient httpClient,
        IProcessRunner processRunner,
        TraceLogger trace,
        McpManagerOptions options,
        Func<DateTimeOffset> clock)
    {
        Spec = spec;
        _httpClient = httpClient;
        _processRunner = processRunner;
        _trace = trace;
        _clock = clock;
        _idleTimeoutMs = options.IdleTimeoutMs;
        _maxListPages = options.MaxToolListPages > 0 ? options.MaxToolListPages : 20;
        _timeoutMs = spec.TimeoutMs > 0 ? spec.TimeoutMs : McpServerConfigResolver.DefaultTimeoutMs;
        _startupTimeoutMs = spec.EffectiveStartupTimeoutMs > 0 ? spec.EffectiveStartupTimeoutMs : _timeoutMs;
        _catalogTimeoutMs = spec.EffectiveCatalogTimeoutMs > 0 ? spec.EffectiveCatalogTimeoutMs : _timeoutMs;
        Touch();
    }

    public async Task<IReadOnlyList<McpToolDescriptor>> ConnectInitialAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisposeConnectionLockedAsync().ConfigureAwait(false);
            await CreateConnectionLockedAsync(ct).ConfigureAwait(false);
            var tools = await _connection!.ListToolsAsync(ct, _maxListPages, _catalogTimeoutMs).ConfigureAwait(false);
            Touch();
            return tools;
        }
        catch
        {
            await DisposeConnectionLockedAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task CreateConnectionLockedAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new McpTransportException($"MCP server '{Spec.Name}' is not available (disposed).");
        }

        IMcpTransport transport;
        if (Spec.IsRemote)
        {
            if (string.IsNullOrWhiteSpace(Spec.Url) ||
                !Uri.TryCreate(Spec.Url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new McpTransportException($"MCP server '{Spec.Name}' has a missing or invalid URL.");
            }

            transport = new HttpMcpClient(Spec.Url, Spec.Headers, _httpClient, _trace);
        }
        else
        {
            transport = StdioMcpClient.Start(Spec, _processRunner, _trace);
        }

        var connection = new McpConnection(transport, _timeoutMs, _trace);
        try
        {
            using var startupCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            startupCts.CancelAfter(_startupTimeoutMs);
            await connection.InitializeAsync(startupCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup.
            }

            throw new McpTransportException(
                $"MCP server '{Spec.Name}' initialization timed out after {_startupTimeoutMs} ms.");
        }
        catch
        {
            try
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup.
            }

            throw;
        }

        _connection = connection;
        Touch();
    }

    private async Task DisposeConnectionLockedAsync()
    {
        var connection = _connection;
        _connection = null;
        if (connection is null)
        {
            return;
        }

        try
        {
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _trace.Log("mcp", $"Dispose connection '{Spec.Name}': {ex.Message}");
        }
    }

    private async Task<McpConnection> EnsureConnectionAsync(CancellationToken ct)
    {
        var existing = _connection;
        if (existing is not null && existing.IsAlive && CanReuse(existing))
        {
            return existing;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_connection is not null && _connection.IsAlive && CanReuse(_connection))
            {
                return _connection;
            }

            await DisposeConnectionLockedAsync().ConfigureAwait(false);
            await CreateConnectionLockedAsync(ct).ConfigureAwait(false);
            return _connection!;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool CanReuse(McpConnection connection)
    {
        // Never dispose an idle-expired connection while other calls are still in flight on it.
        return !IsIdleExpired() || Volatile.Read(ref _activeCalls) > 1;
    }

    private async Task InvalidateAsync(McpConnection failed)
    {
        var disposedCurrent = false;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_connection, failed))
            {
                await DisposeConnectionLockedAsync().ConfigureAwait(false);
                disposedCurrent = true;
            }
        }
        finally
        {
            _gate.Release();
        }

        if (!disposedCurrent)
        {
            try
            {
                await failed.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    public async Task<ToolResult> ExecuteToolAsync(string toolName, JsonElement arguments, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return new ToolResult($"MCP server '{Spec.Name}' is not available (disposed).", IsError: true);
        }

        Exception? lastError = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            McpConnection? connection = null;
            Interlocked.Increment(ref _activeCalls);
            try
            {
                connection = await EnsureConnectionAsync(ct).ConfigureAwait(false);
                try
                {
                    var result = await connection.CallToolAsync(toolName, arguments, ct).ConfigureAwait(false);
                    Touch();
                    return result;
                }
                catch (McpTransportException ex) when (ex.RequestSent)
                {
                    // The tool request already reached the transport: replaying it could
                    // duplicate a non-idempotent side effect. Reconnect for later calls only.
                    await InvalidateAsync(connection).ConfigureAwait(false);
                    return new ToolResult(
                        $"MCP tool '{Spec.Name}/{toolName}' failed: result_unknown — the request was sent " +
                        $"but no response was received, so the operation may have completed; verify the " +
                        $"outcome before retrying ({ex.Message}).",
                        IsError: true);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (McpProtocolException ex)
            {
                // JSON-RPC errors are definitive protocol answers: never retry and never destroy
                // the connection (the tool may have already performed non-idempotent side effects).
                return new ToolResult(
                    $"MCP tool '{Spec.Name}/{toolName}' failed: {ex.Message}",
                    IsError: true);
            }
            catch (McpTransportException ex)
            {
                // Either connection setup failed or the request provably never left the client:
                // reconnecting and retrying once cannot duplicate an executed call.
                lastError = ex;
                if (connection is not null)
                {
                    await InvalidateAsync(connection).ConfigureAwait(false);
                }

                if (Volatile.Read(ref _disposed) != 0 || attempt == 1)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                lastError = ex;
                break;
            }
            finally
            {
                Interlocked.Decrement(ref _activeCalls);
            }
        }

        var timedOut = lastError is TimeoutException;
        return new ToolResult(
            $"MCP tool '{Spec.Name}/{toolName}' failed: {lastError?.Message ?? "unknown error"}" +
            (timedOut ? " (the request was sent; the operation may have completed — verify before retrying)" : string.Empty),
            IsError: true);
    }

    public async Task<bool> TryReapAsync()
    {
        if (Spec.IsRemote || _idleTimeoutMs <= 0)
        {
            return false;
        }

        if (Volatile.Read(ref _activeCalls) > 0)
        {
            return false;
        }

        if (_connection is null || !IsIdleExpired())
        {
            return false;
        }

        if (!await _gate.WaitAsync(0).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            if (_connection is null || Volatile.Read(ref _activeCalls) > 0 || !IsIdleExpired())
            {
                return false;
            }

            await DisposeConnectionLockedAsync().ConfigureAwait(false);
            Touch();
            _trace.Log("mcp", $"Reaped idle stdio server '{Spec.Name}'");
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool IsIdleExpired()
    {
        if (Spec.IsRemote || _idleTimeoutMs <= 0)
        {
            return false;
        }

        var last = Interlocked.Read(ref _lastUsedTicks);
        if (last <= 0)
        {
            return false;
        }

        var elapsed = _clock().UtcTicks - last;
        return elapsed >= TimeSpan.FromMilliseconds(_idleTimeoutMs).Ticks;
    }

    private void Touch() => Interlocked.Exchange(ref _lastUsedTicks, _clock().UtcTicks);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await DisposeConnectionLockedAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _gate.Release();
        }

        _gate.Dispose();
    }
}
