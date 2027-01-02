using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Tools;

namespace Wait.Cli.Session;

/// <summary>
/// Read-only workspace guard around one builtin tool (read/glob/grep) for subagents. It rejects
/// virtual URIs, paths outside the workspace (after link resolution), sensitive directories, and
/// unsafe search patterns before evaluation/execution; per-call permissions take the stricter of
/// the parent and role verdicts and turn Ask into <c>approval_required</c> (never a prompt).
/// </summary>
internal sealed class SubagentSandboxTool
{
    private readonly ITool _inner;

    public SubagentSandboxTool(ITool inner)
    {
        _inner = inner;
        Name = inner.Name;
        Action = inner.PermissionAction;
    }

    public string Name { get; }
    public string Action { get; }
    public string Description => _inner.Description;
    public string ParametersJsonSchema => _inner.ParametersJsonSchema;

    public async Task<ToolResult> InvokeAsync(
        JsonElement arguments,
        string cwd,
        IReadOnlyList<string> sensitiveDirectories,
        PermissionEngine parentPermissions,
        PermissionEngine childPermissions,
        string callId,
        CancellationToken ct)
    {
        if (!TryValidate(
                arguments,
                cwd,
                sensitiveDirectories,
                parentPermissions,
                out var resource,
                out var canonicalTarget,
                out var rawTarget,
                out var error))
        {
            return new ToolResult(error, IsError: true);
        }

        PermissionEffect effect;
        if (Name == "read")
        {
            effect = Strictest(
                parentPermissions.EvaluatePath(Action, resource, cwd, canonicalTarget),
                childPermissions.EvaluatePath(Action, resource, cwd, canonicalTarget));
        }
        else
        {
            effect = Strictest(
                parentPermissions.Evaluate(Action, resource),
                childPermissions.Evaluate(Action, resource));
        }

        if (effect == PermissionEffect.Deny)
        {
            return new ToolResult($"denied: {Action} {resource}", IsError: true);
        }

        if (effect == PermissionEffect.Ask)
        {
            // Subagents never wait for the parent model or host; the blocker is reported instead.
            return new ToolResult(
                $"approval_required: {Action} {resource} requires approval, which read-only subagents cannot request.",
                IsError: true);
        }

        Func<string, bool, bool>? searchFilter = null;
        if (Name is "grep" or "glob")
        {
            // Explicit single-file grep must pass the same read permission checks as read.
            if (!string.IsNullOrWhiteSpace(canonicalTarget) && File.Exists(canonicalTarget))
            {
                var readResource = rawTarget ?? canonicalTarget;
                var readEffect = Strictest(
                    parentPermissions.EvaluatePath(ToolActions.Read, readResource, cwd, canonicalTarget),
                    childPermissions.EvaluatePath(ToolActions.Read, readResource, cwd, canonicalTarget));
                if (readEffect == PermissionEffect.Deny)
                {
                    return new ToolResult($"denied: read {readResource}", IsError: true);
                }

                if (readEffect == PermissionEffect.Ask)
                {
                    return new ToolResult(
                        $"approval_required: read {readResource} requires approval, which read-only subagents cannot request.",
                        IsError: true);
                }
            }

            var resolvedCwd = PermissionEngine.ResolveLinks(Path.GetFullPath(cwd));
            searchFilter = (fullPath, isDirectory) =>
            {
                var canonical = PermissionEngine.ResolveLinks(fullPath);
                if (!IsInsideWorkspace(canonical, cwd) ||
                    IsSensitiveDirectory(canonical, sensitiveDirectories, out _))
                {
                    return false;
                }

                if (isDirectory)
                {
                    return true;
                }

                string rel;
                try
                {
                    rel = Path.GetRelativePath(resolvedCwd, canonical).Replace('\\', '/');
                }
                catch
                {
                    return false;
                }

                var fileEffect = Strictest(
                    parentPermissions.EvaluatePath(ToolActions.Read, rel, cwd, canonical),
                    childPermissions.EvaluatePath(ToolActions.Read, rel, cwd, canonical));
                return fileEffect == PermissionEffect.Allow;
            };
        }

        return await _inner.ExecuteAsync(
            new ToolInvocation
            {
                CallId = callId,
                Arguments = arguments,
                SessionId = "subagent",
                Cwd = cwd,
                LogsDirectory = string.Empty,
                SearchPathFilter = searchFilter,
            },
            ct).ConfigureAwait(false);
    }

    private bool TryValidate(
        JsonElement arguments,
        string cwd,
        IReadOnlyList<string> sensitiveDirectories,
        PermissionEngine parentPermissions,
        out string resource,
        out string? canonicalTarget,
        out string? rawTarget,
        out string error)
    {
        resource = string.Empty;
        canonicalTarget = null;
        rawTarget = null;
        error = string.Empty;
        if (arguments.ValueKind != JsonValueKind.Object)
        {
            error = "Arguments must be a JSON object.";
            return false;
        }

        switch (Name)
        {
            case "read":
                return TryValidateRead(arguments, cwd, sensitiveDirectories, parentPermissions, out resource, out canonicalTarget, out error);
            case "glob":
            case "grep":
                return TryValidateSearch(arguments, cwd, sensitiveDirectories, parentPermissions, out resource, out canonicalTarget, out rawTarget, out error);
            default:
                error = $"denied: tool '{Name}' is not available to subagents.";
                return false;
        }
    }

