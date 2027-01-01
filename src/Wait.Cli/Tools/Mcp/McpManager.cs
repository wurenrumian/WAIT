using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Protocol;
using Wait.Cli.Transport;

namespace Wait.Cli.Tools.Mcp;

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
    private int _deferredToolCount;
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

    /// <summary>Tools registered only for code-mode (mcp_search/code_execute), omitted from the top-level list.</summary>
    public int DeferredToolCount => Volatile.Read(ref _deferredToolCount);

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

        var effectiveConfig = config ?? new WaitConfig();
        var opts = options ?? new McpManagerOptions
        {
            IdleTimeoutMs = effectiveConfig.Mcp?.IdleTimeoutMs ?? McpManagerOptions.DefaultIdleTimeoutMs,
        };
        var manager = new McpManager(opts, trace);
        var specs = ResolveServers(effectiveConfig, compat, sessionServers);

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
            var connected = new List<(McpServerSpec Spec, McpServerRuntime Runtime, IReadOnlyList<McpToolDescriptor> Tools)>(specs.Count);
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

                connected.Add((spec, outcome.Runtime, outcome.Tools));
            }

            // Oversized servers go to code-mode only; see McpToolExposure.
            var loads = new McpServerToolLoad[connected.Count];
            for (var i = 0; i < connected.Count; i++)
            {
                loads[i] = McpServerToolLoad.FromDescriptors(connected[i].Tools);
            }

            var deferred = McpToolExposure.Plan(config?.CodeMode, loads);
            for (var i = 0; i < connected.Count; i++)
            {
                var (spec, runtime, tools) = connected[i];
                var isDeferred = deferred[i];
                foreach (var descriptor in tools)
                {
                    var tool = new McpTool(runtime, descriptor);
                    if (isDeferred)
                    {
                        registry.RegisterDeferred(tool);
                    }
                    else
                    {
                        registry.RegisterIfAbsent(tool);
                    }
                }

                Interlocked.Add(ref manager._toolCount, tools.Count);
                if (isDeferred)
                {
                    Interlocked.Add(ref manager._deferredToolCount, tools.Count);
                }

                manager._servers.Add(runtime);
                manager._serverNames.Add(spec.Name);
                var note = isDeferred ? " (deferred to code-mode)" : string.Empty;
                trace.Log("mcp", $"Connected '{spec.Name}' ({(spec.IsRemote ? "http" : "stdio")}), {tools.Count} tool(s){note}");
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

    /// <summary>See <see cref="McpServerConfigResolver.Resolve"/>.</summary>
    public static IReadOnlyList<McpServerSpec> ResolveServers(
        WaitConfig config,
        OmpCompatSnapshot? compat,
        IReadOnlyList<AcpMcpServer>? sessionServers) =>
        McpServerConfigResolver.Resolve(config, compat, sessionServers);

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
