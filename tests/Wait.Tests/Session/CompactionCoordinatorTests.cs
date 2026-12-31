using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Dialect;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Session;

public sealed class CompactionCoordinatorTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly SessionStore _store;
    private readonly ResolvedModel _model;
    private readonly ModelCatalog _catalog;
    private readonly TestHost _host = new();
    private readonly List<bool> _usageUpdates = [];
    private int _activityMarks;

    public CompactionCoordinatorTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "w8-compact-coord-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(_tempRoot, "work");
        Directory.CreateDirectory(work);
        _store = SessionStore.Create(Path.Combine(_tempRoot, "sessions"), work, sessionId: "coord-test", model: "fake/test");
        _model = new ResolvedModel("fake/test", "fake", "openai-completions", "Fake", 200_000, 4096, false, false, []);
        _catalog = new ModelCatalog
        {
            Models = [_model],
            Providers = new Dictionary<string, ResolvedProvider>(StringComparer.OrdinalIgnoreCase)
            {
                ["fake"] = new ResolvedProvider("fake", "openai-completions", "http://127.0.0.1:1/v1", "none", null, null, null, null),
            },
            DefaultModelId = _model.Id,
        };
    }

    public void Dispose()
    {
        _store.Dispose();
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort clean-up.
        }
    }

    private sealed class TestHost : ISessionHostSink
    {
        public List<Wait.Cli.Protocol.AcpSessionUpdate> Updates { get; } = [];

        public ValueTask SendUpdateAsync(string sessionId, Wait.Cli.Protocol.AcpSessionUpdate update, CancellationToken ct)
        {
            Updates.Add(update);
            return ValueTask.CompletedTask;
        }

        public ValueTask SendToolUpdateAsync(string sessionId, Wait.Cli.Protocol.AcpToolCallUpdate update, CancellationToken ct) =>
            ValueTask.CompletedTask;

        public Task<Wait.Cli.Protocol.RequestPermissionResponse> RequestPermissionAsync(
            Wait.Cli.Protocol.RequestPermissionParams request,
            CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private sealed class EmptyModelClient : IModelClient
    {
        public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelRequest request, CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private CompactionCoordinator Build(
        CompactionConfig? config = null,
        bool hasModel = true,
        Func<long>? estimateContext = null)
    {
        var compactionConfig = config ?? new CompactionConfig { PreSummary = false };
        var overflow = new OverflowStore(_store.LogsDirectory);
        var state = new SessionContextState();
        return new CompactionCoordinator(new CompactionDependencies
        {
            Config = compactionConfig,
            Dialect = new OrcaAcpDialect(),
            Catalog = _catalog,
            Router = new EmptyModelClient(),
            Trace = new TraceLogger(null),
            Time = TimeProvider.System,
            Store = _store,
            Host = _host,
            State = state,
            SessionId = _store.SessionId,
            CurrentModel = () => hasModel ? _model : null,
            CurrentEffort = () => null,
            SystemEstimateTokens = () => 10,
            ToolsEstimateTokens = () => 0,
            BuildViewMessages = () => _store.BuildRawMessages(),
            EstimateContextTokens = estimateContext ?? (() => 0),
            SendUsageUpdateAsync = (useEstimate, ct) =>
            {
                _usageUpdates.Add(useEstimate);
                return Task.CompletedTask;
            },
            MarkActivity = () => _activityMarks++,
            IsTurnActive = () => false,
            IsDisposed = () => false,
            Planner = new ReductionPlanner(new WaitConfig { Images = new ImagesConfig() }, overflow),
            Gate = new CacheAwareGate(),
        });
    }

    [Fact]
    public async Task CompactAsync_WhenNoModelSelected_ThrowsDialectNoModelError()
    {
        await using var coordinator = Build(hasModel: false);

        var ex = await Assert.ThrowsAsync<Wait.Cli.Transport.JsonRpcException>(() =>
            coordinator.CompactAsync(CompactionTrigger.Auto, CancellationToken.None));

        Assert.Equal(-32603, ex.Code);
        Assert.Equal("No model selected.", ex.Message);
    }

    [Fact]
    public async Task CompactAsync_ManualWithNothingToCompact_ReturnsSkippedReply()
    {
        await using var coordinator = Build();

        var outcome = await coordinator.CompactAsync(CompactionTrigger.Manual, CancellationToken.None);

        Assert.False(outcome.Applied);
        Assert.Equal("Nothing to compact (nothing old enough outside keepRecentTokens).", outcome.Reply);
        Assert.Null(outcome.Error);
        Assert.Empty(_store.Entries);
        Assert.Empty(_host.Updates);
    }

    [Fact]
    public async Task CompactAsync_AutoWithNothingToCompact_IsSilentNoOp()
    {
        await using var coordinator = Build();

        var outcome = await coordinator.CompactAsync(CompactionTrigger.Auto, CancellationToken.None);

        Assert.False(outcome.Applied);
        Assert.Null(outcome.Reply);
        Assert.Null(outcome.Error);
        Assert.Empty(_host.Updates);
    }

    [Fact]
    public async Task MaybeRunIdleCompactionAsync_WhenAutoDisabled_ReturnsFalse()
    {
        await using var coordinator = Build(new CompactionConfig { Auto = false, PreSummary = false });

        Assert.False(await coordinator.MaybeRunIdleCompactionAsync(ignoreActiveTurn: false, CancellationToken.None));
        Assert.Empty(_usageUpdates);
        Assert.Equal(0, _activityMarks);
    }

    [Fact]
    public async Task MaybeRunIdleCompactionAsync_BeforeModelRequest_ReturnsFalse()
    {
        await using var coordinator = Build(estimateContext: () => 500_000);

        Assert.False(await coordinator.MaybeRunIdleCompactionAsync(ignoreActiveTurn: false, CancellationToken.None));
        Assert.Empty(_usageUpdates);
    }

    [Fact]
    public async Task MaybeAutoReduceAsync_WhenCacheHot_ReturnsFingerprintsWithoutWritingReductions()
    {
        _store.AppendUserMessage("hello");
        _store.AppendAssistantMessage("world");
        await using var coordinator = Build();
        var state = new SessionContextState();
        var view = _store.BuildRawMessages();
        var fingerprints = Wait.Cli.Context.CacheSuffixGuard.Fingerprint(view);
        state.LastRequestFingerprints = fingerprints;
        state.LastRequestEpoch = state.ContextEpoch;
        state.ModelOrSystemChanged = false;

        var result = await coordinator.MaybeAutoReduceAsync(state, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(fingerprints, result);
        Assert.Empty(_store.Reductions);
        Assert.Empty(_usageUpdates);
    }

    [Fact]
    public async Task SchedulePreSummaryIfEligible_WhenPreSummaryDisabled_StartsNothing()
    {
        await using var coordinator = Build(new CompactionConfig { PreSummary = false });
        var state = new SessionContextState();

        coordinator.SchedulePreSummaryIfEligible(state);
        coordinator.CancelPreSummary(clearCache: true);

        Assert.Empty(_host.Updates);
        Assert.Equal(0, _activityMarks);
    }
}
