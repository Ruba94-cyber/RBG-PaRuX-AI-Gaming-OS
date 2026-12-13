using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Quantisation advice for a Mixture-of-Experts model, with the real Qwen4-35B-A3B Unsloth Dynamic file sizes
/// (two parts: the quantised weights and a 10.7 GiB n-gram table that is identical in every quantisation).</summary>
public sealed class QuantLadderMoePolicyTests
{
    private const long GiB = 1024L * 1024 * 1024;
    private const long TableBytes = (long)(10.73 * GiB);

    // (label, quantised weights GiB) as listed by the repository.
    private static readonly (string Quant, double WeightsGiB)[] Listing =
    {
        ("IQ2_XXS", 11.1), ("IQ2_XS", 12.1), ("IQ2_S", 13.1), ("IQ2_M", 14.1), ("Q2_K_XL", 15.1),
        ("IQ3_XXS", 16.0), ("IQ3_S", 17.0), ("Q3_K_XL", 18.0), ("IQ4_XS", 19.1), ("Q4_K_M", 22.0)
    };

    private static List<QuantCandidate> Candidates(bool onDemand) =>
        Listing.Select(x => new QuantCandidate(x.Quant, x.Quant, (long)(x.WeightsGiB * GiB) + TableBytes, true, "UD-" + x.Quant,
            onDemand ? TableBytes : 0)).ToList();

    // RTX 5080 16 GB (15.9 GiB total) with the desktop using a little, 12 GiB of usable RAM.
    private static QuantBudget ThisPc(double freeVramGiB = 15.5) =>
        new((long)(freeVramGiB * GiB), 12 * GiB, (long)(1.0 * GiB), RamAlreadyUsableBudget: true);

    [Fact]
    public void Without_the_on_demand_table_a_35B_model_looks_like_it_fits_nowhere()
    {
        QuantDecision d = QuantLadderPolicy.Decide(Candidates(onDemand: false), new QuantBudget(15 * GiB, 4 * GiB, GiB, true),
            QuantTask.General, null, QuantModelKind.MixtureOfExperts);
        Assert.Equal(QuantDecisionStatus.NothingFitsAtFloor, d.Status);
    }

    [Fact]
    public void The_n_gram_table_is_not_counted_against_memory_and_a_2_bit_dynamic_file_fits_the_gpu()
    {
        QuantDecision d = QuantLadderPolicy.Decide(Candidates(onDemand: true), ThisPc(), QuantTask.General, null, QuantModelKind.MixtureOfExperts);
        Assert.Equal(QuantDecisionStatus.Selected, d.Status);
        Assert.Equal("IQ2_M", d.Selected!.Quantization);          // highest quality whose 14.1 GiB of weights fit 15.5 - 1.0 GiB
        Assert.Equal(QuantPlacementPlan.FullGpu, d.Placement);
        Assert.True(d.BelowQualityFloor, "below the 4-bit class used for dense models: must be flagged");
        Assert.Contains("read on demand", d.ReasonEn, StringComparison.Ordinal);
        Assert.Contains("letta su richiesta", d.ReasonIt, StringComparison.Ordinal);
    }

    [Fact]
    public void A_busier_gpu_moves_to_a_smaller_file_but_never_below_the_moe_dynamic_floor()
    {
        // Only 12.5 GiB of VRAM free: IQ2_XS/IQ2_XXS fit but are below the 3-bit floor, so the file spills to RAM instead.
        QuantDecision d = QuantLadderPolicy.Decide(Candidates(true), ThisPc(12.5), QuantTask.General, null, QuantModelKind.MixtureOfExperts);
        Assert.Equal(QuantDecisionStatus.Selected, d.Status);
        Assert.Equal("IQ2_M", d.Selected!.Quantization);
        Assert.Equal(QuantPlacementPlan.GpuPlusRam, d.Placement);
    }

    [Fact]
    public void Technical_work_keeps_a_higher_floor_even_for_a_moe_model()
    {
        QuantDecision d = QuantLadderPolicy.Decide(Candidates(true), ThisPc(), QuantTask.Technical, null, QuantModelKind.MixtureOfExperts);
        Assert.Equal(QuantDecisionStatus.Selected, d.Status);
        Assert.True(QuantLadderPolicy.EffectiveScore(d.Selected!)!.Value >= QuantLadderPolicy.MoeDynamicTechnicalFloorScore);
        Assert.NotEqual("IQ2_M", d.Selected!.Quantization);
    }

