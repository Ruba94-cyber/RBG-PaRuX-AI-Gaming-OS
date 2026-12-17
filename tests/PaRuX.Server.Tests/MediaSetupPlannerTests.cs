using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>The first-run media plan: what a clean PC still needs before Create can generate an image. Hermetic.</summary>
public sealed class MediaSetupPlannerTests
{
    private const long Gib = 1024L * 1024 * 1024;
    private static MediaHardware Hw(double vramGb, double ramGb) =>
        MediaHardware.From(GpuInventoryService.BuildStatus(new[]
        {
            new GpuAdapterStatus { VendorId = GpuInventoryService.NvidiaVendorId, DedicatedVideoMemoryBytes = (long)(vramGb * Gib) }
        }, "dxgi"), (long)(ramGb * Gib));
    private static readonly Func<string, double?> NoSpeed = _ => null;

    private static MediaSetupPlan Plan(MediaSetupFacts facts, MediaHardware hw) =>
        MediaSetupPlanner.Plan(MediaCatalogue.Shipped, hw, facts, NoSpeed);

    private static MediaSetupFacts Facts(bool comfy = false, bool assistant = false, params string[] checkpoints) =>
        new(comfy, assistant, new HashSet<string>(checkpoints, StringComparer.OrdinalIgnoreCase), checkpoints.Length > 0 ? 0 : null)
        { CompanionCheckpointName = checkpoints.FirstOrDefault() };

    private static MediaSetupFacts WithMissingCompanions(long bytes) =>
        new(true, true, new HashSet<string>(new[] { "z_image_turbo_bf16.safetensors" }, StringComparer.OrdinalIgnoreCase), bytes)
        { CompanionCheckpointName = "z_image_turbo_bf16.safetensors" };

    [Fact]
    public void Clean_pc_needs_comfyui_the_assistant_model_and_a_checkpoint_that_has_a_real_download_source()
    {
        MediaSetupPlan plan = Plan(Facts(), Hw(16, 64));

        Assert.False(plan.Ready);
        Assert.Equal(new[] { "comfyui", "assistant-model", "image-checkpoint", "image-companions" }, plan.Steps.Select(s => s.Id));
        Assert.All(plan.Steps, s => Assert.Equal(MediaSetupStepState.Pending, s.State));
        MediaSetupStep checkpoint = plan.Steps.Single(s => s.Id == "image-checkpoint");
        // The catalogue's "PaRuX default" nvfp4 file is bundled with no repository: it cannot be fetched on a clean PC.
        Assert.NotEqual("z_image_turbo_nvfp4.safetensors", checkpoint.FileName);
        Assert.False(string.IsNullOrEmpty(checkpoint.DownloadUrl));
        Assert.StartsWith("https://huggingface.co/", checkpoint.DownloadUrl);
        // The bytes are pinned to a commit, not the moving "main" branch, so they match the recorded size.
        Assert.Matches("^[0-9a-f]{40}$", checkpoint.Revision ?? string.Empty);
        Assert.Contains("/resolve/" + checkpoint.Revision + "/", checkpoint.DownloadUrl);
        Assert.True(checkpoint.SizeBytes > 0);
        // Every download step states its licence before anything is downloaded.
        Assert.All(plan.Steps, s => Assert.False(string.IsNullOrWhiteSpace(s.License), s.Id));
        Assert.Equal("GPL-3.0", plan.Steps.Single(s => s.Id == "comfyui").License);
    }

    [Fact]
    public void Unusable_assistant_is_blocked_with_no_download_or_replacement_authority()
    {
        var plan = Plan(Facts(comfy: true) with { AssistantModelBlocked = true }, Hw(16, 32));
        var step = Assert.Single(plan.Steps.Where(s => s.Id == MediaSetupPlanner.AssistantStepId));
        Assert.Equal(MediaSetupStepState.Blocked, step.State);
        Assert.Equal(0, step.SizeBytes);
        Assert.Null(step.RepoId);
        Assert.Null(step.DownloadUrl);
        Assert.Contains("did not replace it", step.Detail);
        Assert.False(plan.Ready);
    }

    private static readonly DateTime DiscoveryObserved = new(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);

