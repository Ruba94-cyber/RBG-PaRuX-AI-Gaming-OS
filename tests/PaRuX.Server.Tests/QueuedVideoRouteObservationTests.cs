using System.Text.Json.Nodes;

using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class QueuedVideoRouteObservationTests
{
    private static readonly VideoFamilyContract Family = VideoFamilyContracts.Ltx;
    private static readonly VideoRenderPlan Plan = Family.PlanJob(1280, 720, 1, 24, hasStartImage: true);
    private static readonly ComfyBuildIdentity Build = new("v1.2.3", "cuda");
    private static MediaCheckpointEffective Checkpoint() => new("video", "ltxv-t2v-api.json",
        "first.safetensors", true, [], null,
        new(ModelCapabilityIds.VideoGenerate, ScopedRouteMode.Automatic, "first.safetensors", true, null,
            [], "First facts"), Family.FamilyId, LoaderClass: Family.LoaderClass, LoaderInput: Family.LoaderInput);

    [Fact]
    public void Equivalent_observations_ignore_explanations_but_keep_the_exact_start_image_template()
    {
        var selected = Checkpoint();
        var witness = Capture(selected);
        var later = selected with { Routing = selected.Routing! with { Explanation = "New facts", Trace = ["live read"] } };
        witness.RequireSame(Capture(later));
        Assert.Equal(Family.TemplateFileFor(VideoFamilyContracts.RegistryFamilyOf(Family), true), witness.StartImageTemplate);
    }

    [Theory]
    [InlineData("checkpoint")]
    [InlineData("template")]
    [InlineData("loader")]
    [InlineData("mode")]
    [InlineData("lane")]
    [InlineData("build")]
    [InlineData("unobserved-build")]
    [InlineData("frame-count")]
    [InlineData("fps")]
    [InlineData("partition")]
    public void Changed_selection_never_inherits_a_queued_start_image_review(string dimension)
    {
        var selected = Checkpoint();
        var witness = Capture(selected);
        var changed = dimension switch
        {
            "checkpoint" => Capture(selected with { File = "next.safetensors" }),
            "template" => Capture(selected with { TemplateFile = "another.json" }),
            "loader" => Capture(selected with { LoaderNode = "999" }),
            "mode" => Capture(selected with { Routing = selected.Routing! with { Mode = ScopedRouteMode.Prefer } }),
            "lane" => QueuedVideoRouteObservation.Capture(selected, Family, Plan, MediaContentLanes.Automatic, Build),
            "build" => QueuedVideoRouteObservation.Capture(selected, Family, Plan, MediaContentLanes.Standard, Build with { Tag = "v2" }),
            "unobserved-build" => QueuedVideoRouteObservation.Capture(selected, Family, Plan, MediaContentLanes.Standard, null),
            "frame-count" => QueuedVideoRouteObservation.Capture(selected, Family, Plan with { RequestedFrames = Plan.RequestedFrames + 1 },
                MediaContentLanes.Standard, Build),
            "fps" => QueuedVideoRouteObservation.Capture(selected, Family, Plan with { Fps = Plan.Fps + 1 }, MediaContentLanes.Standard, Build),
            _ => QueuedVideoRouteObservation.Capture(selected, Family, Plan with { ClipFrameCounts = [1, 17] }, MediaContentLanes.Standard, Build)
        };
        Assert.Throws<InvalidDataException>(() => witness.RequireSame(changed));
    }

    [Fact]
    public void Unknown_lane_foreign_capability_and_refused_route_cannot_form_an_observation()
    {
        var selected = Checkpoint();
        Assert.Throws<InvalidDataException>(() => QueuedVideoRouteObservation.Capture(selected, Family, Plan, "unknown", Build));
        Assert.Throws<InvalidDataException>(() => Capture(selected with { Routing = selected.Routing! with { Capability = ModelCapabilityIds.ImageGenerate } }));
        Assert.Throws<InvalidDataException>(() => Capture(selected with { Routing = selected.Routing! with { RefusalCode = "blocked" } }));
        Assert.Throws<InvalidDataException>(() => Capture(selected with { Routing = selected.Routing! with { Mode = "unknown" } }));
    }

    [Fact]
    public void Live_queue_and_generator_use_the_same_route_before_native_media_dispatch()
    {
        const string relative = "src/PaRuX.Server/MediaJobService.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string queue = File.ReadAllText(Path.Combine(root.FullName, relative));
        string generator = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.Server/MediaGenerationService.cs"));
        int readLane = queue.IndexOf("string? initialVideoLane = hasVideoStartImage", StringComparison.Ordinal);
        int resolution = queue.IndexOf("MediaJobModelSelection.Resolve(type, request.MediaModelId)", readLane, StringComparison.Ordinal);
        int capture = queue.IndexOf("VideoStartImageAdmission.Capture(family, plan, startImage, route)", resolution, StringComparison.Ordinal);
        Assert.True(readLane >= 0 && resolution > readLane && capture > resolution);
        Assert.Contains("if (route.Lane != initialVideoLane)", queue[resolution..capture]);
        int wait = generator.IndexOf("Waiting for exclusive media GPU", StringComparison.Ordinal);
        int prepare = generator.IndexOf("await _runtime.PrepareForExclusiveMediaAsync", wait, StringComparison.Ordinal);
        int dispatch = generator.IndexOf("ComfyWorkflowRunner.MediaResult result = type switch", prepare, StringComparison.Ordinal);
        Assert.True(wait >= 0 && prepare > wait && dispatch > prepare);
        Assert.Contains("reviewed.RequireSame(QueuedVideoRouteObservation.Observe", generator[..wait]);
        Assert.Contains("RequireCurrentVideoRoute();", generator[wait..prepare]);
        Assert.Contains("RequireCurrentVideoRoute();", generator[prepare..dispatch]);
    }

    [Theory]
    [InlineData("first.safetensors", "CheckpointLoaderSimple", true)]
    [InlineData("other.safetensors", "CheckpointLoaderSimple", false)]
    [InlineData("FIRST.safetensors", "CheckpointLoaderSimple", false)]
    [InlineData("first.safetensors", "UNETLoader", false)]
    [InlineData("first.safetensors", "UnetLoaderGGUF", false)]
    [InlineData(null, "CheckpointLoaderSimple", false)]
    public void A_final_graph_must_contain_the_exact_observed_checkpoint_literal(
        string? file, string loaderClass, bool allowed)
    {
        var witness = Capture(Checkpoint());
        var graph = new JsonObject
        {
            ["prompt"] = new JsonObject
            {
                [witness.LoaderNode] = new JsonObject
                {
                    ["class_type"] = loaderClass,
                    ["inputs"] = new JsonObject { [witness.LoaderInput] = file }
                }
            }
        };
        if (allowed)
            witness.RequireSubmittedCheckpoint(graph);
        else
            Assert.Throws<InvalidDataException>(() => witness.RequireSubmittedCheckpoint(graph));
    }

    [Theory]
    [InlineData("ltxv-t2v-api.json", "ltxv-i2v-api.json", false)]
    [InlineData("wan-video-fast-api.json", "wan-video-fast-api.json", true)]
    [InlineData("wan-video-smoke-api.json", "wan-video-smoke-api.json", true)]
    public void The_shipped_default_keeps_its_literal_in_the_start_image_graph(
        string textTemplate, string startImageTemplate, bool wan)
    {
        const string relative = "src/PaRuX.Server/Assets/config";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !Directory.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        var family = wan ? VideoFamilyContracts.Wan : VideoFamilyContracts.Ltx;
        string config = Path.Combine(root.FullName, relative);
        var textGraph = JsonNode.Parse(File.ReadAllText(Path.Combine(config, textTemplate)))!.AsObject();
        var imageGraph = JsonNode.Parse(File.ReadAllText(Path.Combine(config, startImageTemplate)))!.AsObject();
        string? selected = SubmittedMediaCheckpoint.Read(textGraph, family.LoaderNode, family.LoaderInput,
            family.LoaderClass, allowGguf: true);
        Assert.NotNull(selected);
        var effective = Checkpoint() with
        {
            TemplateFile = textTemplate, File = selected, FamilyId = family.FamilyId, IsOverridden = false,
            Routing = null, LoaderNode = family.LoaderNode, LoaderInput = family.LoaderInput, LoaderClass = family.LoaderClass
        };
        var witness = QueuedVideoRouteObservation.Capture(effective, family,
            family.PlanJob(1280, 720, 1, 24, hasStartImage: true), MediaContentLanes.Standard, Build);
        witness.RequireSubmittedCheckpoint(imageGraph);
    }

    [Fact]
    public void Queued_start_image_route_reaches_each_final_clip_submission()
    {
        const string relative = "src/PaRuX.Server/ComfyWorkflowRunner.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string runner = File.ReadAllText(Path.Combine(root.FullName, relative));
        string generator = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.Server/MediaGenerationService.cs"));
        Assert.Contains("queuedStartImageRoute: videoReference?.Route", generator);
        int loop = runner.IndexOf("int clipIndex = i;", StringComparison.Ordinal);
        int callback = runner.IndexOf("ct, clipProgress, clientIds, request =>", loop, StringComparison.Ordinal);
        int observed = runner.IndexOf("submittedModels.Observe(request, contract);", callback, StringComparison.Ordinal);
        Assert.True(loop >= 0 && callback > loop && observed > callback);
        Assert.Contains("queuedStartImageRoute?.RequireSubmittedCheckpoint(request);", runner[callback..observed]);
        Assert.Contains("RequireQueuedStartImageRoute();", runner[callback..observed]);
    }

    private static QueuedVideoRouteObservation Capture(MediaCheckpointEffective effective) =>
        QueuedVideoRouteObservation.Capture(effective, Family, Plan, MediaContentLanes.Standard, Build);
}
