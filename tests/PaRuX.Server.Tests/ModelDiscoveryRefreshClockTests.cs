using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryRefreshClockTests
{
    private static readonly DateTime Now = new(2026, 8, 3, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(60, 5, null, false)]
    [InlineData(60, 40, "rate_limited", true)]
    [InlineData(-2, 6, null, false)]
    [InlineData(-2, 61, "rate_limited", true)]
    [InlineData(null, 5, null, false)]
    public async Task Inconsistent_cooldown_does_not_prevent_refresh(
        int? attemptOffsetMinutes, int durationMinutes, string? error, bool exact)
    {
        using var rig = new Rig();
        var attempted = attemptOffsetMinutes is int offset ? Now.AddMinutes(offset) : (DateTime?)null;
        rig.Store.Save(new ModelDiscoveryCatalog
        {
            LastAttemptUtc = attempted,
            NextRefreshUtc = (attempted ?? Now).AddMinutes(durationMinutes),
            LastErrorCode = error
        });

        Assert.Equal("refreshed", (await rig.RefreshAsync(exact)).Outcome);
        Assert.Equal(1, rig.Provider.Calls);
        Assert.Equal(Now, rig.Store.Load().LastAttemptUtc);
        Assert.Equal(Now.AddMinutes(5), rig.Store.Load().NextRefreshUtc);
    }

    [Theory]
    [InlineData(-2, 5, null, true)]
    [InlineData(-2, 60, "rate_limited", false)]
    [InlineData(0, 1, "cancelled", true)]
    public async Task Coherent_intervals_still_prevent_requery(int offset, int cooldown, string? error, bool exact)
    {
        using var rig = new Rig();
        var attempted = Now.AddMinutes(offset);
        rig.Store.Save(new ModelDiscoveryCatalog
        {
            LastAttemptUtc = attempted,
            NextRefreshUtc = attempted.AddMinutes(cooldown),
            LastErrorCode = error
        });

        Assert.Equal("cooldown", (await rig.RefreshAsync(exact)).Outcome);
        Assert.Equal(0, rig.Provider.Calls);
        Assert.Equal(attempted, rig.Store.Load().LastAttemptUtc);
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 60)]
    [InlineData(true, -60)]
    public async Task Successful_refresh_recovers_from_future_observations_without_erasing_the_owner_ignore(
        bool exact, int offset)
    {
        using var rig = new Rig();
        DateTime observed = Now.AddMinutes(offset);
        var previous = Candidate();
        previous.FirstSeenUtc = observed;
        previous.LastSeenUtc = observed;
        previous.Disposition = "ignored";
        previous.IgnoredUtc = observed;
        rig.Store.Save(new ModelDiscoveryCatalog
        {
            LastSuccessUtc = observed, LastBroadSuccessUtc = observed,
            CapacityLimitedBroadRefreshUtc = observed,
            Candidates = [previous]
        });
        rig.Provider.Offer = true;

        Assert.Equal("refreshed", (await rig.RefreshAsync(exact)).Outcome);
        var current = rig.Store.Load();
        Assert.Equal(Now, current.LastSuccessUtc);
        Assert.Equal(exact ? offset < 0 ? observed : null : Now, current.LastBroadSuccessUtc);
        Assert.Equal(exact && offset < 0 ? observed : (DateTime?)null, current.CapacityLimitedBroadRefreshUtc);
        var candidate = Assert.Single(current.Candidates);
        Assert.Equal(offset < 0 ? observed : Now, candidate.FirstSeenUtc);
        Assert.Equal(Now, candidate.LastSeenUtc);
        Assert.Equal("ignored", candidate.Disposition);
        Assert.Equal(observed, candidate.IgnoredUtc);
        Assert.False(candidate.NoticePending);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task An_unrelated_history_marker_cannot_block_explicit_refresh_after_clock_correction(int offsetMinutes)
    {
        using var rig = new Rig();
        DateTime oldSuccess = Now.AddMinutes(10);
        DateTime observed = Now.AddMinutes(offsetMinutes);
        var history = Candidate("fixture/unrelated");
        history.FirstSeenUtc = observed.AddHours(-1);
        history.LastSeenUtc = observed;
        history.DeclaredSizeBytes = 4096;
        history.DeclaredSha256 = new string('b', 64);
        history.DeclaredLicense = "apache-2.0";
        history.PublicUngatedVerified = true;
        history.Disposition = "stale";
        history.DiscoveryCohorts = ["trending"];
        history.UnavailableCohortHistory = ["trending"];
        rig.Store.Save(new ModelDiscoveryCatalog
        {
            LastSuccessUtc = oldSuccess,
            LastBroadSuccessUtc = oldSuccess,
            Candidates = [history]
        });
        rig.Provider.Offer = true;

        ModelDiscoveryRefreshResult refreshed = await rig.RefreshAsync(exact: true);

        Assert.Equal("refreshed", refreshed.Outcome);
        Assert.Equal(Now, refreshed.ObservedUtc);
        Assert.Equal(1, rig.Provider.Calls);
        ModelDiscoveryCatalog catalog = rig.Store.Load();
        Assert.Equal(Now, catalog.LastSuccessUtc);
        Assert.Null(catalog.LastBroadSuccessUtc);
        Assert.Null(catalog.LastErrorCode);
        ModelDiscoveryCandidate current = Assert.Single(catalog.Candidates, row => row.RepoId == "fixture/gguf");
        Assert.Equal(Now, current.LastSeenUtc);
        Assert.Equal("active", current.Disposition);
        Assert.Empty(current.DiscoveryCohorts);

        ModelDiscoveryCandidate retained = Assert.Single(catalog.Candidates, row => row.Key == history.Key);
        Assert.Equal("stale", retained.Disposition);
        Assert.Equal(history.Revision, retained.Revision);
        Assert.Equal(history.DeclaredSha256, retained.DeclaredSha256);
        Assert.Equal(history.FirstSeenUtc, retained.FirstSeenUtc);
        Assert.Equal(observed, retained.LastSeenUtc);
        Assert.False(retained.NoticePending);
        Assert.Equal("trending", Assert.Single(retained.DiscoveryCohorts));
        if (offsetMinutes > 0)
        {
            Assert.Null(retained.UnavailableCohortHistory);
            Assert.Null(ModelDiscoveryObservation.CandidateMetadataUtc(catalog, retained, Now));
        }
        else
        {
            Assert.Equal("trending", Assert.Single(retained.UnavailableCohortHistory!));
            Assert.Equal(observed, ModelDiscoveryObservation.CandidateMetadataUtc(catalog, retained, Now));
        }
    }

    [Theory]
    [InlineData(false, "rollback")]
    [InlineData(true, "rollback")]
    [InlineData(false, "unspecified")]
    [InlineData(true, "advances")]
    public async Task Candidate_metadata_is_not_published_when_the_clock_loses_integrity_during_lookup(bool exact, string movement)
    {
        using var rig = new Rig();
        var prior = Candidate();
        prior.FirstSeenUtc = prior.LastSeenUtc = Now.AddHours(-1);
        prior.DeclaredSha256 = new string('b', 64);
        rig.Store.Save(new ModelDiscoveryCatalog
        {
            LastAttemptUtc = prior.LastSeenUtc,
            LastSuccessUtc = prior.LastSeenUtc,
            LastBroadSuccessUtc = prior.LastSeenUtc,
            NextRefreshUtc = Now.AddMinutes(-30),
            Candidates = [prior]
        });
        byte[] before = rig.CacheBytes();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.Offer = true;
        rig.Provider.BeforeReply = async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        Task<ModelDiscoveryRefreshResult> pending = rig.RefreshAsync(exact);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            rig.Clock = movement switch
            {
                "rollback" => Now.AddMinutes(-2),
                "unspecified" => DateTime.SpecifyKind(Now, DateTimeKind.Unspecified),
                _ => Now.AddSeconds(1)
            };
        }
        finally { release.TrySetResult(); }

        ModelDiscoveryRefreshResult result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(1, rig.Provider.Calls);
        if (movement == "advances")
        {
            Assert.Equal("refreshed", result.Outcome);
            Assert.Equal(Now, result.ObservedUtc);
            Assert.Equal(Now, Assert.Single(rig.Store.Load().Candidates).LastSeenUtc);
            return;
        }

        Assert.Equal("failed", result.Outcome);
        Assert.Equal("observation_clock_unconfirmed", result.ErrorCode);
        Assert.Null(result.ObservedUtc);
        Assert.Equal(before, rig.CacheBytes());
        Assert.Equal(prior.LastSeenUtc, rig.Store.Load().LastBroadSuccessUtc);
        Assert.Equal(prior.DeclaredSha256, Assert.Single(rig.Store.Load().Candidates).DeclaredSha256);
    }

    [Fact]
    public async Task Before_request_an_unset_clock_neither_fetches_nor_rewrites_the_cache()
    {
        using var rig = new Rig();
        rig.Store.Save(new ModelDiscoveryCatalog());
        byte[] before = rig.CacheBytes();
        rig.Clock = default;
        ModelDiscoveryRefreshResult result = await rig.RefreshAsync(exact: false);
        Assert.Equal("failed", result.Outcome);
        Assert.Equal("observation_clock_unconfirmed", result.ErrorCode);
        Assert.Equal(0, rig.Provider.Calls);
        Assert.Equal(before, rig.CacheBytes());
    }

    [Theory]
    [InlineData("provider failure", true)]
    [InlineData("provider failure", false)]
    [InlineData("caller cancellation", true)]
    [InlineData("caller cancellation", false)]
    [InlineData("internet switch-off", true)]
    public async Task Failed_or_cancelled_lookup_persists_retry_state_only_on_a_confirmed_clock(string ending, bool rollback)
    {
        using var rig = new Rig();
        DateTime historical = Now.AddHours(-2);
        rig.Store.Save(new ModelDiscoveryCatalog
        {
            LastAttemptUtc = historical,
            LastSuccessUtc = historical,
            LastBroadSuccessUtc = historical,
            NextRefreshUtc = historical.AddMinutes(5)
        });
        byte[] before = rig.CacheBytes();
        using var caller = new CancellationTokenSource();
        using var internet = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Provider.BeforeReply = async token =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
            throw new HttpRequestException("Inert fixture provider failure.");
        };

        Task<ModelDiscoveryRefreshResult> pending = rig.RefreshAsync(exact: false, caller.Token, internet.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            rig.Clock = rollback ? Now.AddMinutes(-1) : Now.AddSeconds(1);
            if (ending == "caller cancellation") caller.Cancel();
            if (ending == "internet switch-off") internet.Cancel();
        }
        finally { release.TrySetResult(); }

        if (ending == "caller cancellation")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(5)));
        else
        {
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(ending == "internet switch-off" ? "cancelled_internet_off" : "failed", result.Outcome);
            Assert.Equal(ending == "internet switch-off" ? null : rollback
                ? "observation_clock_unconfirmed" : "network_unavailable", result.ErrorCode);
        }

        Assert.Equal(1, rig.Provider.Calls);
        var cached = rig.Store.Load();
        Assert.Equal(historical, cached.LastBroadSuccessUtc);
        if (rollback)
        {
            Assert.False(cached.BroadRefreshFailed);
            Assert.Equal(before, rig.CacheBytes());
        }
        else
        {
            Assert.True(cached.BroadRefreshFailed);
            Assert.Equal(Now, cached.LastAttemptUtc);
            Assert.Equal(Now.AddMinutes(1), cached.NextRefreshUtc);
            Assert.Equal(ending == "caller cancellation" ? "cancelled" : "network_unavailable", cached.LastErrorCode);
            Assert.Equal("cooldown", (await rig.RefreshAsync(exact: false)).Outcome);
            Assert.Equal(1, rig.Provider.Calls);
        }
    }

    [Fact]
    public async Task An_utc_clock_too_close_to_maximum_does_not_start_an_unschedulable_attempt()
    {
        using var rig = new Rig();
        rig.Store.Save(new ModelDiscoveryCatalog());
        byte[] before = rig.CacheBytes();
        rig.Clock = DateTime.SpecifyKind(DateTime.MaxValue.AddMinutes(-30), DateTimeKind.Utc);
        rig.Provider.BeforeReply = _ => throw new ModelDiscoveryFetchException("rate_limited", retryAfter: TimeSpan.FromHours(1));
        var result = await rig.RefreshAsync(exact: false);
        Assert.Equal("observation_clock_unconfirmed", result.ErrorCode);
        Assert.Equal(0, rig.Provider.Calls);
        Assert.Equal(before, rig.CacheBytes());
    }

    private static ModelDiscoveryCandidate Candidate(string repo = "fixture/gguf")
    {
        const string path = "model.gguf";
        string revision = new('a', 40);
        return new ModelDiscoveryCandidate
        {
            RepoId = repo, RepoFilePath = path, Revision = revision,
            Key = ModelDiscoveryIdentity.Key(repo, revision, path),
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repo, revision, path),
            Provider = ModelDiscoveryIdentity.Provider, ProviderAdapterVersion = ModelDiscoveryIdentity.AdapterVersion
        };
    }

    private sealed class Rig : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "text-discovery-clock-" + Guid.NewGuid().ToString("N"));
        private readonly IDisposable _network = ModelNetworkPolicy.OverrideForTests(false);
        private readonly ModelDiscoveryService _service;
        public ModelDiscoveryCatalogStore Store { get; }
        public RecordingProvider Provider { get; } = new();
        public DateTime Clock { get; set; } = Now;
        public byte[] CacheBytes() => File.ReadAllBytes(Path.Combine(_root, ModelDiscoveryCatalogStore.FileName));

        public Rig()
        {
            Store = new ModelDiscoveryCatalogStore(_root);
            _service = new ModelDiscoveryService(Provider, Store, () => Clock) { GroupNoticeRoot = _root };
        }

        public Task<ModelDiscoveryRefreshResult> RefreshAsync(bool exact, CancellationToken caller = default,
            CancellationToken internet = default) => exact
            ? _service.RefreshExplicitAsync(new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = ["fixture/gguf"] }, caller, internet)
            : _service.RefreshAsync(caller, internet);

        public void Dispose()
        {
            _network.Dispose();
            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class RecordingProvider : IModelDiscoveryProvider, IExplicitModelDiscoveryProvider
    {
        public int Calls { get; private set; }
        public bool Offer { get; set; }
        public Func<CancellationToken, Task>? BeforeReply { get; set; }
        public async Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverAsync(CancellationToken cancellationToken)
        {
            Calls++;
            if (BeforeReply is { } wait) await wait(cancellationToken);
            return Offer ? [Candidate()] : [];
        }
        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverExplicitAsync(
            IReadOnlyList<string> repositoryIds, CancellationToken cancellationToken) => DiscoverAsync(cancellationToken);
    }
}
