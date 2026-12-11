using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeHardwareAdvisorPresenterTests
{
    [Theory]
    [InlineData("amd")]
    [InlineData("intel")]
    public void Normalized_shared_gpu_is_eligible_without_legacy_Nvidia_evidence(string vendor)
    {
        var hardware = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true,
            GpuAdapters = [new GpuAdapterStatus { IsSoftware = false }],
            AcceleratorProfile = new RuntimeAcceleratorProfile
            {
                Vendor = vendor,
                GpuPresent = true,
                AcceleratorEligible = true,
                Backend = "text-vulkan",
                SharedMemoryPrimary = true
            }
        };

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false);

        Assert.Contains("Vulkan is eligible", text);
        Assert.Contains("does not confirm that inference is currently using the GPU", text);
        Assert.Contains("shared system RAM, not an additional dedicated memory pool", text);
        Assert.Contains("Optimize for this PC", text);
        Assert.DoesNotContain("NVIDIA", text);
    }

    [Theory]
    [InlineData(false, "GPU inventory is unavailable")]
    [InlineData(true, "inventory reported no physical GPU")]
    public void Software_only_does_not_authorize_optimization_and_failed_inventory_is_unknown(bool available, string expected)
    {
        var hardware = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = available,
            GpuLargestDedicatedVideoMemoryBytes = 16L * 1024 * 1024 * 1024,
            GpuAdapters = [new GpuAdapterStatus { IsSoftware = true, DedicatedVideoMemoryBytes = 16L * 1024 * 1024 * 1024 }]
        };

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false);

        Assert.Contains(expected, text);
        Assert.DoesNotContain("Optimize for this PC", text);
        Assert.DoesNotContain("running on CPU", text);
    }

    [Fact]
    public void Physical_inventory_without_normalized_backend_is_not_eligibility()
    {
        var hardware = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true,
            GpuAdapters = [new GpuAdapterStatus { VendorId = 0x1002 }]
        };

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false);

        Assert.Contains("physical GPU was detected", text);
        Assert.Contains("no eligible text accelerator backend was confirmed", text);
        Assert.DoesNotContain("Optimize for this PC", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Software_only_inventory_conflicting_with_cached_Nvidia_probe_is_not_current_or_eligible(bool normalized)
    {
        var hardware = NvidiaHardware();
        hardware.GpuAdapters = [new GpuAdapterStatus { IsSoftware = true }];
        if (!normalized)
            hardware.AcceleratorProfile = null;

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false);

        Assert.Contains("inventory reported no physical GPU, but other GPU evidence disagrees", text);
        Assert.DoesNotContain("physical GPU was detected", text);
        Assert.DoesNotContain(" is eligible ", text);
        Assert.DoesNotContain("Optimize for this PC", text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Positive_Nvidia_probe_with_unavailable_inventory_is_historical_evidence_only(bool normalized)
    {
        var hardware = NvidiaHardware();
        hardware.GpuInventoryAvailable = false;
        hardware.GpuAdapters = [];
        if (!normalized)
            hardware.AcceleratorProfile = null;

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false);

        Assert.Contains("NVIDIA probe provides GPU evidence that may be cached", text);
        Assert.DoesNotContain("physical GPU was detected", text);
        Assert.DoesNotContain(" is eligible ", text);
        Assert.DoesNotContain("Optimize for this PC", text);
    }

    [Theory]
    [InlineData("amd", false, false, false)]
    [InlineData("intel", false, false, false)]
    [InlineData("amd", true, true, false)]
    [InlineData("intel", true, true, false)]
    [InlineData("amd", true, false, true)]
    [InlineData("intel", true, false, true)]
    public void Normalized_profile_cannot_authorize_tuning_when_inventory_is_incomplete(
        string vendor, bool available, bool hasError, bool invalidRow)
    {
        var hardware = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = available,
            GpuInventoryError = hasError ? "enumeration-incomplete" : null,
            GpuAdapters = [new GpuAdapterStatus { VendorId = vendor == "amd" ? 0x1002u : 0x8086u }],
            AcceleratorProfile = new()
            {
                Vendor = vendor, GpuPresent = true, AcceleratorEligible = true, Backend = "text-vulkan"
            }
        };
        if (invalidRow)
            hardware.GpuAdapters.Add(null!); // JSON can carry a null element despite the DTO annotation.
        var benchmark = new RuntimePerformanceProfileSelection
        {
            DecodeTokensPerSecond = 24.4,
            TimeToFirstTokenMilliseconds = 1560,
            Profile = new LlamaPerformanceProfileDto { SpeculativeType = "none" }
        };

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, benchmark, italian: false);

        Assert.Contains("GPU inventory is unavailable", text);
        Assert.Contains("saved benchmark matched by model path measured 24.4 decode tok/s", text);
        Assert.DoesNotContain("physical GPU was detected", text);
        Assert.DoesNotContain("Vulkan is eligible", text);
        Assert.DoesNotContain("Speculative decoding:", text);
        Assert.DoesNotContain("Re-run optimization", text);
        Assert.DoesNotContain("Ottimizza per questo PC",
            RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: true));
    }

    [Theory]
    [InlineData(false, "text-vulkan")]
    [InlineData(true, "cpu")]
    public void Inconsistent_accelerator_profile_does_not_authorize_optimization(bool physical, string backend)
    {
        var hardware = new RuntimeManagerHardwareStatus
        {
            AcceleratorProfile = new RuntimeAcceleratorProfile
            {
                GpuPresent = physical,
                AcceleratorEligible = true,
                Backend = backend
            }
        };

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false);

        Assert.DoesNotContain(" is eligible ", text);
        Assert.DoesNotContain("Optimize for this PC", text);
    }

    [Theory]
    [InlineData(null, 1200, false)]
    [InlineData("unrecognized", 1200, false)]
    [InlineData("nvidia-device-telemetry", -1, false)]
    [InlineData("nvidia-device-telemetry", 0, true)]
    [InlineData("windows-system-dedicated-usage", 1200, true)]
    public void Whole_adapter_usage_is_shown_only_for_observed_numbers_and_not_as_model_usage(
        string? source, int used, bool shown)
    {
        var hardware = NvidiaHardware();
        hardware.TextLoad = new RuntimeTextLoadReport { VramUsedMib = used, VramUsedSource = source };

        string en = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false);
        string it = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: true);

        Assert.Equal(shown, en.Contains("does not identify its active adapter", StringComparison.Ordinal));
        Assert.Equal(shown, it.Contains("non identifica il suo adattatore attivo", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("windows-system-dedicated-usage", 0, "Windows dedicated-memory counter", "0 MiB")]
    [InlineData("windows-system-dedicated-usage", 2480, "Windows dedicated-memory counter", "2,480 MiB")]
    [InlineData("nvidia-device-telemetry", 1000, "NVIDIA device telemetry", "1,000 MiB")]
    public void Attested_whole_adapter_usage_is_visible_even_while_text_is_not_resident(
        string source, int used, string sourceLabel, string amount)
    {
        var hardware = NvidiaHardware();
        hardware.TextLoad = null;
        hardware.DedicatedVramUsage = new RuntimeDedicatedVramUsage(used, source);
        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false);
        Assert.Contains(sourceLabel, text);
        Assert.Contains(amount + " of dedicated VRAM", text);
        Assert.Contains("not shared RAM or allocation by the text model", text);
    }

    [Fact]
    public void Unknown_or_shared_or_inventory_conflicting_usage_cannot_borrow_an_old_measurement()
    {
        var hardware = NvidiaHardware();
        hardware.TextLoad = new RuntimeTextLoadReport { VramUsedMib = 1024, VramUsedSource = "nvidia-device-telemetry" };
        hardware.DedicatedVramUsage = new RuntimeDedicatedVramUsage(35, "stale-estimate");
        Assert.DoesNotContain("of dedicated VRAM in use", RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false));
        hardware.DedicatedVramUsage = new RuntimeDedicatedVramUsage(0, "windows-system-dedicated-usage");
        hardware.AcceleratorProfile!.SharedMemoryPrimary = true;
        Assert.DoesNotContain("of dedicated VRAM in use", RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false));
        hardware.AcceleratorProfile.SharedMemoryPrimary = false;
        hardware.GpuAdapters.Clear();
        Assert.DoesNotContain("of dedicated VRAM in use", RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false));
    }

    [Fact]
    public void Root_status_carries_the_same_bounded_observation_before_the_residency_branch()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string server = Path.Combine(root.FullName, "src", "PaRuX.Server");
        string logic = File.ReadAllText(Path.Combine(server, "RuntimeManagerService.cs"));
        int sample = logic.IndexOf("result.DedicatedVramUsage = new(measured, usedSource);", StringComparison.Ordinal);
        int resident = logic.IndexOf("if (textResident)", sample, StringComparison.Ordinal);
        Assert.True(sample >= 0 && resident > sample);
        Assert.Contains("if (usedMib is >= 0 and int measured && usedSource is not null)", logic);
        string endpoint = File.ReadAllText(Path.Combine(server, "RuntimeHardwareEndpointExtensions.cs"));
        Assert.Contains("DedicatedVramUsage = shaped.DedicatedVramUsage", endpoint);
        Assert.Contains("DedicatedVramUsage = status.DedicatedVramUsage", endpoint);
    }

    [Fact]
    public void Historical_speed_does_not_claim_current_gpu_use_or_a_best_fit()
    {
        var hardware = NvidiaHardware();
        var benchmark = new RuntimePerformanceProfileSelection
        {
            DecodeTokensPerSecond = 24.4,
            TimeToFirstTokenMilliseconds = 1560,
            Profile = new LlamaPerformanceProfileDto { SpeculativeType = "none" }
        };

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, benchmark, italian: true);

        Assert.Contains("CUDA è idoneo", text);
        Assert.Contains("24,4 tok/s in decodifica", text);
        Assert.Contains("Non verifica il file del modello, il backend o la velocità attuali", text);
        Assert.Contains("1560 ms", text);
        Assert.DoesNotContain("12GB", text);
        Assert.DoesNotContain("running on CPU", text);

        hardware.AcceleratorProfile = null;
        text = RuntimeHardwareAdvisorPresenter.Build(hardware, benchmark, italian: false);
        Assert.Contains("no eligible text accelerator backend was confirmed", text);
        Assert.Contains("saved benchmark matched by model path measured 24.4 decode tok/s", text);
        Assert.DoesNotContain("Re-run optimization", text);
        Assert.DoesNotContain("best fit", text);
    }

    [Fact]
    public void Gaming_does_not_get_an_optimization_prompt()
    {
        var hardware = NvidiaHardware();
        hardware.GamingActive = true;

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: true);

        Assert.Contains("CUDA è idoneo", text);
        Assert.DoesNotContain("Ottimizza per questo PC", text);
    }

    [Fact]
    public void Pending_Gaming_shutdown_keeps_history_but_suppresses_tuning()
    {
        var hardware = NvidiaHardware();
        hardware.GamingShutdownPending = true;
        var benchmark = new RuntimePerformanceProfileSelection
        {
            DecodeTokensPerSecond = 24.4,
            TimeToFirstTokenMilliseconds = 1560,
            Profile = new LlamaPerformanceProfileDto { SpeculativeType = "none" }
        };

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, benchmark, italian: false);

        Assert.Contains("24.4 decode tok/s", text);
        Assert.DoesNotContain("Speculative decoding:", text);
        Assert.DoesNotContain("Re-run optimization", text);
        Assert.DoesNotContain("Optimize for this PC",
            RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false));
    }

    private static RuntimeManagerHardwareStatus NvidiaHardware() => new()
    {
        GpuInventoryAvailable = true,
        GpuAdapters = [new GpuAdapterStatus { VendorId = 0x10de }],
        VramTotalMib = 8192,
        AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true,
            AcceleratorEligible = true,
            Backend = "text-cuda",
            Vendor = "nvidia-legacy"
        }
    };
}
