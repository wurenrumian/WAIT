using System.Text.Json;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class CompactToolTests
{
    private static async Task<(ToolResult Result, List<CompactRequestArgs> Requests)> RunAsync(
        string? argsJson,
        Func<CompactRequestArgs, CompactRequestResult>? handler = null,
        bool noCallback = false)
    {
        var tool = new CompactTool();
        var requests = new List<CompactRequestArgs>();
        JsonElement arguments = default;
        if (argsJson is not null)
        {
            using var doc = JsonDocument.Parse(argsJson);
            arguments = doc.RootElement.Clone();
        }

        var invocation = new ToolInvocation
        {
            CallId = "call-1",
            Arguments = arguments,
            SessionId = "session-1",
            Cwd = "",
            LogsDirectory = "",
            RequestCompact = noCallback
                ? null
                : request =>
                {
                    requests.Add(request);
                    return (handler ?? (static _ => new CompactRequestResult(true, "Compaction requested: queued for the next model step.")))(request);
                },
        };
        var result = await tool.ExecuteAsync(invocation, CancellationToken.None);
        return (result, requests);
    }

    [Fact]
    public void Metadata_UsesCompactAction()
    {
        var tool = new CompactTool();
        Assert.Equal("compact", tool.Name);
        Assert.Equal(ToolActions.Compact, tool.PermissionAction);
        Assert.Equal(string.Empty, tool.PermissionResource(default, "/work"));
    }

    [Fact]
    public async Task Execute_RegistersTrimmedGuidance_AndComposesAck()
    {
        var (result, requests) = await RunAsync("""
            {
              "focus": "  keep the parser work  ",
              "keep": ["src/A.cs:42 must stay", "  user wants no new deps  "],
              "forNext": "  add the missing test  ",
              "notes": "  next: run dotnet test  "
            }
            """);

        Assert.False(result.IsError);
        Assert.Contains("Compaction requested", result.Output);
        var request = Assert.Single(requests);
        Assert.Equal("keep the parser work", request.Focus);
        Assert.Equal(new[] { "src/A.cs:42 must stay", "user wants no new deps" }, request.Keep);
        Assert.Equal("add the missing test", request.ForNext);
        Assert.Equal("next: run dotnet test", request.Notes);
    }

    [Fact]
    public async Task Execute_EmptyArguments_RegistersBlankRequest()
    {
        var (result, requests) = await RunAsync("{}");

        Assert.False(result.IsError);
        var request = Assert.Single(requests);
        Assert.Null(request.Focus);
        Assert.Null(request.Keep);
        Assert.Null(request.ForNext);
        Assert.Null(request.Notes);
    }

    [Fact]
    public async Task Execute_TruncatesOversizedNotes_AndMentionsTruncation()
    {
        var oversized = new string('x', CompactTool.MaxNotesChars + 500) + "\U0001F600";
        var json = JsonSerializer.Serialize(new { notes = oversized });

        var (result, requests) = await RunAsync(json);

        Assert.False(result.IsError);
        Assert.Contains("truncated", result.Output, StringComparison.OrdinalIgnoreCase);
        var request = Assert.Single(requests);
        Assert.NotNull(request.Notes);
        Assert.StartsWith(new string('x', CompactTool.MaxNotesChars), request.Notes, StringComparison.Ordinal);
        Assert.EndsWith("[notes truncated]", request.Notes, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Execute_KeepTooManyItems_ReturnsErrorWithoutRegistering()
    {
        var json = JsonSerializer.Serialize(new { keep = Enumerable.Range(0, CompactTool.MaxKeepItems + 1).Select(i => $"fact {i}").ToArray() });

        var (result, requests) = await RunAsync(json);

        Assert.True(result.IsError);
        Assert.Contains("maximum", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(requests);
    }

    [Fact]
    public async Task Execute_KeepNotStringArray_ReturnsError()
    {
        var (result, requests) = await RunAsync("""{"keep":"not-an-array"}""");
        Assert.True(result.IsError);
        Assert.Empty(requests);

        var (badItem, badRequests) = await RunAsync("""{"keep":[1,2]}""");
        Assert.True(badItem.IsError);
        Assert.Empty(badRequests);
    }

    [Fact]
    public async Task Execute_WhenSessionRejectsRequest_ReturnsError()
    {
        var (result, requests) = await RunAsync(
            """{"focus":"x"}""",
            _ => new CompactRequestResult(false, "Compaction was already requested in this turn; continue with the current context."));

        Assert.True(result.IsError);
        Assert.Equal("Compaction was already requested in this turn; continue with the current context.", result.Output);
        Assert.Single(requests);
    }

    [Fact]
    public async Task Execute_WithoutSessionCallback_ReturnsError()
    {
        var (result, requests) = await RunAsync("{}", noCallback: true);

        Assert.True(result.IsError);
        Assert.Contains("not available", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(requests);
    }
}
