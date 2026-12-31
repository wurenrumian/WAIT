using Wait.Cli.Config;
using Wait.Cli.Protocol;
using Wait.Cli.Tools.Mcp;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class McpServerConfigResolverTests
{
    [Fact]
    public void Resolve_PriorityDisabledAndEnvInterpolation()
    {
        var envVar = "W8_MCP_RESOLVER_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(envVar, "value-from-env");
        try
        {
            var config = new WaitConfig
            {
                Mcp = new McpConfig
                {
                    Timeout = new McpTimeoutConfig { Startup = 111, Execution = 222 },
                    Servers = new Dictionary<string, McpServerConfig>
                    {
                        ["shared"] = new() { Type = "remote", Url = "http://config/mcp", Headers = new() { ["X"] = "{env:" + envVar + "}" } },
                        ["off"] = new() { Type = "remote", Url = "http://off/mcp", Disabled = true },
                    },
                },
            };
            var session = new List<AcpMcpServer>
            {
                new("shared", Type: "http", Url: "http://session/mcp"),
                new("from-session", Type: "http", Url: "http://session-only/mcp"),
            };
            var compat = new OmpCompatSnapshot(null, null, [], [], new Dictionary<string, OmpMcpEntry>
            {
                ["shared"] = new(Type: "http", Url: "http://compat/mcp"),
                ["off"] = new(Type: "http", Url: "http://compat-off/mcp"),
                ["compat-only"] = new(Type: "stdio", Command: "exe", Args: new() { "a" }),
            });

            var specs = McpServerConfigResolver.Resolve(config, compat, session);

            Assert.Equal(["shared", "from-session", "compat-only"], specs.Select(s => s.Name).ToArray());
            Assert.Equal("http://config/mcp", specs[0].Url);
            Assert.Equal("value-from-env", specs[0].Headers["X"]);
            Assert.Equal(222, specs[0].TimeoutMs);
            Assert.Equal(111, specs[0].StartupTimeoutMs);
            Assert.Equal("http://session-only/mcp", specs[1].Url);
            Assert.True(specs[1].IsRemote);
            Assert.Equal(["exe", "a"], specs[2].Args);
            Assert.False(specs[2].IsRemote);
            Assert.Equal(specs.Select(s => s.Name), McpManager.ResolveServers(config, compat, session).Select(s => s.Name));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envVar, null);
        }
    }
}
