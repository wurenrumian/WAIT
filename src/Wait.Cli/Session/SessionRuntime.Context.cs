using System.Text;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Dialect;
using Wait.Cli.Providers;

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
        IReadOnlyList<ChatMessage> view = BuildViewMessages();
        if (_model?.Vision == false)
        {
            view = ProjectUnsupportedImages(view, out _);
        }

        return ContextTokenEstimator.Estimate(
            view,
            _systemEstimateTokens,
            ToolsEstimateTokens(),
            _context.UsageAnchor,
            _context.ContextEpoch);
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
        await _compaction.MaybeRunIdleCompactionAsync(ignoreActiveTurn: true, ct).ConfigureAwait(false);
    }

    private bool FlushIdleCore(bool ignoreActiveTurn)
    {
        if (Volatile.Read(ref _disposed) != 0 || (!ignoreActiveTurn && IsTurnActive))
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
        _compaction.CancelPreSummary(clearCache: true);
        _context.ClearAnchor();
        _svc.Trace.Log("session", "idle flush: cleared pre-summary cache and usage anchor");
        return true;
    }

    /// <summary>
    /// Idle compaction: after 300s without a model request, an idle session whose context is at least
    /// min(window, 200k) tokens triggers one idle compaction (Auto + cooldown respected).
    /// </summary>
    public async Task<bool> MaybeRunIdleCompactionAsync(CancellationToken ct = default)
    {
        // Opportunistic maintenance: only run when the turn gate is free right now; never queue
        // behind a prompt (the prompt itself runs maintenance under its own gate acquisition).
        if (Volatile.Read(ref _disposed) != 0 || !_turnGate.Wait(0, CancellationToken.None))
        {
            return false;
        }

        try
        {
            return await _compaction.MaybeRunIdleCompactionAsync(ignoreActiveTurn: false, ct).ConfigureAwait(false);
        }
        finally
        {
            _turnGate.Release();
        }
    }

    private async Task RunIdleLoopAsync()
    {
        while (!_idleCts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(IdleTickInterval, _time, _idleCts.Token).ConfigureAwait(false);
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

    /// <summary>
    /// Dedicated lock heartbeat independent of slow idle compaction; the interval is well below
    /// <see cref="SessionLock.DefaultStaleTimeout"/> / 3 so a live session never loses its lock.
    /// </summary>
    private async Task RunLockHeartbeatAsync()
    {
        if (_sessionLock is null)
        {
            return;
        }

        try
        {
            using var timer = new PeriodicTimer(LockHeartbeatInterval, _time);
            while (await timer.WaitForNextTickAsync(_idleCts.Token).ConfigureAwait(false))
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }

                _sessionLock.Refresh();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _svc.Trace.Log("warn", $"lock heartbeat failed: {ex.Message}");
        }
    }

    private void MarkActivity() => _lastActivityAt = _time.GetUtcNow();

    private void InvalidateContextAnchor() => _context.InvalidateAnchor();

    private long ToolsEstimateTokens()
    {
        if (_model?.ToolCall == false)
        {
            return 0;
        }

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

    private static IReadOnlyList<ChatMessage> AppendImageOmissionNotes(
        IReadOnlyList<ChatMessage> view,
        IReadOnlyList<ReductionEntry> evictions)
    {
        var omittedByMessage = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in evictions)
        {
            var omitted = entry.DropPartKinds?.Count(static kind =>
                kind.StartsWith(ReductionPlanner.ImageDropIndexPrefix, StringComparison.OrdinalIgnoreCase)) ?? 0;
            if (omitted <= 0 || entry.TargetEventIds is not { Count: > 0 })
            {
                continue;
            }

            foreach (var target in entry.TargetEventIds)
            {
                if (string.IsNullOrEmpty(target))
                {
                    continue;
                }

                omittedByMessage[target] = omittedByMessage.TryGetValue(target, out var existing)
                    ? existing + omitted
                    : omitted;
            }
        }

        if (omittedByMessage.Count == 0)
        {
            return view;
        }

        return view.Select(message =>
        {
            if (!omittedByMessage.TryGetValue(message.Id, out var omitted))
            {
                return message;
            }

            var parts = new List<ContentPart>(message.Parts)
            {
                new TextPart(
                    $"[image note: {omitted} image(s) omitted to fit the request limit; remaining images kept in original order]"),
            };
            return message with { Parts = parts };
        }).ToList();
    }

    private IReadOnlyList<ChatMessage> BuildViewMessages()
    {
        var storeVersion = _store.Version;
        var reductions = _store.Reductions;
        var reductionCount = reductions.Count;
        if (_context.TryGetCachedView(storeVersion, reductionCount, out var cached))
        {
            return cached;
        }

        IReadOnlyList<ChatMessage> raw = BuildRawMessages();
        var view = reductionCount == 0 ? raw : ReductionReplayer.Apply(raw, reductions);
        _context.SetCachedView(storeVersion, reductionCount, view);
        return view;
    }

    private List<ChatMessage> BuildViewMessagesWithImages(out bool sameAsBaseView)
    {
        IReadOnlyList<ChatMessage> view = BuildViewMessages();
        sameAsBaseView = true;
        var supportsImages = _model?.Vision != false;
        // Evict oldest images if a request exceeds the per-request image budget. Count both
        // user ImagePart and images attached to ToolResultPart. Text-only models do not receive
        // images, so they neither need eviction nor lose stored attachments.
        if (supportsImages)
        {
            var imageCount = 0;
            foreach (var message in view)
            {
                foreach (var part in message.Parts)
                {
                    if (part is ImagePart)
                    {
                        imageCount++;
                    }
                    else if (part is ToolResultPart { Images: { Count: > 0 } images })
                    {
                        imageCount += images.Count;
                    }
                }
            }

            if (imageCount > MaxRequestImages)
            {
                var evictions = _planner.PlanImageEviction(view, _store.Reductions, MaxRequestImages, BuildRawMessages());
                foreach (var entry in evictions)
                {
                    _store.AppendReduction(entry);
                }

                if (evictions.Count > 0)
                {
                    _context.LastReductionAt = _time.GetUtcNow();
                    InvalidateContextAnchor();
                    MarkActivity();
                    view = ReductionReplayer.Apply(BuildRawMessages(), _store.Reductions);
                    view = AppendImageOmissionNotes(view, evictions);
                    sameAsBaseView = false;
                }
            }
        }

        // Return a copy with blocked images replaced when configured (including tool-result images).
        var cfg = _svc.Config.Images!;
        if (cfg.BlockImages)
        {
            sameAsBaseView = false;
            return view.Select(m => m with
            {
                Parts = m.Parts.Select(p => p switch
                {
                    ImagePart => (ContentPart)new TextPart("[image blocked]"),
                    ToolResultPart { Images: { Count: > 0 } } result =>
                        new ToolResultPart(
                            result.CallId,
                            string.IsNullOrEmpty(result.Content)
                                ? "[image blocked]"
                                : result.Content + "\n[image blocked]",
                            result.IsError,
                            Images: null),
                    _ => p,
                }).ToList(),
            }).ToList();
        }

        if (!supportsImages)
        {
            var projected = ProjectUnsupportedImages(view, out var changed);
            if (changed)
            {
                sameAsBaseView = false;
            }

            return projected;
        }

        return view.ToList();
    }

    private const string ImageOmittedMarker = "[image omitted: model does not support images]";

    /// <summary>
    /// Sending-view projection for an explicitly non-vision model: images become text markers in
    /// the request copy only; the session store keeps the original attachments.
    /// </summary>
    private static List<ChatMessage> ProjectUnsupportedImages(IReadOnlyList<ChatMessage> view, out bool changed)
    {
        changed = false;
        var result = new List<ChatMessage>(view.Count);
        foreach (var message in view)
        {
            List<ContentPart>? parts = null;
            for (var i = 0; i < message.Parts.Count; i++)
            {
                var part = message.Parts[i];
                ContentPart replacement = part switch
                {
                    ImagePart => new TextPart(ImageOmittedMarker),
                    ToolResultPart { Images: { Count: > 0 } } toolResult => new ToolResultPart(
                        toolResult.CallId,
                        string.IsNullOrEmpty(toolResult.Content)
                            ? ImageOmittedMarker
                            : toolResult.Content + "\n" + ImageOmittedMarker,
                        toolResult.IsError,
                        Images: null),
                    _ => part,
                };
                if (!ReferenceEquals(replacement, part))
                {
                    if (parts is null)
                    {
                        parts = new List<ContentPart>(message.Parts.Count);
                        for (var k = 0; k < i; k++)
                        {
                            parts.Add(message.Parts[k]);
                        }
                    }

                    changed = true;
                }

                parts?.Add(replacement);
            }

            result.Add(parts is null ? message : message with { Parts = parts });
        }

        return result;
    }

    private List<ChatMessage> AppendRepeatToolHint(List<ChatMessage> view)
    {
        if (_repeatToolCount < 3 || _repeatToolSignature is null)
        {
            return view;
        }

        var hint = new ChatMessage(
            $"tool-repeat-{_stepCounter}",
            ChatRole.User,
            [
                new TextPart(
                    "<tool-loop-hint>Repeated identical tool call and result 3 times without new evidence. Change approach or report the blocker instead of repeating the same call.</tool-loop-hint>"),
            ]);
        var messages = new List<ChatMessage>(view.Count + 1);
        messages.AddRange(view);
        messages.Add(hint);
        return messages;
    }

    /// <summary>
    /// Appends a trailing ephemeral user message with the estimated context usage so the model can
    /// decide when to call <c>compact</c> proactively. Not persisted and not part of the usage
    /// anchor/fingerprint view, keeping prompt-cache prefixes stable.
    /// </summary>
    private List<ChatMessage> AppendContextUsageHint(List<ChatMessage> view, ResolvedModel model)
    {
        if (model.ContextWindow <= 0)
        {
            return view;
        }

        var used = EstimateCurrentContextTokens();
        var percent = Math.Clamp((int)Math.Round(used * 100.0 / model.ContextWindow), 0, 100);
        var hint = new ChatMessage(
            $"context-usage-{_stepCounter}",
            ChatRole.User,
            [new TextPart($"<context-usage>{used}/{model.ContextWindow} tokens ({percent}%)</context-usage>")]);
        var messages = new List<ChatMessage>(view.Count + 1);
        messages.AddRange(view);
        messages.Add(hint);
        return messages;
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

    private string BuildContextReport()
    {
        var systemTokens = _systemEstimateTokens;
        var toolsTokens = ToolsEstimateTokens();
        var window = _model?.ContextWindow ?? 200_000;
        var reserve = Math.Max(_svc.Config.Compaction!.ReserveMinTokens, (long)(window * _svc.Config.Compaction.ReservePercent / 100.0));
        var used = EstimateCurrentContextTokens();
        var historyTokens = Math.Max(0, used - systemTokens - toolsTokens);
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
