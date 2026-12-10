using System.Text.Json.Nodes;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class VideoStartImageAdmissionTests
{
    private static MediaCheckpointEffective Checkpoint(string family, string template, bool overridden = true) =>
        new("video", template, "fixture.safetensors", overridden, Array.Empty<string>(), null, FamilyId: family);

    private static MediaJobRequest WithImage(int referenceHeight = 720) => new()
    {
        Type = "video", Prompt = "Move the camera back slowly", Width = 1280, Height = 720,
        SourceImageBase64 = Convert.ToBase64String(StartImageFixtures.Png(1280, referenceHeight))
    };

    [Fact]
    public void Text_only_checkpoint_rejects_start_image_before_queue_or_generation()
    {
        var jobs = new MediaJobService(null!, null, generateOverride: (_, _, _) =>
            throw new InvalidOperationException("The refused request must never reach generation."))
        {
            VideoStartImageCheckpointOverride = () => Checkpoint("wan2.2-14b", "wan-video-14b-api.json")
        };

        InvalidDataException failure = Assert.Throws<InvalidDataException>(() => jobs.Create(WithImage()));
        Assert.Contains("text-to-video only", failure.Message);
        Assert.Empty(jobs.List());
    }

    [Theory]
    [InlineData("wan2.2-ti2v-5b", "wan-video-smoke-api.json", 720)]
    [InlineData("ltx-video", "ltxv-t2v-api.json", 704)]
    public async Task Supported_start_image_models_admit_the_selected_work_without_substitution(
        string family, string template, int referenceHeight)
    {
        var recorded = new TaskCompletionSource<MediaJobRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        var jobs = new MediaJobService(null!, null, generateOverride: (request, _, _) =>
        {
            recorded.SetResult(request);
            return Task.FromResult(new MediaAsset { MediaType = "video/mp4" });
        })
        {
            VideoStartImageCheckpointOverride = () => Checkpoint(family, template)
        };
        MediaJobRequest expected = WithImage(referenceHeight);

        MediaJobStatus admitted = jobs.Create(expected);
        Assert.Same(expected, await recorded.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains(jobs.List(), status => status.Id == admitted.Id);
    }

    [Fact]
    public void A_reference_matching_only_the_requested_Ltx_size_is_not_queued()
    {
        var jobs = new MediaJobService(null!, null, generateOverride: (_, _, _) =>
            throw new InvalidOperationException("The refused request must never reach generation."))
        {
            VideoStartImageCheckpointOverride = () => Checkpoint("ltx-video", "ltxv-t2v-api.json")
        };

        InvalidDataException failure = Assert.Throws<InvalidDataException>(() => jobs.Create(WithImage()));
        Assert.Contains("1280x720", failure.Message, StringComparison.Ordinal);
        Assert.Contains("1280x704", failure.Message, StringComparison.Ordinal);
        Assert.Empty(jobs.List());
    }

    [Fact]
    public async Task The_direct_runner_rejects_bad_fitted_size_before_runtime_or_upload()
    {
        var runner = new ComfyWorkflowRunner(null!, null!, null!);
        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => runner.RunVideoWithCheckpointAsync(
            "Synthetic reference", 123, 1280, 720, 1, 24, 20, default, null, StartImageFixtures.Png(1280, 720),
            false, null, Checkpoint("ltx-video", "ltxv-t2v-api.json")));
        Assert.Contains("1280x704", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Queued_admission_binds_exact_bytes_family_and_fitted_dimensions()
    {
        byte[] image = StartImageFixtures.Png(1280, 704);
        var ltx = VideoFamilyContracts.Ltx;
        var plan = ltx.PlanJob(1280, 720, 1, 24, hasStartImage: true);
        VideoStartImageAdmission reference = VideoStartImageAdmission.Capture(ltx, plan, image);
        reference.RequireMatch(ltx, plan, (byte[])image.Clone());
        Assert.Throws<InvalidDataException>(() => reference.RequireMatch(ltx, plan, [.. image, 0x7f]));
        var wan = VideoFamilyContracts.Wan;
        var sameDimensions = wan.PlanJob(1280, 704, 1, 24, hasStartImage: true);
        Assert.Equal((plan.Width, plan.Height), (sameDimensions.Width, sameDimensions.Height));
        Assert.Throws<InvalidDataException>(() => reference.RequireMatch(wan, sameDimensions, image));
        var differentDimensions = ltx.PlanJob(1280, 736, 1, 24, hasStartImage: true);
        Assert.Throws<InvalidDataException>(() => reference.RequireMatch(ltx, differentDimensions, image));
    }

    [Theory]
    [InlineData("ltx-video", 704)]
    [InlineData("wan2.2-ti2v-5b", 720)]
    public void Admitted_reference_and_fitted_dimensions_reach_the_supported_local_graph(string familyId, int referenceHeight)
    {
        var family = VideoFamilyContracts.ForFamilyId(familyId)!;
        var plan = family.PlanJob(1280, 720, 1, 24, hasStartImage: true);
        var registry = VideoFamilyContracts.RegistryFamilyOf(family);
        string file = family.TemplateFileFor(registry, hasStartImage: true);
        var graph = JsonNode.Parse(ConfigAssets.ReadEmbedded(file) ?? throw new InvalidDataException("Missing video fixture."))!.AsObject();
        byte[] reference = StartImageFixtures.Png(1280, referenceHeight);
        var admitted = VideoStartImageAdmission.Capture(family, plan, reference);
        admitted.RequireMatch(family, plan, reference);

        family.ApplyClip(graph, new("fixture", 123, plan.Width, plan.Height, plan.ClipFrameCounts[0], 20, plan.Fps,
            "synthetic", 0, "source-fixture.png"));

        var prompt = graph["prompt"]!;
        Assert.All(family.Width, slot => Assert.Equal(1280, prompt[slot.Node]!["inputs"]![slot.Input]!.GetValue<int>()));
        Assert.All(family.Height, slot => Assert.Equal(referenceHeight, prompt[slot.Node]!["inputs"]![slot.Input]!.GetValue<int>()));
        var referenceEdge = prompt[family.StartImageLatent.Node]!["inputs"]![family.StartImageLatent.Input]!.AsArray();
        var loader = prompt[referenceEdge[0]!.GetValue<string>()]!;
        Assert.Equal("LoadImage", loader["class_type"]!.GetValue<string>());
        Assert.Equal("source-fixture.png", loader["inputs"]!["image"]!.GetValue<string>());
    }

    [Fact]
    public void Unknown_override_cannot_inherit_the_built_in_start_image_graph_by_template_name()
    {
        MediaCheckpointEffective unknown = Checkpoint("unknown-family", "wan-video-smoke-api.json");
        Assert.Throws<InvalidDataException>(() => VideoFamilyContracts.RequireStartImageCheckpoint(unknown));
        Assert.Throws<InvalidDataException>(() => VideoFamilyContracts.RequireStartImageCheckpoint(unknown with { FamilyId = null }));
    }

    [Theory]
    [InlineData("text-to-video")]
    [InlineData("image-to-video")]
    public void Discovered_single_expert_does_not_replace_the_curated_paired_wan14b_entry(string tag)
    {
        RegistryFamily paired = VideoFamilyContracts.RegistryFamilyOf(VideoFamilyContracts.Wan14B);
        Assert.Null(MediaDiscoveryPolicy.ResolveCapability(paired, tag));
        Assert.Equal("video.generate", MediaDiscoveryPolicy.ResolveCapability(
            VideoFamilyContracts.RegistryFamilyOf(VideoFamilyContracts.Wan), tag));

        var cached = new MediaDiscoveryCatalog
        {
            Candidates = new List<MediaDiscoveredCandidate>
            {
                new()
                {
                    RegistryFamilyId = paired.Id, RepoId = "fixture/wan", FileName = "unpaired.safetensors",
                    Capability = "video.generate", Lane = "standard", Key = "unpaired",
                    Path = "unpaired.safetensors", Downloads = long.MaxValue, SizeBytes = 10L << 30
                }
            }
        };
        MediaCatalogue merged = MediaDiscoveryCatalogue.Merge(MediaCatalogue.Shipped, cached, MediaCompanionRegistry.Shipped);
        Assert.Null(merged.FindByFileName("unpaired.safetensors"));
        var curated = Assert.Single(merged.Families, family => family.RegistryFamily == paired.Id);
        Assert.False(curated.AutoSelect);
        Assert.NotEmpty(curated.Variants[0].AdditionalFiles);
    }
}
