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

    [Theory]
    [InlineData(100, 100, "4:3", 0, 12, 100, 75)]
    [InlineData(101, 80, "3:2", 1, 7, 99, 66)]
    [InlineData(1280, 720, "1920:1080", 0, 0, 1280, 720)]
    [InlineData(11, 10, "2:3", 2, 0, 6, 9)]
    public void Custom_ratio_reduces_the_parts_and_centers_the_largest_exact_crop(int width, int height,
        string ratio, int x, int y, int w, int h)
    {
        Assert.Equal(new ChatImageCropBounds(x, y, w, h), ChatImageCropGeometry.CenteredCustomAspect(width, height, ratio));
    }

    [Theory]
    [InlineData("10000:1")]
    [InlineData("2048:2047")]
    [InlineData("١:1")]
    [InlineData("1|1")]
    [InlineData("1 :1")]
    [InlineData("0:1")]
    [InlineData("4.5:2")]
    [InlineData("3:2:1")]
    [InlineData(null)]
    public void Invalid_or_impossible_custom_ratio_remains_unselected(string? ratio) =>
        Assert.Null(ChatImageCropGeometry.CenteredCustomAspect(100, 100, ratio));

    [Fact]
    public void Custom_ratio_crop_uses_exact_pixels_and_leaves_the_source_unchanged()
    {
        byte[] source = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
        byte[] original = source.ToArray();
        var area = ChatImageCropGeometry.CenteredCustomAspect(4, 4, "3:2");
        Assert.Equal(ChatImageCropGeometry.ResolveExact(4, 4, "0", "1", "3", "2"), area);
        Assert.Equal(source[16..28].Concat(source[32..44]), ChatImageCropGeometry.CopyBgra(source, 4, 4, area!.Value));
        Assert.Equal(original, source);
    }

}
