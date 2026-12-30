using Wait.Cli.Tools.Skills;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class SkillsLoaderTests : IDisposable
{
    private readonly string _tempRoot;

    public SkillsLoaderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "w8-skills-" + Guid.NewGuid().ToString("N"));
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

    private string WriteSkill(string relativeDir, string content)
    {
        var dir = Path.Combine(_tempRoot, relativeDir);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SKILL.md"), content);
        return dir;
    }

    [Fact]
    public void Discover_ParsesFrontMatterVariants()
    {
        WriteSkill("quoted", "---\nname: \"quoted-name\"\ndescription: \"A quoted: description\"\n---\n\nBody text\n");
        WriteSkill("folded", "---\nname: folded\ndescription: >\n  First line\n  second line\n\n  new paragraph\n---\nbody\n");
        WriteSkill("literal", "---\ndescription: |\n  line one\n  line two\n---\nbody\n");
        WriteSkill("missing-desc", "---\nname: only-name\n---\nbody\n");
        WriteSkill("no-frontmatter", "Plain description first.\n\nMore body here.\n");

        var skills = SkillLoader.Discover([_tempRoot]);

        Assert.Equal(5, skills.Count);

        var quoted = skills.Single(s => s.Name == "quoted-name");
        Assert.Equal("A quoted: description", quoted.Description);
        Assert.Equal(Path.Combine(_tempRoot, "quoted"), quoted.Directory);
        Assert.Equal(Path.Combine(_tempRoot, "quoted", "SKILL.md"), quoted.SkillFilePath);

        var folded = skills.Single(s => s.Name == "folded");
        Assert.Equal("First line second line\nnew paragraph", folded.Description);

        var literal = skills.Single(s => s.Name == "literal");
        Assert.Equal("line one\nline two", literal.Description);

        var missingDescription = skills.Single(s => s.Name == "only-name");
        Assert.Equal(string.Empty, missingDescription.Description);

        var noFrontMatter = skills.Single(s => s.Name == "no-frontmatter");
        Assert.Equal("Plain description first.", noFrontMatter.Description);
    }

    [Fact]
    public void Discover_RootWithSkillFileSkipsSubdirectories()
    {
        WriteSkill("root-skill", "---\nname: root-skill\ndescription: Root itself\n---\nbody\n");
        WriteSkill(Path.Combine("root-skill", "nested"), "---\nname: nested\ndescription: Nested\n---\nbody\n");

        var root = Path.Combine(_tempRoot, "root-skill");
        var skills = SkillLoader.Discover([root]);

        var skill = Assert.Single(skills);
        Assert.Equal("root-skill", skill.Name);
        Assert.Equal("Root itself", skill.Description);
    }

    [Fact]
    public void Discover_PluginDirsInOrder_NonexistentIgnored_AndDeduplicatedByName()
    {
        var rootA = Path.Combine(_tempRoot, "plugins-a");
        var rootB = Path.Combine(_tempRoot, "plugins-b");
        Directory.CreateDirectory(Path.Combine(rootA, "first"));
        Directory.CreateDirectory(Path.Combine(rootA, "zeta"));
        Directory.CreateDirectory(Path.Combine(rootB, "beta"));
        Directory.CreateDirectory(Path.Combine(rootB, "shared"));

        File.WriteAllText(
            Path.Combine(rootA, "first", "SKILL.md"),
            "---\nname: shared\ndescription: From A\n---\nbody\n");
        File.WriteAllText(
            Path.Combine(rootA, "zeta", "SKILL.md"),
            "---\nname: zeta\ndescription: Zeta A\n---\nbody\n");
        File.WriteAllText(
            Path.Combine(rootB, "beta", "SKILL.md"),
            "---\nname: beta\ndescription: Beta B\n---\nbody\n");
        File.WriteAllText(
            Path.Combine(rootB, "shared", "SKILL.md"),
            "---\nname: shared\ndescription: From B\n---\nbody\n");

        var missing = Path.Combine(_tempRoot, "does-not-exist");
        var skills = SkillLoader.Discover([missing, rootA, rootB]);

        Assert.Equal(new List<string> { "shared", "zeta", "beta" }, skills.Select(s => s.Name).ToArray());
        Assert.Equal("From A", skills[0].Description);
        Assert.Equal("Zeta A", skills[1].Description);
        Assert.Equal("Beta B", skills[2].Description);
    }

    [Fact]
    public void Discover_DuplicateNamesInSameRoot_KeepsFirstBySortedDirectory()
    {
        WriteSkill("a-dir", "---\nname: dup\ndescription: first\n---\nbody\n");
        WriteSkill("b-dir", "---\nname: dup\ndescription: second\n---\nbody\n");

        var skills = SkillLoader.Discover([_tempRoot]);

        var skill = Assert.Single(skills);
        Assert.Equal("first", skill.Description);
    }

    [Fact]
    public void Discover_DoesNotReadLargeBodies()
    {
        const string marker = "BODY_MARKER_SHOULD_NOT_APPEAR";
        var payload = string.Concat(Enumerable.Repeat(marker + "\n", 2000));
        var root = Path.Combine(_tempRoot, "many");
        for (var i = 0; i < 20; i++)
        {
            var dir = Path.Combine(root, $"skill-{i:00}");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, "SKILL.md"),
                $"---\nname: skill-{i:00}\ndescription: Desc {i}\n---\n{payload}");
        }

        var skills = SkillLoader.Discover([root]);

        Assert.Equal(20, skills.Count);
        Assert.All(skills, s =>
        {
            Assert.DoesNotContain(marker, s.Description);
            Assert.DoesNotContain(marker, s.Name);
            Assert.DoesNotContain(marker, s.Directory);
        });
        Assert.Equal(Enumerable.Range(0, 20).Select(i => $"Desc {i}").ToArray(), skills.Select(s => s.Description).ToArray());
    }

    [Fact]
    public void ReadSkillBody_StripsFrontMatter_AndHandlesMissingOrPlainFiles()
    {
        var dir = WriteSkill("body-skill", "---\nname: body\ndescription: Body skill\n---\n# Title\n\nUse this skill.\n");
        var skill = Assert.Single(SkillLoader.Discover([dir]));

        var body = SkillLoader.ReadSkillBody(skill);
        Assert.Equal("# Title\n\nUse this skill.\n", body);

        var plainDir = WriteSkill("plain-skill", "No front matter at all.\n");
        var plain = Assert.Single(SkillLoader.Discover([plainDir]));
        Assert.Equal("No front matter at all.\n", SkillLoader.ReadSkillBody(plain));

        var missing = new SkillInfo("missing", string.Empty, _tempRoot, Path.Combine(_tempRoot, "nope", "SKILL.md"));
        Assert.Null(SkillLoader.ReadSkillBody(missing));
        Assert.Null(SkillLoader.ReadSkillBody(null!));
    }

    [Fact]
    public void Discover_NullAndEmptyRootsReturnEmpty()
    {
        Assert.Empty(SkillLoader.Discover(null!));
        Assert.Empty(SkillLoader.Discover([]));
    }
}
