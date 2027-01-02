using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Wait.Cli.Cli;
using Wait.Cli.Dialect;
using Wait.Cli.Runtime;
using Wait.Cli.Server;
using Wait.Cli.Session;
using Wait.Cli.Transport;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Server;

public sealed class ControlAndReceiverPlaneTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "w8-ctrl-plane-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly string _cwd;
    private readonly string _sessionsRoot;
    private readonly string _approvalsPath;

    public ControlAndReceiverPlaneTests()
    {
        _cwd = Path.Combine(_root, "work");
        _sessionsRoot = Path.Combine(_root, "sessions");
        _approvalsPath = Path.Combine(_root, "always-allow.json");
        Directory.CreateDirectory(_cwd);
        Directory.CreateDirectory(_sessionsRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private string WriteOverlayConfig(string fakeBaseUrl)
    {
        var path = Path.Combine(_root, "config.jsonc");
        var escapedUrl = fakeBaseUrl.Replace("\\", "\\\\");
        File.WriteAllText(
            path,
            $$"""
            {
              "model": "fake/m1",
              "provider": {
                "fake": {
                  "api": "openai-completions",
                  "baseURL": "{{escapedUrl}}",
                  "auth": "none",
                  "models": {
                    "m1": {
                      "name": "Fake M1",
                      "limit": { "context": 64000, "output": 4096 },
                      "reasoning": true,
                      "thinking": { "efforts": ["low", "medium", "high"] }
                    },
                    "m2": {
                      "name": "Fake M2",
                      "limit": { "context": 64000, "output": 4096 }
                    }
                  }
                }
              }
            }
            """);
        return path;
    }

    private SessionWorkspaceFactory CreateFactory(string overlayConfig, TraceLogger trace, bool ephemeral = true) =>
        new(
            new OrcaAcpDialect(),
            trace,
            new WorkspaceFactoryOptions(
                OverlayConfigPath: overlayConfig,
                UntrustedProject: false,
                DisablePersistedApprovals: ephemeral,
                SessionRootOverride: _sessionsRoot,
                ApprovalsPath: _approvalsPath,
                OmpAgentDir: Path.Combine(_root, "no-omp")));

    [Fact]
    public async Task ControlServer_HealthModelsAuthLifecyclePromptAndGlobalSse_WorksEndToEnd()
    {
        await using var fakeModel = new FakeModelServer();
        fakeModel.EnqueueSse(FakeModelServer.TextResponse("Hello from standalone control plane!"));

        var cfg = WriteOverlayConfig(fakeModel.BaseUrl);
        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(cfg, trace);
        await using var host = new WaitRuntimeHost(factory, defaultCwd: _cwd, permissionMode: RuntimePermissionMode.AllowAll);
        await using var server = new WaitControlServer(host, IPAddress.Loopback, port: 0, bearerToken: "secret-token-123", trace: trace);
        server.Start();

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

        // 1. Unauthorized without token
        using (var unauth = await http.GetAsync("/health"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);
            Assert.Contains("Bearer", unauth.Headers.WwwAuthenticate.ToString());
        }

        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "secret-token-123");

        // 2. Health + Models
        using (var healthResp = await http.GetAsync("/health"))
        {
            Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);
            using var doc = JsonDocument.Parse(await healthResp.Content.ReadAsStringAsync());
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
        }

        using (var modelsResp = await http.GetAsync("/v1/models"))
        {
            Assert.Equal(HttpStatusCode.OK, modelsResp.StatusCode);
            using var doc = JsonDocument.Parse(await modelsResp.Content.ReadAsStringAsync());
            Assert.Equal("fake/m1", doc.RootElement.GetProperty("defaultModelId").GetString());
            Assert.True(doc.RootElement.GetProperty("models").GetArrayLength() >= 2);
        }

        // 3. Connect global SSE receiver plane BEFORE opening session
        using var sseCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var sseReq = new HttpRequestMessage(HttpMethod.Get, "/v1/events");
        using var sseResp = await http.SendAsync(sseReq, HttpCompletionOption.ResponseHeadersRead, sseCts.Token);
        Assert.Equal(HttpStatusCode.OK, sseResp.StatusCode);
        Assert.Equal("text/event-stream", sseResp.Content.Headers.ContentType?.MediaType);

        var receivedEvents = new List<string>();
        var turnCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sseStream = await sseResp.Content.ReadAsStreamAsync(sseCts.Token);
        using var sseReader = new StreamReader(sseStream, Encoding.UTF8);

        // Wait for initial ": connected" comment so subscription is guaranteed live.
        var firstLine = await sseReader.ReadLineAsync(sseCts.Token);
        Assert.Equal(": connected", firstLine);

        var ssePump = Task.Run(async () =>
        {
            string? currentEvent = null;
            while (!sseCts.Token.IsCancellationRequested)
            {
                var line = await sseReader.ReadLineAsync(sseCts.Token);
                if (line is null)
                {
                    break;
                }

                if (line.StartsWith("event: ", StringComparison.Ordinal))
                {
                    currentEvent = line["event: ".Length..];
                }
                else if (line.StartsWith("data: ", StringComparison.Ordinal) && currentEvent is not null)
                {
                    receivedEvents.Add(currentEvent);
                    if (currentEvent == "turn_completed")
                    {
                        turnCompleted.TrySetResult();
                        break;
                    }
                }
            }
        }, sseCts.Token);

        // 4. Open session, switch mode/effort/model, send prompt
        string sessionId;
        using (var openResp = await http.PostAsync(
                   "/v1/sessions",
                   new StringContent($$"""{"cwd":{{JsonSerializer.Serialize(_cwd)}}}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Created, openResp.StatusCode);
            using var doc = JsonDocument.Parse(await openResp.Content.ReadAsStringAsync());
            sessionId = doc.RootElement.GetProperty("sessionId").GetString()!;
            Assert.False(string.IsNullOrEmpty(sessionId));
        }

        using (var modeResp = await http.PostAsync(
                   $"/v1/sessions/{sessionId}/mode",
                   new StringContent("""{"mode":"ask"}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, modeResp.StatusCode);
            using var doc = JsonDocument.Parse(await modeResp.Content.ReadAsStringAsync());
            Assert.Equal("ask", doc.RootElement.GetProperty("mode").GetString());
        }

        using (var effortResp = await http.PostAsync(
                   $"/v1/sessions/{sessionId}/effort",
                   new StringContent("""{"effort":"high"}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, effortResp.StatusCode);
            using var doc = JsonDocument.Parse(await effortResp.Content.ReadAsStringAsync());
            Assert.Equal("high", doc.RootElement.GetProperty("effort").GetString());
        }

        using (var promptResp = await http.PostAsync(
                   $"/v1/sessions/{sessionId}/prompt",
                   new StringContent("""{"prompt":"say hi"}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, promptResp.StatusCode);
            using var doc = JsonDocument.Parse(await promptResp.Content.ReadAsStringAsync());
            Assert.Equal("end_turn", doc.RootElement.GetProperty("stopReason").GetString());
            Assert.Contains("Hello from standalone control plane!", doc.RootElement.GetProperty("text").GetString());
        }

        await turnCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await ssePump.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Contains("session_opened", receivedEvents);
        Assert.Contains("mode", receivedEvents);
        Assert.Contains("turn_started", receivedEvents);
        Assert.Contains("text_delta", receivedEvents);
        Assert.Contains("turn_completed", receivedEvents);

        // 5. Close (preserving file), reload, then delete
        using (var closeResp = await http.DeleteAsync($"/v1/sessions/{sessionId}?closeOnly=true"))
        {
            Assert.Equal(HttpStatusCode.OK, closeResp.StatusCode);
        }

        using (var loadResp = await http.PostAsync(
                   $"/v1/sessions/{sessionId}/load",
                   new StringContent("{}", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, loadResp.StatusCode);
            using var doc = JsonDocument.Parse(await loadResp.Content.ReadAsStringAsync());
            Assert.Equal(sessionId, doc.RootElement.GetProperty("sessionId").GetString());
        }

        using (var delResp = await http.DeleteAsync($"/v1/sessions/{sessionId}"))
        {
            Assert.Equal(HttpStatusCode.OK, delResp.StatusCode);
        }

        Assert.Null(SessionStore.FindSessionFile(_sessionsRoot, sessionId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromptDisconnect_DuringSilentPermissionWait_SealsOnlyOwnerAndAllowsReload(bool stream)
    {
        await using var model = new FakeModelServer();
        var target = Path.Combine(_cwd, "must-not-run.txt");
        model.EnqueueSse(FakeModelServer.ToolCallResponse("write1", "write",
            JsonSerializer.Serialize(new { path = target, content = "not approved" })));
        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(WriteOverlayConfig(model.BaseUrl), trace);
        await using var host = new WaitRuntimeHost(factory, defaultCwd: _cwd);
        await using var server = new WaitControlServer(host, IPAddress.Loopback, 0);
        server.Start();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = deadline.Token;
        var session = await host.OpenSessionAsync(new OpenSessionOptions(Mode: "ask"), ct);
        var id = session.SessionId;
        var route = $"/v1/sessions/{id}/prompt";
        using var events = host.Events.Subscribe(id);
        await using var reader = events.ReadAllAsync(ct).GetAsyncEnumerator();
        async Task<RuntimeEvent> NextAsync(string type)
        {
            while (await reader.MoveNextAsync())
            {
                if (reader.Current.Type == type)
                {
                    return reader.Current;
                }
            }

            throw new InvalidOperationException($"Event stream ended before {type}");
        }

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
        using (var owner = new TcpClient())
        {
            await owner.ConnectAsync(server.BoundEndPoint, ct);
            const string body = "{\"prompt\":\"write\"}";
            var accept = stream ? "text/event-stream" : "application/json";
            var request = $"POST {route} HTTP/1.1\r\nHost: localhost\r\nAccept: {accept}\r\nContent-Length: {body.Length}\r\n\r\n{body}";
            await owner.GetStream().WriteAsync(Encoding.ASCII.GetBytes(request), ct);
            await NextAsync("permission_request");

            // The events connection is only an observer. Wait for the server to close
            // its side before checking that the original request still owns the turn.
            using (var observer = new TcpClient())
            {
                await observer.ConnectAsync(server.BoundEndPoint, ct);
                var socket = observer.GetStream();
                await socket.WriteAsync(Encoding.ASCII.GetBytes($"GET /v1/sessions/{id}/events HTTP/1.1\r\nHost: localhost\r\n\r\n"), ct);
                using var listener = new StreamReader(socket, Encoding.UTF8, leaveOpen: true);
                Assert.Equal("HTTP/1.1 200 OK", await listener.ReadLineAsync(ct));
                observer.Client.Shutdown(SocketShutdown.Send);
                Assert.Contains(": connected", await listener.ReadToEndAsync(ct));
            }

            // A competing stream must not observe or cancel this turn.
            using var competing = await http.PostAsync(route + "?stream=true", new StringContent(body), ct);
            Assert.Equal(HttpStatusCode.Conflict, competing.StatusCode);
            Assert.Single(host.Permissions.ListForSession(id));
            if (stream)
            {
                using var sse = new StreamReader(owner.GetStream(), Encoding.UTF8, leaveOpen: true);
                while (await sse.ReadLineAsync(ct) is { } line && line != "event: permission_request")
                {
                }

                // Drain this event so the owner closes on a quiet connection, not a failed write.
                Assert.StartsWith("data: ", await sse.ReadLineAsync(ct));
                Assert.Equal("", await sse.ReadLineAsync(ct));
            }
        }

        Assert.Equal("cancelled", (await NextAsync("turn_completed")).StopReason);
        await NextAsync("session_closed");
        Assert.Empty(host.Permissions.ListForSession(id));
        Assert.False(SessionLock.IsLocked(_sessionsRoot, id));
        using (var log = SessionStore.Open(_sessionsRoot, id))
        {
            Assert.NotNull(log);
            var exit = Assert.Single(log.Entries, e => e.Type == SessionEventTypes.SessionExit);
            Assert.Equal("client_disconnect", exit.Reason);
            Assert.Equal(exit.Id, log.Entries[^1].Id);
        }

        model.EnqueueSse(FakeModelServer.TextResponse("resumed"));
        using var loaded = await http.PostAsync($"/v1/sessions/{id}/load", new StringContent("{}"), ct);
        Assert.Equal(HttpStatusCode.OK, loaded.StatusCode);
        using var resumed = await http.PostAsync(route, new StringContent("{\"prompt\":\"continue\"}"), ct);
        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.Contains("resumed", await resumed.Content.ReadAsStringAsync(ct));
        Assert.Equal(2, model.Requests.Count);
        Assert.False(File.Exists(target));
        Assert.Equal(id, host.GetSession(id).SessionId);
    }

    [Fact]
    public async Task ControlServer_PromptStreamSse_AndInteractivePermissionRoundTrip_Work()
    {
        await using var fakeModel = new FakeModelServer();
        var targetFile = Path.Combine(_cwd, "created-by-control-plane.txt");
        fakeModel.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_perm_1",
            "write",
            JsonSerializer.Serialize(new { path = targetFile, content = "approved content" })));
        fakeModel.EnqueueSse(FakeModelServer.TextResponse("File written after approval."));

        var cfg = WriteOverlayConfig(fakeModel.BaseUrl);
        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(cfg, trace);
        await using var host = new WaitRuntimeHost(factory, defaultCwd: _cwd, permissionMode: RuntimePermissionMode.Interactive);
        await using var server = new WaitControlServer(host, IPAddress.Loopback, port: 0, bearerToken: null, trace: trace);
        server.Start();

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

        // Open session in "ask" mode so write requires explicit approval over the control plane.
        string sessionId;
        using (var openResp = await http.PostAsync(
                   "/v1/sessions",
                   new StringContent($$"""{"cwd":{{JsonSerializer.Serialize(_cwd)}},"mode":"ask"}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.Created, openResp.StatusCode);
            using var doc = JsonDocument.Parse(await openResp.Content.ReadAsStringAsync());
            sessionId = doc.RootElement.GetProperty("sessionId").GetString()!;
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var promptReq = new HttpRequestMessage(HttpMethod.Post, $"/v1/sessions/{sessionId}/prompt")
        {
            Content = new StringContent("""{"prompt":"write the file"}""", Encoding.UTF8, "application/json"),
        };
        promptReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        using var streamResp = await http.SendAsync(promptReq, HttpCompletionOption.ResponseHeadersRead, cts.Token);
        Assert.Equal(HttpStatusCode.OK, streamResp.StatusCode);

        var events = new List<string>();
        var sawResolved = false;
        var sawFinalText = false;
        var toolStates = new List<string>();
        await using var stream = await streamResp.Content.ReadAsStreamAsync(cts.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        string? eventName = null;
        while (!cts.Token.IsCancellationRequested)
        {
            var line = await reader.ReadLineAsync(cts.Token);
            if (line is null)
            {
                break;
            }

            if (line.StartsWith("event: ", StringComparison.Ordinal))
            {
                eventName = line["event: ".Length..];
            }
            else if (line.StartsWith("data: ", StringComparison.Ordinal) && eventName is not null)
            {
                events.Add(eventName);
                using var doc = JsonDocument.Parse(line["data: ".Length..]);
                if (eventName == "permission_request")
                {
                    Assert.Equal("call_perm_1", doc.RootElement.GetProperty("toolCallId").GetString());
                    Assert.Equal(["allow_once", "allow_always", "reject_once", "reject_always"],
                        doc.RootElement.GetProperty("options").EnumerateArray().Select(o => o.GetString()!).ToArray());
                    var reqId = doc.RootElement.GetProperty("requestId").GetString()!;
                    using var approveResp = await http.PostAsync(
                        $"/v1/sessions/{sessionId}/permissions/{reqId}",
                        new StringContent("""{"decision":"allow_once"}""", Encoding.UTF8, "application/json"),
                        cts.Token);
                    Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);
                }
                else if (eventName is "tool_call" or "tool_call_update")
                {
                    var update = doc.RootElement;
                    Assert.Equal("call_perm_1", update.GetProperty("toolCallId").GetString());
                    Assert.Equal(targetFile, Assert.Single(update.GetProperty("locations").EnumerateArray()).GetString());
                    var status = update.GetProperty("status").GetString()!;
                    toolStates.Add(status);
                    if (status == "completed")
                    {
                        Assert.Contains(targetFile, update.GetProperty("text").GetString());
                        Assert.DoesNotContain("approved content", line, StringComparison.Ordinal);
                    }
                }
                else if (eventName == "permission_resolved")
                {
                    sawResolved = doc.RootElement.GetProperty("decision").GetString() == "allow_once";
                }
                else if (eventName == "text_delta" &&
                         doc.RootElement.TryGetProperty("text", out var textProp) &&
                         (textProp.GetString()?.Contains("File written after approval.") ?? false))
                {
                    sawFinalText = true;
                }
                else if (eventName == "turn_completed")
                {
                    break;
                }
            }
        }

        Assert.Contains("permission_request", events);
        Assert.True(sawResolved);
        Assert.Equal(["pending", "in_progress", "completed"], toolStates);
        Assert.True(sawFinalText);
        Assert.True(File.Exists(targetFile));
        Assert.Equal("approved content", File.ReadAllText(targetFile));
    }

    [Fact]
    public async Task ServeCommand_RejectsUnsafeRemoteBind_AndSupportsHelp()
    {
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var exit = await ServeCommand.RunAsync(["--help"], stdout, stderr);
            Assert.Equal(0, exit);
            Assert.Contains("/v1/events", stdout.ToString());
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var exit = await ServeCommand.RunAsync(["--addr", "0.0.0.0:8787"], stdout, stderr);
            Assert.Equal(2, exit);
            Assert.Contains("--allow-remote", stderr.ToString());
        }

        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var exit = await ServeCommand.RunAsync(["--addr", "0.0.0.0:8787", "--allow-remote"], stdout, stderr);
            Assert.Equal(2, exit);
            Assert.Contains("--token", stderr.ToString());
        }
    }

    [Fact]
    public async Task RunCommand_SupportsTextJsonJsonlStdinAndSessionResume()
    {
        await using var fakeModel = new FakeModelServer();
        fakeModel.EnqueueSse(FakeModelServer.TextResponse("First headless answer."));
        fakeModel.EnqueueSse(FakeModelServer.TextResponse("Resumed jsonl answer."));

        var cfg = WriteOverlayConfig(fakeModel.BaseUrl);
        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(cfg, trace);

        // 1. --format json with stdin pipe
        string sessionId;
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        using (var stdin = new StringReader("piped context body"))
        {
            var exit = await RunCommand.RunAsync(
                ["--cwd", _cwd, "--format", "json", "summarize"],
                stdout,
                stderr,
                stdin,
                interactive: false,
                workspaceFactoryOverride: factory);

            Assert.Equal(0, exit);
            using var doc = JsonDocument.Parse(stdout.ToString());
            sessionId = doc.RootElement.GetProperty("sessionId").GetString()!;
            Assert.Equal("end_turn", doc.RootElement.GetProperty("stopReason").GetString());
            Assert.Equal("First headless answer.", doc.RootElement.GetProperty("text").GetString());
        }

        // Verify piped stdin was sent alongside CLI prompt.
        Assert.Contains("summarize", fakeModel.Requests[0].Body);
        Assert.Contains("piped context body", fakeModel.Requests[0].Body);

        // 2. --session resume with --format jsonl (event receiver stream)
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        using (var stdin = new StringReader(string.Empty))
        {
            var exit = await RunCommand.RunAsync(
                ["--cwd", _cwd, "--session", sessionId, "--format", "jsonl", "follow up"],
                stdout,
                stderr,
                stdin,
                interactive: false,
                workspaceFactoryOverride: factory);

            Assert.Equal(0, exit);
            var lines = stdout.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var types = lines
                .Select(static line => JsonDocument.Parse(line).RootElement.GetProperty("type").GetString())
                .ToArray();
            Assert.Contains("turn_started", types);
            Assert.Contains("text_delta", types);
            Assert.Contains("turn_completed", types);
        }

        // 3. w8 run --help
        using (var stdout = new StringWriter())
        using (var stderr = new StringWriter())
        {
            var exit = await CliDispatcher.RunAsync(["run", "--help"], stdout, stderr);
            Assert.Equal(0, exit);
            Assert.Contains("--attach", stdout.ToString());
        }
    }

    [Fact]
    public async Task ControlServer_GovernanceAndInspectEndpoints_ReturnStructuredRuntimeState()
    {
        var skillDir = Path.Combine(_cwd, ".wait", "skills", "demo-skill");
        var cmdDir = Path.Combine(_cwd, ".wait", "commands");
        Directory.CreateDirectory(skillDir);
        Directory.CreateDirectory(cmdDir);
        File.WriteAllText(Path.Combine(skillDir, "SKILL.md"), "---\nname: demo-skill\ndescription: Demo skill\n---\nbody");
        File.WriteAllText(Path.Combine(cmdDir, "ping.md"), "say pong");
        File.WriteAllText(Path.Combine(_cwd, "AGENTS.md"), "Always be concise.");

        var cfgPath = Path.Combine(_root, "inspect-config.jsonc");
        File.WriteAllText(
            cfgPath,
            """
            {
              "model": "fake/m1",
              "policies": [
                { "action": "tool.use", "resource": "shell:rm *", "effect": "deny" }
              ],
              "commands": [".wait/commands"],
              "skills": [".wait/skills"],
              "mcp": {
                "servers": {
                  "demo": { "type": "remote", "url": "http://127.0.0.1:9999/mcp" }
                }
              },
              "provider": {
                "fake": {
                  "api": "openai-completions",
                  "baseURL": "http://127.0.0.1:1/v1",
                  "auth": "none",
                  "models": {
                    "m1": { "name": "M1", "limit": { "context": 32000, "output": 2048 } }
                  }
                }
              }
            }
            """);

        // Pre-seed one persisted approval to verify GET + DELETE /v1/permissions/approvals.
        var approvalsStore = new AlwaysAllowStore(_cwd, _approvalsPath, fileStore: null, trace: null);
        approvalsStore.Save("shell", "shell");

        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(cfgPath, trace, ephemeral: false);
        await using var host = new WaitRuntimeHost(factory, defaultCwd: _cwd);
        await using var server = new WaitControlServer(host, IPAddress.Loopback, port: 0, bearerToken: null, trace: trace);
        server.Start();

        using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };

        // GET /v1/config & POST /v1/config/validate
        using (var cfgResp = await http.GetAsync($"/v1/config?cwd={Uri.EscapeDataString(_cwd)}"))
        {
            Assert.Equal(HttpStatusCode.OK, cfgResp.StatusCode);
            using var doc = JsonDocument.Parse(await cfgResp.Content.ReadAsStringAsync());
            Assert.Equal("fake/m1", doc.RootElement.GetProperty("defaultModelId").GetString());
            Assert.True(doc.RootElement.GetProperty("mcpServerCount").GetInt32() >= 1);
        }

        using (var valResp = await http.PostAsync(
                   "/v1/config/validate",
                   new StringContent($$"""{"cwd":{{JsonSerializer.Serialize(_cwd)}},"strict":false}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, valResp.StatusCode);
            using var doc = JsonDocument.Parse(await valResp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
        }

        // POST /v1/permissions/test (policy deny + ask mode)
        using (var permDeny = await http.PostAsync(
                   "/v1/permissions/test",
                   new StringContent($$"""{"action":"shell","resource":"rm -rf /","cwd":{{JsonSerializer.Serialize(_cwd)}}}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, permDeny.StatusCode);
            using var doc = JsonDocument.Parse(await permDeny.Content.ReadAsStringAsync());
            Assert.Equal("deny", doc.RootElement.GetProperty("finalEffect").GetString());
        }

        using (var permAsk = await http.PostAsync(
                   "/v1/permissions/test",
                   new StringContent($$"""{"action":"edit","resource":"a.txt","cwd":{{JsonSerializer.Serialize(_cwd)}},"mode":"ask"}""", Encoding.UTF8, "application/json")))
        {
            Assert.Equal(HttpStatusCode.OK, permAsk.StatusCode);
            using var doc = JsonDocument.Parse(await permAsk.Content.ReadAsStringAsync());
            Assert.Equal("ask", doc.RootElement.GetProperty("finalEffect").GetString());
            Assert.True(doc.RootElement.GetProperty("forceAsk").GetBoolean());
        }

        // GET & DELETE /v1/permissions/approvals
        using (var listApp = await http.GetAsync($"/v1/permissions/approvals?workspace={Uri.EscapeDataString(_cwd)}"))
        {
            Assert.Equal(HttpStatusCode.OK, listApp.StatusCode);
            using var doc = JsonDocument.Parse(await listApp.Content.ReadAsStringAsync());
            Assert.Equal(1, doc.RootElement.GetProperty("entries").GetArrayLength());
        }

        using (var delReq = new HttpRequestMessage(HttpMethod.Delete, "/v1/permissions/approvals")
               {
                   Content = new StringContent($$"""{"workspace":{{JsonSerializer.Serialize(_cwd)}}}""", Encoding.UTF8, "application/json"),
               })
        using (var delApp = await http.SendAsync(delReq))
        {
            Assert.Equal(HttpStatusCode.OK, delApp.StatusCode);
            using var doc = JsonDocument.Parse(await delApp.Content.ReadAsStringAsync());
            Assert.Equal(1, doc.RootElement.GetProperty("removed").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("remaining").GetInt32());
        }

        // GET /v1/inspect/{mcp,skills,commands,tools,prompt}
        using (var mcpResp = await http.GetAsync($"/v1/inspect/mcp?cwd={Uri.EscapeDataString(_cwd)}"))
        {
            Assert.Equal(HttpStatusCode.OK, mcpResp.StatusCode);
            using var doc = JsonDocument.Parse(await mcpResp.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("connected").GetBoolean());
            Assert.Contains(
                doc.RootElement.GetProperty("servers").EnumerateArray(),
                s => s.GetProperty("name").GetString() == "demo");
        }

        using (var skillsResp = await http.GetAsync($"/v1/inspect/skills?cwd={Uri.EscapeDataString(_cwd)}"))
        {
            Assert.Equal(HttpStatusCode.OK, skillsResp.StatusCode);
            using var doc = JsonDocument.Parse(await skillsResp.Content.ReadAsStringAsync());
            Assert.Contains(doc.RootElement.GetProperty("skills").EnumerateArray(), s => s.GetProperty("name").GetString() == "demo-skill");
        }

        using (var cmdResp = await http.GetAsync($"/v1/inspect/commands?cwd={Uri.EscapeDataString(_cwd)}"))
        {
            Assert.Equal(HttpStatusCode.OK, cmdResp.StatusCode);
            using var doc = JsonDocument.Parse(await cmdResp.Content.ReadAsStringAsync());
            Assert.Contains(doc.RootElement.GetProperty("commands").EnumerateArray(), c => c.GetProperty("name").GetString() == "ping");
        }

        using (var toolsResp = await http.GetAsync($"/v1/inspect/tools?cwd={Uri.EscapeDataString(_cwd)}"))
        {
            Assert.Equal(HttpStatusCode.OK, toolsResp.StatusCode);
            using var doc = JsonDocument.Parse(await toolsResp.Content.ReadAsStringAsync());
            Assert.Contains(doc.RootElement.GetProperty("tools").EnumerateArray(), t => t.GetProperty("name").GetString() == "read");
        }

        using (var promptResp = await http.GetAsync($"/v1/inspect/prompt?cwd={Uri.EscapeDataString(_cwd)}"))
        {
            Assert.Equal(HttpStatusCode.OK, promptResp.StatusCode);
            using var doc = JsonDocument.Parse(await promptResp.Content.ReadAsStringAsync());
            Assert.True(doc.RootElement.GetProperty("estimatedTokens").GetInt64() > 0);
            Assert.Contains("Always be concise.", doc.RootElement.GetProperty("systemPrompt").GetString());
        }
    }

    [Fact]
    public async Task RunCommand_AttachToRunningServe_StreamsAndApprovesOverNetwork()
    {
        await using var fakeModel = new FakeModelServer();
        var writtenFile = Path.Combine(_cwd, "attached-write.txt");
        fakeModel.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_att_1",
            "write",
            JsonSerializer.Serialize(new { path = writtenFile, content = "from --attach" })));
        fakeModel.EnqueueSse(FakeModelServer.TextResponse("Attached run complete."));

        var cfg = WriteOverlayConfig(fakeModel.BaseUrl);
        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(cfg, trace);
        await using var host = new WaitRuntimeHost(factory, defaultCwd: _cwd, permissionMode: RuntimePermissionMode.Interactive);
        await using var server = new WaitControlServer(host, IPAddress.Loopback, port: 0, bearerToken: "attach-secret", trace: trace);
        server.Start();

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        using var stdin = new StringReader(string.Empty);

        var exit = await RunCommand.RunAsync(
            [
                "--attach", server.BaseUrl,
                "--token", "attach-secret",
                "--dir", _cwd,
                "--mode", "ask",
                "--permission-mode", "allow-all",
                "--format", "json",
                "create the file",
            ],
            stdout,
            stderr,
            stdin,
            interactive: false,
            workspaceFactoryOverride: null);

        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.Equal("end_turn", doc.RootElement.GetProperty("stopReason").GetString());
        Assert.Equal("Attached run complete.", doc.RootElement.GetProperty("text").GetString());
        Assert.Equal(1, doc.RootElement.GetProperty("toolCalls").GetInt32());
        Assert.True(File.Exists(writtenFile));
        Assert.Equal("from --attach", File.ReadAllText(writtenFile));
    }
}
