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
}
