using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Context;

public sealed class CompactionPlannerTests
{
    private static ChatMessage User(string id, string text = "u") =>
        new(id, ChatRole.User, [new TextPart(text)]);

    private static ChatMessage Assistant(string id, string text = "a") =>
        new(id, ChatRole.Assistant, [new TextPart(text)]);

    private static ChatMessage ToolCall(string id, string callId, string name = "read", string args = "{}") =>
        new(id, ChatRole.Assistant, [new ToolUsePart(callId, name, args)]);

    private static ChatMessage ToolResult(string id, string callId, string content = "ok") =>
        new(id, ChatRole.Tool, [new ToolResultPart(callId, content)]);

    private static long FixedEstimator(ChatMessage _) => 10;

    private static void AssertCutSafe(IReadOnlyList<ChatMessage> messages, CompactionCut cut)
    {
        var preview = new List<ChatMessage>
        {
            new("summary", ChatRole.User, [new TextPart("[Conversation summary of earlier turns]\nsummary")]),
        };
        for (var i = cut.FirstKeptIndex; i < messages.Count; i++)
        {
            preview.Add(messages[i]);
        }

        Assert.Empty(ReductionReplayer.FindInvariantViolations(preview));
        Assert.NotEqual(ChatRole.Tool, messages[cut.FirstKeptIndex].Role);
    }

    [Fact]
    public void FindValidCutPoints_AllowsUserAndAssistant_NeverToolOrSystem()
    {
        var messages = new List<ChatMessage>
        {
            User("u1"),
            ToolCall("a1", "call_1"),
            ToolResult("t1", "call_1"),
            Assistant("a2", "done"),
            new("s1", ChatRole.System, [new TextPart("sys")]),
            User("u2"),
        };

        var cuts = CompactionPlanner.FindValidCutPoints(messages);

        // Index 2 (Tool) and index 4 (System) are never valid cuts; index 1 (Assistant toolCall)
        // and index 3 (Assistant after complete tool exchange) are.
        Assert.Equal(new[] { 1, 3, 5 }, cuts);
    }

    [Fact]
    public void FindValidCutPoints_ExcludesBoundaryAfterDanglingAssistantToolUse()
    {
        var messages = new List<ChatMessage>
        {
            User("u1"),
            ToolCall("a1", "call_1"),
            Assistant("a2", "next"), // malformed: call_1 never got a result
            User("u2"),
        };

        var cuts = CompactionPlanner.FindValidCutPoints(messages);

        // Cut at 1 is safe (prefix is just the user); cut at 2 would put a dangling tool_use in prefix.
        Assert.DoesNotContain(2, cuts);
        Assert.Contains(1, cuts);
    }

    [Fact]
    public void FindValidCutPoints_NullMessageBeforeToolResult_DoesNotThrow()
    {
        var messages = new List<ChatMessage>
        {
            null!,
            ToolResult("t1", "call_1"),
            Assistant("a2", "next"),
        };

        var cuts = CompactionPlanner.FindValidCutPoints(messages);
        Assert.DoesNotContain(2, cuts);
        Assert.Null(CompactionPlanner.PlanCut(messages, 10, FixedEstimator));
    }

    [Fact]
    public void PlanCut_NeverSplitsAssistantToolCallFromToolResults()
    {
        var messages = new List<ChatMessage>
        {
            User("u1"),
            ToolCall("a1", "call_1"),
            ToolResult("t1", "call_1"),
            Assistant("a2", "final"),
        };

        // Budget small enough that a naive backward scan would land between toolCall and toolResult.
        var small = CompactionPlanner.PlanCut(messages, 15, FixedEstimator);
        Assert.NotNull(small);
        var smallCut = small!;
        Assert.Equal(3, smallCut.FirstKeptIndex);
        Assert.True(smallCut.IsSplitTurn);
        Assert.Equal(0, smallCut.TurnStartIndex);
        AssertCutSafe(messages, smallCut);

        // Large budget keeps the whole tool exchange together in the tail.
        var large = CompactionPlanner.PlanCut(messages, 100, FixedEstimator);
        Assert.NotNull(large);
        var largeCut = large!;
        Assert.Equal(1, largeCut.FirstKeptIndex);
        Assert.True(largeCut.IsSplitTurn);
        Assert.Equal(0, largeCut.TurnStartIndex);
        Assert.Equal(ChatRole.Tool, messages[2].Role);
        Assert.True(largeCut.FirstKeptIndex < 2, "toolUse and its toolResult must land on the same side");
        AssertCutSafe(messages, largeCut);

        // For every valid cut point the rebuilt view keeps pairing intact.
        foreach (var cutIndex in CompactionPlanner.FindValidCutPoints(messages))
        {
            var cut = new CompactionCut(cutIndex, true, 0);
            AssertCutSafe(messages, cut);
        }
    }

    [Fact]
    public void PlanCut_AtUserBoundary_IsNotSplitTurn()
    {
        var messages = new List<ChatMessage>
        {
            User("u1"),
            Assistant("a1"),
            User("u2"),
            Assistant("a2"),
        };

        // suffix(3)=10 <= 25, suffix(2)=20 <= 25, suffix(1)=30 > 25 -> cut at u2 (User boundary).
        var cut = CompactionPlanner.PlanCut(messages, 25, FixedEstimator);

        Assert.NotNull(cut);
        Assert.Equal(2, cut!.FirstKeptIndex);
        Assert.False(cut.IsSplitTurn);
        Assert.Equal(2, cut.TurnStartIndex);
        AssertCutSafe(messages, cut);

        // Budget 15 keeps only the last assistant message: mid-turn split at u2.
        var split = CompactionPlanner.PlanCut(messages, 15, FixedEstimator);
        Assert.NotNull(split);
        Assert.Equal(3, split!.FirstKeptIndex);
        Assert.True(split.IsSplitTurn);
        Assert.Equal(2, split.TurnStartIndex);
        AssertCutSafe(messages, split);
    }

    [Fact]
    public void PlanCut_NoUserBeforeCut_ReportsNoSplitTurn()
    {
        var messages = new List<ChatMessage>
        {
            ToolCall("a1", "call_1"),
            ToolResult("t1", "call_1"),
            Assistant("a2", "final"),
        };

        var cut = CompactionPlanner.PlanCut(messages, 15, FixedEstimator);

        Assert.NotNull(cut);
        Assert.Equal(2, cut!.FirstKeptIndex);
        Assert.False(cut.IsSplitTurn);
        Assert.Equal(-1, cut.TurnStartIndex);
        AssertCutSafe(messages, cut);
    }

    [Fact]
    public void PlanCut_SingleOversizedLatestGroup_IsStillKept()
    {
        var messages = new List<ChatMessage>
        {
            User("u1"),
            Assistant("a1", new string('x', 400)),
        };

        var cut = CompactionPlanner.PlanCut(messages, 1);

        Assert.NotNull(cut);
        Assert.Equal(1, cut!.FirstKeptIndex);
        Assert.NotEqual(-1, cut.TurnStartIndex);
    }

    [Fact]
    public void PlanCut_NoValidCut_ReturnsNull()
    {
        Assert.Null(CompactionPlanner.PlanCut([User("u1")], 100, FixedEstimator));
        Assert.Null(CompactionPlanner.PlanCut(
            [Assistant("a1"), ToolResult("t1", "call_1")],
            100,
            FixedEstimator));
        Assert.Empty(CompactionPlanner.FindValidCutPoints([]));
    }
}
