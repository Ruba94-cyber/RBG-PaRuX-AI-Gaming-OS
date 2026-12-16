using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoExplicitFrameTimeTests
{
    [Theory]
    [InlineData(true, "1,234", "1.234", "7,800")]
    [InlineData(false, "6.123", "3,200", "6.123")]
    public void Frame_time_becomes_only_the_chosen_boundary_and_undo_preserves_both_prior_strings(
        bool start, string frame, string expectedStart, string expectedEnd)
    {
        TimeSpan duration = TimeSpan.FromSeconds(10);
        var proposal = ChatVideoRangePolicy.ResolveFrameAsClipBoundary(duration, frame, "3,200", "7,800", start);
        Assert.Equal((expectedStart, expectedEnd), proposal);
        var undo = ChatVideoCalculatedMarksUndo.Capture(duration, "3,200", "7,800", expectedStart, expectedEnd);
        Assert.Equal(("3,200", "7,800"), undo?.Restore(duration, expectedStart, expectedEnd));
    }

    [Theory]
    [InlineData(true, "1.2345", "3", "7")]
    [InlineData(true, "7", "3", "7")]
    [InlineData(true, "6.950", "3", "7")]
    [InlineData(false, "3.020", "3", "7")]
    [InlineData(false, "10.000", "3", "7")]
    [InlineData(false, "5", "", "7")]
    [InlineData(true, "  ", "3", "7")]
    [InlineData(true, "3,000", "3", "7")]
    public void An_invalid_or_unchanged_frame_boundary_has_no_proposal(bool start, string frame, string first, string last)
    {
        Assert.Null(ChatVideoRangePolicy.ResolveFrameAsClipBoundary(TimeSpan.FromSeconds(10), frame, first, last, start));
    }

    [Fact]
    public void Frame_boundary_controls_use_the_exact_reviewed_timeline_and_only_set_marks()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = view.IndexOf("void MarkBoundaryFromFrame(bool start)", StringComparison.Ordinal);
        int end = view.IndexOf("centerSelection.Click +=", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string section = view[begin..end];
        Assert.Contains("!OwnsCalculatedMarks()", section);
        Assert.Contains("oldEnd != endField.Text || frame != frameField.Text", section);
        Assert.Contains("ChatVideoCalculatedMarksUndo.Capture(reviewedDuration,", section);
        Assert.Contains("SetRangeFields(exact.Start, exact.End);", section);
        Assert.DoesNotContain("SeekToPosition", section);
        Assert.DoesNotContain("Save", section);
        Assert.Contains("setStartFromFrame.IsEnabled = setEndFromFrame.IsEnabled = false;", view);
    }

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
