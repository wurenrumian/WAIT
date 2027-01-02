using Wait.Cli.Config;
using Wait.Cli.Context;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Context;

public sealed class ReductionPlannerTests
{
    private static ReductionPlanner CreatePlanner(TempOverflow temp, WaitConfig? config = null)
        => new(config ?? new WaitConfig(), temp.Store);

    private static ChatMessage UserMessage(string id, string text, params ImagePart[] images)
    {
        var parts = new List<ContentPart> { new TextPart(text) };
        parts.AddRange(images);
        return new ChatMessage(id, ChatRole.User, parts);
    }

    private static ChatMessage AssistantToolUse(
        string id,
        string callId,
        string toolName,
        string argumentsJson = "{}",
        string? thinking = null)
    {
        var parts = new List<ContentPart>();
        if (thinking is not null)
        {
            parts.Add(new ThinkingPart(thinking));
        }

        parts.Add(new ToolUsePart(callId, toolName, argumentsJson));
        return new ChatMessage(id, ChatRole.Assistant, parts);
    }

    private static ChatMessage AssistantText(string id, string text, string? thinking = null)
    {
        var parts = new List<ContentPart>();
        if (thinking is not null)
        {
            parts.Add(new ThinkingPart(thinking));
        }

        parts.Add(new TextPart(text));
        return new ChatMessage(id, ChatRole.Assistant, parts);
    }

    private static ChatMessage ToolMessage(
        string id,
        string callId,
        string content,
        bool isError = false,
        params ImagePart[] images)
    {
        IReadOnlyList<ImagePart>? imageList = images.Length == 0 ? null : images;
        return new ChatMessage(id, ChatRole.Tool, [new ToolResultPart(callId, content, isError, imageList)]);
    }

    [Fact]
    public void PlanShake_Elide_ReplacesDeadWeightOnly()
    {
        using var temp = new TempOverflow();
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", "(no output)"),
            AssistantToolUse("a2", "c2", "read"),
            ToolMessage("t2", "c2", new string('x', 200)),
        };

        var entries = CreatePlanner(temp).PlanShake(messages, [], ShakeMode.Elide, protectRecentTokens: 0);

