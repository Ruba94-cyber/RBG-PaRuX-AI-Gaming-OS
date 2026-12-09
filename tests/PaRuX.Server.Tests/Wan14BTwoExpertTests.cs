using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Wan 2.2 T2V 14B runs the official two-expert ComfyUI graph: the high-noise expert samples steps 0..N/2 and hands its leftover
/// noise to the low-noise expert for N/2..N, decoded by the 16-channel Wan 2.1 VAE from an empty Hunyuan-style latent. These tests
/// pin that graph, the 14B runner contract that patches it, the registry/catalogue entries that install it, and the honest
/// limits (one text-only clip, size/length cap, hardware floor). Hermetic: no ComfyUI, GPU or network. Only a live run shows
/// the frames are good (see .ai/artifacts/real-media-gen-20261130/wan14b-two-pass).
/// </summary>
public sealed class Wan14BTwoExpertTests
{
    private const string TemplateFile = "wan-video-14b-api.json";
    private const string HighNoise = "wan2.2_t2v_high_noise_14B_fp8_scaled.safetensors";
    private const string LowNoise = "wan2.2_t2v_low_noise_14B_fp8_scaled.safetensors";
    private const long Gib = 1024L * 1024 * 1024;

    private static JsonObject Request() =>
        JsonNode.Parse(ConfigAssets.ReadEmbedded(TemplateFile) ?? throw new InvalidDataException(TemplateFile + " is not embedded."))!.AsObject();

    private static JsonObject Node(JsonObject request, string id) => request["prompt"]![id]!.AsObject();
    private static JsonObject Inputs(JsonObject request, string id) => Node(request, id)["inputs"]!.AsObject();
    private static string ClassOf(JsonObject request, string id) => (string)Node(request, id)["class_type"]!;
    private static string LinkOf(JsonObject request, string id, string input) => (string)Inputs(request, id)[input]![0]!;

    private static string[] NodesOf(JsonObject request, string classType) =>
        request["prompt"]!.AsObject().Where(p => (string?)p.Value!["class_type"] == classType).Select(p => p.Key).ToArray();

    // ---- the graph ----

    [Fact]
    public void Graph_is_the_official_two_expert_t2v_graph_with_the_wan21_vae_and_an_empty_latent()
    {
        JsonObject r = Request();
        Assert.Empty(NodesOf(r, "Wan22ImageToVideoLatent"));
        Assert.Empty(NodesOf(r, "KSampler"));
        Assert.Empty(NodesOf(r, "LoadImage"));

        Assert.Equal("wan_2.1_vae.safetensors", (string?)Inputs(r, Assert.Single(NodesOf(r, "VAELoader")))["vae_name"]);
        JsonObject clip = Inputs(r, Assert.Single(NodesOf(r, "CLIPLoader")));
        Assert.Equal("umt5_xxl_fp8_e4m3fn_scaled.safetensors", (string?)clip["clip_name"]);
        Assert.Equal("wan", (string?)clip["type"]);

        string latent = Assert.Single(NodesOf(r, "EmptyHunyuanLatentVideo"));
        Assert.Equal("6", latent);
        Assert.Equal(new[] { "batch_size", "height", "length", "width" }, Inputs(r, latent).Select(p => p.Key).OrderBy(k => k, StringComparer.Ordinal));

        Assert.Equal(new[] { "1", "12" }, NodesOf(r, "UNETLoader").OrderBy(k => k, StringComparer.Ordinal));
        Assert.Equal(HighNoise, (string?)Inputs(r, "1")["unet_name"]);
        Assert.Equal(LowNoise, (string?)Inputs(r, "12")["unet_name"]);
    }

