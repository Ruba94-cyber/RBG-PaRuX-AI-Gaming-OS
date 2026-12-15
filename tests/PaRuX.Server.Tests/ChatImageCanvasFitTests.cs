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

    [Theory]
    [InlineData("Center", 1, 2)]
    [InlineData("Top", 1, 0)]
    [InlineData("Bottom", 1, 5)]
    [InlineData("Left", 0, 2)]
    [InlineData("Right", 2, 2)]
    public void Exact_canvas_dimensions_pad_without_resizing_and_honor_placement(
        string placement, int x, int y)
    {
        const int width = 3, height = 2;
        byte[] source = Enumerable.Range(1, width * height * 4).Select(value => (byte)value).ToArray();
        byte[] unchanged = source.ToArray();
        var plan = Assert.IsType<ChatImageCanvasFit.Layout>(ChatImageCanvasFit.PlanExact(width, height, " 5 ", "7",
            ChatImageCanvasFit.Background.Transparent, Enum.Parse<ChatImageCanvasFit.Placement>(placement)));
        Assert.Equal(new ChatImageCanvasFit.Layout(5, 7, x, y), plan);
        byte[] output = ChatImageCanvasFit.CopyBgra(source, width, height, plan, default);
        Assert.Equal(5 * 7 * 4, output.Length);
        for (int row = 0; row < 7; row++)
        for (int column = 0; column < 5; column++)
        {
            int sx = column - x, sy = row - y;
            byte[] expected = (uint)sx < width && (uint)sy < height
                ? unchanged.AsSpan((sy * width + sx) * 4, 4).ToArray() : [0, 0, 0, 0];
            Assert.Equal(expected, output.AsSpan((row * 5 + column) * 4, 4).ToArray());
        }
        Assert.Equal(unchanged, source);
    }

    [Theory]
    [InlineData("", "5")]
    [InlineData("5", "")]
    [InlineData("-5", "5")]
    [InlineData("5.0", "5")]
    [InlineData("５０", "5")]
    [InlineData("2", "5")]
    [InlineData("5", "1")]
    [InlineData("3", "2")]
    [InlineData("8193", "2")]
    [InlineData("4000", "4000")]
    public void Exact_canvas_refuses_incomplete_smaller_unchanged_or_out_of_budget_input(string columns, string rows) =>
        Assert.Null(ChatImageCanvasFit.PlanExact(3, 2, columns, rows, ChatImageCanvasFit.Background.Transparent,
            ChatImageCanvasFit.Placement.Center));

    [Fact]
    public void Reviewed_exact_canvas_pixels_can_blend_opaque_margins_and_retire_on_dimension_change()
    {
        var canvas = ChatImageCanvasFit.PlanExact(1, 1, "3", "2", ChatImageCanvasFit.Background.Black,
            ChatImageCanvasFit.Placement.Right)!.Value;
        var other = ChatImageCanvasFit.PlanExact(1, 1, "4", "2", ChatImageCanvasFit.Background.Black,
            ChatImageCanvasFit.Placement.Right)!.Value;
        byte[] source = [100, 200, 50, 128];
        byte[] output = ChatImageCanvasFit.CopyBgra(source, 1, 1, canvas, default, ChatImageCanvasFit.Background.Black);
        Assert.Equal(new byte[] { 0, 0, 0, 255, 0, 0, 0, 255, 50, 100, 25, 255, 0, 0, 0, 255,
            0, 0, 0, 255, 0, 0, 0, 255 }, output);
        var preview = ChatImageCanvasFit.Preview(source, 1, 1, canvas, default, ChatImageCanvasFit.Background.Black);
        Assert.Equal((3, 2), (preview.Width, preview.Height));
        Assert.Equal(output, preview.Pixels);
        var review = new ChatImageCanvasFit.Review();
        var choice = new ChatImageCanvasFit.Choice(canvas, ChatImageCanvasFit.Background.Black);
        var changed = new ChatImageCanvasFit.Choice(other, ChatImageCanvasFit.Background.Black);
        review.MarkPreviewed(choice);
        Assert.False(review.TryConfirm(changed));
        Assert.True(review.TryConfirm(choice));
        Assert.True(review.RetirePreview());
        Assert.False(review.CanUse(choice));
    }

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
        Assert.Throws<InvalidDataException>(() => ChatImageCanvasFit.CopyBgra(new byte[8], 2, 1, new(4, 4, 1, 2), default));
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
        Assert.Contains("PlanExact(width, height, customWidth.Text, customHeight.Text, paint, align)", view);
        Assert.Contains("customWidth.TextChanged += (_, _) => { if (ratio.SelectedIndex == 4) RefreshPreview(); };", view);
        Assert.Contains("customHeight.TextChanged += (_, _) => { if (ratio.SelectedIndex == 4) RefreshPreview(); };", view);
        Assert.Contains("session.SavePaddedImageCopyAsync(owner, source, selectedPath", view);
        Assert.DoesNotContain("Generate", view);
        Assert.DoesNotContain("File.Write", view);
    }
}
