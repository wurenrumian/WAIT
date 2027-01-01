using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>One persisted ACP <c>allow_always</c> decision.</summary>
public sealed record AlwaysAllowEntry(string Action, string Tool);

/// <summary>On-disk shape of <c>&lt;project&gt;/.wait/always-allow.json</c>.</summary>
public sealed record AlwaysAllowFile(int Version, List<AlwaysAllowEntry> Entries);

/// <summary>
/// Project-scoped persistence for ACP <c>allow_always</c>: one
/// <c>.wait/always-allow.json</c> next to the project config, keyed like the session cache
/// (action + tool name). Loading tolerates missing/malformed files; saving merges with the
/// entries already on disk so two sessions writing concurrently cannot drop each other's grants.
/// IO failures never block tool approval.
/// </summary>
public sealed class AlwaysAllowStore
{
    public const int CurrentVersion = 1;

    public static readonly AlwaysAllowStore None = new(cwd: null, fileStore: null, trace: null);

    private readonly string? _path;
    private readonly IAtomicFileStore? _fileStore;
    private readonly TraceLogger? _trace;

    public AlwaysAllowStore(string? cwd, IAtomicFileStore? fileStore, TraceLogger? trace)
    {
        _path = string.IsNullOrWhiteSpace(cwd)
            ? null
            : Path.Combine(cwd, ".wait", "always-allow.json");
        _fileStore = fileStore;
        _trace = trace;
    }

    public string? FilePath => _path;

    public HashSet<string> Load()
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        if (_path is null)
        {
            return keys;
        }

        foreach (var entry in ReadEntries(_path))
        {
            keys.Add(PermissionCoordinator.CacheKey(entry.Action, entry.Tool));
        }

        return keys;
    }

    public void Save(string action, string tool)
    {
        if (_path is null || string.IsNullOrWhiteSpace(action) || string.IsNullOrWhiteSpace(tool))
        {
            return;
        }

        try
        {
            var entries = ReadEntries(_path);
            entries.RemoveAll(e =>
                e.Action.Equals(action, StringComparison.Ordinal) &&
                e.Tool.Equals(tool, StringComparison.Ordinal));
            entries.Add(new AlwaysAllowEntry(action, tool));
            entries.Sort(static (a, b) =>
            {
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _trace?.Log("permission", $"always-allow store write failed ({_path}): {ex.Message}");
        }
    }

    private List<AlwaysAllowEntry> ReadEntries(string path)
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
                    string.IsNullOrWhiteSpace(entry.Action) ||
                    string.IsNullOrWhiteSpace(entry.Tool))
                {
                    continue;
                }

                entries.Add(entry);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _trace?.Log("permission", $"always-allow store read failed ({path}): {ex.Message}");
        }

        return entries;
    }
}
