using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Platform.Windows;

namespace Wait.Cli.Tools.Builtin;

public static class BuiltinTools
{
    public static void RegisterAll(
        ToolRegistry registry,
        WaitConfig config,
        IProcessRunner processRunner,
        IAtomicFileStore fileStore,
        IImageCodec imageCodec,
        ISearchEngine searchEngine,
        string? sessionRoot = null)
    {
        registry.Register(new ReadTool(config, imageCodec, sessionRoot));
        registry.Register(new WriteTool(fileStore));
        registry.Register(new EditTool(fileStore));
        registry.Register(new GlobTool(searchEngine, config));
        registry.Register(new GrepTool(searchEngine, config, sessionRoot));
        registry.Register(new ShellTool(config, processRunner));
        registry.Register(new WebFetchTool(config));
        if (config.Websearch?.Enabled != false)
        {
            registry.Register(new WebSearchTool(config));
        }

        registry.Register(new CompactTool());
    }

    public static ShellPlan ResolveShell(WaitConfig config)
    {
        return ShellResolver.Resolve(config.Shell ?? new ShellConfig());
    }
}