    private static bool TryValidateRead(
        JsonElement arguments,
        string cwd,
        IReadOnlyList<string> sensitiveDirectories,
        PermissionEngine engine,
        out string resource,
        out string? canonicalTarget,
        out string error)
    {
        canonicalTarget = null;
        var rawPath = ToolCallInfo.GetString(arguments, "path");
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            resource = string.Empty;
            error = "Argument 'path' must not be empty.";
            return false;
        }

        if (!TryCanonicalizeWorkspacePath(rawPath, cwd, sensitiveDirectories, engine, out var canonical, out error))
        {
            resource = string.Empty;
            return false;
        }

        resource = rawPath;
        canonicalTarget = canonical;
        return true;
    }

    private static bool TryValidateSearch(
        JsonElement arguments,
        string cwd,
        IReadOnlyList<string> sensitiveDirectories,
        PermissionEngine engine,
        out string resource,
        out string? canonicalTarget,
        out string? rawTarget,
        out string error)
    {
        resource = string.Empty;
        canonicalTarget = null;
        rawTarget = null;
        var pattern = ToolCallInfo.GetString(arguments, "pattern");
        if (pattern is not null && IsUnsafeSearchPattern(pattern))
        {
            error = "denied: search pattern must stay relative to the workspace.";
            return false;
        }

        if (ToolCallInfo.GetString(arguments, "include") is { Length: > 0 } include && IsUnsafeSearchPattern(include))
        {
            error = "denied: include filter must stay relative to the workspace.";
            return false;
        }

        var rawPath = ToolCallInfo.GetString(arguments, "path");
        if (!string.IsNullOrWhiteSpace(rawPath))
        {
            if (!TryCanonicalizeWorkspacePath(rawPath, cwd, sensitiveDirectories, engine, out var canonical, out error))
            {
                return false;
            }

            canonicalTarget = canonical;
            rawTarget = rawPath;
        }
        else if (IsSensitiveDirectory(cwd, sensitiveDirectories, out error))
        {
            return false;
        }

        resource = pattern ?? string.Empty;
        return true;
    }

    internal static bool TryCanonicalizeWorkspacePath(
        string rawPath,
        string cwd,
        IReadOnlyList<string> sensitiveDirectories,
        PermissionEngine engine,
        out string canonical,
        out string error)
    {
        canonical = string.Empty;
        error = string.Empty;
        if (HasUriScheme(rawPath))
        {
            error = $"denied: virtual URI '{rawPath}' is not available to subagents.";
            return false;
        }

        _ = engine.CheckExternalDirectory(rawPath, cwd, worktreeRoot: null, out canonical);
        if (!IsInsideWorkspace(canonical, cwd))
        {
            error = $"denied: path '{rawPath}' is outside the workspace.";
            return false;
        }

        if (IsSensitiveDirectory(canonical, sensitiveDirectories, out error))
        {
            return false;
        }

        return true;
    }

    internal static bool IsInsideWorkspace(string canonicalPath, string cwd)
    {
        try
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var root = Path.TrimEndingDirectorySeparator(PermissionEngine.ResolveLinks(Path.GetFullPath(cwd)));
            var full = Path.TrimEndingDirectorySeparator(PermissionEngine.ResolveLinks(Path.GetFullPath(canonicalPath)));
            if (string.Equals(full, root, comparison))
            {
                return true;
            }

            var prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            return full.StartsWith(prefix, comparison);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool IsSensitiveDirectory(string canonicalPath, IReadOnlyList<string> sensitiveDirectories, out string error)
    {
        error = string.Empty;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalized = TrimSeparators(canonicalPath);
        foreach (var dir in sensitiveDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }

            string full;
            try
            {
                full = PermissionEngine.ResolveLinks(Path.GetFullPath(dir));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }

            var normalizedDir = TrimSeparators(full);
            if (normalized.Equals(normalizedDir, comparison) ||
                normalized.StartsWith(normalizedDir + Path.DirectorySeparatorChar, comparison))
            {
                error = "denied: sensitive directory is not readable by subagents.";
                return true;
            }
        }

        return false;
    }

    private static string TrimSeparators(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static bool HasUriScheme(string value) =>
        value.Contains("://", StringComparison.Ordinal);

    private static bool IsUnsafeSearchPattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return false;
        }

        if (HasUriScheme(pattern) || Path.IsPathRooted(pattern))
        {
            return true;
        }

        foreach (var segment in pattern.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                return true;
            }
        }

        return false;
    }

    private static PermissionEffect Strictest(PermissionEffect left, PermissionEffect right)
    {
        if (left == PermissionEffect.Deny || right == PermissionEffect.Deny)
        {
            return PermissionEffect.Deny;
        }

        return left == PermissionEffect.Ask || right == PermissionEffect.Ask
            ? PermissionEffect.Ask
            : PermissionEffect.Allow;
    }
}
