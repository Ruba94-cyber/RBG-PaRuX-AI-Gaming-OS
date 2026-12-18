using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RyzenAiMaxUmaTopologyTests
{
    [Theory]
    [InlineData("AMD Radeon(TM) 8050S Graphics", 0x1002u, false, true, false)]
    [InlineData("AMD Radeon™ 8060S Integrated Graphics", 0x1002u, false, true, false)]
    [InlineData("AMD Radeon 8065S Graphics", 0x1002u, false, true, false)]
    [InlineData("AMD Radeon 890M Graphics", 0x1002u, false, true, false)]
    [InlineData("AMD Radeon RX 7600S", 0x1002u, false, false, true)]
    [InlineData("AMD Radeon RX 7800 XT", 0x1002u, false, false, true)]
    [InlineData("AMD Radeon 8060S2 Graphics", 0x1002u, false, false, true)]
    [InlineData("AMD Radeon 8060S Graphics", 0x10DEu, false, false, false)]
    [InlineData("AMD Radeon 8060S Graphics", 0x1002u, true, false, false)]
    public void Large_firmware_reservation_is_not_a_separate_vram_pool_on_documented_uma_adapters(
        string name, uint vendor, bool software, bool sharedPrimary, bool discreteTarget)
    {
        const long gib = 1024L * 1024 * 1024;
        var adapter = new GpuAdapterStatus
        {
            Name = name,
            VendorId = vendor,
            IsSoftware = software,
            DedicatedVideoMemoryBytes = 16 * gib,
            SharedSystemMemoryBytes = 64 * gib
        };

        Assert.Equal(sharedPrimary, GpuMemoryTopology.IsSharedMemoryPrimary(adapter));
        Assert.Equal(discreteTarget, GpuMemoryTopology.IsNonNvidiaDiscreteMemoryTarget(adapter));
        Assert.Equal(16 * gib, adapter.DedicatedVideoMemoryBytes); // Preserve raw DXGI metadata.
    }
}
