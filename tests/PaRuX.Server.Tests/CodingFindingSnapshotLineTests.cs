using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingFindingSnapshotLineTests
{
    private static IReadOnlyList<CodingReviewHunk> Snapshot() => CodingHunkReviewPlanner.Parse("""
        diff --git a/main.cs b/main.cs
        index 1234..5678 100644
        --- a/main.cs
        +++ b/main.cs
        @@ -9,0 +10,2 @@
        +one
        +two
        @@ -15,2 +16,0 @@
        -old one
        -old two
        @@ -20,2 +20,2 @@
         context
        -before
        +after
        """ + "\n");

    [Theory]
    [InlineData(10, false, 0)]
    [InlineData(11, false, 0)]
    [InlineData(9, true, null)]
    [InlineData(15, true, 1)]
    [InlineData(16, true, 1)]
    [InlineData(16, false, null)]
    [InlineData(20, false, 2)]
    [InlineData(20, true, 2)]
    [InlineData(22, true, null)]
    public void Locates_a_line_in_its_exact_old_or_new_range_including_context(int line, bool oldSide, int? expected)
    {
        var selection = CodingHunkReviewPlanner.LocateSnapshotLine(Snapshot(), [0, 1, 2], line, oldSide);
        Assert.Equal(expected, selection?.OriginalIndex);
    }

    [Fact]
    public void Scope_never_jumps_to_a_hidden_block_or_accepts_duplicate_or_ambiguous_ranges()
    {
        var hunks = Snapshot();
        Assert.Null(CodingHunkReviewPlanner.LocateSnapshotLine(hunks, [1, 2], 10, oldSide: false));
        var selection = CodingHunkReviewPlanner.LocateSnapshotLine(hunks, [1, 2], 20, oldSide: true);
        Assert.Equal(new CodingHunkReviewPlanner.SnapshotBlock(2, 2, 2), selection);
        Assert.Null(CodingHunkReviewPlanner.LocateSnapshotLine(hunks, [0, 0], 10, oldSide: false));
        Assert.Null(CodingHunkReviewPlanner.LocateSnapshotLine(hunks, [0, 10], 10, oldSide: false));
        Assert.Null(CodingHunkReviewPlanner.LocateSnapshotLine([hunks[0], hunks[0]], [0, 1], 10, oldSide: false));
        Assert.Null(CodingHunkReviewPlanner.LocateSnapshotLine(hunks, [-1], 10, oldSide: false));
    }

    [Theory]
    [InlineData("1", true)]
    [InlineData("2147483647", true)]
    [InlineData("2147483648", false)]
    [InlineData("0", false)]
    [InlineData("-4", false)]
    [InlineData(" 4", false)]
    [InlineData("4,000", false)]
    [InlineData("4.1", false)]
    [InlineData("４", false)]
    [InlineData("4\0", false)]
    public void Parses_only_positive_plain_line_numbers(string input, bool valid) =>
        Assert.Equal(valid, CodingHunkReviewPlanner.TryParseSnapshotLine(input, out _));

    [Theory]
    [InlineData(0, 10, false, null, 10, "+one")]
    [InlineData(1, 15, true, 15, null, "-old one")]
    [InlineData(2, 20, true, 20, 20, " context")]
    [InlineData(2, 20, false, 20, 20, " context")]
    [InlineData(2, 21, false, null, 21, "+after")]
    [InlineData(2, 21, true, 21, null, "-before")]
    public void Focus_shows_one_exact_display_row_with_no_invented_counterpart(
        int block, int line, bool oldSide, int? oldExpected, int? newExpected, string content)
    {
        var hunks = Snapshot();
        var display = Assert.IsAssignableFrom<IReadOnlyList<CodingHunkReviewPlanner.PickerHunkText>>(
            CodingHunkReviewPlanner.FormatPickerHunks(hunks));
        var numbered = Assert.IsAssignableFrom<IReadOnlyList<CodingHunkReviewPlanner.NumberedPickerHunk>>(
            CodingHunkReviewPlanner.NumberPickerHunks(display, hunks));
        string result = Assert.IsType<string>(CodingHunkReviewPlanner.FocusNumberedSnapshotLine(numbered[block], line, oldSide));
        Assert.Equal((oldExpected?.ToString() ?? "").PadLeft(10) + " " + (newExpected?.ToString() ?? "").PadLeft(10)
            + "  | " + content, result);
        if (content.StartsWith(' '))
            Assert.DoesNotContain(content, numbered[block].ChangesOnly);
    }

    [Fact]
    public void Focus_refuses_absent_ambiguous_or_overlong_rows_instead_of_substituting_or_clipping()
    {
        var hunks = Snapshot();
        var display = CodingHunkReviewPlanner.FormatPickerHunks(hunks)!;
        var numbered = CodingHunkReviewPlanner.NumberPickerHunks(display, hunks)!;
        Assert.Null(CodingHunkReviewPlanner.FocusNumberedSnapshotLine(numbered[0], 10, oldSide: true));
        Assert.Null(CodingHunkReviewPlanner.FocusNumberedSnapshotLine(numbered[1], 15, oldSide: false));
        var duplicate = numbered[0] with { WithContext = numbered[0].WithContext + "\n" + numbered[0].WithContext };
        Assert.Null(CodingHunkReviewPlanner.FocusNumberedSnapshotLine(duplicate, 10, oldSide: false));
        var oversized = numbered[0] with { WithContext = numbered[0].WithContext.Replace("+one", "+" + new string('x', 1024)) };
        Assert.Null(CodingHunkReviewPlanner.FocusNumberedSnapshotLine(oversized, 10, oldSide: false));
        Assert.Contains("+two", CodingHunkReviewPlanner.FocusNumberedSnapshotLine(oversized, 11, oldSide: false));
    }

    [Fact]
    public void A_short_exact_row_can_be_focused_when_the_aggregate_numbered_preview_is_too_large()
    {
        string Context() => string.Concat(Enumerable.Repeat(" context\n", 739));
        var hunks = CodingHunkReviewPlanner.Parse(
            "diff --git a/main.cs b/main.cs\nindex 1234..5678 100644\n--- a/main.cs\n+++ b/main.cs\n"
            + "@@ -1,740 +1,740 @@\n" + Context() + "-before\n+after\n"
            + "@@ -1001,740 +1001,740 @@\n" + Context() + "-other before\n+other after\n");
        Assert.Equal(2, hunks.Count);
        var display = Assert.IsAssignableFrom<IReadOnlyList<CodingHunkReviewPlanner.PickerHunkText>>(
            CodingHunkReviewPlanner.FormatPickerHunks(hunks));
        Assert.Null(CodingHunkReviewPlanner.NumberPickerHunks(display, hunks));
        int chosen = Assert.IsType<CodingHunkReviewPlanner.SnapshotBlock>(
            CodingHunkReviewPlanner.LocateSnapshotLine(hunks, [1], 1740, oldSide: false)).OriginalIndex;
        Assert.Equal("".PadLeft(10) + " " + "1740".PadLeft(10) + "  | +other after",
            CodingHunkReviewPlanner.FocusNumberedSnapshotLine(display[chosen], hunks[chosen], 1740, oldSide: false));
        Assert.Null(CodingHunkReviewPlanner.FocusNumberedSnapshotLine(display[chosen], hunks[chosen], 740, oldSide: false));
        Assert.Null(CodingHunkReviewPlanner.FocusNumberedSnapshotLine(
            display[chosen] with { Body = display[chosen].Body.Replace("+other after", "invalid row") },
            hunks[chosen], 1740, oldSide: false));
    }

    [Fact]
    public void Locator_is_inside_the_verified_immutable_preview_and_only_changes_visible_snapshot_navigation()
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", "ChatView.SelectiveHunkReview.cs");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int accepted = view.IndexOf("finding.ReadOnlyPreview(first, repeated, verified, finalFingerprint)", StringComparison.Ordinal);
        int start = view.IndexOf("locateBlock.Click +=", StringComparison.Ordinal);
        Assert.True(accepted >= 0 && start > accepted);
        string locator = view[start..view.IndexOf("void ApplyFindingDiffFilters()", start, StringComparison.Ordinal)];
        Assert.Contains("if (!isCurrent()) return;", locator);
        Assert.Contains("LocateSnapshotLine(repeated.Hunks, matchingRows, line,", locator);
        Assert.Contains("oldSide: locateSide.SelectedIndex == 1", locator);
        Assert.Contains("selectedBlock = found.OriginalIndex;", locator);
        Assert.Contains("if (oneBlock.IsChecked == true) RenderFindingDiffSelection(0);", locator);
        Assert.Contains("else oneBlock.IsChecked = true;", locator);
        Assert.Contains("FocusNumberedSnapshotLine(numbered[found.OriginalIndex]", locator);
        Assert.Contains("FocusNumberedSnapshotLine(hunks[found.OriginalIndex]", locator);
        Assert.Contains("repeated.Hunks[found.OriginalIndex], line, oldSide)", locator);
        Assert.Contains("focusedLine.Text = focus;", locator);
        Assert.Contains("ClearLocatedLine();", locator);
        Assert.Contains("locateLine.TextChanged += (_, _) => ClearLocatedLine();", view);
        Assert.Contains("if (!oneAtATime || direction != 0) ClearLocatedLine();", view);
        Assert.DoesNotContain("await ", locator);
        Assert.DoesNotContain("File.", locator);
        Assert.DoesNotContain("Apply", locator);
    }
}
