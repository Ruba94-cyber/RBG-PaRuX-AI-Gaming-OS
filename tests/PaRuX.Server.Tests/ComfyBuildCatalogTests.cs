using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ComfyBuildCatalogTests
{
    private static IReadOnlyList<RuntimeReleaseAsset> AllAssets => new RuntimeReleaseAsset[]
    {
        new("ComfyUI_windows_portable_nvidia.7z", "https://example/nvidia", 10, "sha256:" + new string('a', 64)),
        new("ComfyUI_windows_portable_nvidia_cu126.7z", "https://example/nvidia-cu126", 11),
        new("ComfyUI_windows_portable_amd.7z", "https://example/amd", 12),
        new("ComfyUI_windows_portable_intel.7z", "https://example/intel", 13),
        new("ComfyUI.tar.gz", "https://example/source", 1)
    };

    private static GpuInventoryStatus Gpu(uint vendor) => new()
    {
        Available = true,
        Source = "test",
        Adapters = new List<GpuAdapterStatus>
        {
            new() { Index = 0, Name = "test", VendorId = vendor, DedicatedVideoMemoryBytes = 16L * 1024 * 1024 * 1024 }
        }
    };

    private const string VersionedAssetName = "ComfyUI_windows_portable_nvidia.7z";

    [Theory]
    [InlineData("v1.2.3", "v1.2.3", true)]
    [InlineData("v1.2.3+cuda", "v1.2.3%2Bcuda", true)]
    [InlineData("v1.2.3", "v1.2.4", false)]
    [InlineData("v1.2.3", "V1.2.3", false)]
    [InlineData("v1.2.3", "%761.2.3", false)]
    [InlineData("v1.2.3", "junk/../v1.2.3", false)]
    [InlineData("v1.2.3", "junk/%2E%2E/v1.2.3", false)]
    [InlineData("v1.2.3", "v1.2.3/", false)]
    [InlineData("v1.2.3", "v1.2.3%2Ffoo", false)]
    [InlineData("v1.2.3", "v1.2.3/.", false)]
    public void Selected_asset_must_point_to_the_canonical_exact_release_tag(string tag, string urlSegment, bool accepted)
    {
        var asset = VersionedAsset(urlSegment);
        var release = new RuntimeReleaseInfo(tag, null, [asset]);
        var option = Assert.Single(ComfyBuildCatalog.ListSelections(release.Assets, Gpu(0x10DE)));
        var selected = ComfyBuildCatalog.SelectForInstall(release.Assets, Gpu(0x10DE), null);
        if (accepted)
        {
            ComfyBuildCatalog.ValidateSelectedReleaseAsset(release, option);
            ComfyBuildCatalog.ValidateSelectedReleaseAsset(release, selected);
        }
        else
        {
            Assert.Throws<InvalidDataException>(() => ComfyBuildCatalog.ValidateSelectedReleaseAsset(release, option));
            Assert.Throws<InvalidDataException>(() => ComfyBuildCatalog.ValidateSelectedReleaseAsset(release, selected));
        }
    }

    [Fact]
    public void Colliding_asset_name_or_unlisted_object_does_not_certify_a_release_member()
    {
        var asset = VersionedAsset("v1.2.3");
        var alias = asset with { Name = asset.Name.ToUpperInvariant() };
        var selection = new ComfyBuildCatalog.Selection("nvidia", asset, true);
        Assert.Throws<InvalidDataException>(() => ComfyBuildCatalog.ValidateSelectedReleaseAsset(
            new RuntimeReleaseInfo("v1.2.3", null, [asset, alias]), selection));
        Assert.Throws<InvalidDataException>(() => ComfyBuildCatalog.ValidateSelectedReleaseAsset(
            new RuntimeReleaseInfo("v1.2.3", null, [asset, asset]), selection));
        Assert.Throws<InvalidDataException>(() => ComfyBuildCatalog.ValidateSelectedReleaseAsset(
            new RuntimeReleaseInfo("v1.2.3", null, [asset with { SizeBytes = 2 }]), selection));
    }

    [Fact]
    public void Comfy_discovery_and_worker_both_check_release_identity_before_use()
    {
        const string path = "src/PaRuX.Server/RuntimeInstallService.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string source = File.ReadAllText(Path.Combine(directory.FullName, path));
        const string check = "ComfyBuildCatalog.ValidateSelectedReleaseAsset(release, selection);";
        int catalog = source.IndexOf("private async Task<List<RuntimeBuildOption>> ListComfyAvailableAsync", StringComparison.Ordinal);
        int catalogCheck = source.IndexOf(check, catalog, StringComparison.Ordinal);
        Assert.InRange(catalogCheck, catalog, source.IndexOf("options.Add(new RuntimeBuildOption", catalog, StringComparison.Ordinal));
        int worker = source.IndexOf("private async Task RunComfyInstallAsync(", StringComparison.Ordinal);
        int select = source.IndexOf("ComfyBuildCatalog.SelectForInstall(", worker, StringComparison.Ordinal);
        int workerCheck = source.IndexOf(check, select, StringComparison.Ordinal);
        Assert.InRange(workerCheck, select, source.IndexOf("_comfyStore.TryActivateInstalled(identity)", select, StringComparison.Ordinal));
        Assert.True(workerCheck < source.IndexOf("await DownloadAssetAsync(selection.Asset", select, StringComparison.Ordinal));
    }

    private static RuntimeReleaseAsset VersionedAsset(string tagSegment) =>
        new(VersionedAssetName,
            $"https://github.com/Comfy-Org/ComfyUI/releases/download/{tagSegment}/{VersionedAssetName}",
            1, "sha256:" + new string('a', 64));

    [Fact]
    public void ListSelections_exposes_all_official_windows_variants_and_marks_nvidia_recommended()
    {
        IReadOnlyList<ComfyBuildCatalog.Selection> selections = ComfyBuildCatalog.ListSelections(AllAssets, Gpu(0x10DE));

        Assert.Equal(4, selections.Count);
        Assert.Equal("nvidia", Assert.Single(selections.Where(s => s.Recommended)).Variant);
        Assert.Contains(selections, s => s.Variant == "amd" && s.Asset.Name.EndsWith("_amd.7z"));
        Assert.DoesNotContain(selections, s => s.Asset.Name.EndsWith(".tar.gz"));
    }

    [Theory]
    [InlineData(0x10DEu, "nvidia")]
    [InlineData(0x1002u, "amd")]
    [InlineData(0x8086u, "intel")]
    public void InferRecommendedVariant_uses_real_adapter_vendor_ids(uint vendor, string expected)
    {
        Assert.Equal(expected, ComfyBuildCatalog.InferRecommendedVariant(Gpu(vendor)));
    }

    [Fact]
    public void InferRecommendedVariant_prefers_discrete_nvidia_when_multiple_vendors_are_present()
    {
        GpuInventoryStatus gpu = Gpu(0x1002);
        gpu.Adapters.Add(new GpuAdapterStatus { Index = 1, Name = "NVIDIA", VendorId = 0x10DE });
        Assert.Equal("nvidia", ComfyBuildCatalog.InferRecommendedVariant(gpu));
    }

    [Fact]
    public void SelectForInstall_honors_an_explicit_compatibility_variant()
    {
        ComfyBuildCatalog.Selection selected = ComfyBuildCatalog.SelectForInstall(AllAssets, Gpu(0x10DE), "nvidia_cu126");
        Assert.Equal("nvidia-cu126", selected.Variant);
        Assert.EndsWith("_nvidia_cu126.7z", selected.Asset.Name);
    }

    [Fact]
    public void SelectForInstall_falls_back_to_cu126_when_release_has_no_normal_nvidia_asset()
    {
        IReadOnlyList<RuntimeReleaseAsset> assets = AllAssets.Where(a => a.Name != "ComfyUI_windows_portable_nvidia.7z").ToList();
        ComfyBuildCatalog.Selection selected = ComfyBuildCatalog.SelectForInstall(assets, Gpu(0x10DE), null);
        Assert.Equal("nvidia-cu126", selected.Variant);
    }

    [Fact]
    public void Auto_selection_fails_honestly_when_gpu_inventory_is_unavailable()
    {
        var gpu = new GpuInventoryStatus { Available = false, Source = "test-error" };
        Assert.Throws<InvalidOperationException>(() => ComfyBuildCatalog.SelectForInstall(AllAssets, gpu, null));
    }

    [Fact]
    public void Explicit_unknown_variant_is_rejected_before_asset_matching()
    {
        Assert.Throws<InvalidDataException>(() => ComfyBuildCatalog.SelectForInstall(AllAssets, Gpu(0x10DE), "mystery"));
    }
    [Fact]
    public void The_compatible_cuda_fallback_is_recommended_only_when_the_normal_asset_is_missing()
    {
        var assets = AllAssets.Where(a => a.Name != "ComfyUI_windows_portable_nvidia.7z").ToArray();
        var primary = Assert.Single(ComfyBuildCatalog.ListSelections(AllAssets, Gpu(0x10DE)).Where(s => s.Recommended));
        var compatible = Assert.Single(ComfyBuildCatalog.ListSelections(assets, Gpu(0x10DE)).Where(s => s.Recommended));
        Assert.Equal("nvidia", primary.Variant);
        Assert.Equal("nvidia-cu126", compatible.Variant);
        Assert.Equal(3, ComfyBuildCatalog.ListSelections(assets, Gpu(0x10DE)).Count);
        Assert.Equal("nvidia-cu126", ComfyBuildCatalog.SelectForInstall(assets, Gpu(0x10DE), "nvidia-cu126", requireExactVariant: true).Variant);
        Assert.Throws<InvalidOperationException>(() =>
            ComfyBuildCatalog.SelectForInstall(assets, Gpu(0x10DE), "nvidia", requireExactVariant: true));
    }

    [Theory]
    [InlineData(0x1002u)]
    [InlineData(0x8086u)]
    [InlineData(0u)]
    public void Another_vendor_or_an_unavailable_inventory_never_guides_a_cuda_install(uint vendor)
    {
        GpuInventoryStatus inventory = vendor == 0 ? new GpuInventoryStatus { Available = false } : Gpu(vendor);
        var onlyCuda = AllAssets.Where(a => a.Name.Contains("nvidia", StringComparison.Ordinal)).ToArray();
        var choices = ComfyBuildCatalog.ListSelections(onlyCuda, inventory);
        Assert.Equal(2, choices.Count); // still available for manual review
        Assert.DoesNotContain(choices, option => option.Recommended);
        Assert.False(ComfyBuildCatalog.IsGuidedVariantCompatible(inventory, "nvidia-cu126"));
    }

    [Theory]
    [InlineData(0x10DEu, "nvidia", true)]
    [InlineData(0x10DEu, "nvidia-cu126", true)]
    [InlineData(0x1002u, "amd", true)]
    [InlineData(0x8086u, "intel", true)]
    [InlineData(0x8086u, "amd", false)]
    [InlineData(0x10DEu, "NVIDIA", false)]
    [InlineData(0x1002u, "nvidia-cu126", false)]
    public void Fresh_gpu_selection_must_still_support_the_exact_admitted_variant(uint vendor, string variant, bool compatible) =>
        Assert.Equal(compatible, ComfyBuildCatalog.IsGuidedVariantCompatible(Gpu(vendor), variant));

    [Fact]
    public void Guided_options_skip_nonrecommended_or_ambiguous_offers_without_falling_back()
    {
        RuntimeBuildOption Option(string tag, bool recommended, string variant, long bytes = 1, string backend = "media-comfyui") =>
            new() { Backend = backend, Tag = tag, Variant = variant, AssetSizeBytes = bytes, Recommended = recommended };
        RuntimeBuildOption[] unsuitable =
        [
            Option("v6", false, "amd"),
            Option("v5", true, "unknown"),
            Option("v4", true, "nvidia", bytes: 0),
            Option("v3", true, "nvidia", backend: "text-cuda"),
            Option("v2", true, "nvidia"),
            Option("v2", true, "nvidia-cu126")
        ];
        Assert.Null(ComfyBuildCatalog.PickGuidedOption(unsuitable));
        var valid = Option("v1", true, "nvidia-cu126");
        Assert.Same(valid, ComfyBuildCatalog.PickGuidedOption([.. unsuitable, valid]));
    }

}
