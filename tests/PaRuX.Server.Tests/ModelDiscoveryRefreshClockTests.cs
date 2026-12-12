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

    private static ModelDiscoveryCandidate Candidate()
    {
        const string repo = "fixture/gguf";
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

        public Rig()
        {
            Store = new ModelDiscoveryCatalogStore(_root);
            _service = new ModelDiscoveryService(Provider, Store, () => Now) { GroupNoticeRoot = _root };
        }

        public Task<ModelDiscoveryRefreshResult> RefreshAsync(bool exact) => exact
            ? _service.RefreshExplicitAsync(new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = ["fixture/gguf"] }, default)
            : _service.RefreshAsync(default);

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
        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<ModelDiscoveryCandidate>>(Offer ? [Candidate()] : []);
        }
        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverExplicitAsync(
            IReadOnlyList<string> repositoryIds, CancellationToken cancellationToken) => DiscoverAsync(cancellationToken);
    }
}
