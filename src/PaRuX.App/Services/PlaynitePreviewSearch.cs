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
        string query = raw.Trim();
        return review.Where(row =>
            row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || row.Platform?.Contains(query, StringComparison.OrdinalIgnoreCase) == true).ToArray();
    }
}