    [Fact]
    public void High_noise_samples_the_first_half_with_leftover_noise_and_low_noise_finishes_it()
    {
        JsonObject r = Request();
        Assert.Equal(new[] { "14", "8" }, NodesOf(r, "KSamplerAdvanced").OrderBy(k => k, StringComparer.Ordinal));

        // Each expert goes through its own ModelSamplingSD3 (shift 8, as in the official template).
        Assert.Equal("ModelSamplingSD3", ClassOf(r, LinkOf(r, "8", "model")));
        Assert.Equal("1", LinkOf(r, LinkOf(r, "8", "model"), "model"));
        Assert.Equal("ModelSamplingSD3", ClassOf(r, LinkOf(r, "14", "model")));
        Assert.Equal("12", LinkOf(r, LinkOf(r, "14", "model"), "model"));
        Assert.All(NodesOf(r, "ModelSamplingSD3"), id => Assert.Equal(8.0, (double?)Inputs(r, id)["shift"]));

        JsonObject high = Inputs(r, "8"), low = Inputs(r, "14");
        Assert.Equal("enable", (string?)high["add_noise"]);
        Assert.Equal("enable", (string?)high["return_with_leftover_noise"]);
        Assert.Equal(0, (int?)high["start_at_step"]);
        Assert.Equal(20, (int?)high["steps"]);
        Assert.Equal(10, (int?)high["end_at_step"]);
        Assert.Equal("6", LinkOf(r, "8", "latent_image"));

        Assert.Equal("disable", (string?)low["add_noise"]);
        Assert.Equal("disable", (string?)low["return_with_leftover_noise"]);
        Assert.Equal(20, (int?)low["steps"]);
        Assert.Equal(10, (int?)low["start_at_step"]);
        Assert.True((int)low["end_at_step"]! >= (int)low["steps"]!);
        Assert.Equal("8", LinkOf(r, "14", "latent_image"));

        foreach (string key in new[] { "cfg", "sampler_name", "scheduler" })
            Assert.Equal(high[key]!.ToJsonString(), low[key]!.ToJsonString());
        foreach (string key in new[] { "positive", "negative" })
            Assert.Equal(LinkOf(r, "8", key), LinkOf(r, "14", key));

        // The decoded video comes from the low-noise pass.
        Assert.Equal("14", LinkOf(r, Assert.Single(NodesOf(r, "VAEDecode")), "samples"));
    }

    // ---- the runner contract ----

    [Fact]
    public void The_14b_family_gets_its_own_contract_not_the_5b_one()
    {
        var resolved = new MediaCheckpointEffective("video", TemplateFile, HighNoise, true, new[] { "x" }, null,
            FamilyId: "wan2.2-14b", LoaderNode: "1", LoaderClass: "UNETLoader", LoaderInput: "unet_name");
        Assert.Same(VideoFamilyContracts.Wan14B, VideoFamilyContracts.For(resolved));
        Assert.Same(VideoFamilyContracts.Wan14B, VideoFamilyContracts.For(
            new MediaCheckpointEffective("video", TemplateFile, "m.safetensors", true, new[] { "x" }, null)));
        Assert.NotSame(VideoFamilyContracts.Wan, VideoFamilyContracts.Wan14B);
        Assert.Same(VideoFamilyContracts.Wan14B, VideoFamilyContracts.ForFamilyId("wan2.2-14b"));
        Assert.Equal(TemplateFile, VideoFamilyContracts.Wan14B.TemplateFileFor(VideoFamilyContracts.RegistryFamilyOf(VideoFamilyContracts.Wan14B), false));
    }

