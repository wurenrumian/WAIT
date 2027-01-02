using Wait.Cli.Config;

namespace Wait.Cli.Session;

/// <summary>
/// Immutable subagent authorization snapshot for one workspace. Enabling, allowed roles, role
/// definitions, models and upper limits come from trusted layers (user/overlay/managed, never
/// project config); the effective merged config may only narrow them.
/// </summary>
internal sealed class SubagentPolicy
{
    private static readonly string[] ReadOnlyToolNames = ["read", "glob", "grep"];

    public bool Enabled { get; init; }
    public int MaxConcurrent { get; init; } = SubagentsConfig.DefaultMaxConcurrent;
    public int MaxRunsPerTurn { get; init; } = SubagentsConfig.DefaultMaxRunsPerTurn;
    public int MaxStepsPerRun { get; init; } = SubagentsConfig.DefaultMaxStepsPerRun;
    public int TimeoutMs { get; init; } = SubagentsConfig.DefaultTimeoutMs;
    public IReadOnlyDictionary<string, SubagentRole> Roles { get; init; } =
        new Dictionary<string, SubagentRole>(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> ReadOnlyTools => ReadOnlyToolNames;

    public SubagentRole? FindRole(string name) =>
        !string.IsNullOrWhiteSpace(name) && Roles.TryGetValue(name.Trim(), out var role) ? role : null;

    internal static SubagentPolicy? Build(
        ConfigLoadResult effective,
        ConfigLoadResult trusted)
    {
        var trustedConfig = trusted.Config.Runtime?.Subagents;
        var effectiveConfig = effective.Config.Runtime?.Subagents;
        if (trustedConfig is not { Enabled: true })
        {
            return null;
        }

        // Project config can disable, never re-enable.
        if (effectiveConfig is null || !effectiveConfig.Enabled)
        {
            return null;
        }

        var trustedAllowed = new HashSet<string>(
            (trustedConfig.AllowedAgents ?? []).Where(static name => !string.IsNullOrWhiteSpace(name)).Select(static name => name.Trim()),
            StringComparer.OrdinalIgnoreCase);
        var effectiveAllowed = new HashSet<string>(
            (effectiveConfig.AllowedAgents ?? []).Where(static name => !string.IsNullOrWhiteSpace(name)).Select(static name => name.Trim()),
            StringComparer.OrdinalIgnoreCase);
        trustedAllowed.IntersectWith(effectiveAllowed);
        if (trustedAllowed.Count == 0)
        {
            return null;
        }

        var roles = new Dictionary<string, SubagentRole>(StringComparer.OrdinalIgnoreCase);
        if (trusted.Config.Agents is not null)
        {
            foreach (var (name, agent) in trusted.Config.Agents)
            {
                if (agent is not { IsAvailable: true } || !trustedAllowed.Contains(name))
                {
                    continue;
                }

                var mode = agent.Mode?.Trim().ToLowerInvariant();
                if (mode is not ("subagent" or "all"))
                {
                    continue;
                }

                ModelChoice? model = null;
                string? modelError = null;
                if (!string.IsNullOrWhiteSpace(agent.Model))
                {
                    var selector = agent.Model.Trim();
                    if (!string.IsNullOrWhiteSpace(agent.Variant) &&
                        !selector.Contains(ModelSelection.VariantSeparator))
                    {
                        selector = selector + ModelSelection.VariantSeparator + agent.Variant.Trim();
                    }

                    if (!ModelSelection.TryResolve(trusted.Catalog, selector, out model) || model is null)
                    {
                        modelError = $"model '{selector}' is not available for subagent role '{name}'";
                    }
                }
                else if (!string.IsNullOrWhiteSpace(agent.Variant))
                {
                    modelError = $"subagent role '{name}' sets variant '{agent.Variant}' without an explicit model";
                }

                roles[name] = new SubagentRole(
                    Name: name,
                    Description: agent.Description ?? string.Empty,
                    Prompt: agent.System ?? string.Empty,
                    Model: model,
                    ModelError: modelError,
                    Temperature: agent.Temperature,
                    AllowedTools: ResolveReadOnlyTools(agent),
                    Permissions: BuildRolePermissions(agent));
            }
        }

        return new SubagentPolicy
        {
            Enabled = true,
            MaxConcurrent = Math.Min(trustedConfig.MaxConcurrent, effectiveConfig.MaxConcurrent),
            MaxRunsPerTurn = Math.Min(trustedConfig.MaxRunsPerTurn, effectiveConfig.MaxRunsPerTurn),
            MaxStepsPerRun = Math.Min(trustedConfig.MaxStepsPerRun, effectiveConfig.MaxStepsPerRun),
            TimeoutMs = Math.Min(trustedConfig.TimeoutMs, effectiveConfig.TimeoutMs),
            Roles = roles,
        };
    }

    private static HashSet<string> ResolveReadOnlyTools(AgentConfig agent)
    {
        HashSet<string>? allowList = null;
        if (agent.Tools is { Count: > 0 } tools)
        {
            allowList = new HashSet<string>(
                tools.Where(static name => !string.IsNullOrWhiteSpace(name)).Select(static name => name.Trim()),
                StringComparer.OrdinalIgnoreCase);
        }

        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in ReadOnlyToolNames)
        {
            if (allowList is not null && !allowList.Contains(name))
            {
                continue;
            }

            if (agent.ToolSwitches is { Count: > 0 } switches &&
                switches.TryGetValue(name, out var enabled) && !enabled)
            {
                continue;
            }

            result.Add(name);
        }

        return result;
    }

    private static PermissionEngine BuildRolePermissions(AgentConfig agent)
    {
        var rules = new List<PermissionRule>(PermissionEngine.BasePolicy);
        if (agent.Permissions is { Count: > 0 } configured)
        {
            foreach (var rule in configured)
            {
                rules.Add(rule.ToRule());
            }
        }

        // Parent policies are applied through the parent effect; the role engine only needs its own rules.
        return new PermissionEngine(rules);
    }
}

internal sealed record SubagentRole(
    string Name,
    string Description,
    string Prompt,
    ModelChoice? Model,
    string? ModelError,
    double? Temperature,
    IReadOnlySet<string> AllowedTools,
    PermissionEngine Permissions);
