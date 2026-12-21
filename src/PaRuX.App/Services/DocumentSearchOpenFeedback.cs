using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace PaRuX.Services;

/// <summary>UI-thread ownership of feedback, not cancellation of an admitted document open.</summary>
internal sealed class DocumentSearchOpenFeedback
{
    internal sealed class ResultList { }

    private ResultList? _current;
    private object? _latestClick;
    private bool _suspended;

    public ResultList BeginResults()
    {
        RetireResults();
        return _current = new ResultList();
    }

    public void RetireResults()
    {
        _current = null;
        _latestClick = null;
    }

    // A changed visible subset retires pending feedback and review consent,
    // but does not replace the results or reset their expanded excerpts.
    internal void RetirePendingOpen() => _latestClick = null;

    public void Suspend()
    {
        _suspended = true;
        _latestClick = null;
    }

    public void Resume() => _suspended = false;

    internal bool IsDisplayed(ResultList displayed) => !_suspended && ReferenceEquals(_current, displayed);

    public Task OpenAsync(ResultList displayed, Func<Task<string>> open, Action<string> publish) =>
        OpenReviewedAsync(displayed, async _ => await open(), publish);

    public async Task OpenReviewedAsync(ResultList displayed, Func<Func<bool>, Task<string?>> open, Action<string> publish)
    {
        if (!IsDisplayed(displayed)) return;

        var click = new object();
        _latestClick = click;
        bool IsCurrent() => IsDisplayed(displayed) && ReferenceEquals(_latestClick, click);
        string? status = await open(IsCurrent);
        if (status is not null && IsCurrent()) publish(status);
    }
}

/// <summary>Two sizes of the same already returned search excerpt. No file read or query.</summary>
internal static class DocumentSearchExcerpt
{
    private const int SummaryLimit = 320;
    internal const int FullLimit = 4096;

    internal sealed record Preview(string Summary, string? Expanded)
    {
        // A generated truncation marker is not text returned by Core.
        internal bool ExpandedWasClipped { get; init; }
    }

    internal static Preview FromReturnedText(string text) =>
        new(Bound(text, SummaryLimit), text.Length > SummaryLimit ? Bound(text, FullLimit) : null)
        { ExpandedWasClipped = text.Length > FullLimit };

    private static string Bound(string text, int limit)
    {
        if (text.Length <= limit) return text;
        // Do not leave half a surrogate pair before the truncation marker.
        if (char.IsHighSurrogate(text[limit - 1]) && char.IsLowSurrogate(text[limit])) limit--;
        return text[..limit] + "…";
    }
}


/// <summary>Prepares only the citation label already shown on one result card.</summary>
internal static class DocumentSearchCitationCopy
{
    internal const int MaximumLength = 512;

    internal static string? ReadDisplayedLabel(string? citation, bool previous, bool italian)
    {
        if (citation is not { Length: > 0 and <= MaximumLength } || string.IsNullOrWhiteSpace(citation)) return null;
        for (int i = 0; i < citation.Length; i++)
        {
            char current = citation[i];
            if (char.IsControl(current) || current is '\u2028' or '\u2029' || char.IsLowSurrogate(current)) return null;
            if (char.IsHighSurrogate(current) && (++i == citation.Length || !char.IsLowSurrogate(citation[i]))) return null;
        }
        // Keep the exact returned label and mark retained citations without exporting any other metadata.
        return !previous ? citation : citation + "\n" + (italian ? "Versione indicizzata precedente." : "Previous indexed version.");
    }
}

/// <summary>Copies only the intact source-label receipt of an ordinary Chat reply.</summary>
internal static class ChatRetrievedSourceCopy
{
    internal static string? Read(IReadOnlyList<string>? labels)
    {
        if (labels is not { Count: > 0 and <= 32 }) return null;
        foreach (string label in labels)
            if (DocumentSearchCitationCopy.ReadDisplayedLabel(label, previous: false, italian: false) is null)
                return null;
        return string.Join("\n", labels);
    }
}

/// <summary>Orders only an already returned result snapshot, never the index or a file path.</summary>
internal static class DocumentSearchResultOrder
{
    internal static IReadOnlyList<T> Project<T>(IReadOnlyList<T> returned, Func<T, string?> fileName, bool byFileName)
    {
        if (!byFileName) return returned;
        // OrderBy is stable: same names retain Core's order, with no attempt
        // to infer that two same-name results refer to the same document.
        return returned.OrderBy(row => string.IsNullOrWhiteSpace(fileName(row)) ? 1 : 0)
            .ThenBy(fileName, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }
}

/// <summary>Neighbors within only one explicitly chosen response-local file/version group.</summary>
internal static class DocumentSearchReturnedNavigation
{
    internal sealed record Row(object Card, string Group, bool Previous, bool Visible);

