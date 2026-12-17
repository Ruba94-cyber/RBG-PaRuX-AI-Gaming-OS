using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageGrayscaleRectangleTests
{
    [Fact]
    public void Only_selected_half_open_rectangle_changes_and_original_and_alpha_are_preserved()
    {
        byte[] source = Sample();
        byte[] original = source.ToArray();
        var area = new ChatImageCropBounds(1, 1, 2, 2);
        byte[] changed = Assert.IsType<byte[]>(ChatImageRegionPixels.CopyGrayscaleRectangle(source, 4, 3, area));
        Assert.NotSame(changed, source);
        Assert.Equal(original, source);
        for (int y = 0; y < 3; y++)
            for (int x = 0; x < 4; x++)
            {
                int index = (y * 4 + x) * 4;
                byte[] expected = (x, y) switch
                {
                    (1, 1) => [54, 54, 54, 255],
                    (2, 1) => [36, 36, 36, 64],
                    (1, 2) => [0, 0, 0, 0],
                    (2, 2) => [1, 1, 1, 1],
                    _ => original.AsSpan(index, 4).ToArray()
                };
                Assert.Equal(expected, changed.AsSpan(index, 4).ToArray());
            }
        Assert.True(ChatImageRegionPixels.MatchesGrayscaleRectangle(original, changed, 4, 3, area, default));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(19)]
    [InlineData(20)]
    [InlineData(21)]
    [InlineData(22)]
    [InlineData(23)]
    [InlineData(47)]
    public void Verifier_rejects_color_or_opacity_changes_to_the_exact_selected_or_unselected_pixels(int index)
    {
        byte[] source = Sample();
        var area = new ChatImageCropBounds(1, 1, 2, 2);
        byte[] changed = Assert.IsType<byte[]>(ChatImageRegionPixels.CopyGrayscaleRectangle(source, 4, 3, area));
        changed[index] ^= 1;
        Assert.False(ChatImageRegionPixels.MatchesGrayscaleRectangle(source, changed, 4, 3, area, default));
    }

    [Fact]
    public void Already_gray_selection_and_premultiplied_or_coordinate_errors_never_verify()
    {
        byte[] source = Sample();
        var transparent = new ChatImageCropBounds(1, 2, 1, 1);
        Assert.Null(ChatImageRegionPixels.CopyGrayscaleRectangle(source, 4, 3, transparent));
        Assert.False(ChatImageRegionPixels.MatchesGrayscaleRectangle(source, source, 4, 3, transparent, default));
        Assert.Throws<ArgumentException>(() => ChatImageRegionPixels.CopyGrayscaleRectangle(source, 4, 3, new(3, 0, 2, 1)));
        Assert.Throws<ArgumentException>(() => ChatImageRegionPixels.CopyGrayscaleRectangle(source, 4, 2, new(0, 0, 1, 1)));
        var area = new ChatImageCropBounds(1, 1, 2, 2);
        source[24] = 65;
        Assert.Throws<ArgumentException>(() => ChatImageRegionPixels.CopyGrayscaleRectangle(source, 4, 3, area));
        Assert.False(ChatImageRegionPixels.MatchesGrayscaleRectangle(source, source, 4, 3, area, default));
        Assert.False(ChatImageRegionPixels.SupportsGrayscaleRectangle(4096, 4096, area));
    }

    [Fact]
    public void Cancelled_or_mismatched_dimensions_cannot_be_verified()
    {
        byte[] source = Sample();
        var area = new ChatImageCropBounds(1, 1, 2, 2);
        byte[] changed = Assert.IsType<byte[]>(ChatImageRegionPixels.CopyGrayscaleRectangle(source, 4, 3, area));
        Assert.Throws<OperationCanceledException>(() => ChatImageRegionPixels.CopyGrayscaleRectangle(source, 4, 3, area, new(true)));
        Assert.Throws<OperationCanceledException>(() => ChatImageRegionPixels.MatchesGrayscaleRectangle(source, changed, 4, 3, area, new(true)));
        Assert.False(ChatImageRegionPixels.MatchesGrayscaleRectangle(source, changed, 3, 4, area, default));
        Assert.False(ChatImageRegionPixels.MatchesGrayscaleRectangle(source, changed.AsSpan(4), 4, 3, area, default));
    }

    [Fact]
    public void Exact_rectangle_review_is_local_and_checks_decoded_pixels_before_explicit_copy()
    {
        string selector = Read("Views", "ChatView.ImageCrop.cs");
        int requested = selector.IndexOf("grayscaleRequested = reviewedArea;", StringComparison.Ordinal);
        int review = selector.IndexOf("await ReviewGrayscaleRectangleAsync", StringComparison.Ordinal);
        int ai = selector.IndexOf("await EditChatImageRegionAsync", StringComparison.Ordinal);
        Assert.True(requested >= 0 && review > requested && ai > review);
        Assert.Contains("reviewedArea != selected", selector);
        Assert.Contains("area == requestedArea && oval.IsChecked != true && lasso.IsChecked != true", selector);
        Assert.Contains("return;", selector[review..ai]);
        string service = Read("Views", "ChatView.ImageRectangleGrayscale.cs");
        int verify = service.IndexOf("MatchesGrayscaleRectangle(original, readback, width, height, area, ct)", StringComparison.Ordinal);
        int show = service.IndexOf("await scope.ShowAsync(review) != ContentDialogResult.Primary || !scope.IsCurrent()", StringComparison.Ordinal);
        int save = service.IndexOf("await session.SaveGrayscaleRectangleImageCopyAsync", StringComparison.Ordinal);
        Assert.True(verify >= 0 && show > verify && save > show);
        Assert.Contains("BitmapAlphaMode.Premultiplied", service);
        Assert.DoesNotContain("MediaJobClient", service);
        string intake = Read("Services", "ChatSession.ImageCrop.cs");
        Assert.Contains("png, \"grayscale-region-\"", intake);
        Assert.Contains("requireGamingIdle: true, ct: ct", intake);
    }

    private static byte[] Sample()
    {
        var sample = new byte[48];
        for (int i = 0; i < sample.Length; i += 4)
            new byte[] { 10, 60, 80, 120 }.CopyTo(sample, i);
        new byte[] { 0, 0, 255, 255 }.CopyTo(sample, 20);
        new byte[] { 24, 48, 0, 64 }.CopyTo(sample, 24);
        new byte[] { 0, 0, 0, 0 }.CopyTo(sample, 36);
        new byte[] { 0, 1, 1, 1 }.CopyTo(sample, 40);
        return sample;
    }

    private static string Read(string folder, string file)
    {
        string relative = Path.Combine("src", "PaRuX.App", folder, file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
