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
public sealed partial class SessionRuntime : IAsyncDisposable, IToolExecutionSession
{
    private static readonly TimeSpan IdleFlushTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan IdleTickInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LockHeartbeatInterval = TimeSpan.FromSeconds(15);

    private int MaxToolSteps => Math.Max(0, _svc.Config.Runtime?.MaxToolSteps ?? RuntimeConfig.DefaultMaxToolSteps);
    private int MaxRequestImages => Math.Max(0, _svc.Config.Runtime?.MaxRequestImages ?? RuntimeConfig.DefaultMaxRequestImages);
    private int MaxIncompleteRecoveries => Math.Max(0, _svc.Config.Runtime?.IncompleteRecoveries ?? RuntimeConfig.DefaultIncompleteRecoveries);

    private readonly SessionServices _svc;
    private readonly ISessionHostSink _host;
    private readonly SessionStore _store;
    private readonly SessionLock? _sessionLock;
    private readonly OverflowStore _overflow;
    private readonly ToolRegistry _registry;
    private readonly McpManager? _mcp;
    private readonly ImagePipeline _images;
    private readonly ReductionPlanner _planner;
    private readonly SessionContextState _context;
    private readonly CompactionCoordinator _compaction;
    private readonly ToolExecutionPipeline _toolPipeline;
    private readonly string _systemPrompt;
    private readonly long _systemEstimateTokens;
    private readonly TimeProvider _time;
    private readonly Lock _turnLock = new();
    private readonly SemaphoreSlim _turnGate = new(1, 1);
    private readonly CancellationTokenSource _idleCts = new();

    private CancellationTokenSource? _activeTurnCts;
    private Task? _idleTask;
    private Task? _lockHeartbeatTask;
    private DateTimeOffset _lastActivityAt;
    private DateTimeOffset? _lastFlushActivityAt;
    private ResolvedModel? _model;
    private string _modelId = string.Empty;
    private string? _variantName;
    private string _modeId = SessionModes.Full;
    private string? _effort;
    private bool _titleSet;
    private long _lastInputTokens;
    private long _lastOutputTokens;
    private long _lastCacheReadTokens;
    private long _lastCacheWriteTokens;
    private long _toolsEstimateTokens = -1;
    private int _stepCounter;
    private CompactionOptions? _pendingAgentCompaction;
    private bool _agentCompactionRequested;
    private readonly ConcurrentDictionary<string, string> _pendingToolCalls = new(StringComparer.Ordinal);
    private int _disposed;
    private int _disposeStarted;
    private int _exitRecorded;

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

    public const string EffortConfigId = "effort";

    public enum ConfigOptionSetResult
    {
        Ok,
        Busy,
        UnknownOption,
        InvalidValue,
    }

    /// <summary>
    /// ACP <c>configOptions</c> for the current model: when the model declares thinking efforts,
    /// expose a <c>thought_level</c> select option so Orca's effort picker maps to session/set_config_option.
    /// </summary>
    public List<AcpConfigOption> BuildConfigOptions()
    {
        var model = _model;
        if (model is null || model.ThinkingEfforts.Count == 0)
        {
            return [];
        }

        var efforts = model.ThinkingEfforts;
        var current = string.IsNullOrWhiteSpace(_effort)
            ? null
            : efforts.FirstOrDefault(e => e.Equals(_effort, StringComparison.OrdinalIgnoreCase));
        current ??= DefaultEffort(efforts);
        var choices = efforts
            .Select(effort => new AcpConfigOptionChoice(effort, EffortLabel(effort)))
            .ToList();
        return
        [
            new AcpConfigOption(
                Id: EffortConfigId,
                Name: "Reasoning effort",
                Description: "Thinking effort for the current model",
                Category: "thought_level",
                Type: "select",
                CurrentValue: current,
                Options: choices),
        ];
    }

