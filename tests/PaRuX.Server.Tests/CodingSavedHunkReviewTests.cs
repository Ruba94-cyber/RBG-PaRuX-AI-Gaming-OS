using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedHunkReviewTests
{
    private static string File(string path, string body) => $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n" + body;
    private const string Shift = "@@ -0,0 +1,2 @@\n+prefix one\n+prefix two\n"
        + "@@ -10,3 +12,4 @@ method\n before\n-old\n+new one\n+new two\n after\n";

    [Fact]
    public void One_file_steps_through_exact_hunks_without_a_literal_search()
    {
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("work.cs", Shift))!;
        var first = snapshot.BeginHunkReview(0)!;
        Assert.Equal("work.cs", first.FileLabel);
        Assert.Equal((1, 2, 0, 0, 1, 2), (first.HunkNumber, first.HunkCount, first.OldStart, first.OldCount,
            first.NewStart, first.NewCount));
        Assert.Equal((2, 0), (first.Additions, first.Removals));
        Assert.All(first.Rows, row => Assert.Null(row.OldLine));
        Assert.False(first.HasEarlierHunk);
        Assert.Null(snapshot.MoveHunkReview(first, 0, changeHunk: true, forward: false));

        var second = snapshot.MoveHunkReview(first, 0, changeHunk: true, forward: true)!;
        Assert.Equal((2, 2, 10, 3, 12, 4), (second.HunkNumber, second.HunkCount, second.OldStart, second.OldCount,
            second.NewStart, second.NewCount));
        Assert.Equal((2, 1), (second.Additions, second.Removals));
        Assert.Equal(new[] { " before", "-old", "+new one", "+new two", " after" }, second.Rows.Select(row => row.EscapedRecord));
        Assert.Equal(new int?[] { 10, 11, null, null, 12 }, second.Rows.Select(row => row.OldLine));
        Assert.Equal(new int?[] { 12, null, 13, 14, 15 }, second.Rows.Select(row => row.NewLine));
        Assert.Null(snapshot.MoveHunkReview(second, 0, changeHunk: true, forward: true));
        Assert.Equal(1, snapshot.MoveHunkReview(second, 0, changeHunk: true, forward: false)!.HunkNumber);
    }

    [Fact]
    public void A_long_hunk_pages_all_exact_records_without_counting_EOF_or_fabricating_a_long_row()
    {
        string body = string.Concat(Enumerable.Range(1, 19).Select(index => "+" + (index switch
        {
            4 => "with\ttab  ",
            9 => new string('x', 1030),
            _ => "added " + index
        }) + "\n"));
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("work.cs", "@@ -0,0 +1,19 @@\n" + body
            + CodingHunkReviewPlanner.NoFinalNewline + "\n"))!;
        var page = snapshot.BeginHunkReview(0)!;
        Assert.Equal((1, 19, 8), (page.FirstRecord, page.RecordCount, page.Rows.Count));
        Assert.Equal(@"+with\ttab\s\s", page.Rows[3].EscapedRecord);
        Assert.Equal(19, page.Additions);
        Assert.False(page.HasEarlierRecords);
        Assert.True(page.HasLaterRecords);

        var middle = snapshot.MoveHunkReview(page, 0, changeHunk: false, forward: true)!;
        Assert.Equal(9, middle.FirstRecord);
        Assert.Equal(9, middle.Rows[0].NewLine);
        Assert.Null(middle.Rows[0].EscapedRecord);
        var end = snapshot.MoveHunkReview(middle, 0, changeHunk: false, forward: true)!;
        Assert.Equal((17, 19, 3), (end.FirstRecord, end.RecordCount, end.Rows.Count));
        Assert.Equal(19, end.Rows[2].NewLine);
        Assert.True(end.Rows[2].HasNoFinalNewline);
        Assert.False(end.HasLaterRecords);
        Assert.Null(snapshot.MoveHunkReview(end, 0, changeHunk: false, forward: true));
        Assert.Equal(9, snapshot.MoveHunkReview(end, 0, changeHunk: false, forward: false)!.FirstRecord);
        Assert.Equal(Enumerable.Range(1, 19), page.Rows.Concat(middle.Rows).Concat(end.Rows).Select(row => row.NewLine!.Value));
    }

    [Fact]
    public void Moving_to_another_hunk_restarts_at_its_first_record_not_the_previous_hunks_offset()
    {
        string many = string.Concat(Enumerable.Range(1, 10).Select(index => "+added " + index + "\n"));
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("work.cs",
            "@@ -0,0 +1,10 @@\n" + many + "@@ -12 +22 @@\n-old\n+new\n"))!;
        var firstHunk = snapshot.BeginHunkReview(0)!;
        var latePage = snapshot.MoveHunkReview(firstHunk, 0, changeHunk: false, forward: true)!;
        Assert.Equal(9, latePage.FirstRecord);
        var secondHunk = snapshot.MoveHunkReview(latePage, 0, changeHunk: true, forward: true)!;
        Assert.Equal((2, 1, 12, 22), (secondHunk.HunkNumber, secondHunk.FirstRecord, secondHunk.OldStart, secondHunk.NewStart));
        Assert.False(secondHunk.HasEarlierRecords);
        var back = snapshot.MoveHunkReview(secondHunk, 0, changeHunk: true, forward: false)!;
        Assert.Equal((1, 1), (back.HunkNumber, back.FirstRecord));
    }

    [Fact]
    public void File_scope_and_snapshot_instance_are_required_even_for_identical_hunk_text()
    {
        string second = "diff --git a/dir/My file.cs b/dir/My file.cs\n"
            + "--- a/dir/My file.cs\t\n+++ b/dir/My file.cs\t\n" + Shift;
        string exact = File("one.cs", Shift) + second;
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact)!;
        var replacement = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact)!;

        Assert.Null(snapshot.BeginHunkReview(0));
        Assert.Null(snapshot.BeginHunkReview(3));
        var page = snapshot.BeginHunkReview(1)!;
        Assert.Equal("one.cs", page.FileLabel);
        Assert.Null(snapshot.MoveHunkReview(page, 2, changeHunk: true, forward: true));
        Assert.Null(replacement.MoveHunkReview(page, 1, changeHunk: true, forward: true));
        Assert.Null(snapshot.MoveHunkReview(page with { }, 1, changeHunk: true, forward: true));
        Assert.Equal("dir/My file.cs", snapshot.BeginHunkReview(2)!.FileLabel);
    }

    [Theory]
    [InlineData("@@ -15 +18 @@bad-suffix\n-z\n+new\n")]
    [InlineData("@@ -15 +18,2 @@\n-z\n+new\n")]
    [InlineData("@@ -15 +18 @@\n-z\n+new")]
    [InlineData("@@ -2147483648 +14 @@\n-z\n+new\n")]
    public void A_malformed_later_hunk_cannot_produce_a_partial_stepper(string bad)
    {
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("work.cs", Shift + bad));
        if (bad.Contains("@@bad-suffix", StringComparison.Ordinal)) Assert.NotNull(snapshot);
        Assert.Null(snapshot?.BeginHunkReview(0));
    }

    [Fact]
    public void Long_known_header_refuses_navigation_without_replacing_the_original_snapshot_view()
    {
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("work.cs",
            "@@ -1 +1 @@ " + new string('x', 2000) + "\n-old\n+new\n"));
        Assert.NotNull(snapshot);
        Assert.Null(snapshot.BeginHunkReview(0));
    }

    [Fact]
    public void Deletion_lifecycle_has_no_new_rows_and_does_not_invent_coordinates()
    {
        const string deleted = "diff --git a/file.cs b/file.cs\ndeleted file mode 100644\nindex abcd123..0000000\n"
            + "--- a/file.cs\n+++ /dev/null\n@@ -1,2 +0,0 @@\n-first\n-last\n\\ No newline at end of file\n";
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(deleted)!;
        var page = snapshot.BeginHunkReview(0)!;
        Assert.Equal((0, 2, 0, 0), (page.Additions, page.Removals, page.NewStart, page.NewCount));
        Assert.Equal(new int?[] { 1, 2 }, page.Rows.Select(row => row.OldLine));
        Assert.All(page.Rows, row => Assert.Null(row.NewLine));
        Assert.True(page.Rows[1].HasNoFinalNewline);
    }
}