        var entry = Assert.Single(entries);
        Assert.StartsWith("red-", entry.Id);
        Assert.Equal("elide", entry.Kind);
        Assert.Equal(["t1"], entry.TargetEventIds);
        Assert.Equal("[Uneventful result elided]", entry.ReplacementText);
        Assert.Null(entry.ReplacementRef);
        Assert.Null(entry.DropPartKinds);
        Assert.Equal(TokenEstimator.EstimateMessage(messages[2]), entry.TokensBefore);
        Assert.True(entry.TokensAfter > 0);
        Assert.True(entry.CreatedAt > 0);
        Assert.Equal(0, temp.Store.Count);
        // Inputs untouched.
        Assert.StartsWith("(no output)", Assert.IsType<ToolResultPart>(messages[2].Parts[0]).Content);
    }

    [Fact]
    public void PlanShake_Elide_KeepsErrorAndWhitespaceIsElided()
    {
        using var temp = new TempOverflow();
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", "boom", isError: true),
            AssistantToolUse("a2", "c2", "shell"),
            ToolMessage("t2", "c2", "   \n\t "),
        };

        var entries = CreatePlanner(temp).PlanShake(messages, [], ShakeMode.Elide, protectRecentTokens: 0);

        var entry = Assert.Single(entries);
        Assert.Equal("elide", entry.Kind);
        Assert.Equal(["t2"], entry.TargetEventIds);
    }

    [Fact]
    public void PlanShake_SupersedeRead_ReplacesOnlyOlderCopy()
    {
        using var temp = new TempOverflow();
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "read", """{"path":"src/a.cs"}"""),
            ToolMessage("t1", "c1", new string('a', 200)),
            AssistantToolUse("a2", "c2", "read", """{"path":"src/a.cs"}"""),
            ToolMessage("t2", "c2", new string('b', 200)),
            AssistantToolUse("a3", "c3", "read", """{"path":"src/other.cs"}"""),
            ToolMessage("t3", "c3", new string('c', 200)),
        };

        var entries = CreatePlanner(temp).PlanShake(messages, [], ShakeMode.Elide, protectRecentTokens: 0);

        var entry = Assert.Single(entries);
        Assert.Equal("supersede", entry.Kind);
        Assert.Equal(["t1"], entry.TargetEventIds);
        Assert.Equal("[Older read of src/a.cs superseded]", entry.ReplacementText);
        Assert.Null(entry.ReplacementRef);
        Assert.Null(entry.DropPartKinds);
        Assert.Equal(TokenEstimator.EstimateMessage(messages[2]), entry.TokensBefore);
        Assert.True(entry.TokensAfter < entry.TokensBefore);
    }

    [Fact]
    public void PlanShake_Prune_WritesOverflowAndIncrementsIndex()
    {
        using var temp = new TempOverflow();
        var big = new string('x', 9000); // ~2250 tokens > 2000
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", big),
        };
        var planner = CreatePlanner(temp);

        var entries = planner.PlanShake(messages, [], ShakeMode.All, protectRecentTokens: 0);

        var entry = Assert.Single(entries);
        Assert.Equal("prune", entry.Kind);
        Assert.Equal(["t1"], entry.TargetEventIds);
        Assert.Equal("local://0.log", entry.ReplacementRef);
        Assert.Equal("[Output stored at local://0.log - use read to retrieve]", entry.ReplacementText);
        Assert.Null(entry.DropPartKinds);
        Assert.Equal(TokenEstimator.EstimateMessage(messages[2]), entry.TokensBefore);
        Assert.True(entry.TokensAfter < entry.TokensBefore);
        Assert.True(temp.Store.TryRead("local://0.log", out var stored));
        Assert.Equal(big, stored);

        var secondMessages = new List<ChatMessage>
        {
            UserMessage("u2", "go"),
            AssistantToolUse("a2", "c2", "shell"),
            ToolMessage("t9", "c9", big),
        };
        var secondEntries = planner.PlanShake(secondMessages, [], ShakeMode.All, protectRecentTokens: 0);

        var second = Assert.Single(secondEntries);
        Assert.Equal("local://1.log", second.ReplacementRef);
        Assert.Equal(2, temp.Store.Count);
    }

    [Fact]
    public void PlanShake_All_OrdersElideThenPruneThenThinking()
    {
        using var temp = new TempOverflow();
        var big = new string('x', 9000);
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", "(no output)"),
            AssistantToolUse("a2", "c2", "shell"),
            ToolMessage("t2", "c2", big),
            AssistantText("a3", "final answer", thinking: new string('t', 50)),
        };

        var entries = CreatePlanner(temp).PlanShake(messages, [], ShakeMode.All, protectRecentTokens: 0);

        Assert.Equal(3, entries.Count);
        Assert.Equal("elide", entries[0].Kind);
        Assert.Equal(["t1"], entries[0].TargetEventIds);
        Assert.Equal("prune", entries[1].Kind);
        Assert.Equal(["t2"], entries[1].TargetEventIds);
        Assert.Equal("thinking", entries[2].Kind);
        Assert.Equal(["a3"], entries[2].TargetEventIds);
    }

    [Fact]
    public void PlanShake_Thinking_DropsCompletedTurnButSkipsAssistantWithToolUse()
    {
        using var temp = new TempOverflow();
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "question"),
            AssistantText("a1", "done", thinking: new string('t', 200)),
            AssistantToolUse("a2", "c1", "shell", thinking: new string('l', 200)),
            ToolMessage("t1", "c1", new string('x', 200)),
        };

        var entries = CreatePlanner(temp).PlanShake(messages, [], ShakeMode.Thinking, protectRecentTokens: 0);

        var entry = Assert.Single(entries);
        Assert.Equal("thinking", entry.Kind);
        Assert.Equal(["a1"], entry.TargetEventIds);
        Assert.Null(entry.ReplacementText);
        Assert.Null(entry.ReplacementRef);
        Assert.Equal(["thinking"], entry.DropPartKinds);
        var expectedAfter = TokenEstimator.EstimateMessage(
            new ChatMessage("a1", ChatRole.Assistant, [new TextPart("done")]));
        Assert.Equal(expectedAfter, entry.TokensAfter);
        Assert.True(entry.TokensAfter < entry.TokensBefore);
    }

    [Fact]
    public void PlanShake_Images_DropsUserAndToolImagesButNotAssistantImages()
    {
        using var temp = new TempOverflow();
        var image = new ImagePart("image/png", [1, 2, 3]);
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "look", image),
            new("a1", ChatRole.Assistant, [new ImagePart("image/png", [9])]),
            ToolMessage("t1", "c1", "shown", images: image),
        };

        var entries = CreatePlanner(temp).PlanShake(messages, [], ShakeMode.Images, protectRecentTokens: 0);

        Assert.Equal(2, entries.Count);
        Assert.All(entries, e =>
        {
            Assert.Equal("images", e.Kind);
            Assert.Null(e.ReplacementText);
            Assert.Null(e.ReplacementRef);
            Assert.Equal(["image"], e.DropPartKinds);
        });
        Assert.Equal(["u1"], entries[0].TargetEventIds);
        Assert.Equal(["t1"], entries[1].TargetEventIds);
        Assert.Equal(TokenEstimator.EstimateMessage(messages[0]), entries[0].TokensBefore);
        Assert.Equal(TokenEstimator.EstimateMessage(messages[2]), entries[1].TokensBefore);
        Assert.Equal(1024, entries[0].TokensBefore - entries[0].TokensAfter);
        Assert.Equal(1024, entries[1].TokensBefore - entries[1].TokensAfter);
    }

    [Fact]
    public void PlanShake_RespectsRecentProtection()
    {
        using var temp = new TempOverflow();
        var big = new string('x', 9000); // ~2250 tokens
        var protectedMessages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", big),
        };

        Assert.Empty(CreatePlanner(temp).PlanShake(protectedMessages, [], ShakeMode.All, protectRecentTokens: 20000));

        var recentFiller = new string('f', 80_000); // ~20000 tokens
        var olderMessages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", big),
            UserMessage("recent", recentFiller),
        };

        var entries = CreatePlanner(temp).PlanShake(olderMessages, [], ShakeMode.All, protectRecentTokens: 20000);
        var entry = Assert.Single(entries);
        Assert.Equal("prune", entry.Kind);
        Assert.Equal(["t1"], entry.TargetEventIds);
    }

    [Fact]
    public void PlanShake_ExistingReductionsPreventOverlap()
    {
        using var temp = new TempOverflow();
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", new string('x', 9000)),
            AssistantText("a2", "answer", thinking: new string('t', 50)),
        };
        var planner = CreatePlanner(temp);

        var first = planner.PlanShake(messages, [], ShakeMode.All, protectRecentTokens: 0);
        Assert.Equal(2, first.Count);
        Assert.Equal(1, temp.Store.Count);

        var second = planner.PlanShake(messages, first, ShakeMode.All, protectRecentTokens: 0);

        Assert.Empty(second);
        Assert.Equal(1, temp.Store.Count);
    }

    [Fact]
    public void PlanAuto_ProtectsRecent40k()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var big = new string('x', 120_000); // ~30000 tokens
        var filler = new string('f', 160_000); // ~40000 tokens

        var protectedMessages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", big),
        };
        Assert.Empty(planner.PlanAuto(protectedMessages, [], contextWindow: 200_000, nearLimit: true));

        var unprotectedMessages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", big),
            UserMessage("recent", filler),
        };
        var entries = planner.PlanAuto(unprotectedMessages, [], contextWindow: 200_000, nearLimit: true);

        var entry = Assert.Single(entries);
        Assert.Equal("prune", entry.Kind);
        Assert.Equal(["t1"], entry.TargetEventIds);
        Assert.True(entry.TokensBefore - entry.TokensAfter >= 20_000);
        Assert.Equal("local://0.log", entry.ReplacementRef);
    }

    [Fact]
    public void PlanAuto_Uses40kProtectionWhereManualShakeUses20k()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var bigTool = new string('x', 100_000); // ~25000 tokens
        var recent = new string('f', 88_000); // ~22000 tokens
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", bigTool),
            UserMessage("recent", recent),
        };

        Assert.Empty(planner.PlanAuto(messages, [], contextWindow: 200_000, nearLimit: true));
        var shaken = planner.PlanShake(messages, [], ShakeMode.All, protectRecentTokens: 20000);
        Assert.Single(shaken, e => e.TargetEventIds.Contains("t1"));
    }

    [Fact]
    public void PlanAuto_BelowMinSavings_ReturnsEmptyWithoutSpilling()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var medium = new string('x', 28_000); // ~7000 tokens; below the 8k savings minimum
        var filler = new string('f', 160_000); // ~40000 tokens
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", medium),
            UserMessage("recent", filler),
        };

        var entries = planner.PlanAuto(messages, [], contextWindow: 200_000, nearLimit: true);

        Assert.Empty(entries);
        Assert.Equal(0, temp.Store.Count);
    }

    [Fact]
    public void PlanAuto_RespectsConfiguredProtectRecentAndMinSavings()
    {
        using var temp = new TempOverflow();
        var big = new string('x', 120_000); // ~30000 tokens tool output
        var filler = new string('f', 160_000); // ~40000 tokens
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", big),
            UserMessage("recent", filler),
        };

        Assert.Single(CreatePlanner(temp).PlanAuto(messages, [], contextWindow: 200_000, nearLimit: true));

        var protectAll = new WaitConfig
        {
            Context = new ContextConfig { Reduction = new ReductionConfig { ProtectRecentTokens = 1_000_000 } },
        };
        Assert.Empty(CreatePlanner(temp, protectAll).PlanAuto(messages, [], contextWindow: 200_000, nearLimit: true));

        var highSavings = new WaitConfig
        {
            Context = new ContextConfig { Reduction = new ReductionConfig { ProtectRecentTokens = 0, MinSavingTokens = 1_000_000 } },
        };
        Assert.Empty(CreatePlanner(temp, highSavings).PlanAuto(messages, [], contextWindow: 200_000, nearLimit: true));
    }

    [Fact]
    public void PlanAuto_SkipsProtectedToolsSmallResultsAndUnrelatedToolsWork()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var filler = new string('f', 160_000); // ~40000 tokens
        var big = new string('A', 90_000); // ~22500 tokens
        var messages = new List<ChatMessage>
        {
            UserMessage("u0", "tasks"),
            AssistantToolUse("a1", "c1", "ask"),
            ToolMessage("t1", "c1", big),
            AssistantToolUse("a2", "c2", "question"),
            ToolMessage("t2", "c2", big),
            AssistantToolUse("a3", "c3", "skill_lookup"),
            ToolMessage("t3", "c3", big),
            AssistantToolUse("a4", "c4", "read", """{"path":"src/a.cs"}"""),
            ToolMessage("t4", "c4", "small result text"),
            AssistantToolUse("a5", "c5", "read", """{"path":"src/a.cs"}"""),
            ToolMessage("t5", "c5", "newer read result"),
            AssistantToolUse("a6", "c6", "shell"),
            ToolMessage("t6", "c6", big),
            UserMessage("recent", filler),
        };

        var entries = planner.PlanAuto(messages, [], contextWindow: 200_000, nearLimit: true);

        var entry = Assert.Single(entries);
        Assert.Equal("prune", entry.Kind);
        Assert.Equal(["t6"], entry.TargetEventIds);
    }

    [Fact]
    public void PlanAuto_DropsCompletedThinkingButSkipsToolLoopThinking()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var filler = new string('f', 160_000); // ~40000 tokens
        var thinking = new string('t', 100_000); // ~25000 tokens
        var messages = new List<ChatMessage>
        {
            UserMessage("u0", "go"),
            AssistantText("a1", "answer", thinking),
            AssistantToolUse("a2", "c1", "shell", thinking: "loop thinking " + new string('l', 50)),
            ToolMessage("t1", "c1", "ok"),
            UserMessage("recent", filler),
        };

        var entries = planner.PlanAuto(messages, [], contextWindow: 200_000, nearLimit: true);

        var entry = Assert.Single(entries);
        Assert.Equal("thinking", entry.Kind);
        Assert.Equal(["a1"], entry.TargetEventIds);
        Assert.Equal(["thinking"], entry.DropPartKinds);
        Assert.Null(entry.ReplacementText);
    }

    [Fact]
    public void PlanAuto_ExistingReductionsPreventOverlap()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var filler = new string('f', 160_000);
        var big = new string('A', 90_000);
        var messages = new List<ChatMessage>
        {
            UserMessage("u0", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", big),
            UserMessage("recent", filler),
        };

        var first = planner.PlanAuto(messages, [], contextWindow: 200_000, nearLimit: true);
        Assert.Single(first);

        var second = planner.PlanAuto(messages, first, contextWindow: 200_000, nearLimit: true);

        Assert.Empty(second);
        Assert.Equal(1, temp.Store.Count);
    }

    [Fact]
    public void PlanImageEviction_EvictsOldestInStepBatchesAndSkipsCovered()
    {
        using var temp = new TempOverflow();
        var config = new WaitConfig { Images = new ImagesConfig { EvictionStep = 0.25 } };
        var planner = CreatePlanner(temp, config);
        var messages = Enumerable.Range(0, 4)
            .Select(i => UserMessage($"m{i}", $"text {i}", new ImagePart("image/png", [1, 2], $"local://{i}.png")))
            .ToList();
        var existing = new[]
        {
            new ReductionEntry("red-existing", "images", ["m0"], null, null, ["image"], 10, 2, 1),
        };

        // maxImages=2, step=0.25 => keep = 2 - ceil(0.5) = 1, evict oldest 3 (m0..m2), m0 already covered.
        var entries = planner.PlanImageEviction(messages, existing, maxImages: 2);

        Assert.Equal(2, entries.Count);
        Assert.Equal(["m1"], entries[0].TargetEventIds);
        Assert.Equal(["m2"], entries[1].TargetEventIds);
        foreach (var entry in entries)
        {
            Assert.StartsWith("red-", entry.Id);
            Assert.Equal("images", entry.Kind);
            Assert.Null(entry.ReplacementText);
            Assert.Null(entry.ReplacementRef);
            Assert.Equal(["image:0"], entry.DropPartKinds);
            Assert.Equal(1024, entry.TokensBefore - entry.TokensAfter);
        }

        var message = messages[1];
        Assert.Equal(TokenEstimator.EstimateMessage(message), entries[0].TokensBefore);
        Assert.NotEqual(entries[0].Id, entries[1].Id);
    }

    [Fact]
    public void PlanImageEviction_SingleMessage9Images_KeepsRecentSixByOriginalIndex()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var images = Enumerable.Range(0, 9)
            .Select(i => new ImagePart("image/png", [(byte)(i + 1)]))
            .ToArray();
        var messages = new List<ChatMessage> { UserMessage("u1", "look", images) };

        var entries = planner.PlanImageEviction(messages, [], maxImages: 8);

        var entry = Assert.Single(entries);
        Assert.Equal(["u1"], entry.TargetEventIds);
        Assert.Equal("images", entry.Kind);
        Assert.Equal(["image:0", "image:1", "image:2"], entry.DropPartKinds);
        Assert.True(entry.TokensAfter < entry.TokensBefore);

        var applied = ReductionReplayer.Apply(messages, entries);
        var kept = applied[0].Parts.OfType<ImagePart>().Select(p => p.Data![0]).ToArray();
        Assert.Equal([4, 5, 6, 7, 8, 9], kept);
        Assert.Equal("look", Assert.IsType<TextPart>(applied[0].Parts[0]).Text);
    }

    [Fact]
    public void PlanImageEviction_SpreadAcrossMessages_EvictsOldestAttachmentsInOrder()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var messages = new List<ChatMessage>
        {
            UserMessage("m1", "one", new ImagePart("image/png", [1]), new ImagePart("image/png", [2])),
            UserMessage("m2", "two", new ImagePart("image/png", [3]), new ImagePart("image/png", [4])),
            UserMessage(
                "m3",
                "three",
                Enumerable.Range(5, 5).Select(i => new ImagePart("image/png", [(byte)i])).ToArray()),
        };

        var entries = planner.PlanImageEviction(messages, [], maxImages: 8);

        Assert.Equal(2, entries.Count);
        Assert.Equal(["m1"], entries[0].TargetEventIds);
        Assert.Equal(["image:0", "image:1"], entries[0].DropPartKinds);
        Assert.Equal(["m2"], entries[1].TargetEventIds);
        Assert.Equal(["image:0"], entries[1].DropPartKinds);

        var applied = ReductionReplayer.Apply(messages, entries);
        Assert.Equal([4], applied[1].Parts.OfType<ImagePart>().Select(p => (int)p.Data![0]));
        Assert.Equal(5, applied[2].Parts.OfType<ImagePart>().Count());
        Assert.Equal("three", Assert.IsType<TextPart>(applied[2].Parts[0]).Text);
    }

    [Fact]
    public void PlanImageEviction_DuplicateBlobOccurrences_AreDistinctAndToolContentPreserved()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var tool = ToolMessage(
            "t1",
            "c1",
            "tool text",
            images: Enumerable.Range(0, 9)
                .Select(i => new ImagePart("image/png", [7], $"blob-{i}"))
                .ToArray());

        var entries = planner.PlanImageEviction([tool], [], maxImages: 8);

        var entry = Assert.Single(entries);
        Assert.Equal(["image:0", "image:1", "image:2"], entry.DropPartKinds);
        var applied = ReductionReplayer.Apply([tool], entries);
        var part = Assert.IsType<ToolResultPart>(Assert.Single(applied[0].Parts));
        Assert.Equal("tool text", part.Content);
        Assert.Equal(
            ["blob-3", "blob-4", "blob-5", "blob-6", "blob-7", "blob-8"],
            part.Images!.Select(i => i.Ref ?? string.Empty).ToArray());
    }

    [Fact]
    public void PlanImageEviction_TwoConsecutiveRounds_KeepStableOriginalIndexes()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var first = UserMessage(
            "u1",
            "first",
            Enumerable.Range(1, 9).Select(i => new ImagePart("image/png", [(byte)i])).ToArray());
        var raw = new List<ChatMessage> { first };
        var reductions = new List<ReductionEntry>(planner.PlanImageEviction(raw, [], maxImages: 8));
        Assert.Single(reductions);

        var extra = UserMessage(
            "u2",
            "second",
            Enumerable.Range(10, 5).Select(i => new ImagePart("image/png", [(byte)i])).ToArray());
        raw.Add(extra);
        var view = ReductionReplayer.Apply(raw, reductions);
        var secondRound = planner.PlanImageEviction(view, reductions, maxImages: 8, rawMessages: raw);

        var entry = Assert.Single(secondRound);
        Assert.Equal(["u1"], entry.TargetEventIds);
        Assert.Equal(["image:3", "image:4", "image:5", "image:6", "image:7"], entry.DropPartKinds);

        reductions.AddRange(secondRound);
        var final = ReductionReplayer.Apply(raw, reductions);
        Assert.Equal([9], final[0].Parts.OfType<ImagePart>().Select(p => (int)p.Data![0]));
        Assert.Equal([10, 11, 12, 13, 14], final[1].Parts.OfType<ImagePart>().Select(p => (int)p.Data![0]));
        Assert.Equal("second", Assert.IsType<TextPart>(final[1].Parts[0]).Text);
    }

    [Fact]
    public void PlanImageEviction_MaxImagesZero_EvictsAllAttachmentsButKeepsText()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "keep me", new ImagePart("image/png", [1]), new ImagePart("image/png", [2])),
        };

        var entries = planner.PlanImageEviction(messages, [], maxImages: 0);

        var entry = Assert.Single(entries);
        Assert.Equal(["image:0", "image:1"], entry.DropPartKinds);
        var applied = ReductionReplayer.Apply(messages, entries);
        Assert.Empty(applied[0].Parts.OfType<ImagePart>());
        Assert.Equal("keep me", Assert.IsType<TextPart>(Assert.Single(applied[0].Parts)).Text);
    }

    [Fact]
    public void PlanShake_Elide_FoldsOversizedToolArguments()
    {
        using var temp = new TempOverflow();
        var bigArgs = "{\"content\":\"" + new string('x', 2400) + "\"}";
        var smallArgs = "{\"path\":\"a.txt\"}";
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "write", bigArgs),
            ToolMessage("t1", "c1", "write completed successfully"),
            AssistantToolUse("a2", "c2", "read", smallArgs),
            ToolMessage("t2", "c2", "read completed successfully"),
        };

        var entries = CreatePlanner(temp).PlanShake(messages, [], ShakeMode.Elide, protectRecentTokens: 0);

        var entry = Assert.Single(entries);
        Assert.Equal("toolArgs", entry.Kind);
        Assert.Equal(["a1"], entry.TargetEventIds);
        Assert.Equal(["toolArguments"], entry.DropPartKinds);
        Assert.Equal(TokenEstimator.EstimateMessage(messages[1]), entry.TokensBefore);
        Assert.True(entry.TokensAfter < entry.TokensBefore);

        var applied = ReductionReplayer.Apply(messages, entries);
        var use = applied[1].Parts.OfType<ToolUsePart>().Single();
        Assert.Equal($"{{\"_omittedBytes\":{System.Text.Encoding.UTF8.GetByteCount(bigArgs)}}}", use.ArgumentsJson);
        using (var json = System.Text.Json.JsonDocument.Parse(use.ArgumentsJson))
        {
            Assert.Equal(System.Text.Encoding.UTF8.GetByteCount(bigArgs), json.RootElement.GetProperty("_omittedBytes").GetInt32());
        }
        // Small arguments in the other message stay intact.
        Assert.Equal(smallArgs, applied[3].Parts.OfType<ToolUsePart>().Single().ArgumentsJson);
    }

    [Fact]
    public void PlanShake_Elide_FoldsLargeFencedCodeBlockKeepingHeadAndTail()
    {
        using var temp = new TempOverflow();
        var block = "```csharp\n" + new string('x', 6000) + "\n```";
        var content = "before\n" + block + "\nafter";
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "read"),
            ToolMessage("t1", "c1", content),
        };

        var entries = CreatePlanner(temp).PlanShake(messages, [], ShakeMode.Elide, protectRecentTokens: 0);

        var entry = Assert.Single(entries);
        Assert.Equal("fence", entry.Kind);
        Assert.Equal(["t1"], entry.TargetEventIds);
        Assert.NotNull(entry.ReplacementText);
        Assert.StartsWith("before\n```csharp\n", entry.ReplacementText);
        Assert.EndsWith("\n```\nafter", entry.ReplacementText);
        Assert.Contains("bytes elided …]", entry.ReplacementText);
        Assert.Contains("[… 4015 bytes elided …]", entry.ReplacementText);
        Assert.True(entry.TokensAfter < entry.TokensBefore);
        Assert.DoesNotContain(new string('x', 3000), entry.ReplacementText);
    }

    [Fact]
    public void PlanShake_Elide_LeavesSmallFenceUntouched()
    {
        using var temp = new TempOverflow();
        var content = "```\n" + new string('x', 100) + "\n```";
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "read"),
            ToolMessage("t1", "c1", content),
        };

        Assert.Empty(CreatePlanner(temp).PlanShake(messages, [], ShakeMode.Elide, protectRecentTokens: 0));
    }

    [Fact]
    public void PlanAuto_OrdersLeastRelevantMessagesFirst()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var related = "database migration " + new string('r', 40_000); // ~10000 tokens
        var unrelated = new string('u', 36_000); // ~9000 tokens
        var filler = new string('f', 160_000); // ~40000 tokens recent, carries the user terms
        var messages = new List<ChatMessage>
        {
            UserMessage("u0", "help with database migration"),
            AssistantToolUse("a1", "c1", "read"),
            ToolMessage("t1", "c1", related),
            AssistantToolUse("a2", "c2", "shell"),
            ToolMessage("t2", "c2", unrelated),
            UserMessage("recent", "database migration " + filler),
        };

        var entries = planner.PlanAuto(messages, [], contextWindow: 200_000, nearLimit: true);

        Assert.Equal(2, entries.Count);
        // The newer unrelated result is less relevant than the older database one, so it is rewritten first.
        Assert.Equal(["t2"], entries[0].TargetEventIds);
        Assert.Equal(["t1"], entries[1].TargetEventIds);
    }

    [Fact]
    public void PlanShake_ProtectPresets_16kProtectsMoreThan4k()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var bigTool = new string('x', 40_000); // ~10000 tokens
        var recent = new string('f', 40_000); // ~10000 tokens
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go"),
            AssistantToolUse("a1", "c1", "shell"),
            ToolMessage("t1", "c1", bigTool),
            UserMessage("recent", recent),
        };

        Assert.Empty(planner.PlanShake(messages, [], ShakeMode.All, protectRecentTokens: 16000));
        var entries = planner.PlanShake(messages, [], ShakeMode.All, protectRecentTokens: 4000);
        var entry = Assert.Single(entries);
        Assert.Equal(["t1"], entry.TargetEventIds);
    }

    [Fact]
    public void PlanShake_SkipsSkillResourceResults()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var big = new string('s', 90_000);
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "load skill"),
            AssistantToolUse("a1", "c1", "read", """{"path":"skill://alpha"}"""),
            ToolMessage("t1", "c1", "<!-- skill:alpha -->\n" + big),
            AssistantToolUse("a2", "c2", "read", """{"path":"docs/big.txt"}"""),
            ToolMessage("t2", "c2", "<!-- skill:beta -->\n" + big),
        };

        Assert.Empty(planner.PlanShake(messages, [], ShakeMode.All, protectRecentTokens: 0));
        Assert.Empty(planner.PlanShake(messages, [], ShakeMode.Elide, protectRecentTokens: 0));
    }

    [Fact]
    public void PlanAuto_ExistingReduction_CoversOnlyItsTargetKind()
    {
        using var temp = new TempOverflow();
        var big = new string('x', 40_000);
        var messages = new List<ChatMessage>
        {
            UserMessage("u1", "go", new ImagePart("image/png", [1, 2], "local://u.png")),
            AssistantToolUse("a1", "c1", "shell", thinking: new string('t', 200)),
            ToolMessage("t1", "c1", big),
            UserMessage("u2", "recent filler " + new string('f', 160_000)),
        };
        var existing = new[]
        {
            new ReductionEntry("red-images", "images", ["u1"], null, null, ["image"], 10, 2, 1),
            new ReductionEntry("red-thinking", "thinking", ["a1"], null, null, ["thinking"], 100, 2, 2),
        };

        var entries = CreatePlanner(temp).PlanAuto(messages, existing, contextWindow: 200_000, nearLimit: true);

        // Existing images/thinking reductions must not mask a later prune on the same messages.
        Assert.Contains(entries, e => e.Kind == "prune" && e.TargetEventIds.SequenceEqual(["t1"]));
    }

    [Fact]
    public void PlanImageEviction_WithinLimit_ReturnsEmpty()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var messages = new List<ChatMessage>
        {
            UserMessage("m0", "one", new ImagePart("image/png", [1])),
            UserMessage("m1", "two", new ImagePart("image/png", [2])),
        };

        Assert.Empty(planner.PlanImageEviction(messages, [], maxImages: 4));
    }

    [Fact]
    public void ComputeAutoPlan_200Messages_LinearAndDeterministic()
    {
        using var temp = new TempOverflow();
        var planner = CreatePlanner(temp);
        var payload = new string('t', 4000);
        var messages = new List<ChatMessage>
        {
            UserMessage("u0", "help with database migration"),
        };
        for (var i = 0; i < 100; i++)
        {
            messages.Add(AssistantToolUse($"a{i}", $"c{i}", i % 2 == 0 ? "shell" : "read", """{"path":"src/a.cs"}"""));
            if (i < 99)
            {
                messages.Add(ToolMessage($"t{i}", $"c{i}", (i % 2 == 0 ? "database migration " : "unrelated output ") + payload));
            }
        }

        Assert.Equal(200, messages.Count);

        // Warm up static/JIT paths; then measure and verify repeatable results.
        _ = planner.ComputeAutoPlan(messages, [], contextWindow: 200_000, nearLimit: true);
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var first = planner.ComputeAutoPlan(messages, [], contextWindow: 200_000, nearLimit: true);
        stopwatch.Stop();
        var second = planner.ComputeAutoPlan(messages, [], contextWindow: 200_000, nearLimit: true);

        Assert.NotEmpty(first.Entries);
        Assert.True(stopwatch.ElapsedMilliseconds < 2000, $"ComputeAutoPlan 200 messages took {stopwatch.ElapsedMilliseconds} ms");
        Assert.Equal(
            first.Entries.Select(static e => (e.Kind, e.TargetEventIds[0], e.TokensBefore, e.TokensAfter)).ToArray(),
            second.Entries.Select(static e => (e.Kind, e.TargetEventIds[0], e.TokensBefore, e.TokensAfter)).ToArray());
        Assert.All(first.Entries, static e => Assert.Single(e.TargetEventIds));
    }
}
