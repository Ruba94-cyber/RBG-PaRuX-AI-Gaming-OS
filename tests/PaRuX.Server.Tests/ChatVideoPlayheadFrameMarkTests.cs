using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoPlayheadFrameMarkTests
{
    [Theory]
    [InlineData(20_000_000, 0, "0.000")]
    [InlineData(20_000_000, 12_345_679, "1.234")]
    [InlineData(20_000_000, 19_999_999, "1.999")]
    [InlineData(20_000_001, 20_000_000, "2.000")]
    [InlineData(20_000_001, 20_000_001, null)]
    [InlineData(20_000_000, 20_000_001, null)]
    [InlineData(20_000_000, -1, null)]
    [InlineData(999_999, 1, null)]
    [InlineData(72_000_000_000, 71_999_999_999, "7199.999")]
    [InlineData(72_000_000_001, 0, null)]
    public void Playhead_is_rounded_down_but_exact_EOF_is_never_an_explicit_frame_mark(
        long durationTicks, long positionTicks, string? expected)
    {
        TimeSpan duration = TimeSpan.FromTicks(durationTicks);
        TimeSpan playhead = TimeSpan.FromTicks(positionTicks);
        string? mark = ChatVideoRangePolicy.FrameMarkAtPlayhead(duration, playhead);
        Assert.Equal(expected, mark);
        if (mark is not null)
        {
            var target = Assert.IsType<TimeSpan>(ChatVideoRangePolicy.ResolveFramePreviewPosition(duration, mark));
            Assert.InRange(playhead.Ticks - target.Ticks, 0, TimeSpan.TicksPerMillisecond - 1);
            Assert.Equal(target, ChatVideoRangePolicy.ResolveFrameAtMark(duration, TimeSpan.Zero, mark, 1280, 720)!.Value.Position);
        }
    }

    [Fact]
    public void Mark_current_frame_does_not_change_clip_marks_or_start_media_work()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("markFrame.Click += (_, _) => MarkCurrentFrame();", source);
        int start = source.IndexOf("void MarkCurrentFrame()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string mark = source[start..source.IndexOf("previewFrame.Click", start, StringComparison.Ordinal)];
        Assert.Contains("OwnsSeekControls()", mark);
        Assert.Contains("frameField.Text == previous", mark);
        Assert.Contains("ReadReviewedPlayhead(reviewedDuration, Current)", mark);
        Assert.Contains("() => playback.NaturalDuration, () => playback.Position", source);
        Assert.Contains("frameField.Text = mark;", mark);
        Assert.DoesNotContain("SetRange", mark);
        Assert.DoesNotContain("SeekToPosition", mark);
        Assert.DoesNotContain("player.Play()", mark);
        Assert.DoesNotContain("Export", mark);
    }
}
