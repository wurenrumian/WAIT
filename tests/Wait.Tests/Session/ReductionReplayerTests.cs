using Wait.Cli.Providers;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Session;

public sealed class ReductionReplayerTests
{
    private static ChatMessage UserMessage(string id, string text, params ImagePart[] images)
    {
        var parts = new List<ContentPart> { new TextPart(text) };
        parts.AddRange(images);
        return new ChatMessage(id, ChatRole.User, parts);
    }

    private static ChatMessage ToolMessage(string id, string callId, string content, bool isError = false, params ImagePart[] images)
    {
        IReadOnlyList<ImagePart>? imageList = images.Length == 0 ? null : images;
        return new ChatMessage(id, ChatRole.Tool, [new ToolResultPart(callId, content, isError, imageList)]);
    }

    [Fact]
    public void Apply_ReplaceText_KeepsToolUseAndResultPairing_AndDoesNotMutateRaw()
    {
        var raw = new List<ChatMessage>
        {
            UserMessage("u1", "question"),
            new("a1", ChatRole.Assistant,
            [
                new ThinkingPart("t", "sig"),
                new TextPart("long answer"),
                new ToolUsePart("c1", "read", "{}"),
                new ToolUsePart("c2", "grep", "{}"),
            ]),
            ToolMessage("tr1", "c1", "big output", isError: true, images: [new ImagePart("image/png", [1, 2, 3])]),
            ToolMessage("tr2", "c2", "other output"),
        };
        var reductions = new[]
        {
            new ReductionEntry("r1", "prune", ["a1", "tr1"], "short", null, null, 100, 10, 1),
        };

        var applied = ReductionReplayer.Apply(raw, reductions);

        Assert.Equal(4, applied.Count);
        var a1 = applied[1];
        Assert.NotSame(raw[1], a1);
        Assert.Equal("a1", a1.Id);
        Assert.Equal(ChatRole.Assistant, a1.Role);
        Assert.Collection(
            a1.Parts,
            p => Assert.Equal("t", Assert.IsType<ThinkingPart>(p).Text),
            p => Assert.Equal("short", Assert.IsType<TextPart>(p).Text),
            p => Assert.Equal("c1", Assert.IsType<ToolUsePart>(p).CallId),
            p => Assert.Equal("c2", Assert.IsType<ToolUsePart>(p).CallId));

        var tr1 = applied[2];
        Assert.NotSame(raw[2], tr1);
        var tr1Part = Assert.IsType<ToolResultPart>(Assert.Single(tr1.Parts));
        Assert.Equal("c1", tr1Part.CallId);
        Assert.Equal("short", tr1Part.Content);
        Assert.True(tr1Part.IsError);
        Assert.Null(tr1Part.Images);

        Assert.Same(raw[0], applied[0]);
        Assert.Same(raw[3], applied[3]);

        // Raw messages are untouched.
        var rawAssistantParts = raw[1].Parts;
        Assert.Equal("long answer", rawAssistantParts.OfType<TextPart>().Single().Text);
        Assert.Equal(2, rawAssistantParts.OfType<ToolUsePart>().Count());
        var rawResult = raw[2].Parts.OfType<ToolResultPart>().Single();
        Assert.Equal("big output", rawResult.Content);
        Assert.Single(rawResult.Images!);

        ReductionReplayer.ValidateInvariants(applied);
        Assert.Empty(ReductionReplayer.FindInvariantViolations(applied));
    }

    [Fact]
    public void Apply_DropPartKinds_RemovesThinkingImageAndTextParts()
    {
        var raw = new List<ChatMessage>
        {
            UserMessage("u1", "look", new ImagePart("image/png", [1])),
            new("a1", ChatRole.Assistant,
            [
                new ThinkingPart("secret", "sig"),
                new TextPart("visible"),
                new ToolUsePart("c1", "read", "{}"),
            ]),
            ToolMessage("tr1", "c1", "output", images: [new ImagePart("image/jpeg", [2])]),
        };
        var reductions = new[]
        {
            new ReductionEntry("r1", "shake", ["u1", "a1", "tr1"], null, null, ["thinking", "image"], 50, 5, 1),
        };

        var applied = ReductionReplayer.Apply(raw, reductions);

        var user = applied[0];
        Assert.Equal("u1", user.Id);
        Assert.Equal("look", Assert.IsType<TextPart>(Assert.Single(user.Parts)).Text);

        var assistant = applied[1];
        Assert.Equal("visible", Assert.IsType<TextPart>(Assert.Single(assistant.Parts.OfType<TextPart>())).Text);
        Assert.DoesNotContain(assistant.Parts, p => p is ThinkingPart);
        Assert.Equal("c1", Assert.IsType<ToolUsePart>(Assert.Single(assistant.Parts.OfType<ToolUsePart>())).CallId);

        var tool = applied[2];
        var result = Assert.IsType<ToolResultPart>(Assert.Single(tool.Parts));
        Assert.Equal("output", result.Content);
        Assert.Null(result.Images);

        // Raw untouched.
        Assert.Contains(raw[0].Parts, p => p is ImagePart);
        Assert.Contains(raw[1].Parts, p => p is ThinkingPart);

        ReductionReplayer.ValidateInvariants(applied);
    }

