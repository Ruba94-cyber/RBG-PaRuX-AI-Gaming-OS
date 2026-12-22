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

    [Theory]
    [InlineData("#3c5269", "#3C5269")]
    [InlineData("#Ff0800", "#FF0800")]
    [InlineData("#000000", "#000000")]
    [InlineData("#ffffff", "#FFFFFF")]
    [InlineData(null, null)]
    [InlineData("123456", null)]
    [InlineData("#12345", null)]
    [InlineData("#123456FF", null)]
    [InlineData("#１２3456", null)]
    [InlineData("#A0123G", null)]
    [InlineData(" #123456", null)]
    public void Exact_opaque_swatches_require_ascii_rgb_hex_and_never_admit_alpha(string? input, string? expected) =>
        Assert.Equal(expected, Canvas.ParseCustomColor(input)?.Hex);

    [Fact]
    public void Custom_background_applies_to_padding_and_partial_alpha_per_channel_without_changing_original()
    {
        byte[] source = [90, 120, 240, 128, 200, 50, 90, 0, 11, 22, 33, 255];
        byte[] before = source.ToArray();
        Canvas.Rgb color = Canvas.ParseCustomColor("#3C5269")!.Value;
        var layout = Canvas.Plan(3, 1, 1, 1, Canvas.Background.Custom)!.Value;
        byte[] output = Canvas.CopyBgra(source, 3, 1, layout, default, Canvas.Background.Custom, color);
        var preview = Canvas.Preview(source, 3, 1, layout, default, Canvas.Background.Custom, color);
        Assert.Equal(output, preview.Pixels);
        byte[] pad = [105, 82, 60, 255];
        Assert.Equal(pad.Concat(pad).Concat(pad), output.Take(12));
        Assert.Equal(new byte[] { 97, 101, 150, 255 }, output[12..16]);
        Assert.Equal(pad, output[16..20]);
        Assert.Equal(new byte[] { 11, 22, 33, 255 }, output[20..24]);
        Assert.Equal(pad.Concat(pad).Concat(pad), output.Skip(24));
        Assert.Equal(before, source);
        var originalSize = Canvas.PlanAtOriginalSize(3, 1, Canvas.Background.Custom)!.Value;
        Assert.Equal(new Canvas.Layout(3, 1, 0, 0), originalSize);
        Assert.Equal(output[12..24], Canvas.CopyBgra(source, 3, 1, originalSize, default, Canvas.Background.Custom, color));
    }

    [Fact]
    public void Custom_color_is_bound_to_the_exact_preview_and_required_only_for_its_mode()
    {
        var layout = Canvas.PlanAtOriginalSize(1, 1, Canvas.Background.Custom)!.Value;
        byte[] source = [9, 15, 20, 100];
        var first = new Canvas.Choice(layout, Canvas.Background.Custom, Canvas.ParseCustomColor("#AA3399"));
        var next = first with { Custom = Canvas.ParseCustomColor("#AA4499") };
        var review = new Canvas.Review();
        review.MarkPreviewed(first);
        review.MarkPreviewed(first with { Custom = null });
        Assert.False(review.TryConfirm(first));
        review.MarkPreviewed(first);
        Assert.False(review.TryConfirm(next));
        Assert.True(review.TryConfirm(first));
        Assert.True(review.CanUse(first));
        Assert.False(review.CanUse(next));
        Assert.True(review.RetirePreview());
        Assert.False(review.CanUse(first));
        Assert.Throws<InvalidDataException>(() => Canvas.CopyBgra(source, 1, 1, layout, default, Canvas.Background.Custom));
        Assert.Throws<InvalidDataException>(() => Canvas.Preview(source, 1, 1, layout, default, Canvas.Background.White, first.Custom));
    }

    [Fact]
    public void Original_comparison_keeps_exact_alpha_dimensions_and_does_not_confirm_a_canvas_edit()
    {
        byte[] source = [40, 80, 120, 128, 12, 72, 132, 0];
        byte[] originalBytes = source.ToArray();
        var choice = new Canvas.Choice(new(2, 2, 0, 0), Canvas.Background.White);
        var review = new Canvas.Review();
        review.MarkPreviewed(choice);

        // Switching to the original retires the edited preview. The original
        // does not acquire a save receipt, even though choices are unchanged.
        Assert.False(review.RetirePreview());
        var original = Canvas.PreviewOriginal(source, 2, 1, default);
        Assert.Equal((2, 1), (original.Width, original.Height));
        Assert.Equal(new byte[] { 20, 40, 60, 128, 0, 0, 0, 0 }, original.Pixels);
        Assert.Equal(originalBytes, source);
        Assert.False(review.TryConfirm(choice));

        var edited = Canvas.Preview(source, 2, 1, choice.Layout, default, choice.Background);
        Assert.Equal((2, 2), (edited.Width, edited.Height));
        Assert.Equal(255, edited.Pixels[3]);
        Assert.Equal(255, edited.Pixels[7]);
        review.MarkPreviewed(choice);
        Assert.True(review.TryConfirm(choice));
        Assert.True(review.CanUse(choice));
        Assert.True(review.RetirePreview());
        Canvas.PreviewOriginal(source, 2, 1, default);
        review.MarkPreviewed(choice);
        Assert.False(review.CanUse(choice)); // Toggling back does not revive an accepted review.
    }

    [Fact]
    public void Original_comparison_is_bounded_and_refuses_cancelled_or_mismatched_pixels()
    {
        byte[] source = new byte[880 * 620 * 4];
        var original = Canvas.PreviewOriginal(source, 880, 620, default);
        Assert.Equal((440, 310), (original.Width, original.Height));
        Assert.Equal(440 * 310 * 4, original.Pixels.Length);
        Assert.Throws<InvalidDataException>(() => Canvas.PreviewOriginal([0, 0, 0], 1, 1, default));
        Assert.Throws<OperationCanceledException>(() => Canvas.PreviewOriginal(source, 880, 620, new CancellationToken(true)));
        Assert.Throws<InvalidDataException>(() => Canvas.Preview(source, 880, 620, new(880, 620, 0, 0), default));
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
        int refresh = view.IndexOf("bool retired = review.RetirePreview();", StringComparison.Ordinal);
        int original = view.IndexOf("ChatImageCanvasFit.PreviewOriginal(sourcePixels, width, height, ct)", StringComparison.Ordinal);
        int confirmable = view.IndexOf("review.MarkPreviewed(choice);", StringComparison.Ordinal);
        Assert.True(refresh >= 0 && original > refresh && confirmable > original);
        string compareOnly = view[original..view.IndexOf("if (CurrentChoice() is not", original, StringComparison.Ordinal)];
        Assert.Contains("scope.IsCurrent() && showOriginal.IsChecked == true", compareOnly);
        Assert.Contains("return;", compareOnly);
        Assert.Contains("showOriginal.Checked += (_, _) => RefreshPreview();", view);
        Assert.Contains("showOriginal.Unchecked += (_, _) => RefreshPreview();", view);
        Assert.Contains("showOriginal.IsChecked != true && review.CanUse(CurrentChoice())", view);
        Assert.Contains("showOriginal.IsChecked == true || !review.TryConfirm(CurrentChoice())", view);
        Assert.Contains("reviewCancellation.Cancel();", view);
        Assert.Contains("chosenLayout, ct, chosenBackground", view);
        int confirm = view.IndexOf("ContentDialogResult.Primary", StringComparison.Ordinal);
        int compare = view.IndexOf("savedPixels.AsSpan().SequenceEqual(outputPixels)", StringComparison.Ordinal);
        int save = view.IndexOf("StillReviewed() && !await session.SavePaddedImageCopyAsync(owner, source, selectedPath", StringComparison.Ordinal);
        Assert.True(confirm >= 0 && compare > confirm && save > compare);
        Assert.Contains("ct, chosenBackground, chosenColor", view);
        Assert.Contains("customColor.TextChanged += (_, _) => { if (background.SelectedIndex == 3) RefreshPreview(); };", view);
        Assert.Contains("ChatImageCanvasFit.ParseCustomColor(customColor.Text)", view);
        Assert.Contains("new(plan, paint, color)", view);
        Assert.Contains("canvas-color-", persistence);
        Assert.Contains("ChatImageCanvasFit.IsValidBackground(background, custom)", persistence);
        Assert.Contains("canvas-white-", persistence);
        Assert.Contains("canvas-black-", persistence);
        Assert.Contains("HistoryStore.SaveReviewedChatImageCopy(owner, checkpoint", persistence);
        Assert.Contains("if (!committed) DocumentFileIntake.DiscardWindowsStage(stage.SafeFileHandle)", persistence);
        Assert.DoesNotContain("Generate", view);
        Assert.DoesNotContain("File.Write", view);
    }
}
