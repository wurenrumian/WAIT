using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wait.Cli.Config;

namespace Wait.Cli.Tools.Builtin;

/// <summary>
/// Read-only web search tool. Default provider is DuckDuckGo HTML (no API key); Exa and Tavily are
/// available via <c>websearch.provider</c> + <c>websearch.apiKey</c>.
/// </summary>
public sealed partial class WebSearchTool : ITool
{
    private const int DefaultMaxResults = 5;
    private const int MaxResultsCap = 10;
    private const int DefaultTimeoutMs = 20_000;
    private const int MaxResponseBytes = 1 * 1024 * 1024;

    private readonly HttpClient _client;
    private readonly WebSearchConfig _config;

    public WebSearchTool(WaitConfig? config = null, HttpClient? httpClient = null)
    {
        _config = config?.Websearch ?? new WebSearchConfig();
        _client = httpClient ?? WebTools.DefaultClient;
    }

    public string Name => "websearch";

    public string Description =>
        "Search the web and return ranked results (title, URL, snippet). Read-only; does not write local files.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"query":{"type":"string","description":"Search query"},"numResults":{"type":"integer","minimum":1,"maximum":10,"default":5,"description":"Number of results to return (1-10, default 5)"}},"required":["query"]}""";

    public string PermissionAction => ToolActions.WebSearch;

    public string PermissionResource(JsonElement arguments, string cwd) =>
        ToolArguments.TryReadString(arguments, "query").Trim();

    private sealed record SearchHit(string Title, string Url, string Snippet);

    public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        var args = invocation.Arguments;
        if (!ToolArguments.IsObject(args))
        {
            return ToolArguments.Error("Arguments must be a JSON object.");
        }

        if (!ToolArguments.TryGetRequiredString(args, "query", out var query, out var error))
        {
            return ToolArguments.Error(error);
        }

        query = query.Trim();
        if (query.Length == 0)
        {
            return ToolArguments.Error("Argument 'query' must not be empty.");
        }

        if (!ToolArguments.TryGetOptionalInt(args, "numResults", out var numOpt, out error))
        {
            return ToolArguments.Error(error);
        }

        var numResults = numOpt ?? _config.MaxResults ?? DefaultMaxResults;
        if (numResults < 1)
        {
            return ToolArguments.Error("Argument 'numResults' must be >= 1.");
        }

        if (numResults > MaxResultsCap)
        {
            numResults = MaxResultsCap;
        }

        var provider = string.IsNullOrWhiteSpace(_config.Provider) ? "duckduckgo" : _config.Provider.Trim().ToLowerInvariant();
        var timeoutMs = _config.TimeoutMs is > 0 ? _config.TimeoutMs.Value : DefaultTimeoutMs;

        List<SearchHit> hits;
        try
        {
            hits = provider switch
            {
                "duckduckgo" => await SearchDuckDuckGoAsync(query, numResults, timeoutMs, ct).ConfigureAwait(false),
                "exa" => await SearchExaAsync(query, numResults, timeoutMs, ct).ConfigureAwait(false),
                "tavily" => await SearchTavilyAsync(query, numResults, timeoutMs, ct).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Unknown websearch provider '{provider}' (expected duckduckgo, exa, or tavily)."),
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolArguments.Error($"Web search timed out after {timeoutMs} ms.");
        }
        catch (HttpRequestException ex)
        {
            return ToolArguments.Error($"Web search failed: {ex.Message}");
        }
        catch (UriFormatException ex)
        {
            return ToolArguments.Error($"Web search failed: invalid endpoint URL ({ex.Message}).");
        }
        catch (JsonException ex)
        {
            return ToolArguments.Error($"Web search failed: invalid JSON response ({ex.Message}).");
        }
        catch (InvalidOperationException ex)
        {
            return ToolArguments.Error(ex.Message);
        }

        if (hits.Count == 0)
        {
            return new ToolResult("No results found.");
        }

        var sb = new StringBuilder();
        for (var i = 0; i < hits.Count; i++)
        {
            var hit = hits[i];
            sb.Append(i + 1).Append(". ");
            sb.Append(string.IsNullOrWhiteSpace(hit.Title) ? hit.Url : hit.Title).Append('\n');
            if (!string.IsNullOrWhiteSpace(hit.Url))
            {
                sb.Append("   ").Append(hit.Url).Append('\n');
            }

            if (!string.IsNullOrWhiteSpace(hit.Snippet))
            {
                sb.Append("   ").Append(WebTools.TruncateText(hit.Snippet.Replace('\n', ' ').Trim(), 300)).Append('\n');
            }
        }

        return new ToolResult(WebTools.CapOutput(sb.ToString().TrimEnd()), Title: $"websearch: {query}");
    }

