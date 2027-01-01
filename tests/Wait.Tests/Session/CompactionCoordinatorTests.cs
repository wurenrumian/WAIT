using System.Runtime.CompilerServices;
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
        public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelRequest request, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class ScriptedModelClient(string reply) : IModelClient
    {
        public List<ModelRequest> Requests { get; } = [];

        public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(
            ModelRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            Requests.Add(request);
            yield return new TextDeltaEvent(reply);
            yield return new UsageEvent(10, 5);
            await Task.CompletedTask;
        }
    }

    private static CompactionConfig CompactableConfig() => new()
    {
        Auto = false,
        PreSummary = false,
        KeepRecentTokens = 1,
        ReservePercent = 10,
        ReserveMinTokens = 10,
        MaxTokens = 100_000,
    };

    private CompactionCoordinator Build(
        CompactionConfig? config = null,
        bool hasModel = true,
        Func<long>? estimateContext = null,
        IModelClient? router = null)
    {
        var compactionConfig = config ?? new CompactionConfig { PreSummary = false };
        var overflow = new OverflowStore(_store.LogsDirectory);
        var state = new SessionContextState();
        return new CompactionCoordinator(new CompactionDependencies
        {
            Config = compactionConfig,
            Dialect = new OrcaAcpDialect(),
            Catalog = _catalog,
            Router = router ?? new EmptyModelClient(),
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
    public async Task MaybeRunIdleCompactionAsync_WhenIdleDisabledByConfig_ReturnsFalse()
    {
        await using var coordinator = Build(
            new CompactionConfig { PreSummary = false, Idle = new CompactionIdleConfig { AfterSeconds = 0 } },
            estimateContext: () => 500_000);

        Assert.False(await coordinator.MaybeRunIdleCompactionAsync(ignoreActiveTurn: false, CancellationToken.None));
        Assert.Empty(_usageUpdates);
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

    [Fact]
    public async Task CompactAsync_AgentTrigger_AppliesGuidanceAndPersistsNotes()
    {
        _store.AppendUserMessage("first prompt");
        _store.AppendAssistantMessage("first answer");
        _store.AppendUserMessage("second prompt");
        _store.AppendAssistantMessage("final answer");
        _store.AppendUserMessage("third prompt");
        var router = new ScriptedModelClient("AGENT-SUMMARY");
        await using var coordinator = Build(config: CompactableConfig(), router: router);

        var outcome = await coordinator.CompactAsync(
            CompactionTrigger.Agent,
            new CompactionOptions("parser work", ["fact A", "fact B"], "add tests", "NEXT: run dotnet test"),
            CancellationToken.None);

        Assert.True(outcome.Applied);
        Assert.Null(outcome.Reply);
        var request = Assert.Single(router.Requests);
        Assert.Contains("Focus especially on: parser work.", request.SystemPrompt);
        Assert.Contains("Facts that must be preserved verbatim in the summary:\n- fact A\n- fact B", request.SystemPrompt);
        Assert.Contains("The assistant will next work on: add tests.", request.SystemPrompt);

        var compaction = Assert.Single(_store.Entries, e => e.Type == SessionEventTypes.Compaction);
        Assert.Equal("agent", compaction.Method);
        Assert.Equal("AGENT-SUMMARY", compaction.Summary);
        Assert.Equal("NEXT: run dotnet test", compaction.Notes);
        Assert.Contains(
            "## Notes for next steps\nNEXT: run dotnet test",
            Assert.Single(_store.BuildRawMessages()[0].Parts).ToString());

        var usage = Assert.Single(_store.Entries, e => e.Type == SessionEventTypes.ModelUsage);
        Assert.Equal("compaction:agent", usage.Purpose);
        Assert.Contains(_host.Updates, u => u.SessionUpdate == "compaction_update" && u.Status == "completed");
        Assert.NotEmpty(_usageUpdates);
    }

    [Fact]
    public async Task CompactAsync_AgentTrigger_CarriesPreviousNotesIntoNextSummaryPrompt()
    {
        _store.AppendUserMessage("u1");
        _store.AppendAssistantMessage("a1");
        _store.AppendUserMessage("u2");
        _store.AppendAssistantMessage("a2");
        _store.AppendUserMessage("u3");
        var first = new ScriptedModelClient("FIRST-SUMMARY");
        await using (var coordinator = Build(config: CompactableConfig(), router: first))
        {
            var outcome = await coordinator.CompactAsync(
                CompactionTrigger.Agent,
                new CompactionOptions(Notes: "NEXT: keep this"),
                CancellationToken.None);
            Assert.True(outcome.Applied);
        }

        _store.AppendAssistantMessage("a3");
        _store.AppendUserMessage("u4");
        var second = new ScriptedModelClient("SECOND-SUMMARY");
        await using (var coordinator = Build(config: CompactableConfig(), router: second))
        {
            var outcome = await coordinator.CompactAsync(
                CompactionTrigger.Agent,
                new CompactionOptions(Focus: "later work"),
                CancellationToken.None);
            Assert.True(outcome.Applied);
        }

        var request = Assert.Single(second.Requests);
        Assert.Contains("<previous-summary>\nFIRST-SUMMARY\n</previous-summary>", request.SystemPrompt);
        Assert.Contains("<previous-notes>\nNEXT: keep this\n</previous-notes>", request.SystemPrompt);
        var compaction = Assert.Single(_store.Entries, e => e.Type == SessionEventTypes.Compaction);
        Assert.Equal("SECOND-SUMMARY", compaction.Summary);
        Assert.Null(compaction.Notes);
    }

    [Fact]
    public async Task CompactAsync_AgentTrigger_WithNothingToCompact_IsSilentNoOp()
    {
        var router = new ScriptedModelClient("UNUSED");
        await using var coordinator = Build(config: CompactableConfig(), router: router);

        var outcome = await coordinator.CompactAsync(
            CompactionTrigger.Agent,
            new CompactionOptions(Focus: "x"),
            CancellationToken.None);

        Assert.False(outcome.Applied);
        Assert.Null(outcome.Reply);
        Assert.Null(outcome.Error);
        Assert.Empty(router.Requests);
        Assert.Empty(_host.Updates);
        Assert.Empty(_store.Entries);
    }
}