    [Fact]
    public void Apply_DropText_NeverDeletesToolUseOrToolResultParts()
    {
        var raw = new List<ChatMessage>
        {
            new("a1", ChatRole.Assistant,
            [
                new ThinkingPart("t"),
                new TextPart("text to drop"),
                new ToolUsePart("c1", "read", "{}"),
            ]),
            new("tr1", ChatRole.Tool, [new ToolResultPart("c1", "output text", false)]),
        };
        var reductions = new[]
        {
            new ReductionEntry("r1", "drop", ["a1", "tr1"], null, null, ["text"], 20, 5, 1),
        };

        var applied = ReductionReplayer.Apply(raw, reductions);

        var assistant = applied[0];
        Assert.DoesNotContain(assistant.Parts, p => p is TextPart);
        Assert.Single(assistant.Parts.OfType<ThinkingPart>());
        var toolUse = Assert.Single(assistant.Parts.OfType<ToolUsePart>());
        Assert.Equal("c1", toolUse.CallId);

        var result = Assert.IsType<ToolResultPart>(Assert.Single(applied[1].Parts));
        Assert.Equal("c1", result.CallId);
        Assert.Equal("output text", result.Content);

        ReductionReplayer.ValidateInvariants(applied);
    }

    [Fact]
    public void Apply_ReplacementRef_OnlyUsedWhenReplacementTextIsNull()
    {
        var raw = new List<ChatMessage>
        {
            new("a1", ChatRole.Assistant, [new ToolUsePart("c1", "read", "{}")]),
            ToolMessage("tr1", "c1", "huge output", isError: true, images: [new ImagePart("image/png", [7])]),
            UserMessage("u1", "original user"),
        };
        var reductions = new[]
        {
            new ReductionEntry("r1", "shake", ["tr1"], null, "local://3.log", null, 500, 10, 1),
            new ReductionEntry("r2", "shake", ["u1"], null, "local://4.log", null, 10, 2, 2),
            new ReductionEntry("r3", "shake", ["u1"], "explicit text", "local://9.log", null, 10, 2, 3),
        };

        var applied = ReductionReplayer.Apply(raw, reductions);

        var toolResult = Assert.IsType<ToolResultPart>(Assert.Single(applied[1].Parts));
        Assert.Equal("c1", toolResult.CallId);
        Assert.Equal("[Output stored at local://3.log]", toolResult.Content);
        Assert.True(toolResult.IsError);
        Assert.Null(toolResult.Images);

        // ReplacementText wins over ReplacementRef when both are present.
        var user = applied[2];
        Assert.Equal("explicit text", Assert.IsType<TextPart>(Assert.Single(user.Parts)).Text);

        ReductionReplayer.ValidateInvariants(applied);
    }

    [Fact]
    public void Apply_MultipleReductions_StackInOrder()
    {
        var raw = new List<ChatMessage>
        {
            UserMessage("u1", "user text", new ImagePart("image/png", [5])),
            new("a1", ChatRole.Assistant,
            [
                new ThinkingPart("t"),
                new TextPart("first"),
                new ToolUsePart("c1", "read", "{}"),
            ]),
            ToolMessage("tr1", "c1", "raw output"),
        };
        var reductions = new[]
        {
            new ReductionEntry("r1", "prune", ["a1"], "mid", null, null, 100, 50, 1),
            new ReductionEntry("r2", "shake", ["a1"], "final", null, ["thinking"], 50, 10, 2),
            new ReductionEntry("r3", "prune", ["tr1"], "trimmed output", null, null, 80, 10, 3),
            new ReductionEntry("r4", "elide", ["tr1"], "elided output", null, null, 10, 2, 4),
        };

        var applied = ReductionReplayer.Apply(raw, reductions);

        var assistant = applied[1];
        Assert.DoesNotContain(assistant.Parts, p => p is ThinkingPart);
        Assert.Equal("final", Assert.IsType<TextPart>(Assert.Single(assistant.Parts.OfType<TextPart>())).Text);
        Assert.Equal("c1", Assert.IsType<ToolUsePart>(Assert.Single(assistant.Parts.OfType<ToolUsePart>())).CallId);

        var toolResult = Assert.IsType<ToolResultPart>(Assert.Single(applied[2].Parts));
        Assert.Equal("elided output", toolResult.Content);

        // User has no reductions, stays untouched.
        Assert.Same(raw[0], applied[0]);
        ReductionReplayer.ValidateInvariants(applied);
    }

