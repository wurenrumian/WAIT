using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Tests.Platform;
using Xunit;

namespace Wait.Tests.Tools;

internal sealed class ToolHarness : IDisposable
{
    private readonly TempDirectory _temp = new("w8-tools-");

    public WaitConfig Config { get; }
    public string Cwd { get; }
    public string LogsDirectory { get; }
    public ToolRegistry Registry { get; } = new();

    public ToolHarness(WaitConfig? config = null)
    {
        Config = config ?? new WaitConfig
        {
            Shell = new ShellConfig { Kind = "auto", TimeoutMs = 15000 },
            ToolOutput = new ToolOutputConfig(),
            Images = new ImagesConfig(),
        };
        Cwd = _temp.Combine("work");
        LogsDirectory = _temp.Combine("logs");
        Directory.CreateDirectory(Cwd);
        Directory.CreateDirectory(LogsDirectory);

        BuiltinTools.RegisterAll(
            Registry,
            Config,
            PlatformServices.CreateProcessRunner(),
            PlatformServices.CreateAtomicFileStore(),
            PlatformServices.CreateImageCodec(),
            PlatformServices.CreateSearchEngine());
    }

    public string PathInCwd(string relative) =>
        System.IO.Path.Combine(Cwd, relative.Replace('/', System.IO.Path.DirectorySeparatorChar));

    public Task<ToolResult> RunAsync(string name, object? args = null, CancellationToken ct = default)
    {
        Assert.True(Registry.TryGet(name, out var tool), $"Tool '{name}' was not registered.");
        var element = args switch
        {
            null => default,
            JsonElement e => e,
            string raw => JsonDocument.Parse(raw).RootElement.Clone(),
            _ => JsonSerializer.SerializeToElement(args),
        };
        var invocation = new ToolInvocation
        {
            CallId = "call-1",
            Arguments = element,
            SessionId = "session-1",
            Cwd = Cwd,
            LogsDirectory = LogsDirectory,
        };
        return tool.ExecuteAsync(invocation, ct);
    }

    public void Dispose() => _temp.Dispose();
}

internal static class ToolHarnessArgs
{
    public static Dictionary<string, object?> Args(this ToolHarness _, params (string Key, object? Value)[] pairs)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var (key, value) in pairs)
        {
            dict[key] = value;
        }

        return dict;
    }
}
