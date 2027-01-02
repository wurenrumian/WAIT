using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Wait.Cli.Cli;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Dialect;
using Wait.Cli.Platform;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Runtime;
using Wait.Cli.Server;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Tools.Skills;
using Wait.Cli.Transport;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ImplementationHardFlawsTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "w8-hard-flaws-" + Guid.NewGuid().ToString("N")[..12]);

    public ImplementationHardFlawsTests()
    {
        Directory.CreateDirectory(_root);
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

    private string WriteOverlayConfig(string fakeBaseUrl, string? extraJson = null)
    {
        var path = Path.Combine(_root, $"config-{Guid.NewGuid():N}.jsonc");
        var escapedUrl = fakeBaseUrl.Replace("\\", "\\\\");
        var extra = string.IsNullOrWhiteSpace(extraJson) ? string.Empty : "," + extraJson;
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
                      "limit": { "context": 64000, "output": 4096 }
                    }
                  }
                }
              }{{extra}}
            }
            """);
        return path;
    }

    private SessionWorkspaceFactory CreateFactory(string overlayConfig, TraceLogger trace, string sessionsRoot) =>
        new(
            new OrcaAcpDialect(),
            trace,
            new WorkspaceFactoryOptions(
                OverlayConfigPath: overlayConfig,
                UntrustedProject: false,
                DisablePersistedApprovals: true,
                SessionRootOverride: sessionsRoot,
                ApprovalsPath: Path.Combine(_root, "always-allow.json"),
                OmpAgentDir: Path.Combine(_root, "no-omp")));

    // ---------------------------------------------------------------- R-01, R-02, R-04, R-05

    [Fact]
    public async Task R01_RunCommand_AttachFreshSession_ClosesSessionAndReleasesLock()
    {
        await using var fakeModel = new FakeModelServer();
        fakeModel.EnqueueSse(FakeModelServer.TextResponse("Attached reply"));

        var cwd = Path.Combine(_root, "r01-cwd");
        var sessionsRoot = Path.Combine(_root, "r01-sessions");
        Directory.CreateDirectory(cwd);
        Directory.CreateDirectory(sessionsRoot);

        var cfg = WriteOverlayConfig(fakeModel.BaseUrl);
        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(cfg, trace, sessionsRoot);
        await using var host = new WaitRuntimeHost(factory, defaultCwd: cwd, permissionMode: RuntimePermissionMode.AllowAll);
        await using var server = new WaitControlServer(host, IPAddress.Loopback, port: 0, bearerToken: "tok-r01", trace: trace);
        server.Start();

        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exitCode = await RunCommand.RunAsync(
            ["--attach", server.BaseUrl, "--token", "tok-r01", "--cwd", cwd, "--format", "json", "say hi"],
            stdout,
            stderr,
            stdin: TextReader.Null,
            interactive: false,
            workspaceFactoryOverride: null,
            ct: CancellationToken.None);

        Assert.Equal(0, exitCode);
        Assert.Empty(host.ListSessions().Sessions);

        using var doc = JsonDocument.Parse(stdout.ToString());
        var sessionId = doc.RootElement.GetProperty("sessionId").GetString()!;
        Assert.False(SessionLock.IsLocked(sessionsRoot, sessionId));
    }

    [Fact]
    public async Task R02_LoadAlreadyOpenSession_WithMismatchedCwd_ThrowsCwdMismatch()
    {
        await using var fakeModel = new FakeModelServer();
        var cwdA = Path.Combine(_root, "r02-a");
        var cwdB = Path.Combine(_root, "r02-b");
        var sessionsRoot = Path.Combine(_root, "r02-sessions");
        Directory.CreateDirectory(cwdA);
        Directory.CreateDirectory(cwdB);
        Directory.CreateDirectory(sessionsRoot);

        var cfg = WriteOverlayConfig(fakeModel.BaseUrl);
        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(cfg, trace, sessionsRoot);
        await using var host = new WaitRuntimeHost(factory, defaultCwd: cwdA, permissionMode: RuntimePermissionMode.AllowAll);

        var opened = await host.OpenSessionAsync(new OpenSessionOptions(Cwd: cwdA));
        var ex = await Assert.ThrowsAsync<RuntimeControlException>(
            () => host.LoadSessionAsync(new LoadSessionOptions(opened.SessionId, Cwd: cwdB)));

        Assert.Equal(400, ex.StatusCode);
        Assert.Equal("cwd_mismatch", ex.Code);
    }

    [Fact]
    public async Task R03_LocalHttpServer_EnforcesAuthBeforeBody_BodyTimeout_AndConnectionLimit()
    {
        using var trace = new TraceLogger(null);

        // 1. Auth checked before reading body + body read timeout.
        await using (var server = new LocalHttpServer(
                         IPAddress.Loopback,
                         port: 0,
                         handler: async (ctx, ct) =>
                         {
                             await ctx.WriteJsonAsync(200, Encoding.UTF8.GetBytes("""{"ok":true}"""), ct);
                         },
                         bearerToken: "secret-r03",
                         trace: trace,
                         maxConcurrentConnections: 4,
                         bodyReadTimeout: TimeSpan.FromMilliseconds(200)))
        {
            server.Start();

            // Unauthorized request declaring 16 MiB body with zero bytes sent -> 401 immediately.
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, server.BoundEndPoint.Port);
                using var stream = tcp.GetStream();
                var req = "POST /v1/sessions HTTP/1.1\r\nHost: localhost\r\nContent-Length: 16777216\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
                await stream.FlushAsync();

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                var respBuf = new byte[512];
                var read = await stream.ReadAsync(respBuf, cts.Token);
                var resp = Encoding.ASCII.GetString(respBuf, 0, read);
                Assert.StartsWith("HTTP/1.1 401 ", resp, StringComparison.Ordinal);
            }

            // Authorized request declaring body but sending no bytes -> 408 Request Timeout.
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync(IPAddress.Loopback, server.BoundEndPoint.Port);
                using var stream = tcp.GetStream();
                var req = "POST /v1/sessions HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer secret-r03\r\nContent-Length: 10000\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(req));
                await stream.FlushAsync();

                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var respBuf = new byte[512];
                var read = await stream.ReadAsync(respBuf, cts.Token);
                var resp = Encoding.ASCII.GetString(respBuf, 0, read);
                Assert.StartsWith("HTTP/1.1 408 ", resp, StringComparison.Ordinal);
            }
        }

        // 2. Max concurrent connections returns 503 when saturated.
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enteredFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (var server = new LocalHttpServer(
                         IPAddress.Loopback,
                         port: 0,
                         handler: async (ctx, ct) =>
                         {
                             enteredFirst.TrySetResult();
                             await releaseFirst.Task.WaitAsync(ct);
                             await ctx.WriteJsonAsync(200, Encoding.UTF8.GetBytes("""{"ok":true}"""), ct);
                         },
                         trace: trace,
                         maxConcurrentConnections: 1))
        {
            server.Start();
            using var http = new HttpClient { BaseAddress = new Uri(server.BaseUrl) };
            var firstTask = http.GetAsync("/slow");
            await enteredFirst.Task.WaitAsync(TimeSpan.FromSeconds(2));

            using var secondResp = await http.GetAsync("/overflow");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, secondResp.StatusCode);

            releaseFirst.TrySetResult();
            using var firstResp = await firstTask;
            Assert.Equal(HttpStatusCode.OK, firstResp.StatusCode);
        }
    }

    [Fact]
    public async Task R04_StreamPrompt_PermissionCancelledBeforeResolve_Ignores404AndReturnsCancelled()
    {
        await using var fakeModel = new FakeModelServer();
        fakeModel.EnqueueSse(FakeModelServer.ToolCallResponse("call-r04", "read", """{"path":"secret.env"}"""));
        fakeModel.EnqueueSse(FakeModelServer.TextResponse("unreachable"));

        var cwd = Path.Combine(_root, "r04-cwd");
        var sessionsRoot = Path.Combine(_root, "r04-sessions");
        Directory.CreateDirectory(cwd);
        Directory.CreateDirectory(sessionsRoot);
        File.WriteAllText(Path.Combine(cwd, "secret.env"), "TOKEN=123");

        var cfg = WriteOverlayConfig(fakeModel.BaseUrl);
        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(cfg, trace, sessionsRoot);
        await using var host = new WaitRuntimeHost(factory, defaultCwd: cwd, permissionMode: RuntimePermissionMode.Interactive);
        await using var server = new WaitControlServer(host, IPAddress.Loopback, port: 0, bearerToken: "tok-r04", trace: trace);
        server.Start();

        using var client = new WaitControlClient(server.BaseUrl, "tok-r04");
        var session = await client.OpenSessionAsync(new OpenSessionRequestDto { Cwd = cwd });

        var response = await client.StreamPromptAsync(
            session.SessionId,
            new PromptRequestDto { Prompt = "read secret.env" },
            onEvent: null,
            onPermissionRequest: async (_, ct) =>
            {
                // Simulate concurrent cancellation while the user is still at the permission prompt.
                host.CancelTurn(session.SessionId);
                await Task.Delay(50, ct);
                return "allow_once";
            });

        Assert.Equal("cancelled", response.StopReason);
    }

    [Theory]
    [InlineData("not-a-url")]
    [InlineData("localhost:8787")]
    [InlineData("ftp://example.com")]
    public async Task R05_RunCommand_InvalidAttachUrl_ReturnsExitCode2(string badUrl)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await RunCommand.RunAsync(
            ["--attach", badUrl, "hello"],
            stdout,
            stderr,
            stdin: TextReader.Null,
            interactive: false,
            workspaceFactoryOverride: null,
            ct: CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("invalid --attach URL", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task R05_RunCommand_InvalidCwd_ReturnsExitCode2()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await RunCommand.RunAsync(
            ["--cwd", "bad\0path", "hello"],
            stdout,
            stderr,
            stdin: TextReader.Null,
            interactive: false,
            workspaceFactoryOverride: null,
            ct: CancellationToken.None);

        Assert.Equal(2, code);
        Assert.Contains("invalid working directory", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    // ---------------------------------------------------------------- S-01, S-03, S-04, S-05

    [Theory]
    [InlineData("echo \"a\\\"\" ; rm -rf / ; echo \\\"x")]
    [InlineData("echo \"a\\\"; rm -rf /\"")]
    [InlineData("echo $(echo \"a\\\"\"; rm -rf /)")]
    [InlineData("A=$B rm -rf /")]
    [InlineData("A=${B} rm -rf /")]
    [InlineData("\"rm\" -rf /")]
    [InlineData("r''m -rf /")]
    [InlineData("\\rm -rf /")]
    [InlineData("'r'm -rf /")]
    [InlineData("if true; then rm -rf /; fi")]
    [InlineData("if rm -rf /; then true; fi")]
    [InlineData("while true; do rm -rf /; done")]
    [InlineData("command rm -rf /")]
    [InlineData("command -p rm -rf /")]
    [InlineData("exec rm -rf /")]
    [InlineData("env FOO=1 rm -rf /")]
    [InlineData("sudo -u root rm -rf /")]
    [InlineData("/bin/rm -rf /")]
    [InlineData("/usr/bin/env rm -rf /")]
    public void S01_S03_S04_S05_ShellCommandPolicy_BypassesAreDenied(string command)
    {
        var policy = new PolicyEngine([new PolicyRule("tool.use", "shell:rm *", PolicyEffect.Deny)]);
        Assert.True(policy.IsDenied("shell", command), $"PolicyEngine failed to deny: {command}");

        var engine = new PermissionEngine(
            [
                new PermissionRule("*", "*", PermissionEffect.Allow),
                new PermissionRule("shell", "echo *", PermissionEffect.Allow),
                new PermissionRule("shell", "rm *", PermissionEffect.Deny),
            ],
            home: null,
            policies: policy);
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", command));
    }

    [Fact]
    public void S05_ExplicitFullPathAllow_UnderCatchAllDeny_IsPreserved()
    {
        var engine = new PermissionEngine(
            [
                new PermissionRule("shell", "*", PermissionEffect.Deny),
                new PermissionRule("shell", "/usr/local/bin/mytool *", PermissionEffect.Allow),
            ]);

        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "/usr/local/bin/mytool run"));
    }

    // ---------------------------------------------------------------- S-02 & S-06

    [Fact]
    public void S02_PermissionAndPolicyEngine_DotSegmentsAbsoluteAndSymlink_MatchRelativeDeny()
    {
        var cwd = Path.Combine(_root, "s02-ws");
        var secretsDir = Path.Combine(cwd, "secrets");
        Directory.CreateDirectory(secretsDir);
        var secretFile = Path.Combine(secretsDir, "key.txt");
        File.WriteAllText(secretFile, "top-secret");

        var policy = new PolicyEngine([new PolicyRule("tool.use", "read:secrets/*", PolicyEffect.Deny)]);
        var engine = new PermissionEngine(
            [
                new PermissionRule("*", "*", PermissionEffect.Allow),
                new PermissionRule("read", "secrets/*", PermissionEffect.Deny),
            ],
            home: null,
            policies: policy);

        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("read", "src/../secrets/key.txt"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("read", "./secrets/key.txt"));
        Assert.Equal(PermissionEffect.Deny, engine.EvaluatePath("read", secretFile, cwd, secretFile));
        Assert.True(policy.IsDenied("read", "src/../secrets/key.txt"));

        var aliasDir = Path.Combine(cwd, "alias");
        try
        {
            Directory.CreateSymbolicLink(aliasDir, secretsDir);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        _ = engine.CheckExternalDirectory("alias/key.txt", cwd, worktreeRoot: null, out var canonical);
        Assert.Equal(PermissionEffect.Deny, engine.EvaluatePath("read", "alias/key.txt", cwd, canonical));
    }

    [Fact]
    public void S06_SkillLoader_SkipsSymlinkedSkillFileOrDirectory()
    {
        var skillsRoot = Path.Combine(_root, "s06-skills");
        var outsideDir = Path.Combine(_root, "s06-outside");
        var leakDir = Path.Combine(skillsRoot, "leak");
        Directory.CreateDirectory(leakDir);
        Directory.CreateDirectory(outsideDir);
        var outsideSecret = Path.Combine(outsideDir, "secret.txt");
        File.WriteAllText(outsideSecret, "super-secret-data");

        var symlinkFile = Path.Combine(leakDir, "SKILL.md");
        try
        {
            File.CreateSymbolicLink(symlinkFile, outsideSecret);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return;
        }

        var discovered = SkillLoader.Discover([skillsRoot]);
        Assert.DoesNotContain(discovered, static s => s.Name.Equals("leak", StringComparison.OrdinalIgnoreCase));

        // Even if a SkillInfo were constructed manually or swapped post-discovery, ReadSkillBody rejects it.
        var body = SkillLoader.ReadSkillBody(new SkillInfo("leak", "desc", leakDir, symlinkFile));
        Assert.Null(body);
    }

    // ---------------------------------------------------------------- S-08

    [Fact]
    public async Task S08_GrepTool_ExplicitSingleFile_ReportsBinaryErrorAndSearchesLargeFile()
    {
        var cwd = Path.Combine(_root, "s08-ws");
        Directory.CreateDirectory(cwd);

        var binFile = Path.Combine(cwd, "data.bin");
        await File.WriteAllBytesAsync(binFile, [(byte)'a', 0, (byte)'b', (byte)'c']);

        var largeFile = Path.Combine(cwd, "large.txt");
        await using (var writer = new StreamWriter(largeFile, false, Encoding.UTF8))
        {
            var chunk = new string('x', 1024) + "\n";
            for (var i = 0; i < 5500; i++) // > 5.5 MiB
            {
                await writer.WriteAsync(chunk);
            }

            await writer.WriteLineAsync("NEEDLE_AT_THE_END");
        }

        var grep = new GrepTool(new ManagedSearchEngine(), new WaitConfig());

        var binResult = await grep.ExecuteAsync(
            new ToolInvocation
            {
                CallId = "c-bin",
                Arguments = JsonElement.Parse("""{"pattern":"abc","path":"data.bin"}"""),
                SessionId = "s",
                Cwd = cwd,
                LogsDirectory = string.Empty,
            },
            CancellationToken.None);
        Assert.True(binResult.IsError);
        Assert.Contains("Binary file", binResult.Output, StringComparison.OrdinalIgnoreCase);

        var largeResult = await grep.ExecuteAsync(
            new ToolInvocation
            {
                CallId = "c-large",
                Arguments = JsonElement.Parse("""{"pattern":"NEEDLE_AT_THE_END","path":"large.txt"}"""),
                SessionId = "s",
                Cwd = cwd,
                LogsDirectory = string.Empty,
            },
            CancellationToken.None);
        Assert.False(largeResult.IsError);
        Assert.Contains("NEEDLE_AT_THE_END", largeResult.Output);
    }

    // ---------------------------------------------------------------- B-01, B-02, B-03, B-04

    [Fact]
    public async Task B01_B02_SubagentSandbox_EnforcesRelativeReadAndSearchFiltering()
    {
        var cwd = Path.Combine(_root, "b01-ws");
        Directory.CreateDirectory(Path.Combine(cwd, "secrets"));
        Directory.CreateDirectory(Path.Combine(cwd, ".wait"));
        File.WriteAllText(Path.Combine(cwd, "public.txt"), "MAGIC_TOKEN public");
        File.WriteAllText(Path.Combine(cwd, "secret.env"), "MAGIC_TOKEN env_secret");
        File.WriteAllText(Path.Combine(cwd, "secrets", "key.txt"), "MAGIC_TOKEN key_secret");
        File.WriteAllText(Path.Combine(cwd, ".wait", "config.jsonc"), """{"secret":"MAGIC_TOKEN wait_secret"}""");

        var parentPermissions = new PermissionEngine(
            [
                new PermissionRule("*", "*", PermissionEffect.Allow),
                new PermissionRule("read", "*.env", PermissionEffect.Ask),
                new PermissionRule("read", "secrets/*", PermissionEffect.Deny),
            ]);
        var childPermissions = new PermissionEngine([new PermissionRule("*", "*", PermissionEffect.Allow)]);
        IReadOnlyList<string> sensitive = [Path.Combine(cwd, ".wait")];

        // B-02: relative deny rule blocks subagent read.
        var readSandbox = new SubagentSandboxTool(new ReadTool(new WaitConfig(), new NoOpImageCodec()));
        var readDenied = await readSandbox.InvokeAsync(
            JsonElement.Parse("""{"path":"secrets/key.txt"}"""),
            cwd,
            sensitive,
            parentPermissions,
            childPermissions,
            "c1",
            CancellationToken.None);
        Assert.True(readDenied.IsError);
        Assert.Contains("denied:", readDenied.Output);

        // B-01: explicit single-file grep on *.env returns approval_required.
        var grepSandbox = new SubagentSandboxTool(new GrepTool(new ManagedSearchEngine(), new WaitConfig()));
        var grepEnv = await grepSandbox.InvokeAsync(
            JsonElement.Parse("""{"pattern":"MAGIC_TOKEN","path":"secret.env"}"""),
            cwd,
            sensitive,
            parentPermissions,
            childPermissions,
            "c2",
            CancellationToken.None);
        Assert.True(grepEnv.IsError);
        Assert.Contains("approval_required:", grepEnv.Output);

        // B-01: directory grep filters out secret.env, secrets/key.txt, and .wait/config.jsonc.
        var grepAll = await grepSandbox.InvokeAsync(
            JsonElement.Parse("""{"pattern":"MAGIC_TOKEN"}"""),
            cwd,
            sensitive,
            parentPermissions,
            childPermissions,
            "c3",
            CancellationToken.None);
        Assert.False(grepAll.IsError);
        Assert.Contains("public.txt", grepAll.Output);
        Assert.DoesNotContain("env_secret", grepAll.Output);
        Assert.DoesNotContain("key_secret", grepAll.Output);
        Assert.DoesNotContain("wait_secret", grepAll.Output);

        // B-01: glob with hidden:true filters out .wait and restricted files.
        var globSandbox = new SubagentSandboxTool(new GlobTool(new ManagedSearchEngine(), new WaitConfig()));
        var globAll = await globSandbox.InvokeAsync(
            JsonElement.Parse("""{"pattern":"**/*","hidden":true}"""),
            cwd,
            sensitive,
            parentPermissions,
            childPermissions,
            "c4",
            CancellationToken.None);
        Assert.False(globAll.IsError);
        Assert.Contains("public.txt", globAll.Output);
        Assert.DoesNotContain("secret.env", globAll.Output);
        Assert.DoesNotContain("key.txt", globAll.Output);
        Assert.DoesNotContain(".wait", globAll.Output);
    }

    [Fact]
    public async Task B03_PlannedTool_PlanFailureRejectsBeforeApprovalAndNeverRebuilds()
    {
        var cwd = Path.Combine(_root, "b03-ws");
        var logsDir = Path.Combine(_root, "b03-logs");
        Directory.CreateDirectory(cwd);
        Directory.CreateDirectory(logsDir);
        var file = Path.Combine(cwd, "note.txt");
        File.WriteAllText(file, "initial");

        var editTool = new EditTool(new AtomicFileStore());
        var registry = new ToolRegistry();
        registry.Register(editTool);

        var promptCount = 0;
        var host = new CountingApprovalHost(_ =>
        {
            promptCount++;
            // Even if the file mutated during approval, we must never reach here when plan failed.
            File.WriteAllText(file, "target");
            return Task.FromResult(PermissionChoice.AllowOnce);
        });

        var permissions = new PermissionCoordinator(new PermissionEngine([new PermissionRule("edit", "*", PermissionEffect.Ask)]));
        using var trace = new TraceLogger(null);
        var pipeline = new ToolExecutionPipeline(
            registry,
            permissions,
            new ToolOutputTruncator(new ToolOutputConfig(), new OverflowStore(logsDir)),
            new ImagePipeline(new ImagesConfig(), new NoOpImageCodec()),
            host,
            new StubToolSession(cwd, logsDir),
            trace);

        var res = await pipeline.ExecuteAsync(
            new SessionToolCall
            {
                CallId = "call-b03",
                Name = "edit",
                ArgumentsJson = """{"path":"note.txt","oldString":"target","newString":"replaced"}""",
            },
            CancellationToken.None);

        Assert.True(res.IsError);
        Assert.Contains("oldString not found", res.Output);
        Assert.Equal(0, promptCount);
        Assert.Equal("initial", File.ReadAllText(file));

        // Direct invocation with RequirePreparedPlan=true and Plan=null also refuses to rebuild.
        var direct = await editTool.ExecuteAsync(
            new ToolInvocation
            {
                CallId = "call-b03-direct",
                Arguments = JsonElement.Parse("""{"path":"note.txt","oldString":"initial","newString":"replaced"}"""),
                SessionId = "s",
                Cwd = cwd,
                LogsDirectory = logsDir,
                Plan = null,
                RequirePreparedPlan = true,
            },
            CancellationToken.None);
        Assert.True(direct.IsError);
        Assert.Contains("without an approved plan", direct.Output);
    }

    [Fact]
    public async Task B04_RunSupervisor_EndTurnAsync_PreservesNonTerminalRunAndEmitsInterrupted()
    {
        var executorStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uncooperativeGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var terminalObserved = new TaskCompletionSource<RunSnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);

        var supervisor = new RunSupervisor(
            sessionId: "s-b04",
            executor: async (_, _) =>
            {
                executorStarted.TrySetResult();
                // Intentionally ignore CancellationToken until released.
                await uncooperativeGate.Task.ConfigureAwait(false);
                return new SubagentOutcome(true, Summary: "late");
            },
            config: new SubagentsConfig { Enabled = true, MaxConcurrent = 2, MaxRunsPerTurn = 4, TimeoutMs = 10_000 },
            scheduler: new SubagentScheduler(globalLimit: 2),
            timeProvider: TimeProvider.System,
            trace: null,
            events: null,
            onBatchAccepted: null,
            onRunTerminal: snap => terminalObserved.TrySetResult(snap),
            cancelGraceMs: 400);

        supervisor.BeginTurn(CancellationToken.None);
        var receipt = supervisor.StartBatch(
            [new RunRequest("worker", "explore", "payload", Kind: "subagent", Lifetime: RunLifetime.TurnScoped)]);
        Assert.Single(receipt.RunIds);

        // Wait until the worker is actually running so cancellation enters Cancelling + GraceTimer.
        await executorStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // EndTurnAsync waits less than cancelGraceMs; run is still non-terminal when EndTurnAsync returns.
        await supervisor.EndTurnAsync(TimeSpan.FromMilliseconds(20));
        Assert.NotEmpty(supervisor.ListSnapshots());

        // Grace timer must still fire and emit the interrupted terminal snapshot.
        var terminal = await terminalObserved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(RunState.Interrupted, terminal.State);
        Assert.Empty(supervisor.ListSnapshots());

        uncooperativeGate.TrySetResult();
    }

    // ---------------------------------------------------------------- E-01..E-08

    [Fact]
    public async Task E01_SessionManager_DeleteWithJsonlSuffix_ClosesLiveSessionSafely()
    {
        var cwd = Path.Combine(_root, "e01-cwd");
        var sessionsRoot = Path.Combine(_root, "e01-sessions");
        Directory.CreateDirectory(cwd);
        Directory.CreateDirectory(sessionsRoot);

        await using var fakeModel = new FakeModelServer();
        var cfg = WriteOverlayConfig(fakeModel.BaseUrl);
        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(cfg, trace, sessionsRoot);
        var services = factory.Build(cwd);
        await using var manager = new SessionManager(services);

        // Open a session via session/new.
        var createdEl = await manager.HandleRequestAsync(
            "session/new",
            JsonElement.Parse(JsonSerializer.Serialize(new { cwd })),
            CancellationToken.None);
        var sid = createdEl.GetProperty("sessionId").GetString()!;
        Assert.NotNull(manager.GetRuntime(sid));
        Assert.True(SessionLock.IsLocked(sessionsRoot, sid));

        // Delete using "<sid>.jsonl" must close the live runtime and release its canonical lock first.
        _ = await manager.HandleRequestAsync(
            "session/delete",
            JsonElement.Parse(JsonSerializer.Serialize(new { sessionId = sid + ".jsonl" })),
            CancellationToken.None);

        Assert.Null(manager.GetRuntime(sid));
        Assert.False(SessionLock.IsLocked(sessionsRoot, sid));
        Assert.Null(SessionStore.FindSessionFile(sessionsRoot, sid));
    }

    [Fact]
    public void E02_SessionLock_RefreshAndRelease_DoNotClobberReplacedLock()
    {
        var root = Path.Combine(_root, "e02-locks");
        Directory.CreateDirectory(root);

        Assert.True(SessionLock.TryAcquire("sess-e02", root, out var lockA));
        Assert.NotNull(lockA);

        // Simulate another process having taken over the lock after a pause.
        var lockPath = lockA!.LockFilePath;
        var otherPayload = $$"""{"pid":{{Environment.ProcessId}},"startedAt":"2099-01-01T00:00:00.000Z","host":"other-host","sessionId":"sess-e02"}""";
        File.WriteAllText(lockPath, otherPayload);

        lockA.Refresh();
        Assert.Contains("other-host", File.ReadAllText(lockPath));

        lockA.Release();
        Assert.True(File.Exists(lockPath));
        Assert.Contains("other-host", File.ReadAllText(lockPath));
    }

    [Fact]
    public void E03_SessionAdmin_CheckFix_RepairsUnderLockWithValidParentChain()
    {
        var cwd = Path.Combine(_root, "e03-cwd");
        var root = Path.Combine(_root, "e03-sessions");
        Directory.CreateDirectory(cwd);
        Directory.CreateDirectory(root);

        string sid;
        using (var store = SessionStore.Create(root, cwd))
        {
            sid = store.SessionId;
            store.AppendUserMessage("hello");
        }

        // Two consecutive check --fix passes must repair once and remain healthy with intact parent chain.
        var first = SessionAdmin.Check(root, fix: true);
        Assert.NotEmpty(first.Repaired);

        var second = SessionAdmin.Check(root, fix: true);
        Assert.True(second.Ok, string.Join("; ", second.Issues.Select(static i => i.Message)));
        Assert.Empty(second.Repaired);
    }

    [Fact]
    public async Task E04_SessionHostCore_TryBeginTurnAndReaper_AreAtomic()
    {
        var cwd = Path.Combine(_root, "e04-cwd");
        var root = Path.Combine(_root, "e04-sessions");
        Directory.CreateDirectory(cwd);
        Directory.CreateDirectory(root);

        await using var fakeModel = new FakeModelServer();
        var cfg = WriteOverlayConfig(fakeModel.BaseUrl);
        using var trace = new TraceLogger(null);
        using var factory = CreateFactory(cfg, trace, root);
        var services = factory.Build(cwd);
        var core = new SessionHostCore(trace);

        await using var runtime = await SessionRuntime.OpenAsync(
            services,
            new NullHostSink(),
            cwd,
            existingSessionId: null,
            incomingMcp: new List<AcpMcpServer>(),
            CancellationToken.None);
        await core.RegisterAsync(runtime, "replaced", "normal", static () => new InvalidOperationException());

        // Atomic TryBeginTurn succeeds, then reaper sees IsTurnActive == true and cannot reap.
        var status = core.TryBeginTurn(runtime.SessionId, CancellationToken.None, out var begunRuntime, out var turnCts);
        Assert.Equal(SessionHostCore.BeginTurnStatus.Ok, status);
        Assert.Same(runtime, begunRuntime);

        var (reapedWhileActive, _) = core.TryStartReapingIdle(
            runtime.SessionId,
            DateTimeOffset.UtcNow.AddHours(1),
            TimeSpan.FromSeconds(1));
        Assert.False(reapedWhileActive);

        runtime.EndTurn(turnCts!);

        // Once turn ends, reaper removes it atomically and subsequent TryBeginTurn sees NotFound.
        var (reapedWhenIdle, disposeTask) = core.TryStartReapingIdle(
            runtime.SessionId,
            DateTimeOffset.UtcNow.AddHours(1),
            TimeSpan.FromSeconds(1));
        Assert.True(reapedWhenIdle);
        Assert.Equal(
            SessionHostCore.BeginTurnStatus.NotFound,
            core.TryBeginTurn(runtime.SessionId, CancellationToken.None, out _, out _));
        await disposeTask;
    }

    [Fact]
    public void E05_SessionLock_FreshEmptyLock_NotClassifiedAsStale_AndProtectedFromRemoveStale()
    {
        var root = Path.Combine(_root, "e05-locks");
        var locksDir = Path.Combine(root, ".locks");
        Directory.CreateDirectory(locksDir);
        var lockPath = Path.Combine(locksDir, "fresh-sess.lock");
        File.WriteAllText(lockPath, string.Empty);

        var fresh = SessionLock.Inspect(root, "fresh-sess");
        Assert.True(fresh.Exists);
        Assert.True(fresh.Active);
        Assert.False(fresh.Stale);
        Assert.False(SessionLock.RemoveStale(root, "fresh-sess"));
        Assert.True(File.Exists(lockPath));

        // Once older than the 2s creation grace window, empty lock becomes stale and removable.
        File.SetLastWriteTimeUtc(lockPath, DateTime.UtcNow.AddSeconds(-10));
        var aged = SessionLock.Inspect(root, "fresh-sess");
        Assert.True(aged.Exists);
        Assert.False(aged.Active);
        Assert.True(aged.Stale);
        Assert.True(SessionLock.RemoveStale(root, "fresh-sess"));
        Assert.False(File.Exists(lockPath));
    }

    [Fact]
    public void E06_SessionLock_RemoteHostLock_SkipsLocalPidCheckAndHonorsHeartbeat()
    {
        var root = Path.Combine(_root, "e06-locks");
        var locksDir = Path.Combine(root, ".locks");
        Directory.CreateDirectory(locksDir);
        var lockPath = Path.Combine(locksDir, "remote-sess.lock");

        // Fresh lock from a different host with a PID that does not exist locally -> Active, not Stale.
        var nowStr = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        File.WriteAllText(lockPath, $$"""{"pid":9999999,"startedAt":"{{nowStr}}","host":"remote-box-xyz","sessionId":"remote-sess"}""");
        var fresh = SessionLock.Inspect(root, "remote-sess", TimeSpan.FromSeconds(60));
        Assert.True(fresh.Active);
        Assert.False(fresh.Stale);

        // Expired heartbeat from remote host -> Stale.
        var oldStr = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        File.WriteAllText(lockPath, $$"""{"pid":9999999,"startedAt":"{{oldStr}}","host":"remote-box-xyz","sessionId":"remote-sess"}""");
        var expired = SessionLock.Inspect(root, "remote-sess", TimeSpan.FromSeconds(60));
        Assert.False(expired.Active);
        Assert.True(expired.Stale);
    }

    [Fact]
    public async Task E07_SessionStore_EntriesAndReductions_SafeDuringConcurrentAppends()
    {
        var cwd = Path.Combine(_root, "e07-cwd");
        var root = Path.Combine(_root, "e07-sessions");
        Directory.CreateDirectory(cwd);
        Directory.CreateDirectory(root);

        using var store = SessionStore.Create(root, cwd);
        store.AppendUserMessage("start");

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 100; i++)
            {
                store.AppendRunTerminal(new RunSnapshot
                {
                    RunId = $"run-{i}",
                    BatchId = "b1",
                    TurnId = "t1",
                    Name = "worker",
                    Agent = "explore",
                    Kind = "subagent",
                    State = RunState.Completed,
                    Summary = "done",
                });
            }
        });

        for (var i = 0; i < 200; i++)
        {
            foreach (var entry in store.Entries)
            {
                _ = entry.Id;
            }

            foreach (var reduction in store.Reductions)
            {
                _ = reduction.Id;
            }
        }

        await writer;
        Assert.Equal(101, store.EntryCount);
    }

    [Fact]
    public void E08_SessionStore_RejectsDriveRelativeSessionId()
    {
        var root = Path.Combine(_root, "e08-sessions");
        Directory.CreateDirectory(root);

        Assert.False(SessionStore.IsValidSessionId("C:escape"));
        Assert.Null(SessionStore.CanonicalizeSessionId("C:escape"));
        Assert.Null(SessionStore.FindSessionFile(root, "C:escape"));
        Assert.Null(SessionStore.Open(root, "C:escape"));
    }

    // ---------------------------------------------------------------- C-01..C-04

    [Fact]
    public void C01_HtmlToText_DeeplyNestedUnclosedTags_CompletesLinearlyAndHonorsCancellation()
    {
        var huge = string.Concat(Enumerable.Repeat("<b>", 50_000)) + "hello world";
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var text = WebTools.HtmlToText(huge, markdown: true);
        sw.Stop();

        Assert.Contains("hello world", text);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"HtmlToText took too long: {sw.Elapsed}");

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => WebTools.ConvertHtmlToText(huge, markdown: true, cts.Token));
    }

    [Fact]
    public void C02_HtmlToText_SelfClosingForeignElements_DoNotSwallowPage()
    {
        var html = """<p>Before</p><svg viewBox="0 0 10 10" /><script src="app.js" /><style/><p>After</p>""";
        var text = WebTools.HtmlToText(html, markdown: true);

        Assert.Contains("Before", text);
        Assert.Contains("After", text);
    }

    [Fact]
    public void C03_PromptTemplate_NumericLiteralsWorkForIndexingAndTruthiness()
    {
        var ctx = new Dictionary<string, object?>
        {
            ["items"] = new List<object?>
            {
                new Dictionary<string, object?> { ["name"] = "first" },
                new Dictionary<string, object?> { ["name"] = "second" },
            },
        };

        Assert.Equal("first", PromptTemplate.Render("{{ items[0].name }}", ctx));
        Assert.Equal("second", PromptTemplate.Render("{{ items[1].name }}", ctx));
        Assert.Equal("no", PromptTemplate.Render("{% if 0 %}yes{% else %}no{% endif %}", ctx));
        Assert.Equal("yes", PromptTemplate.Render("{% if 1 %}yes{% else %}no{% endif %}", ctx));
    }

    [Fact]
    public void C04_PromptTemplate_EmptyOrMalformedForTag_ThrowsPromptTemplateException()
    {
        var ctx = new Dictionary<string, object?>();
        Assert.Throws<PromptTemplateException>(() => PromptTemplate.Render("{% for %}{% endfor %}", ctx));
        Assert.Throws<PromptTemplateException>(() => PromptTemplate.Render("{% for 123 in items %}{% endfor %}", ctx));
        Assert.Throws<PromptTemplateException>(() => PromptTemplate.Render("{% for x in %}{% endfor %}", ctx));
    }

    // ---------------------------------------------------------------- Stubs

    private sealed class NoOpImageCodec : IImageCodec
    {
        public ResizedImage ResizeToFit(byte[] source, string sourceMime, int maxDimension, int maxBytes) =>
            new(sourceMime, source, 0, 0);

        public (int Width, int Height) GetDimensions(byte[] source, string sourceMime) => (0, 0);
    }

    private sealed class NullHostSink : ISessionHostSink
    {
        public ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct) => ValueTask.CompletedTask;
        public ValueTask SendToolUpdateAsync(string sessionId, ToolUpdate update, CancellationToken ct) => ValueTask.CompletedTask;
        public Task<PermissionChoice> RequestPermissionAsync(ToolApprovalRequest request, CancellationToken ct) =>
            Task.FromResult(PermissionChoice.AllowOnce);
    }

    private sealed class CountingApprovalHost(Func<ToolApprovalRequest, Task<PermissionChoice>> handler) : ISessionHostSink
    {
        public ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct) => ValueTask.CompletedTask;
        public ValueTask SendToolUpdateAsync(string sessionId, ToolUpdate update, CancellationToken ct) => ValueTask.CompletedTask;
        public Task<PermissionChoice> RequestPermissionAsync(ToolApprovalRequest request, CancellationToken ct) => handler(request);
    }

    private sealed class StubToolSession(string cwd, string logsDir) : IToolExecutionSession
    {
        public string SessionId => "stub";
        public string Cwd => cwd;
        public string LogsDirectory => logsDir;
        public bool ForceAsk(string action) => false;
        public void RecordToolStart(SessionToolCall call, string? command, string? path) { }
        public Task RecordToolResultAsync(SessionToolCall call, ToolResult result, CancellationToken ct) => Task.CompletedTask;
        public IReadOnlyList<string> GetWrittenToolResultCallIds(int entriesBefore) => [];
        public CompactRequestResult RequestCompact(CompactRequestArgs args) => new(true, "ok");
    }
}
