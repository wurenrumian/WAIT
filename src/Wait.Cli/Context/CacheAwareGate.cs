namespace Wait.Cli.Context;

/// <summary>Inputs for deciding whether an automatic history-prefix rewrite may run now.</summary>
public sealed record CacheGateInput(
    DateTimeOffset Now,
    DateTimeOffset? LastModelRequestAt,
    bool ModelOrSystemChanged,
    long CurrentTokens,
    long ContextWindow,
    DateTimeOffset? LastReductionAt,
    long? LastReductionSavedTokens = null,
    long? PlannedSavingsTokens = null);

/// <summary>
/// Cache-aware gate for layer-3 automatic reductions. Returns true (cold) only when rewriting the
/// already-sent history prefix will not invalidate a live prompt cache or thrash a just-reduced prefix.
/// </summary>
public sealed class CacheAwareGate
{
    /// <summary>Default minimum token saving for an automatic reduction to be worth breaking the prompt cache.</summary>
    public const long MinReductionSavingTokens = 8000;

    /// <summary>Fraction of the context window at which automatic maintenance is allowed to ignore the cache cooldown.</summary>
    public const double NearLimitRatio = 0.85;

    private static readonly TimeSpan DefaultTtl = TimeSpan.FromMinutes(5);

    private readonly TimeSpan _ttl;
    private readonly long _minSavingTokens;

    public CacheAwareGate(TimeSpan? ttl = null, long? minSavingTokens = null)
    {
        _ttl = ttl ?? DefaultTtl;
        _minSavingTokens = Math.Max(0, minSavingTokens ?? MinReductionSavingTokens);
    }

