using PaRuX.Services;
using Xunit;
using static PaRuX.Services.CodingHunkReviewPlanner;

namespace PaRuX.Server.Tests;

public sealed class CodingFindingLiteralFilterTests
{
    private static CodingReviewHunk Read() => Assert.Single(Parse(
        "diff --git a/fixture.txt b/fixture.txt\n--- a/fixture.txt\n+++ b/fixture.txt\n"
        + "@@ -8,3 +8,3 @@ HeaderOnly\n context value\n"
        + "-saved\\notes\\draft\n+Saved\\notes\\draft\t  \n footer value\n"));

    [Theory]
    [InlineData(" context + not a change\n+blank or text", 1)]
    [InlineData(" - context only\n-removal", 2)]
    [InlineData("-old\n+new", 3)]
    [InlineData(" unchanged + text\n unchanged - text", 0)]
    public void Composition_uses_only_admitted_change_markers(string body, int expected)
    {
        Assert.Equal(expected, (int)ClassifySnapshotBlock(new PickerHunkText("@@ added - removed", body)));
    }

    [Fact]
    public void Composition_refines_the_same_read_only_snapshot_without_replacing_other_filters()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.SelectiveHunkReview.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int filter = view.IndexOf("void ApplyFindingDiffFilters()", StringComparison.Ordinal);
        int toggle = view.IndexOf("void ToggleContext()", filter, StringComparison.Ordinal);
        Assert.True(filter >= 0 && toggle > filter);
        string scope = view[filter..toggle];
        Assert.Contains("if (!isCurrent() || clearingFindingDiffFilters) return;", scope);
        Assert.Contains("composition is null || compositions[i] == composition", scope);
        Assert.Contains("!onlyReportedLines || coversReportedLines", scope);
        Assert.Contains("MatchesLiteralChangedText", scope);
        Assert.Contains("MatchesChangedText", scope);
        Assert.Contains("RenderFindingDiffSelection(0)", scope);
        Assert.DoesNotContain("await ", scope);
        Assert.Contains("compositionFilter.SelectedIndex = 0;", view);
    }

    [Fact]
    public void Literal_filter_finds_source_characters_without_interpreting_display_escapes()
    {
        var hunk = Read();
        var display = Assert.Single(FormatPickerHunks([hunk])!);
        Assert.Contains(@"Saved\\notes\\draft\t\s\s", display.Body);
        Assert.False(MatchesChangedText(display, @"Saved\notes\draft"));
        Assert.True(MatchesChangedText(display, @"saved\\notes\\draft\t\s\s"));
        Assert.True(MatchesLiteralChangedText(hunk, "Saved\\notes\\draft\t  ", ChangedSide.Additions));
        Assert.False(MatchesLiteralChangedText(hunk, @"Saved\\notes\\draft\t\s\s", ChangedSide.Both));
        Assert.True(MatchesLiteralChangedText(hunk, "  ", ChangedSide.Additions));
        Assert.False(MatchesLiteralChangedText(hunk, "  ", ChangedSide.Removals));
        Assert.Equal(display, Assert.Single(FormatPickerHunks([hunk])!));
    }

    [Theory]
    [InlineData("  ", 0, true)]
    [InlineData("  ", 1, true)]
    [InlineData("  ", 2, false)]
    [InlineData("   ", 0, false)]
    [InlineData("", 2, true)]
    [InlineData(@"\t", 2, true)]
    [InlineData(@"\s", 2, true)]
    public void Display_search_distinguishes_indentation_from_empty_filter_and_escaped_whitespace(
        string query, int side, bool expected)
    {
        var hunk = Assert.Single(Parse("diff --git a/layout.txt b/layout.txt\n--- a/layout.txt\n+++ b/layout.txt\n"
            + "@@ -1,2 +1,2 @@ Header   Only\n     unchanged context\n"
            + "-\toldLabel  \n+  newLabel\n"));
        var display = Assert.Single(FormatPickerHunks([hunk])!);
        Assert.Equal(expected, MatchesChangedText(display, query, (ChangedSide)side));
    }

    [Theory]
    [InlineData("Saved", 1, true)]
    [InlineData("saved", 1, false)]
    [InlineData("saved", 2, true)]
    [InlineData("Saved", 2, false)]
    [InlineData("", 0, true)]
    [InlineData("\t", 1, true)]
    [InlineData("context value", 0, false)]
    [InlineData("HeaderOnly", 0, false)]
    [InlineData("\n", 0, false)]
    [InlineData("\r", 0, false)]
    [InlineData("\u2028", 0, false)]
    [InlineData("", 99, false)]
    public void Literal_filter_applies_exact_case_side_and_one_line_bounds(string query, int side, bool expected) =>
        Assert.Equal(expected, MatchesLiteralChangedText(Read(), query, (ChangedSide)side));

    [Fact]
    public void Literal_query_is_bounded_even_for_repeated_source_text()
    {
        string run = new('r', MaximumChangedTextFilterLength + 1);
        var hunk = Assert.Single(Parse("diff --git a/fixture.txt b/fixture.txt\n--- a/fixture.txt\n+++ b/fixture.txt\n"
            + "@@ -1 +1 @@\n-old\n+" + run + "\n"));
        Assert.True(MatchesLiteralChangedText(hunk, run[..MaximumChangedTextFilterLength], ChangedSide.Both));
        Assert.False(MatchesLiteralChangedText(hunk, run, ChangedSide.Both));
    }

    [Fact]
    public void Finding_dialog_filters_the_admitted_parallel_snapshot_and_preserves_ordinary_default()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.SelectiveHunkReview.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int admission = view.IndexOf("finding.ReadOnlyPreview(first, repeated, verified, finalFingerprint)", StringComparison.Ordinal);
        int literal = view.IndexOf("MatchesLiteralChangedText(repeated.Hunks[i], query, side)", StringComparison.Ordinal);
        Assert.True(admission >= 0 && literal > admission);
        string picker = view[admission..];
        Assert.Contains("bool literal = literalFilter.IsChecked == true;", picker);
        Assert.Contains("MatchesChangedText(hunk, filter.Text, side)", picker);
        Assert.Contains("literalFilter.IsChecked = false;", picker);
        Assert.DoesNotContain("ApplyAsync(", picker);
    }
}
