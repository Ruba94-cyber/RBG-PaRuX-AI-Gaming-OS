using System.Buffers;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;

namespace PaRuX.Server;

// Human account roles do not represent Core transport principals or a Windows identity.
internal enum CorporateHumanRole { Viewer = 1, Operator = 2 }

internal sealed record CorporateHumanAccount(string Id, string DisplayName, CorporateHumanRole Role,
    bool Enabled, long SessionGeneration)
{
    // Do not leak editable names through record formatting or accidental logging.
    public override string ToString() => nameof(CorporateHumanAccount);
}

internal sealed record CorporateSessionRevocation(string InstallationId, string AccountId, long RegistryRevision,
    long PreviousGeneration, long SessionGeneration);

/// <summary>Validated immutable metadata only. This neither authenticates people nor writes state.
/// Callers must establish protected storage and owner/session authority before using a transition,
/// and persist the returned state and a separately attributed audit event atomically.</summary>
internal sealed class CorporateHumanAccountRegistry
{
    internal const int MaximumAccounts = 128;
    internal const int MaximumDisplayNameCharacters = 80;

    private readonly ReadOnlyDictionary<string, CorporateHumanAccount> _accounts;

    private CorporateHumanAccountRegistry(string installationId, long revision, Dictionary<string, CorporateHumanAccount> accounts)
    {
        InstallationId = installationId;
        Revision = revision;
        _accounts = new(accounts);
    }

    internal string InstallationId { get; }
    internal long Revision { get; }
    internal IReadOnlyDictionary<string, CorporateHumanAccount> Accounts => _accounts;

    internal static CorporateHumanAccountRegistry? TryCreate(string? installationId, long revision,
        IReadOnlyList<CorporateHumanAccount?>? accounts)
    {
        if (!IsCanonicalId(installationId) || revision < 0 || accounts is not { Count: <= MaximumAccounts })
            return null;

        var byId = new Dictionary<string, CorporateHumanAccount>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (CorporateHumanAccount? row in accounts)
        {
            if (byId.Count == MaximumAccounts || row is null || !IsCanonicalId(row.Id) || row.SessionGeneration < 1
                || row.Role is not (CorporateHumanRole.Viewer or CorporateHumanRole.Operator)
                || !IsCanonicalDisplayName(row.DisplayName) || !names.Add(row.DisplayName) || !byId.TryAdd(row.Id, row))
                return null;
        }
        return new(installationId!, revision, byId);
    }

    internal CorporateHumanAccountRegistry? EnrollDisabled(string? expectedInstallationId, long expectedRevision,
        string accountId, string displayName, CorporateHumanRole role)
    {
        if (!string.Equals(InstallationId, expectedInstallationId, StringComparison.Ordinal)
            || Revision != expectedRevision || Revision == long.MaxValue || _accounts.Count >= MaximumAccounts)
            return null;
        return TryCreate(InstallationId, Revision + 1,
            [.. _accounts.Values, new CorporateHumanAccount(accountId, displayName, role, false, 1)]);
    }

    internal (CorporateHumanAccountRegistry Registry, CorporateSessionRevocation Receipt)? RevokeSessions(
        string? expectedInstallationId, long expectedRevision, string? accountId, long expectedGeneration)
    {
        if (ReviewedAccount(expectedInstallationId, expectedRevision, accountId, expectedGeneration) is not { } account)
            return null;
        return InvalidateSessions(account);
    }

    /// <summary>Derives one new snapshot with both the access change and revocation generation.
    /// No session consumer or persistence is wired here; a future protected store must commit
    /// the complete snapshot with its attributable audit event as one transaction.</summary>
    internal (CorporateHumanAccountRegistry Registry, CorporateSessionRevocation Receipt)? ChangeAccess(
        string? expectedInstallationId, long expectedRevision, string? accountId, long expectedGeneration,
        CorporateHumanRole role, bool enabled)
    {
        if (role is not (CorporateHumanRole.Viewer or CorporateHumanRole.Operator)
            || ReviewedAccount(expectedInstallationId, expectedRevision, accountId, expectedGeneration) is not { } account
            || (account.Role == role && account.Enabled == enabled))
            return null;

        return InvalidateSessions(account with { Role = role, Enabled = enabled });
    }

    internal (CorporateHumanAccountRegistry Registry, CorporateSessionRevocation Receipt)? Rename(
        string? expectedInstallationId, long expectedRevision, string? accountId, long expectedGeneration, string newName)
    {
        if (ReviewedAccount(expectedInstallationId, expectedRevision, accountId, expectedGeneration) is not { } account
            || !CanRename(account, newName))
            return null;

        return InvalidateSessions(account with { DisplayName = newName });
    }

    internal bool CanRename(CorporateHumanAccount account, string newName) =>
        IsCanonicalDisplayName(newName) && !string.Equals(account.DisplayName, newName, StringComparison.Ordinal)
        && !_accounts.Values.Any(row => row.Id != account.Id
            && string.Equals(row.DisplayName, newName, StringComparison.OrdinalIgnoreCase));

    private CorporateHumanAccount? ReviewedAccount(string? expectedInstallationId, long expectedRevision,
        string? accountId, long expectedGeneration) =>
        string.Equals(InstallationId, expectedInstallationId, StringComparison.Ordinal)
        && Revision == expectedRevision && Revision < long.MaxValue && IsCanonicalId(accountId)
        && _accounts.TryGetValue(accountId!, out CorporateHumanAccount? account)
        && account.SessionGeneration == expectedGeneration && account.SessionGeneration < long.MaxValue
            ? account : null;

    private (CorporateHumanAccountRegistry Registry, CorporateSessionRevocation Receipt) InvalidateSessions(
        CorporateHumanAccount account)
    {
        long nextGeneration = account.SessionGeneration + 1;
        var next = new Dictionary<string, CorporateHumanAccount>(_accounts, StringComparer.Ordinal)
        {
            [account.Id] = account with { SessionGeneration = nextGeneration }
        };
        return (new(InstallationId, Revision + 1, next),
            new(InstallationId, account.Id, Revision + 1, account.SessionGeneration, nextGeneration));
    }

    private static bool IsCanonicalId(string? value) =>
        value?.Length == 32 && Guid.TryParseExact(value, "N", out Guid id)
        && id != Guid.Empty && string.Equals(value, id.ToString("N"), StringComparison.Ordinal);

    private static bool IsCanonicalDisplayName(string? value)
    {
        if (value is not { Length: > 0 and <= MaximumDisplayNameCharacters }
            || !string.Equals(value, value.Trim(), StringComparison.Ordinal))
            return false;
        ReadOnlySpan<char> remaining = value.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (Rune.DecodeFromUtf16(remaining, out Rune rune, out int used) != OperationStatus.Done
                || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format
                    or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                return false;
            remaining = remaining[used..];
        }
        return value.IsNormalized(NormalizationForm.FormC);
    }
}
