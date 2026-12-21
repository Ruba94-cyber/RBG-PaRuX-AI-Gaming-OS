using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ManagedComfyCatalogueCapacityTests
{
    private const long Gib = 1L << 30;
    private static readonly DateTime Now = new(2026, 12, 21, 0, 0, 0, DateTimeKind.Utc);

    private static GpuInventoryStatus Inventory() => new()
    {
        Available = true, Source = "dxgi",
        Adapters =
        [
            new() { Index = 0, VendorId = 0x10de, DedicatedVideoMemoryBytes = 16 * Gib },
            new() { Index = 1, VendorId = 0x1002, DedicatedVideoMemoryBytes = 8 * Gib }
        ]
    };

    private static MediaCatalogue Fixture()
    {
        const string cap = "image.generate";
        MediaCatalogueVariant Variant(string id, long bytes, long downloads, string lane = "standard") =>
            new(id, id, lane, lane == "standard" ? null : "fixture lane", "bf16", "fixture/catalogue",
                id + ".safetensors", id + ".safetensors", bytes, "exact_listing", "apache-2.0", 1,
                true, false, "z-image", [], new string('a', 40), new string('b', 64),
                Discovery: new(downloads, 1, Now, "publisher metadata", Now));
        return new MediaCatalogue(1, [new(cap, "Image", new(1, 0, 0))],
            [new("z-image", "Image", cap, "supported", null, "z-image", 4, 0, 0,
            [
                Variant("large-standard", 11 * Gib, 1000),
                Variant("small-standard", 3 * Gib, 10),
                Variant("large-nonstandard", 11 * Gib, 3, "uncensored"),
                Variant("curated", 3 * Gib, 1) with { Discovery = null }
            ])]);
    }

    private static MediaCatalogueResponse Build(MediaHardware hardware, MediaHardware? managed,
        bool current = true, string? installed = null, MediaCatalogue? catalogue = null) =>
        MediaCatalogueView.Build(catalogue ?? Fixture(), hardware, "fixture", "standard",
            installed is null ? new HashSet<string>() : new HashSet<string> { installed }, _ => null,
            discoveredUsable: current, batchObservedUtc: Now, ggufLoaderVerified: () => false,
            managedComfyCapacity: managed);

    [Theory]
    [InlineData("amd", "small-standard", "too_large")]
    [InlineData("nvidia", "large-standard", "fits")]
    [InlineData("nvidia-cu126", "large-standard", "fits")]
    [InlineData("intel", null, "unknown")]
    public void Fresh_standard_badge_uses_single_dedicated_capacity_and_leaves_existing_actions_alone(
        string variant, string? proposed, string largeFit)
    {
        MediaHardware hw = MediaHardware.From(Inventory(), 8 * Gib);
        var control = Assert.Single(Build(hw, null).Capabilities);
        Assert.Equal("large-standard", Assert.Single(control.Entries, x => x.Lane == "standard" && x.IsBestProposed).VariantId);
        var observed = Build(hw, hw.ForInstalledComfyPortable(new("v0.7.0", variant)));
        var actual = Assert.Single(observed.Capabilities);
        foreach (var legacy in control.Entries)
        {
            var entry = Assert.Single(actual.Entries, x => x.VariantId == legacy.VariantId);
            Assert.Equal(legacy.Downloadable, entry.Downloadable);
            Assert.Equal(legacy.DownloadUrl, entry.DownloadUrl);
            Assert.Equal(legacy.Support, entry.Support);
            Assert.Equal(legacy.UsedAutomatically, entry.UsedAutomatically);
            Assert.Equal(legacy.Installed, entry.Installed);
            if (!entry.Discovered || entry.Lane != "standard")
            {
                Assert.Null(entry.ManagedComfyCapacityFit);
                Assert.Equal(legacy.IsBestProposed, entry.IsBestProposed);
                Assert.Equal(legacy.IsRecommended, entry.IsRecommended);
                Assert.Equal(legacy.FitClass, entry.FitClass);
                Assert.Equal(legacy.Reason, entry.Reason);
            }
        }
        var high = Assert.Single(actual.Entries, x => x.VariantId == "large-standard");
        Assert.Equal(largeFit, high.ManagedComfyCapacityFit);
        Assert.Equal(largeFit, high.FitClass);
        var cards = Assert.Single(MediaHubPresenter.Build(observed, "standard")).DiscoveredCards;
        if (proposed is null)
            Assert.DoesNotContain(cards, card => card.IsBestProposed);
        else
            Assert.Equal(proposed, Assert.Single(cards, card => card.IsBestProposed).VariantId);
        Assert.All(cards, card =>
        {
            Assert.DoesNotContain("Fits this GPU", card.Subtitle);
            Assert.Contains("memory", MediaHubPresenter.ManagedComfyCapacityLine(card.Entry, false));
            Assert.Contains("memoria", MediaHubPresenter.ManagedComfyCapacityLine(card.Entry, true));
        });
        Assert.Equal(control.AutomaticFile, actual.AutomaticFile);
        Assert.Equal(control.AutomaticExplanation, actual.AutomaticExplanation);
    }

    [Theory]
    [InlineData("another-amd")]
    [InlineData("uma")]
    [InlineData("ambiguous-index")]
    [InlineData("insufficient-witness")]
    public void Multiple_UMA_or_unverified_adapters_cannot_borrow_the_other_vendor(string failure)
    {
        var inventory = Inventory();
        switch (failure)
        {
            case "another-amd":
                inventory.Adapters.Add(new() { Index = 2, VendorId = 0x1002, DedicatedVideoMemoryBytes = 8 * Gib });
                break;
            case "uma":
                inventory.Adapters[1].Name = "Radeon 780M";
                break;
            case "ambiguous-index":
                inventory.Adapters[1].Index = 0;
                break;
            case "insufficient-witness":
                inventory.Source = "other";
                break;
        }
        var hw = MediaHardware.From(inventory, 8 * Gib);
        var actual = Assert.Single(Build(hw, hw.ForInstalledComfyPortable(new("v0.7.0", "amd"))).Capabilities);
        var high = Assert.Single(actual.Entries, x => x.VariantId == "large-standard");
        Assert.Equal("unknown", high.ManagedComfyCapacityFit);
        Assert.False(high.IsBestProposed);
        Assert.True(high.Downloadable);
    }

    [Fact]
    public void Missing_pins_stale_offers_and_installed_choices_cannot_be_promoted_by_a_capacity_estimate()
    {
        var c = Fixture();
        var altered = new MediaCatalogue(c.Version, c.Capabilities, c.Families.Select(f =>
            f with { Variants = f.Variants.Select(v => v.Id == "large-standard" ? v with { Sha256 = null } : v).ToArray() }).ToArray());
        var hw = MediaHardware.From(Inventory(), 8 * Gib);
        var managed = hw.ForInstalledComfyPortable(new("v0.7.0", "nvidia"));
        var actual = Assert.Single(Build(hw, managed, catalogue: altered).Capabilities);
        var noPin = Assert.Single(actual.Entries, x => x.VariantId == "large-standard");
        Assert.Equal("unknown", noPin.ManagedComfyCapacityFit);
        Assert.False(noPin.IsBestProposed);
        var stale = Assert.Single(Build(hw, managed, current: false).Capabilities);
        Assert.DoesNotContain(stale.Entries, x => x.IsBestProposed);
        var control = Assert.Single(Build(hw, null, installed: "large-standard.safetensors").Capabilities);
        actual = Assert.Single(Build(hw, managed, installed: "large-standard.safetensors").Capabilities);
        Assert.Equal(control.AutomaticFile, actual.AutomaticFile);
        Assert.Equal(control.AutomaticExplanation, actual.AutomaticExplanation);
        Assert.False(Assert.Single(actual.Entries, x => x.Installed).IsBestProposed);
    }

    [Theory]
    [InlineData("same", "amd", 8)]
    [InlineData("compatibility", "nvidia-cu126", 16)]
    [InlineData("changed", "amd", 0)]
    [InlineData("vanished", "amd", 0)]
    [InlineData("appeared", "amd", 0)]
    [InlineData("path-replaced", "amd", 0)]
    [InlineData("no-marker", "amd", -1)]
    [InlineData("malformed", "amd", 0)]
    [InlineData("duplicate", "amd", 0)]
    [InlineData("alias", "amd", 0)]
    [InlineData("oversized", "amd", 0)]
    [InlineData("partial", "amd", 0)]
    public void Package_observation_brackets_the_same_hardware_read_and_does_not_inherit_stale_scope(
        string scenario, string variant, int expectedGib)
    {
        var fixture = Directory.CreateTempSubdirectory("parux-comfy-advice-");
        try
        {
            string marker = Path.Combine(fixture.FullName, ".parux-runtime.json");
            var python = fixture.CreateSubdirectory("python_embeded").FullName;
            if (scenario != "partial") File.WriteAllText(Path.Combine(python, "python.exe"), string.Empty);
            File.WriteAllText(Path.Combine(fixture.CreateSubdirectory("ComfyUI").FullName, "main.py"), string.Empty);
            void Marker(string v) => File.WriteAllText(marker, "{\"Tag\":\"v0.7.0\",\"Variant\":\"" + v + "\"}");
            switch (scenario)
            {
                case "no-marker" or "appeared": break;
                case "malformed": File.WriteAllText(marker, "{"); break;
                case "duplicate": File.WriteAllText(marker, "{\"Tag\":\"v0.7.0\",\"Variant\":\"amd\",\"Variant\":\"nvidia\"}"); break;
                case "alias": Marker("AMD"); break;
                case "oversized": File.WriteAllText(marker, new string(' ', 4097)); break;
                default: Marker(variant); break;
            }
            int packageReads = 0, probes = 0;
            var observed = MediaCatalogueLive.DetectCatalogueHardware(() =>
            {
                var store = new ComfyRuntimeStore(fixture.FullName, fixture.FullName);
                var state = store.ObserveActiveMediaOfferPackage();
                packageReads++;
                return scenario == "path-replaced" && packageReads == 2 ? state with { Root = state.Root + "-other" } : state;
            }, () =>
            {
                probes++;
                Assert.Equal(1, packageReads);
                if (scenario is "changed" or "appeared") Marker("nvidia");
                if (scenario == "vanished") File.Delete(marker);
                return (MediaHardware.From(Inventory(), 8 * Gib), "fixture", "digest");
            });
            Assert.Equal(2, packageReads);
            Assert.Equal(1, probes);
            Assert.Equal(16 * Gib, observed.Hardware.VramBytes);
            if (expectedGib < 0) Assert.Null(observed.ManagedComfyCapacity);
            else if (expectedGib == 0) Assert.Null(Assert.IsType<MediaHardware>(observed.ManagedComfyCapacity).VramBytes);
            else Assert.Equal(expectedGib * Gib, Assert.IsType<MediaHardware>(observed.ManagedComfyCapacity).VramBytes);
        }
        finally { fixture.Delete(recursive: true); }
    }

    [Fact]
    public void Unknown_future_capacity_status_cannot_display_a_legacy_positive_badge()
    {
        var proposal = new MediaCatalogueEntryDto
        {
            Discovered = true, Lane = "standard", IsBestProposed = true, FitClass = "fits",
            ManagedComfyCapacityFit = "future-unknown", Support = "supported", Downloadable = true
        };
        var card = MediaHubPresenter.Card(proposal, false);
        Assert.Equal(MediaHubAction.Download, card.Action);
        Assert.False(card.IsBestProposed);
        Assert.Empty(card.Badge);
        Assert.DoesNotContain("Fits this GPU", card.Subtitle);
        Assert.StartsWith("No capacity estimate:", MediaHubPresenter.ManagedComfyCapacityLine(proposal, false));
    }
}
