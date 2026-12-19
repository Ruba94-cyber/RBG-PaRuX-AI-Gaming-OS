using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteImportOutcomeTests
{
    private static readonly PlayniteImportedGameDto Fixture = new("id", "Fixture", "synthetic.png", "fixture");

    [Fact]
    public void Reports_only_aggregates_and_allows_skips_outside_the_eligible_receipt()
    {
        var result = new PlayniteImportResultDto(2, 1, 2, [Fixture, Fixture with { Id = "two", CoverPath = "" }],
            ["private-result-detail", "another-private-detail"]);
        Assert.Equal(new PlayniteImportOutcome(1, 2), PlayniteImportOutcome.From(result, 3));
        Assert.Equal(new PlayniteImportOutcome(0, 0), PlayniteImportOutcome.From(new(0, 3, 0, [], []), 3));
    }

    [Theory]
    [InlineData("over-counted")]
    [InlineData("under-counted")]
    [InlineData("missing-row")]
    [InlineData("duplicate-row")]
    [InlineData("null-row")]
    [InlineData("negative")]
    [InlineData("too-many-skips")]
    [InlineData("too-many-warnings")]
    [InlineData("missing-warnings")]
    [InlineData("missing-title-key")]
    public void Refuses_incoherent_completion_before_any_cover_access(string scenario)
    {
        PlayniteImportResultDto good = new(1, 1, 0, [Fixture], []);
        var invalid = scenario switch
        {
            "over-counted" => good with { AlreadyInLibrary = 2 },
            "under-counted" => good with { AlreadyInLibrary = 0 },
            "missing-row" => good with { Games = [] },
            "duplicate-row" => good with { Imported = 2, AlreadyInLibrary = 0, Games = [Fixture, Fixture with { Id = "ID" }] },
            "null-row" => good with { Games = [null!] },
            "negative" => good with { Skipped = -1 },
            "too-many-skips" => good with { Skipped = int.MaxValue },
            "too-many-warnings" => good with { Problems = ["1", "2", "3"] },
            "missing-warnings" => good with { Problems = null! },
            "missing-title-key" => good with { Games = [Fixture with { TitleKey = "" }] },
            _ => throw new System.InvalidOperationException(),
        };
        Assert.Null(PlayniteImportOutcome.From(invalid, 2));
    }

    [Fact]
    public void Desktop_admits_receipt_before_covers_and_reports_partial_outcomes_without_raw_details()
    {
        const string relative = "src/PaRuX.App/Views/PlayniteImportPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string import = view[view.IndexOf("private async Task ImportAsync()", System.StringComparison.Ordinal)..];
        int gate = import.IndexOf("PlayniteImportOutcome.From(result, reviewedEligible)", System.StringComparison.Ordinal);
        int covers = import.IndexOf("GameCoverStore.Set", System.StringComparison.Ordinal);
        Assert.True(gate >= 0 && covers > gate);
        Assert.Contains("int reviewedEligible = _previewRows.Count(game => game.Importable);", import[..gate]);
        Assert.Contains("await _refreshLibrary();", import[gate..covers]);
        Assert.Contains("outcome.CoverOffers - covers", import[covers..]);
        Assert.Contains("outcome.CoreIssues > 0 || coverFailures > 0", import[covers..]);
        Assert.DoesNotContain("result.Problems", import);
    }
}
