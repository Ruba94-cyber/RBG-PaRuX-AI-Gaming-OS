using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryDuplicatePinTests
{
    private static readonly string Revision = new('a', 40);
    private static readonly string OldSha = new('b', 64);
    private static readonly string NewSha = new('c', 64);
    private static readonly DateTime Now = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Broad_catalogue_omits_duplicate_repository_and_keeps_independent_pins(bool malformed)
    {
        using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath switch
        {
            "/api/models" => JsonSerializer.Serialize(new[] { new { id = "org/mixed", sha = Revision }, new { id = "org/clean", sha = Revision } }),
            "/api/models/org/mixed" => Details("org/mixed", FileEntry("weights/model.gguf", OldSha),
                malformed ? new { rfilename = "weights/model.gguf", size = 0 } : FileEntry("weights/model.gguf", NewSha)),
            "/api/models/org/clean" => Details("org/clean", FileEntry("first/model.gguf", OldSha),
                FileEntry("second/model.gguf", NewSha), FileEntry("third/Model.gguf", NewSha)),
            _ => throw new InvalidOperationException("Unexpected fixture request.")
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var results = await provider.DiscoverAsync(CancellationToken.None);

        Assert.All(results, row => Assert.Equal("org/clean", row.RepoId));
        Assert.Equal(3, results.Count);
        Assert.All(results, row => Assert.Contains("trending", row.DiscoveryCohorts));
        Assert.Equal(3, results.Select(row => row.Key).Distinct().Count());
    }

    [Fact]
    public async Task Broad_catalogue_omits_case_only_aliases_and_keeps_repeated_basenames_in_distinct_directories()
    {
        using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath switch
        {
            "/api/models" => JsonSerializer.Serialize(new[] { new { id = "org/aliased", sha = Revision }, new { id = "org/clean", sha = Revision } }),
            "/api/models/org/aliased" => Details("org/aliased", FileEntry("weights/model.gguf", OldSha),
                FileEntry("weights/Model.gguf", NewSha)),
            "/api/models/org/clean" => Details("org/clean", FileEntry("first/model.gguf", OldSha),
                FileEntry("second/model.gguf", NewSha)),
            _ => throw new InvalidOperationException("Unexpected fixture request.")
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var results = await provider.DiscoverAsync(CancellationToken.None);

        Assert.All(results, row => Assert.Equal("org/clean", row.RepoId));
        Assert.Equal(new[] { "first/model.gguf", "second/model.gguf" },
            results.Select(row => row.RepoFilePath).OrderBy(path => path, StringComparer.Ordinal));
        Assert.Equal(2, results.Select(row => row.Key).Distinct().Count());
        Assert.All(results, row => Assert.Contains("trending", row.DiscoveryCohorts));
    }

    [Fact]
    public async Task Explicit_duplicate_keeps_saved_exact_pin_and_does_not_report_refresh_success()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var directory = Directory.CreateTempSubdirectory("discovery-exact-pin-");
        try
        {
            var store = new ModelDiscoveryCatalogStore(directory.FullName);
            Seed(store);
            using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath == "/api/models/org/mixed"
                ? Details("org/mixed", FileEntry("weights/model.gguf", NewSha), FileEntry("weights/model.gguf", OldSha))
                : throw new InvalidOperationException("Unexpected fixture request.")));
            var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http), store, () => Now);

            var result = await service.RefreshExplicitAsync(
                new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = ["org/mixed"] }, CancellationToken.None);

            AssertRetained(store, result);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(true, "digest")]
    [InlineData(false, "digest")]
    [InlineData(true, "size")]
    [InlineData(false, "size")]
    [InlineData(true, "same")]
    [InlineData(false, "same")]
    [InlineData(true, "new-revision")]
    [InlineData(true, "missing-hash")]
    public async Task Reobservation_never_replaces_complete_standard_bytes_at_the_same_commit(bool exact, string mode)
    {
        const string repo = "org/mixed", path = "weights/model.gguf";
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var directory = Directory.CreateTempSubdirectory("discovery-reobserved-pin-");
        try
        {
            var store = new ModelDiscoveryCatalogStore(directory.FullName);
            ModelDiscoveryCandidate old = Candidate(OldSha);
            old.DeclaredSizeBytes = 4096;
            old.DeclaredLicense = "apache-2.0";
            old.PublicUngatedVerified = true;
            store.Save(new ModelDiscoveryCatalog { LastSuccessUtc = Now.AddHours(-1), Candidates = [old] });

            string revision = mode == "new-revision" ? new('d', 40) : Revision;
            string? sha = mode switch { "digest" or "new-revision" => NewSha, "missing-hash" => null, _ => OldSha };
            int bytes = mode == "size" ? 8192 : 4096;
            object lfs = sha is null ? new { size = bytes } : new { size = bytes, sha256 = sha };
            using var http = new HttpClient(new InertHandler(uri => uri.AbsolutePath switch
            {
                "/api/models" => JsonSerializer.Serialize(new[] { new { id = repo, sha = revision } }),
                "/api/models/org/mixed" => JsonSerializer.Serialize(new
                {
                    id = repo, sha = revision, @private = false, gated = false, tags = new[] { "license:apache-2.0" },
                    siblings = new[] { new { rfilename = path, lfs } }
                }),
                _ => throw new InvalidOperationException("Unexpected fixture request.")
            }));
            var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http), store, () => Now)
                { GroupNoticeRoot = directory.FullName };
            var outcome = exact
                ? await service.RefreshExplicitAsync(new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = [repo] }, default)
                : await service.RefreshAsync(default);

            if (mode is "digest" or "size")
            {
                AssertRetained(store, outcome);
                Assert.Equal(4096, Assert.Single(store.Load().Candidates).DeclaredSizeBytes);
                return;
            }

            Assert.Equal("refreshed", outcome.Outcome);
            Assert.Equal(Now, outcome.ObservedUtc);
            var saved = store.Load();
            Assert.Equal(Now, saved.LastSuccessUtc);
            var active = Assert.Single(saved.Candidates, candidate => candidate.Disposition == "active");
            Assert.Equal((revision, sha, (long?)bytes), (active.Revision, active.DeclaredSha256, active.DeclaredSizeBytes));
            Assert.Equal("apache-2.0", active.DeclaredLicense);
            if (mode == "new-revision")
                Assert.Equal(OldSha, Assert.Single(saved.Candidates, row => row.Disposition == "stale").DeclaredSha256);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Core_rejects_repeated_identity_even_from_an_alternate_provider()
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        var directory = Directory.CreateTempSubdirectory("discovery-core-pin-");
        try
        {
            var store = new ModelDiscoveryCatalogStore(directory.FullName);
            Seed(store);
            var service = new ModelDiscoveryService(new DuplicateProvider(), store, () => Now);

            var result = await service.RefreshAsync(CancellationToken.None);

            AssertRetained(store, result);
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task Versioned_adapter_does_not_silently_discard_an_exact_duplicate()
    {
        string feed = JsonSerializer.Serialize(new
        {
            schemaVersion = 1,
            candidates = new[] { Row(OldSha), Row(NewSha) }
        });
        using var http = new HttpClient(new InertHandler(_ => feed));
        var adapter = new VersionedModelDiscoveryAdapter(new Uri("https://discovery.invalid/feed"), http);

        var failure = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() => adapter.DiscoverAsync(CancellationToken.None));

        Assert.Equal("invalid_feed", failure.Code);
        static object Row(string sha) => new { repoId = "org/mixed", revision = Revision, filePath = "weights/model.gguf", sha256 = sha };
    }

    private static void Seed(ModelDiscoveryCatalogStore store) => store.Save(new ModelDiscoveryCatalog
    {
        LastSuccessUtc = Now.AddHours(-1),
        Candidates = [Candidate(OldSha)]
    });

    private static void AssertRetained(ModelDiscoveryCatalogStore store, ModelDiscoveryRefreshResult result)
    {
        Assert.Equal("failed", result.Outcome);
        Assert.Equal("invalid_feed", result.ErrorCode);
        Assert.Null(result.ObservedUtc);
        var catalogue = store.Load();
        Assert.Equal(Now.AddHours(-1), catalogue.LastSuccessUtc);
        var retained = Assert.Single(catalogue.Candidates);
        Assert.Equal("active", retained.Disposition);
        Assert.Equal(OldSha, retained.DeclaredSha256);
    }

    private static ModelDiscoveryCandidate Candidate(string sha) => new()
    {
        Key = ModelDiscoveryIdentity.Key("org/mixed", Revision, "weights/model.gguf"),
        RepoId = "org/mixed", Revision = Revision, RepoFilePath = "weights/model.gguf",
        PinnedUrl = ModelDiscoveryIdentity.PinnedUrl("org/mixed", Revision, "weights/model.gguf"),
        DeclaredSha256 = sha, FirstSeenUtc = Now.AddHours(-2), LastSeenUtc = Now.AddHours(-1)
    };

    private static object FileEntry(string path, string sha) => new { rfilename = path, lfs = new { size = 4096, sha256 = sha } };
    private static string Details(string id, params object[] siblings) => JsonSerializer.Serialize(
        new { id, sha = Revision, @private = false, gated = false, siblings });

    private sealed class DuplicateProvider : IModelDiscoveryProvider
    {
        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelDiscoveryCandidate>>([Candidate(NewSha), Candidate(OldSha)]);
    }

    private sealed class InertHandler(Func<Uri, string> json) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(json(request.RequestUri!), Encoding.UTF8, "application/json")
            });
    }
}
