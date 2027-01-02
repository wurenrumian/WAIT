using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Platform;

namespace Wait.Cli.Tools.Builtin;

public sealed class ShellTool : ITool
{
    private const int TitleCommandLimit = 60;

    private readonly WaitConfig _config;
    private readonly IProcessRunner _processRunner;

    public ShellTool(WaitConfig config, IProcessRunner processRunner)
    {
        _config = config;
        _processRunner = processRunner;
    }

    public string Name => "shell";

    public string Description => "Run a shell command and return stdout, stderr, and the exit code.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"command":{"type":"string","description":"Shell command to run"},"workdir":{"type":"string","description":"Working directory for the command (absolute or relative to cwd)"},"timeout":{"type":"integer","minimum":1,"default":120000,"description":"Timeout in milliseconds (default 120000)"}},"required":["command"]}""";

    public string PermissionAction => ToolActions.Shell;

    public string PermissionResource(JsonElement arguments, string cwd) =>
        ToolArguments.TryReadString(arguments, "command");

    public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        var args = invocation.Arguments;
        if (!ToolArguments.IsObject(args))
        {
            return ToolArguments.Error("Arguments must be a JSON object.");
        }

        if (!ToolArguments.TryGetRequiredString(args, "command", out var command, out var error))
        {
            return ToolArguments.Error(error);
        }

        if (string.IsNullOrWhiteSpace(command))
        {
            return ToolArguments.Error("Argument 'command' must not be empty.");
        }

        if (!ToolArguments.TryGetOptionalString(args, "workdir", out var rawWorkdir, out error) ||
            !ToolArguments.TryGetOptionalIntAlias(args, "timeout", "timeout_ms", out var timeoutOpt, out error))
        {
            return ToolArguments.Error(error);
        }

        if (timeoutOpt is <= 0)
        {
            return ToolArguments.Error("Argument 'timeout' must be >= 1.");
        }

        var workingDirectory = invocation.Cwd;
        if (!string.IsNullOrWhiteSpace(rawWorkdir))
        {
            if (!ToolArguments.TryResolvePath(invocation.Cwd, rawWorkdir, out workingDirectory, out error))
            {
                return ToolArguments.Error(error);
            }

            if (!Directory.Exists(workingDirectory))
            {
                return ToolArguments.Error($"Working directory not found: {rawWorkdir}");
            }
        }

        ShellPlan shell;
        try
        {
            shell = BuiltinTools.ResolveShell(_config);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return ToolArguments.Error($"Failed to resolve shell: {ex.Message}");
        }

        var timeoutMs = timeoutOpt ?? (shell.TimeoutMs > 0 ? shell.TimeoutMs : 120000);
        ProcessRunResult result;
        try
        {
            var progress = invocation.Progress;
            if (progress is null)
            {
                result = await _processRunner.RunShellAsync(
                    shell,
                    command,
                    workingDirectory,
                    ct,
                    timeoutMs).ConfigureAwait(false);
            }
            else
            {
                var gate = new Lock();
                var lineCount = 0;
                long byteCount = 0;
                void OnLine(string line)
                {
                    int lines;
                    long bytes;
                    lock (gate)
                    {
                        lineCount++;
                        byteCount += Encoding.UTF8.GetByteCount(line) + 1;
                        lines = lineCount;
                        bytes = byteCount;
                    }

                    progress.Report(new ToolProgressUpdate(
                        "running",
                        lines,
                        bytes,
                        progress.WantPreview ? line : null));
                }

                progress.Report(new ToolProgressUpdate("running", 0, 0));
                result = await _processRunner.RunShellAsync(
                    shell,
                    command,
                    workingDirectory,
                    ct,
                    timeoutMs,
                    OnLine,
                    OnLine).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return ToolArguments.Error($"Shell execution failed: {ex.Message}");
        }

        var builder = new StringBuilder();
        builder.Append(result.Stdout);
        if (result.Stderr.Length > 0)
        {
            builder.Append("\n[stderr]\n").Append(result.Stderr);
        }

        if (result.TimedOut)
        {
            builder.Append("\n[timed out after ").Append(timeoutMs).Append("ms]");
        }
        else if (result.Cancelled)
        {
            builder.Append("\n[cancelled]");
        }

        if (result.ExitCode != 0)
        {
            builder.Append("\n[exit code: ").Append(result.ExitCode).Append(']');
        }

        var rawOutput = JsonSerializer.SerializeToElement(
            new ShellRawOutput(result.Stdout, result.Stderr, result.ExitCode),
            BuiltinJsonContext.Default.ShellRawOutput);

        var titleCommand = command.Length <= TitleCommandLimit ? command : command[..TitleCommandLimit];
        return new ToolResult(
            builder.ToString(),
            IsError: result.ExitCode != 0 || result.TimedOut || result.Cancelled,
            Title: $"shell: {titleCommand}",
            Kind: "execute",
            RawOutput: rawOutput);
    }
}
