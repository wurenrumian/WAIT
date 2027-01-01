using System.Diagnostics;
using System.Text;
using Wait.Cli.Context;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

/// <summary>
/// Context maintenance collaborator: cache-gated automatic reductions, auto/idle/manual/overflow
/// compaction with background pre-summary, and the overflow/missing-output recovery plans.
/// </summary>
public sealed class CompactionCoordinator : ICompactionCoordinator
{
    private const int AutoCompactCooldownSteps = 3;
    private static readonly TimeSpan IdleCompactTimeout = TimeSpan.FromSeconds(300);
    private const long IdleCompactThresholdTokens = 200_000;

    private readonly CompactionDependencies _deps;
    private int _autoCompactCooldown;
    private DateTimeOffset? _lastIdleCompactRequestAt;

    private readonly Lock _preSummaryGate = new();
    private int _preSummaryGeneration;
    private CancellationTokenSource? _preSummaryCts;
    private Task? _preSummaryTask;
    private PreSummaryCache? _preSummaryCache;
    private int _disposed;
    private int _disposeStarted;

    private sealed record CompactionPlan(
        IReadOnlyList<ChatMessage> SummarizedMessages,
        IReadOnlyList<ChatMessage> MainMessages,
        IReadOnlyList<ChatMessage> TurnPrefixMessages,
        IReadOnlyList<ChatMessage> TailMessages,
        IReadOnlyList<string> SummarizedIds,
        long TokensBefore,
        string? FirstKeptEntryId,
        bool IsSplitTurn,
        int TurnStartIndex,
        string? PreviousSummary,
        string? PreviousNotes);

    private sealed record SummaryCallResult(string Text, SessionUsage Usage, long DurationMs);

    private sealed record PreSummaryCache(
        string SummaryText,
        IReadOnlyList<string> TargetEventIds,
        long TokensBefore,
        string ModelId,
        SessionUsage Usage,
        long DurationMs);

    public CompactionCoordinator(CompactionDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _deps = dependencies;
    }

    private CompactionConfig Config => _deps.Config;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0 || _deps.IsDisposed();

    /// <summary>
    /// Runs the automatic reduction pass for the current step. Returns the fingerprints of the
    /// inspected view when the view is unchanged (so the caller can reuse them for the request),
    /// or null once a rewrite changed the view.
    /// </summary>
    public async Task<List<MessageFingerprint>?> MaybeAutoReduceAsync(SessionContextState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);
        var model = _deps.CurrentModel();
        if (model is null)
        {
            return null;
        }

        var cfg = Config;
        var window = model.ContextWindow;
        var trigger = ComputeAutoCompactTrigger(cfg, window);
        var view = _deps.BuildViewMessages();

        // Prompt-cache suffix guard: pure appends keep the cached prefix hot; only a changed
        // prefix / context epoch (compaction, reduction, image eviction, model/system switch) allows
        // an automatic rewrite.
        var currentFingerprints = CacheSuffixGuard.Fingerprint(view);
        var contextChanged = state.ModelOrSystemChanged || state.LastRequestEpoch != state.ContextEpoch;
        if (!CacheSuffixGuard.AllowsAutoReduction(state.LastRequestFingerprints, currentFingerprints, contextChanged))
        {
            return currentFingerprints;
        }

        var currentTokens = ContextTokenEstimator.Estimate(
            view,
            _deps.SystemEstimateTokens(),
            _deps.ToolsEstimateTokens(),
            state.UsageAnchor,
            state.ContextEpoch);
        var nearLimit = currentTokens >= trigger * 0.9;
        // Pure in-memory planning first: overflow logs are only materialized once the cache gate
        // allows the rewrite, so a hot cache never leaks orphan local://N.log files.
        var plan = _deps.Planner.ComputeAutoPlan(view, _deps.Store.Reductions, window, nearLimit);
        if (plan.Entries.Count == 0)
        {
            return currentFingerprints;
        }

        var plannedSavings = plan.TotalSavingsTokens;
        var gateInput = new CacheGateInput(
            _deps.Time.GetUtcNow(),
            state.LastModelRequestAt,
            state.ModelOrSystemChanged,
            currentTokens,
            window,
            state.LastReductionAt,
            state.LastAutoReductionSavedTokens,
            plannedSavings);
        if (!_deps.Gate.ShouldRunAuto(gateInput))
        {
            return currentFingerprints;
        }

        var planned = _deps.Planner.MaterializeOverflow(plan);
        foreach (var entry in planned)
        {
            _deps.Store.AppendReduction(entry);
        }

