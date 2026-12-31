using Wait.Cli.Context;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

/// <summary>
/// Mutable per-session context state shared by the turn loop and the compaction/reduction
/// coordinator: context epoch, provider usage anchor, last model request time, replayed view cache
/// and the last reported usage snapshot. Reductions themselves live only in <see cref="SessionStore"/>.
/// </summary>
public sealed class SessionContextState
{
    private readonly Lock _viewCacheLock = new();
    private int _contextEpoch;
    private UsageAnchor? _usageAnchor;
    private DateTimeOffset? _lastModelRequestAt;
    private IReadOnlyList<ChatMessage>? _viewCache;
    private long _viewCacheStoreVersion = -1;
    private int _viewCacheReductionCount = -1;
    private long _lastSentUsageUsed = -1;
    private long _lastSentUsageSize = -1;
    private List<MessageFingerprint>? _lastRequestFingerprints;
    private int _lastRequestEpoch = -1;
    private long? _lastAutoReductionSavedTokens;
    private DateTimeOffset? _lastReductionAt;
    private bool _modelOrSystemChanged;

    public int ContextEpoch => Volatile.Read(ref _contextEpoch);

    public UsageAnchor? UsageAnchor
    {
        get => Volatile.Read(ref _usageAnchor);
        set => Volatile.Write(ref _usageAnchor, value);
    }

    public DateTimeOffset? LastModelRequestAt
    {
        get => _lastModelRequestAt;
        set => _lastModelRequestAt = value;
    }

    public List<MessageFingerprint>? LastRequestFingerprints
    {
        get => _lastRequestFingerprints;
        set => _lastRequestFingerprints = value;
    }

    public int LastRequestEpoch
    {
        get => _lastRequestEpoch;
        set => _lastRequestEpoch = value;
    }

    public long? LastAutoReductionSavedTokens
    {
        get => _lastAutoReductionSavedTokens;
        set => _lastAutoReductionSavedTokens = value;
    }

    public DateTimeOffset? LastReductionAt
    {
        get => _lastReductionAt;
        set => _lastReductionAt = value;
    }

    public bool ModelOrSystemChanged
    {
        get => _modelOrSystemChanged;
        set => _modelOrSystemChanged = value;
    }

    /// <summary>
    /// Invalidates any provider usage anchor and cached estimates after compaction, reduction,
    /// image eviction or a model/system switch.
    /// </summary>
    public void InvalidateAnchor()
    {
        Interlocked.Increment(ref _contextEpoch);
        Volatile.Write(ref _usageAnchor, null);
    }

    /// <summary>Idle flush: drops the stale anchor and cached request fingerprints without bumping the epoch.</summary>
    public void ClearAnchor()
    {
        Volatile.Write(ref _usageAnchor, null);
        _lastRequestFingerprints = null;
    }

    public bool TryGetCachedView(long storeVersion, int reductionCount, out IReadOnlyList<ChatMessage> view)
    {
        lock (_viewCacheLock)
        {
            if (_viewCache is not null
                && _viewCacheStoreVersion == storeVersion
                && _viewCacheReductionCount == reductionCount)
            {
                view = _viewCache;
                return true;
            }
        }

        view = [];
        return false;
    }

    public void SetCachedView(long storeVersion, int reductionCount, IReadOnlyList<ChatMessage> view)
    {
        lock (_viewCacheLock)
        {
            _viewCache = view;
            _viewCacheStoreVersion = storeVersion;
            _viewCacheReductionCount = reductionCount;
        }
    }

    /// <summary>Returns false when the same usage snapshot was already reported.</summary>
    public bool TryMarkUsageSent(long used, long size)
    {
        if (used == _lastSentUsageUsed && size == _lastSentUsageSize)
        {
            return false;
        }

        _lastSentUsageUsed = used;
        _lastSentUsageSize = size;
        return true;
    }
}
