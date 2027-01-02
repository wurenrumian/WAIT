using System.Text;
using Wait.Cli.Protocol;
using Wait.Cli.Providers;
using Wait.Cli.Tools;
using Wait.Cli.Transport;

namespace Wait.Cli.Session;

/// <summary>Only the ACP host materializes image blocks, diffs and protocol coordinates.</summary>
internal static class AcpToolDisplay
{
    private const int MaxAcpDiffBytes = 8 * 1024 * 1024;

    // Hosts cap inline image content blocks (Orca: 10 MiB decoded per image, 16 MiB NDJSON frame),
    // so oversized images stay in the model context and session store but are not echoed over ACP.
    private const int MaxAcpImageBase64Chars = 8 * 1024 * 1024;

    internal static AcpToolCallUpdate Update(ToolUpdate update, TraceLogger trace) =>
        new(update.EventType, update.ToolCallId, update.Title ?? update.Started?.Title, update.Started?.Kind, update.Status,
            RawInput: update.Started?.Arguments,
            RawOutput: update.Result?.RawOutput,
            Content: update.Result is { } result
                ? BuildToolContent(trace, result.Output, result.Diffs, result.Images)
                : BuildProgressContent(update.Progress),
            Locations: ToAcpLocations(update.Locations));

    private static List<AcpToolContentItem>? BuildProgressContent(ToolProgressSnapshot? progress)
    {
        if (progress?.Preview is not { Length: > 0 } preview)
        {
            return null;
        }

        return [new AcpToolContentItem("content", new AcpContentBlock("text", Text: preview))];
    }

    internal static RequestPermissionParams Approval(ToolApprovalRequest request, TraceLogger trace)
    {
        var call = request.Call;
        return new RequestPermissionParams(request.SessionId,
            new AcpPermissionToolCall(call.CallId, call.Title, call.Kind, "pending", call.Arguments,
                request.Diffs is { Count: > 0 } ? BuildToolContent(trace, null, request.Diffs) : null,
                ToAcpLocations(call.Locations)),
            [
                new AcpPermissionOption("allow_once", "Allow once", "allow_once"),
                new AcpPermissionOption("allow_always",
                    request.SessionOnly ? "Always allow (this session)" : "Always allow", "allow_always"),
                new AcpPermissionOption("reject_once", "Reject", "reject_once"),
                new AcpPermissionOption("reject_always", "Always reject", "reject_always"),
            ]);
    }

    private static List<AcpToolContentItem>? BuildToolContent(
        TraceLogger trace,
        string? output,
        IReadOnlyList<ToolDiff>? diffs,
        IReadOnlyList<ImagePart>? images = null)
    {
        var items = new List<AcpToolContentItem>();
        if (output is not null)
        {
            items.Add(new AcpToolContentItem("content", new AcpContentBlock("text", Text: output)));
        }

        if (images is { Count: > 0 })
        {
            foreach (var image in images)
            {
                if (image.Data is not { Length: > 0 })
                {
                    continue;
                }

                var encodedLength = (image.Data.LongLength + 2) / 3 * 4;
                if (encodedLength > MaxAcpImageBase64Chars)
                {
                    trace.Log("images", $"image omitted from ACP tool content: {encodedLength} base64 chars > {MaxAcpImageBase64Chars}");
                    continue;
                }

                items.Add(new AcpToolContentItem(
                    "content",
                    new AcpContentBlock("image", MimeType: image.MimeType, Data: Convert.ToBase64String(image.Data))));
            }
        }

        if (diffs is { Count: > 0 })
        {
            long totalBytes = 0;
            foreach (var diff in diffs)
            {
                totalBytes += Encoding.UTF8.GetByteCount(diff.OldText ?? string.Empty) +
                              Encoding.UTF8.GetByteCount(diff.NewText);
            }

            if (totalBytes <= MaxAcpDiffBytes)
            {
                foreach (var diff in diffs)
                {
                    items.Add(new AcpToolContentItem(
                        "diff",
                        Path: diff.Path,
                        OldText: diff.OldText,
                        NewText: diff.NewText));
                }
            }
        }

        return items.Count == 0 ? null : items;
    }

    private static List<AcpToolLocation>? ToAcpLocations(IReadOnlyList<ToolLocation>? locations)
    {
        if (locations is not { Count: > 0 })
        {
            return null;
        }

        var result = new List<AcpToolLocation>(locations.Count);
        foreach (var location in locations)
        {
            result.Add(new AcpToolLocation(location.Path, location.Line));
        }

        return result;
    }
}
