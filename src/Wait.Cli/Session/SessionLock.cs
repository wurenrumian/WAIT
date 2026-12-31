using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Wait.Cli.Session;

/// <summary>Contents of a session lock file: &lt;root&gt;/.locks/&lt;sessionId&gt;.lock.</summary>
public sealed record SessionLockInfo(int Pid, DateTimeOffset StartedAt, string Host, string SessionId);

/// <summary>Read-only view of a session lock file's state.</summary>
public sealed record SessionLockStatus(
    bool Exists,
    bool Active,
    bool Stale,
    SessionLockInfo? Holder,
    string LockFilePath);

/// <summary>
/// Exclusive per-session lock file under &lt;root&gt;/.locks/&lt;sessionId&gt;.lock. A lock is held by
/// the process that created it; a lock is stale when its pid no longer exists or its heartbeat
/// timestamp is older than the stale timeout (default 60s). Stale locks are taken over.
/// </summary>
public sealed class SessionLock
{
    public static readonly TimeSpan DefaultStaleTimeout = TimeSpan.FromSeconds(60);

    private const string LockDirectoryName = ".locks";
    private const string LockExtension = ".lock";
    private const string IsoFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly object _gate = new();
    private readonly string _sessionId;
    private readonly string _lockPath;
    private readonly int _pid;
    private readonly string _host;
    private SessionLockInfo _info;
    private bool _released;

    private SessionLock(string sessionId, string lockPath, SessionLockInfo info)
    {
        _sessionId = sessionId;
        _lockPath = lockPath;
        _pid = info.Pid;
        _host = info.Host;
        _info = info;
    }

    public string SessionId => _sessionId;

    public string LockFilePath => _lockPath;

    public int Pid => _pid;

    public SessionLockInfo Info
    {
        get
        {
            lock (_gate)
            {
                return _info;
            }
        }
    }

    /// <summary>Lock file path for a session: &lt;root&gt;/.locks/&lt;sessionId&gt;.lock.</summary>
    public static string GetLockPath(string rootDir, string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return Path.Combine(Path.GetFullPath(rootDir), LockDirectoryName, sessionId + LockExtension);
    }

    public static bool TryAcquire(string sessionId, string rootDir, out SessionLock? lockHandle) =>
        TryAcquire(sessionId, rootDir, out lockHandle, DefaultStaleTimeout);

