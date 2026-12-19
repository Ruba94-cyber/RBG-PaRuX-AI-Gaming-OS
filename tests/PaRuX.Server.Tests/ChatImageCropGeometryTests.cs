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
    public void Cancelled_region_mask_and_composition_stop_before_pixel_work()
    {
        const int size = 8;
        var area = new ChatImageCropBounds(0, 0, 4, 4);
        byte[] source = new byte[size * size * 4];
        byte[] rendered = Enumerable.Repeat((byte)255, source.Length).ToArray();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => ChatImageRegionPixels.BuildMask(size, size, area, true, cts.Token));
        Assert.Throws<OperationCanceledException>(() => ChatImageRegionPixels.Compose(source, size, size,
            rendered, size, size, area, false, null, cts.Token));
        Assert.All(source, pixel => Assert.Equal(0, pixel));
    }

    [Fact]
    public void Region_mask_and_compositor_touch_only_the_exact_reviewed_pixels()
    {
        const int width = 8, height = 8;
        var selection = new ChatImageCropBounds(2, 1, 3, 5);
        var original = Enumerable.Repeat((byte)30, width * height * 4).ToArray();
        var candidate = Enumerable.Repeat((byte)220, width * height * 4).ToArray();
        byte[] mask = ChatImageRegionPixels.BuildMask(width, height, selection);
        byte[] output = ChatImageRegionPixels.Compose(original, width, height, candidate, width, height, selection);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            bool inside = x is >= 2 and < 5 && y is >= 1 and < 6;
            int offset = (y * width + x) * 4;
            Assert.Equal(255, mask[offset + 3]);
            Assert.Equal(inside ? 255 : 0, mask[offset]);
            Assert.Equal(inside ? 220 : 30, output[offset]);
            Assert.Equal(inside ? 220 : 30, output[offset + 3]);
        }
        Assert.All(original, value => Assert.Equal(30, value));
        Assert.False(ChatImageRegionPixels.Supports(width, height, new(0, 0, width, height)));
        Assert.Throws<ArgumentException>(() => ChatImageRegionPixels.Compose(original, width, height,
            new byte[8 * 12 * 4], 8, 12, selection));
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
    [Fact]
    public void The_typed_pixel_area_produces_the_exact_crop_at_the_right_and_bottom_edge()
    {
        byte[] source = Enumerable.Range(0, 48).Select(n => (byte)n).ToArray();
        var area = ChatImageCropGeometry.ResolveExact(4, 3, "2", "1", "2", "2");
        Assert.Equal(new ChatImageCropBounds(2, 1, 2, 2), area);
        Assert.Equal(source[24..32].Concat(source[40..48]).ToArray(),
            ChatImageCropGeometry.CopyBgra(source, 4, 3, area!.Value));
    }

    [Theory]
    [InlineData("-1", "0", "1", "1")]
    [InlineData("0", "0", "0", "1")]
    [InlineData("1", "3", "1", "1")]
    [InlineData("1", "0", "4", "1")]
    [InlineData("1", "0", "1.5", "1")]
    [InlineData("99999", "0", "1", "1")]
    [InlineData("1", "", "2", "2")]
    public void Unfinished_malformed_and_outside_typed_selections_are_never_reused(
        string x, string y, string width, string height) =>
        Assert.Null(ChatImageCropGeometry.ResolveExact(4, 3, x, y, width, height));

    [Fact]
    public void Oval_inpaint_mask_and_composition_agree_and_never_touch_the_rectangle_corners()
    {
        const int width = 10, height = 10;
        var area = new ChatImageCropBounds(2, 3, 6, 4);
        byte[] source = Enumerable.Range(0, width * height * 4).Select(n => (byte)(n % 199)).ToArray();
        byte[] modelOutput = Enumerable.Repeat((byte)240, source.Length).ToArray();
        byte[] mask = ChatImageRegionPixels.BuildMask(width, height, area, oval: true);
        byte[] result = ChatImageRegionPixels.Compose(source, width, height, modelOutput, width, height, area, oval: true);
        int corner = (area.Y * width + area.X) * 4, centre = (4 * width + 4) * 4;
        Assert.Equal(0, mask[corner]);
        Assert.Equal(255, mask[centre]);
        Assert.Equal(source[corner..(corner + 4)], result[corner..(corner + 4)]);
        Assert.Equal(modelOutput[centre..(centre + 4)], result[centre..(centre + 4)]);

        int changed = 0;
        for (int i = 0; i < mask.Length; i += 4)
        {
            Assert.Equal(255, mask[i + 3]);
            Assert.Equal(mask[i] == 255 ? modelOutput[i..(i + 4)] : source[i..(i + 4)], result[i..(i + 4)]);
            if (mask[i] == 255) changed++;
        }
        Assert.InRange(changed, 1, area.Width * area.Height - 1);
    }

    [Fact]
    public void Oval_selection_can_target_exactly_one_pixel()
    {
        var area = new ChatImageCropBounds(1, 2, 1, 1);
        byte[] mask = ChatImageRegionPixels.BuildMask(8, 8, area, oval: true);
        Assert.Equal(255, mask[(2 * 8 + 1) * 4]);
        Assert.Equal(1, Enumerable.Range(0, 64).Count(pixel => mask[pixel * 4] == 255));
    }

    [Fact]
    public void Concave_lasso_keeps_its_empty_corner_and_every_other_unselected_pixel()
    {
        const int size = 10;
        ChatImageLassoPoint[] outline = [new(1,1), new(8,1), new(8,4), new(4,4), new(4,8), new(1,8)];
        var area = ChatImageRegionPixels.LassoBounds(size, size, outline);
        Assert.Equal(new ChatImageCropBounds(1, 1, 7, 7), area);
        byte[] source = Enumerable.Repeat((byte)21, size * size * 4).ToArray();
        byte[] candidate = Enumerable.Repeat((byte)57, source.Length).ToArray();
        byte[] mask = ChatImageRegionPixels.BuildLassoMask(size, size, area!.Value, outline);
        byte[] revised = ChatImageRegionPixels.Compose(source, size, size, candidate, size, size, area.Value, lassoMask: mask);
        for (int y = 0; y < size; y++)
            for (int x = 0; x < size; x++)
            {
                bool inside = x is >= 1 and < 8 && y is >= 1 and < 8 && (x < 4 || y < 4);
                int i = (y * size + x) * 4;
                Assert.Equal(inside ? 255 : 0, mask[i]);
                Assert.Equal(inside ? candidate[i..(i + 4)] : source[i..(i + 4)], revised[i..(i + 4)]);
            }
    }

    [Fact]
    public void Degenerate_or_outside_lasso_cannot_prepare_an_edit()
    {
        ChatImageLassoPoint[] flat = [new(2,2), new(4,4), new(6,6)];
        var area = ChatImageRegionPixels.LassoBounds(10, 10, flat);
        Assert.NotNull(area);
        Assert.Throws<ArgumentException>(() => ChatImageRegionPixels.BuildLassoMask(10, 10, area.Value, flat));
        Assert.Null(ChatImageRegionPixels.LassoBounds(10, 10, [new(-1, 1), new(2, 4), new(5, 6)]));
        Assert.Null(ChatImageRegionPixels.LassoBounds(10, 10, new ChatImageLassoPoint[ChatImageRegionPixels.MaximumLassoPoints + 1]));
    }

    [Fact]
    public void Cancelled_lasso_raster_does_not_make_an_edit_mask()
    {
        ChatImageLassoPoint[] outline = [new(1,1), new(6,1), new(6,6), new(1,6)];
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ChatImageRegionPixels.BuildLassoMask(10, 10, new(1, 1, 5, 5), outline, cts.Token));
    }

}
