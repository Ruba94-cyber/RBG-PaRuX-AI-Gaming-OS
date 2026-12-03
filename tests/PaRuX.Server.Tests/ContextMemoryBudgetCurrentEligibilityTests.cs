using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ContextMemoryBudgetCurrentEligibilityTests
{
    private const long Gib = 1024L * 1024 * 1024;

    [Theory]
    [InlineData("text-cpu")]
    [InlineData("text-cuda")]
    public async Task Visible_discrete_GPU_without_a_compatible_runtime_uses_only_live_CPU_RAM(string installedBackend)
    {
        var status = new RuntimeManagerStatus
        {
            RamTotalBytes = 16 * Gib,
            Backends = [new RuntimeBackendStatus { Backend = installedBackend, Installed = true }]
        };
        var inventory = new GpuInventoryStatus
        {
            Available = true,
            Source = "test",
            Adapters = [new GpuAdapterStatus
            {
                Name = "Fixture discrete AMD",
                VendorId = 0x1002,
                DedicatedVideoMemoryBytes = 8 * Gib,
                SharedSystemMemoryBytes = 8 * Gib
            }]
        };
        RuntimeHardwareProfile hardware = RuntimeHardwareProfileResolver.Resolve(status, inventory);
        Assert.True(hardware.GpuPresent);
        Assert.False(hardware.AcceleratorEligible);
        Assert.Equal(8 * Gib, hardware.DedicatedVideoMemoryBytes);

        var telemetry = new MissingTelemetry();
        ContextMemoryBudget.Budget budget = await ContextMemoryBudget.ForCurrentResourcesAsync(
            status, hardware, 3 * Gib, 16 * Gib, telemetry, CancellationToken.None);

        Assert.Equal(0, telemetry.Queries);
        Assert.Equal("cpu", budget.Backend);
        Assert.Equal(3 * Gib, budget.VramBytes);
        Assert.Equal(0, budget.OffloadableRamBytes);
        Assert.Equal(3 * Gib, budget.TotalBytes);
        Assert.False(budget.PrimaryPoolIsSharedSystemMemory);
    }

    [Fact]
    public async Task Eligible_discrete_GPU_with_unknown_free_memory_does_not_borrow_a_CPU_primary_pool()
    {
        var status = new RuntimeManagerStatus
        {
            RamTotalBytes = 16 * Gib,
            Backends = [new RuntimeBackendStatus { Backend = "text-vulkan", Installed = true }]
        };
        var inventory = new GpuInventoryStatus
        {
            Available = true,
            Source = "test",
            Adapters = [new GpuAdapterStatus
            {
                Name = "Fixture discrete AMD",
                VendorId = 0x1002,
                DedicatedVideoMemoryBytes = 8 * Gib
            }]
        };
        RuntimeHardwareProfile hardware = RuntimeHardwareProfileResolver.Resolve(status, inventory);
        Assert.True(hardware.AcceleratorEligible);

        var telemetry = new MissingTelemetry();
        ContextMemoryBudget.Budget budget = await ContextMemoryBudget.ForCurrentResourcesAsync(
            status, hardware, 3 * Gib, 16 * Gib, telemetry, CancellationToken.None);

        Assert.Equal(1, telemetry.Queries);
        Assert.Equal("text-vulkan", budget.Backend);
        Assert.Equal(0, budget.VramBytes);
        Assert.Equal(0, budget.OffloadableRamBytes);
        Assert.Equal(0, budget.TotalBytes);
    }

    private sealed class MissingTelemetry : IGpuPerformanceTelemetrySnapshotProvider
    {
        public int Queries { get; private set; }

        public Task<GpuPerformanceTelemetrySnapshot?> GetSnapshotAsync(CancellationToken ct)
        {
            Queries++;
            return Task.FromResult<GpuPerformanceTelemetrySnapshot?>(null);
        }

        public Task<GpuPerformanceTelemetrySnapshot?> GetLatestForResourceGuardAsync(CancellationToken ct) =>
            throw new InvalidOperationException("Only explicit context-admission sampling is expected.");
    }
}
