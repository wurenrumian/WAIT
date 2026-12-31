using Wait.Cli.Protocol;

namespace Wait.Cli.Session;

/// <summary>
/// Outbound ACP host surface used by <see cref="SessionRuntime"/> and its collaborators.
/// Production wiring is <see cref="SessionManager"/>; tests can supply an in-memory sink.
/// </summary>
public interface ISessionHostSink
{
    ValueTask SendUpdateAsync(string sessionId, AcpSessionUpdate update, CancellationToken ct);

    ValueTask SendToolUpdateAsync(string sessionId, AcpToolCallUpdate update, CancellationToken ct);

    Task<RequestPermissionResponse> RequestPermissionAsync(RequestPermissionParams request, CancellationToken ct);
}
