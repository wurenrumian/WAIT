using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Tools.Skills;
using Wait.Tests.Platform;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SkillInvocationTests
{
    [Fact]
    public async Task SkillAndCommandPrompts_AreAdvertisedAndExpanded()
    {
        using var skillsTemp = new TempDirectory("w8-skill-roots-");
        var demoDir = Path.Combine(skillsTemp.Root, "demo");
        Directory.CreateDirectory(demoDir);
        File.WriteAllText(
            Path.Combine(demoDir, "SKILL.md"),
            "---\nname: demo\ndescription: Demo skill\n---\n# Demo\nSKILL_BODY_MARKER_42\n");

        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"model\": \"fake/test\",",
            $"\"model\": \"fake/test\",\n  \"skills\": {{ \"paths\": [{JsonSerializer.Serialize(skillsTemp.Root)}] }},\n  \"command\": {{ \"greet\": {{ \"template\": \"Say hello to $ARGUMENTS.\" }} }},",
            StringComparison.Ordinal);
        await using var h = await RealAcpHarness.StartAsync(config);

        await h.SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using (var init = await h.ReadUntilIdAsync(1))
        {
            Assert.False(init.RootElement.TryGetProperty("error", out _));
        }

        await h.SendAsync(
            $$$"""{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":{{{JsonSerializer.Serialize(h.WorkDirectory)}}},"mcpServers":[]}}""");
        var commandNames = new List<string>();
        JsonElement? demoSkillCommand = null;
        string sid;
        using (var created = await h.ReadUntilIdAsync(2, onFrame: root =>
        {
            if (root.TryGetProperty("method", out var method) && method.GetString() == "session/update")
            {
                var update = root.GetProperty("params").GetProperty("update");
                if (update.TryGetProperty("sessionUpdate", out var kind) && kind.GetString() == "available_commands_update")
                {
                    foreach (var command in update.GetProperty("availableCommands").EnumerateArray())
                    {
                        var name = command.GetProperty("name").GetString()!;
                        commandNames.Add(name);
                        if (name == "skill:demo")
                        {
                            demoSkillCommand = command.Clone();
                        }
                    }
                }
            }
        }))
        {
            Assert.False(created.RootElement.TryGetProperty("error", out _));
            sid = created.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;
        }

        Assert.Contains("skill:demo", commandNames);
        Assert.Contains("greet", commandNames);
        Assert.NotNull(demoSkillCommand);
        Assert.Equal("[arguments]", demoSkillCommand!.Value.GetProperty("input").GetProperty("hint").GetString());
        var meta = demoSkillCommand.Value.GetProperty("_meta");
        Assert.Equal("repo", meta.GetProperty("scope").GetString());
        Assert.Equal(Path.Combine(demoDir, "SKILL.md"), meta.GetProperty("path").GetString());

        // /skill:demo expands the SKILL.md body and arguments into the stored prompt.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Skill reply."));
        await h.SendAsync(PromptJson(3, sid, "/skill:Demo focus-42"));
        var skillResult = await h.ReadPromptResultAsync(3);
        Assert.Equal("end_turn", skillResult.StopReason);
        Assert.Equal("Skill reply.", skillResult.Text);
        Assert.Single(h.ModelServer.Requests);
        Assert.Contains("SKILL_BODY_MARKER_42", h.ModelServer.Requests[^1].Body);
        Assert.Contains("User: focus-42", h.ModelServer.Requests[^1].Body);
        var titleUpdate = Assert.Single(
            skillResult.Updates,
            u => u.TryGetProperty("sessionUpdate", out var kind) &&
                 kind.GetString() == "session_info_update" &&
                 u.TryGetProperty("title", out _));
        Assert.StartsWith("/skill:Demo focus-42", titleUpdate.GetProperty("title").GetString());

        // /greet expands the custom command template.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Greet reply."));
        await h.SendAsync(PromptJson(4, sid, "/greet Ada"));
        var greetResult = await h.ReadPromptResultAsync(4);
        Assert.Equal("end_turn", greetResult.StopReason);
        Assert.Equal("Greet reply.", greetResult.Text);
        Assert.Equal(2, h.ModelServer.Requests.Count);
        Assert.Contains("Say hello to Ada.", h.ModelServer.Requests[^1].Body);

        // Unknown skills are rejected locally and never reach the model.
        await h.SendAsync(PromptJson(5, sid, "/skill:missing focus"));
        var unknown = await h.ReadPromptResultAsync(5);
        Assert.Equal("end_turn", unknown.StopReason);
        Assert.Contains("Unknown skill: missing", unknown.Text);
        Assert.Equal(2, h.ModelServer.Requests.Count);
    }

    [Fact]
    public void DefaultSkillRoots_IncludeExistingProjectAndUserDirectories()
    {
        using var temp = new TempDirectory("w8-skill-defaults-");
        var projectSkills = Path.Combine(temp.Root, "project", ".wait", "skills");
        var demoDir = Path.Combine(projectSkills, "demo");
        Directory.CreateDirectory(demoDir);
        File.WriteAllText(Path.Combine(demoDir, "SKILL.md"), "---\nname: demo\ndescription: Demo\n---\nBody\n");
        var userHome = Path.Combine(temp.Root, "home");
        var userSkillDir = Path.Combine(userHome, ".agents", "skills", "global-skill");
        Directory.CreateDirectory(userSkillDir);
        File.WriteAllText(Path.Combine(userSkillDir, "SKILL.md"), "---\nname: global-skill\ndescription: Global\n---\nBody\n");

        var result = ConfigLoader.Load(new ConfigLoadOptions(
            Cwd: Path.Combine(temp.Root, "project"),
            Env: new Dictionary<string, string> { ["HOME"] = userHome }));

        Assert.Contains(projectSkills, result.Config.Skills!);
        Assert.Contains(Path.Combine(userHome, ".agents", "skills"), result.Config.Skills!);
        var discovered = SkillLoader.DiscoverFromConfig(result.Config);
        Assert.Contains(discovered, s => s.Name == "demo");
        Assert.Contains(discovered, s => s.Name == "global-skill");
    }

    [Fact]
    public void DisabledSkills_DoNotFallBackToDefaultRoots()
    {
        using var temp = new TempDirectory("w8-skill-disabled-");
        var project = Path.Combine(temp.Root, "project");
        var demoDir = Path.Combine(project, ".wait", "skills", "demo");
        Directory.CreateDirectory(demoDir);
        File.WriteAllText(Path.Combine(demoDir, "SKILL.md"), "---\nname: demo\ndescription: Demo\n---\nBody\n");
        File.WriteAllText(
            Path.Combine(project, "config.jsonc"),
            """{ "skills": { "disable": true } }""");

        var result = ConfigLoader.Load(new ConfigLoadOptions(
            Cwd: project,
            OverlayPath: Path.Combine(project, "config.jsonc"),
            Env: new Dictionary<string, string>()));

        Assert.True(result.Config.SkillsOptions!.Disable);
        Assert.Empty(result.Config.Skills!);
        Assert.Empty(SkillLoader.DiscoverFromConfig(result.Config));
    }

    private static string PromptJson(int id, string sessionId, string text) => JsonSerializer.Serialize(new
    {
        jsonrpc = "2.0",
        id,
        method = "session/prompt",
        @params = new { sessionId, prompt = new[] { new { type = "text", text } } },
    });
}
