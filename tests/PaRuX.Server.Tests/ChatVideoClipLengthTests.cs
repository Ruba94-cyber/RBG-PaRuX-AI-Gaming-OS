using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoClipLengthTests
{
    [Theory]
    [InlineData("1,234","2.345",3579)]
    [InlineData("0.001","0.100",101)]
    [InlineData("9.899","0.101",10000)]
    public void Start_and_length_produce_the_exact_existing_end_mark(string start, string length, int endMilliseconds)
    {
        TimeSpan duration = TimeSpan.FromSeconds(10);
        var range = ChatVideoRangePolicy.ResolveFromStartAndLength(duration, start, length);
        Assert.Equal(TimeSpan.FromMilliseconds(endMilliseconds), range?.End);
        Assert.Equal(ChatVideoRangePolicy.ParseMark(length), range?.Length);
        Assert.Equal(range, ChatVideoRangePolicy.ResolveEdits(duration, start, ChatVideoRangePolicy.FormatMark(range!.Value.End)));
    }

    [Theory]
    [InlineData("1","0")]
    [InlineData("1","0.099")]
    [InlineData("9.9","0.101")]
    [InlineData("","1.5")]
    [InlineData("1","1.1234")]
    [InlineData("1","")]
    public void Invalid_or_beyond_source_length_does_not_create_a_truncated_selection(string start, string length) =>
        Assert.Null(ChatVideoRangePolicy.ResolveFromStartAndLength(TimeSpan.FromSeconds(10), start, length));

    [Fact]
    public void Setting_a_length_does_not_bypass_the_separate_export_budget()
    {
        var range = ChatVideoRangePolicy.ResolveFromStartAndLength(TimeSpan.FromMinutes(3), "0", "121");
        Assert.NotNull(range);
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(TimeSpan.FromMinutes(3), range, removeAudio: false));
    }

    [Theory]
    [InlineData("3.579", "2,345", 1234)]
    [InlineData("0.100", "0.100", 0)]
    [InlineData("10", "0.101", 9899)]
    public void End_and_length_preserve_the_exact_end_including_the_source_boundary(
        string end, string length, int startMilliseconds)
    {
        TimeSpan duration = TimeSpan.FromSeconds(10);
        var range = ChatVideoRangePolicy.ResolveFromEndAndLength(duration, end, length);
        Assert.Equal(TimeSpan.FromMilliseconds(startMilliseconds), range?.Start);
        Assert.Equal(ChatVideoRangePolicy.ParseMark(end), range?.End);
        Assert.Equal(ChatVideoRangePolicy.ParseMark(length), range?.Length);
        Assert.Equal(range, ChatVideoRangePolicy.ResolveEdits(duration, ChatVideoRangePolicy.FormatMark(range!.Value.Start), end));
    }

    [Theory]
    [InlineData("1", "1.001")]
    [InlineData("10.001", "0.1")]
    [InlineData("0.099", "0.099")]
    [InlineData("1", "0")]
    [InlineData("1", "0.1001")]
    [InlineData("", "0.1")]
    public void End_anchored_length_refuses_invalid_or_underflow_without_clamping(string end, string length) =>
        Assert.Null(ChatVideoRangePolicy.ResolveFromEndAndLength(TimeSpan.FromSeconds(10), end, length));

    [Fact]
    public void End_anchored_selection_still_requires_separate_export_budget()
    {
        var range = ChatVideoRangePolicy.ResolveFromEndAndLength(TimeSpan.FromMinutes(3), "180", "121");
        Assert.NotNull(range);
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(TimeSpan.FromMinutes(3), range, removeAudio: false));
    }

}
