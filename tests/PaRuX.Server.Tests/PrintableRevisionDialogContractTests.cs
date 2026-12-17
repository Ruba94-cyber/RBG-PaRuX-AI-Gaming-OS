using System.Numerics;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PrintableRevisionDialogContractTests
{
    [Fact]
    public void Cached_chat_collapse_irrevocably_retires_the_printable_source_scope()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        string main = File.ReadAllText(Path.Combine(root.FullName, "src/PaRuX.App/MainWindow.xaml.cs"));
        Assert.Contains("chatPage.Visibility = Visibility.Collapsed", main);
        Assert.Contains("if (!IsLoaded || Visibility != Visibility.Visible || XamlRoot is not { } root", view);
        Assert.Contains("view.RegisterPropertyChangedCallback(VisibilityProperty", view);
        Assert.Contains("if (view.Visibility != Visibility.Visible) Revoke();", view);
        Assert.Contains("!Token.IsCancellationRequested && _view.IsLoaded", view);
        Assert.Contains("_view.Visibility == Visibility.Visible && ReferenceEquals(_view.XamlRoot, Root)", view);
        Assert.Contains("_view.UnregisterPropertyChangedCallback(VisibilityProperty, _visibilityCallback);", view);
    }

    [Fact]
    public void The_contextual_editor_validates_before_dismissing_and_dispatches_only_the_clicked_text()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableRevision.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("input.TextChanged += (_, _) => RefreshValidation();", view);
        Assert.Contains("dialog.IsPrimaryButtonEnabled = valid;", view);
        int click = view.IndexOf("dialog.PrimaryButtonClick +=", StringComparison.Ordinal);
        int show = view.IndexOf("await scope.ShowAsync(dialog)", StringComparison.Ordinal);
        Assert.True(click >= 0 && click < show);
        string gate = view[click..show];
        Assert.Contains("!scope.IsCurrent() || !Supported(proposed)", gate);
        Assert.Contains("args.Cancel = true;", gate);
        Assert.Contains("instruction = proposed;", gate);
        Assert.Contains("instruction is null || !scope.IsCurrent()", view);
    }
    [Fact]
    public void The_clicked_projected_center_and_action_are_immutable_review_values()
    {
        Vector2? pending = new Vector2(-4.2f, 3.1f);
        var receipt = PrintableStlViewport.RevisionReviewSelection.Capture(true, true, true, false, true, true, pending);
        Assert.NotNull(receipt);
        pending = new Vector2(8, 5);
        Assert.True(receipt!.Value.Hole);
        Assert.Equal(new Vector2(-4.2f, 3.1f), receipt.Value.PickedCenter);
        Assert.NotEqual(pending, receipt.Value.PickedCenter);
    }

    [Fact]
    public void The_preview_cannot_infer_a_default_hole_from_a_missing_stale_or_nonfinite_point()
    {
        Assert.Null(PrintableStlViewport.RevisionReviewSelection.Capture(true, true, true, false, true, true, null));
        Assert.Null(PrintableStlViewport.RevisionReviewSelection.Capture(true, true, true, false, false, true, new(1, 2)));
        Assert.Null(PrintableStlViewport.RevisionReviewSelection.Capture(true, true, true, false, true, false, new(1, 2)));
        Assert.Null(PrintableStlViewport.RevisionReviewSelection.Capture(true, true, true, false, true, true, new(float.NaN, 2)));
        Assert.Null(PrintableStlViewport.RevisionReviewSelection.Capture(true, false, true, false, true, true, new(1, 2)));
        Assert.Null(PrintableStlViewport.RevisionReviewSelection.Capture(true, true, false, false, false, true, null));
        Assert.Null(PrintableStlViewport.RevisionReviewSelection.Capture(false, true, true, true, false, true, null));
        Assert.Equal(new PrintableStlViewport.RevisionReviewSelection(true, null),
            PrintableStlViewport.RevisionReviewSelection.Capture(true, true, true, false, false, false, null));
        Assert.Equal(new PrintableStlViewport.RevisionReviewSelection(false, null),
            PrintableStlViewport.RevisionReviewSelection.Capture(false, true, true, false, true, true, new(1, 2)));
    }

    [Fact]
    public void Preview_handoff_dispatches_only_the_clicked_option_and_captured_center()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.PrintableViewport.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("PrintableStlViewport.RevisionReviewSelection? reviewed = null;", StringComparison.Ordinal);
        int show = view.IndexOf("await scope.ShowAsync(dialog)", start, StringComparison.Ordinal);
        int end = view.IndexOf("void Draw()", show, StringComparison.Ordinal);
        Assert.True(start >= 0 && show > start && end > show);
        string admission = view[start..show], handoff = view[show..end];
        Assert.Contains("reviewed = CaptureRevisionReview(hole: true);", admission);
        Assert.Contains("reviewed = CaptureRevisionReview(hole: false);", admission);
        Assert.Contains("!closed && scope.IsCurrent(), canEdit,", admission);
        Assert.Contains("if (!scope.IsCurrent() || ruler.IsChecked == true) return;", handoff);
        Assert.Contains("if (reviewed is not { } exact) return;", handoff);
        Assert.Contains("choice == ContentDialogResult.Primary && exact.Hole", handoff);
        Assert.Contains("choice == ContentDialogResult.Secondary && !exact.Hole", handoff);
        Assert.Contains("exact.PickedCenter", handoff);
        Assert.DoesNotContain("pick.IsChecked", handoff);
        Assert.DoesNotContain("picked", handoff);
        Assert.DoesNotContain("RevisePrintableAsync", handoff);
    }

}
