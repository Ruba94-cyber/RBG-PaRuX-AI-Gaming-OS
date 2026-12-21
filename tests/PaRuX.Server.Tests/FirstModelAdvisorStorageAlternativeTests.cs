using System.Net;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Inert public metadata, an actual bounded discovery pass and the ordinary setup advisor. No model bytes.</summary>
public sealed class FirstModelAdvisorStorageAlternativeTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private static readonly DateTime Now = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);
    private static readonly string Revision = new('a', 40);
    private const string Repo = "fixture/llama-8b-GGUF";
    private const string SmallFirst = "q4/llama-8b.Q4_K_M-00001-of-00002.gguf";
    private const string SmallSecond = "q4/llama-8b.Q4_K_M-00002-of-00002.gguf";
    private const string LargeFirst = "q5/llama-8b.Q5_K_M-00001-of-00002.gguf";
    private const string LargeSecond = "q5/llama-8b.Q5_K_M-00002-of-00002.gguf";

    [Theory]
    [InlineData(8, 80, "Q4_K_M", "ok", true)]
    [InlineData(80, 8, "Q4_K_M", "tight", true)]
    [InlineData(7, 7, "Q4_K_M", "tight", true)]
    [InlineData(7, null, "Q4_K_M", "unknown", true)]
    [InlineData(10, 10, "Q5_K_M", "tight", true)]
    [InlineData(0, 80, "Q5_K_M", "quota_exceeded", false)]
    [InlineData(80, 0, "Q5_K_M", "not_enough_space", false)]
    public async Task Current_guided_artifact_is_ranked_only_after_a_complete_set_fits_disk_and_quota(
        int quotaGiB, int? freeGiB, string quant, string expectedDisk, bool recommended)
    {
        ModelDiscoveryCatalog catalog = await ReadCatalogAsync(StandardRows());
        FirstModelAdvice advice = Advise(catalog, new()
        {
            QuotaHeadroomBytes = (long)quotaGiB * GiB,
            DestinationFreeBytes = freeGiB * GiB
        });
        var item = Assert.Single(advice.Candidates);
        Assert.Equal("live", advice.CatalogFreshness);
        Assert.Contains("RTX 5080", advice.HardwareSummary, StringComparison.Ordinal);
        Assert.Equal("FitsOnGpu", item.Suitability);
        Assert.Equal(quant, item.Model.ChosenQuant);
        Assert.Equal(expectedDisk, item.DiskStatus);
        Assert.Equal(2, item.Model.QuantVariants.Count);
        Assert.Equal(quant == "Q4_K_M" ? 7 * GiB : 10 * GiB, item.Model.EstimatedSizeBytes);
        Assert.Equal(Revision, item.Model.ProviderRevision);
        string[] paths = quant == "Q4_K_M" ? [SmallFirst, SmallSecond] : [LargeFirst, LargeSecond];
        long[] sizes = quant == "Q4_K_M" ? [3 * GiB, 4 * GiB] : [5 * GiB, 5 * GiB];
        Assert.Equal(paths, item.Model.ProviderFiles.Select(part => part.Path));
        Assert.Equal(sizes, item.Model.ProviderFiles.Select(part => part.SizeBytes));
        Assert.Equal(quant == "Q4_K_M" ? Digests('1', '2') : Digests('3', '4'),
            item.Model.ProviderFiles.Select(part => part.Sha256));
        Assert.False(item.HasComparableBenchmark);
        Assert.False(item.HasComparableQualityEvidence);
        Assert.Null(item.MeasuredTokensPerSecond);
        Assert.Equal(recommended ? item.Model.Id : null, advice.RecommendedId);
        Assert.Equal(recommended, FirstModelRecommendationPresenter.PickDiscoveryHints(advice, Now).Contains(item));
        Assert.Equal(recommended, AutoSetupModelPicker.RankedCandidates(advice, new(Now)).Contains(item));
    }

    [Fact]
    public async Task Unobserved_budget_keeps_the_existing_memory_ranking_but_legacy_quota_also_counts()
    {
        ModelDiscoveryCatalog catalog = await ReadCatalogAsync(StandardRows());
        FirstModelCandidate unknown = Assert.Single(Advise(catalog, null).Candidates);
        Assert.Equal("Q5_K_M", unknown.Model.ChosenQuant);
        Assert.Equal("unknown", unknown.DiskStatus);

        FirstModelAdvice legacy = Advise(catalog, new() { LimitBytes = 18 * GiB, UsedBytes = 11 * GiB });
        var item = Assert.Single(legacy.Candidates);
        Assert.Equal("Q4_K_M", item.Model.ChosenQuant);
        Assert.Equal("unknown", item.DiskStatus);
        Assert.Equal(item.Model.Id, legacy.RecommendedId);
    }

    [Theory]
    [InlineData("missing_shard")]
    [InlineData("unverified_shard")]
    [InlineData("alias_destination")]
    [InlineData("occupied_destination")]
    [InlineData("below_floor")]
    public async Task Budget_does_not_make_an_incomplete_disputed_occupied_or_below_floor_alternate_recommendable(string defect)
    {
        List<Part> rows = StandardRows();
        IReadOnlyList<ManagedModelInfo>? installed = null;
        switch (defect)
        {
            case "missing_shard": rows.RemoveAt(1); break;
            case "unverified_shard": rows[1] = rows[1] with { Digest = null }; break;
            case "alias_destination":
                rows.Add(rows[1] with { Path = "other/" + Path.GetFileName(SmallSecond), Digest = null });
                break;
            case "occupied_destination":
                installed = [new ManagedModelInfo { FileName = Path.GetFileName(SmallSecond), FilePath = "fixture.gguf" }];
                break;
            case "below_floor":
                rows[0] = rows[0] with { Path = SmallFirst.Replace("Q4_K_M", "Q2_K", StringComparison.Ordinal) };
                rows[1] = rows[1] with { Path = SmallSecond.Replace("Q4_K_M", "Q2_K", StringComparison.Ordinal) };
                break;
        }
        ModelDiscoveryCatalog catalog = await ReadCatalogAsync(rows);
        var advice = Advise(catalog, new() { QuotaHeadroomBytes = 8 * GiB }, installed);
        var item = Assert.Single(advice.Candidates, candidate => candidate.Model.SourceKind == "discovered");
        Assert.Equal("Q5_K_M", item.Model.ChosenQuant);
        Assert.Equal("quota_exceeded", item.DiskStatus);
        Assert.Equal(new[] { LargeFirst, LargeSecond }, item.Model.ProviderFiles.Select(part => part.Path));
        Assert.NotEqual(item.Model.Id, advice.RecommendedId);
        Assert.DoesNotContain(item, FirstModelRecommendationPresenter.PickDiscoveryHints(advice, Now));
        Assert.DoesNotContain(item, AutoSetupModelPicker.RankedCandidates(advice, new(Now)));
    }

    [Theory]
    [InlineData("older_alternate", false)]
    [InlineData("older_shared_shard", false)]
    [InlineData("fresh_but_runtime_blocked", true)]
    public async Task Cheaper_bytes_do_not_substitute_an_old_revision_or_unsupported_runtime(string variant, bool retainsExactPin)
    {
        ModelDiscoveryCatalog catalog = await ReadCatalogAsync(StandardRows(),
            architecture: variant == "fresh_but_runtime_blocked" ? "flint" : "llama");
        foreach (var row in catalog.Candidates)
        {
            if (variant == "older_alternate" && row.RepoFilePath.StartsWith("q4/", StringComparison.Ordinal))
            {
                row.Revision = new string('b', 40);
                row.LastSeenUtc = Now.AddMinutes(-1);
            }
            else if (variant == "older_shared_shard" && row.RepoFilePath == SmallSecond)
                row.LastSeenUtc = Now.AddMinutes(-1);
        }

        var advice = Advise(catalog, new() { QuotaHeadroomBytes = 8 * GiB });
        var item = Assert.Single(advice.Candidates);
        Assert.Null(advice.RecommendedId);
        Assert.Empty(FirstModelRecommendationPresenter.PickDiscoveryHints(advice, Now));
        Assert.Empty(AutoSetupModelPicker.RankedCandidates(advice, new(Now)));
        if (retainsExactPin)
        {
            Assert.Equal("Q4_K_M", item.Model.ChosenQuant);
            Assert.Equal("NeedsUserAction", item.RuntimeRequirementState);
            Assert.Equal(new[] { SmallFirst, SmallSecond }, item.Model.ProviderFiles.Select(part => part.Path));
        }
        else
        {
            Assert.Equal("Q5_K_M", item.Model.ChosenQuant);
            Assert.Equal("quota_exceeded", item.DiskStatus);
            Assert.Equal(new[] { LargeFirst, LargeSecond }, item.Model.ProviderFiles.Select(part => part.Path));
        }
    }

    [Fact]
    public async Task Changed_storage_or_one_changed_shard_never_substitutes_for_the_explicitly_reviewed_artifact()
    {
        ModelDiscoveryCatalog catalog = await ReadCatalogAsync(StandardRows());
        var reviewed = Advise(catalog, new() { DestinationFreeBytes = 10 * GiB, QuotaHeadroomBytes = 10 * GiB });
        var tight = Advise(catalog, new() { DestinationFreeBytes = 8 * GiB, QuotaHeadroomBytes = 8 * GiB });
        var old = Assert.Single(reviewed.Candidates).Model;
        var alternate = Assert.Single(tight.Candidates).Model;
        Assert.Equal(old.Id, alternate.Id); // same repository row, not the same reviewed artifact
        Assert.Equal("Q5_K_M", old.ChosenQuant);
        Assert.Equal("Q4_K_M", alternate.ChosenQuant);
        Assert.True(ModelHubSplitSetPresentation.IsCurrentDiscoveryRecommendation(reviewed, reviewed, old, new(Now)));
        Assert.False(ModelHubSplitSetPresentation.IsCurrentDiscoveryRecommendation(reviewed, tight, old, new(Now)));
        Assert.True(ModelHubSplitSetPresentation.IsCurrentDiscoveryRecommendation(tight, tight, alternate, new(Now)));

        var entries = catalog.Candidates.Select(row =>
            new GgufSplitSetGrouper.Entry(row.RepoFilePath, row.DeclaredSizeBytes ?? 0, row.DeclaredSha256)).ToList();
        var choice = Assert.Single(ModelDownloadPlanner.BuildQuantChoices(entries), c => c.Quantization == old.ChosenQuant);
        var plan = ModelDownloadPlanner.Plan(Repo, Revision, entries, choice.Quantization, textWeightsOnly: true);
        plan.SupportsExpectedPublisherFiles = true;
        plan.TextWeightsPublisherDeclaredLicense = old.DeclaredLicense;
        bool StillOffers(FirstModelAdvice latest) => AutoSetupModelPicker.CurrentAdviceStillOffersReviewedArtifact(
            latest, Repo, reviewed.DiscoveryLastSuccessUtc, old.ProviderObservedUtc, old.DeclaredLicense, choice, plan, new(Now));
        Assert.True(StillOffers(reviewed));
        Assert.False(StillOffers(tight));

        List<Part> changedSecond = StandardRows();
        changedSecond[3] = changedSecond[3] with { Digest = new string('5', 64) };
        var changed = Advise(await ReadCatalogAsync(changedSecond),
            new() { DestinationFreeBytes = 10 * GiB, QuotaHeadroomBytes = 10 * GiB });
        var changedPick = Assert.Single(changed.Candidates).Model;
        Assert.Equal(old.ChosenQuant, changedPick.ChosenQuant);
        Assert.Equal(old.ProviderRevision, changedPick.ProviderRevision);
        Assert.Equal(old.EstimatedSizeBytes, changedPick.EstimatedSizeBytes);
        Assert.Equal(old.ProviderFiles[0].Sha256, changedPick.ProviderFiles[0].Sha256);
        Assert.NotEqual(old.ProviderFiles[1].Sha256, changedPick.ProviderFiles[1].Sha256);
        Assert.False(StillOffers(changed));
    }

    private static string[] Digests(char a, char b) => [new(a, 64), new(b, 64)];

    private sealed record Part(string Path, long Size, string? Digest);

    private static List<Part> StandardRows() =>
    [
        new(SmallFirst, 3 * GiB, new('1', 64)), new(SmallSecond, 4 * GiB, new('2', 64)),
        new(LargeFirst, 5 * GiB, new('3', 64)), new(LargeSecond, 5 * GiB, new('4', 64))
    ];

    private static async Task<ModelDiscoveryCatalog> ReadCatalogAsync(List<Part> listing, string architecture = "llama")
    {
        var directory = Directory.CreateTempSubdirectory("parux-model-storage-fixture-");
        try
        {
            using var online = ModelNetworkPolicy.OverrideForTests(false);
            using var handler = new InertPublisher(listing, architecture);
            using var http = new HttpClient(handler);
            var store = new ModelDiscoveryCatalogStore(directory.FullName);
            var service = new ModelDiscoveryService(new HuggingFaceModelDiscoveryProvider(http), store, () => Now);
            Assert.Equal("refreshed", (await service.RefreshAsync(default)).Outcome);
            Assert.Equal(4, handler.FeedReads);
            Assert.Equal(1, handler.DetailReads);
            return store.Load();
        }
        finally { directory.Delete(recursive: true); }
    }

    private static FirstModelAdvice Advise(ModelDiscoveryCatalog catalog, AiStorageBudgetStatus? storage,
        IReadOnlyList<ManagedModelInfo>? installed = null) =>
        FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            DiscoveryFirst = true, DiscoveryCatalog = catalog, StorageBudget = storage,
            Clock = new FixtureClock(), LocalModels = installed,
            Status = new RuntimeManagerStatus { RamTotalBytes = 32 * GiB,
                Backends = [new RuntimeBackendStatus { Backend = "text-cuda", Installed = true }] },
            Inventory = new GpuInventoryStatus
            {
                Available = true, Source = "synthetic",
                Adapters = [new GpuAdapterStatus { Name = "NVIDIA GeForce RTX 5080", VendorId = 0x10de,
                    DedicatedVideoMemoryBytes = 16 * GiB }]
            }
        });

    private sealed class FixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class InertPublisher(List<Part> listing, string architecture) : HttpMessageHandler
    {
        public int FeedReads { get; private set; }
        public int DetailReads { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal(HttpMethod.Get, request.Method);
            Uri uri = Assert.IsType<Uri>(request.RequestUri);
            Assert.Equal("huggingface.co", uri.Host);
            string json;
            if (uri.AbsolutePath == "/api/models")
            {
                FeedReads++;
                json = JsonSerializer.Serialize(new[] { new { id = Repo, trendingScore = 14.2 } });
            }
            else
            {
                Assert.Equal("/api/models/" + Repo, uri.AbsolutePath);
                Assert.Contains("blobs=true", uri.Query);
                DetailReads++;
                json = JsonSerializer.Serialize(new
                {
                    id = Repo, sha = Revision, @private = false, gated = false, pipeline_tag = "text-generation",
                    tags = new[] { "gguf", "text-generation", "license:apache-2.0" },
                    cardData = new { license = "apache-2.0" },
                    gguf = new { architecture },
                    siblings = listing.Select(part => new
                        { rfilename = part.Path, size = part.Size, lfs = part.Digest is null ? null : new { size = part.Size, sha256 = part.Digest } })
                        .Select(file => file.lfs is null ? (object)new { file.rfilename, file.size } : file)
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
