using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StoryFadeJoinTests
{
    [Fact]
    public void UsesFourExistingFramesOnTheSelectedSidesOnly()
    {
        Assert.Equal("fade=t=out:s=7:n=4:color=black", StoryClipAssembler.BuildFadeJoinFilter(12, false, true));
        Assert.Equal("fade=t=in:s=0:n=4:color=black", StoryClipAssembler.BuildFadeJoinFilter(12, true, false));
        Assert.Equal("fade=t=in:s=0:n=4:color=black,fade=t=out:s=4:n=4:color=black",
            StoryClipAssembler.BuildFadeJoinFilter(9, true, true));
    }

    [Theory]
    [InlineData(4, true, false)]
    [InlineData(4, false, true)]
    [InlineData(8, true, true)]
    [InlineData(12, false, false)]
    public void RefusesShortOrInapplicableScenesRatherThanOverlappingEffects(int frames, bool fadeIn, bool fadeOut) =>
        Assert.Throws<StoryFadeJoinTooShortException>(() => StoryClipAssembler.BuildFadeJoinFilter(frames,fadeIn,fadeOut));
}
