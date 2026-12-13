using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>The per-PC quantisation choice must work for any repository from its real file listing, not only hand-listed entries.</summary>
public sealed class AnyModelQuantChoiceTests
{
    private const long Gb = 1024L * 1024 * 1024;

    // A dense 24B repository: bytes per quantisation roughly as published.
    private static readonly (string Quant, double Gib)[] Dense24B =
    {
        ("Q2_K", 8.9), ("Q3_K_M", 11.5), ("IQ4_XS", 12.8), ("Q4_K_M", 14.3), ("Q5_K_M", 16.8), ("Q6_K", 19.3), ("Q8_0", 25.0)
    };

    private static ModelDiscoveryCandidate File(string repo, string path, long size, string? sha = null) => new()
    {
        Key = repo + "/" + path, RepoId = repo, Revision = new string('d', 40), RepoFilePath = path, DeclaredSizeBytes = size,
        DeclaredSha256 = sha, DiscoveryCohorts = new List<string> { "new" }
    };

    private static List<ModelDiscoveryCandidate> DenseRepo() =>
        Dense24B.Select(x => File("org/Brand-New-24B-GGUF", $"Brand-New-24B.{x.Quant}.gguf", (long)(x.Gib * Gb))).ToList();

    private static GpuInventoryStatus Gpu(long vramGb) => new()
    {
        Available = true, Source = "test",
        Adapters = { new GpuAdapterStatus { Name = "Test GPU", VendorId = 0x10DE, DedicatedVideoMemoryBytes = vramGb * Gb } },
        TotalDedicatedVideoMemoryBytes = vramGb * Gb, LargestDedicatedVideoMemoryBytes = vramGb * Gb
    };

    private static FirstModelCandidate Pick(List<ModelDiscoveryCandidate> files, long vramGb, long ramGb)
    {
        FirstModelAdvice advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus { RamTotalBytes = ramGb * Gb },
            Inventory = vramGb == 0
                ? new GpuInventoryStatus { Available = true, Source = "test-no-gpu" }
                : Gpu(vramGb),
            DiscoveryCatalog = new ModelDiscoveryCatalog { Candidates = files }
        });
        return Assert.Single(advice.Candidates, c => c.Model.HuggingFaceRepoId == files[0].RepoId);
    }

    [Fact]
    public void A_repository_never_seen_before_is_sized_for_the_detected_hardware()
    {
        long small = Pick(DenseRepo(), 12, 32).Model.EstimatedSizeBytes;
        long large = Pick(DenseRepo(), 24, 64).Model.EstimatedSizeBytes;
        Assert.True(small < large, $"12 GB GPU {small} vs 24 GB GPU {large}");
        FirstModelCandidate big = Pick(DenseRepo(), 24, 64);
        Assert.NotNull(big.Model.ChosenQuant);
        Assert.Contains(big.Model.ChosenQuant!, big.Model.Title, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dense_repository_never_gets_a_2_bit_file_when_a_4_bit_one_fits()
    {
        FirstModelCandidate c = Pick(DenseRepo(), 16, 32);
        Assert.NotEqual("Q2_K", c.Model.ChosenQuant);
        Assert.NotEqual("Q3_K_M", c.Model.ChosenQuant);
    }

    [Fact]
    public void A_repository_named_with_active_parameters_is_treated_as_a_mixture_of_experts()
    {
        var files = Dense24B.Select(x => File("org/Fresh-60B-A6B-GGUF", $"Fresh.{x.Quant}.gguf", (long)(x.Gib * 2.4 * Gb))).ToList();
        FirstModelCandidate c = Pick(files, 16, 32);
        Assert.True(c.Model.MixtureOfExperts);
    }

    [Fact]
    public void A_catalog_model_gets_the_same_choice_from_the_live_listing_without_a_hand_written_list()
    {
        RecommendedModel entry = RecommendedModelsService.List.First(m => m.QuantVariants.Count == 0 && m.RequiredBackend == "text"
            && !m.IsFixedEngineModel && !string.IsNullOrWhiteSpace(m.HuggingFaceRepoId));
        var files = Dense24B.Select(x => File(entry.HuggingFaceRepoId, $"m.{x.Quant}.gguf", (long)(x.Gib * Gb))).ToList();
        FirstModelAdvice advice = FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus { RamTotalBytes = 64 * Gb },
            Inventory = Gpu(24),
            DiscoveryCatalog = new ModelDiscoveryCatalog { Candidates = files }
        });
        FirstModelCandidate c = advice.Candidates.First(x => x.Model.Id == entry.Id);
        Assert.Equal(7, c.Model.QuantVariants.Count);
        Assert.NotNull(c.Model.ChosenQuant);
        Assert.Equal(entry.QuantVariants.Count, 0);                 // the shared catalog entry itself is never mutated
    }

    [Fact]
    public void A_repeated_shard_in_three_sets_does_not_reduce_the_published_fit_size()
    {
        string shared = new('a', 64);
        var entries = new List<GgufSplitSetGrouper.Entry>();
        foreach ((string quant, long weights, string hash) in new[] { ("IQ2_M", 14 * Gb, "1"), ("IQ3_XXS", 16 * Gb, "2"), ("Q3_K_XL", 18 * Gb, "3") })
        {
            entries.Add(new($"UD-{quant}/M-UD-{quant}-00001-of-00002.gguf", weights, new string(hash[0], 64)));
            entries.Add(new($"UD-{quant}/M-UD-{quant}-00002-of-00002.gguf", 11 * Gb, shared));
        }
        List<RecommendedModelQuantVariant> variants = QuantVariantBuilder.FromListing(entries);
        Assert.Equal(3, variants.Count);
        Assert.All(variants, v => Assert.Equal(0L, v.OnDemandBytes));
        Assert.Equal(25 * Gb, variants.Single(v => v.Label == "IQ2_M").TotalBytes);
        Assert.Equal(27 * Gb, variants.Single(v => v.Label == "IQ3_XXS").TotalBytes);
        Assert.Equal(29 * Gb, variants.Single(v => v.Label == "Q3_K_XL").TotalBytes);
    }

    [Fact]
    public void An_incomplete_split_set_is_never_offered()
    {
        var entries = new List<GgufSplitSetGrouper.Entry>
        {
            new("Q4/M-Q4_K_M-00001-of-00003.gguf", 10 * Gb, null), new("Q4/M-Q4_K_M-00003-of-00003.gguf", 10 * Gb, null),
            new("M.Q8_0.gguf", 20 * Gb, null)
        };
        Assert.Equal("Q8_0", Assert.Single(QuantVariantBuilder.FromListing(entries)).Label);
    }
}
