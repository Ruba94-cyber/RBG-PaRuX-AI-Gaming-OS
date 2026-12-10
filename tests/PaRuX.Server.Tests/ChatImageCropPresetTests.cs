using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageCropPresetTests
{
    [Theory]
    [InlineData(101, 80, 1, 1, 10, 0, 80, 80)]
    [InlineData(100, 100, 16, 9, 2, 23, 96, 54)]
    [InlineData(100, 100, 9, 16, 23, 2, 54, 96)]
    [InlineData(32, 18, 16, 9, 0, 0, 32, 18)]
    public void Preset_selects_the_largest_exact_pixel_ratio_with_centered_margins(
        int width, int height, int rw, int rh, int x, int y, int w, int h)
    {
        Assert.Equal(new ChatImageCropBounds(x, y, w, h), ChatImageCropGeometry.CenteredAspect(width, height, rw, rh));
    }

    [Fact]
    public void Refuses_impossible_presets_instead_of_resampling_or_substituting()
    {
        Assert.Null(ChatImageCropGeometry.CenteredAspect(15, 100, 16, 9));
        Assert.Null(ChatImageCropGeometry.CenteredAspect(100, 15, 9, 16));
        Assert.Null(ChatImageCropGeometry.CenteredAspect(6000, 4000, 1, 1));
        Assert.Null(ChatImageCropGeometry.CenteredAspect(100, 100, 0, 1));
        Assert.Null(ChatImageCropGeometry.CenteredAspect(100, 100, 4, 3));
    }

    [Fact]
    public void Preset_round_trips_through_the_existing_crop_fields_and_copies_only_selected_pixels()
    {
        byte[] source = Enumerable.Range(0, 48).Select(value => (byte)value).ToArray();
        byte[] original = source.ToArray();
        var area = ChatImageCropGeometry.CenteredAspect(3, 4, 1, 1);
        Assert.Equal(ChatImageCropGeometry.ResolveExact(3, 4, "0", "0", "3", "3"), area);
        Assert.Equal(source[..36], ChatImageCropGeometry.CopyBgra(source, 3, 4, area!.Value));
        Assert.Equal(original, source);
    }
}
