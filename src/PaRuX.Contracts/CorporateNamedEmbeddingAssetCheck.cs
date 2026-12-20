using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

/// <summary>A bounded fixed offline asset observation, not readiness or inference evidence.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedEmbeddingAssetCheck(string State, string? Review)
{
    internal const string Route = "/api/v2/corporate/named-human/check-offline-embedding-asset";
    internal const string ChatStarterRoute = "/api/v2/corporate/named-human/check-offline-chat-starter";
    internal const string Ready = "ready";
    internal const string Busy = "busy";
    internal const string Changed = "review-changed";
    internal const string Unavailable = "unavailable";
    internal const string Present = "present";
    internal const string Missing = "missing";
    internal const string Incomplete = "incomplete";
    internal const string Unconfirmed = "unconfirmed";
    internal const int MaximumBytes = 256;

    internal static string ClassifyLength(long length) => length < 0 ? Unconfirmed
        : length < CorporateOfflineReadiness.MinimumMiniLmModelBytes ? Incomplete : Present;

    internal static bool IsObservation(string? value) => value is Present or Missing or Incomplete or Unconfirmed;

    public override string ToString() => nameof(CorporateNamedEmbeddingAssetCheck);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CorporateNamedEmbeddingAssetRequest(string Capability, string? Review)
{
    public override string ToString() => nameof(CorporateNamedEmbeddingAssetRequest);
}
