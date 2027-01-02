using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>One persisted ACP <c>allow_always</c> decision scoped to a workspace.</summary>
public sealed record AlwaysAllowEntry(string Workspace, string Action, string Tool);

/// <summary>On-disk shape of the user-side approvals store (<c>~/.config/wait/always-allow.json</c>).</summary>
public sealed record AlwaysAllowFile(int Version, List<AlwaysAllowEntry> Entries);

/// <summary>
/// User-scoped persistence for ACP <c>allow_always</c>. Grants live in the user's config directory
/// (never inside the project) and are keyed by normalized workspace + action + tool name. Loading
/// tolerates missing/malformed files; saving merges with entries already on disk so concurrent
/// sessions and other workspaces are preserved. IO failures never block tool approval.
/// </summary>
public sealed class AlwaysAllowStore
{
    public const int CurrentVersion = 2;

    public static readonly AlwaysAllowStore None = new(workspace: null, path: null, fileStore: null, trace: null);

    private static readonly StringComparer WorkspaceComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private static readonly object SaveGate = new();

    private readonly string? _path;
    private readonly string? _workspace;
    private readonly IAtomicFileStore? _fileStore;
    private readonly TraceLogger? _trace;

    public AlwaysAllowStore(string? workspace, string? path, IAtomicFileStore? fileStore, TraceLogger? trace)
    {
        _path = string.IsNullOrWhiteSpace(path) ? null : path;
        _workspace = NormalizeWorkspace(workspace);
        _fileStore = fileStore;
        _trace = trace;
    }

    public string? FilePath => _path;

    public string? Workspace => _workspace;

    /// <summary>Default user-side approvals file: <c>&lt;home&gt;/.config/wait/always-allow.json</c>.</summary>
    public static string ResolveDefaultPath(string? userHome = null)
    {
        var home = string.IsNullOrWhiteSpace(userHome)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : userHome;
        if (string.IsNullOrWhiteSpace(home))
        {
            home = Environment.GetEnvironmentVariable("HOME")
                ?? Environment.GetEnvironmentVariable("USERPROFILE")
                ?? ".";
        }

        return Path.Combine(home, ".config", "wait", "always-allow.json");
    }

    public HashSet<string> Load()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (_path is null || _workspace is null)
        {
            return keys;
        }

        foreach (var entry in ReadEntries(_path))
        {
            if (!WorkspaceComparer.Equals(entry.Workspace, _workspace))
            {
                continue;
            }

            keys.Add(PermissionCoordinator.CacheKey(entry.Action, entry.Tool));
        }

