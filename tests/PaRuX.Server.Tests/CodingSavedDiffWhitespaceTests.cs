using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedDiffWhitespaceTests
{
    [Theory]
    [InlineData("+x\t \n", @"+x\t\s\n" + "\n")]
    [InlineData("-x\r\n", @"-x\r\n" + "\n")]
    [InlineData("+a\rb", @"+a\rb\EOF")]
    [InlineData("+x", @"+x\EOF")]
    [InlineData("+x\u00A0\u2028\u2029\u200B", @"+x\u00A0\u2028\u2029\u200B\EOF")]
    [InlineData(@"+\t\s\n\r\EOF", @"+\\t\\s\\n\\r\\EOF\EOF")]
    [InlineData("\r\n\n", @"\r\n" + "\n" + @"\n" + "\n")]
    [InlineData("+😀\n", @"+😀\n" + "\n")]
    public void Projection_distinguishes_snapshot_records_and_literal_escape_spelling(string raw, string escaped) =>
        Assert.Equal(escaped, CodingHunkReviewPlanner.FormatSavedDiffWhitespace(raw));

    [Fact]
    public void Unsupported_or_overbudget_projection_never_returns_a_partial_view()
    {
        Assert.Null(CodingHunkReviewPlanner.FormatSavedDiffWhitespace(string.Empty));
        Assert.Null(CodingHunkReviewPlanner.FormatSavedDiffWhitespace(new string('a', 12_001)));
        Assert.Null(CodingHunkReviewPlanner.FormatSavedDiffWhitespace(new string('\u00A0', 6_000)));
        Assert.Null(CodingHunkReviewPlanner.FormatSavedDiffWhitespace("+incomplete \ud800"));
        Assert.Null(CodingHunkReviewPlanner.FormatSavedDiffWhitespace("+hidden \u202E"));
    }

    [Fact]
    public void Saved_modal_preserves_the_exact_raw_and_offers_only_a_nonselectable_projection()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        const string relative = "src/PaRuX.App/Views/ChatView.NativeCodingHandoff.cs";
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        var view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("private async Task ViewSavedCodingDiffAsync", StringComparison.Ordinal);
        int end = view.IndexOf("private sealed class CodingPublishedReviewRegion", start, StringComparison.Ordinal);
        string modal = view[start..end];
        Assert.Contains("Text = exact, IsReadOnly = true", modal);
        Assert.Contains("FormatSavedDiffWhitespace(exact)", modal);
        int projection = modal.IndexOf("var whitespaceText = new TextBlock", StringComparison.Ordinal);
        int render = modal.IndexOf("void RenderSavedSnapshotView()", StringComparison.Ordinal);
        int toggle = modal.IndexOf("showWhitespace.Toggled", StringComparison.Ordinal);
        int fileSelection = modal.IndexOf("fileScope.SelectionChanged", StringComparison.Ordinal);
        Assert.True(projection >= 0 && render > projection && toggle > render && fileSelection > toggle);
        Assert.Contains("IsTextSelectionEnabled = false", modal[projection..render]);
        string renderer = modal[render..toggle];
        Assert.Contains("whitespaceText.Text = show ? whitespace! : string.Empty", renderer);
        Assert.Contains("Display only, not a patch", renderer);
        Assert.Contains("readOnly.Visibility = show ? Visibility.Collapsed : Visibility.Visible", renderer);
        Assert.DoesNotContain("readOnly.Text =", renderer);
        string handler = modal[toggle..fileSelection];
        int guard = handler.IndexOf("if (!OwnsReview()) { RetireReview(); return; }", StringComparison.Ordinal);
        Assert.True(guard >= 0 && handler.IndexOf("RenderSavedSnapshotView();", StringComparison.Ordinal) > guard);
        Assert.DoesNotContain("await", handler);
        Assert.DoesNotContain("ReadReviewed", handler);
        Assert.DoesNotContain("readOnly.Text =", handler);
    }
}
