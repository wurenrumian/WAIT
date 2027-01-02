using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>Orchestrates model calls and Code Mode subcalls; only model calls own session entries.</summary>
public sealed class ToolExecutionPipeline
{
    private static readonly JsonElement EmptyArguments = JsonElement.Parse("{}");
    private static readonly ToolResult Cancelled = new("[Tool execution cancelled]", IsError: true);
    private static readonly ToolResult ApprovalCancelled = new("[Permission request cancelled]", IsError: true);
    private readonly Func<ToolApprovalRequest, CancellationToken, Task<PermissionChoice>> _askHost;
    private readonly Func<string, string, CancellationToken, Task<ToolResult>> _subToolCaller;
    private readonly Func<CompactRequestArgs, CompactRequestResult> _requestCompact;
    private readonly ToolRegistry _registry;
    private readonly PermissionCoordinator _permissions;
    private readonly ToolOutputTruncator _truncator;
    private readonly ImagePipeline _images;
    private readonly ISessionHostSink _host;
    private readonly IToolExecutionSession _session;
    private readonly TraceLogger _trace;
    private readonly TimeProvider _time;
    private readonly ToolProgressConfig _progressConfig;
    private int _subCallCounter;

    public ToolExecutionPipeline(
        ToolRegistry registry,
        PermissionCoordinator permissions,
        ToolOutputTruncator truncator,
        ImagePipeline images,
        ISessionHostSink host,
        IToolExecutionSession session,
        TraceLogger trace,
        TimeProvider? timeProvider = null,
        ToolProgressConfig? progressConfig = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(truncator);
        ArgumentNullException.ThrowIfNull(images);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(trace);
        _registry = registry;
        _permissions = permissions;
        _truncator = truncator;
        _images = images;
        _host = host;
        _session = session;
        _trace = trace;
        _time = timeProvider ?? TimeProvider.System;
        _progressConfig = progressConfig ?? new ToolProgressConfig();
        _askHost = host.RequestPermissionAsync;
        _subToolCaller = ExecuteSubToolFromJsonAsync;
        _requestCompact = session.RequestCompact;
    }

    public async Task<ToolResult> ExecuteAsync(SessionToolCall call, CancellationToken ct)
    {
        JsonElement args;
        try
        {
            args = ParseArguments(call.ArgumentsJson);
        }
        catch (JsonException)
        {
            args = EmptyArguments;
        }

        _registry.TryGetVisible(call.Name, out var tool);
        var info = ToolCallInfo.Describe(call, tool, args, _session.Cwd);
        await _host.SendToolUpdateAsync(_session.SessionId, ToolUpdate.Pending(info), ct).ConfigureAwait(false);
        if (tool is null)
        {
            return await CompleteAsync(call, new ToolResult($"Unknown tool: {call.Name}", IsError: true), ct).ConfigureAwait(false);
        }

        ToolResult result;
        try
        {
            if (tool is IAuthorizableTool authorizable)
            {
                // Delegating tools validate and authorize each item before transitioning to
                // running, persisting tool_execution_start, or starting foreground progress.
                var (plan, denial) = await authorizable.AuthorizeAsync(call.CallId, info.Arguments, _session.Cwd, ct).ConfigureAwait(false);
                result = denial ?? await ExecuteApprovedAsync(call, tool, info, plan, ct).ConfigureAwait(false);
            }
            else
            {
                var (plan, denial) = await _permissions.AuthorizeToolAsync(tool, info, _session, _askHost, ct).ConfigureAwait(false);
                result = denial ?? await ExecuteApprovedAsync(call, tool, info, plan, ct).ConfigureAwait(false);
            }
        }
        catch (PermissionCancelledException)
        {
            await CompleteAsync(call, ApprovalCancelled, CancellationToken.None, info.Locations).ConfigureAwait(false);
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CompleteAsync(call, Cancelled, CancellationToken.None, info.Locations).ConfigureAwait(false);
            throw;
        }

        return await CompleteAsync(call, result, ct, info.Locations).ConfigureAwait(false);
    }

