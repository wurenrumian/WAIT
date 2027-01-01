using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Providers;
using Xunit;

namespace Wait.Tests.Context;

public sealed class SummaryBuilderTests
{
    private static ChatMessage User(string text) => new("u", ChatRole.User, [new TextPart(text)]);

    private static ChatMessage Assistant(string text, params ContentPart[] extra)
    {
        var parts = new List<ContentPart> { new TextPart(text) };
        parts.AddRange(extra);
        return new ChatMessage("a", ChatRole.Assistant, parts);
    }

    private static ChatMessage Tool(string callId, string content) =>
        new("t", ChatRole.Tool, [new ToolResultPart(callId, content)]);

    [Fact]
    public void ComputeBudget_UsesReserveAndSummaryFormula()
    {
        var defaults = new CompactionConfig(); // reservePercent 15, reserveMin 16384
        var budget = SummaryBuilder.ComputeBudget(defaults, 200_000);

        Assert.Equal(200_000, budget.WindowTokens);
        Assert.Equal(30_000, budget.ReserveTokens); // 0.15 * 200000
        Assert.Equal(16_384, budget.SummaryMaxTokens); // min(0.8 * 30000, 16384)
        Assert.Equal(143_616, budget.InputBudgetTokens); // floor(0.8 * 200000) - 16384

        var small = new CompactionConfig { ReservePercent = 10, ReserveMinTokens = 1000 };
        var smallBudget = SummaryBuilder.ComputeBudget(small, 40_000);
        Assert.Equal(4_000, smallBudget.ReserveTokens);
        Assert.Equal(3_200, smallBudget.SummaryMaxTokens);
        Assert.Equal(28_800, smallBudget.InputBudgetTokens);
        Assert.Equal(5_000, SummaryBuilder.MinimumWindowBudget(smallBudget)); // max(1024, 40000/8)

        var unknown = SummaryBuilder.ComputeBudget(defaults, 0);
        Assert.Equal(SummaryBuilder.DefaultContextWindow, unknown.WindowTokens);
    }

    [Fact]
    public void ComputeBudget_SummaryMaxTokensOverride_IsHonored()
    {
        var cfg = new CompactionConfig { SummaryMaxTokens = 4_000 };
        var budget = SummaryBuilder.ComputeBudget(cfg, 200_000);

        Assert.Equal(4_000, budget.SummaryMaxTokens); // min(0.8 * 30000, 4000)
        Assert.Equal(156_000, budget.InputBudgetTokens); // floor(0.8 * 200000) - 4000
    }

    [Fact]
    public void SerializeForSummary_RolePrefixes_Thinking_AndTruncation()
    {
        var toolResult = new string('r', 5000);
        var longArg = new string('z', 800);
        var messages = new List<ChatMessage>
        {
            User("hello user"),
            new("a1", ChatRole.Assistant, [
                new ThinkingPart("secret thinking", "sig"),
                new TextPart("assistant text"),
                new ToolUsePart("call_1", "read", $$"""{"path":"a.cs","other":"{{longArg}}"}"""),
            ]),
            Tool("call_1", toolResult),
        };

        var text = SummaryBuilder.SerializeForSummary(messages);

        Assert.StartsWith("<conversation>\n", text);
        Assert.EndsWith("</conversation>", text);
        Assert.Contains("[user]\nhello user", text);
        Assert.Contains("[assistant]\nassistant text", text);
        Assert.Contains("[tool_call: read]", text);
        Assert.Contains("\"path\":\"a.cs\"", text);
        Assert.DoesNotContain("secret thinking", text);
        Assert.Contains("[tool]\n[tool_result] call_1", text);
        Assert.Contains("[truncated]", text);
        Assert.DoesNotContain(new string('z', 600), text);

        // Tool result body keeps head + marker + tail and stays within 2000 chars.
        var lines = text.Split('\n');
        var resultHeader = Array.IndexOf(lines, "[tool_result] call_1");
        Assert.True(resultHeader >= 0);
        var truncatedLine = lines[resultHeader + 1];
        Assert.True(truncatedLine.Length <= 2000, $"tool result line was {truncatedLine.Length} chars");
        Assert.Contains("[truncated]", truncatedLine);
        Assert.StartsWith(new string('r', 100), truncatedLine, StringComparison.Ordinal);
        Assert.EndsWith(new string('r', 100), truncatedLine, StringComparison.Ordinal);

        var withThinking = SummaryBuilder.SerializeForSummary(
            messages,
            new SummarySerializeOptions { IncludeThinking = true });
        Assert.Contains("[thinking]\nsecret thinking", withThinking);
    }