    internal static (object? Previous, object? Next) Neighbors(IReadOnlyList<Row> displayed, object current, string? scopedGroup)
    {
        if (DocumentSearchResultFilter.ParseReturnedDocumentGroup(scopedGroup) is null) return default;
        Row? anchor = null;
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var row in displayed)
        {
            if (!seen.Add(row.Card)) return default;
            if (ReferenceEquals(row.Card, current)) anchor = row;
        }
        if (anchor is not { Visible: true } || anchor.Group != scopedGroup) return default;

        object? previous = null;
        bool found = false;
        foreach (var row in displayed)
        {
            if (!row.Visible || row.Group != scopedGroup || row.Previous != anchor.Previous) continue;
            if (found) return (previous, row.Card);
            if (ReferenceEquals(row.Card, current)) found = true;
            else previous = row.Card;
        }
        return (previous, null);
    }
}

/// <summary>Local filtering only of the displayed result metadata, never paths, excerpts or the index.</summary>
internal static class DocumentSearchResultFilter
{
    internal const int MaximumLength = 200;
    private const int MaximumCanonicalLabelLength = 4096;

    internal static string? ParseReturnedDocumentGroup(string? token) =>
        token is { Length: 32 } && Guid.TryParseExact(token, "N", out Guid parsed) && parsed != Guid.Empty
            && string.Equals(token, parsed.ToString("N"), StringComparison.Ordinal) ? token : null;

    internal static bool MatchesDocumentGroup(string? active, string? row) =>
        active == null || string.Equals(active, row, StringComparison.Ordinal);

    // False includes an older Core that omitted the flag; neither case
    // attests that the indexed bytes still match the file on disk.
    internal static bool MatchesVersion(bool explicitlyPrevious, bool hidePrevious) =>
        !hidePrevious || !explicitlyPrevious;

    internal static bool Matches(string? fileName, string? citation, string text)
    {
        string filter = text.Trim();
        if (filter.Length == 0) return true;
        if (filter.Length > MaximumLength || CanonicalText(filter) is not { } normalized) return false;
        return Contains(fileName) || Contains(citation);

        bool Contains(string? label) => label != null
            && (label.Length <= MaximumCanonicalLabelLength
                ? CanonicalText(label)?.Contains(normalized, StringComparison.OrdinalIgnoreCase) == true
                : label.Contains(filter, StringComparison.OrdinalIgnoreCase));
    }

    // Each projection belongs to one current results list. Cache only the
    // already displayed, bounded content, and only if it is actually filtered.
    internal sealed class SearchableExcerpt(DocumentSearchExcerpt.Preview excerpt)
    {
        private bool _prepared;
        private string? _available;

        internal string? GetCanonicalText()
        {
            if (!_prepared)
            {
                string returned = excerpt.Expanded ?? excerpt.Summary;
                if (excerpt.ExpandedWasClipped) returned = returned[..^1];
                _available = CanonicalText(returned);
                _prepared = true;
            }
            return _available;
        }
    }

    internal readonly struct ExcerptQuery
    {
        private readonly string? _normalized;
        private readonly string[]? _terms;

        internal ExcerptQuery(string text, bool allTerms)
        {
            string filter = text.Trim();
            _normalized = filter.Length <= MaximumLength ? CanonicalText(filter) : null;
            // Punctuation remains literal; no provider syntax or access
            // beyond each returned excerpt. Split once for all visible rows.
            _terms = allTerms && _normalized is { Length: > 0 }
                ? _normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries) : null;
        }

