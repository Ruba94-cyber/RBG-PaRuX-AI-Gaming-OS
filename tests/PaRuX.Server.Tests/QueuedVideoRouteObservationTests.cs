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
            [], "First facts"), Family.FamilyId);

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

    private static QueuedVideoRouteObservation Capture(MediaCheckpointEffective effective) =>
        QueuedVideoRouteObservation.Capture(effective, Family, Plan, MediaContentLanes.Standard, Build);
}
