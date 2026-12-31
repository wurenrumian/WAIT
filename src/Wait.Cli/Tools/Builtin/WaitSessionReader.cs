using Wait.Cli.Session;

namespace Wait.Cli.Tools.Builtin;

/// <summary>
/// Shared <c>wait://session/&lt;id|current&gt;</c> loader used by read and grep: resolves the
/// session root, opens the store read-only and renders the deterministic transcript.
/// </summary>
public sealed class WaitSessionReader
{
    private readonly string? _sessionRoot;

    public WaitSessionReader(string? sessionRoot)
    {
        _sessionRoot = string.IsNullOrWhiteSpace(sessionRoot) ? null : sessionRoot;
    }

    public string ResolveSessionRoot(ToolInvocation invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        return ResolveSessionRoot(invocation.LogsDirectory);
    }

    public string ResolveSessionRoot(string? logsDirectory)
    {
        if (!string.IsNullOrWhiteSpace(_sessionRoot))
        {
            return _sessionRoot!;
        }

        if (!string.IsNullOrWhiteSpace(logsDirectory))
        {
            try
            {
                var logs = Path.GetFullPath(logsDirectory)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                var sessionDirectory = Path.GetDirectoryName(logs);
                if (!string.IsNullOrEmpty(sessionDirectory))
                {
                    var root = Path.GetDirectoryName(sessionDirectory);
                    if (!string.IsNullOrEmpty(root))
                    {
                        return root;
                    }
                }
            }
            catch (Exception)
            {
                // Fall through to the configured/default session root.
            }
        }

        return SessionStore.ResolveRoot(null);
    }

    /// <summary>
    /// Resolves <paramref name="rawPath"/> as a wait:// session URI and renders its transcript.
    /// Returns false with a user-facing <paramref name="error"/> on invalid or missing sessions.
    /// </summary>
    public bool TryRead(ToolInvocation invocation, string rawPath, out string rendered, out string? error)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        var sessionRoot = ResolveSessionRoot(invocation);
        var resolved = SessionSelector.Resolve(rawPath, sessionRoot, invocation.SessionId);
        if (resolved.Status != SessionSelectorStatus.Ok)
        {
            rendered = string.Empty;
            error = resolved.Error ?? $"Invalid wait://session URI: {rawPath}";
            return false;
        }

        var store = SessionStore.Open(sessionRoot, resolved.SessionId);
        if (store is null)
        {
            rendered = string.Empty;
            error = $"Session not found: {resolved.SessionId}";
            return false;
        }

        using (store)
        {
            rendered = SessionSelector.RenderSessionText(store);
        }

        error = null;
        return true;
    }
}
