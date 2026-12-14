using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RecoveredVideoContinuationPlanTests
{
    [Theory]
    [InlineData("wan2.2-ti2v-5b", 640, 360, 3.04)]
    [InlineData("ltx-video", 640, 360, 4.12)]
    [InlineData("wan2.2-14b", 3840, 256, 1)]
    public void The_producer_plan_has_exact_legal_resource_shape(string family, int width, int height, double seconds)
    {
        var contract = VideoFamilyContracts.ForFamilyId(family)!;
        var runtimePlan = contract.PlanJob(width, height, seconds, requestedFps: 24, hasStartImage: false);
        var persisted = Record(runtimePlan);
        contract.RequireContinuationPlan(persisted);
        Assert.Equal((runtimePlan.Width, runtimePlan.Height), contract.FitSize(persisted.Width, persisted.Height));
        if (family == "ltx-video") Assert.Equal(352, persisted.Height);
        if (family == "wan2.2-14b")
        {
            Assert.True(persisted.Height < 256);
            Assert.True((long)persisted.Width * persisted.Height <= 640 * 352);
        }
    }

    [Theory]
    [InlineData("extra_frames")]
    [InlineData("unrepresentable_frames")]
    [InlineData("overflow")]
    [InlineData("oversized")]
    [InlineData("unaligned")]
    [InlineData("empty_canvas")]
    [InlineData("extra_clip")]
    public void A_changed_saved_plan_is_not_readmitted_for_new_work(string mutation)
    {
        var contract = VideoFamilyContracts.Ltx;
        var persisted = Record(contract.PlanJob(640, 360, 4.12, requestedFps: 24, hasStartImage: true));
        switch (mutation)
        {
            case "extra_frames": persisted.VideoClips[^1].FrameCount++; break;
            case "unrepresentable_frames": persisted.VideoClips[^1].FrameCount = 1_000_000; break;
            case "overflow": persisted.VideoRequestedFrames = int.MaxValue; break;
            case "oversized": persisted.Width = 8192; break;
            case "unaligned": persisted.Height = 360; break;
            case "empty_canvas": persisted.Width = 0; break;
            case "extra_clip": persisted.VideoClips.Add(new() { FrameCount = 9 }); break;
        }
        Assert.Throws<InvalidDataException>(() => contract.RequireContinuationPlan(persisted));
    }

    [Fact]
    public void Recovery_validates_only_before_new_continuation_preparation_and_upload()
    {
        const string relative = "src/PaRuX.Server/ComfyWorkflowRunner.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int entry = source.IndexOf("internal async Task<string> ResumeVideoAfterRestartAsync", StringComparison.Ordinal);
        int prior = source.IndexOf("return ValidateRecoveredVideoFinalPath(intent.VideoFinalPath);", entry, StringComparison.Ordinal);
        int gate = source.IndexOf("if (paths.Count < intent.VideoClips.Count)", prior, StringComparison.Ordinal);
        int validation = source.IndexOf("contract.RequireContinuationPlan(intent);", gate, StringComparison.Ordinal);
        int resolve = source.IndexOf("continuationLoaders = VideoSubmissionModels.RequireContinuationReceipt", validation, StringComparison.Ordinal);
        int upload = source.IndexOf("await UploadImageAsync", resolve, StringComparison.Ordinal);
        Assert.True(entry >= 0 && prior > entry && gate > prior && validation > gate && resolve > validation && upload > resolve);

        string store = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.Server", "MediaJobService.cs"));
        int savePlan = store.IndexOf("private void RecordVideoClipPlan", StringComparison.Ordinal);
        int next = store.IndexOf("private void RecordVideoClip(", savePlan, StringComparison.Ordinal);
        Assert.True(savePlan >= 0 && next > savePlan);
        string save = store[savePlan..next];
        Assert.Contains("entry.Intent.Width = plan.Width;", save);
        Assert.Contains("entry.Intent.Height = plan.Height;", save);
        Assert.Contains("entry.Intent.VideoRequestedFrames = plan.RequestedFrames;", save);
        Assert.Contains("FrameCount = count", save);
        Assert.Contains("PersistNow();", save);
    }

    private static MediaJobRecord Record(VideoRenderPlan plan) => new()
    {
        Width = plan.Width, Height = plan.Height, Fps = plan.Fps, VideoRequestedFrames = plan.RequestedFrames,
        DurationSeconds = plan.OutputDurationSeconds,
        VideoClips = plan.ClipFrameCounts.Select(count => new MediaVideoClipRecord { FrameCount = count }).ToList()
    };
}
