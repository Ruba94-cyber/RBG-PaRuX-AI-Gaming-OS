namespace PaRuX.Contracts;

// Local owner-control records. No token, token hash, role grant or network details.
public sealed record CorporateExpiredPairing(string Id, string Name, DateTime CreatedUtc);
public sealed record CorporateExpiredPairingInventory(string Revision, CorporateExpiredPairing[] Pairings)
{
    public const int MaxPairings = 500;
    public const int MaxNameLength = 80;

    public static bool IsCanonicalIdentifier(string? value) =>
        Guid.TryParseExact(value, "N", out Guid id) && id != Guid.Empty &&
        string.Equals(value, id.ToString("N"), StringComparison.Ordinal);

    public static bool IsReviewableName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Length <= MaxNameLength &&
        !name.Any(c => char.IsControl(c) ||
            char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format);
}
public sealed record CorporateExpiredPairingRemovalRequest(string Revision, string Id);
public sealed record CorporateExpiredPairingRemovalReceipt(string ReviewedRevision, string RemovedId);
