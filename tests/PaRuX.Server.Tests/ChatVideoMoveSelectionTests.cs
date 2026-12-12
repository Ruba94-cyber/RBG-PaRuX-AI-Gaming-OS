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
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(actual, removeAudio: false));
        Assert.NotNull(ChatVideoRangePolicy.ResolveClipRequest(ChatVideoRangePolicy.ResolveWholeTimeline(Ms(300)),
            removeAudio: false));
    }

    [Fact]
    public void Whole_video_control_is_review_only_and_checks_the_current_view()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.VideoRange.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        Assert.Contains("wholeVideo.Click += (_, _) =>", view);
        string handler = view.Split("wholeVideo.Click += (_, _) =>", StringSplitOptions.None)[1]
            .Split("moveSelection.Click +=", StringSplitOptions.None)[0];
        Assert.Contains("GamingManager.Current.IsActive || !StillInChat()", handler);
        Assert.Contains("!wholeVideo.IsEnabled", handler);
        Assert.Contains("SetRangeMarks(range);", handler);
        Assert.DoesNotContain("Export", handler);
        Assert.DoesNotContain("PlaybackSession", handler);
    }
}
