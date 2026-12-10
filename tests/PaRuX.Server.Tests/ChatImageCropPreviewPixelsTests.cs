using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageCropPreviewPixelsTests
{
    [Theory]
    [InlineData(9, 7, 4, 3)]
    [InlineData(4, 7, 4, 3)]
    [InlineData(9, 3, 4, 3)]
    [InlineData(4, 3, 4, 3)]
    [InlineData(401, 303, 1, 1)]
    [InlineData(882, 621, 440, 310)]
    public void Preview_retains_the_exact_original_nearest_neighbour_bgra_samples(
        int width, int height, int previewWidth, int previewHeight)
    {
        byte[] source = Enumerable.Range(0, width * height * 4)
            .Select(index => (byte)((index * 37 + index / 29) & 255)).ToArray();
        byte[] unchanged = source.ToArray();
        using var destination = new MemoryStream();
        ChatImageCropGeometry.WritePreviewBgra(destination, source, width, height, previewWidth, previewHeight);
        var expected = new byte[previewWidth * previewHeight * 4];
        for (int y = 0; y < previewHeight; y++)
            for (int x = 0; x < previewWidth; x++)
                Buffer.BlockCopy(source, ((y * height / previewHeight) * width + x * width / previewWidth) * 4,
                    expected, (y * previewWidth + x) * 4, 4);
        Assert.Equal(expected, destination.ToArray());
        Assert.Equal(unchanged, source);
    }

    [Theory]
    [InlineData(10, 10, 11, 10, 400)]
    [InlineData(450, 10, 441, 10, 18000)]
    [InlineData(10, 350, 10, 311, 14000)]
    [InlineData(10, 10, 10, 10, 399)]
    public void Invalid_preview_does_not_write_a_partial_pixel_row(
        int width, int height, int previewWidth, int previewHeight, int bytes)
    {
        using var destination = new MemoryStream();
        Assert.Throws<ArgumentException>(() => ChatImageCropGeometry.WritePreviewBgra(
            destination, new byte[bytes], width, height, previewWidth, previewHeight));
        Assert.Equal(0, destination.Length);
    }
}
