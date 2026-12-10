using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageCropMoveTests
{
    [Theory]
    [InlineData(5, 5, 10, 7, 40, 9)]
    [InlineData(10, 7, 5, 5, 0, 0)]
    [InlineData(5, 5, 100000, -100000, 60, 0)]
    public void Drag_uses_source_pixel_offsets_from_the_existing_rectangle_without_resizing(
        double x0, double y0, double x1, double y1, int x, int y)
    {
        Assert.Equal(new ChatImageCropBounds(x, y, 40, 21),
            ChatImageCropGeometry.MoveFromPreview(100, 30, 25, 10, new(20, 6, 40, 21),
                x0, y0, x1, y1));
    }

    [Fact]
    public void Fractional_motion_rounds_once_without_drift_across_pointer_samples()
    {
        var original = new ChatImageCropBounds(10, 10, 20, 20);
        Assert.Equal(original, ChatImageCropGeometry.MoveFromPreview(100, 100, 80, 80, original, 20, 20, 20.25, 20));
        Assert.Equal(original with { X = 11 }, ChatImageCropGeometry.MoveFromPreview(
            100, 100, 80, 80, original, 20, 20, 20.5, 20));
        Assert.Null(ChatImageCropGeometry.MoveFromPreview(100, 100, 80, 80, original, double.NaN, 20, 20.5, 20));
        Assert.Null(ChatImageCropGeometry.MoveFromPreview(100, 100, 0, 80, original, 20, 20, 20.5, 20));
    }

    [Fact]
    public void Nudge_and_existing_copy_use_only_the_translated_source_pixels()
    {
        byte[] source = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
        byte[] original = source.ToArray();
        var area = ChatImageCropGeometry.MovePixels(4, 4, new(1, 0, 2, 2), 1, 1);
        Assert.Equal(ChatImageCropGeometry.ResolveExact(4, 4, "2", "1", "2", "2"), area);
        Assert.Equal(source[24..32].Concat(source[40..48]), ChatImageCropGeometry.CopyBgra(source, 4, 4, area!.Value));
        Assert.Equal(original, source);
        Assert.Equal(new ChatImageCropBounds(2, 0, 2, 2),
            ChatImageCropGeometry.MovePixels(4, 4, area.Value, int.MaxValue, int.MinValue));
        Assert.Null(ChatImageCropGeometry.MovePixels(4, 4, new(3, 0, 2, 2), -1, 0));
    }
}
