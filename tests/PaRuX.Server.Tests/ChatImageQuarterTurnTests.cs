using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageQuarterTurnTests
{
    [Theory]
    [InlineData(-20, 80, 36)]
    [InlineData(0, 70, 45)]
    [InlineData(20, 56, 54)]
    public void Color_warmth_is_exact_in_preview_and_full_copy_without_changing_green_alpha_or_source(
        int warmth, int blue, int red)
    {
        byte[] source = [70, 30, 45, 80, 2, 4, 95, 100, 0, 0, 0, 0];
        byte[] original = (byte[])source.Clone();
        var choice = new ChatImageQuarterTurn.Choice(0, false, false, false, 100, Warmth: warmth);
        var full = ChatImageQuarterTurn.CopyBgra(source, 3, 1, choice);
        var preview = ChatImageQuarterTurn.PreviewBgra(source, 3, 1, choice);
        Assert.Equal(full.Pixels, preview.Pixels);
        Assert.Equal(new byte[] { (byte)blue, 30, (byte)red, 80 }, full.Pixels[..4]);
        Assert.Equal(warmth switch { -20 => (byte)76, 20 => (byte)100, _ => (byte)95 }, full.Pixels[6]);
        Assert.Equal((byte)100, full.Pixels[7]);
        Assert.Equal(new byte[4], full.Pixels[8..]);
        Assert.Equal(original, source);
    }

    [Theory]
    [InlineData(true, 150)]
    [InlineData(false, 0)]
    public void No_color_override_suppresses_temperature_without_losing_the_pending_value(bool grayscale, int saturation)
    {
        byte[] source = [70, 30, 45, 80];
        var settings = new ChatImageQuarterTurn.Choice(0, false, false, grayscale, 100, saturation, Warmth: 20);
        Assert.Equal(ChatImageQuarterTurn.CopyBgra(source, 1, 1, settings with { Warmth = 0 }).Pixels,
            ChatImageQuarterTurn.CopyBgra(source, 1, 1, settings).Pixels);
        Assert.Equal(20, settings.Warmth);
    }

    [Fact]
    public void Approval_and_history_bind_the_exact_temperature_and_reject_out_of_range_values()
    {
        var neutral = new ChatImageQuarterTurn.Choice(0, false, false, false, 100);
        var warm = neutral with { Warmth = 15 };
        var cool = neutral with { Warmth = -15 };
        var history = new ChatImageQuarterTurn.EditHistory();
        history.Record(warm);
        history.Record(cool);
        history.Record(neutral with { Warmth = 21 });
        Assert.Equal(warm, history.Undo());
        Assert.Equal(cool, history.Redo());
        Assert.Throws<ArgumentException>(() => ChatImageQuarterTurn.CopyBgra(new byte[4], 1, 1, neutral with { Warmth = -21 }));

        var review = new ChatImageQuarterTurn.Review();
        Assert.True(review.BeginPreview());
        review.MarkRendered(warm);
        Assert.False(review.TryConfirm(cool));
        Assert.True(review.TryConfirm(warm));
        Assert.False(review.CanSave(cool));
        Assert.True(review.CanSave(warm));
        Assert.True(neutral.IsIdentity);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(0, false, true)]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(3, true, true)]
    [InlineData(1, false, true)]
    public void Reduced_preview_samples_the_exact_full_transform_in_output_order(int turns, bool horizontal, bool vertical)
    {
        const int width = 313, height = 319;
        byte[] source = new byte[width * height * 4];
        for (int i = 0; i < source.Length; i += 4)
        {
            source[i] = (byte)(i / 4 % 211);
            source[i + 1] = (byte)(i / 4 % 151);
            source[i + 2] = (byte)(i / 4 % 199);
            source[i + 3] = 211;
        }
        var choice = new ChatImageQuarterTurn.Choice(turns, horizontal, vertical, false, 110, 150, 90, 130);
        var full = ChatImageQuarterTurn.CopyBgra(source, width, height, choice);
        var preview = ChatImageQuarterTurn.PreviewBgra(source, width, height, choice);
        Assert.Equal(310, Math.Max(preview.Width, preview.Height));
        for (int y = 0; y < preview.Height; y++)
            for (int x = 0; x < preview.Width; x++)
            {
                int first = ((y * full.Height / preview.Height) * full.Width + x * full.Width / preview.Width) * 4;
                int next = (y * preview.Width + x) * 4;
                Assert.True(full.Pixels.AsSpan(first, 4).SequenceEqual(preview.Pixels.AsSpan(next, 4)));
            }
    }

    [Theory]
    [InlineData(50, 16, 16)]
    [InlineData(100, 64, 40)]
    [InlineData(200, 128, 63)]
    public void Midtones_adjust_straight_color_without_changing_endpoints_or_alpha(
        int setting, int opaque, int partial)
    {
        byte[] input = [64, 0, 255, 255, 40, 0, 100, 100, 0, 0, 0, 0];
        byte[] original = (byte[])input.Clone();
        var result = ChatImageQuarterTurn.CopyBgra(input, 3, 1, 0, midtonesPercent: setting);
        Assert.Equal(new byte[] { (byte)opaque, 0, 255, 255, (byte)partial, 0, 100, 100, 0, 0, 0, 0 }, result.Pixels);
        Assert.Equal(original, input);
    }

    [Theory]
    [InlineData(49)]
    [InlineData(201)]
    public void Midtones_reject_values_outside_the_local_preview_range(int setting)
    {
        var choice = new ChatImageQuarterTurn.Choice(0, false, false, false, 100, Midtones: setting);
        Assert.False(choice.IsValid);
        Assert.Throws<ArgumentException>(() => ChatImageQuarterTurn.CopyBgra([0, 0, 0, 0], 1, 1, choice));
    }

    [Fact]
    public void Saving_requires_the_exact_rendered_midtone_setting()
    {
        var pending = new ChatImageQuarterTurn.Choice(0, false, false, false, 100, Midtones: 120);
        var changed = pending with { Midtones = 125 };
        var neutral = pending with { Midtones = 100 };
        var review = new ChatImageQuarterTurn.Review();
        Assert.True(neutral.IsIdentity);
        Assert.False(pending.IsIdentity);
        Assert.True(review.BeginPreview());
        review.MarkRendered(pending);
        Assert.False(review.TryConfirm(changed));
        Assert.True(review.TryConfirm(pending));
        Assert.True(review.CanSave(pending));
        Assert.False(review.CanSave(changed));
        Assert.False(review.CanSave(neutral));
    }

    [Theory]
    [InlineData(0, 3, 2, "123456")]
    [InlineData(1, 2, 3, "415263")]
    [InlineData(2, 3, 2, "654321")]
    [InlineData(3, 2, 3, "362514")]
    public void Pixels_and_alpha_keep_their_exact_bytes_in_the_rotated_position(
        int turns, int width, int height, string order)
    {
        byte[] source = Pixels("123456");
        var rotated = ChatImageQuarterTurn.CopyBgra(source, 3, 2, turns);
        Assert.Equal(width, rotated.Width);
        Assert.Equal(height, rotated.Height);
        Assert.Equal(Pixels(order), rotated.Pixels);
        Assert.Equal(Pixels("123456"), source);
        Assert.NotSame(source, rotated.Pixels);
    }

    [Theory]
    [InlineData(0, 3, 2, "321654")]
    [InlineData(1, 2, 3, "142536")]
    [InlineData(2, 3, 2, "456123")]
    [InlineData(3, 2, 3, "635241")]
    public void Mirroring_is_horizontal_in_the_rotated_frame(
        int turns, int width, int height, string order)
    {
        byte[] source = Pixels("123456");
        var mirrored = ChatImageQuarterTurn.CopyBgra(source, 3, 2, turns, mirrorHorizontally: true);
        Assert.Equal(width, mirrored.Width);
        Assert.Equal(height, mirrored.Height);
        Assert.Equal(Pixels(order), mirrored.Pixels);
        Assert.Equal(Pixels("123456"), source);
        Assert.NotSame(source, mirrored.Pixels);

        var restored = ChatImageQuarterTurn.CopyBgra(mirrored.Pixels, width, height, 0, mirrorHorizontally: true);
        Assert.Equal(ChatImageQuarterTurn.CopyBgra(source, 3, 2, turns).Pixels, restored.Pixels);
    }

    [Theory]
    [InlineData(0, 3, 2, "456123")]
    [InlineData(1, 2, 3, "635241")]
    [InlineData(2, 3, 2, "321654")]
    [InlineData(3, 2, 3, "142536")]
    public void Mirroring_is_vertical_in_the_rotated_frame_and_reversible(
        int turns, int width, int height, string order)
    {
        byte[] source = Pixels("123456");
        var mirrored = ChatImageQuarterTurn.CopyBgra(source, 3, 2, turns, mirrorVertically: true);
        Assert.Equal((width, height), (mirrored.Width, mirrored.Height));
        Assert.Equal(Pixels(order), mirrored.Pixels);
        Assert.Equal(Pixels("123456"), source);
        Assert.Equal(ChatImageQuarterTurn.CopyBgra(source, 3, 2, turns).Pixels,
            ChatImageQuarterTurn.CopyBgra(mirrored.Pixels, width, height, 0, mirrorVertically: true).Pixels);
    }

    [Fact]
    public void Half_turn_and_both_mirror_axes_cancel_without_a_copy_offer()
    {
        byte[] source = Pixels("123456");
        Assert.True(ChatImageQuarterTurn.IsIdentity(0, false, false));
        Assert.True(ChatImageQuarterTurn.IsIdentity(2, true, true));
        Assert.False(ChatImageQuarterTurn.IsIdentity(0, true, true));
        Assert.False(ChatImageQuarterTurn.IsIdentity(2, false, true));
        Assert.Equal(source, ChatImageQuarterTurn.CopyBgra(source, 3, 2, 2, mirrorHorizontally: true, mirrorVertically: true).Pixels);
    }

    [Fact]
    public void Invalid_and_precancelled_requests_do_not_allocate_a_rotated_copy()
    {
        Assert.Throws<ArgumentException>(() => ChatImageQuarterTurn.CopyBgra(new byte[7], 2, 2, 1));
        Assert.Throws<ArgumentException>(() => ChatImageQuarterTurn.CopyBgra(new byte[16], 2, 2, 4));
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ChatImageQuarterTurn.CopyBgra(new byte[16], 2, 2, 1, new CancellationToken(canceled: true), mirrorHorizontally: true));
    }

    [Fact]
    public void Grayscale_preserves_exact_alpha_and_does_not_change_original_bgra()
    {
        byte[] source = [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 100, 40, 20, 120, 0, 0, 0, 0];
        byte[] original = source.ToArray();
        var result = ChatImageQuarterTurn.CopyBgra(source, 5, 1, 0, grayscale: true);
        Assert.Equal((5, 1), (result.Width, result.Height));
        Assert.Equal(new byte[] { 19, 19, 19, 255, 182, 182, 182, 255, 54, 54, 54, 255, 40, 40, 40, 120, 0, 0, 0, 0 }, result.Pixels);
        Assert.Equal(original, source);
        Assert.NotSame(source, result.Pixels);
    }

    [Fact]
    public void Grayscale_composes_with_the_exact_rotated_and_mirrored_pixel_order()
    {
        byte[] source = [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 120, 120, 120, 120];
        var result = ChatImageQuarterTurn.CopyBgra(source, 2, 2, 1, mirrorVertically: true, grayscale: true);
        Assert.Equal((2, 2), (result.Width, result.Height));
        Assert.Equal(new byte[] { 120, 120, 120, 120, 182, 182, 182, 255, 54, 54, 54, 255, 19, 19, 19, 255 }, result.Pixels);
    }

    [Fact]
    public void A_precancelled_grayscale_edit_does_not_publish_pixels()
    {
        Assert.ThrowsAny<OperationCanceledException>(() => ChatImageQuarterTurn.CopyBgra(new byte[16],
            2, 2, 0, new CancellationToken(canceled: true), grayscale: true));
    }

    [Theory]
    [InlineData(50, 50, 20, 10)]
    [InlineData(100, 100, 40, 20)]
    [InlineData(150, 120, 60, 30)]
    public void Brightness_rounds_and_clamps_premultiplied_color_without_changing_original_or_alpha(
        int percent, int blue, int green, int red)
    {
        byte[] source = [100, 40, 20, 120, 0, 0, 0, 0];
        var result = ChatImageQuarterTurn.CopyBgra(source, 2, 1, 0, brightnessPercent: percent);
        Assert.Equal(new byte[] { (byte)blue, (byte)green, (byte)red, 120, 0, 0, 0, 0 }, result.Pixels);
        Assert.Equal(new byte[] { 100, 40, 20, 120, 0, 0, 0, 0 }, source);
    }

    [Fact]
    public void Brightness_composes_after_grayscale_in_the_exact_turned_frame()
    {
        byte[] source = [100, 40, 20, 120, 0, 255, 0, 255];
        var result = ChatImageQuarterTurn.CopyBgra(source, 2, 1, 1, grayscale: true, brightnessPercent: 150);
        Assert.Equal((1, 2), (result.Width, result.Height));
        Assert.Equal(new byte[] { 60, 60, 60, 120, 255, 255, 255, 255 }, result.Pixels);
    }

    [Theory]
    [InlineData(49)]
    [InlineData(151)]
    public void Brightness_outside_the_review_range_is_refused(int percent)
    {
        Assert.Throws<ArgumentException>(() => ChatImageQuarterTurn.CopyBgra(new byte[4], 1, 1, 0, brightnessPercent: percent));
    }

    [Theory]
    [InlineData(0, 40, 40)]
    [InlineData(50, 70, 30)]
    [InlineData(100, 100, 20)]
    [InlineData(200, 120, 0)]
    public void Saturation_preserves_premultiplied_alpha_and_the_exact_original(int amount, int blue, int red)
    {
        byte[] source = [100, 40, 20, 120, 0, 0, 0, 0];
        var result = ChatImageQuarterTurn.CopyBgra(source, 2, 1, 0, saturationPercent: amount);
        Assert.Equal(new byte[] { (byte)blue, 40, (byte)red, 120, 0, 0, 0, 0 }, result.Pixels);
        Assert.Equal(new byte[] {100, 40, 20, 120, 0, 0, 0, 0}, source);
    }

    [Fact]
    public void Grayscale_overrides_saturation_and_brightness_follows_the_color_adjustment()
    {
        byte[] source = [100, 40, 20, 120];
        var grayscale = ChatImageQuarterTurn.CopyBgra(source, 1, 1, 0, grayscale: true, brightnessPercent: 150,
            saturationPercent: 200);
        var saturated = ChatImageQuarterTurn.CopyBgra(source, 1, 1, 0, brightnessPercent: 150,
            saturationPercent: 50);
        Assert.Equal(new byte[] { 60, 60, 60, 120 }, grayscale.Pixels);
        Assert.Equal(new byte[] { 105, 60, 45, 120 }, saturated.Pixels);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(201)]
    public void Saturation_outside_the_review_range_is_refused(int amount)
    {
        Assert.Throws<ArgumentException>(() => ChatImageQuarterTurn.CopyBgra(new byte[4], 1, 1, 0,
            saturationPercent: amount));
    }

    [Theory]
    [InlineData(50, 80, 50, 40)]
    [InlineData(100, 100, 40, 20)]
    [InlineData(150, 120, 30, 0)]
    public void Contrast_is_centered_on_alpha_scaled_midgray_and_keeps_source_unchanged(int amount, int b, int g, int r)
    {
        byte[] source = [100, 40, 20, 120, 0, 0, 0, 0, 0, 128, 255, 255];
        var copy = ChatImageQuarterTurn.CopyBgra(source, 3, 1, 0, contrastPercent: amount);
        Assert.Equal(new byte[] { (byte)b, (byte)g, (byte)r, 120 }, copy.Pixels[..4]);
        Assert.Equal(new byte[4], copy.Pixels[4..8]);
        Assert.Equal((byte)255, copy.Pixels[11]);
        Assert.Equal(new byte[] { 100, 40, 20, 120, 0, 0, 0, 0, 0, 128, 255, 255 }, source);
    }

    [Fact]
    public void Contrast_applies_after_grayscale_and_before_brightness()
    {
        byte[] source = [100, 40, 20, 120];
        var choice = new ChatImageQuarterTurn.Choice(0, false, false, true, 150, Saturation: 200, Contrast: 150);
        Assert.Equal(new byte[] { 45, 45, 45, 120 }, ChatImageQuarterTurn.CopyBgra(source, 1, 1, choice).Pixels);
    }

    [Theory]
    [InlineData(49)]
    [InlineData(151)]
    public void Contrast_outside_the_review_range_is_refused(int amount)
    {
        Assert.Throws<ArgumentException>(() => ChatImageQuarterTurn.CopyBgra(new byte[4], 1, 1, 0,
            contrastPercent: amount));
    }

    private static byte[] Pixels(string order) => order.SelectMany(s =>
        new byte[] { (byte)s, (byte)(s + 11), (byte)(s + 22), (byte)(s + 33) }).ToArray();
}
