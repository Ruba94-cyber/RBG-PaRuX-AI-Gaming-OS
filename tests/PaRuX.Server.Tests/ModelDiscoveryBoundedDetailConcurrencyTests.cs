using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryBoundedDetailConcurrencyTests
{
    private static readonly string Revision = new('a', 40);

    [Fact]
    public async Task Broad_refresh_overlaps_three_details_and_persists_original_feed_rank_only_once()
    {
        using var root = new Scratch();
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        using var handler = new HeldPublisher();
        using var http = new HttpClient(handler);
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        var core = new ModelDiscoveryService(provider, new ModelDiscoveryCatalogStore(root.Path)) { GroupNoticeRoot = root.Path };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        ModelDiscoveryRefreshResult? refresh = null;
        var task = RecommendationMetadataRefresh.RunAsync(() => true, () => true,
            _ => Task.FromResult(true),
            async ct => refresh = await core.RefreshAsync(ct),
            _ => Task.FromResult(new FirstModelAdvice
            {
                DiscoveryFirst = true, CatalogFreshness = "live", DiscoveryLastSuccessUtc = core.GetCatalog().LastSuccessUtc,
                DiscoveryLastBroadSuccessUtc = core.GetCatalog().LastBroadSuccessUtc
            }),
            deadline.Token);
        // All synchronous metadata requests have queued by the first real await.
        int initial = handler.Started.Count;
        var competingRefresh = core.RefreshAsync(deadline.Token);
        Assert.False(task.IsCompleted);
        Assert.False(competingRefresh.IsCompleted);
        Assert.Equal(initial, handler.Started.Count);
        Assert.Empty(core.GetCatalog().Candidates);

        // A later validated response must not change the first feed ordinal.
        handler.Reply(3);
        handler.Reply(2);
        Assert.Empty(core.GetCatalog().Candidates);
        handler.Reply(1);
        for (int i = 4; i <= 8; i++) handler.Reply(i);

        Assert.Equal(RecommendationMetadataRefreshOutcome.Fresh, (await task).Outcome);
        var receipt = Assert.IsType<ModelDiscoveryRefreshResult>(refresh);
        var rows = core.GetCatalog().Candidates;
        Assert.Equal("refreshed", receipt.Outcome);
        Assert.Null(receipt.ReasonCode);
        Assert.Equal(8, rows.Count);
        Assert.True(receipt.ObservedUtc == core.GetCatalog().LastBroadSuccessUtc);
        Assert.Equal(4, handler.FeedCount);
        Assert.Equal(Enumerable.Range(1, 8), handler.Started.ToArray());
        foreach (var row in rows)
        {
            int number = int.Parse(row.RepoId.Split('-')[^1], System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(9 - number, row.TrendingFeedPosition);
            Assert.Equal(Revision, row.TrendingFeedRevision);
            Assert.Equal(new[] { "popular", "trending" }, row.DiscoveryCohorts);
        }
        Assert.Equal(3, initial);
        Assert.Equal(3, handler.Peak);
        Assert.Equal("cooldown", (await competingRefresh).Outcome);
        Assert.Equal(8, handler.Started.Count);
    }

    [Theory]
    [InlineData(false, 11)]
    [InlineData(true, 87)]
    public async Task Rate_limit_honors_retry_after_and_admits_no_later_window(bool multiple, int seconds)
    {
        using var handler = new HeldPublisher();
        using var http = new HttpClient(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        var result = provider.DiscoverAsync(deadline.Token);
        handler.Reply(1);
        handler.Reply(2, HttpStatusCode.TooManyRequests);
        handler.Reply(3, multiple ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK, 87);
        var error = await Assert.ThrowsAsync<ModelDiscoveryFetchException>(() => result);
        Assert.Equal("rate_limited", error.Code);
        Assert.Equal(TimeSpan.FromSeconds(seconds), error.RetryAfter);
        Assert.Equal(new[] { 1, 2, 3 }, handler.Started.ToArray());
        Assert.Equal(1, handler.FeedCount);
    }

    [Fact]
    public async Task Start_keeps_saved_advice_after_rate_limiting_and_does_not_bypass_the_existing_cooldown()
    {
        using var root = new Scratch();
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        using var handler = new HeldPublisher();
        using var http = new HttpClient(handler);
        DateTime observed = DateTime.UtcNow;
        var store = new ModelDiscoveryCatalogStore(root.Path);
        store.Save(new ModelDiscoveryCatalog { LastSuccessUtc = observed.AddHours(-1) });
        var core = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http), store, () => observed)
        { GroupNoticeRoot = root.Path };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var advice = new FirstModelAdvice { DiscoveryFirst = true, CatalogFreshness = "stale",
            DiscoveryLastSuccessUtc = observed.AddHours(-1) };
        ModelDiscoveryRefreshResult? refresh = null;
        var task = RecommendationMetadataRefresh.RunAsync(() => true, () => true,
            _ => Task.FromResult(true), async ct => refresh = await core.RefreshAsync(ct),
            _ => Task.FromResult(advice), deadline.Token);

        handler.Reply(1);
        handler.Reply(2, HttpStatusCode.TooManyRequests);
        handler.Reply(3);
        var result = await task;
        var receipt = Assert.IsType<ModelDiscoveryRefreshResult>(refresh);
        Assert.Equal(RecommendationMetadataRefreshOutcome.SavedOnly, result.Outcome);
        Assert.Same(advice, result.Advice);
        Assert.Equal("failed", receipt.Outcome);
        Assert.Equal("rate_limited", receipt.ErrorCode);
        Assert.Equal(observed.AddMinutes(1), receipt.NextRefreshUtc);
        Assert.Null(receipt.ObservedUtc);
        Assert.Equal(advice.DiscoveryLastSuccessUtc, core.GetCatalog().LastSuccessUtc);
        Assert.Equal("cooldown", (await core.RefreshAsync(deadline.Token)).Outcome);
        Assert.True(handler.Started.Count <= 3);
        Assert.Equal(1, handler.FeedCount);
    }

    [Fact]
    public async Task Cancellation_does_not_publish_or_start_later_windows()
    {
        using var root = new Scratch();
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        using var handler = new HeldPublisher();
        using var http = new HttpClient(handler);
        using var cancellation = new CancellationTokenSource();
        var core = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http), new ModelDiscoveryCatalogStore(root.Path))
        { GroupNoticeRoot = root.Path };
        var work = core.RefreshAsync(cancellation.Token);
        Assert.False(work.IsCompleted);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
        Assert.Empty(core.GetCatalog().Candidates);
        Assert.Equal(new[] { 1, 2, 3 }, handler.Started.ToArray());
        Assert.Equal(1, handler.FeedCount);
    }

    [Fact]
    public async Task One_soft_failure_retains_ordered_usable_rows_and_never_reattributes_its_unobserved_suffix()
    {
        using var handler = new HeldPublisher();
        using var http = new HttpClient(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        var result = provider.DiscoverAsync(deadline.Token);
        handler.Reply(1);
        handler.FailTransportOnce(2);
        for (int i = 3; i <= 8; i++) handler.Reply(i);
        var batch = Assert.IsType<BoundedModelDiscoveryBatch>(await result);
        Assert.Contains("popular", batch.UnavailableCohorts);
        Assert.Equal(8, batch.Count);
        Assert.Contains("popular", batch.Single(c => c.RepoId == "fixture/model-1").DiscoveryCohorts);
        Assert.DoesNotContain("popular", batch.Single(c => c.RepoId == "fixture/model-3").DiscoveryCohorts);
        Assert.Equal(1, handler.Started.Count(i => i == 3));
        Assert.Equal(2, handler.Started.Count(i => i == 2));
    }

    [Fact]
    public async Task Explicit_two_repository_review_stays_serial_and_does_not_consume_public_feed_budget()
    {
        using var handler = new HeldPublisher();
        using var http = new HttpClient(handler);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var provider = new HuggingFaceModelDiscoveryProvider(http);
        var result = provider.DiscoverExplicitAsync(["fixture/model-1", "fixture/model-2"], deadline.Token);
        Assert.Equal(new[] { 1 }, handler.Started.ToArray());
        handler.Reply(2);
        handler.Reply(1);
        Assert.Equal(2, (await result).Count);
        Assert.Equal(new[] { 1, 2 }, handler.Started.ToArray());
        Assert.Equal(1, handler.Peak);
        Assert.Equal(0, handler.FeedCount);
    }

    [Fact]
    public async Task Exact_publisher_lookup_does_not_make_the_guided_catalogue_current_before_a_broad_refresh()
    {
        using var root = new Scratch();
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        using var handler = new HeldPublisher();
        using var http = new HttpClient(handler);
        DateTime time = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var core = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http),
            new ModelDiscoveryCatalogStore(root.Path), () => time) { GroupNoticeRoot = root.Path };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        for (int i = 1; i <= 8; i++) handler.Reply(i);

        Assert.Equal("refreshed", (await core.RefreshExplicitAsync(
            new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = ["fixture/model-1"] }, deadline.Token)).Outcome);
        Assert.Equal(0, handler.FeedCount);
        Assert.Single(core.GetCatalog().Candidates);

        FirstModelAdvice Advice() => FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            DiscoveryFirst = true, DiscoveryCatalog = core.GetCatalog(), Clock = new FixtureClock(time)
        });

        FirstModelAdvice exact = Advice();
        Assert.Equal(time, exact.DiscoveryLastSuccessUtc);
        Assert.Null(exact.DiscoveryLastBroadSuccessUtc);
        Assert.Equal("stale", exact.CatalogFreshness);
        Assert.Null(exact.RecommendedId);
        Assert.Single(exact.Candidates);
        Assert.Equal("cooldown", (await core.RefreshAsync(deadline.Token)).Outcome);
        Assert.Equal(0, handler.FeedCount);

        time = time.AddMinutes(6); // Existing cooldown remains enforced; the next check is explicit.
        Assert.Equal("refreshed", (await core.RefreshAsync(deadline.Token)).Outcome);
        Assert.Equal(4, handler.FeedCount);
        FirstModelAdvice broad = Advice();
        Assert.Equal(time, broad.DiscoveryLastBroadSuccessUtc);
        Assert.Equal("live", broad.CatalogFreshness);
    }

    private sealed class FixtureClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }

    private sealed class Scratch : IDisposable
    {
        public readonly string Path = Directory.CreateTempSubdirectory("parux-discovery-bounded-").FullName;
        public void Dispose() => Directory.Delete(Path, true);
    }

    private sealed class HeldPublisher : HttpMessageHandler
    {
        private readonly TaskCompletionSource<HttpStatusCode>[] _replies = Enumerable.Range(0, 9)
            .Select(_ => new TaskCompletionSource<HttpStatusCode>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        private readonly int[] _retrySeconds = new int[9];
        private int _feedCount, _active, _peak, _failedOnce;

        internal readonly ConcurrentQueue<int> Started = new();
        internal int FeedCount => Volatile.Read(ref _feedCount);
        internal int Peak => Volatile.Read(ref _peak);
        internal void Reply(int repo, HttpStatusCode status = HttpStatusCode.OK, int retrySeconds = 11)
        {
            _retrySeconds[repo] = retrySeconds;
            _replies[repo].TrySetResult(status);
        }
        internal void FailTransportOnce(int repo) => _replies[repo].TrySetResult(HttpStatusCode.ServiceUnavailable);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, req.Method);
            var uri = Assert.IsType<Uri>(req.RequestUri);
            Assert.Equal("huggingface.co", uri.Host);
            if (uri.AbsolutePath == "/api/models")
            {
                Assert.StartsWith("?filter=gguf&sort=", uri.Query);
                Interlocked.Increment(ref _feedCount);
                var order = uri.Query.Contains("sort=downloads", StringComparison.Ordinal) ? Enumerable.Range(1, 8)
                    : uri.Query.Contains("sort=trendingScore", StringComparison.Ordinal) ? Enumerable.Range(1, 8).Reverse()
                    : Enumerable.Empty<int>();
                return Response(req, HttpStatusCode.OK, order.Select(number => new { id = "fixture/model-" + number, sha = Revision }));
            }

            Assert.StartsWith("/api/models/fixture/model-", uri.AbsolutePath);
            Assert.Equal("?blobs=true", uri.Query);
            int index = int.Parse(uri.AbsolutePath.Split('-')[^1], System.Globalization.CultureInfo.InvariantCulture);
            Started.Enqueue(index);
            int active = Interlocked.Increment(ref _active), previous;
            do { previous = Volatile.Read(ref _peak); }
            while (active > previous && Interlocked.CompareExchange(ref _peak, active, previous) != previous);
            try
            {
                var status = await _replies[index].Task.WaitAsync(ct);
                if (status == HttpStatusCode.ServiceUnavailable)
                {
                    if (Interlocked.Increment(ref _failedOnce) == 1) throw new HttpRequestException("inert discovery transport outage");
                    status = HttpStatusCode.OK;
                }
                var answer = Response(req, status, new
                {
                    id = "fixture/model-" + index, sha = Revision,
                    gated = false, @private = false, cardData = new { license = "apache-2.0" },
                    siblings = new[] { new { rfilename = $"model-{index}-Q4_K.gguf", size = 1024,
                        lfs = new { sha256 = new string((char)('1' + index), 64), size = 1024 } } }
                });
                if (status == HttpStatusCode.TooManyRequests)
                    answer.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(_retrySeconds[index]));
                return answer;
            }
            finally { Interlocked.Decrement(ref _active); }
        }

        private static HttpResponseMessage Response(HttpRequestMessage req, HttpStatusCode status, object payload) =>
            new(status) { RequestMessage = req, Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json") };
    }
}
