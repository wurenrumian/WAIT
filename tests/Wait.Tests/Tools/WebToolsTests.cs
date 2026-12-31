using System.Net;
using System.Text;
using System.Text.Json;
using Wait.Cli.Config;
using Wait.Cli.Tools;
using Wait.Cli.Tools.Builtin;
using Wait.Tests.Platform;
using Wait.Tests.Tools;
using Xunit;

namespace Wait.Tests.Tools;

public sealed class WebToolsTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;

        public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;

        public List<HttpRequestMessage> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(_respond(request));
        }
    }

    private const int MaxFetchBytes = 2 * 1024 * 1024;

    private static HttpClient CreateClient(HttpMessageHandler handler) =>
        new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };

    private static HttpResponseMessage Response(HttpStatusCode status, string body, string mediaType = "text/html", string? charset = null)
    {
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(mediaType);
        if (charset is not null)
        {
            content.Headers.ContentType.CharSet = charset;
        }

        return new HttpResponseMessage(status) { Content = content };
    }

    private static WebFetchTool FetchTool(StubHandler handler, WaitConfig? config = null) =>
        new(config, CreateClient(handler));

    [Fact]
    public async Task WebFetch_HtmlToMarkdown_Text_AndRaw()
    {
        const string html = """
            <!doctype html><html><head><title>Sample</title><style>.x{color:red}</style></head>
            <body><h1>Hello &amp; World</h1><script>alert(1)</script>
            <p>See <a href="https://example.com/page">the page</a> for <b>bold</b> and <code>code</code>.</p>
            <ul><li>One</li><li>Two</li></ul>
            <pre>line1
            line2</pre></body></html>
            """;
        var handler = new StubHandler(_ => Response(HttpStatusCode.OK, html));
        using var harness = new ToolHarness();

        var md = await FetchTool(handler).ExecuteAsync(
            new ToolInvocation { CallId = "c1", Arguments = JsonSerializer.SerializeToElement(new { url = "https://example.com/a" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.False(md.IsError, md.Output);
        Assert.Contains("# Hello & World", md.Output);
        Assert.Contains("[the page](https://example.com/page)", md.Output);
        Assert.Contains("**bold**", md.Output);
        Assert.Contains("`code`", md.Output);
        Assert.Contains("- One", md.Output);
        Assert.Contains("```\nline1\nline2\n```", md.Output);
        Assert.DoesNotContain("alert(1)", md.Output);
        Assert.DoesNotContain("color:red", md.Output);

        var text = await FetchTool(handler).ExecuteAsync(
            new ToolInvocation { CallId = "c2", Arguments = JsonSerializer.SerializeToElement(new { url = "https://example.com/a", format = "text" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.False(text.IsError, text.Output);
        Assert.Contains("Hello & World", text.Output);
        Assert.DoesNotContain("**bold**", text.Output);
        Assert.DoesNotContain("# Hello", text.Output);

        var raw = await FetchTool(handler).ExecuteAsync(
            new ToolInvocation { CallId = "c3", Arguments = JsonSerializer.SerializeToElement(new { url = "https://example.com/a", format = "html" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.False(raw.IsError, raw.Output);
        Assert.Contains("<h1>Hello", raw.Output);
    }

    [Fact]
    public async Task WebFetch_PlainTextAndCharset_AreDecoded()
    {
        var handler = new StubHandler(_ =>
        {
            var bytes = new byte[] { (byte)'c', (byte)'a', (byte)'f', 0xE9 };
            var content = new ByteArrayContent(bytes);
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/plain") { CharSet = "iso-8859-1" };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var harness = new ToolHarness();
        var result = await FetchTool(handler).ExecuteAsync(
            new ToolInvocation { CallId = "c1", Arguments = JsonSerializer.SerializeToElement(new { url = "https://example.com/plain" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.False(result.IsError, result.Output);
        Assert.Equal("café", result.Output);
    }

    [Fact]
    public async Task WebFetch_Errors_InvalidUrl_Non2xx_AndTruncation()
    {
        var handler = new StubHandler(req => req.RequestUri!.AbsolutePath == "/404"
            ? Response(HttpStatusCode.NotFound, "not here")
            : Response(HttpStatusCode.OK, new string('a', MaxFetchBytes + 10), "text/plain"));
        using var harness = new ToolHarness();
        var tool = FetchTool(handler);

        var bad = await tool.ExecuteAsync(
            new ToolInvocation { CallId = "c1", Arguments = JsonSerializer.SerializeToElement(new { url = "file:///etc/passwd" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.True(bad.IsError);
        Assert.Contains("http or https", bad.Output);

        var notFound = await tool.ExecuteAsync(
            new ToolInvocation { CallId = "c2", Arguments = JsonSerializer.SerializeToElement(new { url = "https://example.com/404" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.True(notFound.IsError);
        Assert.Contains("HTTP 404", notFound.Output);
        Assert.Contains("not here", notFound.Output);

        var truncated = await tool.ExecuteAsync(
            new ToolInvocation { CallId = "c3", Arguments = JsonSerializer.SerializeToElement(new { url = "https://example.com/big" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.False(truncated.IsError);
        Assert.Contains("[Response truncated at", truncated.Output);
        Assert.Contains("[Output truncated to", truncated.Output);
    }

    [Fact]
    public async Task WebFetch_PermissionActionAndResource()
    {
        var tool = new WebFetchTool();
        Assert.Equal("webfetch", tool.PermissionAction);
        var args = JsonSerializer.SerializeToElement(new { url = "  https://example.com/x  " });
        Assert.Equal("https://example.com/x", tool.PermissionResource(args, "."));
        Assert.Contains("\"url\"", tool.ParametersJsonSchema);
    }

    [Fact]
    public async Task WebSearch_DuckDuckGo_ParsesResultsAndHonorsNumResults()
    {
        const string html = """
            <div class="result"><a rel="nofollow" class="result__a" href="//duckduckgo.com/l/?uddg=https%3A%2F%2Fdotnet.microsoft.com%2F&rut=abc">Dotnet <b>Home</b></a>
            <a class="result__snippet" href="x">The official .NET site &amp; docs</a></div>
            <div class="result"><a class="result__a" href="https://example.org/second">Second</a>
            <a class="result__snippet" href="x">Second snippet</a></div>
            """;
        var handler = new StubHandler(req =>
        {
            Assert.Contains("q=dotnet+search", req.RequestUri!.Query.Replace("%20", "+"));
            return Response(HttpStatusCode.OK, html);
        });
        using var harness = new ToolHarness();
        var tool = new WebSearchTool(new WaitConfig { Websearch = new WebSearchConfig() }, CreateClient(handler));

        var result = await tool.ExecuteAsync(
            new ToolInvocation { CallId = "c1", Arguments = JsonSerializer.SerializeToElement(new { query = "dotnet search", numResults = 1 }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.False(result.IsError, result.Output);
        Assert.Contains("1. Dotnet Home", result.Output);
        Assert.Contains("https://dotnet.microsoft.com/", result.Output);
        Assert.Contains("The official .NET site & docs", result.Output);
        Assert.DoesNotContain("Second", result.Output);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task WebSearch_ExaAndTavily_UseApiKeyAndParseJson()
    {
        var handler = new StubHandler(req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/exa")
            {
                Assert.True(req.Headers.TryGetValues("x-api-key", out var key) && key.First() == "exa-key");
                return Response(HttpStatusCode.OK, """{"results":[{"title":"Exa Hit","url":"https://exa.example/1","text":"Exa snippet"}]}""", "application/json");
            }

            Assert.Equal("Bearer tav-key", req.Headers.Authorization?.ToString());
            return Response(HttpStatusCode.OK, """{"results":[{"title":"Tav Hit","url":"https://tav.example/2","content":"Tav snippet"}]}""", "application/json");
        });
        using var harness = new ToolHarness();

        var exa = new WebSearchTool(
            new WaitConfig { Websearch = new WebSearchConfig { Provider = "exa", ApiKey = "exa-key", Endpoint = "https://api.test/exa" } },
            CreateClient(handler));
        var exaResult = await exa.ExecuteAsync(
            new ToolInvocation { CallId = "c1", Arguments = JsonSerializer.SerializeToElement(new { query = "q" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.False(exaResult.IsError, exaResult.Output);
        Assert.Contains("Exa Hit", exaResult.Output);
        Assert.Contains("https://exa.example/1", exaResult.Output);
        Assert.Contains("Exa snippet", exaResult.Output);

        var tavily = new WebSearchTool(
            new WaitConfig { Websearch = new WebSearchConfig { Provider = "tavily", ApiKey = "tav-key", Endpoint = "https://api.test/tavily" } },
            CreateClient(handler));
        var tavilyResult = await tavily.ExecuteAsync(
            new ToolInvocation { CallId = "c2", Arguments = JsonSerializer.SerializeToElement(new { query = "q" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.False(tavilyResult.IsError, tavilyResult.Output);
        Assert.Contains("Tav Hit", tavilyResult.Output);
        Assert.Contains("Tav snippet", tavilyResult.Output);
    }

    [Fact]
    public async Task WebSearch_MissingApiKey_UnknownProvider_AndEmptyResults()
    {
        using var harness = new ToolHarness();
        var handler = new StubHandler(_ => Response(HttpStatusCode.OK, "<html><body>no results markup</body></html>"));
        var client = CreateClient(handler);

        var noKey = new WebSearchTool(new WaitConfig { Websearch = new WebSearchConfig { Provider = "exa" } }, client);
        var noKeyResult = await noKey.ExecuteAsync(
            new ToolInvocation { CallId = "c1", Arguments = JsonSerializer.SerializeToElement(new { query = "q" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.True(noKeyResult.IsError);
        Assert.Contains("requires websearch.apiKey", noKeyResult.Output);

        var unknown = new WebSearchTool(new WaitConfig { Websearch = new WebSearchConfig { Provider = "nope" } }, client);
        var unknownResult = await unknown.ExecuteAsync(
            new ToolInvocation { CallId = "c2", Arguments = JsonSerializer.SerializeToElement(new { query = "q" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.True(unknownResult.IsError);
        Assert.Contains("Unknown websearch provider", unknownResult.Output);

        var empty = new WebSearchTool(new WaitConfig { Websearch = new WebSearchConfig() }, client);
        var emptyResult = await empty.ExecuteAsync(
            new ToolInvocation { CallId = "c3", Arguments = JsonSerializer.SerializeToElement(new { query = "q" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.False(emptyResult.IsError);
        Assert.Contains("No results found", emptyResult.Output);
    }

    [Fact]
    public void WebSearch_Disabled_NotRegistered_WebFetchAlwaysRegistered()
    {
        using var disabled = new ToolHarness(new WaitConfig
        {
            Shell = new ShellConfig { Kind = "auto", TimeoutMs = 15000 },
            ToolOutput = new ToolOutputConfig(),
            Images = new ImagesConfig(),
            Websearch = new WebSearchConfig { Enabled = false },
        });
        Assert.True(disabled.Registry.TryGet("webfetch", out _));
        Assert.False(disabled.Registry.TryGet("websearch", out _));

        using var enabled = new ToolHarness();
        Assert.True(enabled.Registry.TryGet("webfetch", out _));
        Assert.True(enabled.Registry.TryGet("websearch", out _));
    }

    [Fact]
    public void WebSearchConfig_LoadsFieldsAndSchema()
    {
        using var temp = new TempDirectory("w8-webcfg-");
        var configPath = temp.Combine("config.jsonc");
        File.WriteAllText(configPath, """
            {
              "websearch": { "provider": "tavily", "apiKey": "{env:TAVILY_KEY}", "endpoint": "https://example.test/search", "maxResults": 7, "timeoutMs": 9000 }
            }
            """);
        var result = ConfigLoader.Load(new ConfigLoadOptions
        {
            Cwd = temp.Root,
            OverlayPath = configPath,
            OmpAgentDir = temp.Combine("omp"),
            Env = new Dictionary<string, string> { ["TAVILY_KEY"] = "secret-123" },
        });
        Assert.Equal("tavily", result.Config.Websearch!.Provider);
        Assert.Equal("secret-123", result.Config.Websearch.ApiKey);
        Assert.Equal("https://example.test/search", result.Config.Websearch.Endpoint);
        Assert.Equal(7, result.Config.Websearch.MaxResults);
        Assert.Equal(9000, result.Config.Websearch.TimeoutMs);
        Assert.Contains("\"provider\"", ConfigLoader.GenerateSchema());
    }
}
