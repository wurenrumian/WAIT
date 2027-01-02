using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Tools.Skills;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>Options controlling how <see cref="SessionWorkspaceFactory"/> builds per-cwd session services.</summary>
public sealed record WorkspaceFactoryOptions(
    string? OverlayConfigPath = null,
    bool UntrustedProject = false,
    bool DisablePersistedApprovals = false,
    string? SessionRootOverride = null,
    string? ApprovalsPath = null,
    string? OmpAgentDir = null,
    McpManagerOptions? McpOptions = null,
    TimeProvider? TimeProvider = null);

/// <summary>
/// Shared process-wide workspace factory extracted from <c>AcpHost</c> so <c>w8 acp</c>,
/// <c>w8 serve</c> and <c>w8 run</c> reuse the exact same platform primitives, shared
/// <see cref="ModelRouter"/>, layered config loader, builtin tools, skills and commands.
/// </summary>
public sealed class SessionWorkspaceFactory : IDisposable
{
    private readonly IAcpDialect _dialect;
    private readonly TraceLogger _trace;
    private readonly WorkspaceFactoryOptions _options;
    private readonly OmpCompatSnapshot _compat;
    private readonly IProcessRunner _processRunner;
    private readonly IAtomicFileStore _fileStore;
    private readonly IImageCodec _imageCodec;
    private readonly ISearchEngine _searchEngine;
    private readonly ModelRouter _router;
    private readonly bool _ownsRouter;
    private readonly SubagentScheduler _subagentScheduler = new();

    public SessionWorkspaceFactory(
        IAcpDialect? dialect,
        TraceLogger trace,
        WorkspaceFactoryOptions? options = null,
        OmpCompatSnapshot? compat = null,
        ModelRouter? router = null,
        IProcessRunner? processRunner = null,
        IAtomicFileStore? fileStore = null,
        IImageCodec? imageCodec = null,
        ISearchEngine? searchEngine = null)
    {
        ArgumentNullException.ThrowIfNull(trace);
        _dialect = dialect ?? new OrcaAcpDialect();
        _trace = trace;
        _options = options ?? new WorkspaceFactoryOptions();
        _compat = compat ?? OmpCompatReader.Load(_options.OmpAgentDir);
        _processRunner = processRunner ?? PlatformServices.CreateProcessRunner();
        _fileStore = fileStore ?? PlatformServices.CreateAtomicFileStore();
        _imageCodec = imageCodec ?? PlatformServices.CreateImageCodec();
        _searchEngine = searchEngine ?? PlatformServices.CreateSearchEngine();
        _router = router ?? new ModelRouter();
        _ownsRouter = router is null;
    }

    public ModelRouter Router => _router;

    public IAcpDialect Dialect => _dialect;

    public TraceLogger Trace => _trace;

    public OmpCompatSnapshot Compat => _compat;

    public WorkspaceFactoryOptions Options => _options;

    public string ResolveSessionRoot() => SessionStore.ResolveRoot(_options.SessionRootOverride);

    public string ResolveApprovalsPath() => _options.ApprovalsPath ?? AlwaysAllowStore.ResolveDefaultPath();

    public IAtomicFileStore FileStore => _fileStore;

    public ConfigLoadResult LoadConfig(string cwd)
    {
        var effectiveCwd = string.IsNullOrWhiteSpace(cwd)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(cwd);

        return ConfigLoader.Load(new ConfigLoadOptions(
            Cwd: effectiveCwd,
            OverlayPath: _options.OverlayConfigPath,
            OmpAgentDir: _options.OmpAgentDir,
            UntrustedProject: _options.UntrustedProject,
            PreloadedCompat: _compat));
    }

    public SessionServices Build(string cwd)
    {
        var effectiveCwd = string.IsNullOrWhiteSpace(cwd)
            ? Directory.GetCurrentDirectory()
            : Path.GetFullPath(cwd);

        var (configResult, trustedResult) = ConfigLoader.LoadWithTrusted(new ConfigLoadOptions(
            Cwd: effectiveCwd,
            OverlayPath: _options.OverlayConfigPath,
            OmpAgentDir: _options.OmpAgentDir,
            UntrustedProject: _options.UntrustedProject,
            PreloadedCompat: _compat));

        foreach (var warning in configResult.Warnings)
        {
            _trace.Log("config", warning);
        }

        var config = configResult.Config;
        SubagentPolicy? subagentPolicy = null;
        if (trustedResult is not null && config.Runtime?.Subagents is { Enabled: true })
        {
            subagentPolicy = SubagentPolicy.Build(configResult, trustedResult);
        }

        var registry = new ToolRegistry();
        BuiltinTools.RegisterAll(
            registry,
            config,
            _processRunner,
            _fileStore,
            _imageCodec,
            _searchEngine,
            ResolveSessionRoot());

        _trace.Log(
            "config",
            $"cwd={effectiveCwd} layers=[{string.Join(", ", configResult.Sources.Select(s => $"{s.Layer}:{s.Path}"))}] models={configResult.Catalog.Models.Count} defaultModel={configResult.Catalog.DefaultModelId ?? "(none)"} warnings={configResult.Warnings.Count}");

        return new SessionServices
        {
            Dialect = _dialect,
            Config = config,
            Catalog = configResult.Catalog,
            Compat = _compat,
            Trace = _trace,
            Router = _router,
            BuiltinTools = registry,
            ProcessRunner = _processRunner,
            ImageCodec = _imageCodec,
            FileStore = _fileStore,
            Permissions = configResult.Permissions,
            Shell = ShellResolver.Resolve(config.Shell ?? new ShellConfig()),
            Skills = SkillLoader.DiscoverFromConfig(config, effectiveCwd),
            Commands = CommandLoader.DiscoverFromConfig(config, effectiveCwd),
            SessionRootOverride = _options.SessionRootOverride,
            ApprovalsPath = _options.ApprovalsPath,
            UntrustedProject = _options.UntrustedProject,
            DisablePersistedApprovals = _options.DisablePersistedApprovals,
            McpOptions = _options.McpOptions,
            TimeProvider = _options.TimeProvider ?? TimeProvider.System,
            SubagentPolicy = subagentPolicy,
            SubagentScheduler = _subagentScheduler,
        };
    }

    public void Dispose()
    {
        if (_ownsRouter)
        {
            _router.Dispose();
        }
    }
}