    public bool ShouldRunAuto(CacheGateInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        // A tiny rewrite breaks the cached prefix without meaningfully shrinking the window.
        if (input.PlannedSavingsTokens is { } planned && planned < _minSavingTokens)
        {
            return false;
        }

        var nearLimit = NearLimitRatio * input.ContextWindow;

        // A model/system switch or approaching the context limit forces a cold (allowed) run. This
        // must outrank the low-yield cooldown: one small earlier reduction must never lock out a
        // model switch or let the window approach overflow.
        if (input.ModelOrSystemChanged || input.CurrentTokens >= nearLimit)
        {
            return true;
        }

        // A fresh reduction starts a cooldown: don't fragment the window with back-to-back rewrites.
        // The low-yield ("saved too little") guard is bounded by the same TTL, so it expires instead
        // of permanently disabling automatic reduction.
        if (input.LastReductionAt is { } reduced && input.Now - reduced < _ttl)
        {
            if (input.LastReductionSavedTokens is { } saved && saved < _minSavingTokens)
            {
                return false;
            }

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

/// <summary>Stable identity + content digest of one message in a request view.</summary>
public readonly record struct MessageFingerprint(string Id, long Hash);

/// <summary>
/// Per-turn prompt-cache suffix guard: automatic reductions may only rewrite history when the
/// previous request's prefix is no longer intact (or context/model/system changed). Pure appends
/// keep the cached prefix hot and skip automatic reduction.
/// </summary>
public static class CacheSuffixGuard
{
    public static List<MessageFingerprint> Fingerprint(IReadOnlyList<Providers.ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var result = new List<MessageFingerprint>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            var message = messages[i];
            result.Add(new MessageFingerprint(message.Id, HashMessage(message)));
        }

        return result;
    }

    public static int CommonPrefixLength(
        IReadOnlyList<MessageFingerprint> previous,
        IReadOnlyList<MessageFingerprint> current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        var max = Math.Min(previous.Count, current.Count);
        var i = 0;
        while (i < max && previous[i] == current[i])
        {
            i++;
        }

        return i;
    }

    /// <summary>
    /// True when an automatic reduction may run: no prior request, context/model/system changed, or
    /// the prior request's message prefix is no longer a prefix of the current view. False for a
    /// pure suffix append with unchanged context.
    /// </summary>
    public static bool AllowsAutoReduction(
        IReadOnlyList<MessageFingerprint>? lastRequest,
        IReadOnlyList<MessageFingerprint> current,
        bool contextChanged)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (contextChanged || lastRequest is null || lastRequest.Count == 0)
        {
            return true;
        }

        if (current.Count < lastRequest.Count)
        {
            return true;
        }

        return CommonPrefixLength(lastRequest, current) < lastRequest.Count;
    }

    private static long HashMessage(Providers.ChatMessage message)
    {
        unchecked
        {
            ulong hash = 14695981039346656037UL;
            hash = Mix(hash, message.Id);
            hash = MixByte(hash, (byte)message.Role);
            var parts = message.Parts;
            hash = MixByte(hash, (byte)parts.Count);
            for (var i = 0; i < parts.Count; i++)
            {
                switch (parts[i])
                {
                    case Providers.TextPart text:
                        hash = MixByte(hash, 1);
                        hash = Mix(hash, text.Text);
                        break;
                    case Providers.ThinkingPart thinking:
                        hash = MixByte(hash, 2);
                        hash = Mix(hash, thinking.Text);
                        hash = Mix(hash, thinking.Signature);
                        hash = Mix(hash, thinking.EncryptedData);
                        break;
                    case Providers.ImagePart image:
                        hash = MixByte(hash, 3);
                        hash = Mix(hash, image.MimeType);
                        hash = Mix(hash, image.Ref);
                        // A content-addressed Ref (sha256) identifies the bytes; hashing megabytes
                        // of image data every step would defeat the cache-suffix guard's purpose.
                        if (image.Ref is null)
                        {
                            hash = MixBytes(hash, image.Data);
                        }

                        break;
                    case Providers.ToolUsePart use:
                        hash = MixByte(hash, 4);
                        hash = Mix(hash, use.CallId);
                        hash = Mix(hash, use.Name);
                        hash = Mix(hash, use.ArgumentsJson);
                        break;
                    case Providers.ToolResultPart result:
                        hash = MixByte(hash, 5);
                        hash = Mix(hash, result.CallId);
                        hash = Mix(hash, result.Content);
                        hash = MixByte(hash, result.IsError ? (byte)1 : (byte)0);
                        hash = MixByte(hash, (byte)(result.Images?.Count ?? 0));
                        if (result.Images is { } images)
                        {
                            foreach (var image in images)
                            {
                                hash = Mix(hash, image.MimeType);
                                hash = Mix(hash, image.Ref);
                                if (image.Ref is null)
                                {
                                    hash = MixBytes(hash, image.Data);
                                }
                            }
                        }

                        break;
                    default:
                        hash = MixByte(hash, 0);
                        break;
                }
            }

            return (long)hash;
        }
    }

    private static ulong MixByte(ulong hash, byte value)
    {
        unchecked
        {
            return (hash ^ value) * 1099511628211UL;
        }
    }

    private static ulong Mix(ulong hash, string? text)
    {
        unchecked
        {
            var h = hash;
            if (text is null)
            {
                return (h ^ 0xFF) * 1099511628211UL;
            }

            foreach (var c in text)
            {
                h ^= (byte)c;
                h *= 1099511628211UL;
                h ^= (byte)(c >> 8);
                h *= 1099511628211UL;
            }

            h ^= 0xFE;
            h *= 1099511628211UL;
            return h;
        }
    }

    private static ulong MixBytes(ulong hash, byte[]? bytes)
    {
        unchecked
        {
            var h = hash;
            if (bytes is null)
            {
                return MixByte(h, 0xFF);
            }

            h = MixByte(h, (byte)(bytes.Length & 0xFF));
            for (var i = 0; i < bytes.Length; i++)
            {
                h ^= bytes[i];
                h *= 1099511628211UL;
            }

            return h;
        }
    }
}
