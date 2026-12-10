using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageCanvasFitTests
{
    [Theory]
    [InlineData(7, 3, 1, 1, 7, 7, 0, 2)]
    [InlineData(3, 5, 16, 9, 16, 9, 6, 2)]
    [InlineData(19, 32, 9, 16, 27, 48, 4, 8)]
    public void Chooses_the_smallest_exact_integer_canvas_without_cropping(int width, int height,
        int rx, int ry, int outputWidth, int outputHeight, int left, int top) =>
        Assert.Equal(new ChatImageCanvasFit.Layout(outputWidth, outputHeight, left, top),
            ChatImageCanvasFit.Plan(width, height, rx, ry));

    [Fact]
    public void Every_source_pixel_and_alpha_is_preserved_while_the_padding_is_exactly_transparent()
    {
        const int width = 3, height = 5;
        byte[] source = Enumerable.Range(0, width * height * 4).Select(i => (byte)(i * 13)).ToArray();
        byte[] original = source.ToArray();
        var layout = ChatImageCanvasFit.Plan(width, height, 16, 9)!.Value;
        byte[] output = ChatImageCanvasFit.CopyBgra(source, width, height, layout, default);
        Assert.Equal(layout.Width * layout.Height * 4, output.Length);
        for (int y = 0; y < layout.Height; y++)
        for (int x = 0; x < layout.Width; x++)
        {
            int sx = x - layout.Left, sy = y - layout.Top;
            byte[] expected = (uint)sx < width && (uint)sy < height
                ? source.AsSpan((sy * width + sx) * 4, 4).ToArray() : [0, 0, 0, 0];
            Assert.Equal(expected, output.AsSpan((y * layout.Width + x) * 4, 4).ToArray());
        }
        Assert.Equal(original, source);

        // A second canvas action uses its selected copy as source without changing either earlier file.
        var second = ChatImageCanvasFit.Plan(layout.Width, layout.Height, 9, 16)!.Value;
        byte[] beforeSecond = output.ToArray();
        byte[] afterSecond = ChatImageCanvasFit.CopyBgra(output, layout.Width, layout.Height, second, default);
        Assert.Equal(beforeSecond, output);
        Assert.NotSame(output, afterSecond);
        Assert.Equal(original, source);
    }

    [Fact]
    public void Bounded_display_sample_premultiplies_straight_alpha_but_affects_no_output_pixels()
    {
        var plan = ChatImageCanvasFit.Plan(2, 1, 1, 1)!.Value;
        byte[] straight = [100, 200, 50, 128, 15, 20, 25, 255];
        var preview = ChatImageCanvasFit.Preview(straight, 2, 1, plan, default);
        Assert.Equal((2, 2), (preview.Width, preview.Height));
        Assert.Equal(new byte[] { 50, 100, 25, 128, 15, 20, 25, 255, 0, 0, 0, 0, 0, 0, 0, 0 }, preview.Pixels);
        Assert.Equal(straight, ChatImageCanvasFit.CopyBgra(straight, 2, 1, plan, default)[..8]);
    }

    [Fact]
    public void Invalid_already_matching_oversized_or_noncanonical_canvas_is_refused_before_copy()
    {
        Assert.Null(ChatImageCanvasFit.Plan(2, 2, 1, 1));
        Assert.Null(ChatImageCanvasFit.Plan(2, 1, 2, 1));
        Assert.Null(ChatImageCanvasFit.Plan(3840, 2160, 9, 16));
        Assert.Null(ChatImageCanvasFit.Plan(9000, 1, 1, 1));
        Assert.Null(ChatImageCanvasFit.Plan(0, 1, 1, 1));
        var safe = ChatImageCanvasFit.Plan(2, 1, 1, 1)!.Value;
        Assert.Throws<InvalidDataException>(() => ChatImageCanvasFit.CopyBgra(new byte[7], 2, 1, safe, default));
        Assert.Throws<InvalidDataException>(() => ChatImageCanvasFit.CopyBgra(new byte[8], 2, 1, new(4, 4, 1, 1), default));
        Assert.Throws<OperationCanceledException>(() => ChatImageCanvasFit.CopyBgra(new byte[8], 2, 1, safe, new(true)));
    }

    [Fact]
    public void Exact_review_is_read_only_until_the_verified_png_is_published_as_a_separate_copy()
    {
        const string path = "src/PaRuX.App/Views/ChatView.ImageCanvasFit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, path));
        Assert.Contains("new ImageTransformScope(this, root, session, owner, source, selectedPath)", view);
        Assert.Contains("FileMode.Open, FileAccess.Read, FileShare.Read", view);
        Assert.Contains("await scope.ShowAsync(dialog) != ContentDialogResult.Primary", view);
        Assert.Contains("savedPixels.AsSpan().SequenceEqual(outputPixels)", view);
        Assert.Contains("session.SavePaddedImageCopyAsync(owner, source, selectedPath", view);
        Assert.DoesNotContain("Generate", view);
        Assert.DoesNotContain("File.Write", view);
    }
}
