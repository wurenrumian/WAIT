using Wait.Cli.Config;

namespace Wait.Cli.Session;

public enum PermissionOutcomeKind
{
    Allow,
    Deny,
    Cancelled,
}

/// <summary>
/// Evaluates the ordered PermissionEngine (including hard-deny policies), remembers session-level
/// allow_always / reject_always, and asks the host when needed.
/// Config-rule allow_always decisions are persisted per workspace through
/// <see cref="AlwaysAllowStore"/>; ask-mode forced prompts only cache the grant for the current
/// session so a stricter mode cannot be bypassed by earlier approvals; reject_always stays
/// session-scoped.
/// </summary>
public sealed partial class PermissionCoordinator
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

    internal static string CacheKey(string action, string toolName) => action + "\u0000" + toolName;

    public Task<PermissionOutcomeKind> AuthorizeAsync(
        string action,
        string resource,
        string toolName,
        ToolApprovalRequest request,
        Func<ToolApprovalRequest, CancellationToken, Task<PermissionChoice>> askHost,
        CancellationToken ct) =>
        AuthorizeAsync(action, _engine.Evaluate(action, resource), toolName, request, askHost, ct);

    private async Task<PermissionOutcomeKind> AuthorizeAsync(
        string action,
        PermissionEffect effect,
        string toolName,
        ToolApprovalRequest request,
        Func<ToolApprovalRequest, CancellationToken, Task<PermissionChoice>> askHost,
        CancellationToken ct)
    {
        if (effect == PermissionEffect.Deny)
        {
            return PermissionOutcomeKind.Deny;
        }

        if (effect == PermissionEffect.Allow && !request.SessionOnly)
        {
            return PermissionOutcomeKind.Allow;
        }

        var key = CacheKey(action, toolName);
        if (request.SessionOnly
                ? _askSessionAllow.Contains(key)
                : _sessionAllow.Contains(key) || _persistedAllow.Contains(key))
        {
            return PermissionOutcomeKind.Allow;
        }

        if (_alwaysReject.Contains(key))
        {
            return PermissionOutcomeKind.Deny;
        }

        PermissionChoice choice;
        try
        {
            choice = await askHost(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return PermissionOutcomeKind.Cancelled;
        }

        switch (choice)
        {
            case PermissionChoice.AllowOnce:
                return PermissionOutcomeKind.Allow;
            case PermissionChoice.AllowAlways:
                _sessionAllow.Add(key);
                if (request.SessionOnly)
                {
                    _askSessionAllow.Add(key);
                }
                else
                {
                    _store.Save(action, toolName);
                }

                return PermissionOutcomeKind.Allow;
            case PermissionChoice.RejectAlways:
                _alwaysReject.Add(key);
                return PermissionOutcomeKind.Deny;
            case PermissionChoice.Cancelled:
                return PermissionOutcomeKind.Cancelled;
            default:
                return PermissionOutcomeKind.Deny;
        }
    }
}