    private static MediaCatalogue DiscoveredCatalogue(string? sha, string lane = "standard", string license = "Apache-2.0",
        string revision = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", long size = 3 * Gib, DateTime? seen = null,
        bool addHistoricalCompetitor = false)
    {
        const string repo = "publisher/current-image";
        const string path = "weights/current-image.safetensors";
        return MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, new MediaDiscoveryCatalog
        {
            Candidates = new List<MediaDiscoveredCandidate>
            {
                new()
                {
                    Key = MediaDiscoveredCandidate.MakeKey(repo, revision, path), RepoId = repo, Revision = revision,
                    Path = path, FileName = "current-image.safetensors", Sha256 = sha, SizeBytes = size,
                    Lane = lane, License = license, RegistryFamilyId = "z-image", Capability = "image.generate",
                    ParametersBillion = 3, Precision = "fp16", Downloads = 100,
                    LastSeenUtc = seen ?? DiscoveryObserved
                }
            }.Concat(addHistoricalCompetitor ? new[]
            {
                new MediaDiscoveredCandidate
                {
                    Key = MediaDiscoveredCandidate.MakeKey("publisher/older-image", revision, "older.safetensors"),
                    RepoId = "publisher/older-image", Revision = revision, Path = "older.safetensors", FileName = "older.safetensors",
                    Sha256 = sha, SizeBytes = size, Lane = lane, License = license, RegistryFamilyId = "z-image",
                    Capability = "image.generate", ParametersBillion = 3, Precision = "fp16", Downloads = 10000,
                    LastSeenUtc = DiscoveryObserved.AddDays(-1)
                }
            } : Array.Empty<MediaDiscoveredCandidate>()).ToList()
        }, MediaCompanionRegistry.Shipped);
    }

    [Theory]
    [InlineData("uncensored", 3)]
    [InlineData("standard", 128)]
    public void Guided_checkpoint_does_not_mark_an_installed_wrong_lane_or_oversized_file_ready(string lane, int gib)
    {
        const string installedFile = "current-image.safetensors";
        var catalogue = DiscoveredCatalogue(new string('a', 64), lane, size: gib * Gib);
        var plan = MediaSetupPlanner.Plan(catalogue, Hw(16, 32), Facts(true, true, installedFile), NoSpeed,
            allowDiscovered: true, discoveryLastSuccessUtc: DiscoveryObserved);
        var step = plan.Steps.Single(s => s.Id == "image-checkpoint");

        Assert.False(plan.Ready);
        Assert.NotEqual(MediaSetupStepState.Done, step.State);
        Assert.NotEqual(installedFile, step.FileName);
    }

    [Fact]
    public void Guided_checkpoint_keeps_an_installed_standard_model_that_fits_without_a_download()
    {
        const string installedFile = "current-image.safetensors";
        var catalogue = DiscoveredCatalogue(new string('a', 64));
        var plan = MediaSetupPlanner.Plan(catalogue, Hw(16, 32), Facts(true, true, installedFile), NoSpeed);
        var step = plan.Steps.Single(s => s.Id == "image-checkpoint");

        Assert.Equal(MediaSetupStepState.Done, step.State);
        Assert.Equal(installedFile, step.FileName);
        Assert.Null(step.DownloadUrl);
    }

    [Theory]
    [InlineData("z-image", "current-image.safetensors", "Apache-2.0", 3, 16, true, true)]
    [InlineData(null, "current-image.safetensors", "Apache-2.0", 3, 16, true, false)]
    [InlineData("qwen-image", "current-image.safetensors", "Apache-2.0", 3, 16, true, false)]
    [InlineData("z-image", "CURRENT-IMAGE.safetensors", "Apache-2.0", 3, 16, true, false)]
    [InlineData("z-image", "current-image.safetensors", "other (not reviewed)", 3, 16, true, false)]
    [InlineData("z-image", "current-image.safetensors", "Apache-2.0", 3, 16, false, false)]
    [InlineData("z-image", "current-image.safetensors", "Apache-2.0", 8, 4, true, false)]
    [InlineData("z-image", "current-image.safetensors", "Apache-2.0", 3, 0, true, false)]
    public void Discovery_first_reuses_only_an_admitted_local_checkpoint_even_without_a_current_feed(string? family,
        string activeName, string license, int sizeGib, int vramGib, bool pinned, bool ready)
    {
        const string file = "current-image.safetensors";
        var catalogue = DiscoveredCatalogue(pinned ? new string('a', 64) : null, license: license, size: sizeGib * Gib);
        var facts = Facts(true, true, file) with
        {
            CompanionCheckpointName = activeName, SupportedCompanionCheckpointFamily = family,
            CompanionInventoryStamp = "fixture-inventory",
        };
        MediaHardware hw = vramGib == 0 ? new MediaHardware(null, 64 * Gib) : Hw(vramGib, 64);
        var plan = MediaSetupPlanner.Plan(catalogue, hw, facts, NoSpeed, requireCurrentDiscovery: true);
        MediaSetupStep step = Assert.Single(plan.Steps, item => item.Id == "image-checkpoint");
        Assert.Equal(ready, plan.Ready);
        Assert.Equal(ready ? MediaSetupStepState.Done : MediaSetupStepState.Blocked, step.State);
        Assert.Equal(ready ? file : null, step.FileName);
        Assert.Equal(ready ? "fixture-inventory" : null, plan.CompanionInventoryStamp);
        if (ready)
        {
            var pin = Assert.IsType<GuidedMediaDiscoveryPin>(step.DiscoveryPin);
            Assert.Equal(file, pin.FileName);
            Assert.Equal("z-image", pin.RegistryFamily);
            Assert.Equal(3 * Gib, pin.SizeBytes);
            Assert.Equal(new string('a', 64), pin.Sha256);
            Assert.False(GuidedMediaDiscoveryPin.AllowsReceipt(pin, null));
            Assert.True(GuidedMediaDiscoveryPin.AllowsReceipt(pin, pin with { }));
            Assert.False(GuidedMediaDiscoveryPin.AllowsReceipt(pin, pin with { Sha256 = new string('b', 64) }));
            Assert.False(GuidedMediaDiscoveryPin.AllowsReceipt(pin, pin with { Revision = new string('b', 40) }));
            Assert.True(GuidedMediaDiscoveryPin.AllowsReceipt(null, pin)); // Manual/legacy status remains usable.
        }
        else
        {
            Assert.Null(step.DiscoveryPin);
            Assert.Contains("could not be verified for Simple setup", step.Detail);
        }
        Assert.Null(step.DownloadUrl);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(plan, "image"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(12, false)]
    [InlineData(14.5, true)]
    [InlineData(16, true)]
    public void Guided_discovery_applies_the_same_hardware_fit_rule_to_an_installed_curated_checkpoint(
        double vramGiB, bool ready)
    {
        const string installed = "z_image_turbo_bf16.safetensors";
        MediaHardware hw = vramGiB == 0 ? new MediaHardware(null, 64 * Gib) : Hw(vramGiB, 64);
        MediaSetupFacts facts = Facts(true, true, installed) with { CompanionInventoryStamp = "fixture-inventory" };
        MediaSetupPlan guided = MediaSetupPlanner.Plan(MediaCatalogue.Shipped, hw, facts, NoSpeed,
            requireCurrentDiscovery: true);
        MediaSetupStep step = Assert.Single(guided.Steps, item => item.Id == MediaSetupPlanner.CheckpointStepId);
        Assert.Equal(ready, guided.Ready);
        Assert.Equal(ready ? MediaSetupStepState.Done : MediaSetupStepState.Blocked, step.State);
        Assert.Equal(ready ? "fixture-inventory" : null, guided.CompanionInventoryStamp);
        if (!ready) Assert.Contains("unconfirmed fit or needs more than light offload", step.Detail);
        Assert.True(Plan(facts, hw).Ready); // Existing/manual setup behavior is unchanged.
    }

    [Fact]
    public void A_current_smaller_offer_can_replace_the_false_ready_curated_checkpoint_in_the_plan()
    {
        const string installed = "z_image_turbo_bf16.safetensors";
        MediaSetupPlan plan = MediaSetupPlanner.Plan(DiscoveredCatalogue(new string('a', 64)), Hw(12, 64),
            Facts(true, true, installed), NoSpeed, allowDiscovered: true, discoveryLastSuccessUtc: DiscoveryObserved,
            requireCurrentDiscovery: true);
        MediaSetupStep step = Assert.Single(plan.Steps, item => item.Id == MediaSetupPlanner.CheckpointStepId);
        Assert.False(plan.Ready);
        Assert.Equal(MediaSetupStepState.Pending, step.State);
        Assert.Equal("current-image.safetensors", step.FileName);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(plan, "image"));
    }

    [Theory]
    [InlineData("inactive-old", true)]
    [InlineData("inactive-current", true)]
    [InlineData("both-inactive", true)]
    [InlineData("cached-inactive", false)]
    [InlineData("no-hash", false)]
    [InlineData("not-permissive", false)]
    [InlineData("too-large", false)]
    public void Guided_discovery_can_review_a_current_executable_offer_after_inactive_inventory(
        string kind, bool offers)
    {
        const string old = "z_image_turbo_bf16.safetensors";
        const string file = "current-image.safetensors";
        string[] installed = kind == "inactive-old" ? [old] : kind == "inactive-current" ? [file] : [old, file];
        MediaSetupFacts facts = Facts(true, true, installed) with
        {
            CompanionCheckpointName = "other-active.safetensors",
            SupportedCompanionCheckpointFamily = "z-image",
            CompanionInventoryStamp = "other-active-only"
        };
        string? sha = kind == "no-hash" ? null : new string('a', 64);
        MediaCatalogue catalogue = DiscoveredCatalogue(sha, license: kind == "not-permissive" ? "other (review)" : "Apache-2.0",
            size: kind == "too-large" ? 40 * Gib : 3 * Gib);
        MediaSetupPlan plan = MediaSetupPlanner.Plan(catalogue, Hw(16, 32), facts, NoSpeed,
            allowDiscovered: kind != "cached-inactive", discoveryLastSuccessUtc: DiscoveryObserved,
            requireCurrentDiscovery: true);
        MediaSetupStep checkpoint = Assert.Single(plan.Steps, s => s.Id == MediaSetupPlanner.CheckpointStepId);
        Assert.False(plan.Ready);
        Assert.Null(plan.CompanionInventoryStamp);
        Assert.Equal(offers ? MediaSetupStepState.Pending : MediaSetupStepState.Blocked, checkpoint.State);
        Assert.Equal(offers, MediaSetupPlanner.CheckpointOfferToken(plan, "image") is not null);
        if (offers)
        {
            Assert.Equal(file, checkpoint.FileName);
            Assert.Equal(sha, checkpoint.Sha256);
            Assert.True(MediaSetupPlanner.IsCurrentGuidedCheckpointOffer(catalogue, DiscoveryObserved, checkpoint, "image"));
            Assert.Equal(MediaSetupStepState.Pending, Assert.Single(plan.Steps, s => s.Id == "image-companions").State);
        }
    }

    [Fact]
    public void Guided_video_reopens_the_current_inactive_publisher_file_as_pending_exact_review()
    {
        const string repo = "publisher/current-video";
        const string revision = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        const string file = "current-video.safetensors";
        string sha = new('c', 64);
        var catalogue = MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, new MediaDiscoveryCatalog
        {
            Candidates =
            [
                new MediaDiscoveredCandidate
                {
                    Key = MediaDiscoveredCandidate.MakeKey(repo, revision, file),
                    RepoId = repo, Revision = revision, Path = file, FileName = file, Sha256 = sha,
                    SizeBytes = 3 * Gib, Lane = "standard", License = "Apache-2.0", RegistryFamilyId = "ltx-video",
                    Capability = "video.generate", ParametersBillion = 2, Precision = "bf16",
                    LastSeenUtc = DiscoveryObserved
                }
            ]
        }, MediaCompanionRegistry.Shipped);
        var facts = Facts(true, true, file) with
        {
            CompanionCheckpointName = "other-video.safetensors",
            SupportedCompanionCheckpointFamily = "ltx-video"
        };
        var plan = MediaSetupPlanner.Plan(catalogue, Hw(16, 32), facts, NoSpeed, "video",
            allowDiscovered: true, discoveryLastSuccessUtc: DiscoveryObserved, requireCurrentDiscovery: true);
        var step = Assert.Single(plan.Steps, s => s.Id == "video-checkpoint");
        Assert.Equal(MediaSetupStepState.Pending, step.State);
        Assert.Equal(file, step.FileName);
        Assert.Equal("ltx-video", step.RegistryFamilyId);
        Assert.Equal(sha, step.Sha256);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(plan, "video"));
        Assert.True(MediaSetupPlanner.IsCurrentGuidedCheckpointOffer(catalogue, DiscoveryObserved, step, "video"));
        Assert.False(plan.Ready);
    }

    [Fact]
    public void A_matching_active_standard_file_remains_done_and_does_not_request_a_new_offer()
    {
        const string old = "z_image_turbo_bf16.safetensors";
        MediaSetupPlan plan = MediaSetupPlanner.Plan(DiscoveredCatalogue(new string('a', 64)), Hw(16, 32),
            Facts(true, true, old, "current-image.safetensors"), NoSpeed, allowDiscovered: true,
            discoveryLastSuccessUtc: DiscoveryObserved, requireCurrentDiscovery: true);
        MediaSetupStep checkpoint = Assert.Single(plan.Steps, s => s.Id == MediaSetupPlanner.CheckpointStepId);
        Assert.True(plan.Ready);
        Assert.Equal(old, checkpoint.FileName);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(plan, "image"));
    }

    [Theory]
    [InlineData("image")]
    [InlineData("edit")]
    [InlineData("video")]
    public void Guided_discovery_without_an_admitted_listing_never_substitutes_a_curated_transfer(string type)
    {
        var guided = MediaSetupPlanner.Plan(MediaCatalogue.Shipped, Hw(32, 64), Facts(), NoSpeed, type,
            requireCurrentDiscovery: true);
        var checkpoint = guided.Steps.Single(s => s.Id == MediaSetupPlanner.CheckpointStepIdFor(type));
        Assert.Equal(MediaSetupStepState.Blocked, checkpoint.State);
        Assert.Contains("Refresh the catalogue", checkpoint.Detail);
        Assert.Null(checkpoint.DownloadUrl);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(guided, type));
        Assert.False(guided.Ready);

        var legacy = MediaSetupPlanner.Plan(MediaCatalogue.Shipped, Hw(32, 64), Facts(), NoSpeed, type);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(legacy, type));
    }

    [Fact]
    public void Missing_reviewed_checkpoint_refuses_guided_setup_before_any_step_is_enqueued()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-guided-no-offer-");
        try
        {
            int steps = 0;
            var internet = new InternetSettingsService(temp.FullName);
            var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager()), new ModelDownloadService(),
                internet: internet)
            {
                PlanOverride = (type, _) => MediaSetupPlanner.Plan(MediaCatalogue.Shipped, Hw(32, 64), Facts(), NoSpeed, type,
                    requireCurrentDiscovery: true),
                StepOverride = (_, _, _) =>
                {
                    Interlocked.Increment(ref steps);
                    return Task.CompletedTask;
                }
            };
            var status = service.Start("video", discover: true);

            Assert.Equal("blocked", status.State);
            Assert.Contains("No current discovery", status.Message);
            Assert.False(service.IsBusy);
            Assert.Equal(0, Volatile.Read(ref steps));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData("current")]
    [InlineData("cached")]
    [InlineData("unpinned")]
    [InlineData("historical")]
    public void Only_exact_current_discovery_can_issue_a_guided_checkpoint_offer(string state)
    {
        string sha = new('a', 64);
        var catalogue = DiscoveredCatalogue(state == "unpinned" ? null : sha, seen:
            state == "historical" ? DiscoveryObserved.AddDays(-1) : DiscoveryObserved);
        var plan = MediaSetupPlanner.Plan(catalogue, Hw(24, 64), Facts(), NoSpeed,
            allowDiscovered: state != "cached", discoveryLastSuccessUtc: DiscoveryObserved, requireCurrentDiscovery: true);
        var checkpoint = plan.Steps.Single(s => s.Id == "image-checkpoint");

        if (state == "current")
        {
            Assert.True(checkpoint.IsDiscovered);
            Assert.Equal(sha, checkpoint.Sha256);
            Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(plan, "image"));
        }
        else
        {
            Assert.Equal(MediaSetupStepState.Blocked, checkpoint.State);
            Assert.Null(MediaSetupPlanner.CheckpointOfferToken(plan, "image"));
            Assert.Null(checkpoint.DownloadUrl);
            Assert.Equal(state is "cached" or "historical" ? "current-image.safetensors" : null, plan.HistoricalCheckpointName);
        }
    }

    [Theory]
    [InlineData("same", true)]
    [InlineData("refreshed", true)]
    [InlineData("missing", false)]
    [InlineData("digest", false)]
    [InlineData("size", false)]
    [InlineData("revision", false)]
    [InlineData("licence", false)]
    [InlineData("lane", false)]
    [InlineData("historical", false)]
    [InlineData("path", false)]
    [InlineData("family", false)]
    [InlineData("type", false)]
    public void Guided_runner_only_keeps_the_exact_current_reviewed_offer(string change, bool allowed)
    {
        string sha = new('a', 64);
        var original = DiscoveredCatalogue(sha);
        var plan = MediaSetupPlanner.Plan(original, Hw(24, 64), Facts(), NoSpeed,
            allowDiscovered: true, discoveryLastSuccessUtc: DiscoveryObserved, requireCurrentDiscovery: true);
        var selection = plan.Steps.Single(step => step.IsDiscovered);
        DateTime batch = DiscoveryObserved.AddMinutes(2);
        MediaCatalogue next = change switch
        {
            "missing" => MediaCatalogue.Shipped,
            "digest" => DiscoveredCatalogue(new string('b', 64), seen: batch),
            "size" => DiscoveredCatalogue(sha, size: 4 * Gib, seen: batch),
            "revision" => DiscoveredCatalogue(sha, revision: new string('b', 40), seen: batch),
            "licence" => DiscoveredCatalogue(sha, license: "MIT", seen: batch),
            "lane" => DiscoveredCatalogue(sha, lane: "uncensored", seen: batch),
            "same" or "historical" => original,
            _ => DiscoveredCatalogue(sha, seen: batch)
        };
        if (change == "same") batch = DiscoveryObserved;
        if (change == "path") selection = selection with { DownloadUrl = selection.DownloadUrl!.Replace("weights/", "other/") };
        if (change == "family") selection = selection with { RegistryFamilyId = "sdxl" };
        Assert.Equal(allowed, MediaSetupPlanner.IsCurrentGuidedCheckpointOffer(next, batch,
            selection, change == "type" ? "edit" : "image"));
    }

    [Theory]
    [InlineData("mixed-adequate", true, 16)]
    [InlineData("mixed-insufficient", false, 4)]
    [InlineData("non-nvidia", false, 0)]
    [InlineData("software-nvidia", false, 0)]
    [InlineData("not-complete", false, -1)]
    [InlineData("duplicate-slot", false, -1)]
    [InlineData("two-small-nvidia", false, 4)]
    public void Guided_cuda_bootstrap_does_not_borrow_other_adapter_or_shared_capacity(
        string shape, bool offerExpected, int expectedDedicatedGiB)
    {
        var adapters = new List<GpuAdapterStatus>
        {
            new() { Index = 0, VendorId = 0x1002, DedicatedVideoMemoryBytes = 24 * Gib, SharedSystemMemoryBytes = 64 * Gib }
        };
        if (shape != "non-nvidia")
            adapters.Add(new() { Index = shape == "duplicate-slot" ? 0 : 1, VendorId = GpuInventoryService.NvidiaVendorId,
                DedicatedVideoMemoryBytes = (shape is "mixed-insufficient" or "two-small-nvidia" ? 4 : 16) * Gib,
                IsSoftware = shape == "software-nvidia" });
        if (shape == "two-small-nvidia")
            adapters.Add(new() { Index = 2, VendorId = GpuInventoryService.NvidiaVendorId, DedicatedVideoMemoryBytes = 4 * Gib });
        GpuInventoryStatus raw = GpuInventoryService.BuildStatus(adapters, "dxgi");
        if (shape == "not-complete") raw.Available = false;
        MediaHardware hardware = MediaHardware.From(raw, 64 * Gib);
        Assert.Equal(24 * Gib, hardware.VramBytes);
        Assert.Equal(expectedDedicatedGiB < 0 ? null : expectedDedicatedGiB * Gib, hardware.ForManagedCudaBootstrap().VramBytes);
        string sha = new('a', 64);
        var catalogue = DiscoveredCatalogue(sha, size: 6 * Gib);
        var plan = MediaSetupPlanner.Plan(catalogue, hardware, Facts(), NoSpeed, allowDiscovered: true,
            discoveryLastSuccessUtc: DiscoveryObserved, requireCurrentDiscovery: true);
        var step = plan.Steps.Single(row => row.Id == "image-checkpoint");
        Assert.Equal(offerExpected ? MediaSetupStepState.Pending : MediaSetupStepState.Blocked, step.State);
        Assert.Contains("CUDA engine", step.Detail);
        Assert.Equal(offerExpected ? sha : null, step.Sha256);
        Assert.Equal(offerExpected, MediaSetupPlanner.CheckpointOfferToken(plan, "image") is not null);

        // An already installed engine keeps its existing generic fit planning.
        var established = MediaSetupPlanner.Plan(catalogue, hardware, Facts(comfy: true), NoSpeed,
            allowDiscovered: true, discoveryLastSuccessUtc: DiscoveryObserved, requireCurrentDiscovery: true);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(established, "image"));
        var historical = MediaSetupPlanner.Plan(catalogue, hardware, Facts(), NoSpeed,
            allowDiscovered: false, discoveryLastSuccessUtc: DiscoveryObserved, requireCurrentDiscovery: true);
        Assert.Equal("current-image.safetensors", historical.HistoricalCheckpointName);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(historical, "image"));
    }

    [Theory]
    [InlineData("image")]
    [InlineData("edit")]
    [InlineData("video")]
    public void Guided_media_without_discovery_still_blocks_an_unqualified_cuda_engine_install(string type)
    {
        var inventory = GpuInventoryService.BuildStatus(new[]
        {
            new GpuAdapterStatus { Index = 0, VendorId = 0x1002, DedicatedVideoMemoryBytes = 24 * Gib }
        }, "dxgi");
        MediaHardware hardware = MediaHardware.From(inventory, 64 * Gib);
        var plan = MediaSetupPlanner.Plan(MediaCatalogue.Shipped, hardware, Facts(), NoSpeed, type,
            requireCurrentDiscovery: true);
        Assert.Equal(MediaSetupStepState.Blocked, plan.Steps[0].State);
        Assert.Equal(0, plan.Steps[0].SizeBytes);
        Assert.Contains("NVIDIA dedicated memory", plan.Steps[0].Detail);
        Assert.Equal(MediaSetupStepState.Pending,
            MediaSetupPlanner.Plan(MediaCatalogue.Shipped, hardware, Facts(), NoSpeed, type).Steps[0].State);
    }

    [Fact]
    public void Guided_discovery_keeps_the_existing_local_standard_model_without_a_transfer_offer()
    {
        const string installed = "z_image_turbo_bf16.safetensors";
        var plan = MediaSetupPlanner.Plan(MediaCatalogue.Shipped, Hw(24, 64), Facts(true, true, installed), NoSpeed,
            requireCurrentDiscovery: true);
        Assert.True(plan.Ready);
        Assert.Equal(installed, plan.Steps.Single(s => s.Id == "image-checkpoint").FileName);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(plan, "image"));
    }

    [Fact]
    public void Fresh_verified_discovery_precedes_the_seed_and_pins_the_exact_publisher_file()
    {
        string sha = new('a', 64);
        var catalogue = DiscoveredCatalogue(sha, addHistoricalCompetitor: true);
        DateTime observed = new(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);
        var plan = MediaSetupPlanner.Plan(catalogue, Hw(24, 64), Facts(), NoSpeed,
            allowDiscovered: true, discoveryLastSuccessUtc: observed);
        var step = plan.Steps.Single(s => s.Id == "image-checkpoint");
        Assert.Equal("z-image", step.RegistryFamilyId);
        Assert.True(step.IsDiscovered);
        Assert.Equal("current-image.safetensors", step.FileName);
        Assert.Contains("/resolve/" + step.Revision + "/weights/", step.DownloadUrl);
        Assert.Equal(sha, step.Sha256);
        Assert.Equal(observed, plan.DiscoveryLastSuccessUtc);
        Assert.NotEqual(MediaSetupPlanner.CheckpointOfferToken(plan, "image"),
            MediaSetupPlanner.CheckpointOfferToken(
                MediaSetupPlanner.Plan(DiscoveredCatalogue(new string('b', 64)), Hw(24, 64), Facts(), NoSpeed, allowDiscovered: true, discoveryLastSuccessUtc: observed), "image"));
    }

    [Fact]
    public void Unsupported_or_unverified_discovery_never_replaces_the_seed()
    {
        foreach (var catalogue in new[]
        {
            DiscoveredCatalogue(null),
            DiscoveredCatalogue(new string('a', 64), lane: "uncensored"),
            DiscoveredCatalogue(new string('a', 64), license: "other (not reviewed)"),
            DiscoveredCatalogue(new string('a', 64), revision: "main"),
            DiscoveredCatalogue(new string('a', 64), size: 40 * Gib),
        })
        {
            var step = MediaSetupPlanner.Plan(catalogue, Hw(16, 64), Facts(), NoSpeed, allowDiscovered: true, discoveryLastSuccessUtc: DiscoveryObserved)
                .Steps.Single(s => s.Id == "image-checkpoint");
            Assert.False(step.IsDiscovered);
            Assert.NotEqual("current-image.safetensors", step.FileName);
        }
        var cachedOnly = MediaSetupPlanner.Plan(DiscoveredCatalogue(new string('a', 64)), Hw(24, 64), Facts(), NoSpeed, allowDiscovered: false);
        Assert.False(cachedOnly.Steps.Single(s => s.Id == "image-checkpoint").IsDiscovered);
    }

    [Fact]
    public void Historical_discovery_does_not_replace_the_consent_token_or_the_setup_step()
    {
        var catalogue = DiscoveredCatalogue(new string('a', 64));
        DateTime observed = new(2026, 12, 8, 8, 0, 0, DateTimeKind.Utc);
        var cachedOnly = MediaSetupPlanner.Plan(catalogue, Hw(24, 64), Facts(), NoSpeed,
            allowDiscovered: false, discoveryLastSuccessUtc: observed);
        var seed = Plan(Facts(), Hw(24, 64));
        Assert.Equal("current-image.safetensors", cachedOnly.HistoricalCheckpointName);
        Assert.Equal(observed, cachedOnly.DiscoveryLastSuccessUtc);
        Assert.Equal(MediaSetupPlanner.CheckpointOfferToken(seed, "image"), MediaSetupPlanner.CheckpointOfferToken(cachedOnly, "image"));
        Assert.DoesNotContain(cachedOnly.Steps, step => step.FileName == cachedOnly.HistoricalCheckpointName);
        var witnessless = MediaSetupPlanner.Plan(catalogue, Hw(24, 64), Facts(), NoSpeed, allowDiscovered: true);
        Assert.Null(witnessless.HistoricalCheckpointName);
        Assert.Equal(MediaSetupPlanner.CheckpointOfferToken(seed, "image"), MediaSetupPlanner.CheckpointOfferToken(witnessless, "image"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    public void Online_guided_setup_does_not_inherit_a_full_refresh_offer_from_a_different_observation(int days)
    {
        DateTime seen = DiscoveryObserved.AddDays(days);
        var plan = MediaSetupPlanner.Plan(DiscoveredCatalogue(new string('a', 64), seen: seen),
            Hw(24, 64), Facts(), NoSpeed, allowDiscovered: true, discoveryLastSuccessUtc: DiscoveryObserved);
        Assert.False(plan.Steps.Single(s => s.Id == "image-checkpoint").IsDiscovered);
        Assert.Equal(days < 0 ? "current-image.safetensors" : null, plan.HistoricalCheckpointName);
        Assert.Equal(DiscoveryObserved, plan.DiscoveryLastSuccessUtc);
        Assert.Equal(days < 0 ? seen : (DateTime?)null, plan.HistoricalCheckpointObservedUtc);
        Assert.Equal(MediaSetupPlanner.CheckpointOfferToken(Plan(Facts(), Hw(24, 64)), "image"),
            MediaSetupPlanner.CheckpointOfferToken(plan, "image"));
    }

    [Theory]
    [InlineData(8, 32)]
    [InlineData(15.6, 25.8)]
    [InlineData(24, 64)]
    public void Guided_setup_never_installs_an_uncensored_model_by_default(double vramGb, double ramGb)
    {
        foreach (string type in new[] { "image", "edit", "video" })
        {
            MediaSetupStep checkpoint = MediaSetupPlanner.Plan(MediaCatalogue.Shipped, Hw(vramGb, ramGb), Facts(), NoSpeed, type)
                .Steps.Single(s => s.Id == type + "-checkpoint");
            if (checkpoint.State != MediaSetupStepState.Pending) continue;
            MediaCatalogueVariant variant = MediaCatalogue.Shipped.Families.SelectMany(f => f.Variants)
                .First(v => string.Equals(v.FileName, checkpoint.FileName, StringComparison.OrdinalIgnoreCase));
            Assert.True(variant.Lane == "standard", $"{type} on {vramGb} GB proposed {variant.Id} ({variant.Lane})");
        }
    }

    [Fact]
    public void Installed_pieces_are_reported_done_and_the_plan_is_ready_when_all_three_exist()
    {
        MediaSetupPlan plan = Plan(Facts(true, true, "z_image_turbo_bf16.safetensors"), Hw(16, 64));

        Assert.True(plan.Ready);
        Assert.All(plan.Steps, s => Assert.Equal(MediaSetupStepState.Done, s.State));
    }

    [Fact]
    public void Only_the_missing_pieces_stay_pending()
    {
        MediaSetupPlan plan = Plan(Facts(true, false, "z_image_turbo_int8_convrot.safetensors"), Hw(16, 64));

        Assert.False(plan.Ready);
        Assert.Equal(MediaSetupStepState.Done, plan.Steps.Single(s => s.Id == "comfyui").State);
        Assert.Equal(MediaSetupStepState.Pending, plan.Steps.Single(s => s.Id == "assistant-model").State);
        Assert.Equal(MediaSetupStepState.Done, plan.Steps.Single(s => s.Id == "image-checkpoint").State);
    }

    [Fact]
    public void Installed_checkpoint_with_missing_text_encoder_and_vae_is_not_ready_until_they_are_fetched()
    {
        MediaSetupPlan plan = Plan(WithMissingCompanions(8_380_286_436), Hw(16, 64));

        MediaSetupStep companions = plan.Steps.Single(s => s.Id == "image-companions");
        Assert.Equal(MediaSetupStepState.Pending, companions.State);
        Assert.Equal(8_380_286_436, companions.SizeBytes);
        Assert.False(plan.Ready);
    }

    [Theory]
    [InlineData("other.safetensors", true)]
    [InlineData(null, false)]
    public void Companion_inventory_for_another_or_unknown_checkpoint_cannot_make_setup_ready(string? observed, bool blocked)
    {
        var facts = Facts(true, true, "z_image_turbo_bf16.safetensors") with
        { CompanionCheckpointName = observed, CompanionInventoryStamp = "fixture-inventory" };
        var plan = Plan(facts, Hw(16, 64));
        Assert.False(plan.Ready);
        Assert.Null(plan.CompanionInventoryStamp);
        Assert.Equal(blocked ? MediaSetupStepState.Blocked : MediaSetupStepState.Pending,
            plan.Steps.Single(s => s.Id == "image-companions").State);
    }

    [Fact]
    public void Guided_setup_keeps_the_existing_active_standard_checkpoint_and_its_own_receipt()
    {
        const string active = "z_image_turbo_int8_convrot.safetensors";
        var facts = Facts(true, true, active, "z_image_turbo_bf16.safetensors") with
        { CompanionInventoryStamp = "fixture-inventory" };
        var plan = Plan(facts, Hw(16, 64));
        Assert.True(plan.Ready);
        Assert.Equal("fixture-inventory", plan.CompanionInventoryStamp);
        Assert.Equal(active, plan.Steps.Single(s => s.Id == "image-checkpoint").FileName);
    }

    [Fact]
    public void Companions_before_the_checkpoint_exists_are_pending_with_a_catalogue_size_estimate()
    {
        MediaSetupPlan plan = Plan(Facts(true, true), Hw(16, 64));

        MediaSetupStep companions = plan.Steps.Single(s => s.Id == "image-companions");
        Assert.Equal(MediaSetupStepState.Pending, companions.State);
        Assert.True(companions.SizeBytes > 1 * Gib);
    }

    [Theory]
    [InlineData("video", "video.generate", "wan2.2_ti2v_5B_fp16.safetensors")]
    // On 24 GB the tier-5 Qwen-Image-Edit fp8 spills under 2 GB (a light offload), so it beats the smaller FLUX.2 Klein 4B.
    [InlineData("edit", "image.edit", "qwen_image_edit_fp8_e4m3fn.safetensors")]
    public void Video_and_edit_plans_download_their_own_default_checkpoint_with_type_specific_step_ids(string type, string capability, string file)
    {
        MediaSetupPlan plan = MediaSetupPlanner.Plan(MediaCatalogue.Shipped, Hw(24, 64), Facts(), NoSpeed, type);

        Assert.Equal(new[] { "comfyui", "assistant-model", type + "-checkpoint", type + "-companions" }, plan.Steps.Select(s => s.Id));
        Assert.Equal(file, plan.Steps.Single(s => s.Id == type + "-checkpoint").FileName);
        Assert.Equal(capability, MediaSetupPlanner.CapabilityFor(type));
    }

    [Fact]
    public void Speech_plan_is_one_engine_step_that_is_pending_until_both_directions_are_installed()
    {
        MediaSetupPlan missing = MediaSetupPlanner.PlanSpeech(sttInstalled: false, ttsInstalled: false);
        MediaSetupPlan half = MediaSetupPlanner.PlanSpeech(sttInstalled: true, ttsInstalled: false);
        MediaSetupPlan ready = MediaSetupPlanner.PlanSpeech(sttInstalled: true, ttsInstalled: true);

        MediaSetupStep step = Assert.Single(missing.Steps);
        Assert.Equal("speech-engine", step.Id);
        Assert.Equal(MediaSetupStepState.Pending, step.State);
        Assert.True(step.SizeBytes > 0);
        Assert.False(string.IsNullOrWhiteSpace(step.License));
        Assert.False(half.Ready);
        Assert.True(ready.Ready);
        Assert.Equal("speech", MediaSetupService.NormalizeType("speech"));
    }

    [Fact]
    public void Threed_plan_can_install_runtime_without_downloading_depth_inputs()
    {
        MediaSetupStep step = Assert.Single(MediaSetupPlanner.PlanThreed(installed: false, depthInventoryStamp: null).Steps);
        Assert.Equal("threed-engine", step.Id);
        Assert.Equal(MediaSetupStepState.Pending, step.State);
        Assert.True(step.SizeBytes > 0);
        Assert.False(string.IsNullOrWhiteSpace(step.License));
        Assert.Contains("required separately", step.Detail);
        Assert.False(MediaSetupPlanner.PlanThreed(installed: false, depthInventoryStamp: "metadata").Ready);
        Assert.Null(step.DownloadUrl);
        Assert.Equal("3d", MediaSetupService.NormalizeType("3d"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Threed_inventory_requires_local_depth_files_after_runtime_install(bool present)
    {
        MediaSetupPlan plan = MediaSetupPlanner.PlanThreed(installed: true, depthInventoryStamp: present ? "metadata" : null);

        Assert.Equal(present, plan.Ready);
        Assert.Equal(MediaSetupStepState.Done, plan.Steps[0].State);
        MediaSetupStep model = Assert.Single(plan.Steps, s => s.Id == MediaSetupPlanner.ThreedDepthStepId);
        Assert.Equal(present ? MediaSetupStepState.Done : MediaSetupStepState.Blocked, model.State);
        Assert.Null(model.DownloadUrl);
        Assert.Equal(0, model.SizeBytes);
        Assert.Contains(present ? "Verify their checksums" : "does not download", model.Detail);
    }

    [Fact]
    public void Music_plan_needs_comfyui_and_the_pinned_music_checkpoint_but_not_the_prompt_assistant()
    {
        MediaSetupPlan clean = MediaSetupPlanner.PlanMusic(comfyInstalled: false, MusicCheckpointInventory.Missing);
        Assert.Equal(new[] { "comfyui", "music-model" }, clean.Steps.Select(s => s.Id));
        MediaSetupStep model = clean.Steps.Single(s => s.Id == "music-model");
        Assert.Equal(MediaSetupStepState.Pending, model.State);
        Assert.Equal(10_025_478_736, model.SizeBytes);
        Assert.Equal("Apache-2.0", model.License);
        Assert.Matches("^[0-9a-f]{64}$", model.Sha256 ?? string.Empty);
        Assert.Matches("^[0-9a-f]{40}$", model.Revision ?? string.Empty);

        Assert.False(MediaSetupPlanner.PlanMusic(true, MusicCheckpointInventory.Missing).Ready);
        Assert.True(MediaSetupPlanner.PlanMusic(true, MusicCheckpointInventory.ExpectedSize).Ready);
        Assert.Equal("music", MediaSetupService.NormalizeType("music"));
    }

    [Fact]
    public void A_pc_too_small_for_every_checkpoint_is_blocked_with_a_reason_instead_of_downloading_something_unusable()
    {
        MediaSetupPlan plan = Plan(Facts(true, true), Hw(1, 4));

        MediaSetupStep checkpoint = plan.Steps.Single(s => s.Id == "image-checkpoint");
        Assert.Equal(MediaSetupStepState.Blocked, checkpoint.State);
        Assert.False(string.IsNullOrWhiteSpace(checkpoint.Detail));
        Assert.False(plan.Ready);
    }
}
