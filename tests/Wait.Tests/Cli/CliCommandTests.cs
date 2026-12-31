using System.Text.Json;
using Wait.Cli.Cli;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Xunit;

namespace Wait.Tests.Cli;

public sealed class CliCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "w8-cli-cmd-" + Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await CliDispatcher.RunAsync(args, stdout, stderr);
        return (exit, stdout.ToString(), stderr.ToString());
    }

    private string WriteProject()
    {
        var cwd = Path.Combine(_root, "proj");
        Directory.CreateDirectory(Path.Combine(cwd, ".wait"));
        File.WriteAllText(
            Path.Combine(cwd, ".wait", "config.jsonc"),
            """{ "model": "p/m", "providers": { "p": {} }, "models": { "p/m": {} } }""");
        return cwd;
    }

    [Fact]
    public async Task RootCommands_HelpVersionAndUnknownWriteToCorrectStreams()
    {
        var help = await RunAsync("--help");
        Assert.Equal(0, help.Exit);
        Assert.Contains("Usage:", help.Out);
        Assert.Equal(string.Empty, help.Err);

        var shortHelp = await RunAsync("-h");
        Assert.Equal(0, shortHelp.Exit);
        Assert.Contains("Usage:", shortHelp.Out);

        var version = await RunAsync("--version");
        Assert.Equal(0, version.Exit);
        Assert.Equal(new OrcaAcpDialect().AdvertisedVersion, version.Out.Trim());
        Assert.Equal(string.Empty, version.Err);

        var unknown = await RunAsync("bogus");
        Assert.Equal(2, unknown.Exit);
        Assert.Contains("Unknown command: bogus", unknown.Err);
        Assert.Contains("Usage:", unknown.Err);
        Assert.Equal(string.Empty, unknown.Out);
    }

    [Fact]
    public async Task ConfigCommand_SupportsInlineValuesAndHelpAndReportsErrorsToStderr()
    {
        var cwd = WriteProject();

        var dump = await RunAsync("config", "dump", "--json", "--cwd=" + cwd);
        Assert.Equal(0, dump.Exit);
        Assert.Equal(string.Empty, dump.Err);
        using (var doc = JsonDocument.Parse(dump.Out))
        {
            Assert.Equal("p/m", doc.RootElement.GetProperty("config").GetProperty("model").GetString());
        }

        var help = await RunAsync("config", "dump", "-h");
        Assert.Equal(0, help.Exit);
        Assert.Contains("Usage:", help.Out);
        Assert.Equal(string.Empty, help.Err);

        var missing = await RunAsync("config", "dump", "--cwd");
        Assert.Equal(2, missing.Exit);
        Assert.Contains("requires a value", missing.Err);
        Assert.Equal(string.Empty, missing.Out);

        var unknown = await RunAsync("config", "dump", "--bogus");
        Assert.Equal(2, unknown.Exit);
        Assert.Contains("--bogus", unknown.Err);
        Assert.Equal(string.Empty, unknown.Out);

        var badSub = await RunAsync("config", "nope");
        Assert.Equal(2, badSub.Exit);
        Assert.Contains("Usage:", badSub.Err);
        Assert.Equal(string.Empty, badSub.Out);
    }

    [Fact]
    public async Task BenchCommand_HelpTerminatorAndErrorsGoToStderr()
    {
        var help = await RunAsync("bench", "--help");
        Assert.Equal(0, help.Exit);
        Assert.Contains("usage:", help.Out);
        Assert.Equal(string.Empty, help.Err);

        var bad = await RunAsync("bench", "bogus");
        Assert.Equal(2, bad.Exit);
        Assert.Contains("unknown argument", bad.Err);
        Assert.Contains("usage:", bad.Err);
        Assert.Equal(string.Empty, bad.Out);

        var afterTerminator = await RunAsync("bench", "--", "--json");
        Assert.Equal(2, afterTerminator.Exit);
        Assert.Contains("unknown argument '--json'", afterTerminator.Err);
        Assert.Equal(string.Empty, afterTerminator.Out);
    }

    [Fact]
    public async Task SessionCommand_SupportsInlineOptionsTerminatorAndSubcommandHelp()
    {
        var cwd = Path.Combine(_root, "work");
        var sessions = Path.Combine(_root, "sessions");
        Directory.CreateDirectory(cwd);
        using (var store = Wait.Cli.Session.SessionStore.Create(sessions, cwd, sessionId: "s-opt", model: "fake/model"))
        {
            store.AppendUserMessage("needle --json");
        }

        var list = await RunAsync("session", "list", "--json", "--root=" + sessions);
        Assert.Equal(0, list.Exit);
        Assert.Equal(string.Empty, list.Err);
        using (var doc = JsonDocument.Parse(list.Out))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("sessions").GetArrayLength());
        }

        var show = await RunAsync("session", "show", "--json", "--root=" + sessions, "--", "s-opt");
        Assert.Equal(0, show.Exit);
        Assert.Contains("s-opt", show.Out);

        var search = await RunAsync("session", "search", "--json", "--root=" + sessions, "--", "--json");
        Assert.Equal(0, search.Exit);
        using (var doc = JsonDocument.Parse(search.Out))
        {
            Assert.Equal("--json", doc.RootElement.GetProperty("query").GetString());
        }

        var help = await RunAsync("session", "--help");
        Assert.Equal(0, help.Exit);
        Assert.Contains("Usage:", help.Out);

        var subHelp = await RunAsync("session", "list", "-h");
        Assert.Equal(0, subHelp.Exit);
        Assert.Contains("Usage:", subHelp.Out);

        var unknown = await RunAsync("session", "nope");
        Assert.Equal(2, unknown.Exit);
        Assert.Contains("Unknown session subcommand", unknown.Err);
        Assert.Equal(string.Empty, unknown.Out);
    }

    [Fact]
    public void ArgParser_HandlesInlineOptionAndTerminator()
    {
        var inline = ArgParser.Parse(["acp", "--trace-file=C:\\temp\\t.log"]);
        Assert.Equal(CliCommandKind.Acp, inline.Kind);
        Assert.Null(inline.Error);
        Assert.Equal("C:\\temp\\t.log", inline.TraceFile);

        var terminated = ArgParser.Parse(["memory", "--", "--json"]);
        Assert.Equal(CliCommandKind.Memory, terminated.Kind);
        Assert.False(terminated.MemoryJson);

        var json = ArgParser.Parse(["memory", "--json"]);
        Assert.True(json.MemoryJson);
    }

    [Fact]
    public async Task Dispatcher_CommandsAreRegisteredForEveryRootAlias()
    {
        Assert.Contains(CliDispatcher.Commands, c => c.Matches(["config"]));
        Assert.Contains(CliDispatcher.Commands, c => c.Matches(["bench"]));
        Assert.Contains(CliDispatcher.Commands, c => c.Matches(["session"]));
        Assert.Contains(CliDispatcher.Commands, c => c.Matches(["acp"]));
        Assert.Contains(CliDispatcher.Commands, c => c.Matches(["memory"]));
        Assert.Contains(CliDispatcher.Commands, c => c.Matches(["doctor"]));
        Assert.Contains(CliDispatcher.Commands, c => c.Matches(["version"]));
        Assert.Contains(CliDispatcher.Commands, c => c.Matches([]));

        var memory = await RunAsync("memory");
        Assert.Equal(0, memory.Exit);
        Assert.Contains("working_set_mb:", memory.Out);
        Assert.Equal(string.Empty, memory.Err);
    }
}
