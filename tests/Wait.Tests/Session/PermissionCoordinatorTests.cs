using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Session;
using Wait.Tests.Platform;
using Xunit;

namespace Wait.Tests.Session;

public sealed class PermissionCoordinatorTests
{
    private static ToolApprovalRequest ToolCall(bool sessionOnly = false) =>
        new("session", new ToolCallInfo("call_1", "shell", "execute", default), SessionOnly: sessionOnly);

    private static PermissionEngine Engine(params PermissionRule[] rules) => new(rules);

    private static PermissionEngine ShellAskEngine() =>
        Engine(new PermissionRule("shell", "*", PermissionEffect.Ask));

    private static AlwaysAllowStore Store(TempDirectory temp, string workspace, string fileName, AtomicFileStore? fileStore = null) =>
        new(workspace, Path.Combine(temp.Root, fileName), fileStore ?? new AtomicFileStore(), trace: null);

    [Fact]
    public async Task AllowAlways_PersistsAcrossCoordinators_ForWorkspace()
    {
        using var temp = new TempDirectory("w8-allow-");
        var workspace = Path.Combine(temp.Root, "project");
        Directory.CreateDirectory(workspace);
        var storePath = Path.Combine(temp.Root, "user", "always-allow.json");
        var fileStore = new AtomicFileStore();
        var first = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspace, storePath, fileStore, trace: null));

        var outcome = await first.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Task.FromResult(PermissionChoice.AllowAlways), CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, outcome);

        Assert.False(File.Exists(Path.Combine(workspace, ".wait", "always-allow.json")));
        Assert.True(File.Exists(storePath));
        using (var doc = JsonDocument.Parse(File.ReadAllText(storePath)))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("version").GetInt32());
            var entry = Assert.Single(doc.RootElement.GetProperty("entries").EnumerateArray());
            Assert.Equal(Path.GetFullPath(workspace), entry.GetProperty("workspace").GetString());
            Assert.Equal("shell", entry.GetProperty("action").GetString());
            Assert.Equal("shell", entry.GetProperty("tool").GetString());
        }

        var second = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspace, storePath, fileStore, trace: null));
        var asked = false;
        var cached = await second.AuthorizeAsync(
            "shell", "echo two", "shell", ToolCall(),
            (_, _) =>
            {
                asked = true;
                return Task.FromResult(PermissionChoice.AllowOnce);
            },
            CancellationToken.None);

        Assert.Equal(PermissionOutcomeKind.Allow, cached);
        Assert.False(asked);
    }

    [Fact]
    public async Task AllowAlways_IsScopedToWorkspace_AndIgnoresLegacyProjectFile()
    {
        using var temp = new TempDirectory("w8-allow-scope-");
        var workspaceA = Path.Combine(temp.Root, "project-a");
        var workspaceB = Path.Combine(temp.Root, "project-b");
        Directory.CreateDirectory(Path.Combine(workspaceA, ".wait"));
        Directory.CreateDirectory(workspaceB);
        var storePath = Path.Combine(temp.Root, "user", "always-allow.json");
        var fileStore = new AtomicFileStore();

        // A repository-provided legacy grant must not authorize anything.
        File.WriteAllText(
            Path.Combine(workspaceA, ".wait", "always-allow.json"),
            """{ "version": 1, "entries": [{ "action": "shell", "tool": "shell" }] }""");

        var coordinatorA = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspaceA, storePath, fileStore, trace: null));
        var askedA = false;
        var outcomeA = await coordinatorA.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) =>
            {
                askedA = true;
                return Task.FromResult(PermissionChoice.AllowAlways);
            },
            CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, outcomeA);
        Assert.True(askedA);
        Assert.True(File.Exists(storePath));

        var coordinatorB = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspaceB, storePath, fileStore, trace: null));
        var askedB = false;
        var outcomeB = await coordinatorB.AuthorizeAsync(
            "shell", "echo two", "shell", ToolCall(),
            (_, _) =>
            {
                askedB = true;
                return Task.FromResult(PermissionChoice.AllowOnce);
            },
            CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, outcomeB);
        Assert.True(askedB);

        var coordinatorA2 = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspaceA, storePath, fileStore, trace: null));
        var outcomeA2 = await coordinatorA2.AuthorizeAsync(
            "shell", "echo three", "shell", ToolCall(),
            (_, _) => throw new InvalidOperationException("Same workspace persisted allow should not ask."),
            CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, outcomeA2);
    }

    [Fact]
    public async Task RejectAlways_IsNotPersisted()
    {
        using var temp = new TempDirectory("w8-reject-");
        var workspace = Path.Combine(temp.Root, "project");
        Directory.CreateDirectory(workspace);
        var storePath = Path.Combine(temp.Root, "always-allow.json");
        var first = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspace, storePath, new AtomicFileStore(), trace: null));
        var denied = await first.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Task.FromResult(PermissionChoice.RejectAlways), CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Deny, denied);
        Assert.False(File.Exists(storePath));

        var second = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspace, storePath, new AtomicFileStore(), trace: null));
        var asked = false;
        var outcome = await second.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) =>
            {
                asked = true;
                return Task.FromResult(PermissionChoice.RejectOnce);
            },
            CancellationToken.None);

        Assert.Equal(PermissionOutcomeKind.Deny, outcome);
        Assert.True(asked);
    }

    [Fact]
    public async Task AskMode_AllowAlways_IsSessionOnly_AndCoversRepeatsInSameSession()
    {
        using var temp = new TempDirectory("w8-ask-session-");
        var workspace = Path.Combine(temp.Root, "project");
        Directory.CreateDirectory(workspace);
        var storePath = Path.Combine(temp.Root, "always-allow.json");
        var ruleAllow = Engine(new PermissionRule("shell", "*", PermissionEffect.Allow));
        var first = new PermissionCoordinator(
            ruleAllow,
            new AlwaysAllowStore(workspace, storePath, new AtomicFileStore(), trace: null));

        var outcome = await first.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(sessionOnly: true),
            (_, _) => Task.FromResult(PermissionChoice.AllowAlways), CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, outcome);
        Assert.False(File.Exists(storePath));

        // Same session: the session-scoped grant covers the next ask-mode prompt.
        var repeat = await first.AuthorizeAsync(
            "shell", "echo two", "shell", ToolCall(sessionOnly: true),
            (_, _) => throw new InvalidOperationException("Session grant should cover repeat call."),
            CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, repeat);

        // New session: ask mode must prompt again.
        var second = new PermissionCoordinator(
            ruleAllow,
            new AlwaysAllowStore(workspace, storePath, new AtomicFileStore(), trace: null));
        var asked = false;
        var next = await second.AuthorizeAsync(
            "shell", "echo three", "shell", ToolCall(sessionOnly: true),
            (_, _) =>
            {
                asked = true;
                return Task.FromResult(PermissionChoice.AllowOnce);
            },
            CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, next);
        Assert.True(asked);
    }

    [Fact]
    public async Task AskMode_IgnoresPersistedFullModeGrant()
    {
        using var temp = new TempDirectory("w8-ask-persisted-");
        var workspace = Path.Combine(temp.Root, "project");
        Directory.CreateDirectory(workspace);
        var storePath = Path.Combine(temp.Root, "always-allow.json");

        var fullMode = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspace, storePath, new AtomicFileStore(), trace: null));
        await fullMode.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Task.FromResult(PermissionChoice.AllowAlways), CancellationToken.None);
        Assert.True(File.Exists(storePath));

        // Even in the same coordinator, a full-mode grant does not silently satisfy ask mode.
        var sameSessionAsked = false;
        var sameSessionOutcome = await fullMode.AuthorizeAsync(
            "shell", "echo same-session", "shell", ToolCall(sessionOnly: true),
            (_, _) =>
            {
                sameSessionAsked = true;
                return Task.FromResult(PermissionChoice.AllowOnce);
            },
            CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, sameSessionOutcome);
        Assert.True(sameSessionAsked);

        var askMode = new PermissionCoordinator(
            Engine(new PermissionRule("shell", "*", PermissionEffect.Allow)),
            new AlwaysAllowStore(workspace, storePath, new AtomicFileStore(), trace: null));
        var asked = false;
        var outcome = await askMode.AuthorizeAsync(
            "shell", "echo two", "shell", ToolCall(sessionOnly: true),
            (_, _) =>
            {
                asked = true;
                return Task.FromResult(PermissionChoice.AllowOnce);
            },
            CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, outcome);
        Assert.True(asked);
    }

    [Fact]
    public async Task AllowAlways_MergesEntriesWrittenByAnotherSession()
    {
        using var temp = new TempDirectory("w8-merge-");
        var workspace = Path.Combine(temp.Root, "project");
        Directory.CreateDirectory(workspace);
        var storePath = Path.Combine(temp.Root, "always-allow.json");
        var fileStore = new AtomicFileStore();
        var first = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspace, storePath, fileStore, trace: null));
        var second = new PermissionCoordinator(
            Engine(new PermissionRule("external_directory", "*", PermissionEffect.Ask)),
            new AlwaysAllowStore(workspace, storePath, fileStore, trace: null));

        await first.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Task.FromResult(PermissionChoice.AllowAlways), CancellationToken.None);
        await second.AuthorizeAsync(
            "external_directory", @"C:\outside", "read", ToolCall(),
            (_, _) => Task.FromResult(PermissionChoice.AllowAlways), CancellationToken.None);

        using var doc = JsonDocument.Parse(File.ReadAllText(storePath));
        var entries = doc.RootElement.GetProperty("entries").EnumerateArray()
            .Select(e => (Action: e.GetProperty("action").GetString(), Tool: e.GetProperty("tool").GetString()))
            .ToArray();
        Assert.Equal(
            [("external_directory", "read"), ("shell", "shell")],
            entries);
    }

    [Fact]
    public async Task MalformedStore_IsIgnored_AndRewrittenOnAllowAlways()
    {
        using var temp = new TempDirectory("w8-corrupt-");
        var workspace = Path.Combine(temp.Root, "project");
        Directory.CreateDirectory(workspace);
        var storePath = Path.Combine(temp.Root, "always-allow.json");
        File.WriteAllText(storePath, "{ not json");

        var coordinator = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspace, storePath, new AtomicFileStore(), trace: null));
        var outcome = await coordinator.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Task.FromResult(PermissionChoice.AllowAlways), CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, outcome);

        using var doc = JsonDocument.Parse(File.ReadAllText(storePath));
        Assert.Single(doc.RootElement.GetProperty("entries").EnumerateArray());
        var reloaded = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspace, storePath, new AtomicFileStore(), trace: null));
        Assert.Equal(PermissionOutcomeKind.Allow, await reloaded.AuthorizeAsync(
            "shell", "echo two", "shell", ToolCall(),
            (_, _) => throw new InvalidOperationException("Persisted allow should not ask the host."),
            CancellationToken.None));
    }

    [Fact]
    public async Task StoreWriteFailure_DoesNotBlockApproval()
    {
        using var temp = new TempDirectory("w8-readonly-");
        var workspace = Path.Combine(temp.Root, "project");
        Directory.CreateDirectory(workspace);
        // A file where the approvals directory should go makes Directory.CreateDirectory fail.
        var blocker = Path.Combine(temp.Root, "blocked");
        File.WriteAllText(blocker, "blocker");

        var coordinator = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(
                workspace,
                Path.Combine(blocker, "always-allow.json"),
                new AtomicFileStore(),
                trace: null));
        var outcome = await coordinator.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Task.FromResult(PermissionChoice.AllowAlways), CancellationToken.None);

        Assert.Equal(PermissionOutcomeKind.Allow, outcome);
    }

    [Fact]
    public async Task PolicyDeny_OverridesPersistedApproval_AndAllowLiftsOnlyEarlierPolicyDeny()
    {
        using var temp = new TempDirectory("w8-policy-");
        var workspace = Path.Combine(temp.Root, "project");
        Directory.CreateDirectory(workspace);
        var storePath = Path.Combine(temp.Root, "always-allow.json");

        var fullMode = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(workspace, storePath, new AtomicFileStore(), trace: null));
        await fullMode.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Task.FromResult(PermissionChoice.AllowAlways), CancellationToken.None);

        var policies = new PolicyEngine(
        [
            new PolicyRule("tool.use", "shell:*", PolicyEffect.Deny),
            new PolicyRule("tool.use", "shell:echo *", PolicyEffect.Allow),
        ]);
        var engine = new PermissionEngine(
            [new PermissionRule("shell", "*", PermissionEffect.Allow)],
            home: null,
            policies);
        var coordinator = new PermissionCoordinator(
            engine,
            new AlwaysAllowStore(workspace, storePath, new AtomicFileStore(), trace: null));

        // Saved approval does not override a policy deny; echo is explicitly re-allowed by policy,
        // then falls back to the permission rule (allow).
        var denied = await coordinator.AuthorizeAsync(
            "shell", "rm -rf /tmp/x", "shell", ToolCall(),
            (_, _) => throw new InvalidOperationException("Policy deny must not prompt."),
            CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Deny, denied);

        var allowed = await coordinator.AuthorizeAsync(
            "shell", "echo still-allowed", "shell", ToolCall(),
            (_, _) => throw new InvalidOperationException("Permission allow should not prompt."),
            CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, allowed);
    }
}
