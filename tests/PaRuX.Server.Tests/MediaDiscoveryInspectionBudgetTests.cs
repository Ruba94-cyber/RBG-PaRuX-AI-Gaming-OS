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
}
