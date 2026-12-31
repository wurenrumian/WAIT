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

/// <summary>
/// Per-session runtime: append-only JSONL store, reduction entries, compaction, permission
/// decisions and the multi-step model ↔ tool loop.
/// </summary>
public sealed class SessionRuntime : IAsyncDisposable
{
    private const int MaxToolSteps = 50;
    private const int MaxRequestImages = 8;
    private const int MaxIncompleteRecoveries = 3;
    private const int AutoCompactCooldownSteps = 3;
    private static readonly TimeSpan IdleFlushTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan IdleCompactTimeout = TimeSpan.FromSeconds(300);
    private static readonly TimeSpan IdleTickInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LockHeartbeatInterval = TimeSpan.FromSeconds(15);
    private const long IdleCompactThresholdTokens = 200_000;

    private readonly SessionServices _svc;
    private readonly SessionManager _manager;
    private readonly SessionStore _store;
    private readonly SessionLock? _sessionLock;
    private readonly OverflowStore _overflow;
    private readonly ToolRegistry _registry;
    private readonly McpManager? _mcp;
    private readonly PermissionCoordinator _permissions;
    private readonly ToolOutputTruncator _truncator;
    private readonly ImagePipeline _images;
    private readonly ReductionPlanner _planner;
    private readonly CacheAwareGate _gate;
    private readonly List<ReductionEntry> _reductions;
    private readonly string _systemPrompt;
    private readonly long _systemEstimateTokens;
    private readonly TimeProvider _time;
    private readonly Lock _turnLock = new();
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly CancellationTokenSource _idleCts = new();

    private CancellationTokenSource? _activeTurnCts;
    private Task? _idleTask;
    private Task? _lockHeartbeatTask;
    private UsageAnchor? _usageAnchor;
    private int _contextEpoch;
    private List<MessageFingerprint>? _lastRequestFingerprints;
    private int _lastRequestEpoch = -1;
    private long? _lastAutoReductionSavedTokens;
    private DateTimeOffset _lastActivityAt;
    private DateTimeOffset? _lastFlushActivityAt;
    private DateTimeOffset? _lastIdleCompactRequestAt;
    private ResolvedModel? _model;
    private string _modelId = string.Empty;
    private string _modeId = SessionModes.Full;
    private string? _effort;
    private bool _titleSet;
    private bool _modelOrSystemChanged;
    private DateTimeOffset? _lastModelRequestAt;
    private DateTimeOffset? _lastReductionAt;
    private long _lastInputTokens;
    private long _lastOutputTokens;
    private long _lastCacheReadTokens;
    private long _lastCacheWriteTokens;
    private long _lastSentUsageUsed = -1;
    private long _lastSentUsageSize = -1;
    private long _toolsEstimateTokens = -1;
    private long _estimatedTokens;
    private int _stepCounter;
    private int _subCallCounter;
    private int _autoCompactCooldown;

