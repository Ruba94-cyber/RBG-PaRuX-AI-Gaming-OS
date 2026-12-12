using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryPublisherLicenseTests
{
    [Theory]
    [InlineData(""" "cardData":{"license":["apache-2.0","research-only"]},"tags":["license:apache-2.0"] """)]
    [InlineData(""" "cardData":{"license":"apache-2.0"},"tags":["license:apache-2.0","license:research-only"] """)]
    [InlineData(""" "cardData":{"license":"apache-2.0"},"tags":["License:research-only"] """)]
    [InlineData(""" "cardData":{"license":null},"tags":["license:apache-2.0"] """)]
    [InlineData(""" "cardData":{"license":["apache-2.0",true]} """)]
    [InlineData(""" "cardData":{"license":"apache-2.0","License":"research-only"} """)]
    [InlineData(""" "cardData":{"license":"apache-2.0"},"CardData":{"license":"research-only"} """)]
    [InlineData(""" "cardData":{"license":"other","license_name":"Model terms","License_Name":"Research only"} """)]
    [InlineData(""" "cardData":{"license":"apache-2.0\nother"} """)]
    public void Ambiguous_licence_withholds_only_the_affected_repository(string fields)
    {
        const string repo = """ {"id":"fixture/video","private":false,"disabled":false,"gated":false, """;
        const string independent = """ {"id":"fixture/other","private":false,"disabled":false,"gated":false,"cardData":{"license":"mit"}} """;
        var rows = HuggingFaceMediaDiscoveryProvider.ParseSearch("[" + repo + fields + "}," + independent + "]");
        Assert.Equal(2, rows.Count);
        Assert.Equal("unverified_repository_license", MediaDiscoveryPolicy.RepoRefusal(rows[0]));
        Assert.Null(MediaDiscoveryPolicy.RepoRefusal(rows[1]));
    }

    [Theory]
    [InlineData(""" "cardData":{"license":["Apache-2.0","apache-2.0"]},"tags":["license:Apache-2.0"] """, "Apache-2.0", null)]
    [InlineData(""" "tags":["license:apache-2.0"] """, "apache-2.0", null)]
    [InlineData(""" "cardData":{"license":"openrail++"} """, "openrail++", null)]
    [InlineData(""" "cardData":{"license":"other","license_name":"Example model terms"},"tags":["license:other"] """, "other", null)]
    [InlineData(""" "cardData":{"license":"research-only"},"tags":["license:research-only"] """, "research-only", "non_redistributable_license")]
    public void Consistent_declarations_preserve_existing_license_policy(string fields, string id, string? refusal)
    {
        const string repo = """ {"id":"fixture/video","private":false,"disabled":false,"gated":false, """;
        var row = Assert.Single(HuggingFaceMediaDiscoveryProvider.ParseSearch("[" + repo + fields + "}]"));
        Assert.Equal(id, row.License);
        Assert.Equal(refusal, MediaDiscoveryPolicy.RepoRefusal(row));
    }


    [Fact]
    public async Task Current_conflicting_rights_withdraw_an_existing_offer_without_inspection()
    {
        const string repo = "fixture/z-image-turbo";
        const string path = "z-image-turbo-bf16.safetensors";
        string revision = new('a', 40);
        var now = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        string directory = Path.Combine(Path.GetTempPath(), "media-rights-" + Guid.NewGuid().ToString("N"));
        var store = new MediaDiscoveryStore(directory);
        const string publisher = """
            [{"id":"fixture/z-image-turbo","pipeline_tag":"text-to-image","sha":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "private":false,"disabled":false,"gated":false,"cardData":{"license":"apache-2.0"},"tags":["license:research-only"]}]
            """;
        var provider = new FeedProvider(HuggingFaceMediaDiscoveryProvider.ParseSearch(publisher));
        var service = new MediaDiscoveryService(provider, store, MediaCompanionRegistry.Shipped, utcNow: () => now,
            pause: (_, _) => Task.CompletedTask);
        store.Save(new MediaDiscoveryCatalog
        {
            AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion,
            LastSuccessUtc = now.AddDays(-1),
            Inspected = [new() { RepoId = repo, Revision = revision, Outcome = "accepted", InspectedUtc = now.AddDays(-1) }],
            Candidates = [new()
            {
                Key = MediaDiscoveredCandidate.MakeKey(repo, revision, path),
                RepoId = repo, Revision = revision, Path = path, FileName = path,
                Sha256 = new('b', 64), SizeBytes = 2L * 1024 * 1024 * 1024,
                Capability = "image.generate", RegistryFamilyId = "z-image-turbo", License = "apache-2.0",
                FirstSeenUtc = now.AddDays(-1), LastSeenUtc = now.AddDays(-1)
            }]
        });
        try
        {
            Assert.Equal("ok", (await service.RefreshAsync(force: true, default)).Outcome);
            var current = store.Load();
            Assert.True(current.HasCurrentAccessProof);
            Assert.Empty(current.Candidates);
            Assert.Equal("rejected:unverified_repository_license", Assert.Single(current.Inspected).Outcome);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class FeedProvider(IReadOnlyList<MediaRepoSummary> rows) : IMediaDiscoveryProvider
    {
        public Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? knownETag, CancellationToken ct) =>
            Task.FromResult(new MediaSearchPage(false, null, rows));
        public Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct) =>
            throw new InvalidOperationException("The refused repository must not be inspected.");
        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct) =>
            throw new InvalidOperationException("The refused repository must not be inspected.");
        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path,
            long fileBytes, CancellationToken ct) => throw new InvalidOperationException("The refused repository must not be inspected.");
    }
}