    [Fact]
    public void A_dense_model_is_unchanged_by_the_new_options()
    {
        var dense = new List<QuantCandidate>
        {
            new("a", "Q8_0", 8 * GiB), new("b", "Q4_K_M", 4800L * 1024 * 1024), new("c", "IQ2_M", 2 * GiB, true, "UD-IQ2_M")
        };
        QuantBudget budget = new(12 * GiB, 20 * GiB, GiB);
        QuantDecision before = QuantLadderPolicy.Decide(dense, budget, QuantTask.General);
        QuantDecision after = QuantLadderPolicy.Decide(dense, budget, QuantTask.General, null, QuantModelKind.Dense, null);
        Assert.Equal(before.Selected!.Id, after.Selected!.Id);
        Assert.Equal(before.Placement, after.Placement);
        Assert.Equal(before.ReasonEn, after.ReasonEn);
        Assert.NotEqual("c", after.Selected.Id);                    // a 2-bit file is still never chosen for a dense model
    }

    [Fact]
    public void A_measurement_on_this_pc_beats_the_estimate_between_files_of_the_same_class()
    {
        // Measured on the RTX 5080: Q3_K_XL spills out of the GPU and crawls; IQ2_M runs fully on it.
        var evidence = new List<QuantEvidence>
        {
            new("Q3_K_XL", 7.8, "llama.cpp b13035 local run"),
            new("IQ2_M", 139.3, "llama.cpp b13035 local run"),
            new("IQ3_XXS", 61.0, "llama.cpp b13035 local run")
        };
        QuantDecision d = QuantLadderPolicy.Decide(Candidates(true), ThisPc(), QuantTask.General, null, QuantModelKind.MixtureOfExperts, evidence);
        Assert.Equal(QuantDecisionStatus.Selected, d.Status);
        Assert.Equal("IQ3_XXS", d.Selected!.Quantization);          // best quality that is still fast enough (>= 20 tok/s)
        Assert.Contains("measurement on this PC", d.ReasonEn, StringComparison.Ordinal);
        Assert.Contains("61", d.ReasonEn, StringComparison.Ordinal);
        Assert.DoesNotContain("Q3_K_XL chosen", d.ReasonEn, StringComparison.Ordinal);
    }

    [Fact]
    public void When_every_measured_file_is_too_slow_the_fastest_is_chosen_and_the_reply_says_so()
    {
        var evidence = new List<QuantEvidence> { new("Q3_K_XL", 7.8, "local run"), new("IQ3_XXS", 11.0, "local run") };
        QuantDecision d = QuantLadderPolicy.Decide(Candidates(true), ThisPc(), QuantTask.General, null, QuantModelKind.MixtureOfExperts, evidence);
        Assert.Equal("IQ3_XXS", d.Selected!.Quantization);
        Assert.Contains("below 20 tokens/s", d.ReasonEn, StringComparison.Ordinal);
        Assert.Contains("sotto 20 token/s", d.ReasonIt, StringComparison.Ordinal);
    }

    [Fact]
    public void Evidence_for_a_file_below_the_floor_is_ignored_and_a_pinned_file_always_wins()
    {
        var evidence = new List<QuantEvidence> { new("IQ2_XXS", 200, "local run") };   // 2.06 + 0.35 < 3.0
        QuantDecision d = QuantLadderPolicy.Decide(Candidates(true), ThisPc(), QuantTask.General, null, QuantModelKind.MixtureOfExperts, evidence);
        Assert.NotEqual("IQ2_XXS", d.Selected!.Quantization);
        QuantDecision pinned = QuantLadderPolicy.Decide(Candidates(true), ThisPc(), QuantTask.General, "IQ2_XXS", QuantModelKind.MixtureOfExperts, evidence);
        Assert.Equal(QuantDecisionStatus.UserChoice, pinned.Status);
        Assert.Equal("IQ2_XXS", pinned.Selected!.Quantization);
    }

