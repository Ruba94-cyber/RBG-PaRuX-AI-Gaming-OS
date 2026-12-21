using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryBroadProofTests
{
    private static readonly DateTime Start = new(2026, 12, 8, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Unrelated_exact_refresh_preserves_the_exact_fresh_broad_receipt(bool legacy)
    {
        using var fixture = new Fixture();
        if (legacy) fixture.SeedLegacy();
        else await fixture.Broad();
        ModelDiscoveryCatalog before = fixture.Catalog;
        var original = Assert.IsType<CandidateTrendingShortlist>(fixture.Capture());
        await fixture.Exact("fixture/unrelated");

        Assert.True(original.SameAs(fixture.Capture()));
        Assert.Equal(Start.AddMinutes(6), fixture.Catalog.LastSuccessUtc);
        Assert.Equal(Start, fixture.Catalog.LastBroadSuccessUtc);
        Assert.False(fixture.Catalog.BroadRefreshFailed);
        Assert.Equal(Start, before.LastSuccessUtc);
        Assert.Null(fixture.Capture(now: Start.AddTicks(-1)));
        Assert.Null(fixture.Capture(now: Start.AddHours(24).AddTicks(1)));
    }

    [Fact]
    public async Task Failed_broad_refresh_is_not_revived_by_unrelated_exact_refresh()
    {
        using var fixture = new Fixture();
        await fixture.Broad();
        fixture.Provider.BroadFails = true;
        Assert.Equal("failed", (await fixture.Broad()).Outcome);
        Assert.Null(fixture.Capture());
        await fixture.Exact("fixture/unrelated");

        Assert.Null(fixture.Catalog.LastErrorCode);
        Assert.True(fixture.Catalog.BroadRefreshFailed);
        Assert.Null(fixture.Capture());
        fixture.Provider.BroadFails = false;
        await fixture.Broad();
        Assert.False(fixture.Catalog.BroadRefreshFailed);
        Assert.NotNull(fixture.Capture());
    }

    [Fact]
    public async Task Exact_lookup_never_renews_trending_membership_or_combines_disparate_batches()
    {
        using var fixture = new Fixture();
        await fixture.Broad();
        await fixture.Exact("fixture/first");
        Assert.NotNull(fixture.Capture(["fixture/second"]));
        Assert.Null(fixture.Capture(["fixture/first"]));
        Assert.Null(fixture.Capture()); // one retained broad result, one newer exact lookup
        Assert.Empty(Assert.Single(fixture.Catalog.Candidates, c => c.RepoId == "fixture/first").DiscoveryCohorts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Out_of_scope_explicit_response_cannot_replace_the_catalogue(bool mixWithRequested)
    {
        using var fixture = new Fixture();
        await fixture.Broad();
        ModelDiscoveryCatalog before = fixture.Catalog;
        fixture.Provider.ForeignExplicitRepo = "fixture/second";
        fixture.Provider.IncludeRequestedWhenForeign = mixWithRequested;
        ModelDiscoveryRefreshResult result = await fixture.RequestExact("fixture/first");

        Assert.Equal("failed", result.Outcome);
        Assert.Equal("invalid_feed", result.ErrorCode);
        ModelDiscoveryCatalog retained = fixture.Catalog;
        Assert.Equal(before.LastSuccessUtc, retained.LastSuccessUtc);
        Assert.Equal(before.LastBroadSuccessUtc, retained.LastBroadSuccessUtc);
        Assert.False(retained.BroadRefreshFailed);
        Assert.Equal(before.Candidates.Select(c => (c.Key, c.LastSeenUtc, c.Disposition)),
            retained.Candidates.Select(c => (c.Key, c.LastSeenUtc, c.Disposition)));
        Assert.All(retained.Candidates, c => Assert.Contains("trending", c.DiscoveryCohorts));
    }

    [Fact]
    public async Task Explicit_refresh_accepts_repository_case_normalization_without_renewing_trending()
    {
        using var fixture = new Fixture();
        await fixture.Broad();
        fixture.Provider.ForeignExplicitRepo = "fixture/first";
        await fixture.Exact("FIXTURE/FIRST");

        var exact = Assert.Single(fixture.Catalog.Candidates, c => c.RepoId == "fixture/first");
        Assert.Empty(exact.DiscoveryCohorts);
        Assert.NotNull(fixture.Capture(["fixture/second"]));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-trending-proof-" + Guid.NewGuid().ToString("N"));
        private readonly ModelDiscoveryCatalogStore _store;
        private readonly ModelDiscoveryService _service;
        private DateTime _now = Start;
        internal ProviderFixture Provider { get; } = new();

        internal Fixture()
        {
            _store = new ModelDiscoveryCatalogStore(_root);
            _service = new ModelDiscoveryService(Provider, _store, () => _now) { GroupNoticeRoot = _root };
        }

        internal ModelDiscoveryCatalog Catalog => _store.Load();

        internal void SeedLegacy()
        {
            var rows = new List<ModelDiscoveryCandidate> { Row("fixture/first"), Row("fixture/second") };
            foreach (ModelDiscoveryCandidate row in rows) row.FirstSeenUtc = row.LastSeenUtc = _now;
            _store.Save(new ModelDiscoveryCatalog { LastSuccessUtc = _now, Candidates = rows });
            _now += TimeSpan.FromMinutes(6);
        }

        internal async Task<ModelDiscoveryRefreshResult> Broad()
        {
            ModelDiscoveryRefreshResult result = await _service.RefreshAsync(CancellationToken.None);
            _now += TimeSpan.FromMinutes(6);
            return result;
        }

        internal async Task Exact(string repo)
        {
            Assert.Equal("refreshed", (await RequestExact(repo)).Outcome);
        }

        internal async Task<ModelDiscoveryRefreshResult> RequestExact(string repo)
        {
            var request = new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = [repo] };
            ModelDiscoveryRefreshResult result = await _service.RefreshExplicitAsync(request, CancellationToken.None);
            _now += TimeSpan.FromMinutes(6);
            return result;
        }

        internal CandidateTrendingShortlist? Capture(string[]? repositories = null, DateTime? now = null)
        {
            var rows = (repositories ?? ["fixture/first", "fixture/second"]).Select(Row);
            return CandidateTrendingShortlist.Capture(Catalog,
                rows.Select(row => new CandidateUtilityComparisonRequest(row.Key, row.RepoFilePath)).ToArray(), now ?? _now);
        }

        public void Dispose()
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private static ModelDiscoveryCandidate Row(string repo)
    {
        string revision = new('a', 40);
        string file = repo.Split('/')[^1] + ".gguf";
        return new ModelDiscoveryCandidate
        {
            Key = ModelDiscoveryIdentity.Key(repo, revision, file),
            RepoId = repo, Revision = revision, RepoFilePath = file,
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repo, revision, file),
            DeclaredLicense = "MIT", DeclaredSha256 = new string('b', 64), DeclaredSizeBytes = 1024,
            DiscoveryCohorts = ["trending"], TrendingFeedPosition = 1, TrendingFeedRevision = revision, PublicUngatedVerified = true,
        };
    }

    private sealed class ProviderFixture : IModelDiscoveryProvider, IExplicitModelDiscoveryProvider
    {
        internal bool BroadFails { get; set; }
        internal string? ForeignExplicitRepo { get; set; }
        internal bool IncludeRequestedWhenForeign { get; set; }

        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverAsync(CancellationToken cancellationToken) =>
            BroadFails
                ? Task.FromException<IReadOnlyList<ModelDiscoveryCandidate>>(new ModelDiscoveryFetchException("timeout"))
                : Task.FromResult<IReadOnlyList<ModelDiscoveryCandidate>>([Row("fixture/first"), Row("fixture/second")]);

        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverExplicitAsync(
            IReadOnlyList<string> repositoryIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelDiscoveryCandidate>>(ForeignExplicitRepo is not { } foreign
                ? repositoryIds.Select(Row).ToArray()
                : IncludeRequestedWhenForeign
                    ? [.. repositoryIds.Select(Row), Row(foreign)]
                    : [Row(foreign)]);
    }
}
