using System;
using System.Collections.Generic;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal sealed record PlayniteImportOutcome(int CoverOffers, int CoreIssues)
{
    internal static PlayniteImportOutcome? From(PlayniteImportResultDto? result, int reviewedEligible)
    {
        if (result is not { Games: { } games, Problems: { } problems }
            || reviewedEligible is < 1 or > PlayniteReviewedLibraryPreview.MaximumGames
            || result.Imported < 0 || result.AlreadyInLibrary < 0 || result.Skipped < 0
            || (long)result.Imported + result.AlreadyInLibrary > reviewedEligible
            || (long)result.Imported + result.AlreadyInLibrary + result.Skipped < reviewedEligible
            || (long)result.Imported + result.AlreadyInLibrary + result.Skipped > PlayniteReviewedLibraryPreview.MaximumGames
            || games.Count != result.Imported || problems.Count > reviewedEligible)
            return null;

        int offered = 0;
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var game in games)
        {
            if (game is null || string.IsNullOrWhiteSpace(game.Id) || !ids.Add(game.Id)
                || string.IsNullOrWhiteSpace(game.TitleKey))
                return null;
            if (!string.IsNullOrEmpty(game.CoverPath)) offered++;
        }

        // Skip counts include non-eligible games, which are outside the eligible batch receipt.
        // Keep only counts; problem details can contain local paths or imported game metadata.
        return new(offered, problems.Count);
    }
}