    private async Task<List<SearchHit>> SearchDuckDuckGoAsync(string query, int numResults, int timeoutMs, CancellationToken ct)
    {
        var endpoint = string.IsNullOrWhiteSpace(_config.Endpoint) ? "https://html.duckduckgo.com/html/" : _config.Endpoint.Trim();
        var sep = endpoint.Contains('?') ? "&" : "?";
        var uri = new Uri(endpoint + sep + "q=" + Uri.EscapeDataString(query));
        var response = await WebTools.FetchAsync(
            _client,
            uri,
            "text/html,application/xhtml+xml;q=0.9,*/*;q=0.5",
            TimeSpan.FromMilliseconds(timeoutMs),
            MaxResponseBytes,
            ct).ConfigureAwait(false);
        if (response.StatusCode >= 400)
        {
            throw new InvalidOperationException($"Web search failed: HTTP {response.StatusCode}");
        }

        var hits = new List<SearchHit>();
        foreach (Match block in DdgResultBlockRegex().Matches(response.Body))
        {
            if (hits.Count >= numResults)
            {
                break;
            }

            var body = block.Groups[1].Value;
            var link = DdgLinkRegex().Match(body);
            if (!link.Success)
            {
                continue;
            }

            var href = WebTools.ParseHtmlEntities(link.Groups[1].Value);
            var title = WebTools.HtmlToText(link.Groups[2].Value, markdown: false).Trim();
            var url = DecodeDuckDuckGoUrl(href);
            var snippetMatch = DdgSnippetRegex().Match(body);
            var snippet = snippetMatch.Success
                ? WebTools.HtmlToText(snippetMatch.Groups[1].Value, markdown: false).Trim()
                : string.Empty;
            if (url.Length == 0 && title.Length == 0)
            {
                continue;
            }

            hits.Add(new SearchHit(title, url, snippet));
        }

        return hits;
    }

    private async Task<List<SearchHit>> SearchExaAsync(string query, int numResults, int timeoutMs, CancellationToken ct)
    {
        var apiKey = _config.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("websearch provider 'exa' requires websearch.apiKey.");
        }

        var endpoint = string.IsNullOrWhiteSpace(_config.Endpoint) ? "https://api.exa.ai/search" : _config.Endpoint.Trim();
        var escapedQuery = System.Text.Json.JsonEncodedText.Encode(query).ToString();
        var body = $"{{\"query\":\"{escapedQuery}\",\"numResults\":{numResults},\"contents\":{{\"text\":{{\"maxCharacters\":300}}}}}}";
        var response = await WebTools.PostAsync(
            _client,
            new Uri(endpoint),
            body,
            apiKey,
            "x-api-key",
            TimeSpan.FromMilliseconds(timeoutMs),
            MaxResponseBytes,
            ct).ConfigureAwait(false);
        if (response.StatusCode >= 400)
        {
            throw new InvalidOperationException($"Web search failed: HTTP {response.StatusCode} {WebTools.Snippet(response.Body, 200)}");
        }

        using var doc = JsonDocument.Parse(response.Body);
        var hits = new List<SearchHit>();
        if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in results.EnumerateArray())
            {
                if (hits.Count >= numResults)
                {
                    break;
                }

                var title = GetString(item, "title");
                var url = GetString(item, "url");
                var snippet = GetString(item, "text");
                if (snippet.Length == 0 && item.TryGetProperty("highlights", out var highlights) && highlights.ValueKind == JsonValueKind.Array)
                {
                    var first = highlights.EnumerateArray().FirstOrDefault();
                    if (first.ValueKind == JsonValueKind.String)
                    {
                        snippet = first.GetString() ?? string.Empty;
                    }
                }

                hits.Add(new SearchHit(title, url, snippet));
            }
        }

        return hits;
    }

    private async Task<List<SearchHit>> SearchTavilyAsync(string query, int numResults, int timeoutMs, CancellationToken ct)
    {
        var apiKey = _config.ApiKey;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException("websearch provider 'tavily' requires websearch.apiKey.");
        }

        var endpoint = string.IsNullOrWhiteSpace(_config.Endpoint) ? "https://api.tavily.com/search" : _config.Endpoint.Trim();
        var escapedQuery = System.Text.Json.JsonEncodedText.Encode(query).ToString();
        var body = $"{{\"query\":\"{escapedQuery}\",\"max_results\":{numResults},\"search_depth\":\"basic\",\"include_answer\":false}}";
        var response = await WebTools.PostAsync(
            _client,
            new Uri(endpoint),
            body,
            apiKey,
            apiKeyHeaderName: null,
            TimeSpan.FromMilliseconds(timeoutMs),
            MaxResponseBytes,
            ct).ConfigureAwait(false);
        if (response.StatusCode >= 400)
        {
            throw new InvalidOperationException($"Web search failed: HTTP {response.StatusCode} {WebTools.Snippet(response.Body, 200)}");
        }

        using var doc = JsonDocument.Parse(response.Body);
        var hits = new List<SearchHit>();
        if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in results.EnumerateArray())
            {
                if (hits.Count >= numResults)
                {
                    break;
                }

                hits.Add(new SearchHit(GetString(item, "title"), GetString(item, "url"), GetString(item, "content")));
            }
        }

        return hits;
    }

    private static string GetString(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString() ?? string.Empty
            : string.Empty;

    private static string DecodeDuckDuckGoUrl(string href)
    {
        if (href.StartsWith("//", StringComparison.Ordinal))
        {
            href = "https:" + href;
        }

        if (Uri.TryCreate(href, UriKind.Absolute, out var uri))
        {
            var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
            foreach (var pair in query)
            {
                var idx = pair.IndexOf('=');
                if (idx <= 0)
                {
                    continue;
                }

                if (pair[..idx].Equals("uddg", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        return Uri.UnescapeDataString(pair[(idx + 1)..]);
                    }
                    catch (UriFormatException)
                    {
                        return href;
                    }
                }
            }
        }

        return href;
    }

    private const int RegexTimeoutMs = 1000;

    [GeneratedRegex("<div[^>]*class=\"[^\"]*\\bresult\\b[^\"]*\"[^>]*>(.*?)</div>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex DdgResultBlockRegex();

    [GeneratedRegex("class=\"result__a\"[^>]*href=\"([^\"]+)\"[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex DdgLinkRegex();

    [GeneratedRegex("class=\"result__snippet\"[^>]*>(.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline, RegexTimeoutMs)]
    private static partial Regex DdgSnippetRegex();
}
