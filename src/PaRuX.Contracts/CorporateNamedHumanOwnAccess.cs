using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

/// <summary>The current named human's own safe label and role. No account or transport identifiers.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedHumanOwnAccess(string State, string? DisplayName, string? Role)
{
    internal const string Route = "/api/v2/corporate/named-human/own-access";
    internal const string Confirmed = "confirmed";
    internal const string Unavailable = "unavailable";
    internal const int MaximumRequestBytes = 256;
    internal const int MaximumResponseBytes = 768;

    internal bool IsDisplayable() => State == Confirmed
        ? CorporateNamedAccountReview.IsDisplayNameSafe(DisplayName) && CorporateNamedAccountEnrollment.IsRole(Role)
        : State == Unavailable && DisplayName is null && Role is null;

    public override string ToString() => nameof(CorporateNamedHumanOwnAccess);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CorporateNamedHumanOwnAccessRequest(string Capability)
{
    public override string ToString() => nameof(CorporateNamedHumanOwnAccessRequest);
}
