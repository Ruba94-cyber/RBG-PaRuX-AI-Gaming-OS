using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedOwnerHistory(string State, Guid RequestId, IReadOnlyList<CorporateNamedOwnerEvent> Events)
{
    internal const string Route = "/api/v2/corporate/named-accounts/owner-history";
    internal const string Reviewed = "reviewed";
    internal const string Unavailable = "unavailable";
    // Includes JSON’s escaped form of an 80-code-unit safe display name.
    internal const int MaximumRequestBytes = 768;
    internal const int MaximumResponseBytes = 8 * 1024;
    internal const int MaximumEvents = 25;

    internal bool IsDisplayable(Guid exact) => RequestId != Guid.Empty && RequestId == exact
        && Events is { Count: <= MaximumEvents }
        && (State == Reviewed && Events.All(row => row is not null && row.IsDisplayable())
            || State == Unavailable && Events.Count == 0);

    public override string ToString() => nameof(CorporateNamedOwnerHistory);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedOwnerEvent(CorporateNamedHumanSecurityEvent Event, string SavedRole, bool SavedEnabled)
{
    internal bool IsDisplayable() => Event?.IsOwnerChange() == true && CorporateNamedAccountEnrollment.IsRole(SavedRole);

    public override string ToString() => nameof(CorporateNamedOwnerEvent);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CorporateNamedOwnerHistoryRequest(Guid RequestId, string Selection, string DisplayName,
    string SavedRole, bool SavedEnabled)
{
    internal bool IsValid() => RequestId != Guid.Empty && CorporateNamedAccountSetup.IsReview(Selection)
        && CorporateNamedAccountReview.IsDisplayNameSafe(DisplayName) && CorporateNamedAccountEnrollment.IsRole(SavedRole);

    public override string ToString() => nameof(CorporateNamedOwnerHistoryRequest);
}
