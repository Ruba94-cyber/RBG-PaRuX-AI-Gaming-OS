using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

[Collection("VulkanDeviceStatic")]
public sealed class CorporateVulkanDeviceBindingTests : IDisposable
{
    private const string Complete = "  Vulkan2: AMD Radeon 780M Graphics (4096 MiB, 2048 MiB free)";
    private const string Other = "  Vulkan0: Other GPU (8192 MiB, 6000 MiB free)";

    public CorporateVulkanDeviceBindingTests() => VulkanDeviceSelector.ResetForTests();
    public void Dispose() => VulkanDeviceSelector.ResetForTests();

    [Theory]
    [InlineData("matched", true)]
    [InlineData("other-device-only", false)]
    [InlineData("same-card-names-in-windows", false)]
    [InlineData("same-card-names-in-vulkan", false)]
    [InlineData("repeated-vulkan-index", false)]
    [InlineData("unknown-free-memory", false)]
    [InlineData("insufficient-free-memory", false)]
    [InlineData("other-device-requested", false)]
    [InlineData("planned-device-requested", true)]
    public void Full_offload_cannot_use_another_or_unmeasured_adapter(string scenario, bool allowed)
    {
        GpuAdapterStatus planned = new() { Name = "AMD Radeon(TM) 780M Graphics" };
        GpuAdapterStatus other = new() { Name = "Other GPU" };
        GpuInventoryStatus inventory = new() { Available = true, Adapters = [planned, other] };
        var card = new VulkanDeviceSelector.VulkanDevice(2, "AMD Radeon 780M Graphics", 4096, 2048);
        var alternate = new VulkanDeviceSelector.VulkanDevice(0, "Other GPU", 12000, 11000);
        IReadOnlyList<VulkanDeviceSelector.VulkanDevice> listed = [card, alternate];
        if (scenario == "other-device-only") listed = [alternate];
        if (scenario == "same-card-names-in-windows")
            inventory.Adapters.Add(new() { Name = "AMD Radeon 780M Graphics" });
        if (scenario == "same-card-names-in-vulkan") listed = [card, card with { Index = 1 }];
        if (scenario == "repeated-vulkan-index") listed = [card, alternate with { Index = 2 }];
        if (scenario == "unknown-free-memory") listed = [card with { FreeMib = -1 }, alternate];
        if (scenario == "insufficient-free-memory") listed = [card with { FreeMib = 2047 }, alternate];
        string? explicitDevice = scenario switch
        {
            "other-device-requested" => "Vulkan0",
            "planned-device-requested" => "Vulkan2",
            _ => null
        };

        var choice = VulkanDeviceSelector.SelectForPlannedAdapter(listed, inventory, planned, 2048, explicitDevice, null);
        Assert.Equal(!allowed, choice.CpuFallback);
        Assert.Equal(allowed ? "Vulkan2" : null, choice.Device);
    }

    [Theory]
    [InlineData(Complete + "\r\n" + Other + "\r\n", true)]
    [InlineData("Available devices:\n" + Complete + "   ", true)]
    [InlineData("  Vulkan2: AMD Radeon 780M Graphics (4096 MiB, 2048 MiB free", false)]
    [InlineData(Complete + " contradictory trailing text", false)]
    [InlineData(Complete + "\n  Vulkan2: Other GPU (8192 MiB, 6000 MiB free", false)]
    [InlineData(Complete + "\n  Vulkan3: Other GPU (8192 MiB, 6000 MiB free", false)]
    [InlineData(Complete + "\n  Vulkan3: Other GPU (4096 MiB, 6000 MiB free)", false)]
    [InlineData(Complete + "\n  Vulkan999999999999: Other GPU (8192 MiB, 6000 MiB free)", false)]
    [InlineData("  Vulkan2: AMD Radeon 780M Graphics (4096 MiB)", false)]
    public async Task Corporate_async_selection_requires_whole_consistent_runtime_listing(string output, bool allowed)
    {
        GpuAdapterStatus planned = new() { Name = "AMD Radeon(TM) 780M Graphics" };
        GpuInventoryStatus inventory = new() { Available = true, Adapters = [planned] };
        VulkanDeviceSelector.ListDevicesOverrideForTests = (_, _) => Task.FromResult(output);

        var choice = await VulkanDeviceSelector.ChooseAsync(inventory, 2048, "Vulkan2",
            CancellationToken.None, plannedAdapter: planned);

        Assert.Equal(allowed ? "Vulkan2" : null, choice.Device);
        Assert.Equal(!allowed, choice.CpuFallback);
        Assert.Equal(!allowed, choice.UsedFallback);
    }