    public ConfigOptionSetResult TrySetConfigOptionForRequest(string configId, string? value)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_turnGate.Wait(0, CancellationToken.None))
        {
            return ConfigOptionSetResult.Busy;
        }

        try
        {
            if (!string.Equals(configId, EffortConfigId, StringComparison.OrdinalIgnoreCase))
            {
                return ConfigOptionSetResult.UnknownOption;
            }

            if (_model is null || string.IsNullOrWhiteSpace(value))
            {
                return ConfigOptionSetResult.InvalidValue;
            }

            var match = _model.ThinkingEfforts.FirstOrDefault(e => e.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                return ConfigOptionSetResult.InvalidValue;
            }

            _effort = match;
            _store.AppendModelChange(ModelId ?? _modelId, _effort);
            MarkActivity();
            return ConfigOptionSetResult.Ok;
        }
        finally
        {
            _turnGate.Release();
        }
    }

    private static string DefaultEffort(IReadOnlyList<string> efforts)
    {
        foreach (var preferred in new[] { "medium", "high", "low" })
        {
            var match = efforts.FirstOrDefault(e => e.Equals(preferred, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return efforts[efforts.Count / 2];
    }

    private static string EffortLabel(string effort) => effort.ToLowerInvariant() switch
    {
        "minimal" => "Minimal",
        "xhigh" => "Extra high",
        "" => "Default",
        _ => char.ToUpperInvariant(effort[0]) + effort[1..],
    };

    /// <summary>Ask mode forces approval for every mutating/executing tool while read/search/fetch stay auto-allowed.</summary>
    private bool ForceAsk(string action) =>
        ModeId == SessionModes.Ask &&
        action is not ("read" or "glob" or "grep" or "mcp_search" or "webfetch" or "websearch" or "compact");
    public string Cwd { get; }
    public string SessionDirectory => _store.SessionDirectory;
    public string? ModelId => _modelId.Length == 0 ? _modelId : ModelSelection.AcpId(_model!, _variantName);
    public ModelCatalog Catalog => _svc.Catalog;
    public IReadOnlyList<ReductionEntry> Reductions => _store.Reductions;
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
        SessionLock? sessionLock = null,
        string? variantName = null)
        : this(services, (ISessionHostSink)manager, store, registry, mcp, model, effort, sessionLock, variantName)
    {
    }

    public SessionRuntime(
        SessionServices services,
        ISessionHostSink host,
        SessionStore store,
        ToolRegistry registry,
        McpManager? mcp,
        ResolvedModel? model,
        string? effort,
        SessionLock? sessionLock = null,
        string? variantName = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(host);
        _svc = services;
        _host = host;
        _store = store;
        _sessionLock = sessionLock;
        _registry = registry;
        _mcp = mcp;
        _model = model;
        _modelId = model?.Id ?? string.Empty;
        _variantName = variantName;
        _effort = effort;
        _titleSet = !string.IsNullOrEmpty(store.Header.Title);
        Cwd = store.Cwd;
        _overflow = new OverflowStore(store.LogsDirectory);
        var permissions = new PermissionCoordinator(
            services.Permissions,
            new AlwaysAllowStore(Cwd, services.FileStore, services.Trace));
        var truncator = new ToolOutputTruncator(services.Config.ToolOutput!, _overflow);
        _images = new ImagePipeline(services.Config.Images!, services.ImageCodec);
        _planner = new ReductionPlanner(services.Config, _overflow);
        _time = services.TimeProvider ?? TimeProvider.System;
        _context = new SessionContextState();
        _systemPrompt = SystemPromptBuilder.Build(
            services.Config,
            Cwd,
            services.Shell,
            services.Skills,
            mcp?.ServerNames ?? [],
            services.Commands,
            onWarning: message => services.Trace.Log("prompt", message),
            tools: registry.All.Select(tool => tool.Name).ToList(),
            mcpDeferred: mcp is { DeferredToolCount: > 0 });
        _systemEstimateTokens = TokenEstimator.Estimate(_systemPrompt);
        _toolPipeline = new ToolExecutionPipeline(
            registry,
            permissions,
            truncator,
            _images,
            host,
            this,
            services.Trace);
        _compaction = new CompactionCoordinator(new CompactionDependencies
        {
            Config = services.Config.Compaction!,
            Dialect = services.Dialect,
            Catalog = services.Catalog,
            Router = services.Router,
            Trace = services.Trace,
            Time = _time,
            Store = store,
            Host = host,
            State = _context,
            SessionId = store.SessionId,
            CurrentModel = () => _model,
            CurrentEffort = () => _effort,
            SystemEstimateTokens = () => _systemEstimateTokens,
            ToolsEstimateTokens = ToolsEstimateTokens,
            BuildViewMessages = BuildViewMessages,
            EstimateContextTokens = EstimateCurrentContextTokens,
            SendUsageUpdateAsync = (useEstimate, ct) => SendUsageUpdateAsync(ct, useEstimate),
            MarkActivity = MarkActivity,
            IsTurnActive = () => IsTurnActive,
            IsDisposed = () => Volatile.Read(ref _disposed) != 0,
            Planner = _planner,
            Gate = new CacheAwareGate(
                TimeSpan.FromSeconds(Math.Max(0, services.Config.Context?.Reduction?.CacheTtlSeconds ?? ReductionConfig.DefaultCacheTtlSeconds)),
                Math.Max(0, services.Config.Context?.Reduction?.MinSavingTokens ?? ReductionConfig.DefaultMinSavingTokens)),
        });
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
        if (!ModelSelection.TryResolve(_svc.Catalog, selector, out var choice) || choice is null)
        {
            return ModelSetResult.UnknownModel;
        }

        if (Volatile.Read(ref _disposed) != 0 || !_turnGate.Wait(0, CancellationToken.None))
        {
            return ModelSetResult.Busy;
        }

        try
        {
            if (IsTurnActive)
            {
                return ModelSetResult.Busy;
            }

            ApplyModelSelection(choice);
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
        if (!ModelSelection.TryResolve(_svc.Catalog, selector, out var choice) || choice is null)
        {
            return false;
        }

        ApplyModelSelection(choice);
        return true;
    }

    private void ApplyModelSelection(ModelChoice choice)
    {
        var match = choice.Model;
        var acpId = choice.AcpId;
        var changed = !string.Equals(_modelId, match.Id, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_variantName, choice.VariantName, StringComparison.OrdinalIgnoreCase);
        if (changed)
        {
            _context.ModelOrSystemChanged = true;
            InvalidateContextAnchor();
            _compaction.CancelPreSummary(clearCache: true);
        }

        _model = match;
        _modelId = match.Id;
        _variantName = choice.VariantName;
        _effort = choice.Effort;
        if (changed || !string.Equals(_store.Header.Model, acpId, StringComparison.OrdinalIgnoreCase))
        {
            _store.AppendModelChange(acpId, _effort);
            MarkActivity();
        }
    }

    public static Task<SessionRuntime> OpenAsync(
        SessionServices services,
        SessionManager manager,
        string cwd,
        string? existingSessionId,
        List<AcpMcpServer> incomingMcp,
        CancellationToken ct) =>
        OpenAsync(services, (ISessionHostSink)manager, cwd, existingSessionId, incomingMcp, ct);

    public static async Task<SessionRuntime> OpenAsync(
        SessionServices services,
        ISessionHostSink host,
        string cwd,
        string? existingSessionId,
        List<AcpMcpServer> incomingMcp,
        CancellationToken ct)
    {
        var root = SessionStore.ResolveRoot(services.SessionRootOverride);
        SessionStore store;
        ModelChoice? initialChoice;
        var createdNew = false;
        if (!string.IsNullOrEmpty(existingSessionId))
        {
            var opened = SessionStore.Open(root, existingSessionId);
            if (opened is null)
            {
                throw services.Dialect.CreateUnsupportedSessionError(existingSessionId);
            }

            store = opened;
            initialChoice = ModelSelection.ResolveInitial(services.Catalog, services.Config, store.Header.Model);
        }
        else
        {
            initialChoice = ModelSelection.ResolveInitial(services.Catalog, services.Config, storedModelId: null);
            store = SessionStore.Create(root, cwd, model: initialChoice?.AcpId);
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

                // The JSONL log stays complete; keep only the post-compaction window in memory.
                store.TrimToLatestCompaction();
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

            var codeMode = services.Config.CodeMode ?? new CodeModeConfig();
            if (McpToolExposure.ShouldExposeCodeModeTools(codeMode, mcp?.DeferredToolCount ?? 0))
            {
                // v0 only targets MCP tools; other targets still bind the MCP registry.
                registry.Register(new McpSearchTool(registry));
                registry.Register(new CodeExecuteTool(registry, new JintCodeEngine(), codeMode));
            }

            var initialEffort = createdNew ? initialChoice?.Effort : store.CurrentEffort ?? initialChoice?.Effort;
            return new SessionRuntime(
                services,
                host,
                store,
                registry,
                mcp,
                initialChoice?.Model,
                initialEffort,
                sessionLock,
                initialChoice?.VariantName);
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

        var userSkillsRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".agents",
            "skills");
        foreach (var skill in _svc.Skills)
        {
            var description = string.IsNullOrWhiteSpace(skill.Description) ? "Skill" : skill.Description;
            var scope = skill.Directory.StartsWith(userSkillsRoot, StringComparison.OrdinalIgnoreCase) ? "user" : "repo";
            yield return new AcpCommandInfo(
                $"skill:{skill.Name}",
                description,
                new AcpCommandInput("[arguments]"),
                new AcpCommandMeta(scope, skill.SkillFilePath));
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

        var isSlash = promptText.StartsWith('/');
        var invocation = isSlash && !SlashCommandRouter.IsBuiltin(promptText)
            ? PromptInvocations.TryExpand(promptText, _svc.Skills, _svc.Commands)
            : null;
        var promptForModel = invocation?.Text ?? promptText;
        var titlePrompt = promptText;
        _store.AppendUserMessage(promptForModel, promptImages);
        MarkActivity();
        await SendUsageUpdateAsync(ct, useEstimate: true).ConfigureAwait(false);

        // Slash commands are handled locally and never reach the model; /skill:<name> and custom
        // /<command> invocations are expanded into the prompt instead.
        if (isSlash)
        {
            if (await SlashCommandRouter.TryHandleAsync(promptText, CreateSlashContext(), ct).ConfigureAwait(false))
            {
                return "end_turn";
            }

            if (invocation is { Error: not null })
            {
                await SendTextAsync(invocation.Error, ct).ConfigureAwait(false);
                return "end_turn";
            }
        }

        // A new real turn cancels any in-flight background summary (its result would race this turn)
        // but keeps an already completed, valid cache for the pre-prompt auto-compact check.
        _compaction.CancelPreSummary(clearCache: false);
        var stopReason = await RunToolLoopAsync(promptForModel, ct, titlePrompt).ConfigureAwait(false);
        _compaction.SchedulePreSummaryIfEligible(_context);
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

        _compaction.CancelPreSummary(clearCache: true);
    }

    private SlashCommandContext CreateSlashContext() => new()
    {
        SessionId = SessionId,
        Dialect = _svc.Dialect,
            CurrentModelId = () => ModelId ?? string.Empty,
        TryApplyModel = TryApplyModelForSlash,
        BuildContextReport = BuildContextReport,
        BuildViewMessages = BuildViewMessages,
        ExistingReductions = _store.Reductions,
        PlanShake = (view, reductions, mode, protect) => _planner.PlanShake(view, reductions, mode, protect),
        ApplyReductions = planned =>
        {
            foreach (var entry in planned)
            {
                _store.AppendReduction(entry);
            }

            if (planned.Count > 0)
            {
                _context.LastReductionAt = _time.GetUtcNow();
                InvalidateContextAnchor();
                MarkActivity();
            }
        },
        SystemEstimateTokens = _systemEstimateTokens,
        SendUsageUpdateAsync = (useEstimate, ct) => SendUsageUpdateAsync(ct, useEstimate),
        SendTextAsync = SendTextAsync,
        CompactAsync = async (focus, ct) =>
        {
            var outcome = await _compaction.CompactAsync(CompactionTrigger.Manual, focus, ct).ConfigureAwait(false);
            return outcome.Reply;
        },
    };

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

    // ---------------- tool loop ----------------

    private async Task<string> RunToolLoopAsync(string userPrompt, CancellationToken ct, string? titlePrompt = null)
    {
        if (_model is null)
        {
            throw _svc.Dialect.CreateNoModelSelectedError();
        }

        var model = _model;
        var provider = _svc.Catalog.ProviderFor(model)
            ?? throw _svc.Dialect.CreateProviderRequestFailedError($"provider '{model.Provider}' is not configured");
        var specs = _registry.ToSpecs();
        _pendingAgentCompaction = null;
        _agentCompactionRequested = false;

        var maxSteps = MaxToolSteps;
        for (var step = 0; maxSteps <= 0 || step < maxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            _stepCounter++;

            var agentCompacted = false;
            if (_pendingAgentCompaction is { } pending)
            {
                _pendingAgentCompaction = null;
                var pendingOutcome = await _compaction.CompactAsync(CompactionTrigger.Agent, pending, ct).ConfigureAwait(false);
                agentCompacted = pendingOutcome.Applied;
                _svc.Trace.Log(
                    "context",
                    $"agent compaction: applied={pendingOutcome.Applied}"
                    + (pendingOutcome.Error is { Length: > 0 } pendingError ? $" ({pendingError})" : string.Empty));
                if (agentCompacted)
                {
                    model = _model!;
                    provider = _svc.Catalog.ProviderFor(model)!;
                }
            }

            var stepFingerprints = await _compaction.MaybeAutoReduceAsync(_context, ct).ConfigureAwait(false);
            if (!agentCompacted && await _compaction.TryAutoCompactAsync(model, ct).ConfigureAwait(false))
            {
                // Re-read model/provider after compaction (no changes, just clarity).
                model = _model!;
                provider = _svc.Catalog.ProviderFor(model)!;
                stepFingerprints = null;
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

                var view = BuildViewMessagesWithImages(out var sameAsBaseView);
                var request = new ModelRequest(
                    model,
                    provider,
                    _systemPrompt,
                    AppendContextUsageHint(view, model),
                    specs,
                    SessionId,
                    _effort,
                    MaxOutputTokens: model.MaxOutput > 0 ? model.MaxOutput : null);

                var requestEpoch = _context.ContextEpoch;
                var requestViewCount = view.Count;
                var requestLastMessageId = view.Count > 0 ? view[^1].Id : null;
                var requestSystemAndTools = SystemAndToolsTokens();
                UsageAnchor? requestAnchor = null;
                _context.LastRequestFingerprints = stepFingerprints is not null && sameAsBaseView
                    ? stepFingerprints
                    : CacheSuffixGuard.Fingerprint(view);
                stepFingerprints = null;
                _context.LastRequestEpoch = requestEpoch;
                _context.LastModelRequestAt = _time.GetUtcNow();
                MarkActivity();
                _context.ModelOrSystemChanged = false;

                try
                {
                    await foreach (var ev in _svc.Router.StreamAsync(request, ct).ConfigureAwait(false))
                    {
                        ct.ThrowIfCancellationRequested();
                        switch (ev)
                        {
                            case TextDeltaEvent td:
                                text.Append(td.Text);
                                await _host.SendUpdateAsync(SessionId, new AcpSessionUpdate(
                                    SessionUpdate: "agent_message_chunk",
                                    Content: new AcpContentBlock("text", Text: td.Text)), ct).ConfigureAwait(false);
                                break;
                            case ThoughtDeltaEvent th:
                                thinking.Append(th.Text);
                                await _host.SendUpdateAsync(SessionId, new AcpSessionUpdate(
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
                    var outcome = await _compaction.CompactAsync(CompactionTrigger.Overflow, ct).ConfigureAwait(false);
                    if (!outcome.Applied)
                    {
                        throw _svc.Dialect.CreateProviderRequestFailedError($"Context overflow recovery failed: {pex.Message}");
                    }

                    continue;
                }

                // Latest request usage defines the anchor; zero/absent input usage falls back to heuristic.
                _context.UsageAnchor = requestAnchor;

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
                    var trigger = cfg.TriggerTokens(window);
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
                        var outcome = await _compaction.CompactAsync(CompactionTrigger.Incomplete, ct).ConfigureAwait(false);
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

            await SendUsageUpdateAsync(ct, useEstimate: false).ConfigureAwait(false);

            if (toolCalls.Count == 0)
            {
                await SendUsageUpdateAsync(ct).ConfigureAwait(false);
                await SendTitleIfNeededAsync(titlePrompt ?? userPrompt, ct).ConfigureAwait(false);
                return NormalizeStopReason(stopReason, model);
            }

            // Execute tool calls sequentially, preserving tool_use/tool_result pairing.
            var toolEntriesBefore = _store.SnapshotEntries().Length;
            try
            {
                for (var i = 0; i < toolCalls.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    await _toolPipeline.ExecuteAsync(toolCalls[i], ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Cancellation can land after some tool_result entries were written; synthesize
                // results for every remaining tool call so the next request keeps valid pairing.
                await _toolPipeline.SynthesizeCancelledResultsAsync(toolCalls, toolEntriesBefore).ConfigureAwait(false);
                throw;
            }
        }

        await SendTextAsync("\n[Stopped: maximum tool steps reached.]", ct).ConfigureAwait(false);
        return "max_turn_requests";
    }

    private sealed class PendingToolCall
    {
        public int Index { get; init; }
        public string CallId { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public StringBuilder Args { get; } = new();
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

        Volatile.Write(ref _disposed, 1);
        CancelActiveTurn();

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

        // Bounded wait for the compaction coordinator's background pre-summary task.
        await _compaction.DisposeAsync().ConfigureAwait(false);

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
}

/// <summary>Internal signal that the host dismissed a permission prompt; mapped to stopReason "cancelled".</summary>
internal sealed class PermissionCancelledException : OperationCanceledException
{
    public PermissionCancelledException()
        : base("Permission request cancelled.")
    {
    }
}
