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
    public bool Matches(CorporateDeviceAccessReview review) => review.IsValid()
        && string.Equals(ReviewId, review.ReviewId, StringComparison.Ordinal)
        && Decision is CorporateDevicePolicyDecision.UnreadablePolicy or CorporateDevicePolicyDecision.DefaultBlock
            or CorporateDevicePolicyDecision.ExplicitBlock or CorporateDevicePolicyDecision.ExplicitViewer
            or CorporateDevicePolicyDecision.ExplicitOperator;
}
