using System.Buffers;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Tools;

namespace Wait.Cli.Session;

/// <summary>One per-item delegation authorization check surfaced to the session permission coordinator.</summary>
internal sealed record ToolPermissionCheck(
    string Action,
    string Resource,
    string Title,
    JsonElement Arguments);

/// <summary>
/// The <c>task</c> tool: validates a whole batch, authorizes every delegated role through the
/// session permission coordinator, registers all runs via <see cref="RunSupervisor"/>, and waits
/// (join mode only) for an ordered aggregate of bounded results.
/// </summary>
internal sealed class TaskTool : IAuthorizableTool
{
    private const int MaxContextChars = 8192;
    private const int MaxTaskChars = 16_384;
    private const int MaxNameChars = 64;
    private const int MaxBatchSize = 32;
    private const int ApprovalTaskSummaryChars = 200;

    private readonly SubagentPolicy _policy;
    private readonly SessionServices _services;
    private readonly ToolRegistry _parentRegistry;
    private readonly RunSupervisor _supervisor;
    private readonly Func<ResolvedModel?> _currentModel;
    private readonly Func<string?> _currentEffort;
    private readonly Func<string, ToolPermissionCheck, CancellationToken, Task<PermissionOutcomeKind>> _authorize;
    private readonly Func<string, string?> _writeOverflow;
    private readonly string _cwd;
    private readonly IReadOnlyList<string> _sensitiveDirectories;

    public TaskTool(
        SubagentPolicy policy,
        SessionServices services,
        ToolRegistry parentRegistry,
        RunSupervisor supervisor,
        Func<ResolvedModel?> currentModel,
        Func<string?> currentEffort,
        Func<string, ToolPermissionCheck, CancellationToken, Task<PermissionOutcomeKind>> authorize,
        Func<string, string?> writeOverflow,
        string cwd,
        IReadOnlyList<string> sensitiveDirectories)
    {
        _policy = policy;
        _services = services;
        _parentRegistry = parentRegistry;
        _supervisor = supervisor;
        _currentModel = currentModel;
        _currentEffort = currentEffort;
        _authorize = authorize;
        _writeOverflow = writeOverflow;
        _cwd = cwd;
        _sensitiveDirectories = sensitiveDirectories;
    }

    public string Name => "task";

    public string Description =>
        "Delegate independent read-only analysis tasks to subagents and return their bounded results. Subagents can only read/search the workspace (read/glob/grep); they can never write, run commands, use MCP/network, or delegate. " +
        "mode defaults to join: all tasks run in parallel and results return in input order. Requires runtime.subagents to be explicitly enabled.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"context":{"type":"string","description":"Shared instructions and context for all tasks"},"tasks":{"type":"array","minItems":1,"maxItems":32,"items":{"type":"object","properties":{"name":{"type":"string","description":"Short label for this task (unique within the batch)"},"agent":{"type":"string","description":"Authorized subagent role name"},"task":{"type":"string","description":"Self-contained read-only analysis task"}},"required":["name","agent","task"]},"description":"Tasks to run in parallel"},"mode":{"type":"string","enum":["join"],"description":"join (default): wait for all tasks and return one aggregated result"}},"required":["tasks"]}""";

    public string PermissionAction => ToolActions.Subagent;

    public string PermissionResource(JsonElement arguments, string cwd) => string.Empty;

