using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Wait.Cli.Runtime;
using Wait.Cli.Transport;

namespace Wait.Cli.Server;

/// <summary>
/// Standalone HTTP/1.1 + SSE control plane and event receiver plane for WAIT (<c>w8 serve</c>).
/// Exposes session lifecycle, turn prompt/cancel, mode/model/effort switching, interactive
/// permission resolution, and real-time SSE event streams without any ACP framing.
/// </summary>
public sealed class WaitControlServer : IAsyncDisposable
{
    private readonly WaitRuntimeHost _host;
    private readonly LocalHttpServer _server;

    public WaitControlServer(
        WaitRuntimeHost host,
        IPAddress bindAddress,
        int port,
        string? bearerToken = null,
        TraceLogger? trace = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        _host = host;
        _server = new LocalHttpServer(bindAddress, port, HandleRequestAsync, bearerToken, trace);
    }

    public string BaseUrl => _server.BaseUrl;

    public IPEndPoint BoundEndPoint => _server.BoundEndPoint;

    public void Start() => _server.Start();

    public ValueTask DisposeAsync() => _server.DisposeAsync();

    private async Task HandleRequestAsync(LocalHttpContext ctx, CancellationToken ct)
    {
        var req = ctx.Request;
        var path = req.Path.TrimEnd('/');
        if (path.Length == 0)
        {
            path = "/";
        }

        try
        {
            if (req.Method == "GET" && path == "/health")
            {
                await WriteJsonAsync(ctx, 200, _host.GetHealth(), RuntimeJsonContext.Default.HealthResponseDto, ct).ConfigureAwait(false);
                return;
            }

            if (req.Method == "GET" && path == "/v1/models")
            {
                req.Query.TryGetValue("cwd", out var cwd);
                var models = _host.ListModels(cwd);
                await WriteJsonAsync(ctx, 200, models, RuntimeJsonContext.Default.RuntimeModelsResponseDto, ct).ConfigureAwait(false);
                return;
            }

            if (req.Method == "GET" && path == "/v1/config")
            {
                req.Query.TryGetValue("cwd", out var cwd);
                var info = _host.InspectConfig(cwd);
                await WriteJsonAsync(ctx, 200, info, RuntimeJsonContext.Default.ConfigInspectResponseDto, ct).ConfigureAwait(false);
                return;
            }

            if (req.Method == "POST" && path == "/v1/config/validate")
            {
                var body = DeserializeOptional(req.Body, RuntimeJsonContext.Default.ConfigValidateRequestDto);
                var result = _host.ValidateConfig(body?.Cwd, body?.Strict ?? false);
                await WriteJsonAsync(ctx, 200, result, RuntimeJsonContext.Default.ConfigValidateResponseDto, ct).ConfigureAwait(false);
                return;
            }

            if (req.Method == "POST" && path == "/v1/permissions/test")
            {
                var body = DeserializeRequired(req.Body, RuntimeJsonContext.Default.PermissionTestRequestDto);
                var result = _host.TestPermission(body);
                await WriteJsonAsync(ctx, 200, result, RuntimeJsonContext.Default.PermissionTestResponseDto, ct).ConfigureAwait(false);
                return;
            }

            if (path == "/v1/permissions/approvals")
            {
                if (req.Method == "GET")
                {
                    req.Query.TryGetValue("workspace", out var workspace);
                    var list = _host.ListApprovals(workspace);
                    await WriteJsonAsync(ctx, 200, list, RuntimeJsonContext.Default.ApprovalsListResponseDto, ct).ConfigureAwait(false);
                    return;
                }

                if (req.Method == "DELETE")
                {
                    var body = DeserializeRequired(req.Body, RuntimeJsonContext.Default.ApprovalsDeleteRequestDto);
                    var deleted = _host.DeleteApprovals(body);
                    await WriteJsonAsync(ctx, 200, deleted, RuntimeJsonContext.Default.ApprovalsDeleteResponseDto, ct).ConfigureAwait(false);
                    return;
                }

                await WriteErrorAsync(ctx, 405, "method_not_allowed", $"Method {req.Method} not allowed on /v1/permissions/approvals.", ct).ConfigureAwait(false);
                return;
            }

            if (req.Method == "GET" && path.StartsWith("/v1/inspect/", StringComparison.Ordinal))
            {
                req.Query.TryGetValue("cwd", out var cwd);
                var topic = path["/v1/inspect/".Length..];
                switch (topic)
                {
                    case "mcp":
                    {
                        var connect = req.Query.TryGetValue("connect", out var connFlag) &&
                                      connFlag.Equals("true", StringComparison.OrdinalIgnoreCase);
                        var mcp = await _host.InspectMcpAsync(cwd, connect, ct).ConfigureAwait(false);
                        await WriteJsonAsync(ctx, 200, mcp, RuntimeJsonContext.Default.McpInspectResponseDto, ct).ConfigureAwait(false);
                        return;
                    }
                    case "skills":
                    {
                        var skills = _host.InspectSkills(cwd);
                        await WriteJsonAsync(ctx, 200, skills, RuntimeJsonContext.Default.SkillsInspectResponseDto, ct).ConfigureAwait(false);
                        return;
                    }
                    case "commands":
                    {
                        var commands = _host.InspectCommands(cwd);
                        await WriteJsonAsync(ctx, 200, commands, RuntimeJsonContext.Default.CommandsInspectResponseDto, ct).ConfigureAwait(false);
                        return;
                    }
                    case "tools":
                    {
                        var tools = _host.InspectTools(cwd);
                        await WriteJsonAsync(ctx, 200, tools, RuntimeJsonContext.Default.ToolsInspectResponseDto, ct).ConfigureAwait(false);
                        return;
                    }
                    case "prompt":
                    {
                        var prompt = _host.InspectPrompt(cwd);
                        await WriteJsonAsync(ctx, 200, prompt, RuntimeJsonContext.Default.PromptInspectResponseDto, ct).ConfigureAwait(false);
                        return;
                    }
                }
            }

            if (req.Method == "GET" && path == "/v1/events")
            {
                req.Query.TryGetValue("sessionId", out var filter);
                await StreamEventsAsync(ctx, filter, ct).ConfigureAwait(false);
                return;
            }

            if (path == "/v1/sessions")
            {
                if (req.Method == "GET")
                {
                    await WriteJsonAsync(ctx, 200, _host.ListSessions(), RuntimeJsonContext.Default.SessionListDto, ct).ConfigureAwait(false);
                    return;
                }

                if (req.Method == "POST")
                {
                    var body = DeserializeOptional(req.Body, RuntimeJsonContext.Default.OpenSessionRequestDto);
                    var snapshot = await _host.OpenSessionAsync(
                        new OpenSessionOptions(body?.Cwd, body?.Model, body?.Mode, body?.Effort),
                        ct).ConfigureAwait(false);
                    await WriteJsonAsync(ctx, 201, snapshot, RuntimeJsonContext.Default.SessionSnapshotDto, ct).ConfigureAwait(false);
                    return;
                }

                await WriteErrorAsync(ctx, 405, "method_not_allowed", $"Method {req.Method} not allowed on /v1/sessions.", ct).ConfigureAwait(false);
                return;
            }

            if (path.StartsWith("/v1/sessions/", StringComparison.Ordinal))
            {
                await HandleSessionRouteAsync(ctx, path["/v1/sessions/".Length..], ct).ConfigureAwait(false);
                return;
            }

            await WriteErrorAsync(ctx, 404, "not_found", $"Unknown endpoint: {req.Method} {req.Path}", ct).ConfigureAwait(false);
        }
        catch (RuntimeControlException ex)
        {
            if (!ctx.ResponseStarted)
            {
                await WriteErrorAsync(ctx, ex.StatusCode, ex.Code, ex.Message, ct).ConfigureAwait(false);
            }
        }
        catch (JsonException ex)
        {
            if (!ctx.ResponseStarted)
            {
                await WriteErrorAsync(ctx, 400, "invalid_json", $"Invalid JSON request body: {ex.Message}", ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!ctx.ResponseStarted)
            {
                await WriteErrorAsync(ctx, 500, "internal_error", ex.Message, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleSessionRouteAsync(LocalHttpContext ctx, string remainder, CancellationToken ct)
    {
        var req = ctx.Request;
        var segments = remainder.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0)
        {
            await WriteErrorAsync(ctx, 404, "not_found", "Missing session id.", ct).ConfigureAwait(false);
            return;
        }

        var sessionId = segments[0];

        if (segments.Length == 1)
        {
            if (req.Method == "GET")
            {
                var snapshot = _host.GetSession(sessionId);
                await WriteJsonAsync(ctx, 200, snapshot, RuntimeJsonContext.Default.SessionSnapshotDto, ct).ConfigureAwait(false);
                return;
            }

            if (req.Method == "DELETE")
            {
                var closeOnly = req.Query.TryGetValue("closeOnly", out var closeFlag) &&
                                closeFlag.Equals("true", StringComparison.OrdinalIgnoreCase);
                var ok = closeOnly
                    ? await _host.CloseSessionAsync(sessionId, ct).ConfigureAwait(false)
                    : await _host.DeleteSessionAsync(sessionId, ct).ConfigureAwait(false);
                if (!ok)
                {
                    await WriteErrorAsync(ctx, 404, "session_not_found", $"Session not found: {sessionId}", ct).ConfigureAwait(false);
                    return;
                }

                await WriteJsonAsync(ctx, 200, new ActionResultDto { Ok = true }, RuntimeJsonContext.Default.ActionResultDto, ct).ConfigureAwait(false);
                return;
            }

            await WriteErrorAsync(ctx, 405, "method_not_allowed", $"Method {req.Method} not allowed.", ct).ConfigureAwait(false);
            return;
        }

        var action = segments[1];
        if (segments.Length == 2)
        {
            switch (action)
            {
                case "load" when req.Method == "POST":
                {
                    var body = DeserializeOptional(req.Body, RuntimeJsonContext.Default.LoadSessionRequestDto);
                    var snapshot = await _host.LoadSessionAsync(new LoadSessionOptions(sessionId, body?.Cwd), ct).ConfigureAwait(false);
                    await WriteJsonAsync(ctx, 200, snapshot, RuntimeJsonContext.Default.SessionSnapshotDto, ct).ConfigureAwait(false);
                    return;
                }
                case "events" when req.Method == "GET":
                {
                    _ = _host.GetSession(sessionId);
                    await StreamEventsAsync(ctx, sessionId, ct).ConfigureAwait(false);
                    return;
                }
                case "prompt" when req.Method == "POST":
                {
                    var body = DeserializeRequired(req.Body, RuntimeJsonContext.Default.PromptRequestDto);
                    var wantsStream = WantsSse(req);
                    if (wantsStream)
                    {
                        await StreamPromptTurnAsync(ctx, sessionId, body, ct).ConfigureAwait(false);
                        return;
                    }

                    var response = await _host.PromptAsync(sessionId, body.Prompt ?? string.Empty, body.Images, ct).ConfigureAwait(false);
                    await WriteJsonAsync(ctx, 200, response, RuntimeJsonContext.Default.PromptResponseDto, ct).ConfigureAwait(false);
                    return;
                }
                case "cancel" when req.Method == "POST":
                {
                    var ok = _host.CancelTurn(sessionId);
                    if (!ok)
                    {
                        await WriteErrorAsync(ctx, 404, "session_not_found", $"Active session not found: {sessionId}", ct).ConfigureAwait(false);
                        return;
                    }

                    await WriteJsonAsync(ctx, 200, new ActionResultDto { Ok = true }, RuntimeJsonContext.Default.ActionResultDto, ct).ConfigureAwait(false);
                    return;
                }
                case "close" when req.Method == "POST":
                {
                    var ok = await _host.CloseSessionAsync(sessionId, ct).ConfigureAwait(false);
                    if (!ok)
                    {
                        await WriteErrorAsync(ctx, 404, "session_not_found", $"Session not found: {sessionId}", ct).ConfigureAwait(false);
                        return;
                    }

                    await WriteJsonAsync(ctx, 200, new ActionResultDto { Ok = true }, RuntimeJsonContext.Default.ActionResultDto, ct).ConfigureAwait(false);
                    return;
                }
                case "mode" when req.Method == "POST":
                {
                    var body = DeserializeRequired(req.Body, RuntimeJsonContext.Default.SetModeRequestDto);
                    var snapshot = _host.SetMode(sessionId, body.Mode ?? string.Empty);
                    await WriteJsonAsync(ctx, 200, snapshot, RuntimeJsonContext.Default.SessionSnapshotDto, ct).ConfigureAwait(false);
                    return;
                }
                case "model" when req.Method == "POST":
                {
                    var body = DeserializeRequired(req.Body, RuntimeJsonContext.Default.SetModelRequestDto);
                    var snapshot = _host.SetModel(sessionId, body.Model ?? string.Empty);
                    await WriteJsonAsync(ctx, 200, snapshot, RuntimeJsonContext.Default.SessionSnapshotDto, ct).ConfigureAwait(false);
                    return;
                }
                case "effort" when req.Method == "POST":
                {
                    var body = DeserializeRequired(req.Body, RuntimeJsonContext.Default.SetEffortRequestDto);
                    var snapshot = _host.SetEffort(sessionId, body.Effort ?? string.Empty);
                    await WriteJsonAsync(ctx, 200, snapshot, RuntimeJsonContext.Default.SessionSnapshotDto, ct).ConfigureAwait(false);
                    return;
                }
            }
        }
        else if (segments.Length == 3 && action == "permissions" && req.Method == "POST")
        {
            var requestId = segments[2];
            var body = DeserializeRequired(req.Body, RuntimeJsonContext.Default.PermissionDecisionRequestDto);
            var resolved = _host.ResolvePermission(sessionId, requestId, body.Decision ?? string.Empty);
            if (!resolved)
            {
                await WriteErrorAsync(
                    ctx,
                    404,
                    "permission_not_found",
                    $"Pending permission request '{requestId}' not found for session '{sessionId}'.",
                    ct).ConfigureAwait(false);
                return;
            }

            await WriteJsonAsync(ctx, 200, new ActionResultDto { Ok = true }, RuntimeJsonContext.Default.ActionResultDto, ct).ConfigureAwait(false);
            return;
        }

        await WriteErrorAsync(ctx, 404, "not_found", $"Unknown session route: {req.Method} {req.Path}", ct).ConfigureAwait(false);
    }

    private async Task StreamEventsAsync(LocalHttpContext ctx, string? sessionIdFilter, CancellationToken ct)
    {
        using var subscription = _host.Events.Subscribe(sessionIdFilter);
        using var sse = await ctx.StartSseAsync(ct).ConfigureAwait(false);
        await sse.WriteCommentAsync("connected", ct).ConfigureAwait(false);

        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pingTask = Task.Run(async () =>
        {
            while (!pingCts.Token.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(15), pingCts.Token).ConfigureAwait(false);
                    await sse.WriteCommentAsync("ping", pingCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }
        }, pingCts.Token);

        try
        {
            await foreach (var evt in subscription.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var json = JsonSerializer.Serialize(evt, RuntimeJsonContext.Default.RuntimeEvent);
                await sse.WriteEventAsync(evt.Type, evt.Seq.ToString(CultureInfo.InvariantCulture), json, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            pingCts.Cancel();
            try
            {
                await pingTask.ConfigureAwait(false);
            }
            catch
            {
            }

            try
            {
                await sse.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private async Task StreamPromptTurnAsync(
        LocalHttpContext ctx,
        string sessionId,
        PromptRequestDto body,
        CancellationToken ct)
    {
        using var subscription = _host.Events.Subscribe(sessionId);
        using var owner = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var promptTask = _host.PromptAsync(sessionId, body.Prompt ?? string.Empty, body.Images, owner.Token);
        // Surface admission errors (including session_busy) before sending SSE headers.
        if (promptTask.IsFaulted || promptTask.IsCanceled)
        {
            await promptTask.ConfigureAwait(false);
        }

        using var pingCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? pingTask = null;
        try
        {
            using var sse = await ctx.StartSseAsync(ct).ConfigureAwait(false);
            pingTask = Task.Run(async () =>
            {
                while (!pingCts.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(15), pingCts.Token).ConfigureAwait(false);
                        await sse.WriteCommentAsync("ping", pingCts.Token).ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }
                }
            }, CancellationToken.None);

            await foreach (var evt in subscription.ReadAllAsync(ct).ConfigureAwait(false))
            {
                var json = JsonSerializer.Serialize(evt, RuntimeJsonContext.Default.RuntimeEvent);
                await sse.WriteEventAsync(evt.Type, evt.Seq.ToString(CultureInfo.InvariantCulture), json, ct).ConfigureAwait(false);
                if (evt.Type is "turn_completed" or "turn_failed")
                {
                    break;
                }
            }

            await pingCts.CancelAsync().ConfigureAwait(false);
            if (pingTask is not null)
            {
                try
                {
                    await pingTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            await sse.CompleteAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            await pingCts.CancelAsync().ConfigureAwait(false);
            // A failed write can precede the read-side disconnect signal. Never cancel
            // by session ID: a later turn may already own the same session.
            await owner.CancelAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            await pingCts.CancelAsync().ConfigureAwait(false);
            if (pingTask is not null)
            {
                try
                {
                    await pingTask.ConfigureAwait(false);
                }
                catch
                {
                }
            }

            try
            {
                await promptTask.ConfigureAwait(false);
            }
            catch (RuntimeControlException)
            {
                // turn_failed already carried the error onto the SSE stream.
            }
        }
    }

    private static bool WantsSse(LocalHttpRequest req)
    {
        if (req.Query.TryGetValue("stream", out var streamFlag) &&
            streamFlag.Equals("true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return req.Headers.TryGetValue("accept", out var accept) &&
               accept.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase);
    }

    private static T? DeserializeOptional<T>(byte[] body, JsonTypeInfo<T> typeInfo) where T : class =>
        body.Length == 0 ? null : JsonSerializer.Deserialize(body, typeInfo);

    private static T DeserializeRequired<T>(byte[] body, JsonTypeInfo<T> typeInfo) where T : class
    {
        if (body.Length == 0)
        {
            throw new RuntimeControlException(400, "empty_body", "JSON request body is required.");
        }

        return JsonSerializer.Deserialize(body, typeInfo)
               ?? throw new RuntimeControlException(400, "invalid_json", "JSON request body was null.");
    }

    private static Task WriteJsonAsync<T>(
        LocalHttpContext ctx,
        int statusCode,
        T payload,
        JsonTypeInfo<T> typeInfo,
        CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, typeInfo);
        return ctx.WriteJsonAsync(statusCode, bytes, ct);
    }

    private static Task WriteErrorAsync(
        LocalHttpContext ctx,
        int statusCode,
        string code,
        string message,
        CancellationToken ct) =>
        WriteJsonAsync(
            ctx,
            statusCode,
            new ErrorResponseDto { Code = code, Message = message },
            RuntimeJsonContext.Default.ErrorResponseDto,
            ct);
}
