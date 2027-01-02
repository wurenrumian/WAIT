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
public sealed class SessionLock : IDisposable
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
    private readonly TimeSpan _staleTimeout;
    private SessionLockInfo _info;
    private bool _released;

    private SessionLock(string sessionId, string lockPath, SessionLockInfo info, TimeSpan staleTimeout)
    {
        _sessionId = sessionId;
        _lockPath = lockPath;
        _pid = info.Pid;
        _host = info.Host;
        _staleTimeout = staleTimeout;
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

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var startedAt = TruncateToMilliseconds(DateTimeOffset.UtcNow);
            var info = new SessionLockInfo(Environment.ProcessId, startedAt, Environment.MachineName, sessionId);
            try
            {
                var bytes = Utf8NoBom.GetBytes(Serialize(info));
                // Share Read so concurrent inspectors can read the complete payload instead of
                // hitting a sharing violation and mistaking a fresh lock for a corrupt one.
                using (var stream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(flushToDisk: true);
                }

                lockHandle = new SessionLock(sessionId, lockPath, info, staleTimeout);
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

            var readState = TryReadLockFile(lockPath, out var existing);
            if (readState == LockReadState.Valid && existing is not null && !IsStale(existing, DateTimeOffset.UtcNow, staleTimeout))
            {
                return false;
            }

            if (readState == LockReadState.Missing)
            {
                continue;
            }

            if (readState == LockReadState.TransientOrEmpty)
            {
                // Another process may have just created the file and not finished writing its bytes.
                // Never steal a brand-new empty/transient lock; back off briefly and re-inspect.
                if (IsFreshUnreadableLock(lockPath) && attempt < 7)
                {
                    Thread.Sleep(15);
                    continue;
                }

                if (IsFreshUnreadableLock(lockPath))
                {
                    return false;
                }
            }

            // Stale or corrupt lock: atomically move it aside to a unique tombstone instead of an
            // unchecked File.Delete (which could race and delete a contender's fresh lock).
            var lockDir = Path.GetDirectoryName(lockPath)!;
            var tombstone = Path.Combine(lockDir, $"{sessionId}.{Guid.NewGuid():N}.stale");
            try
            {
                File.Move(lockPath, tombstone, overwrite: false);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                continue;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            try
            {
                var moved = ReadLockFile(tombstone);
                if (moved is not null && !IsStale(moved, DateTimeOffset.UtcNow, staleTimeout))
                {
                    // We raced and moved a fresh lock created by another contender: try to put it
                    // back and back off without acquiring.
                    try
                    {
                        File.Move(tombstone, lockPath, overwrite: false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }

                    return false;
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(tombstone))
                    {
                        File.Delete(tombstone);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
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
        var readState = TryReadLockFile(lockPath, out var info);
        if (readState == LockReadState.Missing)
        {
            return new SessionLockStatus(false, false, false, null, lockPath);
        }

        if (readState == LockReadState.TransientOrEmpty)
        {
            if (!File.Exists(lockPath))
            {
                return new SessionLockStatus(false, false, false, null, lockPath);
            }

            // A freshly created lock file may still be flushing its JSON bytes; never classify
            // it as stale so concurrent prune/check cannot delete a live holder's lock.
            if (IsFreshUnreadableLock(lockPath))
            {
                return new SessionLockStatus(true, true, false, null, lockPath);
            }

            return new SessionLockStatus(true, false, true, null, lockPath);
        }

        if (readState == LockReadState.Corrupt || info is null)
        {
            if (!File.Exists(lockPath))
            {
                return new SessionLockStatus(false, false, false, null, lockPath);
            }

            return new SessionLockStatus(true, false, true, null, lockPath);
        }

        var stale = IsStale(info, DateTimeOffset.UtcNow, staleTimeout ?? DefaultStaleTimeout);
        return new SessionLockStatus(true, !stale, stale, info, lockPath);
    }

    /// <summary>True when a live, non-stale lock file exists for the session.</summary>
    public static bool IsLocked(string rootDir, string sessionId, TimeSpan? staleTimeout = null) =>
        Inspect(rootDir, sessionId, staleTimeout).Active;

    /// <summary>
    /// Removes a stale lock file atomically via tombstone verification so a concurrently acquired
    /// live lock is restored rather than deleted.
    /// </summary>
    public static bool RemoveStale(string rootDir, string sessionId, TimeSpan? staleTimeout = null)
    {
        if (string.IsNullOrWhiteSpace(rootDir) || string.IsNullOrWhiteSpace(sessionId) || !SessionStore.IsValidSessionId(sessionId))
        {
            return false;
        }

        var timeout = staleTimeout ?? DefaultStaleTimeout;
        var lockPath = GetLockPath(rootDir, sessionId);
        var status = Inspect(rootDir, sessionId, timeout);
        if (!status.Exists || !status.Stale)
        {
            return false;
        }

        var lockDir = Path.GetDirectoryName(lockPath);
        if (string.IsNullOrEmpty(lockDir))
        {
            return false;
        }

        var tombstone = Path.Combine(lockDir, $"{sessionId}.{Guid.NewGuid():N}.cleanup");
        try
        {
            File.Move(lockPath, tombstone, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        try
        {
            var readState = TryReadLockFile(tombstone, out var moved);
            var stillLive = readState == LockReadState.Valid && moved is not null && !IsStale(moved, DateTimeOffset.UtcNow, timeout)
                || (readState == LockReadState.TransientOrEmpty && IsFreshUnreadableLock(tombstone));
            if (stillLive)
            {
                try
                {
                    File.Move(tombstone, lockPath, overwrite: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                return false;
            }

            return true;
        }
        finally
        {
            try
            {
                if (File.Exists(tombstone))
                {
                    File.Delete(tombstone);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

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
    /// Refreshes the heartbeat timestamp when this handle still owns the lock file. Uses a
    /// move-to-tombstone ownership check and non-overwriting install so a delayed refresh cannot
    /// clobber a lock taken over by another process.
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

                var now = TruncateToMilliseconds(DateTimeOffset.UtcNow);
                var next = new SessionLockInfo(_pid, now, _host, _sessionId);
                var bytes = Utf8NoBom.GetBytes(Serialize(next));
                var dir = Path.GetDirectoryName(_lockPath)!;
                var tmp = Path.Combine(dir, $"{_sessionId}.{Guid.NewGuid():N}.tmp");
                var tombstone = Path.Combine(dir, $"{_sessionId}.{Guid.NewGuid():N}.refresh");
                var movedToTombstone = false;
                // When our own heartbeat is still well inside the stale timeout, no healthy
                // contender can legally steal the lock, so an atomic overwrite preserves unbroken
                // visibility for concurrent Inspect readers. Once past half the stale timeout
                // (e.g. after a process pause/sleep), use tombstone verification + non-overwriting
                // install so a delayed refresh can never clobber a new owner's lock.
                var canOverwriteAtomically = _staleTimeout <= TimeSpan.Zero ||
                                             now - _info.StartedAt < _staleTimeout / 2;
                try
                {
                    using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        stream.Write(bytes, 0, bytes.Length);
                        stream.Flush(flushToDisk: true);
                    }

                    if (canOverwriteAtomically)
                    {
                        var recheck = ReadLockFile(_lockPath);
                        if (recheck is null || !IsOwnedByThisHandle(recheck))
                        {
                            return;
                        }

                        File.Move(tmp, _lockPath, overwrite: true);
                        _info = next;
                        return;
                    }

                    File.Move(_lockPath, tombstone, overwrite: false);
                    movedToTombstone = true;

                    var moved = ReadLockFile(tombstone);
                    if (moved is null || !IsOwnedByThisHandle(moved))
                    {
                        // Another holder replaced the lock before we moved it: restore their lock and give up.
                        try
                        {
                            File.Move(tombstone, _lockPath, overwrite: false);
                            movedToTombstone = false;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                        }

                        return;
                    }

                    // Install our refreshed lock without overwriting any contender that may have
                    // acquired the lock while ours was stale.
                    File.Move(tmp, _lockPath, overwrite: false);
                    _info = next;
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tmp))
                        {
                            File.Delete(tmp);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }

                    if (movedToTombstone)
                    {
                        try
                        {
                            if (File.Exists(tombstone))
                            {
                                File.Delete(tombstone);
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    public void Dispose() => Release();

    /// <summary>
    /// Releases the lock file, but only when it is still the lock this handle wrote. Moves the
    /// lock aside to a tombstone before verifying ownership so a delayed release cannot delete a
    /// successor's lock.
    /// </summary>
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

                var dir = Path.GetDirectoryName(_lockPath)!;
                var tombstone = Path.Combine(dir, $"{_sessionId}.{Guid.NewGuid():N}.release");
                try
                {
                    File.Move(_lockPath, tombstone, overwrite: false);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return;
                }

                try
                {
                    var moved = ReadLockFile(tombstone);
                    if (moved is not null && !IsOwnedByThisHandle(moved))
                    {
                        try
                        {
                            File.Move(tombstone, _lockPath, overwrite: false);
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                        }

                        return;
                    }
                }
                finally
                {
                    try
                    {
                        if (File.Exists(tombstone))
                        {
                            File.Delete(tombstone);
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private bool IsOwnedByThisHandle(SessionLockInfo existing) =>
        existing.Pid == _pid
        && string.Equals(existing.Host, _host, StringComparison.OrdinalIgnoreCase)
        && string.Equals(existing.SessionId, _sessionId, StringComparison.Ordinal)
        && existing.StartedAt == _info.StartedAt;

    private static bool IsStale(SessionLockInfo info, DateTimeOffset now, TimeSpan staleTimeout)
    {
        if (info.Pid <= 0)
        {
            return true;
        }

        // Only check the local process table when the lock was created on this host; locks on a
        // shared filesystem created by another host rely solely on the heartbeat timeout.
        var isSameHost = string.IsNullOrWhiteSpace(info.Host)
                         || string.Equals(info.Host, Environment.MachineName, StringComparison.OrdinalIgnoreCase);
        if (isSameHost && !IsProcessAlive(info.Pid))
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

    private enum LockReadState
    {
        Missing,
        TransientOrEmpty,
        Corrupt,
        Valid,
    }

    private static bool IsFreshUnreadableLock(string lockPath)
    {
        try
        {
            if (!File.Exists(lockPath))
            {
                return false;
            }

            var age = DateTime.UtcNow - File.GetLastWriteTimeUtc(lockPath);
            return age < TimeSpan.FromSeconds(2);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static LockReadState TryReadLockFile(string lockPath, out SessionLockInfo? info)
    {
        info = null;
        string text;
        try
        {
            if (!File.Exists(lockPath))
            {
                return LockReadState.Missing;
            }

            using var stream = new FileStream(
                lockPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return LockReadState.Missing;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return LockReadState.TransientOrEmpty;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return LockReadState.TransientOrEmpty;
        }

        info = ParseLockText(text);
        return info is not null ? LockReadState.Valid : LockReadState.Corrupt;
    }

    private static SessionLockInfo? ReadLockFile(string lockPath)
    {
        return TryReadLockFile(lockPath, out var info) == LockReadState.Valid ? info : null;
    }

    private static SessionLockInfo? ParseLockText(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (!root.TryGetProperty("pid", out var pidEl) || pidEl.ValueKind != JsonValueKind.Number || !pidEl.TryGetInt32(out var pid))
            {
                return null;
            }

            if (!root.TryGetProperty("startedAt", out var startedEl) || startedEl.ValueKind != JsonValueKind.String ||
                !DateTimeOffset.TryParse(
                    startedEl.GetString(),
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                    out var startedAt))
            {
                return null;
            }

            var host = root.TryGetProperty("host", out var hostEl) && hostEl.ValueKind == JsonValueKind.String
                ? hostEl.GetString() ?? string.Empty
                : string.Empty;
            var sessionId = root.TryGetProperty("sessionId", out var sidEl) && sidEl.ValueKind == JsonValueKind.String
                ? sidEl.GetString() ?? string.Empty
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