    [Fact]
    public void Runner_patches_prompt_seed_size_length_steps_and_the_split_on_both_experts()
    {
        JsonObject r = Request();
        VideoFamilyContract c = VideoFamilyContracts.Wan14B;
        (int w, int h) = c.FitSize(640, 352);
        // PaRuX's default job fps is 24; the 14B family is trained at 16 fps and must be written at 16.
        c.ApplyClip(r, new VideoClipSettings("a red fox runs through snow", 987654321L, w, h, c.NormalizeFrameCount(17), 30, 24,
            "0123456789abcdef0123456789abcdef", 0, null));
        c.ApplyCheckpoint(r, new MediaCheckpointEffective("video", TemplateFile, "my-high.safetensors", true, new[] { "x" }, null,
            FamilyId: "wan2.2-14b", LoaderNode: "1", LoaderClass: "UNETLoader", LoaderInput: "unet_name"));

        Assert.Equal("a red fox runs through snow", (string?)Inputs(r, "4")["text"]);
        Assert.Equal(987654321L, (long?)Inputs(r, "8")["noise_seed"]);
        Assert.Equal(987654321L, (long?)Inputs(r, "14")["noise_seed"]);
        Assert.Equal(640, (int?)Inputs(r, "6")["width"]);
        Assert.Equal(352, (int?)Inputs(r, "6")["height"]);
        Assert.Equal(17, (int?)Inputs(r, "6")["length"]);
        Assert.Equal(30, (int?)Inputs(r, "8")["steps"]);
        Assert.Equal(30, (int?)Inputs(r, "14")["steps"]);
        Assert.Equal(15, (int?)Inputs(r, "8")["end_at_step"]);
        Assert.Equal(15, (int?)Inputs(r, "14")["start_at_step"]);
        Assert.Equal(0, (int?)Inputs(r, "8")["start_at_step"]);
        Assert.Equal(16.0, (double?)Inputs(r, "10")["fps"]);
        Assert.Equal("LocalAI_videos/PaRuX_0123456789abcdef0123456789abcdef_clip_1", (string?)Inputs(r, "11")["filename_prefix"]);
        // The user's checkpoint replaces the high-noise expert only; the low-noise expert stays the registry companion.
        Assert.Equal("my-high.safetensors", (string?)Inputs(r, "1")["unet_name"]);
        Assert.Equal(LowNoise, (string?)Inputs(r, "12")["unet_name"]);
    }

    [Theory]
    [InlineData(1280, 720, 624, 352)]
    [InlineData(832, 480, 624, 352)]
    [InlineData(640, 352, 640, 352)]
    [InlineData(640, 640, 464, 464)]
    [InlineData(500, 300, 496, 288)]
    public void Size_is_capped_to_the_measured_pixel_budget_and_a_multiple_of_16(int w, int h, int ew, int eh)
    {
        (int fw, int fh) = VideoFamilyContracts.Wan14B.FitSize(w, h);
        Assert.Equal((ew, eh), (fw, fh));
        Assert.True((long)fw * fh <= 640 * 352);
        // The 5B and LTX contracts keep their sizes (no cap).
        Assert.Equal((1280, 720), VideoFamilyContracts.Wan.FitSize(1280, 720));
    }

    [Fact]
    public void A_14b_job_is_one_text_clip_of_at_most_17_frames()
    {
        VideoFamilyContract c = VideoFamilyContracts.Wan14B;
        Assert.Equal(new[] { 17 }, c.PlanClipFrameCounts(17));
        Assert.Equal(new[] { 17 }, c.PlanClipFrameCounts(14));
        ComfyWorkflowRunner.EnsureClipPlanRunnable(c, c.PlanClipFrameCounts(16), hasStartImage: false, fps: 16);
        Assert.True(c.PlanClipFrameCounts(33).Length > 1);

        int[] fiveSeconds = c.PlanClipFrameCounts(5 * 24);
        Assert.True(fiveSeconds.Length > 1);
        var tooLong = Assert.Throws<InvalidOperationException>(() => ComfyWorkflowRunner.EnsureClipPlanRunnable(c, fiveSeconds, false, 24));
        Assert.Contains("one clip", tooLong.Message);
        var withImage = Assert.Throws<InvalidOperationException>(() => ComfyWorkflowRunner.EnsureClipPlanRunnable(c, new[] { 17 }, true, 16));
        Assert.Contains("text-to-video only", withImage.Message);
        Assert.Throws<InvalidOperationException>(() => c.ApplyStartImage(Request(), "x.png"));

        // 5B chains clips and takes a start image, as before.
        ComfyWorkflowRunner.EnsureClipPlanRunnable(VideoFamilyContracts.Wan, VideoFamilyContracts.Wan.PlanClipFrameCounts(120), true, 24);
    }

