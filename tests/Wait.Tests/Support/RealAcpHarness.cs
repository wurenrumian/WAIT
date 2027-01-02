using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Dialect;
using Wait.Cli.Platform;
using Wait.Cli.Providers;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Cli.Tools.Commands;
using Wait.Cli.Tools.Mcp;
using Wait.Cli.Tools.Skills;
using Wait.Cli.Transport;
using Xunit;

namespace Wait.Tests.Support;

/// <summary>
/// End-to-end harness wiring the real SessionManager (config, providers via FakeModelServer,
/// builtin tools, permission engine, session store) over anonymous pipes.
/// </summary>
public sealed class RealAcpHarness : IAsyncDisposable
{
    private readonly AnonymousPipeServerStream _clientToServerWrite;
    private readonly AnonymousPipeClientStream _clientToServerRead;
    private readonly AnonymousPipeServerStream _serverToClientWrite;
    private readonly AnonymousPipeClientStream _serverToClientRead;
    private readonly StreamWriter _writer;
    private readonly StreamReader _reader;
    private readonly TraceLogger _trace;
    private readonly NdjsonTransport _transport;
    private readonly ModelRouter _router;
    private readonly SessionManager _sessions;
    // Generous timeout: heavy compaction tests run ~6 model steps and must not fail on load spikes.
    private readonly CancellationTokenSource _cts = new(TimeSpan.FromSeconds(60));
    private readonly Task _peerTask;

    public FakeModelServer ModelServer { get; }
    public string RootDirectory { get; }
    public string WorkDirectory { get; }
    public string SessionRoot { get; }
    public string ApprovalsPath { get; }

    private RealAcpHarness(
        FakeModelServer server,
        string root,
        string work,
        string sessionRoot,
        string configJson,
        TimeProvider? timeProvider = null,
        McpManagerOptions? mcpOptions = null,
        bool useWorkspaceFactory = false)
    {
        ModelServer = server;
        RootDirectory = root;
        WorkDirectory = work;
        SessionRoot = sessionRoot;
        ApprovalsPath = Path.Combine(root, "approvals.json");

        var configPath = Path.Combine(root, "config.jsonc");
        File.WriteAllText(configPath, configJson);
        var agentDir = Path.Combine(root, "omp-agent");
        Directory.CreateDirectory(agentDir);

        var dialect = new OrcaAcpDialect();
        var processRunner = PlatformServices.CreateProcessRunner();
        var fileStore = PlatformServices.CreateAtomicFileStore();
        var imageCodec = PlatformServices.CreateImageCodec();
        var searchEngine = PlatformServices.CreateSearchEngine();
        var compat = OmpCompatReader.Load(agentDir);
        var trace = new TraceLogger(null);
        var router = new ModelRouter();
        _trace = trace;
        _router = router;

        SessionServices BuildServices(string cwd)
        {
            var result = ConfigLoader.Load(new ConfigLoadOptions(
                Cwd: cwd,
                OverlayPath: configPath,
                OmpAgentDir: agentDir,
                Env: new Dictionary<string, string>()));
            var registry = new ToolRegistry();
            BuiltinTools.RegisterAll(registry, result.Config, processRunner, fileStore, imageCodec, searchEngine);
            SubagentPolicy? subagentPolicy = null;
            if (result.Config.Runtime?.Subagents is { Enabled: true })
            {
                var trusted = ConfigLoader.Load(new ConfigLoadOptions(
                    Cwd: cwd,
                    OverlayPath: configPath,
                    OmpAgentDir: agentDir,
                    Env: new Dictionary<string, string>(),
                    UntrustedProject: true));
                subagentPolicy = SubagentPolicy.Build(result, trusted);
            }

            return new SessionServices
            {
                Dialect = dialect,
                Config = result.Config,
                Catalog = result.Catalog,
                Compat = compat,
                TimeProvider = timeProvider ?? TimeProvider.System,
                Trace = trace,
                Router = router,
                BuiltinTools = registry,
                ProcessRunner = processRunner,
                ImageCodec = imageCodec,
                FileStore = fileStore,
                Permissions = result.Permissions,
                Shell = ShellResolver.Resolve(result.Config.Shell ?? new ShellConfig()),
                Skills = SkillLoader.DiscoverFromConfig(result.Config),
                Commands = CommandLoader.DiscoverFromConfig(result.Config),
                SessionRootOverride = sessionRoot,
                ApprovalsPath = ApprovalsPath,
                McpOptions = mcpOptions,
                SubagentPolicy = subagentPolicy,
            };
        }

        var services = BuildServices(work);
        _sessions = new SessionManager(services, useWorkspaceFactory ? BuildServices : null);

        _clientToServerWrite = new AnonymousPipeServerStream(PipeDirection.Out);
        _clientToServerRead = new AnonymousPipeClientStream(PipeDirection.In, _clientToServerWrite.ClientSafePipeHandle);
        _serverToClientWrite = new AnonymousPipeServerStream(PipeDirection.Out);
        _serverToClientRead = new AnonymousPipeClientStream(PipeDirection.In, _serverToClientWrite.ClientSafePipeHandle);

        var utf8 = new UTF8Encoding(false);
        _writer = new StreamWriter(_clientToServerWrite, utf8) { AutoFlush = true };
        _reader = new StreamReader(_serverToClientRead, utf8);

        _transport = new NdjsonTransport(_clientToServerRead, _serverToClientWrite, _trace);
        var peer = new JsonRpcPeer(_transport, _trace, _sessions.HandleRequestAsync, _sessions.HandleNotification);
        _sessions.AttachPeer(peer);
        _peerTask = Task.Run(() => peer.RunAsync(_cts.Token));
    }

