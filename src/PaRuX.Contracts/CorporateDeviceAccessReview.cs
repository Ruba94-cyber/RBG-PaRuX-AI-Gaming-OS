namespace PaRuX.Contracts;

/// <summary>One already-displayed pairing, not a credential or an access request.</summary>
public sealed record CorporateDeviceAccessReview(string ReviewId, string PairingId, DateTime CreatedUtc)
{
    public bool IsValid() => CorporateExpiredPairingInventory.IsCanonicalIdentifier(ReviewId)
        && CorporateExpiredPairingInventory.IsCanonicalIdentifier(PairingId)
        && CreatedUtc != default && CreatedUtc.Kind == DateTimeKind.Utc;
}

public enum CorporateDevicePolicyDecision
{
    Unknown, UnreadablePolicy, DefaultBlock, ExplicitBlock, ExplicitViewer, ExplicitOperator
}

/// <summary>A point-in-time review of recorded pairing and policy only. Never live connectivity.</summary>
public sealed record CorporateDeviceAccessExplanation(
    string ReviewId, [property: System.Text.Json.Serialization.JsonRequired] bool Expired,
    CorporateDevicePolicyDecision Decision)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? RoleRevision { get; init; }

    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? PairingRevision { get; init; }

    public bool Matches(CorporateDeviceAccessReview review) => review.IsValid()
        && string.Equals(ReviewId, review.ReviewId, StringComparison.Ordinal)
        && Decision is CorporateDevicePolicyDecision.UnreadablePolicy or CorporateDevicePolicyDecision.DefaultBlock
            or CorporateDevicePolicyDecision.ExplicitBlock or CorporateDevicePolicyDecision.ExplicitViewer
            or CorporateDevicePolicyDecision.ExplicitOperator;
}

/// <summary>Owner-reviewed local pairing and rule, rechecked at the staged role publication.</summary>
public sealed record SetReviewedCorporateDeviceRoleRequest(CorporateDeviceAccessReview Pairing,
    string? PairingRevision, CorporateDevicePolicyDecision ExpectedDecision, string? ExpectedRevision, string Role)
{
    public const string Route = "/api/v2/roles/reviewed-active-device";

    public bool IsValid() => Pairing is not null && Pairing.IsValid() && PrincipalRoles.IsValid(Role)
        && CorporateExpiredPairingInventory.IsCanonicalIdentifier(PairingRevision) && MatchesRevision(ExpectedDecision, ExpectedRevision);

    public static bool MatchesRevision(CorporateDevicePolicyDecision decision, string? revision) =>
        decision == CorporateDevicePolicyDecision.DefaultBlock ? revision is null
        : decision is (CorporateDevicePolicyDecision.ExplicitBlock or CorporateDevicePolicyDecision.ExplicitViewer
            or CorporateDevicePolicyDecision.ExplicitOperator) && CorporateUnpairedGrantOffer.IsRuleRevision(revision);
}
