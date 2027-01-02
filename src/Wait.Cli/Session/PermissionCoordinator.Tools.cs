using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Tools;

namespace Wait.Cli.Session;

public sealed partial class PermissionCoordinator
{
    /// <summary>Check both policies before reading the file. Both prompts and execution share one snapshot.</summary>
    internal async ValueTask<(IToolPlan? Plan, ToolResult? Denial)> AuthorizeToolAsync(
        ITool tool, ToolCallInfo call, IToolExecutionSession session,
        Func<ToolApprovalRequest, CancellationToken, Task<PermissionChoice>> askHost, CancellationToken ct)
    {
        const string externalAction = "external_directory";
        var action = tool.PermissionAction;
        var resource = tool.PermissionResource(call.Arguments, session.Cwd);
        var target = ExternalDirectoryTarget(action, resource, call.Arguments);
        var isSessionUri = target?.StartsWith("wait://", StringComparison.OrdinalIgnoreCase) == true;
        if (isSessionUri)
        {
            target = ResolveCrossWorkspaceWaitSessionPath(target!, session);
        }

        var external = PermissionEffect.Allow;
        var canonical = string.Empty;
        if (target is not null)
        {
            external = _engine.CheckExternalDirectory(target, session.Cwd, worktreeRoot: null, out canonical);
            if (external == PermissionEffect.Deny)
            {
                return Denied(externalAction, canonical);
            }
        }

        var useCanonicalEvaluation = !isSessionUri && action is "read" or "edit" && canonical.Length > 0;
        var effect = useCanonicalEvaluation
            ? _engine.EvaluatePath(action, resource, session.Cwd, canonical)
            : _engine.Evaluate(action, resource);
        if (effect == PermissionEffect.Deny)
        {
            var deniedResource = useCanonicalEvaluation &&
                                 (external != PermissionEffect.Allow || (target is not null && IsRedirected(target, session.Cwd, canonical)))
                ? canonical
                : resource;
            return Denied(action, deniedResource);
        }

        IToolPlan? plan = null;
        if (tool is IPlannedTool planned)
        {
            if (!TryPrepareToolPlan(planned, call.Arguments, session.Cwd, out plan, out var planError))
            {
                return (null, new ToolResult(planError, IsError: true));
            }
        }

        var request = new ToolApprovalRequest(session.SessionId, call, plan?.Diffs, session.ForceAsk(action));
        if (external == PermissionEffect.Ask)
        {
            var directory = await AuthorizeAsync(externalAction, external, tool.Name,
                request with { SessionOnly = session.ForceAsk(externalAction) }, askHost, ct).ConfigureAwait(false);
            if (directory != PermissionOutcomeKind.Allow)
            {
                return Denied(externalAction, canonical, directory);
            }
        }

        var outcome = await AuthorizeAsync(action, effect, tool.Name, request, askHost, ct).ConfigureAwait(false);
        return outcome == PermissionOutcomeKind.Allow ? (plan, null) : Denied(action, resource, outcome);
    }

    private static (IToolPlan?, ToolResult) Denied(
        string action, string resource, PermissionOutcomeKind outcome = PermissionOutcomeKind.Deny) =>
        outcome == PermissionOutcomeKind.Cancelled
            ? throw new PermissionCancelledException()
            : (null, new ToolResult($"Permission denied: {action} {resource}", IsError: true));

    private static bool IsRedirected(string path, string cwd, string canonical)
    {
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return !string.Equals(Path.GetFullPath(path, cwd), canonical, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return true;
        }
    }