    public async Task<(IToolPlan? Plan, ToolResult? Denial)> AuthorizeAsync(
        string callId,
        JsonElement arguments,
        string cwd,
        CancellationToken ct)
    {
        if (!TryParseBatch(arguments, out var context, out var items, out var error))
        {
            return (null, Error(error));
        }

        var plans = new List<TaskPlanItem>(items.Count);
        foreach (var item in items)
        {
            var role = _policy.FindRole(item.Agent);
            if (role is null)
            {
                return (null, Error($"subagent role '{item.Agent}' is not enabled or not allowed (allowed: {string.Join(", ", _policy.Roles.Keys)})"));
            }

            if (role.ModelError is { } modelError)
            {
                return (null, Error(modelError));
            }

            var model = role.Model?.Model ?? _currentModel();
            if (model is null)
            {
                return (null, Error("No model is selected to inherit for subagent tasks."));
            }

            var effort = role.Model is not null ? role.Model.Effort : _currentEffort();
            var (tools, specs) = BuildTools(role);
            var plan = new SubagentDispatchPlan
            {
                Role = role,
                Model = model,
                Effort = effort,
                Temperature = role.Temperature,
                SystemPrompt = SubagentRunner.BuildSystemPrompt(role, tools.Keys.ToArray()),
                ToolSpecs = specs,
                Tools = tools,
                ParentPermissions = _services.Permissions,
                Cwd = _cwd,
                SensitiveDirectories = _sensitiveDirectories,
                Context = context ?? string.Empty,
                Task = item.Task,
                MaxSteps = _policy.MaxStepsPerRun,
            };
            plans.Add(new TaskPlanItem(item.Name, role.Name, plan));
        }

        try
        {
            _supervisor.EnsureCanStart(plans.Count);
        }
        catch (RunLimitException ex)
        {
            return (null, Error(ex.Message));
        }

        // Whole-batch preflight passed; now authorize every delegated role before any run starts.
        foreach (var item in plans)
        {
            var modelId = ModelSelection.AcpId(item.Plan.Model, item.Plan.Role.Model?.VariantName);
            var check = new ToolPermissionCheck(
                ToolActions.Subagent,
                item.Plan.Role.Name,
                $"task: {item.Plan.Role.Name} ({item.Name}) · model={modelId} · read-only workspace",
                BuildApprovalArguments(item.Name, item.Plan.Role.Name, modelId, _cwd, item.Plan.Task));
            var outcome = await _authorize(callId, check, ct).ConfigureAwait(false);
            if (outcome == PermissionOutcomeKind.Cancelled)
            {
                throw new PermissionCancelledException();
            }

            if (outcome == PermissionOutcomeKind.Deny)
            {
                return (null, Error($"Permission denied: subagent {item.Plan.Role.Name}"));
            }
        }

        return (new TaskBatchPlan(plans), null);
    }

    public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        IReadOnlyList<TaskPlanItem> plans;
        if (invocation.Plan is TaskBatchPlan prepared)
        {
            plans = prepared.Items;
        }
        else
        {
            var (plan, denial) = await AuthorizeAsync(invocation.CallId, invocation.Arguments, invocation.Cwd, ct).ConfigureAwait(false);
            if (denial is not null)
            {
                return denial;
            }

            plans = ((TaskBatchPlan)plan!).Items;
        }

        var progress = invocation.Progress;
        progress?.Report(new ToolProgressUpdate($"dispatching {plans.Count} run(s)"));
        var total = plans.Count;
        var gate = new object();
        var byId = new Dictionary<string, RunSnapshot>(StringComparer.Ordinal);
        void OnUpdate(RunSnapshot snapshot)
        {
            lock (gate)
            {
                byId[snapshot.RunId] = snapshot;
            }

            if (progress is null)
            {
                return;
            }

            var done = 0;
            string? detail = null;
            lock (gate)
            {
                foreach (var candidate in byId.Values)
                {
                    if (candidate.IsTerminal)
                    {
                        done++;
                    }
                    else if (candidate.State == RunState.Running)
                    {
                        detail ??= candidate.Progress is { Length: > 0 } runningProgress
                            ? $"{candidate.Name}: {runningProgress}"
                            : candidate.Name;
                    }
                }
            }

            var stage = $"{done}/{total} done" + (detail is null ? string.Empty : " · " + detail);
            progress.Report(new ToolProgressUpdate(stage));
        }

        RunBatchReceipt receipt;
        try
        {
            receipt = _supervisor.StartBatch(
                plans.Select(static item => new RunRequest(item.Name, item.Agent, item.Plan)).ToArray(),
                OnUpdate);
        }
        catch (RunLimitException ex)
        {
            return Error(ex.Message);
        }

        IReadOnlyList<RunSnapshot> results;
        try
        {
            results = await _supervisor.WaitAsync(receipt.RunIds, waitAny: false, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _supervisor.CancelBatch(receipt.BatchId, "cancelled");
            throw;
        }
        catch (RunLimitException ex)
        {
            return Error(ex.Message);
        }

        var (output, allFailed) = SubagentResults.Format(results, _writeOverflow);
        return new ToolResult(output, IsError: allFailed);
    }

    private static ToolResult Error(string message) => new($"task failed: {message}", IsError: true);

