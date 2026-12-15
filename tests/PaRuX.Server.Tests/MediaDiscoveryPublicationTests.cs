using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryPublicationTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("rollback")]
    [InlineData("jump")]
    [InlineData("unspecified")]
    public async Task Feed_cannot_replace_the_last_catalogue_or_schedule_after_a_clock_change(string change)
    {
        using var rig = new Rig();
        byte[] previous = File.ReadAllBytes(rig.Store.FilePath);
        rig.Provider.OnSearch = () => rig.Utc = ChangeClock(change);

        var result = await rig.Service.RefreshAsync(force: true, default);

        Assert.Equal("failed_cached", result.Outcome);
        Assert.Equal("clock_unverified", result.ErrorCode);
        Assert.True(rig.Provider.Calls > 0);
        Assert.Equal(previous, File.ReadAllBytes(rig.Store.FilePath));
        Assert.Equal(Now.AddHours(5), result.NextRefreshUtc);
    }

    [Theory]
    [InlineData("unspecified")]
    [InlineData("out-of-range")]
    public async Task Unusable_initial_clock_declines_both_feed_and_keyword_search_without_requests(string invalid)
    {
        using var rig = new Rig { Utc = ChangeClock(invalid) };
        byte[] previous = File.ReadAllBytes(rig.Store.FilePath);

        var feed = await rig.Service.RefreshAsync(force: true, default);
        var live = await rig.Service.SearchLiveDetailedAsync("fixture", default);

        Assert.Equal("clock_unverified", feed.ErrorCode);
        Assert.Equal("search_incomplete", live.Status);
        Assert.Empty(live.Candidates);
        Assert.Equal(0, rig.Provider.Calls);
        Assert.Equal(previous, File.ReadAllBytes(rig.Store.FilePath));
    }

    [Fact]
    public async Task Feed_cancellation_at_the_last_response_does_not_change_download_proof_or_schedule()
    {
        using var rig = new Rig();
        using var cancellation = new CancellationTokenSource();
        byte[] previous = File.ReadAllBytes(rig.Store.FilePath);
        rig.Provider.OnSearch = () =>
        {
            if (rig.Provider.Calls == MediaDiscoveryService.Queries.Length) cancellation.Cancel();
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => rig.Service.RefreshAsync(force: true, cancellation.Token));
        Assert.Equal(MediaDiscoveryService.Queries.Length, rig.Provider.Calls);
        Assert.Equal(previous, File.ReadAllBytes(rig.Store.FilePath));
    }

    [Theory]
    [InlineData("rollback")]
    [InlineData("jump")]
    [InlineData("unspecified")]
    public async Task Clock_change_during_verified_keyword_inspection_cannot_stamp_history_or_query_cache(string change)
    {
        using var rig = new Rig();
        byte[] previous = File.ReadAllBytes(rig.Store.FilePath);
        rig.Provider.OfferImage = true;
        rig.Provider.OnHeader = () => rig.Utc = ChangeClock(change);

        var rejected = await rig.Service.SearchLiveDetailedAsync("fixture", default);
        Assert.Equal("search_incomplete", rejected.Status);
        Assert.Contains("PC clock", rejected.Message);
        Assert.Empty(rejected.Candidates);
        Assert.Equal(previous, File.ReadAllBytes(rig.Store.FilePath));

        int firstReads = rig.Provider.Calls;
        rig.Utc = Now;
        rig.Provider.OnHeader = null;
        var retried = await rig.Service.SearchLiveDetailedAsync("fixture", default);
        Assert.Equal("ok", retried.Status);
        var image = Assert.Single(retried.Candidates);
        Assert.Equal("standard", image.Lane);
        Assert.Equal("image.generate", image.Capability);
        Assert.Equal(Now, image.LastSeenUtc);
        Assert.True(rig.Provider.Calls > firstReads);
        Assert.Contains(rig.Store.Load().Candidates, row => row.Key == image.Key);
    }

    [Fact]
    public async Task Completed_keyword_cache_is_reused_per_permission_period_but_not_across_off_on()
    {
        using var rig = new Rig();
        Assert.Equal("empty", (await rig.Service.SearchLiveDetailedAsync("fixture", default)).Status);
        int firstReads = rig.Provider.Calls;
        Assert.Equal("empty", (await rig.Service.SearchLiveDetailedAsync("fixture", default)).Status);
        Assert.Equal(firstReads, rig.Provider.Calls);

        rig.Internet.SetEnabled(false);
        Assert.Equal("internet_disabled", (await rig.Service.SearchLiveDetailedAsync("fixture", default)).Status);
        Assert.Equal(firstReads, rig.Provider.Calls);
        rig.Internet.SetEnabled(true);
        rig.Provider.OfferImage = true;
        var refreshed = await rig.Service.SearchLiveDetailedAsync("fixture", default);
        Assert.Equal("ok", refreshed.Status);
        Assert.Single(refreshed.Candidates);
        Assert.True(rig.Provider.Calls > firstReads);
    }

    private static DateTime ChangeClock(string change) => change switch
    {
        "rollback" => Now.AddTicks(-1),
        "jump" => Now.AddHours(1),
        "unspecified" => DateTime.SpecifyKind(Now, DateTimeKind.Unspecified),
        "out-of-range" => DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
        _ => throw new ArgumentOutOfRangeException(nameof(change))
    };

    private sealed class Rig : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-media-publication-fixture-");
        private readonly IDisposable _network = ModelNetworkPolicy.OverrideForTests(false);
        internal DateTime Utc { get; set; } = Now;
        internal MediaDiscoveryStore Store { get; }
        internal FakeProvider Provider { get; } = new();
        internal MediaDiscoveryService Service { get; }
        internal InternetSettingsService Internet { get; }

        internal Rig()
        {
            Store = new MediaDiscoveryStore(_root.FullName);
            Store.Save(new MediaDiscoveryCatalog
            {
                AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion,
                LastAttemptUtc = Now.AddHours(-1), LastSuccessUtc = Now.AddHours(-1),
                NextRefreshUtc = Now.AddHours(5)
            });
            Internet = new InternetSettingsService(_root.CreateSubdirectory("consent").FullName);
            Internet.SetEnabled(true);
            Service = new MediaDiscoveryService(Provider, Store, MediaCompanionRegistry.Shipped,
                utcNow: () => Utc, pause: (_, _) => Task.CompletedTask, internetSettings: Internet);
        }

        public void Dispose()
        {
            _network.Dispose();
            _root.Delete(recursive: true);
        }
    }

    private sealed class FakeProvider : IMediaDiscoveryProvider
    {
        internal Action? OnSearch { get; set; }
        internal Action? OnHeader { get; set; }
        internal int Calls { get; private set; }
        internal bool OfferImage { get; set; }
        private const long Size = 600L * 1024 * 1024;
        private static readonly string[] Names =
            ["noise_refiner.0.w", "context_refiner.0.w", "cap_embedder.0.w", "x_embedder.w", "layers.0.w"];

        public Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? knownETag, CancellationToken ct)
        {
            Calls++;
            OnSearch?.Invoke();
            return Task.FromResult(new MediaSearchPage(false, null, OfferImage && query.Search is not null
                ? [new MediaRepoSummary { Id = "fixture/z-image", Sha = new string('a', 40), License = "mit", PipelineTag = "text-to-image" }]
                : []));
        }

        public Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<MediaRepoFile>>([new("fixture-z-image.safetensors", Size, new string('b', 64))]);

        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct) =>
            Task.FromResult<string?>("Synthetic test fixture.");

        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path, long fileBytes, CancellationToken ct)
        {
            OnHeader?.Invoke();
            return Task.FromResult(new SafetensorsHeader(1024, Size,
                Names.Select((name, i) => new SafetensorsTensor(name, "BF16", [4, 8], i * 64L, (i + 1) * 64L)).ToArray(),
                new Dictionary<string, string>()));
        }
    }
}
