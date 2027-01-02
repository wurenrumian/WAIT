using Wait.Cli.Context;
using Wait.Cli.Dialect;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SlashCommandRouterTests
{
    private sealed class FakeContext
    {
        public string ModelId { get; set; } = "fake/a";
        public bool AcceptModel { get; set; } = true;
        public string? AppliedModel { get; private set; }
        public string ContextReport { get; set; } = "CONTEXT-REPORT";
        public IReadOnlyList<ChatMessage> View { get; set; } = [];
        public IReadOnlyList<ReductionEntry> ExistingReductions { get; set; } = [];
        public ShakeMode? PlannedMode { get; set; }
        public long? PlannedProtectTokens { get; set; }
        public List<ReductionEntry> AppliedReductions { get; } = [];
        public List<string> Texts { get; } = [];
        public List<bool> UsageEstimates { get; } = [];
        public int ConfigOptionsSent { get; private set; }
        public string? CompactFocus { get; private set; }
        public string? CompactReply { get; set; }
        public int CompactCalls { get; private set; }
        public long SystemTokens { get; set; } = 10;

        public SlashCommandContext ToContext(OrcaAcpDialect dialect) => new()
        {
            SessionId = "s1",
            Dialect = dialect,
            CurrentModelId = () => ModelId,
            TryApplyModel = selector =>
            {
                if (!AcceptModel)
                {
                    return false;
                }

                AppliedModel = selector;
                ModelId = selector;
                return true;
            },
            BuildContextReport = () => ContextReport,
            BuildViewMessages = () => View,
            ExistingReductions = ExistingReductions,
            PlanShake = (view, reductions, mode, protect) =>
            {
                PlannedMode = mode;
                PlannedProtectTokens = protect;
                return [];
            },
            ApplyReductions = planned => AppliedReductions.AddRange(planned),
            SystemEstimateTokens = SystemTokens,
            SendUsageUpdateAsync = (useEstimate, _) =>
            {
                UsageEstimates.Add(useEstimate);
                return Task.CompletedTask;
            },
            SendConfigOptionsAsync = _ =>
            {
                ConfigOptionsSent++;
                return Task.CompletedTask;
            },
            SendTextAsync = (text, _) =>
            {
                Texts.Add(text);
                return Task.CompletedTask;
            },
            CompactAsync = (focus, _) =>
            {
                CompactCalls++;
                CompactFocus = focus;
                return Task.FromResult(CompactReply);
            },
        };
    }

    private static readonly OrcaAcpDialect Dialect = new();

    [Fact]
    public async Task ModelCommand_NoArg_ReportsCurrentModel()
    {
        var fake = new FakeContext();
        var handled = await SlashCommandRouter.TryHandleAsync("/model", fake.ToContext(Dialect), CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(["Current model: fake/a"], fake.Texts);
        Assert.Null(fake.AppliedModel);
    }

    [Fact]
    public async Task ModelCommand_WithArg_AppliesAndFormatsReply()
    {
        var fake = new FakeContext();
        var handled = await SlashCommandRouter.TryHandleAsync("/model fake/b", fake.ToContext(Dialect), CancellationToken.None);

        Assert.True(handled);
        Assert.Equal("fake/b", fake.AppliedModel);
        Assert.Equal([Dialect.FormatModelSetReply("fake/b")], fake.Texts);
        Assert.Equal(1, fake.ConfigOptionsSent);
        Assert.Equal([true], fake.UsageEstimates);
    }

    [Fact]
    public async Task ModelCommand_UnknownArg_FormatsUnknownModelReply()
    {
        var fake = new FakeContext { AcceptModel = false };
        var handled = await SlashCommandRouter.TryHandleAsync("/model nope", fake.ToContext(Dialect), CancellationToken.None);

        Assert.True(handled);
        Assert.Equal([Dialect.FormatUnknownModelReply("nope")], fake.Texts);
        Assert.Equal(0, fake.ConfigOptionsSent);
        Assert.Empty(fake.UsageEstimates);
    }

    [Fact]
    public async Task ContextCommand_SendsReport()
    {
        var fake = new FakeContext { ContextReport = "used 10" };
        var handled = await SlashCommandRouter.TryHandleAsync("/context", fake.ToContext(Dialect), CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(["used 10"], fake.Texts);
    }

    [Fact]
    public async Task ShakeCommand_InvalidMode_SendsUsageAndDoesNotPlan()
    {
        var fake = new FakeContext();
        var handled = await SlashCommandRouter.TryHandleAsync("/shake bogus", fake.ToContext(Dialect), CancellationToken.None);

        Assert.True(handled);
        Assert.Null(fake.PlannedMode);
        Assert.Contains("Unknown shake mode: bogus", Assert.Single(fake.Texts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ShakeCommand_4kMode_ProtectsRecentTokensAndReportsNothingToShake()
    {
        var fake = new FakeContext();
        var handled = await SlashCommandRouter.TryHandleAsync("/shake 4k", fake.ToContext(Dialect), CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(ShakeMode.All, fake.PlannedMode);
        Assert.Equal(4000, fake.PlannedProtectTokens);
        Assert.Equal(["Nothing to shake."], fake.Texts);
        Assert.Empty(fake.UsageEstimates);
    }

    [Fact]
    public async Task ShakeCommand_WithPlannedReductions_AppliesAndSendsUsageUpdate()
    {
        var reduction = new ReductionEntry(
            Id: "r1",
            Kind: "shake",
            TargetEventIds: ["m1"],
            ReplacementText: null,
            ReplacementRef: null,
            DropPartKinds: ["content"],
            TokensBefore: 100,
            TokensAfter: 5,
            CreatedAt: 0);
        var fake = new FakeContext();
        var context = new SlashCommandContext
        {
            SessionId = "s1",
            Dialect = Dialect,
            CurrentModelId = () => "fake/a",
            TryApplyModel = _ => true,
            BuildContextReport = () => string.Empty,
            BuildViewMessages = () => fake.View,
            ExistingReductions = fake.ExistingReductions,
            PlanShake = (_, _, mode, protect) =>
            {
                fake.PlannedMode = mode;
                fake.PlannedProtectTokens = protect;
                return [reduction];
            },
            ApplyReductions = planned => fake.AppliedReductions.AddRange(planned),
            SystemEstimateTokens = 10,
            SendUsageUpdateAsync = (useEstimate, _) =>
            {
                fake.UsageEstimates.Add(useEstimate);
                return Task.CompletedTask;
            },
            SendTextAsync = (text, _) =>
            {
                fake.Texts.Add(text);
                return Task.CompletedTask;
            },
            CompactAsync = (_, _) => Task.FromResult<string?>(null),
        };

        var handled = await SlashCommandRouter.TryHandleAsync("/shake elide", context, CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(ShakeMode.Elide, fake.PlannedMode);
        Assert.Equal([reduction], fake.AppliedReductions);
        Assert.Equal([true], fake.UsageEstimates);
        Assert.Contains("Shaken: saved", Assert.Single(fake.Texts), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompactCommand_PassesFocusAndSendsReply()
    {
        var fake = new FakeContext { CompactReply = "Compacted." };
        var handled = await SlashCommandRouter.TryHandleAsync("/compact keep decisions", fake.ToContext(Dialect), CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(1, fake.CompactCalls);
        Assert.Equal("keep decisions", fake.CompactFocus);
        Assert.Equal(["Compacted."], fake.Texts);
    }

    [Fact]
    public async Task CompactCommand_NoReply_SendsNothing()
    {
        var fake = new FakeContext { CompactReply = null };
        var handled = await SlashCommandRouter.TryHandleAsync("/compact", fake.ToContext(Dialect), CancellationToken.None);

        Assert.True(handled);
        Assert.Equal(1, fake.CompactCalls);
        Assert.Null(fake.CompactFocus);
        Assert.Empty(fake.Texts);
    }

    [Fact]
    public async Task NonSlashText_ReturnsFalseWithoutCallbacks()
    {
        var fake = new FakeContext();
        var handled = await SlashCommandRouter.TryHandleAsync("hello\n/context", fake.ToContext(Dialect), CancellationToken.None);

        Assert.False(handled);
        Assert.Empty(fake.Texts);
    }
}
