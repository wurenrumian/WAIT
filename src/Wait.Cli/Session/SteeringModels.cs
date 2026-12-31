using System.Text.Json.Serialization;

namespace Wait.Cli.Session;

/// <summary>Outcome values of Orca's <c>_session/steering</c> extension (RGC in orcad-server.js).</summary>
public static class SteeringOutcomes
{
    public const string Injected = "injected";
    public const string PromptRequired = "promptRequired";
    public const string Failed = "failed";
}

/// <summary>Response of <c>_session/steering</c>: <c>{ "outcome": "injected" | "promptRequired" | "failed" }</c>.</summary>
public sealed record SteeringResponse(string Outcome);

/// <summary>Capability flag advertised in <c>session/new</c> / <c>session/load</c> <c>_meta</c>.</summary>
public sealed record SteeringSupport(bool Supported);

/// <summary><c>_meta</c> payload: <c>{ "steering": { "supported": true } }</c> (kGC in orcad-server.js, looseObject).</summary>
public sealed record SessionSteeringMeta(
    [property: JsonPropertyName("steering")] SteeringSupport Steering);
