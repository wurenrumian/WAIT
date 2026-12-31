using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Config;

public sealed class PermissionEngineTests
{
    [Fact]
    public void LastMatchWins_MoreSpecificLaterRuleOverridesBroadEarlierRule()
    {
        var engine = new PermissionEngine([
            new PermissionRule("shell", "*", PermissionEffect.Allow),
            new PermissionRule("shell", "rm -rf*", PermissionEffect.Deny),
            new PermissionRule("shell", "git push *", PermissionEffect.Ask),
        ]);

        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "rm -rf /tmp/foo"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "git push origin"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "dotnet test"));
    }

    [Fact]
    public void FromLayers_LowToHigh_LaterLayerWins()
    {
        var userRules = new[]
        {
            new PermissionRule("shell", "*", PermissionEffect.Ask),
            new PermissionRule("shell", "rm -rf*", PermissionEffect.Deny),
        };
        var projectRules = new[]
        {
            new PermissionRule("shell", "dotnet test *", PermissionEffect.Allow),
        };

        var engine = PermissionEngine.FromLayers(userRules, projectRules);

        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "dotnet test --no-build"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "rm -rf /tmp/foo"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "git push"));
    }

    [Fact]
    public void LocalOverflowLogs_AllowValidAndDenyTraversal()
    {
        var denyAll = new PermissionEngine([
            new PermissionRule("read", "*", PermissionEffect.Deny),
        ]);

        Assert.Equal(PermissionEffect.Allow, denyAll.Evaluate("read", "local://0.log"));
        Assert.Equal(PermissionEffect.Allow, denyAll.Evaluate("read", "local://128.log"));
        Assert.Equal(PermissionEffect.Deny, denyAll.Evaluate("read", "local://../secret.log"));
        Assert.Equal(PermissionEffect.Deny, denyAll.Evaluate("read", "local://sub/1.log"));
        Assert.Equal(PermissionEffect.Deny, denyAll.Evaluate("read", "local://abc.log"));
        // Non-read actions must not receive the local:// exemption.
        Assert.Equal(PermissionEffect.Ask, denyAll.Evaluate("edit", "local://1.log"));
    }

    [Fact]
    public void WildcardMatcher_SingleStarCrossesSlash_WholeValue()
    {
        Assert.True(PermissionEngine.WildcardMatch("src/*.cs", "src/Protocol/AcpMessages.cs"));
        Assert.True(PermissionEngine.WildcardMatch("*", "/any/path/at/all"));
        Assert.True(PermissionEngine.WildcardMatch("a?c", "abc"));
        Assert.False(PermissionEngine.WildcardMatch("a?c", "ac"));
        Assert.True(PermissionEngine.WildcardMatch("a?c", "a/c"));
        Assert.False(PermissionEngine.WildcardMatch("foo", "foobar"));
        Assert.True(PermissionEngine.WildcardMatch("foo*", "foobar"));
        Assert.True(PermissionEngine.WildcardMatch("*bar", "foobar"));
    }

    [Fact]
    public void PathRules_NormalizeBackslashes_AndMatchAcrossSlashes()
    {
        var engine = new PermissionEngine([
            new PermissionRule("edit", "*", PermissionEffect.Allow),
            new PermissionRule("edit", "src/*.cs", PermissionEffect.Deny),
        ]);

        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("edit", @"src\Program.cs"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("edit", @"src\Protocol\AcpMessages.cs"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("edit", @"docs\architecture.md"));
    }

    [Fact]
    public void ShellTrailingStarSpace_AlsoMatchesBareCommand()
    {
        var engine = new PermissionEngine([
            new PermissionRule("shell", "*", PermissionEffect.Allow),
            new PermissionRule("shell", "git status *", PermissionEffect.Ask),
        ]);

        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "git status"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "git status --short"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "git log"));
    }

    [Fact]
    public void NoMatchingRule_DefaultsToAsk()
    {
        var engine = new PermissionEngine([
            new PermissionRule("read", "docs/*", PermissionEffect.Allow),
        ]);

        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("read", "src/a.cs"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "ls"));
    }

    [Fact]
    public void WindowsCaseInsensitive_OtherPlatformsSensitive()
    {
        var engine = new PermissionEngine([
            new PermissionRule("read", "*", PermissionEffect.Allow),
            new PermissionRule("read", "*.ENV", PermissionEffect.Deny),
        ]);

        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("read", "C:/app/secret.env"));
            Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "C:/app/readme.md"));
        }
        else
        {
            Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "/app/secret.env"));
            Assert.Equal(PermissionEffect.Deny, engine.Evaluate("read", "/app/SECRET.ENV"));
        }
    }

    [Fact]
    public void GlobMatch_StillSupportsDoubleStarPaths()
    {
        Assert.True(PermissionEngine.GlobMatch("src/**/*.cs", "src/Program.cs"));
        Assert.True(PermissionEngine.GlobMatch("src/**/*.cs", "src/Protocol/AcpMessages.cs"));
        Assert.False(PermissionEngine.GlobMatch("src/**/*.cs", "docs/architecture.md"));
    }
}
