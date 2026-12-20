using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

/// <summary>One event of the current named Operator's own account. No globally ordered identity or revision.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedHumanSecurityEvent(string Action, DateTimeOffset EventUtc)
{
    internal const string Enrolled = "enrolled";
    internal const string AccessChanged = "access-changed";
    internal const string SessionsRevoked = "sessions-revoked";
    internal const string CredentialReset = "credential-reset";
    internal const string Renamed = "account-renamed";

    internal bool IsDisplayable() => EventUtc.Offset == TimeSpan.Zero
        && Action is Enrolled or AccessChanged or SessionsRevoked or CredentialReset or Renamed;

    public override string ToString() => nameof(CorporateNamedHumanSecurityEvent);
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedHumanSecurityHistory(string State, IReadOnlyList<CorporateNamedHumanSecurityEvent> Events)
{
    internal const string Route = "/api/v2/corporate/named-human/own-security-history";
    internal const string Reviewed = "reviewed";
    internal const string Unavailable = "unavailable";
    internal const int MaximumResponseBytes = 4096;
    internal const int MaximumEvents = 25;

    internal bool IsDisplayable() => Events is { Count: <= MaximumEvents }
        && (State == Reviewed && Events.All(row => row is not null && row.IsDisplayable())
            || State == Unavailable && Events.Count == 0);

    public override string ToString() => nameof(CorporateNamedHumanSecurityHistory);
}