        internal bool Matches(SearchableExcerpt excerpt)
        {
            if (_normalized is null) return false;
            if (_normalized.Length == 0) return true;
            if (excerpt.GetCanonicalText() is not { } available) return false;
            if (_terms is null) return available.Contains(_normalized, StringComparison.OrdinalIgnoreCase);
            foreach (string term in _terms)
                if (!available.Contains(term, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
    }

    internal static bool MatchesExcerpt(DocumentSearchExcerpt.Preview excerpt, string text, bool allTerms = false) =>
        new ExcerptQuery(text, allTerms).Matches(new SearchableExcerpt(excerpt));

    private static string? CanonicalText(string value)
    {
        if (Ascii.IsValid(value)) return value;
        try { return value.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return null; }
    }
}


internal static class DocumentSearchResultLimit
{
    internal static IReadOnlyList<int> Choices { get; } = Array.AsReadOnly(new[] { 15, 30, 50 });

    internal static int? Resolve(int selectedIndex) =>
        selectedIndex >= 0 && selectedIndex < Choices.Count ? Choices[selectedIndex] : null;

    internal static string Describe(int displayed, int requested, bool italian) =>
        displayed == requested
            ? (italian ? $"Visualizzati fino a {requested} risultati. Potrebbero essercene altri."
                : $"Showing up to {requested} results. There may be more.")
            : (italian ? $"{displayed} risultati restituiti" : $"{displayed} results returned");
}

/// <summary>Presentation-only qualifiers for identical citations in one returned result list.</summary>
internal static class DocumentCitationLabels
{
    internal sealed record Row(string Citation, string? Group);
    internal readonly record struct Qualifier(int Number, bool IsSource);

    internal static IReadOnlyList<Qualifier?> ForReturnedRows(IReadOnlyList<Row> rows)
    {
        var collisions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var bucket in rows.Where(row => !string.IsNullOrWhiteSpace(row.Citation))
                     .GroupBy(row => row.Citation, StringComparer.Ordinal))
        {
            int unknown = bucket.Count(row => string.IsNullOrWhiteSpace(row.Group));
            int known = bucket.Where(row => !string.IsNullOrWhiteSpace(row.Group))
                .Select(row => row.Group!).Distinct(StringComparer.Ordinal).Count();
            if (unknown + known > 1) collisions.Add(bucket.Key);
        }

        // Derive labels once, in the unfiltered returned order. The group is
        // used only internally and its contents never enter a label.
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        var result = new Qualifier?[rows.Count];
        for (int i = 0; i < rows.Count; i++)
        {
            Row row = rows[i];
            if (!collisions.Contains(row.Citation)) continue;
            if (string.IsNullOrWhiteSpace(row.Group))
            {
                result[i] = new(i + 1, IsSource: false);
                continue;
            }
            if (!numbers.TryGetValue(row.Group, out int number))
                numbers.Add(row.Group, number = numbers.Count + 1);
            result[i] = new(number, IsSource: true);
        }
        return result;
    }
}

/// <summary>At most two inspectable excerpts from one still-visible returned result list.</summary>
internal sealed class DocumentSearchExcerptComparison
{
    internal sealed record Row(DocumentSearchOpenFeedback.ResultList Displayed, object Card, string Citation,
        DocumentSearchExcerpt.Preview Excerpt, bool Previous)
    {
        internal object? ResultControl { get; init; }
    }

    private Row? _first;
    private Row? _second;

    internal bool TryAdd(DocumentSearchOpenFeedback.ResultList? active, Row row, Func<object, bool> cardVisible)
    {
        if (!ReferenceEquals(active, row.Displayed) || !cardVisible(row.Card)
            || string.IsNullOrWhiteSpace(row.Citation)
            || string.IsNullOrWhiteSpace(row.Excerpt.Expanded ?? row.Excerpt.Summary))
            return false;
        RetainVisible(active, cardVisible);
        if (_first is null) { _first = row; return true; }
        if (_second is not null || ReferenceEquals(_first.Card, row.Card)) return false;
        _second = row;
        return true;
    }

    // Navigation must resolve the exact still-visible selection, not an
    // equal caption, a reused comparison slot or a newly returned card.
    internal object? FindVisibleResultControl(DocumentSearchOpenFeedback.ResultList? active, Row expected,
        Func<object, bool> cardVisible)
    {
        if ((!ReferenceEquals(_first, expected) && !ReferenceEquals(_second, expected))
            || !ReferenceEquals(active, expected.Displayed) || !Visible(_first)
            || (_second is not null && !Visible(_second))) return null;
        return expected.ResultControl;

        bool Visible(Row? row) => row is not null && ReferenceEquals(active, row.Displayed) && cardVisible(row.Card);
    }

    // The rendered comparison can remove exactly one selected row, not the
    // current occupant of a reused slot or a value-equivalent replacement.
    internal bool TryRemove(DocumentSearchOpenFeedback.ResultList? active, Row expected,
        Func<object, bool> cardVisible)
    {
        if (!ReferenceEquals(active, expected.Displayed) || !cardVisible(expected.Card)) return false;
        var (first, second) = RetainVisible(active, cardVisible);
        if (ReferenceEquals(first, expected)) { (_first, _second) = (second, null); return true; }
        if (ReferenceEquals(second, expected)) { _second = null; return true; }
        return false;
    }

    internal (Row? First, Row? Second) RetainVisible(DocumentSearchOpenFeedback.ResultList? active,
        Func<object, bool> cardVisible)
    {
        if (!Owns(_first) || (_second is not null && !Owns(_second))) Clear();
        return (_first, _second);

        bool Owns(Row? row) => row is not null && ReferenceEquals(active, row.Displayed) && cardVisible(row.Card);
    }

    internal DocumentSearchExcerptLineDifference.Review? ReviewLineDifferences(DocumentSearchOpenFeedback.ResultList? active,
        Row expectedFirst, Row expectedSecond, Func<object, bool> cardVisible)
    {
        if (active is null || !ReferenceEquals(_first, expectedFirst) || !ReferenceEquals(_second, expectedSecond)
            || !ReferenceEquals(expectedFirst.Displayed, active) || !ReferenceEquals(expectedSecond.Displayed, active)
            || !cardVisible(expectedFirst.Card) || !cardVisible(expectedSecond.Card))
            return null;
        return DocumentSearchExcerptLineDifference.Build(expectedFirst.Excerpt, expectedSecond.Excerpt);
    }

