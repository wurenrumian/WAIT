using System.Text;
using Wait.Cli.Context;
using Wait.Cli.Providers;

namespace Wait.Cli.Session;

/// <summary>
/// Applies reduction entries to raw model messages at replay time without touching the raw log,
/// and validates the cross-provider tool pairing invariant.
/// </summary>
public static class ReductionReplayer
{
    public static IReadOnlyList<ChatMessage> Apply(
        IReadOnlyList<ChatMessage> rawMessages,
        IEnumerable<ReductionEntry> reductions)
    {
        ArgumentNullException.ThrowIfNull(rawMessages);
        ArgumentNullException.ThrowIfNull(reductions);

        Dictionary<string, List<ReductionEntry>>? byTarget = null;
        foreach (var reduction in reductions)
        {
            if (reduction.TargetEventIds is not { Count: > 0 })
            {
                continue;
            }

            byTarget ??= new Dictionary<string, List<ReductionEntry>>(StringComparer.Ordinal);
            foreach (var targetId in reduction.TargetEventIds)
            {
                if (string.IsNullOrEmpty(targetId))
                {
                    continue;
                }

                if (!byTarget.TryGetValue(targetId, out var list))
                {
                    list = [];
                    byTarget[targetId] = list;
                }

                if (list.Count == 0 || !ReferenceEquals(list[^1], reduction))
                {
                    list.Add(reduction);
                }
            }
        }

        if (byTarget is null)
        {
            return rawMessages;
        }

        var result = new List<ChatMessage>(rawMessages.Count);
        foreach (var message in rawMessages)
        {
            if (message is not null && byTarget.TryGetValue(message.Id, out var matched))
            {
                result.Add(ApplyToMessage(message, matched));
            }
            else
            {
                result.Add(message!);
            }
        }

        return result;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> on the first set of pairing violations.</summary>
    public static void ValidateInvariants(IReadOnlyList<ChatMessage> messages)
    {
        var violations = FindInvariantViolations(messages);
        if (violations.Count > 0)
        {
            throw new InvalidOperationException(
                "Tool pairing invariant violation: " + string.Join("; ", violations));
        }
    }

    /// <summary>Returns human-readable descriptions of pairing violations; empty means valid.</summary>
    public static IReadOnlyList<string> FindInvariantViolations(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var violations = new List<string>();

        var i = 0;
        while (i < messages.Count)
        {
            var message = messages[i];
            if (message is null)
            {
                violations.Add($"message at index {i} is null");
                i++;
                continue;
            }

            if (message.Role == ChatRole.Tool)
            {
                violations.Add(
                    $"orphan tool_result message '{message.Id}': not in a tool block following an assistant tool_use message");
                i++;
                continue;
            }

            List<string>? toolUses = null;
            var hasToolResultPart = false;
            if (message.Parts is not null)
            {
                foreach (var part in message.Parts)
                {
                    if (part is ToolUsePart toolUse)
                    {
                        (toolUses ??= []).Add(toolUse.CallId);
                    }
                    else if (part is ToolResultPart)
                    {
                        hasToolResultPart = true;
                    }
                }
            }

            var toolUseCount = toolUses?.Count ?? 0;
            if (message.Role != ChatRole.Assistant && toolUseCount > 0)
            {
                violations.Add($"message '{message.Id}' has tool_use part(s) but role is {message.Role}, expected Assistant");
            }

            if (hasToolResultPart)
            {
                violations.Add($"message '{message.Id}' has tool_result part(s) but role is {message.Role}, expected Tool");
            }

            if (toolUseCount == 0)
            {
                i++;
                continue;
            }

            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var callId in toolUses!)
            {
                if (string.IsNullOrEmpty(callId))
                {
                    violations.Add($"assistant message '{message.Id}' has a tool_use with an empty callId");
                    continue;
                }

                if (!expected.Add(callId))
                {
                    violations.Add($"duplicate tool_use callId '{callId}' in assistant message '{message.Id}'");
                }
            }

            var seenResults = new HashSet<string>(StringComparer.Ordinal);
            var j = i + 1;
            while (j < messages.Count && messages[j]?.Role == ChatRole.Tool)
            {
                var toolMessage = messages[j];
                List<ToolResultPart>? results = null;
                if (toolMessage.Parts is not null)
                {
                    foreach (var part in toolMessage.Parts)
                    {
                        if (part is ToolResultPart toolResult)
                        {
                            (results ??= []).Add(toolResult);
                        }
                    }
                }

                if (results is null)
                {
                    violations.Add($"tool message '{toolMessage.Id}' has no tool_result part");
                    j++;
                    continue;
                }

                foreach (var part in results)
                {
                    if (string.IsNullOrEmpty(part.CallId))
                    {
                        violations.Add($"tool message '{toolMessage.Id}' has a tool_result with an empty callId");
                        continue;
                    }

                    if (!seenResults.Add(part.CallId))
                    {
                        violations.Add($"duplicate tool_result for callId '{part.CallId}' in message '{toolMessage.Id}'");
                    }
                    else if (!expected.Contains(part.CallId))
                    {
                        violations.Add(
                            $"unexpected tool_result for callId '{part.CallId}' in message '{toolMessage.Id}': no matching tool_use in assistant message '{message.Id}'");
                    }
                }

                j++;
            }

            foreach (var callId in expected)
            {
                if (!seenResults.Contains(callId))
                {
                    violations.Add(
                        $"missing tool_result for tool_use callId '{callId}' from assistant message '{message.Id}'");
                }
            }

            i = j;
        }

        return violations;
    }

