using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Dialect;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Tools;
using Wait.Cli.Tools.CodeMode;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

public sealed partial class SessionRuntime
{
    private static PendingToolCall EnsureCall(List<PendingToolCall> calls, int index)
    {
        while (calls.Count <= index)
        {
            calls.Add(new PendingToolCall { Index = calls.Count });
        }

        return calls[index];
    }

    private async Task ExecuteToolCallAsync(SessionToolCall call, CancellationToken ct)
    {
        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            args = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            args = AcpJsonContext.ToElement(
                new Dictionary<string, string>(),
                AcpJsonContext.Default.DictionaryStringString);
        }

        var rawInput = args;
        var hasTool = _registry.TryGet(call.Name, out var tool);
        var displayName = call.Name;
        var title = tool?.Name switch
        {
            "shell" => $"shell: {TruncateText(GetString(args, "command") ?? call.Name, 60)}",
            "webfetch" => $"webfetch: {TruncateText(GetString(args, "url") ?? call.Name, 80)}",
            "websearch" => $"websearch: {TruncateText(GetString(args, "query") ?? call.Name, 80)}",
            _ => $"{displayName}: {TruncateText(GetString(args, "path") ?? call.Name, 60)}",
        };
        var kind = tool?.PermissionAction switch
        {
            "read" => "read",
            "edit" => "edit",
            "shell" or "execute" => "execute",
            "webfetch" => "fetch",
            "websearch" => "search",
            "glob" or "grep" => "search",
            "mcp" => "other",
            _ => "other",
        };
        var inputLocations = ResolveInputLocations(args, Cwd, tool?.Name);

        await _manager.SendUpdateRawAsync(SessionId, new AcpToolCallUpdate(
            SessionUpdate: "tool_call",
            ToolCallId: call.CallId,
            Title: title,
            Kind: kind,
            Status: "pending",
            RawInput: rawInput,
            Locations: ToAcpLocations(inputLocations)), ct).ConfigureAwait(false);

        if (tool is null)
        {
            await CompleteToolCallAsync(call, $"Unknown tool: {call.Name}", isError: true, images: null, rawOutput: null, ct).ConfigureAwait(false);
            return;
        }

        var action = tool.PermissionAction;
        var resource = tool.PermissionResource(args, Cwd);
        var previewDiffs = PreviewToolDiffs(tool, args);
        var permissionCall = new AcpPermissionToolCall(
            call.CallId,
            title,
            kind,
            "pending",
            rawInput,
            BuildToolContent(null, previewDiffs),
            ToAcpLocations(inputLocations));
        var permAction = action;
        var permResource = resource;

        PermissionOutcomeKind outcome;
        try
        {
            var externalTarget = ExternalDirectoryTarget(action, resource, args);
            var external = externalTarget is null
                || externalTarget.StartsWith("wait://", StringComparison.OrdinalIgnoreCase)
                ? PermissionEffect.Allow
                : _permissions.CheckExternalDirectory(externalTarget, Cwd);
            if (external != PermissionEffect.Allow)
            {
                var fullPath = externalTarget!;
                if (!fullPath.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        fullPath = Path.GetFullPath(Path.Combine(Cwd, fullPath));
                    }
                    catch (Exception)
                    {
                        fullPath = externalTarget!;
                    }
                }

                permAction = "external_directory";
                permResource = fullPath;
                outcome = await _permissions.AuthorizeAsync(
                    permAction,
                    permResource,
                    call.Name,
                    permissionCall,
                    (req, token) => _manager.RequestPermissionAsync(SessionId, req, token),
                    ct,
                    forceAsk: ForceAsk(permAction)).ConfigureAwait(false);
                if (outcome == PermissionOutcomeKind.Allow)
                {
                    permAction = action;
                    permResource = resource;
                    outcome = await _permissions.AuthorizeAsync(
                        action,
                        resource,
                        call.Name,
                        permissionCall,
                        (req, token) => _manager.RequestPermissionAsync(SessionId, req, token),
                        ct,
                        forceAsk: ForceAsk(action)).ConfigureAwait(false);
                }
            }
            else
            {
                outcome = await _permissions.AuthorizeAsync(
                    action,
                    resource,
                    call.Name,
                    permissionCall,
                    (req, token) => _manager.RequestPermissionAsync(SessionId, req, token),
                    ct,
                    forceAsk: ForceAsk(action)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CompleteToolCallAsync(call, "[Tool execution cancelled]", isError: true, images: null, rawOutput: null, CancellationToken.None, inputLocations).ConfigureAwait(false);
            throw;
        }

        if (outcome == PermissionOutcomeKind.Cancelled)
        {
            await CompleteToolCallAsync(call, "[Permission request cancelled]", isError: true, images: null, rawOutput: null, CancellationToken.None, inputLocations).ConfigureAwait(false);
            throw new PermissionCancelledException();
        }

        if (outcome == PermissionOutcomeKind.Deny)
        {
            await CompleteToolCallAsync(call, $"Permission denied: {permAction} {permResource}", isError: true, images: null, rawOutput: null, ct, inputLocations).ConfigureAwait(false);
            return;
        }

        await _manager.SendUpdateRawAsync(SessionId, new AcpToolCallUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: call.CallId,
            Status: "in_progress",
            Locations: ToAcpLocations(inputLocations)), ct).ConfigureAwait(false);

        // Persist the tool start before executing so a crash leaves a recoverable marker.
        var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _pendingToolCalls[call.CallId] = call.Name;
        _store.AppendToolExecutionStart(
            call.CallId,
            call.Name,
            startedAt,
            command: GetString(args, "command"),
            path: GetString(args, "path"));

