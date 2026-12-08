using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageCropGeometryTests
{
    [Theory]
    [InlineData(12, 8, 2, 1)]
    [InlineData(2, 1, 12, 8)]
    public void Forward_and_reverse_drags_select_the_same_exact_source_pixels(
        double x0, double y0, double x1, double y1)
    {
        Assert.Equal(new ChatImageCropBounds(8, 3, 40, 21),
            ChatImageCropGeometry.Map(80, 30, 20, 10, x0, y0, x1, y1));
    }

    [Fact]
    public void Copy_only_the_selected_pixels_and_keep_the_original_bytes()
    {
        byte[] source = Enumerable.Range(0, 48).Select(i => (byte)i).ToArray();
        byte[] original = source.ToArray();
        byte[] crop = ChatImageCropGeometry.CopyBgra(source, 4, 3, new(1, 1, 2, 2));
        Assert.Equal(source[20..28].Concat(source[36..44]), crop);
        Assert.Equal(original, source);
        Assert.Throws<ArgumentException>(() => ChatImageCropGeometry.CopyBgra(source, 4, 3, new(3, 1, 2, 2)));
    }

    [Fact]
    public void Degenerate_nonfinite_and_oversized_selections_are_rejected()
    {
        Assert.Null(ChatImageCropGeometry.Map(20, 10, 20, 10, 4, 2, 4, 2));
        Assert.Null(ChatImageCropGeometry.Map(20, 10, 20, 10, double.NaN, 2, 4, 2));
        Assert.False(ChatImageCropGeometry.IsSupportedSize(int.MaxValue, 1));
        Assert.False(ChatImageCropGeometry.IsSupportedSize(6000, 4000));
        Assert.Equal(new ChatImageCropBounds(0, 0, 20, 10),
            ChatImageCropGeometry.Map(20, 10, 20, 10, -5, -2, 22, 12));
    }
}
