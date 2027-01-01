using Wait.Cli.Config;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Session;

public sealed class PromptTemplateTests
{
    private static Dictionary<string, object?> Data() => new(StringComparer.Ordinal)
    {
        ["name"] = "WAIT",
        ["flag"] = true,
        ["off"] = false,
        ["tools"] = new List<object?> { "read", "shell" },
        ["skills"] = new List<object?>
        {
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = "alpha", ["description"] = "A" },
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = "beta", ["description"] = "B" },
        },
        ["missing"] = null,
        ["empty"] = string.Empty,
    };

    [Fact]
    public void Render_IfElifElseAndTruthiness()
    {
        const string template = "{% if off %}OFF{% elif flag %}ON {{ name }}{% else %}NONE{% endif %}";

        Assert.Equal("ON WAIT", PromptTemplate.Render(template, Data()));
        Assert.Equal("NONE", PromptTemplate.Render("{% if missing %}X{% elif empty %}Y{% else %}NONE{% endif %}", Data()));
        Assert.Equal("NONE", PromptTemplate.Render("{% if off %}X{% else %}NONE{% endif %}", Data()));
    }

    [Fact]
    public void Render_ForWithSeparatorMemberAccessAndJoins()
    {
        const string template = "{% for tool in tools sep \", \" %}{{ tool }}{% endfor %}|{% for skill in skills %}{{ skill.name }}{% endfor %}";
        Assert.Equal("read, shell|alphabeta", PromptTemplate.Render(template, Data()));

        Assert.Equal("alpha, beta", PromptTemplate.Render("{{ skills | join(\", \") }}", new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["skills"] = new List<object?> { "alpha", "beta" },
        }));
    }

    [Fact]
    public void Render_InAndLogicalOperatorsAndCoalesceAndDefault()
    {
        const string template = "{% if \"read\" in tools and not off %}READ{% endif %}{% if \"edit\" in tools %}EDIT{% endif %}";
        Assert.Equal("READ", PromptTemplate.Render(template, Data()));

        Assert.Equal("fallback", PromptTemplate.Render("{{ missing ?? \"fallback\" }}", Data()));
        Assert.Equal("d", PromptTemplate.Render("{{ missing | default(\"d\") }}", Data()));
        Assert.Equal("x", PromptTemplate.Render("{% if name == \"WAIT\" and missing != \"x\" %}x{% endif %}", Data()));
        Assert.Equal("y", PromptTemplate.Render("{% if false or flag %}y{% endif %}", Data()));
    }

    [Fact]
    public void Render_StandaloneTagLinesLeaveNoBlankLinesAndLayoutIsNormalised()
    {
        const string template = "a\n{% if flag %}\nb\n{% endif %}\n{% if off %}\nc\n{% endif %}\nd\n";
        Assert.Equal("a\nb\nd", PromptTemplate.Render(template, Data()));

        const string loop = "items:\n{% for tool in tools %}\n- {{ tool }}\n{% endfor %}\nend";
        Assert.Equal("items:\n- read\n- shell\nend", PromptTemplate.Render(loop, Data()));
    }

    [Fact]
    public void Render_CommentsAndSlotsAreDroppedAndRawIsVerbatim()
    {
        const string template = "{# secret #}{% slot general %}x {% raw %}{{ not_a_var }}{% endraw %}";
        Assert.Equal("x {{ not_a_var }}", PromptTemplate.Render(template, Data()));
    }

    [Fact]
    public void Render_StrictThrowsOnUndefinedWhileLenientRendersEmpty()
    {
        Assert.Throws<PromptTemplateException>(() => PromptTemplate.Render("{{ nope }}", Data()));
        Assert.Throws<PromptTemplateException>(() => PromptTemplate.Render("{% if nope %}x{% endif %}", Data()));
        Assert.Equal(string.Empty, PromptTemplate.Render("{{ nope }}", Data(), lenient: true));
        Assert.Equal("x", PromptTemplate.Render("{% if nope %}y{% else %}x{% endif %}", Data(), lenient: true));

        Assert.Throws<PromptTemplateException>(() => PromptTemplate.Render("{% if flag %}x", Data()));
        Assert.Throws<PromptTemplateException>(() => PromptTemplate.Render("{% for x in tools %}{{ x }}", Data()));
    }

    [Fact]
    public void BundledTemplatesAreEmbeddedAndRenderable()
    {
        Assert.Contains("You are WAIT (w8), a coding agent", PromptTemplate.LoadBundled("system-prompt"));
        Assert.Contains("⁂ Runtime", PromptTemplate.LoadBundled("system-prompt"));
        Assert.Contains("<project-context>", PromptTemplate.LoadBundled("project-prompt"));
        Assert.Contains("{{ customPrompt }}", PromptTemplate.LoadBundled("custom-system-prompt"));
    }
}
