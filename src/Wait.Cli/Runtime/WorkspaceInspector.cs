using System.Diagnostics;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Platform;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Tools.Skills;

namespace Wait.Cli.Runtime;

/// <summary>
/// Stateless workspace inspection, config validation, permission dry-run, approval management,
/// and capability introspection extracted out of <see cref="WaitRuntimeHost"/>. Lightweight
/// endpoints use <see cref="SessionWorkspaceFactory.LoadConfig"/> directly instead of building a
/// full tool registry/shell/skill snapshot.
/// </summary>
public sealed class WorkspaceInspector
{
    private readonly SessionWorkspaceFactory _workspaceFactory;
    private readonly string _defaultCwd;

    public WorkspaceInspector(SessionWorkspaceFactory workspaceFactory, string defaultCwd)
    {
        ArgumentNullException.ThrowIfNull(workspaceFactory);
        _workspaceFactory = workspaceFactory;
        _defaultCwd = defaultCwd;
    }

    public RuntimeModelsResponseDto ListModels(string? cwd = null)
    {
        var effectiveCwd = ResolveValidCwd(cwd);
        var loaded = _workspaceFactory.LoadConfig(effectiveCwd);
        var models = new List<RuntimeModelDto>(loaded.Catalog.Models.Count);
        foreach (var m in loaded.Catalog.Models)
        {
            models.Add(new RuntimeModelDto
            {
                Id = m.Id,
                Provider = m.Provider,
                Api = m.Api,
                Name = m.Name,
                ContextWindow = m.ContextWindow,
                MaxOutput = m.MaxOutput,
                Vision = m.Vision,
                Reasoning = m.Reasoning,
                ToolCall = m.ToolCall,
                Efforts = m.ThinkingEfforts,
            });
        }

        return new RuntimeModelsResponseDto
        {
            DefaultModelId = loaded.Catalog.DefaultModelId,
            Models = models,
        };
    }

    public ConfigInspectResponseDto InspectConfig(string? cwd = null)
    {
        var effectiveCwd = ResolveValidCwd(cwd);
        var loaded = _workspaceFactory.LoadConfig(effectiveCwd);
        var shell = ResolveShellSafe(loaded.Config.Shell);

        return new ConfigInspectResponseDto
        {
            Cwd = effectiveCwd,
            UntrustedProject = _workspaceFactory.Options.UntrustedProject,
            Sources = loaded.Sources.Select(static s => new ConfigSourceDto { Layer = s.Layer, Path = s.Path }).ToArray(),
            Warnings = loaded.Warnings.ToArray(),
            DefaultModelId = loaded.Catalog.DefaultModelId,
            ModelCount = loaded.Catalog.Models.Count,
            ProviderCount = loaded.Catalog.Providers.Count,
            McpServerCount = loaded.Config.Mcp?.Servers?.Count ?? 0,
            ShellKind = shell.Kind,
            ShellPath = shell.Path,
        };
    }

    public ConfigValidateResponseDto ValidateConfig(string? cwd = null, bool strict = false)
    {
        var effectiveCwd = ResolveValidCwd(cwd);
        var loaded = _workspaceFactory.LoadConfig(effectiveCwd);
        var errors = new List<string>();

        foreach (var warning in loaded.Warnings)
        {
            if (warning.Contains("invalid JSON", StringComparison.OrdinalIgnoreCase) ||
                warning.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                warning.Contains("failed to read", StringComparison.OrdinalIgnoreCase) ||
                warning.Contains("invalid config", StringComparison.OrdinalIgnoreCase))
            {
                errors.Add(warning);
            }
        }

        var ok = errors.Count == 0 && (!strict || loaded.Warnings.Count == 0);
        return new ConfigValidateResponseDto
        {
            Ok = ok,
            Strict = strict,
            Cwd = effectiveCwd,
            Sources = loaded.Sources.Select(static s => new ConfigSourceDto { Layer = s.Layer, Path = s.Path }).ToArray(),
            Warnings = loaded.Warnings.ToArray(),
            Errors = errors,
        };
    }

