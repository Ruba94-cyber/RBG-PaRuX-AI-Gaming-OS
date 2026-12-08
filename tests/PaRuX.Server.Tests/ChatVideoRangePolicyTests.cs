using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoRangePolicyTests
{
    [Theory]
    [InlineData(@"D:\fixtures\scene.mp4", true)]
    [InlineData("D:/fixtures/scene.MP4", true)]
    [InlineData("scene.mp4", false)]
    [InlineData("/fixtures/scene.mp4", false)]
    [InlineData(@"D:scene.mp4", false)]
    [InlineData(@"D:\fixtures\scene.webm", false)]
    [InlineData(@"\\fileserver\media\scene.mp4", false)]
    public void Direct_preview_requires_an_ordinary_local_mp4_path(string path, bool admitted) =>
        Assert.Equal(admitted, ChatVideoRangePolicy.IsOrdinaryWindowsMp4Path(path));

    [Fact]
    public void The_selection_ends_at_the_mark_and_uses_actual_duration()
    {
        var selection = ChatVideoRangePolicy.Resolve(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1.25), TimeSpan.FromSeconds(3.75));
        Assert.NotNull(selection);
        Assert.Equal(TimeSpan.FromSeconds(2.5), selection.Value.Length);
        Assert.False(selection.Value.HasEnded(TimeSpan.FromSeconds(3.749)));
        Assert.True(selection.Value.HasEnded(TimeSpan.FromSeconds(3.75)));
    }

    [Fact]
    public void Export_has_a_separate_budget_and_checks_the_actual_rendered_duration()
    {
        var shortRange = new ChatVideoRange(TimeSpan.FromSeconds(1.25), TimeSpan.FromSeconds(3.75));
        Assert.True(ChatVideoRangePolicy.CanExport(shortRange));
        Assert.True(ChatVideoRangePolicy.DurationMatches(shortRange, TimeSpan.FromSeconds(2.5)));
        Assert.True(ChatVideoRangePolicy.DurationMatches(shortRange, TimeSpan.FromSeconds(2.6)));
        Assert.False(ChatVideoRangePolicy.DurationMatches(shortRange, TimeSpan.FromSeconds(2.8)));
        Assert.False(ChatVideoRangePolicy.DurationMatches(shortRange, TimeSpan.Zero));
        Assert.False(ChatVideoRangePolicy.CanExport(new(TimeSpan.Zero, TimeSpan.FromSeconds(121))));
        Assert.False(ChatVideoRangePolicy.CanExport(new(TimeSpan.Zero, TimeSpan.FromMilliseconds(200))));
    }

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(8, -1, 2)]
    [InlineData(8, 2, 1)]
    [InlineData(8, 1, 9)]
    [InlineData(8, 1, 1.01)]
    public void Unavailable_reversed_or_outside_ranges_are_never_played(double duration, double from, double to) =>
        Assert.Null(ChatVideoRangePolicy.Resolve(TimeSpan.FromSeconds(duration), TimeSpan.FromSeconds(from), TimeSpan.FromSeconds(to)));
    [Theory]
    [InlineData("0", 0)]
    [InlineData("1.253", 1253)]
    [InlineData("1,253", 1253)]
    [InlineData("10.2", 10200)]
    [InlineData("7200,000", 7200000)]
    public void Typed_and_captured_marks_preserve_exact_milliseconds(string value, int milliseconds)
    {
        TimeSpan expected = TimeSpan.FromMilliseconds(milliseconds);
        Assert.Equal(expected, ChatVideoRangePolicy.ParseMark(value));
        Assert.Equal(expected, ChatVideoRangePolicy.ParseMark(ChatVideoRangePolicy.FormatMark(expected)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1,")]
    [InlineData(".2")]
    [InlineData("1.2345")]
    [InlineData("1,2.3")]
    [InlineData("1e2")]
    [InlineData("+1")]
    [InlineData("-0")]
    [InlineData(" 1")]
    [InlineData("7200.001")]
    [InlineData("123456789")]
    public void Invalid_or_oversized_typed_marks_are_refused_instead_of_truncated(string value) =>
        Assert.Null(ChatVideoRangePolicy.ParseMark(value));

    [Fact]
    public void An_invalid_replacement_does_not_keep_the_previous_valid_selection()
    {
        var duration = TimeSpan.FromSeconds(4);
        var range = ChatVideoRangePolicy.ResolveEdits(duration, "1,325", "2.123");
        Assert.NotNull(range);
        Assert.Equal(TimeSpan.FromMilliseconds(798), range.Value.Length);
        Assert.True(ChatVideoRangePolicy.CanExport(range.Value));
        Assert.Null(ChatVideoRangePolicy.ResolveEdits(duration, "1,325", "2."));
        Assert.Null(ChatVideoRangePolicy.ResolveEdits(duration, "1,325", "4.001"));
    }

}
