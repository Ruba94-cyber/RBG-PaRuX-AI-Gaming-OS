using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryInspectionBudgetTests
{
    private static (MediaRepoSummary Repo, string Tag, bool Trending) Row(string repository, string tag,
        long downloads, string? declaredTag = null) =>
        (new() { Id = repository, PipelineTag = declaredTag ?? tag, Downloads = downloads }, tag, false);

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void LowPopularityGuidedPublishersUseExistingBudget(bool music, bool cutout)
    {
        var ordinary = new[] { "text-to-image", "image-to-image", "text-to-video" }
            .SelectMany(tag => Enumerable.Range(0, 22).Select(i => Row("fixture/" + tag + "-" + i, tag, 2000 - i)));
        var unreviewed = Enumerable.Range(0, 22).SelectMany(i => new[]
        {
            Row("fixture/audio-" + i, "text-to-audio", 3000 - i),
            Row("fixture/cutout-" + i, CutoutDiscoveryOffer.Pipeline, 3000 - i)
        });
        // A publisher name alone cannot establish the dedicated inspection route.
        var repos = ordinary.Concat(unreviewed).Append(Row(MusicDiscoveryOffer.PublisherRepository, "text-to-audio", 1,
            music ? null : "image-to-image")).Append(Row(CutoutModel.Repository, CutoutDiscoveryOffer.Pipeline, 1,
            cutout ? null : "text-to-image")).ToArray();
        var selected = MediaDiscoveryService.SelectFeedInspections(repos);

        Assert.Equal(MediaDiscoveryService.MaxRepositoryInspections, selected.Count);
        Assert.Equal(selected.Count, selected.Select(row => row.Repo.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(music, selected.Any(row => row.Repo.Id == MusicDiscoveryOffer.PublisherRepository));
        Assert.Equal(cutout, selected.Any(row => row.Repo.Id == CutoutModel.Repository));
        Assert.DoesNotContain(selected, row => row.Repo.Id.StartsWith("fixture/audio-", StringComparison.Ordinal)
            || row.Repo.Id.StartsWith("fixture/cutout-", StringComparison.Ordinal));
        foreach (string tag in new[] { "text-to-image", "image-to-image", "text-to-video" })
            Assert.True(selected.Count(row => row.Tag == tag) >= MediaDiscoveryService.CapabilityInspectionSlots);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_video_floor_preserves_both_pipeline_cohorts_under_popularity_pressure(bool minorityTrending)
    {
        var dominant = new[] { "text-to-image", "image-to-image", "text-to-video" }
            .SelectMany(tag => Enumerable.Range(0, 40).Select(i => Row("fixture/" + tag + "-" + i, tag, 1000 - i)));
        var minority = Row("fixture/image-to-video-minority", "image-to-video", 1) with { Trending = minorityTrending };
        var music = Row(MusicDiscoveryOffer.PublisherRepository, "text-to-audio", 1);
        var cutout = Row(CutoutModel.Repository, CutoutDiscoveryOffer.Pipeline, 1);
        var selected = MediaDiscoveryService.SelectFeedInspections(dominant.Append(minority).Append(music).Append(cutout).ToArray());

        Assert.Equal(MediaDiscoveryService.MaxRepositoryInspections, selected.Count);
        Assert.Equal(selected.Count, selected.Select(row => row.Repo.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(selected.Take(32), row => ReferenceEquals(row.Repo, minority.Repo));
        Assert.Contains(selected.Take(32), row => row.Tag == "text-to-video");
        Assert.Contains(selected, row => row.Repo.Id == MusicDiscoveryOffer.PublisherRepository);
        Assert.Contains(selected, row => row.Repo.Id == CutoutModel.Repository);
    }

    [Fact]
    public void A_video_pipeline_slot_prefers_a_trending_signal_and_recent_publisher_metadata_over_equal_downloads()
    {
        const string tag = "image-to-video";
        var newer = Row("fixture/z-newer", tag, 5) with { Trending = true };
        var older = Row("fixture/a-older", tag, 5) with { Trending = true };
        var popular = Row("fixture/popular", tag, 10_000);
        newer.Repo.LastModifiedUtc = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        older.Repo.LastModifiedUtc = newer.Repo.LastModifiedUtc.Value.AddDays(-1);
        var noPublisherTag = Row("fixture/missing-tag", tag, 25_000) with { Trending = true };
        noPublisherTag.Repo.PipelineTag = null;
        var selected = MediaDiscoveryService.SelectFeedInspections([popular, older, newer, noPublisherTag]);
        Assert.Equal(newer.Repo.Id, selected[0].Repo.Id);
        Assert.Equal(noPublisherTag.Repo.Id, selected[1].Repo.Id);
        Assert.Equal(popular.Repo.Id, selected[2].Repo.Id);
    }
}
