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
    public async Task WebFetch_BlocksLoopbackAndMetadataIps_AndRedirectToLoopback()
    {
        var handler = new StubHandler(req =>
        {
            if (req.RequestUri!.AbsoluteUri == "https://example.com/redirect")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://127.0.0.1/secret");
                return redirect;
            }

            if (req.RequestUri.AbsoluteUri == "https://example.com/downgrade")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://example.com/plain");
                return redirect;
            }

            return Response(HttpStatusCode.OK, "should not be reached");
        });
        using var harness = new ToolHarness();
        var tool = FetchTool(handler);

        foreach (var url in new[] { "http://127.0.0.1/admin", "http://169.254.169.254/latest/meta-data/", "http://[::1]/x", "http://10.0.0.5/" })
        {
            var blocked = await tool.ExecuteAsync(
                new ToolInvocation { CallId = "c", Arguments = JsonSerializer.SerializeToElement(new { url }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
                CancellationToken.None);
            Assert.True(blocked.IsError, url);
        }

        Assert.Empty(handler.Requests);

        var redirected = await tool.ExecuteAsync(
            new ToolInvocation { CallId = "c2", Arguments = JsonSerializer.SerializeToElement(new { url = "https://example.com/redirect" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.True(redirected.IsError);
        Assert.Contains("Blocked", redirected.Output, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);

        var downgraded = await tool.ExecuteAsync(
            new ToolInvocation { CallId = "c3", Arguments = JsonSerializer.SerializeToElement(new { url = "https://example.com/downgrade" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);
        Assert.True(downgraded.IsError);
        Assert.Contains("downgrade", downgraded.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WebFetch_HeadingsH1ThroughH6_PreserveLevels()
    {
        const string html = "<h1>One</h1><h2>Two</h2><h3>Three</h3><h4>Four</h4><h5>Five</h5><h6>Six</h6>";
        var handler = new StubHandler(_ => Response(HttpStatusCode.OK, html));
        using var harness = new ToolHarness();
        var result = await FetchTool(handler).ExecuteAsync(
            new ToolInvocation { CallId = "c1", Arguments = JsonSerializer.SerializeToElement(new { url = "https://example.com/h" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Contains("# One", result.Output);
        Assert.Contains("## Two", result.Output);
        Assert.Contains("### Three", result.Output);
        Assert.Contains("#### Four", result.Output);
        Assert.Contains("##### Five", result.Output);
        Assert.Contains("###### Six", result.Output);
        Assert.DoesNotContain("## One", result.Output);
    }

    [Fact]
    public async Task WebSearch_Exa_DoesNotSendBearerAuthorization()
    {
        var handler = new StubHandler(req =>
        {
            Assert.True(req.Headers.TryGetValues("x-api-key", out var keys) && keys.First() == "exa-key");
            Assert.False(req.Headers.Contains("Authorization"));
            return Response(HttpStatusCode.OK, """{"results":[{"title":"T","url":"https://e/1","text":"S"}]}""", "application/json");
        });
        using var harness = new ToolHarness();
        var tool = new WebSearchTool(
            new WaitConfig { Websearch = new WebSearchConfig { Provider = "exa", ApiKey = "exa-key", Endpoint = "https://api.test/exa" } },
            CreateClient(handler));

        var result = await tool.ExecuteAsync(
            new ToolInvocation { CallId = "c1", Arguments = JsonSerializer.SerializeToElement(new { query = "q" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Contains("T", result.Output);
    }

    [Fact]
    public void WebFetch_AdversarialHtml_NoReDoS()
    {
        var html = "<pre>" + string.Concat(Enumerable.Repeat("<a href=\"x\"", 4000)) + string.Concat(Enumerable.Repeat("<!--", 2000));
        var webToolsType = typeof(WebFetchTool).Assembly.GetType("Wait.Cli.Tools.Builtin.WebTools", throwOnError: true)!;
        var htmlToText = webToolsType.GetMethod("HtmlToText")!;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var output = (string)htmlToText.Invoke(null, new object[] { html, true })!;
        sw.Stop();
        Assert.NotNull(output);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(4), $"HtmlToText took {sw.Elapsed.TotalSeconds:F2}s");
    }

    [Fact]
    public async Task WebSearch_DdgMissingSnippet_DoesNotMisalignUrls()
    {
        const string html = """
            <div class="result"><a class="result__a" href="https://a.example/1">Alpha</a></div>
            <div class="result"><a class="result__a" href="https://b.example/2">Bravo</a>
            <a class="result__snippet" href="x">Bravo snippet</a></div>
            """;
        var handler = new StubHandler(_ => Response(HttpStatusCode.OK, html));
        using var harness = new ToolHarness();
        var tool = new WebSearchTool(new WaitConfig { Websearch = new WebSearchConfig() }, CreateClient(handler));

        var result = await tool.ExecuteAsync(
            new ToolInvocation { CallId = "c1", Arguments = JsonSerializer.SerializeToElement(new { query = "q" }), SessionId = "s", Cwd = harness.Cwd, LogsDirectory = harness.LogsDirectory },
            CancellationToken.None);

        Assert.False(result.IsError, result.Output);
        Assert.Contains("1. Alpha", result.Output);
        Assert.Contains("https://a.example/1", result.Output);
        Assert.Contains("2. Bravo", result.Output);
        Assert.Contains("https://b.example/2", result.Output);
        Assert.Contains("Bravo snippet", result.Output);
        // The snippet belongs to Bravo, so it must appear after Bravo's URL line.
        var bravoIndex = result.Output.IndexOf("https://b.example/2", StringComparison.Ordinal);
        var snippetIndex = result.Output.IndexOf("Bravo snippet", StringComparison.Ordinal);
        Assert.True(snippetIndex > bravoIndex);
    }

    [Fact]
    public void HtmlToText_PreInsideComment_DoesNotLeak_AndImgAttributeOrderIndependent()
    {
        var html = "<!-- <pre>secret()</pre> --><p>visible</p>" +
                   "<img alt=\"pic\" src=\"https://example.com/i.png\">" +
                   "<script>evil()</script>";
        var webToolsType = typeof(WebFetchTool).Assembly.GetType("Wait.Cli.Tools.Builtin.WebTools", throwOnError: true)!;
        var htmlToText = webToolsType.GetMethod("HtmlToText")!;

        var md = (string)htmlToText.Invoke(null, new object[] { html, true })!;

        Assert.DoesNotContain("secret", md);
        Assert.DoesNotContain("evil", md);
        Assert.Contains("visible", md);
        Assert.Contains("![pic](https://example.com/i.png)", md);
    }

    [Fact]
    public void Decode_StripsUtf8BomAndHandlesTruncatedTail()
    {
        var webToolsType = typeof(WebFetchTool).Assembly.GetType("Wait.Cli.Tools.Builtin.WebTools", throwOnError: true)!;
        var decode = webToolsType.GetMethod("Decode")!;
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF, (byte)'h', (byte)'i' };
        Assert.Equal("hi", (string)decode.Invoke(null, new object[] { bytes, "utf-8" })!);

        // Truncated multi-byte UTF-8 sequence at the end is dropped, not mangled.
        var truncated = Encoding.UTF8.GetBytes("abc中").AsSpan(0, 4).ToArray();
        Assert.Equal("abc", (string)decode.Invoke(null, new object[] { truncated, "utf-8" })!);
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
