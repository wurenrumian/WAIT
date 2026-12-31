namespace Wait.Cli.Session;

/// <summary>ACP session modes advertised in session/new and switchable via session/set_mode.</summary>
public static class SessionModes
{
    /// <summary>All tools; configured permissions apply (default allow-all).</summary>
    public const string Full = "full";

    /// <summary>Read/search/fetch auto-allowed; edit, shell, execute, MCP and external paths require approval.</summary>
    public const string Ask = "ask";
}
