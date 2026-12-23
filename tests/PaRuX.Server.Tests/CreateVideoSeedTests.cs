using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CreateVideoSeedTests
{
    [Theory]
    [InlineData((string?)null)]
    [InlineData("")]
    [InlineData("  ")]
    public void Blank_uses_existing_random_seed_sentinel(string? text)
    {
        Assert.True(CreateVideoSeed.TryRead(text, out long seed));
        Assert.Equal(new MediaJobRequest().Seed, seed);
        Assert.True(MediaGenerationService.ResolveSeed(seed) > 0);
    }

    [Theory]
    [InlineData("1", 1L)]
    [InlineData("  00042 ", 42L)]
    [InlineData("9007199254740993", 9007199254740993L)]
    [InlineData("9223372036854775680", 9223372036854775680L)]
    public void Exact_seed_survives_draft_wire_existing_core_resolution_and_all_legal_continuations(string text, long expected)
    {
        Assert.True(CreateVideoSeed.TryRead(text, out long value));
        Assert.Equal(expected, value);
        var draft = new CreateVideoDraft(1, 2, 3, 4, false, "synthetic scene", 832, 480, 4, 24, 21, value);
        var request = new MediaJobRequest { Type = "video" };
        draft.Apply(request);
        var carried = JsonSerializer.Deserialize<MediaJobRequest>(JsonSerializer.SerializeToUtf8Bytes(request));
        Assert.NotNull(carried);
        long first = MediaGenerationService.ResolveSeed(carried.Seed);
        long[] clips = ComfyWorkflowRunner.BuildVideoPlan("synthetic scene", first, VideoRenderBounds.MaximumClips).ClipSeeds;
        Assert.Equal(expected, clips[0]);
        Assert.Equal(checked(expected + (VideoRenderBounds.MaximumClips - 1)), clips[^1]);
        Assert.All(clips, entry => Assert.True(entry > 0));
        Assert.Equal(clips.Length, clips.Distinct().Count());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("+4")]
    [InlineData("4,2")]
    [InlineData("4.2")]
    [InlineData("12e3")]
    [InlineData("1 2")]
    [InlineData("١٢٣")]
    [InlineData("9223372036854775681")]
    [InlineData("9223372036854775807")]
    [InlineData("9223372036854775808")]
    public void Invalid_or_unsafe_continuation_seed_refuses(string text)
    {
        Assert.False(CreateVideoSeed.TryRead(text, out long seed));
        Assert.Equal(-1, seed);
    }

    [Fact]
    public void Core_plan_never_wraps_a_large_seed_into_a_negative_continuation()
    {
        Assert.Equal(long.MaxValue, Assert.Single(ComfyWorkflowRunner.BuildVideoPlan("scene", long.MaxValue, 1).ClipSeeds));
        Assert.Throws<OverflowException>(() => ComfyWorkflowRunner.BuildVideoPlan("scene", long.MaxValue, 2));
    }

    [Fact]
    public void Existing_view_discards_seed_edits_and_displays_only_the_returned_same_result_seed()
    {
        const string relative = "src/PaRuX.App/Views/CreateWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int parse = view.IndexOf("CreateVideoSeed.TryRead(_videoSeed.Text, out long videoSeed)", StringComparison.Ordinal);
        int operation = view.IndexOf("ticket = BeginOperation(hasPickedVideoReference", parse, StringComparison.Ordinal);
        int applied = view.IndexOf("draft.Apply(request)", parse, StringComparison.Ordinal);
        int save = view.IndexOf("string path = await SaveMediaAssetAsync(asset", operation, StringComparison.Ordinal);
        Assert.Contains("bool IsCurrent() => (continueInpaint ?? continueVideo ?? continueImage ?? continueReviewedEdit)?.Invoke() != false;", view);
        int guard = view.IndexOf("if (!IsCurrent()) { FinishOperation(ticket); return; }", save, StringComparison.Ordinal);
        int displayedSeed = view.IndexOf("mediaDetails[seedLabel] = asset.Seed.ToString", guard, StringComparison.Ordinal);
        Assert.True(parse > 0 && applied > parse && operation > applied && save > operation && guard > save && displayedSeed > guard);
        Assert.Contains("_videoSeed.TextChanged += (_, _) => ++_videoDraftRevision", view);
        Assert.Contains("videoAdvanced.Children.Add(_videoSeed)", view);
        Assert.Contains("if (type is (\"image\" or \"video\") && asset.Seed > 0)", view[guard..displayedSeed]);
        Assert.DoesNotContain("request.Seed", view[guard..displayedSeed]);
    }
}
