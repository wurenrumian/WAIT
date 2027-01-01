using System.Text.Json;
using Wait.Cli.Tools;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class ToolRegistryTests
{
    private sealed class NamedTool : ITool
    {
        public NamedTool(string name)
        {
            Name = name;
        }

        public string Name { get; }
        public string Description => Name + " tool";
        public string ParametersJsonSchema => """{"type":"object"}""";
        public string PermissionAction => "read";
        public string PermissionResource(JsonElement arguments, string cwd) => "*";

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
            Task.FromResult(new ToolResult(Name));
    }

    [Fact]
    public void AllAndToSpecs_AreSortedCachedAndInvalidatedOnRegister()
    {
        var registry = new ToolRegistry();
        registry.Register(new NamedTool("zeta"));
        registry.Register(new NamedTool("alpha"));

        var all = registry.All;
        Assert.Equal(["alpha", "zeta"], all.Select(t => t.Name).ToArray());
        Assert.Same(all, registry.All);

        var specs = registry.ToSpecs();
        Assert.Equal(["alpha", "zeta"], specs.Select(s => s.Name).ToArray());
        Assert.Same(specs, registry.ToSpecs());

        registry.Register(new NamedTool("middle"));
        Assert.NotSame(all, registry.All);
        Assert.NotSame(specs, registry.ToSpecs());
        Assert.Equal(["alpha", "middle", "zeta"], registry.All.Select(t => t.Name).ToArray());

        registry.RegisterIfAbsent(new NamedTool("alpha"));
        var specsAfterDuplicate = registry.ToSpecs();
        Assert.Same(specsAfterDuplicate, registry.ToSpecs());

        registry.RegisterIfAbsent(new NamedTool("beta"));
        Assert.Equal(["alpha", "beta", "middle", "zeta"], registry.ToSpecs().Select(s => s.Name).ToArray());
    }

    [Fact]
    public void DeferredTool_CallableButHiddenFromAllAndSpecsUntilRegisteredVisible()
    {
        var registry = new ToolRegistry();
        registry.Register(new NamedTool("read"));
        registry.RegisterDeferred(new NamedTool("srv/tool"));

        Assert.True(registry.TryGet("srv/tool", out var deferred));
        Assert.Equal("srv/tool", deferred.Name);
        Assert.True(registry.IsDeferred("srv/tool"));
        Assert.False(registry.TryGetVisible("srv/tool", out _));
        Assert.True(registry.TryGetVisible("read", out _));
        Assert.Equal(["read"], registry.All.Select(t => t.Name).ToArray());
        Assert.Equal(["read"], registry.ToSpecs().Select(s => s.Name).ToArray());
        Assert.Equal(["read", "srv/tool"], registry.AllTools.Select(t => t.Name).ToArray());

        registry.Register(new NamedTool("srv/tool"));

        Assert.False(registry.IsDeferred("srv/tool"));
        Assert.True(registry.TryGetVisible("srv/tool", out _));
        Assert.Equal(["read", "srv/tool"], registry.ToSpecs().Select(s => s.Name).ToArray());
    }
}
