using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.CodeMode;

namespace Wait.Cli.Cli;

/// <summary>
/// Memory-regression benchmark scenarios for the NativeAOT <c>w8</c> runtime.
/// Run one scenario per process (<c>w8 bench &lt;scenario&gt; --json</c>) for accurate numbers.
/// Memory snapshots are taken after an aggressive compacting <see cref="GC.Collect(int, GCCollectionMode, bool, bool)"/>:
/// <c>workingSetMb</c>/<c>privateMb</c>/<c>managedHeapMb</c>/<c>gcCommittedMb</c> are post-GC values,
/// <c>peakWorkingSetMb</c> is the process lifetime peak sampled before that collection.
/// A scenario passes when <c>peakWorkingSetMb &lt;= budgetMb</c>.
/// </summary>
public static class BenchCommand
{
    private const int IdleBudgetMb = 40;
    private const int TextBudgetMb = 200;
    private const int ImagesBudgetMb = 120;
    private const int CodeModeBudgetMb = 30;

    private const long FullTextTargetTokens = 200_000;
    private const long QuickTextTargetTokens = 90_000;
    private const int FullTokensPerMessage = 2_000;
    private const int QuickTokensPerMessage = 1_000;
    private const int ToolOutputBytes = 80 * 1024;
    private const int ToolEveryTurns = 5; // 5 turns x 2 messages = every ~10 messages
    private const int ReplayEveryTurns = 10; // 10 turns x 2 messages = every ~20 messages

    private const int FullImageWidth = 3840;
    private const int FullImageHeight = 2160;
    private const int QuickImageWidth = 1600;
    private const int QuickImageHeight = 900;
    private const int ImageCount = 5;

    private const string TextBlock =
        "The session log is append-only: each tool output is persisted once, then reductions reference the original entry. " +
        "配置加载按 managed、overlay、project、user、omp 兼容层和默认值逐层深合并，权限规则按先匹配先生效处理。" +
        "Token 估算对 ASCII 文本按四字符一个 token，对非 ASCII 字符按一字一个 token，并附带少量消息开销。\n";

    private const string ToolOutputLine =
        "shell line 0123456789: cache hit 0123456789abcdefghijklmnopqrstuvwxyz ABCDEFGHIJKLMNOPQRSTUVWXYZ padding 0123456789\n";

