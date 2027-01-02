using Wait.Cli.Context;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Context;

public sealed class ContextTokenEstimatorTests
{
    private static ChatMessage User(string id, string text) =>
        new(id, ChatRole.User, [new TextPart(text)]);

    private static ChatMessage Assistant(string id, string text) =>
        new(id, ChatRole.Assistant, [new TextPart(text)]);

    [Fact]
    public void Estimate_WithAnchorAndPureAppend_EqualsAnchorPlusDelta()
    {
        var u1 = User("u1", "first question");
        var a1 = Assistant("a1", "first answer");
        var u2 = User("u2", "follow up");
        var anchor = new UsageAnchor(1000, "u1", 1, ContextEpoch: 0, SystemAndToolsTokens: 500);
        var view = new List<ChatMessage> { u1, a1, u2 };

        var estimate = ContextTokenEstimator.Estimate(view, "system prompt", toolsTokens: 400, anchor, currentEpoch: 0);

        var expected = 1000
            + TokenEstimator.EstimateMessage(a1)
            + TokenEstimator.EstimateMessage(u2)
            + (TokenEstimator.Estimate("system prompt") + 400 - 500);
        Assert.Equal(expected, estimate);
    }

    [Fact]
    public void Estimate_AnchorWithNoAppendedMessages_UsesAnchor()
    {
        var u1 = User("u1", "hello");
        var anchor = new UsageAnchor(1234, "u1", 1, 0, 0);

        var estimate = ContextTokenEstimator.Estimate([u1], null, 0, anchor, 0);

        Assert.Equal(1234, estimate);
    }

    [Fact]
    public void Estimate_NoAnchor_FallsBackToHeuristicIncludingTools()
    {
        var view = new List<ChatMessage> { User("u1", new string('a', 400)) };
        const string system = "system text";

        var estimate = ContextTokenEstimator.Estimate(view, system, toolsTokens: 250, anchor: null, currentEpoch: 0);

        Assert.Equal(TokenEstimator.EstimateMessages(view, system) + 250, estimate);
    }

    [Fact]
    public void Estimate_AnchorWithZeroPromptTokens_FallsBack()
    {
        var view = new List<ChatMessage> { User("u1", "hello") };
        var anchor = new UsageAnchor(0, "u1", 1, 0, 0);

        var estimate = ContextTokenEstimator.Estimate(view, null, 0, anchor, 0);

        Assert.Equal(TokenEstimator.EstimateMessages(view, null), estimate);
    }

    [Fact]
    public void Estimate_EpochChanged_FallsBackAfterCompactionOrReduction()
    {
        var oldView = new List<ChatMessage>
        {
            User("u1", new string('a', 40_000)),
        };
        var oldAnchor = new UsageAnchor(12_000, "u1", 1, ContextEpoch: 0, SystemAndToolsTokens: 0);
        var oldEstimate = ContextTokenEstimator.Estimate(oldView, null, 0, oldAnchor, 0);
        Assert.Equal(12_000, oldEstimate);

        // Compaction/reduction rewrote the view and bumped the epoch: use the smaller heuristic.
        var compactedView = new List<ChatMessage>
        {
            User("summary", "short summary"),
        };
        var fallback = ContextTokenEstimator.Estimate(compactedView, null, 0, oldAnchor, currentEpoch: 1);

        Assert.Equal(TokenEstimator.EstimateMessages(compactedView, null), fallback);
        Assert.True(fallback < oldEstimate);
    }

    [Fact]
    public void Estimate_AnchorMessageNotAtExpectedPosition_FallsBack()
    {
        var view = new List<ChatMessage> { User("other", "x"), User("u1", "y") };
        var anchor = new UsageAnchor(500, "u1", 1, 0, 0);

        var estimate = ContextTokenEstimator.Estimate(view, null, 0, anchor, 0);

        Assert.Equal(TokenEstimator.EstimateMessages(view, null), estimate);
    }

    [Fact]
    public void Estimate_ViewShorterThanAnchor_FallsBack()
    {
        var view = new List<ChatMessage> { User("u1", "x") };
        var anchor = new UsageAnchor(500, "u1", 3, 0, 0);

        var estimate = ContextTokenEstimator.Estimate(view, null, 0, anchor, 0);

        Assert.Equal(TokenEstimator.EstimateMessages(view, null), estimate);
    }

    [Fact]
    public void SessionUsage_From_UsesNormalizedInputAndAddsOutputOnly()
    {
        var includedCache = Wait.Cli.Session.SessionUsage.From(new UsageEvent(10, 5, CacheReadTokens: 3));
        Assert.Equal(10, includedCache.Input);
        Assert.Equal(15, includedCache.TotalTokens);
        Assert.Equal(3, includedCache.CacheRead);

        var separateCache = Wait.Cli.Session.SessionUsage.From(new UsageEvent(12, 5, CacheReadTokens: 3, CacheWriteTokens: 2));
        Assert.Equal(12, separateCache.Input);
        Assert.Equal(17, separateCache.TotalTokens);
    }

    [Fact]
    public void TryCreateAnchor_UsesNormalizedInputOnly_AndSkipsZeroInput()
    {
        var anchor = ContextTokenEstimator.TryCreateAnchor(120, "m1", 2, 4, 50);

        Assert.NotNull(anchor);
        Assert.Equal(120, anchor!.PromptTokens);
        Assert.Equal("m1", anchor.LastMessageId);
        Assert.Equal(2, anchor.ViewCount);
        Assert.Equal(4, anchor.ContextEpoch);
        Assert.Equal(50, anchor.SystemAndToolsTokens);
        Assert.Null(ContextTokenEstimator.TryCreateAnchor(0, "m1", 2, 0, 0));
    }
}