    // ---- registry, detection and companions ----

    [Fact]
    public void Registry_declares_the_14b_t2v_family_with_both_experts_the_wan21_vae_and_its_real_nodes()
    {
        RegistryFamily f = MediaCompanionRegistry.Shipped.FindFamily("wan2.2-14b")!;
        Assert.True(f.IsSupported);
        Assert.Equal(new[] { "video" }, f.Pipelines);
        Assert.Equal(TemplateFile, f.TemplateFile);
        Assert.Contains("KSamplerAdvanced", f.RequiredNodes);
        Assert.Contains("EmptyHunyuanLatentVideo", f.RequiredNodes);
        Assert.DoesNotContain("Wan22ImageToVideoLatent", f.RequiredNodes);
        Assert.DoesNotContain("KSampler", f.RequiredNodes);

        RegistryCompanion vae = Assert.Single(f.Companions, c => c.Role == "vae");
        Assert.Equal("wan_2.1_vae.safetensors", vae.FileName);
        Assert.Equal("split_files/vae/wan_2.1_vae.safetensors", vae.Source.Path);
        Assert.Equal(253_815_318L, vae.Source.SizeBytes);
        Assert.Equal("2fc39d31359a4b0a64f55876d8ff7fa8d780956ae2cb13463b0223e15148976b", vae.Source.Sha256);

        RegistryCompanion low = Assert.Single(f.Companions, c => c.Role == "diffusion_model");
        Assert.Equal(LowNoise, low.FileName);
        Assert.Equal("diffusion_models", low.Folder);
        Assert.Equal(14_293_923_632L, low.Source.SizeBytes);
        Assert.Equal("e71b96d7c82e638694c5e7fb98fac4bfb0e4ddc5fbbb4b1df40da8f0f1278a97", low.Source.Sha256);
        Assert.Equal("ee6f4a40737a995bf5818954cfce6d59443b0f04", low.Source.Revision);
        Assert.All(f.Companions, c => Assert.True(c.Source.IsPinned, c.FileName));

        // The template loads exactly the files the registry pins.
        JsonObject r = Request();
        Assert.Equal(low.FileName, (string?)Inputs(r, "12")["unet_name"]);
        Assert.Equal(vae.FileName, (string?)Inputs(r, "3")["vae_name"]);

        // The 5B family keeps its own 48-channel VAE and no longer claims to share it with 14B.
        RegistryFamily fiveB = MediaCompanionRegistry.Shipped.FindFamily("wan2.2-ti2v-5b")!;
        Assert.Empty(Assert.Single(fiveB.Companions, c => c.Role == "vae").SharedWith);
    }

    private static SafetensorsHeader WanLayout(long dim, long inChannels, params string[] extraStems)
    {
        var tensors = new List<SafetensorsTensor>
        {
            new("blocks.0.self_attn.q.weight", "F8_E4M3", new[] { dim, dim }, 0, 1),
            new("patch_embedding.weight", "BF16", new[] { dim, inChannels, 1, 2, 2 }, 0, 1),
            new("text_embedding.0.weight", "BF16", new[] { dim, 4096L }, 0, 1),
            new("time_embedding.0.weight", "BF16", new[] { dim, 256L }, 0, 1),
            new("head.head.weight", "BF16", new[] { 64L, dim }, 0, 1)
        };
        tensors.AddRange(extraStems.Select(stem => new SafetensorsTensor(stem + "0.weight", "BF16", new[] { 1L }, 0, 1)));
        return new SafetensorsHeader(1, 1, tensors, new Dictionary<string, string>());
    }