    internal void Clear() => (_first, _second) = (null, null);
}

/// <summary>Ordinal line alignment of two bounded returned excerpts, not of their source documents.</summary>
internal static class DocumentSearchExcerptLineDifference
{
    internal const int MaximumLines = 128;
    internal const int MaximumDisplayedChangesPerSide = 12;

    internal enum Outcome { Compared, ClippedExcerpt, UnsupportedText, TooManyLines }
    internal sealed record ChangedLine(bool FromFirst, int LineNumber, string Text);
    internal sealed record Review(Outcome Outcome, IReadOnlyList<ChangedLine> Lines, int AdditionalChanges);

    internal static Review Build(DocumentSearchExcerpt.Preview first, DocumentSearchExcerpt.Preview second)
    {
        static Review Unavailable(Outcome outcome) => new(outcome, Array.Empty<ChangedLine>(), 0);
        if (first.ExpandedWasClipped || second.ExpandedWasClipped) return Unavailable(Outcome.ClippedExcerpt);
        string a = first.Expanded ?? first.Summary;
        string b = second.Expanded ?? second.Summary;
        if (!IsComparable(a) || !IsComparable(b)) return Unavailable(Outcome.UnsupportedText);

        static string[] Lines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        string[] left = Lines(a), right = Lines(b);
        if (left.Length > MaximumLines || right.Length > MaximumLines) return Unavailable(Outcome.TooManyLines);

        int stride = right.Length + 1;
        var common = new byte[(left.Length + 1) * stride];
        for (int i = left.Length - 1; i >= 0; i--)
            for (int j = right.Length - 1; j >= 0; j--)
                common[i * stride + j] = string.Equals(left[i], right[j], StringComparison.Ordinal)
                    ? (byte)(common[(i + 1) * stride + j + 1] + 1)
                    : Math.Max(common[(i + 1) * stride + j], common[i * stride + j + 1]);

        var changes = new List<ChangedLine>();
        int additional = 0, firstShown = 0, secondShown = 0;
        for (int i = 0, j = 0; i < left.Length || j < right.Length;)
        {
            if (i < left.Length && j < right.Length && string.Equals(left[i], right[j], StringComparison.Ordinal))
            {
                i++;
                j++;
            }
            else if (i < left.Length && (j == right.Length || common[(i + 1) * stride + j] >= common[i * stride + j + 1]))
            {
                if (firstShown++ < MaximumDisplayedChangesPerSide) changes.Add(new(true, i + 1, left[i]));
                else additional++;
                i++;
            }
            else
            {
                if (secondShown++ < MaximumDisplayedChangesPerSide) changes.Add(new(false, j + 1, right[j]));
                else additional++;
                j++;
            }
        }
        return new(Outcome.Compared, changes.AsReadOnly(), additional);
    }

    private static bool IsComparable(string text)
    {
        if (text.Length > DocumentSearchExcerpt.FullLimit) return false;
        for (int i = 0; i < text.Length; i++)
        {
            char current = text[i];
            if ((char.IsControl(current) && current is not ('\r' or '\n' or '\t'))
                || current is '\u2028' or '\u2029' || char.IsLowSurrogate(current)) return false;
            if (char.IsHighSurrogate(current) && (++i == text.Length || !char.IsLowSurrogate(text[i]))) return false;
        }
        return true;
    }
}

/// <summary>The exact folder identity displayed to the owner. Never infer all-sources from a missing identity.</summary>
internal sealed record DocumentSearchSourceIdentity(string Id, string Path, DateTime AddedUtc)
{
    internal static DocumentSearchSourceIdentity Capture(PaRuX.Contracts.RagSourceDto source) =>
        new(source.Id, source.FolderPath, source.AddedUtc);

    internal string? RegistrationFingerprint => PaRuX.Contracts.ReviewedDocumentSearchScope.Fingerprint(Id, Path, AddedUtc);

    internal bool IsAvailable(IEnumerable<PaRuX.Contracts.RagSourceDto> observed)
    {
        if (string.IsNullOrWhiteSpace(Id) || string.IsNullOrWhiteSpace(Path)) return false;
        bool match = false;
        foreach (var source in observed)
        {
            if (!string.Equals(source.Id, Id, StringComparison.Ordinal)) continue;
            if (match || !source.Enabled || !string.Equals(source.FolderPath, Path, StringComparison.Ordinal)
                || source.AddedUtc != AddedUtc) return false;
            match = true;
        }
        return match;
    }
}