    [Fact]
    public void TruncateHeadTail_SplitsAtSixtyPercent()
    {
        var input = new string('a', 100);
        var result = SummaryBuilder.TruncateHeadTail(input, 20, 0.6);

        Assert.Equal(20, result.Length);
        Assert.StartsWith("aaaaa", result, StringComparison.Ordinal); // remaining 9 * 0.6 = 5
        Assert.Contains("[truncated]", result);
        Assert.EndsWith("aaaa", result, StringComparison.Ordinal);

        Assert.Equal("short", SummaryBuilder.TruncateHeadTail("short", 20));
    }

    [Fact]
    public void BuildWindows_SplitsAtMessageBoundariesWithinBudget()
    {
        var messages = Enumerable.Range(0, 12)
            .Select(i => User($"message-{i} " + new string('x', 200)))
            .ToList();
        long budget = 300;

        var windows = SummaryBuilder.BuildWindows(messages, budget);

        Assert.True(windows.Count > 1);
        Assert.Equal(12, windows.Sum(w => w.MessageCount));
        Assert.All(windows, w =>
        {
            Assert.StartsWith("<conversation>\n", w.Text);
            Assert.EndsWith("</conversation>", w.Text);
            Assert.True(TokenEstimator.Estimate(w.Text) <= budget, $"window exceeded budget: {TokenEstimator.Estimate(w.Text)} > {budget}");
            Assert.False(w.Truncated);
        });
        Assert.Contains("message-0", windows[0].Text);
        Assert.Contains("message-11", windows[^1].Text);
    }

    [Fact]
    public void BuildWindows_SingleOversizedMessage_IsTruncatedProportionally()
    {
        var messages = new List<ChatMessage> { User("marker " + new string('q', 4000)) };

        var windows = SummaryBuilder.BuildWindows(messages, 200);

        var window = Assert.Single(windows);
        Assert.True(window.Truncated);
        Assert.Equal(1, window.MessageCount);
        Assert.True(TokenEstimator.Estimate(window.Text) <= 200);
        Assert.Contains("[truncated]", window.Text);
        Assert.Contains("marker", window.Text);
    }

    [Fact]
    public void BuildWindows_ElidesMessagesBeyondMaxWindows()
    {
        var messages = Enumerable.Range(0, 20)
            .Select(i => User($"msg-{i} " + new string('y', 200)))
            .ToList();

        var windows = SummaryBuilder.BuildWindows(messages, 200, maxWindows: 2);

        Assert.Equal(2, windows.Count);
        Assert.True(windows[^1].ElidedMessages > 0);
        Assert.Contains("messages truncated", windows[^1].Text);
        Assert.True(windows[^1].Truncated);
    }

    [Fact]
    public void BuildWindows_EmptyInput_ReturnsNoWindows()
    {
        Assert.Empty(SummaryBuilder.BuildWindows([], 1000));
    }

    [Fact]
    public void CollectFileOps_MergesReadsAndWrites()
    {
        var messages = new List<ChatMessage>
        {
            User("do things"),
            new("a1", ChatRole.Assistant, [
                new ToolUsePart("c1", "read", """{"path":"src/a.cs"}"""),
                new ToolUsePart("c2", "read", """{"path":"b.cs"}"""),
                new ToolUsePart("c3", "write", """{"path":"src/a.cs","content":"x"}"""),
                new ToolUsePart("c4", "edit", """{"path":"dir/c.cs","oldString":"a","newString":"b"}"""),
                new ToolUsePart("c5", "shell", """{"command":"echo hi"}"""),
                new ToolUsePart("c6", "read", "not json"),
            ]),
        };

        var ops = SummaryBuilder.CollectFileOps(messages);

        Assert.Equal(3, ops.Count);
        Assert.Equal(new FileOp("src/a.cs", Read: true, Write: true), ops[0]);
        Assert.Equal(new FileOp("b.cs", Read: true, Write: false), ops[1]);
        Assert.Equal(new FileOp("dir/c.cs", Read: false, Write: true), ops[2]);
    }

    [Fact]
    public void CollectFileOps_AcceptsFilepathVariants()
    {
        var messages = new List<ChatMessage>
        {
            new("a1", ChatRole.Assistant, [
                new ToolUsePart("c1", "read", """{"filePath":"src/a.cs"}"""),
                new ToolUsePart("c2", "write", """{"file_path":"src/b.cs","content":"x"}"""),
                new ToolUsePart("c3", "read", """{"file":"c.cs"}"""),
            ]),
        };

        var ops = SummaryBuilder.CollectFileOps(messages);

        Assert.Equal(
            [new FileOp("src/a.cs", Read: true, Write: false), new FileOp("src/b.cs", Read: false, Write: true), new FileOp("c.cs", Read: true, Write: false)],
            ops);
    }

    [Fact]
    public void TruncateHeadTail_AndBuildWindows_DoNotSplitSurrogatePairs()
    {
        var emoji = string.Concat(Enumerable.Repeat("😀", 100));
        var truncated = SummaryBuilder.TruncateHeadTail(emoji, 31, 0.5);
        Assert.Equal(truncated, System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(truncated)));
        Assert.DoesNotContain('\uFFFD', truncated);

