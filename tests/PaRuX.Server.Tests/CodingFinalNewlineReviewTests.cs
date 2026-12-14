using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingFinalNewlineReviewTests
{
    private const string Header = "diff --git a/demo.cs b/demo.cs\n--- a/demo.cs\n+++ b/demo.cs\n";
    private const string Marker = "\\ No newline at end of file\n";

    [Fact]
    public void Can_review_add_remove_or_preserve_exact_terminal_newline()
    {
        Check("old", "old\n", "@@ -1 +1 @@\n-old\n" + Marker + "+old\n", 1, 1);
        Check("original\nold", "original\nnew\n", "@@ -2 +2 @@\n-old\n" + Marker + "+new\n", 1, 1);
        Check("original\r\nold\r\n", "original\r\nnew", "@@ -2 +2 @@\n-old\n+new\n" + Marker, 1, 1);
        Check("old", "new", "@@ -1 +1 @@\n-old\n" + Marker + "+new\n" + Marker, 2, 2);
        Check("before\nlast", "after\nlast", "@@ -1,2 +1,2 @@\n-before\n+after\n last\n" + Marker, 1, 0);
        Check("-old\n", "\\ No newline at end of file\n",
            "@@ -1 +1 @@\n--old\n+\\ No newline at end of file\n", 0, 0);
    }

    [Theory]
    [InlineData("@@ -1 +1 @@\n-old\n+new", "\n")]
    [InlineData("@@ -1 +0,0 @@\n-old", "\n")]
    [InlineData("@@ -1,2 +1,2 @@\n-old\n+new\n context", "\n")]
    [InlineData("@@ -1 +1 @@\n-old\n+new\n\\ No newline at end of file", "\n")]
    [InlineData("@@ -1 +1 @@\r\n-old\r\n+new", "\r\n")]
    public void Count_matching_final_fragments_without_the_transport_delimiter_require_a_fresh_diff(string truncated, string delimiter)
    {
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(Header + truncated));
        // Complete Git output can still describe a source with no final newline.
        Assert.Single(CodingHunkReviewPlanner.Parse(Header + truncated + delimiter));
    }

    [Fact]
    public void Rejecting_terminal_hunk_preserves_original_unterminated_line()
    {
        var hunks = CodingHunkReviewPlanner.Parse(Header + "@@ -1 +1 @@\n-first\n+changed\n"
            + "@@ -3 +3 @@\n-old\n" + Marker + "+new\n");
        var decisions = new[]
        {
            new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept),
            new CodingReviewChoice(hunks[1].Id, CodingHunkDecision.Reject)
        };
        var preview = CodingSelectiveHunkPreview.Create("demo.cs", "first\nmiddle\nold", hunks, decisions);
        Assert.True(preview.Ready, preview.Explanation);
        Assert.Equal("changed\nmiddle\nold", preview.CandidateText);
    }

    [Fact]
    public void Inconsistent_or_detached_eof_markers_never_authorize_candidate()
    {
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(Header + "@@ -1 +1 @@\n" + Marker + "-old\n+new\n"));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(Header + "@@ -1 +1 @@\n-old\n" + Marker + Marker + "+new\n"));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(Header + "@@ -1 +1 @@\n-old\n+new\n" + Marker.TrimEnd() + " extra\n"));
        Refuse("old\n", "@@ -1 +1 @@\n-old\n" + Marker + "+new\n");
        Refuse("old", "@@ -1 +1 @@\n-old\n+new\n" + Marker);
        Refuse("old\nlater\n", "@@ -1 +1 @@\n-old\n+new\n" + Marker);
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            Header + "@@ -1 +1 @@\n-old\n+\n" + Marker));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            Header + "@@ -1 +1,2 @@\n-old\n+new\n" + Marker + "+later\n"));
    }

    private static void Check(string original, string expected, string diff, int pickerMarkers, int finalMarkers)
    {
        var hunks = CodingHunkReviewPlanner.Parse(Header + diff);
        var choice = new[] { new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept) };
        var preview = CodingSelectiveHunkPreview.Create("demo.cs", original, hunks, choice);
        Assert.True(preview.Ready, preview.Explanation);
        Assert.Equal(expected, preview.CandidateText);
        var picker = Assert.Single(CodingHunkReviewPlanner.FormatPickerHunks(hunks)!);
        Assert.Equal(pickerMarkers, picker.Body.Split('\n').Count(line => line == Marker.TrimEnd()));
        string final = Assert.IsType<string>(CodingHunkReviewPlanner.FormatAcceptedChanges(hunks, choice));
        Assert.Equal(finalMarkers, final.Split('\n').Count(line => line == Marker.TrimEnd()));
    }

    private static void Refuse(string original, string diff)
    {
        var hunks = CodingHunkReviewPlanner.Parse(Header + diff);
        var choice = new[] { new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept) };
        var preview = CodingSelectiveHunkPreview.Create("demo.cs", original, hunks, choice);
        Assert.False(preview.Ready);
        Assert.Null(preview.CandidateText);
        Assert.Null(preview.CandidateSha256);
    }
}
