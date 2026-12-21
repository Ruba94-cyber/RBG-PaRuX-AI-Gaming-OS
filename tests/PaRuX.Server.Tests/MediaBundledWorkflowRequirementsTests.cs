using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaBundledWorkflowRequirementsTests
{
    private static readonly DateTime Checked = new(2026, 12, 10, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("z-image-turbo-nvfp4", "prompt", "image", "Text prompt", true)]
    [InlineData("sdxl-base-1.0", "prompt", "image", "No separate companion files", false)]
    [InlineData("flux2-klein-4b", "image_and_prompt", "image", "Source image", true)]
    [InlineData("wan2.2-ti2v-5b-fp16", "prompt_optional_start_image", "video", "optional start image", true)]
    [InlineData("ltx-video-2b-v095", "prompt_optional_start_image", "video", "optional start image", true)]
    public void Real_embedded_graph_and_catalogue_wire_match_the_exact_standard_listing(string variantId,
        string input, string output, string text, bool companions)
    {
        var (family, variant) = Fixture(variantId);
        MediaCatalogueEntryDto card = View(family, variant);
        Assert.NotNull(card.WorkflowRequirements);
        Assert.Equal(variant.Id, card.WorkflowRequirements.VariantId);
        Assert.Equal(variant.Repository, card.WorkflowRequirements.Repository);
        Assert.Equal(variant.Path, card.WorkflowRequirements.PublisherPath);
        Assert.Equal(variant.Revision, card.WorkflowRequirements.Revision);
        Assert.Equal(variant.Sha256, card.WorkflowRequirements.Sha256);
        Assert.Equal(variant.SizeBytes, card.WorkflowRequirements.SizeBytes);
        Assert.Equal(input, card.WorkflowRequirements.Input);
        Assert.Equal(output, card.WorkflowRequirements.Output);
        Assert.Equal(companions, card.WorkflowRequirements.Companions.Count > 0);
        var registry = MediaCompanionRegistry.Shipped.FindFamily(family.RegistryFamily!)!;
        Assert.Equal(registry.Companions.Select(c => c.FileName),
            card.WorkflowRequirements.Companions.Select(c => c.FileName));
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var reopened = JsonSerializer.Deserialize<MediaCatalogueEntryDto>(JsonSerializer.Serialize(card, json), json)!;
        string? review = MediaBundledWorkflowReview.Describe(reopened, false, Checked);
        Assert.Contains(text, review);
        Assert.Contains("readiness were not checked", review);
        Assert.Contains("nothing was downloaded", review);
        if (companions) Assert.Contains(registry.Companions[0].FileName, review);
        Assert.Contains("non è una verifica dei file locali", MediaBundledWorkflowReview.Describe(reopened, true, Checked));
    }

    [Theory]
    [InlineData("expired")]
    [InlineData("offline")]
    [InlineData("uncensored")]
    [InlineData("missing-digest")]
    [InlineData("wrong-file")]
    [InlineData("unsupported-task")]
    [InlineData("additional-model-files")]
    [InlineData("custom-license")]
    [InlineData("wan-14b-incomplete-single")]
    public void A_historical_ambiguous_or_unsupported_listing_gains_no_bundled_review(string mutation)
    {
        var (family, variant) = Fixture(mutation == "wan-14b-incomplete-single"
            ? "wan2.2-t2v-14b-fp8" : "wan2.2-ti2v-5b-fp16");
        switch (mutation)
        {
            case "uncensored": variant = variant with { Lane = "uncensored" }; break;
            case "missing-digest": variant = variant with { Sha256 = null }; break;
            case "wrong-file": variant = variant with { FileName = "another.safetensors" }; break;
            case "unsupported-task": family = family with { Capability = "image.edit" }; break;
            case "additional-model-files": variant = variant with { AdditionalFiles = ["another.safetensors"] }; break;
            case "custom-license": variant = variant with { License = "custom-fixture" }; break;
        }
        var card = View(family, variant, current: mutation != "expired", available: mutation != "offline");
        Assert.Null(card.WorkflowRequirements);
        Assert.Null(MediaBundledWorkflowReview.Describe(card, false, Checked));
    }

    [Theory]
    [InlineData("missing-output")]
    [InlineData("unreachable-image")]
    [InlineData("incorrect-main-loader")]
    [InlineData("missing-companion-node")]
    [InlineData("missing-prompt")]
    [InlineData("cyclic-link")]
    [InlineData("extra-image")]
    public void Wrong_shipped_edit_graph_fails_without_falling_back_to_another_template(string scenario)
    {
        var registry = MediaCompanionRegistry.Shipped.FindFamily("flux2-klein")!;
        string? name = registry.TemplateFor("edit");
        var graph = JsonNode.Parse(ConfigAssets.ReadEmbedded(name!)!)!.AsObject();
        var nodes = graph["prompt"]!.AsObject();
        string output = nodes.Single(item => (string?)item.Value!["class_type"] == "SaveImage").Key;
        string image = nodes.Single(item => (string?)item.Value!["class_type"] == "LoadImage").Key;
        switch (scenario)
        {
            case "missing-output": nodes.Remove(output); break;
            case "unreachable-image": nodes[output]!["inputs"]!["images"] = new JsonArray("999", 0); break;
            case "incorrect-main-loader": nodes[registry.MainLoader!.Node]!["class_type"] = "VAELoader"; break;
            case "missing-companion-node":
                string vae = nodes.Single(item => (string?)item.Value!["class_type"] == "VAELoader").Key;
                nodes.Remove(vae);
                break;
            case "missing-prompt": nodes["7"]!["inputs"]!.AsObject().Remove("text"); break;
            case "cyclic-link": nodes[registry.MainLoader!.Node]!["inputs"]!["cycle"] = new JsonArray(output, 0); break;
            case "extra-image": nodes["999"] = nodes[image]!.DeepClone(); break;
        }
        int reads = 0;
        Assert.Null(MediaBundledWorkflowRequirements.Inspect(registry,"edit", requested =>
        {
            reads++;
            Assert.Equal(name, requested);
            return graph.ToJsonString();
        }));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData("replaced-card")]
    [InlineData("changed-revision")]
    [InlineData("changed-digest")]
    [InlineData("changed-task")]
    [InlineData("changed-size")]
    [InlineData("foreign-url")]
    [InlineData("malformed-companion")]
    [InlineData("duplicate-companion")]
    [InlineData("changed-license")]
    [InlineData("stale-observation")]
    [InlineData("future-observation")]
    [InlineData("extra-submitted-input")]
    public void A_rebound_or_contradictory_wire_payload_cannot_offer_a_review(string mutation)
    {
        var (family, variant) = Fixture("flux2-klein-4b");
        var card = View(family,variant);
        var review = card.WorkflowRequirements!;
        Assert.NotNull(review);
        switch (mutation)
        {
            case "replaced-card": card.VariantId = "other-variant"; break;
            case "changed-revision": card.Revision = new('e',40); break;
            case "changed-digest": card.Sha256 = new('e',64); break;
            case "changed-task": card.CapabilityId = "image.generate"; break;
            case "changed-size": card.SizeBytes++; break;
            case "changed-license": card.License = "custom"; break;
            case "stale-observation": card.WorkflowRequirements = review with { PublisherObservedUtc = Checked.AddHours(-25) }; break;
            case "future-observation": card.WorkflowRequirements = review with { PublisherObservedUtc = Checked.AddTicks(1) }; break;
            case "foreign-url": card.DownloadUrl = "https://fixture.invalid/model"; break;
            case "extra-submitted-input": card.WorkflowRequirements = review with { Input = "prompt" }; break;
            case "malformed-companion": card.WorkflowRequirements = review with { Companions = [new("vae", "../copied", 1)] }; break;
            case "duplicate-companion": card.WorkflowRequirements = review with
                { Companions = [review.Companions[0], review.Companions[0] with { FileName = review.Companions[0].FileName.ToUpperInvariant() }] }; break;
        }
        Assert.Null(MediaBundledWorkflowReview.Describe(card,false,Checked));
    }

    [Theory]
    [InlineData(-1, false, false)]
    [InlineData(0, false, true)]
    [InlineData(TimeSpan.TicksPerDay, false, true)]
    [InlineData(TimeSpan.TicksPerDay + 1, false, false)]
    [InlineData(0, true, false)]
    public void The_card_and_core_share_the_exact_UTC_inclusive_freshness_boundary(long elapsedTicks,
        bool unspecified, bool expected)
    {
        var (family, variant) = Fixture("flux2-klein-4b");
        var card = View(family, variant);
        Assert.NotNull(card.WorkflowRequirements);
        DateTime now = Checked.AddTicks(elapsedTicks);
        if (unspecified) now = DateTime.SpecifyKind(now, DateTimeKind.Unspecified);
        Assert.Equal(expected, MediaDiscoveryLive.IsCurrentDiscovery(Checked, null, now));
        Assert.False(MediaDiscoveryLive.IsCurrentDiscovery(Checked, "fixture-error", now));
        Assert.Equal(expected, MediaBundledWorkflowReview.Describe(card, false, now) is not null);
    }

    [Fact]
    public void Card_wiring_is_read_only_and_bound_to_the_exact_visible_listing()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln"))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "ModelHubView.MediaWorkflowReview.cs"));
        Assert.Contains("!ownsListing() || epoch != _mediaSelectionEpoch", view);
        Assert.Contains("!ReferenceEquals(pin, card.Entry.WorkflowRequirements)", view);
        Assert.Contains("MediaBundledWorkflowReview.Describe(card.Entry, italian) != exact", view);
        Assert.Contains("panel.Unloaded +=", view);
        Assert.DoesNotContain("PrimaryButtonText", view);
        Assert.DoesNotContain("DownloadAsync", view);
        Assert.DoesNotContain("StartGuidedAsync", view);
    }

    [Theory]
    [InlineData("z-image-turbo-nvfp4", "diffusion_models", 2)]
    [InlineData("flux2-klein-4b", "diffusion_models", 2)]
    [InlineData("wan2.2-ti2v-5b-fp16", "diffusion_models", 2)]
    [InlineData("ltx-video-2b-v095", "checkpoints", 1)]
    [InlineData("sdxl-base-1.0", "checkpoints", 0)]
    public void Preparation_lists_actual_bundled_relative_files_and_exact_pinned_bytes(string variantId, string folder, int count)
    {
        var (family, variant) = Fixture(variantId);
        var registry = MediaCompanionRegistry.Shipped.FindFamily(family.RegistryFamily!)!;
        var view = View(family, variant);
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var card = JsonSerializer.Deserialize<MediaCatalogueEntryDto>(JsonSerializer.Serialize(view, wire), wire)!;
        var review = card.WorkflowRequirements!;
        Assert.Equal(folder, review.CheckpointFolder);
        Assert.Equal(count, review.Companions.Count);
        string body = MediaBundledWorkflowReview.Describe(card, false, Checked)!;
        Assert.Contains(folder + "/" + variant.FileName, body);
        Assert.Contains(variant.Repository + "/" + variant.Path, body);
        Assert.Contains(variant.Sha256!, body);
        Assert.Contains("not checked online", body);
        Assert.Contains("not a free-space estimate", body);
        long total = variant.SizeBytes!.Value;
        for (int i = 0; i < count; i++)
        {
            RegistryCompanion component = registry.Companions[i];
            var row = review.Companions[i];
            var recorded = row.RecordedSource!;
            Assert.Equal(component.Folder, row.ModelFolder);
            Assert.Equal(component.Source.Repository, recorded.Repository);
            Assert.Equal(component.Source.Path, recorded.PublisherPath);
            Assert.Equal(component.Source.Revision, recorded.Revision);
            Assert.Equal(component.Source.Sha256, recorded.Sha256);
            Assert.Equal(component.License, recorded.License);
            Assert.Equal(component.Source.SizeBytes, row.ListedBytes);
            Assert.Contains(component.Folder + "/" + component.FileName, body);
            Assert.Contains(recorded.Repository + "/" + recorded.PublisherPath, body);
            Assert.Contains(recorded.Sha256, body);
            total += row.ListedBytes!.Value;
        }
        Assert.Contains(total.ToString("N0", System.Globalization.CultureInfo.GetCultureInfo("en-US")) + " bytes", body);
        Assert.DoesNotContain("https://", body);
    }

    [Theory]
    [InlineData("unknown-license")]
    [InlineData("restricted-license")]
    [InlineData("mutable-revision")]
    [InlineData("mismatched-leaf")]
    [InlineData("missing-hash")]
    [InlineData("unknown-bytes")]
    [InlineData("pickle-file")]
    public void Unapproved_source_is_never_presented_as_pinned_or_included_in_a_total(string mutation)
    {
        var (family, variant) = Fixture("flux2-klein-4b");
        var registry = MediaCompanionRegistry.Shipped.FindFamily(family.RegistryFamily!)!;
        RegistryCompanion component = registry.Companions[0];
        component = mutation switch
        {
            "unknown-license" => component with { License = null },
            "restricted-license" => component with { License = "qwen-research" },
            "mutable-revision" => component with { Source = component.Source with { Revision = "main" } },
            "mismatched-leaf" => component with { Source = component.Source with { Path = "published/other.safetensors" } },
            "missing-hash" => component with { Source = component.Source with { Sha256 = null } },
            "unknown-bytes" => component with { Source = component.Source with { SizeBytes = null } },
            "pickle-file" => component with { FileName = "fixture.pt", Source = component.Source with { Path = "fixture.pt" } },
            _ => throw new InvalidOperationException()
        };
        var row = MediaBundledWorkflowRequirements.PreparationRow(component);
        Assert.Null(row.RecordedSource);
        var card = View(family, variant);
        card.WorkflowRequirements = card.WorkflowRequirements! with
        { Companions = [row, card.WorkflowRequirements!.Companions[1]] };
        string body = MediaBundledWorkflowReview.Describe(card, false, Checked)!;
        Assert.Contains("No complete approved source pin is recorded", body);
        Assert.Contains("Total listed bytes unavailable", body);
        Assert.DoesNotContain("not a free-space estimate", body);
    }

    [Theory]
    [InlineData("absolute-folder")]
    [InlineData("role-folder-mismatch")]
    [InlineData("missing-companion-folder")]
    [InlineData("partial-legacy")]
    [InlineData("bad-path")]
    [InlineData("bad-source-license")]
    [InlineData("missing-source-bytes")]
    [InlineData("repo-user-info")]
    public void A_contradictory_preparation_payload_does_not_open_the_review(string mutation)
    {
        var (family, variant) = Fixture("flux2-klein-4b");
        var card = View(family, variant);
        var review = card.WorkflowRequirements!;
        var row = review.Companions[0];
        var source = row.RecordedSource!;
        card.WorkflowRequirements = mutation switch
        {
            "absolute-folder" => review with { CheckpointFolder = "/tmp" },
            "role-folder-mismatch" => Change(row with { ModelFolder = "vae" }),
            "missing-companion-folder" => Change(row with { ModelFolder = null }),
            "partial-legacy" => review with { CheckpointFolder = null },
            "bad-path" => Change(row with { RecordedSource = source with { PublisherPath = "outside/../" + row.FileName } }),
            "bad-source-license" => Change(row with { RecordedSource = source with { License = "research-only" } }),
            "missing-source-bytes" => Change(row with { ListedBytes = null }),
            "repo-user-info" => Change(row with { RecordedSource = source with { Repository = "owner@host/repo" } }),
            _ => throw new InvalidOperationException()
        };
        Assert.Null(MediaBundledWorkflowReview.Describe(card, false, Checked));

        MediaWorkflowRequirements Change(MediaWorkflowCompanionRequirement substitute) =>
            review with { Companions = [substitute, review.Companions[1]] };
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_shipped_graph_must_confirm_the_actual_checkpoint_and_companion_destination(bool changeCheckpoint)
    {
        var family = MediaCompanionRegistry.Shipped.FindFamily("flux2-klein")!;
        var incompatible = changeCheckpoint
            ? family with { MainLoader = family.MainLoader! with { Folder = "checkpoints" } }
            : family with { Companions = [family.Companions[0] with { Folder = "clip" }, family.Companions[1]] };
        Assert.Null(MediaBundledWorkflowRequirements.Inspect(incompatible, "edit", ConfigAssets.ReadEmbedded));
    }

    [Fact]
    public void Legacy_catalogue_payload_keeps_original_graph_review_without_fabricated_preparation()
    {
        var (family, variant) = Fixture("flux2-klein-4b");
        var card = View(family, variant);
        var review = card.WorkflowRequirements!;
        card.WorkflowRequirements = review with { CheckpointFolder = null, Companions = review.Companions
            .Select(row => new MediaWorkflowCompanionRequirement(row.Role, row.FileName, row.ListedBytes)).ToArray() };
        string body = MediaBundledWorkflowReview.Describe(card, false, Checked)!;
        Assert.Contains("Source image", body);
        Assert.DoesNotContain("Preparation checklist", body);
        Assert.DoesNotContain("Total listed", body);
    }

    [Theory]
    [InlineData("wan2.2-ti2v-5b-fp16")]
    [InlineData("ltx-video-2b-v095")]
    public void Start_image_guide_uses_real_supported_video_graph_and_scoped_capacity(string variantId)
    {
        MediaCatalogueResponse catalogue = Guide(variantId);
        MediaCatalogueEntryDto card = Assert.Single(Assert.Single(catalogue.Capabilities).Entries);
        Assert.True(card.BundledVideoGraphAcceptsStartImage);
        Assert.Equal("prompt_optional_start_image", card.WorkflowRequirements?.Input);
        Assert.Equal("fits", card.ManagedComfyCapacityFit);
        Assert.Same(card, Assert.Single(MediaHubPresenter.StartImageGuideOffers(catalogue, Checked)));
        Assert.Same(card, Assert.Single(MediaHubPresenter.StartImageGuideOffers(catalogue, Checked.AddHours(24))));
        Assert.Empty(MediaHubPresenter.StartImageGuideOffers(catalogue, Checked.AddHours(24).AddTicks(1)));
    }

    [Theory]
    [InlineData("partial")]
    [InlineData("failed_cached")]
    [InlineData("offline_cached")]
    [InlineData("future-batch")]
    [InlineData("previous-batch")]
    [InlineData("absent-scope")]
    [InlineData("unknown-scope")]
    [InlineData("scope-contradiction")]
    [InlineData("missing-pin")]
    [InlineData("wrong-host")]
    [InlineData("text-only")]
    [InlineData("wrong-graph")]
    [InlineData("unsafe-path")]
    [InlineData("duplicate-id")]
    [InlineData("duplicate-url")]
    [InlineData("duplicate-capability")]
    [InlineData("uncensored")]
    [InlineData("unsupported-14b")]
    public void Start_image_guide_does_not_substitute_other_lanes_tasks_or_evidence(string scenario)
    {
        var catalogue = Guide(scenario == "unsupported-14b" ? "wan2.2-t2v-14b-fp8" : "wan2.2-ti2v-5b-fp16");
        var group = Assert.Single(catalogue.Capabilities);
        var card = Assert.Single(group.Entries);
        var graph = card.WorkflowRequirements;
        var json = JsonSerializerOptions.Web;
        switch (scenario)
        {
            case "partial": case "failed_cached": case "offline_cached": catalogue.DiscoveryStatus = scenario; break;
            case "future-batch": catalogue.DiscoveryLastSuccessUtc = Checked.AddTicks(1); break;
            case "previous-batch": card.WorkflowRequirements = graph! with { PublisherObservedUtc = Checked.AddMinutes(-1) }; break;
            case "absent-scope": card.ManagedComfyCapacityFit = null; break;
            case "unknown-scope": card.ManagedComfyCapacityFit = "unknown"; break;
            case "scope-contradiction": card.ManagedComfyCapacityFit = "offload"; break;
            case "missing-pin": card.Sha256 = ""; break;
            case "wrong-host": card.DownloadUrl = card.DownloadUrl.Replace("huggingface.co", "publisher.invalid"); break;
            case "text-only": card.BundledVideoGraphAcceptsStartImage = false; break;
            case "wrong-graph": card.WorkflowRequirements = graph! with { Input = "prompt" }; break;
            case "unsafe-path": card.WorkflowRequirements = graph! with { PublisherPath = "../" + card.FileName }; break;
            case "duplicate-id":
                var duplicate = JsonSerializer.Deserialize<MediaCatalogueEntryDto>(JsonSerializer.Serialize(card, json), json)!;
                duplicate.DownloadUrl = "";
                group.Entries.Add(duplicate);
                break;
            case "duplicate-url":
                var alias = JsonSerializer.Deserialize<MediaCatalogueEntryDto>(JsonSerializer.Serialize(card, json), json)!;
                alias.VariantId += "-alias";
                group.Entries.Add(alias);
                break;
            case "duplicate-capability": catalogue.Capabilities.Add(group); break;
            case "uncensored": card.Lane = "uncensored"; break;
        }
        Assert.Empty(MediaHubPresenter.StartImageGuideOffers(catalogue, Checked));
    }

    private static MediaCatalogueResponse Guide(string id)
    {
        var (family, variant) = Fixture(id);
        var capability = MediaCatalogue.Shipped.Capabilities.Single(row => row.Id == family.Capability);
        var planned = new MediaCatalogue(MediaCatalogue.Shipped.Version, [capability], [family with { Variants = [variant] }]);
        var hardware = new MediaHardware(32L << 30, 32L << 30);
        var catalogue = MediaCatalogueView.Build(planned, hardware, "fixture", "standard",
            new HashSet<string>(), _ => null, discoveredUsable: true, batchObservedUtc: Checked, managedComfyCapacity: hardware);
        catalogue.DiscoveryStatus = "ok";
        catalogue.DiscoveryLastSuccessUtc = Checked;
        return catalogue;
    }

    private static (MediaCatalogueFamily Family, MediaCatalogueVariant Variant) Fixture(string variantId)
    {
        var family = MediaCatalogue.Shipped.Families.Single(f => f.Variants.Any(v => v.Id == variantId));
        var original = family.Variants.Single(v => v.Id == variantId);
        var variant = original with
        {
            Repository = "fixture/approved",
            Path = "published/" + original.FileName,
            Revision = new string('b', 40), Sha256 = new string('c', 64), License = "MIT",
            SizeBytes = 2L * 1024 * 1024 * 1024,
            AdditionalFiles = [], Bundled = false, ListingVerified = true, SizeBasis = "exact_listing",
            Discovery = new MediaDiscoveryMeta(1, 0, Checked, "fixture", Checked)
        };
        return (family, variant);
    }

    private static MediaCatalogueEntryDto View(MediaCatalogueFamily family, MediaCatalogueVariant variant,
        bool current = true, bool available = true)
    {
        var capability = MediaCatalogue.Shipped.Capabilities.Single(row => row.Id == family.Capability);
        var catalogue = new MediaCatalogue(MediaCatalogue.Shipped.Version, [capability], [family with { Variants = [variant] }]);
        var hardware = new MediaHardware(32L * 1024 * 1024 * 1024, 32L * 1024 * 1024 * 1024);
        var response = MediaCatalogueView.Build(catalogue, hardware, "fixture", variant.Lane,
            new HashSet<string>(), _ => null, discoveredUsable: available, batchObservedUtc: current ? Checked : Checked.AddHours(1));
        return Assert.Single(Assert.Single(response.Capabilities).Entries);
    }
}
