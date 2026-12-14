using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingHunkCoordinateReviewTests
{
    private const string Header = "diff --git a/inventory.txt b/inventory.txt\n"
        + "--- a/inventory.txt\n+++ b/inventory.txt\n";
    private const string Insert = "@@ -0,0 +1 @@\n+Inventory\n";
    private const string Remove = "@@ -3 +3,0 @@\n-old label\n";
    private const string Replace = "@@ -5 +5 @@\n-18 lamps\n+24 lamps\n";

    [Theory]
    [InlineData("@@ -2 +9 @@\n-18 lamps\n+24 lamps\n")]
    [InlineData(Insert + "@@ -3 +2,0 @@\n-old label\n")]
    [InlineData(Insert + Remove + "@@ -5 +6 @@\n-18 lamps\n+24 lamps\n")]
    [InlineData("@@ -2 +2 @@\n-old label\n+label\n@@ -2 +2 @@\n-old label\n+label\n")]
    [InlineData("@@ -4 +4 @@\n-18 lamps\n+24 lamps\n@@ -2 +2 @@\n-old label\n+label\n")]
    public void Contradictory_or_crossing_line_ranges_do_not_make_a_review_picker(string body)
    {
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(Header + body));
    }

    [Theory]
    [InlineData("@@ -1,2 +1,2 @@\n-old shelf\n\\ No newline at end of file\n+new shelf\n second shelf\n")]
    [InlineData("@@ -1,2 +1,2 @@\n-old shelf\n+new shelf\n\\ No newline at end of file\n second shelf\n")]
    [InlineData("@@ -1 +1 @@\n-old shelf\n\\ No newline at end of file\n+new shelf\n@@ -3 +3 @@\n-old bins\n+new bins\n")]
    [InlineData("@@ -1 +1 @@\n-old shelf\n+new shelf\n\\ No newline at end of file\n@@ -3 +3 @@\n-old bins\n+new bins\n")]
    [InlineData("@@ -1 +1 @@\n-old shelf\n+\n\\ No newline at end of file\n")]
    public void Contradictory_end_of_file_markers_are_rejected_before_hunk_selection(string body)
    {
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(Header + body));
    }

    [Fact]
    public void Both_final_sides_can_end_without_a_delimiter_and_a_second_file_remains_independent()
    {
        const string body = "@@ -1 +1 @@\n-old shelf\n\\ No newline at end of file\n+new shelf\n\\ No newline at end of file\n";
        var hunk = Assert.Single(CodingHunkReviewPlanner.Parse(Header + body));
        var preview = CodingSelectiveHunkPreview.Create("inventory.txt", "old shelf", [hunk],
            [new(hunk.Id, CodingHunkDecision.Accept)]);
        Assert.True(preview.Ready);
        Assert.Equal("new shelf", preview.CandidateText);
        var second = Header.Replace("inventory.txt", "labels.txt", StringComparison.Ordinal);
        Assert.Equal(2, CodingHunkReviewPlanner.Parse(Header + body + second + Replace).Count);
    }

    [Fact]
    public void Full_picker_and_accepted_subset_show_their_own_exact_coordinates()
    {
        const string original = "A shelf\nB shelf\nold label\nD shelf\n18 lamps\n";
        var hunks = CodingHunkReviewPlanner.Parse(Header + Insert + Remove + Replace);
        var picker = CodingHunkReviewPlanner.FormatPickerHunks(hunks);
        Assert.NotNull(picker);
        Assert.Equal(new[] { "@@ -0,0 +1 @@", "@@ -3 +3,0 @@", "@@ -5 +5 @@" }, picker.Select(h => h.Header));

        var choices = new[]
        {
            new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Reject),
            new CodingReviewChoice(hunks[1].Id, CodingHunkDecision.Accept),
            new CodingReviewChoice(hunks[2].Id, CodingHunkDecision.Accept)
        };
        Assert.Equal("#2  @@ -3,1 +2,0 @@\n-old label\n#3  @@ -5,1 +4,1 @@\n-18 lamps\n+24 lamps\n",
            CodingHunkReviewPlanner.FormatAcceptedChanges(hunks, choices));
        var preview = CodingSelectiveHunkPreview.Create("inventory.txt", original, hunks, choices);
        Assert.True(preview.Ready);
        Assert.Equal("A shelf\nB shelf\nD shelf\n24 lamps\n", preview.CandidateText);
    }

    [Fact]
    public void Insertions_and_deletions_at_one_boundary_allow_adjacent_hunks_and_reset_per_file()
    {
        const string second = "diff --git a/labels.txt b/labels.txt\n--- a/labels.txt\n+++ b/labels.txt\n";
        var hunks = CodingHunkReviewPlanner.Parse(Header
            + Insert + "@@ -1 +1,0 @@\n-old first\n"
            + "@@ -1,0 +2 @@\n+New first\n"
            + second + "@@ -1 +1 @@\n-Lamp label\n+New label\n");
        Assert.Equal(new[] { "inventory.txt", "inventory.txt", "inventory.txt", "labels.txt" },
            hunks.Select(h => h.RelativePath));
    }
}
