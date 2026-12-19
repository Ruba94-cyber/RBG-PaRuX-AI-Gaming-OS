using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Translate only recognized checkpointed details, never stored free text or fingerprints.</summary>
internal static class RoleAuditReviewText
{
    internal static string? Format(AuditEntry entry, bool checkpointMatched, bool italian)
    {
        if (!checkpointMatched || entry.Detail is not { Length: > 0 and <= 80 } detail) return null;
        if (entry.Action == "role.block.pin")
        {
            if (entry.Subject != "desktop" || TargetKind(detail, italian) is not { } target) return null;
            return target + (italian ? ": blocco esplicito salvato (accesso invariato)"
                : ": explicit block saved (access unchanged)");
        }
        if (entry.Action != "role.set") return FormatHttpOutcome(entry.Action, detail, italian);
        if (entry.Subject != "desktop") return null;
        string[] fields = detail.Split(' ');
        if (fields.Length != 3 || !fields[1].StartsWith("from=", StringComparison.Ordinal)
            || !fields[2].StartsWith("to=", StringComparison.Ordinal)) return null;

        string? kind = TargetKind(fields[0], italian);
        string before = fields[1][5..];
        string after = fields[2][3..];
        if (kind is null || before == after || Role(before, italian) is not { } former || Role(after, italian) is not { } current)
            return null;
        return kind + ": " + former + " → " + current;
    }

    private static string? FormatHttpOutcome(string? action, string detail, bool italian)
    {
        if (action is null || !action.StartsWith("http.", StringComparison.Ordinal)
            || AuditHistoryCategoryClassifier.Classify(action) is AuditHistoryCategory.Other or AuditHistoryCategory.RoleChanged)
            return null;

        if (detail == "cancelled") return italian ? "Richiesta annullata" : "Request cancelled";
        if (detail == "exception") return italian ? "Richiesta terminata con errore" : "Request ended with an error";

        const string separator = " http=";
        int split = detail.IndexOf(separator, StringComparison.Ordinal);
        if (split <= 0 || detail.Length - split != separator.Length + 3) return null;
        ReadOnlySpan<char> digits = detail.AsSpan(split + separator.Length);
        if (digits.IndexOfAnyExcept("0123456789") >= 0) return null;
        int code = 100 * (digits[0] - '0') + 10 * (digits[1] - '0') + (digits[2] - '0');
        string? status = (detail[..split], code) switch
        {
            ("accepted", 202) => italian ? "Richiesta accettata" : "Request accepted",
            ("success", >= 200 and < 300 and not 202) => italian ? "Richiesta riuscita" : "Request succeeded",
            ("denied", 401 or 403) => italian ? "Richiesta negata" : "Request denied",
            ("rejected", (>= 100 and < 200) or (>= 300 and <= 599 and not (401 or 403))) =>
                italian ? "Richiesta rifiutata" : "Request rejected",
            _ => null
        };
        // These are request outcomes, not claims about completed background work.
        return status is null ? null : FormattableString.Invariant($"{status} (HTTP {code})");
    }

    private static string? TargetKind(string value, bool italian) => value switch
    {
        { Length: 38 } target when target.StartsWith("target=device:", StringComparison.Ordinal)
            && CanonicalFingerprint(target.AsSpan(14)) => italian ? "Dispositivo abbinato" : "Paired device",
        { Length: 35 } target when target.StartsWith("target=web:", StringComparison.Ordinal)
            && CanonicalFingerprint(target.AsSpan(11)) => italian ? "Sessione browser" : "Browser session",
        _ => null
    };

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

    internal static bool HasObservedUtcTimestamp(DateTime timestamp) =>
        timestamp.Kind == DateTimeKind.Utc && timestamp != default;

    internal static string FormatRecentTimestamp(DateTime timestamp, CultureInfo culture, bool italian) =>
        HasObservedUtcTimestamp(timestamp)
            ? timestamp.ToLocalTime().ToString("g", culture)
            : italian ? "Ora non disponibile" : "Time unavailable";

