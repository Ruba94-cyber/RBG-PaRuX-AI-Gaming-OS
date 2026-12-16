using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class UnavailableModelCohortHistoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-unavailable-cohorts-").FullName;
    private static readonly DateTime First = new(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("repeat unavailable")]
    [InlineData("feed recovers with no row")]
    [InlineData("explicit lookup clears")]
    [InlineData("source superseded")]
    [InlineData("exact observation recovered")]
    [InlineData("user ignores")]
    public async Task Unavailable_feed_history_survives_reload_without_granting_current_eligibility(string next)
    {
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        var store = new ModelDiscoveryCatalogStore(_root);
        var trending = Row("fixture/trend", 'a', "trending", "recently_updated");
        var popular = Row("fixture/pop", 'b', "popular");
        var provider = new Provider { Rows = [trending, popular] };
        DateTime now = First;
        var service = new ModelDiscoveryService(provider, store, () => now) { GroupNoticeRoot = _root };
        Assert.Equal("refreshed", (await service.RefreshAsync(default)).Outcome);

        now = now.AddMinutes(10);
        provider.Rows = Partial(Row("fixture/pop", 'b', "popular"));
        var refresh = await service.RefreshAsync(default);
        Assert.Equal(new[] { "trending" }, refresh.UnavailableCohorts);
        ModelDiscoveryCatalog stored = new ModelDiscoveryCatalogStore(_root).Load();
        var history = Assert.Single(ModelCandidatePaging.ReadHistorical(stored, "trend", ModelCohortFilter.Trending, now));
        Assert.Equal((trending.RepoId, trending.RepoFilePath, trending.Revision, First),
            (history.Repository, history.FilePath, history.Revision, history.ObservedUtc));
        Assert.Equal(new[] { "trending" }, history.Cohorts);
        Assert.Empty(ModelCandidatePaging.ReadHistorical(stored, "", ModelCohortFilter.Updated, now));
        Assert.Empty(new ModelCandidatePaging().Build(stored.Candidates, "", ModelCohortFilter.Trending).Items);
        Assert.Equal(popular.Key, Assert.Single(new ModelCandidatePaging().Build(stored.Candidates, "", ModelCohortFilter.All).Items).Key);
        ModelDiscoveryCandidate retired = stored.Candidates.Single(item => item.Key == trending.Key);
        Assert.False(retired.NoticePending);
        Assert.Equal("stale", retired.Disposition);
        int providerCalls = provider.Calls;
        using (ModelNetworkPolicy.OverrideForTests(true))
        {
            Assert.Equal("offline", (await service.RefreshAsync(default)).Outcome);
            Assert.Equal(First, Assert.Single(ModelCandidatePaging.ReadHistorical(service.GetCatalog(), "", ModelCohortFilter.All, now)).ObservedUtc);
        }
        Assert.Equal(providerCalls, provider.Calls);

        now = now.AddMinutes(10);
        provider.Rows = next switch
        {
            "source superseded" => Partial(Row("Fixture/Trend", 'c', "popular")),
            "exact observation recovered" => [Row("fixture/trend", 'a', "trending"), Row("fixture/pop", 'b', "popular")],
            "feed recovers with no row" => [Row("fixture/pop", 'b', "popular")],
            _ => Partial(Row("fixture/pop", 'b', "popular"))
        };
        if (next == "user ignores") Assert.True(await service.IgnoreAsync(trending.Key, default));
        else if (next == "explicit lookup clears")
        {
            provider.Rows = [];
            Assert.Equal("refreshed", (await service.RefreshExplicitAsync(new() { RepositoryIds = [trending.RepoId] }, default)).Outcome);
        }
        else Assert.Equal("refreshed", (await service.RefreshAsync(default)).Outcome);
        stored = store.Load();
        var latest = ModelCandidatePaging.ReadHistorical(stored, "", ModelCohortFilter.Trending, now);
        if (next == "repeat unavailable") Assert.Equal(First, Assert.Single(latest).ObservedUtc);
        else Assert.Empty(latest);
        if (next == "exact observation recovered")
            Assert.Equal(trending.Key, Assert.Single(new ModelCandidatePaging().Build(stored.Candidates, "", ModelCohortFilter.Trending).Items).Key);
    }

    [Theory]
    [InlineData("current row")]
    [InlineData("unknown label")]
    [InlineData("different prior cohort")]
    [InlineData("duplicate label")]
    [InlineData("unconfirmed public repository")]
    [InlineData("other lane")]
    [InlineData("missing licence")]
    [InlineData("unreviewed licence")]
    [InlineData("missing size")]
    [InlineData("missing digest")]
    [InlineData("noncanonical digest")]
    [InlineData("older marker without observation")]
    [InlineData("observation newer than its catalogue")]
    public void Persisted_history_refuses_invalid_labels_or_missing_exact_publisher_evidence(string scenario)
    {
        var row = Row("fixture/trend", 'a', "trending");
        row.FirstSeenUtc = row.LastSeenUtc = First;
        row.Disposition = scenario == "current row" ? "active" : "stale";
        row.UnavailableCohortHistory = scenario switch
        {
            "unknown label" => ["other"],
            "different prior cohort" => ["new"],
            "duplicate label" => ["trending", "trending"],
            _ => ["trending"]
        };
        switch (scenario)
        {
            case "unconfirmed public repository": row.PublicUngatedVerified = false; break;
            case "other lane": row.DeclaredTags = ["uncensored"]; break;
            case "missing licence": row.DeclaredLicense = null; break;
            case "unreviewed licence": row.DeclaredLicense = "requires-review"; break;
            case "missing size": row.DeclaredSizeBytes = null; break;
            case "missing digest": row.DeclaredSha256 = null; break;
            case "noncanonical digest": row.DeclaredSha256 = new('A', 64); break;
            case "older marker without observation": row.FirstSeenUtc = row.LastSeenUtc = DateTime.UnixEpoch; break;
            case "observation newer than its catalogue": row.LastSeenUtc = First.AddSeconds(1); break;
        }
        var catalog = new ModelDiscoveryCatalog { LastSuccessUtc = First, Candidates = [row] };
        var store = new ModelDiscoveryCatalogStore(_root);
        Assert.Throws<InvalidDataException>(() => store.Save(catalog));

        string path = Path.Combine(_root, ModelDiscoveryCatalogStore.FileName);
        string imported = System.Text.Json.JsonSerializer.Serialize(catalog,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        File.WriteAllText(path, imported);
        Assert.Throws<InvalidDataException>(() => store.Load());
        Assert.Equal(imported, File.ReadAllText(path));
    }

    [Fact]
    public async Task Provider_cannot_set_history_and_unreviewed_variants_never_become_historical()
    {
        using var online = ModelNetworkPolicy.OverrideForTests(false);
        var unknown = Row("fixture/needs-review", 'a', "trending");
        unknown.DeclaredLicense = null;
        unknown.UnavailableCohortHistory = ["trending"];
        var uncensored = Row("fixture/uncensored", 'b', "trending");
        var missingHash = Row("fixture/missing-hash", 'c', "trending");
        missingHash.DeclaredSha256 = null;
        var provider = new Provider { Rows = [unknown, uncensored, missingHash] };
        DateTime now = First;
        var service = new ModelDiscoveryService(provider, new ModelDiscoveryCatalogStore(_root), () => now) { GroupNoticeRoot = _root };
        Assert.Equal("refreshed", (await service.RefreshAsync(default)).Outcome);
        Assert.All(service.GetCatalog().Candidates, item => Assert.Null(item.UnavailableCohortHistory));
        now = now.AddMinutes(10);
        provider.Rows = Partial(Row("fixture/pop", 'd', "popular"));
        Assert.Equal("refreshed", (await service.RefreshAsync(default)).Outcome);
        Assert.Empty(ModelCandidatePaging.ReadHistorical(service.GetCatalog(), "", ModelCohortFilter.All, now));
    }

    [Fact]
    public void Historical_projection_is_bounded_and_detached_from_candidates_and_active_sources()
    {
        var rows = Enumerable.Range(0, 16).Select(i =>
        {
            var row = Row("fixture/trend-" + i, 'a', "trending");
            row.Disposition = "stale";
            row.FirstSeenUtc = row.LastSeenUtc = First.AddMinutes(i);
            row.UnavailableCohortHistory = ["trending"];
            return row;
        }).ToList();
        rows.Add(Row("FIXTURE/TREND-15", 'b', "popular"));
        var catalog = new ModelDiscoveryCatalog
        {
            Candidates = rows, LastSuccessUtc = First.AddHours(1)
        };
        var history = ModelCandidatePaging.ReadHistorical(catalog, "", ModelCohortFilter.All, First.AddHours(2));
        Assert.Equal(ModelCandidatePaging.HistoricalLimit, history.Count);
        Assert.Equal("fixture/trend-14", history[0].Repository);
        Assert.DoesNotContain(history, item => item.Repository == "fixture/trend-15");
        rows[14].RepoId = "fixture/different";
        rows[14].UnavailableCohortHistory!.Clear();
        Assert.Equal("fixture/trend-14", history[0].Repository);
        Assert.Equal(new[] { "trending" }, history[0].Cohorts);
        Assert.Empty(ModelCandidatePaging.ReadHistorical(catalog, "", ModelCohortFilter.All, First));
    }

    [Fact]
    public void Desktop_renders_history_outside_the_current_candidates_and_without_actions()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = source.IndexOf("IReadOnlyList<ModelCandidatePaging.HistoricalObservation> history", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string history = source[start..source.IndexOf("if (activeCandidates.Length == 0)", start, StringComparison.Ordinal)];
        Assert.Contains("!_catalogStale && !CorporateMode.IsActive", history);
        Assert.Contains("Earlier observations from unavailable feeds (read-only", history);
        Assert.Contains("observation.ObservedUtc.ToString", history);
        Assert.DoesNotContain("new Button", history);
        Assert.DoesNotContain(".Click", history);
        Assert.DoesNotContain("Download", history);
        Assert.DoesNotContain("TryGetShortlist", history);
    }

    private static BoundedModelDiscoveryBatch Partial(ModelDiscoveryCandidate row) =>
        new([row], capacityLimited: false, unavailableCohorts: ["trending"]);

    private static ModelDiscoveryCandidate Row(string repository, char revisionDigit, params string[] feeds)
    {
        string revision = new(revisionDigit, 40);
        const string path = "model-Q4_K_M.gguf";
        return new()
        {
            RepoId = repository, Revision = revision, RepoFilePath = path,
            Key = ModelDiscoveryIdentity.Key(repository, revision, path),
            PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(repository, revision, path),
            PublicUngatedVerified = true, DeclaredLicense = "apache-2.0",
            DeclaredSha256 = new('a', 64), DeclaredSizeBytes = 100,
            DiscoveryCohorts = new(feeds)
        };
    }

    private sealed class Provider : IModelDiscoveryProvider, IExplicitModelDiscoveryProvider
    {
        public IReadOnlyList<ModelDiscoveryCandidate> Rows { get; set; } = [];
        public int Calls { get; private set; }
        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverAsync(CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Rows);
        }
        public Task<IReadOnlyList<ModelDiscoveryCandidate>> DiscoverExplicitAsync(IReadOnlyList<string> repositoryIds,
            CancellationToken cancellationToken) => DiscoverAsync(cancellationToken);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
