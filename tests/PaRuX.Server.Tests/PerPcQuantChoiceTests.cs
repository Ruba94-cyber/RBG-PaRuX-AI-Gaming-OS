using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>The same catalog entry must advise different quantisations on different PCs, from detected hardware only.</summary>
public sealed class PerPcQuantChoiceTests
{
    private const long GiB = 1024L * 1024 * 1024;

    private static RecommendedModel Entry() => RecommendedModelsService.List.Single(m => m.Id == "qwen4-35b-a3b");

    private static RecommendedModel Choose(long vramGiB, long ramGiB) =>
        FirstModelAdvisor.ChooseQuantForThisPc(Entry(), vramGiB * GiB, ramGiB * GiB, false, null);

    [Fact]
    public void The_entry_carries_facts_not_a_verdict_for_one_pc()
    {
        RecommendedModel m = Entry();
        Assert.True(m.MixtureOfExperts);
        Assert.True(m.QuantVariants.Count >= 10);
        Assert.DoesNotContain("RTX", m.Description, StringComparison.Ordinal);
        Assert.DoesNotContain("16 GB", m.QuantHint, StringComparison.Ordinal);
    }

    [Fact]
    public void A_bigger_gpu_gets_a_higher_quality_file_than_a_smaller_one()
    {
        long small = Choose(12, 32).EstimatedSizeBytes;
        long mid = Choose(16, 32).EstimatedSizeBytes;
        long large = Choose(24, 32).EstimatedSizeBytes;
        Assert.True(small <= mid, $"12 GB {small} vs 16 GB {mid}");
        Assert.True(mid <= large, $"16 GB {mid} vs 24 GB {large}");
        Assert.True(small < large);
    }

    [Fact]
    public void A_16_GB_gpu_with_enough_ram_gets_a_file_that_fits_in_vram()
    {
        RecommendedModel chosen = Choose(16, 32);
        Assert.NotNull(chosen.ChosenQuant);
        long resident = chosen.EstimatedSizeBytes - chosen.OnDemandBytes;
        Assert.True(resident <= 16 * GiB - GiB, $"{chosen.ChosenQuant} resident {resident}");
        Assert.Contains(chosen.ChosenQuant!, chosen.QuantHint, StringComparison.Ordinal);
    }

    [Fact]
    public void Without_a_gpu_and_little_ram_no_file_fits_so_the_smallest_is_shown_and_labelled()
    {
        RecommendedModel chosen = Choose(0, 8);
        Assert.Equal("IQ2_XXS", chosen.ChosenQuant);
        Assert.Contains("smallest", chosen.QuantHint, StringComparison.Ordinal);
    }

    [Fact]
    public void The_table_is_only_discounted_when_ram_can_cache_it()
    {
        // 8 GB RAM cannot hold the 10.7 GiB table's hot pages: nothing is discounted, so nothing fits and the smallest is flagged.
        RecommendedModel tight = Choose(16, 8);
        Assert.Contains("smallest", tight.QuantHint, StringComparison.Ordinal);
    }

    [Fact]
    public void A_model_without_variants_is_returned_untouched()
    {
        RecommendedModel dense = RecommendedModelsService.List.First(m => m.QuantVariants.Count == 0);
        Assert.Same(dense, FirstModelAdvisor.ChooseQuantForThisPc(dense, 16 * GiB, 32 * GiB, false, null));
    }
}