    [Fact]
    public async Task A_previous_ordinary_failure_does_not_follow_a_reused_ordinal_into_Corporate()
    {
        const long mib = 1024L * 1024L;
        var original = new GpuAdapterStatus
        {
            Name = "Former GPU", VendorId = 0x10DE, DeviceId = 123, DxgiLuid = 10, DedicatedVideoMemoryBytes = 8192 * mib
        };
        var replacement = new GpuAdapterStatus
        {
            Name = "AMD Radeon 780M Graphics", VendorId = 0x1002, DeviceId = 456, DxgiLuid = 20
        };
        var other = new GpuAdapterStatus
        {
            Name = "Other GPU", VendorId = 0x1002, DeviceId = 789, DxgiLuid = 30, DedicatedVideoMemoryBytes = 8192 * mib
        };
        var oldInventory = new GpuInventoryStatus { Available = true, Adapters = [original] };
        var current = new GpuInventoryStatus { Available = true, Adapters = [replacement, other] };
        string? previous = Environment.GetEnvironmentVariable(VulkanDeviceSelector.UserDeviceEnvironmentVariable);
        try
        {
            Environment.SetEnvironmentVariable(VulkanDeviceSelector.UserDeviceEnvironmentVariable, null);
            var prior = VulkanDeviceSelector.Select(
                VulkanDeviceSelector.ParseDevices("Vulkan2: Former GPU (8192 MiB, 6000 MiB free)"), oldInventory, 2048);
            Assert.Equal("Vulkan2", prior.Device);
            VulkanDeviceSelector.MarkFailed(prior.Device);

            VulkanDeviceSelector.ListDevicesOverrideForTests = (_, _) => Task.FromResult(Complete + "\n" + Other);
            var corporate = await VulkanDeviceSelector.ChooseAsync(current, 2048, "Vulkan2", default, plannedAdapter: replacement);
            Assert.Equal("Vulkan2", corporate.Device);
            Assert.False(corporate.CpuFallback);

            var ordinary = await VulkanDeviceSelector.ChooseAsync(current, 2048, null, default);
            // The original ordinary ordinal cache remains in force.
            Assert.Equal("Vulkan0", ordinary.Device);
        }
        finally { Environment.SetEnvironmentVariable(VulkanDeviceSelector.UserDeviceEnvironmentVariable, previous); }
    }

    [Fact]
    public void A_positive_explicit_health_refusal_still_prevents_planned_offload()
    {
        var planned = new GpuAdapterStatus { Name = "AMD Radeon 780M Graphics" };
        var current = new GpuInventoryStatus { Available = true, Adapters = [planned] };
        var choice = VulkanDeviceSelector.SelectForPlannedAdapter(VulkanDeviceSelector.ParseDevices(Complete),
            current, planned, 2048, null, _ => false);
        Assert.True(choice.CpuFallback);
        Assert.Null(choice.Device);
    }

    [Fact]
    public async Task Corporate_absent_runtime_does_not_name_a_gpu_and_standard_keeps_its_default()
    {
        string isolated = Path.Combine(Path.GetTempPath(), "parux-missing-vulkan-" + Guid.NewGuid().ToString("N"));
        using IDisposable root = LocalAiPaths.UseRootForTests(isolated);
        using IDisposable state = LocalAiPaths.UseStateDirForTests(Path.Combine(isolated, "state"));
        GpuAdapterStatus planned = new() { Name = "AMD Radeon 780M Graphics" };
        GpuInventoryStatus inventory = new() { Available = true, Adapters = [planned] };
        Assert.False(File.Exists(Path.Combine(LocalAiPaths.RuntimeVulkanPath, LocalAiPaths.LlamaServerExecutable)));

        var strict = await VulkanDeviceSelector.ChooseAsync(inventory, 2048, null,
            CancellationToken.None, plannedAdapter: planned);
        var ordinary = await VulkanDeviceSelector.ChooseAsync(inventory, 2048, null, CancellationToken.None);
        var explicitChoice = await VulkanDeviceSelector.ChooseAsync(inventory, 2048, "Vulkan7", CancellationToken.None);

        Assert.True(strict.CpuFallback);
        Assert.True(strict.UsedFallback);
        Assert.Null(strict.Device);
        Assert.False(ordinary.CpuFallback);
        Assert.Equal(VulkanDeviceSelector.DefaultDevice, ordinary.Device);
        Assert.Equal("Vulkan7", explicitChoice.Device);
        Assert.False(explicitChoice.UsedFallback);
    }

    [Fact]
    public async Task Corporate_report_after_cancel_does_not_admit_a_gpu()
    {
        GpuAdapterStatus planned = new() { Name = "AMD Radeon 780M Graphics" };
        GpuInventoryStatus inventory = new() { Available = true, Adapters = [planned] };
        using var cancelled = new CancellationTokenSource();
        VulkanDeviceSelector.ListDevicesOverrideForTests = (_, _) =>
        {
            cancelled.Cancel();
            return Task.FromResult(Complete);
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            VulkanDeviceSelector.ChooseAsync(inventory, 2048, "Vulkan2", cancelled.Token, plannedAdapter: planned));
    }

}
