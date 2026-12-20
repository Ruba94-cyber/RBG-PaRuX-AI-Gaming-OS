using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedDiffFileNavigationWiringTests
{
    [Fact]
    public void File_scope_is_only_a_current_projection_of_the_exact_verified_snapshot()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string source = File.ReadAllText(Path.Combine(directory.FullName, relative));
        int review = source.IndexOf("private async Task ViewSavedCodingDiffAsync(", StringComparison.Ordinal);
        int verified = source.IndexOf("string.Equals(expectedDiff, exact, StringComparison.Ordinal)", review, StringComparison.Ordinal);
        int picker = source.IndexOf("CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact)", review, StringComparison.Ordinal);
        int changed = source.IndexOf("fileScope.SelectionChanged +=", review, StringComparison.Ordinal);
        Assert.True(review >= 0 && verified > review && picker > verified && changed > picker);
        int content = source.IndexOf("dialog = new ContentDialog", changed, StringComparison.Ordinal);
        Assert.True(content > changed);
        string selection = source[changed..content];
        Assert.Contains("if (!OwnsReview()) { RetireReview(); return; }", selection);
        Assert.Contains("if (fileScope.SelectedIndex == 0) selected = exact;", selection);
        Assert.Contains("selected = exact.Substring(file.Offset, file.Length);", selection);
        Assert.Contains("FormatSavedDiffWhitespace(selected)", selection);
        Assert.DoesNotContain("await ", selection);
        Assert.DoesNotContain("Apply", selection);
        Assert.DoesNotContain("Clipboard", selection);
        Assert.DoesNotContain("File.", selection);
        Assert.Contains("Visibility = files is null ? Visibility.Collapsed : Visibility.Visible", source[picker..changed]);
    }
}
