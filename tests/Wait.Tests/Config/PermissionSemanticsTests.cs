using Wait.Cli.Config;
using Xunit;

namespace Wait.Tests.Config;

public sealed class PermissionSemanticsTests
{
    [Fact]
    public void BasePolicy_AllowsByDefault_AsksForEnvFiles_AllowsEnvExample()
    {
        var engine = new PermissionEngine(PermissionEngine.BasePolicy);

        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "README.md"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("edit", "README.md"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "dotnet test"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("github_get_issue", "*"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("external_directory", "/tmp/outside/file.txt"));

        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("read", ".env"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("read", "/app/.env"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("read", "/app/.env.local"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "/app/.env.example"));
    }

    [Fact]
    public void BasePolicy_CanBeOverriddenByUserRules()
    {
        var rules = new List<PermissionRule>(PermissionEngine.BasePolicy)
        {
            new("read", "*.env", PermissionEffect.Allow),
            new("shell", "*", PermissionEffect.Deny),
        };
        var engine = new PermissionEngine(rules);

        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", "/app/.env"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "ls"));
    }

    [Fact]
    public void EvaluateMany_DenyWinsOverAskAndAllow()
    {
        var engine = new PermissionEngine([
            new PermissionRule("read", "*", PermissionEffect.Allow),
            new PermissionRule("read", "*.env", PermissionEffect.Ask),
            new PermissionRule("read", "secret/*", PermissionEffect.Deny),
        ]);

        Assert.Equal(PermissionEffect.Deny, engine.EvaluateMany("read", ["a.txt", "secret/key", ".env"]));
        Assert.Equal(PermissionEffect.Ask, engine.EvaluateMany("read", ["a.txt", ".env"]));
        Assert.Equal(PermissionEffect.Allow, engine.EvaluateMany("read", ["a.txt", "b.txt"]));
        Assert.Equal(PermissionEffect.Allow, engine.EvaluateMany("read", []));
    }

    [Fact]
    public void LayerOrder_UserThenProjectThenAgent_LastMatchWins()
    {
        var user = new List<PermissionRule>(PermissionEngine.BasePolicy)
        {
            new("shell", "*", PermissionEffect.Ask),
        };
        var project = new List<PermissionRule>
        {
            new("shell", "dotnet test *", PermissionEffect.Allow),
        };
        var agent = new List<PermissionRule>
        {
            new("shell", "dotnet test *", PermissionEffect.Deny),
            new("shell", "git status *", PermissionEffect.Allow),
        };

        var engine = PermissionEngine.FromLayers(user, project, agent);

        // Agent's later deny overrides project's allow.
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "dotnet test --no-build"));
        // Agent allow overrides user ask.
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "git status"));
        // User ask applies when nothing later matches.
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "rm -rf /"));
    }

    [Fact]
    public void HomeExpansion_AppliesToReadEditAndExternalDirectoryOnly()
    {
        var home = OperatingSystem.IsWindows() ? @"C:\Users\tester" : "/home/tester";
        var expectedHome = OperatingSystem.IsWindows() ? "C:/Users/tester" : "/home/tester";
        var rules = new List<PermissionRule>(PermissionEngine.BasePolicy)
        {
            new("read", "~/secrets/*", PermissionEffect.Deny),
            new("edit", "$HOME/private/*", PermissionEffect.Deny),
            new("external_directory", "~/outside/*", PermissionEffect.Deny),
            new("shell", "~/secrets/*", PermissionEffect.Deny),
        };
        var engine = new PermissionEngine(rules, home);

        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("read", expectedHome + "/secrets/key.txt"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("read", expectedHome + "/docs/a.txt"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("edit", expectedHome + "/private/x.cs"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("external_directory", expectedHome + "/outside/x.txt"));
        // shell rules are not home-expanded: literal '~' matches, the expanded absolute path does not.
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "~/secrets/run"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", expectedHome + "/secrets/run"));

        Assert.Equal(expectedHome + "/a", PermissionEngine.ExpandHome("read", "~/a", home));
        Assert.Equal(expectedHome + "/a", PermissionEngine.ExpandHome("edit", "$HOME/a", home));
        Assert.Equal("~/a", PermissionEngine.ExpandHome("shell", "~/a", home));
    }

    [Fact]
    public void CheckExternalDirectory_InsideWorkspaceAllows_OutsideUsesExternalDirectoryRules()
    {
        var root = Path.Combine(Path.GetTempPath(), "wait-ext-tests-" + Guid.NewGuid().ToString("N"));
        var cwd = Path.Combine(root, "proj");
        var worktree = Path.Combine(root, "worktree");
        var sibling = Path.Combine(worktree, "src");
        var outside = Path.Combine(root, "other", "file.txt");

        var baseEngine = new PermissionEngine(PermissionEngine.BasePolicy);
        Assert.Equal(PermissionEffect.Allow, baseEngine.CheckExternalDirectory("src/a.cs", cwd));
        Assert.Equal(PermissionEffect.Allow, baseEngine.CheckExternalDirectory(outside, cwd));
        Assert.Equal(PermissionEffect.Allow, baseEngine.CheckExternalDirectory(Path.Combine(sibling, "a.cs"), cwd, worktree));

        var denyEngine = new PermissionEngine(new List<PermissionRule>(PermissionEngine.BasePolicy)
        {
            new("external_directory", "*", PermissionEffect.Deny),
        });
        Assert.Equal(PermissionEffect.Allow, denyEngine.CheckExternalDirectory("src/a.cs", cwd));
        Assert.Equal(PermissionEffect.Deny, denyEngine.CheckExternalDirectory(outside, cwd));
        // Path inside the worktree root is never treated as external.
        Assert.Equal(PermissionEffect.Allow, denyEngine.CheckExternalDirectory(Path.Combine(sibling, "a.cs"), cwd, worktree));
        // Our own overflow logs are not filesystem paths.
        Assert.Equal(PermissionEffect.Allow, denyEngine.CheckExternalDirectory("local://3.log", cwd));
    }

    [Fact]
    public void ShellCompound_AllowRuleCannotApproveAcrossControlOperators()
    {
        var engine = new PermissionEngine(new List<PermissionRule>(PermissionEngine.BasePolicy)
        {
            new("shell", "*", PermissionEffect.Ask),
            new("shell", "git status *", PermissionEffect.Allow),
        });

        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "git status"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "git status && rm -rf /"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "git status | Out-String"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "git status; rm -rf /"));
    }

    [Fact]
    public void ShellCompound_DenyRuleSeesEverySegment()
    {
        var engine = new PermissionEngine(new List<PermissionRule>(PermissionEngine.BasePolicy)
        {
            new("shell", "rm -rf *", PermissionEffect.Deny),
        });

        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "cd /tmp && rm -rf build"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "echo hi; rm -rf build"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "echo hi & rm -rf build"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "cd /tmp\nrm -rf build"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "echo \"a && b\""));
    }

    [Fact]
    public void ShellCompound_AllSegmentsMustAllow()
    {
        var engine = new PermissionEngine(new List<PermissionRule>(PermissionEngine.BasePolicy)
        {
            new("shell", "*", PermissionEffect.Ask),
            new("shell", "npm *", PermissionEffect.Allow),
        });

        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "npm test && npm run build"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "npm test && curl https://example.com"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "cd repo && npm test"));
    }

    [Fact]
    public void ShellSubstitution_ContentIsEvaluatedAsItsOwnCommand()
    {
        var engine = new PermissionEngine(new List<PermissionRule>(PermissionEngine.BasePolicy)
        {
            new("shell", "*", PermissionEffect.Ask),
            new("shell", "echo *", PermissionEffect.Allow),
        });

        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "echo $(rm -rf /)"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "echo $(rm -rf /) && echo done"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "echo \"$(date)\""));
    }

    [Fact]
    public void ShellSubstitution_BasePolicyStillAllows()
    {
        var engine = new PermissionEngine(PermissionEngine.BasePolicy);

        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "echo $(date)"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "echo hi 2>&1"));
    }

    [Fact]
    public void ShellUncertainInput_IsNeverAutoAllowed()
    {
        var engine = new PermissionEngine(PermissionEngine.BasePolicy);

        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "echo \"unterminated"));
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "echo `date"));
    }

    [Fact]
    public void ShellLeadingAssignments_AreVisibleToDenyAndAskRules()
    {
        var engine = new PermissionEngine(new List<PermissionRule>(PermissionEngine.BasePolicy)
        {
            new("shell", "*", PermissionEffect.Ask),
            new("shell", "rm -rf *", PermissionEffect.Deny),
            new("shell", "npm *", PermissionEffect.Allow),
        });

        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "FOO=1 rm -rf build"));
        Assert.Equal(PermissionEffect.Deny, engine.Evaluate("shell", "cd x && FOO=1 rm -rf build"));
        // Stripping assignments never widens an allow.
        Assert.Equal(PermissionEffect.Ask, engine.Evaluate("shell", "FOO=1 npm test"));
    }

    [Fact]
    public void ShellQuotedOperators_AndRedirections_DoNotSplit()
    {
        var engine = new PermissionEngine(new List<PermissionRule>(PermissionEngine.BasePolicy)
        {
            new("shell", "*", PermissionEffect.Ask),
            new("shell", "echo *", PermissionEffect.Allow),
        });

        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "echo \"a && b; c | d\""));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "echo hi > out.txt"));
        Assert.Equal(PermissionEffect.Allow, engine.Evaluate("shell", "echo hi 2>&1"));
    }
}