    private static bool TryPrepareToolPlan(
        IPlannedTool planned,
        JsonElement args,
        string cwd,
        out IToolPlan? plan,
        out string error)
    {
        try
        {
            if (planned.TryPreparePlan(args, cwd, out plan, out error) && plan is not null)
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(error))
            {
                error = $"Failed to prepare plan for '{planned.Name}'.";
            }

            plan = null;
            return false;
        }
        catch (Exception ex)
        {
            plan = null;
            error = $"Failed to prepare plan for '{planned.Name}': {ex.Message}";
            return false;
        }
    }

    private static string? ResolveCrossWorkspaceWaitSessionPath(string rawUri, IToolExecutionSession session)
    {
        if (string.IsNullOrWhiteSpace(session.LogsDirectory))
        {
            return null;
        }

        try
        {
            var logsDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(session.LogsDirectory));
            var currentSessionDir = Path.GetDirectoryName(logsDir);
            if (string.IsNullOrEmpty(currentSessionDir))
            {
                return null;
            }

            var sessionRoot = Path.GetDirectoryName(currentSessionDir);
            if (string.IsNullOrEmpty(sessionRoot))
            {
                return null;
            }

            var resolved = SessionSelector.Resolve(rawUri, sessionRoot, session.SessionId);
            if (resolved.Status != SessionSelectorStatus.Ok)
            {
                return null;
            }

            var file = SessionStore.FindSessionFile(sessionRoot, resolved.SessionId);
            if (string.IsNullOrEmpty(file))
            {
                return null;
            }

            var targetDir = Path.GetDirectoryName(Path.GetFullPath(file));
            if (string.IsNullOrEmpty(targetDir))
            {
                return null;
            }

            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            return string.Equals(
                Path.TrimEndingDirectorySeparator(targetDir),
                Path.TrimEndingDirectorySeparator(currentSessionDir),
                comparison)
                ? null
                : file;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? ExternalDirectoryTarget(string action, string resource, JsonElement args)
    {
        switch (action)
        {
            case "read":
            case "edit":
                return string.IsNullOrWhiteSpace(resource) ? null : resource;
            case "glob":
            case "grep":
            {
                var path = ToolCallInfo.GetString(args, "path");
                return string.IsNullOrWhiteSpace(path) ? null : path;
            }
            case "shell":
            case "execute":
            {
                var workdir = ToolCallInfo.GetString(args, "workdir");
                return string.IsNullOrWhiteSpace(workdir) ? null : workdir;
            }
            default:
                return null;
        }
    }

    /// <summary>Result of a stateless permission dry-run shared by <c>/v1/permissions/test</c>.</summary>
    internal sealed record DryRunResult(
        string CanonicalPath,
        string? ExternalDirectoryEffect,
        string PermissionEffect,
        bool ForceAsk,
        bool PersistedAllowed,
        string FinalEffect,
        string Reason);

    /// <summary>
    /// Evaluates the full permission stack (external_directory, symlink/wait:// redirect, rules,
    /// hard-deny policies, ask-mode force-ask, and persisted workspace approvals) without side effects.
    /// </summary>
    internal static DryRunResult EvaluateDryRun(
        PermissionEngine engine,
        string action,
        string resource,
        string toolName,
        string cwd,
        string mode,
        IReadOnlySet<string>? persistedKeys,
        string? sessionRoot = null)
    {
        const string externalAction = "external_directory";
        var isPathAction = action is "read" or "edit" or "glob" or "grep";
        var isSessionUri = isPathAction && resource.StartsWith("wait://", StringComparison.OrdinalIgnoreCase);

        string? externalTarget = null;
        if (isSessionUri && !string.IsNullOrWhiteSpace(sessionRoot))
        {
            var resolved = SessionSelector.Resolve(resource, sessionRoot, currentSessionId: null);
            if (resolved.Status == SessionSelectorStatus.Ok)
            {
                var file = SessionStore.FindSessionFile(sessionRoot, resolved.SessionId);
                if (!string.IsNullOrEmpty(file))
                {
                    var expectedDir = Path.Combine(sessionRoot, SessionStore.EncodeCwd(Path.GetFullPath(cwd)));
                    var targetDir = Path.GetDirectoryName(Path.GetFullPath(file));
                    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    if (!string.IsNullOrEmpty(targetDir) &&
                        !string.Equals(Path.TrimEndingDirectorySeparator(targetDir), Path.TrimEndingDirectorySeparator(expectedDir), comparison))
                    {
                        externalTarget = file;
                    }
                }
            }
        }
        else if (isPathAction && !string.IsNullOrWhiteSpace(resource))
        {
            externalTarget = resource;
        }

        string? externalEffect = null;
        var canonicalPath = resource;
        var external = PermissionEffect.Allow;
        if (externalTarget is not null)
        {
            external = engine.CheckExternalDirectory(externalTarget, cwd, worktreeRoot: null, out canonicalPath);
            externalEffect = external.ToString().ToLowerInvariant();
        }

        var actionEffect = !isSessionUri && action is "read" or "edit" && canonicalPath.Length > 0
            ? engine.EvaluatePath(action, resource, cwd, canonicalPath)
            : engine.Evaluate(action, resource);
        var forceAsk = IsForceAskAction(mode, action);
        var externalForceAsk = IsForceAskAction(mode, externalAction);

        var approvalTool = string.Equals(action, ToolActions.Subagent, StringComparison.OrdinalIgnoreCase) &&
                           !string.IsNullOrWhiteSpace(resource)
            ? $"task:{resource}"
            : toolName;
        var persistedExternalAllowed = !externalForceAsk &&
                                       persistedKeys is not null &&
                                       persistedKeys.Contains(CacheKey(externalAction, toolName));
        var persistedAllowed = !forceAsk &&
                               persistedKeys is not null &&
                               persistedKeys.Contains(CacheKey(action, approvalTool));

        string finalEffect;
        string reason;
        if (external == PermissionEffect.Deny)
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
        else if (external == PermissionEffect.Ask && !persistedExternalAllowed)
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
            reason = external == PermissionEffect.Ask && persistedExternalAllowed
                ? "allowed by permission rules and persisted external_directory approval"
                : "allowed by permission rules";
        }

        return new DryRunResult(
            canonicalPath,
            externalEffect,
            actionEffect.ToString().ToLowerInvariant(),
            forceAsk,
            persistedAllowed || (external == PermissionEffect.Ask && persistedExternalAllowed),
            finalEffect,
            reason);
    }

    internal static bool IsForceAskAction(string mode, string action) =>
        string.Equals(mode, SessionModes.Ask, StringComparison.OrdinalIgnoreCase) &&
        action is not ("read" or "glob" or "grep" or "webfetch" or "websearch" or "compact");
}
