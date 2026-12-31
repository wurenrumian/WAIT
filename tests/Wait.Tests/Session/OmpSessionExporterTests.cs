using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Platform;
using Wait.Cli.Platform.Windows;
using Wait.Cli.Session;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class OmpSessionExporterTests : IDisposable
{
    private readonly string _root;

    public OmpSessionExporterTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "w8-omp-export-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static string PromptJson(int id, string sessionId, string text) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id,
            method = "session/prompt",
            @params = new
            {
                sessionId,
                prompt = new[] { new { type = "text", text } },
            },
        });

    private static string WithSessionExport(string config, bool omp, string? root)
    {
        var export = root is null
            ? $"{{\"omp\": {(omp ? "true" : "false")}}}"
            : $"{{\"omp\": {(omp ? "true" : "false")}, \"root\": {JsonSerializer.Serialize(root)}}}";
        return config.Replace(
            "\"mcp\": { \"servers\": {} }",
            $"\"mcp\": {{ \"servers\": {{}} }}, \"sessionExport\": {export}",
            StringComparison.Ordinal);
    }

    private static string ExportSettingFromConfig(bool omp, string rootDir)
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-omp-cfg-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var home = Path.Combine(root, "home");
        var ompDir = Path.Combine(root, "omp");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(ompDir);
        try
        {
            var overlay = Path.Combine(root, "config.jsonc");
            File.WriteAllText(overlay, $$"""
                {
                  "sessionExport": { "omp": {{(omp ? "true" : "false")}}, "root": {{JsonSerializer.Serialize(rootDir)}} }
                }
                """);
            var env = new Dictionary<string, string>
            {
                ["HOME"] = home,
                ["USERPROFILE"] = home,
                ["PI_CODING_AGENT_DIR"] = ompDir,
            };
            var result = ConfigLoader.Load(new ConfigLoadOptions(Cwd: work, OverlayPath: overlay, OmpAgentDir: ompDir, Env: env));
            Assert.Empty(result.Warnings);
            return result.Config.SessionExport!.Omp ? "enabled" : "disabled";
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Config_SessionExport_Defaults_EnvResolution_AndSchema()
    {
        var root = Path.Combine(_root, "cfg");
        var work = Path.Combine(root, "work");
        var home = Path.Combine(root, "home");
        var ompDir = Path.Combine(root, "omp");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(ompDir);
        var env = new Dictionary<string, string>
        {
            ["HOME"] = home,
            ["USERPROFILE"] = home,
            ["PI_CODING_AGENT_DIR"] = ompDir,
        };
        var loaded = ConfigLoader.Load(new ConfigLoadOptions(Cwd: work, OmpAgentDir: ompDir, Env: env));
        Assert.NotNull(loaded.Config.SessionExport);
        Assert.False(loaded.Config.SessionExport!.Omp);
        Assert.Null(loaded.Config.SessionExport.Root);

        Assert.Equal(
            Path.GetFullPath(Path.Combine(_root, "explicit")),
            OmpSessionExporter.ResolveRoot(Path.Combine(_root, "explicit"), _ => throw new InvalidOperationException("env must not be read")));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(_root, "from-omp-env")),
            OmpSessionExporter.ResolveRoot(null, name => name == "OMP_AGENT_DIR" ? Path.Combine(_root, "from-omp-env") : Path.Combine(_root, "pi")));
        Assert.Equal(
            Path.GetFullPath(Path.Combine(_root, "from-pi-env")),
            OmpSessionExporter.ResolveRoot(null, name => name == "PI_CODING_AGENT_DIR" ? Path.Combine(_root, "from-pi-env") : null));
        Assert.EndsWith(Path.Combine(".omp", "agent"), OmpSessionExporter.ResolveRoot(null, _ => null), StringComparison.OrdinalIgnoreCase);

        var sw = new StringWriter();
        Assert.Equal(0, Wait.Cli.Cli.ConfigCommand.Run(["schema"], sw));
        using var doc = JsonDocument.Parse(sw.ToString());
        Assert.True(doc.RootElement.GetProperty("properties").TryGetProperty("sessionExport", out _));
    }

    [Fact]
    public void EncodeCwd_MatchesOmpDirectoryNaming()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("--D--Orca--", OmpSessionExporter.EncodeCwd(@"D:\Orca"));
            Assert.Equal("--D--Project-w8-precompact--", OmpSessionExporter.EncodeCwd(@"D:\Project\w8-precompact"));
        }

        var tempProject = Path.Combine(Path.GetTempPath(), "w8-enc-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempProject);
            var rel = Path.GetRelativePath(Path.GetTempPath(), tempProject).Replace('\\', '-').Replace('/', '-');
            Assert.Equal("-tmp-" + rel, OmpSessionExporter.EncodeCwd(tempProject));
        }
        finally
        {
            try
            {
                Directory.Delete(tempProject, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void Export_MapsSessionEntriesToValidOmpJsonl()
    {
        var sessionRoot = Path.Combine(_root, "sessions");
        var cwd = Path.Combine(_root, "work");
        Directory.CreateDirectory(cwd);
        var exportRoot = Path.Combine(_root, "omp-agent");

        using var store = SessionStore.Create(sessionRoot, cwd, sessionId: "20261231-000000_abcd1234");
        store.AppendUserMessage("hello omp export", null);
        store.AppendAssistantMessage(
            "calling tool",
            thinking: "reasoning",
            thinkingSignature: "sig-1",
            encryptedReasoning: null,
            toolCalls: [new SessionToolCall { CallId = "call_1", Name = "write", ArgumentsJson = """{"path":"note.txt","content":"hi"}""" }]);
        store.AppendToolResult("call_1", "write", "wrote note.txt", isError: false);
        store.AppendAssistantMessage("all done");
        store.AppendCompaction("earlier summary", 100, 20, ["evt-1-x"]);

        var exporter = new OmpSessionExporter(new Win32AtomicFileStore(), exportRoot);
        Assert.True(exporter.Export(store, new OmpModelInfo("fake", "openai-completions", "fake/test")));

        var dir = Path.Combine(exportRoot, "sessions", OmpSessionExporter.EncodeCwd(store.Cwd));
        var file = Assert.Single(Directory.GetFiles(dir, "*.jsonl"));
        var name = Path.GetFileName(file);
        Assert.Matches(@"^\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2}-\d{3}Z_20261231-000000_abcd1234\.jsonl$", name);

        var lines = File.ReadAllLines(file);
        var docs = new List<JsonElement>();
        foreach (var line in lines)
        {
            Assert.False(string.IsNullOrWhiteSpace(line));
            using var doc = JsonDocument.Parse(line);
            docs.Add(doc.RootElement.Clone());
        }

        Assert.Equal("title", docs[0].GetProperty("type").GetString());
        Assert.Equal("session", docs[1].GetProperty("type").GetString());
        Assert.Equal(3, docs[1].GetProperty("version").GetInt32());
        Assert.Equal("20261231-000000_abcd1234", docs[1].GetProperty("id").GetString());
        Assert.Equal(store.Cwd, docs[1].GetProperty("cwd").GetString());
        Assert.True(DateTimeOffset.TryParse(docs[1].GetProperty("timestamp").GetString(), out _));

        var modelChange = Assert.Single(docs, d => d.GetProperty("type").GetString() == "model_change");
        Assert.Equal("fake/test", modelChange.GetProperty("model").GetString());
        Assert.Equal(JsonValueKind.Null, modelChange.GetProperty("parentId").ValueKind);

        var messages = docs.Where(d => d.GetProperty("type").GetString() == "message").ToList();
        Assert.Equal(4, messages.Count);

        var user = messages[0].GetProperty("message");
        Assert.Equal("user", user.GetProperty("role").GetString());
        Assert.Equal("hello omp export", user.GetProperty("content")[0].GetProperty("text").GetString());

        var assistant = messages[1].GetProperty("message");
        Assert.Equal("assistant", assistant.GetProperty("role").GetString());
        Assert.Equal("openai-completions", assistant.GetProperty("api").GetString());
        Assert.Equal("fake", assistant.GetProperty("provider").GetString());
        Assert.Equal("test", assistant.GetProperty("model").GetString());
        Assert.Equal("toolUse", assistant.GetProperty("stopReason").GetString());
        var parts = assistant.GetProperty("content");
        Assert.Equal("thinking", parts[0].GetProperty("type").GetString());
        Assert.Equal("reasoning", parts[0].GetProperty("thinking").GetString());
        Assert.Equal("sig-1", parts[0].GetProperty("thinkingSignature").GetString());
        Assert.Equal("text", parts[1].GetProperty("type").GetString());
        var toolCall = parts[2];
        Assert.Equal("toolCall", toolCall.GetProperty("type").GetString());
        Assert.Equal("call_1", toolCall.GetProperty("id").GetString());
        Assert.Equal("write", toolCall.GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Object, toolCall.GetProperty("arguments").ValueKind);
        Assert.Equal("note.txt", toolCall.GetProperty("arguments").GetProperty("path").GetString());

        var toolResult = messages[2].GetProperty("message");
        Assert.Equal("toolResult", toolResult.GetProperty("role").GetString());
        Assert.Equal("call_1", toolResult.GetProperty("toolCallId").GetString());
        Assert.Equal("write", toolResult.GetProperty("toolName").GetString());
        Assert.False(toolResult.GetProperty("isError").GetBoolean());
        Assert.Equal("wrote note.txt", toolResult.GetProperty("content")[0].GetProperty("text").GetString());

        var finalAssistant = messages[3].GetProperty("message");
        Assert.Equal("stop", finalAssistant.GetProperty("stopReason").GetString());
        Assert.Equal("all done", finalAssistant.GetProperty("content")[0].GetProperty("text").GetString());

        var compaction = Assert.Single(docs, d => d.GetProperty("type").GetString() == "compaction");
        Assert.Equal("earlier summary", compaction.GetProperty("summary").GetString());

        // parentId chain links every emitted entry.
        string? previousId = modelChange.GetProperty("id").GetString();
        foreach (var entry in docs.Where(d =>
                     d.GetProperty("type").GetString() is "message" or "compaction" or "model_change"))
        {
            if (entry.GetProperty("type").GetString() == "model_change")
            {
                continue;
            }

            Assert.Equal(previousId, entry.GetProperty("parentId").GetString());
            previousId = entry.GetProperty("id").GetString();
        }
    }

    [Fact]
    public void Export_RewritesOwnFile_ButNeverOverwritesForeignFiles()
    {
        var sessionRoot = Path.Combine(_root, "sessions");
        var cwd = Path.Combine(_root, "work");
        Directory.CreateDirectory(cwd);
        var exportRoot = Path.Combine(_root, "omp-agent");

        using var store = SessionStore.Create(sessionRoot, cwd, sessionId: "fixed-session");
        store.AppendUserMessage("first", null);

        var fileStore = new Win32AtomicFileStore();
        var exporter = new OmpSessionExporter(fileStore, exportRoot);
        Assert.True(exporter.Export(store, new OmpModelInfo("fake", "openai-completions", "fake/test")));
        var dir = Path.Combine(exportRoot, "sessions", OmpSessionExporter.EncodeCwd(store.Cwd));
        var ownFile = Assert.Single(Directory.GetFiles(dir, "*.jsonl"));

        // Unrelated pre-existing omp file must stay byte-identical.
        var unrelated = Path.Combine(dir, "2020-01-01T00-00-00-000Z_other.jsonl");
        const string unrelatedContent = "{\"type\":\"session\",\"version\":3,\"id\":\"other\",\"cwd\":\"C:\\\\elsewhere\"}\nORIGINAL\n";
        File.WriteAllText(unrelated, unrelatedContent);

        // Normal rewrite of our own path succeeds and stays at the same path.
        store.AppendUserMessage("second", null);
        Assert.True(exporter.Export(store, new OmpModelInfo("fake", "openai-completions", "fake/test")));
        Assert.Single(Directory.GetFiles(dir, "*.jsonl"), f => Path.GetFileName(f) != Path.GetFileName(unrelated));
        Assert.Contains("second", File.ReadAllText(ownFile));
        Assert.Equal(unrelatedContent, File.ReadAllText(unrelated));

        // Replace our own file with foreign content: exporter must not clobber it; picks another name.
        const string foreignContent = "{\"type\":\"session\",\"version\":3,\"id\":\"foreign\",\"cwd\":\"C:\\\\x\"}\nFOREIGN-KEEP\n";
        File.WriteAllText(ownFile, foreignContent);
        Assert.True(exporter.Export(store, new OmpModelInfo("fake", "openai-completions", "fake/test")));
        Assert.Equal(foreignContent, File.ReadAllText(ownFile));
        Assert.Equal(3, Directory.GetFiles(dir, "*.jsonl").Length);
    }

    [Fact]
    public void Export_Disabled_ReturnsNullAndWritesNothing()
    {
        var config = new WaitConfig { SessionExport = new SessionExportConfig { Omp = false } };
        Assert.Null(OmpSessionExporter.Create(config, new Win32AtomicFileStore()));
        Assert.Equal("disabled", ExportSettingFromConfig(false, Path.Combine(_root, "unused")));
        Assert.Equal("enabled", ExportSettingFromConfig(true, Path.Combine(_root, "used")));
    }

    [Fact]
    public void Export_Failures_ReturnFalseWithoutThrowing()
    {
        var sessionRoot = Path.Combine(_root, "sessions");
        var cwd = Path.Combine(_root, "work");
        Directory.CreateDirectory(cwd);
        using var store = SessionStore.Create(sessionRoot, cwd, sessionId: "failing-session");
        store.AppendUserMessage("hi", null);

        // Root path is a regular file, so creating the sessions directory fails.
        var blocked = Path.Combine(_root, "blocked-file");
        File.WriteAllText(blocked, "not a directory");
        var exporter = new OmpSessionExporter(new Win32AtomicFileStore(), blocked);
        Assert.False(exporter.Export(store, new OmpModelInfo("fake", "openai-completions", "fake/test")));

        // Disk-full style failure from the file store.
        var throwing = new OmpSessionExporter(new ThrowingFileStore(), Path.Combine(_root, "throwing"));
        Assert.False(throwing.Export(store, new OmpModelInfo("fake", "openai-completions", "fake/test")));
    }

    [Fact]
    public async Task Runtime_WhenEnabled_ExportsAfterTurn()
    {
        var exportRoot = Path.Combine(_root, "omp-agent");
        var config = WithSessionExport(RealAcpHarness.DefaultConfig, omp: true, exportRoot);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.ToolCallResponse(
            "call_w1", "write", JsonSerializer.Serialize(new { path = "note.txt", content = "export me" })));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("Wrote it."));

        await h.SendAsync(PromptJson(3, sid, "write the note"));
        var res = await h.ReadPromptResultAsync(3);
        Assert.Equal("Wrote it.", res.Text);

        var dir = Path.Combine(exportRoot, "sessions", OmpSessionExporter.EncodeCwd(Path.GetFullPath(h.WorkDirectory)));
        var file = Assert.Single(Directory.GetFiles(dir, "*.jsonl"));
        Assert.EndsWith($"_{sid}.jsonl", Path.GetFileName(file), StringComparison.Ordinal);

        var entries = new List<JsonElement>();
        foreach (var line in File.ReadAllLines(file))
        {
            using var doc = JsonDocument.Parse(line);
            entries.Add(doc.RootElement.Clone());
        }

        var session = Assert.Single(entries, e => e.GetProperty("type").GetString() == "session");
        Assert.Equal(Path.GetFullPath(h.WorkDirectory), session.GetProperty("cwd").GetString());
        Assert.Equal(sid, session.GetProperty("id").GetString());
        var modelChange = Assert.Single(entries, e => e.GetProperty("type").GetString() == "model_change");
        Assert.Equal("fake/test", modelChange.GetProperty("model").GetString());

        var messages = entries.Where(e => e.GetProperty("type").GetString() == "message").Select(e => e.GetProperty("message")).ToList();
        Assert.Contains(messages, m =>
            m.GetProperty("role").GetString() == "user" &&
            m.GetProperty("content")[0].GetProperty("text").GetString() == "write the note");
        Assert.Contains(messages, m =>
            m.GetProperty("role").GetString() == "assistant" &&
            m.GetProperty("content").EnumerateArray().Any(p => p.GetProperty("type").GetString() == "toolCall" && p.GetProperty("name").GetString() == "write"));
        Assert.Contains(messages, m =>
            m.GetProperty("role").GetString() == "toolResult" &&
            m.GetProperty("toolCallId").GetString() == "call_w1" &&
            m.GetProperty("toolName").GetString() == "write");
        Assert.Contains(messages, m =>
            m.GetProperty("role").GetString() == "assistant" &&
            m.GetProperty("content").EnumerateArray().Any(p => p.GetProperty("type").GetString() == "text" && p.GetProperty("text").GetString() == "Wrote it."));
    }

    [Fact]
    public async Task Runtime_WhenDisabled_WritesNoExportFiles()
    {
        var exportRoot = Path.Combine(_root, "omp-disabled");
        var config = WithSessionExport(RealAcpHarness.DefaultConfig, omp: false, exportRoot);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("ok"));
        await h.SendAsync(PromptJson(4, sid, "hi"));
        var res = await h.ReadPromptResultAsync(4);
        Assert.Equal("ok", res.Text);

        Assert.False(Directory.Exists(exportRoot));
    }

    [Fact]
    public async Task Runtime_ExportFailure_DoesNotBreakTurn()
    {
        var blocked = Path.Combine(_root, "blocked-root");
        File.WriteAllText(blocked, "not a directory");
        var config = WithSessionExport(RealAcpHarness.DefaultConfig, omp: true, blocked);
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("still works"));
        await h.SendAsync(PromptJson(5, sid, "hi"));
        var res = await h.ReadPromptResultAsync(5);
        Assert.Equal("still works", res.Text);
        Assert.Equal("end_turn", res.StopReason);
    }

    private sealed class ThrowingFileStore : IAtomicFileStore
    {
        public void WriteAllText(string path, string content) => throw new IOException("disk full (simulated)");

        public void WriteAllBytes(string path, ReadOnlySpan<byte> content) => throw new IOException("disk full (simulated)");

        public string? ReadAllTextOrNull(string path) => null;
    }
}