    [Fact]
    public void Only_a_t2v_14b_layout_is_the_supported_14b_family()
    {
        MediaCompanionRegistry registry = MediaCompanionRegistry.Shipped;
        Assert.Equal("wan2.2-14b", MediaFamilyDetector.Detect(WanLayout(5120, 16), registry).FamilyId);
        Assert.Null(MediaFamilyDetector.Detect(WanLayout(5120, 36), registry).FamilyId);            // I2V: image latent concatenated
        Assert.Null(MediaFamilyDetector.Detect(WanLayout(5120, 16, "audio_injector."), registry).FamilyId); // S2V
        Assert.Null(MediaFamilyDetector.Detect(WanLayout(5120, 36, "img_emb."), registry).FamilyId);
        Assert.Equal("wan2.2-ti2v-5b", MediaFamilyDetector.Detect(WanLayout(3072, 48), registry).FamilyId);

        Assert.Equal("wan2.2-14b", MediaFamilyDetector.DetectByNameHint("Wan2.2-T2V-A14B-HighNoise-Q4_K_M.gguf", registry).FamilyId);
        Assert.Null(MediaFamilyDetector.DetectByNameHint("Wan2.2-I2V-A14B-HighNoise-Q4_K_M.gguf", registry).FamilyId);
        Assert.Null(MediaFamilyDetector.DetectByNameHint("wan2.2_s2v_14B_fp8_scaled.safetensors", registry).FamilyId);
        Assert.Equal("wan2.2-ti2v-5b", MediaFamilyDetector.DetectByNameHint("wan2.2_ti2v_5B_fp16.safetensors", registry).FamilyId);
    }

    private static Dictionary<string, IReadOnlyList<InstalledComfyFile>> InstalledFor(RegistryFamily family) =>
        family.Companions.GroupBy(c => c.Folder).ToDictionary(g => g.Key,
            g => (IReadOnlyList<InstalledComfyFile>)g.Select(c => new InstalledComfyFile(c.FileName, c.Source.SizeBytes ?? 1)).ToList(),
            StringComparer.Ordinal);

    [Fact]
    public void Companion_resolution_fills_the_second_expert_and_refuses_the_low_noise_file_as_the_main_checkpoint()
    {
        MediaCompanionRegistry registry = MediaCompanionRegistry.Shipped;
        RegistryFamily family = registry.FindFamily("wan2.2-14b")!;
        MediaFamilyDetection detection = MediaFamilyDetector.Detect(WanLayout(5120, 16), registry);

        JsonObject r = Request();
        MediaCompanionPlan plan = MediaCompanionGraph.PrepareSubmissionGraph(r, "video", detection, registry, InstalledFor(family));
        Assert.Equal(HighNoise, plan.MainFileName);
        Assert.All(plan.Companions, c => Assert.Equal("installed", c.State));
        Assert.Equal(LowNoise, (string?)Inputs(r, "12")["unet_name"]);
        Assert.Equal("wan_2.1_vae.safetensors", (string?)Inputs(r, "3")["vae_name"]);

        JsonObject wrong = Request();
        Inputs(wrong, "1")["unet_name"] = LowNoise;
        var refused = Assert.Throws<InvalidDataException>(() =>
            MediaCompanionGraph.PrepareSubmissionGraph(wrong, "video", detection, registry, InstalledFor(family)));
        Assert.Contains("low-noise", refused.Message);

        // A missing low-noise expert is a missing companion with its pinned size, not a silent single-expert run.
        var withoutLow = InstalledFor(family);
        withoutLow["diffusion_models"] = Array.Empty<InstalledComfyFile>();
        MediaCompanionPlan missing = MediaCompanionResolver.BuildPlan("video", HighNoise, detection, registry, withoutLow);
        MediaCompanionItem item = Assert.Single(missing.Missing);
        Assert.Equal(LowNoise, item.FileName);
        Assert.True(item.Fetchable);
    }

    // ---- catalogue and admission ----

