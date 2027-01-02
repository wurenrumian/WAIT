using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Wait.Cli.Protocol;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;
using Wait.Cli.Transport;
using Wait.Tests.Platform;
using Wait.Tests.Support;
using Wait.Tests.Tools;
using Xunit;

namespace Wait.Tests.Transport;

[Collection("TimingSensitive")]
public sealed class GracefulShutdownTests
{
    private static string PromptJson(int id, string sessionId, string text) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "session/prompt",
            @params = new
            {
                sessionId,
                prompt = new[] { new { type = "text", text } },
            },
        });

    private static string NewSessionJson(int id, string? cwd = null)
    {
        return JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "session/new",
            @params = new { cwd = cwd ?? Path.GetTempPath(), mcpServers = Array.Empty<object>() },
        });
    }

    [Fact]
    public async Task Peer_StdoutWriteFailure_ClosesGracefully_WithoutThrowing_AndCancelsPendingRequests()
    {
        using var inputServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var inputClient = new AnonymousPipeClientStream(PipeDirection.In, inputServer.ClientSafePipeHandle);
        using var output = new ToggleFailStream();
        using var trace = new TraceLogger(null);
        await using var transport = new NdjsonTransport(inputClient, output, trace);

        using var peer = new JsonRpcPeer(
            transport,
            trace,
            static (_, _, _) => Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone()),
            static (_, _) => { });
        var closedCount = 0;
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Closed += () =>
        {
            Interlocked.Increment(ref closedCount);
            closed.TrySetResult();
        };

        var runTask = peer.RunAsync();
        var pending = peer.SendRequestAsync<Dictionary<string, string>, Dictionary<string, string>>(
            "probe/pending",
            new Dictionary<string, string>(),
            AcpJsonContext.Default.DictionaryStringString,
            AcpJsonContext.Default.DictionaryStringString);

        await WaitUntilAsync(() => output.Length > 0, TimeSpan.FromSeconds(10));
        output.Fail = true;

        await peer.SendNotificationAsync(
            "probe/notify",
            new Dictionary<string, string>(),
            AcpJsonContext.Default.DictionaryStringString);

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(peer.IsClosed);
        Assert.True(peer.ClosedToken.IsCancellationRequested);
        Assert.IsAssignableFrom<IOException>(peer.CloseError);
        Assert.Equal(1, closedCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        // Subsequent sends after close are ignored/failed deterministically, never unhandled.
        await peer.SendNotificationAsync(
            "probe/after-close",
            new Dictionary<string, string>(),
            AcpJsonContext.Default.DictionaryStringString);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            peer.SendRequestAsync<Dictionary<string, string>, Dictionary<string, string>>(
                "probe/after-close",
                new Dictionary<string, string>(),
                AcpJsonContext.Default.DictionaryStringString,
                AcpJsonContext.Default.DictionaryStringString));
        Assert.Equal(1, closedCount);
    }

    [Fact]
    public async Task Peer_StdinEof_ClosesPeer_AndCancelsPendingOutbound()
    {
        var inputServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var inputClient = new AnonymousPipeClientStream(PipeDirection.In, inputServer.ClientSafePipeHandle);
        using var output = new MemoryStream();
        using var trace = new TraceLogger(null);
        await using var transport = new NdjsonTransport(inputClient, output, trace);

        using var peer = new JsonRpcPeer(
            transport,
            trace,
            static (_, _, _) => Task.FromResult(JsonDocument.Parse("{}").RootElement.Clone()),
            static (_, _) => { });
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        peer.Closed += () => closed.TrySetResult();

        var runTask = peer.RunAsync();
        var pending = peer.SendRequestAsync<Dictionary<string, string>, Dictionary<string, string>>(
            "probe/pending",
            new Dictionary<string, string>(),
            AcpJsonContext.Default.DictionaryStringString,
            AcpJsonContext.Default.DictionaryStringString);
        await WaitUntilAsync(() => output.Length > 0, TimeSpan.FromSeconds(10));

        inputServer.Dispose();

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(peer.IsClosed);
        Assert.Null(peer.CloseError);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        inputClient.Dispose();
    }

    [Fact]
    public async Task ManagerShutdown_HangingModelTurn_CancelsTurn_WritesSessionExit_ReleasesLock_WithinBound()
    {
        await using var hanging = new HangingHttpServer();
        var config = RealAcpHarness.DefaultConfig.Replace("{{BASE_URL}}", hanging.BaseUrl, StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        await h.SendAsync(PromptJson(3, sid, "slow request"));
        await hanging.RequestReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(SessionLock.IsLocked(h.SessionRoot, sid));

        var stopwatch = Stopwatch.StartNew();
        await h.Sessions.ShutdownAsync(TimeSpan.FromSeconds(3), "eof", "normal");
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3.5), $"Shutdown took {stopwatch.Elapsed}.");

        await hanging.ConnectionClosed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(File.Exists(SessionLock.GetLockPath(h.SessionRoot, sid)));
        Assert.False(SessionLock.IsLocked(h.SessionRoot, sid));

        using (var store = SessionStore.Open(h.SessionRoot, sid))
        {
            Assert.NotNull(store);
            var exit = Assert.Single(store!.Entries, e => e.Type == SessionEventTypes.SessionExit);
            Assert.Equal("eof", exit.Reason);
            Assert.Equal("normal", exit.Kind);
            Assert.True(exit.RecordedAt > 0);
            Assert.Equal(exit.Id, store.Entries[^1].Id);
        }

        // Idempotent second shutdown returns immediately.
        var second = Stopwatch.StartNew();
        await h.Sessions.ShutdownAsync(TimeSpan.FromSeconds(3), "eof", "normal");
        Assert.True(second.Elapsed < TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task ManagerShutdown_PendingPermission_ReturnsCancelledTurn_AndWritesSessionExit()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_perm", "shell", JsonSerializer.Serialize(new { command = "echo slow" })));
        await h.SendAsync(PromptJson(4, sid, "run shell"));
        using var perm = await h.ReadUntilMethodAsync("session/request_permission");

        var stopwatch = Stopwatch.StartNew();
        await h.Sessions.ShutdownAsync(TimeSpan.FromSeconds(3), "signal", "signal");
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3.5), $"Shutdown took {stopwatch.Elapsed}.");

        using var resp = await h.ReadUntilIdAsync(4);
        Assert.Equal("cancelled", resp.RootElement.GetProperty("result").GetProperty("stopReason").GetString());

        Assert.False(File.Exists(SessionLock.GetLockPath(h.SessionRoot, sid)));
        using (var store = SessionStore.Open(h.SessionRoot, sid))
        {
            Assert.NotNull(store);
            var exit = Assert.Single(store!.Entries, e => e.Type == SessionEventTypes.SessionExit);
            Assert.Equal("signal", exit.Reason);
            Assert.Equal("signal", exit.Kind);
            var raw = store.BuildRawMessages();
            ReductionReplayer.ValidateInvariants(raw);
            Assert.Contains(store.Entries, e =>
                e.Type == SessionEventTypes.Message &&
                e.Role == "toolResult" &&
                e.ToolCallId == "call_perm" &&
                e.IsError == true);
        }
    }

    [Fact]
    public async Task ManagerShutdown_MultipleSessions_Converges_AndWritesExitForEach()
    {
        await using var h = await RealAcpHarness.StartAsync();
        var first = await h.InitializeAndNewSessionAsync();
        var sessions = new List<string> { first };
        for (var id = 10; id <= 12; id++)
        {
            await h.SendAsync(NewSessionJson(id, h.WorkDirectory));
            using var resp = await h.ReadUntilIdAsync(id);
            sessions.Add(resp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!);
        }

        var stopwatch = Stopwatch.StartNew();
        await h.Sessions.ShutdownAsync(TimeSpan.FromSeconds(3), "eof", "normal");
        stopwatch.Stop();
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3.5), $"Multi-session shutdown took {stopwatch.Elapsed}.");

        foreach (var sid in sessions)
        {
            Assert.False(SessionLock.IsLocked(h.SessionRoot, sid), $"lock for {sid} was not released");
            Assert.False(File.Exists(SessionLock.GetLockPath(h.SessionRoot, sid)));
            using var store = SessionStore.Open(h.SessionRoot, sid);
            Assert.NotNull(store);
            Assert.Single(store!.Entries, e => e.Type == SessionEventTypes.SessionExit);
        }
    }

    [Fact]
    public async Task InProcessHost_StdinOpen_DoesNotExit_AndEof_ShutsDownWithin3s_WithSessionExitAndNoLock()
    {
        await using var fake = new FakeModelServer();
        await using var host = await InProcessHost.StartAsync(fake.BaseUrl);

        var sid = await host.InitializeAndNewSessionAsync();
        await Task.Delay(250);

        Assert.False(host.RunTask.IsCompleted, "host must keep serving while stdin stays open (Orca background service)");
        Assert.True(SessionLock.IsLocked(host.SessionRoot, sid));
        using (var open = SessionStore.Open(host.SessionRoot, sid))
        {
            Assert.NotNull(open);
            Assert.DoesNotContain(open!.Entries, e => e.Type == SessionEventTypes.SessionExit);
        }

        var stopwatch = Stopwatch.StartNew();
        host.CloseStdin();
        var exitCode = await host.RunTask.WaitAsync(TimeSpan.FromSeconds(3));
        stopwatch.Stop();

        Assert.Equal(0, exitCode);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"EOF shutdown took {stopwatch.Elapsed}.");
        Assert.False(File.Exists(SessionLock.GetLockPath(host.SessionRoot, sid)));
        using (var store = SessionStore.Open(host.SessionRoot, sid))
        {
            Assert.NotNull(store);
            var exit = Assert.Single(store!.Entries, e => e.Type == SessionEventTypes.SessionExit);
            Assert.Equal("eof", exit.Reason);
            Assert.Equal("normal", exit.Kind);
        }
    }

    [Fact]
    public async Task InProcessHost_StdoutBrokenPipe_ExitsGracefullyWithCode0_AndWritesSessionExit()
    {
        await using var fake = new FakeModelServer();
        await using var host = await InProcessHost.StartAsync(fake.BaseUrl, failOutput: true);

        var sid = await host.InitializeAndNewSessionAsync();
        Assert.NotNull(sid);

        host.FailStdout();
        // Trigger a response frame; the writer loop hits EPIPE and closes the peer.
        await host.SendRawAsync("""{"jsonrpc":"2.0","id":9,"method":"initialize","params":{"protocolVersion":1}}""");

        var exitCode = await host.RunTask.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, exitCode);
        Assert.False(File.Exists(SessionLock.GetLockPath(host.SessionRoot, sid)));
        using (var store = SessionStore.Open(host.SessionRoot, sid))
        {
            Assert.NotNull(store);
            var exit = Assert.Single(store!.Entries, e => e.Type == SessionEventTypes.SessionExit);
            Assert.Equal("stdout_closed", exit.Reason);
            Assert.Equal("normal", exit.Kind);
        }
    }

    [Fact]
    public async Task McpStdioChild_IsKilledWhenClientDisposed()
    {
        var temp = Path.Combine(Path.GetTempPath(), "w8-mcp-child-" + Guid.NewGuid().ToString("N")[..10]);
        Directory.CreateDirectory(temp);
        var pidFile = Path.Combine(temp, "child.pid");
        var runner = PlatformServices.CreateProcessRunner();
        var trace = new TraceLogger(null);
        try
        {
            string[] args = OperatingSystem.IsWindows()
                ? ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", $"$PID | Set-Content -LiteralPath '{pidFile}'; Start-Sleep -Seconds 30"]
                : ["/bin/sh", "-c", $"echo $$ > '{pidFile}'; sleep 30"];
            var spec = new McpServerSpec(
                "child-check",
                IsRemote: false,
                Url: null,
                Args: args,
                Environment: new Dictionary<string, string>(),
                Headers: new Dictionary<string, string>(),
                TimeoutMs: 5000);
            var client = StdioMcpClient.Start(spec, runner, trace);
            try
            {
                await WaitUntilAsync(() => TryReadNonEmptyPid(pidFile), TimeSpan.FromSeconds(20));
                var pid = int.Parse(File.ReadAllText(pidFile).Trim(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.True(ProcessTestUtil.IsProcessAlive(pid));

                await client.DisposeAsync();
                Assert.True(
                    await ProcessTestUtil.WaitUntilProcessGoneAsync(pid, TimeSpan.FromSeconds(5)),
                    $"MCP child process {pid} survived client disposal.");
            }
            finally
            {
                await client.DisposeAsync();
            }
        }
        finally
        {
            trace.Dispose();
            try
            {
                if (Directory.Exists(temp))
                {
                    Directory.Delete(temp, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static bool TryReadNonEmptyPid(string path)
    {
        try
        {
            return File.Exists(path) && File.ReadAllText(path).Trim().Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed >= timeout)
            {
                throw new TimeoutException("Condition was not met before the timeout.");
            }

            await Task.Delay(20);
        }
    }

    private sealed class ToggleFailStream : Stream
    {
        private readonly MemoryStream _memory = new();
        private readonly Stream? _sink;
        public volatile bool Fail;

        public ToggleFailStream(Stream? sink = null) => _sink = sink;

        public override long Length => _memory.Length;

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Position
        {
            get => _memory.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
            ThrowIfFailed();
            _sink?.Flush();
        }

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            ThrowIfFailed();
            if (_sink is not null)
            {
                await _sink.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            ThrowIfFailed();
            if (_sink is not null)
            {
                _sink.Write(buffer, offset, count);
            }
            else
            {
                _memory.Write(buffer, offset, count);
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ThrowIfFailed();
            if (_sink is not null)
            {
                await _sink.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                _memory.Write(buffer.Span);
            }
        }

        private void ThrowIfFailed()
        {
            if (Fail)
            {
                throw new IOException("Simulated broken stdout pipe (EPIPE).");
            }
        }
    }

    /// <summary>Accepts one HTTP request, signals, then hangs until the client cancels/closes.</summary>
    private sealed class HangingHttpServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public TaskCompletionSource RequestReceived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ConnectionClosed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string BaseUrl { get; }

        public HangingHttpServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _loop = Task.Run(LoopAsync);
        }

        private async Task LoopAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var client = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Task.Run(() => HandleAsync(client));
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            catch (SocketException)
            {
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                var stream = client.GetStream();
                var buffer = new byte[8192];
                var request = new StringBuilder();
                try
                {
                    while (!request.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                    {
                        var read = await stream.ReadAsync(buffer, _cts.Token);
                        if (read <= 0)
                        {
                            return;
                        }

                        request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    }

                    RequestReceived.TrySetResult();

                    // Never respond: hold the stream until cancellation closes the connection.
                    while (true)
                    {
                        var read = await stream.ReadAsync(buffer, _cts.Token);
                        if (read <= 0)
                        {
                            break;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (IOException)
                {
                }
                finally
                {
                    ConnectionClosed.TrySetResult();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync();
            _listener.Stop();
            try
            {
                await _loop.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Best-effort cleanup.
            }

            _cts.Dispose();
        }
    }

    /// <summary>
    /// Minimal in-process ACP host replicating Program.RunAcpAsync's shutdown sequence: peer reads
    /// stdin (EOF closes it), then SessionManager.ShutdownAsync(3s) runs and the host returns 0.
    /// </summary>
    private sealed class InProcessHost : IAsyncDisposable
    {
        private readonly AnonymousPipeServerStream _clientToServerWrite;
        private readonly AnonymousPipeClientStream _clientToServerRead;
        private readonly AnonymousPipeServerStream _serverToClientWrite;
        private readonly AnonymousPipeClientStream _serverToClientRead;
        private readonly StreamWriter _writer;
        private readonly StreamReader _reader;
        private readonly ToggleFailStream? _failingOutput;
        private readonly TraceLogger _trace;
        private readonly NdjsonTransport _transport;
        private readonly ModelRouter _router;
        private readonly SessionManager _sessions;
        private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(20));
        private readonly Task<int> _runTask;
        private int _stdinClosed;
        private int _disposed;

        private InProcessHost(string root, string work, string sessionRoot, string configJson, bool failOutput)
        {
            var configPath = Path.Combine(root, "config.jsonc");
            File.WriteAllText(configPath, configJson);
            var agentDir = Path.Combine(root, "omp-agent");
            Directory.CreateDirectory(agentDir);

            var result = ConfigLoader.Load(new ConfigLoadOptions(
                Cwd: work,
                OverlayPath: configPath,
                OmpAgentDir: agentDir,
                Env: new Dictionary<string, string>()));
            var processRunner = PlatformServices.CreateProcessRunner();
            var fileStore = PlatformServices.CreateAtomicFileStore();
            var imageCodec = PlatformServices.CreateImageCodec();
            var searchEngine = PlatformServices.CreateSearchEngine();
            var registry = new ToolRegistry();
            BuiltinTools.RegisterAll(registry, result.Config, processRunner, fileStore, imageCodec, searchEngine);

            _trace = new TraceLogger(null);
            _router = new ModelRouter();
            var services = new SessionServices
            {
                Dialect = new OrcaAcpDialect(),
                Config = result.Config,
                Catalog = result.Catalog,
                Compat = OmpCompatReader.Load(agentDir),
                Trace = _trace,
                Router = _router,
                BuiltinTools = registry,
                ProcessRunner = processRunner,
                ImageCodec = imageCodec,
                FileStore = fileStore,
                Permissions = result.Permissions,
                Shell = ShellResolver.Resolve(result.Config.Shell ?? new ShellConfig()),
                Skills = SkillLoader.Discover(result.Config.Skills ?? []),
                Commands = CommandLoader.Discover(result.Config.Commands ?? []),
                SessionRootOverride = sessionRoot,
            };
            _sessions = new SessionManager(services);

            _clientToServerWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            _clientToServerRead = new AnonymousPipeClientStream(PipeDirection.In, _clientToServerWrite.ClientSafePipeHandle);
            _serverToClientWrite = new AnonymousPipeServerStream(PipeDirection.Out);
            _serverToClientRead = new AnonymousPipeClientStream(PipeDirection.In, _serverToClientWrite.ClientSafePipeHandle);

            var utf8 = new UTF8Encoding(false);
            _writer = new StreamWriter(_clientToServerWrite, utf8) { AutoFlush = true };
            _reader = new StreamReader(_serverToClientRead, utf8);

            Stream output = _serverToClientWrite;
            if (failOutput)
            {
                _failingOutput = new ToggleFailStream(_serverToClientWrite);
                output = _failingOutput;
            }

            _transport = new NdjsonTransport(_clientToServerRead, output, _trace);
            var peer = new JsonRpcPeer(_transport, _trace, _sessions.HandleRequestAsync, _sessions.HandleNotification);
            _sessions.AttachPeer(peer);
            _runTask = Task.Run(() => RunHostAsync(peer));
        }

        public string SessionRoot { get; private init; } = string.Empty;

        public Task<int> RunTask => _runTask;

        public static Task<InProcessHost> StartAsync(string fakeBaseUrl, bool failOutput = false)
        {
            var root = Path.Combine(Path.GetTempPath(), "w8-host-" + Guid.NewGuid().ToString("N")[..12]);
            var work = Path.Combine(root, "work");
            var sessionRoot = Path.Combine(root, "sessions");
            Directory.CreateDirectory(work);
            Directory.CreateDirectory(sessionRoot);
            var config = RealAcpHarness.DefaultConfig.Replace("{{BASE_URL}}", fakeBaseUrl, StringComparison.Ordinal);
            var host = new InProcessHost(root, work, sessionRoot, config, failOutput)
            {
                SessionRoot = sessionRoot,
            };
            return Task.FromResult(host);
        }

        public void CloseStdin()
        {
            if (Interlocked.Exchange(ref _stdinClosed, 1) != 0)
            {
                return;
            }

            _writer.Dispose();
            _clientToServerWrite.Dispose();
        }

        public void FailStdout() => _failingOutput!.Fail = true;

        public Task SendRawAsync(string line) => _writer.WriteLineAsync(line);

        public async Task<JsonDocument> ReadFrameAsync()
        {
            var line = await _reader.ReadLineAsync(_cts.Token);
            Assert.NotNull(line);
            return JsonDocument.Parse(line!);
        }

        public async Task<JsonDocument> ReadUntilIdAsync(int expectedId)
        {
            while (true)
            {
                var doc = await ReadFrameAsync();
                if (doc.RootElement.TryGetProperty("id", out var idProp) &&
                    idProp.ValueKind == JsonValueKind.Number &&
                    idProp.GetInt32() == expectedId)
                {
                    return doc;
                }

                doc.Dispose();
            }
        }

        public async Task<string> InitializeAndNewSessionAsync()
        {
            await SendRawAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
            using var init = await ReadUntilIdAsync(1);
            await SendRawAsync(NewSessionJson(2));
            using var newResp = await ReadUntilIdAsync(2);
            return newResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;
        }

        private async Task<int> RunHostAsync(JsonRpcPeer peer)
        {
            var reason = "eof";
            var kind = "normal";
            try
            {
                await peer.RunAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or TransportClosedException)
            {
            }

            try
            {
                if (_cts.IsCancellationRequested)
                {
                    reason = "signal";
                    kind = "signal";
                }
                else if (_transport.IsFaulted)
                {
                    reason = "stdout_closed";
                    kind = "normal";
                }

                await _sessions.ShutdownAsync(TimeSpan.FromSeconds(3), reason, kind).ConfigureAwait(false);
            }
            catch
            {
                // Graceful host shutdown still returns 0.
            }

            return 0;
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            CloseStdin();
            await _cts.CancelAsync();
            try
            {
                await _runTask.WaitAsync(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }

            try
            {
                await _sessions.DisposeAsync();
            }
            catch
            {
            }

            await _transport.DisposeAsync();
            _router.Dispose();
            _writer.Dispose();
            _reader.Dispose();
            _clientToServerRead.Dispose();
            _serverToClientWrite.Dispose();
            _serverToClientRead.Dispose();
            _trace.Dispose();
            _cts.Dispose();
        }
    }
}
