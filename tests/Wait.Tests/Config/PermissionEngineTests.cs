using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Config;

public sealed class PermissionEngineTests
{
    [Fact]
    public void HighPriorityLayerPreemptsUserCatchAll()
    {
        var projectRules = new[]
        {
            new PermissionRule("shell", "dotnet test*", PermissionEffect.Allow),
        };
        var userRules = new[]
        {
            new PermissionRule("shell", "rm -rf*", PermissionEffect.Deny),
            new PermissionRule("shell", "**", PermissionEffect.Ask),
        };

        var engine = PermissionEngine.FromLayers(projectRules, userRules);

        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "dotnet test --no-build"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "rm -rf /tmp/foo"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "git push"));
    }

    [Fact]
    public void LocalOverflowLogs_AllowValidAndDenyTraversal()
    {
        var denyAll = new PermissionEngine([
            new PermissionRule("read", "**", PermissionEffect.Deny),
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
    public void GlobMatch_SupportsDoubleStarAndWindowsPaths()
    {
        var engine = new PermissionEngine([
            new PermissionRule("edit", "src/**/*.cs", PermissionEffect.Allow),
            new PermissionRule("edit", "**", PermissionEffect.Ask),
        ]);

        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("edit", @"src\Program.cs"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("edit", @"src\Protocol\AcpMessages.cs"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("edit", @"docs\architecture.md"));
    }
}
