using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json.Serialization;

namespace PaRuX.Contracts;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedAccountRow(string? DisplayName, string Role, bool Enabled);

/// <summary>Presentation only. No account IDs, installation identity, revisions,
/// session generations, verifiers, audit events or storage paths cross this wire.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CorporateNamedAccountReview(string State, IReadOnlyList<CorporateNamedAccountRow> Accounts)
{
    internal const string Route = "/api/v2/corporate/named-accounts/review";
    internal const int MaximumAccounts = 128;
    internal const int MaximumResponseBytes = 96 * 1024;
    internal const string Unconfigured = "unconfigured";
    internal const string BootstrapReady = "bootstrap-ready";
    internal const string Reviewed = "reviewed";
    internal const string ProtectedLocationRequired = "protected-location-required";
    internal const string IdentityOrLocationUnconfirmed = "identity-or-location-unconfirmed";
    internal const string Unavailable = "unavailable";
    internal const string Viewer = "viewer";
    internal const string Operator = "operator";

    internal bool IsDisplayable()
    {
        if (Accounts is not { Count: <= MaximumAccounts }) return false;
        if (State != Reviewed)
            return Accounts.Count == 0 && State is Unconfigured or BootstrapReady
                or ProtectedLocationRequired or IdentityOrLocationUnconfirmed or Unavailable;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CorporateNamedAccountRow? row in Accounts)
        {
            if (row is null || row.Role is not (Viewer or Operator)
                || (row.DisplayName is string name && (!IsDisplayNameSafe(name) || !names.Add(name)))) return false;
        }
        return true;
    }

    /// <summary>Intentionally narrower than vault metadata: keep display names,
    /// not path separators, address-like values or opaque identifier strings.</summary>
    internal static bool IsDisplayNameSafe(string? value)
    {
        if (value is not { Length: > 0 and <= 80 } || !string.Equals(value, value.Trim(), StringComparison.Ordinal)
            || (value.All(char.IsAsciiHexDigit) && value.Length is 32 or 40 or 64)) return false;
        ReadOnlySpan<char> remaining = value.AsSpan();
        bool containsLetterOrNumber = false;
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out Rune rune, out int used) != OperationStatus.Done) return false;
            UnicodeCategory category = Rune.GetUnicodeCategory(rune);
            if (Rune.IsLetterOrDigit(rune)) containsLetterOrNumber = true;
            else if (category is not (UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark)
                && rune.Value is not (' ' or '.' or '-' or '\'' or '’' or '·' or '(' or ')')) return false;
            remaining = remaining[used..];
        }
        return containsLetterOrNumber && value.IsNormalized(NormalizationForm.FormC);
    }
}