    [Theory]
    [InlineData("unsloth/Qwen4-35B-A3B-GGUF", true)]
    [InlineData("unsloth/gemma-4-26B-A4B-it-GGUF", true)]
    [InlineData("Qwen/Qwen3-30B-A3B-GGUF", true)]
    [InlineData("someone/Foo-MoE-GGUF", true)]
    [InlineData("unsloth/Qwen3.8-27B-GGUF", false)]
    [InlineData("bartowski/Mistral-Small-3.2-24B-Instruct-2506-GGUF", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Mixture_of_experts_is_recognised_from_the_publishers_own_naming(string? repo, bool expected) =>
        Assert.Equal(expected, ModelHubQuantAdvice.LooksLikeMixtureOfExperts(repo));

    [Theory]
    [InlineData(false, "includes every file")]
    [InlineData(true, "include tutti i file")]
    public void A_shared_shard_does_not_make_an_over_budget_split_set_fit(bool italian, string explanation)
    {
        var options = RepeatedShardOptions();
        var advice = ModelHubQuantAdvice.Build(options, Hardware(16, 15, 4), QuantTask.General, italian,
            kind: QuantModelKind.MixtureOfExperts);

        Assert.Null(advice.PreferredIndex);
        Assert.Equal(QuantDecisionStatus.NothingFitsAtFloor, advice.Decision.Status);
        Assert.Contains(explanation, advice.Text, StringComparison.Ordinal);

        // A manual pin remains selected, with the full-size budget warning.
        var pinned = ModelHubQuantAdvice.Build(options, Hardware(16, 15, 4), QuantTask.General, italian,
            pinnedSetName: options[0].Choice.SetName, kind: QuantModelKind.MixtureOfExperts);
        Assert.Equal(0, pinned.PreferredIndex);
        Assert.Equal(QuantDecisionStatus.UserChoice, pinned.Decision.Status);
        Assert.Equal(options[0].Choice.SizeBytes, pinned.Decision.Selected!.ResidentBytes);
        Assert.True(pinned.Decision.ExceedsBudget);
    }

    [Fact]
    public void A_split_set_that_fits_at_its_full_size_remains_recommendable()
    {
        var advice = ModelHubQuantAdvice.Build(RepeatedShardOptions(), Hardware(32, 30, 12), QuantTask.General,
            italian: false, kind: QuantModelKind.MixtureOfExperts);
        Assert.NotNull(advice.PreferredIndex);
        Assert.Equal(QuantPlacementPlan.FullGpu, advice.Decision.Placement);
        Assert.Equal(advice.Decision.Selected!.SizeBytes, advice.Decision.Selected.ResidentBytes);
        Assert.Contains("includes every file", advice.Text);
        Assert.DoesNotContain("read on demand", advice.Text);
    }

    private static RuntimeManagerHardwareStatus Hardware(int capacity, int free, int usableRam) => new()
    {
        GpuDetected = true, VramTotalMib = capacity * 1024, VramFreeMib = free * 1024, RamTotalBytes = 32 * GiB,
        AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true, AcceleratorEligible = true, DedicatedVideoMemoryBytes = capacity * GiB,
            Backend = "cuda", UsableSystemRamBytes = usableRam * GiB
        }
    };

    private static List<ModelHubSplitSetPresentation.QuantChoiceOption> RepeatedShardOptions()
    {
        string shared = new('a', 64);
        ModelQuantChoice Set(string quant, long weights, char digest) => new()
        {
            Quantization = quant, SetName = "UD-" + quant, IsSplit = true, PartCount = 2, Complete = true,
            SizeBytes = weights + 10 * GiB, FilePaths = { quant + "-1.gguf", quant + "-2.gguf" },
            PartSizeBytes = { weights, 10 * GiB }, PartSha256 = { new string(digest, 64), shared }
        };
        return new[]
        {
            Set("IQ2_M", 14 * GiB, '1'), Set("IQ3_XXS", 16 * GiB, '2'), Set("Q3_K_XL", 18 * GiB, '3')
        }.Select(c => new ModelHubSplitSetPresentation.QuantChoiceOption(c, c.SetName, true)).ToList();
    }
}
