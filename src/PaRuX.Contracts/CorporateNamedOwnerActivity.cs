using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedOwnerActivity(string State, Guid RequestId, bool Limited,
    IReadOnlyList<CorporateNamedOwnerActivityRow> Events)
{
    internal const string Route = "/api/v2/corporate/named-accounts/owner-activity";
    internal const string CapabilityHeader = "X-PaRuX-Named-Owner-Activity";
    internal const string Reviewed = "reviewed";
    internal const string Unavailable = "unavailable";
    internal const int MaximumRequestBytes = 256;
    internal const int MaximumResponseBytes = 24 * 1024;
    internal const int MaximumEvents = 25;

    internal bool IsDisplayable(Guid exact) => RequestId != Guid.Empty && RequestId == exact
        && Events is { Count: <= MaximumEvents }
        && (State == Reviewed && Events.All(row => row?.IsDisplayable() == true)
            || State == Unavailable && !Limited && Events.Count == 0);

    public override string ToString() => nameof(CorporateNamedOwnerActivity);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedOwnerActivityRow(string CurrentName, CorporateNamedOwnerEvent Change)
{
    internal bool IsDisplayable() => CorporateNamedAccountReview.IsDisplayNameSafe(CurrentName)
        && Change?.IsDisplayable() == true;

    public override string ToString() => nameof(CorporateNamedOwnerActivityRow);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record CorporateNamedOwnerActivityRequest(Guid RequestId, string Selection)
{
    internal bool IsValid() => RequestId != Guid.Empty && CorporateNamedAccountSetup.IsReview(Selection);

    public override string ToString() => nameof(CorporateNamedOwnerActivityRequest);
}