        return keys;
    }

    public void Save(string action, string tool)
    {
        if (_path is null || _workspace is null || string.IsNullOrWhiteSpace(action) || string.IsNullOrWhiteSpace(tool))
        {
            return;
        }

        try
        {
            lock (SaveGate)
            {
                var entries = ReadEntries(_path);
                entries.RemoveAll(e =>
                    WorkspaceComparer.Equals(e.Workspace, _workspace) &&
                    e.Action.Equals(action, StringComparison.Ordinal) &&
                    e.Tool.Equals(tool, StringComparison.Ordinal));
                entries.Add(new AlwaysAllowEntry(_workspace, action, tool));
                entries.Sort(static (a, b) =>
                {
                    var workspaceOrder = StringComparer.OrdinalIgnoreCase.Compare(a.Workspace, b.Workspace);
                    if (workspaceOrder != 0)
                    {
                        return workspaceOrder;
                    }

                    var actionOrder = StringComparer.Ordinal.Compare(a.Action, b.Action);
                    return actionOrder != 0 ? actionOrder : StringComparer.Ordinal.Compare(a.Tool, b.Tool);
                });

                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var json = JsonSerializer.Serialize(
                    new AlwaysAllowFile(CurrentVersion, entries),
                    WaitJsonContext.Default.AlwaysAllowFile);
                if (_fileStore is not null)
                {
                    _fileStore.WriteAllText(_path, json);
                }
                else
                {
                    File.WriteAllText(_path, json);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _trace?.Log("permission", $"always-allow store write failed ({_path}): {ex.Message}");
        }
    }

    private static string? NormalizeWorkspace(string? workspace)
    {
        if (string.IsNullOrWhiteSpace(workspace))
        {
            return null;
        }

        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(workspace));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return workspace.Trim();
        }
    }

    /// <summary>Lists persisted approval entries, optionally filtered to a single normalized workspace.</summary>
    public static IReadOnlyList<AlwaysAllowEntry> ListAll(string? path = null, string? workspaceFilter = null)
    {
        var effectivePath = string.IsNullOrWhiteSpace(path) ? ResolveDefaultPath() : path;
        var normalizedFilter = NormalizeWorkspace(workspaceFilter);
        lock (SaveGate)
        {
            var entries = ReadEntriesStatic(effectivePath, trace: null);
            if (normalizedFilter is null)
            {
                return entries;
            }

            return entries.Where(e => WorkspaceComparer.Equals(e.Workspace, normalizedFilter)).ToList();
        }
    }

    /// <summary>
    /// Removes persisted approval entries matching the provided filter (or all entries when
    /// <paramref name="all"/> is true) and returns <c>(Removed, Remaining)</c>.
    /// </summary>
    public static (int Removed, int Remaining) Revoke(
        string? path,
        string? workspace,
        string? action,
        string? tool,
        bool all,
        IAtomicFileStore? fileStore = null,
        TraceLogger? trace = null)
    {
        var effectivePath = string.IsNullOrWhiteSpace(path) ? ResolveDefaultPath() : path;
        var normalizedWorkspace = NormalizeWorkspace(workspace);

        lock (SaveGate)
        {
            var entries = ReadEntriesStatic(effectivePath, trace);
            var before = entries.Count;
            if (all)
            {
                entries.Clear();
            }
            else
            {
                entries.RemoveAll(e =>
                    (normalizedWorkspace is null || WorkspaceComparer.Equals(e.Workspace, normalizedWorkspace)) &&
                    (string.IsNullOrWhiteSpace(action) || e.Action.Equals(action.Trim(), StringComparison.OrdinalIgnoreCase)) &&
                    (string.IsNullOrWhiteSpace(tool) || e.Tool.Equals(tool.Trim(), StringComparison.OrdinalIgnoreCase)));
            }

            var removed = before - entries.Count;
            if (removed > 0)
            {
                var directory = Path.GetDirectoryName(effectivePath);
                if (!string.IsNullOrEmpty(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                var json = JsonSerializer.Serialize(
                    new AlwaysAllowFile(CurrentVersion, entries),
                    WaitJsonContext.Default.AlwaysAllowFile);
                if (fileStore is not null)
                {
                    fileStore.WriteAllText(effectivePath, json);
                }
                else
                {
                    File.WriteAllText(effectivePath, json);
                }
            }

            return (removed, entries.Count);
        }
    }

    private List<AlwaysAllowEntry> ReadEntries(string path) => ReadEntriesStatic(path, _trace);

    private static List<AlwaysAllowEntry> ReadEntriesStatic(string path, TraceLogger? trace)
    {
        var entries = new List<AlwaysAllowEntry>();
        try
        {
            if (!File.Exists(path))
            {
                return entries;
            }

            var json = File.ReadAllText(path);
            var file = JsonSerializer.Deserialize(json, WaitJsonContext.Default.AlwaysAllowFile);
            if (file?.Entries is null)
            {
                return entries;
            }

            foreach (var entry in file.Entries)
            {
                if (entry is null ||
                    string.IsNullOrWhiteSpace(entry.Workspace) ||
                    string.IsNullOrWhiteSpace(entry.Action) ||
                    string.IsNullOrWhiteSpace(entry.Tool))
                {
                    continue;
                }

                var workspace = NormalizeWorkspace(entry.Workspace);
                if (workspace is null)
                {
                    continue;
                }

                entries.Add(new AlwaysAllowEntry(workspace, entry.Action, entry.Tool));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            trace?.Log("permission", $"always-allow store read failed ({path}): {ex.Message}");
        }

        return entries;
    }
}
