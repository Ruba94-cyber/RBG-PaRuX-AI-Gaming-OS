using System;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Pure fixtures: no nvidia-smi, DXGI, Core startup or user configuration needed.
/// An observed GPU must never be confused with an executable installed backend.
/// </summary>
public sealed class ResourceHardwareSnapshotMapperTests
{
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * MiB;

    private static GgufModelInfo Model(long sizeGiB = 2) =>
        new() { SizeBytes = sizeGiB * GiB };

    [Fact]
    public void Amd_integrated_uses_one_shared_ram_aperture_not_fake_dedicated_vram()
    {
        var state = new ResourceSnapshot { RamAvailable = true, RamTotalMb = 16 * 1024 };
        var hardware = new RuntimeManagerHardwareStatus
        {
            RamTotalBytes = 16 * GiB,
            GpuInventoryAvailable = true,
            GpuAdapters = new()
            {
                new() { Name = "AMD Radeon 780M", VendorId = 0x1002,
                    DedicatedVideoMemoryBytes = 512 * MiB, SharedSystemMemoryBytes = 8 * GiB }
            },
            AcceleratorProfile = new()
            {
                GpuPresent = true, AcceleratorEligible = true, Backend = "text-vulkan",
                Vendor = "amd", AdapterName = "AMD Radeon 780M",
                SharedMemoryPrimary = true, SharedSystemMemoryLimitBytes = 8 * GiB,
                UsableSystemRamBytes = 8 * GiB
            }
        };

        ResourceHardwareSnapshotMapper.Apply(state, hardware);

        Assert.True(state.GpuAvailable);
        Assert.True(state.GpuMemoryIsShared);
        Assert.Equal(0, state.VramTotalMb);
        Assert.Equal(8 * 1024, state.SharedGpuMemoryLimitMb);
        Assert.False(state.GpuUsageMeasured);
        Assert.Contains("not VRAM", ResourceHardwareSnapshotMapper.DescribeGpu(state));
        Assert.Equal(ModelFit.ExcellentFit, ModelFitClassifier.Classify(Model(), state));
    }

    [Fact]
    public void Unusable_discrete_gpu_falls_back_to_cpu_even_when_physical_vram_is_reported()
    {
        var state = new ResourceSnapshot
        {
            GpuAvailable = true, GpuName = "NVIDIA GeForce",
            VramTotalMb = 16 * 1024, GpuUsageMeasured = true,
            RamAvailable = true, RamTotalMb = 16 * 1024
        };
        ResourceHardwareSnapshotMapper.Apply(state, new RuntimeManagerHardwareStatus
        {
            RamTotalBytes = 16 * GiB,
            GpuInventoryAvailable = true,
            AcceleratorProfile = new()
            {
                GpuPresent = true, AcceleratorEligible = false, Backend = "cpu",
                Vendor = "nvidia", AdapterName = "NVIDIA GeForce",
                DedicatedVideoMemoryBytes = 16 * GiB
            }
        });
        Assert.True(state.GpuAvailable);
        Assert.Equal(false, state.GpuBackendEligible);
        Assert.Equal(16 * 1024, state.VramTotalMb);
        Assert.False(state.GpuUsageMeasured); // Name alone is not an attribution witness.
        Assert.Contains("CPU fallback", ResourceHardwareSnapshotMapper.DescribeGpu(state));
        Assert.Equal(ModelFit.CpuRamOnly, ModelFitClassifier.Classify(Model(), state));
    }

    [Fact]
    public void Wrong_nvidia_telemetry_is_not_attributed_to_selected_vulkan_gpu()
    {
        var state = new ResourceSnapshot
        {
            GpuAvailable = true, GpuName = "NVIDIA eGPU", VramTotalMb = 16 * 1024,
            VramUsedMb = 12 * 1024, GpuUsageMeasured = true,
            GpuUtilizationPercent = 99, RamAvailable = true, RamTotalMb = 32 * 1024
        };
        ResourceHardwareSnapshotMapper.Apply(state, new RuntimeManagerHardwareStatus
        {
            RamTotalBytes = 32 * GiB,
            GpuInventoryAvailable = true,
            AcceleratorProfile = new()
            {
                GpuPresent = true, AcceleratorEligible = true, Backend = "text-vulkan",
                Vendor = "amd", AdapterName = "AMD discrete",
                DedicatedVideoMemoryBytes = 8 * GiB
            }
        });
        Assert.Equal("AMD discrete", state.GpuName);
        Assert.Equal(8 * 1024, state.VramTotalMb);
        Assert.False(state.GpuUsageMeasured);
        Assert.Equal(0, state.VramUsedMb);
        Assert.Equal(0, state.GpuUtilizationPercent);
        Assert.NotEqual(ModelFit.ExcellentFit, ModelFitClassifier.Classify(Model(10), state));
    }