    public PermissionTestResponseDto TestPermission(PermissionTestRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Action))
        {
            throw new RuntimeControlException(400, "invalid_action", "Permission test requires 'action'.");
        }

        var action = request.Action.Trim();
        var resource = request.Resource ?? string.Empty;
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? SessionModes.Full : request.Mode.Trim().ToLowerInvariant();
        if (mode is not (SessionModes.Full or SessionModes.Ask))
        {
            throw new RuntimeControlException(400, "invalid_mode", $"Unsupported mode '{mode}'. Use 'full' or 'ask'.");
        }

        var effectiveCwd = ResolveValidCwd(request.Cwd);
        var loaded = _workspaceFactory.LoadConfig(effectiveCwd);
        var toolName = string.IsNullOrWhiteSpace(request.ToolName) ? action : request.ToolName.Trim();
        var persistedKeys = !_workspaceFactory.Options.UntrustedProject && !_workspaceFactory.Options.DisablePersistedApprovals
            ? new AlwaysAllowStore(
                effectiveCwd,
                _workspaceFactory.ResolveApprovalsPath(),
                _workspaceFactory.FileStore,
                _workspaceFactory.Trace).Load()
            : null;

        var eval = PermissionCoordinator.EvaluateDryRun(
            loaded.Permissions,
            action,
            resource,
            toolName,
            effectiveCwd,
            mode,
            persistedKeys,
            _workspaceFactory.ResolveSessionRoot());

        return new PermissionTestResponseDto
        {
            Action = action,
            Resource = resource,
            CanonicalPath = eval.CanonicalPath,
            Mode = mode,
            ExternalDirectoryEffect = eval.ExternalDirectoryEffect,
            PermissionEffect = eval.PermissionEffect,
            ForceAsk = eval.ForceAsk,
            PersistedAllowed = eval.PersistedAllowed,
            FinalEffect = eval.FinalEffect,
            Reason = eval.Reason,
        };
    }

    public ApprovalsListResponseDto ListApprovals(string? workspace = null)
    {
        var path = _workspaceFactory.ResolveApprovalsPath();
        var entries = AlwaysAllowStore.ListAll(path, workspace)
            .Select(static e => new ApprovalEntryDto
            {
                Workspace = e.Workspace,
                Action = e.Action,
                Tool = e.Tool,
            })
            .ToArray();
        return new ApprovalsListResponseDto
        {
            Path = path,
            Entries = entries,
        };
    }

    public ApprovalsDeleteResponseDto DeleteApprovals(ApprovalsDeleteRequestDto request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.All &&
            string.IsNullOrWhiteSpace(request.Workspace) &&
            string.IsNullOrWhiteSpace(request.Action) &&
            string.IsNullOrWhiteSpace(request.Tool))
        {
            throw new RuntimeControlException(
                400,
                "missing_filter",
                "Specify workspace/action/tool or set all=true to revoke approvals.");
        }

        var path = _workspaceFactory.ResolveApprovalsPath();
        var (removed, remaining) = AlwaysAllowStore.Revoke(
            path,
            request.Workspace,
            request.Action,
            request.Tool,
            request.All,
            _workspaceFactory.FileStore,
            _workspaceFactory.Trace);
        return new ApprovalsDeleteResponseDto
        {
            Removed = removed,
            Remaining = remaining,
        };
    }

    public async Task<McpInspectResponseDto> InspectMcpAsync(string? cwd = null, bool connect = false, CancellationToken ct = default)
    {
        var effectiveCwd = ResolveValidCwd(cwd);
        var loaded = _workspaceFactory.LoadConfig(effectiveCwd);
        var specs = McpServerConfigResolver.Resolve(loaded.Config, _workspaceFactory.Compat, sessionServers: (IReadOnlyList<SessionMcpServerConfig>?)null);

        if (!connect)
        {
            return new McpInspectResponseDto
            {
                Cwd = effectiveCwd,
                Connected = false,
                Servers = specs.Select(static s => new McpServerInspectDto
                {
                    Name = s.Name,
                    Transport = s.IsRemote ? "http" : "stdio",
                    Url = s.Url,
                    Command = s.IsRemote ? null : s.Args,
                }).ToArray(),
                Warnings = [],
            };
        }

        var services = _workspaceFactory.Build(effectiveCwd);
        var sw = Stopwatch.StartNew();
        var probeRegistry = new ToolRegistry();
        await using var manager = await McpManager.CreateAsync(
            services.Config,
            services.Compat,
            (IReadOnlyList<SessionMcpServerConfig>)[],
            probeRegistry,
            services.ProcessRunner,
            services.Trace,
            services.McpOptions,
            ct).ConfigureAwait(false);
        sw.Stop();

        var connectedSet = new HashSet<string>(manager.ServerNames, StringComparer.Ordinal);
        var toolsByServer = probeRegistry.AllTools
            .OfType<IMcpTool>()
            .GroupBy(static t => t.ServerName, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.Ordinal);

        var items = new List<McpServerInspectDto>(specs.Count);
        foreach (var spec in specs)
        {
            var isConnected = connectedSet.Contains(spec.Name);
            toolsByServer.TryGetValue(spec.Name, out var serverTools);
            var isDeferred = serverTools is { Count: > 0 } &&
                serverTools.Any(t => probeRegistry.IsDeferred(t.Name));
            var err = isConnected
                ? null
                : manager.Warnings.FirstOrDefault(w => w.Contains($"'{spec.Name}'", StringComparison.Ordinal));
            items.Add(new McpServerInspectDto
            {
                Name = spec.Name,
                Transport = spec.IsRemote ? "http" : "stdio",
                Url = spec.Url,
                Command = spec.IsRemote ? null : spec.Args,
                Connected = isConnected,
                Deferred = isConnected ? isDeferred : null,
                ToolCount = isConnected ? (serverTools?.Count ?? 0) : null,
                Tools = isConnected ? (serverTools?.Select(static t => t.Name).ToArray() ?? []) : null,
                ElapsedMs = sw.ElapsedMilliseconds,
                Error = err,
            });
        }

        return new McpInspectResponseDto
        {
            Cwd = effectiveCwd,
            Connected = true,
            Servers = items,
            Warnings = manager.Warnings.ToArray(),
        };
    }

    public SkillsInspectResponseDto InspectSkills(string? cwd = null)
    {
        var effectiveCwd = ResolveValidCwd(cwd);
        var loaded = _workspaceFactory.LoadConfig(effectiveCwd);
        var skills = SkillLoader.DiscoverFromConfig(loaded.Config, effectiveCwd);
        return new SkillsInspectResponseDto
        {
            Cwd = effectiveCwd,
            Skills = skills.Select(static s => new SkillInspectDto
            {
                Name = s.Name,
                Description = s.Description,
                Directory = s.Directory,
                Path = s.SkillFilePath,
            }).ToArray(),
        };
    }

    public CommandsInspectResponseDto InspectCommands(string? cwd = null)
    {
        var effectiveCwd = ResolveValidCwd(cwd);
        var loaded = _workspaceFactory.LoadConfig(effectiveCwd);
        var commands = CommandLoader.DiscoverFromConfig(loaded.Config, effectiveCwd);
        return new CommandsInspectResponseDto
        {
            Cwd = effectiveCwd,
            Commands = commands.Select(static c => new CommandInspectDto
            {
                Name = c.Name,
                Description = c.Description,
                FilePath = c.FilePath,
                HasInlineTemplate = !string.IsNullOrEmpty(c.Template),
                Agent = c.Agent,
                Model = c.Model,
            }).ToArray(),
        };
    }

    public ToolsInspectResponseDto InspectTools(string? cwd = null)
    {
        var effectiveCwd = ResolveValidCwd(cwd);
        var services = _workspaceFactory.Build(effectiveCwd);
        var registry = new ToolRegistry();
        foreach (var tool in services.BuiltinTools.All)
        {
            registry.Register(tool);
        }

        SessionRuntime.ApplyActiveAgentToolSwitches(registry, ConfigLoader.FindActiveAgent(services.Config));
        return new ToolsInspectResponseDto
        {
            Cwd = effectiveCwd,
            Tools = registry.All.Select(static t => new ToolInspectDto
            {
                Name = t.Name,
                PermissionAction = t.PermissionAction,
                Kind = ToolKinds.FromPermissionAction(t.PermissionAction),
                Description = t.Description,
            }).ToArray(),
        };
    }

    public PromptInspectResponseDto InspectPrompt(string? cwd = null)
    {
        var effectiveCwd = ResolveValidCwd(cwd);
        var services = _workspaceFactory.Build(effectiveCwd);
        var sources = SystemPromptSources.Discover(
            services.Config,
            effectiveCwd,
            userHome: null,
            onWarning: null,
            untrustedProject: services.UntrustedProject);
        var registry = new ToolRegistry();
        foreach (var tool in services.BuiltinTools.All)
        {
            registry.Register(tool);
        }

        SessionRuntime.ApplyActiveAgentToolSwitches(registry, ConfigLoader.FindActiveAgent(services.Config));
        var toolNames = registry.All.Select(static t => t.Name).ToArray();
        var prompt = SystemPromptBuilder.Build(
            services.Config,
            effectiveCwd,
            services.Shell,
            services.Skills,
            [],
            services.Commands,
            onWarning: null,
            tools: toolNames,
            mcpDeferred: false,
            untrustedProject: services.UntrustedProject);

        return new PromptInspectResponseDto
        {
            Cwd = effectiveCwd,
            UntrustedProject = services.UntrustedProject,
            EstimatedTokens = TokenEstimator.Estimate(prompt),
            ContextFiles = sources.ContextFiles.Select(static f => f.Path).ToArray(),
            HasCustomSystemPrompt = !string.IsNullOrWhiteSpace(sources.LiteralSystemPrompt) ||
                                    !string.IsNullOrWhiteSpace(sources.TemplateSystemPrompt),
            HasAppendPrompt = !string.IsNullOrWhiteSpace(sources.AppendPrompt),
            SystemPrompt = prompt,
        };
    }

    public string ResolveValidCwd(string? cwd)
    {
        var candidate = string.IsNullOrWhiteSpace(cwd) ? _defaultCwd : cwd.Trim();
        try
        {
            var full = Path.GetFullPath(candidate);
            if (!Directory.Exists(full))
            {
                throw new RuntimeControlException(400, "invalid_cwd", $"Working directory does not exist: {full}");
            }

            return full;
        }
        catch (RuntimeControlException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new RuntimeControlException(400, "invalid_cwd", $"Invalid working directory '{candidate}': {ex.Message}", ex);
        }
    }

    private static (string Kind, string Path) ResolveShellSafe(ShellConfig? shell)
    {
        var configured = shell ?? new ShellConfig();
        try
        {
            var plan = ShellResolver.Resolve(configured);
            return (plan.Kind, plan.FileName);
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or ArgumentException)
        {
            return (string.IsNullOrWhiteSpace(configured.Kind) ? "auto" : configured.Kind.Trim(), $"unavailable ({ex.Message})");
        }
    }
}
