using System;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Translate only the fixed semantic role-transition shape, never stored free text or fingerprints.</summary>
internal static class RoleAuditReviewText
{
    internal static string? Format(AuditEntry entry, bool checkpointMatched, bool italian)
    {
        if (!checkpointMatched || entry.Action != "role.set" || entry.Subject != "desktop"
            || entry.Detail is not { Length: > 0 and <= 80 } detail) return null;
        string[] fields = detail.Split(' ');
        if (fields.Length != 3 || !fields[1].StartsWith("from=", StringComparison.Ordinal)
            || !fields[2].StartsWith("to=", StringComparison.Ordinal)) return null;

        string? kind = fields[0] switch
        {
            { Length: 38 } target when target.StartsWith("target=device:", StringComparison.Ordinal)
                && CanonicalFingerprint(target.AsSpan(14)) => italian ? "Dispositivo abbinato" : "Paired device",
            { Length: 35 } target when target.StartsWith("target=web:", StringComparison.Ordinal)
                && CanonicalFingerprint(target.AsSpan(11)) => italian ? "Sessione browser" : "Browser session",
            _ => null
        };
        string before = fields[1][5..];
        string after = fields[2][3..];
        if (kind is null || before == after || Role(before, italian) is not { } former || Role(after, italian) is not { } current)
            return null;
        return kind + ": " + former + " → " + current;
    }

    private static bool CanonicalFingerprint(ReadOnlySpan<char> digest) =>
        digest.Length == 24 && digest.IndexOfAnyExcept("0123456789abcdef") < 0;

    private static string? Role(string value, bool italian) => value switch
    {
        "operator" => italian ? "Operatore" : "Operator",
        "viewer" => italian ? "Sola lettura" : "Viewer",
        "blocked" => italian ? "Bloccato" : "Blocked",
        _ => null
    };
}

// The short unverified preview stays compact; explicit review makes older rows
// available from the same authoritative snapshot, not by combining two reads.
internal static class ActivityLogReviewWindow
{
    internal const int Limit = 100;

    internal static string? FailurePositionNotice(AuditVerification verification, bool italian)
    {
        if (verification.Intact || verification.Entries < 0
            || verification.FirstBrokenSequence is not long position || position <= 0
            // A truncated log first disagrees at the first missing entry.
            || position > (long)verification.Entries + 1)
            return null;
        return italian ? $"Prima discrepanza alla voce {position}." : $"First mismatch at entry {position}.";
    }

    internal static string? OmittedEntriesNotice(AuditVerification verification, int displayed, bool italian)
    {
        if (!verification.Intact || displayed <= 0 || displayed >= verification.Entries) return null;
        return italian ? "Sono mostrate solo le voci più recenti." : "Only the most recent entries are shown.";
    }
}
