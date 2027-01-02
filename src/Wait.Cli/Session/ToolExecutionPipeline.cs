using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>
/// Tool execution collaborator: argument parsing, ACP tool_call updates, permission checks,
/// tool invocation, output truncation/image preparation and tool_result persistence.
/// </summary>
public sealed class ToolExecutionPipeline : IToolExecutionPipeline
{
    private const int MaxAcpDiffBytes = 8 * 1024 * 1024;

    // Hosts cap inline image content blocks (Orca: 10 MiB decoded per image, 16 MiB NDJSON frame),
    // so oversized images stay in the model context and session store but are not echoed over ACP.
    private const int MaxAcpImageBase64Chars = 8 * 1024 * 1024;

    private readonly ToolRegistry _registry;
    private readonly PermissionCoordinator _permissions;
    private readonly ToolOutputTruncator _truncator;
    private readonly ImagePipeline _images;
    private readonly ISessionHostSink _host;
    private readonly IToolExecutionSession _session;
    private readonly TraceLogger _trace;
    private int _subCallCounter;

    public ToolExecutionPipeline(
        ToolRegistry registry,
        PermissionCoordinator permissions,
        ToolOutputTruncator truncator,
        ImagePipeline images,
        ISessionHostSink host,
        IToolExecutionSession session,
        TraceLogger trace)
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
    }

    public async Task<ToolExecutionOutcome> ExecuteAsync(SessionToolCall toolCall, CancellationToken ct)
    {
        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(toolCall.ArgumentsJson) ? "{}" : toolCall.ArgumentsJson);
            args = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            args = AcpJsonContext.ToElement(
                new Dictionary<string, string>(),
                AcpJsonContext.Default.DictionaryStringString);
        }

        var rawInput = args;
        var hasTool = _registry.TryGetVisible(toolCall.Name, out var tool);
        var displayName = toolCall.Name;
        var title = tool?.Name switch
        {
            "shell" => $"shell: {TruncateText(GetString(args, "command") ?? toolCall.Name, 60)}",
            "webfetch" => $"webfetch: {TruncateText(GetString(args, "url") ?? toolCall.Name, 80)}",
            "websearch" => $"websearch: {TruncateText(GetString(args, "query") ?? toolCall.Name, 80)}",
            "compact" => "compact: summarize earlier turns",
            _ => $"{displayName}: {TruncateText(GetString(args, "path") ?? toolCall.Name, 60)}",
        };
        var kind = ToolKinds.FromPermissionAction(tool?.PermissionAction);
        var inputLocations = ResolveInputLocations(args, _session.Cwd, tool?.Name);

        await _host.SendToolUpdateAsync(_session.SessionId, new AcpToolCallUpdate(
            SessionUpdate: "tool_call",
            ToolCallId: toolCall.CallId,
            Title: title,
            Kind: kind,
            Status: "pending",
            RawInput: rawInput,
            Locations: ToAcpLocations(inputLocations)), ct).ConfigureAwait(false);

        if (tool is null)
        {
            const string unknown = "Unknown tool: ";
            var output = unknown + toolCall.Name;
            await CompleteToolCallAsync(toolCall, output, isError: true, images: null, rawOutput: null, ct).ConfigureAwait(false);
            return new ToolExecutionOutcome(output, IsError: true);
        }

        var action = tool.PermissionAction;
        var resource = tool.PermissionResource(args, _session.Cwd);
        var permAction = action;
        var permResource = resource;

        var externalTarget = ExternalDirectoryTarget(action, resource, args);
        string? resolvedWaitSessionPath = null;
        if (externalTarget is not null &&
            externalTarget.StartsWith("wait://", StringComparison.OrdinalIgnoreCase))
        {
            resolvedWaitSessionPath = ResolveCrossWorkspaceWaitSessionPath(externalTarget);
            externalTarget = resolvedWaitSessionPath;
        }

        PermissionEffect external;
        string canonicalExternalPath = externalTarget ?? string.Empty;
        if (externalTarget is null)
        {
            external = PermissionEffect.Allow;
        }
        else
        {
            external = _permissions.CheckExternalDirectory(externalTarget, _session.Cwd, out canonicalExternalPath);
        }

        // For file actions, evaluate the canonical link-resolved path whenever it escapes cwd or
        // resolves a symlink to a different location so symlink targets cannot bypass read/edit
        // deny rules or hard-deny policies. Preserve the tool's raw resource string otherwise.
        var useCanonicalForAction = false;
        if (externalTarget is not null &&
            resolvedWaitSessionPath is null &&
            action is "read" or "edit" &&
            !string.IsNullOrEmpty(canonicalExternalPath))
        {
            if (external != PermissionEffect.Allow)
            {
                useCanonicalForAction = true;
            }
            else
            {
                try
                {
                    var unresolved = Path.GetFullPath(externalTarget, _session.Cwd);
                    var comparison = OperatingSystem.IsWindows()
                        ? StringComparison.OrdinalIgnoreCase
                        : StringComparison.Ordinal;
                    useCanonicalForAction = !string.Equals(unresolved, canonicalExternalPath, comparison);
                }
                catch
                {
                    useCanonicalForAction = true;
                }
            }
        }

        var effectiveActionResource = useCanonicalForAction ? canonicalExternalPath : resource;

        // Fail fast on static Deny BEFORE preparing a tool plan (which reads target files from disk).
        if (external == PermissionEffect.Deny)
        {
            var denied = $"Permission denied: external_directory {canonicalExternalPath}";
            await CompleteToolCallAsync(toolCall, denied, isError: true, images: null, rawOutput: null, ct, inputLocations).ConfigureAwait(false);
            return new ToolExecutionOutcome(denied, IsError: true);
        }

        if (_permissions.EvaluateStatic(action, effectiveActionResource) == PermissionEffect.Deny)
        {
            var denied = $"Permission denied: {action} {effectiveActionResource}";
            await CompleteToolCallAsync(toolCall, denied, isError: true, images: null, rawOutput: null, ct, inputLocations).ConfigureAwait(false);
            return new ToolExecutionOutcome(denied, IsError: true);
        }

        var plan = PrepareToolPlan(tool, args);
        var previewDiffs = plan?.Diffs;
        var permissionCall = new AcpPermissionToolCall(
            toolCall.CallId,
            title,
            kind,
            "pending",
            rawInput,
            BuildToolContent(null, previewDiffs),
            ToAcpLocations(inputLocations));

        PermissionOutcomeKind outcome;
        try
        {
            if (external != PermissionEffect.Allow)
            {
                permAction = "external_directory";
                permResource = canonicalExternalPath;
                outcome = await _permissions.AuthorizeAsync(
                    permAction,
                    permResource,
                    toolCall.Name,
                    permissionCall,
                    AskHostAsync,
                    ct,
                    forceAsk: _session.ForceAsk(permAction)).ConfigureAwait(false);
                if (outcome == PermissionOutcomeKind.Allow)
                {
                    permAction = action;
                    permResource = effectiveActionResource;
                    outcome = await _permissions.AuthorizeAsync(
                        action,
                        effectiveActionResource,
                        toolCall.Name,
                        permissionCall,
                        AskHostAsync,
                        ct,
                        forceAsk: _session.ForceAsk(action)).ConfigureAwait(false);
                }
            }
            else
            {
                permAction = action;
                permResource = effectiveActionResource;
                outcome = await _permissions.AuthorizeAsync(
                    action,
                    effectiveActionResource,
                    toolCall.Name,
                    permissionCall,
                    AskHostAsync,
                    ct,
                    forceAsk: _session.ForceAsk(action)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CompleteToolCallAsync(toolCall, "[Tool execution cancelled]", isError: true, images: null, rawOutput: null, CancellationToken.None, inputLocations).ConfigureAwait(false);
            throw;
        }

        if (outcome == PermissionOutcomeKind.Cancelled)
        {
            await CompleteToolCallAsync(toolCall, "[Permission request cancelled]", isError: true, images: null, rawOutput: null, CancellationToken.None, inputLocations).ConfigureAwait(false);
            throw new PermissionCancelledException();
        }

        if (outcome == PermissionOutcomeKind.Deny)
        {
            var denied = $"Permission denied: {permAction} {permResource}";
            await CompleteToolCallAsync(toolCall, denied, isError: true, images: null, rawOutput: null, ct, inputLocations).ConfigureAwait(false);
            return new ToolExecutionOutcome(denied, IsError: true);
        }

        await _host.SendToolUpdateAsync(_session.SessionId, new AcpToolCallUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: toolCall.CallId,
            Status: "in_progress",
            Locations: ToAcpLocations(inputLocations)), ct).ConfigureAwait(false);

        // Persist the tool start before executing so a crash leaves a recoverable marker.
        var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _session.AddPendingToolCall(toolCall.CallId, toolCall.Name);
        _session.AppendToolExecutionStart(
            toolCall.CallId,
            toolCall.Name,
            startedAt,
            command: GetString(args, "command"),
            path: GetString(args, "path"));

        ToolResult result;
        try
        {
            var invocation = new ToolInvocation
            {
                CallId = toolCall.CallId,
                Arguments = args,
                SessionId = _session.SessionId,
                Cwd = _session.Cwd,
                LogsDirectory = _session.LogsDirectory,
                SubToolCaller = ExecuteSubToolFromJsonAsync,
                RequestCompact = _session.RequestCompact,
                Plan = plan,
            };
            result = await tool.ExecuteAsync(invocation, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CompleteToolCallAsync(toolCall, "[Tool execution cancelled]", isError: true, images: null, rawOutput: null, CancellationToken.None, inputLocations).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            result = new ToolResult($"Tool '{toolCall.Name}' failed: {ex.Message}", IsError: true);
        }

        var truncated = _truncator.Truncate(result.Output ?? string.Empty);
        var images = result.Images is { Count: > 0 } ? PrepareImagesForStorage(result.Images) : null;
        await CompleteToolCallAsync(
            toolCall,
            truncated.Text,
            result.IsError,
            images,
            result.RawOutput,
            ct,
            result.Locations ?? inputLocations,
            result.Diffs).ConfigureAwait(false);

        return new ToolExecutionOutcome(
            truncated.Text,
            result.IsError,
            images,
            result.Title,
            result.Kind,
            result.Locations ?? inputLocations,
            result.RawOutput,
            result.Diffs);
    }

    /// <summary>
    /// Executes an MCP tool on behalf of a code-mode script. Unlike a model tool call, the sub call
    /// only emits ACP tool_call/tool_call_update events and permission checks; it deliberately does
    /// NOT append a tool_result to the session store so tool_use/tool_result pairing stays valid.
    /// </summary>
    public async Task<ToolExecutionOutcome> ExecuteSubToolAsync(string toolName, JsonElement args, CancellationToken ct)
    {
        if (!_registry.TryGet(toolName, out var tool) || tool is not IMcpTool)
        {
            return new ToolExecutionOutcome($"Unknown MCP tool: {toolName}", IsError: true);
        }

        var subCallId = $"call_{Interlocked.Increment(ref _subCallCounter)}";
        var title = $"mcp: {toolName}";
        var resource = tool.PermissionResource(args, _session.Cwd);
        var subAction = tool.PermissionAction;

        await _host.SendToolUpdateAsync(_session.SessionId, new AcpToolCallUpdate(
            SessionUpdate: "tool_call",
            ToolCallId: subCallId,
            Title: title,
            Kind: "other",
            Status: "pending",
            RawInput: args), ct).ConfigureAwait(false);

        var permissionCall = new AcpPermissionToolCall(subCallId, title, "other", "pending", args);
        PermissionOutcomeKind outcome;
        try
        {
            outcome = await _permissions.AuthorizeAsync(
                subAction,
                resource,
                toolName,
                permissionCall,
                AskHostAsync,
                ct,
                forceAsk: _session.ForceAsk(subAction)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SendSubToolUpdateAsync(subCallId, "failed", "[Tool execution cancelled]", null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (outcome == PermissionOutcomeKind.Cancelled)
        {
            const string cancelled = "[Permission request cancelled]";
            await SendSubToolUpdateAsync(subCallId, "failed", cancelled, null, CancellationToken.None).ConfigureAwait(false);
            return new ToolExecutionOutcome(cancelled, IsError: true);
        }

        if (outcome == PermissionOutcomeKind.Deny)
        {
            var denied = $"Permission denied: mcp {resource}";
            await SendSubToolUpdateAsync(subCallId, "failed", denied, null, ct).ConfigureAwait(false);
            return new ToolExecutionOutcome(denied, IsError: true);
        }

        await _host.SendToolUpdateAsync(_session.SessionId, new AcpToolCallUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: subCallId,
            Status: "in_progress"), ct).ConfigureAwait(false);

        ToolResult result;
        try
        {
            var subInvocation = new ToolInvocation
            {
                CallId = subCallId,
                Arguments = args,
                SessionId = _session.SessionId,
                Cwd = _session.Cwd,
                LogsDirectory = _session.LogsDirectory,
            };
            result = await tool.ExecuteAsync(subInvocation, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SendSubToolUpdateAsync(subCallId, "failed", "[Tool execution cancelled]", null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            result = new ToolResult($"Tool '{toolName}' failed: {ex.Message}", IsError: true);
        }

        var truncated = _truncator.Truncate(result.Output ?? string.Empty);
        var preparedImages = result.Images is { Count: > 0 } ? PrepareImagesForStorage(result.Images) : null;
        await SendSubToolUpdateAsync(
            subCallId,
            result.IsError ? "failed" : "completed",
            truncated.Text,
            result.RawOutput,
            ct,
            result.Locations,
            result.Diffs,
            preparedImages).ConfigureAwait(false);

        return new ToolExecutionOutcome(
            truncated.Text,
            result.IsError,
            preparedImages,
            result.Title,
            result.Kind,
            result.Locations,
            result.RawOutput,
            result.Diffs);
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
                await CompleteToolCallAsync(
                    pendingCall,
                    "[Tool execution cancelled]",
                    isError: true,
                    images: null,
                    rawOutput: null,
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _trace.Log("warn", $"synthetic cancelled tool_result failed for {pendingCall.CallId}: {ex.Message}");
            }
        }
    }

    private async Task<ToolResult> ExecuteSubToolFromJsonAsync(string fullName, string argsJson, CancellationToken ct)
    {
        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
            args = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return new ToolResult($"Invalid arguments JSON for MCP tool '{fullName}': {ex.Message}", IsError: true);
        }

        var outcome = await ExecuteSubToolAsync(fullName, args, ct).ConfigureAwait(false);
        return outcome.ToToolResult();
    }

    private Task<RequestPermissionResponse> AskHostAsync(RequestPermissionParams request, CancellationToken ct) =>
        _host.RequestPermissionAsync(request with { SessionId = _session.SessionId }, ct);

    private List<ImagePart>? PrepareImagesForStorage(IReadOnlyList<ImagePart> images)
    {
        var prepared = _images.Prepare(images, out var warning);
        if (warning is not null)
        {
            _trace.Log("images", warning);
        }

        return prepared?.ToList() ?? [];
    }

    private async Task SendSubToolUpdateAsync(
        string callId,
        string status,
        string? output,
        JsonElement? rawOutput,
        CancellationToken ct,
        IReadOnlyList<ToolLocation>? locations = null,
        IReadOnlyList<ToolDiff>? diffs = null,
        IReadOnlyList<ImagePart>? images = null)
    {
        await _host.SendToolUpdateAsync(_session.SessionId, new AcpToolCallUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: callId,
            Status: status,
            Content: BuildToolContent(output, diffs, images),
            RawOutput: rawOutput,
            Locations: ToAcpLocations(locations)), ct).ConfigureAwait(false);
    }

    private async Task CompleteToolCallAsync(
        SessionToolCall toolCall,
        string output,
        bool isError,
        IReadOnlyList<ImagePart>? images,
        JsonElement? rawOutput,
        CancellationToken ct,
        IReadOnlyList<ToolLocation>? locations = null,
        IReadOnlyList<ToolDiff>? diffs = null)
    {
        _session.AppendToolResult(toolCall.CallId, toolCall.Name, output, isError, images);
        _session.RemovePendingToolCall(toolCall.CallId);
        _session.MarkActivity();
        await _session.SendUsageUpdateAsync(useEstimate: true, ct).ConfigureAwait(false);

        await _host.SendToolUpdateAsync(_session.SessionId, new AcpToolCallUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: toolCall.CallId,
            Status: isError ? "failed" : "completed",
            Content: BuildToolContent(output, diffs, images),
            RawOutput: rawOutput,
            Locations: ToAcpLocations(locations)), ct).ConfigureAwait(false);
    }

    private List<AcpToolContentItem>? BuildToolContent(
        string? output,
        IReadOnlyList<ToolDiff>? diffs,
        IReadOnlyList<ImagePart>? images = null)
    {
        var items = new List<AcpToolContentItem>();
        if (output is not null)
        {
            items.Add(new AcpToolContentItem("content", new AcpContentBlock("text", Text: output)));
        }

        if (images is { Count: > 0 })
        {
            foreach (var image in images)
            {
                if (image.Data is not { Length: > 0 })
                {
                    continue;
                }

                var base64 = Convert.ToBase64String(image.Data);
                if (base64.Length > MaxAcpImageBase64Chars)
                {
                    _trace.Log("images", $"image omitted from ACP tool content: {base64.Length} base64 chars > {MaxAcpImageBase64Chars}");
                    continue;
                }

                items.Add(new AcpToolContentItem(
                    "content",
                    new AcpContentBlock("image", MimeType: image.MimeType, Data: base64)));
            }
        }

        if (diffs is { Count: > 0 })
        {
            long totalBytes = 0;
            foreach (var diff in diffs)
            {
                totalBytes += Encoding.UTF8.GetByteCount(diff.OldText ?? string.Empty) +
                              Encoding.UTF8.GetByteCount(diff.NewText);
            }

            if (totalBytes <= MaxAcpDiffBytes)
            {
                foreach (var diff in diffs)
                {
                    items.Add(new AcpToolContentItem(
                        "diff",
                        Path: diff.Path,
                        OldText: diff.OldText,
                        NewText: diff.NewText));
                }
            }
        }

        return items.Count == 0 ? null : items;
    }

    private static List<AcpToolLocation>? ToAcpLocations(IReadOnlyList<ToolLocation>? locations)
    {
        if (locations is not { Count: > 0 })
        {
            return null;
        }

        var result = new List<AcpToolLocation>(locations.Count);
        foreach (var location in locations)
        {
            result.Add(new AcpToolLocation(location.Path, location.Line));
        }

        return result;
    }

    private static List<ToolLocation>? ResolveInputLocations(JsonElement args, string cwd, string? toolName)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty("path", out var pathProp) &&
            pathProp.ValueKind == JsonValueKind.String)
        {
            var rawPath = pathProp.GetString();
            if (!string.IsNullOrWhiteSpace(rawPath) &&
                !rawPath.StartsWith("wait://", StringComparison.OrdinalIgnoreCase) &&
                !rawPath.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    var fullPath = Path.IsPathRooted(rawPath)
                        ? rawPath
                        : Path.GetFullPath(Path.Combine(cwd, rawPath));
                    return [new ToolLocation(fullPath)];
                }
                catch (Exception)
                {
                    return null;
                }
            }
        }

        return toolName is "shell" or "glob" or "grep"
            ? [new ToolLocation(cwd)]
            : null;
    }

    private IToolPlan? PrepareToolPlan(ITool tool, JsonElement args)
    {
        if (tool is not IPlannedTool planned)
        {
            return null;
        }

        try
        {
            return planned.PreparePlan(args, _session.Cwd);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private string? ResolveCrossWorkspaceWaitSessionPath(string rawUri)
    {
        if (string.IsNullOrWhiteSpace(_session.LogsDirectory))
        {
            return null;
        }

        try
        {
            var logsDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_session.LogsDirectory));
            var currentSessionDir = Path.GetDirectoryName(logsDir);
            if (string.IsNullOrEmpty(currentSessionDir))
            {
                return null;
            }

            var sessionRoot = Path.GetDirectoryName(currentSessionDir);
            if (string.IsNullOrEmpty(sessionRoot))
            {
                return null;
            }

            var resolved = SessionSelector.Resolve(rawUri, sessionRoot, _session.SessionId);
            if (resolved.Status != SessionSelectorStatus.Ok)
            {
                return null;
            }

            var file = SessionStore.FindSessionFile(sessionRoot, resolved.SessionId);
            if (string.IsNullOrEmpty(file))
            {
                return null;
            }

            var targetDir = Path.GetDirectoryName(Path.GetFullPath(file));
            if (string.IsNullOrEmpty(targetDir))
            {
                return null;
            }

            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(
                Path.TrimEndingDirectorySeparator(targetDir),
                Path.TrimEndingDirectorySeparator(currentSessionDir),
                comparison)
                ? null
                : file;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ExternalDirectoryTarget(string action, string resource, JsonElement args)
    {
        switch (action)
        {
            case "read":
            case "edit":
                return string.IsNullOrWhiteSpace(resource) ? null : resource;
            case "glob":
            case "grep":
            {
                var path = GetString(args, "path");
                return string.IsNullOrWhiteSpace(path) ? null : path;
            }
            case "shell":
            case "execute":
            {
                var workdir = GetString(args, "workdir");
                return string.IsNullOrWhiteSpace(workdir) ? null : workdir;
            }
            default:
                return null;
        }
    }

    private static string? GetString(JsonElement args, string name)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static string TruncateText(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        return SessionFormat.SafePrefix(text, max) + "…";
    }
}
