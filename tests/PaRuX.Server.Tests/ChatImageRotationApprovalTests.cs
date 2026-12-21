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
        string view = ReadRotationSource();
        Assert.Contains("showOriginal.Checked += (_, _) => { if (StillAllowed()) Refresh(); };", view);
        Assert.Contains("showOriginal.Unchecked += (_, _) => { if (StillAllowed()) Refresh(); };", view);
        Assert.Contains("bool StillReviewed() => StillAllowed() && !IsComparing() && review.CanSave(ReadChoice());", view);
        Assert.Contains("IsComparing() || !StillAllowed() || !review.TryConfirm(ReadChoice())", view);
        int start = view.IndexOf("void Refresh()", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string render = view[start..];
        Assert.Contains("var displayed = showingOriginal ? originalChoice : next;", render);
        Assert.Contains("PreviewBgra(original, width, height, displayed, ct)", view);
        Assert.Contains("if (originalPreview is null || (sideBySide && editedPreview?.Choice != next)) return;", render);
        Assert.Contains("review.MarkRendered(displayed);", render);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = !comparing && !next.IsIdentity;", render);
        Assert.DoesNotContain("SaveTransformedImageCopyAsync", render);
    }

    [Fact]
    public void Side_by_side_is_ordinary_only_and_reuses_the_exact_current_bounded_previews()
    {
        string view = ReadRotationSource();
        Assert.Contains("bool IsSideBySide() => storyboard is null && compare.IsChecked == true;", view);
        Assert.Contains("bool IsComparing() => showOriginal.IsChecked == true || IsSideBySide();", view);
        Assert.Contains("if (storyboard is null) content.Children.Add(comparison);", view);
        Assert.Contains("if (storyboard is null) content.Children.Add(compare);", view);
        string refresh = view[view.IndexOf("void Refresh()", StringComparison.Ordinal)..];
        int compare = refresh.IndexOf("if (comparing)", StringComparison.Ordinal);
        int noMiss = refresh.IndexOf("if (originalPreview is null || (sideBySide && editedPreview?.Choice != next)) return;", StringComparison.Ordinal);
        int reuse = refresh.IndexOf("cached.Choice == next", StringComparison.Ordinal);
        int transform = refresh.IndexOf("RenderPreview(displayed)", StringComparison.Ordinal);
        int allowed = refresh.IndexOf("if (!StillAllowed() || ReadChoice() != next", StringComparison.Ordinal);
        int paint = refresh.IndexOf("originalThumbnail.Source = originalPreview;", StringComparison.Ordinal);
        Assert.True(compare >= 0 && noMiss > compare && reuse > noMiss && transform > reuse
            && allowed > transform && paint > allowed);
        Assert.Contains("editedThumbnail.Source = editedPreview?.Bitmap;", refresh);
        Assert.Contains("AutomationProperties.SetName(originalThumbnail, originalLabel.Text);", refresh);
        Assert.Contains("AutomationProperties.SetName(editedThumbnail, editedLabel.Text);", refresh);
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

    [Fact]
    public void Undo_reset_restores_exact_reviewed_rotation_and_tones_without_touching_source()
    {
        byte[] source = [10, 20, 33, 255, 0, 0, 0, 0, 12, 39, 55, 100, 1, 21, 33, 250, 4, 5, 6, 9, 20, 25, 30, 60];
        byte[] snapshot = source.ToArray();
        var original = new ChatImageQuarterTurn.Choice(0, false, false, false, 100);
        var adjusted = new ChatImageQuarterTurn.Choice(1, true, true, true, 110, 125, 120, 115);
        var history = new ChatImageQuarterTurn.EditHistory();
        var review = new ChatImageQuarterTurn.Review();
        history.Record(original);
        history.Record(adjusted);
        history.Record(original); // Reset.
        review.MarkRendered(original);

        var restored = Assert.IsType<ChatImageQuarterTurn.Choice>(history.Undo());
        Assert.Equal(adjusted, restored);
        Assert.False(review.TryConfirm(restored));
        history.Record(restored); // Applying Undo refreshes the same settings, without erasing Redo.
        Assert.Equal(original, history.Redo());
        Assert.Equal(restored, history.Undo());
        var expected = ChatImageQuarterTurn.PreviewBgra(source, 3, 2, adjusted);
        var actual = ChatImageQuarterTurn.PreviewBgra(source, 3, 2, restored);
        Assert.Equal((expected.Width, expected.Height), (actual.Width, actual.Height));
        Assert.Equal(expected.Pixels, actual.Pixels);
        Assert.True(review.BeginPreview());
        review.MarkRendered(restored);
        Assert.True(review.TryConfirm(restored));
        Assert.True(review.CanSave(adjusted));
        Assert.Equal(snapshot, source);
    }

    [Fact]
    public void History_drops_redo_only_for_a_distinct_valid_edit_and_keeps_at_most_32_choices()
    {
        var original = new ChatImageQuarterTurn.Choice(0, false, false, false, 100);
        var rotated = original with { Turns = 1 };
        var alternate = original with { Mirror = true };
        var history = new ChatImageQuarterTurn.EditHistory();
        Assert.Null(history.Undo());
        Assert.Null(history.Redo());
        history.Record(original);
        history.Record(rotated);
        Assert.Equal(original, history.Undo());
        history.Record(original);
        history.Record(original with { Turns = 4 });
        Assert.True(history.CanRedo);
        history.Record(alternate);
        Assert.False(history.CanRedo);
        Assert.Equal(original, history.Undo());
        Assert.Equal(alternate, history.Redo());

        history = new();
        for (int i = 0; i < 80; i++) history.Record(original with { Turns = i % 4 });
        for (int i = 78; i >= 49; i--) Assert.Equal(original with { Turns = i % 4 }, history.Undo());
        Assert.Equal(original, history.Undo());
        Assert.Null(history.Undo());
        for (int i = 49; i < 80; i++) Assert.Equal(original with { Turns = i % 4 }, history.Redo());
        Assert.Null(history.Redo());
    }

    [Fact]
    public void History_buttons_are_local_to_exact_dialog_and_rerender_instead_of_saving()
    {
        string view = ReadRotationSource();
        Assert.Contains("Chat_ImageRotation_Undo", view);
        Assert.Contains("Chat_ImageRotation_Redo", view);
        Assert.Contains("undo.IsEnabled = !comparing && history.CanUndo;", view);
        Assert.Contains("redo.IsEnabled = !comparing && history.CanRedo;", view);
        int start = view.IndexOf("void ApplyHistory(", StringComparison.Ordinal);
        int end = view.IndexOf("void ResetPendingEdits()", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string apply = view[start..end];
        Assert.Contains("!StillAllowed() || IsComparing() || review.Accepted is not null", apply);
        Assert.Contains("if (StillAllowed()) Refresh();", apply);
        Assert.DoesNotContain("Save", apply);
        Assert.DoesNotContain("BitmapEncoder", apply);
    }
    [Fact]
    public void Original_comparison_locks_editing_and_does_not_change_the_pending_history()
    {
        string view = ReadRotationSource();
        Assert.Contains("showOriginal.Checked += (_, _) => { if (StillAllowed()) Refresh(); };", view);
        Assert.Contains("showOriginal.Unchecked += (_, _) => { if (StillAllowed()) Refresh(); };", view);
        Assert.Contains("if (!resetting && StillAllowed() && !IsComparing()) Refresh();", view);
        Assert.Contains("if (resetting || !reset.IsEnabled || !StillAllowed() || IsComparing()) return;", view);
        int step = view.IndexOf("void Step(", StringComparison.Ordinal);
        int refresh = view.IndexOf("void RefreshFromControl()", StringComparison.Ordinal);
        Assert.True(step >= 0 && refresh > step);
        Assert.Contains("if (!StillAllowed() || IsComparing()) return;", view[step..refresh]);
        Assert.Contains("left.IsEnabled = right.IsEnabled = mirror.IsEnabled = verticalMirror.IsEnabled = grayscale.IsEnabled =", view);
        Assert.Contains("brightness.IsEnabled = contrast.IsEnabled = midtones.IsEnabled = !comparing;", view);
        Assert.Contains("saturation.IsEnabled = !comparing && !next.Grayscale;", view);
        Assert.Contains("warmth.IsEnabled = !comparing && !next.Grayscale && next.Saturation != 0;", view);
        Assert.Contains("if (!comparing)\n                {\n                    review.MarkRendered(displayed);\n                    history.Record(next);", view.ReplaceLineEndings("\n"));
        Assert.Contains("reset.IsEnabled = !comparing && (next.Turns", view);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = !comparing && !next.IsIdentity;", view);
    }

    private static string ReadRotationSource()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.ImageRotation.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