    [Fact]
    public void Catalogue_offers_only_the_t2v_14b_build_as_runnable_with_a_measured_hardware_floor()
    {
        MediaCatalogue c = MediaCatalogue.Shipped;
        MediaCatalogueFamily t2v = c.Families.Single(f => f.Id == "wan2.2-t2v-14b");
        Assert.True(t2v.IsSupported);
        Assert.Equal("wan2.2-14b", t2v.RegistryFamily);
        MediaCatalogueVariant v = Assert.Single(t2v.Variants);
        Assert.Equal(HighNoise, v.FileName);
        Assert.Equal("cad711ae211c8b23455ec68cd6a190a33a3d874234a77eb57266d73f8f0e6c9f", v.Sha256);
        Assert.Contains("wan_2.1_vae", v.BaseCompat);
        Assert.DoesNotContain("wan2.2_vae", v.BaseCompat);
        Assert.NotNull(t2v.MinimumHardware);
        Assert.Equal(17, t2v.DefaultJob!.Frames);

        // The image/audio-conditioned 14B builds stay resolver-only and never name the 5B VAE as theirs.
        MediaCatalogueFamily other = c.Families.Single(f => f.Id == "wan2.2-14b");
        Assert.False(other.IsSupported);
        Assert.DoesNotContain(other.Variants, x => x.FileName == HighNoise);
        Assert.All(other.Variants, x => Assert.DoesNotContain("wan2.2_vae", x.BaseCompat));
    }

    [Fact]
    public void A_pc_below_the_measured_floor_is_too_large_and_the_measured_pc_is_not()
    {
        MediaCatalogue c = MediaCatalogue.Shipped;
        MediaCatalogueFamily t2v = c.Families.Single(f => f.Id == "wan2.2-t2v-14b");
        MediaCatalogueVariant v = t2v.Variants[0];
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HighNoise };
        MediaEvaluatedVariant Eval(long? vram, long? ram) =>
            MediaSelectionEngine.Evaluate(c, t2v, v, new MediaHardware(vram, ram), installed, _ => null);

        // The measured PC: RTX 5080 (16303 MiB reported) and 25.8 GB RAM.
        MediaEvaluatedVariant measured = Eval(16303L * 1024 * 1024, (long)(25.8 * Gib));
        Assert.NotEqual(MediaFitClass.TooLarge, measured.Fit.Class);
        Assert.True(measured.Selectable);

        MediaEvaluatedVariant smallGpu = Eval(12 * Gib, 64 * Gib);
        Assert.Equal(MediaFitClass.TooLarge, smallGpu.Fit.Class);
        Assert.Contains("video memory", smallGpu.Fit.Reason);
        Assert.False(smallGpu.Selectable);

        MediaEvaluatedVariant smallRam = Eval(24 * Gib, 16 * Gib);
        Assert.Equal(MediaFitClass.TooLarge, smallRam.Fit.Class);
        Assert.Contains("system RAM", smallRam.Fit.Reason);

