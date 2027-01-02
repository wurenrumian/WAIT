namespace Wait.Cli.Session;

/// <summary>Protocol-independent domain error categories thrown by <see cref="SessionRuntime"/>.</summary>
public enum SessionErrorKind
{
    SessionNotFound,
    SessionBusy,
    NoModelSelected,
    UnknownModel,
    InvalidArgument,
    ProviderFailed,
}

/// <summary>
/// Domain exception thrown by session runtime operations; host adapters (ACP / HTTP) map
/// <see cref="Kind"/> to their own wire error codes without leaking transport types into Session.
/// </summary>
public sealed class SessionException : Exception
{
    public SessionException(
        SessionErrorKind kind,
        string message,
        string? subject = null,
        Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
        Subject = subject;
    }

    public SessionErrorKind Kind { get; }

    /// <summary>Optional domain identifier (e.g. sessionId or modelId) for host error formatting.</summary>
    public string? Subject { get; }
}
