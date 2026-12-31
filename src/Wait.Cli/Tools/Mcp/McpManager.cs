using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Protocol;
using Wait.Cli.Transport;

namespace Wait.Cli.Tools.Mcp;

/// <summary>Normalized MCP server definition after merging config / session / omp compat sources.</summary>
public sealed record McpServerSpec(
    string Name,
    bool IsRemote,
    string? Url,
    IReadOnlyList<string> Args,
    IReadOnlyDictionary<string, string> Environment,
    IReadOnlyDictionary<string, string> Headers,
    int TimeoutMs,
    int StartupTimeoutMs = 0,
    string? Cwd = null)
{
    /// <summary>Startup/connect timeout; falls back to <see cref="TimeoutMs"/> when unset.</summary>
    public int EffectiveStartupTimeoutMs => StartupTimeoutMs > 0 ? StartupTimeoutMs : TimeoutMs;
}

/// <summary>Marker for tools proxied from an MCP server (used by code-mode discovery/bindings).</summary>
public interface IMcpTool : ITool
{
    string ServerName { get; }
    string ToolName { get; }

    /// <summary>Whitespace-minified input schema for compact discovery output (cached by concrete tools).</summary>
    string CompactSchema => McpJson.CompactSchema(ParametersJsonSchema);
}

/// <summary>Testability and lifecycle knobs for <see cref="McpManager"/>.</summary>
public sealed class McpManagerOptions
{
    public const int DefaultIdleTimeoutMs = 5 * 60 * 1000;

    /// <summary>Idle threshold for stdio servers before their process is reaped. HTTP servers are never reaped.</summary>
    public int IdleTimeoutMs { get; init; } = DefaultIdleTimeoutMs;

    /// <summary>Background reaper cadence. Effective cadence is capped to half the idle timeout.</summary>
    public int IdleReapIntervalMs { get; init; } = 30 * 1000;

    public int MaxToolListPages { get; init; } = 20;

    /// <summary>Injectable clock (UTC) for idle-reap tests.</summary>
    public Func<DateTimeOffset>? Clock { get; init; }

    /// <summary>Optional HTTP handler for Streamable HTTP servers (tests inject a fake handler).</summary>
    public HttpMessageHandler? HttpMessageHandler { get; init; }
}

/// <summary>
/// Connects MCP servers from three merged sources, registers their tools into a
/// <see cref="ToolRegistry"/>, and recycles idle stdio processes (lazy reconnect on next call).
/// </summary>
public sealed class McpManager : IAsyncDisposable
{
    private const int DefaultTimeoutMs = 30000;
    private static readonly IReadOnlyDictionary<string, string> EmptyMap = new Dictionary<string, string>(StringComparer.Ordinal);

    private readonly List<McpServerRuntime> _servers = new();
    private readonly List<string> _serverNames = new();
    private readonly List<string> _warnings = new();
    private readonly HttpClient _httpClient;
    private readonly McpManagerOptions _options;
    private readonly TraceLogger _trace;
    private readonly CancellationTokenSource _reaperCts = new();
    private readonly Func<DateTimeOffset> _clock;
    private Task? _reaperTask;
    private int _toolCount;
    private int _disposed;

    private McpManager(McpManagerOptions options, TraceLogger trace)
    {
        _options = options;
        _trace = trace;
        _clock = options.Clock ?? (() => DateTimeOffset.UtcNow);
        if (options.HttpMessageHandler is not null)
        {
            _httpClient = new HttpClient(options.HttpMessageHandler, disposeHandler: false)
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }
        else
        {
            _httpClient = new HttpClient
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
        }
    }

    /// <summary>Server names that connected successfully and returned a tool list.</summary>
    public IReadOnlyList<string> ServerNames => _serverNames;

    /// <summary>Non-fatal connection failures / skipped servers.</summary>
    public IReadOnlyList<string> Warnings => _warnings;

