using System.Collections.Generic;
using PaRuX.Contracts;
using PaRuX.Intelligence;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHubQuantAdviceTests
{
    private const long Gib = 1024L * 1024 * 1024;

    private static ModelQuantChoice Q(string quant, double gib, string set) => new()
    {
        Quantization = quant, SetName = set, SizeBytes = (long)(gib * Gib), Complete = true, PartCount = 1
    };

    private static IReadOnlyList<ModelHubSplitSetPresentation.QuantChoiceOption> Options() =>
        ModelHubSplitSetPresentation.BuildQuantChoiceOptions(new[]
        {
            Q("Q4_K_M", 4.9, "m-Q4_K_M"), Q("Q5_K_M", 5.7, "m-Q5_K_M"), Q("Q8_0", 8.5, "m-Q8_0"), Q("Q3_K_M", 3.9, "m-Q3_K_M")
        });

    private static RuntimeManagerHardwareStatus Hw(int vramMib, int? freeMib, long ramGib) => new()
    {
        GpuDetected = vramMib > 0, VramTotalMib = vramMib, VramFreeMib = freeMib, RamTotalBytes = ramGib * Gib
    };

    [Fact]
    public void Gpu16Gb_StepsUpToQ5_AndExplainsInBothLanguages()
    {
        var options = Options();
        var hw = Hw(16303, 14000, 32);   // free 13.67 GiB -> budget 12.17: Q5 5.7 <= 9.1 ok, Q8 8.5 > 6.1 no
        var en = ModelHubQuantAdvice.Build(options, hw, QuantTask.Technical, italian: false);
        var it = ModelHubQuantAdvice.Build(options, hw, QuantTask.Technical, italian: true);
        Assert.Equal("Q5_K_M", options[en.PreferredIndex!.Value].Choice.Quantization);
        Assert.Equal(en.PreferredIndex, it.PreferredIndex);
        Assert.StartsWith("Recommended for this PC: Q5_K_M", en.Text);
        Assert.StartsWith("Consigliato per questo PC: Q5_K_M", it.Text);
    }

    [Fact]
    public void SmallGpu_WithRamSpill_StaysAtTheFloor()
    {
        var options = Options();
        var d = ModelHubQuantAdvice.Build(options, Hw(4096, 3500, 16), QuantTask.Technical, italian: false);
        Assert.Equal("Q4_K_M", options[d.PreferredIndex!.Value].Choice.Quantization);
        Assert.Equal(QuantPlacementPlan.GpuPlusRam, d.Decision.Placement);
    }

    [Fact]
    public void NoHardware_RecommendsNothing()
    {
        var d = ModelHubQuantAdvice.Build(Options(), null, QuantTask.Technical, italian: true);
        Assert.Null(d.PreferredIndex);
        Assert.Contains("Scegline uno tu", d.Text);
    }

    [Fact]
    public void Ineligible_physical_gpu_does_not_count_as_runnable_text_vram()
    {
        var hw = Hw(16 * 1024, 14 * 1024, 16);
        hw.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true,
            AcceleratorEligible = false,
            DedicatedVideoMemoryBytes = 16 * Gib,
            Backend = "cpu",
            UsableSystemRamBytes = 8 * Gib
        };

        QuantBudget budget = ModelHubQuantAdvice.BudgetFor(hw);
        Assert.Equal(0, budget.GpuFreeBytes);
        Assert.Equal(8 * Gib, budget.RamFreeBytes);
        var advice = ModelHubQuantAdvice.Build(Options(), hw, QuantTask.Technical, italian: false);
        Assert.NotEqual(QuantPlacementPlan.FullGpu, advice.Decision.Placement);
    }

    [Fact]
    public void Shared_memory_integrated_gpu_never_counts_ram_twice_or_claims_cpu_only()
    {
        var hw = Hw(16 * 1024, 14 * 1024, 16);
        hw.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true,
            AcceleratorEligible = true,
            SharedMemoryPrimary = true,
            Backend = "text-vulkan",
            SharedSystemMemoryLimitBytes = 8 * Gib,
            UsableSystemRamBytes = 12 * Gib
        };

        QuantBudget budget = ModelHubQuantAdvice.BudgetFor(hw);
        Assert.Equal(0, budget.GpuFreeBytes);
        Assert.Equal(12 * Gib, budget.RamFreeBytes);
        var en = ModelHubQuantAdvice.Build(Options(), hw, QuantTask.Technical, italian: false);
        var it = ModelHubQuantAdvice.Build(Options(), hw, QuantTask.Technical, italian: true);
        Assert.NotNull(en.PreferredIndex);
        Assert.Equal(QuantPlacementPlan.Unknown, en.Decision.Placement);
        Assert.DoesNotContain("runs on the CPU", en.Text);
        Assert.Contains("Shared-memory GPU", en.Text);
        Assert.Contains("memoria condivisa", it.Text);
        Assert.Equal(en.PreferredIndex, it.PreferredIndex);
    }

    [Fact]
    public void Free_gpu_memory_telemetry_never_exceeds_normalized_adapter_capacity()
    {
        var hw = Hw(32 * 1024, 24 * 1024, 32);
        hw.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true,
            AcceleratorEligible = true,
            Backend = "text-cuda",
            DedicatedVideoMemoryBytes = 8 * Gib
        };
        Assert.Equal(8 * Gib, ModelHubQuantAdvice.BudgetFor(hw).GpuFreeBytes);
        hw.VramFreeMib = -1;
        Assert.InRange(ModelHubQuantAdvice.BudgetFor(hw).GpuFreeBytes,
            0, 8 * Gib);
        hw.VramFreeMib = 100;
        Assert.Equal(100L * 1024 * 1024, ModelHubQuantAdvice.BudgetFor(hw).GpuFreeBytes);
    }

    [Theory]
    [InlineData("amd", 0L)]
    [InlineData("intel", 1234567L)]
    [InlineData("intel", 8 * Gib)]
    public void Gguf_review_sizes_against_exact_selected_vulkan_headroom(string vendor, long headroom)
    {
        var hw = VulkanHw(vendor, headroom, System.DateTime.UtcNow);
        hw.RamAvailableBytes = 0;
        var options = Options();

        Assert.Equal(headroom, ModelHubQuantAdvice.BudgetFor(hw).GpuFreeBytes);
        var en = ModelHubQuantAdvice.Build(options, hw, QuantTask.Technical, italian: false);
        var it = ModelHubQuantAdvice.Build(options, hw, QuantTask.Technical, italian: true);
        Assert.Contains("selected adapter's dedicated VRAM headroom", en.Text);
        Assert.Contains("margine di VRAM dedicata dell’adattatore selezionato", it.Text);
        Assert.DoesNotContain("capacity estimate", en.Text);
        if (headroom == 0)
        {
            Assert.Null(en.PreferredIndex);
            Assert.Equal(QuantDecisionStatus.NothingFitsAtFloor, en.Decision.Status);
            var manual = ModelHubQuantAdvice.Build(options, hw, QuantTask.Technical, italian: false,
                pinnedSetName: "m-Q5_K_M");
            Assert.Equal(QuantDecisionStatus.UserChoice, manual.Decision.Status);
            Assert.True(manual.Decision.ExceedsBudget);
        }
    }

    [Theory]
    [InlineData("old")]
    [InlineData("future")]
    [InlineData("local")]
    [InlineData("too-large")]
    [InlineData("negative")]
    [InlineData("inventory")]
    [InlineData("profile")]
    [InlineData("backend")]
    [InlineData("error")]
    [InlineData("missing")]
    public void Gguf_review_does_not_borrow_legacy_free_vram_when_vulkan_evidence_is_unbound(string variant)
    {
        var now = System.DateTime.UtcNow;
        var hw = VulkanHw("amd", variant switch { "too-large" => 9 * Gib, "negative" => -1, _ => 0 },
            variant switch
            {
                "old" => now.AddMinutes(-2),
                "future" => now.AddMinutes(2),
                "local" => System.DateTime.SpecifyKind(now, System.DateTimeKind.Local),
                _ => now
            });
        if (variant == "inventory") hw.GpuInventorySource = "legacy";
        if (variant == "profile") hw.AcceleratorProfile!.InventorySource = "legacy";
        if (variant == "backend") hw.AcceleratorProfile!.Backend = "text-cpu";
        if (variant == "error") hw.GpuInventoryError = "unavailable";
        if (variant == "missing") hw.AcceleratorProfile!.DedicatedHeadroom = null;

        var advice = ModelHubQuantAdvice.Build(Options(), hw, QuantTask.Technical, italian: false);

        Assert.Equal((long)(8 * Gib * ModelHubQuantAdvice.AssumedFreeVramFraction),
            ModelHubQuantAdvice.BudgetFor(hw).GpuFreeBytes);
        Assert.Contains("Current VRAM headroom is unconfirmed", advice.Text);
        Assert.DoesNotContain("dedicated VRAM headroom at the", advice.Text);
    }

    [Theory]
    [InlineData("amd", "gone")]
    [InlineData("intel", "renamed")]
    [InlineData("amd", "other-vendor")]
    [InlineData("intel", "different-capacity")]
    [InlineData("amd", "ambiguity")]
    [InlineData("intel", "claimed-uma")]
    public void Complete_contradictory_inventory_cannot_donate_live_or_estimated_vulkan_capacity(
        string vendor, string mismatch)
    {
        var hw = VulkanHw(vendor, 8 * Gib, System.DateTime.UtcNow);
        hw.RamAvailableBytes = 0;
        var adapter = hw.GpuAdapters[0];
        switch (mismatch)
        {
            case "gone": hw.GpuAdapters.Clear(); break;
            case "renamed": adapter.Name = "Another graphics adapter"; break;
            case "other-vendor": adapter.VendorId = 0x10de; break;
            case "different-capacity": adapter.DedicatedVideoMemoryBytes--; break;
            case "ambiguity":
                hw.GpuAdapters.Add(new() { Index = 1, Name = adapter.Name, VendorId = adapter.VendorId,
                    DedicatedVideoMemoryBytes = adapter.DedicatedVideoMemoryBytes });
                break;
            case "claimed-uma": adapter.Name = hw.AcceleratorProfile!.AdapterName = "Intel Iris Xe Graphics"; break;
        }

        Assert.Equal(0, ModelHubQuantAdvice.BudgetFor(hw).GpuFreeBytes);
        var suggestion = ModelHubQuantAdvice.Build(Options(), hw, QuantTask.Technical, false);
        Assert.Null(suggestion.PreferredIndex);
        Assert.Contains("its VRAM was not counted", suggestion.Text);
        Assert.DoesNotContain("capacity estimate", suggestion.Text);
        Assert.DoesNotContain("headroom at the", suggestion.Text);
        var manual = ModelHubQuantAdvice.Build(Options(), hw, QuantTask.Technical, false,
            pinnedSetName: "m-Q5_K_M");
        Assert.Equal(QuantDecisionStatus.UserChoice, manual.Decision.Status);
        Assert.NotNull(manual.PreferredIndex);
    }

    private static RuntimeManagerHardwareStatus VulkanHw(string vendor, long headroom, System.DateTime when)
    {
        // The unbound scalar can be from a different adapter or status observation.
        RuntimeManagerHardwareStatus hw = Hw(16 * 1024, 12 * 1024, 32);
        hw.GpuInventoryAvailable = true;
        hw.GpuInventorySource = "dxgi";
        const string label = "Fixture graphics";
        hw.GpuAdapters = [new() { Index = 0, Name = label,
            VendorId = vendor == "amd" ? 0x1002u : 0x8086u, DedicatedVideoMemoryBytes = 8 * Gib }];
        hw.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            GpuPresent = true, AcceleratorEligible = true, Backend = "text-vulkan", Vendor = vendor,
            InventorySource = "dxgi", AdapterName = label, DedicatedVideoMemoryBytes = 8 * Gib,
            DedicatedHeadroom = new RuntimeDedicatedVramHeadroom(headroom, when)
        };
        return hw;
    }

    [Fact]
    public void Missing_hardware_memory_does_not_claim_a_model_will_not_fit()
    {
        var hw = Hw(0, null, 0);
        var advice = ModelHubQuantAdvice.Build(Options(), hw, QuantTask.General, italian: false);
        Assert.Null(advice.PreferredIndex);
        Assert.Contains("not measured", advice.Text);
        Assert.Equal(QuantDecisionStatus.NoUsableVariant, advice.Decision.Status);
    }

    [Fact]
    public void ManualPick_WinsAndIsNotReplacedByTheRecommendation()
    {
        var options = Options();
        var d = ModelHubQuantAdvice.Build(options, Hw(16303, 14000, 32), QuantTask.Technical, italian: false, pinnedSetName: "m-Q3_K_M");
        Assert.Equal(QuantDecisionStatus.UserChoice, d.Decision.Status);
        Assert.Equal("Q3_K_M", options[d.PreferredIndex!.Value].Choice.Quantization);
        Assert.True(d.Decision.BelowQualityFloor);
    }

    [Fact]
    public void Pinned_model_is_preserved_when_hardware_detection_is_unavailable()
    {
        var options = Options();
        var en = ModelHubQuantAdvice.Build(options, null, QuantTask.Technical,
            italian: false, pinnedSetName: "m-Q5_K_M");
        var it = ModelHubQuantAdvice.Build(options, null, QuantTask.Technical,
            italian: true, pinnedSetName: "m-q5_k_m");

        Assert.Equal(QuantDecisionStatus.UserChoice, en.Decision.Status);
        Assert.Equal(QuantPlacementPlan.Unknown, en.Decision.Placement);
        Assert.Equal("Q5_K_M", options[en.PreferredIndex!.Value].Choice.Quantization);
        Assert.Equal(en.PreferredIndex, it.PreferredIndex);
        Assert.Contains("not been detected", en.Text);
        Assert.Contains("non è ancora stato rilevato", it.Text);
    }

    [Fact]
    public void A_stale_manual_set_is_never_silently_swapped_for_a_different_quantisation()
    {
        var options = Options();
        var en = ModelHubQuantAdvice.Build(options, Hw(16384, 14000, 32),
            QuantTask.Technical, italian: false, pinnedSetName: "removed-Q8");
        var it = ModelHubQuantAdvice.Build(options, null,
            QuantTask.Technical, italian: true, pinnedSetName: "removed-Q8");

        Assert.Null(en.PreferredIndex);
        Assert.Null(it.PreferredIndex);
        Assert.Equal(QuantDecisionStatus.NoUsableVariant, en.Decision.Status);
        Assert.Contains("will not replace it automatically", en.Text);
        Assert.Contains("non lo sostituisce automaticamente", it.Text);
    }

    [Fact]
    public void Reviewed_variant_selects_its_exact_set_even_with_a_shared_basename()
    {
        ModelSearchResult repo = Search();
        ModelQuantChoice selected = Published("first");
        var reviewed = new ModelHubSplitSetPresentation.ReviewedQuantChoice(repo, repo.RepositoryRevision, selected);
        // The review owns immutable evidence and must not follow later mutations.
        selected.FilePaths[0] = "changed.gguf";
        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions([Published("first"), Published("second")]);
        int? current = reviewed.FindCurrentOption(Search(), options);
        var advice = ModelHubQuantAdvice.Build(options, null, QuantTask.Technical, false, pinnedOptionIndex: current ?? -1);
        Assert.Equal(QuantDecisionStatus.UserChoice, advice.Decision.Status);
        Assert.Equal("first", options[advice.PreferredIndex!.Value].Choice.Directory);
        Assert.Null(ModelHubQuantAdvice.Build(options, null, QuantTask.Technical, false,
            pinnedSetName: "model").PreferredIndex);
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("repository")]
    [InlineData("directory")]
    [InlineData("path")]
    [InlineData("size")]
    [InlineData("hash")]
    [InlineData("quant")]
    [InlineData("duplicate")]
    [InlineData("incomplete")]
    public void Changed_or_ambiguous_prior_variant_disables_the_default_instead_of_switching(string change)
    {
        ModelSearchResult repo = Search();
        var reviewed = new ModelHubSplitSetPresentation.ReviewedQuantChoice(repo, repo.RepositoryRevision, Published("first"));
        ModelSearchResult current = Search();
        ModelQuantChoice updated = Published("first");
        List<ModelQuantChoice> rows = [updated, Published("second")];
        switch (change)
        {
            case "revision": current.RepositoryRevision = new string('b', 40); break;
            case "repository": current.RepoId = "fixture/alternate"; break;
            case "directory": updated.Directory = "other"; break;
            case "path": updated.FilePaths[0] = "first/other.gguf"; break;
            case "size": updated.PartSizeBytes[0]--; break;
            case "hash": updated.PartSha256[0] = new string('b', 64); break;
            case "quant": updated.Quantization = "Q8_0"; break;
            case "duplicate": rows.Add(Published("first")); break;
            case "incomplete": updated.Complete = false; break;
        }
        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions(rows);
        int? index = reviewed.FindCurrentOption(current, options);
        Assert.Null(index);
        var advice = ModelHubQuantAdvice.Build(options, Hw(16384, 14000, 32), QuantTask.Technical, false,
            pinnedOptionIndex: index ?? -1);
        Assert.Null(advice.PreferredIndex);
        Assert.Contains("will not replace it automatically", advice.Text);
    }

    [Fact]
    public void Unpinned_review_can_only_be_reused_in_the_original_listing()
    {
        var repo = Search();
        repo.RepositoryRevision = null;
        var variant = Published("first");
        var reviewed = new ModelHubSplitSetPresentation.ReviewedQuantChoice(repo, null, variant);
        var options = ModelHubSplitSetPresentation.BuildQuantChoiceOptions([variant]);
        Assert.Equal(0, reviewed.FindCurrentOption(repo, options));
        var refreshed = Search();
        refreshed.RepositoryRevision = null;
        Assert.Null(reviewed.FindCurrentOption(refreshed, options));
    }

    private static ModelSearchResult Search() => new()
    {
        RepoId = "fixture/model", RepositoryRevision = new string('a', 40)
    };

    private static ModelQuantChoice Published(string directory) => new()
    {
        SetName = "model", Directory = directory, Quantization = "Q4_K_M", Complete = true,
        PartCount = 1, SizeBytes = 4 * Gib, FilePaths = [directory + "/model.gguf"],
        PartSizeBytes = [4 * Gib], PartSha256 = [new string('a', 64)]
    };

    [Fact]
    public void Low_memory_without_a_quality_floor_fit_has_no_automatic_quantisation()
    {
        var advice = ModelHubQuantAdvice.Build(Options(), Hw(0, null, 4),
            QuantTask.Technical, italian: false);

        Assert.Null(advice.PreferredIndex);
        Assert.Equal(QuantDecisionStatus.NothingFitsAtFloor, advice.Decision.Status);
        Assert.DoesNotContain("Recommended for this PC:", advice.Text);
    }
    [Theory]
    [InlineData(0L, 0L)]
    [InlineData(3L, 3L)]
    [InlineData(10L, 8L)]
    [InlineData(-1L, 8L)]
    [InlineData(33L, 8L)]
    [InlineData(null, 8L)]
    public void Observed_host_ram_only_caps_the_existing_budget(long? observedGiB, long expectedGiB)
    {
        var hw = Hw(8 * 1024, 6 * 1024, 32);
        hw.AcceleratorProfile = new RuntimeAcceleratorProfile
        {
            AcceleratorEligible = true,
            DedicatedVideoMemoryBytes = 8 * Gib,
            UsableSystemRamBytes = 8 * Gib
        };
        hw.RamAvailableBytes = observedGiB * Gib;

        QuantBudget budget = ModelHubQuantAdvice.BudgetFor(hw);

        Assert.Equal(expectedGiB * Gib, budget.RamFreeBytes);
        Assert.Equal(6 * Gib, budget.GpuFreeBytes);
        Assert.True(budget.RamAlreadyUsableBudget);
    }

    [Fact]
    public void Measured_zero_is_not_missing_hardware_and_does_not_override_a_manual_choice()
    {
        var hw = Hw(0, null, 32);
        hw.RamAvailableBytes = 0;
        var options = Options();

        var automatic = ModelHubQuantAdvice.Build(options, hw, QuantTask.Technical, italian: false);
        var manual = ModelHubQuantAdvice.Build(options, hw, QuantTask.Technical, italian: false,
            pinnedSetName: "m-Q5_K_M");

        Assert.Null(automatic.PreferredIndex);
        Assert.Equal(QuantDecisionStatus.NothingFitsAtFloor, automatic.Decision.Status);
        Assert.Equal(QuantDecisionStatus.UserChoice, manual.Decision.Status);
        Assert.Equal("m-Q5_K_M", options[manual.PreferredIndex!.Value].Choice.SetName);
        Assert.True(manual.Decision.ExceedsBudget);
    }
}
