using System.Diagnostics;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Platform;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Mcp;

namespace Wait.Cli.Runtime;

public sealed partial class WaitRuntimeHost
{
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
        var services = _workspaceFactory.Build(effectiveCwd);
        var toolName = string.IsNullOrWhiteSpace(request.ToolName) ? action : request.ToolName.Trim();

        string? externalEffect = null;
        var canonicalPath = resource;
        var isPathAction = action is "read" or "edit" or "glob" or "grep";
        var externalDenied = false;
        var externalAsked = false;

        if (isPathAction && !string.IsNullOrWhiteSpace(resource) &&
            !resource.StartsWith("wait://", StringComparison.OrdinalIgnoreCase))
        {
            var ext = services.Permissions.CheckExternalDirectory(resource, effectiveCwd, worktreeRoot: null, out canonicalPath);
            externalEffect = ext.ToString().ToLowerInvariant();
            externalDenied = ext == PermissionEffect.Deny;
            externalAsked = ext == PermissionEffect.Ask;
        }

        var effectiveResource = isPathAction && !string.IsNullOrEmpty(canonicalPath) ? canonicalPath : resource;
        var actionEffect = services.Permissions.Evaluate(action, effectiveResource);
        var forceAsk = mode == SessionModes.Ask &&
            action is not ("read" or "glob" or "grep" or "webfetch" or "websearch" or "compact");

        var persistedAllowed = false;
        if (!services.UntrustedProject && !services.DisablePersistedApprovals && !forceAsk)
        {
            var store = new AlwaysAllowStore(
                effectiveCwd,
                _workspaceFactory.ResolveApprovalsPath(),
                _workspaceFactory.FileStore,
                _workspaceFactory.Trace);
            var keys = store.Load();
            persistedAllowed = keys.Contains(PermissionCoordinator.CacheKey(action, toolName));
        }

        string finalEffect;
        string reason;
        if (externalDenied)
        {
            finalEffect = "deny";
            reason = "denied by external_directory rule or policy";
        }
        else if (actionEffect == PermissionEffect.Deny)
        {
            finalEffect = "deny";
            reason = "denied by permission rule or hard-deny policy";
        }
        else if (forceAsk)
        {
            finalEffect = "ask";
            reason = "ask mode requires per-session confirmation";
        }
        else if (externalAsked)
        {
            finalEffect = "ask";
            reason = "target path is outside cwd (external_directory ask)";
        }
        else if (actionEffect == PermissionEffect.Ask)
        {
            finalEffect = persistedAllowed ? "allow" : "ask";
            reason = persistedAllowed ? "covered by persisted always-allow approval" : "requires user approval";
        }
        else
        {
            finalEffect = "allow";
            reason = "allowed by permission rules";
        }

        return new PermissionTestResponseDto
        {
            Action = action,
            Resource = resource,
            CanonicalPath = canonicalPath,
            Mode = mode,
            ExternalDirectoryEffect = externalEffect,
            PermissionEffect = actionEffect.ToString().ToLowerInvariant(),
            ForceAsk = forceAsk,
            PersistedAllowed = persistedAllowed,
            FinalEffect = finalEffect,
            Reason = reason,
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
        var services = _workspaceFactory.Build(effectiveCwd);
        var specs = McpServerConfigResolver.Resolve(services.Config, services.Compat, sessionServers: null);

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

        var sw = Stopwatch.StartNew();
        var probeRegistry = new ToolRegistry();
        await using var manager = await McpManager.CreateAsync(
            services.Config,
            services.Compat,
            [],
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
        var services = _workspaceFactory.Build(effectiveCwd);
        return new SkillsInspectResponseDto
        {
            Cwd = effectiveCwd,
            Skills = services.Skills.Select(static s => new SkillInspectDto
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
        var services = _workspaceFactory.Build(effectiveCwd);
        return new CommandsInspectResponseDto
        {
            Cwd = effectiveCwd,
            Commands = services.Commands.Select(static c => new CommandInspectDto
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
