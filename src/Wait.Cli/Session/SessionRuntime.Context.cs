using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Dialect;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Tools;
using Wait.Cli.Tools.CodeMode;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

public sealed partial class SessionRuntime
{
    // ---------------- context estimation / idle maintenance ----------------

    /// <summary>
    /// Current prompt token estimate: latest provider usage anchor plus estimated appended messages,
    /// or the full heuristic estimate when no valid anchor exists.
    /// </summary>
    public long EstimateCurrentContextTokens()
    {
        var view = BuildViewMessages();
        return ContextTokenEstimator.Estimate(view, _systemEstimateTokens, ToolsEstimateTokens(), _usageAnchor, _contextEpoch);
    }

    /// <summary>
    /// Idle flush: after 30 minutes without activity on an idle session, drop the pre-summary cache
    /// and the stale usage anchor so the next turn recomputes its estimate from scratch.
    /// </summary>
    public bool MaybeFlushIdle() => FlushIdleCore(ignoreActiveTurn: false);

    /// <summary>Entry-point maintenance run by the manager after taking the turn lock but before the turn starts.</summary>
    public async Task RunPreTurnMaintenanceAsync(CancellationToken ct)
    {
        FlushIdleCore(ignoreActiveTurn: true);
        await RunIdleCompactionCoreAsync(ignoreActiveTurn: true, ct).ConfigureAwait(false);
    }

    private bool FlushIdleCore(bool ignoreActiveTurn)
    {
        if (_disposed || (!ignoreActiveTurn && IsTurnActive))
        {
            return false;
        }

        var now = _time.GetUtcNow();
        if (now - _lastActivityAt < IdleFlushTimeout)
        {
            return false;
        }

        if (_lastFlushActivityAt == _lastActivityAt)
        {
            return false;
        }

        _lastFlushActivityAt = _lastActivityAt;
        CancelPreSummary(clearCache: true);
        _usageAnchor = null;
        _lastRequestFingerprints = null;
        _svc.Trace.Log("session", "idle flush: cleared pre-summary cache and usage anchor");
        return true;
    }

    /// <summary>
    /// Idle compaction: after 300s without a model request, an idle session whose context is at least
    /// min(window, 200k) tokens triggers one idle compaction (Auto + cooldown respected).
    /// </summary>
    public Task<bool> MaybeRunIdleCompactionAsync(CancellationToken ct = default) =>
        RunIdleCompactionCoreAsync(ignoreActiveTurn: false, ct);

    private async Task<bool> RunIdleCompactionCoreAsync(bool ignoreActiveTurn, CancellationToken ct)
    {
        if (_disposed || (!ignoreActiveTurn && IsTurnActive))
        {
            return false;
        }

        var cfg = _svc.Config.Compaction!;
        if (!cfg.Auto)
        {
            return false;
        }

        var model = _model;
        if (model is null || model.ContextWindow <= 0)
        {
            return false;
        }

        if (_autoCompactCooldown > 0)
        {
            return false;
        }

        if (_lastModelRequestAt is not { } last)
        {
            return false;
        }

        var now = _time.GetUtcNow();
        if (now - last < IdleCompactTimeout || _lastIdleCompactRequestAt == last)
        {
            return false;
        }

        var threshold = Math.Min(model.ContextWindow, IdleCompactThresholdTokens);
        if (EstimateCurrentContextTokens() < threshold)
        {
            return false;
        }

        _lastIdleCompactRequestAt = last;
        try
        {
            var outcome = await CompactCoreAsync(
                manual: false,
                focus: null,
                method: "idle",
                allowPreSummaryCache: true,
                ct).ConfigureAwait(false);
            _svc.Trace.Log("context", $"idle compaction: applied={outcome.Applied}");
            return outcome.Applied;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _svc.Trace.Log("context", $"idle compaction failed: {ex.Message}");
            _autoCompactCooldown = AutoCompactCooldownSteps;
            return false;
        }
    }

    private async Task RunIdleLoopAsync()
    {
        while (!_idleCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(IdleTickInterval, _time, _idleCts.Token).ConfigureAwait(false);
                _sessionLock?.Refresh();
                MaybeFlushIdle();
                await MaybeRunIdleCompactionAsync(_idleCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _svc.Trace.Log("warn", $"idle maintenance failed: {ex.Message}");
            }
        }
    }

    private void MarkActivity() => _lastActivityAt = _time.GetUtcNow();

