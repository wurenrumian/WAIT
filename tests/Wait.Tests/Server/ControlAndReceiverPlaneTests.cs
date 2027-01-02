using System.Net;
using System.Net.Http.Headers;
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
                    var reqId = doc.RootElement.GetProperty("requestId").GetString()!;
                    using var approveResp = await http.PostAsync(
                        $"/v1/sessions/{sessionId}/permissions/{reqId}",
                        new StringContent("""{"decision":"allow_once"}""", Encoding.UTF8, "application/json"),
                        cts.Token);
                    Assert.Equal(HttpStatusCode.OK, approveResp.StatusCode);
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
            Assert.Contains("session_loaded", types);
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
            Assert.Contains("w8 run", stdout.ToString());
        }
    }
}