    /// <summary>
    /// Runs the benchmark.
    /// args: ["all"|"idle"|"text"|"images"|"codemode"] [--json] [--quick].
    /// Returns 0 when every selected scenario passes, 1 when any scenario fails, 2 on bad usage.
    /// </summary>
    public static int Run(string[] args, TextWriter output) => Run(args, output, output);

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);

        var options = ParseArgs(args, output, error, out var usageExit);
        if (options is null)
        {
            return usageExit;
        }

        if (options.Scenarios.Count == 1)
        {
            var single = RunScenario(options.Scenarios[0], options.Quick);
            if (options.Json)
            {
                WriteJson(output, [single]);
            }
            else
            {
                WriteHuman(output, [single]);
            }

            return single.Pass ? 0 : 1;
        }

        // Multiple scenarios (e.g. `w8 bench all`): run each scenario in its own child process
        // so the process-lifetime peak working set of an earlier scenario cannot contaminate
        // the next scenario's budget check.
        return RunIsolated(output, options);
    }

    private static int RunIsolated(TextWriter output, BenchOptions options)
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath))
        {
            var fallback = new List<BenchReportDto>(options.Scenarios.Count);
            foreach (var scenario in options.Scenarios)
            {
                fallback.Add(RunScenario(scenario, options.Quick));
            }

            if (options.Json)
            {
                WriteJson(output, fallback);
            }
            else
            {
                WriteHuman(output, fallback);
            }

            return fallback.Any(static r => !r.Pass) ? 1 : 0;
        }

        var jsonItems = new List<string>(options.Scenarios.Count);
        var exitCode = 0;
        foreach (var scenario in options.Scenarios)
        {
            var psi = new ProcessStartInfo
            {
                FileName = processPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("bench");
            psi.ArgumentList.Add(scenario);
            if (options.Json)
            {
                psi.ArgumentList.Add("--json");
            }

            if (options.Quick)
            {
                psi.ArgumentList.Add("--quick");
            }

            var childStdout = string.Empty;
            var childStderr = string.Empty;
            int childExit;
            try
            {
                using var child = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start scenario process.");
                var stdoutTask = child.StandardOutput.ReadToEndAsync();
                var stderrTask = child.StandardError.ReadToEndAsync();
                child.WaitForExit();
                childStdout = stdoutTask.GetAwaiter().GetResult();
                childStderr = stderrTask.GetAwaiter().GetResult();
                childExit = child.ExitCode;
            }
            catch (Exception ex)
            {
                childExit = 1;
                childStderr = ex.Message;
            }

            if (childExit != 0)
            {
                exitCode = childExit == 2 ? 2 : (exitCode == 0 ? 1 : exitCode);
            }

            if (options.Json)
            {
                var raw = childStdout.Trim();
                if (childExit is 0 or 1 && IsJsonObject(raw))
                {
                    jsonItems.Add(raw);
                }
                else
                {
                    if (exitCode == 0)
                    {
                        exitCode = 1;
                    }

                    jsonItems.Add(SerializeResult(Failed(
                        scenario,
                        BudgetFor(scenario),
                        $"isolated scenario exited {childExit}: {Clip(childStderr.Trim())}")));
                }
            }
            else
            {
                if (childStdout.Length > 0)
                {
                    output.Write(childStdout);
                }

                if (childExit != 0 && childStdout.Trim().Length == 0)
                {
                    output.WriteLine($"scenario: {scenario}");
                    output.WriteLine("  status: failed");
                    output.WriteLine($"  reason: isolated scenario exited {childExit}: {Clip(childStderr.Trim())}");
                }
            }
        }

        if (options.Json)
        {
            output.Write('[');
            for (var i = 0; i < jsonItems.Count; i++)
            {
                if (i > 0)
                {
                    output.Write(',');
                }

                output.Write(jsonItems[i]);
            }

            output.WriteLine(']');
        }

        return exitCode;
    }

    private static int BudgetFor(string scenario) => scenario switch
    {
        "idle" => IdleBudgetMb,
        "text" => TextBudgetMb,
        "images" => ImagesBudgetMb,
        "codemode" => CodeModeBudgetMb,
        _ => 0,
    };

    private static bool IsJsonObject(string json)
    {
        if (json.Length == 0)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string SerializeResult(BenchReportDto result) =>
        JsonSerializer.Serialize(result, CliJsonContext.Compact.BenchReportDto);

    private static string Clip(string text)
    {
        if (text.Length == 0)
        {
            return "(no stderr)";
        }

        var singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= 200 ? singleLine : singleLine[..200];
    }

    private static BenchOptions? ParseArgs(string[] args, TextWriter output, TextWriter error, out int exitCode)
    {
        exitCode = 0;
        var scenarios = new List<string>();
        var json = false;
        var quick = false;
        var optionsEnded = false;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (!optionsEnded && CliOptionParser.IsTerminator(arg))
            {
                optionsEnded = true;
                continue;
            }

            if (!optionsEnded && CliOptionParser.IsHelp(arg))
            {
                PrintUsage(output);
                exitCode = 0;
                return null;
            }

            if (!optionsEnded && arg == "--json")
            {
                json = true;
                continue;
            }

            if (!optionsEnded && arg == "--quick")
            {
                quick = true;
                continue;
            }

            switch (arg)
            {
                case "all":
                    AddScenario(scenarios, "idle");
                    AddScenario(scenarios, "text");
                    AddScenario(scenarios, "images");
                    AddScenario(scenarios, "codemode");
                    break;
                case "idle":
                case "text":
                case "images":
                case "codemode":
                    AddScenario(scenarios, arg);
                    break;
                default:
                    error.WriteLine($"error: unknown argument '{arg}'");
                    PrintUsage(error);
                    exitCode = 2;
                    return null;
            }
        }

        if (scenarios.Count == 0)
        {
            error.WriteLine("error: missing scenario");
            PrintUsage(error);
            exitCode = 2;
            return null;
        }

        return new BenchOptions(scenarios, json, quick);
    }

    private static void AddScenario(List<string> scenarios, string scenario)
    {
        if (!scenarios.Contains(scenario, StringComparer.Ordinal))
        {
            scenarios.Add(scenario);
        }
    }

    private static void PrintUsage(TextWriter output)
    {
        output.WriteLine("usage: w8 bench <scenario> [--json] [--quick]");
        output.WriteLine("scenarios: all | idle | text | images | codemode");
        output.WriteLine("  --json   emit machine-readable JSON");
        output.WriteLine("  --quick  reduced workload for quick self-checks (not a formal baseline)");
    }

    private static BenchReportDto RunScenario(string scenario, bool quick)
    {
        return scenario switch
        {
            "idle" => RunIdle(),
            "text" => RunText(quick),
            "images" => RunImages(quick),
            "codemode" => RunCodeMode(),
            _ => Failed(scenario, 0, $"unknown scenario '{scenario}'"),
        };
    }

    private static BenchReportDto RunIdle()
    {
        return Guarded("idle", IdleBudgetMb, () =>
        {
            var stopwatch = Stopwatch.StartNew();
            var memory = ProcessMemorySnapshot.Capture();
            stopwatch.Stop();
            return new BenchOutcome(memory, stopwatch.ElapsedMilliseconds, BenchMetricsDto.Empty);
        });
    }

    private static BenchReportDto RunText(bool quick)
    {
        return Guarded("text", TextBudgetMb, () =>
        {
            var targetTokens = quick ? QuickTextTargetTokens : FullTextTargetTokens;
            var tokensPerMessage = quick ? QuickTokensPerMessage : FullTokensPerMessage;
            var maxTurns = (int)Math.Min(1_000_000, (targetTokens / tokensPerMessage * 6) + 64);

            var tempRoot = Path.Combine(Path.GetTempPath(), "w8-bench", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                var stopwatch = Stopwatch.StartNew();
                using var store = SessionStore.Create(tempRoot, tempRoot, sessionId: "bench-text");
                var overflow = new OverflowStore(store.LogsDirectory);
                var truncator = new ToolOutputTruncator(new ToolOutputConfig(), overflow);
                var config = new WaitConfig
                {
                    Images = new ImagesConfig(),
                    Compaction = new CompactionConfig(),
                    ToolOutput = new ToolOutputConfig(),
                    CodeMode = new CodeModeConfig(),
                };
                var planner = new ReductionPlanner(config, overflow);

                long addedTokens = 0;
                var turns = 0;
                while (addedTokens < targetTokens && turns < maxTurns)
                {
                    turns++;
                    var userText = BuildTextChunk((turns * 2) - 1, tokensPerMessage);
                    store.AppendUserMessage(userText);
                    addedTokens += TokenEstimator.Estimate(userText) + 4;

                    var assistantText = BuildTextChunk(turns * 2, tokensPerMessage / 2);
                    var withTool = turns % ToolEveryTurns == 0;
                    var callId = "call-" + turns.ToString(CultureInfo.InvariantCulture);
                    if (withTool)
                    {
                        store.AppendAssistantMessage(
                            assistantText,
                            toolCalls: [new SessionToolCall { CallId = callId, Name = "shell", ArgumentsJson = "{\"command\":\"git status --short\"}" }]);
                    }
                    else
                    {
                        store.AppendAssistantMessage(assistantText);
                    }

                    addedTokens += TokenEstimator.Estimate(assistantText) + 4;

                    if (withTool)
                    {
                        var rawOutput = BuildToolOutput(turns);
                        var truncated = truncator.Truncate(rawOutput);
                        store.AppendToolResult(callId, "shell", truncated.Text);
                        addedTokens += TokenEstimator.Estimate(truncated.Text) + 8;
                    }

                    if (turns % ReplayEveryTurns == 0)
                    {
                        var replayRaw = store.BuildRawMessages();
                        var replayReduced = ReductionReplayer.Apply(replayRaw, store.Reductions);
                        _ = TokenEstimator.EstimateMessages(replayReduced);
                    }
                }

                var rawMessages = store.BuildRawMessages();
                var planned = planner.PlanAuto(rawMessages, store.Reductions, contextWindow: 1_000_000, nearLimit: true);
                foreach (var reduction in planned)
                {
                    store.AppendReduction(reduction);
                }

                var reducedMessages = ReductionReplayer.Apply(rawMessages, store.Reductions);
                var estimatedTokens = TokenEstimator.EstimateMessages(reducedMessages);
                var rawEstimatedTokens = TokenEstimator.EstimateMessages(rawMessages);

                var metrics = new BenchMetricsDto
                {
                    Messages = rawMessages.Count,
                    EstimatedTokens = estimatedTokens,
                    RawEstimatedTokens = rawEstimatedTokens,
                    OverflowFiles = overflow.Count,
                    Reductions = store.Reductions.Count,
                    TargetTokens = targetTokens,
                };

                var memory = ProcessMemorySnapshot.Capture();
                stopwatch.Stop();
                GC.KeepAlive(store);
                GC.KeepAlive(overflow);
                GC.KeepAlive(reducedMessages);
                return new BenchOutcome(memory, stopwatch.ElapsedMilliseconds, metrics);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    private static BenchReportDto RunImages(bool quick)
    {
        return Guarded("images", ImagesBudgetMb, () =>
        {
            var width = quick ? QuickImageWidth : FullImageWidth;
            var height = quick ? QuickImageHeight : FullImageHeight;
            var tempRoot = Path.Combine(Path.GetTempPath(), "w8-bench", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRoot);
            try
            {
                var stopwatch = Stopwatch.StartNew();

                // Generate the 5 synthetic PNGs on disk first so generation memory is not retained as input.
                var pngPaths = new string[ImageCount];
                for (var i = 0; i < ImageCount; i++)
                {
                    var path = Path.Combine(tempRoot, "image-" + i.ToString(CultureInfo.InvariantCulture) + ".png");
                    BenchPng.WriteGradientPng(path, width, height, i);
                    pngPaths[i] = path;
                }

                var codec = PlatformServices.CreateImageCodec();
                var imageOptions = new ImagesConfig();
                var pipeline = new ImagePipeline(imageOptions, codec);

                // Only one original byte[] is alive at a time; the 5 compressed results stay in the list.
                var resizedParts = new List<ImagePart>(ImageCount);
                for (var i = 0; i < ImageCount; i++)
                {
                    var original = File.ReadAllBytes(pngPaths[i]);
                    var resized = codec.ResizeToFit(original, "image/png", imageOptions.MaxDimension, imageOptions.MaxBytes);
                    original = [];
                    resizedParts.Add(new ImagePart(resized.MimeType, resized.Data));
                }

                var prepared = pipeline.Prepare(resizedParts, out var warning);
                if (warning is not null || prepared is null || prepared.Count != ImageCount)
                {
                    throw new InvalidOperationException(
                        $"ImagePipeline.Prepare rejected benchmark images (warning: {warning ?? "(none)"}, count: {prepared?.Count ?? 0}).");
                }

                var imageMetrics = new List<BenchImageMetricDto>(ImageCount);
                long totalOutputBytes = 0;
                for (var i = 0; i < prepared.Count; i++)
                {
                    var image = prepared[i];
                    var (outWidth, outHeight) = codec.GetDimensions(image.Data, image.MimeType);
                    if (outWidth > imageOptions.MaxDimension
                        || outHeight > imageOptions.MaxDimension
                        || image.Data.Length > imageOptions.MaxBytes)
                    {
                        throw new InvalidOperationException(
                            $"Prepared image {i} exceeds limits: {outWidth}x{outHeight}, {image.Data.Length} bytes.");
                    }

                    imageMetrics.Add(new BenchImageMetricDto
                    {
                        Index = i,
                        Width = outWidth,
                        Height = outHeight,
                        Bytes = image.Data.Length,
                    });
                    totalOutputBytes += image.Data.Length;
                }

                var metrics = new BenchMetricsDto
                {
                    Images = imageMetrics,
                    TotalOutputBytes = totalOutputBytes,
                    SourceWidth = width,
                    SourceHeight = height,
                };

                var memory = ProcessMemorySnapshot.Capture();
                stopwatch.Stop();
                GC.KeepAlive(prepared);
                GC.KeepAlive(resizedParts);
                return new BenchOutcome(memory, stopwatch.ElapsedMilliseconds, metrics);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        });
    }

    private static BenchReportDto RunCodeMode()
    {
        // 30 MB budget is an increment over the idle working set (R-10).
        var baseline = ProcessMemorySnapshot.Capture().WorkingSetMb;
        try
        {
            const int serverCount = 6;
            const int toolsPerServer = 6;
            const int callsPerTool = 40;

            var bindings = new Dictionary<string, IReadOnlyList<CodeToolBinding>>(StringComparer.Ordinal);
            var totalCalls = 0;
            for (var s = 0; s < serverCount; s++)
            {
                var server = "srv" + s.ToString(CultureInfo.InvariantCulture);
                var list = new List<CodeToolBinding>(toolsPerServer);
                for (var t = 0; t < toolsPerServer; t++)
                {
                    var name = "tool" + t.ToString(CultureInfo.InvariantCulture);
                    var schema = BuildMockToolSchema(name);
                    list.Add(new CodeToolBinding(server, name, schema, (argsJson, ct) =>
                    {
                        Interlocked.Increment(ref totalCalls);
                        return Task.FromResult(new ToolResult($"echo:{argsJson}"));
                    }));
                }

                bindings[server] = list;
            }

            var engine = new JintCodeEngine();
            var config = new CodeModeConfig
            {
                Enabled = true,
                TimeoutMs = 10_000,
                MemoryLimitMb = 64,
                MaxOutputTokens = 4000,
            };
            var script = BuildCodeModeBenchScript(serverCount, toolsPerServer, callsPerTool);
            var limits = CodeExecutionLimits.FromConfig(config);

            var stopwatch = Stopwatch.StartNew();
            var result = engine.ExecuteAsync(script, bindings, limits, CancellationToken.None).GetAwaiter().GetResult();
            stopwatch.Stop();
            if (result.Error is not null || result.TimedOut)
            {
                throw new InvalidOperationException($"code-mode bench script failed: {result.Error ?? "timed out"}");
            }

            var memory = ProcessMemorySnapshot.Capture();
            var metrics = new BenchMetricsDto
            {
                Statements = result.StatementsExecuted,
                CodeCalls = totalCalls,
                BaselineWorkingSetMb = baseline,
            };
            return new BenchReportDto
            {
                Scenario = "codemode",
                Status = "ok",
                Reason = null,
                WorkingSetMb = Round2(memory.WorkingSetMb),
                PeakWorkingSetMb = Round2(memory.PeakWorkingSetMb),
                PrivateMb = Round2(memory.PrivateBytesMb),
                ManagedHeapMb = Round2(memory.ManagedHeapMb),
                GcCommittedMb = Round2(memory.GcCommittedMb),
                DurationMs = stopwatch.ElapsedMilliseconds,
                Metrics = metrics,
                BudgetMb = CodeModeBudgetMb,
                Pass = memory.WorkingSetMb - baseline <= CodeModeBudgetMb,
            };
        }
        catch (Exception ex)
        {
            return Failed("codemode", CodeModeBudgetMb, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static string BuildMockToolSchema(string name)
    {
        // ~6 parameters so the full tool catalog would be bulky in the prompt.
        return "{\"type\":\"object\",\"properties\":{"
            + "\"path\":{\"type\":\"string\",\"description\":\"Target path for " + name + "\"},"
            + "\"pattern\":{\"type\":\"string\",\"description\":\"Pattern filter for " + name + "\"},"
            + "\"limit\":{\"type\":\"integer\",\"description\":\"Maximum results\"},"
            + "\"offset\":{\"type\":\"integer\",\"description\":\"Pagination offset\"},"
            + "\"recursive\":{\"type\":\"boolean\",\"description\":\"Recurse into subdirectories\"},"
            + "\"format\":{\"type\":\"string\",\"enum\":[\"text\",\"json\"],\"description\":\"Output format\"}"
            + "},\"required\":[\"path\"]}";
    }

    private static string BuildCodeModeBenchScript(int serverCount, int toolsPerServer, int callsPerTool)
    {
        var sb = new StringBuilder();
        sb.Append("let total = 0;\n");
        sb.Append("for (let s = 0; s < ").Append(serverCount.ToString(CultureInfo.InvariantCulture)).Append("; s++) {\n");
        sb.Append("  const srv = mcp['srv' + s];\n");
        sb.Append("  for (let t = 0; t < ").Append(toolsPerServer.ToString(CultureInfo.InvariantCulture)).Append("; t++) {\n");
        sb.Append("    const fn = srv['tool' + t];\n");
        sb.Append("    for (let i = 0; i < ").Append(callsPerTool.ToString(CultureInfo.InvariantCulture)).Append("; i++) {\n");
        sb.Append("      const out = fn({ path: '/tmp/x' + i, pattern: 'a*', limit: 3, format: 'text' });\n");
        sb.Append("      total += out.length;\n");
        sb.Append("    }\n");
        sb.Append("  }\n");
        sb.Append("}\n");
        sb.Append("console.log('codemode-bench', total);\n");
        return sb.ToString();
    }

    private static BenchReportDto Guarded(string scenario, int budgetMb, Func<BenchOutcome> run)
    {
        try
        {
            var outcome = run();
            var memory = outcome.Memory;
            return new BenchReportDto
            {
                Scenario = scenario,
                Status = "ok",
                Reason = null,
                WorkingSetMb = Round2(memory.WorkingSetMb),
                PeakWorkingSetMb = Round2(memory.PeakWorkingSetMb),
                PrivateMb = Round2(memory.PrivateBytesMb),
                ManagedHeapMb = Round2(memory.ManagedHeapMb),
                GcCommittedMb = Round2(memory.GcCommittedMb),
                DurationMs = outcome.DurationMs,
                Metrics = outcome.Metrics,
                BudgetMb = budgetMb,
                Pass = memory.PeakWorkingSetMb <= budgetMb,
            };
        }
        catch (Exception ex)
        {
            return Failed(scenario, budgetMb, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private static BenchReportDto Failed(string scenario, int budgetMb, string reason)
    {
        return new BenchReportDto
        {
            Scenario = scenario,
            Status = "failed",
            Reason = reason,
            WorkingSetMb = 0,
            PeakWorkingSetMb = 0,
            PrivateMb = 0,
            ManagedHeapMb = 0,
            GcCommittedMb = 0,
            DurationMs = 0,
            Metrics = BenchMetricsDto.Empty,
            BudgetMb = budgetMb,
            Pass = false,
        };
    }

    private static string BuildTextChunk(int seed, int targetTokens)
    {
        var blockTokens = TokenEstimator.Estimate(TextBlock);
        if (blockTokens <= 0)
        {
            blockTokens = 1;
        }

        var repeats = (int)Math.Max(1, (targetTokens + blockTokens - 1) / blockTokens);
        var estimateChars = (TextBlock.Length * repeats) + 32;
        var builder = new StringBuilder(estimateChars);
        builder.Append("segment ").Append(seed.ToString(CultureInfo.InvariantCulture)).Append(": ");
        for (var i = 0; i < repeats; i++)
        {
            builder.Append(TextBlock);
        }

        return builder.ToString();
    }

    private static string BuildToolOutput(int seed)
    {
        var repeats = (ToolOutputBytes / ToolOutputLine.Length) + 2;
        var builder = new StringBuilder((ToolOutputLine.Length * repeats) + 32);
        builder.Append("shell output #").Append(seed.ToString(CultureInfo.InvariantCulture)).Append('\n');
        for (var i = 0; i < repeats; i++)
        {
            builder.Append(ToolOutputLine);
        }

        return builder.ToString();
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort cleanup.
        }
    }

    private static double Round2(double value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private static void WriteJson(TextWriter output, List<BenchReportDto> results)
    {
        if (results.Count == 1)
        {
            output.WriteLine(JsonSerializer.Serialize(results[0], CliJsonContext.Compact.BenchReportDto));
            return;
        }

        output.Write('[');
        for (var i = 0; i < results.Count; i++)
        {
            if (i > 0)
            {
                output.Write(',');
            }

            output.Write(JsonSerializer.Serialize(results[i], CliJsonContext.Compact.BenchReportDto));
        }

        output.WriteLine(']');
    }

    private static void WriteHuman(TextWriter output, IReadOnlyList<BenchReportDto> results)
    {
        foreach (var result in results)
        {
            output.WriteLine($"scenario: {result.Scenario}");
            output.WriteLine($"  status: {result.Status}");
            if (result.Reason is not null)
            {
                output.WriteLine($"  reason: {result.Reason}");
            }

            output.WriteLine($"  workingSetMb: {result.WorkingSetMb.ToString("F2", CultureInfo.InvariantCulture)}");
            output.WriteLine($"  peakWorkingSetMb: {result.PeakWorkingSetMb.ToString("F2", CultureInfo.InvariantCulture)}");
            output.WriteLine($"  privateMb: {result.PrivateMb.ToString("F2", CultureInfo.InvariantCulture)}");
            output.WriteLine($"  managedHeapMb: {result.ManagedHeapMb.ToString("F2", CultureInfo.InvariantCulture)}");
            output.WriteLine($"  gcCommittedMb: {result.GcCommittedMb.ToString("F2", CultureInfo.InvariantCulture)}");
            output.WriteLine($"  durationMs: {result.DurationMs}");
            output.WriteLine($"  budgetMb: {result.BudgetMb}");
            output.WriteLine($"  pass: {(result.Pass ? "true" : "false")}");
            WriteHumanMetrics(output, result.Metrics);
        }
    }

    private static void WriteHumanMetrics(TextWriter output, BenchMetricsDto metrics)
    {
        if (metrics.Messages is { } messages)
        {
            output.WriteLine(
                $"  metrics: messages={messages} estimatedTokens={metrics.EstimatedTokens} " +
                $"rawEstimatedTokens={metrics.RawEstimatedTokens} overflowFiles={metrics.OverflowFiles} " +
                $"reductions={metrics.Reductions} targetTokens={metrics.TargetTokens}");
        }

        if (metrics.Images is { } images)
        {
            output.WriteLine(
                $"  metrics: source={metrics.SourceWidth}x{metrics.SourceHeight} " +
                $"images={images.Count} totalOutputBytes={metrics.TotalOutputBytes}");
            foreach (var image in images)
            {
                output.WriteLine(
                    $"    image[{image.Index}]: {image.Width}x{image.Height} bytes={image.Bytes}");
            }
        }

        if (metrics.CodeCalls is { } codeCalls)
        {
            output.WriteLine(
                $"  metrics: codeCalls={codeCalls} statements={metrics.Statements} " +
                $"baselineWorkingSetMb={metrics.BaselineWorkingSetMb?.ToString("F2", CultureInfo.InvariantCulture) ?? "n/a"}");
        }
    }

    private sealed record BenchOptions(IReadOnlyList<string> Scenarios, bool Json, bool Quick);

    private sealed record BenchOutcome(ProcessMemorySnapshot Memory, long DurationMs, BenchMetricsDto Metrics);
}
