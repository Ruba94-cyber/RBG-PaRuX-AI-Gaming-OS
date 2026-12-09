using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageViewerPolicyTests
{
    private sealed record ImageEntry(string Id, string Path);

    [Fact]
    public void Initial_image_is_exact_or_never_replaced_by_the_first_other_image()
    {
        ImageEntry first = new("first", "first.png");
        ImageEntry wanted = new("wanted", "wanted.png");
        int Find(ImageEntry[] images) => ChatImageViewerPolicy.FindInitial(images, wanted, x => x.Id, x => x.Path);
        Assert.Equal(1, Find([first, wanted]));
        Assert.Equal(-1, Find([first]));
        Assert.Equal(-1, Find([first, wanted with { Path = "different.png" }]));
        Assert.Equal(-1, Find([first, wanted, wanted with { }]));
    }

    [Theory]
    [InlineData(420, 480, 2, 2, 370, 200)]
    [InlineData(800, 720, 4, 3, 610, 440)]
    [InlineData(1400, 900, 4, 3, 680, 510)]
    public void Layout_prefers_fewer_columns_and_bounds_the_visible_picture_on_small_windows(
        double width, double height, int navigationColumns, int fileColumns, double panelHeight, double viewportHeight)
    {
        Assert.Equal((navigationColumns, fileColumns, panelHeight, viewportHeight),
            ChatImageViewerPolicy.Measure(width, height));
    }
}
