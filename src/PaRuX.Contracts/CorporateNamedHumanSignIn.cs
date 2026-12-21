using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedHumanSignIn(string State, string? Capability)
{
    internal const string Route = "/api/v2/corporate/named-human/sign-in";
    internal const string Ready = "named-sign-in-v1";
    internal const string SignedIn = "signed-in";
    internal const string Active = "active";
    internal const string SignedOut = "signed-out";
    internal const string Unavailable = "unavailable";
    internal const string Status = "status";
    internal const string End = "sign-out";
    internal const int MaximumRequestBytes = 1024;
    internal const int MaximumResponseBytes = 256;

    internal static bool IsCapability(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
    internal static bool IsPrivateRoute(string? path)
    {
        string? normalized = path?.TrimEnd('/');
        return string.Equals(normalized, Route, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, CorporateNamedHumanOwnAccess.Route, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, CorporateNamedHumanSecurityHistory.Route, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, CorporateNamedOwnerHistory.Route, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, CorporateNamedOwnerActivity.Route, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, CorporateNamedEmbeddingAssetCheck.Route, StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalized, CorporateNamedEmbeddingAssetCheck.ChatStarterRoute, StringComparison.OrdinalIgnoreCase);
    }

    public override string ToString() => nameof(CorporateNamedHumanSignIn);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CorporateNamedHumanSignInRequest(string Selection, string DisplayName, string Password)
{
    public override string ToString() => nameof(CorporateNamedHumanSignInRequest);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CorporateNamedHumanSessionRequest(string Action, string Capability)
{
    public override string ToString() => nameof(CorporateNamedHumanSessionRequest);
}
