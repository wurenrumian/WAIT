using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Platform;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Runtime;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ToolProgressTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "w8-tool-progress-" + Guid.NewGuid().ToString("N")[..12]);

    public ToolProgressTests() => Directory.CreateDirectory(_tempRoot);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private sealed class ProgressHost : ISessionHostSink, IToolProgressHost
    {
        private readonly Lock _gate = new();
        private readonly List<ToolUpdate> _updates = [];
        private readonly List<TaskCompletionSource> _waiters = [];

        public List<ToolUpdate> Updates
        {
            get
            {
                lock (_gate)
                {
                    return [.. _updates];
                }
            }
        }

        public ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct) =>
            ValueTask.CompletedTask;

        public ValueTask SendToolUpdateAsync(string sessionId, ToolUpdate update, CancellationToken ct)
        {
            lock (_gate)
            {
                _updates.Add(update);
                foreach (var waiter in _waiters)
                {
                    waiter.TrySetResult();
                }

                _waiters.Clear();
            }

            return ValueTask.CompletedTask;
        }

        public Task<PermissionChoice> RequestPermissionAsync(ToolApprovalRequest request, CancellationToken ct) =>
            Task.FromResult(PermissionChoice.AllowOnce);

        public async Task WaitForAsync(Func<ToolUpdate, bool> predicate, int startIndex = 0)
        {
            while (true)
            {
                Task wait;
                lock (_gate)
                {
                    for (var i = startIndex; i < _updates.Count; i++)
                    {
                        if (predicate(_updates[i]))
                        {
                            return;
                        }
                    }

                    var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _waiters.Add(tcs);
                    wait = tcs.Task;
                }

                await wait.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private sealed class TestSession(string logsDirectory) : IToolExecutionSession
    {
        public string SessionId => "session-1";
        public string Cwd => Path.GetTempPath();
        public string LogsDirectory => logsDirectory;
        public List<ToolResult> Results { get; } = [];
        public bool ForceAsk(string action) => false;
        public void RecordToolStart(SessionToolCall toolCall, string? command, string? path)
        {
        }

        public Task RecordToolResultAsync(SessionToolCall toolCall, ToolResult result, CancellationToken ct)
        {
            Results.Add(result);
            return Task.CompletedTask;
        }

        public IReadOnlyList<string> GetWrittenToolResultCallIds(int entriesBefore) => [];
        public CompactRequestResult RequestCompact(CompactRequestArgs request) => new(true, "ok");
    }

    private sealed class FakeImageCodec : IImageCodec
    {
        public ResizedImage ResizeToFit(byte[] source, string sourceMime, int maxDimension, int maxBytes) =>
            new(sourceMime, source, 0, 0);

        public (int Width, int Height) GetDimensions(byte[] source, string sourceMime) => (0, 0);
    }

    private sealed class ProgressTool(
        string name,
        Func<ToolInvocation, CancellationToken, Task<ToolResult>> handler) : ITool
    {
        public string Name => name;
        public string Description => "progress test tool";
        public string ParametersJsonSchema => "{}";
        public string PermissionAction => ToolActions.Read;
        public string PermissionResource(JsonElement arguments, string cwd) => "ok";

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) => handler(invocation, ct);
    }

    [Fact]
    public async Task PipelineProgress_CoalescesThrottlesEmitsSilentRefreshAndStopsBeforeTerminal()
    {
        var clock = new ControllableTimeProvider(new DateTimeOffset(2027, 1, 2, 0, 0, 0, TimeSpan.Zero));
        var host = new ProgressHost();
        var logs = Path.Combine(_tempRoot, "logs");
        Directory.CreateDirectory(logs);
        var session = new TestSession(logs);
        var toolEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        IToolProgress? capturedProgress = null;

        var tool = new ProgressTool("slow", async (invocation, ct) =>
        {
            capturedProgress = invocation.Progress;
            Assert.NotNull(capturedProgress);
            capturedProgress.Report(new ToolProgressUpdate("running", 1, 10, "api_key=supersecret first line"));
            toolEntered.TrySetResult();
            await release.Task.WaitAsync(ct);
            capturedProgress.Report(new ToolProgressUpdate("running", 2, 20, "second line"));
            return new ToolResult("final output");
        });

        var registry = new ToolRegistry();
        registry.Register(tool);
        var config = new WaitConfig
        {
            ToolOutput = new ToolOutputConfig(),
            Images = new ImagesConfig(),
            Runtime = new RuntimeConfig
            {
                ToolProgress = new ToolProgressConfig { Preview = true, PreviewMaxBytes = 256 },
            },
        };
        var pipeline = new ToolExecutionPipeline(
            registry,
            new PermissionCoordinator(new PermissionEngine(PermissionEngine.BasePolicy)),
            new ToolOutputTruncator(config.ToolOutput!, new OverflowStore(logs)),
            new ImagePipeline(config.Images!, new FakeImageCodec()),
            host,
            session,
            new TraceLogger(null),
            clock,
            config.Runtime.ToolProgress);

        var call = new SessionToolCall { CallId = "call_1", Name = "slow", ArgumentsJson = "{}" };
        var execution = pipeline.ExecuteAsync(call, CancellationToken.None);
        await toolEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // First coalesced tick: stage, counters and redacted preview.
        await clock.WaitForArmedTimerAsync();
        clock.Advance(ToolProgressReporter.CoalesceInterval);
        await host.WaitForAsync(static update => update.Progress is not null);
        var first = host.Updates.Single(static update => update.Progress is not null);
        Assert.Equal("in_progress", first.Status);
        Assert.Equal("running", first.Progress!.Stage);
        Assert.Equal(1, first.Progress.Lines);
        Assert.Equal(10, first.Progress.Bytes);
        Assert.Contains("***", first.Progress.Preview);
        Assert.DoesNotContain("supersecret", first.Progress.Preview);
        Assert.Contains("running", first.Title);
        Assert.Contains("lines", first.Title);

        // No change within the silent window: no extra update.
        await clock.WaitForArmedTimerAsync();
        clock.Advance(TimeSpan.FromMilliseconds(250));
        await clock.WaitForArmedTimerAsync();
        Assert.Single(host.Updates, static update => update.Progress is not null);

        // After 5 s of silence: elapsed-only refresh with the same counters.
        clock.Advance(TimeSpan.FromSeconds(5));
        await host.WaitForAsync(static update => update.Progress is not null, startIndex: 1);
        var silent = host.Updates.Where(static update => update.Progress is not null).Last();
        Assert.Equal("running", silent.Progress!.Stage);
        Assert.Equal(1, silent.Progress.Lines);
        Assert.True(silent.Progress.ElapsedMs >= 5000);

        release.TrySetResult();
        await execution.WaitAsync(TimeSpan.FromSeconds(5));

        var updates = host.Updates;
        var terminal = updates.Last();
        Assert.NotNull(terminal.Result);
        Assert.Equal("completed", terminal.Status);
        Assert.Equal("final output", terminal.Result!.Output);
        Assert.Single(session.Results);

        // Reporter is stopped: later ticks or late reports must never emit after the terminal frame.
        var countAtFinish = updates.Count;
        capturedProgress!.Report(new ToolProgressUpdate("late", 99, 999));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(countAtFinish, host.Updates.Count);
    }

    [Fact]
    public async Task PipelineProgress_NoProgressAwareHost_DoesNotInjectConsumer()
    {
        var logs = Path.Combine(_tempRoot, "logs2");
        Directory.CreateDirectory(logs);
        IToolProgress? captured = new IgnoreProgress();
        var registry = new ToolRegistry();
        registry.Register(new ProgressTool("quiet", (invocation, _) =>
        {
            captured = invocation.Progress;
            return Task.FromResult(new ToolResult("ok"));
        }));
        var config = new WaitConfig { ToolOutput = new ToolOutputConfig(), Images = new ImagesConfig() };
        var host = new PlainHost();
        var pipeline = new ToolExecutionPipeline(
            registry,
            new PermissionCoordinator(new PermissionEngine(PermissionEngine.BasePolicy)),
            new ToolOutputTruncator(config.ToolOutput!, new OverflowStore(logs)),
            new ImagePipeline(config.Images!, new FakeImageCodec()),
            host,
            new TestSession(logs),
            new TraceLogger(null));

        await pipeline.ExecuteAsync(
            new SessionToolCall { CallId = "call_1", Name = "quiet", ArgumentsJson = "{}" },
            CancellationToken.None);

        Assert.Null(captured);
        Assert.Equal("completed", host.Updates.Last().Status);
    }

    [Fact]
    public async Task ShellTool_ReportsCountersAndOnlyCopiesPreviewWhenOptIn()
    {
        var config = new WaitConfig
        {
            Shell = new ShellConfig { Kind = "auto", TimeoutMs = 5000 },
            ToolOutput = new ToolOutputConfig(),
            Images = new ImagesConfig(),
        };
        var runner = new ScriptedProcessRunner();
        var tool = new ShellTool(config, runner);

        // No consumer: runner must not receive line callbacks.
        var withoutConsumer = await tool.ExecuteAsync(new ToolInvocation
        {
            CallId = "c1",
            Arguments = JsonDocument.Parse("""{"command":"echo hi"}""").RootElement.Clone(),
            SessionId = "s",
            Cwd = _tempRoot,
            LogsDirectory = _tempRoot,
        }, CancellationToken.None);
        Assert.False(withoutConsumer.IsError);
        Assert.False(runner.LastHadCallbacks);

        // With consumer: non-blocking reports carry cumulative lines/bytes; preview only if wanted.
        var capture = new CaptureProgress { WantPreview = true };
        await tool.ExecuteAsync(new ToolInvocation
        {
            CallId = "c2",
            Arguments = JsonDocument.Parse("""{"command":"echo hi"}""").RootElement.Clone(),
            SessionId = "s",
            Cwd = _tempRoot,
            LogsDirectory = _tempRoot,
            Progress = capture,
        }, CancellationToken.None);
        Assert.True(runner.LastHadCallbacks);
        Assert.Equal(3, capture.Reports.Count); // initial + stdout + stderr
        Assert.Equal(0, capture.Reports[0].Lines);
        Assert.Equal(1, capture.Reports[1].Lines);
        Assert.Equal(2, capture.Reports[2].Lines);
        Assert.Equal("out line", capture.Reports[1].PreviewLine);
        Assert.NotNull(capture.Reports[1].Bytes);

        var noPreview = new CaptureProgress { WantPreview = false };
        await tool.ExecuteAsync(new ToolInvocation
        {
            CallId = "c3",
            Arguments = JsonDocument.Parse("""{"command":"echo hi"}""").RootElement.Clone(),
            SessionId = "s",
            Cwd = _tempRoot,
            LogsDirectory = _tempRoot,
            Progress = noPreview,
        }, CancellationToken.None);
        Assert.All(noPreview.Reports, static report => Assert.Null(report.PreviewLine));
    }

    [Fact]
    public void Progress_AcpAndRuntimeProjections_CarryTitleStatusAndPreview()
    {
        var progress = new ToolProgressSnapshot("running", 1500, 3, 120, "tail line");
        var update = ToolUpdate.RunningProgress("call_1", progress, "shell: echo hi · running · 1.5s · 3 lines · 120B");

        var acp = AcpToolDisplay.Update(update, new TraceLogger(null));
        Assert.Equal("tool_call_update", acp.SessionUpdate);
        Assert.Equal("in_progress", acp.Status);
        Assert.Equal("shell: echo hi · running · 1.5s · 3 lines · 120B", acp.Title);
        var item = Assert.Single(acp.Content!);
        Assert.Equal("tail line", item.Content!.Text);

        var runtime = WaitRuntimeHost.ToRuntimeEvent("session-1", update);
        Assert.Equal("tool_call_update", runtime.Type);
        Assert.Equal("in_progress", runtime.Status);
        Assert.Equal("shell: echo hi · running · 1.5s · 3 lines · 120B", runtime.Title);
        Assert.Equal("running", runtime.Stage);
        Assert.Equal(1500, runtime.ElapsedMs);
        Assert.Equal(3, runtime.Lines);
        Assert.Equal(120, runtime.Bytes);
        Assert.Equal("tail line", runtime.Preview);
    }

    [Fact]
    public void ProgressRedactor_RemovesCommonCredentials()
    {
        var redacted = ToolProgressRedactor.Redact(
            "Authorization: Bearer abcdef token=secret123 api_key=xyz sk-1234567890abcdef");
        Assert.DoesNotContain("abcdef", redacted);
        Assert.DoesNotContain("secret123", redacted);
        Assert.DoesNotContain("xyz", redacted);
        Assert.DoesNotContain("sk-1234567890abcdef", redacted);
        Assert.Contains("***", redacted);
    }

    private sealed class PlainHost : ISessionHostSink
    {
        public List<ToolUpdate> Updates { get; } = [];
        public ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct) => ValueTask.CompletedTask;
        public ValueTask SendToolUpdateAsync(string sessionId, ToolUpdate update, CancellationToken ct)
        {
            Updates.Add(update);
            return ValueTask.CompletedTask;
        }

        public Task<PermissionChoice> RequestPermissionAsync(ToolApprovalRequest request, CancellationToken ct) =>
            Task.FromResult(PermissionChoice.AllowOnce);
    }

    private sealed class IgnoreProgress : IToolProgress
    {
        public bool WantPreview => false;
        public void Report(ToolProgressUpdate update)
        {
        }
    }

    private sealed class CaptureProgress : IToolProgress
    {
        public bool WantPreview { get; init; }
        public List<ToolProgressUpdate> Reports { get; } = [];
        public void Report(ToolProgressUpdate update) => Reports.Add(update);
    }

    private sealed class ScriptedProcessRunner : IProcessRunner
    {
        public bool LastHadCallbacks { get; private set; }

        public Task<ProcessRunResult> RunShellAsync(
            ShellPlan shell,
            string command,
            string? workingDirectory,
            CancellationToken ct,
            int? timeoutMs = null,
            Action<string>? onStdout = null,
            Action<string>? onStderr = null)
        {
            LastHadCallbacks = onStdout is not null || onStderr is not null;
            onStdout?.Invoke("out line");
            onStderr?.Invoke("err line");
            return Task.FromResult(new ProcessRunResult(0, "out line", "err line", false, false));
        }

        public IChildProcess StartProcess(
            string fileName,
            IReadOnlyList<string> arguments,
            string? workingDirectory = null,
            IReadOnlyDictionary<string, string>? environment = null) =>
            throw new NotSupportedException();
    }
}

