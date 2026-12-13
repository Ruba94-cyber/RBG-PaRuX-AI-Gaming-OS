using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoveryLiveGamingTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Gaming_transition_blocks_live_result_and_does_not_cache_the_attempt(bool duringLookup, bool resumedImmediately)
    {
        string root = Path.Combine(Path.GetTempPath(), "media-live-gaming-" + Guid.NewGuid().ToString("N"));
        using var network = ModelNetworkPolicy.OverrideForTests(false);
        var internet = new InternetSettingsService(Path.Combine(root, "internet"));
        internet.SetEnabled(true);
        var provider = new Provider();
        int gaming = 0;
        Action activate = () => Interlocked.Exchange(ref gaming, 1);
        provider.AfterSearch = duringLookup ? activate : null;
        provider.AfterList = duringLookup ? null : activate;
        var store = new MediaDiscoveryStore(root);
        var svc = new MediaDiscoveryService(provider, store, MediaCompanionRegistry.Shipped,
            isGamingActive: () => (resumedImmediately ? Interlocked.Exchange(ref gaming, 0) : Volatile.Read(ref gaming)) != 0, internetSettings: internet);
        try
        {
            var result = await svc.SearchLiveDetailedAsync("z image", default);
            Assert.Equal("skipped_gaming", result.Status);
            Assert.Empty(result.Candidates);
            Assert.Empty(store.Load().Candidates);
            Assert.Equal(duringLookup ? 0 : 1, provider.Lists);
            Assert.Equal(0, provider.Headers);
            if (duringLookup) Assert.Equal(1, provider.Searches);

            Interlocked.Exchange(ref gaming, 0);
            provider.AfterSearch = null;
            provider.AfterList = null;
            int searches = provider.Searches;
            Assert.Equal("empty", (await svc.SearchLiveDetailedAsync("z image", default)).Status);
            Assert.True(provider.Searches > searches); // a blocked result cannot become a negative cache hit
            searches = provider.Searches;
            Assert.Equal("empty", (await svc.SearchLiveDetailedAsync("z image", default)).Status);
            Assert.Equal(searches, provider.Searches);  // ordinary complete answers still cache
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("incomplete_tree")]
    [InlineData("conflicting_tree_file")]
    [InlineData("http_404")]
    public async Task Unreadable_live_repository_does_not_cache_a_false_empty_result(string code)
    {
        string root = Path.Combine(Path.GetTempPath(), "media-live-tree-" + Guid.NewGuid().ToString("N"));
        using var network = ModelNetworkPolicy.OverrideForTests(false);
        var internet = new InternetSettingsService(Path.Combine(root, "internet"));
        internet.SetEnabled(true);
        var provider = new Provider { ListingError = code };
        var store = new MediaDiscoveryStore(root);
        var svc = new MediaDiscoveryService(provider, store, MediaCompanionRegistry.Shipped, internetSettings: internet);
        try
        {
            var failure = await svc.SearchLiveDetailedAsync("z image", default);
            Assert.Equal("search_incomplete", failure.Status);
            Assert.Contains("could not be read", failure.Message);
            Assert.Empty(failure.Candidates);
            Assert.Empty(store.Load().Candidates);
            Assert.Equal(1, provider.Lists);

            provider.ListingError = null;
            Assert.Equal("empty", (await svc.SearchLiveDetailedAsync("z image", default)).Status);
            Assert.Equal(2, provider.Lists);
            Assert.Equal("empty", (await svc.SearchLiveDetailedAsync("z image", default)).Status);
            Assert.Equal(2, provider.Lists);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(MediaDiscoveryService.MaxLiveInspections, false)]
    [InlineData(MediaDiscoveryService.MaxLiveInspections + 1, true)]
    [InlineData(MediaDiscoveryService.MaxLiveInspections + 4, true)]
    public async Task Negative_live_search_is_complete_only_when_all_eligible_repositories_were_checked(
        int eligible, bool incomplete)
    {
        string root = Path.Combine(Path.GetTempPath(), "media-live-scope-" + Guid.NewGuid().ToString("N"));
        using var network = ModelNetworkPolicy.OverrideForTests(false);
        var internet = new InternetSettingsService(Path.Combine(root, "internet"));
        internet.SetEnabled(true);
        var provider = new Provider { RepositoryCount = eligible };
        var store = new MediaDiscoveryStore(root);
        var svc = new MediaDiscoveryService(provider, store, MediaCompanionRegistry.Shipped, internetSettings: internet);
        try
        {
            var result = await svc.SearchLiveDetailedAsync("z image", default);
            string expected = incomplete ? "search_incomplete" : "empty";
            Assert.Equal(expected, result.Status);
            Assert.Empty(result.Candidates);
            Assert.Equal(MediaDiscoveryService.MaxLiveInspections, provider.Lists);
            if (incomplete)
            {
                Assert.Contains(eligible + " matched", result.Message);
                Assert.Contains("refine the query", result.Message);
            }

            var repeated = await svc.SearchLiveDetailedAsync("z image", default);
            Assert.Equal(expected, repeated.Status);
            Assert.Equal(MediaDiscoveryService.MaxLiveInspections * (incomplete ? 2 : 1), provider.Lists);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class Provider : IMediaDiscoveryProvider
    {
        public string? ListingError { get; set; }
        public int RepositoryCount { get; set; } = 1;
        public Action? AfterSearch { get; set; }
        public Action? AfterList { get; set; }
        public int Searches { get; private set; }
        private int _lists;
        public int Lists => Volatile.Read(ref _lists);
        public int Headers { get; private set; }

        public Task<MediaSearchPage> SearchAsync(MediaSearchQuery query, string? etag, CancellationToken ct)
        {
            Searches++;
            AfterSearch?.Invoke();
            return Task.FromResult(new MediaSearchPage(false, null,
                Enumerable.Range(1, RepositoryCount).Select(index => new MediaRepoSummary
                {
                    Id = "fixture/z-image-" + index,
                    Sha = new('a', 40),
                    License = "mit",
                    Gated = "false",
                    PipelineTag = "text-to-image"
                }).ToArray()));
        }

        public Task<IReadOnlyList<MediaRepoFile>> ListFilesAsync(string repoId, string revision, CancellationToken ct)
        {
            Interlocked.Increment(ref _lists);
            if (ListingError is { } code) throw new MediaDiscoveryFetchException(code);
            AfterList?.Invoke();
            return Task.FromResult<IReadOnlyList<MediaRepoFile>>(AfterList is null
                ? [] : [new("z-image-fp16.safetensors", 5L * 1024 * 1024 * 1024, new('b', 64))]);
        }

        public Task<string?> GetModelCardAsync(string repoId, string revision, CancellationToken ct) =>
            throw new InvalidOperationException("The empty fixture tree needs no card.");
        public Task<SafetensorsHeader> ReadSafetensorsHeaderAsync(string repoId, string revision, string path,
            long fileBytes, CancellationToken ct)
        {
            Headers++;
            throw new InvalidOperationException("A paused inspection must not request the header.");
        }
    }
}
