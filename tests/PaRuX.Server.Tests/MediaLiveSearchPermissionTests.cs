using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaLiveSearchPermissionTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 10, 27, 9, 0, 0, DateTimeKind.Utc);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "parux-media-epoch-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Cached_live_search_cannot_borrow_a_new_internet_period(bool reenable)
    {
        var fake = new Provider();
        var store = new MediaDiscoveryStore(_dir);
        var internet = new InternetSettingsService(Path.Combine(_dir, "internet"));
        internet.SetEnabled(true);
        bool revokeInClock = false;
        DateTime Clock()
        {
            if (revokeInClock)
            {
                internet.SetEnabled(false);
                if (reenable) internet.SetEnabled(true);
            }
            return Now;
        }

        var svc = new MediaDiscoveryService(fake, store, MediaCompanionRegistry.Shipped,
            utcNow: Clock, internetSettings: internet);
        Assert.Equal("empty", (await svc.SearchLiveDetailedAsync("zimage", default)).Status);
        int searchCount = fake.SearchCalls;

        revokeInClock = true;
        var revoked = await svc.SearchLiveDetailedAsync("zimage", default);
        Assert.Equal("cancelled_internet_off", revoked.Status);
        Assert.Empty(revoked.Candidates);
        Assert.Equal(searchCount, fake.SearchCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Late_provider_completion_after_off_on_cannot_persist_or_suppress_retry(bool providerError)
    {
        var fake = new Provider();
        var store = new MediaDiscoveryStore(_dir);
        var internet = new InternetSettingsService(Path.Combine(_dir, "internet"));
        internet.SetEnabled(true);
        var svc = new MediaDiscoveryService(fake, store, MediaCompanionRegistry.Shipped,
            utcNow: () => Now, internetSettings: internet);
        fake.BeforeSearch = _ =>
        {
            internet.SetEnabled(false);
            internet.SetEnabled(true);
            if (providerError) throw new MediaDiscoveryFetchException("server_error");
            return Task.CompletedTask;
        };

        Assert.Equal("cancelled_internet_off", (await svc.SearchLiveDetailedAsync("zimage", default)).Status);
        Assert.Empty(store.Load().Candidates);
        int searchCount = fake.SearchCalls;
        fake.BeforeSearch = null;
        Assert.Equal("empty", (await svc.SearchLiveDetailedAsync("zimage", default)).Status);
        Assert.True(fake.SearchCalls > searchCount);
    }

    [Fact]
    public async Task Valid_period_reuses_cached_search_but_a_cancelled_caller_gets_no_answer()
    {
        var fake = new Provider();
        var internet = new InternetSettingsService(Path.Combine(_dir, "internet"));
        internet.SetEnabled(true);
        var svc = new MediaDiscoveryService(fake, new MediaDiscoveryStore(_dir),
            MediaCompanionRegistry.Shipped, utcNow: () => Now, internetSettings: internet);

        Assert.Equal("empty", (await svc.SearchLiveDetailedAsync("zimage", default)).Status);
        int searchCount = fake.SearchCalls;
        Assert.Equal("empty", (await svc.SearchLiveDetailedAsync("zimage", default)).Status);
        Assert.Equal(searchCount, fake.SearchCalls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => svc.SearchLiveDetailedAsync("zimage", new CancellationToken(canceled: true)));
        Assert.Equal(searchCount, fake.SearchCalls);

        internet.SetEnabled(false);
        Assert.Equal("internet_disabled", (await svc.SearchLiveDetailedAsync("zimage", default)).Status);
        Assert.Equal(searchCount, fake.SearchCalls);
    }

    private sealed class Provider : IMediaDiscoveryProvider
    {
        internal Func<CancellationToken, Task>? BeforeSearch;
        internal int SearchCalls;

        public async Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? knownETag, CancellationToken ct)
        {
            SearchCalls++;
            if (BeforeSearch is { } beforeSearch) await beforeSearch(ct);
            return new(false, null, []);
        }

        public Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct) =>
            throw new InvalidOperationException("No repository should be inspected.");
        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct) =>
            throw new InvalidOperationException("No model card should be requested.");
        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path,
            long fileBytes, CancellationToken ct) => throw new InvalidOperationException("No header should be read.");
    }
}