/// <summary>TimeProvider with explicit timers fired only when <see cref="Advance"/> passes their due time.</summary>
internal sealed class ControllableTimeProvider : TimeProvider
{
    private readonly Lock _gate = new();
    private readonly List<FakeTimer> _timers = [];
    private readonly List<TaskCompletionSource> _armedWaiters = [];
    private DateTimeOffset _now;
    private int _armedCount;

    public ControllableTimeProvider(DateTimeOffset start) => _now = start;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_gate)
        {
            return _now;
        }
    }

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>Completes once at least one timer is armed (deterministic synchronization for tests).</summary>
    public Task WaitForArmedTimerAsync()
    {
        lock (_gate)
        {
            if (_armedCount > 0)
            {
                return Task.CompletedTask;
            }

            var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _armedWaiters.Add(waiter);
            return waiter.Task;
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        lock (_gate)
        {
            timer.Period = period;
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                timer.Armed = true;
                timer.DueAt = _now + dueTime;
                _armedCount++;
            }

            _timers.Add(timer);
            NotifyWaitersLocked();
        }

        return timer;
    }

    public void Advance(TimeSpan delta)
    {
        List<(TimerCallback Callback, object? State)> fired = [];
        lock (_gate)
        {
            _now += delta;
            foreach (var timer in _timers)
            {
                if (timer.Disposed || !timer.Armed || timer.DueAt > _now)
                {
                    continue;
                }

                fired.Add((timer.Callback, timer.State));
                if (timer.Period > TimeSpan.Zero && timer.Period != Timeout.InfiniteTimeSpan)
                {
                    timer.DueAt = _now + timer.Period;
                }
                else
                {
                    timer.Armed = false;
                    _armedCount--;
                }
            }

            NotifyWaitersLocked();
        }

        foreach (var (callback, state) in fired)
        {
            callback(state);
        }
    }

    internal bool ChangeTimer(FakeTimer timer, TimeSpan dueTime, TimeSpan period)
    {
        lock (_gate)
        {
            if (timer.Disposed)
            {
                return false;
            }

            var wasArmed = timer.Armed;
            timer.Period = period;
            timer.Armed = dueTime != Timeout.InfiniteTimeSpan;
            timer.DueAt = timer.Armed ? _now + dueTime : DateTimeOffset.MaxValue;
            if (timer.Armed && !wasArmed)
            {
                _armedCount++;
                if (!_timers.Contains(timer))
                {
                    _timers.Add(timer);
                }
            }
            else if (!timer.Armed && wasArmed)
            {
                _armedCount--;
            }

            NotifyWaitersLocked();
            return true;
        }
    }

    internal void DisposeTimer(FakeTimer timer)
    {
        lock (_gate)
        {
            if (timer.Disposed)
            {
                return;
            }

            timer.Disposed = true;
            if (timer.Armed)
            {
                timer.Armed = false;
                _armedCount--;
            }

            _timers.Remove(timer);
        }
    }

    private void NotifyWaitersLocked()
    {
        if (_armedCount <= 0 || _armedWaiters.Count == 0)
        {
            return;
        }

        foreach (var waiter in _armedWaiters)
        {
            waiter.TrySetResult();
        }

        _armedWaiters.Clear();
    }

    internal sealed class FakeTimer(ControllableTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;
        public object? State { get; } = state;
        public DateTimeOffset DueAt { get; set; }
        public TimeSpan Period { get; set; }
        public bool Armed { get; set; }
        public bool Disposed { get; set; }

        public bool Change(TimeSpan dueTime, TimeSpan period) => owner.ChangeTimer(this, dueTime, period);

        public void Dispose() => owner.DisposeTimer(this);

        public ValueTask DisposeAsync()
        {
            owner.DisposeTimer(this);
            return ValueTask.CompletedTask;
        }
    }
}
