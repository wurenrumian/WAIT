using System.Text.Json;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>
/// ACP session dispatcher contract: handles inbound JSON-RPC requests/notifications, hosts the
/// live sessions, and performs bounded shutdown. Implemented by <see cref="SessionManager"/>
/// (real sessions) and <see cref="ProbeSessionManager"/> (M0 probe mode).
/// </summary>
public interface IAcpSessionDispatcher : IAsyncDisposable
{
    void AttachPeer(JsonRpcPeer peer);

    Task<JsonElement> HandleRequestAsync(string method, JsonElement? parameters, CancellationToken ct);

    void HandleNotification(string method, JsonElement? parameters);

    /// <summary>Returns the live runtime for a session id (null when unknown or in probe mode).</summary>
    SessionRuntime? GetRuntime(string sessionId);

    Task ShutdownAsync(TimeSpan timeout, string reason = "eof", string kind = "normal");
}