    private void InvalidateContextAnchor()
    {
        _contextEpoch++;
        _usageAnchor = null;
    }

    private long ToolsEstimateTokens()
    {
        if (_toolsEstimateTokens < 0)
        {
            _toolsEstimateTokens = TokenEstimator.Estimate(FormatToolsForEstimate());
        }

        return _toolsEstimateTokens;
    }

    private long SystemAndToolsTokens() => _systemEstimateTokens + ToolsEstimateTokens();

    // ---------------- context management ----------------

    private List<ChatMessage> BuildRawMessages()
    {
        // Compaction (summary + kept tail) is applied by the store while replaying the log.
        return [.. _store.BuildRawMessages()];
    }

    private IReadOnlyList<ChatMessage> BuildViewMessages()
    {
        var storeVersion = _store.Version;
        var reductionCount = _reductions.Count;
        lock (_viewCacheLock)
        {
            if (_viewCache is not null
                && _viewCacheStoreVersion == storeVersion
                && _viewCacheReductionCount == reductionCount)
            {
                return _viewCache;
            }
        }

        IReadOnlyList<ChatMessage> raw = BuildRawMessages();
        var view = reductionCount == 0 ? raw : ReductionReplayer.Apply(raw, _reductions);
        lock (_viewCacheLock)
        {
            _viewCache = view;
            _viewCacheStoreVersion = storeVersion;
            _viewCacheReductionCount = reductionCount;
        }

        return view;
    }

    private List<ChatMessage> BuildViewMessagesWithImages()
    {
        IReadOnlyList<ChatMessage> view = BuildViewMessages();
        // Evict oldest images if a request exceeds the per-request image budget.
        var images = view.SelectMany(m => m.Parts.OfType<ImagePart>()).ToList();
        if (images.Count > MaxRequestImages)
        {
            var evictions = _planner.PlanImageEviction(view, _reductions, MaxRequestImages);
            foreach (var entry in evictions)
            {
                _store.AppendReduction(entry);
                _reductions.Add(entry);
            }

            if (evictions.Count > 0)
            {
                _lastReductionAt = _time.GetUtcNow();
                InvalidateContextAnchor();
                MarkActivity();
                view = ReductionReplayer.Apply(BuildRawMessages(), _reductions);
            }
        }

        // Return a copy with blocked images replaced when configured.
        var cfg = _svc.Config.Images!;
        if (cfg.BlockImages)
        {
            return view.Select(m => m with
            {
                Parts = m.Parts.Select(p => p is ImagePart ? (ContentPart)new TextPart("[image blocked]") : p).ToList(),
            }).ToList();
        }

        return view.ToList();
    }

    private List<ImagePart> PrepareImagesForStorage(IReadOnlyList<ImagePart> images)
    {
        var prepared = _images.Prepare(images, out var warning);
        if (warning is not null)
        {
            _svc.Trace.Log("images", warning);
        }

        return prepared?.ToList() ?? [];
    }

    private static List<SessionImage>? ToSessionImages(IReadOnlyList<ImagePart>? images)
    {
        if (images is null || images.Count == 0)
        {
            return null;
        }

        return images.Select(i => new SessionImage
        {
            MimeType = i.MimeType,
            DataBase64 = Convert.ToBase64String(i.Data),
        }).ToList();
    }

    private string BuildContextReport()
    {
        var view = BuildViewMessages();
        var historyTokens = TokenEstimator.EstimateMessages(view);
        var systemTokens = _systemEstimateTokens;
        var toolsTokens = ToolsEstimateTokens();
        var window = _model?.ContextWindow ?? 200_000;
        var reserve = Math.Max(_svc.Config.Compaction!.ReserveMinTokens, (long)(window * _svc.Config.Compaction.ReservePercent / 100.0));
        var used = systemTokens + historyTokens + toolsTokens;
        var free = Math.Max(0, window - used - reserve);

        return _svc.Dialect.FormatContextReport(window, [
            new ContextCategory("System", systemTokens),
            new ContextCategory("Tools", toolsTokens),
            new ContextCategory("Messages", historyTokens),
            new ContextCategory("Auto-compact buf", reserve),
            new ContextCategory("Free", free),
        ]);
    }

    private string FormatToolsForEstimate()
    {
        var sb = new StringBuilder();
        foreach (var spec in _registry.ToSpecs())
        {
            sb.Append(spec.Name).Append(':').Append(spec.Description).Append(spec.ParametersJsonSchema);
        }

        return sb.ToString();
    }
}
