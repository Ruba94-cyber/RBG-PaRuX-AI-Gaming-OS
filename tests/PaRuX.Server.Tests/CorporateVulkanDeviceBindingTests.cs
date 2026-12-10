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
