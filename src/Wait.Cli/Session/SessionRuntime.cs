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
    private double? ActiveTemperature => ConfigLoader.FindActiveAgent(_svc.Config)?.Temperature;

    /// <summary>
    /// agent.&lt;name&gt;.tools (map switches or legacy allow-list) narrows the session tool registry:
    /// removed tools are neither declared to the model nor callable by name from code-mode.
    /// </summary>
    internal static void ApplyActiveAgentToolSwitches(ToolRegistry registry, AgentConfig? agent)
    {
        if (agent is null)
        {
            return;
        }

        HashSet<string>? allowList = agent.Tools is { Count: > 0 } allowed
            ? new HashSet<string>(allowed, StringComparer.OrdinalIgnoreCase)
            : null;
        HashSet<string>? disabled = null;
        if (agent.ToolSwitches is { Count: > 0 } switches)
        {
            foreach (var (name, enabled) in switches)
            {
                if (!enabled)
                {
                    disabled ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    disabled.Add(name);
                }
            }
        }

        if (allowList is null && disabled is null)
        {
            return;
        }

        foreach (var tool in registry.AllTools)
        {
            if ((allowList is not null && !allowList.Contains(tool.Name)) ||
                (disabled is not null && disabled.Contains(tool.Name)))
            {
                registry.Remove(tool.Name);
            }
        }
    }

    private readonly SessionServices _svc;
    private readonly ISessionHostSink _host;
    private readonly SessionStore _store;
    private readonly SessionLock? _sessionLock;
    private readonly OverflowStore _overflow;
    private readonly ToolRegistry _registry;
    private McpManager? _mcp;
    private readonly IReadOnlyList<AcpMcpServer>? _deferredMcpServers;
    private readonly SemaphoreSlim _mcpInitGate = new(1, 1);
    private bool _mcpInitialized;
    private readonly ImagePipeline _images;
    private readonly ReductionPlanner _planner;
    private readonly SessionContextState _context;
    private readonly CompactionCoordinator _compaction;
    private readonly ToolExecutionPipeline _toolPipeline;
    private string _systemPrompt;
    private long _systemEstimateTokens;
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
    private string? _repeatToolSignature;
    private int _repeatToolCount;
    private CompactionOptions? _pendingAgentCompaction;
    private bool _agentCompactionRequested;
    private readonly ConcurrentDictionary<string, string> _pendingToolCalls = new(StringComparer.Ordinal);
    private enum LifecycleState
    {
        Active = 0,
        Closing = 1,
        Sealed = 2,
        Closed = 3,
    }

    private readonly Lock _lifecycleGate = new();
    private Task? _disposeTask;
    private TaskCompletionSource? _activeTurnCompleted;
    private int _lifecycle;
    private int _disposed;
    private string? _shutdownPersistenceError;

    /// <summary>True when the runtime entered Closing/Sealed/Closed and accepts no new work.</summary>
    public bool IsClosing => Volatile.Read(ref _lifecycle) != (int)LifecycleState.Active;

    /// <summary>Non-null when the final session_exit append could not be persisted during shutdown.</summary>
    public string? ShutdownPersistenceError => Volatile.Read(ref _shutdownPersistenceError);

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

    /// <summary>Select value meaning "no explicit effort: let the provider use its default".</summary>
    public const string DefaultEffortOptionId = "default";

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
            ? DefaultEffortOptionId
            : efforts.FirstOrDefault(e => e.Equals(_effort, StringComparison.OrdinalIgnoreCase)) ?? DefaultEffortOptionId;
        var choices = new List<AcpConfigOptionChoice>(efforts.Count + 1)
        {
            new(DefaultEffortOptionId, "Provider default"),
        };
        choices.AddRange(efforts.Select(effort => new AcpConfigOptionChoice(effort, EffortLabel(effort))));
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

            string? nextEffort;
            if (value.Trim().Equals(DefaultEffortOptionId, StringComparison.OrdinalIgnoreCase))
            {
                nextEffort = null;
            }
            else
            {
                nextEffort = _model.ThinkingEfforts.FirstOrDefault(
                    e => e.Equals(value.Trim(), StringComparison.OrdinalIgnoreCase));
                if (nextEffort is null)
                {
                    return ConfigOptionSetResult.InvalidValue;
                }
            }

            _effort = nextEffort;
            _store.AppendModelChange(ModelId ?? _modelId, _effort);
            MarkActivity();
            return ConfigOptionSetResult.Ok;
        }
        finally
        {
            _turnGate.Release();
        }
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
        action is not ("read" or "glob" or "grep" or "webfetch" or "websearch" or "compact");
    public string Cwd { get; }
    public string SessionDirectory => _store.SessionDirectory;
    public string FilePath => _store.FilePath;
    public string? Title => _store.Header.Title;
    public string? Effort => _effort;
    public DateTimeOffset LastActivityAt => _lastActivityAt;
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
        string? variantName = null,
        IReadOnlyList<AcpMcpServer>? deferredMcpServers = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(host);
        _svc = services;
        _host = host;
        _store = store;
        _sessionLock = sessionLock;
        _registry = registry;
        _mcp = mcp;
        _deferredMcpServers = mcp is null ? deferredMcpServers : null;
        _mcpInitialized = _deferredMcpServers is null;
        _model = model;
        _modelId = model?.Id ?? string.Empty;
        _variantName = variantName;
        _effort = effort;
        _titleSet = !string.IsNullOrEmpty(store.Header.Title);
        Cwd = store.Cwd;
        _overflow = new OverflowStore(store.LogsDirectory);
        var approvalsStore = services.UntrustedProject || services.DisablePersistedApprovals
            ? AlwaysAllowStore.None
            : new AlwaysAllowStore(
                Cwd,
                services.ApprovalsPath ?? AlwaysAllowStore.ResolveDefaultPath(),
                services.FileStore,
                services.Trace);
        var permissions = new PermissionCoordinator(
            services.Permissions,
            approvalsStore);
        var truncator = new ToolOutputTruncator(services.Config.ToolOutput!, _overflow);
        _images = new ImagePipeline(services.Config.Images!, services.ImageCodec);
        _planner = new ReductionPlanner(services.Config, _overflow);
        _time = services.TimeProvider ?? TimeProvider.System;
        _context = new SessionContextState();
        _systemPrompt = BuildSystemPrompt();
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

    private string BuildSystemPrompt()
    {
        IReadOnlyList<string> tools = _model?.ToolCall == false
            ? []
            : _registry.All.Select(tool => tool.Name).ToList();
        return SystemPromptBuilder.Build(
            _svc.Config,
            Cwd,
            _svc.Shell,
            _svc.Skills,
            _mcp?.ServerNames ?? [],
            _svc.Commands,
            onWarning: message => _svc.Trace.Log("prompt", message),
            tools: tools,
            mcpDeferred: _mcp is { DeferredToolCount: > 0 },
            untrustedProject: _svc.UntrustedProject);
    }

    private void RebuildModelDependentState()
    {
        _systemPrompt = BuildSystemPrompt();
        _systemEstimateTokens = TokenEstimator.Estimate(_systemPrompt);
        _toolsEstimateTokens = -1;
        _context.ModelOrSystemChanged = true;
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
        var sameModel = string.Equals(_modelId, match.Id, StringComparison.OrdinalIgnoreCase);
        var sameSelection = sameModel &&
            string.Equals(_variantName, choice.VariantName, StringComparison.OrdinalIgnoreCase);
        var changed = !sameModel ||
            !string.Equals(_variantName, choice.VariantName, StringComparison.OrdinalIgnoreCase);
        if (changed)
        {
            _context.ModelOrSystemChanged = true;
            InvalidateContextAnchor();
            _compaction.CancelPreSummary(clearCache: true);
        }

        var nextEffort = choice.Effort;
        if (nextEffort is null && sameSelection)
        {
            // Reselecting the same model must not silently drop a user-selected effort; an
            // explicit reset goes through session/set_config_option with the default value.
            nextEffort = _effort;
        }

        _model = match;
        _modelId = match.Id;
        _variantName = choice.VariantName;
        _effort = nextEffort;
        if (changed)
        {
            RebuildModelDependentState();
        }

        if (changed || !string.Equals(_store.Header.Model, acpId, StringComparison.OrdinalIgnoreCase))
        {
            _store.AppendModelChange(acpId, _effort);
            MarkActivity();
        }
    }

    private static string? ResolveInitialEffort(bool createdNew, ModelChoice? choice, SessionStore store)
    {
        if (createdNew || choice is null)
        {
            return choice?.Effort;
        }

        if (!store.HasRecordedModelChange)
        {
            return choice.Effort;
        }

        return ValidateEffort(choice.Model, store.CurrentEffort);
    }

    private static string? ValidateEffort(ResolvedModel? model, string? effort)
    {
        if (model is null || string.IsNullOrWhiteSpace(effort))
        {
            return null;
        }

        return model.ThinkingEfforts.FirstOrDefault(
            e => e.Equals(effort.Trim(), StringComparison.OrdinalIgnoreCase));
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
        SessionLock? sessionLock;
        ModelChoice? initialChoice;
        var createdNew = false;
        if (!string.IsNullOrEmpty(existingSessionId))
        {
            var existingFile = SessionStore.FindSessionFile(root, existingSessionId);
            if (existingFile is null)
            {
                throw services.Dialect.CreateUnsupportedSessionError(existingSessionId);
            }

            // Cross-process/instance exclusion: take write ownership before reading the snapshot
            // that repair/resume is about to mutate.
            var canonicalId = Path.GetFileNameWithoutExtension(existingFile);
            if (!SessionLock.TryAcquire(canonicalId, root, out sessionLock) || sessionLock is null)
            {
                throw services.Dialect.CreateSessionBusyError();
            }

            try
            {
                var opened = SessionStore.Open(root, canonicalId);
                if (opened is null)
                {
                    throw services.Dialect.CreateUnsupportedSessionError(existingSessionId);
                }

                store = opened;
                initialChoice = ModelSelection.ResolveInitial(services.Catalog, services.Config, store.Header.Model);
            }
            catch
            {
                sessionLock.Release();
                throw;
            }
        }
        else
        {
            initialChoice = ModelSelection.ResolveInitial(services.Catalog, services.Config, storedModelId: null);
            store = SessionStore.Create(root, cwd, model: initialChoice?.AcpId);
            createdNew = true;
            if (!SessionLock.TryAcquire(store.SessionId, root, out sessionLock) || sessionLock is null)
            {
                store.Dispose();
                try
                {
                    File.Delete(store.FilePath);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                throw services.Dialect.CreateSessionBusyError();
            }
        }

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

            ApplyActiveAgentToolSwitches(registry, ConfigLoader.FindActiveAgent(services.Config));

            var initialEffort = ResolveInitialEffort(createdNew, initialChoice, store);
            return new SessionRuntime(
                services,
                host,
                store,
                registry,
                mcp: null,
                initialChoice?.Model,
                initialEffort,
                sessionLock,
                initialChoice?.VariantName,
                deferredMcpServers: services.Compat is null ? null : incomingMcp);
        }
        catch
        {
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

        // Classify before persisting anything: local commands must never create a user turn (or an
        // unfinished user tail that repair would turn into a bogus aborted assistant).
        var isSlash = promptText.StartsWith('/');
        if (isSlash && SlashCommandRouter.IsBuiltin(promptText))
        {
            var handled = await SlashCommandRouter.TryHandleAsync(promptText, CreateSlashContext(), ct).ConfigureAwait(false);
            if (handled)
            {
                return "end_turn";
            }
        }

        // /skill:<name> and custom /<command> invocations expand into an ordinary prompt message;
        // expansion failures only produce a local error and never reach the log or the model.
        var invocation = isSlash && !SlashCommandRouter.IsBuiltin(promptText)
            ? PromptInvocations.TryExpand(promptText, _svc.Skills, _svc.Commands)
            : null;
        if (invocation is { Error: not null })
        {
            await SendTextAsync(invocation.Error, ct).ConfigureAwait(false);
            return "end_turn";
        }

        // Lazy MCP discovery: only a real model turn needs MCP servers. Local slash commands
        // and probe sessions (session/new followed by delete) never spawn MCP subprocesses.
        await EnsureMcpInitializedAsync(ct).ConfigureAwait(false);

        var promptForModel = invocation?.Text ?? promptText;
        var titlePrompt = promptText;
        _store.AppendUserMessage(promptForModel, promptImages);
        MarkActivity();
        await SendUsageUpdateAsync(ct, useEstimate: true).ConfigureAwait(false);

        // A new real turn cancels any in-flight background summary (its result would race this turn)
        // but keeps an already completed, valid cache for the pre-prompt auto-compact check.
        _compaction.CancelPreSummary(clearCache: false);
        var stopReason = await RunToolLoopAsync(promptForModel, ct, titlePrompt).ConfigureAwait(false);
        _compaction.SchedulePreSummaryIfEligible(_context);
        return stopReason;
    }

    private async Task EnsureMcpInitializedAsync(CancellationToken ct)
    {
        if (_mcpInitialized)
        {
            return;
        }

        await _mcpInitGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_mcpInitialized)
            {
                return;
            }

            var started = Stopwatch.StartNew();
            try
            {
                var created = await McpManager.CreateAsync(
                    _svc.Config,
                    _svc.Compat,
                    _deferredMcpServers ?? [],
                    _registry,
                    _svc.ProcessRunner,
                    _svc.Trace,
                    _svc.McpOptions,
                    ct).ConfigureAwait(false);
                if (IsClosing)
                {
                    await created.DisposeAsync().ConfigureAwait(false);
                    throw new OperationCanceledException("Session is closing.");
                }

                _mcp = created;

                var codeMode = _svc.Config.CodeMode ?? new CodeModeConfig();
                if (McpToolExposure.ShouldExposeCodeModeTools(codeMode, created.DeferredToolCount))
                {
                    if (!_registry.AllTools.Any(static tool => tool.Name == "mcp_search"))
                    {
                        _registry.Register(new McpSearchTool(_registry));
                    }

                    if (!_registry.AllTools.Any(static tool => tool.Name == "code_execute"))
                    {
                        _registry.Register(new CodeExecuteTool(_registry, new JintCodeEngine(), codeMode));
                    }
                }

                ApplyActiveAgentToolSwitches(_registry, ConfigLoader.FindActiveAgent(_svc.Config));
                if (created.ServerNames.Count > 0 || created.DeferredToolCount > 0)
                {
                    RebuildModelDependentState();
                }

                foreach (var warning in created.Warnings)
                {
                    _svc.Trace.Log("mcp", warning);
                }

                var toolCount = await created.ConnectedToolCountAsync(CancellationToken.None).ConfigureAwait(false);
                _svc.Trace.Log(
                    "mcp",
                    $"lazy init: elapsedMs={started.ElapsedMilliseconds} servers={created.ServerNames.Count} tools={toolCount} deferred={created.DeferredToolCount}");
                _mcpInitialized = true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _mcpInitialized = true;
                _svc.Trace.Log("mcp", $"lazy init failed: {ex.Message}");
            }
        }
        finally
        {
            _mcpInitGate.Release();
        }
    }

    private async Task SendConfigOptionsUpdateAsync(CancellationToken ct)
    {
        try
        {
            await _host.SendUpdateAsync(
                SessionId,
                new AcpSessionUpdate(
                    SessionUpdate: "config_option_update",
                    ConfigOptions: BuildConfigOptions()),
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _svc.Trace.Log("warn", $"config_option_update failed: {ex.Message}");
        }
    }

    public bool TryBeginTurn(CancellationToken outerCt, out CancellationTokenSource turnCts)
    {
        lock (_turnLock)
        {
            if (Volatile.Read(ref _lifecycle) != (int)LifecycleState.Active || _activeTurnCts is not null)
            {
                turnCts = null!;
                return false;
            }

            _activeTurnCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            _activeTurnCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            turnCts = _activeTurnCts;
            return true;
        }
    }

    public void EndTurn(CancellationTokenSource cts)
    {
        TaskCompletionSource? completed = null;
        lock (_turnLock)
        {
            if (ReferenceEquals(_activeTurnCts, cts))
            {
                _activeTurnCts = null;
                completed = _activeTurnCompleted;
                _activeTurnCompleted = null;
            }
        }

        cts.Dispose();
        completed?.TrySetResult();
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
        SendConfigOptionsAsync = SendConfigOptionsUpdateAsync,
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
        var specs = model.ToolCall ? _registry.ToSpecs() : [];
        _pendingAgentCompaction = null;
        _agentCompactionRequested = false;
        _repeatToolSignature = null;
        _repeatToolCount = 0;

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
            var sawCompleted = false;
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
                    AppendContextUsageHint(AppendRepeatToolHint(view), model),
                    specs,
                    SessionId,
                    _effort,
                    MaxOutputTokens: model.MaxOutput > 0 ? model.MaxOutput : null,
                    Temperature: ActiveTemperature);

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

                // Report the context being sent right away, then throttled estimates as tokens
                // stream so the client's context meter moves before the step completes.
                var requestUsageEstimate = EstimateCurrentContextTokens();
                await SendUsageEstimateAsync(requestUsageEstimate, ct).ConfigureAwait(false);
                var streamedUsageTokens = 0L;
                var lastUsageProgressAt = _time.GetUtcNow();

                async Task ReportStreamProgressAsync(string? delta)
                {
                    streamedUsageTokens += TokenEstimator.Estimate(delta);
                    var now = _time.GetUtcNow();
                    if (now - lastUsageProgressAt < StreamingUsageUpdateInterval)
                    {
                        return;
                    }

                    lastUsageProgressAt = now;
                    await SendUsageEstimateAsync(requestUsageEstimate + streamedUsageTokens, ct).ConfigureAwait(false);
                }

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
                                await ReportStreamProgressAsync(td.Text).ConfigureAwait(false);
                                break;
                            case ThoughtDeltaEvent th:
                                thinking.Append(th.Text);
                                await _host.SendUpdateAsync(SessionId, new AcpSessionUpdate(
                                    SessionUpdate: "agent_thought_chunk",
                                    Content: new AcpContentBlock("text", Text: th.Text)), ct).ConfigureAwait(false);
                                await ReportStreamProgressAsync(th.Text).ConfigureAwait(false);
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
                                await ReportStreamProgressAsync(ta.ArgumentsDelta).ConfigureAwait(false);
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
                                // Normalized usage: Input already includes cache tokens; cache
                                // values are a breakdown and never added to the total again.
                                turnUsage = new SessionUsage
                                {
                                    Input = usage.InputTokens,
                                    Output = usage.OutputTokens,
                                    CacheRead = cacheRead,
                                    CacheWrite = cacheWrite,
                                    TotalTokens = usage.InputTokens + usage.OutputTokens,
                                };
                                requestAnchor = ContextTokenEstimator.TryCreateAnchor(
                                    usage.InputTokens,
                                    requestLastMessageId,
                                    requestViewCount,
                                    requestEpoch,
                                    requestSystemAndTools);
                                break;
                            case CompletedEvent done:
                                stopReason = done.StopReason;
                                sawCompleted = true;
                                break;
                        }
                    }

                    if (!sawCompleted)
                    {
                        throw new ProviderRequestException(
                            "Provider stream ended without a completion event",
                            retryable: true);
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
                catch (ProviderRequestException)
                {
                    // The host already rendered partial text/thinking: record the interrupted tail so
                    // a reload does not synthesize a second assistant and the next turn does not resend it.
                    if (text.Length > 0 || thinking.Length > 0)
                    {
                        AppendInterruptedAttempt(text, thinking, signature, encrypted, model);
                    }

                    throw;
                }

                // Latest request usage defines the anchor; zero/absent input usage falls back to heuristic.
                _context.UsageAnchor = requestAnchor;

                var attemptText = text.ToString();
                List<SessionToolCall> attemptToolCalls;
                try
                {
                    if (!model.ToolCall && calls.Count > 0)
                    {
                        _svc.Trace.Log(
                            "provider",
                            $"ignoring {calls.Count} tool call(s): model '{model.Id}' does not support tool calls");
                    }

                    attemptToolCalls = model.ToolCall ? BuildExecutableToolCalls(stopReason, calls) : [];
                }
                catch (ProviderRequestException)
                {
                    if (text.Length > 0 || thinking.Length > 0)
                    {
                        AppendInterruptedAttempt(text, thinking, signature, encrypted, model);
                    }

                    throw;
                }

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
            var toolEntriesBefore = _store.EntryCount;
            try
            {
                for (var i = 0; i < toolCalls.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var outcome = await _toolPipeline.ExecuteAsync(toolCalls[i], ct).ConfigureAwait(false);
                    TrackRepeatedToolCall(toolCalls[i], outcome);
                }
            }
            catch (OperationCanceledException)
            {
                // Cancellation can land after some tool_result entries were written; synthesize
                // results for every remaining tool call so the next request keeps valid pairing.
                await _toolPipeline.SynthesizeCancelledResultsAsync(toolCalls, toolEntriesBefore).ConfigureAwait(false);
                throw;
            }
            catch (Exception ex)
            {
                // Never leave unpaired tool_use entries on an unexpected tool pipeline failure.
                _svc.Trace.Log("error", $"unexpected tool pipeline exception: {ex.Message}");
                await _toolPipeline.SynthesizeCancelledResultsAsync(toolCalls, toolEntriesBefore).ConfigureAwait(false);
                throw;
            }
        }

        await SendTextAsync("\n[Stopped: maximum tool steps reached.]", ct).ConfigureAwait(false);
        return "max_turn_requests";
    }

    private void TrackRepeatedToolCall(SessionToolCall call, ToolExecutionOutcome outcome)
    {
        var signature = string.Concat(
            call.Name,
            "\u0000",
            call.ArgumentsJson,
            "\u0000",
            outcome.IsError ? "1" : "0",
            "\u0000",
            outcome.Output ?? string.Empty);
        if (string.Equals(signature, _repeatToolSignature, StringComparison.Ordinal))
        {
            _repeatToolCount++;
            return;
        }

        _repeatToolSignature = signature;
        _repeatToolCount = 1;
    }

    /// <summary>
    /// Protocol-confirmed tool calls only: stop reason must be tool_use and every call needs a name
    /// and complete JSON-object arguments. Truncated/partial calls are never turned into requests.
    /// </summary>
    private List<SessionToolCall> BuildExecutableToolCalls(string stopReason, List<PendingToolCall> calls)
    {
        if (calls.Count == 0)
        {
            return [];
        }

        if (!string.Equals(stopReason, "tool_use", StringComparison.Ordinal))
        {
            _svc.Trace.Log(
                "provider",
                $"ignoring {calls.Count} tool call(s): stream ended with stop reason '{stopReason}'");
            return [];
        }

        var result = new List<SessionToolCall>(calls.Count);
        foreach (var call in calls)
        {
            if (string.IsNullOrWhiteSpace(call.Name))
            {
                throw new ProviderRequestException("Provider returned an incomplete tool call (missing name).", retryable: true);
            }

            var argumentsJson = call.Args.Length == 0 ? "{}" : call.Args.ToString();
            try
            {
                using var document = JsonDocument.Parse(argumentsJson);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new ProviderRequestException(
                        $"Provider returned invalid arguments for tool '{call.Name}': expected a JSON object.",
                        retryable: true);
                }
            }
            catch (JsonException ex)
            {
                throw new ProviderRequestException(
                    $"Provider returned incomplete arguments for tool '{call.Name}': {ex.Message}",
                    retryable: true,
                    inner: ex);
            }

            result.Add(new SessionToolCall
            {
                CallId = string.IsNullOrEmpty(call.CallId) ? $"call_{_stepCounter}_{call.Index}" : call.CallId,
                Name = call.Name,
                ArgumentsJson = argumentsJson,
            });
        }

        return result;
    }

    private void AppendInterruptedAttempt(
        StringBuilder text,
        StringBuilder thinking,
        string? signature,
        string? encrypted,
        ResolvedModel model)
    {
        _store.AppendAssistantMessage(
            text.Length == 0 ? null : text.ToString(),
            thinking.Length > 0 ? thinking.ToString() : null,
            signature,
            encrypted,
            toolCalls: null,
            usage: null,
            stopReason: "aborted",
            api: model.Api,
            provider: model.Provider,
            model: model.Id);
        MarkActivity();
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
    /// Bounded session shutdown. Concurrent callers share one completion task. The lifecycle is
    /// Active -> Closing (reject new turns, cancel work) -> Sealed (single flushed session_exit
    /// append under the store lock; later appends rejected) -> Closed (session lock released).
    /// Slow cleanup that never writes the session (MCP disposal) runs after the lock is released.
    /// </summary>
    public ValueTask DisposeAsync(string reason, string kind)
    {
        Task task;
        lock (_lifecycleGate)
        {
            _disposeTask ??= DisposeCoreAsync(reason, kind);
            task = _disposeTask;
        }

        return new ValueTask(task);
    }

    private async Task DisposeCoreAsync(string reason, string kind)
    {
        if (Interlocked.CompareExchange(
                ref _lifecycle,
                (int)LifecycleState.Closing,
                (int)LifecycleState.Active) != (int)LifecycleState.Active)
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

        var timeoutMs = _svc.Config.Runtime?.ShutdownTimeoutMs is > 0
            ? _svc.Config.Runtime.ShutdownTimeoutMs
            : RuntimeConfig.DefaultShutdownTimeoutMs;
        var budget = TimeSpan.FromMilliseconds(timeoutMs);
        // Reserve time inside the same budget for the final exit append, flush and lock release.
        var reserve = TimeSpan.FromMilliseconds(Math.Min(500, Math.Max(50, timeoutMs / 3)));
        var clock = Stopwatch.StartNew();

        TimeSpan Remaining()
        {
            var left = budget - reserve - clock.Elapsed;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }

        // Closing: one shared deadline covers every bounded wait for accepted work; sub-steps
        // never receive a fresh copy of the whole budget.
        await WaitBoundedAsync(_compaction.DisposeAsync().AsTask(), Remaining()).ConfigureAwait(false);

        Task? activeTurn;
        lock (_turnLock)
        {
            activeTurn = _activeTurnCompleted?.Task;
        }

        if (activeTurn is not null)
        {
            await WaitBoundedAsync(activeTurn, Remaining()).ConfigureAwait(false);
        }

        var turnGateHeld = false;
        var gateBudget = Remaining();
        if (gateBudget > TimeSpan.Zero)
        {
            try
            {
                turnGateHeld = await _turnGate.WaitAsync(gateBudget).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
            }
        }

        if (turnGateHeld)
        {
            _turnGate.Release();
        }

        var idle = _idleTask ?? Task.CompletedTask;
        var heartbeat = _lockHeartbeatTask ?? Task.CompletedTask;
        await WaitBoundedAsync(Task.WhenAll(idle, heartbeat), Remaining()).ConfigureAwait(false);

        // Sealed: final append + flush + reject later writes, all inside the store write lock.
        var pending = _pendingToolCalls.Keys.OrderBy(static id => id, StringComparer.Ordinal).ToArray();
        if (!_store.Seal(
                string.IsNullOrWhiteSpace(reason) ? "normal" : reason,
                string.IsNullOrWhiteSpace(kind) ? "normal" : kind,
                pending.Length > 0 ? pending : null,
                out var sealError))
        {
            Volatile.Write(ref _shutdownPersistenceError, sealError);
            _svc.Trace.Log("warn", $"session_exit persist failed: {sealError}");
        }

        Volatile.Write(ref _lifecycle, (int)LifecycleState.Sealed);

        // Closed: release session ownership only after no further session writes are possible.
        _sessionLock?.Release();
        Volatile.Write(ref _lifecycle, (int)LifecycleState.Closed);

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

        // Slow cleanup that never writes the session runs after lock release.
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

    private static async Task WaitBoundedAsync(Task task, TimeSpan timeout)
    {
        if (task.IsCompleted || timeout <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch
        {
            // Bounded: abandoned work is handled by the sealed store and state checks.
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
