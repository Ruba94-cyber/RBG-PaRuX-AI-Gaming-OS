using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.Server.Tests;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
internal sealed class DiscreteGpuMemoryAcceptanceFactAttribute : FactAttribute
{
    internal const string Switch = "PARUX_TEST_DEDICATED_GPU_MEMORY";

    internal static string? RequestedVendor => Environment.GetEnvironmentVariable(Switch);

    public DiscreteGpuMemoryAcceptanceFactAttribute(string vendor)
    {
        string? configured = RequestedVendor;
        if (string.IsNullOrEmpty(configured))
            Skip = $"Native dedicated VRAM acceptance not requested. Set {Switch}={vendor}.";
        else if (configured is "amd" or "intel" && configured != vendor)
            Skip = $"Native dedicated VRAM acceptance requested only for {configured}.";
        // An invalid setting or an explicitly requested vendor on a non-Windows host must fail.
    }
}

public sealed class DiscreteGpuMemoryAcceptanceTests(ITestOutputHelper output)
{
    [DiscreteGpuMemoryAcceptanceFact("amd")]
    public Task Native_amd_dedicated_memory_is_observed_twice() => ObserveAsync("amd", 0x1002);

    [DiscreteGpuMemoryAcceptanceFact("intel")]
    public Task Native_intel_dedicated_memory_is_observed_twice() => ObserveAsync("intel", 0x8086);

