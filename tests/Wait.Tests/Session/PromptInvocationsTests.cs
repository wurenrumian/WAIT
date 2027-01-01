using Wait.Cli.Session;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Skills;
using Wait.Tests.Platform;
using Xunit;

namespace Wait.Tests.Session;

public sealed class PromptInvocationsTests
{
    private static SkillInfo CreateSkill(TempDirectory temp, string name, string body = "# Demo\nSTEP_ONE\n")
    {
        var dir = Path.Combine(temp.Root, name);
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, SkillLoader.SkillFileName);
        File.WriteAllText(file, $"---\nname: {name}\ndescription: Demo skill\n---\n{body}");
        return new SkillInfo(name, "Demo skill", dir, file);
    }

    [Fact]
    public void ExpandSkill_IncludesBodyDirectoryAndArguments()
    {
        using var temp = new TempDirectory("w8-skill-invoke-");
        var skill = CreateSkill(temp, "demo");

        var invocation = PromptInvocations.TryExpand("/skill:Demo first line\nsecond line", [skill], []);

        Assert.NotNull(invocation);
        Assert.Null(invocation!.Error);
        Assert.Contains("User invoked the \"demo\" skill", invocation.Text);
        Assert.Contains("STEP_ONE", invocation.Text);
        Assert.Contains($"[Skill directory: {skill.Directory}]", invocation.Text);
        Assert.Contains("User: first line\nsecond line", invocation.Text);
    }

    [Fact]
    public void ExpandSkill_WithoutArguments_OmitsUserLine()
    {
        using var temp = new TempDirectory("w8-skill-invoke-");
        var skill = CreateSkill(temp, "demo");

        var invocation = PromptInvocations.TryExpand("/skill:demo", [skill], []);

        Assert.NotNull(invocation);
        Assert.Null(invocation!.Error);
        Assert.DoesNotContain("User:", invocation.Text);
    }

    [Fact]
    public void ExpandSkill_UnknownName_ReturnsError()
    {
        var invocation = PromptInvocations.TryExpand("/skill:missing arg", [], []);

        Assert.NotNull(invocation);
        Assert.Null(invocation!.Text);
        Assert.Equal("Unknown skill: missing", invocation.Error);
    }

    [Fact]
    public void ExpandSkill_UnreadableBody_ReturnsError()
    {
        var skill = new SkillInfo("broken", "Broken", @"C:\missing\broken", @"C:\missing\broken\SKILL.md");

        var invocation = PromptInvocations.TryExpand("/skill:broken", [skill], []);

        Assert.NotNull(invocation);
        Assert.Null(invocation!.Text);
        Assert.Contains("has no readable SKILL.md", invocation.Error);
    }

    [Fact]
    public void ExpandCommand_ReplacesArgumentsPlaceholder()
    {
        var command = new CommandInfo("greet", "Greet", string.Empty, "Say hello to $ARGUMENTS.");

        var invocation = PromptInvocations.TryExpand("/greet Ada", [], [command]);

        Assert.NotNull(invocation);
        Assert.Null(invocation!.Error);
        Assert.Equal("Say hello to Ada.", invocation.Text);
    }

    [Fact]
    public void ExpandCommand_WithoutPlaceholder_AppendsArguments()
    {
        var command = new CommandInfo("do", "Do", string.Empty, "Do the thing.");

        var invocation = PromptInvocations.TryExpand("/do it now", [], [command]);

        Assert.NotNull(invocation);
        Assert.Equal("Do the thing.\n\nit now", invocation!.Text);
    }

    [Fact]
    public void ExpandCommand_MissingTemplate_ReturnsError()
    {
        var command = new CommandInfo("broken", "Broken", string.Empty, Template: null);

        var invocation = PromptInvocations.TryExpand("/broken", [], [command]);

        Assert.NotNull(invocation);
        Assert.Null(invocation!.Text);
        Assert.Contains("has no readable template", invocation.Error);
    }

    [Fact]
    public void TryExpand_PlainTextOrUnknownSlash_ReturnsNull()
    {
        Assert.Null(PromptInvocations.TryExpand("plain text", [], []));
        Assert.Null(PromptInvocations.TryExpand("/unknown arg", [], []));
        Assert.Null(PromptInvocations.TryExpand("/", [], []));
    }
}
