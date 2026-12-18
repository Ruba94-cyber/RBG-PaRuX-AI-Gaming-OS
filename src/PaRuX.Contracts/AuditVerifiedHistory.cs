namespace PaRuX.Contracts;

/// <summary>A position in an exact verified checkpoint, not a byte offset or authentication grant.</summary>
public sealed record AuditHistoryCursor(int HeadSequence, string HeadHash, int BeforeSequence)
{
    public const int PageSize = 100;

    public bool IsValid() => HeadSequence >= BeforeSequence && BeforeSequence > 1
        && IsValidHeadHash(HeadHash);

    public static bool IsValidHeadHash(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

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

/// <summary>Maps a local audit action to the same fixed redacted category in Core and Desktop.</summary>
public static class AuditHistoryCategoryClassifier
{
    public static AuditHistoryCategory Classify(string? action)
    {
        if (string.IsNullOrEmpty(action)) return AuditHistoryCategory.Other;
        if (action == "role.set") return AuditHistoryCategory.RoleChanged;
        if (action is "http.chat_code.approval.approve.request" or "http.chat_code.approval.deny.request"
            or "http.computer_use.approval.approve_once.request")
            return AuditHistoryCategory.Access;
        ReadOnlySpan<char> name = action.AsSpan();
        if (name.StartsWith("http.", StringComparison.Ordinal))
        {
            name = name[5..];
            if (!IsFixedHttpAction(name)) return AuditHistoryCategory.Other;
        }
        int separator = name.IndexOf('.');
        ReadOnlySpan<char> category = separator >= 0 ? name[..separator] : name;
        return category switch
        {
            "role" or "remote" or "browser" or "apikey" or "internet" => AuditHistoryCategory.Access,
            "runtime" or "provider" => AuditHistoryCategory.Runtime,
            "model" => AuditHistoryCategory.Models,
            "rag" or "knowledge" or "semantic_index" or "documents" or "memory" => AuditHistoryCategory.Documents,
            "automation" or "workflow" or "goal" or "group_chat" => AuditHistoryCategory.Automation,
            "backup" => AuditHistoryCategory.Backup,
            "desktop" or "plugin" or "webhook" or "mcp" or "skills" => AuditHistoryCategory.Integrations,
            _ => AuditHistoryCategory.Other
        };
    }

    // The audit stores fixed HTTP request outcomes under http.<domain>.<action>.
    // Its role controls must never become the separate semantic role.set event.
    private static bool IsFixedHttpAction(ReadOnlySpan<char> name)
    {
        if (name.Length is < 3 or > 128) return false;
        bool start = true, seenDot = false;
        foreach (char ch in name)
        {
            if (ch == '.')
            {
                if (start) return false;
                seenDot = start = true;
            }
            else
            {
                if (ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '_')) return false;
                start = false;
            }
        }
        return seenDot && !start;
    }
}

public sealed record AuditVerifiedHistoryRow(int Sequence, DateTime TimestampUtc, AuditHistoryCategory Category);

public sealed record AuditVerifiedHistoryPage(IReadOnlyList<AuditVerifiedHistoryRow> Rows, AuditHistoryCursor? Next)
{
    // Nonterminal pages bind the checkpoint in Next. The final page has no
    // successor, so echo the verified request position rather than losing it.
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public AuditHistoryCursor? TerminalCursor { get; init; }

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
        return first == 1
            ? Next is null && TerminalCursor == cursor
            : TerminalCursor is null && Next == (cursor with { BeforeSequence = first });
    }
}
