using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Acornima;
using Jint;
using Jint.Native;
using Jint.Native.Error;
using Jint.Native.Object;
using Jint.Runtime;
using Jint.Runtime.Interop;

namespace Wait.Cli.Tools.CodeMode;

/// <summary>
/// In-process JavaScript engine backed by Jint. Bindings are built from native Jint
/// <see cref="ObjectInstance"/> / <see cref="ClrFunction"/> values only (no CLR reflection interop),
/// and every MCP call is synchronous from the script's point of view (the host waits on the task
/// while forwarding cancellation).
/// </summary>
public sealed class JintCodeEngine : ICodeEngine, IDisposable
{
    private const int MaxLineChars = 768;
    private const int MaxConsoleChars = 64 * 1024;
    private const int MaxJsonDepth = 32;

    // Script execution is synchronous JS that may block on MCP calls; run it on a dedicated
    // worker thread so the session loop is never blocked, and bound concurrency per engine instance
    // (avoiding a process-wide static lock that stalls unrelated sessions under w8 serve).
    private readonly SemaphoreSlim _executionGate = new(1, 1);

    public async Task<CodeExecutionResult> ExecuteAsync(
        string script,
        IReadOnlyDictionary<string, IReadOnlyList<CodeToolBinding>> bindings,
        CodeExecutionLimits limits,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(limits);
        ct.ThrowIfCancellationRequested();

        await _executionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Factory.StartNew(
                    () => ExecuteCore(script, bindings, limits, ct),
                    CancellationToken.None,
                    TaskCreationOptions.LongRunning,
                    TaskScheduler.Default)
                .ConfigureAwait(false);
        }
        finally
        {
            _executionGate.Release();
        }
    }

    public void Dispose() => _executionGate.Dispose();

    private static CodeExecutionResult ExecuteCore(
        string script,
        IReadOnlyDictionary<string, IReadOnlyList<CodeToolBinding>> bindings,
        CodeExecutionLimits limits,
        CancellationToken ct)
    {
        var timeoutMs = limits.TimeoutMs > 0 ? limits.TimeoutMs : 30000;
        var memoryMb = limits.MemoryLimitMb > 0 ? limits.MemoryLimitMb : 64;
        var maxStatements = limits.MaxStatements > 0 ? limits.MaxStatements : 1_000_000;

        var console = new ConsoleBuffer();
        using var execCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeoutMs > 0)
        {
            execCts.CancelAfter(timeoutMs);
        }

        var budget = new BudgetConstraint(timeoutMs, maxStatements, ct, execCts.Token);

        Prepared<Acornima.Ast.Script> prepared;
        try
        {
            prepared = Engine.PrepareScript(script, "code_execute");
        }
        catch (ScriptPreparationException ex)
        {
            var detail = ex.InnerException?.Message ?? ex.Message;
            return new CodeExecutionResult(
                string.Empty,
                $"SyntaxError: {detail}",
                TimedOut: false,
                StatementsExecuted: 0);
        }

        Engine engine;
        try
        {
            engine = new Engine(options =>
            {
                options.LimitMemory((long)memoryMb * 1024 * 1024);
                options.Constraints.Constraints.Add(budget);
                options.Constraints.MaxRecursionDepth = 64;
                options.Constraints.StackOverflowGuard = true;
                options.Constraints.RegexTimeout = TimeSpan.FromMilliseconds(Math.Max(100, timeoutMs));
            });
        }
        catch (Exception ex)
        {
            return new CodeExecutionResult(
                console.GetOutput(),
                $"Failed to initialize script engine: {ex.Message}",
                TimedOut: false,
                StatementsExecuted: 0);
        }

        // mcp.<server>.<tool>(args) tree: native JsObject + ClrFunction only.
        var serverEntries = new List<KeyValuePair<string, JsValue>>(bindings.Count);
        foreach (var (server, tools) in bindings)
        {
            var toolEntries = new List<KeyValuePair<string, JsValue>>(tools.Count);
            foreach (var binding in tools)
            {
                var captured = binding;
                toolEntries.Add(new KeyValuePair<string, JsValue>(
                    captured.Name,
                    new ClrFunction(
                        engine,
                        captured.Name,
                        (_, args) => InvokeBinding(engine, captured, args, execCts.Token, ct),
                        1)));
            }

            serverEntries.Add(new KeyValuePair<string, JsValue>(
                server,
                JsObject.CreateFromEntries(engine, toolEntries)));
        }

        var mcpObject = JsObject.CreateFromEntries(engine, serverEntries);
        engine.SetValue("mcp", mcpObject);

        var log = new ClrFunction(engine, "log", (_, args) =>
        {
            console.WriteLine(FormatConsoleArgs(engine, args, execCts.Token));
            return JsValue.Undefined;
        });
        var consoleObject = JsObject.CreateFromEntries(engine,
        [
            new KeyValuePair<string, JsValue>("log", log),
            new KeyValuePair<string, JsValue>("info", log),
            new KeyValuePair<string, JsValue>("warn", log),
            new KeyValuePair<string, JsValue>("error", log),
        ]);
        engine.SetValue("console", consoleObject);

        string? error = null;
        var timedOut = false;
        budget.Begin();
        try
        {
            engine.Execute(prepared);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException("Script execution cancelled.", ex, ct);
            }

            if (ex is StatementsCountOverflowException)
            {
                timedOut = false;
                error = $"Execution exceeded statement limit ({maxStatements}).";
            }
            else if (ex is TimeoutException || (execCts.IsCancellationRequested && !ct.IsCancellationRequested))
            {
                timedOut = true;
                error = $"Execution timed out after {timeoutMs} ms.";
            }
            else if (ex is MemoryLimitExceededException)
            {
                error = $"Execution exceeded memory limit ({memoryMb} MB).";
            }
            else if (ex is ParseErrorException parseError)
            {
                error = $"SyntaxError: {parseError.Message}";
            }
            else if (ex is JavaScriptException jsError)
            {
                var text = jsError.GetJavaScriptErrorString();
                error = string.IsNullOrWhiteSpace(text) ? jsError.Message : text;
            }
            else
            {
                error = ex.Message;
            }
        }

        return new CodeExecutionResult(
            console.GetOutput(),
            error,
            timedOut,
            budget.Statements);
    }

    private static JsString InvokeBinding(
        Engine engine,
        CodeToolBinding binding,
        JsValue[] args,
        CancellationToken execToken,
        CancellationToken outerToken)
    {
        try
        {
            var argsJson = args.Length == 0 || args[0].IsUndefined()
                ? "{}"
                : SerializeJson(engine, args[0], execToken);

            var result = binding.Invoke(argsJson, execToken).GetAwaiter().GetResult();
            if (result.IsError)
            {
                throw new JavaScriptException(engine.Intrinsics.Error, result.Output ?? $"MCP tool '{binding.Server}/{binding.Name}' failed.");
            }

            return new JsString(result.Output ?? string.Empty);
        }
        catch (JavaScriptException)
        {
            throw;
        }
        catch (OperationCanceledException) when (outerToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("Script execution cancelled.", outerToken);
        }
        catch (OperationCanceledException) when (execToken.IsCancellationRequested && !outerToken.IsCancellationRequested)
        {
            throw new TimeoutException("Execution timed out while calling an MCP tool.");
        }
        catch (OperationCanceledException ex)
        {
            throw new JavaScriptException(
                engine.Intrinsics.Error,
                $"MCP tool '{binding.Server}/{binding.Name}' was cancelled: {ex.Message}");
        }
        catch (Exception ex)
        {
            throw new JavaScriptException(
                engine.Intrinsics.Error,
                $"MCP tool '{binding.Server}/{binding.Name}' failed: {ex.Message}");
        }
    }

    private static string FormatConsoleArgs(Engine engine, JsValue[] args, CancellationToken ct)
    {
        if (args.Length == 0)
        {
            return string.Empty;
        }

        var budget = new JsonWriteBudget(ct);
        var sb = new StringBuilder();
        for (var i = 0; i < args.Length; i++)
        {
            if (i > 0)
            {
                sb.Append(' ');
            }

            sb.Append(FormatConsoleValue(engine, args[i], budget));
        }

        return sb.ToString();
    }

    private static string FormatConsoleValue(Engine engine, JsValue value, JsonWriteBudget budget)
    {
        switch (value.Type)
        {
            case Types.String:
                return value.AsString();
            case Types.Undefined:
                return "undefined";
            case Types.Null:
                return "null";
            case Types.Symbol:
                return value.ToString();
        }

        if (value.IsCallable())
        {
            return "[Function]";
        }

        try
        {
            return SerializeJson(engine, value, budget);
        }
        catch (JavaScriptException)
        {
            return "[object]";
        }
    }

    private static string SerializeJson(Engine engine, JsValue value, CancellationToken ct = default) =>
        SerializeJson(engine, value, new JsonWriteBudget(ct));

    private static string SerializeJson(Engine engine, JsValue value, JsonWriteBudget budget)
    {
        var sb = new StringBuilder();
        WriteJson(engine, sb, value, new HashSet<ObjectInstance>(ReferenceEqualityComparer.Instance), 0, budget);
        return sb.ToString();
    }

    private static void WriteJson(
        Engine engine,
        StringBuilder sb,
        JsValue value,
        HashSet<ObjectInstance> visiting,
        int depth,
        JsonWriteBudget budget)
    {
        budget.EnterNode(engine, sb, depth);
        if (depth > MaxJsonDepth)
        {
            throw new JavaScriptException(engine.Intrinsics.TypeError, "Converting object to JSON exceeded maximum depth.");
        }

        switch (value.Type)
        {
            case Types.Null:
            case Types.Undefined:
                sb.Append("null");
                return;
            case Types.Boolean:
                sb.Append(value.AsBoolean() ? "true" : "false");
                return;
            case Types.Number:
                AppendJsonNumber(sb, value.AsNumber());
                return;
            case Types.String:
                AppendJsonString(sb, value.AsString());
                return;
            case Types.BigInt:
                throw new JavaScriptException(engine.Intrinsics.TypeError, "Do not know how to serialize a BigInt.");
            case Types.Symbol:
                sb.Append("null");
                return;
            case Types.Object:
                break;
            default:
                sb.Append("null");
                return;
        }

        if (value is JsArray array)
        {
            var length = array.Length;
            if (length > JsonWriteBudget.MaxNodes)
            {
                throw new JavaScriptException(
                    engine.Intrinsics.TypeError,
                    "Converting object to JSON exceeded maximum node count.");
            }

            if (!visiting.Add(array))
            {
                throw new JavaScriptException(engine.Intrinsics.TypeError, "Converting circular structure to JSON.");
            }

            try
            {
                // Enumerate own index properties rather than scanning 0..Length blindly; holes
                // become null without touching nonexistent elements.
                var indices = new List<uint>();
                foreach (var key in array.GetOwnPropertyKeys(Types.String))
                {
                    if (key.Type != Types.String)
                    {
                        continue;
                    }

                    if (uint.TryParse(key.AsString(), NumberStyles.None, CultureInfo.InvariantCulture, out var index) &&
                        index < length)
                    {
                        indices.Add(index);
                    }
                }

                indices.Sort();
                sb.Append('[');
                uint position = 0;
                var nextIndex = 0;
                while (position < length)
                {
                    if (position > 0)
                    {
                        sb.Append(',');
                    }

                    budget.EnterNode(engine, sb, depth + 1);
                    if (nextIndex < indices.Count && indices[nextIndex] == position)
                    {
                        var keyValue = JsString.Create(position.ToString(CultureInfo.InvariantCulture));
                        var element = array.Get(keyValue, array);
                        if (element.Type is Types.Undefined or Types.Symbol || element.IsCallable())
                        {
                            sb.Append("null");
                        }
                        else
                        {
                            WriteJson(engine, sb, element, visiting, depth + 1, budget);
                        }

                        nextIndex++;
                    }
                    else
                    {
                        sb.Append("null");
                    }

                    position++;
                }

                sb.Append(']');
            }
            finally
            {
                visiting.Remove(array);
            }

            return;
        }

        var obj = (ObjectInstance)value;
        if (!visiting.Add(obj))
        {
            throw new JavaScriptException(engine.Intrinsics.TypeError, "Converting circular structure to JSON.");
        }

        try
        {
            sb.Append('{');
            var first = true;
            foreach (var (key, _) in obj.GetOwnProperties())
            {
                if (key.Type != Types.String)
                {
                    continue;
                }

                var descriptor = obj.GetOwnProperty(key);
                if (descriptor is null || !descriptor.Enumerable)
                {
                    continue;
                }

                // obj.Get invokes getters, matching JSON.stringify semantics.
                var propertyValue = obj.Get(key, obj);
                if (propertyValue.Type is Types.Undefined or Types.Symbol || propertyValue.IsCallable())
                {
                    continue;
                }

                if (!first)
                {
                    sb.Append(',');
                }

                first = false;
                AppendJsonString(sb, key.AsString());
                sb.Append(':');
                WriteJson(engine, sb, propertyValue, visiting, depth + 1, budget);
            }

            sb.Append('}');
        }
        finally
        {
            visiting.Remove(obj);
        }
    }

    private sealed class JsonWriteBudget
    {
        public const int MaxNodes = 10_000;
        public const int MaxChars = 256 * 1024;
        private readonly CancellationToken _ct;
        private int _nodes;

        public JsonWriteBudget(CancellationToken ct) => _ct = ct;

        public void EnterNode(Engine engine, StringBuilder sb, int depth)
        {
            _ct.ThrowIfCancellationRequested();

            if (++_nodes > MaxNodes)
            {
                throw new JavaScriptException(
                    engine.Intrinsics.TypeError,
                    "Converting object to JSON exceeded maximum node count.");
            }

            if (depth > MaxJsonDepth)
            {
                throw new JavaScriptException(
                    engine.Intrinsics.TypeError,
                    "Converting object to JSON exceeded maximum depth.");
            }

            if (sb.Length > MaxChars)
            {
                throw new JavaScriptException(
                    engine.Intrinsics.TypeError,
                    "Converting object to JSON exceeded maximum output size.");
            }
        }
    }

    private static void AppendJsonNumber(StringBuilder sb, double number)
    {
        if (double.IsNaN(number) || double.IsInfinity(number))
        {
            sb.Append("null");
            return;
        }

        if (number == 0)
        {
            sb.Append('0');
            return;
        }

        sb.Append(number.ToString("R", CultureInfo.InvariantCulture));
    }

    private static void AppendJsonString(StringBuilder sb, string value)
    {
        sb.Append('"');
        sb.Append(JsonEncodedText.Encode(value).Value);
        sb.Append('"');
    }

    private sealed class ConsoleBuffer
    {
        private readonly StringBuilder _builder = new();
        private bool _truncated;

        public void WriteLine(string line)
        {
            if (_truncated)
            {
                return;
            }

            if (line.Length > MaxLineChars)
            {
                var cut = MaxLineChars;
                if (char.IsHighSurrogate(line[cut - 1]))
                {
                    cut--;
                }

                line = line[..cut] + "…";
            }

            const string marker = "\n[console output truncated]\n";
            var budget = MaxConsoleChars - marker.Length;
            if (_builder.Length + line.Length + 1 > budget)
            {
                var remaining = budget - _builder.Length;
                if (remaining > 0)
                {
                    if (remaining < line.Length)
                    {
                        remaining = IsHighSurrogate(line[remaining - 1]) ? remaining - 1 : remaining;
                    }

                    if (remaining > 0)
                    {
                        _builder.Append(line, 0, remaining);
                    }
                }

                _builder.Append(marker);
                _truncated = true;
                return;
            }

            _builder.Append(line).Append('\n');
        }

        public string GetOutput()
        {
            var length = _builder.Length;
            while (length > 0 && (_builder[length - 1] == '\n' || _builder[length - 1] == '\r'))
            {
                length--;
            }

            return length == _builder.Length ? _builder.ToString() : _builder.ToString(0, length);
        }

        private static bool IsHighSurrogate(char c) => char.IsHighSurrogate(c);
    }

    /// <summary>Enforces the wall-clock deadline, outer cancellation and statement budget per statement.</summary>
    private sealed class BudgetConstraint : Constraint
    {
        private readonly int _timeoutMs;
        private readonly long _maxStatements;
        private readonly CancellationToken _outerToken;
        private readonly CancellationToken _execToken;
        private readonly long _deadlineTicks;
        private long _statements;

        public BudgetConstraint(int timeoutMs, long maxStatements, CancellationToken outerToken, CancellationToken execToken)
        {
            _timeoutMs = timeoutMs;
            _maxStatements = maxStatements;
            _outerToken = outerToken;
            _execToken = execToken;
            _deadlineTicks = Stopwatch.GetTimestamp() +
                             (long)(Math.Max(1, timeoutMs) * (double)Stopwatch.Frequency / 1000.0);
        }

        public long Statements => _statements;

        public int TimeoutMs => _timeoutMs;

        public bool TimedOut => !_outerToken.IsCancellationRequested && Stopwatch.GetTimestamp() >= _deadlineTicks;

        public void Begin()
        {
            _statements = 0;
        }

        public override void Reset()
        {
            // Jint calls Reset before and after each host entry; the wall-clock deadline and
            // statement count must never be reset by host re-entry.
        }

        public override void Check()
        {
            if (_outerToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("Script execution cancelled.", _outerToken);
            }

            if (_execToken.IsCancellationRequested || Stopwatch.GetTimestamp() >= _deadlineTicks)
            {
                throw new TimeoutException($"Execution timed out after {_timeoutMs} ms.");
            }

            _statements++;
            if (_statements > _maxStatements)
            {
                throw new StatementsCountOverflowException();
            }
        }
    }
}
