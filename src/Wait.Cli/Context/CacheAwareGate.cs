namespace Wait.Cli.Context;

/// <summary>Inputs for deciding whether an automatic history-prefix rewrite may run now.</summary>
public sealed record CacheGateInput(
    DateTimeOffset Now,
    DateTimeOffset? LastModelRequestAt,
    bool ModelOrSystemChanged,
    long CurrentTokens,
    long ContextWindow,
    DateTimeOffset? LastReductionAt);

/// <summary>
/// Cache-aware gate for layer-3 automatic reductions. Returns true (cold) only when rewriting the
/// already-sent history prefix will not invalidate a live prompt cache or thrash a just-reduced prefix.
/// </summary>
public sealed class CacheAwareGate
{
    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);

    private readonly TimeSpan _ttl;

    public CacheAwareGate(TimeSpan? ttl = null)
    {
        _ttl = ttl ?? DefaultTtl;
    }

    public bool ShouldRunAuto(CacheGateInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var nearLimit = 0.85 * input.ContextWindow;

        // A model/system switch or approaching the context limit forces a cold (allowed) run.
        if (input.ModelOrSystemChanged || input.CurrentTokens >= nearLimit)
        {
            return true;
        }

        // A fresh reduction starts a cooldown: don't fragment the window with back-to-back rewrites.
        if (input.LastReductionAt is { } reduced && input.Now - reduced < _ttl)
        {
            return false;
        }

        // Never requested yet, or the cache TTL has expired: cold.
        if (input.LastModelRequestAt is not { } last || input.Now - last >= _ttl)
        {
            return true;
        }

        // Recent request, same model/system, below the limit: hot, keep the prefix intact.
        return false;
    }
}
