using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageRotationApprovalTests
{
    [Fact]
    public void Original_comparison_retires_edited_approval_without_changing_adjustments()
    {
        byte[] source = [10, 20, 33, 255, 0, 0, 0, 0, 12, 39, 55, 100, 1, 21, 33, 250, 4, 5, 6, 9, 20, 25, 30, 60];
        byte[] snapshot = source.ToArray();
        var original = new ChatImageQuarterTurn.Choice(0, false, false, false, 100);
        var adjusted = original with { Turns = 1, Contrast = 125 };
        var picked = ChatImageQuarterTurn.PreviewBgra(source, 3, 2, adjusted);
        var neutral = ChatImageQuarterTurn.PreviewBgra(source, 3, 2, original);
        Assert.Equal((2, 3), (picked.Width, picked.Height));
        Assert.Equal((3, 2), (neutral.Width, neutral.Height));

        var review = new ChatImageQuarterTurn.Review();
        review.MarkRendered(adjusted);
        Assert.True(review.BeginPreview());
        review.MarkRendered(original);
        Assert.False(review.TryConfirm(adjusted));
        Assert.False(review.TryConfirm(original));
        Assert.True(review.BeginPreview());
        Assert.False(review.TryConfirm(adjusted));
        var back = ChatImageQuarterTurn.PreviewBgra(source, 3, 2, adjusted);
        Assert.Equal(picked.Pixels, back.Pixels);
        review.MarkRendered(adjusted);
        Assert.True(review.TryConfirm(adjusted));
        Assert.True(review.CanSave(adjusted));
        Assert.False(review.CanSave(original));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void Original_preview_is_not_a_saveable_view_and_uses_the_same_sampler()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ImageRotation.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("showOriginal.Checked += (_, _) => RefreshFromControl();", view);
        Assert.Contains("showOriginal.Unchecked += (_, _) => RefreshFromControl();", view);
        Assert.Contains("bool StillReviewed() => StillAllowed() && showOriginal.IsChecked != true && review.CanSave(ReadChoice());", view);
        Assert.Contains("showOriginal.IsChecked == true || !StillAllowed() || !review.TryConfirm(ReadChoice())", view);
        int start = view.IndexOf("void Refresh()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string render = view[start..];
        Assert.Contains("var displayed = comparing ? new ChatImageQuarterTurn.Choice(0, false, false, false,", render);
        Assert.Contains("PreviewBgra(original, width, height, displayed, ct)", render);
        Assert.Contains("review.MarkRendered(displayed);", render);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = !comparing && !next.IsIdentity;", render);
        Assert.DoesNotContain("SaveTransformedImageCopyAsync", render);
    }

    [Fact]
    public void ApprovalRequiresTheExactLastDrawnAlteration()
    {
        var review = new ChatImageQuarterTurn.Review();
        var original = new ChatImageQuarterTurn.Choice(0, false, false, false, 100);
        var rotated = original with { Turns = 1 };
        Assert.False(review.TryConfirm(rotated));
        Assert.False(review.CanSave(rotated));
        review.MarkRendered(original);
        Assert.False(review.TryConfirm(original));
        Assert.True(review.BeginPreview());
        review.MarkRendered(rotated);
        Assert.False(review.TryConfirm(rotated with { Brightness = 105 }));
        Assert.True(review.TryConfirm(rotated));
        Assert.True(review.CanSave(rotated));
        Assert.False(review.TryConfirm(rotated));
    }

    [Fact]
    public void EvenReturningToTheIdenticalControlStateAfterConfirmationRequiresANewReview()
    {
        var chosen = new ChatImageQuarterTurn.Choice(3, false, true, true, 135);
        var review = new ChatImageQuarterTurn.Review();
        review.MarkRendered(chosen);
        Assert.True(review.TryConfirm(chosen));
        Assert.False(review.BeginPreview());
        review.MarkRendered(chosen with { Brightness = 100 });
        review.MarkRendered(chosen);
        Assert.False(review.CanSave(chosen));
    }

    [Fact]
    public void ConfirmedPixelWorkIsTheSameBoundedTransformOfTheOwnedOriginal()
    {
        byte[] source = [10, 20, 33, 255, 0, 0, 0, 0, 12, 39, 55, 100, 1, 21, 33, 250, 4, 5, 6, 9, 20, 25, 30, 60];
        byte[] before = source.ToArray();
        var choice = new ChatImageQuarterTurn.Choice(1, false, true, true, 115);
        var fromChoice = ChatImageQuarterTurn.CopyBgra(source, 3, 2, choice);
        var fromExactSettings = ChatImageQuarterTurn.CopyBgra(source, 3, 2, 1,
            mirrorVertically: true, grayscale: true, brightnessPercent: 115);
        Assert.Equal(fromExactSettings.Pixels, fromChoice.Pixels);
        Assert.Equal((2, 3), (fromChoice.Width, fromChoice.Height));
        Assert.Equal(before, source);

        var review = new ChatImageQuarterTurn.Review();
        var invalid = choice with { Brightness = 151 };
        review.MarkRendered(invalid);
        Assert.False(review.TryConfirm(invalid));
        Assert.Throws<OperationCanceledException>(() => ChatImageQuarterTurn.CopyBgra(source, 3, 2, choice, new(true)));
    }

    [Fact]
    public void Saturation_only_requires_the_exact_rendered_value_and_new_value_retires_save()
    {
        var review = new ChatImageQuarterTurn.Review();
        var original = new ChatImageQuarterTurn.Choice(0, false, false, false, 100);
        var changed = original with { Saturation = 125 };
        Assert.True(original.IsIdentity);
        Assert.False(changed.IsIdentity);
        Assert.True(review.BeginPreview());
        review.MarkRendered(original);
        Assert.False(review.TryConfirm(changed));
        Assert.False(review.TryConfirm(original));
        Assert.True(review.BeginPreview());
        review.MarkRendered(changed);
        Assert.True(review.TryConfirm(changed));
        Assert.True(review.CanSave(changed));
        Assert.False(review.CanSave(changed with { Saturation = 150 }));
    }

    [Fact]
    public void Contrast_only_requires_exact_rendered_review_and_does_not_save_other_values()
    {
        var review = new ChatImageQuarterTurn.Review();
        var original = new ChatImageQuarterTurn.Choice(0, false, false, false, 100);
        var selected = original with { Contrast = 125 };
        Assert.True(original.IsIdentity);
        Assert.False(selected.IsIdentity);
        Assert.True(review.BeginPreview());
        review.MarkRendered(original);
        Assert.False(review.TryConfirm(original));
        Assert.False(review.TryConfirm(selected));
        Assert.True(review.BeginPreview());
        review.MarkRendered(selected);
        Assert.True(review.TryConfirm(selected));
        Assert.True(review.CanSave(selected));
        Assert.False(review.CanSave(selected with { Contrast = 130 }));
        Assert.False(review.CanSave(original));
    }
}
