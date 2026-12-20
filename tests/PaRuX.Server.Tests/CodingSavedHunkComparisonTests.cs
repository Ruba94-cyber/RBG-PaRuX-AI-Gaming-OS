using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedHunkComparisonTests
{
    private static string File(string path, string body) => $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n" + body;
    private static CodingHunkReviewPlanner.SavedDiffSnapshot Saved(string body) =>
        Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("work.cs", body)));

    [Fact]
    public void Complete_sides_keep_their_own_coordinates_context_and_contents()
    {
        const string prefix = "@@ -0,0 +1,2 @@\n+prefix one\n+prefix two\n";
        const string subject = "@@ -10,3 +12,4 @@\n before\n--old\\name\n++new\t  \n+second\n after\n";
        var snapshot = Saved(prefix + subject);
        var page = snapshot.MoveHunkReview(snapshot.BeginHunkReview(0)!, 0, changeHunk: true, forward: true)!;
        var compare = Assert.IsType<CodingHunkReviewPlanner.SavedDiffHunkComparison>(snapshot.CompareHunk(page, 0));
        Assert.Equal(new[] { 10, 11, 12 }, compare.Before.Select(line => line.Line));
        Assert.Equal(new[] { 12, 13, 14, 15 }, compare.After.Select(line => line.Line));
        Assert.Equal(new[] { "before", @"-old\\name", "after" }, compare.Before.Select(line => line.EscapedSource));
        Assert.Equal(new[] { "before", @"+new\t\s\s", "second", "after" }, compare.After.Select(line => line.EscapedSource));
        Assert.All(compare.Before.Concat(compare.After),
            line => Assert.Equal(CodingHunkReviewPlanner.SavedDiffLineEnding.Lf, line.Ending));
    }

    [Fact]
    public void One_sided_hunks_have_no_invented_counterpart()
    {
        var add = Saved("@@ -0,0 +1,1 @@\n+added\n");
        var added = add.CompareHunk(add.BeginHunkReview(0)!, 0)!;
        Assert.Empty(added.Before);
        Assert.Equal(1, Assert.Single(added.After).Line);
        var remove = Saved("@@ -1,1 +0,0 @@\n-removed\n");
        var removed = remove.CompareHunk(remove.BeginHunkReview(0)!, 0)!;
        Assert.Empty(removed.After);
        Assert.Equal(1, Assert.Single(removed.Before).Line);
    }

    [Fact]
    public void All_crlf_body_rows_and_exact_side_missing_final_newline_are_distinct()
    {
        var snapshot = Saved("@@ -1,2 +1,2 @@\n unchanged\r\n-old EOF\n"
            + CodingHunkReviewPlanner.NoFinalNewline + "\n+new EOF\r\n");
        var pair = snapshot.CompareHunk(snapshot.BeginHunkReview(0)!, 0)!;
        Assert.Equal(new[] { CodingHunkReviewPlanner.SavedDiffLineEnding.CrLf,
            CodingHunkReviewPlanner.SavedDiffLineEnding.Missing }, pair.Before.Select(line => line.Ending));
        Assert.All(pair.After, line => Assert.Equal(CodingHunkReviewPlanner.SavedDiffLineEnding.CrLf, line.Ending));
        Assert.Equal("old EOF", pair.Before[1].EscapedSource);
        Assert.Equal("new EOF", pair.After[1].EscapedSource);
    }

    [Fact]
    public void Missing_context_terminator_belongs_to_both_exact_sides()
    {
        var snapshot = Saved("@@ -1,2 +1,2 @@\n-old\n+new\n contextEOF\n"
            + CodingHunkReviewPlanner.NoFinalNewline + "\n");
        var pair = snapshot.CompareHunk(snapshot.BeginHunkReview(0)!, 0)!;
        Assert.Equal(CodingHunkReviewPlanner.SavedDiffLineEnding.Missing, pair.Before[1].Ending);
        Assert.Equal(CodingHunkReviewPlanner.SavedDiffLineEnding.Missing, pair.After[1].Ending);
    }

    [Fact]
    public void Whole_hunk_is_independent_of_current_unified_record_page()
    {
        var snapshot = Saved("@@ -0,0 +1,9 @@\n" + string.Concat(Enumerable.Range(1, 9).Select(i => "+new " + i + "\n")));
        var first = snapshot.BeginHunkReview(0)!;
        var last = snapshot.MoveHunkReview(first, 0, changeHunk: false, forward: true)!;
        Assert.Equal(8, first.Rows.Count);
        Assert.Single(last.Rows);
        Assert.Equal(Enumerable.Range(1, 9), snapshot.CompareHunk(first, 0)!.After.Select(line => line.Line));
        Assert.Equal(Enumerable.Range(1, 9), snapshot.CompareHunk(last, 0)!.After.Select(line => line.Line));
    }

    [Fact]
    public void Retargeted_or_copied_hunk_handles_cannot_read_either_side()
    {
        string payload = File("one.cs", "@@ -1 +1 @@\n-old\n+new\n") + File("two.cs", "@@ -1 +1 @@\n-old\n+new\n");
        var snapshots = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(payload)!;
        var other = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(payload)!;
        var page = snapshots.BeginHunkReview(1)!;
        Assert.Null(snapshots.CompareHunk(page, 0));
        Assert.Null(snapshots.CompareHunk(page, 2));
        Assert.Null(other.CompareHunk(page, 1));
        Assert.Null(snapshots.CompareHunk(page with { }, 1));
        Assert.NotNull(snapshots.CompareHunk(page, 1));
    }

    [Theory]
    [InlineData(49, 3)]
    [InlineData(25, 380)]
    [InlineData(1, 1030)]
    public void Over_budget_comparison_never_returns_one_partial_side_but_unified_review_survives(int count, int width)
    {
        char content = width == 380 ? (char)9 : 'x'; // Escaped tabs test the display budget below the raw snapshot cap.
        var snapshot = Saved($"@@ -0,0 +1,{count} @@\n" + string.Concat(Enumerable.Repeat("+" + new string(content, width) + "\n", count)));
        var page = snapshot.BeginHunkReview(0)!;
        Assert.Null(snapshot.CompareHunk(page, 0));
        Assert.NotEmpty(page.Rows);
    }

    [Fact]
    public void Unsupported_binary_or_mixed_endings_does_not_become_a_text_pair()
    {
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot("diff --git a/file.bin b/file.bin\nBinary files a/file.bin and b/file.bin differ\n"));
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("work.cs", "@@ -1 +1 @@\n-LF\n+CRLF\r\n")));
    }
}
