namespace PaRuX.Contracts;

public sealed record CorporateUnpairedGrantOffer(
    string Fingerprint, string RuleRevision, string SavedRole, DateTime? RecordedUtc)
{
    public const int MaximumOffers = 500;

    public static bool IsRevocableGrant(string? role) => role is PrincipalRoles.Operator or PrincipalRoles.Viewer;
    public static bool IsRuleRevision(string? text) => text is { Length: 64 } && text.All(IsLowerHex);
    private static bool IsLowerHex(char c) => c is >= '0' and <= '9' or >= 'a' and <= 'f';

    public bool IsValid() => Fingerprint is { Length: 24 } && Fingerprint.All(IsLowerHex)
        && IsRuleRevision(RuleRevision) && IsRevocableGrant(SavedRole)
        && (RecordedUtc is null || RecordedUtc is { Kind: DateTimeKind.Utc } observed && observed != default);
}

public sealed record CorporateUnpairedGrantOffers(string RegistryRevision, CorporateUnpairedGrantOffer[] Rows)
{
    public bool IsValid()
    {
        if (!CorporateExpiredPairingInventory.IsCanonicalIdentifier(RegistryRevision)
            || Rows is not { Length: <= CorporateUnpairedGrantOffer.MaximumOffers }) return false;
        var fingerprints = new HashSet<string>(StringComparer.Ordinal);
        var revisions = new HashSet<string>(StringComparer.Ordinal);
        return Rows.All(row => row != null && row.IsValid() &&
            fingerprints.Add(row.Fingerprint) && revisions.Add(row.RuleRevision));
    }
}

public sealed record CorporateUnpairedGrantBlockRequest(string RegistryRevision, string RuleRevision, string ExpectedRole)
{
    public bool IsValid() => CorporateExpiredPairingInventory.IsCanonicalIdentifier(RegistryRevision)
        && CorporateUnpairedGrantOffer.IsRuleRevision(RuleRevision) && CorporateUnpairedGrantOffer.IsRevocableGrant(ExpectedRole);
}

public sealed record CorporateUnpairedGrantBlockReceipt(string RegistryRevision, string RuleRevision, string SavedRole)
{
    public bool Matches(CorporateUnpairedGrantBlockRequest review) => review.IsValid()
        && RegistryRevision == review.RegistryRevision && RuleRevision == review.RuleRevision && SavedRole == PrincipalRoles.Blocked;
}