    [Theory]
    [InlineData("amd", "AMD selected", 0L)]
    [InlineData("intel", "Intel selected", MiB - 1)]
    [InlineData("intel", null, 0L)]
    [InlineData("nvidia", "NVIDIA sampled", 0L)]
    public void Selected_gpu_with_unknown_capacity_clears_an_earlier_capacity_sample(
        string vendor, string? name, long dedicatedBytes)
    {
        var state = new ResourceSnapshot
        {
            GpuAvailable = true, GpuName = "NVIDIA sampled",
            VramTotalMb = 16 * 1024, VramUsedMb = 12 * 1024,
            GpuUsageMeasured = true, GpuUtilizationPercent = 99,
            RamAvailable = true, RamTotalMb = 32 * 1024
        };
        var hardware = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true,
            AcceleratorProfile = new()
            {
                GpuPresent = true, AcceleratorEligible = true,
                Vendor = vendor, AdapterName = name!,
                SharedSystemMemoryLimitBytes = GiB,
                DedicatedVideoMemoryBytes = dedicatedBytes
            }
        };

        ResourceHardwareSnapshotMapper.Apply(state, hardware);

        Assert.True(state.GpuAvailable);
        Assert.Equal(name ?? string.Empty, state.GpuName);
        Assert.False(state.GpuMemoryIsShared);
        Assert.Equal(0, state.SharedGpuMemoryLimitMb);
        Assert.Equal(0, state.VramTotalMb);
        Assert.False(state.GpuUsageMeasured);
        Assert.Equal(0, state.VramUsedMb);
        Assert.Equal(0, state.GpuUtilizationPercent);
        Assert.Equal(32 * 1024, state.RamTotalMb);
        Assert.Same(hardware, state.CoreHardware);
        Assert.Equal(dedicatedBytes, hardware.AcceleratorProfile.DedicatedVideoMemoryBytes);
        Assert.Equal((name ?? "GPU") + " · GPU memory capacity unknown",
            ResourceHardwareSnapshotMapper.DescribeGpu(state));
    }

    [Theory]
    [InlineData("selected   \t gpu, 1024, 6144, 41\r\nOther NVIDIA, 7, 4096, 3\r\n", 1, "dxgi", true, true)]
    [InlineData("SELECTED GPU, 1024, 6144, 41\n Selected   \tGPU , 7, 6144, 3\n", 1, "dxgi", true, false)]
    [InlineData("SELECTED GPU, 1024, 6144, 41", 2, "dxgi", true, false)]
    [InlineData("SELECTED GPU, 1024, 6144, 41\nmalformed row", 1, "dxgi", true, false)]
    [InlineData("SELECTED GPU, 1024, 6144, 41", 1, "dxgi-error", true, false)]
    [InlineData("SELECTED GPU, 1024, 6144, 41", 1, "dxgi", false, false)]
    [InlineData("OTHER GPU, 4095, 4096, 90\nSELECTED GPU, 1024, 6144, 41", 1, "dxgi", true, true)]
    [InlineData("OTHER GPU, 4095, 4096, 90\nSELECTED GPU, 1024, 6144, 41\nsecond unrelated, 4096, 8192, 55", 1, "dxgi", true, true)]
    [InlineData("OTHER GPU, 4095, 4096, 90\nSELECTED GPU, 1024, 6144, 41\nSelected GPU, 1024, 8192, 82", 1, "dxgi", true, false)]
    [InlineData("OTHER GPU, 4095, 4096, 90\nSELECTED GPU, 1024, 6144, 41\nmalformed", 1, "dxgi", true, false)]
    [InlineData("OTHER GPU, 4095, 4096, 90\nSELECTED GPU, 1024, 6144, 41", 2, "dxgi", true, false)]
    [InlineData("OTHER GPU, 4095, 4096, 90\nSELECTED GPU, 1024, 2048, 41", 1, "dxgi", true, false)]
    [InlineData("SELECTED GPU, 1024, 6144, 41", 0, "dxgi", true, false)]
    public void Identified_nvidia_usage_requires_a_unique_match_in_both_complete_observations(
        string output, int coreMatches, string source, bool complete, bool measured)
    {
        var cli = ResourceHardwareSnapshotMapper.ReadNvidiaSample(output);
        Assert.NotNull(cli);
        var state = new ResourceSnapshot();
        cli.PopulateStandalone(state);
        var inventory = NvidiaInventory(coreMatches, source, complete);

        ResourceHardwareSnapshotMapper.Apply(state, inventory, cli);

        Assert.Equal("Selected GPU", state.GpuName);
        Assert.Equal(6 * 1024, state.VramTotalMb);
        Assert.Equal(measured, state.GpuUsageMeasured);
        Assert.Equal(measured ? 1024 : 0, state.VramUsedMb);
        Assert.Equal(measured ? 41 : 0, state.GpuUtilizationPercent);
    }

    [Theory]
    [InlineData("distinct-index", true)]
    [InlineData("duplicate-index", false)]
    [InlineData("negative-index", false)]
    [InlineData("negative-shared", false)]
    [InlineData("negative-dedicated-system", false)]
    public void Nvidia_usage_requires_a_coherent_dxgi_inventory_even_with_one_matching_name(
        string scenario, bool measured)
    {
        var cli = ResourceHardwareSnapshotMapper.ReadNvidiaSample("Selected GPU, 1024, 6144, 41")!;
        var state = new ResourceSnapshot();
        cli.PopulateStandalone(state);
        var inventory = NvidiaInventory();
        inventory.GpuAdapters.Add(new GpuAdapterStatus
        {
            Name = "Another adapter",
            Index = scenario == "duplicate-index" ? 0 : scenario == "negative-index" ? -1 : 1,
            VendorId = 0x1002,
            SharedSystemMemoryBytes = scenario == "negative-shared" ? -1 : 8 * GiB,
            DedicatedSystemMemoryBytes = scenario == "negative-dedicated-system" ? -1 : 0
        });

        ResourceHardwareSnapshotMapper.Apply(state, inventory, cli);

        Assert.Equal("Selected GPU", state.GpuName);
        Assert.Equal(6 * 1024, state.VramTotalMb);
        Assert.Equal(measured, state.GpuUsageMeasured);
        Assert.Equal(measured ? 1024 : 0, state.VramUsedMb);
        Assert.Equal(measured ? 41 : 0, state.GpuUtilizationPercent);
    }

    [Fact]
    public void Incomplete_or_out_of_range_samples_do_not_certify_selected_usage()
    {
        Assert.Null(ResourceHardwareSnapshotMapper.ReadNvidiaSample("Selected GPU, 8193, 8192, 41"));
        Assert.Null(ResourceHardwareSnapshotMapper.ReadNvidiaSample("Selected GPU, 1024, 8192, 101"));
        Assert.Null(ResourceHardwareSnapshotMapper.ReadNvidiaSample(
            "Selected GPU, 1024, 8192, 41\n" + new string('x', ResourceHardwareSnapshotMapper.MaximumNvidiaOutputChars)));
        var tooMany = ResourceHardwareSnapshotMapper.ReadNvidiaSample("Selected GPU, 1024, 8192, 41\n" +
            string.Join("\n", Enumerable.Range(1, 64).Select(i => $"Other {i}, 0, 4096, 1")));
        Assert.NotNull(tooMany);
        Assert.Null(tooMany.CompleteRows);

        var state = new ResourceSnapshot();
        tooMany.PopulateStandalone(state);
        ResourceHardwareSnapshotMapper.Apply(state, NvidiaInventory(), tooMany);
        Assert.False(state.GpuUsageMeasured);
        Assert.Equal(6 * 1024, state.VramTotalMb);

        var aboveSelected = ResourceHardwareSnapshotMapper.ReadNvidiaSample("Selected GPU, 7000, 8192, 41");
        Assert.NotNull(aboveSelected);
        aboveSelected.PopulateStandalone(state);
        ResourceHardwareSnapshotMapper.Apply(state, NvidiaInventory(), aboveSelected);
        Assert.False(state.GpuUsageMeasured);
        Assert.Equal(6 * 1024, state.VramTotalMb);
    }

    [Theory]
    [InlineData(6144L, 6L * GiB, true)]
    [InlineData(6656L, 6L * GiB, true)]
    [InlineData(6657L, 6L * GiB, false)]
    [InlineData(16384L, 6L * GiB, false)]
    [InlineData(6144L, 6L * GiB + 1, false)]
    [InlineData(long.MaxValue, 6L * GiB, false)]
    public void Same_name_selected_gpu_requires_consistent_inventory_and_compatible_total(
        long cliTotalMb, long adapterBytes, bool measured)
    {
        var cli = ResourceHardwareSnapshotMapper.ReadNvidiaSample(FormattableString.Invariant($"Selected GPU, 256, {cliTotalMb}, 41"));
        Assert.NotNull(cli);
        var inventory = NvidiaInventory();
        inventory.GpuAdapters.Single().DedicatedVideoMemoryBytes = adapterBytes;
        var state = new ResourceSnapshot();
        cli.PopulateStandalone(state);

        ResourceHardwareSnapshotMapper.Apply(state, inventory, cli);

        Assert.Equal("Selected GPU", state.GpuName);
        Assert.Equal(6 * 1024, state.VramTotalMb);
        Assert.Equal(measured, state.GpuUsageMeasured);
        Assert.Equal(measured ? 256 : 0, state.VramUsedMb);
    }

    [Fact]
    public void Legacy_probe_without_selected_profile_keeps_existing_standalone_telemetry()
    {
        var cli = ResourceHardwareSnapshotMapper.ReadNvidiaSample("First standalone, 1024, 8192, 41\nmalformed later");
        Assert.NotNull(cli);
        var state = new ResourceSnapshot();
        cli.PopulateStandalone(state);
        ResourceHardwareSnapshotMapper.Apply(state, new RuntimeManagerHardwareStatus(), cli);
        Assert.Equal("First standalone", state.GpuName);
        Assert.True(state.GpuUsageMeasured);
        Assert.Equal(8192, state.VramTotalMb);
        Assert.Equal(1024, state.VramUsedMb);
    }


    [Theory]
    [InlineData(true, "dxgi", null, 0, true)]
    [InlineData(true, "dxgi", null, 1, true)]
    [InlineData(true, "dxgi", "", 0, true)]
    [InlineData(false, "dxgi", null, 0, false)]
    [InlineData(true, "dxgi", "unavailable", 0, false)]
    [InlineData(true, "dxgi-error", null, 0, false)]
    [InlineData(true, "dxgi", null, 2, false)]
    public void Profileless_inventory_disagreement_never_presents_unbound_vram_as_current(
        bool inventoryAvailable, string source, string? error, int softwareRows, bool conflict)
    {
        var cli = ResourceHardwareSnapshotMapper.ReadNvidiaSample("Standalone adapter, 1024, 8192, 41");
        Assert.NotNull(cli);
        var state = new ResourceSnapshot
        {
            CoreHardwareProbeAttempted = true, RamAvailable = true, RamTotalMb = 16 * 1024
        };
        cli.PopulateStandalone(state);
        var status = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = inventoryAvailable, GpuInventorySource = source, GpuInventoryError = error,
            GpuAdapters = Enumerable.Range(0, softwareRows)
                .Select(_ => new GpuAdapterStatus { Index = 0, IsSoftware = true }).ToList()
        };

        ResourceHardwareSnapshotMapper.Apply(state, status, cli);

        Assert.Same(status, state.CoreHardware);
        Assert.Equal(softwareRows, status.GpuAdapters.Count);
        Assert.Equal(1024, cli.First.UsedMb);
        Assert.Equal(!conflict, state.GpuAvailable);
        Assert.Equal(!conflict, state.GpuUsageMeasured);
        Assert.Equal(conflict ? 0 : 1024, state.VramUsedMb);
        Assert.Equal(conflict ? 0 : 8192, state.VramTotalMb);
        Assert.Equal(conflict ? 0 : 41, state.GpuUtilizationPercent);
        Assert.Contains(conflict ? "GPU observations disagree" : "Standalone adapter",
            ResourceHardwareSnapshotMapper.DescribeGpu(state));
        Assert.Equal(ModelFit.CpuRamOnly, ModelFitClassifier.Classify(Model(), state));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public void Cpu_profile_does_not_hide_conflicting_standalone_gpu_evidence(
        bool sampled, bool softwareOnly, bool conflict)
    {
        var state = new ResourceSnapshot
        {
            CoreHardwareProbeAttempted = true, RamAvailable = true, RamTotalMb = 16 * 1024
        };
        var cli = ResourceHardwareSnapshotMapper.ReadNvidiaSample("Standalone adapter, 1024, 8192, 41");
        Assert.NotNull(cli);
        if (sampled) cli.PopulateStandalone(state);
        var status = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
            GpuAdapters = softwareOnly ? [new() { Index = 0, IsSoftware = true }] : [],
            AcceleratorProfile = new() { GpuPresent = false, AcceleratorEligible = false, Backend = "cpu" }
        };

        ResourceHardwareSnapshotMapper.Apply(state, status, sampled ? cli : null);

        Assert.Equal(conflict, state.GpuInventoryConflict);
        Assert.False(state.GpuAvailable);
        Assert.False(state.GpuUsageMeasured);
        Assert.Equal(0, state.VramUsedMb);
        Assert.Equal(0, state.VramTotalMb);
        Assert.Contains(conflict ? "GPU observations disagree" : "No GPU detected",
            ResourceHardwareSnapshotMapper.DescribeGpu(state));
        Assert.Empty(ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(state, false));
        Assert.Equal(ModelFit.CpuRamOnly, ModelFitClassifier.Classify(Model(), state));
    }

    private static RuntimeManagerHardwareStatus NvidiaInventory(int matches = 1, string source = "dxgi", bool complete = true) =>
        new()
        {
            GpuInventoryAvailable = complete,
            GpuInventorySource = source,
            GpuAdapters = Enumerable.Range(0, matches).Select(index => new GpuAdapterStatus
            {
                Name = index == 0 ? "  selected GPU " : "SELECTED \t   GPU",
                VendorId = 0x10de, DedicatedVideoMemoryBytes = 6 * GiB
            }).ToList(),
            AcceleratorProfile = new()
            {
                GpuPresent = true, AcceleratorEligible = true,
                Vendor = "nvidia", AdapterName = "Selected GPU", DedicatedVideoMemoryBytes = 6 * GiB
            }
        };

    [Fact]
    public void Intel_uma_without_text_backend_is_visible_but_uses_cpu_model_fit()
    {
        var state = new ResourceSnapshot { RamAvailable = true, RamTotalMb = 8 * 1024 };
        ResourceHardwareSnapshotMapper.Apply(state, new RuntimeManagerHardwareStatus
        {
            RamTotalBytes = 8 * GiB, GpuInventoryAvailable = true,
            AcceleratorProfile = new()
            {
                GpuPresent = true, AcceleratorEligible = false, Backend = "cpu",
                Vendor = "intel", AdapterName = "Intel integrated",
                SharedMemoryPrimary = true, SharedSystemMemoryLimitBytes = 4 * GiB
            }
        });
        Assert.True(state.GpuMemoryIsShared);
        Assert.Contains("no eligible local GPU backend", ResourceHardwareSnapshotMapper.DescribeGpu(state));
        Assert.Equal(ModelFit.CpuRamOnly, ModelFitClassifier.Classify(Model(), state));
    }

    [Fact]
    public void Core_inventory_failure_does_not_erase_a_verified_physical_gpu()
    {
        var state = new ResourceSnapshot
        {
            GpuAvailable = true, GpuName = "NVIDIA physical adapter",
            VramTotalMb = 8 * 1024, RamAvailable = true, RamTotalMb = 16 * 1024
        };
        ResourceHardwareSnapshotMapper.Apply(state, new RuntimeManagerHardwareStatus
        {
            RamTotalBytes = 16 * GiB,
            GpuInventoryAvailable = false, GpuInventorySource = "dxgi-error",
            AcceleratorProfile = new()
            {
                GpuPresent = false, AcceleratorEligible = false,
                Backend = "cpu", InventorySource = "dxgi-error"
            }
        });
        Assert.True(state.GpuAvailable);
        Assert.Equal("NVIDIA physical adapter", state.GpuName);
        Assert.Equal(ModelFit.CpuRamOnly, ModelFitClassifier.Classify(Model(), state));
    }

    [Fact]
    public void Legacy_core_inventory_keeps_backend_eligibility_unknown()
    {
        var state = new ResourceSnapshot { RamAvailable = true, RamTotalMb = 32 * 1024 };
        ResourceHardwareSnapshotMapper.Apply(state, new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true, RamTotalBytes = 32 * GiB,
            GpuAdapters = new()
            {
                new() { Name = "AMD integrated", VendorId = 0x1002,
                    DedicatedVideoMemoryBytes = 512 * MiB,
                    SharedSystemMemoryBytes = 12 * GiB }
            }
        });
        Assert.Null(state.GpuBackendEligible);
        Assert.True(state.GpuMemoryIsShared);
        Assert.Equal(0, state.VramTotalMb);
        Assert.Contains("not confirmed", ResourceHardwareSnapshotMapper.DescribeGpu(state));
    }

    [Theory]
    [InlineData(0u, null)]
    [InlineData(0x1002u, "AMD discrete")]
    [InlineData(0x8086u, "Intel discrete")]
    public void Legacy_core_uses_independent_capacity_not_a_large_firmware_reservation(
        uint discreteVendor, string? discreteName)
    {
        var state = new ResourceSnapshot();
        var adapters = new List<GpuAdapterStatus>
        {
            new() { Index = 1, Name = "AMD Radeon (TM) 780M Graphics", VendorId = 0x1002,
                DedicatedVideoMemoryBytes = 8 * GiB, SharedSystemMemoryBytes = 16 * GiB },
            new() { Index = 2, Name = "Software adapter", IsSoftware = true, DedicatedVideoMemoryBytes = 32 * GiB }
        };
        if (discreteName is not null)
            adapters.Add(new() { Index = 3, Name = discreteName, VendorId = discreteVendor,
                DedicatedVideoMemoryBytes = 4 * GiB, SharedSystemMemoryBytes = 8 * GiB });

        ResourceHardwareSnapshotMapper.Apply(state, new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi", GpuAdapters = adapters
        });

        Assert.True(state.GpuAvailable);
        Assert.Null(state.GpuBackendEligible);
        Assert.False(state.GpuUsageMeasured);
        Assert.Equal(discreteName ?? adapters[0].Name, state.GpuName);
        Assert.Equal(discreteName is null, state.GpuMemoryIsShared);
        Assert.Equal(discreteName is null ? 0 : 4 * 1024, state.VramTotalMb);
        Assert.Equal(discreteName is null ? 16 * 1024 : 0, state.SharedGpuMemoryLimitMb);
        Assert.Contains(discreteName is null ? "shared system RAM (not VRAM)" : "dedicated VRAM",
            ResourceHardwareSnapshotMapper.DescribeGpu(state));
        Assert.Equal(8 * GiB, adapters[0].DedicatedVideoMemoryBytes); // raw DXGI stays available
    }

    [Theory]
    [InlineData("amd", 0, "0")]
    [InlineData("intel", 1234, "1,234")]
    public void Diagnostics_shows_a_selected_core_sample_without_claiming_activity_or_free_memory(
        string vendor, int usedMib, string visibleAmount)
    {
        var state = new ResourceSnapshot();
        var hardware = VulkanInventory(vendor, usedMib);
        ResourceHardwareSnapshotMapper.Apply(state, hardware);

        Assert.Contains(visibleAmount + " MiB dedicated VRAM in use",
            ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(state, italian: false));
        Assert.Contains("last Core sample for the adapter, GPU activity not measured",
            ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(state, italian: false));
        Assert.Contains("attività GPU non misurata",
            ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(state, italian: true));
        Assert.False(state.GpuUsageMeasured);
        Assert.Equal(0, state.GpuUtilizationPercent);
        Assert.Equal(0, state.VramUsedMb);
        Assert.Null(hardware.AcceleratorProfile!.DedicatedHeadroom);
    }

    [Theory]
    [InlineData("wrong-name")]
    [InlineData("same-name-other-vendor")]
    [InlineData("duplicate-name")]
    [InlineData("duplicate-index")]
    [InlineData("different-capacity")]
    [InlineData("too-much-used")]
    [InlineData("negative-used")]
    [InlineData("nvidia-source")]
    [InlineData("missing-root")]
    [InlineData("incomplete")]
    [InlineData("integrated")]
    public void Diagnostics_withholds_unbound_or_invalid_core_usage_and_keeps_model_fit_separate(string fault)
    {
        var hardware = VulkanInventory("intel", 1234);
        var selected = hardware.AcceleratorProfile!;
        switch (fault)
        {
            case "wrong-name": hardware.GpuAdapters[0].Name = "Different Intel"; break;
            case "same-name-other-vendor": hardware.GpuAdapters[0].VendorId = 0x1002; break;
            case "duplicate-name": hardware.GpuAdapters.Add(new() { Index = 1, Name = selected.AdapterName!,
                VendorId = 0x8086, DedicatedVideoMemoryBytes = 8 * GiB }); break;
            case "duplicate-index": hardware.GpuAdapters.Add(new() { Index = 0, IsSoftware = true }); break;
            case "different-capacity": hardware.GpuAdapters[0].DedicatedVideoMemoryBytes += MiB; break;
            case "too-much-used": hardware.DedicatedVramUsage = new(8193, "windows-system-dedicated-usage"); break;
            case "negative-used": hardware.DedicatedVramUsage = new(-1, "windows-system-dedicated-usage"); break;
            case "nvidia-source": hardware.DedicatedVramUsage = new(1234, "nvidia-device-telemetry"); break;
            case "missing-root": hardware.DedicatedVramUsage = null; break;
            case "incomplete": hardware.GpuInventoryError = "incomplete"; break;
            case "integrated": hardware.GpuAdapters[0].Name = selected.AdapterName = "Intel Iris Xe Graphics"; break;
        }
        hardware.TextLoad = new() { VramUsedMib = 1234, VramUsedSource = "windows-system-dedicated-usage" };
        var snapshot = new ResourceSnapshot();
        ResourceHardwareSnapshotMapper.Apply(snapshot, hardware);

        Assert.Equal("live usage unavailable", ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(snapshot, italian: false));
        Assert.Equal("utilizzo in tempo reale non disponibile",
            ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(snapshot, italian: true));
        Assert.False(snapshot.GpuUsageMeasured);
    }

    [Fact]
    public void Replacing_selected_gpu_does_not_reuse_the_previous_cores_usage()
    {
        var state = new ResourceSnapshot();
        ResourceHardwareSnapshotMapper.Apply(state, VulkanInventory("amd", 0));
        Assert.Contains("0 MiB", ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(state, false));
        var replacement = VulkanInventory("intel", 2000);
        replacement.DedicatedVramUsage = null;
        ResourceHardwareSnapshotMapper.Apply(state, replacement);
        Assert.Equal("Intel Arc A770", state.GpuName);
        Assert.Equal("live usage unavailable", ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(state, false));
    }

    [Fact]
    public void Unavailable_inventory_is_not_reported_as_no_physical_gpu()
    {
        var state = new ResourceSnapshot { CoreHardwareProbeAttempted = true };
        Assert.Contains("GPU detection unavailable", ResourceHardwareSnapshotMapper.DescribeGpu(state));
        ResourceHardwareSnapshotMapper.Apply(state, new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
            GpuAdapters = [new() { IsSoftware = true }]
        });
        Assert.Contains("No GPU detected", ResourceHardwareSnapshotMapper.DescribeGpu(state));
        Assert.Empty(ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(state, false));
    }

    [Fact]
    public void Nvidia_usage_and_utilization_use_explicit_locale_and_binary_units()
    {
        var state = new ResourceSnapshot();
        var cli = ResourceHardwareSnapshotMapper.ReadNvidiaSample("Selected GPU, 1024, 6144, 41");
        Assert.NotNull(cli);
        cli.PopulateStandalone(state);
        ResourceHardwareSnapshotMapper.Apply(state, NvidiaInventory(), cli);
        Assert.Equal("1,024 MiB used · 41% util", ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(state, false));
        Assert.Equal("1.024 MiB usati · 41% di utilizzo", ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(state, true));
    }

    [Theory]
    [InlineData("discrete", "Fixture GPU · 6.144 MiB di VRAM dedicata",
        "Fixture GPU · 6,144 MiB dedicated VRAM")]
    [InlineData("shared", "Fixture Radeon 780M · fino a 8.192 MiB di RAM di sistema condivisa (non VRAM) · idoneità del backend non confermata",
        "Fixture Radeon 780M · up to 8,192 MiB shared system RAM (not VRAM) · backend eligibility not confirmed")]
    [InlineData("shared unknown", "Fixture Radeon 780M · RAM di sistema condivisa (capacità sconosciuta) · idoneità del backend non confermata",
        "Fixture Radeon 780M · shared system RAM (capacity unknown) · backend eligibility not confirmed")]
    [InlineData("memory unknown", "Fixture GPU · Capacità della memoria GPU sconosciuta · nessun backend GPU locale idoneo; uso della CPU",
        "Fixture GPU · GPU memory capacity unknown · no eligible local GPU backend; CPU fallback")]
    [InlineData("conflict", "Le rilevazioni GPU sono discordanti; adattatore attuale e utilizzo della VRAM non confermati",
        "GPU observations disagree; current adapter and VRAM use not confirmed")]
    [InlineData("none", "Nessuna GPU rilevata; uso di CPU e RAM", "No GPU detected; CPU/RAM fallback")]
    [InlineData("unavailable", "Rilevamento GPU non disponibile; adattatore e utilizzo della VRAM non confermati",
        "GPU detection unavailable; adapter and VRAM use not confirmed")]
    public void Diagnostics_capacity_text_uses_the_selected_locale_without_promoting_usage(
        string scenario, string italian, string english)
    {
        var state = new ResourceSnapshot();
        if (scenario == "conflict")
        {
            var sample = ResourceHardwareSnapshotMapper.ReadNvidiaSample("Fixture GPU, 1024, 6144, 41")!;
            sample.PopulateStandalone(state);
        }
        var status = new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = scenario != "unavailable",
            GpuInventorySource = scenario == "unavailable" ? "unavailable" : "dxgi"
        };
        if (scenario is "discrete" or "memory unknown")
            status.AcceleratorProfile = new RuntimeAcceleratorProfile
            {
                AdapterName = "Fixture GPU",
                GpuPresent = true,
                AcceleratorEligible = scenario != "memory unknown",
                DedicatedVideoMemoryBytes = scenario == "discrete" ? 6 * GiB : 0,
            };
        if (scenario is "shared" or "shared unknown")
        {
            status.GpuAdapters.Add(new()
            {
                VendorId = 0x1002,
                Name = "Fixture Radeon 780M",
                DedicatedVideoMemoryBytes = 512 * MiB,
                SharedSystemMemoryBytes = scenario == "shared" ? 8 * GiB : 0,
            });
        }
        ResourceHardwareSnapshotMapper.Apply(state, status);
        Assert.Equal(italian, ResourceHardwareSnapshotMapper.DescribeGpu(state, true));
        Assert.Equal(english, ResourceHardwareSnapshotMapper.DescribeGpu(state, false));
        Assert.Equal(state.GpuAvailable ? "utilizzo in tempo reale non disponibile" : "",
            ResourceHardwareSnapshotMapper.DescribeDedicatedUsage(state, true));
    }

    private static RuntimeManagerHardwareStatus VulkanInventory(string vendor, int usedMib)
    {
        string name = vendor == "amd" ? "AMD Radeon RX 7700" : "Intel Arc A770";
        return new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true, GpuInventorySource = "dxgi",
            DedicatedVramUsage = new(usedMib, "windows-system-dedicated-usage"),
            GpuAdapters = [new() { Index = 0, VendorId = vendor == "amd" ? 0x1002u : 0x8086u,
                DeviceId = 123, Name = name, DedicatedVideoMemoryBytes = 8 * GiB }],
            AcceleratorProfile = new() { GpuPresent = true, AcceleratorEligible = true,
                InventorySource = "dxgi", Backend = "text-vulkan", Vendor = vendor,
                AdapterName = name, DedicatedVideoMemoryBytes = 8 * GiB }
        };
    }

    [Fact]
    public void Software_only_adapter_does_not_turn_cpu_machine_into_gpu_machine()
    {
        var state = new ResourceSnapshot { RamAvailable = true, RamTotalMb = 8 * 1024 };
        ResourceHardwareSnapshotMapper.Apply(state, new RuntimeManagerHardwareStatus
        {
            GpuInventoryAvailable = true,
            GpuAdapters = new() { new() { Name = "Microsoft Basic Render Driver",
                IsSoftware = true, DedicatedVideoMemoryBytes = 4 * GiB } }
        });
        Assert.False(state.GpuAvailable);
        Assert.Equal(ModelFit.CpuRamOnly, ModelFitClassifier.Classify(Model(), state));
    }
}
