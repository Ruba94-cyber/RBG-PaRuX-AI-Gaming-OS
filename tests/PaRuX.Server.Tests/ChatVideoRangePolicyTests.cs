using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatVideoRangePolicyTests
{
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
}
