using System;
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
    private const int FullLimit = 4096;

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

    internal static bool MatchesExcerpt(DocumentSearchExcerpt.Preview excerpt, string text, bool allTerms = false)
    {
        string filter = text.Trim();
        if (filter.Length == 0) return true;
        if (filter.Length > MaximumLength || CanonicalText(filter) is not { } normalized) return false;
        string returned = excerpt.Expanded ?? excerpt.Summary;
        if (excerpt.ExpandedWasClipped) returned = returned[..^1];
        if (CanonicalText(returned) is not { } available) return false;
        if (!allTerms) return available.Contains(normalized, StringComparison.OrdinalIgnoreCase);

        // Split only on whitespace. Punctuation remains literal; no provider
        // syntax, stemming, scoring, or access beyond this returned excerpt.
        return normalized.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .All(term => available.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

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

/// <summary>At most two inspectable excerpts from one still-visible returned result list.</summary>
internal sealed class DocumentSearchExcerptComparison
{
    internal sealed record Row(DocumentSearchOpenFeedback.ResultList Displayed, object Card, string Citation,
        DocumentSearchExcerpt.Preview Excerpt, bool Previous);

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

    internal void Clear() => (_first, _second) = (null, null);
}

/// <summary>The exact folder identity displayed to the owner. Never infer all-sources from a missing identity.</summary>
internal sealed record DocumentSearchSourceIdentity(string Id, string Path, DateTime AddedUtc)
{
    internal static DocumentSearchSourceIdentity Capture(PaRuX.Contracts.RagSourceDto source) =>
        new(source.Id, source.FolderPath, source.AddedUtc);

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
