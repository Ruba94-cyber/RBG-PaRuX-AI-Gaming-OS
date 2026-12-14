using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedRetrievalVramBudgetTests
{
    private const long MiB = 1024L * 1024;

    private static GpuPerformanceTelemetryDto Row(int index, int? total, int? used, int? free) =>
        new() { Index = index, Name = "Fixture", MemoryTotalMib = total, MemoryUsedMib = used, MemoryFreeMib = free };

    [Theory]
    [InlineData(0, 0, 8192)]
    [InlineData(null, 0, 8192)]
    [InlineData(null, 4096, 4096)]
    [InlineData(7000, 4096, 7000)]
    [InlineData(0, 8192, 0)]
    [InlineData(1000, null, 1000)]
    [InlineData(-1, 6000, 2192)]
    [InlineData(8193, null, null)]
    [InlineData(null, 8193, null)]
    [InlineData(null, null, null)]
    public void Live_budget_uses_the_most_conservative_individually_valid_counter(int? used, int? free, int? occupied)
    {
        var budget = ManagedRetrievalProviderResolver.BuildObservedRetrievalBudget([Row(4, 8192, used, free)]);

        if (occupied is not { } expected)
        {
            Assert.Empty(budget.Adapters);
            Assert.Empty(budget.Residents);
            return;
        }

        Assert.Equal(4, Assert.Single(budget.Adapters).AdapterIndex);
        Assert.Equal(8192 * MiB, budget.Adapters[0].DedicatedBytes);
        if (expected == 0) Assert.Empty(budget.Residents);
        else
        {
            var resident = Assert.Single(budget.Residents);
            Assert.True(resident.Pinned && resident.InUse);
            Assert.Equal(new VramAllocationSlice(4, expected * MiB), Assert.Single(resident.Slices));
        }
    }

    [Fact]
    public void Duplicate_ordinals_cannot_borrow_capacity_and_other_observed_devices_stay_available()
    {
        var (adapters, used) = ManagedRetrievalProviderResolver.BuildObservedRetrievalBudget(
            [Row(0, 8192, 0, 8192), Row(0, 8192, 8192, 0), Row(5, 8192, null, 6000), Row(6, null, 0, 2000)]);
        Assert.Equal(5, Assert.Single(adapters).AdapterIndex);
        var plan = new EngineNeutralVramScheduler().Plan(adapters, used,
            new VramLoadRequest("llama.cpp-cuda", "fixture", 1024 * MiB, VramWorkloadPriority.Interactive, false, false));
        Assert.Equal(VramScheduleDecision.Load, plan.Decision);
        Assert.Equal(5, Assert.Single(plan.TargetSlices).AdapterIndex);
    }

    [Fact]
    public void Cold_budget_excludes_known_shared_reservations_without_discarding_an_independent_discrete_card()
    {
        var inventory = new GpuInventoryStatus
        {
            Available = true,
            Adapters =
            [
                new GpuAdapterStatus { Index = 1, VendorId = 0x1002, DedicatedVideoMemoryBytes = 2048 * MiB, SharedSystemMemoryBytes = 8192 * MiB },
                new GpuAdapterStatus { Index = 2, VendorId = 0x8086, DedicatedVideoMemoryBytes = 1024 * MiB, SharedSystemMemoryBytes = 8192 * MiB },
                new GpuAdapterStatus { Index = 3, VendorId = 0x1002, DedicatedVideoMemoryBytes = 8192 * MiB, SharedSystemMemoryBytes = 8192 * MiB },
                new GpuAdapterStatus { Index = 4, IsSoftware = true, DedicatedVideoMemoryBytes = 8192 * MiB }
            ]
        };

        Assert.Equal(3, Assert.Single(ManagedRetrievalProviderResolver.BuildColdRetrievalBudget(inventory)).AdapterIndex);
        inventory.Available = false;
        Assert.Empty(ManagedRetrievalProviderResolver.BuildColdRetrievalBudget(inventory));
    }
}
