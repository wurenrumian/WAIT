using System.Text;
using Wait.Cli.Context;

namespace Wait.Cli.Session;

public static partial class SessionAdmin
{
    // ---------------------------------------------------------------- search

    public static SessionSearchResult Search(string rootDir, string query, int? limit = null, string? cwdFilter = null)
    {
        var hits = new List<SessionSearchHit>();
        var warnings = new List<string>();
        var root = SafeFullPath(rootDir);
        if (root is null || string.IsNullOrEmpty(query) || !Directory.Exists(root))
        {
            return new SessionSearchResult(hits, warnings);
        }

        var max = limit is > 0 ? limit.Value : 20;
        var normalizedCwd = string.IsNullOrWhiteSpace(cwdFilter) ? null : NormalizePath(cwdFilter);
        foreach (var file in SessionStore.EnumerateSessionFiles(root))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (normalizedCwd is not null
                && SessionFileScan.TryReadHeader(file, out var headerCwd)
                && !PathEquals(headerCwd ?? string.Empty, normalizedCwd))
            {
                continue;
            }

            SessionStore store;
            try
            {
                store = SessionStore.OpenPath(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"{id}: unreadable session file ({ex.Message})");
                continue;
            }

            using (store)
            {
                if (store.LoadWarnings.Count > 0)
                {
                    foreach (var warning in store.LoadWarnings)
                    {
                        warnings.Add($"{id}: {warning}");
                    }
                }

                if (normalizedCwd is not null && !PathEquals(store.Header.Cwd, normalizedCwd))
                {
                    continue;
                }

                var matches = 0;
                string? snippet = null;
                if (!string.IsNullOrEmpty(store.Header.Title))
                {
                    var idx = store.Header.Title.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                    if (idx >= 0)
                    {
                        matches++;
                        snippet = MakeSnippet("title: " + store.Header.Title, Math.Min(idx + 7, ("title: " + store.Header.Title).Length));
                    }
                }

                foreach (var entry in store.Entries)
                {
                    if (entry.Type != SessionEventTypes.Message || entry.Content is null)
                    {
                        continue;
                    }

                    foreach (var part in entry.Content)
                    {
                        if (part.Type != "text" || string.IsNullOrEmpty(part.Text))
                        {
                            continue;
                        }

                        var idx = part.Text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                        if (idx < 0)
                        {
                            continue;
                        }

                        matches++;
                        snippet ??= MakeSnippet(part.Text, idx);
                    }
                }

                if (matches == 0)
                {
                    continue;
                }

                DateTimeOffset updated;
                try
                {
                    updated = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    updated = DateTimeOffset.FromUnixTimeMilliseconds(store.Header.Timestamp);
                }

                hits.Add(new SessionSearchHit(
                    store.SessionId,
                    store.Header.Title,
                    store.Header.Cwd,
                    updated,
                    snippet ?? string.Empty,
                    matches));
            }
        }

        hits.Sort(static (a, b) =>
        {
            var byUpdated = b.UpdatedAt.CompareTo(a.UpdatedAt);
            return byUpdated != 0 ? byUpdated : string.CompareOrdinal(a.Id, b.Id);
        });
        if (hits.Count > max)
        {
            hits.RemoveRange(max, hits.Count - max);
        }

        return new SessionSearchResult(hits, warnings);
    }

    private static string MakeSnippet(string text, int index)
    {
        const int window = 60;
        const int maxLength = 160;
        var start = Math.Max(0, index - window);
        var length = Math.Min(text.Length - start, Math.Min(maxLength, window * 2 + 24));
        var slice = SessionFormat.SafeSlice(text, start, length);
        var builder = new StringBuilder(slice.Length + 4);
        if (start > 0)
        {
            builder.Append('…');
        }

        var lastWasSpace = false;
        foreach (var ch in slice)
        {
            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace)
                {
                    builder.Append(' ');
                    lastWasSpace = true;
                }
            }
            else
            {
                builder.Append(ch);
                lastWasSpace = false;
            }
        }

        if (start + length < text.Length)
        {
            builder.Append('…');
        }

        return builder.ToString();
    }
}
