using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WanExplicitStartImageCanvasTests
{
    private static MediaCheckpointEffective Checkpoint() =>
        new("video", "wan-video-smoke-api.json", "fixture.safetensors", true, Array.Empty<string>(), null,
            FamilyId: "wan2.2-ti2v-5b");

    [Theory]
    [InlineData(640, 360, 640, 352)]
    [InlineData(648, 352, 640, 352)]
    [InlineData(360, 648, 352, 640)]
    public void The_exact_incompatible_start_image_is_refused_before_queueing(
        int width, int height, int validWidth, int validHeight)
    {
        int generations = 0;
        var jobs = new MediaJobService(null!, null, generateOverride: (_, _, _) =>
        {
            Interlocked.Increment(ref generations);
            return Task.FromResult(new MediaAsset { MediaType = "video/mp4" });
        })
        {
            VideoStartImageCheckpointOverride = Checkpoint
        };
        var request = new MediaJobRequest
        {
            Type = "video", Prompt = "Move the camera back slowly", Width = width, Height = height,
            SourceImageBase64 = Convert.ToBase64String(StartImageFixtures.Png(width, height))
        };

        InvalidDataException error = Assert.Throws<InvalidDataException>(() => jobs.Create(request));
        Assert.Contains($"{width}x{height}", error.Message);
        Assert.Contains($"{validWidth}x{validHeight}", error.Message);
        Assert.Empty(jobs.List());
        Assert.Equal(0, Volatile.Read(ref generations));
    }

    [Fact]
    public void The_existing_job_route_returns_bad_request_without_admitting_the_work()
    {
        var request = new MediaJobRequest
        {
            Type = "video", Prompt = "Synthetic start image", Width = 640, Height = 360,
            SourceImageBase64 = Convert.ToBase64String(StartImageFixtures.Png(640, 360))
        };
        var jobs = new MediaJobService(null!, null, generateOverride: (_, _, _) =>
            Task.FromResult(new MediaAsset { MediaType = "video/mp4" }))
        {
            VideoStartImageCheckpointOverride = Checkpoint
        };
        var result = ConversationMediaEndpoints.AcceptJob(new Microsoft.AspNetCore.Http.DefaultHttpContext(),
            request, null!, () => jobs.Create(request));

        Assert.Equal(400, Assert.IsAssignableFrom<Microsoft.AspNetCore.Http.IStatusCodeHttpResult>(result).StatusCode);
        Assert.Empty(jobs.List());
    }

    [Fact]
    public async Task The_direct_runner_refuses_before_using_a_runtime_or_upload_client()
    {
        var runner = new ComfyWorkflowRunner(null!, null!, null!);
        InvalidDataException error = await Assert.ThrowsAsync<InvalidDataException>(() =>
            runner.RunVideoWithCheckpointAsync("Synthetic start image", 123, 640, 360, 1, 24, 20, default, null,
                StartImageFixtures.Png(640, 360), false, null, Checkpoint()));
        Assert.Contains("640x352", error.Message);
    }

    [Theory]
    [InlineData(640, 352)]
    [InlineData(1280, 720)]
    [InlineData(352, 640)]
    public void Compatible_canvas_is_not_resized_and_the_same_plan_reaches_the_conditioned_graph(int width, int height)
    {
        var contract = VideoFamilyContracts.Wan;
        var plan = contract.PlanJob(width, height, 1, 24, hasStartImage: true);
        Assert.Equal((width, height), (plan.Width, plan.Height));
        byte[] source = StartImageFixtures.Png(width, height);
        var admitted = VideoStartImageAdmission.Capture(contract, plan, source);
        admitted.RequireMatch(contract, plan, source);
        var family = VideoFamilyContracts.RegistryFamilyOf(contract);
        var graph = System.Text.Json.Nodes.JsonNode.Parse(ConfigAssets.ReadEmbedded(
            contract.TemplateFileFor(family, hasStartImage: true))!)!.AsObject();
        var clip = new VideoClipSettings("Synthetic source", 123, plan.Width, plan.Height, plan.ClipFrameCounts[0], 20,
            plan.Fps, "fixture", 0, "source.png");
        contract.ApplyClip(graph, clip);
        Assert.Equal("Wan22ImageToVideoLatent", graph["prompt"]!["6"]!["class_type"]!.GetValue<string>());
        Assert.Equal(width, graph["prompt"]!["6"]!["inputs"]!["width"]!.GetValue<int>());
        Assert.Equal(height, graph["prompt"]!["6"]!["inputs"]!["height"]!.GetValue<int>());
        contract.RequireSubmittedClipClock(graph, clip);
        VideoSubmissionModels.RequireStartImage(graph, contract, "source.png");
    }

    [Fact]
    public async Task Previously_finalized_wan_job_keeps_its_saved_path_without_new_submission()
    {
        DirectoryInfo fixture = Directory.CreateTempSubdirectory("parux-wan-saved-canvas-");
        try
        {
            string run = Guid.NewGuid().ToString("N");
            string output = Path.Combine(fixture.CreateSubdirectory("LocalAI_videos").FullName, $"PaRuX_{run}_final.mp4");
            // This branch selects the existing saved path; the separate artifact
            // collector validates its bytes, not this new-submission canvas gate.
            byte[] savedPathFixture = [0x12, 0x34, 0x56];
            await File.WriteAllBytesAsync(output, savedPathFixture);
            var runner = new ComfyWorkflowRunner(null!, null!, null!) { MediaOutputRoot = fixture.FullName };
            var intent = new MediaJobRecord
            {
                VideoFamilyId = VideoFamilyContracts.Wan.FamilyId, VideoRunId = run, VideoPrompt = "Saved prompt",
                Width = 640, Height = 360, Fps = 24, HasSourceImage = true, VideoRequestedFrames = 25,
                VideoClips = [new MediaVideoClipRecord { FrameCount = 25 }], VideoFinalPath = output
            };

            Assert.Equal(output, await runner.ResumeVideoAfterRestartAsync(intent, 0, "saved", output, default));
            Assert.Equal(savedPathFixture, await File.ReadAllBytesAsync(output));
            Assert.Null(intent.VideoClips[0].PromptId);
            Assert.Equal(360, intent.Height);
        }
        finally { fixture.Delete(recursive: true); }
    }

    [Fact]
    public void Legacy_conditioned_job_cannot_submit_more_clips_at_the_wrong_saved_size()
    {
        var contract = VideoFamilyContracts.Wan;
        var plan = contract.PlanJob(640, 360, 3.04, 24, hasStartImage: false);
        var intent = new MediaJobRecord
        {
            Width = plan.Width, Height = plan.Height, Fps = plan.Fps,
            VideoRequestedFrames = plan.RequestedFrames, HasSourceImage = true,
            VideoClips = plan.ClipFrameCounts.Select(frames => new MediaVideoClipRecord { FrameCount = frames }).ToList()
        };

        Assert.Contains("640x352", Assert.Throws<InvalidDataException>(() => contract.RequireContinuationPlan(intent)).Message);
        intent.Height = 352;
        contract.RequireContinuationPlan(intent);
        intent.Height = 360;
        intent.HasSourceImage = false;
        contract.RequireContinuationPlan(intent);
    }
}