    private static ChatMessage ApplyToMessage(ChatMessage message, List<ReductionEntry> reductions)
    {
        // Per-attachment image drops are resolved against the original raw message's attachment
        // order, so duplicate blobs are distinct and later reductions never renumber attachments.
        List<ContentPart>? parts = ApplyIndexedImageDrops(message, reductions);
        var changed = parts is not null;
        var isTool = message.Role == ChatRole.Tool;

        foreach (var reduction in reductions)
        {
            if (reduction.DropPartKinds is { Count: > 0 } dropKinds)
            {
                parts ??= new List<ContentPart>(message.Parts);
                if (ContainsKind(dropKinds, "toolArguments"))
                {
                    for (var i = 0; i < parts.Count; i++)
                    {
                        if (parts[i] is ToolUsePart use)
                        {
                            var bytes = Encoding.UTF8.GetByteCount(use.ArgumentsJson ?? string.Empty);
                            if (bytes > ReductionPlanner.ToolArgsElideThresholdBytes)
                            {
                                parts[i] = new ToolUsePart(
                                    use.CallId,
                                    use.Name,
                                    ReductionPlanner.FormatOmittedToolArgs(bytes));
                                changed = true;
                            }
                        }
                    }
                }

                for (var i = parts.Count - 1; i >= 0; i--)
                {
                    if (MatchesDrop(parts[i], dropKinds))
                    {
                        parts.RemoveAt(i);
                        changed = true;
                    }
                    else if (parts[i] is ToolResultPart toolResult
                             && toolResult.Images is not null
                             && ContainsKind(dropKinds, "image"))
                    {
                        parts[i] = new ToolResultPart(toolResult.CallId, toolResult.Content, toolResult.IsError, Images: null);
                        changed = true;
                    }
                }
            }

            var replacement = reduction.ReplacementText
                ?? (reduction.ReplacementRef is not null
                    ? string.Concat("[Output stored at ", reduction.ReplacementRef, "]")
                    : null);
            if (replacement is null)
            {
                continue;
            }

            parts ??= new List<ContentPart>(message.Parts);
            if (isTool)
            {
                for (var i = 0; i < parts.Count; i++)
                {
                    if (parts[i] is ToolResultPart toolResult)
                    {
                        // ToolResultPart is never deleted: only its text changes and images are dropped.
                        if (!string.Equals(toolResult.Content, replacement, StringComparison.Ordinal)
                            || toolResult.Images is not null)
                        {
                            parts[i] = new ToolResultPart(toolResult.CallId, replacement, toolResult.IsError, Images: null);
                            changed = true;
                        }
                    }
                }
            }
            else
            {
                // User/Assistant/System: keep thinking (unless dropped), one replacement text, then
                // tool_use / images in their original order. ToolUsePart is never deleted.
                var rebuilt = new List<ContentPart>(parts.Count + 1);
                foreach (var part in parts)
                {
                    if (part is ThinkingPart)
                    {
                        rebuilt.Add(part);
                    }
                }

                rebuilt.Add(new TextPart(replacement));
                foreach (var part in parts)
                {
                    if (part is ThinkingPart or TextPart)
                    {
                        continue;
                    }

                    rebuilt.Add(part);
                }

                parts = rebuilt;
                changed = true;
            }
        }

        return changed ? new ChatMessage(message.Id, message.Role, parts!) : message;
    }