    private async Task<ToolResult> ExecuteApprovedAsync(
        SessionToolCall call, ITool tool, ToolCallInfo info, IToolPlan? plan, CancellationToken ct)
    {
        if (tool is IPlannedTool && plan is null)
        {
            return new ToolResult($"Tool '{tool.Name}' cannot execute without an approved plan.", IsError: true);
        }

        await _host.SendToolUpdateAsync(_session.SessionId, ToolUpdate.Running(info), ct).ConfigureAwait(false);
        // Persist the start before any side effect so an interrupted call is recoverable.
        _session.RecordToolStart(call, ToolCallInfo.GetString(info.Arguments, "command"), ToolCallInfo.GetString(info.Arguments, "path"));
        ToolProgressReporter? progress = _host is IToolProgressHost
            ? new ToolProgressReporter(
                _host,
                _session.SessionId,
                call.CallId,
                info.Title,
                _progressConfig,
                _time,
                _trace)
            : null;
        try
        {
            return await InvokeAsync(tool, new ToolInvocation
            {
                CallId = call.CallId,
                Arguments = info.Arguments,
                SessionId = _session.SessionId,
                Cwd = _session.Cwd,
                LogsDirectory = _session.LogsDirectory,
                SubToolCaller = _subToolCaller,
                RequestCompact = _requestCompact,
                Plan = plan,
                RequirePreparedPlan = tool is IPlannedTool,
                Progress = progress,
            }, info.Locations, ct).ConfigureAwait(false);
        }
        finally
        {
            if (progress is not null)
            {
                // Stop coalescing and drop stale snapshots before the terminal frame is sent.
                await progress.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>MCP subcalls emit progress but must not create unpaired model results or inherit script hooks.</summary>
    public async Task<ToolResult> ExecuteSubToolAsync(string toolName, JsonElement args, CancellationToken ct)
    {
        if (!_registry.TryGet(toolName, out var tool) || tool is not IMcpTool)
        {
            return new ToolResult($"Unknown MCP tool: {toolName}", IsError: true);
        }

        var id = $"call_{Interlocked.Increment(ref _subCallCounter)}";
        var info = new ToolCallInfo(id, $"mcp: {toolName}", ToolKinds.Other, args);
        var resource = tool.PermissionResource(args, _session.Cwd);
        var action = tool.PermissionAction;
        await _host.SendToolUpdateAsync(_session.SessionId, ToolUpdate.Pending(info), ct).ConfigureAwait(false);
        ToolResult result;
        PermissionOutcomeKind outcome;
        try
        {
            var request = new ToolApprovalRequest(_session.SessionId, info, SessionOnly: _session.ForceAsk(action));
            outcome = await _permissions.AuthorizeAsync(action, resource, toolName, request, _askHost, ct).ConfigureAwait(false);
            if (outcome == PermissionOutcomeKind.Cancelled)
            {
                result = ApprovalCancelled;
            }
            else if (outcome == PermissionOutcomeKind.Deny)
            {
                result = new ToolResult($"Permission denied: mcp {resource}", IsError: true);
            }
            else
            {
                await _host.SendToolUpdateAsync(_session.SessionId, ToolUpdate.Running(info), ct).ConfigureAwait(false);
                ToolProgressReporter? progress = _host is IToolProgressHost
                    ? new ToolProgressReporter(
                        _host,
                        _session.SessionId,
                        id,
                        info.Title,
                        _progressConfig,
                        _time,
                        _trace)
                    : null;
                try
                {
                    result = await InvokeAsync(tool, new ToolInvocation
                    {
                        CallId = id,
                        Arguments = args,
                        SessionId = _session.SessionId,
                        Cwd = _session.Cwd,
                        LogsDirectory = _session.LogsDirectory,
                        Progress = progress,
                    }, null, ct).ConfigureAwait(false);
                }
                finally
                {
                    if (progress is not null)
                    {
                        await progress.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SendResultAsync(id, Cancelled, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return await SendResultAsync(id, result, outcome == PermissionOutcomeKind.Cancelled ? CancellationToken.None : ct).ConfigureAwait(false);
    }

    private async Task<ToolResult> InvokeAsync(
        ITool tool, ToolInvocation invocation, IReadOnlyList<ToolLocation>? inputLocations, CancellationToken ct)
    {
        ToolResult result;
        try
        {
            result = await tool.ExecuteAsync(invocation, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = new ToolResult($"Tool '{tool.Name}' failed: {ex.Message}", IsError: true);
        }

        return PrepareResult(result, inputLocations);
    }

    public async Task SynthesizeCancelledResultsAsync(IReadOnlyList<SessionToolCall> calls, int entriesBefore)
    {
        var written = new HashSet<string>(
            _session.GetWrittenToolResultCallIds(entriesBefore),
            StringComparer.Ordinal);
        foreach (var pendingCall in calls)
        {
            if (written.Contains(pendingCall.CallId))
            {
                continue;
            }

            try
            {
                await CompleteAsync(
                    pendingCall,
                    Cancelled,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _trace.Log("warn", $"synthetic cancelled tool_result failed for {pendingCall.CallId}: {ex.Message}");
            }
        }
    }

    private Task<ToolResult> ExecuteSubToolFromJsonAsync(string fullName, string argsJson, CancellationToken ct)
    {
        JsonElement args;
        try
        {
            args = ParseArguments(argsJson);
        }
        catch (JsonException ex)
        {
            return Task.FromResult(new ToolResult($"Invalid arguments JSON for MCP tool '{fullName}': {ex.Message}", IsError: true));
        }

        return ExecuteSubToolAsync(fullName, args, ct);
    }

    private static JsonElement ParseArguments(string? json) =>
        string.IsNullOrWhiteSpace(json) || json == "{}" ? EmptyArguments : JsonElement.Parse(json);

    private ToolResult PrepareResult(ToolResult result, IReadOnlyList<ToolLocation>? inputLocations)
    {
        var output = _truncator.Truncate(result.Output).Text;
        IReadOnlyList<ImagePart>? images = null;
        if (result.Images is { Count: > 0 })
        {
            images = _images.Prepare(result.Images, out var warning) ?? [];
            if (warning is not null)
            {
                _trace.Log("images", warning);
            }
        }

        var locations = result.Locations ?? inputLocations;
        return ReferenceEquals(output, result.Output) && images == result.Images && locations == result.Locations
            ? result
            : result with { Output = output, Images = images, Locations = locations };
    }

    private async Task<ToolResult> CompleteAsync(
        SessionToolCall call, ToolResult result, CancellationToken ct, IReadOnlyList<ToolLocation>? inputLocations = null)
    {
        await _session.RecordToolResultAsync(call, result, ct).ConfigureAwait(false);
        return await SendResultAsync(call.CallId, result, ct, inputLocations).ConfigureAwait(false);
    }

    private async Task<ToolResult> SendResultAsync(
        string callId, ToolResult result, CancellationToken ct, IReadOnlyList<ToolLocation>? inputLocations = null)
    {
        await _host.SendToolUpdateAsync(_session.SessionId, ToolUpdate.Finished(callId, result, inputLocations), ct).ConfigureAwait(false);
        return result;
    }
}
