using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Platform.Windows;
using Wait.Cli.Protocol;
using Wait.Cli.Session;
using Wait.Tests.Platform;
using Xunit;

namespace Wait.Tests.Session;

public sealed class PermissionCoordinatorTests
{
    private static AcpPermissionToolCall ToolCall() =>
        new("call_1", "shell", "execute", "pending", null);

    private static Task<RequestPermissionResponse> Select(string optionId) =>
        Task.FromResult(new RequestPermissionResponse(new AcpPermissionOutcome("selected", optionId)));

    private static PermissionEngine Engine(params PermissionRule[] rules) => new(rules);

    private static PermissionEngine ShellAskEngine() =>
        Engine(new PermissionRule("shell", "*", PermissionEffect.Ask));

    [Fact]
    public async Task AllowAlways_PersistsAcrossCoordinators_ForProject()
    {
        using var temp = new TempDirectory("w8-allow-");
        var fileStore = new Win32AtomicFileStore();
        var first = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(temp.Root, fileStore, trace: null));

        var outcome = await first.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Select("allow_always"), CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, outcome);

        var path = Path.Combine(temp.Root, ".wait", "always-allow.json");
        Assert.True(File.Exists(path));
        using (var doc = JsonDocument.Parse(File.ReadAllText(path)))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("version").GetInt32());
            var entry = Assert.Single(doc.RootElement.GetProperty("entries").EnumerateArray());
            Assert.Equal("shell", entry.GetProperty("action").GetString());
            Assert.Equal("shell", entry.GetProperty("tool").GetString());
        }

        var second = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(temp.Root, fileStore, trace: null));
        var asked = false;
        var cached = await second.AuthorizeAsync(
            "shell", "echo two", "shell", ToolCall(),
            (_, _) =>
            {
                asked = true;
                return Select("allow_once");
            },
            CancellationToken.None);

        Assert.Equal(PermissionOutcomeKind.Allow, cached);
        Assert.False(asked);
    }

    [Fact]
    public async Task RejectAlways_IsNotPersisted()
    {
        using var temp = new TempDirectory("w8-reject-");
        var first = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(temp.Root, new Win32AtomicFileStore(), trace: null));
        var denied = await first.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Select("reject_always"), CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Deny, denied);
        Assert.False(File.Exists(Path.Combine(temp.Root, ".wait", "always-allow.json")));

        var second = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(temp.Root, new Win32AtomicFileStore(), trace: null));
        var asked = false;
        var outcome = await second.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) =>
            {
                asked = true;
                return Select("reject_once");
            },
            CancellationToken.None);

        Assert.Equal(PermissionOutcomeKind.Deny, outcome);
        Assert.True(asked);
    }

    [Fact]
    public async Task AllowAlways_MergesEntriesWrittenByAnotherSession()
    {
        using var temp = new TempDirectory("w8-merge-");
        var fileStore = new Win32AtomicFileStore();
        var first = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(temp.Root, fileStore, trace: null));
        var second = new PermissionCoordinator(
            Engine(new PermissionRule("external_directory", "*", PermissionEffect.Ask)),
            new AlwaysAllowStore(temp.Root, fileStore, trace: null));

        await first.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Select("allow_always"), CancellationToken.None);
        await second.AuthorizeAsync(
            "external_directory", @"C:\outside", "read", ToolCall(),
            (_, _) => Select("allow_always"), CancellationToken.None);

        var path = Path.Combine(temp.Root, ".wait", "always-allow.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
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
        var path = Path.Combine(temp.Root, ".wait", "always-allow.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{ not json");

        var coordinator = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(temp.Root, new Win32AtomicFileStore(), trace: null));
        var outcome = await coordinator.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Select("allow_always"), CancellationToken.None);
        Assert.Equal(PermissionOutcomeKind.Allow, outcome);

        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Single(doc.RootElement.GetProperty("entries").EnumerateArray());
        var reloaded = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(temp.Root, new Win32AtomicFileStore(), trace: null));
        Assert.Equal(PermissionOutcomeKind.Allow, await reloaded.AuthorizeAsync(
            "shell", "echo two", "shell", ToolCall(),
            (_, _) => throw new InvalidOperationException("Persisted allow should not ask the host."),
            CancellationToken.None));
    }

    [Fact]
    public async Task StoreWriteFailure_DoesNotBlockApproval()
    {
        using var temp = new TempDirectory("w8-readonly-");
        // A file where the .wait directory should go makes Directory.CreateDirectory fail.
        File.WriteAllText(Path.Combine(temp.Root, ".wait"), "blocker");

        var coordinator = new PermissionCoordinator(
            ShellAskEngine(),
            new AlwaysAllowStore(temp.Root, new Win32AtomicFileStore(), trace: null));
        var outcome = await coordinator.AuthorizeAsync(
            "shell", "echo one", "shell", ToolCall(),
            (_, _) => Select("allow_always"), CancellationToken.None);

        Assert.Equal(PermissionOutcomeKind.Allow, outcome);
    }
}
