using Wait.Cli.Context;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Context;

public sealed class CacheSuffixGuardTests
{
    private static ChatMessage Msg(string id, string text) =>
        new(id, ChatRole.User, [new TextPart(text)]);

    [Fact]
    public void AllowsAutoReduction_PureAppend_IsDisallowed()
    {
        var previous = CacheSuffixGuard.Fingerprint([Msg("u1", "hello")]);
        var current = CacheSuffixGuard.Fingerprint([Msg("u1", "hello"), Msg("a1", "reply")]);

        Assert.False(CacheSuffixGuard.AllowsAutoReduction(previous, current, contextChanged: false));
    }

    [Fact]
    public void AllowsAutoReduction_NoPreviousRequest_IsAllowed()
    {
        var current = CacheSuffixGuard.Fingerprint([Msg("u1", "hello")]);

        Assert.True(CacheSuffixGuard.AllowsAutoReduction(null, current, contextChanged: false));
    }

    [Fact]
    public void AllowsAutoReduction_ContextChanged_IsAllowed()
    {
        var previous = CacheSuffixGuard.Fingerprint([Msg("u1", "hello")]);
        var current = CacheSuffixGuard.Fingerprint([Msg("u1", "hello"), Msg("u2", "next")]);

        Assert.True(CacheSuffixGuard.AllowsAutoReduction(previous, current, contextChanged: true));
    }

    [Fact]
    public void AllowsAutoReduction_TailContentChanged_IsAllowed()
    {
        var previous = CacheSuffixGuard.Fingerprint([Msg("u1", "hello"), Msg("a1", "original")]);
        var current = CacheSuffixGuard.Fingerprint([Msg("u1", "hello"), Msg("a1", "rewritten")]);

        Assert.True(CacheSuffixGuard.AllowsAutoReduction(previous, current, contextChanged: false));
    }

    [Fact]
    public void AllowsAutoReduction_ViewShrunk_IsAllowed()
    {
        var previous = CacheSuffixGuard.Fingerprint([Msg("u1", "one"), Msg("u2", "two")]);
        var current = CacheSuffixGuard.Fingerprint([Msg("u1", "one")]);

        Assert.True(CacheSuffixGuard.AllowsAutoReduction(previous, current, contextChanged: false));
        Assert.Equal(1, CacheSuffixGuard.CommonPrefixLength(previous, current));
    }

    [Fact]
    public void Fingerprint_ChangesWhenMessageContentChanges()
    {
        var first = CacheSuffixGuard.Fingerprint([Msg("m1", "alpha")]);
        var same = CacheSuffixGuard.Fingerprint([Msg("m1", "alpha")]);
        var changed = CacheSuffixGuard.Fingerprint([Msg("m1", "beta")]);

        Assert.Equal(first[0], same[0]);
        Assert.NotEqual(first[0], changed[0]);
    }
}
