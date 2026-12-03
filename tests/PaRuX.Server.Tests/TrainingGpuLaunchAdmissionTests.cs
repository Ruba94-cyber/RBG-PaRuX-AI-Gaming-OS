using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TrainingGpuLaunchAdmissionTests
{
    private const long Gib = 1024L * 1024 * 1024;

    [Theory]
    [InlineData(TrainingMultiGpuStrategy.Single)]
    [InlineData(TrainingMultiGpuStrategy.DeviceMapAuto)]
    [InlineData(TrainingMultiGpuStrategy.DataParallel)]
    public void A_selected_gpu_that_disappeared_cannot_be_replaced_by_a_different_detected_ordinal(string strategy)
    {
        var requested = strategy == TrainingMultiGpuStrategy.Single ? new[] { 2 } : new[] { 2, 0 };
        TrainingRunPlanner.GpuDeviceSpec[] fresh = [new(0, "local adapter", 16), new(1, "other adapter", 24)];

        var error = Assert.Throws<InvalidDataException>(() => TrainingLabService.PlanLaunchGpus(
            strategy, requested, fresh, NoFallback));

        Assert.Contains("Selected GPU 2", error.Message);
        Assert.Contains("cannot be confirmed", error.Message);
    }

    [Theory]
    [InlineData(TrainingMultiGpuStrategy.DeviceMapAuto, 0)]
    [InlineData(TrainingMultiGpuStrategy.DeviceMapAuto, 1)]
    [InlineData(TrainingMultiGpuStrategy.DataParallel, 0)]
    [InlineData(TrainingMultiGpuStrategy.DataParallel, 1)]
    public void Multi_gpu_auto_never_downgrades_to_a_single_device_or_unknown_inventory(string strategy, int detected)
    {
        var fresh = Enumerable.Range(0, detected).Select(i => new TrainingRunPlanner.GpuDeviceSpec(i, "adapter", 16)).ToArray();

        var error = Assert.Throws<InvalidDataException>(() => TrainingLabService.PlanLaunchGpus(strategy, null, fresh, NoFallback));

        Assert.Contains("at least two currently detected GPUs", error.Message);
    }

    [Fact]
    public void Explicit_reordered_devices_keep_exact_ordinals_and_complete_caps()
    {
        TrainingRunPlanner.GpuDeviceSpec[] fresh = [new(0, "a", 16), new(1, "b", 24), new(2, "c", 40)];
        int[] requested = [2, 0];
        var split = TrainingLabService.PlanLaunchGpus(TrainingMultiGpuStrategy.DeviceMapAuto, requested, fresh, NoFallback);
        Assert.Equal(new[] { 2, 0 }, split.ExplicitDeviceIds);
        Assert.Equal(2, split.DeviceCount);
        Assert.Equal(1, split.WorldSize);
        Assert.Equal(16 * Gib, split.PerGpuVramBytes);
        Assert.Equal(new[] { 36.0, 14.0 }, split.MaxMemoryGib);

        var distributed = TrainingLabService.PlanLaunchGpus(TrainingMultiGpuStrategy.DataParallel, requested, fresh, NoFallback);
        var start = TrainingLabService.BuildTrainingProcessStartInfo("python", ".", "train.py", "config.json",
            distributed.Strategy, distributed.ExplicitDeviceIds, distributed.DeviceCount);
        Assert.Equal(2, distributed.WorldSize);
        Assert.Empty(distributed.MaxMemoryGib);
        Assert.Equal("2,0", start.Environment["CUDA_VISIBLE_DEVICES"]);
        Assert.Contains("--nproc_per_node=2", start.ArgumentList);
    }

    [Fact]
    public void Auto_multi_uses_the_fresh_device_count_and_caps_but_single_auto_retains_unknown_fallback()
    {
        TrainingRunPlanner.GpuDeviceSpec[] fresh = [new(0, "a", 16), new(1, "b", 24)];
        var split = TrainingLabService.PlanLaunchGpus(TrainingMultiGpuStrategy.DeviceMapAuto, null, fresh, NoFallback);
        Assert.Empty(split.ExplicitDeviceIds);
        Assert.Equal(new[] { 14.0, 21.0 }, split.MaxMemoryGib);
        Assert.Equal(1, split.WorldSize);
        var distributed = TrainingLabService.PlanLaunchGpus(TrainingMultiGpuStrategy.DataParallel, [], fresh, NoFallback);
        Assert.Empty(distributed.ExplicitDeviceIds);
        Assert.Equal(2, distributed.WorldSize);
        Assert.Equal(2, distributed.DeviceCount);

        var single = TrainingLabService.PlanLaunchGpus(TrainingMultiGpuStrategy.Single, null, [], () => 0);
        Assert.Empty(single.ExplicitDeviceIds);
        Assert.Empty(single.MaxMemoryGib);
        Assert.Equal(0, single.PerGpuVramBytes);
        Assert.Equal(1, single.WorldSize);
    }

    [Fact]
    public void Duplicate_or_invalid_observations_cannot_supply_an_explicit_or_automatic_device_vector()
    {
        TrainingRunPlanner.GpuDeviceSpec[] duplicate = [new(0, "a", 16), new(0, "ambiguous", 24)];
        TrainingRunPlanner.GpuDeviceSpec[] unknownMemory = [new(0, "a", 16), new(1, "unknown", 0)];
        Assert.Throws<InvalidDataException>(() => TrainingLabService.PlanLaunchGpus(
            TrainingMultiGpuStrategy.Single, [0], duplicate, NoFallback));
        Assert.Throws<InvalidDataException>(() => TrainingLabService.PlanLaunchGpus(
            TrainingMultiGpuStrategy.DeviceMapAuto, [], duplicate, NoFallback));
        Assert.Throws<InvalidDataException>(() => TrainingLabService.PlanLaunchGpus(
            TrainingMultiGpuStrategy.DataParallel, [0, 1], unknownMemory, NoFallback));
    }

    [Theory]
    [InlineData(TrainingMultiGpuStrategy.Single, true)]
    [InlineData(TrainingMultiGpuStrategy.Single, false)]
    [InlineData(TrainingMultiGpuStrategy.DeviceMapAuto, false)]
    [InlineData(TrainingMultiGpuStrategy.DataParallel, false)]
    public void Reference_hybrid_ordinal_zero_does_not_switch_from_an_unplugged_rtx_to_the_radeon(
        string strategy, bool explicitDevice)
    {
        var radeon = new GpuAdapterStatus
        {
            Index = 0, VendorId = 0x1002, Name = "AMD Radeon 780M on Ryzen 7 8840U",
            DedicatedVideoMemoryBytes = 2 * Gib
        };
        var rtx = new GpuAdapterStatus
        {
            Index = 1, VendorId = 0x10de, Name = "NVIDIA RTX 5080 over OCuLink",
            DedicatedVideoMemoryBytes = 16 * Gib
        };
        var mixed = new GpuInventoryStatus { Available = true, Adapters = [radeon, rtx] };
        var unplugged = new GpuInventoryStatus { Available = true, Adapters = [radeon] };
        int[] ids = explicitDevice ? [0] : [];
        bool strict = TrainingLabService.RequiresCudaWorkerInventory(strategy, ids);
        bool defaultSingle = strategy == TrainingMultiGpuStrategy.Single && !explicitDevice;
        Assert.Equal(!defaultSingle, strict);

        var before = Assert.Single(TrainingLabService.ResolveCudaGpuSpecs(mixed, requireNvidia: strict));
        Assert.Equal(0, before.Index);
        Assert.Equal(rtx.Name, before.Name);
        // The existing coarse planner API continues to report the Radeon
        // memory estimate, even though it is not a CUDA worker selection.
        Assert.Equal(radeon.Name, Assert.Single(TrainingLabService.ResolveCudaGpuSpecs(unplugged)).Name);

        var after = TrainingLabService.ResolveCudaGpuSpecs(unplugged, requireNvidia: strict);
        if (defaultSingle)
        {
            Assert.Equal(radeon.Name, Assert.Single(after).Name);
            var accepted = TrainingLabService.PlanLaunchGpus(strategy, ids, after, NoFallback);
            Assert.Empty(accepted.ExplicitDeviceIds);
            Assert.Equal(2 * Gib, accepted.PerGpuVramBytes);
        }
        else
        {
            Assert.Empty(after);
            Assert.Throws<InvalidDataException>(() => TrainingLabService.PlanLaunchGpus(strategy, ids, after, NoFallback));
        }
    }

    private static long NoFallback() => throw new InvalidOperationException("A requested GPU strategy must not use the single-auto fallback.");
}