        var windows = SummaryBuilder.BuildWindows([User(emoji)], 10);
        var window = Assert.Single(windows);
        Assert.Equal(window.Text, System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(window.Text)));
        Assert.DoesNotContain('\uFFFD', window.Text);
    }

    [Fact]
    public void FormatFilesSection_GroupsByDirectoryAndLabelsOps()
    {
        var ops = new List<FileOp>
        {
            new("src/a.cs", Read: true, Write: false),
            new("src/b.cs", Read: true, Write: true),
            new("root.cs", Read: false, Write: true),
            new("src\\c.cs", Read: true, Write: false),
        };

        var section = SummaryBuilder.FormatFilesSection(ops);

        Assert.Equal(
            "<files>\n# src/\na.cs (Read)\nb.cs (RW)\nc.cs (Read)\nroot.cs (Write)\n</files>",
            section);
        Assert.Equal(string.Empty, SummaryBuilder.FormatFilesSection([]));
    }

    [Fact]
    public void FormatFilesSection_ElidesBeyondMaxFiles()
    {
        var ops = Enumerable.Range(0, 25)
            .Select(i => new FileOp($"dir/file{i}.cs", Read: true, Write: false))
            .ToList();

        var section = SummaryBuilder.FormatFilesSection(ops);

        Assert.Contains("# dir/\n", section);
        Assert.Contains("file19.cs (Read)", section);
        Assert.DoesNotContain("file20.cs", section);
        Assert.Contains("[…5 files elided…]", section);
    }

    [Fact]
    public void BuildSummarySystemPrompt_EmbedsPreviousSummaryAndInstructions()
    {
        var config = new CompactionConfig { CompactionInstructions = "Keep TODO items." };
        var prompt = SummaryBuilder.BuildSummarySystemPrompt(config, "auth flow", splitTurnPrefix: true, previousSummary: "OLD-SUMMARY");

        Assert.Contains("You are summarizing an earlier part of a conversation", prompt);
        Assert.Contains("Summarize the earlier part of the current turn", prompt);
        Assert.Contains("Focus especially on: auth flow.", prompt);
        Assert.Contains("Keep TODO items.", prompt);
        Assert.Contains("<previous-summary>\nOLD-SUMMARY\n</previous-summary>", prompt);

        var main = SummaryBuilder.BuildSummarySystemPrompt(null, null, splitTurnPrefix: false, previousSummary: null);
        Assert.DoesNotContain("Summarize the earlier part of the current turn", main);
        Assert.DoesNotContain("<previous-summary>", main);
        Assert.Equal(0, SummaryBuilder.EstimateCarriedTokens(null));
        Assert.True(SummaryBuilder.EstimateCarriedTokens("OLD-SUMMARY") > 0);
    }

    [Fact]
    public void BuildSummarySystemPrompt_EmbedsAgentGuidanceAndPreviousNotes()
    {
        var prompt = SummaryBuilder.BuildSummarySystemPrompt(
            null,
            "parser rewrite",
            splitTurnPrefix: false,
            previousSummary: "OLD-SUMMARY",
            keep: ["User wants no new dependencies", "  "],
            forNext: "add the regression test",
            previousNotes: "NEXT: run dotnet test");

        Assert.Contains("Focus especially on: parser rewrite.", prompt);
        Assert.Contains("The assistant will next work on: add the regression test.", prompt);
        Assert.Contains("Facts that must be preserved verbatim in the summary:\n- User wants no new dependencies", prompt);
        Assert.DoesNotContain("\n-   ", prompt);
        Assert.Contains("<previous-summary>\nOLD-SUMMARY\n</previous-summary>", prompt);
        Assert.Contains("<previous-notes>\nNEXT: run dotnet test\n</previous-notes>", prompt);

        var plain = SummaryBuilder.BuildSummarySystemPrompt(null, null, splitTurnPrefix: false, previousSummary: null);
        Assert.DoesNotContain("<previous-notes>", plain);
        Assert.DoesNotContain("Facts that must be preserved", plain);
        Assert.DoesNotContain("will next work on", plain);
    }

    [Fact]
    public void ComposeCompactionMessageText_AppendsNotesOnlyWhenPresent()
    {
        Assert.Equal(
            "[Conversation summary of earlier turns]\nS",
            SummaryBuilder.ComposeCompactionMessageText("S", null));
        Assert.Equal(
            "[Conversation summary of earlier turns]\nS",
            SummaryBuilder.ComposeCompactionMessageText("S", "  "));
        Assert.Equal(
            "[Conversation summary of earlier turns]\nS\n\n## Notes for next steps\nNEXT: run tests",
            SummaryBuilder.ComposeCompactionMessageText("S", "  NEXT: run tests  "));
    }
}
