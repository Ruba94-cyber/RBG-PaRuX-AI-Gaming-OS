using PaRuX.Services;
using Xunit;
using Canvas = PaRuX.Services.ChatImageCanvasFit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageSolidCanvasTests
{
    [Theory]
    [InlineData(true, (byte)255, (byte)172, (byte)187, (byte)247)]
    [InlineData(false, (byte)0, (byte)45, (byte)60, (byte)120)]
    public void Solid_canvas_blends_partial_alpha_fills_padding_and_preserves_opaque_pixels(
        bool white, byte backdrop, byte blue, byte green, byte red)
    {
        byte[] source = [90, 120, 240, 128, 200, 50, 90, 0, 11, 22, 33, 255];
        byte[] original = source.ToArray();
        var color = white ? Canvas.Background.White : Canvas.Background.Black;
        var layout = Canvas.Plan(3, 1, 1, 1, color)!.Value;
        Assert.Equal(new Canvas.Layout(3, 3, 0, 1), layout);

        byte[] output = Canvas.CopyBgra(source, 3, 1, layout, default, color);
        var preview = Canvas.Preview(source, 3, 1, layout, default, color);
        Assert.Equal((3, 3), (preview.Width, preview.Height));
        Assert.Equal(output, preview.Pixels);
        byte[] pad = [backdrop, backdrop, backdrop, 255];
        Assert.Equal(pad.Concat(pad).Concat(pad), output.Take(12));
        Assert.Equal(new byte[] { blue, green, red, 255 }, output[12..16]);
        Assert.Equal(pad, output[16..20]);
        Assert.Equal(new byte[] { 11, 22, 33, 255 }, output[20..24]);
        Assert.Equal(pad.Concat(pad).Concat(pad), output.Skip(24));
        Assert.Equal(original, source);
    }

    [Fact]
    public void Original_dimensions_can_be_flattened_without_enlargement_but_not_for_transparent_default()
    {
        byte[] source = [100, 40, 20, 64, 77, 88, 99, 255, 5, 6, 9, 255];
        Assert.True(Canvas.HasTransparency(source, 3, 1, default));
        Assert.False(Canvas.HasTransparency([7, 9, 5, 255], 1, 1, default));
        Assert.Null(Canvas.PlanAtOriginalSize(3, 1, Canvas.Background.Transparent));
        var layout = Canvas.PlanAtOriginalSize(3, 1, Canvas.Background.White)!.Value;
        Assert.Equal(new Canvas.Layout(3, 1, 0, 0), layout);
        Assert.Equal(new byte[] { 216, 201, 196, 255, 77, 88, 99, 255, 5, 6, 9, 255 },
            Canvas.CopyBgra(source, 3, 1, layout, default, Canvas.Background.White));
        Assert.Equal(new Canvas.Layout(16, 9, 0, 0), Canvas.Plan(16, 9, 16, 9, Canvas.Background.Black));
        Assert.Null(Canvas.Plan(16, 9, 16, 9));
    }

    [Fact]
    public void Invalid_colors_dimensions_and_noncanonical_boxes_cannot_be_published()
    {
        var bad = (Canvas.Background)37;
        byte[] source = [5, 6, 9, 18];
        Assert.Null(Canvas.Plan(1, 1, 16, 9, bad));
        Assert.Null(Canvas.PlanAtOriginalSize(3000, 3000, Canvas.Background.White));
        Assert.Null(Canvas.PlanAtOriginalSize(1, 1, bad));
        var safe = Canvas.PlanAtOriginalSize(1, 1, Canvas.Background.Black)!.Value;
        Assert.Throws<InvalidDataException>(() => Canvas.CopyBgra(source, 1, 1, safe, default, bad));
        Assert.Throws<InvalidDataException>(() => Canvas.CopyBgra(source, 1, 1, new(2, 2, 1, 1), default, Canvas.Background.Black));
        Assert.Throws<InvalidDataException>(() => Canvas.HasTransparency(new byte[3], 1, 1, default));
        Assert.Throws<OperationCanceledException>(() => Canvas.CopyBgra(source, 1, 1, safe, new(true), Canvas.Background.Black));
        Assert.Throws<OperationCanceledException>(() => Canvas.Preview(source, 1, 1, safe, new(true), Canvas.Background.Black));
    }

    [Fact]
    public void Stale_or_changed_canvas_options_cannot_confirm_without_the_current_preview()
    {
        var layout = new Canvas.Layout(4, 4, 0, 1);
        var white = new Canvas.Choice(layout, Canvas.Background.White);
        var black = new Canvas.Choice(layout, Canvas.Background.Black);
        var review = new Canvas.Review();
        Assert.False(review.TryConfirm(white));
        Assert.False(review.CanUse(white));
        review.MarkPreviewed(white);
        Assert.False(review.TryConfirm(black));
        Assert.False(review.RetirePreview());
        Assert.False(review.TryConfirm(white));
        review.MarkPreviewed(black);
        Assert.True(review.TryConfirm(black));
        Assert.True(review.CanUse(black));
        Assert.False(review.CanUse(white));
    }

    [Fact]
    public void Changing_options_after_confirmation_cannot_reanimate_the_accepted_preview_even_if_changed_back()
    {
        var choice = new Canvas.Choice(new(4, 4, 0, 1), Canvas.Background.Black);
        var review = new Canvas.Review();
        review.MarkPreviewed(choice);
        Assert.True(review.TryConfirm(choice));
        Assert.True(review.CanUse(choice));
        Assert.True(review.RetirePreview());
        review.MarkPreviewed(choice);
        Assert.False(review.TryConfirm(choice));
        Assert.False(review.CanUse(choice));
    }

    [Fact]
    public void Existing_viewer_requires_exact_review_and_pixel_readback_before_the_separate_copy()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ImageCanvasFit.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string persistence = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/Services/ChatSession.ImageCrop.cs"));

        Assert.Contains("new ImageTransformScope(this, root, session, owner, source, selectedPath)", view);
        Assert.Contains("FileMode.Open, FileAccess.Read, FileShare.Read", view);
        Assert.Contains("PlanAtOriginalSize", view);
        Assert.Contains("|| hasTransparency)", view);
        Assert.Contains("review.TryConfirm(CurrentChoice())", view);
        Assert.Contains("review.CanUse(CurrentChoice())", view);
        Assert.Contains("reviewCancellation.Cancel();", view);
        Assert.Contains("chosenLayout, ct, chosenBackground", view);
        int confirm = view.IndexOf("ContentDialogResult.Primary", StringComparison.Ordinal);
        int compare = view.IndexOf("savedPixels.AsSpan().SequenceEqual(outputPixels)", StringComparison.Ordinal);
        int save = view.IndexOf("StillReviewed() && !await session.SavePaddedImageCopyAsync(owner, source, selectedPath", StringComparison.Ordinal);
        Assert.True(confirm >= 0 && compare > confirm && save > compare);
        Assert.Contains("ct, chosenBackground", view);
        Assert.Contains("canvas-white-", persistence);
        Assert.Contains("canvas-black-", persistence);
        Assert.Contains("PublishMediaCopy(owner, copy, notice, StillOwned)", persistence);
        Assert.DoesNotContain("Generate", view);
        Assert.DoesNotContain("File.Write", view);
    }
}
