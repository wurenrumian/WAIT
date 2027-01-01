using System.Text.Json;
using Wait.Cli.Context;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

public sealed partial class SessionStore : IDisposable
{
    /// <summary>
    /// Builds the raw model message list from the log, applying the latest compaction (summary +
    /// entries from firstKeptEntryId onward). Reduction entries are not applied here.
    /// </summary>
    public IReadOnlyList<ChatMessage> BuildRawMessages(string? systemPrompt = null)
    {
        ChatMessage[] raw;
        lock (_gate)
        {
            if (_rawMessagesCache is null || _rawMessagesCacheVersion != _version)
            {
                _rawMessagesCache = BuildRawMessagesCore();
                _rawMessagesCacheVersion = _version;
            }

            raw = _rawMessagesCache;
        }

        if (string.IsNullOrEmpty(systemPrompt))
        {
            return raw;
        }

        var messages = new List<ChatMessage>(raw.Length + 1)
        {
            new ChatMessage("system", ChatRole.System, [new TextPart(systemPrompt)]),
        };
        messages.AddRange(raw);
        return messages;
    }

    private ChatMessage[] BuildRawMessagesCore()
    {
        var messages = new List<ChatMessage>();
        SessionLogEntry? compaction = null;
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            if (_entries[i].Type == SessionEventTypes.Compaction && !string.IsNullOrEmpty(_entries[i].Id))
            {
                compaction = _entries[i];
                break;
            }
        }

        var firstKeptIndex = -1;
        HashSet<string>? targetIds = null;
        if (compaction is not null)
        {
            if (!string.IsNullOrEmpty(compaction.FirstKeptEntryId))
            {
                for (var i = 0; i < _entries.Count; i++)
                {
                    if (string.Equals(_entries[i].Id, compaction.FirstKeptEntryId, StringComparison.Ordinal))
                    {
                        firstKeptIndex = i;
                        break;
                    }
                }
            }

            if (firstKeptIndex < 0 && compaction.TargetEventIds is { Count: > 0 })
            {
                targetIds = new HashSet<string>(compaction.TargetEventIds, StringComparer.Ordinal);
            }
        }

        var applyCompaction = compaction is not null && (firstKeptIndex >= 0 || targetIds is not null);
        if (applyCompaction)
        {
            var summaryText = SummaryBuilder.ComposeCompactionMessageText(compaction!.Summary ?? "", compaction.Notes);
            messages.Add(new ChatMessage(
                compaction.Id,
                ChatRole.User,
                [new TextPart(summaryText)]));
        }

        for (var i = 0; i < _entries.Count; i++)
        {
            // Skip compacted entries before touching their content: image parts would otherwise be
            // read from disk and discarded on every rebuild.
            if (applyCompaction)
            {
                if (firstKeptIndex >= 0)
                {
                    if (i < firstKeptIndex)
                    {
                        continue;
                    }
                }
                else if (targetIds is not null && targetIds.Contains(_entries[i].Id))
                {
                    continue;
                }
            }

            var entry = _entries[i];
            var message = GetChatMessage(entry);
            if (message is null)
            {
                continue;
            }

            messages.Add(message);
        }

