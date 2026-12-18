using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoveryExplicitCapacityTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "parux-explicit-" + Guid.NewGuid().ToString("N"));
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exact_lookup_can_replace_its_own_rows_but_cannot_evict_other_repositories(bool replaceOwnRow)
    {
        var store = new ModelDiscoveryCatalogStore(_directory);
        var rows = Enumerable.Range(0, ModelDiscoveryCatalogStore.MaximumCandidates)
            .Select(i => Candidate("org/model-" + i, 'a', Now.AddDays(-1))).ToList();
        string target = replaceOwnRow ? rows[^1].RepoId : "org/new-target";
        // Make an unrelated row the natural eviction victim of the broad retention order.
        rows[0].FirstSeenUtc = rows[0].LastSeenUtc = Now.AddDays(-4);
        var initialKeys = rows.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        store.Save(new ModelDiscoveryCatalog { Candidates = rows, LastSuccessUtc = Now.AddDays(-1) });
        ModelDiscoveryCandidate fresh = Candidate(target, 'b', Now);
        var service = new ModelDiscoveryService(new FixtureProvider(fresh), store, () => Now);

        ModelDiscoveryRefreshResult result = await service.RefreshExplicitAsync(
            new ModelDiscoveryExplicitRefreshRequest { RepositoryIds = [target] }, CancellationToken.None);

        ModelDiscoveryCatalog saved = store.Load();
        Assert.Equal(ModelDiscoveryCatalogStore.MaximumCandidates, saved.Candidates.Count);
        if (replaceOwnRow)
        {
            Assert.Equal("refreshed", result.Outcome);
            Assert.Contains(saved.Candidates, row => row.Key == fresh.Key);
            Assert.DoesNotContain(saved.Candidates, row => row.Key == rows[^1].Key);
            Assert.True(rows.Take(rows.Count - 1).All(old => saved.Candidates.Any(row => row.Key == old.Key)));
        }
        else
        {
            Assert.Equal("failed", result.Outcome);
            Assert.Equal("catalogue_capacity_limited", saved.LastErrorCode);
            Assert.Equal(Now.AddDays(-1), saved.LastSuccessUtc);
            Assert.True(initialKeys.SetEquals(saved.Candidates.Select(row => row.Key)));
        }
    }

    private static ModelDiscoveryCandidate Candidate(string repository, char revisionSeed, DateTime observed)
    {
        string revision = new(revisionSeed, 40);
        const string file = "model.gguf";
        return new ModelDiscoveryCandidate
        {
            Key = ModelDiscoveryIdentity.Key(repository, revision, file),
            RepoId = repository,
            Revision = revision,
            RepoFilePath = file,
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repository, revision, file),
            FirstSeenUtc = observed,
            LastSeenUtc = observed
        };
    }

    private sealed class FixtureProvider(ModelDiscoveryCandidate candidate)
        : IModelDiscoveryProvider, IExplicitModelDiscoveryProvider
    {
        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverAsync(CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The broad feed was not requested.");

        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverExplicitAsync(
            IReadOnlyList<string> repositoryIds, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<ModelDiscoveryCandidate>>([candidate]);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }
}