    [Fact]
    public void Apply_OrderMatters_ForReplacementThenDrop()
    {
        var raw = new List<ChatMessage> { UserMessage("u1", "original") };

        var dropAfterReplace = new[]
        {
            new ReductionEntry("r1", "prune", ["u1"], "replacement", null, null, 10, 5, 1),
            new ReductionEntry("r2", "drop", ["u1"], null, null, ["text"], 5, 0, 2),
        };
        var applied1 = ReductionReplayer.Apply(raw, dropAfterReplace);
        var user1 = Assert.IsType<ChatMessage>(applied1[0]);
        Assert.DoesNotContain(user1.Parts, p => p is TextPart);

        var replaceAfterDrop = new[]
        {
            new ReductionEntry("r1", "drop", ["u1"], null, null, ["text"], 10, 5, 1),
            new ReductionEntry("r2", "prune", ["u1"], "replacement", null, null, 5, 0, 2),
        };
        var applied2 = ReductionReplayer.Apply(raw, replaceAfterDrop);
        var user2 = Assert.IsType<ChatMessage>(applied2[0]);
        Assert.Equal("replacement", Assert.IsType<TextPart>(Assert.Single(user2.Parts)).Text);

        // Raw still original.
        Assert.Equal("original", Assert.IsType<TextPart>(Assert.Single(raw[0].Parts)).Text);
    }

    [Fact]
    public void Apply_UserReplacement_KeepsImagesAndOrdersTextFirst()
    {
        var raw = new List<ChatMessage>
        {
            UserMessage("u1", "original", new ImagePart("image/png", [4, 5])),
        };
        var reductions = new[]
        {
            new ReductionEntry("r1", "prune", ["u1"], "replaced", null, null, 100, 10, 1),
        };

        var applied = ReductionReplayer.Apply(raw, reductions);

        Assert.Collection(
            applied[0].Parts,
            p => Assert.Equal("replaced", Assert.IsType<TextPart>(p).Text),
            p => Assert.Equal(new byte[] { 4, 5 }, Assert.IsType<ImagePart>(p).Data));
    }

    [Fact]
    public void Apply_IndexedImageDrops_RemoveOnlyTargetedAttachments()
    {
        var raw = new List<ChatMessage>
        {
            UserMessage(
                "u1",
                "look",
                new ImagePart("image/png", [1], "a"),
                new ImagePart("image/png", [1], "b"),
                new ImagePart("image/png", [1], "c")),
        };
        var reductions = new[]
        {
            new ReductionEntry("r1", "images", ["u1"], null, null, ["image:1"], 10, 8, 1),
        };

        var applied = ReductionReplayer.Apply(raw, reductions);

        Assert.Equal(["a", "c"], applied[0].Parts.OfType<ImagePart>().Select(p => p.Ref ?? string.Empty).ToArray());
        Assert.Equal(["a", "b", "c"], raw[0].Parts.OfType<ImagePart>().Select(p => p.Ref ?? string.Empty).ToArray());
    }

    [Fact]
    public void Apply_IndexedImageDrops_OnToolResult_PreserveTextAndOtherImages()
    {
        var raw = new List<ChatMessage>
        {
            ToolMessage(
                "t1",
                "c1",
                "tool text",
                isError: true,
                new ImagePart("image/png", [1], "x"),
                new ImagePart("image/png", [2], "y"),
                new ImagePart("image/png", [3], "z")),
        };
        var reductions = new[]
        {
            new ReductionEntry("r1", "images", ["t1"], null, null, ["image:0", "image:2"], 20, 10, 1),
        };

        var applied = ReductionReplayer.Apply(raw, reductions);

        var part = Assert.IsType<ToolResultPart>(Assert.Single(applied[0].Parts));
        Assert.Equal("tool text", part.Content);
        Assert.True(part.IsError);
        Assert.Equal(["y"], part.Images!.Select(image => image.Ref ?? string.Empty).ToArray());
        Assert.Equal(3, raw[0].Parts.OfType<ToolResultPart>().Single().Images!.Count);
    }

