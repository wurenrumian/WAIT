using System.Collections.Concurrent;

namespace Wait.Cli.Runtime;

/// <summary>
/// Manages interactive or policy-driven permission approvals outside ACP. When in
/// <see cref="RuntimePermissionMode.Interactive"/> mode without a custom callback, requests are
/// published onto <see cref="RuntimeEventHub"/> and suspended until resolved via the control plane.
/// </summary>
public sealed class PendingPermissionBroker
{
    private static readonly HashSet<string> ValidDecisions = new(StringComparer.OrdinalIgnoreCase)
    {
        "allow_once",
        "allow_always",
        "reject_once",
        "reject_always",
        "cancelled",
    };

    private readonly RuntimePermissionMode _mode;
    private readonly RuntimeEventHub _events;
    private readonly Func<PendingPermissionDto, CancellationToken, Task<string>>? _interactiveHandler;
    private readonly ConcurrentDictionary<string, PendingEntry> _pending = new(StringComparer.Ordinal);
    private long _nextRequestId;

    public PendingPermissionBroker(
        RuntimePermissionMode mode,
        RuntimeEventHub events,
        Func<PendingPermissionDto, CancellationToken, Task<string>>? interactiveHandler = null)
    {
        _mode = mode;
        _events = events;
        _interactiveHandler = interactiveHandler;
    }

    public int PendingCount => _pending.Count;

    public IReadOnlyList<PendingPermissionDto> ListForSession(string sessionId) =>
        _pending.Values
            .Where(e => string.Equals(e.Dto.SessionId, sessionId, StringComparison.Ordinal))
            .Select(static e => e.Dto)
            .ToArray();

    public async Task<string> RequestAsync(
        string sessionId,
        string toolCallId,
        string? title,
        string? kind,
        string? summary,
        IReadOnlyList<string> options,
        CancellationToken ct)
    {
        if (_mode == RuntimePermissionMode.AllowAll)
        {
            return "allow_once";
        }

        if (_mode == RuntimePermissionMode.DenyAsk)
        {
            return "reject_once";
        }

        var requestId = "perm-" + Interlocked.Increment(ref _nextRequestId);
        var dto = new PendingPermissionDto
        {
            RequestId = requestId,
            SessionId = sessionId,
            ToolCallId = toolCallId,
            Title = title,
            Kind = kind,
            Summary = summary,
            Options = options,
        };

        if (_interactiveHandler is not null)
        {
            _events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = "permission_request",
                RequestId = requestId,
                ToolCallId = toolCallId,
                Title = title,
                Kind = kind,
                Summary = summary,
                Options = options,
            });
            var decision = NormalizeDecision(await _interactiveHandler(dto, ct).ConfigureAwait(false));
            _events.Publish(new RuntimeEvent
            {
                SessionId = sessionId,
                Type = "permission_resolved",
                RequestId = requestId,
                Decision = decision,
            });
            return decision;
        }

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var entry = new PendingEntry(dto, tcs);
        _pending[requestId] = entry;

        _events.Publish(new RuntimeEvent
        {
            SessionId = sessionId,
            Type = "permission_request",
            RequestId = requestId,
            ToolCallId = toolCallId,
            Title = title,
            Kind = kind,
            Summary = summary,
            Options = options,
        });

        using var reg = ct.Register(() =>
        {
            if (_pending.TryRemove(requestId, out var removed))
            {
                removed.Tcs.TrySetResult("cancelled");
                _events.Publish(new RuntimeEvent
                {
                    SessionId = sessionId,
                    Type = "permission_resolved",
                    RequestId = requestId,
                    Decision = "cancelled",
                });
            }
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    public bool TryResolve(string sessionId, string requestId, string decision)
    {
        if (string.IsNullOrWhiteSpace(requestId) || !ValidDecisions.Contains(decision.Trim()))
        {
            return false;
        }

        if (!_pending.TryGetValue(requestId, out var entry) ||
            !string.Equals(entry.Dto.SessionId, sessionId, StringComparison.Ordinal))
        {
            return false;
        }

        if (!_pending.TryRemove(requestId, out _))
        {
            return false;
        }

        var normalized = NormalizeDecision(decision);
        if (!entry.Tcs.TrySetResult(normalized))
        {
            return false;
        }

        _events.Publish(new RuntimeEvent
        {
            SessionId = sessionId,
            Type = "permission_resolved",
            RequestId = requestId,
            Decision = normalized,
        });
        return true;
    }

    public void CancelForSession(string sessionId)
    {
        foreach (var (requestId, entry) in _pending)
        {
            if (!string.Equals(entry.Dto.SessionId, sessionId, StringComparison.Ordinal))
            {
                continue;
            }

            if (_pending.TryRemove(requestId, out _))
            {
                entry.Tcs.TrySetResult("cancelled");
                _events.Publish(new RuntimeEvent
                {
                    SessionId = sessionId,
                    Type = "permission_resolved",
                    RequestId = requestId,
                    Decision = "cancelled",
                });
            }
        }
    }

    public void CancelAll()
    {
        foreach (var (requestId, entry) in _pending)
        {
            if (_pending.TryRemove(requestId, out _))
            {
                entry.Tcs.TrySetResult("cancelled");
            }
        }
    }

    public static bool IsValidDecision(string? decision) =>
        !string.IsNullOrWhiteSpace(decision) && ValidDecisions.Contains(decision.Trim());

    private static string NormalizeDecision(string? decision)
    {
        if (string.IsNullOrWhiteSpace(decision))
        {
            return "cancelled";
        }

        var trimmed = decision.Trim().ToLowerInvariant();
        return ValidDecisions.Contains(trimmed) ? trimmed : "reject_once";
    }

    private sealed record PendingEntry(PendingPermissionDto Dto, TaskCompletionSource<string> Tcs);
}
