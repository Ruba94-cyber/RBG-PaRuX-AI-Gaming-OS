using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ChatImageRotationApprovalTests
{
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
