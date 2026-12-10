namespace PaRuX.Contracts;

/// <summary>A position in an exact verified checkpoint, not a byte offset or authentication grant.</summary>
public sealed record AuditHistoryCursor(int HeadSequence, string HeadHash, int BeforeSequence)
{
    public const int PageSize = 100;

    public bool IsValid() => HeadSequence >= BeforeSequence && BeforeSequence > 1
        && HeadHash is { Length: 64 } && HeadHash.All(Uri.IsHexDigit);

    public static AuditHistoryCursor? FromLatest(AuditReviewedSnapshot snapshot)
    {
        if (snapshot.Verification is not { Intact: true, Checkpointed: true, Entries: > 1 } v ||
            snapshot.Recent is not { Count: > 0 and <= PageSize } rows)
            return null;
        int first = v.Entries - rows.Count + 1;
        if (first <= 1) return null;
        for (int i = 0; i < rows.Count; i++)
            if (rows[i] is null || rows[i].Sequence != v.Entries - i)
                return null;
        var cursor = new AuditHistoryCursor(v.Entries, rows[0].Hash, first);
        return cursor.IsValid() ? cursor : null;
    }
}

/// <summary>Older verified rows deliberately omit actors, subjects, raw actions, details and hashes.</summary>
public enum AuditHistoryCategory
{
    Other, Access, RoleChanged, Runtime, Models, Documents, Automation, Backup, Integrations
}

public sealed record AuditVerifiedHistoryRow(int Sequence, DateTime TimestampUtc, AuditHistoryCategory Category);

public sealed record AuditVerifiedHistoryPage(IReadOnlyList<AuditVerifiedHistoryRow> Rows, AuditHistoryCursor? Next)
{
    public bool Matches(AuditHistoryCursor cursor)
    {
        if (!cursor.IsValid() || Rows is null || Rows.Count != Math.Min(AuditHistoryCursor.PageSize, cursor.BeforeSequence - 1))
            return false;
        for (int i = 0; i < Rows.Count; i++)
        {
            var row = Rows[i];
            if (row is null || row.Sequence != cursor.BeforeSequence - 1 - i
                || !Enum.IsDefined(row.Category))
                return false;
        }
        int first = Rows[^1].Sequence;
        return first == 1 ? Next is null : Next == (cursor with { BeforeSequence = first });
    }
}
