using System.Text.Json;
using Wait.Cli.Config;

namespace Wait.Cli.Tools.Builtin;

/// <summary>OpenCode-compatible read-only web fetch tool: GET a URL and return markdown, text, or raw HTML.</summary>
public sealed class WebFetchTool : ITool
{
    private const int DefaultTimeoutSec = 30;
    private const int MaxTimeoutSec = 120;

    private readonly HttpClient _client;

    public WebFetchTool(WaitConfig? config = null, HttpClient? httpClient = null)
    {
        _client = httpClient ?? WebTools.DefaultClient;
    }

    public string Name => "webfetch";

    public string Description =>
        "Fetch a URL over HTTP or HTTPS and return its content as readable markdown (default), plain text, or raw HTML. Read-only; does not write local files.";

    public string ParametersJsonSchema =>
        """{"type":"object","properties":{"url":{"type":"string","description":"The URL to fetch (http or https)"},"format":{"type":"string","enum":["markdown","text","html"],"default":"markdown","description":"Output format: markdown (default), text, or html"},"timeout":{"type":"integer","minimum":1,"maximum":120,"default":30,"description":"Timeout in seconds (default 30, max 120)"}},"required":["url"]}""";

    public string PermissionAction => ToolActions.WebFetch;

    public string PermissionResource(JsonElement arguments, string cwd) =>
        ToolArguments.TryReadString(arguments, "url").Trim();

    public async Task<ToolResult> ExecuteAsync(ToolInvocation invocation, CancellationToken ct)
    {
        var args = invocation.Arguments;
        if (!ToolArguments.IsObject(args))
        {
            return ToolArguments.Error("Arguments must be a JSON object.");
        }

        if (!ToolArguments.TryGetRequiredString(args, "url", out var rawUrl, out var error))
        {
            return ToolArguments.Error(error);
        }

        rawUrl = rawUrl.Trim();
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return ToolArguments.Error("Argument 'url' must be an absolute http or https URL.");
        }

        if (!ToolArguments.TryGetOptionalString(args, "format", out var formatOpt, out error))
        {
            return ToolArguments.Error(error);
        }

        var format = string.IsNullOrWhiteSpace(formatOpt) ? "markdown" : formatOpt.Trim().ToLowerInvariant();
        if (format is not ("markdown" or "text" or "html"))
        {
            return ToolArguments.Error("Argument 'format' must be one of: markdown, text, html.");
        }

        if (!ToolArguments.TryGetOptionalInt(args, "timeout", out var timeoutOpt, out error))
        {
            return ToolArguments.Error(error);
        }

        var timeoutSec = timeoutOpt ?? DefaultTimeoutSec;
        if (timeoutSec < 1)
        {
            return ToolArguments.Error("Argument 'timeout' must be >= 1.");
        }

        if (timeoutSec > MaxTimeoutSec)
        {
            timeoutSec = MaxTimeoutSec;
        }

        var accept = format == "html"
            ? "text/html, application/xhtml+xml;q=0.9, */*;q=0.8"
            : "text/markdown;q=1.0, text/html;q=0.9, text/plain;q=0.8, */*;q=0.5";

        WebTools.FetchResponse response;
        try
        {
            response = await WebTools.FetchAsync(
                _client,
                uri,
                accept,
                TimeSpan.FromSeconds(timeoutSec),
                WebTools.MaxFetchBytes,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToolArguments.Error($"Request timed out after {timeoutSec}s: {rawUrl}");
        }
        catch (HttpRequestException ex)
        {
            return ToolArguments.Error($"Request failed: {ex.Message}");
        }

        if (response.StatusCode >= 400)
        {
            var snippet = WebTools.Snippet(response.Body);
            return new ToolResult(
                $"HTTP {response.StatusCode}\n\n{snippet}",
                IsError: true,
                Title: $"webfetch: HTTP {response.StatusCode}");
        }

        var isHtml = WebTools.LooksLikeHtml(response.ContentType, response.Body);
        var output = format == "html"
            ? response.Body
            : isHtml
                ? WebTools.ConvertHtmlToText(response.Body, markdown: format == "markdown", ct)
                : response.Body;

        var capped = WebTools.CapOutput(output);
        if (response.Truncated)
        {
            capped += $"\n\n[Response truncated at {WebTools.MaxFetchBytes} bytes.]";
        }

        return new ToolResult(capped, Title: $"webfetch: {uri.Host}");
    }
}