    // Validate the declared recent response window before crediting its
    // checkpoint, role interpretation, totals or continuation in this view.
    // The local Core still owns cryptographic verification of the full chain.
    internal static bool MatchesRecentSnapshot(AuditReviewedSnapshot snapshot)
    {
        if (snapshot.Verification is not { Entries: >= 0, ObservedWriteFailures: >= 0 } v
            || snapshot.Recent is not { Count: <= Limit } rows)
            return false;
        if (!v.Intact)
            return !v.Checkpointed && rows.Count == 0
                && (v.FirstBrokenSequence is null
                    || v.FirstBrokenSequence > 0 && v.FirstBrokenSequence <= (long)v.Entries + 1)
                && MatchesFailureKind(v);
        if (v.FailureKind is not null || v.FirstBrokenSequence is not null || rows.Count != Math.Min(v.Entries, Limit))
            return false;
        if (v.Entries == 0) return !v.Checkpointed;

        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i] is not { } row || row.Sequence != v.Entries - i
                || !AuditHistoryCursor.IsValidHeadHash(row.Hash))
                return false;
            if (i + 1 < rows.Count)
            {
                if (rows[i + 1] is not { } previous || row.PreviousHash != previous.Hash) return false;
            }
            else if (row.Sequence == 1 ? row.PreviousHash != string.Empty
                : !AuditHistoryCursor.IsValidHeadHash(row.PreviousHash)) return false;
        }
        return true;
    }


    private static bool MatchesFailureKind(AuditVerification verification) => verification.FailureKind switch
    {
        null => true, // Older Core: no typed evidence.
        AuditVerificationFailureKind.BrokenChain => verification.FirstBrokenSequence is long sequence && sequence <= verification.Entries,
        AuditVerificationFailureKind.CheckpointMismatch => verification.FirstBrokenSequence is not null,
        AuditVerificationFailureKind.UnreadableRecords or AuditVerificationFailureKind.CheckpointChangedDuringRead
            or AuditVerificationFailureKind.StorageUnavailable => verification.FirstBrokenSequence is null,
        _ => false,
    };

    internal static string FailureStatus(AuditVerification verification, bool italian) => verification.FailureKind switch
    {
        AuditVerificationFailureKind.BrokenChain => italian
            ? "Le voci non corrispondono alla catena di integrità. Conserva il registro originale per la revisione."
            : "The entries do not match the integrity chain. Preserve the original log for review.",
        AuditVerificationFailureKind.UnreadableRecords => italian
            ? "Alcune voci del registro non sono leggibili. Conserva il registro originale per la revisione."
            : "Some log entries cannot be read. Preserve the original log for review.",
        AuditVerificationFailureKind.CheckpointMismatch => italian
            ? "Il registro non corrisponde al checkpoint salvato. Conserva entrambi per la revisione."
            : "The log does not match the saved checkpoint. Preserve both for review.",
        AuditVerificationFailureKind.CheckpointChangedDuringRead => italian
            ? "Il checkpoint è cambiato durante la lettura. Ripeti la verifica."
            : "The checkpoint changed during the read. Check again.",
        AuditVerificationFailureKind.StorageUnavailable => italian
            ? "Impossibile leggere il registro locale o il checkpoint. Conserva i file e riprova quando sono accessibili."
            : "The local log or checkpoint could not be read. Preserve the files and retry when they are accessible.",
        _ => italian ? "Verifica di integrità non riuscita. Conserva il registro per la revisione."
            : "Integrity check failed. Preserve the log for review."
    };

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

/// <summary>Counts only contiguous pages actually reviewed at one verified local checkpoint.</summary>
internal sealed class AuditVerifiedCategorySummary
{
    private static readonly AuditHistoryCategory[] Categories = Enum.GetValues<AuditHistoryCategory>();
    private readonly Dictionary<AuditHistoryCategory, int> _counts;
    private readonly AuditHistoryCursor? _next;
    internal int FirstSequence { get; }
    internal int HeadSequence { get; }
    internal int ReviewedCount => HeadSequence - FirstSequence + 1;

    private AuditVerifiedCategorySummary(int first, int head, Dictionary<AuditHistoryCategory, int> counts,
        AuditHistoryCursor? next)
    {
        FirstSequence = first;
        HeadSequence = head;
        _counts = counts;
        _next = next;
    }

    internal IEnumerable<(AuditHistoryCategory Category, int Count)> CategoryTotals()
    {
        foreach (AuditHistoryCategory category in Categories)
            if (_counts.TryGetValue(category, out int count))
                yield return (category, count);
    }

