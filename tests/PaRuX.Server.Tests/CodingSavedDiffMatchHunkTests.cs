using System.Reflection;
using PaRuX.Services;
using Xunit;
using Snapshot = PaRuX.Services.CodingHunkReviewPlanner.SavedDiffSnapshot;
using Match = PaRuX.Services.CodingHunkReviewPlanner.SavedDiffChangedLine;
using ReviewPage = PaRuX.Services.CodingHunkReviewPlanner.SavedDiffHunkReviewPage;
using SearchSide = PaRuX.Services.CodingHunkReviewPlanner.SavedDiffSearchSide;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedDiffMatchHunkTests
{
    private static string File(string path, string body) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n" + body;
    private const string Prefix = "@@ -0,0 +1,2 @@\n+prefix one\n+prefix two\n";
    private const string Shifted = "@@ -10,3 +12,3 @@\n before\n-needle old\n+needle new\n needle context\n";

    [Theory]
    [InlineData("-needle old", 11, null)]
    [InlineData("+needle new", null, 13)]
    [InlineData(" needle context", 12, 14)]
    public void The_current_literal_match_opens_its_exact_old_new_or_context_record(string row, int? old, int? current)
    {
        var snapshot = Assert.IsType<Snapshot>(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("code.cs", Prefix + Shifted)));
        var match = Assert.Single(snapshot.SearchAllLines(row[1..])!.Results);
        Assert.True(CanOpen(snapshot, match, 0));
        var page = Assert.IsType<ReviewPage>(Open(snapshot, match, 0));
        Assert.True(snapshot.OwnsHunkReviewPage(page, 0));
        Assert.Equal("code.cs", page.FileLabel);
        Assert.Equal((10, 12, 4), (page.OldStart, page.NewStart, page.RecordCount));
        var exact = Assert.Single(page.Rows, found => found.IsMatch);
        Assert.Equal((row, old, current), (exact.EscapedRecord, exact.OldLine, exact.NewLine));
    }

    [Fact]
    public void An_exact_match_from_a_later_search_page_opens_the_containing_hunk_record_page()
    {
        string many = string.Concat(Enumerable.Repeat("+needle\n", 129));
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("code.cs",
            "@@ -1 +1,130 @@\n base\n" + many + Shifted.Replace("-10,3 +12,3", "-10,3 +139,3", StringComparison.Ordinal)))!;
        var page = snapshot.SearchChangedLines("needle", SearchSide.Added)!;
        var later = page.AdjacentPage(forward: true)!;
        var match = later.Results[0];
        Assert.Equal(128, later.FirstOffset);
        Assert.Equal(130, match.Line);
        var hunk = Assert.IsType<ReviewPage>(Open(snapshot, match, 0));
        Assert.Equal((1, 2, 129), (hunk.HunkNumber, hunk.HunkCount, hunk.FirstRecord));
        var matched = Assert.Single(hunk.Rows, row => row.IsMatch);
        Assert.Equal(130, matched.NewLine);
        Assert.Null(matched.OldLine);
        Assert.True(hunk.HasEarlierRecords);
        Assert.True(hunk.HasLaterHunk);
    }

    [Fact]
    public void Scope_changes_and_an_identical_looking_foreign_match_never_choose_another_file()
    {
        string diff = File("first.cs", Prefix + Shifted) + File("other.cs", Prefix + Shifted);
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        var match = Assert.Single(snapshot.SearchChangedLines("needle", SearchSide.Removed, 2)!.Results);
        Assert.True(CanOpen(snapshot, match, 2));
        Assert.Equal("other.cs", Assert.IsType<ReviewPage>(Open(snapshot, match, 2)).FileLabel);
        foreach (int invalidScope in new[] { -1, 0, 1, 3 })
        {
            Assert.False(CanOpen(snapshot, match, invalidScope));
            Assert.Null(Open(snapshot, match, invalidScope));
        }
        var copy = match with { };
        var foreign = Assert.Single(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!
            .SearchChangedLines("needle", SearchSide.Removed, 2)!.Results);
        Assert.False(CanOpen(snapshot, copy, 2));
        Assert.Null(Open(snapshot, copy, 2));
        Assert.False(CanOpen(snapshot, foreign, 2));
        Assert.Null(Open(snapshot, foreign, 2));
        var otherSide = Assert.Single(snapshot.SearchChangedLines("needle", SearchSide.Added, 2)!.Results);
        Assert.Equal("+needle new", Assert.Single(Assert.IsType<ReviewPage>(Open(snapshot, otherSide, 2)).Rows,
            row => row.IsMatch).EscapedRecord);
    }

    // Keep an exact-prior run executable rather than failing merely at compilation.
    private static bool CanOpen(Snapshot snapshot, Match match, int scope) =>
        typeof(Snapshot).GetMethod("CanOpenContainingSearchHunk", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.Invoke(snapshot, [match, scope]) is true;
    private static ReviewPage? Open(Snapshot snapshot, Match match, int scope) =>
        typeof(Snapshot).GetMethod("OpenContainingSearchHunk", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.Invoke(snapshot, [match, scope]) as ReviewPage;
}
