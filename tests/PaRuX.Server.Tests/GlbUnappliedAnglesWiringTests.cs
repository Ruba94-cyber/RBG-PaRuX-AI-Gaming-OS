using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GlbUnappliedAnglesWiringTests
{
    [Fact]
    public void Editing_the_exact_angle_field_retires_the_previously_reviewed_copy()
    {
        string view = ReadView();
        Assert.Contains("exactAngles.TextChanged += (_, _) => Invalidate();", view);
        string invalidate = view[view.LastIndexOf("void Invalidate()", StringComparison.Ordinal)..];
        Assert.Contains("reviewVersion++;", invalidate);
        Assert.Contains("revised = null;", invalidate);
        Assert.Contains("matchesReview = null;", invalidate);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = false;", invalidate);
        Assert.Contains("Apply or clear the entered angles before reviewing a copy.", invalidate);
    }

    [Fact]
    public void An_unapplied_angle_cannot_admit_geometry_or_color_review()
    {
        string view = ReadView();
        Assert.Contains("bool HasChanges() => !HasUnappliedAngles()", view);
        Assert.Contains("|| !TryExactAxisSizes(out LocalGlbAxisSizes? exactSizes) || !HasChanges()) return;", view);
        Assert.Contains("eligible && !busy && !HasUnappliedAngles()", view);
        Assert.Contains("(!include || HasChanges())", view);
        Assert.Contains("(!include || (!HasUnappliedAngles() && CaptureDraft() == geometryDraft))", view);
        Assert.Contains("closed || busy || HasUnappliedAngles() || !StillHere()", view);
    }

    [Fact]
    public void Applying_identical_angles_or_restoring_previous_settings_discards_only_the_draft_and_requires_review()
    {
        string view = ReadView();
        string apply = view[view.IndexOf("void ApplyExactAngles()", StringComparison.Ordinal)..
            view.IndexOf("void RestoreReviewedSettings()", StringComparison.Ordinal)];
        Assert.Contains("exactAngles.Text = \"\";", apply);
        Assert.Contains("finally { resettingModel = false; }\n                Invalidate();", apply.Replace("\r\n", "\n"));
        Assert.Contains("&& (HasUnappliedAngles() || reviewed != CaptureDraft());", view);
        Assert.Contains("|| lastReviewedDraft is not { } settings || !CanRestoreDraft()) return;", view);
    }

    [Fact]
    public void Combined_color_review_requires_live_original_selection_and_the_same_geometry_at_save()
    {
        string view = ReadView();
        int start = view.IndexOf("colorReview.Click += async", StringComparison.Ordinal);
        int end = view.IndexOf("string ScaleLabel", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string review = view[start..end];
        Assert.Contains("bool include = includeTransform.IsChecked == true;", review);
        Assert.Contains("|| !TryExactAxisSizes(out var exactSizes)) return;", review);
        Assert.Contains("requestedReview == reviewVersion && SelectedColorPart() == part", review);
        Assert.Contains("(!include || (!HasUnappliedAngles() && CaptureDraft() == geometryDraft))", review);
        Assert.Contains("LocalGlbMaterialCopy.ReviewTransformed(source, part, color, edit, editToken)", review);
        Assert.Contains("LocalGlbMaterialCopy.Review(source, part, color, editToken)", review);
        Assert.Contains("if (closed || !StillHere() || !InputsMatch() || !session.CanSaveGlbCopy(owner)) return;", review);
        Assert.Contains("matchesReview = InputsMatch;", review);
        Assert.DoesNotContain("SaveTransformedGlbCopyAsync", review);
        Assert.Contains("bool ReviewStillOwned() => StillHere() && matchesReview?.Invoke() == true", view);
    }

    private static string ReadView()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.Glb.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
