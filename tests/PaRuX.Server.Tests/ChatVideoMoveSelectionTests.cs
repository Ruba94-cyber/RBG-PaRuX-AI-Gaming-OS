using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoMoveSelectionTests
{
    private static TimeSpan Ms(int value) => TimeSpan.FromMilliseconds(value);

    [Fact]
    public void Moves_both_marks_preserving_exact_length_at_existing_mark_precision()
    {
        ChatVideoRange original = new(Ms(31), Ms(432));
        var target = Ms(4901) + TimeSpan.FromTicks(9999);
        var moved = ChatVideoRangePolicy.MoveSelectionToPlayhead(Ms(6000), original, target);
        Assert.Equal(new ChatVideoRange(Ms(4901), Ms(5302)), moved);
        Assert.Equal(original.Length, moved!.Value.Length);
        Assert.Equal(new ChatVideoRange(Ms(31), Ms(432)), original);
    }

    [Fact]
    public void Accepts_exact_end_but_refuses_a_one_millisecond_overrun()
    {
        var original = new ChatVideoRange(Ms(0), Ms(401));
        Assert.Equal(new ChatVideoRange(Ms(5599), Ms(6000)),
            ChatVideoRangePolicy.MoveSelectionToPlayhead(Ms(6000), original, Ms(5599)));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionToPlayhead(Ms(6000), original, Ms(5600)));
    }

    [Fact]
    public void Invalid_playhead_selection_and_submillisecond_marks_are_not_changed()
    {
        var original = new ChatVideoRange(Ms(0), Ms(401));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionToPlayhead(Ms(6000), original, TimeSpan.FromTicks(-1)));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionToPlayhead(Ms(6000), original, Ms(6000)));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionToPlayhead(Ms(6000), null, Ms(200)));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionToPlayhead(Ms(6000), new(Ms(9000), Ms(9401)), Ms(200)));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionToPlayhead(Ms(6000),
            original with { Start = TimeSpan.FromTicks(1) }, Ms(100)));
    }

    [Theory]
    [InlineData(800, 399)]
    [InlineData(401, 0)]
    [InlineData(6000, 5599)]
    public void Aligning_the_end_keeps_the_exact_duration_at_either_timeline_boundary(int end, int start)
    {
        var original = new ChatVideoRange(Ms(1200), Ms(1601));
        Assert.Equal(new ChatVideoRange(Ms(start), Ms(end)),
            ChatVideoRangePolicy.MoveSelectionEndToPlayhead(Ms(6000), original, Ms(end)));
    }

    [Fact]
    public void End_alignment_uses_display_precision_and_refuses_partial_or_invalid_moves()
    {
        var original = new ChatVideoRange(Ms(1200), Ms(1601));
        Assert.Equal(new ChatVideoRange(Ms(399), Ms(800)),
            ChatVideoRangePolicy.MoveSelectionEndToPlayhead(Ms(6000), original, Ms(800) + TimeSpan.FromTicks(9999)));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionEndToPlayhead(Ms(6000), original, Ms(400) + TimeSpan.FromTicks(9999)));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionEndToPlayhead(Ms(6000), original, Ms(6000) + TimeSpan.FromTicks(1)));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionEndToPlayhead(Ms(6000), original, TimeSpan.MinValue));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionEndToPlayhead(Ms(6000), null, Ms(800)));
        Assert.Null(ChatVideoRangePolicy.MoveSelectionEndToPlayhead(Ms(6000),
            original with { Start = original.Start + TimeSpan.FromTicks(1) }, Ms(800)));
    }

    [Theory]
    [InlineData(100, 0)]
    [InlineData(1234, 9999)]
    [InlineData(7200000, 0)]
    public void Whole_video_selection_uses_the_largest_representable_endpoint(int milliseconds, int extraTicks)
    {
        TimeSpan duration = Ms(milliseconds) + TimeSpan.FromTicks(extraTicks);
        var selected = ChatVideoRangePolicy.ResolveWholeTimeline(duration);
        Assert.Equal(new ChatVideoRange(TimeSpan.Zero, Ms(milliseconds)), selected);
        Assert.Equal(selected, ChatVideoRangePolicy.ResolveEdits(duration,
            ChatVideoRangePolicy.FormatMark(selected!.Value.Start), ChatVideoRangePolicy.FormatMark(selected!.Value.End)));
    }

    [Theory]
    [InlineData(0, 100, 50)]
    [InlineData(300, 450, 375)]
    [InlineData(5901, 6000, -1)]
    [InlineData(5900, 6000, 5950)]
    [InlineData(-1, 450, -1)]
    [InlineData(5900, 6001, -1)]
    public void Preview_midpoint_requires_an_exact_valid_selection(int start, int end, int expected)
    {
        var selection = new ChatVideoRange(Ms(start), Ms(end));
        Assert.Equal(expected < 0 ? (TimeSpan?)null : Ms(expected),
            ChatVideoRangePolicy.ResolveSelectionMidpoint(Ms(6000), selection));
    }

    [Fact]
    public void Preview_midpoint_preserves_half_millisecond_precision_and_rejects_missing_duration()
    {
        var selection = new ChatVideoRange(Ms(300), Ms(401));
        Assert.Equal(Ms(350) + TimeSpan.FromTicks(5000),
            ChatVideoRangePolicy.ResolveSelectionMidpoint(Ms(1000), selection));
        Assert.Null(ChatVideoRangePolicy.ResolveSelectionMidpoint(Ms(1000), null));
        Assert.Null(ChatVideoRangePolicy.ResolveSelectionMidpoint(TimeSpan.MaxValue, selection));
    }

    [Fact]
    public void Whole_video_selection_does_not_override_duration_or_clip_export_limits()
    {
        Assert.Null(ChatVideoRangePolicy.ResolveWholeTimeline(Ms(100) - TimeSpan.FromTicks(1)));
        Assert.Null(ChatVideoRangePolicy.ResolveWholeTimeline(TimeSpan.FromHours(2) + TimeSpan.FromTicks(1)));
        var actual = ChatVideoRangePolicy.ResolveWholeTimeline(TimeSpan.FromMinutes(3));
        Assert.NotNull(actual);
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(TimeSpan.FromMinutes(3), actual, removeAudio: false));
        Assert.NotNull(ChatVideoRangePolicy.ResolveClipRequest(Ms(300), ChatVideoRangePolicy.ResolveWholeTimeline(Ms(300)),
            removeAudio: false));
    }

    [Theory]
    [InlineData(400, "1,500", 1300, 1700)]
    [InlineData(401, "1.5", 1299, 1700)]
    [InlineData(401, "0.200", 0, 401)]
    [InlineData(401, "5.800", 5599, 6000)]
    public void Frame_centering_preserves_length_with_only_the_nearest_visible_millisecond_marks(
        int length, string mark, int expectedStart, int expectedEnd)
    {
        var original = new ChatVideoRange(Ms(3000), Ms(3000 + length));
        var centered = ChatVideoRangePolicy.CenterSelectionOnFrameMark(Ms(6000), original, mark);
        Assert.Equal(new ChatVideoRange(Ms(expectedStart), Ms(expectedEnd)), centered);
        Assert.Equal(original.Length, centered!.Value.Length);
        Assert.Equal(centered, ChatVideoRangePolicy.ResolveEdits(Ms(6000),
            ChatVideoRangePolicy.FormatMark(centered.Value.Start), ChatVideoRangePolicy.FormatMark(centered.Value.End)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" 1.5")]
    [InlineData("1.2345")]
    [InlineData("0.199")]
    [InlineData("5.801")]
    [InlineData("6")]
    public void Invalid_frame_or_unfittable_full_selection_has_no_new_marks(string? mark)
    {
        var original = new ChatVideoRange(Ms(3000), Ms(3401));
        Assert.Null(ChatVideoRangePolicy.CenterSelectionOnFrameMark(Ms(6000), original, mark));
    }

    [Fact]
    public void Centering_requires_a_valid_exact_selection_and_keeps_long_ranges_preview_only()
    {
        Assert.Null(ChatVideoRangePolicy.CenterSelectionOnFrameMark(Ms(6000), null, "2"));
        Assert.Null(ChatVideoRangePolicy.CenterSelectionOnFrameMark(Ms(6000), new(Ms(3000), Ms(6100)), "2"));
        Assert.Null(ChatVideoRangePolicy.CenterSelectionOnFrameMark(Ms(6000),
            new(Ms(3000) + TimeSpan.FromTicks(1), Ms(3400)), "2"));
        var centered = ChatVideoRangePolicy.CenterSelectionOnFrameMark(TimeSpan.FromMinutes(6),
            new(TimeSpan.Zero, TimeSpan.FromMinutes(3)), "180");
        Assert.Equal(new ChatVideoRange(TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(270)), centered);
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(TimeSpan.FromMinutes(10), centered, removeAudio: false));
    }

    [Theory]
    [InlineData(1500, 0, 400, 1300, 1700)]
    [InlineData(1500, 9999, 401, 1299, 1700)]
    [InlineData(200, 9999, 401, 0, 401)]
    [InlineData(5800, 0, 401, 5599, 6000)]
    public void Playhead_centering_preserves_length_using_the_displayed_position(int milliseconds, int ticks,
        int length, int start, int end)
    {
        var original = new ChatVideoRange(Ms(3000), Ms(3000 + length));
        var moved = CenterPlayhead(Ms(6000), original, Ms(milliseconds) + TimeSpan.FromTicks(ticks));
        Assert.Equal(new ChatVideoRange(Ms(start), Ms(end)), moved);
        Assert.Equal(original.Length, moved!.Value.Length);
    }

    [Fact]
    public void Playhead_centering_refuses_unfittable_or_unreviewable_positions()
    {
        var original = new ChatVideoRange(Ms(3000), Ms(3401));
        foreach (var target in new[] { TimeSpan.FromTicks(-1), Ms(199), Ms(5801), Ms(6000), TimeSpan.MaxValue })
            Assert.Null(CenterPlayhead(Ms(6000), original, target));
        Assert.Null(CenterPlayhead(Ms(6000), null, Ms(2000)));
        Assert.Null(CenterPlayhead(Ms(6000), original with { Start = Ms(3000) + TimeSpan.FromTicks(1) }, Ms(2000)));
        Assert.Null(CenterPlayhead(TimeSpan.MaxValue, original, Ms(2000)));
    }

    private static ChatVideoRange? CenterPlayhead(TimeSpan duration, ChatVideoRange? selected, TimeSpan playhead) =>
        ChatVideoRangePolicy.CenterSelectionOnPlayhead(duration, selected, playhead);

    [Fact]
    public void Playhead_centering_uses_the_owned_review_and_does_not_change_the_frame_marker_or_save()
    {
        string view = ReadViewSource();
        Assert.Contains("content.Children.Add(moveSelectionMiddle);", view);
        Assert.Contains("moveSelectionMiddle.Click += (_, _) => AlignSelectionToPlayhead(moveSelectionMiddle, ChatVideoRangePolicy.CenterSelectionOnPlayhead);", view);
        int start = view.IndexOf("void AlignSelectionToPlayhead", StringComparison.Ordinal);
        string handler = view[start..view.IndexOf("shiftSeconds.TextChanged", start, StringComparison.Ordinal)];
        Assert.Contains("OwnsSeekControls() && action.IsEnabled", handler);
        Assert.Contains("ReadReviewedPlayhead(reviewedDuration, Current)", handler);
        Assert.Contains("!Current() || !PrepareCalculatedRange(moved) || !Current()", handler);
        Assert.Contains("SetRangeMarks(moved);", handler);
        Assert.DoesNotContain("frameField", handler);
        Assert.DoesNotContain("Export", handler);
        Assert.DoesNotContain("SeekToPosition", handler);
    }

    [Fact]
    public void Frame_centering_control_updates_both_marks_without_seeking_or_saving()
    {
        string view = ReadViewSource();
        Assert.Contains("centerSelection.Click += (_, _) =>", view);
        string handler = view.Split("centerSelection.Click += (_, _) =>", StringSplitOptions.None)[1]
            .Split("aroundStart.Click +=", StringSplitOptions.None)[0];
        Assert.Contains("GamingManager.Current.IsActive || !StillInChat()", handler);
        Assert.Contains("!centerSelection.IsEnabled", handler);
        Assert.Contains("CenterSelectionOnFrameMark(duration, ReadRange(), frameField.Text)", handler);
        Assert.Contains("SetRangeMarks(centered);", handler);
        Assert.DoesNotContain("Export", handler);
        Assert.DoesNotContain("PlaybackSession", handler);
        Assert.DoesNotContain("SeekToPosition", handler);
    }

    [Fact]
    public void Whole_video_control_is_review_only_and_checks_the_current_view()
    {
        string view = ReadViewSource();
        Assert.Contains("wholeVideo.Click += (_, _) =>", view);
        string handler = view.Split("wholeVideo.Click += (_, _) =>", StringSplitOptions.None)[1]
            .Split("moveSelection.Click +=", StringSplitOptions.None)[0];
        Assert.Contains("GamingManager.Current.IsActive || !StillInChat()", handler);
        Assert.Contains("!wholeVideo.IsEnabled", handler);
        Assert.Contains("SetRangeMarks(range);", handler);
        Assert.DoesNotContain("Export", handler);
        Assert.DoesNotContain("PlaybackSession", handler);
    }

    private static string ReadViewSource()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        return File.ReadAllText(Path.Combine(directory.FullName, relative));
    }
}
