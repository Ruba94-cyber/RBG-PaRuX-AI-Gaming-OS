using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MusicPublishedOfferTests
{
    private static readonly DateTime Batch = new(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Unpublished_newer_music_does_not_hide_the_exact_current_offer()
    {
        var current = Reviewed('a', Batch);
        var later = Reviewed('b', Batch.AddMinutes(1));
        var snapshot = Read(Batch, later, current);
        Assert.Equal(current.Key, snapshot.ReviewedMusic?.Key);
        var guide = MediaSetupPlanner.PlanGuidedMusic(true, MusicCheckpointInventory.Missing,
            new MediaHardware(16L << 30, 32L << 30), snapshot.ReviewedMusic, snapshot.Status.LastSuccess, usable: true);
        Assert.Equal(current.Revision, guide.Steps.Single(step => step.Id == MediaSetupPlanner.MusicStepId).Revision);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(guide, "music"));
    }

    [Fact]
    public void When_only_a_later_observation_exists_it_is_not_a_published_offer()
    {
        Assert.Null(Read(Batch, Reviewed('b', Batch.AddMinutes(1))).ReviewedMusic);
    }

    [Fact]
    public void Latest_eligible_receipt_tie_withholds_music_without_falling_back()
    {
        var a = Reviewed('a', Batch);
        var b = Reviewed('b', Batch);
        var earlier = Reviewed('c', Batch.AddMinutes(-1));
        Assert.Null(Read(Batch, earlier, b, a).ReviewedMusic);
        Assert.Null(Read(Batch, a, b, earlier).ReviewedMusic);
    }

    [Fact]
    public void Latest_unique_published_receipt_supersedes_a_historical_tie()
    {
        var a = Reviewed('a', Batch.AddMinutes(-1));
        var b = Reviewed('b', Batch.AddMinutes(-1));
        var current = Reviewed('c', Batch);
        Assert.Equal(current.Key, Read(Batch, a, current, b).ReviewedMusic?.Key);
    }

    [Fact]
    public void Unique_historical_receipt_is_kept_with_its_exact_original_date()
    {
        var a = Reviewed('a', Batch.AddHours(-2));
        var b = Reviewed('b', Batch.AddHours(-1));
        var unpublished = Reviewed('c', Batch.AddHours(1));
        var snapshot = Read(Batch, a, unpublished, b);
        Assert.Equal(b.Key, snapshot.ReviewedMusic?.Key);
        Assert.Equal(b.LastSeenUtc, snapshot.ReviewedMusic?.LastSeenUtc);
        Assert.Equal(Batch, snapshot.Status.LastSuccess);
        var guide = MediaSetupPlanner.PlanGuidedMusic(true, MusicCheckpointInventory.Missing,
            new MediaHardware(16L << 30, 32L << 30), snapshot.ReviewedMusic, snapshot.Status.LastSuccess, usable: true);
        Assert.Equal(b.LastSeenUtc, guide.HistoricalCheckpointObservedUtc);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(guide, "music"));
    }

    [Fact]
    public void No_successful_publication_does_not_expose_the_music_receipt()
    {
        Assert.Null(Read(null, Reviewed('a', Batch)).ReviewedMusic);
        Assert.Null(Read(DateTime.SpecifyKind(Batch, DateTimeKind.Unspecified), Reviewed('a', Batch)).ReviewedMusic);
    }

    private static MediaDiscoveredCandidate Reviewed(char revision, DateTime seen)
    {
        var repo = new MediaRepoSummary
        {
            Id = MusicDiscoveryOffer.PublisherRepository,
            Sha = new string(revision, 40),
            License = MusicWorkflow.License,
            PipelineTag = "text-to-audio"
        };
        return Assert.IsType<MediaDiscoveredCandidate>(MusicDiscoveryOffer.FromListing(repo,
            [new MediaRepoFile(MusicWorkflow.RepositoryPath, MusicWorkflow.CheckpointBytes, MusicWorkflow.CheckpointSha256)], seen));
    }

    private static MediaDiscoveryLive.Snapshot Read(DateTime? published, params MediaDiscoveredCandidate[] items)
    {
        var folder = Directory.CreateTempSubdirectory("parux-music-published-");
        var previous = MediaDiscoveryLive.DirectoryOverride;
        try
        {
            new MediaDiscoveryStore(folder.FullName).Save(new MediaDiscoveryCatalog
            {
                AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion,
                LastAttemptUtc = Batch,
                LastSuccessUtc = published,
                Candidates = items.ToList()
            });
            MediaDiscoveryLive.DirectoryOverride = folder.FullName;
            return MediaDiscoveryLive.ReadSnapshot();
        }
        finally
        {
            MediaDiscoveryLive.DirectoryOverride = previous;
            folder.Delete(recursive: true);
        }
    }
}
