using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeHardwareAdvisorPresenterTests
{
    [Fact]
    public void Physical_inventory_lists_each_adapter_without_borrowing_usage_or_summing_memory()
    {
        const long mib = 1024L * 1024;
        var snapshot = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
            GpuAdapters =
            [
                new() { Index = 0, Name = "AMD Radeon 780M Graphics", VendorId = 0x1002, DedicatedVideoMemoryBytes = 4096 * mib,
                    DedicatedSystemMemoryBytes = 64 * mib, SharedSystemMemoryBytes = 8192 * mib },
                new() { Index = 1, Name = "Intel discrete", VendorId = 0x8086, DedicatedVideoMemoryBytes = 12288 * mib,
                    SharedSystemMemoryBytes = 8192 * mib },
                new() { Index = 2, Name = "software fixture", IsSoftware = true },
            ],
            VramTotalMib = 49152,
            VramFreeMib = 1234,
            DedicatedVramUsage = new(8888, "windows-system-dedicated-usage")
        };
        string text = RuntimeHardwareAdvisorPresenter.BuildPhysicalInventory(snapshot, false);
        Assert.Contains("AMD Radeon 780M Graphics · Windows video reservation (part of system RAM, not dedicated VRAM): 4,096 MiB · dedicated system: 64 MiB · shared system limit: 8,192 MiB", text);
        Assert.DoesNotContain("dedicated video: 4,096 MiB", text);
        Assert.Contains("parte della RAM di sistema, non VRAM dedicata",
            RuntimeHardwareAdvisorPresenter.BuildPhysicalInventory(snapshot, true));
        Assert.Contains("Intel discrete · dedicated video: 12,288 MiB · dedicated system: 0 MiB · shared system limit: 8,192 MiB", text);
        Assert.Contains("not live free or used memory", text);
        Assert.Contains("does not select it", text);
        Assert.DoesNotContain("software fixture", text);
        Assert.DoesNotContain("49,152", text);
        Assert.DoesNotContain("1,234", text);
        Assert.DoesNotContain("8,888", text);
        Assert.DoesNotContain("16,384", text);
    }

    [Theory]
    [InlineData("non-dxgi")]
    [InlineData("missing-source")]
    [InlineData("duplicate")]
    [InlineData("negative-index")]
    [InlineData("negative-dedicated")]
    [InlineData("negative-shared")]
    [InlineData("negative-system")]
    [InlineData("over-limit")]
    public void Rejected_capacity_inventory_cannot_recommend_text_backend_or_tuning(string fault)
    {
        var hardware = NvidiaHardware();
        hardware.AcceleratorProfile!.Vendor = "amd";
        hardware.AcceleratorProfile.Backend = "text-vulkan";
        hardware.VramTotalMib = 0;
        hardware.GpuAdapters = [new() { Index = 4, VendorId = 0x1002, DedicatedVideoMemoryBytes = 8L << 30 }];
        switch (fault)
        {
            case "non-dxgi": hardware.GpuInventorySource = "runtime-fallback"; break;
            case "missing-source": hardware.GpuInventorySource = "unavailable"; break;
            case "duplicate": hardware.GpuAdapters.Add(new() { Index = 4, VendorId = 0x8086 }); break;
            case "negative-index": hardware.GpuAdapters[0].Index = -1; break;
            case "negative-dedicated": hardware.GpuAdapters[0].DedicatedVideoMemoryBytes = -1; break;
            case "negative-shared": hardware.GpuAdapters[0].SharedSystemMemoryBytes = -1; break;
            case "negative-system": hardware.GpuAdapters[0].DedicatedSystemMemoryBytes = -1; break;
            case "over-limit": hardware.GpuAdapters = Enumerable.Range(0, 65).Select(i => new GpuAdapterStatus { Index = i }).ToList(); break;
        }
        hardware.DedicatedVramUsage = new(0, "windows-system-dedicated-usage");
        var historical = new RuntimePerformanceProfileSelection
        {
            DecodeTokensPerSecond = 24.4, TimeToFirstTokenMilliseconds = 1560,
            Profile = new() { SpeculativeType = "none" }
        };

        Assert.Contains("inventory unavailable", RuntimeHardwareAdvisorPresenter.BuildPhysicalInventory(hardware, italian: false));
        string en = RuntimeHardwareAdvisorPresenter.Build(hardware, historical, italian: false);
        string it = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: true);
        Assert.Contains("GPU inventory is unavailable", en);
        Assert.DoesNotContain("Vulkan is eligible", en);
        Assert.DoesNotContain("Speculative decoding", en);
        Assert.DoesNotContain("Re-run optimization", en);
        Assert.DoesNotContain("Ottimizza per questo PC", it);
        Assert.Contains("saved benchmark matched by model path", en);
        Assert.DoesNotContain("0 MiB of dedicated VRAM in use across one graphics adapter", en);
        Assert.DoesNotContain("Windows dedicated-memory counter", en);
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("fallback")]
    [InlineData("failed")]
    [InlineData("missing")]
    [InlineData("partial")]
    [InlineData("duplicate")]
    [InlineData("negative")]
    [InlineData("over-limit")]
    public void Physical_details_do_not_show_stale_or_partially_observed_capacities(string problem)
    {
        var snapshot = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
            GpuAdapters = [new() { Name = "Prior GPU", SharedSystemMemoryBytes = 1024 }]
        };
        switch (problem)
        {
            case "unavailable": snapshot.GpuInventoryAvailable = false; break;
            case "fallback": snapshot.GpuInventorySource = "runtime-fallback"; break;
            case "failed": snapshot.GpuInventoryError = "incomplete"; break;
            case "missing": snapshot.GpuAdapters = null!; break;
            case "partial": snapshot.GpuAdapters.Add(null!); break;
            case "duplicate": snapshot.GpuAdapters.Add(new() { Index = 0 }); break;
            case "negative": snapshot.GpuAdapters[0].SharedSystemMemoryBytes = -1; break;
            case "over-limit": snapshot.GpuAdapters = Enumerable.Range(0, 65).Select(i => new GpuAdapterStatus { Index = i }).ToList(); break;
        }
        Assert.Equal("Complete physical GPU inventory unavailable.",
            RuntimeHardwareAdvisorPresenter.BuildPhysicalInventory(snapshot, false));
    }

    [Fact]
    public void Empty_complete_inventory_and_small_nonzero_capacity_are_distinct_and_localized()
    {
        var snapshot = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
            GpuAdapters = [new() { Name = "Software", IsSoftware = true }]
        };
        Assert.Contains("no physical graphics adapters", RuntimeHardwareAdvisorPresenter.BuildPhysicalInventory(snapshot, false));
        snapshot.GpuAdapters = [new() { Name = "bad/name", DedicatedVideoMemoryBytes = 100 }];
        string italian = RuntimeHardwareAdvisorPresenter.BuildPhysicalInventory(snapshot, true);
        Assert.Contains("Adattatore grafico · video dedicata: <1 MiB", italian);
        Assert.Contains("La RAM condivisa non è VRAM aggiuntiva", italian);
        Assert.DoesNotContain("bad/name", italian);
    }

    [Fact]
    public void Windows_runtime_manager_discloses_only_its_current_inventory_snapshot()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "RuntimeManagerView.cs"));
        Assert.Contains("RuntimeManager_PhysicalGpuInventory_Expander", view);
        int start = view.IndexOf("private async Task RefreshCoreAsync()", StringComparison.Ordinal);
        int end = view.IndexOf("private void RenderPerformance(", start, StringComparison.Ordinal);
        string refresh = view[start..end];
        int invalidate = refresh.IndexOf("BuildPhysicalInventory(null", StringComparison.Ordinal);
        int read = refresh.IndexOf("RuntimeManagerClient.Current.GetStatusAsync", StringComparison.Ordinal);
        int present = refresh.IndexOf("BuildPhysicalInventory(runtime", StringComparison.Ordinal);
        Assert.True(invalidate >= 0 && invalidate < read && read < present);
    }

    [Theory]
    [InlineData("amd")]
    [InlineData("intel")]
    public void Normalized_shared_gpu_is_eligible_without_legacy_Nvidia_evidence(string vendor)
    {
        var hardware = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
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
            GpuInventoryAvailable = available, GpuInventorySource = "dxgi",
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
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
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
            GpuInventoryAvailable = available, GpuInventorySource = "dxgi",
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
    [InlineData("windows-system-dedicated-usage", 1200, false)]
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
        var hardware = source == "windows-system-dedicated-usage"
            ? VulkanHardware(used == 0 ? "amd" : "intel", 0, DateTime.UnixEpoch)
            : NvidiaHardware();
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

    [Theory]
    [InlineData(0x1002, "amd", "missing", true)]
    [InlineData(0x8086, "intel", "bad-source", true)]
    [InlineData(0x8086, "intel", "negative", true)]
    [InlineData(0x1002, "amd", "zero", false)]
    [InlineData(0x8086, "intel", "incomplete", false)]
    [InlineData(0x1002, "amd", "shared", false)]
    [InlineData(0x8086, "intel", "cpu", false)]
    public void Verified_dedicated_hardware_distinguishes_unavailable_usage_from_zero(
        int vendorId, string vendor, string evidence, bool unavailable)
    {
        const long dedicated = 8L * 1024 * 1024 * 1024;
        var hardware = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = evidence != "incomplete", GpuInventorySource = "dxgi",
            GpuAdapters = [new GpuAdapterStatus { Name = "Discrete fixture", VendorId = (uint)vendorId,
                DedicatedVideoMemoryBytes = dedicated }],
            AcceleratorProfile = new RuntimeAcceleratorProfile
            {
                Vendor = vendor, GpuPresent = true, AcceleratorEligible = evidence != "cpu",
                SharedMemoryPrimary = evidence == "shared", Backend = "text-vulkan", DedicatedVideoMemoryBytes = dedicated,
                InventorySource = "dxgi", AdapterName = "Discrete fixture"
            },
            DedicatedVramUsage = evidence switch
            {
                "zero" => new(0, "windows-system-dedicated-usage"),
                "negative" => new(-1, "windows-system-dedicated-usage"),
                "bad-source" => new(200, "estimate"),
                _ => null
            }
        };
        if (evidence == "bad-source") hardware.TextLoad = new RuntimeTextLoadReport
            { VramUsedMib = 1024, VramUsedSource = "windows-system-dedicated-usage" };
        string en = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false);
        string it = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: true);
        Assert.Equal(unavailable, en.Contains("dedicated VRAM usage is unavailable", StringComparison.Ordinal));
        Assert.Equal(unavailable, it.Contains("VRAM dedicata non è disponibile", StringComparison.Ordinal));
        Assert.Equal(evidence == "zero", en.Contains("0 MiB of dedicated VRAM in use", StringComparison.Ordinal));
        Assert.DoesNotContain("1,024 MiB", en);
    }

    [Theory]
    [InlineData("canonical zero", true)]
    [InlineData("canonical positive", true)]
    [InlineData("normalized name", true)]
    [InlineData("legacy nested only", false)]
    [InlineData("lost adapter", false)]
    [InlineData("different name", false)]
    [InlineData("same name sibling", false)]
    [InlineData("different capacity", false)]
    [InlineData("oversized usage", false)]
    [InlineData("not discrete", false)]
    [InlineData("known UMA", false)]
    [InlineData("wrong vendor", false)]
    public void AdvisorAndDiagnosticsUseTheSameWindowsDedicatedObservation(string scenario, bool shown)
    {
        var hardware = VulkanHardware("intel", 0, DateTime.UnixEpoch);
        var selected = hardware.AcceleratorProfile!;
        hardware.DedicatedVramUsage = new(scenario == "canonical zero" ? 0 : 1200, "windows-system-dedicated-usage");
        switch (scenario)
        {
            case "normalized name": selected.AdapterName = "General   discrete ADAPTER"; break;
            case "legacy nested only":
                hardware.DedicatedVramUsage = null;
                hardware.TextLoad = new() { VramUsedMib = 1200, VramUsedSource = "windows-system-dedicated-usage" };
                break;
            case "lost adapter": hardware.GpuAdapters.Clear(); break;
            case "different name": hardware.GpuAdapters[0].Name = "Other adapter"; break;
            case "same name sibling":
                hardware.GpuAdapters.Add(new()
                {
                    Index = 1, Name = selected.AdapterName!, VendorId = 0x8086,
                    DedicatedVideoMemoryBytes = selected.DedicatedVideoMemoryBytes
                });
                break;
            case "different capacity": hardware.GpuAdapters[0].DedicatedVideoMemoryBytes--; break;
            case "oversized usage": hardware.DedicatedVramUsage = new(int.MaxValue, "windows-system-dedicated-usage"); break;
            case "not discrete":
                hardware.GpuAdapters[0].DedicatedVideoMemoryBytes = selected.DedicatedVideoMemoryBytes = 1L << 30;
                break;
            case "known UMA": hardware.GpuAdapters[0].Name = selected.AdapterName = "Intel Iris Xe Graphics"; break;
            case "wrong vendor": hardware.GpuAdapters[0].VendorId = 0x1002; break;
        }

        var snapshot = new ResourceSnapshot();
        ResourceHardwareSnapshotMapper.Apply(snapshot, hardware);
        string diagnostic = ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(snapshot, false);
        string advisor = RuntimeHardwareAdvisorPresenter.Build(hardware, null, false);
        Assert.Equal(shown, diagnostic.Contains("last Core sample for the adapter", StringComparison.Ordinal));
        Assert.Equal(shown, advisor.Contains("Windows dedicated-memory counter", StringComparison.Ordinal));
        Assert.DoesNotContain("MiB of dedicated VRAM in use", RuntimeHardwareAdvisorPresenter.Build(
            new RuntimeManagerHardwareStatus { GpuAdapters = hardware.GpuAdapters }, null, false));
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
        Assert.Contains("DateTime.UtcNow, shaped.VramFreeMib, shaped.DedicatedVramUsage", endpoint);
        Assert.Contains("DedicatedVramUsage = dedicated.Usage", endpoint);
        Assert.Contains("VramFreeMib = dedicated.FreeMib", endpoint);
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

    [Theory]
    [InlineData("amd", 0L, "0 MiB")]
    [InlineData("intel", 1L, "<1 MiB")]
    [InlineData("intel", 1073741824L, "1,024 MiB")]
    public void Reports_a_verified_snapshot_as_budget_not_active_inference(string vendor, long remaining, string amount)
    {
        DateTime now = new(2026, 12, 16, 1, 10, 23, DateTimeKind.Utc);
        var hardware = VulkanHardware(vendor, remaining, now.AddSeconds(-30));
        string en = RuntimeHardwareAdvisorPresenter.Build(hardware, null, false, now);
        string it = RuntimeHardwareAdvisorPresenter.Build(hardware, null, true, now);
        Assert.Contains($"{amount} of remaining dedicated budget for the selected Vulkan adapter", en);
        Assert.Contains("2026-12-16 01:09:53 UTC", en);
        Assert.Contains("not a reservation or proof of active inference", en);
        Assert.Contains("budget dedicato residuo", it);
        Assert.DoesNotContain("666", en); // The unbound legacy observation is not used.
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("future")]
    [InlineData("local")]
    [InlineData("null")]
    [InlineData("negative")]
    [InlineData("too-large")]
    [InlineData("ambiguous")]
    [InlineData("unplugged")]
    [InlineData("capacity-changed")]
    [InlineData("wrong-vendor")]
    [InlineData("uma")]
    public void Does_not_substitute_free_budget_if_the_exact_observation_is_unconfirmed(string difference)
    {
        DateTime now = new(2026, 12, 16, 1, 10, 23, DateTimeKind.Utc);
        var hardware = VulkanHardware("amd", 1024, now);
        var selected = hardware.AcceleratorProfile!;
        switch (difference)
        {
            case "stale": selected.DedicatedHeadroom = new(1024, now.AddSeconds(-31)); break;
            case "future": selected.DedicatedHeadroom = new(1024, now.AddTicks(1)); break;
            case "local": selected.DedicatedHeadroom = new(1024, now.ToLocalTime()); break;
            case "null": selected.DedicatedHeadroom = null; break;
            case "negative": selected.DedicatedHeadroom = new(-1, now); break;
            case "too-large": selected.DedicatedHeadroom = new(selected.DedicatedVideoMemoryBytes + 1, now); break;
            case "ambiguous": hardware.GpuAdapters.Add(new() { Index = 1, Name = selected.AdapterName!, VendorId = 0x1002 }); break;
            case "unplugged": hardware.GpuAdapters[0].Name = "Other adapter"; break;
            case "capacity-changed": hardware.GpuAdapters[0].DedicatedVideoMemoryBytes--; break;
            case "wrong-vendor": hardware.GpuAdapters[0].VendorId = 0x8086; break;
            case "uma": hardware.GpuAdapters[0].Name = selected.AdapterName = "AMD Radeon 780M"; break;
        }
        string en = RuntimeHardwareAdvisorPresenter.Build(hardware, null, false, now);
        Assert.Contains("remaining dedicated budget for the selected Vulkan adapter is not confirmed", en);
        Assert.DoesNotContain("Windows reported ", en);
        Assert.DoesNotContain("666", en);
    }

    [Theory]
    [InlineData("amd", "exact", true)]
    [InlineData("intel", "shared", true)]
    [InlineData("amd", "other-name", false)]
    [InlineData("intel", "other-vendor", false)]
    [InlineData("amd", "different-capacity", false)]
    [InlineData("intel", "same-name", false)]
    [InlineData("amd", "known-uma", false)]
    [InlineData("intel", "unknown-name", false)]
    public void Advisor_requires_the_exact_dxgi_adapter_before_suggesting_vulkan_tuning(
        string vendor, string condition, bool eligible)
    {
        var hardware = VulkanHardware(vendor, 0, DateTime.UnixEpoch);
        var selected = hardware.AcceleratorProfile!;
        var actual = hardware.GpuAdapters[0];
        switch (condition)
        {
            case "shared":
                selected.SharedMemoryPrimary = true;
                selected.DedicatedVideoMemoryBytes = 0;
                actual.Name = selected.AdapterName = "Intel Iris Xe Graphics";
                break;
            case "other-name": actual.Name = "Another adapter"; break;
            case "other-vendor": actual.VendorId = 0x10de; break;
            case "different-capacity": actual.DedicatedVideoMemoryBytes--; break;
            case "same-name":
                hardware.GpuAdapters.Add(new()
                {
                    Index = 1, Name = actual.Name, VendorId = actual.VendorId,
                    DedicatedVideoMemoryBytes = actual.DedicatedVideoMemoryBytes
                });
                break;
            case "known-uma": actual.Name = selected.AdapterName = "AMD Radeon 780M"; break;
            case "unknown-name": selected.AdapterName = null; break;
        }

        string text = RuntimeHardwareAdvisorPresenter.Build(hardware, null, false);
        Assert.Equal(eligible, text.Contains("Vulkan is eligible", StringComparison.Ordinal));
        Assert.Equal(eligible, text.Contains("Optimize for this PC", StringComparison.Ordinal));
        Assert.Equal(!eligible, text.Contains("no eligible text accelerator backend was confirmed", StringComparison.Ordinal));
        if (!eligible) Assert.Contains("remaining dedicated budget for the selected Vulkan adapter is not confirmed", text);
    }

    private static RuntimeManagerHardwareStatus VulkanHardware(string vendor, long bytes, DateTime at)
    {
        const long capacity = 16L * 1024 * 1024 * 1024;
        const string label = "General discrete adapter";
        return new()
        {
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi", VramFreeMib = 666,
            GpuAdapters = [new() { Name = label, VendorId = vendor == "amd" ? 0x1002u : 0x8086u,
                DedicatedVideoMemoryBytes = capacity }],
            AcceleratorProfile = new() { AdapterName = label, Vendor = vendor,
                GpuPresent = true, AcceleratorEligible = true, Backend = "text-vulkan", InventorySource = "dxgi",
                DedicatedVideoMemoryBytes = capacity, DedicatedHeadroom = new(bytes, at) }
        };
    }

    [Theory]
    [InlineData("matched", "text-cuda", true)]
    [InlineData("matched", "text-vulkan", true)]
    [InlineData("detached", "text-cuda", false)]
    [InlineData("detached", "text-vulkan", false)]
    [InlineData("other-nvidia", "text-cuda", false)]
    [InlineData("capacity", "text-cuda", false)]
    [InlineData("duplicate", "text-cuda", false)]
    [InlineData("unknown-name", "text-cuda", false)]
    [InlineData("partial", "text-cuda", false)]
    [InlineData("uma-profile", "text-vulkan", false)]
    public void Actual_advisory_surfaces_do_not_present_an_unconfirmed_selected_nvidia_adapter(
        string scenario, string backend, bool accepted)
    {
        const long gib = 1024L * 1024 * 1024;
        var hardware = NvidiaHardware();
        hardware.AcceleratorProfile!.Vendor = "nvidia";
        hardware.AcceleratorProfile.InventorySource = "dxgi";
        hardware.AcceleratorProfile.Backend = backend;
        hardware.AcceleratorProfile.AdapterName = "NVIDIA Fixture eGPU";
        hardware.AcceleratorProfile.DedicatedVideoMemoryBytes = 16 * gib;
        var discrete = new GpuAdapterStatus
        {
            Index = 1, VendorId = 0x10de, Name = " NVIDIA  Fixture eGPU ", DedicatedVideoMemoryBytes = 16 * gib
        };
        hardware.GpuAdapters =
        [
            new() { Index = 0, VendorId = 0x1002, Name = "AMD Radeon 780M Graphics", SharedSystemMemoryBytes = 12 * gib },
            discrete
        ];
        hardware.DedicatedVramUsage = null;
        hardware.TextLoad = new() { VramUsedMib = 1111, VramUsedSource = "nvidia-device-telemetry" };
        switch (scenario)
        {
            case "detached": hardware.GpuAdapters.RemoveAt(1); break;
            case "other-nvidia": discrete.Name = "A different NVIDIA fixture"; break;
            case "capacity": discrete.DedicatedVideoMemoryBytes = 12 * gib; break;
            case "duplicate": hardware.GpuAdapters.Add(new() { Index = 2, VendorId = 0x10de, Name = "NVIDIA Fixture eGPU",
                DedicatedVideoMemoryBytes = 16 * gib }); break;
            case "unknown-name": hardware.GpuAdapters.Add(new() { Index = 2, VendorId = 0x10de, Name = "" }); break;
            case "partial": hardware.GpuInventoryError = "unavailable"; break;
            case "uma-profile": hardware.AcceleratorProfile.SharedMemoryPrimary = true; break;
        }

        string advisory = RuntimeHardwareAdvisorPresenter.Build(hardware, null, italian: false);
        string managed = RuntimeHardwareAdvisorPresenter.BuildManagedLibraryStatus(hardware, italian: false);
        var resources = new ResourceSnapshot();
        var sample = ResourceHardwareSnapshotMapper.ReadNvidiaSample("NVIDIA Fixture eGPU, 50, 16384, 0")!;
        sample.PopulateStandalone(resources);
        ResourceHardwareSnapshotMapper.Apply(resources, hardware, sample);
        string diagnostic = ResourceHardwareSnapshotMapper.DescribeGpu(resources);
        Assert.Equal(accepted, advisory.Contains("Optimize for this PC", StringComparison.Ordinal));
        Assert.Equal(accepted, advisory.Contains("1,111 MiB of dedicated VRAM in use", StringComparison.Ordinal));
        Assert.Equal(accepted, managed.Contains("16,384 MiB dedicated VRAM", StringComparison.Ordinal));
        Assert.Equal(accepted, diagnostic.Contains("16,384 MiB dedicated VRAM", StringComparison.Ordinal));
        Assert.Equal(accepted, resources.GpuUsageMeasured);
        if (!accepted)
        {
            Assert.Null(resources.GpuBackendEligible);
            Assert.Equal(0, resources.VramUsedMb);
            Assert.DoesNotContain("NVIDIA Fixture eGPU", managed);
            Assert.DoesNotContain("NVIDIA Fixture eGPU", diagnostic);
        }
        if (scenario == "detached")
            Assert.Contains("AMD Radeon 780M Graphics", RuntimeHardwareAdvisorPresenter.BuildPhysicalInventory(hardware, false));
    }

    private static RuntimeManagerHardwareStatus NvidiaHardware() => new()
    {
        GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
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
