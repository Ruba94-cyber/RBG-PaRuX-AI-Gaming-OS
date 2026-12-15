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
        Assert.DoesNotContain("await ", locator);
        Assert.DoesNotContain("File.", locator);
        Assert.DoesNotContain("Apply", locator);
    }
}
