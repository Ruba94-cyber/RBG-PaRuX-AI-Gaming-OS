using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryCohortTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "parux-discovery-cohort-tests", Guid.NewGuid().ToString("N"));
    private static readonly string Revision = new('a', 40);

    [Fact]
    public async Task Current_hub_lfs_sha256_shape_yields_the_exact_publisher_pin()
    {
        // Selected public fields recorded from the Hub metadata endpoint; no model weights.
        const string body = """
            {
              "id": "Qwen/Qwen3-8B-GGUF", "sha": "7c41481f57cb95916b40956ab2f0b139b296d974",
              "gated": false, "private": false, "cardData": { "license": "apache-2.0" },
              "lastModified": "2025-05-21T06:31:50.000Z", "downloads": 883249,
              "siblings": [{
                "rfilename": "Qwen3-8B-Q4_K_M.gguf", "size": 5027783488,
                "lfs": { "size": 5027783488, "sha256": "d98cdcbd03e17ce47681435b5150e34c1417f50b5c0019dd560e4882c5745785" }
              }]
            }
            """;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        ModelDiscoveryCandidate file = Assert.Single(await provider.DiscoverExplicitAsync(
            ["Qwen/Qwen3-8B-GGUF"], CancellationToken.None));
        Assert.Equal("d98cdcbd03e17ce47681435b5150e34c1417f50b5c0019dd560e4882c5745785", file.DeclaredSha256);
        Assert.Equal(5027783488L, file.DeclaredSizeBytes);
        Assert.Equal("apache-2.0", file.DeclaredLicense);
        Assert.Equal(883249L, file.PublisherDownloads);
        Assert.Equal(new DateTime(2025, 5, 21, 6, 31, 50, DateTimeKind.Utc), file.PublisherUpdatedUtc);
        Assert.EndsWith("/7c41481f57cb95916b40956ab2f0b139b296d974/Qwen3-8B-Q4_K_M.gguf", file.PinnedUrl);
        Assert.Single(handler.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Conflicting_hub_lfs_digest_or_size_is_not_published(bool conflictIsDigest)
    {
        string sha256 = new('a', 64);
        string oid = conflictIsDigest ? new string('b', 64) : sha256;
        int lfsSize = conflictIsDigest ? 1024 : 2048;
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                id = "org/model", sha = Revision,
                siblings = new[] { new { rfilename = "model.gguf", size = 1024, lfs = new { size = lfsSize, sha256, oid } } }
            }), Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        ModelDiscoveryFetchException problem = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(
            () => provider.DiscoverExplicitAsync(["org/model"], CancellationToken.None));
        Assert.Equal("invalid_repository_details", problem.Code);
    }

    [Theory]
    [InlineData("README.md", true)]
    [InlineData("mmproj-model.gguf", true)]
    [InlineData("second-model.gguf", false)]
    public async Task Exact_lookup_only_interprets_lfs_evidence_for_runnable_files(
        string siblingPath, bool shouldFindModel)
    {
        string digest = new('a', 64);
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                id = "org/model", sha = Revision, gated = false, @private = false,
                cardData = new { license = "apache-2.0" },
                siblings = new object[]
                {
                    new { rfilename = "model.gguf", size = 1024, lfs = new { size = 1024, sha256 = digest } },
                    new { rfilename = siblingPath, size = 10, lfs = new { size = 20 } }
                }
            }), Encoding.UTF8, "application/json")
        });
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        if (!shouldFindModel)
        {
            ModelDiscoveryFetchException problem = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(
                () => provider.DiscoverExplicitAsync(["org/model"], CancellationToken.None));
            Assert.Equal("invalid_repository_details", problem.Code);
            return;
        }

        ModelDiscoveryCandidate file = Assert.Single(await provider.DiscoverExplicitAsync(
            ["org/model"], CancellationToken.None));
        Assert.Equal("model.gguf", file.RepoFilePath);
        Assert.Equal(digest, file.DeclaredSha256);
        Assert.Equal(1024L, file.DeclaredSizeBytes);
        Assert.True(file.PublicUngatedVerified);
    }

    [Fact]
    public async Task Cohorts_are_labelled_deduplicated_and_details_fetched_once_per_repository()
    {
        var handler = new RecordingHandler(request => Reply(request, new()
        {
            ["downloads"] = new[] { "org/a", "org/b" },
            ["createdAt"] = new[] { "org/b", "org/c" },
            ["lastModified"] = new[] { "org/a", "org/c" },
            ["trendingScore"] = new[] { "org/d", "org/a" }
        }));
        var provider = new HuggingFaceModelDiscoveryProvider(new HttpClient(handler));

        IReadOnlyList<ModelDiscoveryCandidate> found = await provider.DiscoverAsync(CancellationToken.None);

        Assert.Equal(4, found.Count);
        Assert.Equal(4, found.Select(c => c.Key).Distinct().Count());
        Assert.Equal(new[] { "popular", "recently_updated", "trending" }, found.Single(c => c.RepoId == "org/a").DiscoveryCohorts);
        Assert.Equal(new[] { "popular", "new" }, found.Single(c => c.RepoId == "org/b").DiscoveryCohorts);
        Assert.Equal(new[] { "new", "recently_updated" }, found.Single(c => c.RepoId == "org/c").DiscoveryCohorts);
        Assert.Equal("trending", Assert.Single(found.Single(c => c.RepoId == "org/d").DiscoveryCohorts));
        Assert.All(found, c => Assert.Equal(Revision, c.Revision));
        Assert.Equal(4, handler.Requests.Count(uri => uri.Contains("sort=", StringComparison.Ordinal)));
        Assert.Equal(4, handler.Requests.Count(uri => uri.Contains("blobs=true", StringComparison.Ordinal)));
        Assert.Contains(handler.Requests, uri => uri.Contains("sort=createdAt", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, uri => uri.Contains("sort=lastModified", StringComparison.Ordinal));
        Assert.Contains(handler.Requests, uri => uri.Contains(
            "filter=gguf&sort=trendingScore&direction=-1&limit=16", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Trending_beyond_the_first_six_is_browsable_at_its_original_bounded_rank()
    {
        using var offline = ModelNetworkPolicy.OverrideForTests(false);
        var ids = Enumerable.Range(1, 17).Select(i => "org/rank-" + i).ToArray();
        // Return a row past the requested bound, proving local enforcement as well.
        var handler = new RecordingHandler(request => Reply(request, new() { ["trendingScore"] = ids }));
        using var http = new HttpClient(handler);
        DateTime now = new(2026, 12, 20, 0, 0, 0, DateTimeKind.Utc);
        var store = new ModelDiscoveryCatalogStore(_directory);
        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http), store, () => now);

        Assert.Equal("refreshed", (await service.RefreshAsync(CancellationToken.None)).Outcome);
        var saved = new ModelDiscoveryCatalogStore(_directory).Load();
        Assert.Equal(now, saved.LastBroadSuccessUtc);
        Assert.Equal(16, saved.Candidates.Count);
        Assert.Equal(7, saved.Candidates.Single(c => c.RepoId == "org/rank-7").TrendingFeedPosition);
        Assert.Equal(12, saved.Candidates.Single(c => c.RepoId == "org/rank-12").TrendingFeedPosition);
        Assert.Equal(16, saved.Candidates.Single(c => c.RepoId == "org/rank-16").TrendingFeedPosition);
        Assert.All(saved.Candidates, c =>
        {
            Assert.Equal("trending", Assert.Single(c.DiscoveryCohorts));
            Assert.Equal("Candidate", c.Lifecycle);
            Assert.Equal("unverified", c.IntegrityStatus);
        });
        Assert.DoesNotContain(handler.Requests, uri => uri.Contains("/rank-17?", StringComparison.Ordinal));
        Assert.Equal(16, handler.Requests.Count(uri => uri.Contains("blobs=true", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Original_trending_positions_survive_cache_reopen_and_never_come_from_explicit_lookups()
    {
        using var offline = ModelNetworkPolicy.OverrideForTests(false);
        var handler = new RecordingHandler(request => Reply(request, new()
        {
            ["downloads"] = ["org/popular", "org/other"],
            ["trendingScore"] = ["not a repository", "org/other", "ORG/OTHER", "org/popular"]
        }));
        using var http = new HttpClient(handler);
        DateTime now = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var store = new ModelDiscoveryCatalogStore(_directory);
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        ModelDiscoveryService Reopen() => new(provider, new ModelDiscoveryCatalogStore(_directory), () => now);

        Assert.Equal("refreshed", (await Reopen().RefreshAsync(CancellationToken.None)).Outcome);
        Assert.Equal(2, Reopen().GetCatalog().Candidates.Single(c => c.RepoId == "org/other").TrendingFeedPosition);
        Assert.Equal(4, store.Load().Candidates.Single(c => c.RepoId == "org/popular").TrendingFeedPosition);
        Assert.Equal(2, handler.Requests.Count(uri => uri.Contains("blobs=true", StringComparison.Ordinal)));

        now = now.AddHours(1);
        Assert.Equal("refreshed", (await Reopen().RefreshExplicitAsync(new() { RepositoryIds = ["org/other"] }, CancellationToken.None)).Outcome);
        var reopened = store.Load();
        var lookedUp = reopened.Candidates.Single(c => c.RepoId == "org/other");
        Assert.Empty(lookedUp.DiscoveryCohorts);
        Assert.Null(lookedUp.TrendingFeedPosition);
        Assert.Equal(4, reopened.Candidates.Single(c => c.RepoId == "org/popular").TrendingFeedPosition);
        Assert.Equal(now.AddHours(-1), reopened.LastBroadSuccessUtc);
        Assert.Equal(3, handler.Requests.Count(uri => uri.Contains("blobs=true", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(0, "trending")]
    [InlineData(ModelDiscoveryCandidate.MaximumTrendingFeedPosition + 1, "trending")]
    [InlineData(1, "popular")]
    public async Task A_bounded_feed_position_requires_its_matching_observed_cohort(int position, string label)
    {
        var handler = new RecordingHandler(request => Reply(request, new() { ["trendingScore"] = ["org/model"] }));
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        var candidate = Assert.Single(await provider.DiscoverAsync(CancellationToken.None));
        candidate.FirstSeenUtc = candidate.LastSeenUtc = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        candidate.TrendingFeedPosition = position;
        candidate.DiscoveryCohorts = [label];
        Assert.Throws<InvalidDataException>(() =>
            new ModelDiscoveryCatalogStore(_directory).Save(new() { Candidates = [candidate] }));
    }

    [Theory]
    [InlineData("createdAt")]
    [InlineData("trendingScore")]
    public async Task One_failing_cohort_does_not_remove_candidates_from_the_others(string sort)
    {
        var handler = new RecordingHandler(request =>
            request.RequestUri!.Query.Contains($"sort={sort}&", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.InternalServerError)
                : Reply(request, new()
                {
                    ["downloads"] = new[] { "org/a" },
                    ["lastModified"] = new[] { "org/b" }
                }));
        var provider = new HuggingFaceModelDiscoveryProvider(new HttpClient(handler));

        IReadOnlyList<ModelDiscoveryCandidate> found = await provider.DiscoverAsync(CancellationToken.None);

        Assert.Equal(new[] { "org/a", "org/b" }, found.Select(c => c.RepoId).OrderBy(id => id));
        Assert.Equal("popular", Assert.Single(found.Single(c => c.RepoId == "org/a").DiscoveryCohorts));
        Assert.Equal("recently_updated", Assert.Single(found.Single(c => c.RepoId == "org/b").DiscoveryCohorts));
    }

    [Fact]
    public async Task All_cohorts_failing_reports_the_first_error_and_keeps_the_last_good_catalog()
    {
        bool broken = false;
        var handler = new RecordingHandler(request => broken
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Reply(request, new() { ["downloads"] = new[] { "org/a" } }));
        DateTime now = new(2026, 9, 24, 10, 0, 0, DateTimeKind.Utc);
        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(new HttpClient(handler)),
            new ModelDiscoveryCatalogStore(_directory), () => now);
        Assert.Equal("refreshed", (await service.RefreshAsync(CancellationToken.None)).Outcome);
        Assert.Equal(new[] { "popular" }, Assert.Single(service.GetCatalog().Candidates).DiscoveryCohorts);

        broken = true;
        now = now.AddDays(1);
        ModelDiscoveryRefreshResult failed = await service.RefreshAsync(CancellationToken.None);

        Assert.NotEqual("refreshed", failed.Outcome);
        Assert.Equal("http_error", failed.ErrorCode);
        Assert.Equal("org/a", Assert.Single(service.GetCatalog().Candidates).RepoId);
        Assert.Equal(new[] { "popular" }, Assert.Single(new ModelDiscoveryCatalogStore(_directory).Load().Candidates).DiscoveryCohorts);
    }

    [Theory]
    [InlineData("createdAt", "new", 6)]
    [InlineData("trendingScore", "trending", 16)]
    public async Task Each_cohort_is_bounded_and_cohort_membership_never_changes_lifecycle_or_notice_inputs(
        string sort, string label, int limit)
    {
        string[] many = Enumerable.Range(0, 30).Select(i => $"org/m{i:00}").ToArray();
        var handler = new RecordingHandler(request => Reply(request, new() { [sort] = many }));
        var provider = new HuggingFaceModelDiscoveryProvider(new HttpClient(handler));

        IReadOnlyList<ModelDiscoveryCandidate> found = await provider.DiscoverAsync(CancellationToken.None);

        Assert.Equal(limit, found.Count);
        Assert.All(found, c =>
        {
            Assert.Equal(new[] { label }, c.DiscoveryCohorts);
            Assert.Equal("Candidate", c.Lifecycle);
            Assert.Equal("unverified", c.IntegrityStatus);
            Assert.False(c.NoticePending);
        });
        Assert.Equal(limit, handler.Requests.Count(uri => uri.Contains("blobs=true", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Built_in_overflow_persists_a_fair_whole_repository_batch_and_reports_the_limit()
    {
        using var offline = ModelNetworkPolicy.OverrideForTests(false);
        var feeds = new Dictionary<string, string[]>
        {
            ["downloads"] = Enumerable.Range(0, 8).Select(i => "org/popular-" + i).ToArray(),
            ["createdAt"] = Enumerable.Range(0, 6).Select(i => "org/new-" + i).ToArray(),
            ["lastModified"] = Enumerable.Range(0, 6).Select(i => "org/recent-" + i).ToArray(),
            ["trendingScore"] = ["org/trend-0", "org/popular-0", "org/trend-2", "org/trend-3", "org/trend-4", "org/small"]
        };
        var handler = new RecordingHandler(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/models") return Reply(request, feeds);
            string id = path["/api/models/".Length..];
            int count = id == "org/small" ? 2 : 120;
            string[] names = Enumerable.Range(0, count - 2).Select(i => $"model-{i:000}.gguf")
                .Concat(["model-Q4_K_M-00001-of-00002.gguf", "model-Q4_K_M-00002-of-00002.gguf"]).ToArray();
            string json = JsonSerializer.Serialize(new
            {
                id, sha = Revision, @private = false, gated = false, cardData = new { license = "apache-2.0" },
                siblings = names.Select(name => new { rfilename = name, size = 1000, lfs = new { sha256 = new string('b', 64) } })
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        });
        using var http = new HttpClient(handler);
        DateTime observed = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        var store = new ModelDiscoveryCatalogStore(_directory);
        var service = new ModelDiscoveryService(provider, store, () => observed);

        ModelDiscoveryRefreshResult result = await service.RefreshAsync(CancellationToken.None);
        Assert.Equal("refreshed", result.Outcome);
        Assert.Equal("catalogue_capacity_limited", result.ReasonCode);
        Assert.Equal(observed, result.ObservedUtc);
        List<ModelDiscoveryCandidate> saved = store.Load().Candidates;
        Assert.Equal(962, saved.Count);
        Assert.All(new[] { "org/popular-0", "org/new-0", "org/recent-0", "org/trend-0" },
            repo => Assert.Contains(saved, file => file.RepoId == repo));
        Assert.DoesNotContain(saved, file => file.RepoId == "org/popular-7");
        Assert.All(saved.GroupBy(file => file.RepoId), repo =>
        {
            Assert.Equal(repo.Key == "org/small" ? 2 : 120, repo.Count());
            Assert.Equal(2, repo.Count(file => file.RepoFilePath.Contains("-of-00002", StringComparison.Ordinal)));
        });
        Assert.All(saved.Where(file => file.RepoId == "org/popular-0"), file =>
        {
            Assert.Equal(new[] { "popular", "trending" }, file.DiscoveryCohorts);
            Assert.Equal(ModelDiscoveryIdentity.Key(file.RepoId, Revision, file.RepoFilePath), file.Key);
            Assert.Equal(new string('b', 64), file.DeclaredSha256);
        });

        var again = await provider.DiscoverAsync(CancellationToken.None);
        Assert.Equal(saved.Select(file => file.Key).Order(StringComparer.Ordinal),
            again.Select(file => file.Key).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Capacity_observation_survives_reopen_exact_lookup_and_failure_until_new_broad_success()
    {
        using var offline = ModelNetworkPolicy.OverrideForTests(false);
        DateTime observed = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        DateTime now = observed;
        var provider = new CapacityTimelineProvider();
        ModelDiscoveryService Reopen() => new(provider, new ModelDiscoveryCatalogStore(_directory), () => now);

        Assert.Equal("refreshed", (await Reopen().RefreshAsync(CancellationToken.None)).Outcome);
        Assert.Equal(observed, Reopen().GetCatalog().CapacityLimitedBroadRefreshUtc);
        Assert.Null(Reopen().GetCatalog().LastErrorCode);

        now += TimeSpan.FromMinutes(6);
        var exact = new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = ["org/model"] };
        Assert.Equal(now, (await Reopen().RefreshExplicitAsync(exact, CancellationToken.None)).ObservedUtc);
        Assert.Equal(observed, Reopen().GetCatalog().CapacityLimitedBroadRefreshUtc);
        Assert.Equal(now, Reopen().GetCatalog().LastSuccessUtc);

        now += TimeSpan.FromMinutes(6);
        provider.Fails = true;
        Assert.Equal("failed", (await Reopen().RefreshAsync(CancellationToken.None)).Outcome);
        Assert.Equal(observed, Reopen().GetCatalog().CapacityLimitedBroadRefreshUtc);
        Assert.Equal("network_unavailable", Reopen().GetCatalog().LastErrorCode);

        now += TimeSpan.FromMinutes(6);
        provider.Fails = false;
        provider.CapacityLimited = false;
        Assert.Equal(now, (await Reopen().RefreshAsync(CancellationToken.None)).ObservedUtc);
        Assert.Null(Reopen().GetCatalog().CapacityLimitedBroadRefreshUtc);
        Assert.Null(Reopen().GetCatalog().LastErrorCode);
    }

    [Theory]
    [InlineData("non-success")]
    [InlineData("invalid-json")]
    [InlineData("malformed-nonempty")]
    [InlineData("valid-empty")]
    public async Task Partial_success_distinguishes_unavailable_trending_from_valid_empty_trending(string response)
    {
        using var offline = ModelNetworkPolicy.OverrideForTests(false);
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.Query.Contains("sort=trendingScore&", StringComparison.Ordinal))
            {
                if (response == "non-success") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                string body = response switch
                {
                    "invalid-json" => "{",
                    "malformed-nonempty" => """[{"id":"invalid id"}]""",
                    _ => "[]"
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
            }
            return Reply(request, new() { ["downloads"] = ["org/a"] });
        });
        using var http = new HttpClient(handler);
        DateTime now = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http),
            new ModelDiscoveryCatalogStore(_directory), () => now);
        ModelDiscoveryRefreshResult result = await service.RefreshAsync(CancellationToken.None);
        Assert.Equal("refreshed", result.Outcome);
        Assert.Equal(now, result.ObservedUtc);
        Assert.Equal(response == "valid-empty" ? null : "catalogue_feeds_unavailable", result.ReasonCode);
        Assert.Equal(response == "valid-empty" ? null : new List<string> { "trending" }, result.UnavailableCohorts);
        ModelDiscoveryCatalog saved = service.GetCatalog();
        Assert.Null(saved.CapacityLimitedBroadRefreshUtc);
        Assert.Equal(new[] { "popular" }, Assert.Single(saved.Candidates).DiscoveryCohorts);
        Assert.Equal(5, handler.Requests.Count);
    }

    [Theory]
    [InlineData("null", true)]
    [InlineData("{}", true)]
    [InlineData("{\"ID\":\"org/other\"}", true)]
    [InlineData("{\"id\":\"org/other\",\"id\":\"org/conflict\"}", true)]
    [InlineData("{\"id\":\"org/\\ud800\"}", true)]
    [InlineData("{\"id\":\"org/covered\"}", false)]
    public async Task Unidentified_trending_position_does_not_certify_the_rest_of_the_feed(
        string firstRow, bool incomplete)
    {
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        var handler = new RecordingHandler(request =>
            request.RequestUri!.Query.Contains("sort=trendingScore&", StringComparison.Ordinal)
                ? new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new StringContent("[" + (incomplete ? firstRow : PinnedTrending("org/covered")) + "," + PinnedTrending("org/covered") + "]") }
                : Reply(request, new() { ["downloads"] = ["org/covered"] }));
        using var http = new HttpClient(handler);
        DateTime now = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var store = new ModelDiscoveryCatalogStore(_directory);
        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http), store, () => now)
            { GroupNoticeRoot = _directory };

        ModelDiscoveryRefreshResult result = await service.RefreshAsync(CancellationToken.None);
        Assert.Equal("refreshed", result.Outcome);
        Assert.Equal(incomplete ? "catalogue_feeds_unavailable" : null, result.ReasonCode);
        Assert.Equal(incomplete ? new List<string> { "trending" } : null, result.UnavailableCohorts);
        ModelDiscoveryCatalog saved = store.Load();
        Assert.Equal(incomplete ? new[] { "trending" } : Array.Empty<string>(), saved.UnavailableBroadCohorts);
        ModelDiscoveryCandidate covered = Assert.Single(saved.Candidates);
        Assert.Equal("org/covered", covered.RepoId);
        Assert.Equal("active", covered.Disposition);
        Assert.Equal(new[] { "popular", "trending" }, covered.DiscoveryCohorts);
        Assert.Equal(incomplete ? 2 : 1, covered.TrendingFeedPosition);
        Assert.Equal(incomplete ? null : now, ModelDiscoveryObservation.CurrentBroadObservation(saved, now));
        Assert.Single(handler.Requests, uri => uri.Contains("blobs=true", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("unavailable", false, true)]
    [InlineData("malformed", false, true)]
    [InlineData("unavailable", true, false)]
    [InlineData("wrong-id", false, true)]
    [InlineData("missing-pin", false, true)]
    [InlineData("missing-roster", false, true)]
    [InlineData("non-gguf", false, false)]
    [InlineData("empty-roster", false, false)]
    [InlineData("gated", false, false)]
    public async Task Detail_failures_cannot_masquerade_as_a_confirmed_empty_cohort(
        string detail, bool includeHealthyTrending, bool expectUnavailable)
    {
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        var feeds = new Dictionary<string, string[]>
        {
            ["downloads"] = ["org/popular"],
            ["lastModified"] = ["org/affected"],
            ["trendingScore"] = includeHealthyTrending ? ["org/affected", "org/healthy"] : ["org/affected"]
        };
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath == "/api/models/org/affected")
                return detail switch
                {
                    "unavailable" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                    "malformed" => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{") },
                    "wrong-id" => Reply(new HttpRequestMessage(HttpMethod.Get,
                        "https://huggingface.co/api/models/org/wrong"), feeds),
                    "missing-pin" => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"id":"org/affected","siblings":[{"rfilename":"model.gguf"}]}""")
                    },
                    "missing-roster" => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"id":"org/affected","sha":"{{Revision}}"}""")
                    },
                    "non-gguf" => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"id":"org/affected","sha":"{{Revision}}","siblings":[{"rfilename":"README.md"}]}""")
                    },
                    "empty-roster" => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent($$"""{"id":"org/affected","sha":"{{Revision}}","siblings":[]}""")
                    },
                    _ => new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""{"id":"org/affected","gated":"manual"}""")
                    }
                };
            return Reply(request, feeds);
        });
        using var http = new HttpClient(handler);
        DateTime now = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http),
            new ModelDiscoveryCatalogStore(_directory), () => now);

        ModelDiscoveryRefreshResult result = await service.RefreshAsync(CancellationToken.None);

        Assert.Equal("refreshed", result.Outcome);
        Assert.Equal(now, result.ObservedUtc);
        bool expectAffectedUnavailable = detail is not ("gated" or "non-gguf" or "empty-roster");
        Assert.Equal(expectAffectedUnavailable ? "catalogue_feeds_unavailable" : null, result.ReasonCode);
        Assert.Equal(expectUnavailable, result.UnavailableCohorts?.Contains("trending") == true);
        Assert.Equal(expectAffectedUnavailable, result.UnavailableCohorts?.Contains("recently_updated") == true);
        bool incompleteTrending = includeHealthyTrending && expectAffectedUnavailable;
        Assert.Equal(incompleteTrending, result.IncompleteRepositoryCohorts?.Contains("trending") == true);
        ModelDiscoveryCatalog saved = service.GetCatalog();
        Assert.Equal(incompleteTrending, saved.IncompleteBroadRepositoryCohorts?.Contains("trending") == true);
        Assert.DoesNotContain("recently_updated", saved.IncompleteBroadRepositoryCohorts!);
        Assert.Contains(saved.Candidates, candidate => candidate.RepoId == "org/popular");
        Assert.DoesNotContain(saved.Candidates, candidate => candidate.RepoId == "org/affected");
        Assert.Equal(includeHealthyTrending, saved.Candidates.Any(candidate =>
            candidate.RepoId == "org/healthy" && candidate.DiscoveryCohorts.Contains("trending")));
        Assert.Single(handler.Requests, uri => uri.Contains("/api/models/org/affected?", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Partial_detail_failure_preserves_only_that_repository_as_dated_history(bool aliasInFeed)
    {
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        var feeds = new Dictionary<string, string[]>
        {
            ["trendingScore"] = ["org/affected", "org/omitted", "org/healthy"]
        };
        bool fail = false;
        var handler = new RecordingHandler(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/models") return Reply(request, feeds);
            if (fail && path.Equals("/api/models/org/affected", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            string id = path["/api/models/".Length..];
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    id, sha = Revision, @private = false, gated = false, cardData = new { license = "apache-2.0" },
                    siblings = new[] { new { rfilename = "model.gguf", size = 1000, lfs = new { sha256 = new string('b', 64) } } }
                }))
            };
        });
        using var http = new HttpClient(handler);
        DateTime first = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        DateTime now = first;
        var store = new ModelDiscoveryCatalogStore(_directory);
        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http), store, () => now);
        Assert.Equal("refreshed", (await service.RefreshAsync(CancellationToken.None)).Outcome);

        fail = true;
        feeds["trendingScore"] = [aliasInFeed ? "Org/Affected" : "org/affected", "org/healthy"];
        now = now.AddMinutes(6);
        ModelDiscoveryRefreshResult partial = await service.RefreshAsync(CancellationToken.None);
        Assert.Equal("refreshed", partial.Outcome);
        Assert.Equal("catalogue_repository_checks_incomplete", partial.ReasonCode);
        Assert.Equal(new[] { "trending" }, partial.IncompleteRepositoryCohorts);

        var retained = new ModelDiscoveryCatalogStore(_directory).Load();
        Assert.Empty(retained.UnavailableBroadCohorts!);
        Assert.Equal(new[] { "trending" }, retained.IncompleteBroadRepositoryCohorts);
        Assert.Null(ModelDiscoveryObservation.CurrentBroadObservation(retained, now));
        var rows = retained.Candidates.ToDictionary(row => row.RepoId);
        Assert.Equal("stale", rows["org/affected"].Disposition);
        Assert.Equal(first, rows["org/affected"].LastSeenUtc);
        Assert.Equal(new[] { "trending" }, rows["org/affected"].UnavailableCohortHistory);
        Assert.Equal("stale", rows["org/omitted"].Disposition);
        Assert.Null(rows["org/omitted"].UnavailableCohortHistory);
        Assert.Equal("active", rows["org/healthy"].Disposition);
        Assert.Equal(now, rows["org/healthy"].LastSeenUtc);
        Assert.Equal(now, ModelDiscoveryObservation.CandidateMetadataUtc(retained, rows["org/healthy"], now));

        fail = false;
        DateTime partialUtc = now;
        now = now.AddMinutes(6);
        ModelDiscoveryRefreshResult exact = await service.RefreshExplicitAsync(new() { RepositoryIds = ["org/affected"] }, default);
        Assert.Equal("refreshed", exact.Outcome);
        Assert.Null(exact.IncompleteRepositoryCohorts);
        var rechecked = store.Load();
        Assert.Equal(partialUtc, rechecked.LastBroadSuccessUtc);
        Assert.Equal(new[] { "trending" }, rechecked.IncompleteBroadRepositoryCohorts);
        Assert.Null(ModelDiscoveryObservation.CurrentBroadObservation(rechecked, now));
        Assert.Empty(rechecked.Candidates.Single(row => row.RepoId == "org/affected").DiscoveryCohorts);

        now = now.AddMinutes(6);
        ModelDiscoveryRefreshResult recovered = await service.RefreshAsync(default);
        Assert.Equal("refreshed", recovered.Outcome);
        Assert.Null(recovered.ReasonCode);
        var complete = store.Load();
        Assert.Empty(complete.IncompleteBroadRepositoryCohorts!);
        Assert.Equal(now, ModelDiscoveryObservation.CurrentBroadObservation(complete, now));
    }

    [Theory]
    [InlineData("invalid label")]
    [InlineData("duplicate")]
    [InlineData("overlap")]
    [InlineData("missing observation")]
    public void Persisted_incomplete_coverage_refuses_ambiguous_or_unbound_labels(string scenario)
    {
        var observation = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        var catalog = new ModelDiscoveryCatalog
        {
            LastSuccessUtc = observation,
            LastBroadSuccessUtc = scenario == "missing observation" ? null : observation,
            IncompleteBroadRepositoryCohorts = scenario switch
            {
                "invalid label" => ["publisher-private-text"],
                "duplicate" => ["trending", "trending"],
                _ => ["trending"]
            },
            UnavailableBroadCohorts = scenario == "overlap" ? ["trending"] : []
        };
        Assert.Throws<InvalidDataException>(() => new ModelDiscoveryCatalogStore(_directory).Save(catalog));
    }

    [Theory]
    [InlineData("weights/model.gguf", "WEIGHTS/Model.GGUF", false, false)]
    [InlineData("weights/model.gguf", "weights/Model.gguf", true, false)]
    [InlineData("weights/model.gguf", "weights/model.gguf", false, false)]
    [InlineData("weights/model.gguf", "other/Model.gguf", false, true)]
    public async Task Case_ambiguous_publisher_paths_never_enter_a_candidate_list(
        string firstPath, string secondPath, bool malformedSecond, bool distinctPaths)
    {
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/models/org/target")
                return Reply(request, new() { ["trendingScore"] = ["org/target", "org/healthy"] });

            object[] files =
            [
                new { rfilename = firstPath, size = 1024 },
                new { rfilename = secondPath, size = malformedSecond ? -1 : 1024 },
                new { rfilename = "unique.gguf", size = 1024 }
            ];
            string details = JsonSerializer.Serialize(new { id = "org/target", sha = Revision, siblings = files });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(details) };
        });
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        IReadOnlyList<ModelDiscoveryCandidate> broad = await provider.DiscoverAsync(CancellationToken.None);
        Assert.Contains(broad, candidate => candidate.RepoId == "org/healthy"
            && candidate.DiscoveryCohorts.SequenceEqual(new[] { "trending" }));
        if (distinctPaths)
        {
            Assert.Equal(3, broad.Count(candidate => candidate.RepoId == "org/target"));
            var exact = await provider.DiscoverExplicitAsync(["org/target"], CancellationToken.None);
            Assert.Equal(new[] { firstPath, secondPath, "unique.gguf" }, exact.Select(row => row.RepoFilePath));
        }
        else
        {
            Assert.DoesNotContain(broad, candidate => candidate.RepoId == "org/target");
            var error = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(
                () => provider.DiscoverExplicitAsync(["org/target"], CancellationToken.None));
            Assert.Equal("invalid_feed", error.Code);
        }
    }

    [Theory]
    [InlineData(""" "downloads":1,"downloads":2,"lastModified":"2020-01-01T00:00:00Z" """, false, true)]
    [InlineData(""" "downloads":5,"lastModified":"2020-01-01T00:00:00Z","lastModified":"2021-01-01T00:00:00Z" """, true, false)]
    public async Task Repeated_optional_rank_does_not_invalidate_independent_publisher_pin(
        string ranks, bool hasDownloads, bool hasDate)
    {
        const string header = """
            {"id":"org/target","sha":"{revision}","private":false,"gated":false,
             "cardData":{"license":"apache-2.0"},
             "siblings":[{"rfilename":"model.gguf","size":1024,"lfs":{"sha256":"{digest}"}}],
            """;
        var body = header.Replace("{revision}", Revision, StringComparison.Ordinal)
            .Replace("{digest}", new string('b', 64), StringComparison.Ordinal) + ranks + "}";
        using var http = new HttpClient(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body)
        }));
        var candidate = Assert.Single(await new HuggingFaceModelDiscoveryProvider(http)
            .DiscoverExplicitAsync(["org/target"], CancellationToken.None));
        Assert.Equal(hasDownloads ? 5L : null, candidate.PublisherDownloads);
        Assert.Equal(hasDate ? new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc) : null, candidate.PublisherUpdatedUtc);
        Assert.Equal(new string('b', 64), candidate.DeclaredSha256);
    }

    [Theory]
    [InlineData("llama", "llama")]
    [InlineData("llama\n", null)]
    public async Task Publisher_architecture_must_match_the_entire_value(string architecture, string? expected)
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new
            {
                id = "org/target", sha = Revision, @private = false, gated = false,
                gguf = new { architecture },
                cardData = new { license = "apache-2.0" },
                siblings = new[] { new { rfilename = "model.gguf", size = 1024, lfs = new { sha256 = new string('b', 64) } } }
            }))
        });
        using var http = new HttpClient(handler);
        var candidate = Assert.Single(await new HuggingFaceModelDiscoveryProvider(http)
            .DiscoverExplicitAsync(["org/target"], CancellationToken.None));
        Assert.Equal(expected, candidate.DeclaredArchitecture);
        Assert.Equal(new string('b', 64), candidate.DeclaredSha256);
    }

    [Theory]
    [InlineData("partial-status")]
    [InlineData("range-header")]
    [InlineData("wrong-length")]
    [InlineData("unexpected-success")]
    [InlineData("complete")]
    public async Task Publisher_metadata_requires_a_complete_whole_response(string envelope)
    {
        const string target = "org/target";
        const string healthy = "org/healthy";
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath != "/api/models/" + target)
                return Reply(request, new() { ["trendingScore"] = [target, healthy] });

            string body = JsonSerializer.Serialize(new
            {
                id = target, sha = Revision, @private = false, gated = false,
                cardData = new { license = "apache-2.0" },
                siblings = new[] { new { rfilename = "model.gguf", size = 1024, lfs = new { sha256 = new string('b', 64) } } }
            });
            var content = new StringContent(body, Encoding.UTF8, "application/json");
            long length = content.Headers.ContentLength!.Value;
            if (envelope is "partial-status" or "range-header")
                content.Headers.ContentRange = new(0, length - 1, length + 8);
            else if (envelope == "wrong-length")
                content.Headers.ContentLength = length + 8;
            return new HttpResponseMessage(envelope switch
            {
                "partial-status" => HttpStatusCode.PartialContent,
                "unexpected-success" => HttpStatusCode.Created,
                _ => HttpStatusCode.OK
            }) { Content = content };
        });
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceModelDiscoveryProvider(http);

        var broad = await provider.DiscoverAsync(CancellationToken.None);
        Assert.Contains(broad, candidate => candidate.RepoId == healthy && candidate.TrendingFeedPosition == 2);
        if (envelope == "complete")
        {
            Assert.Contains(broad, candidate => candidate.RepoId == target && candidate.TrendingFeedPosition == 1);
            var candidate = Assert.Single(await provider.DiscoverExplicitAsync([target], CancellationToken.None));
            Assert.True(candidate.PublicUngatedVerified);
            Assert.Equal(new string('b', 64), candidate.DeclaredSha256);
        }
        else
        {
            Assert.DoesNotContain(broad, candidate => candidate.RepoId == target);
            var refused = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(
                () => provider.DiscoverExplicitAsync([target], CancellationToken.None));
            Assert.Equal("invalid_feed", refused.Code);
        }
    }

    private sealed class CapacityTimelineProvider : IModelDiscoveryProvider, IExplicitModelDiscoveryProvider
    {
        internal bool CapacityLimited = true;
        internal bool Fails;

        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverAsync(CancellationToken cancellationToken)
        {
            if (Fails) throw new ModelDiscoveryFetchException("network_unavailable");
            List<ModelDiscoveryCandidate> rows = [Candidate()];
            return Task.FromResult<IReadOnlyList<ModelDiscoveryCandidate>>(
                CapacityLimited ? new BoundedModelDiscoveryBatch(rows) : rows);
        }

        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverExplicitAsync(
            IReadOnlyList<string> repositoryIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelDiscoveryCandidate>>([Candidate()]);

        private static ModelDiscoveryCandidate Candidate() => new()
        {
            Key = ModelDiscoveryIdentity.Key("org/model", Revision, "model.gguf"),
            RepoId = "org/model", RepoFilePath = "model.gguf", Revision = Revision,
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl("org/model", Revision, "model.gguf")
        };
    }

    [Theory]
    [InlineData("trendingScore", "trending")]
    [InlineData("downloads", "popular")]
    public async Task Unavailable_feed_survives_reload_exact_refresh_and_failed_retry_until_broad_recovery(
        string sort, string label)
    {
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        var feeds = new Dictionary<string, string[]>
        {
            ["lastModified"] = ["org/covered"],
            ["trendingScore"] = ["org/covered"]
        };
        bool unavailable = true, failAll = false;
        using var http = new HttpClient(new RecordingHandler(request =>
            request.RequestUri!.AbsolutePath == "/api/models"
                && (failAll || unavailable && request.RequestUri.Query.Contains("sort=" + sort + "&", StringComparison.Ordinal))
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Reply(request, feeds)));
        var store = new ModelDiscoveryCatalogStore(_directory);
        DateTime now = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);
        DateTime observed = now;
        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http), store, () => now)
            { GroupNoticeRoot = _directory };

        var partial = await service.RefreshAsync(CancellationToken.None);
        Assert.Equal("refreshed", partial.Outcome);
        Assert.Equal(new[] { label }, partial.UnavailableCohorts);
        CatalogHasBreadth(label);
        Assert.Equal("active", Assert.Single(store.Load().Candidates).Disposition);
        Assert.Equal(label == "trending" ? null : observed,
            ModelDiscoveryObservation.CurrentBroadObservation(store.Load(), now));

        now = now.AddMinutes(6);
        var exact = await service.RefreshExplicitAsync(new() { RepositoryIds = ["org/exact"] }, CancellationToken.None);
        Assert.Equal("refreshed", exact.Outcome);
        Assert.Null(exact.UnavailableCohorts); // This call did not check any broad feeds.
        Assert.Equal(observed, store.Load().LastBroadSuccessUtc);
        Assert.Equal(now, store.Load().LastSuccessUtc);
        CatalogHasBreadth(label);
        Assert.Equal(2, store.Load().Candidates.Count(row => row.Disposition == "active"));
        var shown = PaRuX.Services.DiscoveryRefreshStatusPresenter.PresentWithOnlinePolicy(
            store.Load(), false, null, false, () => now);
        Assert.True(shown.TooltipText?.Contains("2026-12-10 10:00:00 UTC", StringComparison.Ordinal));

        failAll = true;
        now = now.AddMinutes(6);
        Assert.Equal("failed", (await service.RefreshAsync(CancellationToken.None)).Outcome);
        CatalogHasBreadth(label);
        Assert.Null(ModelDiscoveryObservation.CurrentBroadObservation(store.Load(), now));

        failAll = unavailable = false;
        now = now.AddMinutes(6);
        Assert.Equal("refreshed", (await service.RefreshAsync(CancellationToken.None)).Outcome);
        CatalogHasBreadth();
        Assert.Equal(now, ModelDiscoveryObservation.CurrentBroadObservation(store.Load(), now));

        void CatalogHasBreadth(params string[] labels)
        {
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(Path.Combine(
                _directory, ModelDiscoveryCatalogStore.FileName)));
            Assert.True(document.RootElement.TryGetProperty("unavailableBroadCohorts", out var recorded));
            Assert.Equal(labels, recorded.EnumerateArray().Select(value => value.GetString()));
            Assert.Null(store.Load().CapacityLimitedBroadRefreshUtc);
        }
    }

    [Theory]
    [InlineData("[]", false, false)]
    [InlineData("[]", true, true)]
    [InlineData("[\"future_feed\"]", true, false)]
    [InlineData("[\"trending\",\"trending\"]", true, false)]
    [InlineData("[null]", true, false)]
    [InlineData("null", false, true)]
    public void Stored_breadth_requires_known_distinct_labels_and_an_exact_broad_stamp(
        string evidence, bool hasStamp, bool valid)
    {
        Directory.CreateDirectory(_directory);
        string file = Path.Combine(_directory, ModelDiscoveryCatalogStore.FileName);
        string stamp = hasStamp ? ",\"lastBroadSuccessUtc\":\"2026-12-10T10:00:00Z\"" : "";
        string json = "{\"lastSuccessUtc\":\"2026-12-10T10:00:00Z\"" + stamp
            + ",\"unavailableBroadCohorts\":" + evidence + "}";
        File.WriteAllText(file, json);
        var store = new ModelDiscoveryCatalogStore(_directory);
        if (valid) Assert.Empty(store.Load().Candidates);
        else Assert.Throws<InvalidDataException>(() => store.Load());
    }

    [Theory]
    [InlineData("feed-unavailable")]
    [InlineData("detail-incomplete")]
    [InlineData("catalog-clipped")]
    [InlineData("no-pinned-trending")]
    public async Task Only_a_confirmed_bounded_standard_trending_check_renews_historical_breadth(string gap)
    {
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        DateTime now = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
        DateTime established = now;
        string phase = "complete";
        var completeFeeds = new Dictionary<string, string[]> { ["trendingScore"] = ["org/covered"] };
        string[] overflow = Enumerable.Range(1, 16).Select(n => $"org/overflow{n}").ToArray();
        using var internet = new CancellationTokenSource();
        var handler = new RecordingHandler(request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/api/models")
            {
                if (phase == "all-fail") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                if (phase == "revoked" && request.RequestUri.Query.Contains("sort=trendingScore&", StringComparison.Ordinal))
                    internet.Cancel();
                var feeds = completeFeeds;
                if (phase == "partial")
                {
                    if (gap == "feed-unavailable" && request.RequestUri.Query.Contains("sort=trendingScore&", StringComparison.Ordinal))
                        return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
                    feeds = new() { ["downloads"] = ["org/popular"],
                        ["trendingScore"] = gap == "detail-incomplete" ? ["org/missing", "org/covered"]
                            : gap == "catalog-clipped" ? overflow : ["org/covered"] };
                }
                return Reply(request, feeds);
            }

            string repo = path["/api/models/".Length..];
            if (repo == "org/missing") return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            int files = repo.StartsWith("org/overflow", StringComparison.Ordinal) ? 70 : 1;
            var siblings = Enumerable.Range(1, files).Select(n =>
            {
                string rfilename = $"model-{n}.gguf";
                return phase == "partial" && gap == "no-pinned-trending" && repo == "org/covered"
                    ? (object)new { rfilename }
                    : new { rfilename, size = 1024, lfs = new { size = 1024, sha256 = new string('b', 64) } };
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new
                {
                    id = repo, sha = Revision, @private = false, gated = false, disabled = false,
                    pipeline_tag = "text-generation", tags = new[] { "gguf" },
                    cardData = new { license = "apache-2.0" }, siblings
                }))
            };
        });
        using var http = new HttpClient(handler);
        var store = new ModelDiscoveryCatalogStore(_directory);
        ModelDiscoveryService Reopen() => new(new HuggingFaceModelDiscoveryProvider(http), new(_directory), () => now)
            { GroupNoticeRoot = _directory };
        var service = Reopen();
        Assert.Null(service.GetCatalog().LastConfirmedBoundedTrendingUtc);
        Assert.Equal("refreshed", (await service.RefreshAsync(default)).Outcome);
        Assert.Equal(established, Reopen().GetCatalog().LastConfirmedBoundedTrendingUtc);

        phase = "partial";
        now = now.AddMinutes(6);
        Assert.Equal("refreshed", (await Reopen().RefreshAsync(default)).Outcome);
        var partial = Reopen().GetCatalog();
        Assert.Equal(now, partial.LastBroadSuccessUtc);
        Assert.Equal(established, ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(partial, now));
        if (gap == "catalog-clipped") Assert.Equal(now, partial.CapacityLimitedBroadRefreshUtc);
        if (gap == "detail-incomplete") Assert.Contains("trending", partial.IncompleteBroadRepositoryCohorts!);
        if (gap == "feed-unavailable") Assert.Contains("trending", partial.UnavailableBroadCohorts!);
        Assert.Contains(partial.Candidates, row => row.LastSeenUtc == now && row.Disposition == "active");

        phase = "exact";
        now = now.AddMinutes(6);
        int beforeExact = handler.Requests.Count;
        var exact = new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = ["org/exact"] };
        Assert.Equal("refreshed", (await Reopen().RefreshExplicitAsync(exact, default)).Outcome);
        Assert.DoesNotContain(handler.Requests.Skip(beforeExact), item => item.Contains("sort=", StringComparison.Ordinal));
        var afterExact = Reopen().GetCatalog();
        Assert.Equal(now, afterExact.LastSuccessUtc);
        Assert.Equal(partial.LastBroadSuccessUtc, afterExact.LastBroadSuccessUtc);
        Assert.Equal(established, ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(afterExact, now));

        phase = "all-fail";
        now = now.AddMinutes(6);
        Assert.Equal("failed", (await Reopen().RefreshAsync(default)).Outcome);
        Assert.True(Reopen().GetCatalog().BroadRefreshFailed);
        Assert.Equal(established, ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(Reopen().GetCatalog(), now));

        phase = "revoked";
        now = now.AddMinutes(6);
        string file = Path.Combine(_directory, ModelDiscoveryCatalogStore.FileName);
        var beforeRevoke = File.ReadAllBytes(file);
        Assert.NotEqual("refreshed", (await Reopen().RefreshAsync(default, internet.Token)).Outcome);
        Assert.Equal(beforeRevoke, File.ReadAllBytes(file));
        Assert.True(internet.IsCancellationRequested);

        using (ModelNetworkPolicy.OverrideForTests(true))
        {
            int beforeOffline = handler.Requests.Count;
            Assert.Equal("offline", (await Reopen().RefreshAsync(default)).Outcome);
            Assert.Equal(beforeOffline, handler.Requests.Count);
            Assert.Equal(established, Reopen().GetCatalog().LastConfirmedBoundedTrendingUtc);
        }

        phase = "complete";
        now = now.AddMinutes(6);
        Assert.Equal("refreshed", (await Reopen().RefreshAsync(default)).Outcome);
        Assert.Equal(now, ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(Reopen().GetCatalog(), now));

        now = established.AddMinutes(-1);
        Assert.Null(ModelDiscoveryObservation.HistoricalConfirmedBoundedTrending(Reopen().GetCatalog(), now));
        Assert.Equal("refreshed", (await Reopen().RefreshExplicitAsync(exact, default)).Outcome);
        Assert.Null(store.Load().LastConfirmedBoundedTrendingUtc);
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("matching_duplicate", true)]
    [InlineData("changed", false)]
    [InlineData("missing", false)]
    [InlineData("ambiguous", false)]
    [InlineData("conflicting_duplicate", false)]
    [InlineData("malformed", false)]
    [InlineData("alias", false)]
    public async Task Exact_publisher_revision_is_required_for_current_trending_without_losing_independent_browse(
        string mode, bool bound)
    {
        const string repo = "org/model";
        string previousRevision = new('c', 40);
        var handler = new RecordingHandler(request =>
        {
            if (request.RequestUri!.Query.Contains("sort=trendingScore&", StringComparison.Ordinal))
            {
                string exact = PinnedTrending(repo);
                string moved = PinnedTrending(repo, previousRevision);
                string listing = mode switch
                {
                    "exact" => exact,
                    "matching_duplicate" => exact + "," + exact,
                    "changed" => moved,
                    "missing" => """{"id":"org/model"}""",
                    "ambiguous" => exact[..^1] + ",\"sha\":\"" + previousRevision + "\"}",
                    "conflicting_duplicate" => exact + "," + moved,
                    "malformed" => """{"id":"org/model","sha":42}""",
                    "alias" => exact.Replace("\"sha\"", "\"Sha\"", StringComparison.Ordinal),
                    _ => throw new InvalidOperationException()
                };
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[" + listing + "]") };
            }
            if (request.RequestUri.AbsolutePath == "/api/models")
                return Reply(request, new() { ["downloads"] = [repo] });

            string json = JsonSerializer.Serialize(new
            {
                id = repo, sha = Revision, @private = false, gated = false, disabled = false,
                pipeline_tag = "text-generation", tags = new[] { "gguf" },
                cardData = new { license = "apache-2.0" },
                siblings = new[] { new { rfilename = "model.gguf", size = 1024,
                    lfs = new { size = 1024, sha256 = new string('b', 64) } } }
            });
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        });
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        using var http = new HttpClient(handler);
        DateTime now = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
        var store = new ModelDiscoveryCatalogStore(_directory);
        var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http), store, () => now)
            { GroupNoticeRoot = _directory };
        Assert.Equal("refreshed", (await service.RefreshAsync(default)).Outcome);

        var catalog = store.Load();
        var row = Assert.Single(catalog.Candidates);
        Assert.Equal(Revision, row.Revision);
        Assert.Equal(new string('b', 64), row.DeclaredSha256);
        Assert.Contains("popular", row.DiscoveryCohorts);
        Assert.Equal(bound || mode == "missing", row.DiscoveryCohorts.Contains("trending"));
        Assert.Equal(bound ? 1 : (int?)null, row.TrendingFeedPosition);
        Assert.Equal(bound ? Revision : null, row.TrendingFeedRevision);
        Assert.Equal(bound ? now : (DateTime?)null, catalog.LastConfirmedBoundedTrendingUtc);
        Assert.Equal(bound ? Array.Empty<string>() : new[] { "trending" }, catalog.IncompleteBroadRepositoryCohorts);
        var pick = new CandidateUtilityComparisonRequest(row.Key, "model.gguf");
        Assert.Equal(bound, CandidateTrendingShortlist.Capture(catalog, [pick], now) is not null);
        Assert.Single(handler.Requests, uri => uri.Contains("blobs=true", StringComparison.Ordinal));
        Assert.Equal(5, handler.Requests.Count);

        // A byte-identical old cache can remain browsable but cannot supply the receipt.
        if (bound)
        {
            row.TrendingFeedRevision = null;
            store.Save(catalog);
            var prior = store.Load();
            Assert.NotNull(prior.Candidates.Single().DeclaredSha256);
            Assert.Null(CandidateTrendingShortlist.Capture(prior, [pick], now));
        }
    }

    private static string PinnedTrending(string id, string? revision = null) =>
        JsonSerializer.Serialize(new { id, sha = revision ?? Revision });

    private static HttpResponseMessage Reply(HttpRequestMessage request, Dictionary<string, string[]> feeds)
    {
        string path = request.RequestUri!.AbsolutePath;
        string json;
        if (path == "/api/models")
        {
            string query = request.RequestUri.Query;
            string[] ids = feeds.FirstOrDefault(pair => query.Contains("sort=" + pair.Key + "&", StringComparison.Ordinal)).Value
                ?? Array.Empty<string>();
            // Fixture follows the public model-list response shape: trending scores
            // can be fractional and are not themselves a local evaluation metric.
            json = query.Contains("sort=trendingScore&", StringComparison.Ordinal)
                ? JsonSerializer.Serialize(ids.Select((id, rank) => new
                {
                    id, sha = Revision, trendingScore = ids.Length - rank + 0.5,
                    pipeline_tag = "text-generation", tags = new[] { "gguf" }
                }))
                : JsonSerializer.Serialize(ids.Select(id => new { id }));
        }
        else
        {
            string id = path["/api/models/".Length..];
            json = JsonSerializer.Serialize(new
            {
                id, sha = Revision, pipeline_tag = "text-generation", tags = new[] { "gguf" }, cardData = new { },
                siblings = new[] { new { rfilename = "model.gguf" } }
            });
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch (IOException) { }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> reply) : HttpMessageHandler
    {
        internal List<string> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!.ToString());
            return Task.FromResult(reply(request));
        }
    }
}