    [Fact]
    public void Apply_NoReductions_AndEmptyInputs_AreSafe()
    {
        var raw = new List<ChatMessage> { UserMessage("u1", "hello") };

        var unchanged = ReductionReplayer.Apply(raw, []);
        Assert.Equal(raw.Count, unchanged.Count);
        Assert.Same(raw[0], unchanged[0]);

        var empty = ReductionReplayer.Apply([], []);
        Assert.Empty(empty);

        Assert.Empty(ReductionReplayer.FindInvariantViolations([]));
        ReductionReplayer.ValidateInvariants([]);

        // Reduction with no targets leaves messages untouched.
        var noTarget = ReductionReplayer.Apply(
            raw,
            [new ReductionEntry("r1", "shake", [], "x", null, null, 0, 0, 1)]);
        Assert.Same(raw[0], noTarget[0]);
    }

    [Fact]
    public void ValidateInvariants_AllowsLegalParallelAndOutOfOrderResults()
    {
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            new("a1", ChatRole.Assistant,
            [
                new TextPart("running tools"),
                new ToolUsePart("c1", "read", "{}"),
                new ToolUsePart("c2", "grep", "{}"),
            ]),
            ToolMessage("tr2", "c2", "grep result"),
            ToolMessage("tr1", "c1", "read result"),
            new("a2", ChatRole.Assistant,
            [
                new ToolUsePart("c3", "shell", "{}"),
            ]),
            ToolMessage("tr3", "c3", "shell result"),
            new("a3", ChatRole.Assistant, [new TextPart("done")]),
        };

        Assert.Empty(ReductionReplayer.FindInvariantViolations(messages));
        ReductionReplayer.ValidateInvariants(messages);
    }

    [Fact]
    public void ValidateInvariants_DetectsDanglingToolUse()
    {
        var messages = new List<ChatMessage>
        {
            new("a1", ChatRole.Assistant, [new ToolUsePart("c1", "read", "{}")]),
        };

        var violations = ReductionReplayer.FindInvariantViolations(messages);
        Assert.NotEmpty(violations);
        Assert.Contains(violations, v => v.Contains("c1", StringComparison.Ordinal));
        var ex = Assert.Throws<InvalidOperationException>(() => ReductionReplayer.ValidateInvariants(messages));
        Assert.Contains("c1", ex.Message);
    }

    [Fact]
    public void ValidateInvariants_DetectsMissingAndExtraToolResults()
    {
        var missingOne = new List<ChatMessage>
        {
            new("a1", ChatRole.Assistant,
            [
                new ToolUsePart("c1", "read", "{}"),
                new ToolUsePart("c2", "grep", "{}"),
            ]),
            ToolMessage("tr1", "c1", "ok"),
        };
        var missingViolations = ReductionReplayer.FindInvariantViolations(missingOne);
        Assert.NotEmpty(missingViolations);
        Assert.Contains(missingViolations, v => v.Contains("c2", StringComparison.Ordinal));

        var extra = new List<ChatMessage>
        {
            new("a1", ChatRole.Assistant, [new ToolUsePart("c1", "read", "{}")]),
            ToolMessage("tr1", "c1", "ok"),
            ToolMessage("trX", "c9", "extra"),
        };
        var extraViolations = ReductionReplayer.FindInvariantViolations(extra);
        Assert.NotEmpty(extraViolations);
        Assert.Contains(extraViolations, v => v.Contains("c9", StringComparison.Ordinal));

        var resultOutsideBlock = new List<ChatMessage>
        {
            new("a1", ChatRole.Assistant, [new ToolUsePart("c1", "read", "{}")]),
            UserMessage("u1", "interrupt"),
            ToolMessage("tr1", "c1", "late"),
        };
        var outsideViolations = ReductionReplayer.FindInvariantViolations(resultOutsideBlock);
        Assert.NotEmpty(outsideViolations);
        Assert.Contains(outsideViolations, v => v.Contains("tr1", StringComparison.Ordinal));
    }

    [Fact]
    public void ValidateInvariants_DetectsOrphanAndDuplicateToolResults()
    {
        var orphan = new List<ChatMessage>
        {
            UserMessage("u1", "hi"),
            ToolMessage("tr1", "c1", "stray"),
        };
        Assert.NotEmpty(ReductionReplayer.FindInvariantViolations(orphan));

        var duplicate = new List<ChatMessage>
        {
            new("a1", ChatRole.Assistant, [new ToolUsePart("c1", "read", "{}")]),
            ToolMessage("tr1", "c1", "first"),
            ToolMessage("tr2", "c1", "second"),
        };
        var duplicateViolations = ReductionReplayer.FindInvariantViolations(duplicate);
        Assert.NotEmpty(duplicateViolations);
        Assert.Contains(duplicateViolations, v => v.Contains("duplicate", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(duplicateViolations, v => v.Contains("c1", StringComparison.Ordinal));

        var ex = Assert.Throws<InvalidOperationException>(() => ReductionReplayer.ValidateInvariants(duplicate));
        Assert.Contains("c1", ex.Message);
    }
}
