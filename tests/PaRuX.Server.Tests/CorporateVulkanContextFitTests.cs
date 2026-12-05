using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateVulkanContextFitTests
{
    private const long MiB = 1024L * 1024;
    private static SystemRamSnapshot Available => new(64UL * 1024 * (ulong)MiB, 60UL * 1024 * (ulong)MiB);
    private static GpuAdapterStatus Card(long capacityMib) => new() { DedicatedVideoMemoryBytes = capacityMib * MiB };
    private static double Estimate(int context) => context switch { 4096 => 3100, 3072 => 2750, _ => 1600 };

    [Theory]
    [InlineData(3484, 4096)]
    [InlineData(3200, 3072)]
    [InlineData(2100, 2048)]
    public void Picks_the_largest_context_that_fits_ram_and_the_adapter(int capacity, int expectedContext)
    {
        var plan = CorporateGpuBackendPolicy.PlanVulkan(Available, 86, 0, Estimate, Card(capacity));
        Assert.True(plan.Fits);
        Assert.Equal(expectedContext, plan.ContextTokens);
        Assert.Equal(Estimate(expectedContext) + CorporateGpuBackendPolicy.DiscreteOverheadMib, plan.NeededMib);
    }

    [Theory]
    [InlineData(0d)]
    [InlineData(-1d)]
    [InlineData(double.NaN)]
    public void Driver_overhead_cannot_turn_an_unknown_model_estimate_into_a_fit(double footprint)
    {
        Assert.False(CorporateGpuBackendPolicy.PlanVulkan(Available, 86, 0, _ => footprint, Card(12000)).Fits);
    }

    [Fact]
    public void Refuses_if_no_context_fits_the_adapter_or_host_commit()
    {
        Assert.False(CorporateGpuBackendPolicy.PlanVulkan(Available, 86, 0, ctx => Estimate(ctx) + 600, Card(2100)).Fits);
        Assert.False(CorporateGpuBackendPolicy.PlanVulkan(Available with { CommitAvailableBytes = 0 },
            86, 0, Estimate, Card(12000)).Fits);
    }
}
