using Wait.Cli.Config;
using Wait.Cli.Protocol;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

public enum PermissionOutcomeKind
{
    Allow,
    Deny,
    Cancelled,
}

/// <summary>
/// Evaluates the ordered PermissionEngine (including hard-deny policies), remembers session-level
/// allow_always / reject_always, and asks the host via ACP session/request_permission when needed.
/// Config-rule allow_always decisions are persisted per workspace through
/// <see cref="AlwaysAllowStore"/>; ask-mode forced prompts only cache the grant for the current
/// session so a stricter mode cannot be bypassed by earlier approvals; reject_always stays
/// session-scoped.
/// </summary>
public sealed class PermissionCoordinator
{
    private readonly PermissionEngine _engine;
    private readonly AlwaysAllowStore _store;
    private readonly HashSet<string> _persistedAllow;
    private readonly HashSet<string> _sessionAllow = new(StringComparer.Ordinal);
    private readonly HashSet<string> _askSessionAllow = new(StringComparer.Ordinal);
    private readonly HashSet<string> _alwaysReject = new(StringComparer.Ordinal);

    public PermissionCoordinator(PermissionEngine engine, AlwaysAllowStore? store = null)
    {
        _engine = engine;
        _store = store ?? AlwaysAllowStore.None;
        _persistedAllow = _store.Load();
    }

    /// <summary>OpenCode-style external_directory check for read/edit paths outside the session cwd.</summary>
    public PermissionEffect CheckExternalDirectory(string path, string cwd, string? worktreeRoot = null) =>
        _engine.CheckExternalDirectory(path, cwd, worktreeRoot);

    /// <summary>Same as <see cref="CheckExternalDirectory(string, string, string?)"/>, returning the link-resolved target path.</summary>
    public PermissionEffect CheckExternalDirectory(
        string path,
        string cwd,
        out string canonicalPath,
        string? worktreeRoot = null) =>
        _engine.CheckExternalDirectory(path, cwd, worktreeRoot, out canonicalPath);

    /// <summary>Evaluates static permission and hard-deny policy rules without prompting the host.</summary>
    public PermissionEffect EvaluateStatic(string action, string resource) =>
        _engine.Evaluate(action, resource);

    internal static string CacheKey(string action, string toolName) => action + "\u0000" + toolName;

    public async Task<PermissionOutcomeKind> AuthorizeAsync(
        string action,
        string resource,
        string toolName,
        AcpPermissionToolCall toolCall,
        Func<RequestPermissionParams, CancellationToken, Task<RequestPermissionResponse>> askHost,
        CancellationToken ct,
        bool forceAsk = false)
    {
        var effect = _engine.Evaluate(action, resource);
        if (effect == PermissionEffect.Deny)
        {
            return PermissionOutcomeKind.Deny;
        }

        if (effect == PermissionEffect.Allow && !forceAsk)
        {
            return PermissionOutcomeKind.Allow;
        }

        var key = CacheKey(action, toolName);
        if (forceAsk
                ? _askSessionAllow.Contains(key)
                : _sessionAllow.Contains(key) || _persistedAllow.Contains(key))
        {
            return PermissionOutcomeKind.Allow;
        }

        if (_alwaysReject.Contains(key))
        {
            return PermissionOutcomeKind.Deny;
        }

        var request = new RequestPermissionParams(
            SessionId: string.Empty,
            ToolCall: toolCall,
            Options:
            [
                new AcpPermissionOption("allow_once", "Allow once", "allow_once"),
                new AcpPermissionOption(
                    "allow_always",
                    forceAsk ? "Always allow (this session)" : "Always allow",
                    "allow_always"),
                new AcpPermissionOption("reject_once", "Reject", "reject_once"),
                new AcpPermissionOption("reject_always", "Always reject", "reject_always"),
            ]);

        RequestPermissionResponse response;
        try
        {
            response = await askHost(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return PermissionOutcomeKind.Cancelled;
        }
        catch (JsonRpcException)
        {
            return PermissionOutcomeKind.Cancelled;
        }

        if (response.Outcome.Outcome != "selected")
        {
            return PermissionOutcomeKind.Cancelled;
        }

        var optionId = response.Outcome.OptionId ?? string.Empty;
        switch (optionId)
        {
            case "allow_once":
                return PermissionOutcomeKind.Allow;
            case "allow_always":
                _sessionAllow.Add(key);
                if (forceAsk)
                {
                    _askSessionAllow.Add(key);
                }
                else
                {
                    _store.Save(action, toolName);
                }

                return PermissionOutcomeKind.Allow;
            case "reject_always":
                _alwaysReject.Add(key);
                return PermissionOutcomeKind.Deny;
            case "reject_once":
                return PermissionOutcomeKind.Deny;
            default:
                // Unknown option: allow only if it looks like an allow option.
                return optionId.StartsWith("allow", StringComparison.OrdinalIgnoreCase)
                    ? PermissionOutcomeKind.Allow
                    : PermissionOutcomeKind.Deny;
        }
    }
}
