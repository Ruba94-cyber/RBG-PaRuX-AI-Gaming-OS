using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingHunkExactLineEndingTests
{
    private const string Header = "diff --git a/inventory.txt b/inventory.txt\n"
        + "--- a/inventory.txt\n+++ b/inventory.txt\n";

    [Theory]
    [InlineData("@@ -1 +1 @@\n-18 lamps\r\n+18 lamps\n")]
    [InlineData("@@ -1 +1 @@\n-18 lamps\n+24 lamps\r\n")]
    [InlineData("@@ -1,2 +1,2 @@\n Inventory\r\n-18 lamps\r\n+24 lamps\n")]
    [InlineData("@@ -1 +1 @@\n-18 lamps\n+24 lamps\n@@ -3 +3 @@\n-old label\r\n+new label\r\n")]
    [InlineData("@@ -1 +1 @@\n-18 lamps\n+24 lamps\r\n\\ No newline at end of file\n")]
    [InlineData("@@ -1 +1 @@\n-18 lamps\n+24\rlamps\n")]
    public void Mixed_or_unrepresentable_raw_line_endings_do_not_reach_the_picker(string patch)
    {
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(Header + patch));
    }

    [Theory]
    [InlineData("18 lamps\r\n", true, "24 lamps\r\n")]
    [InlineData("18 lamps\n", false, null)]
    public void Explicit_uniform_crlf_is_not_silently_normalized_to_a_different_worktree(string source, bool ready, string? candidate)
    {
        var hunks = CodingHunkReviewPlanner.Parse(Header + "@@ -1 +1 @@\n-18 lamps\r\n+24 lamps\r\n");
        var selected = new CodingReviewChoice(Assert.Single(hunks).Id, CodingHunkDecision.Accept);
        var preview = CodingSelectiveHunkPreview.Create("inventory.txt", source, hunks, [selected]);
        Assert.Equal(ready, preview.Ready);
        Assert.Equal(candidate, preview.CandidateText);
    }

    [Fact]
    public void A_crlf_section_does_not_inherit_the_previous_files_lf_witness()
    {
        const string second = "diff --git a/list.txt b/list.txt\n--- a/list.txt\n+++ b/list.txt\n@@ -1 +1 @@\n-a\r\n+b\r\n";
        var hunks = CodingHunkReviewPlanner.Parse(Header + "@@ -1 +1 @@\n-old label\n+new label\n" + second);
        Assert.Equal(new[] { "inventory.txt", "list.txt" }, hunks.Select(hunk => hunk.RelativePath));
    }

    [Fact]
    public void Kept_eof_marker_remains_visible_but_does_not_claim_a_terminated_line()
    {
        const string original = "18 lamps";
        var hunks = CodingHunkReviewPlanner.Parse(Header + "@@ -1 +1 @@\n-18 lamps\n\\ No newline at end of file\n+24 lamps\r\n");
        var selected = new CodingReviewChoice(Assert.Single(hunks).Id, CodingHunkDecision.Accept);
        var preview = CodingSelectiveHunkPreview.Create("inventory.txt", original, hunks, [selected]);
        Assert.True(preview.Ready);
        Assert.Equal("24 lamps\r\n", preview.CandidateText);
        var shown = Assert.Single(CodingHunkReviewPlanner.FormatPickerHunks(hunks)!);
        Assert.Contains("No newline at end of file", shown.Body);
    }
}
