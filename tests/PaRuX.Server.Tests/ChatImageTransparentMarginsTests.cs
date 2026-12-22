using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageTransparentMarginsTests
{
    [Fact]
    public void Tight_bounds_keep_faint_pixels_and_copy_exact_interior_bytes()
    {
        const int width = 8, height = 7;
        byte[] source = new byte[width * height * 4];
        // Nonzero colour at alpha zero is not part of the footprint.
        source[0] = 170;
        int faint = (1 * width + 2) * 4;
        source[faint + 3] = 1;
        int opaque = (5 * width + 6) * 4;
        source[opaque] = 60;
        source[opaque + 1] = 80;
        source[opaque + 2] = 120;
        source[opaque + 3] = 255;
        byte[] unchanged = source.ToArray();
        var area = Assert.IsType<ChatImageCropBounds>(ChatImageCropGeometry.TrimTransparentMargins(source, width, height));
        Assert.Equal(new ChatImageCropBounds(2, 1, 5, 5), area);
        byte[] expected = new byte[5 * 5 * 4];
        expected[3] = 1;
        Buffer.BlockCopy(source, opaque, expected, expected.Length - 4, 4);
        Assert.Equal(expected, ChatImageCropGeometry.CopyBgra(source, width, height, area));
        Assert.Equal(unchanged, source);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(3, 0)]
    [InlineData(0, 3)]
    [InlineData(3, 3)]
    [InlineData(1, 2)]
    public void Single_visible_pixel_uses_an_inclusive_one_by_one_rectangle(int x, int y)
    {
        byte[] source = new byte[4 * 4 * 4];
        source[(y * 4 + x) * 4 + 3] = 1;
        Assert.Equal(new ChatImageCropBounds(x, y, 1, 1),
            ChatImageCropGeometry.TrimTransparentMargins(source, 4, 4));
    }

    [Fact]
    public void No_preset_for_transparent_or_full_bounds_even_if_there_are_transparent_holes()
    {
        byte[] source = new byte[4 * 4 * 4];
        Assert.Null(ChatImageCropGeometry.TrimTransparentMargins(source, 4, 4));
        source[3] = 45;
        source[^1] = 255;
        Assert.Null(ChatImageCropGeometry.TrimTransparentMargins(source, 4, 4));
        Assert.Null(ChatImageCropGeometry.TrimTransparentMargins(new byte[] { 0, 10, 0, 255 }, 1, 1));
    }

    [Theory]
    [InlineData(4, 4, 63)]
    [InlineData(4, 4, 65)]
    [InlineData(0, 4, 0)]
    [InlineData(-1, 4, 1)]
    [InlineData(8192, 8192, 0)]
    [InlineData(int.MaxValue, int.MaxValue, 0)]
    public void Invalid_buffer_dimensions_refuse_selection(int width, int height, int length) =>
        Assert.Null(ChatImageCropGeometry.TrimTransparentMargins(new byte[length], width, height));

    [Fact]
    public void Every_small_footprint_agrees_with_a_reference_even_with_faint_edges()
    {
        const int width = 3, height = 4;
        byte[] source = new byte[width * height * 4];
        for (int mask = 0; mask < 1 << (width * height); mask++)
        {
            int left = width, top = height, right = -1, bottom = -1;
            for (int i = 0; i < width * height; i++)
            {
                bool visible = (mask & (1 << i)) != 0;
                source[i * 4 + 3] = visible ? (byte)1 : (byte)0;
                if (!visible) continue;
                left = Math.Min(left, i % width); right = Math.Max(right, i % width);
                top = Math.Min(top, i / width); bottom = Math.Max(bottom, i / width);
            }
            ChatImageCropBounds? expected = right < 0 ||
                (left == 0 && top == 0 && right == width - 1 && bottom == height - 1)
                    ? null : new(left, top, right - left + 1, bottom - top + 1);
            Assert.Equal(expected, ChatImageCropGeometry.TrimTransparentMargins(source, width, height));
        }
    }

    [Fact]
    public void Retired_review_cannot_copy_pixels_or_calculate_a_trim()
    {
        using var lifetime = new CancellationTokenSource();
        lifetime.Cancel();
        byte[] source = [0, 0, 0, 1, 0, 0, 0, 255, 0, 0, 0, 0, 0, 0, 0, 17];
        byte[] unchanged = source.ToArray();
        Assert.Throws<OperationCanceledException>(() =>
            ChatImageCropGeometry.CopyBgra(source, 2, 2, new(0, 0, 2, 2), lifetime.Token));
        Assert.Throws<OperationCanceledException>(() =>
            ChatImageCropGeometry.TrimTransparentMargins(source, 2, 2, lifetime.Token));
        Assert.Equal(unchanged, source);
    }

    [Fact]
    public void Viewer_offers_a_png_crop_preset_not_a_direct_save_or_chat_widget()
    {
        const string viewPath = "src/PaRuX.App/Views/ChatView.ImageCrop.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        string viewer = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Views/ChatView.xaml.cs"));
        string service = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ImageCrop.cs"));
        Assert.Contains("Chat_ImageViewer_CropCopy", viewer);
        Assert.Contains("ShowChatImageCropAsync(cropOwner, cropSource)", viewer);
        Assert.DoesNotContain("Chat_ImageCrop_TrimTransparentMargins", viewer);
        Assert.Contains("ExifOrientationMode.RespectExifOrientation", view);
        Assert.Contains("await Task.Run(() => ChatImageCropGeometry.TrimTransparentMargins(original, width, height, ct), ct)", view);
        int start = view.IndexOf("trimMargins.Click +=", StringComparison.Ordinal);
        int end = view.IndexOf("customAspect.TextChanged", start, StringComparison.Ordinal);
        string click = view[start..end];
        Assert.Contains("pointerId.HasValue || !CanMoveSelection()", click);
        Assert.Contains("SetFields(contentArea);", click);
        Assert.Contains("Select(ReadFields());", click);
        Assert.DoesNotContain("SaveImageCropAsync", click);
        Assert.DoesNotContain("EditChatImageRegionAsync", click);
        Assert.Contains("choice != ContentDialogResult.Primary", view);
        Assert.Contains("requireGamingIdle: true, ct: ct", view);
        Assert.Contains("regionEdit || requireGamingIdle, ct", service);
        Assert.Contains("DocumentFileIntake.OpenWindowsStage(path)", service);
        Assert.Contains("HistoryStore.SaveReviewedChatImageCopy(owner, checkpoint", service);
    }
}