        // Unknown hardware is not claimed either way.
        Assert.Equal(MediaFitClass.Unknown, Eval(null, null).Fit.Class);
    }

    [Fact]
    public void The_14b_family_is_opt_in_and_never_outranks_the_default_video_model()
    {
        MediaCatalogueFamily t2v = MediaCatalogue.Shipped.Families.Single(f => f.Id == "wan2.2-t2v-14b");
        Assert.False(t2v.AutoSelect);
        var hw = new MediaHardware(24 * Gib, 64 * Gib);
        MediaSelection none = MediaSelectionEngine.Select(MediaCatalogue.Shipped, "video.generate", "standard", hw,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase), _ => null);
        Assert.NotEqual("wan2.2-t2v-14b", none.Recommended!.Family.Id);
        // Still listed as runnable, ranked after the auto-selectable families.
        Assert.Contains(none.Ranked, v => v.Family.Id == "wan2.2-t2v-14b" && v.Selectable);

        var both = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HighNoise, "wan2.2_ti2v_5B_fp16.safetensors" };
        Assert.Equal("wan2.2_ti2v_5B_fp16.safetensors",
            MediaSelectionEngine.Select(MediaCatalogue.Shipped, "video.generate", "standard", hw, both, _ => null).Automatic!.Variant.FileName);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Opt_in_video_cannot_be_chosen_by_automatic_job_routing_even_for_a_cinematic_prompt(bool normalInstalled)
    {
        const string regular = "wan2.2_ti2v_5B_fp16.safetensors";
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HighNoise };
        if (normalInstalled) installed.Add(regular);
        MediaRouteResult result = MediaModelRouter.Route(MediaCatalogue.Shipped, "video.generate", "cinematic tracking shot",
            MediaContentLanes.Standard, new MediaHardware(48 * Gib, 96 * Gib), installed, _ => null);

        Assert.Equal(normalInstalled ? regular : null, result.ChosenFile);
        Assert.Equal(normalInstalled ? "ok" : "no_installed_model", result.Code);
        MediaRouteCandidate row = Assert.Single(result.Ranked, x => x.Evaluated.Variant.FileName == HighNoise);
        Assert.Equal("requires explicit model selection", row.ExcludedBecause);
        Assert.True(row.Evaluated.Selectable);
    }

    [Fact]
    public void Opt_in_only_model_stays_visible_without_a_catalogue_recommendation_or_maintenance_proposal()
    {
        var hw = new MediaHardware(48 * Gib, 96 * Gib);
        MediaCatalogue catalogue = OptInOnlyCatalogue();
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { HighNoise };
        MediaSelection selection = MediaSelectionEngine.Select(catalogue, "video.generate", "standard", hw, installed, _ => null);

        Assert.Null(selection.Automatic);
        Assert.Null(selection.Recommended);
        MediaEvaluatedVariant row = Assert.Single(selection.Ranked);
        Assert.True(row.Installed);
        Assert.True(row.Selectable);
        Assert.True(row.Eligible);

        MediaCatalogueCapabilityDto capability = Assert.Single(MediaCatalogueView.Build(
            catalogue, hw, "fixture", "standard", installed, _ => null).Capabilities);
        MediaCatalogueEntryDto card = Assert.Single(capability.Entries);
        Assert.Equal("supported", card.Support);
        Assert.True(card.Downloadable);
        Assert.False(card.UsedAutomatically);
        Assert.False(card.IsRecommended);
        Assert.Contains("explicit", card.Reason, StringComparison.OrdinalIgnoreCase);

        Assert.Empty(MediaMaintenanceProposals.Propose(catalogue, hw, new HashSet<string>(), _ => _ => null, new HashSet<string>()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Opt_in_only_model_does_not_make_simple_setup_ready_or_create_a_setup_download(bool installed)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (installed) files.Add(HighNoise);
        var facts = new MediaSetupFacts(true, true, files, installed ? 0 : null)
        {
            CompanionCheckpointName = installed ? HighNoise : null
        };
        MediaSetupPlan plan = MediaSetupPlanner.Plan(OptInOnlyCatalogue(), new MediaHardware(48 * Gib, 96 * Gib),
            facts, _ => null, type: "video");

        Assert.False(plan.Ready);
        var checkpoint = Assert.Single(plan.Steps, step => step.Id == "video-checkpoint");
        Assert.Equal(MediaSetupStepState.Blocked, checkpoint.State);
        Assert.Null(checkpoint.FileName);
        Assert.Null(checkpoint.DownloadUrl);
        Assert.Contains("video", checkpoint.Detail, StringComparison.OrdinalIgnoreCase);
    }

    private static MediaCatalogue OptInOnlyCatalogue()
    {
        MediaCatalogue shipped = MediaCatalogue.Shipped;
        return new MediaCatalogue(shipped.Version, new[] { shipped.CapabilityOf("video.generate")! },
            new[] { Assert.Single(shipped.Families, f => f.Id == "wan2.2-t2v-14b") });
    }

}
