using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Wait.Cli.Protocol;
using Wait.Cli.Transport;

namespace Wait.Cli.Dialect;

public sealed record ContextCategory(string Name, long Tokens);

/// <summary>
/// Isolates host-specific ACP dialect text/error formatting from the core protocol and session runtime.
/// </summary>
public interface IAcpDialect
{
    int ProtocolVersion { get; }
    string AdvertisedVersion { get; }

    JsonRpcException CreateSessionBusyError();
    JsonRpcException CreateUnknownAcpModelError(string modelId);
    JsonRpcException CreateNoModelSelectedError();
    JsonRpcException CreateUnsupportedSessionError(string sessionId);

    string FormatModelSetReply(string modelId);
    string FormatUnknownModelReply(string modelId);
    string FormatContextReport(long windowTokens, IReadOnlyList<ContextCategory> categories);
    string FormatCompactionComplete(long tokensBefore, long tokensAfter, string summaryHint = "Context compacted.");
    string FormatCompactionFailed(string reason);

    JsonRpcException CreateProviderRequestFailedError(string message, int? retryAfterMs = null);
    JsonRpcException CreateNoApiKeyError(string providerOrEnv);
}

/// <summary>
/// Generic ACP dialect used by Orca's custom ACP agent path (WIt), plus stable text/error formats
/// that Orca recognizes for model switch, context report and compaction replies.
/// </summary>
public sealed class OrcaAcpDialect : IAcpDialect
{
    private static readonly string ResolvedVersion = ResolveAssemblyVersion();

    public int ProtocolVersion => 1;
    public string AdvertisedVersion => ResolvedVersion;

    private static string ResolveAssemblyVersion()
    {
        var raw = typeof(OrcaAcpDialect).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "1.0.0";
        }

        var plus = raw.IndexOf('+');
        var trimmed = plus >= 0 ? raw[..plus] : raw;
        return string.IsNullOrWhiteSpace(trimmed) ? "1.0.0" : trimmed.Trim();
    }

    public JsonRpcException CreateSessionBusyError()
    {
        var data = AcpJsonContext.ToElement(
            new SessionBusyErrorData("session_busy"),
            AcpJsonContext.Default.SessionBusyErrorData);
        return new JsonRpcException(-32003, "Session is busy.", data);
    }

    public JsonRpcException CreateUnknownAcpModelError(string modelId)
    {
        var data = AcpJsonContext.ToElement(
            new DetailsErrorData($"Unknown ACP model: {modelId}"),
            AcpJsonContext.Default.DetailsErrorData);
        return new JsonRpcException(-32603, $"Unknown ACP model: {modelId}", data);
    }

    public JsonRpcException CreateNoModelSelectedError()
    {
        var data = AcpJsonContext.ToElement(
            new DetailsErrorData("No model selected."),
            AcpJsonContext.Default.DetailsErrorData);
        return new JsonRpcException(-32603, "No model selected.", data);
    }

    public JsonRpcException CreateUnsupportedSessionError(string sessionId)
    {
        var data = AcpJsonContext.ToElement(
            new DetailsErrorData($"Unsupported ACP session: {sessionId}"),
            AcpJsonContext.Default.DetailsErrorData);
        return new JsonRpcException(-32603, $"Unsupported ACP session: {sessionId}", data);
    }

    // Orca failure classifier (TwC): /Provider request failed: ([\s\S]+)/ and retry-after-ms=...
    public JsonRpcException CreateProviderRequestFailedError(string message, int? retryAfterMs = null)
    {
        var detail = $"Provider request failed: {message}";
        if (retryAfterMs is > 0)
        {
            detail += $" (retry-after-ms={retryAfterMs.Value.ToString(CultureInfo.InvariantCulture)})";
        }

        var data = AcpJsonContext.ToElement(new DetailsErrorData(detail), AcpJsonContext.Default.DetailsErrorData);
        return new JsonRpcException(-32603, detail, data);
    }

    // Orca authenticationRequired: /No API key found for /
    public JsonRpcException CreateNoApiKeyError(string providerOrEnv)
    {
        var detail = $"No API key found for {providerOrEnv}";
        var data = AcpJsonContext.ToElement(new DetailsErrorData(detail), AcpJsonContext.Default.DetailsErrorData);
        return new JsonRpcException(-32603, detail, data);
    }

    public string FormatCompactionFailed(string reason) =>
        string.IsNullOrWhiteSpace(reason) ? "compaction failed" : $"compaction failed: {reason.Trim()}";

    // Must match JwC: /^Model set to (\S+)\.$/
    public string FormatModelSetReply(string modelId) => $"Model set to {modelId}.";

    // Must match VwC: /^Unknown model: /
    public string FormatUnknownModelReply(string modelId) => $"Unknown model: {modelId}";

    // Must match GBm:
    //   fwC = /^Context window: (\d+) tokens \((\d+)% used\)$/u
    //   gwC = /^ {2}(\S.*?) +\[[\u2588\u2591]+\] +\d+% +(\d+) tokens$/u
    public string FormatContextReport(long windowTokens, IReadOnlyList<ContextCategory> categories)
    {
        if (windowTokens <= 0)
        {
            windowTokens = 1;
        }

        long usedTokens = 0;
        foreach (var cat in categories)
        {
            if (!string.Equals(cat.Name, "Auto-compact buf", StringComparison.Ordinal) &&
                !string.Equals(cat.Name, "Free", StringComparison.Ordinal))
            {
                usedTokens += Math.Max(0, cat.Tokens);
            }
        }

        var usedPct = (int)Math.Clamp(Math.Round((double)usedTokens * 100.0 / windowTokens), 0, 100);
        var maxNameLen = categories.Count > 0 ? categories.Max(c => c.Name.Length) : 8;

        var sb = new StringBuilder();
        sb.Append("Context window: ").Append(windowTokens.ToString(CultureInfo.InvariantCulture)).Append(" tokens (")
            .Append(usedPct.ToString(CultureInfo.InvariantCulture)).Append("% used)");

        const int barWidth = 10;
        foreach (var cat in categories)
        {
            var tokens = Math.Max(0, cat.Tokens);
            var pct = (int)Math.Clamp(Math.Round((double)tokens * 100.0 / windowTokens), 0, 100);
            var filled = (int)Math.Clamp(Math.Round((double)pct * barWidth / 100.0), 0, barWidth);
            var bar = new string('\u2588', filled) + new string('\u2591', barWidth - filled);

            sb.Append('\n');
            sb.Append("  ");
            sb.Append(cat.Name.PadRight(maxNameLen));
            sb.Append(" [").Append(bar).Append("] ");
            sb.Append(pct.ToString(CultureInfo.InvariantCulture).PadLeft(3)).Append("% ");
            sb.Append(tokens.ToString(CultureInfo.InvariantCulture)).Append(" tokens");
        }

        return sb.ToString();
    }

    // Must match qwC: /^Compaction complete\. Tokens: (\d+) -> (\d+) / (trailing space required!)
    public string FormatCompactionComplete(long tokensBefore, long tokensAfter, string summaryHint = "Context compacted.")
    {
        var suffix = string.IsNullOrWhiteSpace(summaryHint) ? "done." : summaryHint.Trim();
        return $"Compaction complete. Tokens: {tokensBefore.ToString(CultureInfo.InvariantCulture)} -> {tokensAfter.ToString(CultureInfo.InvariantCulture)} {suffix}";
    }
}
