using System.Reflection;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedSourceHunkTests
{
    internal static string Diff =>
        Section("first.cs", "FIRST") + Section("other.cs", "OTHER");

    private static string Section(string path, string tag) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n"
        + $"@@ -1 +1 @@\n-early\n+{tag} early\n"
        + "@@ -20,12 +20,13 @@\n"
        + string.Concat(Enumerable.Range(20, 7).Select(n => $" ctx{n}\n"))
        + $"-{tag} old\n+{tag} new\n+{tag} added\n"
        + string.Concat(Enumerable.Range(28, 4).Select(n => $" ctx{n}\n"));

    [Theory]
    [InlineData(1, false, "27", "first.cs", "+FIRST new", null, 27)]
    [InlineData(2, false, "28", "other.cs", "+OTHER added", null, 28)]
    [InlineData(2, true, "27", "other.cs", "-OTHER old", 27, null)]
    [InlineData(1, true, "28", "first.cs", " ctx28", 28, 29)]
    public void Opens_exact_file_hunk_page_and_side(int file, bool old, string line,
        string label, string record, int? before, int? after)
    {
        var snapshot = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(Diff));
        var page = Assert.IsType<CodingHunkReviewPlanner.SavedDiffHunkReviewPage>(Open(snapshot, line, file, old));
        Assert.Equal(label, page.FileLabel);
        Assert.Equal(2, page.HunkNumber);
        Assert.Equal(before == 27 ? 1 : 9, page.FirstRecord);
        var selected = Assert.Single(page.Rows, row => row.IsMatch);
        Assert.Equal(record, selected.EscapedRecord);
        Assert.Equal(before, selected.OldLine);
        Assert.Equal(after, selected.NewLine);
        Assert.Null(snapshot.MoveHunkReview(page, 3 - file, changeHunk: true, forward: false));
        var earlier = Assert.IsType<CodingHunkReviewPlanner.SavedDiffHunkReviewPage>(
            snapshot.MoveHunkReview(page, file, changeHunk: true, forward: false));
        Assert.Equal(1, earlier.HunkNumber);
        Assert.DoesNotContain(earlier.Rows, row => row.IsMatch);
    }

    [Fact]
    public void Refuses_ambiguous_file_missing_side_and_unaccounted_file_frame()
    {
        var snapshot = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(Diff));
        Assert.NotNull(Open(snapshot, "31", 1, true));
        Assert.Null(Open(snapshot, "31", 0, true));
        Assert.Null(Open(snapshot, "31", 3, true));
        Assert.Null(Open(snapshot, "32", 1, true));
        var damaged = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(Diff.Replace("@@ -1 +1 @@\n", "@@ -1 +1 @@suffix\n", StringComparison.Ordinal)));
        Assert.NotNull(damaged.LocateSourceLine("27", 1, false));
        Assert.Null(Open(damaged, "27", 1, false));
    }

    private static CodingHunkReviewPlanner.SavedDiffHunkReviewPage? Open(
        CodingHunkReviewPlanner.SavedDiffSnapshot snapshot, string line, int file, bool old) =>
        typeof(CodingHunkReviewPlanner.SavedDiffSnapshot)
            .GetMethod("OpenContainingSourceHunk", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.Invoke(snapshot, [line, file, old]) as CodingHunkReviewPlanner.SavedDiffHunkReviewPage;
}