    /// <summary>
    /// Atomically creates the session lock. Returns false when another live, non-stale holder
    /// owns the lock. A dead-pid or expired (heartbeat older than staleTimeout) lock is taken over.
    /// </summary>
    public static bool TryAcquire(string sessionId, string rootDir, out SessionLock? lockHandle, TimeSpan staleTimeout)
    {
        lockHandle = null;
        if (string.IsNullOrWhiteSpace(rootDir) || !SessionStore.IsValidSessionId(sessionId))
        {
            return false;
        }

        string root;
        string lockPath;
        try
        {
            root = Path.GetFullPath(rootDir);
            lockPath = GetLockPath(root, sessionId);
            Directory.CreateDirectory(Path.Combine(root, LockDirectoryName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var startedAt = TruncateToMilliseconds(DateTimeOffset.UtcNow);
            var info = new SessionLockInfo(Environment.ProcessId, startedAt, Environment.MachineName, sessionId);
            try
            {
                var bytes = Utf8NoBom.GetBytes(Serialize(info));
                using (var stream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                lockHandle = new SessionLock(sessionId, lockPath, info);
                return true;
            }
            catch (IOException)
            {
                // Lock file exists (or was created concurrently); inspect the holder below.
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }

            var existing = ReadLockFile(lockPath);
            if (existing is not null && !IsStale(existing, DateTimeOffset.UtcNow, staleTimeout))
            {
                return false;
            }

            // Stale or corrupt lock: remove and retry the atomic create.
            try
            {
                File.Delete(lockPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Another contender may have removed it already.
            }
        }

        return false;
    }

    /// <summary>Reads the lock state for a session without modifying the lock file.</summary>
    public static SessionLockStatus Inspect(string rootDir, string sessionId, TimeSpan? staleTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(sessionId) || !SessionStore.IsValidSessionId(sessionId))
        {
            return new SessionLockStatus(false, false, false, null, string.Empty);
        }

        var lockPath = GetLockPath(rootDir, sessionId);
        if (!File.Exists(lockPath))
        {
            return new SessionLockStatus(false, false, false, null, lockPath);
        }

        var info = ReadLockFile(lockPath);
        if (info is null)
        {
            return new SessionLockStatus(true, false, true, null, lockPath);
        }

        var stale = IsStale(info, DateTimeOffset.UtcNow, staleTimeout ?? DefaultStaleTimeout);
        return new SessionLockStatus(true, !stale, stale, info, lockPath);
    }

    /// <summary>True when a live, non-stale lock file exists for the session.</summary>
    public static bool IsLocked(string rootDir, string sessionId, TimeSpan? staleTimeout = null) =>
        Inspect(rootDir, sessionId, staleTimeout).Active;

    /// <summary>Force-deletes a session lock file regardless of holder (used after removing a session).</summary>
    public static bool Remove(string rootDir, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(sessionId) || !SessionStore.IsValidSessionId(sessionId))
        {
            return false;
        }

        try
        {
            var path = GetLockPath(rootDir, sessionId);
            if (File.Exists(path))
            {
                File.Delete(path);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }

        return false;
    }

    /// <summary>
    /// Refreshes the heartbeat timestamp when this handle still owns the lock file. No-op after
    /// release or when another holder took over the lock.
    /// </summary>
    public void Refresh()
    {
        lock (_gate)
        {
            if (_released)
            {
                return;
            }

            try
            {
                var existing = ReadLockFile(_lockPath);
                if (existing is null || !IsOwnedByThisHandle(existing))
                {
                    return;
                }

                var next = new SessionLockInfo(_pid, TruncateToMilliseconds(DateTimeOffset.UtcNow), _host, _sessionId);
                File.WriteAllText(_lockPath, Serialize(next), Utf8NoBom);
                _info = next;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Releases the lock file, but only when it is still the lock this handle wrote.</summary>
    public void Release()
    {
        lock (_gate)
        {
            if (_released)
            {
                return;
            }

            _released = true;
            try
            {
                var existing = ReadLockFile(_lockPath);
                if (existing is null || !IsOwnedByThisHandle(existing))
                {
                    return;
                }

                File.Delete(_lockPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private bool IsOwnedByThisHandle(SessionLockInfo existing) =>
        existing.Pid == _pid
        && string.Equals(existing.SessionId, _sessionId, StringComparison.Ordinal)
        && existing.StartedAt == _info.StartedAt;

    private static bool IsStale(SessionLockInfo info, DateTimeOffset now, TimeSpan staleTimeout)
    {
        if (info.Pid <= 0 || !IsProcessAlive(info.Pid))
        {
            return true;
        }

        if (staleTimeout <= TimeSpan.Zero)
        {
            return false;
        }

        return now - info.StartedAt > staleTimeout;
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            // Access denied means the process exists but belongs to another security context.
            return true;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static SessionLockInfo? ReadLockFile(string lockPath)
    {
        string text;
        try
        {
            if (!File.Exists(lockPath))
            {
                return null;
            }

            text = File.ReadAllText(lockPath, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!root.TryGetProperty("pid", out var pidProp) || !pidProp.TryGetInt32(out var pid))
            {
                return null;
            }

            if (!root.TryGetProperty("startedAt", out var startedProp) || startedProp.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            if (!DateTimeOffset.TryParse(
                    startedProp.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var startedAt))
            {
                return null;
            }

            var host = root.TryGetProperty("host", out var hostProp) && hostProp.ValueKind == JsonValueKind.String
                ? hostProp.GetString() ?? string.Empty
                : string.Empty;
            var sessionId = root.TryGetProperty("sessionId", out var sessionProp) && sessionProp.ValueKind == JsonValueKind.String
                ? sessionProp.GetString() ?? string.Empty
                : string.Empty;
            return new SessionLockInfo(pid, TruncateToMilliseconds(startedAt), host, sessionId);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Serialize(SessionLockInfo info)
    {
        var buffer = new ArrayBufferWriter<byte>(192);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("pid", info.Pid);
            writer.WriteString("startedAt", info.StartedAt.ToUniversalTime().ToString(IsoFormat, CultureInfo.InvariantCulture));
            writer.WriteString("host", info.Host);
            writer.WriteString("sessionId", info.SessionId);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static DateTimeOffset TruncateToMilliseconds(DateTimeOffset value)
    {
        var ticks = value.UtcTicks - value.UtcTicks % TimeSpan.TicksPerMillisecond;
        return new DateTimeOffset(ticks, TimeSpan.Zero);
    }
}
