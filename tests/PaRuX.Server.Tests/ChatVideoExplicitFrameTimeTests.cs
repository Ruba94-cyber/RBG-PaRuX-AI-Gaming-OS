using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoExplicitFrameTimeTests
{
    [Theory]
    [InlineData("1.234")]
    [InlineData("1,234")]
    public void Explicit_frame_mark_is_exact_and_independent_from_the_playhead_and_clip_bounds(string mark)
    {
        TimeSpan duration = TimeSpan.FromSeconds(10);
        var clip = ChatVideoRangePolicy.ResolveEdits(duration, "3", "7");
        var atStart = ChatVideoRangePolicy.ResolveFrameAtMark(duration, TimeSpan.Zero, mark, 1920, 1080);
        var atEnd = ChatVideoRangePolicy.ResolveFrameAtMark(duration, duration, mark, 1920, 1080);
        Assert.Equal(atStart, atEnd);
        Assert.Equal(TimeSpan.FromMilliseconds(1234), atEnd!.Value.Position);
        Assert.True(ChatVideoRangePolicy.MatchesFrameTimeline(atEnd.Value, duration));
        Assert.Equal(new ChatVideoRange(TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(7)), clip);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData(" ")]
    [InlineData("1.2345")]
    [InlineData("10")]
    [InlineData("10.001")]
    public void Invalid_explicit_time_never_falls_back_to_the_current_frame(string mark)
    {
        Assert.Null(ChatVideoRangePolicy.ResolveFrameAtMark(
            TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1), mark, 720, 1280));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void An_omitted_time_preserves_the_original_playhead_behavior(string? mark)
    {
        TimeSpan duration = TimeSpan.FromSeconds(10), playhead = TimeSpan.FromSeconds(3.2);
        Assert.Equal(ChatVideoRangePolicy.ResolveFrame(duration, playhead, 720, 1280),
            ChatVideoRangePolicy.ResolveFrameAtMark(duration, playhead, mark, 720, 1280));
        Assert.Null(ChatVideoRangePolicy.ResolveFrameAtMark(duration, duration, mark, 720, 1280));
    }
}
