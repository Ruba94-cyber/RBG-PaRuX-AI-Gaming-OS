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
        Assert.Contains("fileScope.SelectionChanged += (_, _) => Reset(panel.IsExpanded);", hunk);
        Assert.Contains("panel.Collapsed += (_, _) => Reset(expanded: false);", hunk);
        Assert.Contains("current = page;", hunk);
        Assert.Contains("Render(expanded ? snapshot.BeginHunkReview(fileScope.SelectedIndex) : null, expanded);", hunk);
        Assert.Contains("snapshot.CompareHunk(exact, fileScope.SelectedIndex)", hunk);
        Assert.Contains("beforeText.Text = afterText.Text = comparisonCaption.Text = string.Empty;", hunk);
        Assert.Contains("panel.Unloaded += (_, _) => Render(null, false);", hunk);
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
        Assert.Contains("dialog.Closed += (_, _) => hunkReviewClosed = true;", dialog[..create]);
        Assert.Contains("() => !hunkReviewClosed && Current() && !lifetime.IsCancellationRequested", dialog[create..]);
        Assert.Contains("&& PaRuXServerController.TryReadReviewedCoreIdentity() == peer", dialog[create..]);
        Assert.Contains("() => { if (!hunkReviewClosed) Retire(); }", dialog[create..]);
    }
}
