using System.Text.Json;
using Wait.Cli.Cli;
using Wait.Cli.Session;
using Xunit;

namespace Wait.Tests.Cli;

public sealed class SessionCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "w8-session-cli-" + Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private string SessionsRoot => Path.Combine(_root, "sessions");

    private string Cwd(string name)
    {
        var dir = Path.Combine(_root, "work", name);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string CreateSession(string cwd, string id, Action<SessionStore>? append = null)
    {
        Directory.CreateDirectory(cwd);
        using var store = SessionStore.Create(SessionsRoot, cwd, sessionId: id, model: "fake/model");
        if (append is null)
        {
            store.AppendUserMessage("hello");
        }
        else
        {
            append(store);
        }

        return store.FilePath;
    }

    private static (int Exit, string Out, string Err) Run(
        string[] args,
        TextReader? stdin = null,
        bool? interactive = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = SessionCommand.Run(args, output, error, stdin, interactive);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public void Help_UnknownSubcommand_AndUsageErrors()
    {
        // SessionCommand receives args after "session" from Program.
        var helpDirect = Run(["--help"]);
        Assert.Equal(0, helpDirect.Exit);
        Assert.Contains("Usage:", helpDirect.Out);
        Assert.Contains("w8 session list", helpDirect.Out);

        var none = Run([]);
        Assert.Equal(2, none.Exit);
        Assert.Contains("Usage:", none.Err);

        var unknown = Run(["nope"]);
        Assert.Equal(2, unknown.Exit);
        Assert.Contains("Unknown session subcommand", unknown.Err);

        Assert.Equal(2, Run(["list", "--bogus"]).Exit);
        Assert.Equal(2, Run(["list", "--root", SessionsRoot, "--limit", "0"]).Exit);
        Assert.Equal(2, Run(["list", "--root", SessionsRoot, "--limit", "abc"]).Exit);
        Assert.Equal(2, Run(["show"]).Exit);
        Assert.Equal(2, Run(["export"]).Exit);
        Assert.Equal(2, Run(["rename"]).Exit);
        Assert.Equal(2, Run(["rm"]).Exit);
        Assert.Equal(2, Run(["search"]).Exit);
    }

    [Fact]
    public void List_JsonTableAndFilters()
    {
        var cwdA = Cwd("list-a");
        var cwdB = Cwd("list-b");
        var fileA = CreateSession(cwdA, "s-a", store =>
        {
            store.AppendTitleChange("Title A", "manual");
            store.AppendUserMessage("hello a");
        });
        var fileB = CreateSession(cwdB, "s-b", store => store.AppendUserMessage("hello b"));
        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(fileA, now);
        File.SetLastWriteTimeUtc(fileB, now.AddHours(-1));

        var json = Run(["list", "--json", "--root", SessionsRoot]);
        Assert.Equal(0, json.Exit);
        Assert.True(string.IsNullOrEmpty(json.Err));
        using (var doc = JsonDocument.Parse(json.Out))
        {
            var root = doc.RootElement;
            Assert.Equal(Path.GetFullPath(SessionsRoot), root.GetProperty("root").GetString());
            var sessions = root.GetProperty("sessions");
            Assert.Equal(2, sessions.GetArrayLength());
            var first = sessions[0];
            Assert.Equal("s-a", first.GetProperty("id").GetString());
            Assert.Equal("Title A", first.GetProperty("title").GetString());
            Assert.Equal(Path.GetFullPath(cwdA), first.GetProperty("cwd").GetString());
            Assert.Equal("fake/model", first.GetProperty("model").GetString());
            Assert.Equal("s-b", sessions[1].GetProperty("id").GetString());
            Assert.False(first.GetProperty("locked").GetBoolean());
            Assert.True(first.GetProperty("sizeBytes").GetInt64() > 0);
            Assert.True(first.GetProperty("messageCount").GetInt32() >= 1);
            Assert.False(string.IsNullOrEmpty(first.GetProperty("createdAt").GetString()));
            Assert.False(string.IsNullOrEmpty(first.GetProperty("updatedAt").GetString()));
        }

        var table = Run(["list", "--root", SessionsRoot]);
        Assert.Equal(0, table.Exit);
        Assert.Contains("ID\tTITLE\tCWD", table.Out);
        Assert.Contains("s-a", table.Out);
        Assert.Contains("Title A", table.Out);
        Assert.Contains("s-b", table.Out);

        var byCwd = Run(["list", "--json", "--root", SessionsRoot, "--cwd", cwdA]);
        using (var doc = JsonDocument.Parse(byCwd.Out))
        {
            var sessions = doc.RootElement.GetProperty("sessions");
            Assert.Equal(1, sessions.GetArrayLength());
            Assert.Equal("s-a", sessions[0].GetProperty("id").GetString());
        }

        var limited = Run(["list", "--json", "--root", SessionsRoot, "--limit", "1"]);
        using (var doc = JsonDocument.Parse(limited.Out))
        {
            var sessions = doc.RootElement.GetProperty("sessions");
            Assert.Equal(1, sessions.GetArrayLength());
            Assert.Equal("s-a", sessions[0].GetProperty("id").GetString());
        }

        var empty = Run(["list", "--json", "--root", Path.Combine(_root, "missing-root")]);
        Assert.Equal(0, empty.Exit);
        using (var doc = JsonDocument.Parse(empty.Out))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("sessions").GetArrayLength());
        }
    }

    [Fact]
    public void ToolCallStats_ShowAndList_CountByToolAndKind()
    {
        var cwd = Cwd("stats");
        CreateSession(cwd, "s-stats", store =>
        {
            store.AppendUserMessage("do work");
            store.AppendAssistantMessage(
                null,
                toolCalls:
                [
                    new SessionToolCall { CallId = "c1", Name = "read", ArgumentsJson = "{\"path\":\"a.cs\"}" },
                    new SessionToolCall { CallId = "c2", Name = "read", ArgumentsJson = "{\"path\":\"b.cs\"}" },
                    new SessionToolCall { CallId = "c3", Name = "write", ArgumentsJson = "{\"path\":\"c.cs\"}" },
                    new SessionToolCall { CallId = "c4", Name = "shell", ArgumentsJson = "{\"command\":\"dir\"}" },
                    new SessionToolCall { CallId = "c5", Name = "server/tool_x", ArgumentsJson = "{}" },
                ],
                stopReason: "tool_use");
            store.AppendToolResult("c1", "read", "ok");
            store.AppendAssistantMessage("all done", stopReason: "stop");
        });

        var showJson = Run(["show", "s-stats", "--json", "--root", SessionsRoot]);
        Assert.Equal(0, showJson.Exit);
        using (var doc = JsonDocument.Parse(showJson.Out))
        {
            var stats = doc.RootElement.GetProperty("toolCalls");
            Assert.Equal(5, stats.GetProperty("total").GetInt32());
            var byTool = stats.GetProperty("byTool").EnumerateArray()
                .ToDictionary(x => x.GetProperty("name").GetString()!, x => x.GetProperty("count").GetInt32());
            Assert.Equal(2, byTool["read"]);
            Assert.Equal(1, byTool["write"]);
            Assert.Equal(1, byTool["shell"]);
            Assert.Equal(1, byTool["server/tool_x"]);
            var byKind = stats.GetProperty("byKind").EnumerateArray()
                .ToDictionary(x => x.GetProperty("name").GetString()!, x => x.GetProperty("count").GetInt32());
            Assert.Equal(2, byKind["read"]);
            Assert.Equal(1, byKind["edit"]);
            Assert.Equal(1, byKind["execute"]);
            Assert.Equal(1, byKind["other"]);
            Assert.Equal("read", stats.GetProperty("byTool")[0].GetProperty("name").GetString());
        }

        // Breakdown covers the whole session even when --limit trims the shown entries.
        var showLimitedJson = Run(["show", "s-stats", "--json", "--limit", "1", "--root", SessionsRoot]);
        Assert.Equal(0, showLimitedJson.Exit);
        using (var doc = JsonDocument.Parse(showLimitedJson.Out))
        {
            Assert.Equal(5, doc.RootElement.GetProperty("toolCalls").GetProperty("total").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("entries").GetArrayLength());
        }

        var human = Run(["show", "s-stats", "--root", SessionsRoot]);
        Assert.Equal(0, human.Exit);
        Assert.Contains("ToolCalls: 5 (read 2, server/tool_x 1, shell 1, write 1)", human.Out);
        Assert.Contains("ToolKinds: read 2, edit 1, execute 1, other 1", human.Out);

        var listJson = Run(["list", "--json", "--root", SessionsRoot, "--cwd", cwd]);
        Assert.Equal(0, listJson.Exit);
        using (var doc = JsonDocument.Parse(listJson.Out))
        {
            var sessions = doc.RootElement.GetProperty("sessions");
            Assert.Equal(1, sessions.GetArrayLength());
            var stats = sessions[0].GetProperty("toolCalls");
            Assert.Equal(5, stats.GetProperty("total").GetInt32());
            Assert.Equal(2, stats.GetProperty("byTool")[0].GetProperty("count").GetInt32());
        }

        var table = Run(["list", "--root", SessionsRoot, "--cwd", cwd]);
        Assert.Equal(0, table.Exit);
        Assert.Contains("ID\tTITLE\tCWD\tCREATED\tUPDATED\tMODEL\tMSGS\tTOOLS\tBYTES\tLOCKED", table.Out);
        var row = table.Out.Split('\n').First(line => line.StartsWith("s-stats\t", StringComparison.Ordinal));
        Assert.Equal("5", row.TrimEnd('\r').Split('\t')[7]);
    }

    [Fact]
    public void ToolCallStats_LegacyV1Session_CountsFlatToolCallsArray()
    {
        var cwd = Cwd("stats-v1");
        const string sessionId = "s-stats-v1";
        var file = CreateSession(cwd, sessionId);
        var lines = new List<string>
        {
            JsonSerializer.Serialize(new
            {
                type = "meta",
                id = "meta-1",
                timestamp = 1700000000000L,
                meta = new Dictionary<string, string>
                {
                    ["sessionId"] = sessionId,
                    ["cwd"] = cwd,
                    ["createdAt"] = "2026-01-02T03:04:05.000Z",
                },
            }),
            JsonSerializer.Serialize(new
            {
                type = "message",
                id = "a1",
                timestamp = 1700000000001L,
                role = "assistant",
                text = "working",
                toolCalls = new[]
                {
                    new { callId = "c1", name = "read", argumentsJson = "{}" },
                    new { callId = "c2", name = "edit", argumentsJson = "{}" },
                    new { callId = "c3", name = "edit", argumentsJson = "{}" },
                },
            }),
        };
        File.WriteAllLines(file, lines, new System.Text.UTF8Encoding(false));

        var show = Run(["show", sessionId, "--json", "--root", SessionsRoot]);
        Assert.Equal(0, show.Exit);
        using (var doc = JsonDocument.Parse(show.Out))
        {
            var stats = doc.RootElement.GetProperty("toolCalls");
            Assert.Equal(3, stats.GetProperty("total").GetInt32());
            Assert.Equal("edit", stats.GetProperty("byTool")[0].GetProperty("name").GetString());
            Assert.Equal(2, stats.GetProperty("byTool")[0].GetProperty("count").GetInt32());
        }

        var list = Run(["list", "--json", "--root", SessionsRoot, "--cwd", cwd]);
        Assert.Equal(0, list.Exit);
        using (var doc = JsonDocument.Parse(list.Out))
        {
            var stats = doc.RootElement.GetProperty("sessions")[0].GetProperty("toolCalls");
            Assert.Equal(3, stats.GetProperty("total").GetInt32());
            Assert.Equal(2, stats.GetProperty("byKind")[0].GetProperty("count").GetInt32());
        }
    }

    [Fact]
    public void Show_HumanJsonRawLimitWarningsAndMissing()
    {
        var cwd = Cwd("show");
        var file = CreateSession(cwd, "s-show", store =>
        {
            store.AppendUserMessage("hello show");
            store.AppendAssistantMessage("assistant show", stopReason: "stop");
        });

        var human = Run(["show", "s-show", "--root", SessionsRoot]);
        Assert.Equal(0, human.Exit);
        Assert.Contains("Session: s-show", human.Out);
        Assert.Contains("## message 1 [user]", human.Out);
        Assert.Contains("hello show", human.Out);
        Assert.Contains("assistant show", human.Out);

        var json = Run(["show", "s-show", "--json", "--root", SessionsRoot]);
        Assert.Equal(0, json.Exit);
        using (var doc = JsonDocument.Parse(json.Out))
        {
            var root = doc.RootElement;
            Assert.Equal("s-show", root.GetProperty("header").GetProperty("id").GetString());
            Assert.Equal(2, root.GetProperty("messageCount").GetInt32());
            Assert.True(root.GetProperty("sizeBytes").GetInt64() > 0);
            Assert.False(root.GetProperty("locked").GetBoolean());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("warnings").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("entries").ValueKind);
            Assert.Equal(2, root.GetProperty("entries").GetArrayLength());
        }

        var raw = Run(["show", "s-show", "--raw", "--root", SessionsRoot]);
        Assert.Equal(0, raw.Exit);
        Assert.Equal(File.ReadAllText(file), raw.Out);

        var limited = Run(["show", "s-show", "--root", SessionsRoot, "--limit", "1"]);
        Assert.Equal(0, limited.Exit);
        Assert.Contains("assistant show", limited.Out);
        Assert.DoesNotContain("hello show", limited.Out);

        File.AppendAllText(file, "not-json\n");
        var withBadLine = Run(["show", "s-show", "--json", "--root", SessionsRoot]);
        Assert.Equal(0, withBadLine.Exit);
        using (var doc = JsonDocument.Parse(withBadLine.Out))
        {
            var warnings = doc.RootElement.GetProperty("warnings");
            Assert.Equal(1, warnings.GetArrayLength());
            Assert.Contains("invalid JSON", warnings[0].GetString(), StringComparison.Ordinal);
            Assert.Equal(2, doc.RootElement.GetProperty("entries").GetArrayLength());
        }

        var humanBadLine = Run(["show", "s-show", "--root", SessionsRoot]);
        Assert.Equal(0, humanBadLine.Exit);
        Assert.Contains("Warnings: 1", humanBadLine.Out);

        var missing = Run(["show", "missing-id", "--root", SessionsRoot]);
        Assert.Equal(1, missing.Exit);
        Assert.Contains("Session not found", missing.Err);
    }

    [Fact]
    public void Export_JsonMarkdownAndOutputFile_DoesNotModifySource()
    {
        var cwd = Cwd("export");
        var file = CreateSession(cwd, "s-export", store =>
        {
            store.AppendUserMessage("export user");
            store.AppendAssistantMessage("export assistant", stopReason: "stop");
        });
        var sourceBefore = File.ReadAllText(file);

        var json = Run(["export", "s-export", "--root", SessionsRoot]);
        Assert.Equal(0, json.Exit);
        using (var doc = JsonDocument.Parse(json.Out))
        {
            var root = doc.RootElement;
            Assert.Equal("s-export", root.GetProperty("header").GetProperty("id").GetString());
            Assert.Equal(2, root.GetProperty("messages").GetArrayLength());
            Assert.Equal(JsonValueKind.Array, root.GetProperty("compactions").ValueKind);
            Assert.Equal(JsonValueKind.Array, root.GetProperty("reductions").ValueKind);
        }

        var markdown = Run(["export", "s-export", "--format", "markdown", "--root", SessionsRoot]);
        Assert.Equal(0, markdown.Exit);
        Assert.Contains("# s-export", markdown.Out);
        Assert.Contains("## User (message 1)", markdown.Out);
        Assert.Contains("export user", markdown.Out);
        Assert.Contains("## Assistant (message 2)", markdown.Out);

        Assert.Equal(2, Run(["export", "s-export", "--format", "yaml", "--root", SessionsRoot]).Exit);

        var outFile = Path.Combine(_root, "out", "export.json");
        var toFile = Run(["export", "s-export", "--output", outFile, "--root", SessionsRoot]);
        Assert.Equal(0, toFile.Exit);
        Assert.True(File.Exists(outFile));
        using (var doc = JsonDocument.Parse(File.ReadAllText(outFile)))
        {
            Assert.Equal("s-export", doc.RootElement.GetProperty("header").GetProperty("id").GetString());
        }

        Assert.Equal(sourceBefore, File.ReadAllText(file));

        var missing = Run(["export", "missing", "--root", SessionsRoot]);
        Assert.Equal(1, missing.Exit);
        Assert.Contains("Session not found", missing.Err);
    }

    [Fact]
    public void Rename_Rm_ConfirmAndPurge()
    {
        var cwd = Cwd("mutate");
        var file = CreateSession(cwd, "s-rename");

        var renamed = Run(["rename", "s-rename", "Nice", "Title", "--root", SessionsRoot]);
        Assert.Equal(0, renamed.Exit);
        Assert.Contains("Renamed session", renamed.Out);
        var shown = Run(["show", "s-rename", "--json", "--root", SessionsRoot]);
        using (var doc = JsonDocument.Parse(shown.Out))
        {
            Assert.Equal("Nice Title", doc.RootElement.GetProperty("header").GetProperty("title").GetString());
        }

        var emptyTitle = Run(["rename", "s-rename", "   ", "--root", SessionsRoot]);
        Assert.Equal(1, emptyTitle.Exit);
        Assert.Equal(1, Run(["rename", "missing", "Title", "--root", SessionsRoot]).Exit);

        var refused = Run(["rm", "s-rename", "--root", SessionsRoot], interactive: false);
        Assert.Equal(2, refused.Exit);
        Assert.Contains("--yes", refused.Err);
        Assert.True(File.Exists(file));

        var declined = Run(["rm", "s-rename", "--root", SessionsRoot], stdin: new StringReader("n\n"), interactive: true);
        Assert.Equal(1, declined.Exit);
        Assert.True(File.Exists(file));

        var accepted = Run(["rm", "s-rename", "--root", SessionsRoot], stdin: new StringReader("y\n"), interactive: true);
        Assert.Equal(0, accepted.Exit);
        Assert.False(File.Exists(file));
        Assert.True(Directory.Exists(Path.Combine(SessionsRoot, ".trash")));
        Assert.Contains(Directory.EnumerateDirectories(Path.Combine(SessionsRoot, ".trash")),
            dir => Path.GetFileName(dir).StartsWith("s-rename-", StringComparison.Ordinal));

        var purgeFile = CreateSession(cwd, "s-purge");
        var purged = Run(["rm", "s-purge", "--purge", "--yes", "--root", SessionsRoot]);
        Assert.Equal(0, purged.Exit);
        Assert.False(File.Exists(purgeFile));

        Assert.Equal(1, Run(["rm", "missing", "--yes", "--root", SessionsRoot]).Exit);
    }

    [Fact]
    public void Prune_DryRunJsonAndActualExecution()
    {
        var cwd = Cwd("prune");
        var oldFile = CreateSession(cwd, "s-old");
        var newFile = CreateSession(cwd, "s-new");
        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(oldFile, now.AddDays(-40));
        File.SetLastWriteTimeUtc(newFile, now);

        var dry = Run(["prune", "--dry-run", "--json", "--root", SessionsRoot, "--retention-days", "30"]);
        Assert.Equal(0, dry.Exit);
        using (var doc = JsonDocument.Parse(dry.Out))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("dryRun").GetBoolean());
            var actions = root.GetProperty("actions");
            Assert.Equal(1, actions.GetArrayLength());
            Assert.Equal("session", actions[0].GetProperty("kind").GetString());
            Assert.Equal("s-old", actions[0].GetProperty("target").GetString());
            Assert.Equal("retention", actions[0].GetProperty("reason").GetString());
            Assert.Equal(0, root.GetProperty("freedBytes").GetInt64());
            Assert.True(root.GetProperty("trashedBytes").GetInt64() > 0);
        }

        Assert.True(File.Exists(oldFile));

        var noYes = Run(["prune", "--json", "--root", SessionsRoot, "--retention-days", "30"], interactive: false);
        Assert.Equal(2, noYes.Exit);
        Assert.Contains("--yes", noYes.Err);
        Assert.True(File.Exists(oldFile));

        var actual = Run(["prune", "--json", "--yes", "--root", SessionsRoot, "--retention-days", "30"]);
        Assert.Equal(0, actual.Exit);
        using (var doc = JsonDocument.Parse(actual.Out))
        {
            var root = doc.RootElement;
            Assert.False(root.GetProperty("dryRun").GetBoolean());
            Assert.Equal(1, root.GetProperty("actions").GetArrayLength());
            Assert.Equal(0, root.GetProperty("freedBytes").GetInt64());
            Assert.True(root.GetProperty("trashedBytes").GetInt64() > 0);
        }

        Assert.False(File.Exists(oldFile));
        Assert.True(File.Exists(newFile));

        var empty = Run(["prune", "--dry-run", "--json", "--root", SessionsRoot, "--retention-days", "30"]);
        Assert.Equal(0, empty.Exit);
        using (var doc = JsonDocument.Parse(empty.Out))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("actions").GetArrayLength());
        }
    }

    [Fact]
    public void Check_JsonAndFix()
    {
        var cwd = Cwd("check");
        CreateSession(cwd, "s-healthy", store =>
        {
            store.AppendUserMessage("hello");
            store.AppendAssistantMessage("complete turn");
        });
        var corruptFile = CreateSession(cwd, "s-corrupt");
        File.AppendAllText(corruptFile, "not-json\n");

        var bad = Run(["check", "--json", "--root", SessionsRoot]);
        Assert.Equal(1, bad.Exit);
        using (var doc = JsonDocument.Parse(bad.Out))
        {
            var root = doc.RootElement;
            Assert.False(root.GetProperty("ok").GetBoolean());
            Assert.Equal(2, root.GetProperty("sessions").GetInt32());
            var issues = root.GetProperty("issues");
            Assert.Equal(1, issues.GetArrayLength());
            Assert.Equal("s-corrupt", issues[0].GetProperty("sessionId").GetString());
            Assert.Equal(3, issues[0].GetProperty("line").GetInt32());
            Assert.Contains("invalid JSON", issues[0].GetProperty("message").GetString(), StringComparison.Ordinal);
        }

        var fixedRun = Run(["check", "--fix", "--root", SessionsRoot]);
        Assert.Equal(1, fixedRun.Exit);
        Assert.Contains("moved to .corrupt", fixedRun.Out);
        Assert.False(File.Exists(corruptFile));
        Assert.True(Directory.Exists(Path.Combine(SessionsRoot, ".corrupt")));

        var clean = Run(["check", "--json", "--root", SessionsRoot]);
        Assert.Equal(0, clean.Exit);
        using (var doc = JsonDocument.Parse(clean.Out))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("sessions").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("issues").GetArrayLength());
        }
    }

    [Fact]
    public void Search_JsonAndHuman()
    {
        var cwd = Cwd("search");
        CreateSession(cwd, "s-search", store =>
        {
            store.AppendTitleChange("Searchable Title", "manual");
            store.AppendUserMessage("contains needle content");
        });

        var json = Run(["search", "needle", "--json", "--root", SessionsRoot]);
        Assert.Equal(0, json.Exit);
        using (var doc = JsonDocument.Parse(json.Out))
        {
            var root = doc.RootElement;
            Assert.Equal("needle", root.GetProperty("query").GetString());
            var hits = root.GetProperty("hits");
            Assert.Equal(1, hits.GetArrayLength());
            var hit = hits[0];
            Assert.Equal("s-search", hit.GetProperty("id").GetString());
            Assert.Equal("Searchable Title", hit.GetProperty("title").GetString());
            Assert.Equal(Path.GetFullPath(cwd), hit.GetProperty("cwd").GetString());
            Assert.Contains("needle", hit.GetProperty("snippet").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.True(hit.GetProperty("matchCount").GetInt32() >= 1);
            Assert.False(string.IsNullOrEmpty(hit.GetProperty("updatedAt").GetString()));
        }

        var human = Run(["search", "SEARCHABLE", "--root", SessionsRoot]);
        Assert.Equal(0, human.Exit);
        Assert.Contains("s-search", human.Out);
        Assert.Contains("Searchable Title", human.Out);

        var none = Run(["search", "no-such-query", "--json", "--root", SessionsRoot]);
        Assert.Equal(0, none.Exit);
        using (var doc = JsonDocument.Parse(none.Out))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("hits").GetArrayLength());
        }

        Assert.Equal(2, Run(["search", "--root", SessionsRoot]).Exit);
    }

    [Fact]
    public void PruneJson_WithoutYes_DoesNotPolluteStdoutWithPrompt()
    {
        var cwd = Cwd("prune-json");
        var oldFile = CreateSession(cwd, "s-old-json");
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-40));

        var result = Run(
            ["prune", "--json", "--root", SessionsRoot, "--retention-days", "30"],
            stdin: new StringReader("n\n"),
            interactive: true);

        Assert.Equal(2, result.Exit);
        Assert.Contains("--yes", result.Err);
        Assert.DoesNotContain("[y/N]", result.Out);
        using (var doc = JsonDocument.Parse(result.Out))
        {
            Assert.False(doc.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("actions").GetArrayLength());
        }

        Assert.True(File.Exists(oldFile));
    }

    [Fact]
    public void PruneInteractivePrompt_WritesToStderrNotStdout()
    {
        var cwd = Cwd("prune-prompt");
        var oldFile = CreateSession(cwd, "s-old-prompt");
        File.SetLastWriteTimeUtc(oldFile, DateTime.UtcNow.AddDays(-40));

        var result = Run(
            ["prune", "--root", SessionsRoot, "--retention-days", "30"],
            stdin: new StringReader("n\n"),
            interactive: true);

        Assert.Equal(1, result.Exit);
        Assert.Contains("[y/N]", result.Err);
        Assert.DoesNotContain("[y/N]", result.Out);
        Assert.True(File.Exists(oldFile));
    }

    [Fact]
    public void Export_AtomicWrite_LeavesNoTempFiles_AndOverwritesAtomically()
    {
        var cwd = Cwd("export-atomic");
        CreateSession(cwd, "s-atomic", store => store.AppendUserMessage("atomic content"));
        var outDir = Path.Combine(_root, "atomic-out");
        var outFile = Path.Combine(outDir, "export.json");

        var first = Run(["export", "s-atomic", "--output", outFile, "--root", SessionsRoot]);
        Assert.Equal(0, first.Exit);
        Assert.True(File.Exists(outFile));
        Assert.Empty(Directory.GetFiles(outDir, "*.tmp"));

        File.WriteAllText(outFile, "stale");
        var second = Run(["export", "s-atomic", "--output", outFile, "--root", SessionsRoot]);
        Assert.Equal(0, second.Exit);
        Assert.Contains("atomic content", File.ReadAllText(outFile));
        Assert.Empty(Directory.GetFiles(outDir, "*.tmp"));

        var destDir = Path.Combine(_root, "atomic-dir");
        Directory.CreateDirectory(destDir);
        var failed = Run(["export", "s-atomic", "--output", destDir, "--root", SessionsRoot]);
        Assert.Equal(1, failed.Exit);
        Assert.Contains("Failed to write export file", failed.Err);
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    [Fact]
    public void Search_SubcommandHelpFlag_IsNotHijackedByTopLevelHelp()
    {
        var cwd = Cwd("search-help");
        CreateSession(cwd, "s-help", store => store.AppendUserMessage("hello"));

        var result = Run(["search", "-h", "--json", "--root", SessionsRoot]);

        Assert.Equal(0, result.Exit);
        Assert.DoesNotContain("Usage:", result.Out);
        using var doc = JsonDocument.Parse(result.Out);
        Assert.Equal("-h", doc.RootElement.GetProperty("query").GetString());
    }

    [Fact]
    public void Search_CwdFlag_DoesNotSwallowPositionalQuery()
    {
        var cwd = Directory.GetCurrentDirectory();
        using (var store = SessionStore.Create(SessionsRoot, cwd, sessionId: "s-cwd-query", model: "fake/model"))
        {
            store.AppendUserMessage("needle in current cwd");
        }

        var result = Run(["search", "--cwd", "needle", "--json", "--root", SessionsRoot]);

        Assert.Equal(0, result.Exit);
        using var doc = JsonDocument.Parse(result.Out);
        Assert.Equal("needle", doc.RootElement.GetProperty("query").GetString());
        var hits = doc.RootElement.GetProperty("hits");
        Assert.Equal(1, hits.GetArrayLength());
        Assert.Equal("s-cwd-query", hits[0].GetProperty("id").GetString());
    }
}