        ToolResult result;
        try
        {
            var invocation = new ToolInvocation
            {
                CallId = call.CallId,
                Arguments = args,
                SessionId = SessionId,
                Cwd = Cwd,
                LogsDirectory = _overflow.LogsDirectory,
                SubToolCaller = ExecuteSubToolAsync,
            };
            result = await tool.ExecuteAsync(invocation, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CompleteToolCallAsync(call, "[Tool execution cancelled]", isError: true, images: null, rawOutput: null, CancellationToken.None, inputLocations).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            result = new ToolResult($"Tool '{call.Name}' failed: {ex.Message}", IsError: true);
        }

        var truncated = _truncator.Truncate(result.Output ?? string.Empty);
        var images = result.Images is { Count: > 0 } ? PrepareImagesForStorage(result.Images) : null;
        await CompleteToolCallAsync(
            call,
            truncated.Text,
            result.IsError,
            images,
            result.RawOutput,
            ct,
            result.Locations ?? inputLocations,
            result.Diffs).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes an MCP tool on behalf of a code-mode script. Unlike a model tool call, the sub call
    /// only emits ACP tool_call/tool_call_update events and permission checks; it deliberately does
    /// NOT append a tool_result to the session store so tool_use/tool_result pairing stays valid.
    /// </summary>
    private async Task<ToolResult> ExecuteSubToolAsync(string fullName, string argsJson, CancellationToken ct)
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

        if (!_registry.TryGet(fullName, out var tool) || tool is not IMcpTool)
        {
            return new ToolResult($"Unknown MCP tool: {fullName}", IsError: true);
        }

        var subCallId = $"call_{Interlocked.Increment(ref _subCallCounter)}";
        var title = $"mcp: {fullName}";
        var resource = tool.PermissionResource(args, Cwd);
        var subAction = tool.PermissionAction;

        await _manager.SendUpdateRawAsync(SessionId, new AcpToolCallUpdate(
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
                fullName,
                permissionCall,
                (req, token) => _manager.RequestPermissionAsync(SessionId, req, token),
                ct,
                forceAsk: ForceAsk(subAction)).ConfigureAwait(false);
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
            return new ToolResult(cancelled, IsError: true);
        }

        if (outcome == PermissionOutcomeKind.Deny)
        {
            var denied = $"Permission denied: mcp {resource}";
            await SendSubToolUpdateAsync(subCallId, "failed", denied, null, ct).ConfigureAwait(false);
            return new ToolResult(denied, IsError: true);
        }

        await _manager.SendUpdateRawAsync(SessionId, new AcpToolCallUpdate(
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
                SessionId = SessionId,
                Cwd = Cwd,
                LogsDirectory = _overflow.LogsDirectory,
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
            result = new ToolResult($"Tool '{fullName}' failed: {ex.Message}", IsError: true);
        }

        var truncated = _truncator.Truncate(result.Output ?? string.Empty);
        await SendSubToolUpdateAsync(
            subCallId,
            result.IsError ? "failed" : "completed",
            truncated.Text,
            result.RawOutput,
            ct,
            result.Locations,
            result.Diffs).ConfigureAwait(false);

        return new ToolResult(
            truncated.Text,
            result.IsError,
            result.Images,
            result.Title,
            result.Kind,
            result.Locations,
            result.RawOutput,
            result.Diffs);
    }

    private async Task SendSubToolUpdateAsync(
        string callId,
        string status,
        string? output,
        JsonElement? rawOutput,
        CancellationToken ct,
        IReadOnlyList<ToolLocation>? locations = null,
        IReadOnlyList<ToolDiff>? diffs = null)
    {
        await _manager.SendUpdateRawAsync(SessionId, new AcpToolCallUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: callId,
            Status: status,
            Content: BuildToolContent(output, diffs),
            RawOutput: rawOutput,
            Locations: ToAcpLocations(locations)), ct).ConfigureAwait(false);
    }

    private async Task CompleteToolCallAsync(
        SessionToolCall call,
        string output,
        bool isError,
        IReadOnlyList<ImagePart>? images,
        JsonElement? rawOutput,
        CancellationToken ct,
        IReadOnlyList<ToolLocation>? locations = null,
        IReadOnlyList<ToolDiff>? diffs = null)
    {
        _store.AppendToolResult(call.CallId, call.Name, output, isError, ToSessionImages(images));
        _pendingToolCalls.TryRemove(call.CallId, out _);
        MarkActivity();
        await SendUsageUpdateAsync(ct, useEstimate: true).ConfigureAwait(false);

        await _manager.SendUpdateRawAsync(SessionId, new AcpToolCallUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: call.CallId,
            Status: isError ? "failed" : "completed",
            Content: BuildToolContent(output, diffs),
            RawOutput: rawOutput,
            Locations: ToAcpLocations(locations)), ct).ConfigureAwait(false);
    }

    private const int MaxAcpDiffBytes = 8 * 1024 * 1024;

    private static List<AcpToolContentItem>? BuildToolContent(string? output, IReadOnlyList<ToolDiff>? diffs)
    {
        var items = new List<AcpToolContentItem>();
        if (output is not null)
        {
            items.Add(new AcpToolContentItem("content", new AcpContentBlock("text", Text: output)));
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

    private IReadOnlyList<ToolDiff>? PreviewToolDiffs(ITool tool, JsonElement args)
    {
        if (tool is not IToolDiffPreview preview)
        {
            return null;
        }

        try
        {
            return preview.PreviewDiffs(args, Cwd);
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

    private static string TruncateTitle(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        return max <= 1
            ? SessionFormat.SafePrefix(text, max)
            : SessionFormat.SafePrefix(text, max - 1) + "…";
    }
}