    private static bool MatchesDrop(ContentPart part, IReadOnlyList<string> dropKinds)
    {
        return part switch
        {
            ThinkingPart when ContainsKind(dropKinds, "thinking") => true,
            ImagePart when ContainsKind(dropKinds, "image") => true,
            TextPart when ContainsKind(dropKinds, "text") => true,
            _ => false,
        };
    }

    private static List<ContentPart>? ApplyIndexedImageDrops(ChatMessage message, List<ReductionEntry> reductions)
    {
        SortedSet<int>? dropIndexes = null;
        foreach (var reduction in reductions)
        {
            if (reduction.DropPartKinds is not { Count: > 0 } drops)
            {
                continue;
            }

            foreach (var drop in drops)
            {
                if (drop.StartsWith(ReductionPlanner.ImageDropIndexPrefix, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(
                        drop.AsSpan(ReductionPlanner.ImageDropIndexPrefix.Length),
                        System.Globalization.NumberStyles.None,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out var index))
                {
                    dropIndexes ??= [];
                    dropIndexes.Add(index);
                }
            }
        }

        if (dropIndexes is null || dropIndexes.Count == 0)
        {
            return null;
        }

        var parts = new List<ContentPart>(message.Parts.Count);
        var attachment = 0;
        var dropped = false;
        foreach (var part in message.Parts)
        {
            if (part is ImagePart)
            {
                if (dropIndexes.Contains(attachment))
                {
                    dropped = true;
                }
                else
                {
                    parts.Add(part);
                }

                attachment++;
            }
            else if (part is ToolResultPart { Images: { Count: > 0 } images } result)
            {
                List<ImagePart>? remaining = null;
                for (var i = 0; i < images.Count; i++)
                {
                    if (dropIndexes.Contains(attachment + i))
                    {
                        dropped = true;
                        if (remaining is null)
                        {
                            remaining = new List<ImagePart>(images.Count - 1);
                            for (var k = 0; k < i; k++)
                            {
                                remaining.Add(images[k]);
                            }
                        }
                    }
                    else
                    {
                        remaining?.Add(images[i]);
                    }
                }

                attachment += images.Count;
                if (remaining is null)
                {
                    parts.Add(part);
                }
                else if (remaining.Count == 0)
                {
                    parts.Add(new ToolResultPart(result.CallId, result.Content, result.IsError, Images: null));
                }
                else
                {
                    parts.Add(new ToolResultPart(result.CallId, result.Content, result.IsError, remaining));
                }
            }
            else
            {
                parts.Add(part);
            }
        }

        return dropped ? parts : null;
    }

    private static bool ContainsKind(IReadOnlyList<string> kinds, string kind)
    {
        foreach (var candidate in kinds)
        {
            if (string.Equals(candidate, kind, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (kind == "image" && string.Equals(candidate, "images", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

}