        if (planned.Count > 0)
        {
            state.LastReductionAt = _deps.Time.GetUtcNow();
            state.LastAutoReductionSavedTokens = plannedSavings;
            state.InvalidateAnchor();
            _deps.MarkActivity();
            _deps.Trace.Log("context", $"auto reduction: {planned.Count} entries");
            await _deps.SendUsageUpdateAsync(true, ct).ConfigureAwait(false);
            return null;
        }

        return currentFingerprints;
    }

    public async Task<bool> TryAutoCompactAsync(ResolvedModel model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        var cfg = Config;
        if (!cfg.Auto || model.ContextWindow <= 0)
        {
            return false;
        }

        if (_autoCompactCooldown > 0)
        {
            _autoCompactCooldown--;
            _deps.Trace.Log("context", $"auto-compact skipped: cooldown ({_autoCompactCooldown} remaining)");
            return false;
        }

        var trigger = ComputeAutoCompactTrigger(cfg, model.ContextWindow);
        var tokens = _deps.EstimateContextTokens();
        if (tokens < trigger)
        {
            return false;
        }

        var outcome = await CompactCoreAsync(
            manual: false,
            options: new CompactionOptions(),
            method: "auto",
            allowPreSummaryCache: true,
            ct).ConfigureAwait(false);
        return outcome.Applied;
    }

    public async Task<bool> MaybeRunIdleCompactionAsync(bool ignoreActiveTurn, CancellationToken ct)
    {
        if (IsDisposed || (!ignoreActiveTurn && _deps.IsTurnActive()))
        {
            return false;
        }

        var cfg = Config;
        if (!cfg.Auto)
        {
            return false;
        }

        var model = _deps.CurrentModel();
        if (model is null || model.ContextWindow <= 0)
        {
            return false;
        }

        if (_autoCompactCooldown > 0)
        {
            return false;
        }

        if (_deps.State.LastModelRequestAt is not { } last)
        {
            return false;
        }

        var now = _deps.Time.GetUtcNow();
        if (now - last < IdleCompactTimeout || _lastIdleCompactRequestAt == last)
        {
            return false;
        }

        var threshold = Math.Min(model.ContextWindow, IdleCompactThresholdTokens);
        if (_deps.EstimateContextTokens() < threshold)
        {
            return false;
        }

        _lastIdleCompactRequestAt = last;
        try
        {
            var outcome = await CompactCoreAsync(
                manual: false,
                options: new CompactionOptions(),
                method: "idle",
                allowPreSummaryCache: true,
                ct).ConfigureAwait(false);
            _deps.Trace.Log("context", $"idle compaction: applied={outcome.Applied}");
            return outcome.Applied;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _deps.Trace.Log("context", $"idle compaction failed: {ex.Message}");
            _autoCompactCooldown = AutoCompactCooldownSteps;
            return false;
        }
    }

    public Task<CompactionOutcome> CompactAsync(CompactionTrigger trigger, CancellationToken ct) =>
        CompactAsync(trigger, focus: null, ct);

    public Task<CompactionOutcome> CompactAsync(CompactionTrigger trigger, string? focus, CancellationToken ct) =>
        CompactAsync(trigger, new CompactionOptions(Focus: focus), ct);

    public Task<CompactionOutcome> CompactAsync(CompactionTrigger trigger, CompactionOptions options, CancellationToken ct)
    {
        var (manual, method, allowPreSummaryCache) = trigger switch
        {
            CompactionTrigger.Auto => (false, "auto", true),
            CompactionTrigger.Idle => (false, "idle", true),
            CompactionTrigger.Manual => (true, "manual", false),
            CompactionTrigger.Overflow => (false, "overflow", false),
            CompactionTrigger.Incomplete => (false, "incomplete", false),
            CompactionTrigger.Agent => (false, "agent", false),
            _ => (false, "auto", true),
        };
        return CompactCoreAsync(manual, options, method, allowPreSummaryCache, ct);
    }

    public void SchedulePreSummaryIfEligible(SessionContextState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var cfg = Config;
        if (!cfg.Auto || !cfg.PreSummary || IsDisposed)
        {
            return;
        }

        var model = _deps.CurrentModel();
        if (model is null)
        {
            return;
        }

        var provider = _deps.Catalog.ProviderFor(model);
        if (provider is null)
        {
            return;
        }

        var trigger = ComputeAutoCompactTrigger(cfg, model.ContextWindow);
        var warm = (long)Math.Ceiling(trigger * EffectivePreSummaryPercent(cfg));
        var tokens = _deps.EstimateContextTokens();
        if (tokens < warm)
        {
            return;
        }

        var plan = BuildCompactionPlan(manual: false, out var planError);
        if (plan is null)
        {
            if (planError is not null)
            {
                _deps.Trace.Log("context", $"pre-summary skipped: {planError}");
            }

            return;
        }

        CancellationTokenSource? previousCts = null;
        Task? previousTask = null;
        lock (_preSummaryGate)
        {
            if (IsDisposed)
            {
                return;
            }

            if (_preSummaryCache is not null &&
                _preSummaryCache.TargetEventIds.SequenceEqual(plan.SummarizedIds, StringComparer.Ordinal))
            {
                return;
            }

            _preSummaryGeneration++;
            var generation = _preSummaryGeneration;
            previousCts = _preSummaryCts;
            previousTask = _preSummaryTask;
            _preSummaryCts = null;
            _preSummaryCache = null;
            var cts = new CancellationTokenSource();
            _preSummaryCts = cts;
            _preSummaryTask = Task.Run(async () =>
            {
                // Chain any still-running earlier pre-summary so DisposeAsync waits for both.
                if (previousTask is not null)
                {
                    try
                    {
                        await previousTask.ConfigureAwait(false);
                    }
                    catch
                    {
                    }
                }

                await RunPreSummaryAsync(generation, model, provider, plan, cts).ConfigureAwait(false);
            });
        }

        if (previousCts is not null)
        {
            try
            {
                previousCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public void CancelPreSummary(bool clearCache)
    {
        CancellationTokenSource? cts;
        lock (_preSummaryGate)
        {
            _preSummaryGeneration++;
            cts = _preSummaryCts;
            _preSummaryCts = null;
            if (clearCache)
            {
                _preSummaryCache = null;
            }
        }

        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
        {
            return;
        }

        Task? preSummaryTask;
        CancellationTokenSource? preSummaryCts;
        lock (_preSummaryGate)
        {
            Volatile.Write(ref _disposed, 1);
            _preSummaryGeneration++;
            preSummaryCts = _preSummaryCts;
            _preSummaryCts = null;
            preSummaryTask = _preSummaryTask;
            _preSummaryTask = null;
            _preSummaryCache = null;
        }

        if (preSummaryCts is not null)
        {
            try
            {
                preSummaryCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (preSummaryTask is not null)
        {
            try
            {
                await preSummaryTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
            }
            catch
            {
                // Background pre-summary never throws; bounded wait only.
            }
        }
    }

    private static long ComputeAutoCompactTrigger(CompactionConfig cfg, long window) =>
        Math.Min(cfg.MaxTokens, window - Math.Max(cfg.ReserveMinTokens, (long)(window * cfg.ReservePercent / 100.0)));

    private static double EffectivePreSummaryPercent(CompactionConfig cfg) =>
        cfg.PreSummaryAtPercent > 0 ? Math.Min(cfg.PreSummaryAtPercent, 1.0) : 0.8;

    /// <summary>
    /// Effective keepRecentTokens bounded so a compacted view lands inside the 0.8*trigger band:
    /// min(KeepRecentTokens, max(1, floor(0.8*trigger) - reserveFloor)), using floor(band/2) when
    /// band &lt;= reserveFloor. reserveFloor = min(reserve, ReserveMinTokens).
    /// </summary>
    private static long ComputeEffectiveKeep(CompactionConfig cfg, long contextWindow)
    {
        var window = contextWindow > 0 ? contextWindow : SummaryBuilder.DefaultContextWindow;
        var reserve = Math.Max(cfg.ReserveMinTokens, (long)Math.Floor(window * cfg.ReservePercent / 100.0));
        var trigger = Math.Min(cfg.MaxTokens, window - reserve);
        var band = (long)Math.Floor(0.8 * trigger);
        var reserveFloor = Math.Min(reserve, cfg.ReserveMinTokens);
        var bound = band <= reserveFloor ? band / 2 : band - reserveFloor;
        bound = Math.Max(1, bound);
        return Math.Min(Math.Max(1, cfg.KeepRecentTokens), bound);
    }

    /// <summary>
    /// Builds a validated compaction plan from the current view: cut selection via
    /// <see cref="CompactionPlanner"/> (tool exchanges stay intact), split-turn split, previous
    /// summary extraction and entry-id mapping. In manual mode an invalid cut is reported as an
    /// error; in auto mode it falls back once to the nearest earlier user boundary.
    /// </summary>
    private CompactionPlan? BuildCompactionPlan(bool manual, out string? error)
    {
        error = null;
        var cfg = Config;
        var view = _deps.BuildViewMessages();
        var summaryCount = view.Count > 0 && IsCompactionEntryId(view[0].Id) ? 1 : 0;
        var realCount = view.Count - summaryCount;
        if (realCount < 2)
        {
            return null;
        }

        var real = new List<ChatMessage>(realCount);
        for (var i = 0; i < realCount; i++)
        {
            real.Add(view[summaryCount + i]);
        }

        var keep = ComputeEffectiveKeep(cfg, _deps.CurrentModel()?.ContextWindow ?? SummaryBuilder.DefaultContextWindow);
        var cut = CompactionPlanner.PlanCut(real, keep);
        if (cut is null)
        {
            return null;
        }

        if (!TryValidateCut(real, cut, out var violations))
        {
            var message = string.Join("; ", violations);
            if (manual)
            {
                error = "compaction would break tool pairing: " + message;
                return null;
            }

            _deps.Trace.Log("context", $"compaction cut invalid ({message}); retrying at previous user boundary");
            var userBoundary = CompactionPlanner.FindTurnStartIndex(real, cut.FirstKeptIndex);
            if (userBoundary <= 0)
            {
                _deps.Trace.Log("context", "compaction cut invalid: no earlier user boundary; skipping");
                return null;
            }

            cut = new CompactionCut(userBoundary, false, userBoundary);
            if (!TryValidateCut(real, cut, out violations))
            {
                _deps.Trace.Log("context", $"compaction cut invalid after fallback: {string.Join("; ", violations)}");
                return null;
            }
        }

        string? previousNotes = null;
        var previousSummary = summaryCount == 1 ? ExtractPreviousSummary(view[0], out previousNotes) : null;
        var summarized = new List<ChatMessage>(cut.FirstKeptIndex);
        var summarizedIds = new List<string>(cut.FirstKeptIndex);
        for (var i = 0; i < cut.FirstKeptIndex; i++)
        {
            summarized.Add(real[i]);
            summarizedIds.Add(real[i].Id);
        }

        List<ChatMessage> main;
        List<ChatMessage> turnPrefix;
        if (cut.IsSplitTurn && cut.TurnStartIndex >= 0 && cut.TurnStartIndex < cut.FirstKeptIndex)
        {
            main = new List<ChatMessage>(cut.TurnStartIndex);
            for (var i = 0; i < cut.TurnStartIndex; i++)
            {
                main.Add(real[i]);
            }

            turnPrefix = new List<ChatMessage>(cut.FirstKeptIndex - cut.TurnStartIndex);
            for (var i = cut.TurnStartIndex; i < cut.FirstKeptIndex; i++)
            {
                turnPrefix.Add(real[i]);
            }
        }
        else
        {
            main = summarized;
            turnPrefix = [];
        }

        var tail = new List<ChatMessage>(realCount - cut.FirstKeptIndex);
        for (var i = cut.FirstKeptIndex; i < realCount; i++)
        {
            tail.Add(view[summaryCount + i]);
        }

        var beforeTokens = TokenEstimator.EstimateMessages(view) + _deps.SystemEstimateTokens();
        return new CompactionPlan(
            summarized,
            main,
            turnPrefix,
            tail,
            summarizedIds,
            beforeTokens,
            real[cut.FirstKeptIndex].Id,
            cut.IsSplitTurn,
            cut.TurnStartIndex,
            previousSummary,
            previousNotes);
    }

    private static bool TryValidateCut(
        List<ChatMessage> real,
        CompactionCut cut,
        out IReadOnlyList<string> violations)
    {
        var preview = new List<ChatMessage>(1 + (real.Count - cut.FirstKeptIndex))
        {
            new("compaction-preview", ChatRole.User, [new TextPart(SummaryBuilder.ComposeCompactionMessageText("summary", null))]),
        };
        for (var i = cut.FirstKeptIndex; i < real.Count; i++)
        {
            preview.Add(real[i]);
        }

        violations = ReductionReplayer.FindInvariantViolations(preview);
        return violations.Count == 0;
    }

    private bool IsCompactionEntryId(string id)
    {
        foreach (var entry in _deps.Store.Entries)
        {
            if (entry.Type == SessionEventTypes.Compaction && string.Equals(entry.Id, id, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private string? ExtractPreviousSummary(ChatMessage summaryMessage, out string? previousNotes)
    {
        previousNotes = null;
        foreach (var entry in _deps.Store.Entries)
        {
            if (entry.Type == SessionEventTypes.Compaction
                && string.Equals(entry.Id, summaryMessage.Id, StringComparison.Ordinal))
            {
                previousNotes = entry.Notes;
                return entry.Summary;
            }
        }

        foreach (var part in summaryMessage.Parts)
        {
            if (part is TextPart text)
            {
                const string prefix = SummaryBuilder.SummaryMessagePrefix;
                return text.Text.StartsWith(prefix, StringComparison.Ordinal) ? text.Text[prefix.Length..] : text.Text;
            }
        }

        return null;
    }

    private ModelRequest BuildSummaryRequest(
        ResolvedModel model,
        ResolvedProvider provider,
        string serializedConversation,
        CompactionOptions options,
        bool splitTurnPrefix,
        string? previousSummary,
        string? previousNotes,
        int maxOutputTokens)
    {
        var system = SummaryBuilder.BuildSummarySystemPrompt(
            Config,
            options.Focus,
            splitTurnPrefix,
            previousSummary,
            keep: options.Keep,
            forNext: options.ForNext,
            previousNotes: previousNotes);
        var messages = new List<ChatMessage>(1)
        {
            new("compact-request", ChatRole.User, [new TextPart(serializedConversation)]),
        };

        return new ModelRequest(
            model,
            provider,
            system,
            messages,
            [],
            _deps.SessionId,
            _deps.CurrentEffort(),
            MaxOutputTokens: Math.Max(1, maxOutputTokens));
    }

    /// <summary>Runs one summary call for <paramref name="messages"/>, windowing and retrying on overflow.</summary>
    private async Task<SummaryCallResult> SummarizeAsync(
        ResolvedModel model,
        ResolvedProvider provider,
        IReadOnlyList<ChatMessage> messages,
        string? previousSummary,
        string? previousNotes,
        CompactionOptions options,
        bool splitTurnPrefix,
        string? compactionId,
        CancellationToken ct)
    {
        var cfg = Config;
        var budget = SummaryBuilder.ComputeBudget(cfg, model.ContextWindow);
        var minWindowBudget = SummaryBuilder.MinimumWindowBudget(budget);
        var serializeOptions = new SummarySerializeOptions();
        var maxOutput = (int)Math.Min(budget.SummaryMaxTokens, int.MaxValue);
        var totals = new SessionUsage();
        var totalMs = 0L;

        var pending = messages as List<ChatMessage> ?? [.. messages];
        string? carried = previousSummary;
        string? result = null;
        var windowIndex = 0;

        while (pending.Count > 0 && windowIndex < SummaryBuilder.MaxSummaryWindows)
        {
            var lastAllowed = windowIndex == SummaryBuilder.MaxSummaryWindows - 1;
            var carriedTokens = SummaryBuilder.EstimateCarriedTokens(carried);
            var windowBudget = Math.Max(minWindowBudget, budget.InputBudgetTokens - carriedTokens);
            var overflowRetries = 0;
            SummaryWindow? window = null;
            string? windowSummary = null;
            SessionUsage windowUsage = new();
            long windowMs = 0;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                window = SummaryBuilder.BuildNextWindow(
                    pending,
                    windowBudget,
                    serializeOptions,
                    lastAllowed ? 1 : int.MaxValue)
                    ?? throw new InvalidOperationException("empty summary window");
                var request = BuildSummaryRequest(
                    model,
                    provider,
                    window.Text,
                    options,
                    splitTurnPrefix,
                    carried,
                    windowIndex == 0 ? previousNotes : null,
                    maxOutput);
                var stopwatch = Stopwatch.StartNew();
                try
                {
                    var (summaryText, usage) = await StreamSummaryAsync(request, compactionId, ct).ConfigureAwait(false);
                    stopwatch.Stop();
                    windowMs = stopwatch.ElapsedMilliseconds;
                    windowUsage = usage;
                    if (summaryText.Length == 0)
                    {
                        throw new InvalidOperationException("empty summary");
                    }

                    windowSummary = summaryText;
                    break;
                }
                catch (ProviderRequestException ex) when (ProviderErrors.IsContextOverflow(ex) && overflowRetries < 3)
                {
                    stopwatch.Stop();
                    var halved = Math.Max(minWindowBudget, windowBudget / 2);
                    if (halved >= windowBudget)
                    {
                        // Already at the minimum window budget: retrying the same payload cannot
                        // make progress, so surface the provider error instead of looping.
                        throw;
                    }

                    overflowRetries++;
                    _deps.Trace.Log("context", $"summary window overflow: budget {windowBudget} -> {halved} (retry {overflowRetries}/3)");
                    windowBudget = halved;
                }
            }

            AddUsage(totals, windowUsage);
            totalMs += windowMs;
            result = windowSummary;
            carried = windowSummary;
            pending = pending.GetRange(window.MessageCount, pending.Count - window.MessageCount);
            windowIndex++;
            if (window.ElidedMessages > 0)
            {
                break;
            }
        }

        if (string.IsNullOrEmpty(result))
        {
            throw new InvalidOperationException("empty summary");
        }

        return new SummaryCallResult(result, totals, totalMs);
    }

    private async Task<(string Text, SessionUsage Usage)> StreamSummaryAsync(
        ModelRequest request,
        string? compactionId,
        CancellationToken ct)
    {
        var summary = new StringBuilder();
        var usage = new SessionUsage();
        await foreach (var ev in _deps.Router.StreamAsync(request, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            switch (ev)
            {
                case TextDeltaEvent td:
                    summary.Append(td.Text);
                    if (compactionId is not null)
                    {
                        await _deps.Host.SendUpdateAsync(_deps.SessionId, new AcpSessionUpdate(
                            SessionUpdate: "compaction_summary_chunk",
                            CompactionId: compactionId,
                            Content: new AcpContentBlock("text", Text: td.Text)), ct).ConfigureAwait(false);
                    }

                    break;
                case UsageEvent eventUsage:
                    usage = ToSessionUsage(eventUsage);
                    break;
            }
        }

        return (summary.ToString().Trim(), usage);
    }

    private static SessionUsage ToSessionUsage(UsageEvent usage)
    {
        var cacheRead = usage.CacheReadTokens ?? 0;
        var cacheWrite = usage.CacheWriteTokens ?? 0;
        return new SessionUsage
        {
            Input = usage.InputTokens,
            Output = usage.OutputTokens,
            CacheRead = cacheRead,
            CacheWrite = cacheWrite,
            TotalTokens = usage.InputTokens + usage.OutputTokens + cacheRead + cacheWrite,
        };
    }

    private static void AddUsage(SessionUsage target, SessionUsage add)
    {
        target.Input += add.Input;
        target.Output += add.Output;
        target.CacheRead += add.CacheRead;
        target.CacheWrite += add.CacheWrite;
        target.TotalTokens += add.TotalTokens;
    }

    private static string AppendFilesSection(string summary, string filesSection) =>
        string.IsNullOrEmpty(filesSection) ? summary : summary + "\n\n" + filesSection;

    private async Task<(string Summary, SessionUsage Usage, long DurationMs)> GenerateSummaryAsync(
        ResolvedModel model,
        ResolvedProvider provider,
        CompactionPlan plan,
        CompactionOptions options,
        string? compactionId,
        CancellationToken ct)
    {
        var filesSection = SummaryBuilder.FormatFilesSection(SummaryBuilder.CollectFileOps(plan.SummarizedMessages));
        var usage = new SessionUsage();
        long durationMs = 0;
        var hasMain = plan.MainMessages.Count > 0;
        string? mainSummary = null;
        string? turnPrefixSummary = null;

        if (hasMain)
        {
            var main = await SummarizeAsync(
                model,
                provider,
                plan.MainMessages,
                plan.PreviousSummary,
                plan.PreviousNotes,
                options,
                splitTurnPrefix: false,
                compactionId,
                ct).ConfigureAwait(false);
            mainSummary = main.Text;
            AddUsage(usage, main.Usage);
            durationMs += main.DurationMs;
        }

        if (plan.IsSplitTurn && plan.TurnPrefixMessages.Count > 0)
        {
            var prefix = await SummarizeAsync(
                model,
                provider,
                plan.TurnPrefixMessages,
                hasMain ? null : plan.PreviousSummary,
                hasMain ? null : plan.PreviousNotes,
                options,
                splitTurnPrefix: true,
                compactionId,
                ct).ConfigureAwait(false);
            turnPrefixSummary = prefix.Text;
            AddUsage(usage, prefix.Usage);
            durationMs += prefix.DurationMs;
        }

        if (mainSummary is null && turnPrefixSummary is null)
        {
            throw new InvalidOperationException("empty summary");
        }

        string combined;
        if (turnPrefixSummary is not null)
        {
            combined = mainSummary is not null
                ? AppendFilesSection(mainSummary, filesSection) + "\n\n---\n\n**Turn Context (split turn):**\n\n" + turnPrefixSummary
                : AppendFilesSection(turnPrefixSummary, filesSection);
        }
        else
        {
            combined = AppendFilesSection(mainSummary!, filesSection);
        }

        return (combined.Trim(), usage, durationMs);
    }

    private void CheckProgressGate(string method, ResolvedModel model, long tokensBefore, long tokensAfter)
    {
        var cfg = Config;
        if (model.ContextWindow <= 0)
        {
            return;
        }

        var trigger = ComputeAutoCompactTrigger(cfg, model.ContextWindow);
        var band = (long)Math.Floor(0.8 * trigger);
        if (tokensAfter > band || tokensAfter >= tokensBefore)
        {
            _deps.Trace.Log("warn", $"{method} compaction made insufficient progress: tokens {tokensBefore} -> {tokensAfter} (band {band}); auto-compact cooldown {AutoCompactCooldownSteps} steps");
            _autoCompactCooldown = AutoCompactCooldownSteps;
        }
    }

    private bool TryTakeMatchingPreSummary(CompactionPlan plan, out PreSummaryCache? cache)
    {
        lock (_preSummaryGate)
        {
            cache = _preSummaryCache;
            _preSummaryCache = null;
        }

        if (cache is null)
        {
            return false;
        }

        if (!plan.SummarizedIds.SequenceEqual(cache.TargetEventIds, StringComparer.Ordinal))
        {
            _deps.Trace.Log("context", "pre-summary cache discarded: context changed");
            return false;
        }

        return true;
    }

    private async Task<CompactionOutcome> ApplyCachedPreSummaryAsync(
        ResolvedModel model,
        CompactionPlan plan,
        PreSummaryCache cache,
        string compactionId,
        CancellationToken ct)
    {
        var summaryMessageText = SummaryBuilder.ComposeCompactionMessageText(cache.SummaryText, null);
        var preview = new List<ChatMessage>(1 + plan.TailMessages.Count)
        {
            new("compaction-preview", ChatRole.User, [new TextPart(summaryMessageText)]),
        };
        preview.AddRange(plan.TailMessages);
        var violations = ReductionReplayer.FindInvariantViolations(preview);
        if (violations.Count > 0)
        {
            _deps.Trace.Log("context", "pre-summary cache discarded: " + string.Join("; ", violations));
            return new CompactionOutcome(false, null, "invalid pre-summary");
        }

        var beforeTokens = plan.TokensBefore;
        var afterTokens = TokenEstimator.EstimateMessages(preview) + _deps.SystemEstimateTokens();
        _deps.Store.AppendCompaction(
            cache.SummaryText,
            beforeTokens,
            afterTokens,
            plan.SummarizedIds,
            plan.FirstKeptEntryId,
            "pre-summary");
        _deps.Store.AppendModelUsage("compaction:pre-summary", cache.ModelId, cache.Usage, cache.DurationMs);
        _deps.State.LastReductionAt = _deps.Time.GetUtcNow();
        _deps.State.InvalidateAnchor();
        _deps.MarkActivity();
        CheckProgressGate("pre-summary", model, beforeTokens, afterTokens);
        _deps.Trace.Log("context", $"pre-summary applied: {plan.SummarizedIds.Count} events");

        await _deps.Host.SendUpdateAsync(_deps.SessionId, new AcpSessionUpdate(
            SessionUpdate: "compaction_update",
            CompactionId: compactionId,
            Status: "completed",
            Summary: [new AcpCompactionSummaryEntry("text", cache.SummaryText)]), ct).ConfigureAwait(false);
        await _deps.SendUsageUpdateAsync(true, ct).ConfigureAwait(false);
        return new CompactionOutcome(true, null, null);
    }

    private async Task TrySendCompactionFailedAsync(string compactionId, string reason)
    {
        try
        {
            await _deps.Host.SendUpdateAsync(_deps.SessionId, new AcpSessionUpdate(
                SessionUpdate: "compaction_update",
                CompactionId: compactionId,
                Status: "failed",
                Error: reason), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _deps.Trace.Log("warn", $"compaction failed update could not be sent: {ex.Message}");
        }
    }

    private async Task<CompactionOutcome> CompactCoreAsync(
        bool manual,
        CompactionOptions options,
        string method,
        bool allowPreSummaryCache,
        CancellationToken ct)
    {
        var model = _deps.CurrentModel();
        if (model is null)
        {
            throw _deps.Dialect.CreateNoModelSelectedError();
        }

        var provider = _deps.Catalog.ProviderFor(model)
            ?? throw _deps.Dialect.CreateProviderRequestFailedError($"provider '{model.Provider}' is not configured");
        var plan = BuildCompactionPlan(manual, out var planError);
        if (plan is null)
        {
            if (planError is not null)
            {
                if (manual)
                {
                    return new CompactionOutcome(false, _deps.Dialect.FormatCompactionFailed(planError), planError);
                }

                _deps.Trace.Log("context", $"auto compaction skipped: {planError}");
                _autoCompactCooldown = AutoCompactCooldownSteps;
                return new CompactionOutcome(false, null, planError);
            }

            var skipped = manual ? "Nothing to compact (nothing old enough outside keepRecentTokens)." : null;
            return new CompactionOutcome(false, skipped, null);
        }

        var compactionId = $"cmp-{Guid.NewGuid():N}"[..12];
        if (!manual && allowPreSummaryCache && TryTakeMatchingPreSummary(plan, out var cached) && cached is not null)
        {
            var cachedOutcome = await ApplyCachedPreSummaryAsync(model, plan, cached, compactionId, ct).ConfigureAwait(false);
            if (cachedOutcome.Applied)
            {
                return cachedOutcome;
            }
        }

        await _deps.Host.SendUpdateAsync(_deps.SessionId, new AcpSessionUpdate(
            SessionUpdate: "compaction_update",
            CompactionId: compactionId,
            Status: "in_progress"), ct).ConfigureAwait(false);

        string finalSummary;
        SessionUsage usage;
        long durationMs;
        try
        {
            (finalSummary, usage, durationMs) = await GenerateSummaryAsync(model, provider, plan, options, compactionId, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(finalSummary))
            {
                throw new InvalidOperationException("empty summary");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await TrySendCompactionFailedAsync(compactionId, ex.Message).ConfigureAwait(false);
            if (manual)
            {
                return new CompactionOutcome(false, _deps.Dialect.FormatCompactionFailed(ex.Message), ex.Message);
            }

            _deps.Trace.Log("context", $"{method} compaction failed: {ex.Message}");
            _autoCompactCooldown = AutoCompactCooldownSteps;
            return new CompactionOutcome(false, null, ex.Message);
        }

        var notes = string.IsNullOrWhiteSpace(options.Notes) ? null : options.Notes.Trim();
        var summaryMessageText = SummaryBuilder.ComposeCompactionMessageText(finalSummary, notes);
        var preview = new List<ChatMessage>(1 + plan.TailMessages.Count)
        {
            new("compaction-preview", ChatRole.User, [new TextPart(summaryMessageText)]),
        };
        preview.AddRange(plan.TailMessages);
        var violations = ReductionReplayer.FindInvariantViolations(preview);
        if (violations.Count > 0)
        {
            var reason = "compaction result would break tool pairing: " + string.Join("; ", violations);
            await TrySendCompactionFailedAsync(compactionId, reason).ConfigureAwait(false);
            if (manual)
            {
                return new CompactionOutcome(false, _deps.Dialect.FormatCompactionFailed(reason), reason);
            }

            _deps.Trace.Log("context", $"auto compaction rejected: {reason}");
            _autoCompactCooldown = AutoCompactCooldownSteps;
            return new CompactionOutcome(false, null, reason);
        }

        var beforeTokens = plan.TokensBefore;
        var afterTokens = TokenEstimator.EstimateMessages(preview) + _deps.SystemEstimateTokens();
        _deps.Store.AppendCompaction(
            finalSummary,
            beforeTokens,
            afterTokens,
            plan.SummarizedIds,
            plan.FirstKeptEntryId,
            method,
            notes);
        _deps.Store.AppendModelUsage(
            method == "manual" ? "compaction:manual" : $"compaction:{method}",
            model.Id,
            usage,
            durationMs);
        _deps.State.LastReductionAt = _deps.Time.GetUtcNow();
        _deps.State.InvalidateAnchor();
        _deps.MarkActivity();
        CheckProgressGate(method, model, beforeTokens, afterTokens);

        await _deps.Host.SendUpdateAsync(_deps.SessionId, new AcpSessionUpdate(
            SessionUpdate: "compaction_update",
            CompactionId: compactionId,
            Status: "completed",
            Summary: [new AcpCompactionSummaryEntry("text", finalSummary)]), ct).ConfigureAwait(false);
        await _deps.SendUsageUpdateAsync(true, ct).ConfigureAwait(false);

        if (manual)
        {
            return new CompactionOutcome(
                true,
                _deps.Dialect.FormatCompactionComplete(beforeTokens, afterTokens, $"Compacted {plan.SummarizedIds.Count} messages."),
                null);
        }

        return new CompactionOutcome(true, null, null);
    }

    private async Task RunPreSummaryAsync(
        int generation,
        ResolvedModel model,
        ResolvedProvider provider,
        CompactionPlan plan,
        CancellationTokenSource cts)
    {
        try
        {
            var ct = cts.Token;
            var stopwatch = Stopwatch.StartNew();
            var (text, callUsage, _) = await GenerateSummaryAsync(
                model,
                provider,
                plan,
                new CompactionOptions(),
                compactionId: null,
                ct).ConfigureAwait(false);
            stopwatch.Stop();
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            lock (_preSummaryGate)
            {
                if (!IsDisposed && _preSummaryGeneration == generation)
                {
                    _preSummaryCache = new PreSummaryCache(
                        text,
                        plan.SummarizedIds,
                        plan.TokensBefore,
                        model.Id,
                        callUsage,
                        stopwatch.ElapsedMilliseconds);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Cancelled by a new turn, session/cancel or dispose: discard silently.
        }
        catch (Exception ex)
        {
            // Provider failures never surface to the user and never persist a stale summary.
            _deps.Trace.Log("context", $"pre-summary failed: {ex.Message}");
        }
        finally
        {
            lock (_preSummaryGate)
            {
                if (_preSummaryGeneration == generation)
                {
                    _preSummaryCts = null;
                    _preSummaryTask = null;
                }
            }

            cts.Dispose();
        }
    }
}
