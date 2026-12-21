using Xunit;

namespace PaRuX.Server.Tests;

// Source linkage contract only. This does not claim WinUI input/rendering acceptance.
public sealed class CodingSavedHunkReviewWiringTests
{
    [Fact]
    public void Hunk_review_is_mounted_only_on_a_verified_saved_diff_and_guards_every_navigation()
    {
        const string path = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, path));
        var start = view.IndexOf("private static Expander BuildSavedDiffHunkReview(", StringComparison.Ordinal);
        var end = view.IndexOf("private static string FormatSavedDiffContext", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string hunk = view[start..end];
        Assert.Contains("if (!OwnsPanel() || !panel.IsExpanded || !invoked.IsEnabled || current is not { } before) return;", hunk);
        Assert.Contains("snapshot.MoveHunkReview(before, fileScope.SelectedIndex, changeHunk: hunk, forward: forward)", hunk);
        Assert.Contains("fileScope.SelectionChanged += (_, _) =>", hunk);
        Assert.Contains("pendingJump = null;\n                Reset(panel.IsExpanded);", hunk.Replace("\r\n", "\n"));
        Assert.Contains("panel.Collapsed += (_, _) =>", hunk);
        Assert.Contains("pendingJump = null;\n                Reset(expanded: false);", hunk.Replace("\r\n", "\n"));
        Assert.Contains("current = page;", hunk);
        Assert.Contains("Render(expanded ? snapshot.BeginHunkReview(fileScope.SelectedIndex) : null, expanded);", hunk);
        Assert.Contains("snapshot.CompareHunk(exact, fileScope.SelectedIndex)", hunk);
        Assert.Contains("beforeText.Text = afterText.Text = comparisonCaption.Text = string.Empty;", hunk);
        Assert.Contains("panel.Unloaded += (_, _) =>", hunk);
        Assert.Contains("pendingJump = null;\n                Render(null, false);", hunk.Replace("\r\n", "\n"));
        Assert.Contains("if (!OwnsPanel() || !panel.IsExpanded) return;", hunk);
        Assert.Contains("IsTextSelectionEnabled = false", hunk);
        Assert.DoesNotContain("Clipboard", hunk);
        Assert.DoesNotContain("Apply", hunk);
        Assert.DoesNotContain("ReadAllText", hunk);
        Assert.DoesNotContain("RunGit", hunk);

        string dialog = view[view.IndexOf("private async Task ViewSavedCodingDiffAsync(", StringComparison.Ordinal)..];
        int check = dialog.IndexOf("!string.Equals(expectedDiff, exact, StringComparison.Ordinal)", StringComparison.Ordinal);
        int create = dialog.IndexOf("BuildSavedDiffHunkReview(snapshot, fileScope,", StringComparison.Ordinal);
        Assert.True(check >= 0 && create > check);
        Assert.Contains("dialog.Closed += (_, _) => reviewClosed = true;", dialog[..create]);
        Assert.Contains("BuildSavedDiffHunkReview(snapshot, fileScope, OwnsReview, RetireReview, out var openHunk)", dialog[create..]);
        Assert.Contains("!snapshot.OwnsHunkReviewPage(exact, fileScope.SelectedIndex)", hunk);
    }

    [Fact]
    public void Comparison_keeps_one_exact_focused_saved_row_and_clears_the_previous_render()
    {
        const string path = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, path));
        var start = view.IndexOf("void RenderComparison()", StringComparison.Ordinal);
        var end = view.IndexOf("void Render(CodingHunkReviewPlanner.SavedDiffHunkReviewPage?", start, StringComparison.Ordinal);
        string comparison = view[start..end];
        var clear = comparison.IndexOf("focusedComparisonRow.Text = string.Empty;", StringComparison.Ordinal);
        var compare = comparison.IndexOf("snapshot.CompareHunk(exact, fileScope.SelectedIndex)", StringComparison.Ordinal);
        var focus = comparison.IndexOf("exact.Rows.Where(row => row.IsMatch).Take(2).ToArray()", StringComparison.Ordinal);
        Assert.True(clear >= 0 && compare > clear && focus > compare);
        Assert.Contains("focusedComparisonRow.Visibility = Visibility.Collapsed;", comparison[..compare]);
        Assert.Contains("focused is [{ EscapedRecord: not null }]", comparison[focus..]);
        Assert.Contains("FormatSavedDiffContext(focused)", comparison[focus..]);
        Assert.Contains("focusedComparisonRow.Visibility = Visibility.Visible;", comparison[focus..]);
    }

    [Fact]
    public void Receipt_deadline_does_not_expire_an_admitted_dialog_but_all_previews_require_the_same_owner()
    {
        const string path = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, path))) directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, path));
        var start = view.IndexOf("private async Task ViewSavedCodingDiffAsync(", StringComparison.Ordinal);
        var end = view.IndexOf("private bool IsVisibleSavedFindingOwner(", start, StringComparison.Ordinal);
        string dialog = view[start..end];
        Assert.Contains("using var lifetime = new CancellationTokenSource();", dialog);
        Assert.Contains("CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token)", dialog);
        Assert.Contains("admission.CancelAfter(TimeSpan.FromSeconds(5));", dialog);
        Assert.Contains("ReadReviewedDispatchTaskAsync(peer, taskId, admission.Token)", dialog);
        Assert.Contains("ReadOwnedAsync(taskId, expectedResult, expectedDiff, OwnsAdmission,", dialog);
        Assert.Contains("bool OwnsReview() => !reviewClosed && !lifetime.IsCancellationRequested && Current()", dialog);
        Assert.Contains("&& PaRuXServerController.TryReadReviewedCoreIdentity() == peer;", dialog);
        Assert.Contains("bool OwnsAdmission() => !admission.IsCancellationRequested && OwnsReview();", dialog);
        Assert.Contains("if (OwnsReview()) await dialog.ShowAsync();", dialog);
        Assert.Contains("BuildSavedDiffChangedSearch(snapshot, fileScope, OwnsReview, RetireReview,", dialog);
        Assert.Contains("BuildSavedDiffSourceLineLocator(snapshot, fileScope,", dialog);
        Assert.Contains("if (!OwnsReview()) { RetireReview(); return; }", dialog);
        Assert.Contains("IsVisibleSavedDiffTrigger(trigger) ? trigger.XamlRoot : null", dialog);
        Assert.Contains("node is UIElement { Visibility: not Visibility.Visible }", dialog);
    }
}
