using System;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>Filter only the already reviewed, ordered Playnite preview. Never alter the import batch.</summary>
internal static class PlaynitePreviewSearch
{
    internal const int MaximumQueryLength = 128;

    internal static bool IsActive(string? raw) => !string.IsNullOrWhiteSpace(raw);

    internal static PlayniteGamePreviewDto[] Filter(PlayniteGamePreviewDto[] review, string? raw)
    {
        if (!IsActive(raw)) return review;
        if (raw!.Length > MaximumQueryLength || raw.Any(char.IsControl)) return [];
        string? query = Canonical(raw.Trim());
        if (query is null) return [];
        return review.Where(row =>
            Contains(row.Name, query) || Contains(row.Platform, query)).ToArray();
    }

    private static bool Contains(string? value, string query) =>
        value is not null && Canonical(value)?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;

    private static string? Canonical(string value)
    {
        // Form C unifies typed and catalog spellings without removing accents
        // or changing the reviewed display strings.
        if (value.All(static c => c <= 0x7f)) return value;
        try { return value.Normalize(); }
        catch (ArgumentException) { return null; }
    }
}
