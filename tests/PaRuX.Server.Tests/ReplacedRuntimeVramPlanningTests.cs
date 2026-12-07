using PaRuX.Contracts;
using PaRuX.Intelligence;
using Xunit;
using static PaRuX.Server.Tests.LaunchPlannerFixtures;

namespace PaRuX.Server.Tests;

/// <summary>
/// A Standard/Uncensored request is planned while the resident llama-server still holds its VRAM. Measured on an RTX 5080
/// (16 GB, Qwen3.8-27B IQ4_XS, 12.8 GB): the second, idempotent Standard planned against ~2 GB free, the plan no longer matched the
/// resident launch (no warm reuse), and the replacement was launched with partial offload (~2 tok/s). The memory the replaced
/// process is about to release must count as free.
/// </summary>
public sealed class ReplacedRuntimeVramPlanningTests
{
    private const long Mib = 1024L * 1024;
    private const long Gib = 1024L * Mib;

    private static GgufModelInfo Dense27BIq4Xs() => new()
    {
        FileName = "Qwen3.8-27B-UD-IQ4_XS.gguf", Architecture = "qwen3", ParsedSuccessfully = true,
        SizeBytes = 12_800_000_000, ParameterCount = 27_000_000_000, ContextLength = 262144,
        BlockCount = 64, EmbeddingLength = 5120, AttentionHeadCount = 24, KeyValueHeadCount = 4, KeyLength = 256, ValueLength = 256
    };

    private static LaunchHardware Rtx5080WithFree(long freeBytes) => Rtx5080Egpu32Gb() with { GpuMemoryBytes = freeBytes };

    [Fact]
    public void The_resident_model_makes_its_own_replacement_look_too_big_unless_its_memory_is_counted_as_free()
    {
        long total = 16 * Gib;
        long residentHolds = 13_600L * Mib;
        long measuredFreeWhileResident = total - residentHolds - 300 * Mib; // what nvidia-smi reports with the resident alive

        LaunchPlan stale = Plan(Dense27BIq4Xs(), Rtx5080WithFree(measuredFreeWhileResident), baseline: Baseline(8192, contextPinned: true));
        long? corrected = RuntimeLaunchOptimizer.WithReclaimable(measuredFreeWhileResident, residentHolds, total);
        LaunchPlan reclaimed = Plan(Dense27BIq4Xs(), Rtx5080WithFree(corrected!.Value), baseline: Baseline(8192, contextPinned: true));

        Assert.NotEqual(-1, stale.Profile.GpuLayers);   // the bug: partial offload, the rest runs on the CPU
        Assert.Equal(-1, reclaimed.Profile.GpuLayers);  // the fix: every layer on the GPU, as on the cold start
    }

    [Fact]
    public void Reclaimable_memory_is_added_to_the_free_figure_and_capped_at_the_card()
    {
        Assert.Equal(15L * Gib, RuntimeLaunchOptimizer.WithReclaimable(2L * Gib, 13L * Gib, 16L * Gib));
        Assert.Equal(16L * Gib, RuntimeLaunchOptimizer.WithReclaimable(5L * Gib, 13L * Gib, 16L * Gib)); // never more than the card
        Assert.Equal(18L * Gib, RuntimeLaunchOptimizer.WithReclaimable(5L * Gib, 13L * Gib, 0));         // unknown capacity: no cap
    }

    [Fact]
    public void Nothing_reclaimable_or_an_unknown_free_figure_is_left_exactly_as_measured()
    {
        Assert.Equal(3L * Gib, RuntimeLaunchOptimizer.WithReclaimable(3L * Gib, 0, 16L * Gib));
        Assert.Equal(0L, RuntimeLaunchOptimizer.WithReclaimable(0L, 0, 16L * Gib));          // a full card is a real reading
        Assert.Null(RuntimeLaunchOptimizer.WithReclaimable(null, 13L * Gib, 16L * Gib));     // unknown stays unknown
    }
}
