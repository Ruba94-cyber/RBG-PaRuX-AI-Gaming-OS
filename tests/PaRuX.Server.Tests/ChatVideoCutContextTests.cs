using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoCutContextTests
{
    [Theory]
    [InlineData(10000, "3", "7", true, 2000, 3000, 4000)]
    [InlineData(10000, "3", "7", false, 6000, 7000, 8000)]
    [InlineData(10000, "0", "7", true, 0, 0, 1000)]
    [InlineData(10000, "3", "10", false, 9000, 10000, 10000)]
    [InlineData(300, "0.050", "0.250", true, 0, 50, 300)]
    [InlineData(4470, "1", "4,469", false, 3469, 4469, 4470)]
    public void Cut_context_has_at_most_one_second_each_side_and_never_changes_clip_marks(
        int duration, string from, string to, bool start, int expectedStart, int cut, int expectedEnd)
    {
        var total = TimeSpan.FromMilliseconds(duration) + TimeSpan.FromTicks(7);
        var context = Assert.IsType<ChatVideoCutContext>(ChatVideoCutContext.Capture(total, from, to, start));
        Assert.Equal(total, context.Duration);
        Assert.Equal(ChatVideoRangePolicy.ResolveEdits(total, from, to), context.Marks);
        Assert.Equal(TimeSpan.FromMilliseconds(cut), context.Cut);
        Assert.Equal(new ChatVideoRange(TimeSpan.FromMilliseconds(expectedStart), TimeSpan.FromMilliseconds(expectedEnd)), context.Window);
        Assert.True(context.ContainsPlaybackPosition(context.Window.Start));
        Assert.False(context.ContainsPlaybackPosition(context.Window.Start - TimeSpan.FromTicks(1)));
        Assert.False(context.ContainsPlaybackPosition(context.Window.End));
        Assert.True(context.ContainsPlaybackPosition(context.Window.End - TimeSpan.FromTicks(1)));
    }

    [Theory]
    [InlineData(5000, "2", "2")]
    [InlineData(5000, "2", "1")]
    [InlineData(5000, "NaN", "1")]
    [InlineData(5000, "1", "7")]
    [InlineData(90, "0", "0.090")]
    public void Invalid_or_unavailable_actual_clip_marks_open_no_cut_context(int duration, string start, string end) =>
        Assert.Null(ChatVideoCutContext.Capture(TimeSpan.FromMilliseconds(duration), start, end, atStart: false));

    [Theory]
    [InlineData("exact", "pause seek play", true)]
    [InlineData("retired before", "", false)]
    [InlineData("duration getter failed", "", false)]
    [InlineData("same duration replacement after pause", "pause", false)]
    [InlineData("same duration replacement after seek", "pause seek", false)]
    [InlineData("changed duration after seek", "pause seek", false)]
    [InlineData("seek failed", "pause seek", false)]
    [InlineData("retired after play", "pause seek play", false)]
    public void Actual_decoder_ownership_and_timeline_are_checked_before_each_review_only_action(
        string scenario, string expected, bool success)
    {
        TimeSpan duration = TimeSpan.FromSeconds(9);
        var context = Assert.IsType<ChatVideoCutContext>(ChatVideoCutContext.Capture(duration, "2", "4", atStart: false));
        object reviewedPlayer = new(), player = reviewedPlayer;
        bool ownsVisit = scenario != "retired before";
        var calls = new List<string>();
        bool result = context.TryStart(() => ownsVisit && ReferenceEquals(reviewedPlayer, player),
            () => scenario == "duration getter failed" ? throw new InvalidOperationException() : duration,
            () =>
            {
                calls.Add("pause");
                if (scenario == "same duration replacement after pause") player = new();
            },
            position =>
            {
                calls.Add("seek");
                Assert.Equal(TimeSpan.FromSeconds(3), position);
                if (scenario == "same duration replacement after seek") player = new();
                if (scenario == "changed duration after seek") duration += TimeSpan.FromMilliseconds(1);
                if (scenario == "seek failed") throw new System.Runtime.InteropServices.COMException();
            },
            () =>
            {
                calls.Add("play");
                if (scenario == "retired after play") ownsVisit = false;
            });
        Assert.Equal(expected, string.Join(' ', calls));
        Assert.Equal(success, result);
        Assert.Equal(new ChatVideoRange(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)), context.Marks);
    }

    [Fact]
    public void Existing_play_and_clip_copy_remain_separate_from_finite_cut_context()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("Chat_VideoRange_ContextStartCut", view);
        Assert.Contains("Chat_VideoRange_ContextEndCut", view);
        int a = view.IndexOf("bool OwnsCutPlayer()", StringComparison.Ordinal);
        int b = view.IndexOf("play.Click += (_, _) =>", a, StringComparison.Ordinal);
        Assert.True(a >= 0 && b > a);
        string review = view[a..b];
        Assert.Contains("ReferenceEquals(video.MediaPlayer, player) && ReferenceEquals(player.Source, source)", review);
        Assert.Contains("startField.Text == reviewedStart && endField.Text == reviewedEnd", review);
        Assert.Contains("context.TryStart(Current, () => player.PlaybackSession.NaturalDuration", review);
        Assert.Contains("ContainsPlaybackPosition(player.PlaybackSession.Position)", review);
        Assert.Contains("StopCutContext();", review);
        Assert.DoesNotContain("SetRangeMarks", review);
        Assert.DoesNotContain("IsPrimaryButtonEnabled", review);
        Assert.DoesNotContain("CaptureReviewedClipRequest", review);
        Assert.Contains("ObserveCutContext();", view);
        Assert.Contains("playingCutContext = null;\n                    player.Pause();", view.Replace("\r\n", "\n"));
    }
}
