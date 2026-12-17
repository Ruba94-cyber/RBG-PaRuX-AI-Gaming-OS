using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryRefreshClockTests
{
    private static readonly DateTime Now = new(2026, 8, 3, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true, 60, 360)]
    [InlineData(false, 60, 360)]
    [InlineData(false, -15, 720)]
    [InlineData(false, -15, null)]
    public async Task Future_attempts_and_incoherent_schedule_do_not_suppress_refresh(
        bool force, int attemptOffsetMinutes, int? scheduleOffsetMinutes)
    {
        using var rig = new Rig(attemptOffsetMinutes, scheduleOffsetMinutes, null);
        var refresh = await rig.Service.RefreshAsync(force, default);
        Assert.Equal("ok", refresh.Outcome);
        Assert.True(rig.Provider.Calls > 0);
        Assert.Equal(Now, rig.Store.Load().LastAttemptUtc);
        Assert.Equal(Now + MediaDiscoveryService.SuccessCooldown, rig.Store.Load().NextRefreshUtc);
    }

    [Theory]
    [InlineData(false, -15, 360, null)]
    [InlineData(false, -5, 15, "offline")]
    [InlineData(true, 0, 360, null)]
    public async Task Coherent_intervals_still_prevent_requery(bool force, int offset, int cooldown, string? error)
    {
        using var rig = new Rig(offset, cooldown, error);
        var refresh = await rig.Service.RefreshAsync(force, default);
        Assert.Equal("cooldown", refresh.Outcome);
        Assert.Equal(0, rig.Provider.Calls);
        Assert.Equal(Now.AddMinutes(offset), rig.Store.Load().LastAttemptUtc);
    }

    [Theory]
    [InlineData(60, true, 1)]
    [InlineData(-60, true, 0)]
    [InlineData(-60, false, 1)]
    public async Task Only_a_currently_matching_past_inspection_can_be_reused(int offset, bool hasPipeline, int inspections)
    {
        using var rig = new Rig(-60, null, null);
        rig.Provider.OfferRepo = true;
        var catalogue = rig.Store.Load();
        catalogue.Inspected.Add(new MediaInspectedRepo
        {
            RepoId = "fixture/image",
            Revision = EmptyProvider.Revision,
            PipelineTag = hasPipeline ? "text-to-image" : null,
            PublisherDeclaredPipeline = hasPipeline,
            InspectedUtc = Now.AddMinutes(offset),
            Outcome = "rejected:no_safetensors_file"
        });
        rig.Store.Save(catalogue);

        var refresh = await rig.Service.RefreshAsync(true, default);

        Assert.Equal("ok", refresh.Outcome);
        Assert.Equal(inspections, rig.Provider.ListCalls);
        Assert.Equal(inspections, refresh.RepositoriesInspected);
        Assert.Equal(inspections == 0 ? Now.AddMinutes(offset) : Now,
            Assert.Single(rig.Store.Load().Inspected).InspectedUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Multi_page_search_never_renews_a_legacy_aggregate_from_a_page_validator(bool unsolicited304)
    {
        using var rig = new Rig(-60, null, null);
        rig.Provider.EmitMultiPageMetadata = true;
        rig.Provider.Unsolicited304 = unsolicited304;
        var query = new MediaSearchQuery("text-to-image", "downloads", ["safetensors"], 2);
        string cacheKey = query.CacheKey + "|access-proof-v" + MediaDiscoveryCatalog.CurrentAccessProofVersion;
        var catalogue = rig.Store.Load();
        catalogue.SearchCache.Add(new MediaSearchCacheEntry
        {
            Key = cacheKey, ETag = "legacy", FetchedUtc = Now.AddHours(-2),
            Repos = [new MediaRepoSummary { Id = "fixture/stale-second-page", Sha = EmptyProvider.Revision }]
        });
        rig.Store.Save(catalogue);

        var refresh = await rig.Service.RefreshAsync(true, default);

        Assert.All(rig.Provider.MultiPageValidators, Assert.Null);
        Assert.NotEmpty(rig.Provider.MultiPageValidators);
        var saved = rig.Store.Load();
        var cache = Assert.Single(saved.SearchCache, row => row.Key == cacheKey);
        if (unsolicited304)
        {
            Assert.Equal("unverified_search_not_modified", refresh.ErrorCode);
            Assert.Equal(Now.AddHours(-1), saved.LastSuccessUtc);
            Assert.Equal(Now.AddHours(-2), cache.FetchedUtc);
        }
        else
        {
            Assert.Equal("ok", refresh.Outcome);
            Assert.Null(cache.ETag);
            Assert.Empty(cache.Repos);
            Assert.Equal(Now, cache.FetchedUtc);
        }
    }

    [Theory]
    [InlineData(-60, true, true, true)]
    [InlineData(0, true, true, true)]
    [InlineData(60, true, true, false)]
    [InlineData(-60, false, true, false)]
    [InlineData(60, true, false, false)]
    public async Task Single_page_revalidation_requires_a_dated_nonfuture_cache(
        int offset, bool utc, bool notModified, bool expectedReuse)
    {
        using var rig = new Rig(-60, null, null);
        const string validator = "\"stored-page\"";
        var query = new MediaSearchQuery("text-to-image", "trendingScore", ["safetensors"], 1);
        string cacheKey = query.CacheKey + "|access-proof-v" + MediaDiscoveryCatalog.CurrentAccessProofVersion;
        var catalogue = rig.Store.Load();
        DateTime savedObservation = DateTime.SpecifyKind(Now.AddMinutes(offset), utc ? DateTimeKind.Utc : DateTimeKind.Unspecified);
        catalogue.SearchCache.Add(new MediaSearchCacheEntry
        {
            Key = cacheKey, ETag = validator, FetchedUtc = savedObservation,
            Repos = [new MediaRepoSummary { Id = "fixture/old-page", Sha = EmptyProvider.Revision }]
        });
        rig.Store.Save(catalogue);
        rig.Provider.SinglePageResponse = new MediaSearchPage(notModified, validator, []);

        var refresh = await rig.Service.RefreshAsync(true, default);

        Assert.Equal(expectedReuse ? validator : null, Assert.Single(rig.Provider.SinglePageValidators));
        var saved = rig.Store.Load();
        var cache = Assert.Single(saved.SearchCache, row => row.Key == cacheKey);
        if (notModified && !expectedReuse)
        {
            Assert.Equal("unverified_search_not_modified", refresh.ErrorCode);
            Assert.Equal(Now.AddHours(-1), saved.LastSuccessUtc);
            Assert.Equal(savedObservation, cache.FetchedUtc);
            Assert.Equal(savedObservation.Kind, cache.FetchedUtc.Kind);
            Assert.Equal("fixture/old-page", Assert.Single(cache.Repos).Id);
        }
        else
        {
            Assert.Equal("ok", refresh.Outcome);
            Assert.Equal(Now, cache.FetchedUtc);
            if (expectedReuse) Assert.Equal("fixture/old-page", Assert.Single(cache.Repos).Id);
            else Assert.Empty(cache.Repos);
        }
    }

    private sealed class Rig : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "media-clock-" + Guid.NewGuid().ToString("N"));
        private readonly IDisposable _network = ModelNetworkPolicy.OverrideForTests(false);
        public MediaDiscoveryStore Store { get; }
        public EmptyProvider Provider { get; } = new();
        public MediaDiscoveryService Service { get; }

        public Rig(int attemptOffsetMinutes, int? scheduleOffsetMinutes, string? error)
        {
            Store = new MediaDiscoveryStore(_root);
            DateTime attempted = Now.AddMinutes(attemptOffsetMinutes);
            Store.Save(new MediaDiscoveryCatalog
            {
                AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion,
                LastAttemptUtc = attempted,
                LastSuccessUtc = error is null ? attempted : attempted.AddHours(-1),
                NextRefreshUtc = scheduleOffsetMinutes is int offset ? attempted.AddMinutes(offset) : null,
                LastErrorCode = error
            });
            Service = new MediaDiscoveryService(Provider, Store, MediaCompanionRegistry.Shipped,
                utcNow: () => Now, pause: (_, _) => Task.CompletedTask);
        }
        public void Dispose()
        {
            _network.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class EmptyProvider : IMediaDiscoveryProvider
    {
        public static readonly string Revision = new('a', 40);
        public bool OfferRepo { get; set; }
        public bool EmitMultiPageMetadata { get; set; }
        public bool Unsolicited304 { get; set; }
        public List<string?> MultiPageValidators { get; } = new();
        public List<string?> SinglePageValidators { get; } = new();
        public MediaSearchPage? SinglePageResponse { get; set; }
        public int Calls { get; private set; }
        public int ListCalls { get; private set; }
        public Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? knownETag, CancellationToken ct)
        {
            Calls++;
            if (SinglePageResponse is { } singlePage && query is
                { PipelineTag: "text-to-image", Sort: "trendingScore", MaxPages: 1 })
            {
                SinglePageValidators.Add(knownETag);
                return Task.FromResult(singlePage);
            }
            if (EmitMultiPageMetadata && query.MaxPages > 1)
            {
                MultiPageValidators.Add(knownETag);
                return Task.FromResult(new MediaSearchPage(Unsolicited304, "first-page-only", []));
            }
            return Task.FromResult(new MediaSearchPage(false, null,
                OfferRepo && query.PipelineTag == "text-to-image"
                    ? [new MediaRepoSummary
                    {
                        Id = "fixture/image", Sha = Revision, License = "mit", Gated = "false", PipelineTag = "text-to-image"
                    }]
                    : []));
        }
        public Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct)
        {
            ListCalls++;
            return Task.FromResult<IReadOnlyList<MediaRepoFile>>([]);
        }
        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct)
            => throw new InvalidOperationException();
        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path, long fileBytes, CancellationToken ct)
            => throw new InvalidOperationException();
    }
}
