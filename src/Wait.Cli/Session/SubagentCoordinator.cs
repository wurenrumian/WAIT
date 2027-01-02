using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Tools;

namespace Wait.Cli.Session;

/// <summary>
/// Per-root-session glue for subagent dispatch: owns the supervisor, registers the task tool, and
/// connects delegation authorization, run lifecycle logs (root JSONL) and run events to the host.
/// </summary>
internal sealed class SubagentCoordinator
{
    private readonly SubagentPolicy _policy;
    private readonly SessionServices _services;
    private readonly string _sessionId;
    private readonly string _cwd;
    private readonly ISessionHostSink _host;
    private readonly PermissionCoordinator _permissions;
    private readonly ToolRegistry _parentRegistry;
    private readonly SubagentRunner _runner;
    private readonly OverflowStore _overflow;
    private readonly RunSupervisor _supervisor;
    private readonly Func<ResolvedModel?> _currentModel;
    private readonly Func<string?> _currentEffort;
    private readonly Func<string, bool> _forceAsk;
    private readonly IReadOnlyList<string> _sensitiveDirectories;

    public SubagentCoordinator(
        SubagentPolicy policy,
        SessionServices services,
        string sessionId,
        string cwd,
        ISessionHostSink host,
        PermissionCoordinator permissions,
        ToolRegistry parentRegistry,
        SessionStore store,
        OverflowStore overflow,
        Func<ResolvedModel?> currentModel,
        Func<string?> currentEffort,
        Func<string, bool> forceAsk)
    {
        _policy = policy;
        _services = services;
        _sessionId = sessionId;
        _cwd = cwd;
        _host = host;
        _permissions = permissions;
        _parentRegistry = parentRegistry;
        _runner = new SubagentRunner(services);
        _overflow = overflow;
        _currentModel = currentModel;
        _currentEffort = currentEffort;
        _forceAsk = forceAsk;
        _sensitiveDirectories = BuildSensitiveDirectories(services, cwd);

        var config = new SubagentsConfig
        {
            Enabled = true,
            MaxConcurrent = policy.MaxConcurrent,
            MaxRunsPerTurn = policy.MaxRunsPerTurn,
            MaxStepsPerRun = policy.MaxStepsPerRun,
            TimeoutMs = policy.TimeoutMs,
        };
        _supervisor = new RunSupervisor(
            sessionId,
            ExecuteRunAsync,
            config,
            services.SubagentScheduler ?? SubagentScheduler.Shared,
            services.TimeProvider,
            services.Trace,
            host as ISessionRunEventSink,
            onBatchAccepted: record =>
            {
                store.AppendRunBatch(record);
            },
            onRunTerminal: snapshot =>
            {
                store.AppendRunTerminal(snapshot);
            });
    }

    public RunSupervisor Supervisor => _supervisor;

    public void RegisterTools(ToolRegistry registry)
    {
        if (_policy.Roles.Count == 0)
        {
            return;
        }

        registry.Register(new TaskTool(
            _policy,
            _services,
            _parentRegistry,
            _supervisor,
            _currentModel,
            _currentEffort,
            AuthorizeCheckAsync,
            writeOverflow: content => _overflow.Write(content),
            _cwd,
            _sensitiveDirectories));
    }

    public void BeginTurn(CancellationToken ct) => _supervisor.BeginTurn(ct);

    public Task EndTurnAsync(TimeSpan waitLimit) => _supervisor.EndTurnAsync(waitLimit);

    public void CancelAll(string reason) => _supervisor.CancelAll(reason);

    public Task DrainAsync(TimeSpan timeout) => _supervisor.DrainAsync(timeout);

    private Task<SubagentOutcome> ExecuteRunAsync(RunExecutionContext context, CancellationToken ct)
    {
        if (context.Payload is not SubagentDispatchPlan plan)
        {
            return Task.FromResult(new SubagentOutcome(false, Error: "invalid subagent dispatch payload"));
        }

        return _runner.RunAsync(plan, context.RunId, context.ReportProgress, ct);
    }

    private Task<PermissionOutcomeKind> AuthorizeCheckAsync(
        string callId,
        ToolPermissionCheck check,
        CancellationToken ct)
    {
        var info = new ToolCallInfo(callId, check.Title, ToolKinds.Other, check.Arguments);
        var request = new ToolApprovalRequest(
            _sessionId,
            info,
            Diffs: null,
            SessionOnly: _forceAsk(check.Action));
        var approvalToolScope = string.IsNullOrWhiteSpace(check.Resource)
            ? "task"
            : $"task:{check.Resource}";
        return _permissions.AuthorizeAsync(check.Action, check.Resource, approvalToolScope, request, _host.RequestPermissionAsync, ct);
    }

    private static string[] BuildSensitiveDirectories(SessionServices services, string cwd)
    {
        var directories = new List<string>();
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            try
            {
                directories.Add(Path.GetFullPath(path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Ignore unusable entries.
            }
        }

        Add(SessionStore.ResolveRoot(services.SessionRootOverride));
        // Block the approvals file itself (its directory can be an ancestor of the workspace in
        // tests or non-standard setups); the default ~/.config/wait directory is blocked below.
        Add(services.ApprovalsPath ?? AlwaysAllowStore.ResolveDefaultPath());
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home))
        {
            Add(Path.Combine(home, ".config", "wait"));
            Add(Path.Combine(home, ".omp"));
            Add(Path.Combine(home, ".ssh"));
            Add(Path.Combine(home, ".aws"));
            Add(Path.Combine(home, ".gnupg"));
        }

        Add(Path.Combine(cwd, ".wait"));
        return directories
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToArray();
    }
}
