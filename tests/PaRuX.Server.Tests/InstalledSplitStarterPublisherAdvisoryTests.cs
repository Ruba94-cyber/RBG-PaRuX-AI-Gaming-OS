using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class InstalledSplitStarterPublisherAdvisoryTests : IDisposable
{
    private const string Repo = "fixture/neutral-chat";
    private const string Stable = "known-chat-7b.Q4_K_M.gguf";
    private const string First = "llama-8b.Q4_K_M-00001-of-00002.gguf";
    private const string Last = "llama-8b.Q4_K_M-00002-of-00002.gguf";
    private const string License = "mit";
    private static readonly string Revision = new('b', 40);
    private static readonly DateTime Now = new(2026, 12, 21, 2, 0, 0, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "fixture-parux-split-starter-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("uncensored", true)]
    [InlineData("non-chat-pipeline", true)]
    [InlineData("next-eligible-local", true)]
    [InlineData("standard", false)]
    [InlineData("mixed-scope", false)]
    [InlineData("later-publisher-digest", false)]
    [InlineData("later-record-write-stamp", false)]
    [InlineData("later-record-size", false)]
    [InlineData("later-record-missing", false)]
    [InlineData("other-license", false)]
    [InlineData("flat-alias", false)]
    [InlineData("fresh-ignored-alias", false)]
    [InlineData("case-alias", false)]
    [InlineData("stale", false)]
    [InlineData("newer-revision", false)]
    [InlineData("different-observation", false)]
    [InlineData("non-utc-part", false)]
    [InlineData("ignored-part", false)]
    [InlineData("unverified-public-scope", false)]
    [InlineData("replacement-inventory-row", false)]
    [InlineData("assigned", false)]
    public void Whole_fresh_recorded_evidence_can_only_veto_automatic_Standard_setup(string scenario, bool veto)
    {
        Directory.CreateDirectory(_root);
        ModelDiscoveryCandidate first = WritePart(First, [1, 2, 3]);
        ModelDiscoveryCandidate last = WritePart(Last, [4, 5, 6, 7], saveRecord: scenario != "later-record-missing");
        using var scope = ModelDownloadService.UseModelsDirectoryForTests(_root);
        ModelDownloadService.ImportRepoIdsForBackup(new() { [First] = Repo, [Last] = Repo }, _root);
        if (scenario == "next-eligible-local")
        {
            File.WriteAllBytes(Path.Combine(_root, Stable), [4, 2]);
            File.SetLastWriteTimeUtc(Path.Combine(_root, Stable), Now.AddHours(-1));
        }

        string lastPath = Path.Combine(_root, Last);
        if (scenario == "later-record-write-stamp") File.SetLastWriteTimeUtc(lastPath, Now.AddMinutes(-4));
        if (scenario == "later-record-size")
        {
            DateTime stamp = File.GetLastWriteTimeUtc(lastPath);
            File.WriteAllBytes(lastPath, [1, 2, 3, 4, 5]);
            File.SetLastWriteTimeUtc(lastPath, stamp);
        }
        foreach (var row in new[] { first, last })
        {
            row.DeclaredTags = scenario is "standard" or "non-chat-pipeline" ? ["text-generation"] : ["uncensored"];
            row.DeclaredPipelineTag = scenario == "non-chat-pipeline" ? "feature-extraction" : "text-generation";
            if (scenario is "stale" or "newer-revision") row.LastSeenUtc = Now.AddHours(scenario == "stale" ? -25 : -1);
        }

        if (scenario == "mixed-scope") last.DeclaredTags = ["text-generation"];
        if (scenario == "later-publisher-digest") last.DeclaredSha256 = new('d', 64);
        if (scenario == "other-license") last.DeclaredLicense = "apache-2.0";
        if (scenario == "different-observation") last.LastSeenUtc = Now.AddMinutes(-1);
        if (scenario == "non-utc-part") last.LastSeenUtc = DateTime.SpecifyKind(Now, DateTimeKind.Unspecified);
        if (scenario == "ignored-part") last.Disposition = "ignored";
        if (scenario == "unverified-public-scope") last.PublicUngatedVerified = false;
        var publisher = new List<ModelDiscoveryCandidate> { first, last };
        if (scenario is "flat-alias" or "fresh-ignored-alias")
        {
            var alias = MakeRow("other/" + Last, Revision, last.DeclaredSha256!, last.DeclaredSizeBytes!.Value);
            if (scenario == "fresh-ignored-alias") alias.Disposition = "ignored";
            publisher.Add(alias);
        }
        if (scenario == "case-alias")
            publisher.Add(MakeRow(last.RepoFilePath.ToUpperInvariant(), Revision, last.DeclaredSha256!, last.DeclaredSizeBytes!.Value));
        if (scenario == "newer-revision")
            publisher.Add(MakeRow(last.RepoFilePath, new('e', 40), last.DeclaredSha256!, last.DeclaredSizeBytes!.Value));

        using var noNetwork = new HttpClient(new InertHandler());
        var service = new ModelDownloadService(noNetwork, noNetwork);
        var inventory = service.ListManagedModelsForStarterAdvice(out var captured);
        var exact = Assert.Single(inventory.Where(model => model.FileName == First));
        Assert.True(exact.SplitSet!.Complete);
        Assert.Equal(2, exact.SplitSet.PartFileNames.Count);
        Assert.Null(exact.SplitSet.UpdateReviewFingerprint); // The private roster is not a wire field.
        Assert.Equal(scenario is not ("later-record-missing" or "later-record-write-stamp" or "later-record-size"),
            captured.ContainsKey(exact));
        Assert.DoesNotContain("publisherPath", JsonSerializer.Serialize(exact.SplitSet));
        if (scenario == "replacement-inventory-row") inventory = service.ListManagedModels();

        FirstModelAdvice Advise(bool discovery) => FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            DiscoveryFirst = discovery, Clock = new FixtureClock(), LocalModels = inventory,
            RecordedInstalledSplitAdvice = captured, Catalog = [],
            Status = new RuntimeManagerStatus { RamTotalBytes = 16L * 1024 * 1024 * 1024 },
            Inventory = new GpuInventoryStatus { Available = true, Source = "fixture-no-gpu" },
            DiscoveryCatalog = new ModelDiscoveryCatalog { Candidates = publisher, LastSuccessUtc = Now },
            AssignedRolesByPath = scenario == "assigned" ? new Dictionary<string, string> { [exact.FilePath] = "standard" } : null,
            OfflineMode = true
        });
        var advice = Advise(true);
        var split = Assert.Single(advice.Candidates.Where(row => row.IsInstalled
            && row.Model.Id == "local:" + Path.GetFileNameWithoutExtension(First)));
        Assert.Equal(ModelContentProfileIds.Standard, split.Model.ContentProfileId);
        Assert.Equal(!veto, FirstModelStarterEligibility.CanRecommend(split));
        Assert.False(split.HasComparableBenchmark);
        if (scenario == "next-eligible-local") Assert.Equal("local:" + Path.GetFileNameWithoutExtension(Stable), advice.RecommendedId);
        else Assert.Equal(veto ? null : split.Model.Id, advice.RecommendedId);
        if (veto) Assert.Contains("recorded publisher metadata", split.Reason, StringComparison.Ordinal);
        Assert.True(FirstModelStarterEligibility.CanRecommend(Assert.Single(Advise(false).Candidates
            .Where(row => row.Model.Id == split.Model.Id))));
    }

    [Fact]
    public void The_advisory_collector_never_enables_incomplete_split_inventory()
    {
        Directory.CreateDirectory(_root);
        WritePart(First, [1, 2, 3]);
        using var scope = ModelDownloadService.UseModelsDirectoryForTests(_root);
        using var noNetwork = new HttpClient(new InertHandler());
        var service = new ModelDownloadService(noNetwork, noNetwork);
        Assert.Empty(service.ListManagedModelsForStarterAdvice(out var captured));
        Assert.Empty(captured);
        Assert.False(Assert.Single(service.ListManagedLibrary()).SplitSet!.Complete);
    }

    private ModelDiscoveryCandidate WritePart(string name, byte[] bytes, bool saveRecord = true)
    {
        string path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        File.SetLastWriteTimeUtc(path, Now.AddHours(-2));
        string digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var row = MakeRow("weights/" + name, Revision, digest, bytes.Length);
        if (saveRecord)
        {
            ModelDownloadProvenanceManifestStore.Upsert(_root, name, new()
            {
                RepoId = Repo, Revision = Revision, RepoFilePath = row.RepoFilePath, PinnedSourceUrl = row.PinnedUrl,
                ModelCardUrl = $"https://huggingface.co/{Repo}/tree/{Revision}", SizeBytes = bytes.Length,
                FileLastWriteUtc = File.GetLastWriteTimeUtc(path), CompletedUtc = Now.AddHours(-2), MetadataObservedUtc = Now.AddHours(-2),
                LicenseMetadataStatus = ModelLicenseMetadataStatus.Declared, PublisherDeclaredLicense = License,
                IntegrityStatus = "verified", ExpectedSha256 = digest, ComputedSha256 = digest
            });
        }
        return row;
    }

    private static ModelDiscoveryCandidate MakeRow(string path, string revision, string digest, long size) => new()
    {
        Key = ModelDiscoveryIdentity.Key(Repo, revision, path), RepoId = Repo, Revision = revision,
        RepoFilePath = path, PinnedUrl = ModelDiscoveryIdentity.PinnedUrl(Repo, revision, path),
        DeclaredSha256 = digest, DeclaredSizeBytes = size, DeclaredLicense = License,
        PublicUngatedVerified = true, FirstSeenUtc = Now.AddHours(-3), LastSeenUtc = Now
    };

    private sealed class FixtureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class InertHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The read-only first advice fixture never contacts a publisher.");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }
}
