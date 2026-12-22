using System;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHardwareFitEstimatorTests
{
    private const long GiB = 1024L * 1024 * 1024;

    [Theory]
    [InlineData("cpu-fits", ModelFitVerdict.Fits)]
    [InlineData("same-file-zero", ModelFitVerdict.Big)]
    [InlineData("dedicated-zero", ModelFitVerdict.Big)]
    [InlineData("offload-fits", ModelFitVerdict.Tight)]
    [InlineData("offload-short", ModelFitVerdict.Big)]
    [InlineData("dedicated-fits", ModelFitVerdict.Fits)]
    [InlineData("multi-gpu", ModelFitVerdict.Big)]
    [InlineData("shared-not-additive", ModelFitVerdict.Big)]
    [InlineData("missing-available", ModelFitVerdict.Unknown)]
    [InlineData("negative-available", ModelFitVerdict.Unknown)]
    [InlineData("over-total", ModelFitVerdict.Unknown)]
    [InlineData("missing-profile", ModelFitVerdict.Unknown)]
    [InlineData("gaming", ModelFitVerdict.Unknown)]
    [InlineData("gaming-pending", ModelFitVerdict.Unknown)]
    public void Onboarding_exact_size_requires_observed_capacity(string scenario, ModelFitVerdict expected)
    {
        RuntimeManagerHardwareStatus hardware = scenario == "multi-gpu" ? Hardware(16, 4, 4) : Hardware(16, 16);
        hardware.RamAvailableBytes = 6 * GiB;
        hardware.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true, AcceleratorEligible = false, AdapterName = "GPU 0",
            Vendor = "other", Backend = "cpu", SystemRamBytes = 16 * GiB, UsableSystemRamBytes = 8 * GiB
        };
        switch (scenario)
        {
            case "same-file-zero": hardware.RamAvailableBytes = 0; break;
            case "dedicated-zero":
            case "dedicated-fits":
            case "offload-fits":
            case "offload-short":
            case "multi-gpu":
                hardware.AcceleratorProfile.AcceleratorEligible = true;
                hardware.AcceleratorProfile.Backend = scenario == "multi-gpu" ? "text-cuda" : "text-vulkan";
                if (scenario == "multi-gpu")
                {
                    hardware.AcceleratorProfile.Vendor = "nvidia";
                    foreach (var card in hardware.GpuAdapters) card.VendorId = 0x10de;
                }
                hardware.AcceleratorProfile.DedicatedVideoMemoryBytes =
                    (scenario is "dedicated-fits" or "dedicated-zero" ? 16 : 4) * GiB;
                if (scenario == "offload-short") hardware.RamAvailableBytes = GiB;
                if (scenario == "dedicated-zero") hardware.RamAvailableBytes = 0;
                break;
            case "shared-not-additive":
                hardware.AcceleratorProfile.AcceleratorEligible = true;
                hardware.AcceleratorProfile.SharedMemoryPrimary = true;
                hardware.AcceleratorProfile.SharedSystemMemoryLimitBytes = 4 * GiB;
                hardware.RamAvailableBytes = 4 * GiB;
                break;
            case "missing-available": hardware.RamAvailableBytes = null; break;
            case "negative-available": hardware.RamAvailableBytes = -1; break;
            case "over-total": hardware.RamAvailableBytes = 17 * GiB; break;
            case "missing-profile": hardware.AcceleratorProfile = null; break;
            case "gaming": hardware.GamingActive = true; break;
            case "gaming-pending": hardware.GamingShutdownPending = true; break;
        }

        Assert.Equal(expected, ModelHardwareFitEstimator.EstimateForOnboarding(4 * GiB, hardware));
    }

    [Theory]
    [InlineData(24, 12, 8, ModelFitVerdict.Big)]
    [InlineData(24, 6, 6, ModelFitVerdict.Big)]
    [InlineData(5, 12, 5, ModelFitVerdict.Big)]
    [InlineData(8, 12, 8, ModelFitVerdict.Fits)]
    public void Onboarding_ram_budget_cannot_exceed_conservative_physical_capacity(
        int profileGiB, int availableGiB, int expectedBudgetGiB, ModelFitVerdict expected)
    {
        var hardware = Hardware(16);
        hardware.RamAvailableBytes = availableGiB * GiB;
        hardware.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            SystemRamBytes = profileGiB > 8 ? 32 * GiB : 16 * GiB,
            UsableSystemRamBytes = profileGiB * GiB
        };
        long size = (expected == ModelFitVerdict.Fits ? 6 : 8) * GiB;

        Assert.Equal(expected, ModelHardwareFitEstimator.EstimateForOnboarding(size, hardware));
        Assert.Equal(expectedBudgetGiB * GiB, ModelHardwareFitEstimator.Estimate(size, hardware).UsableSystemRamBytes);
    }

    [Theory]
    [InlineData("amd-zero", ModelFitVerdict.Big)]
    [InlineData("intel-pressured", ModelFitVerdict.Big)]
    [InlineData("ram-offload", ModelFitVerdict.Tight)]
    [InlineData("enough", ModelFitVerdict.Fits)]
    [InlineData("at-freshness-boundary", ModelFitVerdict.Big)]
    [InlineData("expired", ModelFitVerdict.Fits)]
    [InlineData("future", ModelFitVerdict.Fits)]
    [InlineData("unspecified-zone", ModelFitVerdict.Fits)]
    [InlineData("invalid-budget", ModelFitVerdict.Fits)]
    [InlineData("negative-budget", ModelFitVerdict.Fits)]
    [InlineData("unbound-source", ModelFitVerdict.Fits)]
    [InlineData("other-backend", ModelFitVerdict.Fits)]
    [InlineData("no-inventory", ModelFitVerdict.Fits)]
    public void Onboarding_honours_only_fresh_selected_vulkan_dedicated_headroom(string scenario, ModelFitVerdict expected)
    {
        var now = new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
        RuntimeManagerHardwareStatus hardware = Hardware(32, 16, 16);
        hardware.GpuInventorySource = "dxgi";
        hardware.RamAvailableBytes = (scenario == "ram-offload" ? 4 : 1) * GiB;
        hardware.VramFreeMib = 16 * 1024; // A top-level reading is not the bound Vulkan budget.
        var profile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true, AcceleratorEligible = true, InventorySource = "dxgi", Backend = "text-vulkan",
            Vendor = scenario == "intel-pressured" ? "intel" : "amd", DedicatedVideoMemoryBytes = 16 * GiB,
            UsableSystemRamBytes = 24 * GiB
        };
        hardware.AcceleratorProfile = profile;
        uint vendorId = profile.Vendor == "intel" ? 0x8086u : 0x1002u;
        hardware.GpuAdapters.ForEach(adapter => adapter.VendorId = vendorId);
        profile.AdapterName = hardware.GpuAdapters[0].Name;
        long remaining = scenario switch
        {
            "intel-pressured" => GiB,
            "ram-offload" => 2 * GiB,
            "enough" => 8 * GiB,
            "invalid-budget" => 17 * GiB,
            "negative-budget" => -1,
            _ => 0
        };
        var observed = scenario switch
        {
            "at-freshness-boundary" => now.AddSeconds(-30),
            "expired" => now.AddSeconds(-31),
            "future" => now.AddTicks(1),
            "unspecified-zone" => DateTime.SpecifyKind(now, DateTimeKind.Unspecified),
            _ => now
        };
        if (scenario == "unbound-source") profile.InventorySource = "unavailable";
        if (scenario == "other-backend") profile.Backend = "text-cuda";
        if (scenario == "no-inventory") hardware.GpuInventoryAvailable = false;
        profile.DedicatedHeadroom = new(remaining, observed);

        Assert.Equal(expected, ModelHardwareFitEstimator.EstimateForOnboarding(4 * GiB, hardware, now));
        Assert.Equal(ModelFitVerdict.Fits, ModelHardwareFitEstimator.Estimate(4 * GiB, hardware).Verdict);
        Assert.Equal(16 * GiB, hardware.AcceleratorProfile.DedicatedVideoMemoryBytes);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("other-name")]
    [InlineData("other-vendor")]
    [InlineData("other-capacity")]
    [InlineData("same-name-duplicate")]
    [InlineData("duplicate-index")]
    [InlineData("software")]
    public void Fresh_headroom_requires_one_matching_current_discrete_inventory_adapter(string scenario)
    {
        var now = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        var hardware = Hardware(32, 16);
        hardware.GpuInventorySource = "dxgi";
        hardware.RamAvailableBytes = GiB;
        hardware.AcceleratorProfile = new()
        {
            GpuPresent = true, AcceleratorEligible = true, InventorySource = "dxgi", Backend = "text-vulkan",
            Vendor = "amd", AdapterName = "GPU 0", DedicatedVideoMemoryBytes = 16 * GiB,
            DedicatedHeadroom = new(0, now), UsableSystemRamBytes = 24 * GiB
        };
        var adapter = hardware.GpuAdapters[0];
        adapter.VendorId = 0x1002;

        switch (scenario)
        {
            case "missing": hardware.GpuAdapters.Clear(); break;
            case "other-name": adapter.Name = "Different adapter"; break;
            case "other-vendor": adapter.VendorId = 0x8086; break;
            case "other-capacity": adapter.DedicatedVideoMemoryBytes = 8 * GiB; break;
            case "software": adapter.IsSoftware = true; break;
            default:
                hardware.GpuAdapters.Add(new()
                {
                    Index = scenario == "duplicate-index" ? 0 : 1,
                    Name = scenario == "same-name-duplicate" ? adapter.Name : "Different adapter",
                    DedicatedVideoMemoryBytes = adapter.DedicatedVideoMemoryBytes, VendorId = adapter.VendorId
                });
                break;
        }

        Assert.Null(ModelHardwareFitEstimator.EstimateWithObservedDedicatedBudget(4 * GiB, hardware, now, out var observation));
        Assert.Null(observation);
        // A duplicate DXGI ordinal makes this an incomplete observation, not
        // a complete proof that the selected adapter was replaced.
        var expected = scenario == "duplicate-index" ? ModelFitVerdict.Fits : ModelFitVerdict.Unknown;
        Assert.Equal(expected, ModelHardwareFitEstimator.EstimateForOnboarding(4 * GiB, hardware, now));
    }

    [Theory]
    [InlineData(0, ModelHardwareFitTier.NotRecommended, 0)]
    [InlineData(3, ModelHardwareFitTier.NotRecommended, 3)]
    [InlineData(6, ModelHardwareFitTier.PartialOffload, 6)]
    [InlineData(30, ModelHardwareFitTier.PartialOffload, 24)]
    [InlineData(-1, ModelHardwareFitTier.PartialOffload, 24)]
    [InlineData(null, ModelHardwareFitTier.PartialOffload, 24)]
    public void Cpu_capacity_is_bounded_by_observed_ram_not_guessed_from_total(
        int? availableGiB, ModelHardwareFitTier tier, int expectedBudgetGiB)
    {
        RuntimeManagerHardwareStatus hardware = Hardware(32);
        hardware.RamAvailableBytes = availableGiB * GiB;

        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(4 * GiB, hardware);

        Assert.Equal(tier, estimate.Tier);
        Assert.Equal(expectedBudgetGiB * GiB, estimate.UsableSystemRamBytes);
    }

    [Theory]
    [InlineData(0L, ModelHardwareFitTier.NotRecommended)]
    [InlineData(null, ModelHardwareFitTier.Unknown)]
    [InlineData(-1L, ModelHardwareFitTier.Unknown)]
    public void Exhausted_available_ram_remains_known_without_a_reported_total(
        long? observedBytes, ModelHardwareFitTier tier)
    {
        RuntimeManagerHardwareStatus hardware = Hardware(0);
        hardware.RamAvailableBytes = observedBytes;

        var estimate = ModelHardwareFitEstimator.Estimate(4 * GiB, hardware);

        Assert.Equal(tier, estimate.Tier);
        Assert.Equal(0, estimate.UsableSystemRamBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void An_unrepresentable_runtime_footprint_returns_unknown_without_losing_the_size(bool exact)
    {
        var header = exact ? new PaRuX.Intelligence.GgufModelInfo
        {
            ContextLength = 4096,
            BlockCount = 12,
            EmbeddingLength = 120,
            AttentionHeadCount = 12,
            KeyValueHeadCount = 12
        } : null;

        var estimate = ModelHardwareFitEstimator.Estimate(long.MaxValue, Hardware(32, 16), header, 4096, "q8_0");

        Assert.Equal(ModelHardwareFitTier.Unknown, estimate.Tier);
        Assert.Equal(long.MaxValue, estimate.ModelFileBytes);
        Assert.Contains("exceeds the range", estimate.Detail);
    }

    [Fact]
    public void Low_live_ram_refuses_cpu_offload_without_reducing_dedicated_capacity()
    {
        RuntimeManagerHardwareStatus hardware = Hardware(32, 8);
        hardware.RamAvailableBytes = 1 * GiB;

        ModelHardwareFitEstimate offload = ModelHardwareFitEstimator.Estimate(10 * GiB, hardware);
        ModelHardwareFitEstimate gpuOnly = ModelHardwareFitEstimator.Estimate(4 * GiB, hardware);

        Assert.Equal(ModelHardwareFitTier.NotRecommended, offload.Tier);
        Assert.Equal(ModelHardwareFitTier.ExcellentFullGpu, gpuOnly.Tier);
        Assert.Equal(8 * GiB, gpuOnly.PreferredGpuMemoryLimitBytes);
        Assert.Equal(1 * GiB, offload.UsableSystemRamBytes);
    }

    [Fact]
    public void Integrated_accelerator_aperture_cannot_exceed_observed_shared_ram()
    {
        RuntimeManagerHardwareStatus hardware = Hardware(32);
        hardware.RamAvailableBytes = 7 * GiB;
        hardware.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true, AcceleratorEligible = true, SharedMemoryPrimary = true,
            SharedSystemMemoryLimitBytes = 15 * GiB, UsableSystemRamBytes = 24 * GiB
        };

        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(10 * GiB, hardware);

        Assert.Equal(ModelHardwareFitTier.NotRecommended, estimate.Tier);
        Assert.True(estimate.UsesSharedSystemMemory);
        Assert.Equal(7 * GiB, estimate.PreferredGpuMemoryLimitBytes);
        Assert.Equal(7 * GiB, estimate.UsableSystemRamBytes);
    }

    private static RuntimeManagerHardwareStatus Hardware(long ramGiB, params long[] gpuGiB)
    {
        return new RuntimeManagerHardwareStatus
        {
            RamTotalBytes = ramGiB * GiB,
            GpuDetected = gpuGiB.Length > 0,
            VramTotalMib = gpuGiB.Length > 0 ? checked((int)(gpuGiB[0] * 1024)) : 0,
            GpuInventoryAvailable = true,
            GpuInventorySource = "test",
            GpuAdapters = gpuGiB.Select((size, index) => new GpuAdapterStatus
            {
                Index = index,
                Name = "GPU " + index,
                DedicatedVideoMemoryBytes = size * GiB
            }).ToList(),
            GpuLargestDedicatedVideoMemoryBytes = gpuGiB.DefaultIfEmpty().Max() * GiB,
            GpuDedicatedVideoMemoryTotalBytes = gpuGiB.Sum() * GiB
        };
    }

    [Fact]
    public void Explicit_context_without_gguf_header_falls_back_to_size_heuristic()
    {
        // Public catalogues may provide size + context before the model is downloaded,
        // but they cannot supply a parsed local GGUF header.
        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(
            2 * GiB, Hardware(16, 8), model: null, contextLength: 32_768, cacheType: "q8_0");

        Assert.Equal(ModelHardwareFitTier.ExcellentFullGpu, estimate.Tier);
        Assert.Equal("file-size-heuristic", estimate.EstimateBasis);
        Assert.Null(estimate.KvCacheBytes);
        Assert.Null(estimate.AssumedContextLength);
    }

    [Fact]
    public void Small_variant_is_an_excellent_full_gpu_fit_on_16_gib_card()
    {
        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(6 * GiB, Hardware(32, 16));

        Assert.Equal(ModelHardwareFitTier.ExcellentFullGpu, estimate.Tier);
        Assert.Equal("GPU 0", estimate.PreferredGpuName);
        Assert.False(estimate.RequiresExplicitMultiGpuSplit);
        Assert.Equal(100, estimate.ApproximateGpuCapacityPercent);
    }

    [Fact]
    public void Tight_variant_reports_full_gpu_likely_instead_of_excellent()
    {
        // Runtime estimate: 11.5 GiB * 1.16 + 0.75 ≈ 14.09 GiB. On a 16 GiB card this exceeds
        // the comfortable 13.6 GiB threshold but remains below the 15.2 GiB hard guidance ceiling.
        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate((long)(11.5 * GiB), Hardware(32, 16));

        Assert.Equal(ModelHardwareFitTier.FullGpuLikely, estimate.Tier);
        Assert.Contains("tight", estimate.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Larger_variant_uses_partial_offload_when_conservative_ram_is_sufficient()
    {
        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(14 * GiB, Hardware(32, 8));

        Assert.Equal(ModelHardwareFitTier.PartialOffload, estimate.Tier);
        Assert.True(estimate.VramShortfallBytes > 0);
        Assert.InRange(estimate.ApproximateGpuCapacityPercent, 1, 99);
    }

    [Fact]
    public void Two_gpus_are_not_silently_treated_as_one_contiguous_vram_pool()
    {
        // 11 GiB weights need ~13.5 GiB runtime estimate. No 8 GiB card fits it; two 8 GiB cards
        // have enough aggregate comfortable capacity, but only with an explicit runtime split.
        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(11 * GiB, Hardware(32, 8, 8));

        Assert.Equal(ModelHardwareFitTier.MultiGpuSplitPossible, estimate.Tier);
        Assert.True(estimate.RequiresExplicitMultiGpuSplit);
        Assert.Equal(8 * GiB, estimate.PreferredGpuDedicatedBytes);
        Assert.Equal(16 * GiB, estimate.TotalDedicatedGpuBytes);
    }

    [Theory]
    [InlineData(0x1002u, "amd")]
    [InlineData(0x8086u, "intel")]
    public void Integrated_reserve_does_not_make_a_same_vendor_multi_GPU_split_look_possible(uint vendor, string name)
    {
        var hardware = MixedHardware(vendor, name, secondIsUma: true);
        // 6.3 GiB needs about 8.06 GiB: fits below neither the 8-GiB card's ceiling
        // nor its comfortable capacity but would fit the incorrectly summed 10-GiB pool.
        var fit = ModelHardwareFitEstimator.Estimate((long)(6.3 * GiB), hardware);

        Assert.Equal(ModelHardwareFitTier.PartialOffload, fit.Tier);
        Assert.Equal(8 * GiB, fit.TotalDedicatedGpuBytes);
        Assert.False(fit.RequiresExplicitMultiGpuSplit);
        Assert.False(fit.UsesSharedSystemMemory);
        Assert.Equal(8 * GiB, fit.PreferredGpuDedicatedBytes);
    }

    [Theory]
    [InlineData(0x1002u)]
    [InlineData(0x8086u)]
    public void Core_and_Client_keep_the_same_shared_memory_classification(uint vendor)
    {
        var hardware = MixedHardware(vendor, vendor == 0x1002 ? "amd" : "intel", secondIsUma: true);
        var inventory = new GpuInventoryStatus { Available = true, Adapters = hardware.GpuAdapters };
        var runtime = new RuntimeManagerStatus { RamTotalBytes = 32 * GiB,
            Backends = [new RuntimeBackendStatus { Backend = "text-vulkan", Installed = true }] };
        RuntimeHardwareProfile discrete = RuntimeHardwareProfileResolver.Resolve(runtime, inventory);
        Assert.True(discrete.AcceleratorEligible);
        Assert.False(discrete.SharedMemoryPrimary);
        Assert.Equal(8 * GiB, discrete.DedicatedVideoMemoryBytes);
        inventory.Adapters = [hardware.GpuAdapters[1]];
        RuntimeHardwareProfile uma = RuntimeHardwareProfileResolver.Resolve(runtime, inventory);
        Assert.True(uma.AcceleratorEligible);
        Assert.True(uma.SharedMemoryPrimary);
        Assert.Equal(0, uma.DedicatedVideoMemoryBytes);
        Assert.Equal(16 * GiB, uma.SharedSystemMemoryLimitBytes);
    }

    [Theory]
    [InlineData("complete", true)]
    [InlineData("missing", false)]
    [InlineData("error", false)]
    [InlineData("duplicate", false)]
    [InlineData("unknown-index", false)]
    [InlineData("negative-capacity", false)]
    public void Split_estimate_requires_complete_distinct_discrete_rows(string scenario, bool canSplit)
    {
        var hardware = MixedHardware(0x10de, "nvidia", secondIsUma: false);
        hardware.AcceleratorProfile!.Backend = "text-cuda";
        switch (scenario)
        {
            case "complete": hardware.GpuAdapters[1].Name = hardware.GpuAdapters[0].Name; break;
            case "missing": hardware.GpuInventoryAvailable = false; break;
            case "error": hardware.GpuInventoryError = "Incomplete test snapshot."; break;
            case "duplicate": hardware.GpuAdapters[1].Index = hardware.GpuAdapters[0].Index; break;
            case "unknown-index": hardware.GpuAdapters[1].Index = -1; break;
            case "negative-capacity": hardware.GpuAdapters[1].SharedSystemMemoryBytes = -1; break;
        }
        var fit = ModelHardwareFitEstimator.Estimate(11 * GiB, hardware);
        Assert.Equal(canSplit, fit.RequiresExplicitMultiGpuSplit);
        Assert.Equal(canSplit ? ModelHardwareFitTier.MultiGpuSplitPossible : ModelHardwareFitTier.PartialOffload, fit.Tier);
        Assert.Equal((canSplit ? 16 : 8) * GiB, fit.TotalDedicatedGpuBytes);
        Assert.Equal(8 * GiB, fit.PreferredGpuDedicatedBytes);
    }

    [Theory]
    [InlineData(0x1002u, "amd", 9, ModelHardwareFitTier.PartialOffload, ModelFitVerdict.Tight)]
    [InlineData(0x8086u, "intel", 9, ModelHardwareFitTier.PartialOffload, ModelFitVerdict.Tight)]
    [InlineData(0x1002u, "amd", 2, ModelHardwareFitTier.NotRecommended, ModelFitVerdict.Big)]
    [InlineData(0x8086u, "intel", 0, ModelHardwareFitTier.NotRecommended, ModelFitVerdict.Big)]
    public void Selected_vulkan_does_not_offer_an_unavailable_split_or_borrow_other_adapters(
        uint vendor, string name, int availableRamGiB, ModelHardwareFitTier expected, ModelFitVerdict guided)
    {
        var hardware = MixedHardware(vendor, name, secondIsUma: false);
        hardware.GpuInventorySource = hardware.AcceleratorProfile!.InventorySource = "dxgi";
        hardware.GpuAdapters[0].Name = hardware.AcceleratorProfile.AdapterName = "Selected 8 GiB adapter";
        hardware.GpuAdapters[1].Name = "Separate external adapter";
        hardware.RamAvailableBytes = availableRamGiB * GiB;
        hardware.VramFreeMib = 8 * 1024; // not selected-adapter live headroom

        var fit = ModelHardwareFitEstimator.Estimate(11 * GiB, hardware);
        Assert.Equal(expected, fit.Tier);
        Assert.False(fit.RequiresExplicitMultiGpuSplit);
        Assert.Equal(0, fit.PreferredGpuIndex);
        Assert.Equal("Selected 8 GiB adapter", fit.PreferredGpuName);
        Assert.Equal(8 * GiB, fit.TotalDedicatedGpuBytes);
        Assert.Equal(8 * GiB, fit.PreferredGpuDedicatedBytes);
        Assert.Equal(guided, ModelHardwareFitEstimator.EstimateForOnboarding(11 * GiB, hardware));
        if (expected == ModelHardwareFitTier.PartialOffload)
            Assert.Contains("actual launch, speed and current VRAM availability are not verified", fit.Detail);
    }

    [Theory]
    [InlineData(0x1002u, "amd")]
    [InlineData(0x8086u, "intel")]
    public void Selected_vulkan_with_exhausted_dedicated_headroom_does_not_borrow_its_sibling(uint vendor, string name)
    {
        var now = new DateTime(2026, 12, 14, 0, 0, 0, DateTimeKind.Utc);
        var hardware = MixedHardware(vendor, name, secondIsUma: false);
        hardware.GpuInventorySource = hardware.AcceleratorProfile!.InventorySource = "dxgi";
        hardware.AcceleratorProfile.DedicatedHeadroom = new(0, now);
        hardware.RamAvailableBytes = 3 * GiB;
        hardware.VramFreeMib = 8 * 1024;

        var fit = Assert.IsType<ModelHardwareFitEstimate>(
            ModelHardwareFitEstimator.EstimateWithObservedDedicatedBudget(4 * GiB, hardware, now, out var observed));
        Assert.Equal(0, observed!.RemainingBudgetBytes);
        Assert.Equal(ModelHardwareFitTier.NotRecommended, fit.Tier);
        Assert.False(fit.RequiresExplicitMultiGpuSplit);
        Assert.Equal(0, fit.TotalDedicatedGpuBytes);
        Assert.Equal(ModelFitVerdict.Big, ModelHardwareFitEstimator.EstimateForOnboarding(4 * GiB, hardware, now));
    }

    [Fact]
    public void Ambiguous_same_name_vulkan_adapters_do_not_guess_a_physical_index()
    {
        var hardware = MixedHardware(0x8086, "intel", secondIsUma: false);
        hardware.GpuInventorySource = hardware.AcceleratorProfile!.InventorySource = "dxgi";
        hardware.GpuAdapters[1].Name = hardware.GpuAdapters[0].Name;

        var fit = ModelHardwareFitEstimator.Estimate(11 * GiB, hardware);

        Assert.Null(fit.PreferredGpuIndex);
        Assert.Equal(8 * GiB, fit.TotalDedicatedGpuBytes);
        Assert.Equal(ModelHardwareFitTier.PartialOffload, fit.Tier);
    }

    private static RuntimeManagerHardwareStatus MixedHardware(uint vendor, string name, bool secondIsUma)
    {
        var hardware = Hardware(32, 8, secondIsUma ? 2 : 8);
        hardware.GpuAdapters[0].VendorId = vendor;
        hardware.GpuAdapters[1].VendorId = vendor;
        hardware.GpuAdapters[1].SharedSystemMemoryBytes = 16 * GiB;
        hardware.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true, AcceleratorEligible = true, Backend = "text-vulkan", Vendor = name,
            AdapterName = hardware.GpuAdapters[0].Name, DedicatedVideoMemoryBytes = 8 * GiB,
            UsableSystemRamBytes = 24 * GiB
        };
        return hardware;
    }

    [Fact]
    public void Model_is_not_recommended_when_gpu_plus_reserved_ram_are_insufficient()
    {
        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(28 * GiB, Hardware(16, 8));

        Assert.Equal(ModelHardwareFitTier.NotRecommended, estimate.Tier);
    }

    [Fact]
    public void Cpu_only_host_is_reported_as_ram_only_not_as_full_gpu_fit()
    {
        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(4 * GiB, Hardware(32));

        Assert.Equal(ModelHardwareFitTier.PartialOffload, estimate.Tier);
        Assert.Equal(0, estimate.PreferredGpuDedicatedBytes);
        Assert.Contains("CPU", estimate.Summary, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0x1002u)]
    [InlineData(0x8086u)]
    public void Completed_legacy_UMA_inventory_does_not_count_a_reserved_or_legacy_reported_pool_as_dedicated(uint vendor)
    {
        var hardware = Hardware(16, 2);
        hardware.GpuAdapters[0].VendorId = vendor;
        hardware.GpuAdapters[0].SharedSystemMemoryBytes = 8 * GiB;

        var small = ModelHardwareFitEstimator.Estimate(GiB, hardware);
        Assert.Equal(ModelHardwareFitTier.PartialOffload, small.Tier);
        Assert.Equal(0, small.PreferredGpuMemoryLimitBytes);
        Assert.Equal(0, small.PreferredGpuDedicatedBytes);
        Assert.Equal(0, small.TotalDedicatedGpuBytes);

        var aboveHostRam = ModelHardwareFitEstimator.Estimate(7 * GiB, hardware);
        Assert.Equal(ModelHardwareFitTier.NotRecommended, aboveHostRam.Tier);
    }

    [Fact]
    public void Legacy_CUDA_total_can_still_help_when_gpu_inventory_is_unavailable()
    {
        var hardware = Hardware(16);
        hardware.GpuInventoryAvailable = false;
        hardware.GpuDetected = true;
        hardware.VramTotalMib = 8192;

        var fit = ModelHardwareFitEstimator.Estimate(4 * GiB, hardware);
        Assert.Equal(ModelHardwareFitTier.ExcellentFullGpu, fit.Tier);
        Assert.Equal(8 * GiB, fit.PreferredGpuDedicatedBytes);
    }

    [Fact]
    public void Shared_memory_accelerator_uses_the_normalized_profile_without_double_counting_RAM()
    {
        RuntimeManagerHardwareStatus hardware = Hardware(32);
        hardware.GpuAdapters.Add(new GpuAdapterStatus
        {
            Index = 0,
            Name = "AMD Radeon 780M",
            VendorId = 0x1002,
            DedicatedVideoMemoryBytes = 512L * 1024 * 1024,
            SharedSystemMemoryBytes = 15 * GiB
        });
        hardware.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true,
            AcceleratorEligible = true,
            Backend = "text-vulkan",
            Vendor = "amd",
            AdapterName = "AMD Radeon 780M",
            DedicatedVideoMemoryBytes = 0,
            SharedSystemMemoryLimitBytes = 15 * GiB,
            SystemRamBytes = 32 * GiB,
            UsableSystemRamBytes = 24 * GiB,
            SharedMemoryPrimary = true,
            InventorySource = "dxgi"
        };

        ModelHardwareFitEstimate withinAperture = ModelHardwareFitEstimator.Estimate(10 * GiB, hardware);
        ModelHardwareFitEstimate beyondAperture = ModelHardwareFitEstimator.Estimate(21 * GiB, hardware);

        Assert.Equal(ModelHardwareFitTier.ExcellentFullGpu, withinAperture.Tier);
        Assert.Equal("AMD Radeon 780M", withinAperture.PreferredGpuName);
        Assert.Equal(0, withinAperture.PreferredGpuDedicatedBytes);
        Assert.Equal(15 * GiB, withinAperture.PreferredGpuMemoryLimitBytes);
        Assert.True(withinAperture.UsesSharedSystemMemory);
        Assert.Contains("same system-RAM pool", withinAperture.Detail, StringComparison.OrdinalIgnoreCase);

        // 21 GiB needs over 24 GiB with the estimator's runtime reserve. It must not get an
        // imaginary 15 GiB UMA aperture added on top of the 24 GiB conservative RAM budget.
        Assert.Equal(ModelHardwareFitTier.NotRecommended, beyondAperture.Tier);
        Assert.Equal(0, beyondAperture.TotalDedicatedGpuBytes);
    }

    [Fact]
    public void Shared_memory_fit_reports_host_offload_without_claiming_aperture_plus_RAM()
    {
        RuntimeManagerHardwareStatus hardware = Hardware(32);
        hardware.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true,
            AcceleratorEligible = true,
            Backend = "text-vulkan",
            Vendor = "intel",
            AdapterName = "Intel Arc integrated",
            SharedSystemMemoryLimitBytes = 15 * GiB,
            SystemRamBytes = 32 * GiB,
            UsableSystemRamBytes = 24 * GiB,
            SharedMemoryPrimary = true,
            InventorySource = "dxgi"
        };

        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(20 * GiB, hardware);

        Assert.Equal(ModelHardwareFitTier.PartialOffload, estimate.Tier);
        Assert.True(estimate.UsesSharedSystemMemory);
        Assert.Contains("not counted twice", estimate.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Ineligible_physical_GPU_does_not_contribute_to_model_fit_capacity()
    {
        RuntimeManagerHardwareStatus hardware = Hardware(16, 8);
        hardware.GpuAdapters.Add(new GpuAdapterStatus
        {
            Index = 0,
            Name = "AMD discrete without backend",
            VendorId = 0x1002,
            DedicatedVideoMemoryBytes = 8 * GiB,
            SharedSystemMemoryBytes = 12 * GiB
        });
        hardware.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true,
            AcceleratorEligible = false,
            Backend = "cpu",
            Vendor = "amd",
            AdapterName = "AMD discrete without backend",
            DedicatedVideoMemoryBytes = 8 * GiB,
            SharedSystemMemoryLimitBytes = 12 * GiB,
            SystemRamBytes = 16 * GiB,
            UsableSystemRamBytes = 8 * GiB,
            InventorySource = "dxgi"
        };

        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(6 * GiB, hardware);

        Assert.Equal(ModelHardwareFitTier.PartialOffload, estimate.Tier);
        Assert.Equal(0, estimate.PreferredGpuMemoryLimitBytes);
        Assert.Equal(0, estimate.PreferredGpuDedicatedBytes);
        Assert.Equal(8 * GiB, estimate.UsableSystemRamBytes);
        Assert.Contains("no compatible PaRuX text backend", estimate.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Shared_memory_profile_uses_the_same_eight_GiB_budget_as_first_run_on_a_16_GiB_host()
    {
        RuntimeManagerHardwareStatus hardware = Hardware(16);
        hardware.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true,
            AcceleratorEligible = true,
            Backend = "text-vulkan",
            Vendor = "amd",
            AdapterName = "AMD Radeon 780M",
            SharedSystemMemoryLimitBytes = 15 * GiB,
            SystemRamBytes = 16 * GiB,
            UsableSystemRamBytes = 8 * GiB,
            SharedMemoryPrimary = true,
            InventorySource = "dxgi"
        };

        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(7 * GiB, hardware);

        Assert.Equal(8 * GiB, estimate.UsableSystemRamBytes);
        Assert.Equal(8 * GiB, estimate.PreferredGpuMemoryLimitBytes);
        Assert.Equal(ModelHardwareFitTier.NotRecommended, estimate.Tier);
    }

    [Fact]
    public void Missing_size_returns_unknown_instead_of_fabricating_fit()
    {
        ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(0, Hardware(32, 24));
        Assert.Equal(ModelHardwareFitTier.Unknown, estimate.Tier);
    }

    [Theory]
    [InlineData(4, 2)]
    [InlineData(8, 4)]
    [InlineData(12, 6)]
    [InlineData(16, 8)]
    [InlineData(32, 24)]
    [InlineData(64, 48)]
    public void System_ram_reserves_windows_and_runtime_headroom(long totalGiB, long expectedUsableGiB)
    {
        Assert.Equal(expectedUsableGiB * GiB, ModelHardwareFitEstimator.CalculateUsableSystemRam(totalGiB * GiB));
    }
}
