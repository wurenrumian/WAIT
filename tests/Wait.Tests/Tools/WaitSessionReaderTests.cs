using System.Text.Json;
using Wait.Cli.Session;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class WaitSessionReaderTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "w8-wait-reader-" + Guid.NewGuid().ToString("N")[..12]);
    private readonly string _sessionsRoot;
    private readonly string _cwd;

    public WaitSessionReaderTests()
    {
        _sessionsRoot = Path.Combine(_root, "sessions");
        _cwd = Path.Combine(_root, "work");
        Directory.CreateDirectory(_sessionsRoot);
        Directory.CreateDirectory(_cwd);
    }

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

    private string CreateSession(string id, string message = "hello reader")
    {
        using var store = SessionStore.Create(_sessionsRoot, _cwd, sessionId: id, model: "fake/model");
        store.AppendUserMessage(message);
        return store.LogsDirectory;
    }

    private ToolInvocation Invocation(string sessionId, string logsDirectory) => new()
    {
        CallId = "call-1",
        Arguments = JsonDocument.Parse("{}").RootElement.Clone(),
        SessionId = sessionId,
        Cwd = _cwd,
        LogsDirectory = logsDirectory,
    };

    [Fact]
    public void TryRead_ResolvesCurrentAndExplicitSessionIds()
    {
        var logs = CreateSession("s-one", "content-one");
        CreateSession("s-two", "content-two");
        var reader = new WaitSessionReader(_sessionsRoot);

        Assert.True(reader.TryRead(Invocation("s-one", logs), "wait://session/current", out var current, out var currentError));
        Assert.Null(currentError);
        Assert.Contains("# session s-one", current);
        Assert.Contains("content-one", current);

        Assert.True(reader.TryRead(Invocation("s-one", logs), "wait://session/s-two", out var explicitText, out var explicitError));
        Assert.Null(explicitError);
        Assert.Contains("# session s-two", explicitText);
        Assert.Contains("content-two", explicitText);
    }

    [Fact]
    public void TryRead_MissingAndInvalidUris_ReturnErrors()
    {
        var logs = CreateSession("s-one");
        var reader = new WaitSessionReader(_sessionsRoot);

        Assert.False(reader.TryRead(Invocation("s-one", logs), "wait://session/missing", out var missing, out var missingError));
        Assert.Equal(string.Empty, missing);
        Assert.Contains("Session not found", missingError);

        Assert.False(reader.TryRead(Invocation("s-one", logs), "wait://session/../escape", out _, out var invalidError));
        Assert.Contains("Invalid session id", invalidError);

        Assert.False(reader.TryRead(Invocation(string.Empty, logs), "wait://session/current", out _, out var currentError));
        Assert.Contains("No current session", currentError);
    }

    [Fact]
    public void ResolveSessionRoot_PrefersInjectedRootThenDerivesFromLogsDirectory()
    {
        var logs = CreateSession("s-one");
        var invocation = Invocation("s-one", logs);

        var injected = new WaitSessionReader(_sessionsRoot);
        Assert.Equal(_sessionsRoot, injected.ResolveSessionRoot(invocation));

        var derived = new WaitSessionReader(sessionRoot: null);
        Assert.Equal(_sessionsRoot, derived.ResolveSessionRoot(invocation));
        Assert.Equal(_sessionsRoot, derived.ResolveSessionRoot(logs));
    }
}