    private async Task ObserveAsync(string vendor, uint vendorId)
    {
        Assert.True(DiscreteGpuMemoryAcceptanceFactAttribute.RequestedVendor == vendor,
            $"BLOCKED: set {DiscreteGpuMemoryAcceptanceFactAttribute.Switch} to amd or intel.");
        Assert.True(OperatingSystem.IsWindows(), "BLOCKED: native Windows DXGI and PDH are required.");
        if (!OperatingSystem.IsWindows()) return; // Windows platform analyzer guard; the assertion above fails.

        // Bound the caller even if the native driver stalls. The worker exclusively owns the sampler,
        // including disposal, so the timeout does not block waiting to close its native handle.
        try
        {
            var observations = await Task.Run(() =>
            {
                using var sampler = new DxgiGpuMemorySampler();
                GpuAdapterMemorySample first = ReadFresh(sampler, vendor, vendorId);
                Thread.Sleep(125);
                GpuAdapterMemorySample second = ReadFresh(sampler, vendor, vendorId);
                Assert.True(first.Luid == second.Luid && first.DeviceId == second.DeviceId
                    && first.Name == second.Name && first.DedicatedBytes == second.DedicatedBytes
                    && second.SampledUtc > first.SampledUtc,
                    "BLOCKED: samples did not identify the same stable physical adapter at two distinct times.");
                return new[] { first, second };
            }).WaitAsync(TimeSpan.FromSeconds(8));
            // No adapter name, instance ID or LUID leaves the check.
            foreach (GpuAdapterMemorySample observation in observations)
                output.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
                {
                    vendor, observation.SampledUtc, observation.DedicatedBytes,
                    observation.BudgetBytes, observation.CurrentUsageBytes, observation.SystemDedicatedUsageBytes
                }));
        }
        catch (TimeoutException)
        {
            Assert.Fail("BLOCKED: the native GPU inventory or memory probe did not complete within eight seconds.");
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static GpuAdapterMemorySample ReadFresh(DxgiGpuMemorySampler sampler, string vendor, uint vendorId) =>
        ReadFresh(vendor, vendorId, () => new GpuInventoryService().GetStatus(), sampler.Sample,
            () => DateTime.UtcNow);

    private static GpuAdapterMemorySample ReadFresh(string vendor, uint vendorId,
        Func<GpuInventoryStatus> readInventory, Func<IReadOnlyList<GpuAdapterMemorySample>> readSamples,
        Func<DateTime> utcNow)
    {
        // Inventory must bracket the observation: a sampler row is not evidence that the
        // selected adapter is still visible to a separate, freshly created DXGI inventory.
        GpuAdapterStatus target = SelectEligibleTarget(readInventory(), vendor, vendorId);
        DateTime startedUtc = utcNow();
        IReadOnlyList<GpuAdapterMemorySample> samples = readSamples();
        DateTime finishedUtc = utcNow();
        GpuAdapterStatus after = SelectEligibleTarget(readInventory(), vendor, vendorId);
        Assert.True(after.DxgiLuid == target.DxgiLuid
            && after.VendorId == target.VendorId && after.DeviceId == target.DeviceId
            && after.DedicatedVideoMemoryBytes == target.DedicatedVideoMemoryBytes
            && string.Equals(after.Name.TrimEnd('\0', ' '), target.Name.TrimEnd('\0', ' '),
                StringComparison.Ordinal),
            "BLOCKED: the independent post-sample inventory did not identify the same dedicated adapter.");
        return ConfirmObservation(target, vendor, samples, startedUtc, finishedUtc);
    }

    private static GpuAdapterStatus SelectEligibleTarget(GpuInventoryStatus inventory, string vendor, uint vendorId)
    {
        Assert.True(inventory.Available && inventory.Source == "dxgi", "BLOCKED: native DXGI inventory is unavailable.");
        GpuAdapterStatus[] eligible = inventory.Adapters.Where(a => a.VendorId == vendorId
            && GpuMemoryTopology.IsNonNvidiaDiscreteMemoryTarget(a)).Take(2).ToArray();
        Assert.True(eligible.Length == 1,
            $"BLOCKED: expected exactly one eligible {vendor} adapter with more than 2 GiB of dedicated VRAM.");
        GpuAdapterStatus target = eligible[0];
        Assert.True(target.DxgiLuid is long luid && luid != 0
            && inventory.Adapters.Count(adapter => adapter.DxgiLuid == luid) == 1,
            "BLOCKED: the requested adapter does not have a unique DXGI inventory LUID.");
        return target;
    }

    private static GpuAdapterMemorySample ConfirmObservation(GpuAdapterStatus target, string vendor,
        IReadOnlyList<GpuAdapterMemorySample> samples, DateTime startedUtc, DateTime now)
    {
        GpuAdapterMemorySample[] matchingLuid = samples.Where(s => s.Luid == target.DxgiLuid).Take(2).ToArray();
        Assert.True(matchingLuid.Length == 1 && MatchesEligibleSample(target, matchingLuid[0]),
            "BLOCKED: the requested adapter did not produce an unambiguous DXGI local memory sample.");
        GpuAdapterMemorySample sample = matchingLuid[0];
        Assert.True(sample.SampledUtc >= startedUtc && sample.SampledUtc <= now
            && now - sample.SampledUtc <= CachedGpuPerformanceTelemetrySnapshotProvider.MaximumSampleAge,
            "BLOCKED: the native sample is stale or has an invalid timestamp.");
        Assert.False(string.IsNullOrWhiteSpace(sample.Name),
            "BLOCKED: the native sample did not identify the requested dedicated adapter.");
        Assert.True(sample.BudgetBytes > 0 && sample.CurrentUsageBytes >= 0,
            "BLOCKED: local DXGI budget or process usage is invalid.");
        Assert.True(sample.SystemDedicatedUsageBytes is >= 0,
            "BLOCKED: PDH did not report valid system-wide dedicated usage for the adapter's unique LUID.");

        var hardware = new RuntimeHardwareProfile(true, true, "text-vulkan", vendor, sample.Name,
            sample.DedicatedBytes, 0, 0, false, "dxgi")
        {
            SelectedDxgiLuid = target.DxgiLuid, SelectedDxgiDeviceId = target.DeviceId
        };
        // Keep every sample so production checks the original evidence, not a preselected singleton.
        var snapshot = new GpuPerformanceTelemetrySnapshot(now, Array.Empty<GpuPerformanceTelemetryDto>(), samples);
        long? headroom = RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware, snapshot, now,
            out long? observedUsageBytes);
        Assert.True(headroom is >= 0 && headroom <= sample.DedicatedBytes && headroom <= sample.BudgetBytes,
            "Production admission did not expose a valid dedicated headroom measurement.");
        // The per-process usage can floor headroom without establishing whole-adapter usage.
        // Confirm that the real status policy independently admits the same system-wide reading.
        Assert.True(observedUsageBytes is long observed && observed == sample.SystemDedicatedUsageBytes,
            "BLOCKED: production status could not attribute the system-wide dedicated usage to this adapter.");
        return sample;
    }

    private static bool MatchesEligibleSample(GpuAdapterStatus target, GpuAdapterMemorySample sample) =>
        sample.Luid != 0 && sample.Luid == target.DxgiLuid
        && sample.VendorId == target.VendorId && sample.DeviceId == target.DeviceId
        && string.Equals(sample.Name, target.Name.TrimEnd('\0', ' '), StringComparison.Ordinal)
        && sample.DedicatedBytes == target.DedicatedVideoMemoryBytes;

    [Fact]
    public void Identity_match_ignores_integrated_samples_from_the_same_vendor()
    {
        const long dedicated = 8L * 1024 * 1024 * 1024;
        var target = new GpuAdapterStatus
        {
            VendorId = 0x8086, DeviceId = 0x1234, Name = "Discrete fixture ", DxgiLuid = 2,
            DedicatedVideoMemoryBytes = dedicated
        };
        var integrated = new GpuAdapterMemorySample(0x8086, 0x2345, "Integrated fixture", 0,
            1, 0, DateTime.UnixEpoch, Luid: 1);
        var matching = new GpuAdapterMemorySample(0x8086, 0x1234, "Discrete fixture", dedicated,
            1, 0, DateTime.UnixEpoch, Luid: 2);
        Assert.False(MatchesEligibleSample(target, integrated));
        Assert.False(MatchesEligibleSample(target, matching with { DedicatedBytes = 0 }));
        Assert.False(MatchesEligibleSample(target, matching with { Luid = 1 }));
        Assert.True(MatchesEligibleSample(target, matching));
    }

    [Theory]
    [InlineData("amd", 0x1002u)]
    [InlineData("intel", 0x8086u)]
    public void Acceptance_refuses_competing_inventory_Luid_even_outside_vendor_eligibility(
        string vendor, uint vendorId)
    {
        GpuAdapterStatus target = MakeTarget(vendorId);
        var other = new GpuAdapterStatus
        {
            DxgiLuid = target.DxgiLuid, VendorId = 0x10DE, DeviceId = 987,
            Name = "Unrelated fixture", IsSoftware = true
        };
        var inventory = new GpuInventoryStatus { Available = true, Source = "dxgi", Adapters = [other, target] };
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => SelectEligibleTarget(inventory, vendor, vendorId));
        inventory.Adapters[0] = new GpuAdapterStatus { DxgiLuid = 2, VendorId = 0x10DE, DeviceId = 987 };
        Assert.Same(target, SelectEligibleTarget(inventory, vendor, vendorId));
    }

    [Theory]
    [InlineData("amd", 0x1002u, "AMD Radeon(TM) 780M Graphics", false)]
    [InlineData("intel", 0x8086u, "Intel(R) Iris(R) Xe Graphics", false)]
    [InlineData("amd", 0x1002u, "AMD Radeon(TM) 780M Graphics", true)]
    [InlineData("intel", 0x8086u, "Intel(R) Iris(R) Xe Graphics", true)]
    public void Reserved_UMA_is_neither_a_second_discrete_adapter_nor_native_VRAM_evidence(
        string vendor, uint vendorId, string integratedName, bool integratedOnly)
    {
        var discrete = MakeTarget(vendorId);
        var integrated = new GpuAdapterStatus
        {
            DxgiLuid = 2, VendorId = vendorId, DeviceId = 222, Name = integratedName,
            DedicatedVideoMemoryBytes = 4L * 1024 * 1024 * 1024, SharedSystemMemoryBytes = 12L * 1024 * 1024 * 1024
        };
        var inventory = new GpuInventoryStatus { Available = true, Source = "dxgi", Adapters = [integrated, discrete] };

        if (integratedOnly)
        {
            inventory.Adapters.Remove(discrete);
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => SelectEligibleTarget(inventory, vendor, vendorId));
            return;
        }
        Assert.Same(discrete, SelectEligibleTarget(inventory, vendor, vendorId));
        Assert.Equal(4L * 1024 * 1024 * 1024, integrated.DedicatedVideoMemoryBytes);

        // Ignoring UMA as a candidate is not permission to ignore ambiguity
        // on the physical identity of the exact discrete target.
        var conflicting = new GpuAdapterStatus
        {
            DxgiLuid = discrete.DxgiLuid, VendorId = vendorId, DeviceId = integrated.DeviceId,
            Name = integrated.Name, DedicatedVideoMemoryBytes = integrated.DedicatedVideoMemoryBytes
        };
        inventory.Adapters = [discrete, conflicting];
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => SelectEligibleTarget(inventory, vendor, vendorId));
    }

    [Theory]
    [InlineData("amd", 0x1002u)]
    [InlineData("intel", 0x8086u)]
    public void Acceptance_refuses_competing_raw_sample_Luid_with_a_conflicting_tuple(
        string vendor, uint vendorId)
    {
        GpuAdapterStatus target = MakeTarget(vendorId);
        var sample = MakeSample(target);
        var other = sample with { VendorId = 0x10DE, DeviceId = 987, Name = "Unrelated fixture", DedicatedBytes = 1 };
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ConfirmObservation(target, vendor, [other, sample], sample.SampledUtc, sample.SampledUtc));
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
            ConfirmObservation(target, vendor, [sample, other], sample.SampledUtc, sample.SampledUtc));
    }

    [Theory]
    [InlineData("amd", 0x1002u)]
    [InlineData("intel", 0x8086u)]
    public void Acceptance_preserves_measured_zero_headroom_and_other_Luids(
        string vendor, uint vendorId)
    {
        GpuAdapterStatus target = MakeTarget(vendorId);
        var sample = MakeSample(target) with { SystemDedicatedUsageBytes = target.DedicatedVideoMemoryBytes };
        Assert.Same(sample, ConfirmObservation(target, vendor,
            [sample with { Luid = 2 }, sample], sample.SampledUtc, sample.SampledUtc));
    }

    [Theory]
    [InlineData("amd", 0x1002u, 256L, 0L, false)]
    [InlineData("amd", 0x1002u, 256L, 255L, false)]
    [InlineData("amd", 0x1002u, 0L, 0L, true)]
    [InlineData("amd", 0x1002u, 256L, 256L, true)]
    [InlineData("amd", 0x1002u, 256L, 512L, true)]
    [InlineData("intel", 0x8086u, 256L, 0L, false)]
    [InlineData("intel", 0x8086u, 256L, 255L, false)]
    [InlineData("intel", 0x8086u, 0L, 0L, true)]
    [InlineData("intel", 0x8086u, 256L, 256L, true)]
    [InlineData("intel", 0x8086u, 256L, 512L, true)]
    public void Acceptance_requires_the_production_status_to_observe_system_wide_usage(
        string vendor, uint vendorId, long processUsage, long systemUsage, bool accepted)
    {
        GpuAdapterStatus target = MakeTarget(vendorId);
        var sample = MakeSample(target) with { CurrentUsageBytes = processUsage, SystemDedicatedUsageBytes = systemUsage };
        if (accepted)
            Assert.Same(sample, ConfirmObservation(target, vendor, [sample], sample.SampledUtc, sample.SampledUtc));
        else
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() =>
                ConfirmObservation(target, vendor, [sample], sample.SampledUtc, sample.SampledUtc));
    }

    [Theory]
    [InlineData("amd", 0x1002u, "unchanged")]
    [InlineData("intel", 0x8086u, "unchanged")]
    [InlineData("amd", 0x1002u, "detached")]
    [InlineData("intel", 0x8086u, "unavailable")]
    [InlineData("amd", 0x1002u, "different-luid")]
    [InlineData("intel", 0x8086u, "different-device")]
    [InlineData("amd", 0x1002u, "different-name")]
    [InlineData("intel", 0x8086u, "different-capacity")]
    [InlineData("amd", 0x1002u, "competing-luid")]
    [InlineData("intel", 0x8086u, "replacement-vendor")]
    public void Acceptance_brackets_one_sample_with_fresh_inventory_of_the_exact_dedicated_target(
        string vendor, uint vendorId, string later)
    {
        GpuAdapterStatus before = MakeTarget(vendorId);
        var after = new GpuAdapterStatus
        {
            DxgiLuid = later == "different-luid" ? 2 : before.DxgiLuid,
            VendorId = later == "replacement-vendor" ? 0x10DE : vendorId,
            DeviceId = later == "different-device" ? 456u : before.DeviceId,
            Name = later == "different-name" ? "Replacement fixture" : "Fixture",
            DedicatedVideoMemoryBytes = later == "different-capacity" ? 12L << 30 : before.DedicatedVideoMemoryBytes
        };
        var first = new GpuInventoryStatus { Available = true, Source = "dxgi", Adapters = [before] };
        var second = new GpuInventoryStatus
        {
            Available = later != "unavailable", Source = "dxgi",
            Adapters = later == "detached" ? [] : later == "competing-luid"
                ? [after, new GpuAdapterStatus { DxgiLuid = after.DxgiLuid, VendorId = 0x10DE, IsSoftware = true }]
                : [after]
        };
        var sample = MakeSample(before);
        var order = new List<string>();
        GpuInventoryStatus ReadInventory()
        {
            order.Add("inventory");
            return order.Count == 1 ? first : second;
        }
        IReadOnlyList<GpuAdapterMemorySample> ReadSamples()
        {
            order.Add("sample");
            return [sample];
        }
        GpuAdapterMemorySample Read() => ReadFresh(vendor, vendorId, ReadInventory, ReadSamples,
            () => sample.SampledUtc);

        if (later == "unchanged")
            Assert.Same(sample, Read());
        else
            Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => Read());
        Assert.Equal(["inventory", "sample", "inventory"], order);
    }

    private static GpuAdapterStatus MakeTarget(uint vendorId) => new()
    {
        DxgiLuid = 1, VendorId = vendorId, DeviceId = 123, Name = "Fixture ",
        DedicatedVideoMemoryBytes = 8L * 1024 * 1024 * 1024
    };

    private static GpuAdapterMemorySample MakeSample(GpuAdapterStatus target) =>
        new(target.VendorId, target.DeviceId, target.Name.TrimEnd(), target.DedicatedVideoMemoryBytes,
            target.DedicatedVideoMemoryBytes, 0, DateTime.UnixEpoch, target.DxgiLuid!.Value, 0);

}