    internal static AuditVerifiedCategorySummary? FromLatest(AuditReviewedSnapshot snapshot)
    {
        if (snapshot.Verification is not { Intact: true, Checkpointed: true, Entries: > 0, FirstBrokenSequence: null } v
            || snapshot.Recent is not { Count: > 0 and <= AuditHistoryCursor.PageSize } rows
            || rows.Count != Math.Min(v.Entries, AuditHistoryCursor.PageSize)
            || rows[0] is not { } head || !AuditHistoryCursor.IsValidHeadHash(head.Hash))
            return null;

        var counts = new Dictionary<AuditHistoryCategory, int>();
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i] is not { } row || row.Sequence != v.Entries - i) return null;
            Count(counts, AuditHistoryCategoryClassifier.Classify(row.Action));
        }
        int first = v.Entries - rows.Count + 1;
        var next = first > 1 ? new AuditHistoryCursor(v.Entries, head.Hash, first) : null;
        return new(first, v.Entries, counts, next);
    }

    internal AuditVerifiedCategorySummary? Append(AuditHistoryCursor cursor, AuditVerifiedHistoryPage page)
    {
        if (_next is null || cursor != _next || !page.Matches(cursor)) return null;
        var counts = new Dictionary<AuditHistoryCategory, int>(_counts);
        foreach (AuditVerifiedHistoryRow row in page.Rows) Count(counts, row.Category);
        return new(page.Rows[^1].Sequence, HeadSequence, counts, page.Next);
    }

    private static void Count(Dictionary<AuditHistoryCategory, int> counts, AuditHistoryCategory category) =>
        counts[category] = counts.GetValueOrDefault(category) + 1;
}

/// <summary>Filters the exact displayed recent window after local checkpoint verification.</summary>
internal sealed class AuditVerifiedRecentFilter
{
    private readonly IReadOnlyList<AuditEntry> _rows;
    internal int Count => _rows.Count;
    internal IReadOnlyList<AuditHistoryCategory> Categories { get; }

    private AuditVerifiedRecentFilter(AuditEntry[] rows)
    {
        _rows = Array.AsReadOnly(rows);
        Categories = Array.AsReadOnly(rows.Select(row => AuditHistoryCategoryClassifier.Classify(row.Action))
            .Distinct().OrderBy(category => category).ToArray());
    }

    internal static AuditVerifiedRecentFilter? Capture(IReadOnlyList<AuditEntry> entries)
    {
        if (entries.Count is 0 or > ActivityLogReviewWindow.Limit) return null;
        var rows = new AuditEntry[entries.Count];
        for (int i = 0; i < rows.Length; i++)
        {
            if (entries[i] is not { } row) return null;
            rows[i] = new AuditEntry
            {
                Sequence = row.Sequence, TimestampUtc = row.TimestampUtc, Action = row.Action,
                Subject = row.Subject, Detail = row.Detail
            };
        }
        return new(rows);
    }

    internal string? BuildRedactedCopy(AuditHistoryCategory? category, string? entryNumber = null, string? utcDay = null)
    {
        var visible = RowsFor(category, entryNumber, utcDay);
        if (visible.Count == 0 || visible.Any(row => row.Sequence < 1
            || !ActivityLogReviewWindow.HasObservedUtcTimestamp(row.TimestampUtc))) return null;
        return string.Join("\n", visible.Select(row => FormattableString.Invariant(
            $"#{row.Sequence} · {AuditVerifiedPageFilter.FormatObservedUtc(row.TimestampUtc)} · {AuditHistoryCategoryClassifier.Classify(row.Action)}")));
    }

    internal IReadOnlyList<AuditEntry> RowsFor(AuditHistoryCategory? category, string? entryNumber = null, string? utcDay = null)
    {
        if (!AuditReviewRowSelection.TryParse(entryNumber, utcDay, out var filters)) return [];
        if (category is null && filters == default) return _rows;
        return _rows.Where(row => filters.Matches(row.Sequence, row.TimestampUtc)
            && (category is null || AuditHistoryCategoryClassifier.Classify(row.Action) == category)).ToArray();
    }
}

/// <summary>Exact local selectors for rows already returned by a verified audit read.</summary>
internal readonly record struct AuditReviewRowSelection(long? Number, DateOnly? FirstDay, DateOnly? LastDay)
{
    internal static bool TryParse(string? entryNumber, string? utcDay, out AuditReviewRowSelection filters)
    {
        filters = default;
        DateOnly? firstDay = null, lastDay = null;
        if (!string.IsNullOrEmpty(utcDay))
        {
            ReadOnlySpan<char> dateText = utcDay.AsSpan();
            if (dateText.Length is not (10 or 22) || !TryReadDate(dateText[..10], out DateOnly first)) return false;
            DateOnly last = first;
            if (dateText.Length == 22 && (!dateText.Slice(10, 2).SequenceEqual("..")
                || !TryReadDate(dateText[12..], out last) || last < first)) return false;
            firstDay = first;
            lastDay = last;
        }

        long? number = null;
        if (!string.IsNullOrEmpty(entryNumber))
        {
            ReadOnlySpan<char> digits = entryNumber.AsSpan();
            if (digits[0] == '#') digits = digits[1..];
            if (digits is not { Length: > 0 and <= 19 } || digits[0] == '0') return false;
            foreach (char digit in digits)
                if (digit is < '0' or > '9') return false;
            if (!long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out long parsed)) return false;
            number = parsed;
        }

        filters = new(number, firstDay, lastDay);
        return true;
    }

    private static bool TryReadDate(ReadOnlySpan<char> text, out DateOnly value) =>
        DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out value);

    internal bool Matches(long sequence, DateTime timestamp)
    {
        if (Number is long exact && sequence != exact) return false;
        if (FirstDay is not DateOnly first) return true;
        if (LastDay is not DateOnly last || !ActivityLogReviewWindow.HasObservedUtcTimestamp(timestamp)) return false;
        DateOnly day = DateOnly.FromDateTime(timestamp);
        return day >= first && day <= last;
    }
}

