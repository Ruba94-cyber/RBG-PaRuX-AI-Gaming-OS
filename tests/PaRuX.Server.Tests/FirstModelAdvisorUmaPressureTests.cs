using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class FirstModelAdvisorUmaPressureTests
{
    private const long Mib = 1024L * 1024;
    private const long Gib = 1024 * Mib;

    [Theory]
    [InlineData(512L, "local:fixture-tiny", ModelSuitability.TooLarge)]
    [InlineData(0L, null, ModelSuitability.TooLarge)]
    [InlineData(null, "local:fixture-large", ModelSuitability.FitsOnGpu)]
    public void Offline_UMA_first_model_uses_one_live_pool_without_hiding_installed_choices(
        long? availableMib, string? recommendedId, ModelSuitability largeFit)
    {
        FirstModelAdvice advice = BuildAdvice(availableMib, sharedGpu: true);

        Assert.True(advice.OfflineMode);
        Assert.True(advice.GpuDetected);
        Assert.Equal(availableMib is long available ? available * Mib : 4 * Gib, advice.VramBytes);
        Assert.Equal(recommendedId, advice.RecommendedId);
        FirstModelCandidate large = Assert.Single(advice.Candidates, c => c.Model.Id == "local:fixture-large");
        Assert.True(large.IsInstalled);
        Assert.Equal(largeFit.ToString(), large.Suitability);
        Assert.All(advice.Candidates, c => Assert.True(c.IsInstalled));
        if (availableMib == 0)
        {
            Assert.Contains("shared system memory", advice.HardwareSummary, StringComparison.Ordinal);
            Assert.Contains("Current available system RAM is 0 GB", advice.HardwareSummary, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Measured_zero_RAM_does_not_erase_independent_discrete_GPU_capacity()
    {
        FirstModelAdvice advice = BuildAdvice(0, sharedGpu: false);

        Assert.Equal(4 * Gib, advice.VramBytes);
        Assert.Equal("local:fixture-large", advice.RecommendedId);
        Assert.Equal(nameof(ModelSuitability.FitsOnGpu), advice.Candidates[0].Suitability);
    }

    [Fact]
    public void An_installed_model_that_does_not_fit_is_not_described_as_ready()
    {
        var advice = BuildAdvice(512, sharedGpu: true);
        var large = Assert.Single(advice.Candidates, c => c.Model.Id == "local:fixture-large");
        Assert.True(large.IsInstalled);
        Assert.Equal(nameof(ModelSuitability.TooLarge), large.Suitability);
        Assert.Contains("not enough usable memory", large.TradeoffsSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("ready immediately", large.TradeoffsSummary, StringComparison.Ordinal);
    }

    private static FirstModelAdvice BuildAdvice(long? availableMib, bool sharedGpu) =>
        FirstModelAdvisor.Advise(new FirstModelAdvisorContext
        {
            Status = new RuntimeManagerStatus
            {
                RamTotalBytes = 16 * Gib,
                RamAvailableBytes = availableMib * Mib,
                Backends = [new RuntimeBackendStatus { Backend = "text-vulkan", Installed = true }]
            },
            Inventory = new GpuInventoryStatus
            {
                Available = true,
                Source = "fixture",
                Adapters = [new GpuAdapterStatus
                {
                    Name = "Fixture AMD Radeon",
                    VendorId = 0x1002,
                    DedicatedVideoMemoryBytes = sharedGpu ? 512 * Mib : 4 * Gib,
                    SharedSystemMemoryBytes = sharedGpu ? 4 * Gib : 0
                }]
            },
            LocalModels =
            [
                new() { FileName = "fixture-large.gguf", FilePath = "fixture-large.gguf", SizeBytes = 2 * Gib },
                new() { FileName = "fixture-tiny.gguf", FilePath = "fixture-tiny.gguf", SizeBytes = 256 * Mib }
            ],
            Catalog = [],
            OfflineMode = true
        });
}
