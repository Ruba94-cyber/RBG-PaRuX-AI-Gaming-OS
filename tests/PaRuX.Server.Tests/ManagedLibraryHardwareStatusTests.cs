using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedLibraryHardwareStatusTests
{
    private const long MiB = 1024L * 1024;

    [Theory]
    [InlineData("amd", 0, "0")]
    [InlineData("intel", 1234, "1,234")]
    public void Normalized_status_uses_current_exact_capacity_and_independent_measured_usage(string vendor, int used, string amount)
    {
        var hardware = Fixture(vendor, used);
        hardware.ActiveRole = "coding";
        hardware.ActiveProfile = "work";
        hardware.GamingActive = true;
        string english = RuntimeHardwareAdvisorPresenter.BuildManagedLibraryStatus(hardware, false);
        string italian = RuntimeHardwareAdvisorPresenter.BuildManagedLibraryStatus(hardware, true);
        Assert.Contains("16,384 MiB dedicated VRAM", english);
        Assert.Contains(amount + " MiB in use across the adapter", english);
        Assert.Contains("not the text model’s allocation", english);
        Assert.Contains("role “coding” loaded (work)", english);
        Assert.Contains("Gaming Mode active (loads blocked)", english);
        Assert.Contains("16.384 MiB di VRAM dedicata", italian);
        Assert.Contains("sull’adattatore (ultimo campione Core", italian);
        Assert.DoesNotContain("55,555", english); // stale legacy total
        Assert.DoesNotContain("123", english); // stale legacy free
        Assert.DoesNotContain("%", english);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-source")]
    [InlineData("negative")]
    [InlineData("over-capacity")]
    public void No_usage_is_inferred_from_legacy_or_headroom_data(string fault)
    {
        var hardware = Fixture("amd", 0);
        hardware.DedicatedVramUsage = fault switch
        {
            "missing" => null,
            "wrong-source" => new(0, "nvidia-device-telemetry"),
            "negative" => new(-1, "windows-system-dedicated-usage"),
            _ => new(16_385, "windows-system-dedicated-usage")
        };
        hardware.TextLoad = new() { VramUsedMib = 111, VramUsedSource = "windows-system-dedicated-usage" };
        hardware.AcceleratorProfile!.DedicatedHeadroom = new(0, DateTime.UnixEpoch);
        string text = RuntimeHardwareAdvisorPresenter.BuildManagedLibraryStatus(hardware, false);
        Assert.Contains("16,384 MiB dedicated VRAM", text);
        Assert.Contains("dedicated VRAM use not measured", text);
        Assert.DoesNotContain("0 MiB in use", text);
        Assert.DoesNotContain("111 MiB", text);
        Assert.DoesNotContain("free", text);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("missing-inventory")]
    [InlineData("changed-capacity")]
    [InlineData("swapped-vendor")]
    [InlineData("unplugged")]
    public void Contradictory_or_missing_inventory_cannot_become_dedicated_capacity_or_usage(string fault)
    {
        var hardware = Fixture("intel", 0);
        var selected = hardware.GpuAdapters[0];
        switch (fault)
        {
            case "duplicate":
                hardware.GpuAdapters.Add(new() { Index = 1, VendorId = selected.VendorId, Name = selected.Name,
                    DedicatedVideoMemoryBytes = selected.DedicatedVideoMemoryBytes });
                break;
            case "missing-inventory": hardware.GpuInventoryAvailable = false; break;
            case "changed-capacity": selected.DedicatedVideoMemoryBytes = 8192 * MiB; break;
            case "swapped-vendor": selected.VendorId = 0x1002; break;
            case "unplugged": hardware.GpuAdapters.Clear(); break;
        }
        string text = RuntimeHardwareAdvisorPresenter.BuildManagedLibraryStatus(hardware, false);
        Assert.Contains(fault == "unplugged" ? "GPU observations disagree" : "not confirmed by the current inventory", text);
        Assert.DoesNotContain("MiB", text);
        Assert.DoesNotContain("no capable GPU", text);
    }

    [Fact]
    public void Uma_and_a_small_unqualified_pool_do_not_become_independent_vram()
    {
        var hardware = Fixture("amd", 0);
        var accelerator = hardware.AcceleratorProfile!;
        var actual = hardware.GpuAdapters[0];
        actual.Name = accelerator.AdapterName = "AMD Radeon 780M Graphics";
        actual.DedicatedVideoMemoryBytes = 4096 * MiB;
        actual.SharedSystemMemoryBytes = accelerator.SharedSystemMemoryLimitBytes = 8192 * MiB;
        accelerator.SharedMemoryPrimary = true;
        accelerator.DedicatedVideoMemoryBytes = 0;
        string uma = RuntimeHardwareAdvisorPresenter.BuildManagedLibraryStatus(hardware, false);
        Assert.Contains("8,192 MiB shared system RAM (not VRAM)", uma);
        Assert.DoesNotContain("4,096", uma);
        Assert.DoesNotContain("in use across", uma);

        actual.Name = accelerator.AdapterName = "AMD unqualified small fixture";
        actual.DedicatedVideoMemoryBytes = accelerator.DedicatedVideoMemoryBytes = 1024 * MiB;
        actual.SharedSystemMemoryBytes = accelerator.SharedSystemMemoryLimitBytes = 512 * MiB;
        accelerator.SharedMemoryPrimary = false;
        string unknown = RuntimeHardwareAdvisorPresenter.BuildManagedLibraryStatus(hardware, false);
        Assert.Contains("independent dedicated-memory pool is not confirmed", unknown);
        Assert.DoesNotContain("MiB", unknown);
    }

    [Fact]
    public void Old_probe_and_empty_inventory_are_unknown_and_confirmed_absent_respectively()
    {
        var legacy = new RuntimeManagerHardwareStatus { GpuDetected = true, VramTotalMib = 8192 };
        string uncertain = RuntimeHardwareAdvisorPresenter.BuildManagedLibraryStatus(legacy, false);
        Assert.Contains("GPU detection unavailable", uncertain);
        Assert.DoesNotContain("8,192", uncertain);
        Assert.DoesNotContain("No GPU detected", uncertain);
        legacy.GpuInventorySource = "dxgi";
        legacy.GpuInventoryAvailable = true;
        string conflicting = RuntimeHardwareAdvisorPresenter.BuildManagedLibraryStatus(legacy, false);
        Assert.Contains("GPU observations disagree", conflicting);
        Assert.DoesNotContain("No GPU detected", conflicting);

        legacy.VramTotalMib = 0;
        legacy.GpuDetected = false;
        Assert.Contains("No GPU detected", RuntimeHardwareAdvisorPresenter.BuildManagedLibraryStatus(legacy, false));
    }

    internal static RuntimeManagerHardwareStatus Fixture(string vendor, int used) => new()
    {
        GpuDetected = true, GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
        VramTotalMib = 55_555, VramFreeMib = 123,
        DedicatedVramUsage = new(used, "windows-system-dedicated-usage"),
        GpuAdapters = [new() { Index = 0, Name = "Discrete fixture", VendorId = vendor == "amd" ? 0x1002u : 0x8086u,
            DedicatedVideoMemoryBytes = 16_384 * MiB }],
        AcceleratorProfile = new() { AdapterName = "Discrete fixture", Vendor = vendor,
            GpuPresent = true, AcceleratorEligible = true, Backend = "text-vulkan", InventorySource = "dxgi",
            DedicatedVideoMemoryBytes = 16_384 * MiB }
    };
}
