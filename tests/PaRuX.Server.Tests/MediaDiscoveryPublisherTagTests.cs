using System.Text.Json;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryPublisherTagTests : IDisposable
{
    public void Dispose() { }

    [Fact]
    public void Repository_with_an_over_budget_tag_list_does_not_default_to_standard()
    {
        string tags = JsonSerializer.Serialize(Enumerable.Repeat("valid-tag", 64).Append("unfiltered"));
        MediaRepoSummary row = Parse("\"tags\":" + tags);
        Assert.Equal("unverified_repository_tags", MediaDiscoveryPolicy.RepoRefusal(row));
    }

    [Theory]
    [InlineData("\"tags\":[\"photoreal\",true]")]
    [InlineData("\"tags\":null")]
    [InlineData("\"tags\":[\"\"]")]
    [InlineData("\"tags\":[],\"Tags\":[\"unfiltered\"]")]
    public void Malformed_tag_evidence_refuses_only_that_repository(string fields)
    {
        MediaRepoSummary row = Parse(fields);
        Assert.Equal("unverified_repository_tags", MediaDiscoveryPolicy.RepoRefusal(row));
    }

    [Fact]
    public void Complete_tag_observation_retains_the_last_restriction_at_the_limit()
    {
        string tags = JsonSerializer.Serialize(Enumerable.Repeat("valid-tag", 63).Append("unfiltered"));
        MediaRepoSummary row = Parse("\"tags\":" + tags);
        Assert.Null(MediaDiscoveryPolicy.RepoRefusal(row));
        Assert.Equal("uncensored", MediaLaneClassifier.Classify(row.Tags, null, row.Id).Lane);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public async Task Repository_feed_does_not_reuse_a_validator_created_under_older_admission_rules(int previousVersion)
    {
        string directory = Path.Combine(Path.GetTempPath(), "media-tags-" + Guid.NewGuid().ToString("N"));
        var store = new MediaDiscoveryStore(directory);
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        string previousKey = MediaDiscoveryService.Queries[0].CacheKey + "|access-proof-v" + previousVersion;
        store.Save(new MediaDiscoveryCatalog
        {
            AccessProofVersion = previousVersion,
            LastSuccessUtc = now.AddDays(-1),
            SearchCache = [new() { Key = previousKey, ETag = "old-validator", FetchedUtc = now.AddDays(-1) }]
        });
        var provider = new PollingProvider();
        try
        {
            var service = new MediaDiscoveryService(provider, store, MediaCompanionRegistry.Shipped, utcNow: () => now,
                pause: (_, _) => Task.CompletedTask);
            Assert.Equal("ok", (await service.RefreshAsync(force: true, default)).Outcome);
            Assert.NotEmpty(provider.Validators);
            Assert.All(provider.Validators, Assert.Null);
            var upgraded = store.Load();
            Assert.True(upgraded.HasCurrentAccessProof);
            Assert.DoesNotContain(upgraded.SearchCache, row => row.Key == previousKey);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cached_cutout_listing_requires_current_standard_lane_even_at_same_revision(bool alternate)
    {
        string directory = Path.Combine(Path.GetTempPath(), "media-cutout-lane-" + Guid.NewGuid().ToString("N"));
        var store = new MediaDiscoveryStore(directory);
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        string revision = new('a', 40);
        var original = CutoutPublisher(revision, []);
        var files = new MediaRepoFile[] { new(CutoutModel.RepositoryPath, CutoutModel.Bytes, CutoutModel.Sha256) };
        MediaDiscoveredCandidate candidate = Assert.IsType<MediaDiscoveredCandidate>(
            CutoutDiscoveryOffer.FromListing(original, files, now.AddMinutes(-60)));
        store.Save(new MediaDiscoveryCatalog
        {
            AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion,
            LastSuccessUtc = now.AddMinutes(-60),
            ReviewedCutout = candidate,
            Inspected = [new() { RepoId = original.Id, Revision = revision, Outcome = "accepted", InspectedUtc = now.AddMinutes(-60) }]
        });
        var provider = new CutoutFeedProvider(CutoutPublisher(revision, alternate ? ["unfiltered"] : []), files);
        try
        {
            var service = new MediaDiscoveryService(provider, store, MediaCompanionRegistry.Shipped, utcNow: () => now,
                pause: (_, _) => Task.CompletedTask);
            Assert.Equal("ok", (await service.RefreshAsync(force: true, default)).Outcome);
            var revised = store.Load();
            if (alternate)
            {
                Assert.Null(revised.ReviewedCutout);
                Assert.Equal(1, provider.Inspections);
            }
            else
            {
                Assert.Equal(now, revised.ReviewedCutout?.LastSeenUtc);
                Assert.Equal(0, provider.Inspections);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static MediaRepoSummary CutoutPublisher(string revision, string[] tags)
    {
        string json = JsonSerializer.Serialize(new[]
        {
            new { id = CutoutModel.Repository, sha = revision, disabled = false, gated = false, @private = false,
                pipeline_tag = CutoutDiscoveryOffer.Pipeline, cardData = new { license = CutoutModel.License }, tags }
        });
        return Assert.Single(HuggingFaceMediaDiscoveryProvider.ParseSearch(json));
    }

    private sealed class CutoutFeedProvider(MediaRepoSummary repo, IReadOnlyList<MediaRepoFile> files) : IMediaDiscoveryProvider
    {
        internal int Inspections;
        public Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? knownETag, CancellationToken ct) =>
            Task.FromResult(new MediaSearchPage(false, null, query.PipelineTag == CutoutDiscoveryOffer.Pipeline ? [repo] : []));
        public Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct)
        {
            Inspections++;
            Assert.Equal(repo.Id, repoId);
            Assert.Equal(repo.Sha, revision);
            return Task.FromResult(files);
        }
        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct) =>
            throw new InvalidOperationException("The guided cutout source does not use a model card.");
        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path,
            long fileBytes, CancellationToken ct) => throw new InvalidOperationException("ONNX is not a Safetensors checkpoint.");
    }

    private sealed class PollingProvider : IMediaDiscoveryProvider
    {
        internal readonly List<string?> Validators = [];
        public Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? knownETag, CancellationToken ct)
        {
            Validators.Add(knownETag);
            return Task.FromResult(new MediaSearchPage(false, "new-validator", []));
        }
        public Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct) =>
            throw new InvalidOperationException("No repository should be inspected.");
        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct) =>
            throw new InvalidOperationException("No model card should be requested.");
        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path,
            long fileBytes, CancellationToken ct) => throw new InvalidOperationException("No header should be read.");
    }

    private static MediaRepoSummary Parse(string fields)
    {
        string repo = "{\"id\":\"fixture/video\",\"private\":false,\"disabled\":false,\"gated\":false,\"cardData\":{\"license\":\"apache-2.0\"},";
        string independent = "{\"id\":\"fixture/independent\",\"private\":false,\"disabled\":false,\"gated\":false,\"tags\":[],\"cardData\":{\"license\":\"apache-2.0\"}}";
        List<MediaRepoSummary> rows = HuggingFaceMediaDiscoveryProvider.ParseSearch("[" + repo + fields + "}," + independent + "]");
        Assert.Equal(2, rows.Count);
        Assert.Null(MediaDiscoveryPolicy.RepoRefusal(rows[1]));
        return rows[0];
    }
}