    public SessionManager Sessions => _sessions;

    public static Task<RealAcpHarness> StartAsync(
        string? configTemplate = null,
        TimeProvider? timeProvider = null,
        McpManagerOptions? mcpOptions = null,
        bool useWorkspaceFactory = false)
    {
        var root = Path.Combine(Path.GetTempPath(), "w8-tests", Guid.NewGuid().ToString("N"));
        var work = Path.Combine(root, "work");
        var sessionRoot = Path.Combine(root, "sessions");
        Directory.CreateDirectory(work);
        Directory.CreateDirectory(sessionRoot);

        var server = new FakeModelServer();
        var template = configTemplate ?? DefaultConfig;
        var config = template.Replace("{{BASE_URL}}", server.BaseUrl, StringComparison.Ordinal);
        return Task.FromResult(new RealAcpHarness(server, root, work, sessionRoot, config, timeProvider, mcpOptions, useWorkspaceFactory));
    }

    public const string DefaultConfig = """
    {
      "model": "fake/test",
      "default_agent": "build",
      "agents": {
        "build": { "model": "fake/test" }
      },
      "providers": {
        "fake": { "api": "openai-completions", "baseUrl": "{{BASE_URL}}", "auth": "none" }
      },
      "models": {
        "fake/test": {
          "provider": "fake",
          "api": "openai-completions",
          "name": "Fake Test",
          "contextWindow": 200000,
          "maxOutput": 4096
        }
      },
      "permissions": [
        { "action": "read", "resource": "**", "effect": "allow" },
        { "action": "edit", "resource": "**", "effect": "allow" },
        { "action": "shell", "resource": "**", "effect": "ask" }
      ],
      "mcp": { "servers": {} }
    }
    """;

    public Task SendAsync(string line) => _writer.WriteLineAsync(line);

    public async Task<JsonDocument> ReadFrameAsync()
    {
        var line = await _reader.ReadLineAsync(_cts.Token);
        Assert.NotNull(line);
        return JsonDocument.Parse(line!);
    }

    public async Task<JsonDocument> ReadUntilIdAsync(int expectedId, Action<JsonElement>? onFrame = null)
    {
        while (true)
        {
            var doc = await ReadFrameAsync();
            onFrame?.Invoke(doc.RootElement);
            if (doc.RootElement.TryGetProperty("id", out var idProp) &&
                idProp.ValueKind == JsonValueKind.Number &&
                idProp.GetInt32() == expectedId)
            {
                return doc;
            }

            doc.Dispose();
        }
    }

    public async Task<JsonDocument> ReadUntilMethodAsync(string method)
    {
        while (true)
        {
            var doc = await ReadFrameAsync();
            if (doc.RootElement.TryGetProperty("method", out var m) && m.GetString() == method)
            {
                return doc;
            }

            doc.Dispose();
        }
    }

    public async Task<PromptResult> ReadPromptResultAsync(int expectedId)
    {
        var chunks = new List<string>();
        var updates = new List<JsonElement>();
        while (true)
        {
            var doc = await ReadFrameAsync();
            if (doc.RootElement.TryGetProperty("id", out var idProp) &&
                idProp.ValueKind == JsonValueKind.Number &&
                idProp.GetInt32() == expectedId)
            {
                var root = doc.RootElement.Clone();
                doc.Dispose();
                return new PromptResult(chunks, updates, root);
            }

            if (doc.RootElement.TryGetProperty("method", out var m) && m.GetString() == "session/update")
            {
                var update = doc.RootElement.GetProperty("params").GetProperty("update").Clone();
                updates.Add(update);
                if (update.TryGetProperty("sessionUpdate", out var su) &&
                    su.GetString() == "agent_message_chunk" &&
                    update.TryGetProperty("content", out var content) &&
                    content.TryGetProperty("text", out var text))
                {
                    chunks.Add(text.GetString() ?? string.Empty);
                }
            }

            doc.Dispose();
        }
    }

    public async Task<string> InitializeAndNewSessionAsync()
    {
        await SendAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":1}}""");
        using var init = await ReadUntilIdAsync(1);
        await SendAsync($$$"""{"jsonrpc":"2.0","id":2,"method":"session/new","params":{"cwd":{{{JsonSerializer.Serialize(WorkDirectory)}}},"mcpServers":[]}}""");
        using var newResp = await ReadUntilIdAsync(2);
        return newResp.RootElement.GetProperty("result").GetProperty("sessionId").GetString()!;
    }

    public sealed record PromptResult(List<string> Chunks, List<JsonElement> Updates, JsonElement Response)
    {
        public string Text => string.Concat(Chunks);
        public string? StopReason => Response.TryGetProperty("result", out var r) ? r.GetProperty("stopReason").GetString() : null;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _sessions.DisposeAsync();
        }
        catch
        {
        }

        _router.Dispose();
        _writer.Dispose();
        _clientToServerWrite.Dispose();
        await _cts.CancelAsync();
        try
        {
            await _peerTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
        }

        await _transport.DisposeAsync();
        _reader.Dispose();
        _clientToServerRead.Dispose();
        _serverToClientWrite.Dispose();
        _serverToClientRead.Dispose();
        _trace.Dispose();
        _cts.Dispose();
        await ModelServer.DisposeAsync();
        try
        {
            Directory.Delete(RootDirectory, recursive: true);
        }
        catch
        {
        }
    }
}
