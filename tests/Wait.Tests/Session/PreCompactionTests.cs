using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Wait.Cli.Cli;
using Wait.Cli.Config;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class PreCompactionTests
{
    private const string CompactionOn = """
        { "keepRecentTokens": 10000, "reservePercent": 10, "reserveMinTokens": 1000, "maxTokens": 100000, "preSummary": true, "preSummaryAtPercent": 0.8 }
        """;

    private const string CompactionOff = """
        { "keepRecentTokens": 10000, "reservePercent": 10, "reserveMinTokens": 1000, "maxTokens": 100000, "preSummary": false }
        """;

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

    private static string CancelJson(string sessionId) =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            method = "session/cancel",
            @params = new { sessionId },
        });

    /// <summary>Builds a harness config with window/compaction overrides; base URL can point at any server.</summary>
    private static string BuildConfig(string? compactionJson = null, string? baseUrl = null, string? extraTopLevel = null)
    {
        var config = RealAcpHarness.DefaultConfig
            .Replace("\"contextWindow\": 200000", "\"contextWindow\": 40000", StringComparison.Ordinal);
        if (baseUrl is not null)
        {
            config = config.Replace("{{BASE_URL}}", baseUrl, StringComparison.Ordinal);
        }

        var extra = new StringBuilder("\"mcp\": { \"servers\": {} }");
        if (compactionJson is not null)
        {
            extra.Append(", \"compaction\": ").Append(compactionJson);
        }

        if (extraTopLevel is not null)
        {
            extra.Append(", ").Append(extraTopLevel);
        }

        return config.Replace("\"mcp\": { \"servers\": {} }", extra.ToString(), StringComparison.Ordinal);
    }

    private static string LargeText(string marker, int totalChars, char fill)
    {
        var bodyLength = Math.Max(0, totalChars - marker.Length);
        return string.Concat(marker, new string(fill, bodyLength));
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            if (condition())
            {
                return true;
            }

            await Task.Delay(20);
        }

        return condition();
    }

    private static string SessionLogPath(RealAcpHarness h, string sessionId) =>
        Directory.EnumerateFiles(h.SessionRoot, sessionId + ".jsonl", SearchOption.AllDirectories).Single();

    private static List<(string Type, string Raw)> ReadLogEntries(string path)
    {
        var result = new List<(string, string)>();
        foreach (var line in SessionTestFile.ReadAllLines(path))
        {
            if (line.Length == 0)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(line);
            var type = doc.RootElement.TryGetProperty("type", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            result.Add((type, line));
        }

        return result;
    }

    [Fact]
    public void Config_CompactionPreSummary_DefaultsAndOverrides_AndSchema()
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-precompact-cfg-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var home = Path.Combine(root, "home");
        var omp = Path.Combine(root, "omp");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(omp);
        try
        {
            var env = new Dictionary<string, string>
            {
                ["HOME"] = home,
                ["USERPROFILE"] = home,
                ["PI_CODING_AGENT_DIR"] = omp,
            };

            var defaults = ConfigLoader.Load(new ConfigLoadOptions(Cwd: work, OmpAgentDir: omp, Env: env));
            Assert.True(defaults.Config.Compaction!.PreSummary);
            Assert.Equal(0.8, defaults.Config.Compaction.PreSummaryAtPercent);

            var overlay = Path.Combine(root, "overlay.jsonc");
            File.WriteAllText(overlay, """
                {
                  "compaction": { "preSummary": false, "preSummaryAtPercent": 0.65 }
                }
                """);
            var loaded = ConfigLoader.Load(new ConfigLoadOptions(Cwd: work, OverlayPath: overlay, OmpAgentDir: omp, Env: env));
            Assert.False(loaded.Config.Compaction!.PreSummary);
            Assert.Equal(0.65, loaded.Config.Compaction.PreSummaryAtPercent);
            Assert.Contains(loaded.Warnings, w => w.Contains("compaction.preSummary is deprecated", StringComparison.Ordinal));

            var sw = new StringWriter();
            Assert.Equal(0, ConfigCommand.Run(["schema"], sw));
            using var schema = JsonDocument.Parse(sw.ToString());
            var compaction = schema.RootElement.GetProperty("properties").GetProperty("compaction").GetProperty("properties");
            Assert.True(compaction.TryGetProperty("preSummary", out _));
            Assert.True(compaction.TryGetProperty("preSummaryAtPercent", out _));
        }
        finally
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public async Task PreSummary_AppliedOnNextPrompt_WithoutSecondModelCall()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig(CompactionOn));
        var sid = await h.InitializeAndNewSessionAsync();

        var u1 = LargeText("U1-MARKER ", 120_000, 'a'); // ~30000 tokens
        var u2 = LargeText("U2-MARKER ", 32_000, 'b');  // ~8000 tokens, still fits keepRecentTokens with the reply

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("CACHED-SUMMARY-1"));

        await h.SendAsync(PromptJson(3, sid, u1));
        var first = await h.ReadPromptResultAsync(3);
        Assert.Equal("FIRST-REPLY", first.Text);

        Assert.True(
            await WaitUntilAsync(() => h.ModelServer.Requests.Count >= 2, TimeSpan.FromSeconds(5)),
            "background pre-summary request should reach the model");
        await Task.Delay(200);

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("SECOND-REPLY"));
        await h.SendAsync(PromptJson(4, sid, u2));
        var second = await h.ReadPromptResultAsync(4);
        Assert.Equal("SECOND-REPLY", second.Text);

        // turn1 + background summary + turn2 regular: the cached summary avoided a compaction model call.
        Assert.Equal(3, h.ModelServer.Requests.Count);
        var lastBody = h.ModelServer.Requests[^1].Body;
        Assert.Contains("[Conversation summary of earlier turns]", lastBody);
        Assert.Contains("CACHED-SUMMARY-1", lastBody);
        Assert.DoesNotContain("U1-MARKER", lastBody);
        Assert.Contains("U2-MARKER", lastBody);

        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var compaction = Assert.Single(entries, e => e.Type == "compaction");
        using var doc = JsonDocument.Parse(compaction.Raw);
        Assert.Equal("CACHED-SUMMARY-1", doc.RootElement.GetProperty("summary").GetString());
        Assert.Equal("pre-summary", doc.RootElement.GetProperty("method").GetString());
        Assert.True(doc.RootElement.TryGetProperty("firstKeptEntryId", out _));
    }

    [Fact]
    public async Task PreSummary_BelowWarningLevel_NoBackgroundRequest()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig(CompactionOn));
        var sid = await h.InitializeAndNewSessionAsync();

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("SHORT-REPLY"));
        await h.SendAsync(PromptJson(5, sid, "hello"));
        var res = await h.ReadPromptResultAsync(5);
        Assert.Equal("SHORT-REPLY", res.Text);

        await Task.Delay(300);
        Assert.Single(h.ModelServer.Requests);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }

    [Fact]
    public async Task PreSummary_Disabled_NoBackgroundRequest()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig(CompactionOff));
        var sid = await h.InitializeAndNewSessionAsync();

        var u1 = LargeText("U1-MARKER ", 120_000, 'a');
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        await h.SendAsync(PromptJson(6, sid, u1));
        var res = await h.ReadPromptResultAsync(6);
        Assert.Equal("FIRST-REPLY", res.Text);

        await Task.Delay(300);
        Assert.Single(h.ModelServer.Requests);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }

    [Fact]
    public async Task PreSummary_CacheInvalidatedByContextChange_DiscardedAndRecomputed()
    {
        await using var h = await RealAcpHarness.StartAsync(BuildConfig(CompactionOn));
        var sid = await h.InitializeAndNewSessionAsync();

        var u1 = LargeText("U1-MARKER ", 120_000, 'a');
        // Larger than keepRecentTokens, so the cut moves and the cached target ids no longer match.
        var u2 = LargeText("U2-MARKER ", 50_000, 'b'); // ~12500 tokens

        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FIRST-REPLY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("STALE-SUMMARY"));
        await h.SendAsync(PromptJson(7, sid, u1));
        var first = await h.ReadPromptResultAsync(7);
        Assert.Equal("FIRST-REPLY", first.Text);

        Assert.True(
            await WaitUntilAsync(() => h.ModelServer.Requests.Count >= 2, TimeSpan.FromSeconds(5)),
            "background pre-summary request should reach the model");
        await Task.Delay(200);

        // [u1, a1] exceeds the summary input budget (window 40000), so the synchronous summary
        // folds over two windows: the oversized u1 window, then the carried summary + a1.
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FRESH-PART-1"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("FRESH-SUMMARY"));
        h.ModelServer.EnqueueSse(FakeModelServer.TextResponse("SECOND-REPLY"));
        await h.SendAsync(PromptJson(8, sid, u2));
        var second = await h.ReadPromptResultAsync(8);
        Assert.Equal("SECOND-REPLY", second.Text);

        // turn1 + stale background summary + 2-window synchronous summary + turn2 regular.
        Assert.Equal(5, h.ModelServer.Requests.Count);
        Assert.Contains("FRESH-PART-1", h.ModelServer.Requests[^2].Body);
        var lastBody = h.ModelServer.Requests[^1].Body;
        Assert.Contains("FRESH-SUMMARY", lastBody);
        Assert.DoesNotContain("STALE-SUMMARY", lastBody);

        var entries = ReadLogEntries(SessionLogPath(h, sid));
        var compaction = Assert.Single(entries, e => e.Type == "compaction");
        using var doc = JsonDocument.Parse(compaction.Raw);
        Assert.Equal("FRESH-SUMMARY", doc.RootElement.GetProperty("summary").GetString());
        Assert.Equal("auto", doc.RootElement.GetProperty("method").GetString());
    }

    [Fact]
    public async Task PreSummary_HungBackground_DoesNotBlockNextPrompt()
    {
        await using var server = new GatedModelServer();
        await using var h = await RealAcpHarness.StartAsync(BuildConfig(CompactionOn, server.BaseUrl));
        var sid = await h.InitializeAndNewSessionAsync();

        var u1 = LargeText("U1-MARKER ", 120_000, 'a');
        await h.SendAsync(PromptJson(9, sid, u1));
        var first = await h.ReadPromptResultAsync(9);
        Assert.Equal("FIRST-REPLY", first.Text);

        Assert.True(
            await WaitUntilAsync(() => server.SummaryRequests >= 1, TimeSpan.FromSeconds(5)),
            "background summary should start and hang on the gated server");

        var sw = Stopwatch.StartNew();
        await h.SendAsync(PromptJson(10, sid, "U2-MARKER small follow-up"));
        var second = await h.ReadPromptResultAsync(10);
        sw.Stop();
        Assert.Equal("SECOND-REPLY", second.Text);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"next prompt must not wait for the hung summary ({sw.Elapsed})");

        server.ReleaseSummary();
        await Task.Delay(300);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }

    [Fact]
    public async Task PreSummary_SessionCancel_DiscardsWithoutLatePersistence()
    {
        await using var server = new GatedModelServer();
        await using var h = await RealAcpHarness.StartAsync(BuildConfig(CompactionOn, server.BaseUrl));
        var sid = await h.InitializeAndNewSessionAsync();

        var u1 = LargeText("U1-MARKER ", 120_000, 'a');
        await h.SendAsync(PromptJson(11, sid, u1));
        var first = await h.ReadPromptResultAsync(11);
        Assert.Equal("FIRST-REPLY", first.Text);

        Assert.True(
            await WaitUntilAsync(() => server.SummaryRequests >= 1, TimeSpan.FromSeconds(5)),
            "background summary should start and hang on the gated server");

        await h.SendAsync(CancelJson(sid));
        await Task.Delay(100);
        server.ReleaseSummary();
        await Task.Delay(300);

        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");

        // The session remains usable after cancelling the idle background summary.
        await h.SendAsync(PromptJson(12, sid, "U3-MARKER after cancel"));
        var third = await h.ReadPromptResultAsync(12);
        Assert.Equal("THIRD-REPLY", third.Text);
        Assert.DoesNotContain(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }

    /// <summary>Minimal model server that answers regular turns immediately and holds summary requests.</summary>
    private sealed class GatedModelServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly TaskCompletionSource _releaseSummary = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _gate = new();
        private int _requests;
        private int _summaryRequests;

        public int Port { get; }
        public string BaseUrl => $"http://127.0.0.1:{Port}/v1";

        public int Requests
        {
            get
            {
                lock (_gate)
                {
                    return _requests;
                }
            }
        }

        public int SummaryRequests
        {
            get
            {
                lock (_gate)
                {
                    return _summaryRequests;
                }
            }
        }

        public GatedModelServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public void ReleaseSummary() => _releaseSummary.TrySetResult();

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }

                _ = Task.Run(() => HandleClientAsync(client));
            }
        }

        private async Task HandleClientAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    var stream = client.GetStream();
                    var reader = new StreamReader(stream, new UTF8Encoding(false), false, 8192, leaveOpen: true);
                    var requestLine = await reader.ReadLineAsync().ConfigureAwait(false);
                    if (string.IsNullOrEmpty(requestLine))
                    {
                        return;
                    }

                    var contentLength = 0;
                    string? line;
                    while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync().ConfigureAwait(false)))
                    {
                        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                            int.TryParse(line["Content-Length:".Length..].Trim(), out var parsed))
                        {
                            contentLength = parsed;
                        }
                    }

                    var buffer = new char[Math.Max(0, contentLength)];
                    var read = 0;
                    while (read < contentLength)
                    {
                        var n = await reader.ReadAsync(buffer.AsMemory(read, contentLength - read)).ConfigureAwait(false);
                        if (n <= 0)
                        {
                            break;
                        }

                        read += n;
                    }

                    var body = new string(buffer, 0, read);
                    var isSummary = body.Contains("You are summarizing an earlier part of a conversation", StringComparison.Ordinal);
                    lock (_gate)
                    {
                        _requests++;
                        if (isSummary)
                        {
                            _summaryRequests++;
                        }
                    }

                    if (isSummary)
                    {
                        await _releaseSummary.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                    }

                    var reply = body.Contains("U3-MARKER", StringComparison.Ordinal)
                        ? "THIRD-REPLY"
                        : body.Contains("U2-MARKER", StringComparison.Ordinal)
                            ? "SECOND-REPLY"
                            : isSummary
                                ? "SLOW-SUMMARY"
                                : "FIRST-REPLY";
                    var payload = Encoding.UTF8.GetBytes(FakeModelServer.TextResponse(reply));
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header).ConfigureAwait(false);
                    await stream.WriteAsync(payload).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Client cancellations and shutdown are expected.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _releaseSummary.TrySetResult();
            try
            {
                _listener.Stop();
            }
            catch
            {
            }

            try
            {
                await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }

            _cts.Dispose();
        }
    }
}
