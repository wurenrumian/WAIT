using System.Text.Json;
using Wait.Cli.Protocol;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ToolDisplayBudgetTests
{
    private static AcpToolContentItem Text(string value) =>
        new("content", new AcpContentBlock("text", Text: value));

    private static AcpToolContentItem Image(int bytes) =>
        new("content", new AcpContentBlock("image", MimeType: "image/png", Data: new string('A', bytes)));

    [Fact]
    public void FitToolUpdate_DropsImagesAndRawOutputFirst_KeepingIdentityAndText()
    {
        using var rawDoc = JsonDocument.Parse(JsonSerializer.Serialize(new { stdout = new string('r', 5000) }));
        var update = new AcpToolCallUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: "call_1",
            Title: "read: big.png",
            Kind: "read",
            Status: "completed",
            RawOutput: rawDoc.RootElement.Clone(),
            Content: [Text("hello"), Image(4000)]);

        var fitted = ToolDisplayBudget.FitToolUpdate("session-1", update, trace: null, maxFrameBytes: 2048);

        Assert.Equal("call_1", fitted.ToolCallId);
        Assert.Equal("completed", fitted.Status);
        Assert.Null(fitted.RawOutput);
        Assert.True(ToolDisplayBudget.EstimatedToolUpdateBytes("session-1", fitted) <= 2048);
        Assert.DoesNotContain(fitted.Content!, item => item.Content?.Type == "image");
        Assert.Contains(fitted.Content!, item => item.Content?.Text == "hello");
    }

    [Fact]
    public void FitToolUpdate_PreservesDiffsTruncatedAndFallsBackToSummary()
    {
        var diff = new AcpToolContentItem(
            "diff",
            OldText: new string('o', 100_000),
            NewText: new string('n', 100_000));
        var update = new AcpToolCallUpdate(
            SessionUpdate: "tool_call_update",
            ToolCallId: "call_diff",
            Status: "completed",
            Content: [diff, Text(new string('t', 100_000))]);

        var fitted = ToolDisplayBudget.FitToolUpdate("session-1", update, trace: null, maxFrameBytes: 60_000);
        Assert.True(ToolDisplayBudget.EstimatedToolUpdateBytes("session-1", fitted) <= 60_000);
        Assert.Contains(fitted.Content!, item => item.Type == "diff" && item.NewText!.Contains("diff truncated", StringComparison.Ordinal));

        var tiny = ToolDisplayBudget.FitToolUpdate("session-1", update, trace: null, maxFrameBytes: 400);
        Assert.True(ToolDisplayBudget.EstimatedToolUpdateBytes("session-1", tiny) <= 400);
        var summary = Assert.Single(tiny.Content!);
        Assert.Contains("tool display omitted", summary.Content!.Text, StringComparison.Ordinal);
        Assert.Equal("call_diff", tiny.ToolCallId);
    }

    [Fact]
    public void FitPermissionRequest_KeepsApprovalPromptBoundedAndWarnsWhenPreviewIsOmitted()
    {
        var toolCall = new AcpPermissionToolCall(
            "call_perm",
            Title: "edit: big.txt",
            Kind: "edit",
            Status: "pending",
            Content:
            [
                new AcpToolContentItem(
                    "diff",
                    Path: "big.txt",
                    OldText: new string('o', 4000),
                    NewText: new string('n', 4000)),
                Image(4000),
            ]);
        var request = new RequestPermissionParams(
            SessionId: string.Empty,
            ToolCall: toolCall,
            Options:
            [
                new AcpPermissionOption("allow_once", "Allow once", "allow_once"),
                new AcpPermissionOption("reject_once", "Reject", "reject_once"),
            ]);

        var fitted = ToolDisplayBudget.FitPermissionRequest("session-1", request, trace: null, maxFrameBytes: 1200);

        Assert.Equal("call_perm", fitted.ToolCall.ToolCallId);
        Assert.True(ToolDisplayBudget.EstimatedPermissionRequestBytes("session-1", fitted) <= 1200);
        Assert.DoesNotContain(fitted.ToolCall.Content!, item => item.Content?.Type == "image");
        Assert.Contains(
            fitted.ToolCall.Content!,
            item => item.Content?.Text?.Contains("preview", StringComparison.OrdinalIgnoreCase) == true ||
                    item.NewText?.Contains("diff truncated", StringComparison.Ordinal) == true);
    }
}
