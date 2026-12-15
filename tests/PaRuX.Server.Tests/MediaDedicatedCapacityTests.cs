using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDedicatedCapacityTests
{
    private const long Gib = 1L << 30;

    [Theory]
    [InlineData("AMD Radeon 780M Graphics", 0, 0, "too_large")]
    [InlineData("AMD Radeon 880M", 8, 8, "offload")]
    [InlineData("AMD Radeon 780M Graphics", 16, 16, "fits")]
    [InlineData("AMD Radeon RX 7900 XTX", 0, 24, "fits")]
    public void Media_fit_uses_only_independent_dedicated_capacity(
        string adapterName, int nvidiaGiB, int expectedGiB, string expectedFit)
    {
        var adapters = new List<GpuAdapterStatus>
        {
            new() { Index = 0, VendorId = 0x1002, Name = adapterName,
                DedicatedVideoMemoryBytes = 24 * Gib, SharedSystemMemoryBytes = 32 * Gib }
        };
        if (nvidiaGiB > 0)
            adapters.Add(new() { Index = 1, VendorId = GpuInventoryService.NvidiaVendorId,
                DedicatedVideoMemoryBytes = nvidiaGiB * Gib });
        GpuInventoryStatus raw = GpuInventoryService.BuildStatus(adapters, "dxgi");
        MediaHardware hardware = MediaHardware.From(raw, 64 * Gib);
        var input = new MediaFitInput(ModelCapabilityIds.ImageGenerate, "fp8", 10, 10 * Gib, 0, 0, 1, 1, 0);

        Assert.Equal(expectedGiB * Gib, hardware.VramBytes);
        Assert.Equal(expectedFit, MediaFitEstimator.Estimate(input, hardware).Code);
        Assert.Equal(nvidiaGiB * Gib, hardware.ForManagedCudaBootstrap().VramBytes);
        Assert.Equal(24 * Gib, raw.LargestDedicatedVideoMemoryBytes);
    }
}
