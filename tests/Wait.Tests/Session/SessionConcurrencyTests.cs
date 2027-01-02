using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Wait.Cli.Session;
using Wait.Tests.Support;
using Xunit;

namespace Wait.Tests.Session;

public sealed class SessionConcurrencyTests
{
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

    private static string ConfigWith(string baseUrl, string compactionJson)
    {
        var config = RealAcpHarness.DefaultConfig.Replace(
            "\"contextWindow\": 200000",
            "\"contextWindow\": 400000",
            StringComparison.Ordinal);
        config = config.Replace(
            "\"models\": {",
            "\"models\": {\n        \"fake/b\": { \"provider\": \"fake\", \"api\": \"openai-completions\", \"name\": \"Fake B\", \"contextWindow\": 400000, \"maxOutput\": 4096 },",
            StringComparison.Ordinal);
        config = config.Replace("{{BASE_URL}}", baseUrl, StringComparison.Ordinal);
        return config.Replace(
            "\"mcp\": { \"servers\": {} }",
            $"\"mcp\": {{ \"servers\": {{}} }}, \"compaction\": {compactionJson}",
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task ManualCompaction_And_IncomingPrompt_AreMutuallyExclusive()
    {
        await using var server = new GatedModelServer();
        var config = ConfigWith(server.BaseUrl, """{ "keepRecentTokens": 100, "preSummary": false }""");
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();
        await h.SendAsync(PromptJson(3, sid, new string('h', 20_000)));
        Assert.Equal("reply", (await h.ReadPromptResultAsync(3)).Text);
        await h.SendAsync(PromptJson(4, sid, new string('b', 2000)));
        Assert.Equal("reply", (await h.ReadPromptResultAsync(4)).Text);

        await h.SendAsync(PromptJson(5, sid, "/compact"));
        await server.SummaryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await h.SendAsync(PromptJson(6, sid, "second-prompt"));
        using var rejected = await h.ReadUntilIdAsync(6);
        Assert.True(rejected.RootElement.TryGetProperty("error", out _));
        Assert.DoesNotContain(SessionTestFile.ReadAllLines(SessionLogPath(h, sid)),
            line => line.Contains("second-prompt", StringComparison.Ordinal));
        Assert.Equal(2, server.RegularRequests);

        server.ReleaseSummary();
        await h.ReadPromptResultAsync(5);
        Assert.Contains(ReadLogEntries(SessionLogPath(h, sid)), e => e.Type == "compaction");
    }

    [Fact]
    public async Task TrySetModel_DuringActiveTurn_ReturnsSessionBusy()
    {
        await using var server = new GatedModelServer();
        var config = ConfigWith(server.BaseUrl, """{ "preSummary": false }""");
        await using var h = await RealAcpHarness.StartAsync(config);
        var sid = await h.InitializeAndNewSessionAsync();
        var runtime = h.Sessions.GetRuntime(sid)!;

        await h.SendAsync(PromptJson(6, sid, "HOLD-REGULAR please"));
        await server.RegularStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(server.RegularStarted.Task.IsCompleted, "regular model request should reach the gated server");
        Assert.True(runtime.IsTurnActive);

        await h.SendAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 7,
            method = "session/set_model",
            @params = new { sessionId = sid, modelId = "fake/b" },
        }));
        using var modelResp = await h.ReadUntilIdAsync(7);
        Assert.True(modelResp.RootElement.TryGetProperty("error", out var error));
        Assert.Equal(-32003, error.GetProperty("code").GetInt32());
        Assert.Equal("fake/test", runtime.ModelId);

        server.ReleaseRegular();
        var promptResult = await h.ReadPromptResultAsync(6);
        Assert.Equal("reply", promptResult.Text);
        Assert.Equal("fake/test", runtime.ModelId);
    }

    private static string SessionLogPath(RealAcpHarness h, string sessionId) =>
        Directory.EnumerateFiles(h.SessionRoot, sessionId + ".jsonl", SearchOption.AllDirectories).Single();

    private static List<(string Type, JsonElement Root)> ReadLogEntries(string path)
    {
        var result = new List<(string, JsonElement)>();
        foreach (var line in SessionTestFile.ReadAllLines(path))
        {
            if (line.Length == 0)
            {
                continue;
            }

            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement.Clone();
            var type = root.TryGetProperty("type", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            result.Add((type, root));
        }

        return result;
    }

    /// <summary>
    /// Deterministic model server: holds compaction-summary requests and requests containing
    /// HOLD-REGULAR until the test releases their TaskCompletionSource gates.
    /// </summary>
    private sealed class GatedModelServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly TaskCompletionSource _releaseSummary = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseRegular = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Lock _gate = new();
        private int _regularRequests;

        public string BaseUrl { get; }
        public TaskCompletionSource SummaryStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RegularStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int RegularRequests
        {
            get
            {
                lock (_gate)
                {
                    return _regularRequests;
                }
            }
        }

        public GatedModelServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        public void ReleaseSummary() => _releaseSummary.TrySetResult();

        public void ReleaseRegular() => _releaseRegular.TrySetResult();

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
                    var holdRegular = body.Contains("HOLD-REGULAR", StringComparison.Ordinal);
                    if (isSummary)
                    {
                        SummaryStarted.TrySetResult();
                        await _releaseSummary.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        lock (_gate)
                        {
                            _regularRequests++;
                        }

                        RegularStarted.TrySetResult();
                        if (holdRegular)
                        {
                            await _releaseRegular.Task.WaitAsync(_cts.Token).ConfigureAwait(false);
                        }
                    }

                    var reply = isSummary ? "MANUAL-SUMMARY" : "reply";
                    var payload = Encoding.UTF8.GetBytes(FakeModelServer.TextResponse(reply));
                    var header = Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {payload.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(header).ConfigureAwait(false);
                    await stream.WriteAsync(payload).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
                catch
                {
                    // Client cancellation and shutdown are expected.
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            _releaseSummary.TrySetResult();
            _releaseRegular.TrySetResult();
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