    private (IReadOnlyDictionary<string, SubagentSandboxTool> Tools, IReadOnlyList<ToolSpec> Specs) BuildTools(
        SubagentRole role)
    {
        var tools = new Dictionary<string, SubagentSandboxTool>(StringComparer.Ordinal);
        var specs = new List<ToolSpec>(3);
        foreach (var name in SubagentPolicy.ReadOnlyTools)
        {
            if (!role.AllowedTools.Contains(name) || !_parentRegistry.TryGetVisible(name, out _))
            {
                continue;
            }

            if (!_services.BuiltinTools.TryGet(name, out var builtin))
            {
                continue;
            }

            var guarded = new SubagentSandboxTool(builtin);
            tools[name] = guarded;
            specs.Add(new ToolSpec(name, guarded.Description, guarded.ParametersJsonSchema));
        }

        return (tools, specs);
    }

    private static bool TryParseBatch(
        JsonElement arguments,
        out string? context,
        out List<TaskItem> items,
        out string error)
    {
        context = null;
        items = [];
        error = string.Empty;
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            error = "arguments must be a JSON object.";
            return false;
        }

        if (arguments.TryGetProperty("context", out var contextElement) &&
            contextElement.ValueKind != JsonValueKind.Null)
        {
            if (contextElement.ValueKind != JsonValueKind.String)
            {
                error = "argument 'context' must be a string.";
                return false;
            }

            context = contextElement.GetString() ?? string.Empty;
            if (context.Length > MaxContextChars)
            {
                error = $"argument 'context' exceeds {MaxContextChars} characters.";
                return false;
            }
        }

        if (arguments.TryGetProperty("mode", out var modeElement) &&
            modeElement.ValueKind != JsonValueKind.Null)
        {
            var mode = modeElement.ValueKind == JsonValueKind.String ? modeElement.GetString() : null;
            if (!string.Equals(mode, "join", StringComparison.OrdinalIgnoreCase))
            {
                error = modeElement.ValueKind == JsonValueKind.String && string.Equals(mode, "background", StringComparison.OrdinalIgnoreCase)
                    ? "mode 'background' is not supported yet; use join."
                    : "argument 'mode' must be 'join'.";
                return false;
            }
        }

        if (!arguments.TryGetProperty("tasks", out var tasksElement) || tasksElement.ValueKind != JsonValueKind.Array)
        {
            error = "argument 'tasks' must be a non-empty array.";
            return false;
        }

        var count = tasksElement.GetArrayLength();
        if (count == 0)
        {
            error = "argument 'tasks' must be a non-empty array.";
            return false;
        }

        if (count > MaxBatchSize)
        {
            error = $"too many tasks in one batch (max {MaxBatchSize}).";
            return false;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in tasksElement.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                error = "each task must be an object with name, agent and task.";
                return false;
            }

            var name = ToolCallInfo.GetString(element, "name");
            var agent = ToolCallInfo.GetString(element, "agent");
            var task = ToolCallInfo.GetString(element, "task");
            if (string.IsNullOrWhiteSpace(name) || name.Trim().Length > MaxNameChars)
            {
                error = $"each task 'name' must be a non-empty string of at most {MaxNameChars} characters.";
                return false;
            }

            if (!names.Add(name.Trim()))
            {
                error = $"duplicate task name '{name.Trim()}' in one batch.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(agent) || agent.Trim().Length > MaxNameChars)
            {
                error = "each task 'agent' must be a non-empty role name.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(task) || task.Length > MaxTaskChars)
            {
                error = $"each task 'task' must be a non-empty string of at most {MaxTaskChars} characters.";
                return false;
            }

            items.Add(new TaskItem(name.Trim(), agent.Trim(), task));
        }

        return true;
    }

    private static JsonElement BuildApprovalArguments(
        string name,
        string agent,
        string modelId,
        string cwd,
        string task)
    {
        var taskSummary = task.Trim();
        if (taskSummary.Length > ApprovalTaskSummaryChars)
        {
            taskSummary = SessionFormat.SafePrefix(taskSummary, ApprovalTaskSummaryChars) + "…";
        }

        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("name", name);
            writer.WriteString("agent", agent);
            writer.WriteString("model", modelId);
            writer.WriteString("scope", "read-only workspace: " + cwd);
            writer.WriteString("task", taskSummary);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    private sealed record TaskItem(string Name, string Agent, string Task);

    private sealed record TaskPlanItem(string Name, string Agent, SubagentDispatchPlan Plan);

    private sealed class TaskBatchPlan(IReadOnlyList<TaskPlanItem> items) : IToolPlan
    {
        public IReadOnlyList<TaskPlanItem> Items { get; } = items;

        public IReadOnlyList<ToolDiff>? Diffs => null;

        public Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct) =>
            throw new NotSupportedException("TaskBatchPlan is executed by TaskTool.");
    }
}