        return [.. messages];
    }

    private readonly Dictionary<SessionLogEntry, ChatMessage> _imageMessageCache = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Returns the model message for an entry, caching messages whose image blobs were loaded from
    /// disk so appends do not re-read the same blobs on every rebuild.
    /// </summary>
    private ChatMessage? GetChatMessage(SessionLogEntry entry)
    {
        if (entry.Type != SessionEventTypes.Message)
        {
            return null;
        }

        if (!HasImageContent(entry))
        {
            return ToChatMessage(entry);
        }

        if (_imageMessageCache.TryGetValue(entry, out var cached))
        {
            return cached;
        }

        var message = ToChatMessage(entry);
        if (message is not null)
        {
            _imageMessageCache[entry] = message;
        }

        return message;
    }

    private static bool HasImageContent(SessionLogEntry entry)
    {
        if (entry.Content is null)
        {
            return false;
        }

        foreach (var part in entry.Content)
        {
            if (part.Type == "image")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Drops entries summarized by the latest compaction from the in-memory list (the JSONL file keeps
    /// the full log). Called after compaction is appended and when an existing session is loaded by a runtime.
    /// </summary>
    public void TrimToLatestCompaction()
    {
        lock (_gate)
        {
            SessionLogEntry? compaction = null;
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].Type == SessionEventTypes.Compaction && !string.IsNullOrEmpty(_entries[i].Id))
                {
                    compaction = _entries[i];
                    break;
                }
            }

            if (compaction is null)
            {
                return;
            }

            if (!string.IsNullOrEmpty(compaction.FirstKeptEntryId))
            {
                var firstKeptIndex = -1;
                for (var i = 0; i < _entries.Count; i++)
                {
                    if (string.Equals(_entries[i].Id, compaction.FirstKeptEntryId, StringComparison.Ordinal))
                    {
                        firstKeptIndex = i;
                        break;
                    }
                }

                if (firstKeptIndex > 0)
                {
                    _entries.RemoveRange(0, firstKeptIndex);
                    _version++;
                    TrimStaleCachesLocked();
                }

                return;
            }

            if (compaction.TargetEventIds is { Count: > 0 })
            {
                var targets = new HashSet<string>(compaction.TargetEventIds, StringComparer.Ordinal);
                var removed = _entries.RemoveAll(entry =>
                    !ReferenceEquals(entry, compaction)
                    && entry.Id is not null
                    && targets.Contains(entry.Id));
                if (removed > 0)
                {
                    _version++;
                    TrimStaleCachesLocked();
                }
            }
        }
    }

    /// <summary>
    /// Drops reduction entries that only targeted now-trimmed messages and legacy inline image blobs
    /// that are no longer referenced by any remaining entry, bounding long-session memory.
    /// </summary>
    private void TrimStaleCachesLocked()
    {
        _imageMessageCache.Clear();

        if (_reductions.Count > 0)
        {
            HashSet<string>? remainingIds = null;
            for (var i = _reductions.Count - 1; i >= 0; i--)
            {
                var targets = _reductions[i].TargetEventIds;
                if (targets is not { Count: > 0 })
                {
                    continue;
                }

                remainingIds ??= CollectRemainingEntryIdsLocked();
                var live = false;
                foreach (var target in targets)
                {
                    if (!string.IsNullOrEmpty(target) && remainingIds.Contains(target))
                    {
                        live = true;
                        break;
                    }
                }

                if (!live)
                {
                    _reductions.RemoveAt(i);
                }
            }
        }

        if (_legacyBlobs is { Count: > 0 })
        {
            HashSet<string>? used = null;
            foreach (var entry in _entries)
            {
                if (entry.Content is null)
                {
                    continue;
                }

                foreach (var part in entry.Content)
                {
                    if (part.Type == "image" && !string.IsNullOrEmpty(part.Blob))
                    {
                        used ??= new HashSet<string>(StringComparer.Ordinal);
                        used.Add(part.Blob);
                    }
                }
            }

            if (used is null)
            {
                _legacyBlobs.Clear();
            }
            else
            {
                List<string>? stale = null;
                foreach (var key in _legacyBlobs.Keys)
                {
                    if (!used.Contains(key))
                    {
                        stale ??= [];
                        stale.Add(key);
                    }
                }

                if (stale is not null)
                {
                    foreach (var key in stale)
                    {
                        _legacyBlobs.Remove(key);
                    }
                }
            }
        }
    }

    private HashSet<string> CollectRemainingEntryIdsLocked()
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in _entries)
        {
            if (!string.IsNullOrEmpty(entry.Id))
            {
                ids.Add(entry.Id);
            }
        }

        return ids;
    }

    private ChatMessage? ToChatMessage(SessionLogEntry entry)
    {
        if (entry.Type != SessionEventTypes.Message)
        {
            return null;
        }

        if (string.Equals(entry.Role, "user", StringComparison.OrdinalIgnoreCase))
        {
            var parts = ConvertParts(entry.Content);
            if (parts.Count == 0)
            {
                parts.Add(new TextPart(""));
            }

            return new ChatMessage(entry.Id, ChatRole.User, parts);
        }

        if (string.Equals(entry.Role, "assistant", StringComparison.OrdinalIgnoreCase))
        {
            return new ChatMessage(entry.Id, ChatRole.Assistant, ConvertParts(entry.Content));
        }

        if (string.Equals(entry.Role, "toolResult", StringComparison.OrdinalIgnoreCase))
        {
            string? singleText = null;
            List<string>? texts = null;
            List<ImagePart>? images = null;
            if (entry.Content is not null)
            {
                foreach (var part in entry.Content)
                {
                    if (part.Type == "text")
                    {
                        var text = part.Text ?? "";
                        if (singleText is null && texts is null)
                        {
                            singleText = text;
                        }
                        else
                        {
                            texts ??= singleText is null ? [] : [singleText];
                            singleText = null;
                            texts.Add(text);
                        }
                    }
                    else if (part.Type == "image")
                    {
                        var image = ResolveImage(part);
                        if (image is not null)
                        {
                            images ??= [];
                            images.Add(image);
                        }
                    }
                }
            }

            var content = texts is not null ? string.Join("\n", texts) : singleText ?? string.Empty;
            var resultPart = new ToolResultPart(
                entry.ToolCallId ?? "",
                content,
                entry.IsError ?? false,
                images);
            return new ChatMessage(entry.Id, ChatRole.Tool, [resultPart]);
        }

        return null;
    }

    private List<ContentPart> ConvertParts(List<SessionPart>? content)
    {
        var parts = new List<ContentPart>();
        if (content is null)
        {
            return parts;
        }

        foreach (var part in content)
        {
            switch (part.Type)
            {
                case "text":
                    parts.Add(new TextPart(part.Text ?? ""));
                    break;
                case "thinking":
                    parts.Add(new ThinkingPart(part.Thinking ?? "", part.Signature, part.Encrypted));
                    break;
                case "toolCall":
                    parts.Add(new ToolUsePart(
                        part.Id ?? "",
                        part.Name ?? "",
                        ArgumentsJson(part.Arguments)));
                    break;
                case "image":
                    var image = ResolveImage(part);
                    if (image is not null)
                    {
                        parts.Add(image);
                    }

                    break;
            }
        }

        return parts;
    }

    private ImagePart? ResolveImage(SessionPart part)
    {
        if (string.IsNullOrEmpty(part.Blob))
        {
            return null;
        }

        byte[]? data = null;
        if (_legacyBlobs is not null && _legacyBlobs.TryGetValue(part.Blob, out var legacy))
        {
            data = legacy;
        }

        data ??= Blobs.Read(part.Blob);
        if (data is null)
        {
            return null;
        }

        var mime = string.IsNullOrEmpty(part.MimeType) ? "image/png" : part.MimeType;
        return new ImagePart(mime, data, part.Blob);
    }

    private static string ArgumentsJson(JsonElement? arguments)
    {
        if (arguments is not { } element)
        {
            return "{}";
        }

        return element.ValueKind switch
        {
            JsonValueKind.Undefined or JsonValueKind.Null => "{}",
            JsonValueKind.String => string.IsNullOrEmpty(element.GetString()) ? "{}" : element.GetString()!,
            _ => element.GetRawText(),
        };
    }

    private static JsonElement ParseArguments(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson))
        {
            return EmptyArguments;
        }

        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return doc.RootElement.Clone();
            }
        }
        catch (JsonException)
        {
        }

        return EmptyArguments;
    }

    private void AppendImageParts(List<SessionPart> parts, IReadOnlyList<ImagePart>? images)
    {
        if (images is null || images.Count == 0)
        {
            return;
        }

        foreach (var image in images)
        {
            var data = image.Data;
            if (data is null || data.Length == 0)
            {
                continue;
            }

            var key = Blobs.Write(data);
            if (key is null)
            {
                continue;
            }

            parts.Add(new SessionPart
            {
                Type = "image",
                MimeType = string.IsNullOrEmpty(image.MimeType) ? "image/png" : image.MimeType,
                Blob = key,
                Bytes = data.Length,
            });
        }
    }

    private void AppendImageParts(List<SessionPart> parts, IReadOnlyList<SessionImage>? images)
    {
        if (images is null || images.Count == 0)
        {
            return;
        }

        foreach (var image in images)
        {
            if (string.IsNullOrEmpty(image.DataBase64))
            {
                continue;
            }

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(image.DataBase64);
            }
            catch (FormatException)
            {
                continue;
            }

            var key = Blobs.Write(bytes);
            if (key is null)
            {
                continue;
            }

            parts.Add(new SessionPart
            {
                Type = "image",
                MimeType = string.IsNullOrEmpty(image.MimeType) ? "image/png" : image.MimeType,
                Blob = key,
                Bytes = bytes.Length,
            });
        }
    }

    private string? FindFirstKeptEntryId(IReadOnlyList<string> targetEventIds)
    {
        var targets = new HashSet<string>(targetEventIds, StringComparer.Ordinal);
        foreach (var candidate in _entries)
        {
            if (candidate.Type == SessionEventTypes.Message && !targets.Contains(candidate.Id))
            {
                return candidate.Id;
            }
        }

        return null;
    }

    private static string? FindFirstKeptEntryId(IReadOnlyList<SessionLogEntry> entries, IReadOnlyList<string> targetEventIds)
    {
        var targets = new HashSet<string>(targetEventIds, StringComparer.Ordinal);
        foreach (var candidate in entries)
        {
            if (candidate.Type == SessionEventTypes.Message && !targets.Contains(candidate.Id))
            {
                return candidate.Id;
            }
        }

        return null;
    }
}
