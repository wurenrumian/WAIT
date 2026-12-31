using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SessionContextStateTests
{
    [Fact]
    public void InvalidateAnchor_IncrementsEpochAndClearsAnchor()
    {
        var state = new SessionContextState();
        var anchor = new UsageAnchor(100, "m1", 1, 0, 50);
        state.UsageAnchor = anchor;
        Assert.Equal(0, state.ContextEpoch);
        Assert.Same(anchor, state.UsageAnchor);

        state.InvalidateAnchor();

        Assert.Equal(1, state.ContextEpoch);
        Assert.Null(state.UsageAnchor);
        state.InvalidateAnchor();
        Assert.Equal(2, state.ContextEpoch);
    }

    [Fact]
    public void ClearAnchor_DoesNotBumpEpoch_AndDropsRequestFingerprints()
    {
        var state = new SessionContextState
        {
            UsageAnchor = new UsageAnchor(10, "m", 1, 0, 5),
            LastRequestFingerprints = [new MessageFingerprint("m", 123)],
        };
        state.InvalidateAnchor();
        var epoch = state.ContextEpoch;
        state.UsageAnchor = new UsageAnchor(20, "m2", 2, epoch, 5);

        state.ClearAnchor();

        Assert.Equal(epoch, state.ContextEpoch);
        Assert.Null(state.UsageAnchor);
        Assert.Null(state.LastRequestFingerprints);
    }

    [Fact]
    public void ViewCache_RoundTripsOnlyForMatchingStoreVersionAndReductionCount()
    {
        var state = new SessionContextState();
        var view = new List<ChatMessage>
        {
            new("u1", ChatRole.User, [new TextPart("hello")]),
        };

        Assert.False(state.TryGetCachedView(3, 1, out _));
        state.SetCachedView(3, 1, view);

        Assert.True(state.TryGetCachedView(3, 1, out var cached));
        Assert.Same(view, cached);
        Assert.False(state.TryGetCachedView(4, 1, out _));
        Assert.False(state.TryGetCachedView(3, 2, out _));
    }

    [Fact]
    public void TryMarkUsageSent_DeduplicatesIdenticalSnapshotAndAcceptsChanges()
    {
        var state = new SessionContextState();

        Assert.True(state.TryMarkUsageSent(100, 200_000));
        Assert.False(state.TryMarkUsageSent(100, 200_000));
        Assert.True(state.TryMarkUsageSent(101, 200_000));
        Assert.True(state.TryMarkUsageSent(101, 400_000));
    }

    [Fact]
    public void RequestAndReductionMetadata_RoundTrip()
    {
        var now = DateTimeOffset.Parse("2026-01-01T00:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var state = new SessionContextState
        {
            LastModelRequestAt = now,
            LastReductionAt = now.AddSeconds(1),
            LastRequestEpoch = 7,
            LastAutoReductionSavedTokens = 9000,
            ModelOrSystemChanged = true,
        };

        Assert.Equal(now, state.LastModelRequestAt);
        Assert.Equal(now.AddSeconds(1), state.LastReductionAt);
        Assert.Equal(7, state.LastRequestEpoch);
        Assert.Equal(9000, state.LastAutoReductionSavedTokens);
        Assert.True(state.ModelOrSystemChanged);
    }
}
