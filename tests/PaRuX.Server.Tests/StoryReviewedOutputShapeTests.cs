using System.Security.Cryptography;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryReviewedOutputShapeTests
{
    [Theory]
    [InlineData(true, "sample-count", "encoded sample count")]
    [InlineData(false, "sample-count", "encoded sample count")]
    [InlineData(true, "canvas", "untransformed canvas")]
    [InlineData(false, "canvas", "untransformed canvas")]
    public async Task Positive_disagreement_refuses_the_same_held_stream_or_inline_bytes(
        bool streaming, string mismatch, string message)
    {
        uint count = mismatch == "sample-count" ? 5u : 4u;
        ushort width = mismatch == "canvas" ? (ushort)96 : (ushort)64;
        byte[] video = VideoConcatFileTests.Joined(count, count, declaredStoryCanvas: (width, 64));
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            FinishAsync(streaming, video, (64, 64, 4)));
        Assert.Contains(message, exception.Message, StringComparison.Ordinal);

        // These are legitimate MP4 shapes outside this exact new story plan.
        await FinishAsync(streaming, video, null);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "rotated-story-canvas")]
    [InlineData(false, "anamorphic-story-canvas")]
    [InlineData(true, "conflicting-story-canvas")]
    [InlineData(false, "cropped-story-canvas")]
    [InlineData(true, "fragmented-file")]
    public async Task Exact_match_or_unsupported_geometry_keeps_the_existing_artifact(bool streaming, string? scenario)
    {
        ushort width = scenario == null ? (ushort)64 : (ushort)96;
        byte[] video = VideoConcatFileTests.Joined(4, 4, scenario: scenario, declaredStoryCanvas: (width, 64));
        await FinishAsync(streaming, video, (64, 64, 4));
    }

    [Fact]
    public async Task An_unsupported_display_transform_does_not_hide_a_supported_sample_count()
    {
        byte[] video = VideoConcatFileTests.Joined(5, 5, scenario: "rotated-story-canvas", declaredStoryCanvas: (96, 64));
        var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
            FinishAsync(true, video, (64, 64, 4)));
        Assert.Contains("encoded sample count", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_previously_completed_story_receipt_is_not_rejudged_by_the_new_plan()
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-shape-history-");
        try
        {
            string path = Path.Combine(temp.FullName, "previous.mp4");
            byte[] video = VideoConcatFileTests.Joined(5, 5, declaredStoryCanvas: (96, 64));
            await File.WriteAllBytesAsync(path, video);
            var prior = await StoryClipProvenance.CaptureForStreamingAsync(path, temp.FullName, video.Length, default);
            Assert.NotNull(prior);
            string start = new('D', 64);
            string job = Guid.NewGuid().ToString("N");
            var binding = new StoryClipBinding(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
            var priorRecord = new MediaJobRecord
            {
                Id = job, Owner = "desktop", Type = "video", Status = "completed",
                StoryClip = new(binding, start, prior, PreferStreaming: true)
            };
            var review = new StoryClipRecoveryRequest(binding.ScopeId, job, binding.RevisionId, start);
            var read = (await StoryClipProvenance.RecoverCurrentAsync(() => [priorRecord],
                review, temp.FullName, default))!.Value;
            await using var exact = read.Stream;
            Assert.Equal(prior, read.Witness);
            byte[] held = new byte[video.Length];
            await exact.ReadExactlyAsync(held);
            Assert.Equal(video, held);
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(0, 26u, true)]
    [InlineData(1, 25u, true)]
    [InlineData(1, 26u, false)]
    [InlineData(2, 25u, false)]
    public async Task Raw_final_path_recovery_rechecks_only_new_durable_shape_versions(int version, uint count, bool complete)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-shape-pending-");
        try
        {
            using var localRoot = LocalAiPaths.UseRootForTests(temp.FullName);
            string owned = Directory.CreateDirectory(Path.Combine(LocalAiPaths.ComfyOutputRoot, "LocalAI_videos")).FullName;
            string run = Guid.NewGuid().ToString("N"), id = Guid.NewGuid().ToString("N");
            string output = Path.Combine(owned, $"PaRuX_{run}_clip_1_001.mp4");
            byte[] generated = VideoConcatFileTests.Joined(count, count, declaredStoryCanvas: (640, 352));
            await File.WriteAllBytesAsync(output, generated);
            var family = VideoFamilyContracts.Wan;
            VideoRenderPlan plan = family.PlanJob(640, 352, 25d / 24, 24, hasStartImage: true);
            var checkpoint = new MediaCheckpointEffective("video", "wan-video-smoke-api.json", "fixture.safetensors",
                true, Array.Empty<string>(), null, FamilyId: family.FamilyId);
            var route = QueuedVideoRouteObservation.Capture(checkpoint, family, plan, MediaContentLanes.Standard, runtime: null);
            var binding = new StoryClipBinding(Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N"));
            string journal = temp.CreateSubdirectory("journal").FullName;
            var store = new MediaJobStore(journal);
            store.Save(() => [new MediaJobRecord
            {
                Id = id, Owner = "desktop", Type = "video", Status = "running",
                Width = plan.Width, Height = plan.Height, Fps = plan.Fps, DurationSeconds = plan.OutputDurationSeconds,
                VideoFamilyId = family.FamilyId, VideoRunId = run, VideoPrompt = "Pending story",
                VideoRequestedFrames = plan.RequestedFrames, VideoFinalPath = output,
                VideoClips = plan.ClipFrameCounts.Select(frames => new MediaVideoClipRecord { FrameCount = frames }).ToList(),
                HasSourceImage = true, VideoStartImageRoute = route,
                StoryClip = new(binding, new string('A', 64), null, PreferStreaming: true, OutputShapeReviewVersion: version)
            }]);
            Assert.Equal(version != 0, (await File.ReadAllTextAsync(store.FilePath)).Contains("OutputShapeReviewVersion", StringComparison.Ordinal));
            var reader = new MediaJobStore(journal);
            Assert.Equal(version, Assert.Single(reader.Load()).StoryClip!.OutputShapeReviewVersion);
            var comfy = new ComfyWorkflowRunner(null!, null!, null!) { MediaOutputRoot = LocalAiPaths.ComfyOutputRoot };
            await new MediaJobService(null!, reader).RecoverAsync(comfy, default);
            var recovered = Assert.Single(new MediaJobStore(journal).Load());
            Assert.Equal(id, recovered.Id);
            Assert.Equal(complete ? "completed" : "failed", recovered.Status);
            Assert.Equal(complete ? null : "media_recovery_output_failed", recovered.ErrorCode);
            Assert.Equal(version, recovered.StoryClip!.OutputShapeReviewVersion);
            Assert.Equal(complete ? Convert.ToHexString(SHA256.HashData(generated)) : null, recovered.StoryClip.Output?.Sha256);
            Assert.Equal(generated, await File.ReadAllBytesAsync(output));
        }
        finally { temp.Delete(true); }
    }

    internal static async Task FinishAsync(bool streaming, byte[] video, (int Width, int Height, int Samples)? expected)
    {
        DirectoryInfo temp = Directory.CreateTempSubdirectory("parux-reviewed-shape-");
        try
        {
            string path = Path.Combine(temp.FullName, "held.mp4");
            await File.WriteAllBytesAsync(path, video);
            var shape = expected is { } plan
                ? new CompleteMp4Envelope.ReviewedStoryShape(plan.Width, plan.Height, plan.Samples)
                : (CompleteMp4Envelope.ReviewedStoryShape?)null;
            if (streaming)
            {
                var witness = await StoryClipProvenance.CaptureForStreamingAsync(path, temp.FullName,
                    video.Length, default, shape);
                Assert.NotNull(witness);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(video)), witness.Sha256);
                Assert.Equal(video.Length, witness.SizeBytes);
            }
            else
            {
                Assert.Equal(video, await CompletedMediaArtifact.ReadFileAsync(path, video.Length,
                    true, default, reviewedStoryShape: shape));
            }
        }
        finally { temp.Delete(true); }
    }
}
