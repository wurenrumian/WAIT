using System.Collections.Concurrent;
using System.Globalization;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SessionLockTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "w8-lock-tests-" + Guid.NewGuid().ToString("N")[..12]);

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

    private string SessionsRoot => Path.Combine(_root, "sessions");

    private static string FormatIso(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private static void WriteRawLock(string root, string sessionId, int pid, DateTimeOffset startedAt)
    {
        var path = SessionLock.GetLockPath(root, sessionId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(
            path,
            $$"""{"pid":{{pid}},"startedAt":"{{FormatIso(startedAt)}}","host":"{{Environment.MachineName}}","sessionId":"{{sessionId}}"}""");
    }

    [Fact]
    public void Acquire_Contention_AndRelease()
    {
        Assert.False(SessionLock.IsLocked(SessionsRoot, "s1"));
        Assert.True(SessionLock.TryAcquire("s1", SessionsRoot, out var first));
        try
        {
            var lockPath = SessionLock.GetLockPath(SessionsRoot, "s1");
            Assert.True(File.Exists(lockPath));
            Assert.True(SessionLock.IsLocked(SessionsRoot, "s1"));

            var status = SessionLock.Inspect(SessionsRoot, "s1");
            Assert.True(status.Exists);
            Assert.True(status.Active);
            Assert.False(status.Stale);
            Assert.Equal(Environment.ProcessId, status.Holder!.Pid);
            Assert.Equal("s1", status.Holder.SessionId);

            Assert.False(SessionLock.TryAcquire("s1", SessionsRoot, out var second));
            Assert.Null(second);
        }
        finally
        {
            first!.Release();
        }

        Assert.False(File.Exists(SessionLock.GetLockPath(SessionsRoot, "s1")));
        Assert.False(SessionLock.IsLocked(SessionsRoot, "s1"));
        Assert.True(SessionLock.TryAcquire("s1", SessionsRoot, out var third));
        third!.Release();
    }

    [Fact]
    public void Acquire_InvalidSessionId_Fails()
    {
        Assert.False(SessionLock.TryAcquire("../escape", SessionsRoot, out var handle));
        Assert.Null(handle);
        Assert.False(SessionLock.TryAcquire("a/b", SessionsRoot, out _));
        Assert.False(SessionLock.TryAcquire("   ", SessionsRoot, out _));
    }

    [Fact]
    public void Stale_DeadPid_IsTakenOver()
    {
        var id = "dead-pid";
        WriteRawLock(SessionsRoot, id, pid: int.MaxValue, startedAt: DateTimeOffset.UtcNow);
        var status = SessionLock.Inspect(SessionsRoot, id);
        Assert.True(status.Exists);
        Assert.True(status.Stale);
        Assert.False(status.Active);

        Assert.True(SessionLock.TryAcquire(id, SessionsRoot, out var handle));
        try
        {
            var holder = SessionLock.Inspect(SessionsRoot, id);
            Assert.True(holder.Active);
            Assert.Equal(Environment.ProcessId, holder.Holder!.Pid);
        }
        finally
        {
            handle!.Release();
        }
    }

    [Fact]
    public void Stale_ExpiredHeartbeat_IsTakenOver()
    {
        var id = "expired";
        WriteRawLock(SessionsRoot, id, pid: Environment.ProcessId, startedAt: DateTimeOffset.UtcNow - TimeSpan.FromMinutes(5));
        var status = SessionLock.Inspect(SessionsRoot, id);
        Assert.True(status.Stale);

        Assert.True(SessionLock.TryAcquire(id, SessionsRoot, out var handle, TimeSpan.FromSeconds(60)));
        try
        {
            var holder = SessionLock.Inspect(SessionsRoot, id);
            Assert.True(holder.Active);
            Assert.False(holder.Stale);
            Assert.True(DateTimeOffset.UtcNow - holder.Holder!.StartedAt < TimeSpan.FromMinutes(1));
        }
        finally
        {
            handle!.Release();
        }
    }

    [Fact]
    public void Stale_CorruptLockFile_IsTakenOver()
    {
        var id = "corrupt";
        var path = SessionLock.GetLockPath(SessionsRoot, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "not-json");

        var status = SessionLock.Inspect(SessionsRoot, id);
        Assert.True(status.Exists);
        Assert.True(status.Stale);
        Assert.False(status.Active);

        Assert.True(SessionLock.TryAcquire(id, SessionsRoot, out var handle));
        handle!.Release();
    }

    [Fact]
    public void Release_DoesNotDeleteForeignLock()
    {
        var id = "foreign";
        Assert.True(SessionLock.TryAcquire(id, SessionsRoot, out var handle));
        var path = SessionLock.GetLockPath(SessionsRoot, id);
        try
        {
            WriteRawLock(SessionsRoot, id, pid: int.MaxValue, startedAt: DateTimeOffset.UtcNow);
            handle!.Release();
            Assert.True(File.Exists(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void Refresh_UpdatesHeartbeat_WhenStillOwner()
    {
        var id = "heartbeat";
        Assert.True(SessionLock.TryAcquire(id, SessionsRoot, out var handle));
        try
        {
            var before = SessionLock.Inspect(SessionsRoot, id).Holder!.StartedAt;
            Thread.Sleep(5);
            handle!.Refresh();
            var after = SessionLock.Inspect(SessionsRoot, id).Holder!.StartedAt;
            Assert.True(after >= before);
            Assert.Equal(Environment.ProcessId, SessionLock.Inspect(SessionsRoot, id).Holder!.Pid);
        }
        finally
        {
            handle!.Release();
        }
    }

    [Fact]
    public async Task SessionLock_Refresh_IsAtomic_ConcurrentInspectNeverSeesEmptyFile()
    {
        var id = "atomic-refresh";
        Assert.True(SessionLock.TryAcquire(id, SessionsRoot, out var handle));
        try
        {
            var failures = new ConcurrentBag<string>();
            using var stop = new CancellationTokenSource();
            var reader = Task.Run(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    var status = SessionLock.Inspect(SessionsRoot, id);
                    if (!status.Exists)
                    {
                        failures.Add("lock file missing during refresh");
                    }
                    else if (status.Holder is null)
                    {
                        failures.Add($"lock file read as corrupt/empty: exists={status.Exists} stale={status.Stale}");
                    }
                    else if (!status.Active || status.Holder.Pid != Environment.ProcessId)
                    {
                        failures.Add($"lock not active for owner: active={status.Active} pid={status.Holder.Pid}");
                    }
                }
            });

            for (var i = 0; i < 300; i++)
            {
                handle!.Refresh();
                await Task.Yield();
            }

            stop.Cancel();
            await reader;
            Assert.Empty(failures);
        }
        finally
        {
            handle!.Release();
        }
    }

    [Fact]
    public async Task Runtime_OpenSameSessionTwice_ThrowsSessionBusy_ThenSucceedsAfterDispose()
    {
        var work = Path.Combine(_root, "work");
        var sessionRoot = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(sessionRoot);
        var services = BuildServices(work, sessionRoot);
        var manager = new SessionManager(services);
        try
        {
            var first = await SessionRuntime.OpenAsync(services, manager, work, null, [], CancellationToken.None);
            var id = first.SessionId;
            Assert.True(File.Exists(SessionLock.GetLockPath(sessionRoot, id)));

            var busy = await Assert.ThrowsAsync<SessionException>(() =>
                SessionRuntime.OpenAsync(services, manager, work, id, [], CancellationToken.None));
            Assert.Equal(SessionErrorKind.SessionBusy, busy.Kind);

            await first.DisposeAsync();
            Assert.False(File.Exists(SessionLock.GetLockPath(sessionRoot, id)));

            var second = await SessionRuntime.OpenAsync(services, manager, work, id, [], CancellationToken.None);
            await second.DisposeAsync();
            Assert.False(File.Exists(SessionLock.GetLockPath(sessionRoot, id)));
        }
        finally
        {
            services.Router.Dispose();
        }
    }

    [Fact]
    public async Task Runtime_Load_TakesOverStaleLock()
    {
        var work = Path.Combine(_root, "work");
        var sessionRoot = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(sessionRoot);
        using (var store = SessionStore.Create(sessionRoot, work, sessionId: "stale-load", model: "fake/model"))
        {
            store.AppendUserMessage("hello");
        }

        WriteRawLock(sessionRoot, "stale-load", pid: int.MaxValue, startedAt: DateTimeOffset.UtcNow);
        var services = BuildServices(work, sessionRoot);
        var manager = new SessionManager(services);
        try
        {
            var runtime = await SessionRuntime.OpenAsync(services, manager, work, "stale-load", [], CancellationToken.None);
            Assert.Equal("stale-load", runtime.SessionId);
            var holder = SessionLock.Inspect(sessionRoot, "stale-load");
            Assert.True(holder.Active);
            Assert.Equal(Environment.ProcessId, holder.Holder!.Pid);
            await runtime.DisposeAsync();
            Assert.False(SessionLock.IsLocked(sessionRoot, "stale-load"));
        }
        finally
        {
            services.Router.Dispose();
        }
    }

    private SessionServices BuildServices(string work, string sessionRoot)
    {
        var configPath = Path.Combine(_root, "config.jsonc");
        File.WriteAllText(configPath, """{ "mcp": { "servers": {} } }""");
        var agentDir = Path.Combine(_root, "omp-agent");
        Directory.CreateDirectory(agentDir);
        var loaded = ConfigLoader.Load(new ConfigLoadOptions(
            Cwd: work,
            OverlayPath: configPath,
            OmpAgentDir: agentDir,
            Env: new Dictionary<string, string>()));
        var registry = new ToolRegistry();
        return new SessionServices
        {
            Dialect = new OrcaAcpDialect(),
            Config = loaded.Config,
            Catalog = loaded.Catalog,
            Compat = OmpCompatReader.Load(agentDir),
            Trace = new TraceLogger(null),
            Router = new ModelRouter(),
            BuiltinTools = registry,
            ProcessRunner = new FakeProcessRunner(),
            ImageCodec = new FakeImageCodec(),
            FileStore = new FakeAtomicFileStore(),
            Permissions = loaded.Permissions,
            Shell = ShellResolver.Resolve(loaded.Config.Shell ?? new ShellConfig()),
            Skills = [],
            Commands = [],
            SessionRootOverride = sessionRoot,
        };
    }

    private sealed class FakeProcessRunner : IProcessRunner
    {
        public Task<ProcessRunResult> RunShellAsync(
            ShellPlan shell,
            string command,
            string? workingDirectory,
            CancellationToken ct,
            int? timeoutMs = null,
            Action<string>? onStdout = null,
            Action<string>? onStderr = null) =>
            Task.FromResult(new ProcessRunResult(0, string.Empty, string.Empty, false, false));

        public IChildProcess StartProcess(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            IReadOnlyDictionary<string, string>? environment = null) =>
            throw new NotSupportedException();
    }

    private sealed class FakeImageCodec : IImageCodec
    {
        public ResizedImage ResizeToFit(byte[] source, string sourceMime, int maxDimension, int maxBytes) =>
            new(sourceMime, source, 0, 0);

        public (int Width, int Height) GetDimensions(byte[] source, string sourceMime) => (0, 0);
    }

    private sealed class FakeAtomicFileStore : IAtomicFileStore
    {
        public void WriteAllText(string path, string content) => File.WriteAllText(path, content);

        public void WriteAllBytes(string path, ReadOnlySpan<byte> content) => File.WriteAllBytes(path, content.ToArray());

        public string? ReadAllTextOrNull(string path) => File.Exists(path) ? File.ReadAllText(path) : null;
    }
}
