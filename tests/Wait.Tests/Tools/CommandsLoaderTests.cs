using Wait.Cli.Tools.Commands;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class CommandsLoaderTests : IDisposable
{
    private readonly string _tempRoot;

    public CommandsLoaderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "w8-commands-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Best-effort clean-up.
        }
    }

    [Fact]
    public void Discover_UsesFileNameAndFrontMatterOrFirstLineDescription()
    {
        File.WriteAllText(
            Path.Combine(_tempRoot, "review.md"),
            "---\ndescription: \"Review the pending changes\"\n---\n\nReview carefully.\n");
        File.WriteAllText(
            Path.Combine(_tempRoot, "deploy.md"),
            "\n# Deploy checklist\n\nRun deploy.\n");
        File.WriteAllText(
            Path.Combine(_tempRoot, "ignored.txt"),
            "not a command");

        var commands = CommandLoader.Discover([_tempRoot]);

        Assert.Equal(new List<string> { "deploy", "review" }, commands.Select(c => c.Name).ToArray());
        Assert.Equal("# Deploy checklist", commands[0].Description);
        Assert.Equal(Path.Combine(_tempRoot, "deploy.md"), commands[0].FilePath);
        Assert.Equal("Review the pending changes", commands[1].Description);
    }

    [Fact]
    public void Discover_HandlesMultipleRootsMissingDirsAndDuplicates()
    {
        var rootA = Path.Combine(_tempRoot, "a");
        var rootB = Path.Combine(_tempRoot, "b");
        Directory.CreateDirectory(rootA);
        Directory.CreateDirectory(rootB);

        File.WriteAllText(Path.Combine(rootA, "shared.md"), "# Shared A\n\nA");
        File.WriteAllText(Path.Combine(rootA, "only-a.md"), "Only A");
        File.WriteAllText(Path.Combine(rootB, "shared.md"), "# Shared B\n\nB");
        File.WriteAllText(Path.Combine(rootB, "only-b.md"), "Only B");

        var commands = CommandLoader.Discover([Path.Combine(_tempRoot, "missing"), rootA, rootB]);

        Assert.Equal(new List<string> { "only-a", "shared", "only-b" }, commands.Select(c => c.Name).ToArray());
        Assert.Equal("# Shared A", commands.Single(c => c.Name == "shared").Description);
    }

    [Fact]
    public void ReadTemplate_StripsFrontMatter_AndHandlesMissingFiles()
    {
        var path = Path.Combine(_tempRoot, "greet.md");
        File.WriteAllText(
            path,
            "---\ndescription: Greet someone\n---\nHello $ARGUMENTS!\n");

        var command = Assert.Single(CommandLoader.Discover([_tempRoot]));
        Assert.Equal("Hello $ARGUMENTS!\n", CommandLoader.ReadTemplate(command));

        var missing = new CommandInfo("missing", string.Empty, Path.Combine(_tempRoot, "missing.md"));
        Assert.Null(CommandLoader.ReadTemplate(missing));
        Assert.Null(CommandLoader.ReadTemplate(null!));
    }

    [Fact]
    public void Discover_EmptyInputsReturnEmpty()
    {
        Assert.Empty(CommandLoader.Discover(null!));
        Assert.Empty(CommandLoader.Discover([]));
        Assert.Empty(CommandLoader.Discover([Path.Combine(_tempRoot, "nope")]));
    }
}
