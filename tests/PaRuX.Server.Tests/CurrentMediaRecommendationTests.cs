using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CurrentMediaRecommendationTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc);
    private static readonly MediaHardware Pc = new(16L << 30, 32L << 30);
    private static readonly Dictionary<string, string> Workflow = new() { ["image"] = "z-image" };

    private static MediaDiscoveredCandidate Candidate(string name = "fixture-fp16.safetensors")
    {
        string repo = "fixture/current-image";
        string revision = new('a', 40);
        return new MediaDiscoveredCandidate
        {
            RepoId = repo, Revision = revision, Path = "weights/" + name, FileName = name,
            Key = MediaDiscoveredCandidate.MakeKey(repo, revision, "weights/" + name),
            RegistryFamilyId = "z-image", Capability = ModelCapabilityIds.ImageGenerate,
            Lane = "standard", Precision = "fp16", SizeBytes = 1L << 30, Sha256 = new('b', 64),
            License = "apache-2.0", ParametersBillion = 3, LastSeenUtc = Now, FirstSeenUtc = Now
        };
    }

    private static MediaCatalogue Catalogue(params MediaDiscoveredCandidate[] row) =>
        MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, new MediaDiscoveryCatalog { Candidates = row.ToList() }, MediaCompanionRegistry.Shipped);

    [Fact]
    public void Fresh_same_workflow_publisher_listing_supplies_the_exact_alternative()
    {
        var row = Candidate();
        var result = RecommendedCheckpointsService.ForCurrentDiscovery(Catalogue(row), Now, Pc, new HashSet<string>(), Workflow);
        var chosen = Assert.Single(result);
        Assert.Equal(row.FileName, chosen.FileName);
        Assert.Equal(row.Revision, chosen.Revision);
        Assert.Equal(row.Sha256, chosen.Sha256);
        Assert.Equal(row.SizeBytes, chosen.EstimatedSizeBytes);
        Assert.Contains("2026-12-08", chosen.Description, StringComparison.Ordinal);
        Assert.EndsWith("/" + row.Revision + "/" + row.Path, chosen.DownloadUrl, StringComparison.Ordinal);
    }

    [Fact]
    public void Old_unverified_installed_and_incompatible_candidates_never_fall_back_to_the_legacy_list()
    {
        var stale = Candidate();
        stale.LastSeenUtc = Now.AddMinutes(-60);
        var unhashed = Candidate("missing-hash.safetensors");
        unhashed.Sha256 = null;
        var installed = Candidate("installed-fp16.safetensors");
        var catalogue = Catalogue(stale, unhashed, installed);
        Assert.Empty(RecommendedCheckpointsService.ForCurrentDiscovery(catalogue, Now, Pc,
            new HashSet<string> { installed.FileName }, Workflow));
        Assert.Empty(RecommendedCheckpointsService.ForCurrentDiscovery(Catalogue(Candidate()), Now, new MediaHardware(null, null),
            new HashSet<string>(), Workflow));
        Assert.Empty(RecommendedCheckpointsService.ForCurrentDiscovery(Catalogue(Candidate()), Now, Pc, new HashSet<string>(),
            new Dictionary<string, string> { ["image"] = "other-workflow" }));
    }

    [Theory]
    [InlineData("weights-fp16.safetensors", "")]
    [InlineData("weights-fp16.safetensors", "other (custom terms)")]
    [InlineData("weights-mlx.safetensors", "apache-2.0")]
    [InlineData("weights-q4_k_m.gguf", "apache-2.0")]
    public void The_simple_swap_never_offers_unclear_terms_or_a_different_loader(string file, string license)
    {
        var row = Candidate(file);
        row.License = license;
        Assert.Empty(RecommendedCheckpointsService.ForCurrentDiscovery(Catalogue(row), Now, Pc,
            new HashSet<string>(), Workflow));
    }
}