    private readonly Lock _preSummaryGate = new();
    private readonly ConcurrentDictionary<string, string> _pendingToolCalls = new(StringComparer.Ordinal);
    private int _preSummaryGeneration;
    private CancellationTokenSource? _preSummaryCts;
    private Task? _preSummaryTask;
    private PreSummaryCache? _preSummaryCache;
    private int _disposed;
    private int _disposeStarted;
    private int _exitRecorded;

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
        string? PreviousSummary);

    private sealed record CompactionOutcome(bool Applied, string? Reply, string? Error);

    private sealed record SummaryCallResult(string Text, SessionUsage Usage, long DurationMs);

    private sealed record PreSummaryCache(
        string SummaryText,
        IReadOnlyList<string> TargetEventIds,
        long TokensBefore,
        string ModelId,
        SessionUsage Usage,
        long DurationMs);

    public string SessionId => _store.SessionId;

    /// <summary>Current interaction mode: <see cref="SessionModes.Full"/> or <see cref="SessionModes.Ask"/>.</summary>
    public string ModeId => Volatile.Read(ref _modeId);

    public bool TrySetMode(string modeId)
    {
        if (modeId != SessionModes.Full && modeId != SessionModes.Ask)
        {
            return false;
        }

        Volatile.Write(ref _modeId, modeId);
        return true;
    }

    /// <summary>Ask mode forces approval for every mutating/executing tool while read/search/fetch stay auto-allowed.</summary>
    private bool ForceAsk(string action) =>
        ModeId == SessionModes.Ask &&
        action is not ("read" or "glob" or "grep" or "mcp_search" or "webfetch" or "websearch");
    public string Cwd { get; }
    public string SessionDirectory => _store.SessionDirectory;
    public string? ModelId => _modelId;
    public ModelCatalog Catalog => _svc.Catalog;
    public IReadOnlyList<ReductionEntry> Reductions => _reductions;
    public ResolvedModel? Model => _model;

    /// <summary>Usage reported by the most recent assistant model request (zeros when absent).</summary>
    public SessionUsage? LastAssistantUsage { get; private set; }

    public SessionRuntime(
        SessionServices services,
        SessionManager manager,
        SessionStore store,
        ToolRegistry registry,
        McpManager? mcp,
        ResolvedModel? model,
        string? effort,
        SessionLock? sessionLock = null)
    {
        _svc = services;
        _manager = manager;
        _store = store;
        _sessionLock = sessionLock;
        _registry = registry;
        _mcp = mcp;
        _model = model;
        _modelId = model?.Id ?? string.Empty;
        _effort = effort;
        _titleSet = !string.IsNullOrEmpty(store.Header.Title);
        Cwd = store.Cwd;
        _overflow = new OverflowStore(store.LogsDirectory);
        _permissions = new PermissionCoordinator(services.Permissions);
        _truncator = new ToolOutputTruncator(services.Config.ToolOutput!, _overflow);
        _images = new ImagePipeline(services.Config.Images!, services.ImageCodec, _overflow);
        _planner = new ReductionPlanner(services.Config, _overflow);
        _gate = new CacheAwareGate();
        _time = services.TimeProvider ?? TimeProvider.System;
        _reductions = [.. store.Reductions];
        _systemPrompt = SystemPromptBuilder.Build(
            services.Config,
            Cwd,
            services.Shell,
            services.Skills,
            mcp?.ServerNames ?? [],
            services.Commands);
        _systemEstimateTokens = TokenEstimator.Estimate(_systemPrompt);
        _estimatedTokens = _systemEstimateTokens;
        _lastActivityAt = _time.GetUtcNow();
        _idleTask = Task.Run(RunIdleLoopAsync);
        _lockHeartbeatTask = _sessionLock is null ? Task.CompletedTask : Task.Run(RunLockHeartbeatAsync);
    }

    public enum ModelSetResult
    {
        Ok,
        UnknownModel,
        Busy,
    }

    public bool TrySetModel(string selector) => TrySetModelForRequest(selector) == ModelSetResult.Ok;

    /// <summary>
    /// Model switch from an ACP request: takes the turn gate only when no turn or idle compaction
    /// owns it; otherwise reports busy so the caller can answer session_busy instead of mutating
    /// model/anchor state mid-turn.
    /// </summary>
    public ModelSetResult TrySetModelForRequest(string selector)
    {
        var match = _svc.Catalog.Find(selector);
        if (match is null)
        {
            return ModelSetResult.UnknownModel;
        }

        if (Volatile.Read(ref _disposed) != 0 || !_turnGate.Wait(0))
        {
            return ModelSetResult.Busy;
        }

        try
        {
            if (IsTurnActive)
            {
                return ModelSetResult.Busy;
            }

            ApplyModelSelection(match);
            return ModelSetResult.Ok;
        }
        finally
        {
            _turnGate.Release();
        }
    }

    /// <summary>Model switch from the /model slash command, already serialized under the turn gate.</summary>
    private bool TryApplyModelForSlash(string selector)
    {
        var match = _svc.Catalog.Find(selector);
        if (match is null)
        {
            return false;
        }

        ApplyModelSelection(match);
        return true;
    }

    private void ApplyModelSelection(ResolvedModel match)
    {
        var changed = !string.Equals(_modelId, match.Id, StringComparison.OrdinalIgnoreCase);
        if (changed)
        {
            _modelOrSystemChanged = true;
            InvalidateContextAnchor();
            CancelPreSummary(clearCache: true);
        }

        _model = match;
        _modelId = match.Id;
        if (changed || !string.Equals(_store.Header.Model, match.Id, StringComparison.OrdinalIgnoreCase))
        {
            _store.AppendModelChange(match.Id, _effort);
            MarkActivity();
        }
    }

    public void SetEffort(string? effort) => _effort = effort;

    public static async Task<SessionRuntime> OpenAsync(
        SessionServices services,
        SessionManager manager,
        string cwd,
        string? existingSessionId,
        List<AcpMcpServer> incomingMcp,
        CancellationToken ct)
    {
        var root = SessionStore.ResolveRoot(services.SessionRootOverride);
        var initialModel = services.Catalog.Find(services.Catalog.DefaultModelId);
        SessionStore store;
        var createdNew = false;
        if (!string.IsNullOrEmpty(existingSessionId))
        {
            var opened = SessionStore.Open(root, existingSessionId);
            if (opened is null)
            {
                throw services.Dialect.CreateUnsupportedSessionError(existingSessionId);
            }

            store = opened;
        }
        else
        {
            store = SessionStore.Create(root, cwd, model: initialModel?.Id);
            createdNew = true;
        }

        // Cross-process/instance exclusion: one live runtime per session id.
        if (!SessionLock.TryAcquire(store.SessionId, root, out var sessionLock) || sessionLock is null)
        {
            store.Dispose();
            if (createdNew)
            {
                try
                {
                    File.Delete(store.FilePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            throw services.Dialect.CreateSessionBusyError();
        }

        McpManager? mcp = null;
        try
        {
            if (!createdNew)
            {
                // Loading an existing session implies the previous process is gone: repair any
                // unfinished turn tail (append-only, idempotent) before resuming it.
                var repair = SessionRepair.RepairIfNeeded(store);
                if (repair.Repaired)
                {
                    services.Trace.Log(
                        "session",
                        $"repaired interrupted turn in {store.SessionId}: {string.Join("; ", repair.Actions)}");
                }
            }

            // Session tool registry = builtin tools (shared instances) + per-session MCP proxy tools.
            var registry = new ToolRegistry();
            foreach (var tool in services.BuiltinTools.All)
            {
                registry.Register(tool);
            }

            if (services.ExtraTools is { Count: > 0 } extraTools)
            {
                foreach (var tool in extraTools)
                {
                    registry.Register(tool);
                }
            }

            if (services.Compat is not null)
            {
                try
                {
                    mcp = await McpManager.CreateAsync(
                        services.Config,
                        services.Compat,
                        incomingMcp,
                        registry,
                        services.ProcessRunner,
                        services.Trace,
                        ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    services.Trace.Log("mcp", $"MCP init failed: {ex.Message}");
                }
            }

            if (services.Config.CodeMode is { Enabled: true } codeMode)
            {
                // v0 only targets MCP tools; other targets still bind the MCP registry.
                registry.Register(new McpSearchTool(registry));
                registry.Register(new CodeExecuteTool(registry, new JintCodeEngine(), codeMode));
            }

            return new SessionRuntime(
                services,
                manager,
                store,
                registry,
                mcp,
                initialModel,
                effort: null,
                sessionLock);
        }
        catch
        {
            if (mcp is not null)
            {
                try
                {
                    await mcp.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    services.Trace.Log("warn", $"MCP dispose failed after session open failure: {ex.Message}");
                }
            }

            sessionLock.Release();
            store.Dispose();
            if (createdNew)
            {
                try
                {
                    if (store.Entries.Count == 0 && File.Exists(store.FilePath))
                    {
                        File.Delete(store.FilePath);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }

            throw;
        }
    }

    public IEnumerable<AcpCommandInfo> BuildAvailableCommands()
    {
        yield return new AcpCommandInfo("model", "Show or switch the current model");
        yield return new AcpCommandInfo("context", "Show context window usage");
        yield return new AcpCommandInfo("shake", "Elide stale context: /shake [elide|images|thinking|16k|4k]");
        yield return new AcpCommandInfo("compact", "Summarize older turns: /compact [focus]");
        foreach (var command in _svc.Commands)
        {
            yield return new AcpCommandInfo(command.Name, command.Description);
        }
    }

    public async Task<string> ExecuteTurnAsync(
        List<AcpContentBlock> promptBlocks,
        CancellationToken ct)
    {
        // Lazy idle maintenance for direct callers (the manager also checks before a turn starts).
        MaybeFlushIdle();
        await MaybeRunIdleCompactionAsync(ct).ConfigureAwait(false);

        var promptText = ExtractPromptText(promptBlocks).Trim();
        var promptImages = ExtractImages(promptBlocks);
        if (promptImages.Count > 0)
        {
            promptImages = PrepareImagesForStorage(promptImages);
        }

        _store.AppendUserMessage(promptText, ToSessionImages(promptImages));
        MarkActivity();
        _estimatedTokens += TokenEstimator.Estimate(promptText) + promptImages.Count * 1024;
        await SendUsageUpdateAsync(ct, useEstimate: true).ConfigureAwait(false);

        // Slash commands are handled locally and never reach the model.
        if (promptText.StartsWith('/'))
        {
            var slash = await TryHandleSlashAsync(promptText, ct).ConfigureAwait(false);
            if (slash is not null)
            {
                return slash;
            }
        }

        // A new real turn cancels any in-flight background summary (its result would race this turn)
        // but keeps an already completed, valid cache for the pre-prompt auto-compact check.
        CancelPreSummary(clearCache: false);
        var stopReason = await RunToolLoopAsync(promptText, ct).ConfigureAwait(false);
        MaybeStartPreSummary();
        return stopReason;
    }

    public bool TryBeginTurn(CancellationToken outerCt, out CancellationTokenSource turnCts)
    {
        lock (_turnLock)
        {
            if (_activeTurnCts is not null)
            {
                turnCts = null!;
                return false;
            }

            _activeTurnCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            turnCts = _activeTurnCts;
            return true;
        }
    }

    public void EndTurn(CancellationTokenSource cts)
    {
        lock (_turnLock)
        {
            if (ReferenceEquals(_activeTurnCts, cts))
            {
                _activeTurnCts = null;
            }
        }

        cts.Dispose();
    }

    /// <summary>
    /// Serializes a full turn (maintenance + model/tool loop) against idle compaction and model
    /// switches. Acquired by the manager after TryBeginTurn and always released in its finally.
    /// </summary>
    public Task AcquireTurnGateAsync(CancellationToken ct) => _turnGate.WaitAsync(ct);

    public void ReleaseTurnGate() => _turnGate.Release();

    public void CancelActiveTurn()
    {
        lock (_turnLock)
        {
            _activeTurnCts?.Cancel();
        }

        CancelPreSummary(clearCache: true);
    }

    public bool IsTurnActive
    {
        get
        {
            lock (_turnLock)
            {
                return _activeTurnCts is not null;
            }
        }
    }

    // ---------------- context estimation / idle maintenance ----------------

    /// <summary>
    /// Current prompt token estimate: latest provider usage anchor plus estimated appended messages,
    /// or the full heuristic estimate when no valid anchor exists.
    /// </summary>
    public long EstimateCurrentContextTokens()
    {
        var view = BuildViewMessages();
        return ContextTokenEstimator.Estimate(view, _systemPrompt, ToolsEstimateTokens(), _usageAnchor, _contextEpoch);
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
    public async Task<bool> MaybeRunIdleCompactionAsync(CancellationToken ct = default)
    {
        // Opportunistic maintenance: only run when the turn gate is free right now; never queue
        // behind a prompt (the prompt itself runs maintenance under its own gate acquisition).
        if (Volatile.Read(ref _disposed) != 0 || !_turnGate.Wait(0))
        {
            return false;
        }

        try
        {
            return await RunIdleCompactionCoreAsync(ignoreActiveTurn: false, ct).ConfigureAwait(false);
        }
        finally
        {
            _turnGate.Release();
        }
    }

    private async Task<bool> RunIdleCompactionCoreAsync(bool ignoreActiveTurn, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0 || (!ignoreActiveTurn && IsTurnActive))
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

    // ---------------- slash commands ----------------

    private async Task<string?> TryHandleSlashAsync(string text, CancellationToken ct)
    {
        var commandLine = text.Split('\n', 2)[0].Trim();
        if (commandLine == "/model" || commandLine.StartsWith("/model ", StringComparison.Ordinal))
        {
            var arg = commandLine.Length > 6 ? commandLine[6..].Trim() : string.Empty;
            var reply = string.IsNullOrEmpty(arg)
                ? $"Current model: {_modelId}"
                : TryApplyModelForSlash(arg)
                    ? _svc.Dialect.FormatModelSetReply(_modelId)
                    : _svc.Dialect.FormatUnknownModelReply(arg);
            await SendTextAsync(reply, ct).ConfigureAwait(false);
            return "end_turn";
        }

        if (commandLine == "/context")
        {
            await SendTextAsync(BuildContextReport(), ct).ConfigureAwait(false);
            return "end_turn";
        }

        if (commandLine == "/shake" || commandLine.StartsWith("/shake ", StringComparison.Ordinal))
        {
            var arg = commandLine.Length > 6 ? commandLine[6..].Trim().ToLowerInvariant() : string.Empty;
            var mode = ShakeMode.All;
            var protectRecentTokens = 20000L;
            var invalid = false;
            switch (arg)
            {
                case "" or "all":
                    break;
                case "elide":
                    mode = ShakeMode.Elide;
                    break;
                case "images":
                    mode = ShakeMode.Images;
                    break;
                case "thinking":
                    mode = ShakeMode.Thinking;
                    break;
                case "16k":
                    protectRecentTokens = 16000;
                    break;
                case "4k":
                    protectRecentTokens = 4000;
                    break;
                default:
                    invalid = true;
                    break;
            }

            if (invalid)
            {
                await SendTextAsync(
                    $"Unknown shake mode: {arg}. Usage: /shake [elide|images|thinking|16k|4k]",
                    ct).ConfigureAwait(false);
                return "end_turn";
            }

            var view = BuildViewMessages();
            var before = TokenEstimator.EstimateMessages(view, _systemPrompt);
            var planned = _planner.PlanShake(view, _reductions, mode, protectRecentTokens);
            foreach (var entry in planned)
            {
                _store.AppendReduction(entry);
                _reductions.Add(entry);
            }

            if (planned.Count > 0)
            {
                _lastReductionAt = _time.GetUtcNow();
                InvalidateContextAnchor();
                MarkActivity();
            }

            var afterView = BuildViewMessages();
            var after = TokenEstimator.EstimateMessages(afterView, _systemPrompt);
            await SendTextAsync(
                planned.Count == 0
                    ? "Nothing to shake."
                    : $"Shaken: saved {Math.Max(0, before - after)} tokens ({planned.Count} reductions). Estimated context: {after} tokens.",
                ct).ConfigureAwait(false);
            if (planned.Count > 0)
            {
                await SendUsageUpdateAsync(ct, useEstimate: true).ConfigureAwait(false);
            }

            return "end_turn";
        }

        if (commandLine == "/compact" || commandLine.StartsWith("/compact ", StringComparison.Ordinal))
        {
            var focus = commandLine.Length > 8 ? commandLine[8..].Trim() : null;
            var reply = await CompactAsync(manual: true, focus, ct).ConfigureAwait(false);
            if (reply is not null)
            {
                await SendTextAsync(reply, ct).ConfigureAwait(false);
            }

            return "end_turn";
        }

        return null;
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

    // ---------------- tool loop ----------------

    private async Task<string> RunToolLoopAsync(string userPrompt, CancellationToken ct)
    {
        if (_model is null)
        {
            throw _svc.Dialect.CreateNoModelSelectedError();
        }

        var model = _model;
        var provider = _svc.Catalog.ProviderFor(model)
            ?? throw _svc.Dialect.CreateProviderRequestFailedError($"provider '{model.Provider}' is not configured");
        var specs = _registry.ToSpecs();

        for (var step = 0; step < MaxToolSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            _stepCounter++;

            await MaybeAutoReduceAsync(model, ct).ConfigureAwait(false);
            if (await TryAutoCompactAsync(model, ct).ConfigureAwait(false))
            {
                // Re-read model/provider after compaction (no changes, just clarity).
                model = _model!;
                provider = _svc.Catalog.ProviderFor(model)!;
            }

            var text = new StringBuilder();
            var thinking = new StringBuilder();
            string? signature = null;
            string? encrypted = null;
            var calls = new List<PendingToolCall>();
            var turnUsage = new SessionUsage();
            var stopReason = "end_turn";
            var overflowRecoveries = 0;
            var incompleteRecoveries = 0;
            string assistantText;
            string? assistantThinking;
            List<SessionToolCall> toolCalls;

            while (true)
            {
                ct.ThrowIfCancellationRequested();
                text.Clear();
                thinking.Clear();
                signature = null;
                encrypted = null;
                calls.Clear();
                turnUsage = new SessionUsage();
                stopReason = "end_turn";
                _lastInputTokens = 0;
                _lastOutputTokens = 0;
                _lastCacheReadTokens = 0;
                _lastCacheWriteTokens = 0;

                var view = BuildViewMessagesWithImages();
                var request = new ModelRequest(
                    model,
                    provider,
                    _systemPrompt,
                    view,
                    specs,
                    SessionId,
                    _effort,
                    MaxOutputTokens: model.MaxOutput > 0 ? model.MaxOutput : null);

                var requestEpoch = _contextEpoch;
                var requestViewCount = view.Count;
                var requestLastMessageId = view.Count > 0 ? view[^1].Id : null;
                var requestSystemAndTools = SystemAndToolsTokens();
                UsageAnchor? requestAnchor = null;
                _lastRequestFingerprints = CacheSuffixGuard.Fingerprint(view);
                _lastRequestEpoch = requestEpoch;
                _lastModelRequestAt = _time.GetUtcNow();
                MarkActivity();
                _modelOrSystemChanged = false;

                try
                {
                    await foreach (var ev in _svc.Router.StreamAsync(request, ct).ConfigureAwait(false))
                    {
                        ct.ThrowIfCancellationRequested();
                        switch (ev)
                        {
                            case TextDeltaEvent td:
                                text.Append(td.Text);
                                await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
                                    SessionUpdate: "agent_message_chunk",
                                    Content: new AcpContentBlock("text", Text: td.Text)), ct).ConfigureAwait(false);
                                break;
                            case ThoughtDeltaEvent th:
                                thinking.Append(th.Text);
                                await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
                                    SessionUpdate: "agent_thought_chunk",
                                    Content: new AcpContentBlock("text", Text: th.Text)), ct).ConfigureAwait(false);
                                break;
                            case ThinkingCompletedEvent tc:
                                signature = tc.Signature ?? signature;
                                encrypted = tc.EncryptedJson ?? encrypted;
                                break;
                            case ToolCallStartEvent ts:
                                EnsureCall(calls, ts.Index).CallId = ts.CallId;
                                EnsureCall(calls, ts.Index).Name = ts.Name;
                                break;
                            case ToolCallArgsDeltaEvent ta:
                                EnsureCall(calls, ta.Index).Args.Append(ta.ArgumentsDelta);
                                break;
                            case ToolCallEndEvent:
                                break;
                            case UsageEvent usage:
                                _lastInputTokens = usage.InputTokens;
                                _lastOutputTokens = usage.OutputTokens;
                                var cacheRead = usage.CacheReadTokens ?? 0;
                                var cacheWrite = usage.CacheWriteTokens ?? 0;
                                _lastCacheReadTokens = cacheRead;
                                _lastCacheWriteTokens = cacheWrite;
                                turnUsage = new SessionUsage
                                {
                                    Input = usage.InputTokens,
                                    Output = usage.OutputTokens,
                                    CacheRead = cacheRead,
                                    CacheWrite = cacheWrite,
                                    TotalTokens = usage.InputTokens + usage.OutputTokens + cacheRead + cacheWrite,
                                };
                                requestAnchor = ContextTokenEstimator.TryCreateAnchor(
                                    usage.InputTokens,
                                    cacheRead,
                                    cacheWrite,
                                    requestLastMessageId,
                                    requestViewCount,
                                    requestEpoch,
                                    requestSystemAndTools);
                                break;
                            case CompletedEvent done:
                                stopReason = done.StopReason;
                                break;
                            case ModelErrorEvent err:
                                throw new ProviderRequestException(err.Message, errorCode: err.Code, retryable: err.Retryable, retryAfterMs: err.RetryAfterMs);
                        }
                    }
                }
                catch (ProviderRequestException pex) when (ProviderErrors.IsContextOverflow(pex))
                {
                    if (!_svc.Config.Compaction!.Auto)
                    {
                        throw;
                    }

                    if (overflowRecoveries >= 1)
                    {
                        throw _svc.Dialect.CreateProviderRequestFailedError($"Context overflow recovery failed: {pex.Message}");
                    }

                    overflowRecoveries++;
                    _svc.Trace.Log("context", $"context overflow: compacting and retrying once ({pex.Message})");
                    var outcome = await CompactCoreAsync(
                        manual: false,
                        focus: null,
                        method: "overflow",
                        allowPreSummaryCache: false,
                        ct).ConfigureAwait(false);
                    if (!outcome.Applied)
                    {
                        throw _svc.Dialect.CreateProviderRequestFailedError($"Context overflow recovery failed: {pex.Message}");
                    }

                    continue;
                }

                // Latest request usage defines the anchor; zero/absent input usage falls back to heuristic.
                _usageAnchor = requestAnchor;

                var attemptText = text.ToString();
                var attemptToolCalls = calls
                    .Where(c => !string.IsNullOrEmpty(c.CallId) || !string.IsNullOrEmpty(c.Name))
                    .Select(c => new SessionToolCall
                    {
                        CallId = string.IsNullOrEmpty(c.CallId) ? $"call_{_stepCounter}_{c.Index}" : c.CallId,
                        Name = c.Name,
                        ArgumentsJson = c.Args.Length == 0 ? "{}" : c.Args.ToString(),
                    })
                    .ToList();

                if (IsIncompleteEmptyResponse(stopReason, attemptText, attemptToolCalls))
                {
                    var cfg = _svc.Config.Compaction!;
                    var window = model.ContextWindow;
                    var trigger = ComputeAutoCompactTrigger(cfg, window);
                    var estimated = EstimateCurrentContextTokens();
                    if (cfg.Auto && (window <= 0 || estimated >= trigger))
                    {
                        incompleteRecoveries++;
                        if (incompleteRecoveries > MaxIncompleteRecoveries)
                        {
                            throw _svc.Dialect.CreateProviderRequestFailedError(
                                $"Incomplete response recovery failed: model returned no output ({stopReason}) after {MaxIncompleteRecoveries} recovery attempts.");
                        }

                        _svc.Trace.Log("context", $"incomplete response recovery {incompleteRecoveries}/{MaxIncompleteRecoveries}: compacting and retrying");
                        var outcome = await CompactCoreAsync(
                            manual: false,
                            focus: null,
                            method: "incomplete",
                            allowPreSummaryCache: false,
                            ct).ConfigureAwait(false);
                        if (outcome.Applied)
                        {
                            _svc.Trace.Log("context", "incomplete response recovery: compaction applied");
                        }

                        continue;
                    }
                }

                assistantText = attemptText;
                assistantThinking = thinking.Length > 0 ? thinking.ToString() : null;
                toolCalls = attemptToolCalls;
                break;
            }

            LastAssistantUsage = turnUsage;
            _store.AppendAssistantMessage(
                string.IsNullOrEmpty(assistantText) ? null : assistantText,
                assistantThinking,
                signature,
                encrypted,
                toolCalls.Count > 0 ? toolCalls : null,
                usage: turnUsage,
                stopReason: MapSessionStopReason(stopReason),
                api: model.Api,
                provider: model.Provider,
                model: model.Id);
            MarkActivity();

            _estimatedTokens = TokenEstimator.EstimateMessages(BuildViewMessages(), _systemPrompt);
            await SendUsageUpdateAsync(ct, useEstimate: false).ConfigureAwait(false);

            if (toolCalls.Count == 0)
            {
                await SendUsageUpdateAsync(ct).ConfigureAwait(false);
                await SendTitleIfNeededAsync(userPrompt, ct).ConfigureAwait(false);
                return NormalizeStopReason(stopReason, model);
            }

            // Execute tool calls sequentially, preserving tool_use/tool_result pairing.
            var toolEntriesBefore = _store.SnapshotEntries().Length;
            try
            {
                for (var i = 0; i < toolCalls.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await ExecuteToolCallAsync(toolCalls[i], ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Cancellation can land after some tool_result entries were written; synthesize
                // results for every remaining tool call so the next request keeps valid pairing.
                var written = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in _store.SnapshotEntries().Skip(toolEntriesBefore))
                {
                    if (entry.Type == SessionEventTypes.Message
                        && string.Equals(entry.Role, "toolResult", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrEmpty(entry.ToolCallId))
                    {
                        written.Add(entry.ToolCallId);
                    }
                }

                foreach (var pendingCall in toolCalls)
                {
                    if (written.Contains(pendingCall.CallId))
                    {
                        continue;
                    }

                    try
                    {
                        await CompleteToolCallAsync(
                            pendingCall,
                            "[Tool execution cancelled]",
                            isError: true,
                            images: null,
                            rawOutput: null,
                            CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _svc.Trace.Log("warn", $"synthetic cancelled tool_result failed for {pendingCall.CallId}: {ex.Message}");
                    }
                }

                throw;
            }

            _estimatedTokens = TokenEstimator.EstimateMessages(BuildViewMessages(), _systemPrompt);
        }

        await SendTextAsync("\n[Stopped: maximum tool steps reached.]", ct).ConfigureAwait(false);
        return "max_turn_requests";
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

    private static bool IsIncompleteEmptyResponse(
        string stopReason,
        string text,
        List<SessionToolCall> toolCalls) =>
        stopReason is "max_tokens" or "length"
        && string.IsNullOrEmpty(text)
        && toolCalls.Count == 0;

    private static string MapSessionStopReason(string stopReason) => stopReason switch
    {
        "tool_use" or "toolUse" => "toolUse",
        "max_tokens" or "length" => "length",
        "cancelled" or "canceled" or "aborted" => "aborted",
        "error" or "refusal" => "error",
        _ => "stop",
    };

    private static string NormalizeStopReason(string stopReason, ResolvedModel model) => stopReason switch
    {
        "max_tokens" => "max_tokens",
        "refusal" => "refusal",
        "cancelled" => "cancelled",
        _ => model is not null ? "end_turn" : "end_turn",
    };

    private static PendingToolCall EnsureCall(List<PendingToolCall> calls, int index)
    {
        while (calls.Count <= index)
        {
            calls.Add(new PendingToolCall { Index = calls.Count });
        }

        return calls[index];
    }

    private sealed class PendingToolCall
    {
        public int Index { get; init; }
        public string CallId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder Args { get; } = new();
    }

    private async Task ExecuteToolCallAsync(SessionToolCall call, CancellationToken ct)
    {
        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
            args = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            args = AcpJsonContext.ToElement(
                new Dictionary<string, string>(),
                AcpJsonContext.Default.DictionaryStringString);
        }

        var rawInput = args;
        var hasTool = _registry.TryGet(call.Name, out var tool);
        var displayName = call.Name;
        var title = tool?.Name switch
        {
            "shell" => $"shell: {TruncateText(GetString(args, "command") ?? call.Name, 60)}",
            "webfetch" => $"webfetch: {TruncateText(GetString(args, "url") ?? call.Name, 80)}",
            "websearch" => $"websearch: {TruncateText(GetString(args, "query") ?? call.Name, 80)}",
            _ => $"{displayName}: {TruncateText(GetString(args, "path") ?? call.Name, 60)}",
        };
        var kind = tool?.PermissionAction switch
        {
            "read" => "read",
            "edit" => "edit",
            "shell" or "execute" => "execute",
            "webfetch" => "fetch",
            "websearch" => "search",
            "mcp" => "other",
            _ => "other",
        };

        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "tool_call",
            ToolCallId: call.CallId,
            Title: title,
            Kind: kind,
            Status: "pending",
            RawInput: rawInput), ct).ConfigureAwait(false);

        if (tool is null)
        {
            await CompleteToolCallAsync(call, $"Unknown tool: {call.Name}", isError: true, images: null, rawOutput: null, ct).ConfigureAwait(false);
            return;
        }

        var action = tool.PermissionAction;
        var resource = tool.PermissionResource(args, Cwd);
        var permissionCall = new AcpPermissionToolCall(call.CallId, title, kind, "pending", rawInput);
        var permAction = action;
        var permResource = resource;

        PermissionOutcomeKind outcome;
        try
        {
            if (action is "read" or "edit")
            {
                // wait://session/* is a virtual in-store resource, never an external directory.
                var external = resource.StartsWith("wait://", StringComparison.OrdinalIgnoreCase)
                    ? PermissionEffect.Allow
                    : _permissions.CheckExternalDirectory(resource, Cwd);
                if (external != PermissionEffect.Allow)
                {
                    var fullPath = resource;
                    if (!resource.StartsWith("local://", StringComparison.OrdinalIgnoreCase))
                    {
                        try
                        {
                            fullPath = Path.GetFullPath(Path.Combine(Cwd, resource));
                        }
                        catch (Exception)
                        {
                            fullPath = resource;
                        }
                    }

                    permAction = "external_directory";
                    permResource = fullPath;
                    outcome = await _permissions.AuthorizeAsync(
                        permAction,
                        permResource,
                        call.Name,
                        permissionCall,
                        (req, token) => _manager.RequestPermissionAsync(SessionId, req, token),
                        ct,
                        forceAsk: ForceAsk(permAction)).ConfigureAwait(false);
                    if (outcome == PermissionOutcomeKind.Allow)
                    {
                        permAction = action;
                        permResource = resource;
                        outcome = await _permissions.AuthorizeAsync(
                            action,
                            resource,
                            call.Name,
                            permissionCall,
                            (req, token) => _manager.RequestPermissionAsync(SessionId, req, token),
                            ct,
                            forceAsk: ForceAsk(action)).ConfigureAwait(false);
                    }
                }
                else
                {
                    outcome = await _permissions.AuthorizeAsync(
                        action,
                        resource,
                        call.Name,
                        permissionCall,
                        (req, token) => _manager.RequestPermissionAsync(SessionId, req, token),
                        ct,
                        forceAsk: ForceAsk(action)).ConfigureAwait(false);
                }
            }
            else
            {
                outcome = await _permissions.AuthorizeAsync(
                    action,
                    resource,
                    call.Name,
                    permissionCall,
                    (req, token) => _manager.RequestPermissionAsync(SessionId, req, token),
                    ct,
                    forceAsk: ForceAsk(action)).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CompleteToolCallAsync(call, "[Tool execution cancelled]", isError: true, images: null, rawOutput: null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (outcome == PermissionOutcomeKind.Cancelled)
        {
            await CompleteToolCallAsync(call, "[Permission request cancelled]", isError: true, images: null, rawOutput: null, CancellationToken.None).ConfigureAwait(false);
            throw new PermissionCancelledException();
        }

        if (outcome == PermissionOutcomeKind.Deny)
        {
            await CompleteToolCallAsync(call, $"Permission denied: {permAction} {permResource}", isError: true, images: null, rawOutput: null, ct).ConfigureAwait(false);
            return;
        }

        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: call.CallId,
            Status: "in_progress"), ct).ConfigureAwait(false);

        // Persist the tool start before executing so a crash leaves a recoverable marker.
        var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _pendingToolCalls[call.CallId] = call.Name;
        _store.AppendToolExecutionStart(
            call.CallId,
            call.Name,
            startedAt,
            command: GetString(args, "command"),
            path: GetString(args, "path"));

        ToolResult result;
        try
        {
            var invocation = new ToolInvocation
            {
                CallId = call.CallId,
                Arguments = args,
                SessionId = SessionId,
                Cwd = Cwd,
                LogsDirectory = _overflow.LogsDirectory,
                SubToolCaller = ExecuteSubToolAsync,
            };
            result = await tool.ExecuteAsync(invocation, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CompleteToolCallAsync(call, "[Tool execution cancelled]", isError: true, images: null, rawOutput: null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            result = new ToolResult($"Tool '{call.Name}' failed: {ex.Message}", IsError: true);
        }

        var truncated = _truncator.Truncate(result.Output ?? string.Empty);
        var images = result.Images is { Count: > 0 } ? PrepareImagesForStorage(result.Images) : null;
        await CompleteToolCallAsync(call, truncated.Text, result.IsError, images, result.RawOutput, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Executes an MCP tool on behalf of a code-mode script. Unlike a model tool call, the sub call
    /// only emits ACP tool_call/tool_call_update events and permission checks; it deliberately does
    /// NOT append a tool_result to the session store so tool_use/tool_result pairing stays valid.
    /// </summary>
    private async Task<ToolResult> ExecuteSubToolAsync(string fullName, string argsJson, CancellationToken ct)
    {
        JsonElement args;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
            args = doc.RootElement.Clone();
        }
        catch (JsonException ex)
        {
            return new ToolResult($"Invalid arguments JSON for MCP tool '{fullName}': {ex.Message}", IsError: true);
        }

        if (!_registry.TryGet(fullName, out var tool) || tool is not IMcpTool)
        {
            return new ToolResult($"Unknown MCP tool: {fullName}", IsError: true);
        }

        var subCallId = $"call_{Interlocked.Increment(ref _subCallCounter)}";
        var title = $"mcp: {fullName}";
        var resource = tool.PermissionResource(args, Cwd);
        var subAction = tool.PermissionAction;

        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "tool_call",
            ToolCallId: subCallId,
            Title: title,
            Kind: "other",
            Status: "pending",
            RawInput: args), ct).ConfigureAwait(false);

        var permissionCall = new AcpPermissionToolCall(subCallId, title, "other", "pending", args);
        PermissionOutcomeKind outcome;
        try
        {
            outcome = await _permissions.AuthorizeAsync(
                subAction,
                resource,
                fullName,
                permissionCall,
                (req, token) => _manager.RequestPermissionAsync(SessionId, req, token),
                ct,
                forceAsk: ForceAsk(subAction)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SendSubToolUpdateAsync(subCallId, "failed", "[Tool execution cancelled]", null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        if (outcome == PermissionOutcomeKind.Cancelled)
        {
            const string cancelled = "[Permission request cancelled]";
            await SendSubToolUpdateAsync(subCallId, "failed", cancelled, null, CancellationToken.None).ConfigureAwait(false);
            return new ToolResult(cancelled, IsError: true);
        }

        if (outcome == PermissionOutcomeKind.Deny)
        {
            var denied = $"Permission denied: mcp {resource}";
            await SendSubToolUpdateAsync(subCallId, "failed", denied, null, ct).ConfigureAwait(false);
            return new ToolResult(denied, IsError: true);
        }

        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: subCallId,
            Status: "in_progress"), ct).ConfigureAwait(false);

        ToolResult result;
        try
        {
            var subInvocation = new ToolInvocation
            {
                CallId = subCallId,
                Arguments = args,
                SessionId = SessionId,
                Cwd = Cwd,
                LogsDirectory = _overflow.LogsDirectory,
            };
            result = await tool.ExecuteAsync(subInvocation, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SendSubToolUpdateAsync(subCallId, "failed", "[Tool execution cancelled]", null, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex)
        {
            result = new ToolResult($"Tool '{fullName}' failed: {ex.Message}", IsError: true);
        }

        var truncated = _truncator.Truncate(result.Output ?? string.Empty);
        await SendSubToolUpdateAsync(
            subCallId,
            result.IsError ? "failed" : "completed",
            truncated.Text,
            result.RawOutput,
            ct).ConfigureAwait(false);

        return new ToolResult(
            truncated.Text,
            result.IsError,
            result.Images,
            result.Title,
            result.Kind,
            result.Locations,
            result.RawOutput);
    }

    private async Task SendSubToolUpdateAsync(
        string callId,
        string status,
        string? output,
        JsonElement? rawOutput,
        CancellationToken ct)
    {
        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: callId,
            Status: status,
            ToolContent: output is null ? null : [new AcpToolContentItem("content", new AcpContentBlock("text", Text: output))],
            RawOutput: rawOutput), ct).ConfigureAwait(false);
    }

    private async Task CompleteToolCallAsync(
        SessionToolCall call,
        string output,
        bool isError,
        IReadOnlyList<ImagePart>? images,
        JsonElement? rawOutput,
        CancellationToken ct)
    {
        _store.AppendToolResult(call.CallId, call.Name, output, isError, ToSessionImages(images));
        _pendingToolCalls.TryRemove(call.CallId, out _);
        MarkActivity();
        await SendUsageUpdateAsync(ct, useEstimate: true).ConfigureAwait(false);

        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: call.CallId,
            Status: isError ? "failed" : "completed",
            ToolContent: [new AcpToolContentItem("content", new AcpContentBlock("text", Text: output))],
            RawOutput: rawOutput), ct).ConfigureAwait(false);
    }

    // ---------------- context management ----------------

    private List<ChatMessage> BuildRawMessages()
    {
        // Compaction (summary + kept tail) is applied by the store while replaying the log.
        return [.. _store.BuildRawMessages()];
    }

    private IReadOnlyList<ChatMessage> BuildViewMessages()
    {
        IReadOnlyList<ChatMessage> raw = BuildRawMessages();
        return _reductions.Count == 0 ? raw : ReductionReplayer.Apply(raw, _reductions);
    }

    private List<ChatMessage> BuildViewMessagesWithImages()
    {
        IReadOnlyList<ChatMessage> view = BuildViewMessages();
        // Evict oldest images if a request exceeds the per-request image budget. Count both
        // user ImagePart and images attached to ToolResultPart.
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

        // Return a copy with blocked images replaced when configured (including tool-result images).
        var cfg = _svc.Config.Images!;
        if (cfg.BlockImages)
        {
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

    private async Task MaybeAutoReduceAsync(ResolvedModel model, CancellationToken ct)
    {
        var cfg = _svc.Config.Compaction!;
        var window = model.ContextWindow;
        var trigger = ComputeAutoCompactTrigger(cfg, window);
        var view = BuildViewMessages();

        // Prompt-cache suffix guard: pure appends keep the cached prefix hot; only a changed
        // prefix / context epoch (compaction, reduction, image eviction, model/system switch) allows
        // an automatic rewrite.
        var currentFingerprints = CacheSuffixGuard.Fingerprint(view);
        var contextChanged = _modelOrSystemChanged || _lastRequestEpoch != _contextEpoch;
        if (!CacheSuffixGuard.AllowsAutoReduction(_lastRequestFingerprints, currentFingerprints, contextChanged))
        {
            return;
        }

        var currentTokens = ContextTokenEstimator.Estimate(
            view,
            _systemPrompt,
            ToolsEstimateTokens(),
            _usageAnchor,
            _contextEpoch);
        var nearLimit = currentTokens >= trigger * 0.9;
        // Pure in-memory planning first: overflow logs are only materialized once the cache gate
        // allows the rewrite, so a hot cache never leaks orphan local://N.log files.
        var plan = _planner.ComputeAutoPlan(view, _reductions, window, nearLimit);
        if (plan.Entries.Count == 0)
        {
            return;
        }

        var plannedSavings = plan.TotalSavingsTokens;
        var gateInput = new CacheGateInput(
            _time.GetUtcNow(),
            _lastModelRequestAt,
            _modelOrSystemChanged,
            currentTokens,
            window,
            _lastReductionAt,
            _lastAutoReductionSavedTokens,
            plannedSavings);
        if (!_gate.ShouldRunAuto(gateInput))
        {
            return;
        }

        var planned = _planner.MaterializeOverflow(plan);
        foreach (var entry in planned)
        {
            _store.AppendReduction(entry);
            _reductions.Add(entry);
        }

        if (planned.Count > 0)
        {
            _lastReductionAt = _time.GetUtcNow();
            _lastAutoReductionSavedTokens = plannedSavings;
            InvalidateContextAnchor();
            MarkActivity();
            _svc.Trace.Log("context", $"auto reduction: {planned.Count} entries");
            await SendUsageUpdateAsync(ct, useEstimate: true).ConfigureAwait(false);
        }
    }

    private async Task<bool> TryAutoCompactAsync(ResolvedModel model, CancellationToken ct)
    {
        var cfg = _svc.Config.Compaction!;
        if (!cfg.Auto || model.ContextWindow <= 0)
        {
            return false;
        }

        if (_autoCompactCooldown > 0)
        {
            _autoCompactCooldown--;
            _svc.Trace.Log("context", $"auto-compact skipped: cooldown ({_autoCompactCooldown} remaining)");
            return false;
        }

        var trigger = ComputeAutoCompactTrigger(cfg, model.ContextWindow);
        var tokens = EstimateCurrentContextTokens();
        if (tokens < trigger)
        {
            return false;
        }

        var outcome = await CompactCoreAsync(
            manual: false,
            focus: null,
            method: "auto",
            allowPreSummaryCache: true,
            ct).ConfigureAwait(false);
        return outcome.Applied;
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
        var cfg = _svc.Config.Compaction!;
        var view = BuildViewMessages();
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

        var keep = ComputeEffectiveKeep(cfg, _model?.ContextWindow ?? SummaryBuilder.DefaultContextWindow);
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

            _svc.Trace.Log("context", $"compaction cut invalid ({message}); retrying at previous user boundary");
            var userBoundary = CompactionPlanner.FindTurnStartIndex(real, cut.FirstKeptIndex);
            if (userBoundary <= 0)
            {
                _svc.Trace.Log("context", "compaction cut invalid: no earlier user boundary; skipping");
                return null;
            }

            cut = new CompactionCut(userBoundary, false, userBoundary);
            if (!TryValidateCut(real, cut, out violations))
            {
                _svc.Trace.Log("context", $"compaction cut invalid after fallback: {string.Join("; ", violations)}");
                return null;
            }
        }

        var previousSummary = summaryCount == 1 ? ExtractPreviousSummary(view[0]) : null;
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

        var beforeTokens = TokenEstimator.EstimateMessages(view, _systemPrompt);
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
            previousSummary);
    }

    private static bool TryValidateCut(
        List<ChatMessage> real,
        CompactionCut cut,
        out IReadOnlyList<string> violations)
    {
        var preview = new List<ChatMessage>(1 + (real.Count - cut.FirstKeptIndex))
        {
            new("compaction-preview", ChatRole.User, [new TextPart("[Conversation summary of earlier turns]\nsummary")]),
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
        foreach (var entry in _store.Entries)
        {
            if (entry.Type == SessionEventTypes.Compaction && string.Equals(entry.Id, id, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private string? ExtractPreviousSummary(ChatMessage summaryMessage)
    {
        foreach (var entry in _store.Entries)
        {
            if (entry.Type == SessionEventTypes.Compaction
                && string.Equals(entry.Id, summaryMessage.Id, StringComparison.Ordinal))
            {
                return entry.Summary;
            }
        }

        foreach (var part in summaryMessage.Parts)
        {
            if (part is TextPart text)
            {
                const string prefix = "[Conversation summary of earlier turns]\n";
                return text.Text.StartsWith(prefix, StringComparison.Ordinal) ? text.Text[prefix.Length..] : text.Text;
            }
        }

        return null;
    }

    private ModelRequest BuildSummaryRequest(
        ResolvedModel model,
        ResolvedProvider provider,
        string serializedConversation,
        string? focus,
        bool splitTurnPrefix,
        string? previousSummary,
        int maxOutputTokens)
    {
        var system = SummaryBuilder.BuildSummarySystemPrompt(
            _svc.Config.Compaction,
            focus,
            splitTurnPrefix,
            previousSummary);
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
            SessionId,
            _effort,
            MaxOutputTokens: Math.Max(1, maxOutputTokens));
    }

    /// <summary>Runs one summary call for <paramref name="messages"/>, windowing and retrying on overflow.</summary>
    private async Task<SummaryCallResult> SummarizeAsync(
        ResolvedModel model,
        ResolvedProvider provider,
        IReadOnlyList<ChatMessage> messages,
        string? previousSummary,
        string? focus,
        bool splitTurnPrefix,
        string? compactionId,
        CancellationToken ct)
    {
        var cfg = _svc.Config.Compaction!;
        var budget = SummaryBuilder.ComputeBudget(cfg, model.ContextWindow);
        var minWindowBudget = SummaryBuilder.MinimumWindowBudget(budget);
        var options = new SummarySerializeOptions();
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
                var windows = SummaryBuilder.BuildWindows(
                    pending,
                    windowBudget,
                    options,
                    lastAllowed ? 1 : int.MaxValue);
                window = windows[0];
                var request = BuildSummaryRequest(
                    model,
                    provider,
                    window.Text,
                    focus,
                    splitTurnPrefix,
                    carried,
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
                    _svc.Trace.Log("context", $"summary window overflow: budget {windowBudget} -> {halved} (retry {overflowRetries}/3)");
                    windowBudget = halved;
                }
            }

            AddUsage(totals, windowUsage);
            totalMs += windowMs;
            result = windowSummary;
            carried = windowSummary;
            pending = pending.GetRange(window!.MessageCount, pending.Count - window.MessageCount);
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
        await foreach (var ev in _svc.Router.StreamAsync(request, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            switch (ev)
            {
                case TextDeltaEvent td:
                    summary.Append(td.Text);
                    if (compactionId is not null)
                    {
                        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
                            SessionUpdate: "compaction_summary_chunk",
                            CompactionId: compactionId,
                            Content: new AcpContentBlock("text", Text: td.Text)), ct).ConfigureAwait(false);
                    }

                    break;
                case UsageEvent eventUsage:
                    usage = ToSessionUsage(eventUsage);
                    break;
                case ModelErrorEvent err:
                    throw new ProviderRequestException(
                        err.Message,
                        errorCode: err.Code,
                        retryable: err.Retryable,
                        retryAfterMs: err.RetryAfterMs);
            }
        }

        return (summary.ToString().Trim(), usage);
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
        string? focus,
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
                focus,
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
                focus,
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
        var cfg = _svc.Config.Compaction!;
        if (model.ContextWindow <= 0)
        {
            return;
        }

        var trigger = ComputeAutoCompactTrigger(cfg, model.ContextWindow);
        var band = (long)Math.Floor(0.8 * trigger);
        if (tokensAfter > band || tokensAfter >= tokensBefore)
        {
            _svc.Trace.Log("warn", $"{method} compaction made insufficient progress: tokens {tokensBefore} -> {tokensAfter} (band {band}); auto-compact cooldown {AutoCompactCooldownSteps} steps");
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
            _svc.Trace.Log("context", "pre-summary cache discarded: context changed");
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
        var summaryMessageText = "[Conversation summary of earlier turns]\n" + cache.SummaryText;
        var preview = new List<ChatMessage>(1 + plan.TailMessages.Count)
        {
            new("compaction-preview", ChatRole.User, [new TextPart(summaryMessageText)]),
        };
        preview.AddRange(plan.TailMessages);
        var violations = ReductionReplayer.FindInvariantViolations(preview);
        if (violations.Count > 0)
        {
            _svc.Trace.Log("context", "pre-summary cache discarded: " + string.Join("; ", violations));
            return new CompactionOutcome(false, null, "invalid pre-summary");
        }

        var beforeTokens = plan.TokensBefore;
        var afterTokens = TokenEstimator.EstimateMessages(preview, _systemPrompt);
        _store.AppendCompaction(
            cache.SummaryText,
            beforeTokens,
            afterTokens,
            plan.SummarizedIds,
            plan.FirstKeptEntryId,
            "pre-summary");
        _store.AppendModelUsage("compaction:pre-summary", cache.ModelId, cache.Usage, cache.DurationMs);
        _estimatedTokens = afterTokens;
        _lastReductionAt = _time.GetUtcNow();
        InvalidateContextAnchor();
        MarkActivity();
        CheckProgressGate("pre-summary", model, beforeTokens, afterTokens);
        _svc.Trace.Log("context", $"pre-summary applied: {plan.SummarizedIds.Count} events");

        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "compaction_update",
            CompactionId: compactionId,
            Status: "completed",
            Summary: [new AcpCompactionSummaryEntry("text", cache.SummaryText)]), ct).ConfigureAwait(false);
        await SendUsageUpdateAsync(ct, useEstimate: true).ConfigureAwait(false);
        return new CompactionOutcome(true, null, null);
    }

    private async Task TrySendCompactionFailedAsync(string compactionId, string reason)
    {
        try
        {
            await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
                SessionUpdate: "compaction_update",
                CompactionId: compactionId,
                Status: "failed",
                Error: reason), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _svc.Trace.Log("warn", $"compaction failed update could not be sent: {ex.Message}");
        }
    }

    private async Task<CompactionOutcome> CompactCoreAsync(
        bool manual,
        string? focus,
        string method,
        bool allowPreSummaryCache,
        CancellationToken ct)
    {
        if (_model is null)
        {
            throw _svc.Dialect.CreateNoModelSelectedError();
        }

        var model = _model;
        var provider = _svc.Catalog.ProviderFor(model)
            ?? throw _svc.Dialect.CreateProviderRequestFailedError($"provider '{model.Provider}' is not configured");
        var plan = BuildCompactionPlan(manual, out var planError);
        if (plan is null)
        {
            if (planError is not null)
            {
                if (manual)
                {
                    return new CompactionOutcome(false, _svc.Dialect.FormatCompactionFailed(planError), planError);
                }

                _svc.Trace.Log("context", $"auto compaction skipped: {planError}");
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

        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "compaction_update",
            CompactionId: compactionId,
            Status: "in_progress"), ct).ConfigureAwait(false);

        string finalSummary;
        SessionUsage usage;
        long durationMs;
        try
        {
            (finalSummary, usage, durationMs) = await GenerateSummaryAsync(model, provider, plan, focus, compactionId, ct).ConfigureAwait(false);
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
                return new CompactionOutcome(false, _svc.Dialect.FormatCompactionFailed(ex.Message), ex.Message);
            }

            _svc.Trace.Log("context", $"{method} compaction failed: {ex.Message}");
            _autoCompactCooldown = AutoCompactCooldownSteps;
            return new CompactionOutcome(false, null, ex.Message);
        }

        var summaryMessageText = "[Conversation summary of earlier turns]\n" + finalSummary;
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
                return new CompactionOutcome(false, _svc.Dialect.FormatCompactionFailed(reason), reason);
            }

            _svc.Trace.Log("context", $"auto compaction rejected: {reason}");
            _autoCompactCooldown = AutoCompactCooldownSteps;
            return new CompactionOutcome(false, null, reason);
        }

        var beforeTokens = plan.TokensBefore;
        var afterTokens = TokenEstimator.EstimateMessages(preview, _systemPrompt);
        _store.AppendCompaction(
            finalSummary,
            beforeTokens,
            afterTokens,
            plan.SummarizedIds,
            plan.FirstKeptEntryId,
            method);
        _store.AppendModelUsage(
            method == "manual" ? "compaction:manual" : $"compaction:{method}",
            model.Id,
            usage,
            durationMs);
        _estimatedTokens = afterTokens;
        _lastReductionAt = _time.GetUtcNow();
        InvalidateContextAnchor();
        MarkActivity();
        CheckProgressGate(method, model, beforeTokens, afterTokens);

        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "compaction_update",
            CompactionId: compactionId,
            Status: "completed",
            Summary: [new AcpCompactionSummaryEntry("text", finalSummary)]), ct).ConfigureAwait(false);
        await SendUsageUpdateAsync(ct, useEstimate: true).ConfigureAwait(false);

        if (manual)
        {
            return new CompactionOutcome(
                true,
                _svc.Dialect.FormatCompactionComplete(beforeTokens, afterTokens, $"Compacted {plan.SummarizedIds.Count} messages."),
                null);
        }

        return new CompactionOutcome(true, null, null);
    }

    /// <summary>Summarize the oldest turns with the model and record a compaction entry.</summary>
    private async Task<string?> CompactAsync(bool manual, string? focus, CancellationToken ct)
    {
        var outcome = await CompactCoreAsync(
            manual,
            focus,
            manual ? "manual" : "auto",
            allowPreSummaryCache: !manual,
            ct).ConfigureAwait(false);
        return outcome.Reply;
    }

    // ---------------- background pre-summary ----------------

    /// <summary>
    /// Called when a turn ends while the session is idle. Starts a background summary when the
    /// estimated context reaches the warning level, caching the result for the next threshold hit.
    /// Background work only computes text: store writes and ACP updates stay on the main loop.
    /// </summary>
    private void MaybeStartPreSummary()
    {
        var cfg = _svc.Config.Compaction!;
        if (!cfg.Auto || !cfg.PreSummary || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var model = _model;
        if (model is null)
        {
            return;
        }

        var provider = _svc.Catalog.ProviderFor(model);
        if (provider is null)
        {
            return;
        }

        var trigger = ComputeAutoCompactTrigger(cfg, model.ContextWindow);
        var warm = (long)Math.Ceiling(trigger * EffectivePreSummaryPercent(cfg));
        var tokens = EstimateCurrentContextTokens();
        if (tokens < warm)
        {
            return;
        }

        var plan = BuildCompactionPlan(manual: false, out var planError);
        if (plan is null)
        {
            if (planError is not null)
            {
                _svc.Trace.Log("context", $"pre-summary skipped: {planError}");
            }

            return;
        }

        CancellationTokenSource? previousCts = null;
        Task? previousTask = null;
        lock (_preSummaryGate)
        {
            if (Volatile.Read(ref _disposed) != 0)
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
                focus: null,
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
                if (Volatile.Read(ref _disposed) == 0 && _preSummaryGeneration == generation)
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
            _svc.Trace.Log("context", $"pre-summary failed: {ex.Message}");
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

    private void CancelPreSummary(bool clearCache)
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

    /// <summary>Push the current context usage estimate (used by session/new and session/load snapshots).</summary>
    public Task SendUsageSnapshotAsync(CancellationToken ct) =>
        SendUsageUpdateAsync(ct, useEstimate: true);

    private async Task SendUsageUpdateAsync(CancellationToken ct, bool useEstimate = false)
    {
        var window = _model?.ContextWindow ?? 200_000;
        var hasReportedUsage = _lastInputTokens > 0 || _lastOutputTokens > 0 || _lastCacheReadTokens > 0 || _lastCacheWriteTokens > 0;
        long used;
        if (!useEstimate && hasReportedUsage)
        {
            used = _lastInputTokens + _lastOutputTokens + _lastCacheReadTokens + _lastCacheWriteTokens;
        }
        else
        {
            used = EstimateCurrentContextTokens();
        }

        used = Math.Max(0, used);
        var size = Math.Max(1, window);
        if (used == _lastSentUsageUsed && size == _lastSentUsageSize)
        {
            return;
        }

        _lastSentUsageUsed = used;
        _lastSentUsageSize = size;
        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "usage_update",
            Used: used,
            Size: size), ct).ConfigureAwait(false);
    }

    private async Task SendTitleIfNeededAsync(string userPrompt, CancellationToken ct)
    {
        if (_titleSet)
        {
            return;
        }

        _titleSet = true;
        var title = TruncateTitle(userPrompt.Replace('\n', ' ').Trim(), 80);
        if (title.Length == 0)
        {
            title = "New session";
        }

        _store.AppendTitleChange(title, "auto");
        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "session_info_update",
            Title: title,
            UpdatedAt: _time.GetUtcNow().ToString("O")), ct).ConfigureAwait(false);
    }

    private async Task SendTextAsync(string text, CancellationToken ct)
    {
        await _manager.SendUpdateRawAsync(SessionId, new AcpSessionUpdate(
            SessionUpdate: "agent_message_chunk",
            Content: new AcpContentBlock("text", Text: text)), ct).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => DisposeAsync("normal", "normal");

    /// <summary>
    /// Bounded session shutdown: cancels the active turn and background maintenance, waits briefly
    /// for cooperative tasks, writes a single flushed session_exit entry, releases the session lock
    /// and finally disposes MCP connections. Safe to call multiple times.
    /// </summary>
    public async ValueTask DisposeAsync(string reason, string kind)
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

        CancelActiveTurn();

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

        try
        {
            _idleCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        // Critical teardown first so session_exit is durable and the lock is released even if a
        // non-cooperative background task or MCP server later exceeds the shutdown budget.
        WriteSessionExitOnce(reason, kind);
        _sessionLock?.Release();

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

        if (_idleTask is not null)
        {
            try
            {
                await _idleTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
            }
            catch
            {
                // Idle ticker never throws; bounded wait only.
            }
        }

        if (_lockHeartbeatTask is not null)
        {
            try
            {
                await _lockHeartbeatTask.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
            }
            catch
            {
                // Lock heartbeat never throws; bounded wait only.
            }
        }

        // Give an abandoned turn a bounded chance to release the gate before the store is closed;
        // late writes are no-ops after Dispose, so a non-cooperative turn cannot corrupt the log.
        var turnGateHeld = false;
        try
        {
            turnGateHeld = await _turnGate.WaitAsync(TimeSpan.FromMilliseconds(300)).ConfigureAwait(false);
        }
        catch
        {
        }

        if (turnGateHeld)
        {
            _turnGate.Release();
        }

        var maintenanceCompleted = (_idleTask is null || _idleTask.IsCompleted)
                                   && (_lockHeartbeatTask is null || _lockHeartbeatTask.IsCompleted);
        if (maintenanceCompleted)
        {
            try
            {
                _idleCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
        else
        {
            // Never dispose the CTS while a background task may still observe its token; release it
            // only once both maintenance tasks have actually finished.
            var idle = _idleTask ?? Task.CompletedTask;
            var heartbeat = _lockHeartbeatTask ?? Task.CompletedTask;
            _ = Task.WhenAll(idle, heartbeat).ContinueWith(
                static (_, state) =>
                {
                    try
                    {
                        ((CancellationTokenSource)state!).Dispose();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                },
                _idleCts,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        if (_mcp is not null)
        {
            try
            {
                await _mcp.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _svc.Trace.Log("warn", $"MCP dispose failed during session shutdown: {ex.Message}");
            }
        }

        _store.Dispose();
    }

    private void WriteSessionExitOnce(string reason, string kind)
    {
        if (Interlocked.Exchange(ref _exitRecorded, 1) != 0)
        {
            return;
        }

        try
        {
            var pending = _pendingToolCalls.Keys.OrderBy(static id => id, StringComparer.Ordinal).ToArray();
            _store.AppendSessionExit(
                string.IsNullOrWhiteSpace(reason) ? "normal" : reason,
                string.IsNullOrWhiteSpace(kind) ? "normal" : kind,
                pending.Length > 0 ? pending : null);
            _store.Flush();
        }
        catch (Exception ex)
        {
            _svc.Trace.Log("warn", $"session_exit write failed: {ex.Message}");
        }
    }

    private static string ExtractPromptText(List<AcpContentBlock> blocks) =>
        blocks.Count == 0
            ? string.Empty
            : string.Join("\n", blocks.Where(b => b.Type == "text" && b.Text is not null).Select(b => b.Text));

    private static List<ImagePart> ExtractImages(List<AcpContentBlock> blocks)
    {
        var result = new List<ImagePart>();
        foreach (var block in blocks)
        {
            if (block.Type != "image" || string.IsNullOrEmpty(block.Data))
            {
                continue;
            }

            try
            {
                var data = Convert.FromBase64String(block.Data);
                result.Add(new ImagePart(block.MimeType ?? "image/png", data));
            }
            catch (FormatException)
            {
                // Ignore malformed image blocks.
            }
        }

        return result;
    }

    private static string? GetString(JsonElement args, string name)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty(name, out var prop) &&
            prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString();
        }

        return null;
    }

    private static string TruncateText(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        return SessionFormat.SafePrefix(text, max) + "…";
    }

    private static string TruncateTitle(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        return max <= 1
            ? SessionFormat.SafePrefix(text, max)
            : SessionFormat.SafePrefix(text, max - 1) + "…";
    }
}

/// <summary>Internal signal that the host dismissed a permission prompt; mapped to stopReason "cancelled".</summary>
internal sealed class PermissionCancelledException : OperationCanceledException
{
    public PermissionCancelledException()
        : base("Permission request cancelled.")
    {
    }
}