/// <summary>One explicit lookup before the verified recent window. It does not move the paging cursor.</summary>
internal sealed class AuditExactEarlierEntry
{
    internal AuditHistoryCursor Cursor { get; }
    internal int Sequence => Cursor.BeforeSequence - 1;

    private AuditExactEarlierEntry(AuditHistoryCursor cursor) => Cursor = cursor;

    internal static AuditExactEarlierEntry? Create(AuditHistoryCursor firstEarlier, string? text)
    {
        if (!firstEarlier.IsValid() || !AuditReviewRowSelection.TryParse(text, null, out var selection)
            || selection.Number is not long number || number < 1 || number >= firstEarlier.BeforeSequence)
            return null;
        return new(firstEarlier with { BeforeSequence = (int)number + 1 });
    }

    internal AuditVerifiedHistoryRow? Select(AuditVerifiedHistoryPage? page) =>
        page is not null && page.Matches(Cursor) && page.Rows[0] is { } row && row.Sequence == Sequence
            ? new(row.Sequence, row.TimestampUtc, row.Category) : null;
}

/// <summary>Read-only projection of one already verified redacted page.</summary>
internal sealed class AuditVerifiedPageFilter
{
    private readonly IReadOnlyList<AuditVerifiedHistoryRow> _rows;

    internal int Count => _rows.Count;
    internal IReadOnlyList<AuditHistoryCategory> Categories { get; }

    private AuditVerifiedPageFilter(AuditVerifiedHistoryRow[] rows)
    {
        _rows = Array.AsReadOnly(rows);
        Categories = Array.AsReadOnly(rows.Select(row => row.Category).Distinct().OrderBy(category => category).ToArray());
    }

    internal static AuditVerifiedPageFilter? Capture(AuditHistoryCursor cursor, AuditVerifiedHistoryPage page)
    {
        if (page.Rows is not { Count: > 0 and <= AuditHistoryCursor.PageSize }) return null;
        var rows = page.Rows.ToArray();
        return (page with { Rows = rows }).Matches(cursor) ? new(rows) : null;
    }

    // Keep an active selection visible with a zero count on a page that lacks it.
    // Unobserved categories do not otherwise become filter choices.
    internal IReadOnlyList<AuditHistoryCategory> CategoriesIncluding(AuditHistoryCategory? selected) =>
        selected is { } category && Enum.IsDefined(category) && !Categories.Contains(category)
            ? Array.AsReadOnly(Categories.Append(category).OrderBy(value => value).ToArray())
            : Categories;

    internal static string? FormatObservedUtc(DateTime timestamp) =>
        ActivityLogReviewWindow.HasObservedUtcTimestamp(timestamp) ? FormattableString.Invariant($"{timestamp:O}") : null;

    // Stable, redacted plain-text rows for an explicit local copy. Do not copy
    // an empty filter or present an unspecified/local clock as an observed UTC time.
    internal string? BuildRedactedCopy(AuditHistoryCategory? category, string? entryNumber = null, string? utcDay = null)
    {
        var visible = RowsFor(category, entryNumber, utcDay);
        if (visible.Count == 0 || visible.Any(row => !ActivityLogReviewWindow.HasObservedUtcTimestamp(row.TimestampUtc))) return null;
        return string.Join("\n", visible.Select(row =>
            FormattableString.Invariant($"#{row.Sequence} · {FormatObservedUtc(row.TimestampUtc)} · {row.Category}")));
    }

    internal IReadOnlyList<AuditVerifiedHistoryRow> RowsFor(AuditHistoryCategory? category, string? entryNumber = null, string? utcDay = null)
    {
        if (!AuditReviewRowSelection.TryParse(entryNumber, utcDay, out var filters)) return [];
        if (category is null && filters == default) return _rows;
        return _rows.Where(row => filters.Matches(row.Sequence, row.TimestampUtc)
            && (category is null || row.Category == category)).ToArray();
    }
}
