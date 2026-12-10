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
        Assert.Null(ChatVideoRangePolicy.ResolveClipRequest(range, removeAudio: false));
    }
}