    public Task<int> ConnectedToolCountAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(Volatile.Read(ref _toolCount));
    }

    public static Task<McpManager> CreateAsync(
        WaitConfig config,
        OmpCompatSnapshot compat,
        IReadOnlyList<AcpMcpServer> sessionServers,
        ToolRegistry registry,
        IProcessRunner processRunner,
        TraceLogger trace,
        CancellationToken ct = default) =>
        CreateAsync(config, compat, sessionServers, registry, processRunner, trace, options: null, ct);

    public static async Task<McpManager> CreateAsync(
        WaitConfig config,
        OmpCompatSnapshot compat,
        IReadOnlyList<AcpMcpServer> sessionServers,
        ToolRegistry registry,
        IProcessRunner processRunner,
        TraceLogger trace,
        McpManagerOptions? options,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(registry);

        var opts = options ?? new McpManagerOptions();
        var manager = new McpManager(opts, trace);
        var specs = ResolveServers(config ?? new WaitConfig(), compat, sessionServers);

        var outcomes = new ConnectOutcome?[specs.Count];
        using var gate = new SemaphoreSlim(4, 4);
        try
        {
            var tasks = new Task[specs.Count];
            for (var i = 0; i < specs.Count; i++)
            {
                var index = i;
                var spec = specs[i];
                tasks[index] = ConnectOneAsync(index, spec);
            }

            async Task ConnectOneAsync(int index, McpServerSpec spec)
            {
                await gate.WaitAsync(ct).ConfigureAwait(false);
                McpServerRuntime? runtime = null;
                try
                {
                    ct.ThrowIfCancellationRequested();
                    runtime = new McpServerRuntime(spec, manager._httpClient, processRunner, trace, opts, manager._clock);
                    var tools = await runtime.ConnectInitialAsync(ct).ConfigureAwait(false);
                    outcomes[index] = new ConnectOutcome(runtime, tools, null);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    if (runtime is not null)
                    {
                        try
                        {
                            await runtime.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                            // Best-effort cleanup of a cancelled connection.
                        }
                    }

                    throw;
                }
                catch (Exception ex)
                {
                    if (runtime is not null)
                    {
                        try
                        {
                            await runtime.DisposeAsync().ConfigureAwait(false);
                        }
                        catch
                        {
                            // Best-effort cleanup of a failed connection.
                        }
                    }

                    outcomes[index] = new ConnectOutcome(null, null, ex);
                }
                finally
                {
                    gate.Release();
                }
            }

            await Task.WhenAll(tasks).ConfigureAwait(false);

            // Deterministic registration order matches ResolveServers order regardless of which
            // server connected first.
            for (var i = 0; i < specs.Count; i++)
            {
                var spec = specs[i];
                var outcome = outcomes[i];
                if (outcome?.Runtime is null || outcome.Tools is null)
                {
                    var message = outcome?.Error?.Message ?? "connection cancelled";
                    manager._warnings.Add($"MCP server '{spec.Name}' skipped: {message}");
                    trace.Log("mcp", $"Server '{spec.Name}' failed: {message}");
                    continue;
                }

                foreach (var descriptor in outcome.Tools)
                {
                    registry.RegisterIfAbsent(new McpTool(outcome.Runtime, descriptor));
                }

                Interlocked.Add(ref manager._toolCount, outcome.Tools.Count);
                manager._servers.Add(outcome.Runtime);
                manager._serverNames.Add(spec.Name);
                trace.Log("mcp", $"Connected '{spec.Name}' ({(spec.IsRemote ? "http" : "stdio")}), {outcome.Tools.Count} tool(s)");
            }

            manager.StartReaper();
            return manager;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            foreach (var outcome in outcomes)
            {
                if (outcome?.Runtime is not null)
                {
                    try
                    {
                        await outcome.Runtime.DisposeAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        // Best-effort cleanup.
                    }
                }
            }

            await manager.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private sealed record ConnectOutcome(
        McpServerRuntime? Runtime,
        IReadOnlyList<McpToolDescriptor>? Tools,
        Exception? Error);

    /// <summary>
    /// Merges MCP server sources (high to low priority, de-duplicated by name):
    /// config.mcp.servers &gt; ACP session/new mcpServers &gt; omp compat mcp.json.
    /// Disabled entries are skipped and shadow lower-priority entries with the same name.
    /// </summary>
    public static IReadOnlyList<McpServerSpec> ResolveServers(
        WaitConfig config,
        OmpCompatSnapshot? compat,
        IReadOnlyList<AcpMcpServer>? sessionServers)
    {
        var defaultStartup = config.Mcp?.Timeout?.Startup is > 0 ? config.Mcp.Timeout.Startup.Value : DefaultTimeoutMs;
        var defaultExecution = config.Mcp?.Timeout?.Execution is > 0 ? config.Mcp.Timeout.Execution.Value : DefaultTimeoutMs;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<McpServerSpec>();

        if (config.Mcp?.Servers is { Count: > 0 } configServers)
        {
            foreach (var (name, server) in configServers)
            {
                if (string.IsNullOrWhiteSpace(name) || server is null)
                {
                    continue;
                }

                if (!seen.Add(name))
                {
                    continue;
                }

                if (server.IsDisabled)
                {
                    continue;
                }

                var argv = new List<string>();
                foreach (var part in server.FullCommand())
                {
                    argv.Add(Interpolate(part));
                }

                result.Add(new McpServerSpec(
                    name,
                    server.IsRemote,
                    server.Url is null ? null : Interpolate(server.Url),
                    argv,
                    InterpolateMap(server.Environment),
                    InterpolateMap(server.Headers),
                    server.ResolveExecutionTimeout(defaultExecution),
                    server.ResolveStartupTimeout(defaultStartup),
                    server.Cwd is null ? null : Interpolate(server.Cwd)));
            }
        }

        if (sessionServers is { Count: > 0 })
        {
            foreach (var server in sessionServers)
            {
                if (server is null || string.IsNullOrWhiteSpace(server.Name))
                {
                    continue;
                }

                if (!seen.Add(server.Name))
                {
                    continue;
                }

                var argv = new List<string>();
                if (!string.IsNullOrWhiteSpace(server.Command))
                {
                    argv.Add(Interpolate(server.Command));
                }

                if (server.Args is { Count: > 0 })
                {
                    foreach (var arg in server.Args)
                    {
                        argv.Add(Interpolate(arg));
                    }
                }

                result.Add(new McpServerSpec(
                    server.Name,
                    IsRemoteType(server.Type, server.Url),
                    server.Url is null ? null : Interpolate(server.Url),
                    argv,
                    InterpolateMap(server.Env),
                    InterpolateMap(server.Headers),
                    defaultExecution,
                    defaultStartup));
            }
        }

        if (compat?.McpServers is { Count: > 0 } compatServers)
        {
            foreach (var (name, entry) in compatServers)
            {
                if (string.IsNullOrWhiteSpace(name) || entry is null)
                {
                    continue;
                }

                if (!seen.Add(name))
                {
                    continue;
                }

                if (entry.Disabled == true)
                {
                    continue;
                }

                var argv = new List<string>();
                if (!string.IsNullOrWhiteSpace(entry.Command))
                {
                    argv.Add(Interpolate(entry.Command));
                }

                if (entry.Args is { Count: > 0 })
                {
                    foreach (var arg in entry.Args)
                    {
                        argv.Add(Interpolate(arg));
                    }
                }

                result.Add(new McpServerSpec(
                    name,
                    IsRemoteType(entry.Type, entry.Url),
                    entry.Url is null ? null : Interpolate(entry.Url),
                    argv,
                    InterpolateMap(entry.Env),
                    InterpolateMap(entry.Headers),
                    defaultExecution,
                    defaultStartup));
            }
        }

        return result;
    }

    /// <summary>Reaps idle stdio servers now; returns how many connections were closed.</summary>
    public async Task<int> ReapIdleAsync(CancellationToken ct = default)
    {
        var reaped = 0;
        foreach (var server in _servers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await server.TryReapAsync().ConfigureAwait(false))
                {
                    reaped++;
                }
            }
            catch (Exception ex)
            {
                _trace.Log("mcp", $"Idle reap failed for '{server.Spec.Name}': {ex.Message}");
            }
        }

        return reaped;
    }

    private void StartReaper()
    {
        if (_options.IdleTimeoutMs <= 0)
        {
            return;
        }

        _reaperTask = Task.Run(ReaperLoopAsync);
    }

    private async Task ReaperLoopAsync()
    {
        var idle = _options.IdleTimeoutMs;
        var configured = _options.IdleReapIntervalMs > 0 ? _options.IdleReapIntervalMs : Math.Max(1, idle / 2);
        var intervalMs = Math.Max(1, Math.Min(configured, Math.Max(1, idle / 2)));
        while (!_reaperCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(intervalMs, _reaperCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            try
            {
                await ReapIdleAsync(_reaperCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static bool IsRemoteType(string? type, string? url)
    {
        if (string.Equals(type, "remote", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(type, "http", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(type))
        {
            return !string.IsNullOrWhiteSpace(url);
        }

        return false;
    }

    private static IReadOnlyDictionary<string, string> InterpolateMap(Dictionary<string, string>? source)
    {
        if (source is null || source.Count == 0)
        {
            return EmptyMap;
        }

        var result = new Dictionary<string, string>(source.Count, StringComparer.Ordinal);
        foreach (var (key, value) in source)
        {
            result[key] = Interpolate(value);
        }

        return result;
    }

    private static string Interpolate(string input)
    {
        if (string.IsNullOrEmpty(input) || !input.Contains("{env:", StringComparison.Ordinal))
        {
            return input;
        }

        var sb = new StringBuilder(input.Length);
        var index = 0;
        while (index < input.Length)
        {
            var start = input.IndexOf("{env:", index, StringComparison.Ordinal);
            if (start < 0)
            {
                sb.Append(input, index, input.Length - index);
                break;
            }

            sb.Append(input, index, start - index);
            var end = input.IndexOf('}', start + 5);
            if (end < 0)
            {
                sb.Append(input, start, input.Length - start);
                break;
            }

            var name = input.AsSpan(start + 5, end - start - 5).Trim().ToString();
            if (name.Length == 0)
            {
                sb.Append("{env:}");
            }
            else
            {
                sb.Append(Environment.GetEnvironmentVariable(name) ?? string.Empty);
            }

            index = end + 1;
        }

        return sb.ToString();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _reaperCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (_reaperTask is not null)
        {
            try
            {
                await _reaperTask.ConfigureAwait(false);
            }
            catch
            {
                // Reaper shutdown.
            }
        }

        foreach (var server in _servers)
        {
            try
            {
                await server.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }

        _servers.Clear();
        try
        {
            _httpClient.Dispose();
        }
        catch
        {
            // Best-effort cleanup.
        }

        _reaperCts.Dispose();
    }
}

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
        _timeoutMs = spec.TimeoutMs > 0 ? spec.TimeoutMs : 30000;
        _startupTimeoutMs = spec.EffectiveStartupTimeoutMs > 0 ? spec.EffectiveStartupTimeoutMs : _timeoutMs;
        Touch();
    }

    public async Task<IReadOnlyList<McpToolDescriptor>> ConnectInitialAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DisposeConnectionLockedAsync().ConfigureAwait(false);
            await CreateConnectionLockedAsync(ct).ConfigureAwait(false);
            var tools = await _connection!.ListToolsAsync(ct, _maxListPages).ConfigureAwait(false);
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
                var result = await connection.CallToolAsync(toolName, arguments, ct).ConfigureAwait(false);
                Touch();
                return result;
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
                // Only transport failures are retried once against a fresh connection.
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

        return new ToolResult(
            $"MCP tool '{Spec.Name}/{toolName}' failed: {lastError?.Message ?? "unknown error"}",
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

internal sealed class McpTool : IMcpTool
{
    private readonly McpServerRuntime _runtime;
    private readonly McpToolDescriptor _descriptor;

    public McpTool(McpServerRuntime runtime, McpToolDescriptor descriptor)
    {
        _runtime = runtime;
        _descriptor = descriptor;
        ServerName = runtime.Spec.Name;
        ToolName = descriptor.Name;
        Name = $"{ServerName}/{ToolName}";
        PermissionAction = BuildPermissionAction(ServerName, ToolName);
        CompactSchema = McpJson.CompactSchema(descriptor.InputSchemaJson);
    }

    public string Name { get; }

    public string ServerName { get; }

    public string ToolName { get; }

    public string Description => _descriptor.Description;

    public string ParametersJsonSchema => _descriptor.InputSchemaJson;

    public string CompactSchema { get; }

    public string PermissionAction { get; }

    public string PermissionResource(JsonElement arguments, string cwd) => "*";

    /// <summary>
    /// OpenCode v2 MCP permission action: &lt;server&gt;_&lt;tool&gt; with every character
    /// outside [A-Za-z0-9_-] replaced by '_' (dash and underscore are preserved).
    /// </summary>
    public static string BuildPermissionAction(string server, string tool) =>
        SanitizeActionPart(server) + "_" + SanitizeActionPart(tool);

    private static string SanitizeActionPart(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        char[]? chars = null;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (IsSafeActionChar(c))
            {
                if (chars is not null)
                {
                    chars[i] = c;
                }

                continue;
            }

            if (chars is null)
            {
                chars = value.ToCharArray();
            }

            chars[i] = '_';
        }

        return chars is null ? value : new string(chars);
    }

    private static bool IsSafeActionChar(char c) =>
        (c >= 'A' && c <= 'Z') ||
        (c >= 'a' && c <= 'z') ||
        (c >= '0' && c <= '9') ||
        c == '_' ||
        c == '-';

    public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
        _runtime.ExecuteToolAsync(_descriptor.Name, invocation.Arguments, ct);
}
