using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoShiftSelectionTests
{
    private static TimeSpan Ms(int value) => TimeSpan.FromMilliseconds(value);

    [Theory]
    [InlineData("-0,250", 750, 1151)]
    [InlineData("+1.5", 2500, 2901)]
    [InlineData(".250", -1, -1)]
    [InlineData("0.001", 1001, 1402)]
    [InlineData("-1", 0, 401)]
    [InlineData("4.599", 5599, 6000)]
    [InlineData("-1.001", -1, -1)]
    [InlineData("4.600", -1, -1)]
    [InlineData("-", -1, -1)]
    [InlineData("++1", -1, -1)]
    [InlineData("0.000", -1, -1)]
    [InlineData("1.2345", -1, -1)]
    [InlineData("−1", -1, -1)]
    [InlineData(" 1.0", -1, -1)]
    [InlineData("7,200.0", -1, -1)]
    public void Moves_the_exact_valid_range_or_refuses_without_clamping(string offset, int start, int end)
    {
        ChatVideoRange original = new(Ms(1000), Ms(1401));
        var shifted = ChatVideoRangePolicy.ShiftSelection(Ms(6000), original, offset);
        if (start < 0)
            Assert.Null(shifted);
        else
        {
            Assert.Equal(new ChatVideoRange(Ms(start), Ms(end)), shifted);
            Assert.Equal(original.Length, shifted!.Value.Length);
        }
        Assert.Equal(new ChatVideoRange(Ms(1000), Ms(1401)), original);
    }

    [Fact]
    public void Refuses_unreviewed_or_submillisecond_current_marks_even_if_the_proposed_pair_would_fit()
    {
        Assert.Null(ChatVideoRangePolicy.ShiftSelection(Ms(6000), null, "1"));
        Assert.Null(ChatVideoRangePolicy.ShiftSelection(Ms(6000), new(Ms(-1), Ms(200)), "1"));
        Assert.Null(ChatVideoRangePolicy.ShiftSelection(Ms(6000),
            new(Ms(1000) + TimeSpan.FromTicks(1), Ms(1401)), "1"));
        Assert.Null(ChatVideoRangePolicy.ShiftSelection(TimeSpan.MaxValue, new(Ms(1000), Ms(1401)), "1"));
    }

    [Fact]
    public void Existing_calculated_marks_undo_restores_the_original_decimal_text_after_shift()
    {
        var duration = Ms(6000);
        const string start = "1,0", end = "1.401";
        var shifted = ChatVideoRangePolicy.ShiftSelection(duration, ChatVideoRangePolicy.ResolveEdits(duration, start, end), "+1.5")!.Value;
        string afterStart = ChatVideoRangePolicy.FormatMark(shifted.Start);
        string afterEnd = ChatVideoRangePolicy.FormatMark(shifted.End);
        var undo = ChatVideoCalculatedMarksUndo.Capture(duration, start, end, afterStart, afterEnd);
        Assert.Equal((start, end), undo?.Restore(duration, afterStart, afterEnd));
        Assert.Null(undo?.Restore(duration, "2,500", afterEnd)); // Different text is not the previous admitted calculation.
    }

    [Fact]
    public void Shift_is_wired_to_the_current_contextual_preview_and_never_acts_as_save_or_seek()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ChatView.VideoRange.cs"));
        Assert.Contains("Chat_VideoRange_ShiftSeconds", source);
        Assert.Contains("Chat_VideoRange_ShiftSelection", source);
        var start = source.IndexOf("shiftSelection.Click +=", StringComparison.Ordinal);
        var end = source.IndexOf("bool OwnsCalculatedMarks()", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var action = source[start..end];
        Assert.Contains("ReadShiftProposal() is not { } shifted", action);
        Assert.Contains("!PrepareCalculatedRange(shifted)", action);
        Assert.Contains("SetRangeMarks(shifted)", action);
        Assert.Contains("!OwnsSeekControls()", action);
        Assert.Contains("!OwnsCalculatedMarks()", action);
        Assert.DoesNotContain("Save", action);
        Assert.DoesNotContain("SeekToPosition", action);
    }
}
