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
    private static GpuAdapterMemorySample ReadFresh(DxgiGpuMemorySampler sampler, string vendor, uint vendorId)
    {
        // Check inventory independently: the sampler omits adapters whose DXGI local query fails.
        GpuInventoryStatus inventory = new GpuInventoryService().GetStatus();
        Assert.True(inventory.Available && inventory.Source == "dxgi", "BLOCKED: native DXGI inventory is unavailable.");
        GpuAdapterStatus[] eligible = inventory.Adapters.Where(a => !a.IsSoftware
            && a.VendorId == vendorId && a.DedicatedVideoMemoryBytes > 2L * 1024 * 1024 * 1024).ToArray();
        Assert.True(eligible.Length == 1,
            $"BLOCKED: expected exactly one eligible {vendor} adapter with more than 2 GiB of dedicated VRAM; found {eligible.Length}.");
        GpuAdapterStatus target = eligible[0];

        DateTime startedUtc = DateTime.UtcNow;
        GpuAdapterMemorySample[] samples = sampler.Sample().Where(s => MatchesEligibleSample(target, s)).ToArray();
        Assert.True(samples.Length == 1, "BLOCKED: the requested adapter did not produce an unambiguous DXGI local memory sample.");
        GpuAdapterMemorySample sample = samples[0];
        DateTime now = DateTime.UtcNow;
        Assert.True(sample.SampledUtc >= startedUtc && sample.SampledUtc <= now
            && now - sample.SampledUtc <= CachedGpuPerformanceTelemetrySnapshotProvider.MaximumSampleAge,
            "BLOCKED: the native sample is stale or has an invalid timestamp.");
        Assert.True(sample.Luid != 0 && sample.DeviceId == target.DeviceId
            && sample.Name == target.Name.TrimEnd('\0', ' ') && !string.IsNullOrWhiteSpace(sample.Name)
            && sample.DedicatedBytes == target.DedicatedVideoMemoryBytes,
            "BLOCKED: the native sample cannot be matched to the requested dedicated adapter.");
        Assert.True(sample.BudgetBytes > 0 && sample.CurrentUsageBytes >= 0,
            "BLOCKED: local DXGI budget or process usage is invalid.");
        Assert.True(sample.SystemDedicatedUsageBytes is >= 0,
            "BLOCKED: PDH did not report valid system-wide dedicated usage for the adapter's unique LUID.");

        var hardware = new RuntimeHardwareProfile(true, true, "text-vulkan", vendor, sample.Name,
            sample.DedicatedBytes, 0, 0, false, "dxgi")
        {
            SelectedDxgiLuid = target.DxgiLuid, SelectedDxgiDeviceId = target.DeviceId
        };
        var snapshot = new GpuPerformanceTelemetrySnapshot(now, Array.Empty<GpuPerformanceTelemetryDto>(), samples);
        long? headroom = RuntimeGpuMemoryBudget.TryResolveAvailableDedicatedGpuBytes(hardware, snapshot, now);
        Assert.True(headroom is >= 0 && headroom <= sample.DedicatedBytes && headroom <= sample.BudgetBytes,
            "Production admission did not expose a valid dedicated headroom measurement.");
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

}
