using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryMixedRepositoryBreadthTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 21, 2, 0, 0, DateTimeKind.Utc);
    private static readonly string Revision = new('b', 40);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fixture-parux-mixed-models-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(120)]
    [InlineData(121)]
    [InlineData(1024)]
    public async Task Mixed_format_repository_keeps_exact_publisher_pins_through_the_full_sibling_boundary(int siblingCount)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        object[] assets = Assets(siblingCount - 2);
        object[] ls = [.. assets, Pinned("weights/kit-Q4_K_M-00001-of-00002.gguf", 'c', 123),
            Pinned("weights/kit-Q4_K_M-00002-of-00002.gguf", 'd', 456)];
        const string repo = "org/mixed-publication";
        using var handler = new Handler(uri => uri.AbsolutePath == "/api/models"
            ? Feed(repo) : Details(repo, ls));
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        var store = new ModelDiscoveryCatalogStore(_root);
        var result = await new ModelDiscoveryService(provider, store, () => Now).RefreshAsync(default);

        Assert.Equal("refreshed", result.Outcome);
        Assert.Equal(5, handler.Seen.Count);
        Assert.Equal(4, handler.Seen.Count(uri => uri.AbsolutePath == "/api/models"));
        Assert.Single(handler.Seen.Where(uri => uri.AbsolutePath == "/api/models/" + repo));
        Assert.All(handler.Seen, uri => Assert.Equal("huggingface.co", uri.Host));
        var stored = store.Load();
        Assert.Equal(Now, ModelDiscoveryObservation.CurrentBroadObservation(stored, Now));
        Assert.Equal(Now, ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(stored, Now));
        Assert.Empty(stored.IncompleteBroadRepositoryCohorts!);
        var rows = stored.Candidates.OrderBy(row => row.RepoFilePath, StringComparer.Ordinal).ToArray();
        Assert.Equal(2, rows.Length);
        var set = Assert.Single(GgufSplitSetGrouper.Group(rows.Select(row =>
            new GgufSplitSetGrouper.Entry(row.RepoFilePath, row.DeclaredSizeBytes!.Value, row.DeclaredSha256))));
        Assert.True(set.Complete);
        Assert.Equal(579, set.TotalBytes);
        Assert.Equal(new long?[] { 123, 456 }, rows.Select(row => row.DeclaredSizeBytes));
        Assert.Equal(new[] { new string('c', 64), new string('d', 64) }, rows.Select(row => row.DeclaredSha256));
        Assert.All(rows, row =>
        {
            Assert.Equal(Revision, row.Revision);
            Assert.Equal("mit", row.DeclaredLicense);
            Assert.True(row.PublicUngatedVerified);
            Assert.Equal(1, row.TrendingFeedPosition);
            Assert.Equal("https://huggingface.co/" + repo + "/resolve/" + Revision + "/" + row.RepoFilePath, row.PinnedUrl);
        });

        handler.Seen.Clear();
        var exact = await provider.DiscoverExplicitAsync([repo], default);
        Assert.Equal(2, exact.Count);
        Assert.All(exact, row => Assert.Empty(row.DiscoveryCohorts));
        Assert.Equal("/api/models/" + repo, Assert.Single(handler.Seen).AbsolutePath);
    }

    [Theory]
    [InlineData("1025-total")]
    [InlineData("121-runnable")]
    [InlineData("late-case-duplicate")]
    public async Task A_rejected_inventory_never_publishes_any_prefix_or_shard_instead_of_the_exact_set(string scenario)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        const string repo = "org/rejected";
        object[] ls = scenario switch
        {
            "1025-total" => [Pinned("weights/kit-Q4_K_M-00001-of-00002.gguf", 'c', 123), .. Assets(1023),
                Pinned("weights/kit-Q4_K_M-00002-of-00002.gguf", 'd', 456)],
            "121-runnable" => [Pinned("weights/kit-Q4_K_M-00001-of-00002.gguf", 'c', 123), .. Assets(500),
                .. Enumerable.Range(1, 119).Select(i => Pinned($"weights/model-{i}.gguf", 'e', 84)),
                Pinned("weights/kit-Q4_K_M-00002-of-00002.gguf", 'd', 456)],
            "late-case-duplicate" => [Pinned("weights/kit-Q4_K_M-00001-of-00002.gguf", 'c', 123),
                Pinned("weights/kit-Q4_K_M-00002-of-00002.gguf", 'd', 456), .. Assets(1021),
                Pinned("weights/KIT-Q4_K_M-00001-OF-00002.GGUF", 'f', 92)],
            _ => throw new InvalidOperationException()
        };
        using var handler = new Handler(uri => uri.AbsolutePath switch
        {
            "/api/models" => Feed(repo, "org/healthy"),
            "/api/models/" + repo => Details(repo, ls),
            "/api/models/org/healthy" => Details("org/healthy", [Pinned("healthy.gguf", 'a', 100)]),
            _ => throw new InvalidOperationException()
        });
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        var store = new ModelDiscoveryCatalogStore(_root);
        var broad = await new ModelDiscoveryService(provider, store, () => Now).RefreshAsync(default);
        Assert.Equal("refreshed", broad.Outcome);
        Assert.Contains("trending", broad.IncompleteRepositoryCohorts!);
        var stored = store.Load();
        Assert.Equal("org/healthy", Assert.Single(stored.Candidates).RepoId);
        Assert.Null(ModelDiscoveryObservation.CurrentBroadObservation(stored, Now));
        Assert.Null(ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(stored, Now));
        await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() => provider.DiscoverExplicitAsync([repo], default));
    }

    [Fact]
    public async Task The_inherited_runnable_boundary_is_still_accepted_even_beside_other_formats()
    {
        const string repo = "org/mixed-publication";
        object[] ls = [.. Assets(904), .. Enumerable.Range(1, 120).Select(i => Pinned($"weights/model-{i}.gguf", 'c', 100))];
        using var handler = new Handler(_ => Details(repo, ls));
        using var http = new HttpClient(handler);
        var exact = await new HuggingFaceModelDiscoveryProvider(http).DiscoverExplicitAsync([repo], default);
        Assert.Equal(120, exact.Count);
        Assert.Equal(120, exact.Select(candidate => candidate.Key).Distinct().Count());
        Assert.Single(handler.Seen);
    }

    [Theory]
    [InlineData("digest-conflict")]
    [InlineData("size-conflict")]
    [InlineData("unknown-path-row")]
    public async Task A_contradictory_late_detail_keeps_independent_pins_but_cannot_renew_clean_trending(string defect)
    {
        using var policy = ModelNetworkPolicy.OverrideForTests(false);
        const string repo = "org/mixed-publication";
        DateTime current = Now;
        bool corrupt = false;
        object[] assets = Assets(100);
        using var handler = new Handler(uri =>
        {
            if (uri.AbsolutePath == "/api/models") return Feed(repo);
            object broken = !corrupt ? Pinned("weights/earlier.gguf", 'a', 123) : defect switch
            {
                "digest-conflict" => new { rfilename = "weights/earlier.gguf",
                    lfs = new { oid = new string('a',64), sha256 = new string('e',64), size = 123 } },
                "size-conflict" => new { rfilename = "weights/earlier.gguf", size = 124,
                    lfs = new { oid = new string('a',64), size = 123 } },
                _ => new { rfilename = "../earlier.gguf" }
            };
            return Details(repo, [.. assets, Pinned("weights/known-good.gguf", 'b', 200), broken]);
        });
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        var store = new ModelDiscoveryCatalogStore(_root);
        var service = new ModelDiscoveryService(provider, store, () => current);
        Assert.Equal("refreshed", (await service.RefreshAsync(default)).Outcome);
        Assert.Equal(Now, ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(store.Load(), Now));

        corrupt = true;
        current = Now.AddMinutes(6);
        var result = await service.RefreshAsync(default);
        Assert.Equal("catalogue_repository_checks_incomplete", result.ReasonCode);
        Assert.Contains("trending", result.IncompleteRepositoryCohorts!);
        var stored = store.Load();
        Assert.Equal(current, stored.LastBroadSuccessUtc);
        Assert.Null(ModelDiscoveryObservation.CurrentBroadObservation(stored, current));
        Assert.Equal(Now, ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(stored, current));
        Assert.Equal("weights/known-good.gguf", Assert.Single(stored.Candidates.Where(row => row.Disposition == "active")).RepoFilePath);
        var preserved = Assert.Single(stored.Candidates.Where(row => row.Disposition == "stale"));
        Assert.Equal("weights/earlier.gguf", preserved.RepoFilePath);
        Assert.Contains("trending", preserved.UnavailableCohortHistory!);
        Assert.Equal(Now, preserved.LastSeenUtc);
        await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() => provider.DiscoverExplicitAsync([repo], default));
    }

    // Recorded-shaped public metadata only. The handler never sees a CDN, weight or auxiliary URI.
    private static object[] Assets(int count) =>
        Enumerable.Range(1, count).Select(i => (object)new { rfilename = (i % 3) switch
        { 0 => $"assets/{i:D5}.txt", 1 => $"other-formats/{i:D5}.safetensors", _ => $"vision/mmproj-{i:D5}.gguf" } }).ToArray();
    private static object Pinned(string name, char hash, long size) =>
        new { rfilename = name, size, lfs = new { oid = new string(hash, 64), size } };
    private static string Feed(params string[] ids) => JsonSerializer.Serialize(ids.Select(id => new { id, sha = Revision }));
    private static string Details(string id, object[] siblings) => JsonSerializer.Serialize(new
    {
        id, sha = Revision, @private = false, gated = false, disabled = false, cardData = new { license = "mit" },
        pipeline_tag = "text-generation", siblings
    });

    private sealed class Handler(Func<Uri, string> reply) : HttpMessageHandler
    {
        internal readonly List<Uri> Seen = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, req.Method);
            var uri = Assert.IsType<Uri>(req.RequestUri);
            Assert.StartsWith("/api/models", uri.AbsolutePath);
            Seen.Add(uri);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = req,
                Content = new StringContent(reply(uri), Encoding.UTF8, "application/json")
            });
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
