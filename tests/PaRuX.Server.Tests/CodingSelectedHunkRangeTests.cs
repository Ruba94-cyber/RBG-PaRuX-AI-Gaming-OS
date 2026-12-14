using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSelectedHunkRangeTests
{
    private const string Original = "one\ntwo\nthree\nfour\nfive\nsix\nseven\neight\nnine\nten\n";
    private const string Diff = """
        diff --git a/example.txt b/example.txt
        --- a/example.txt
        +++ b/example.txt
        @@ -1,0 +2,2 @@
        +extra A
        +extra B
        @@ -4 +6 @@
        -four
        +updated four
        @@ -6 +7,0 @@
        -six
        @@ -8,0 +10 @@
        +after eight
        @@ -10 +12 @@
        -ten
        +updated ten
        """ + "\n";

    [Fact]
    public void Selected_range_fixture_preserves_the_final_git_record_boundary()
    {
        Assert.Equal(5, CodingHunkReviewPlanner.Parse(Diff).Count);
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(Diff[..^1]));
    }

    [Fact]
    public void Rejected_insertion_does_not_shift_the_selected_result_ranges()
    {
        IReadOnlyList<CodingReviewHunk> hunks = CodingHunkReviewPlanner.Parse(Diff);
        CodingReviewChoice[] decisions = Choose(hunks, rejectIndex: 0);
        CodingHunkPreviewResult preview = CodingSelectiveHunkPreview.Create("example.txt", Original, hunks, decisions);
        Assert.True(preview.Ready);
        Assert.Equal("one\ntwo\nthree\nupdated four\nfive\nseven\neight\nafter eight\nnine\nupdated ten\n", preview.CandidateText);
        Assert.Equal("#2  @@ -4,1 +4,1 @@\n-four\n+updated four\n"
            + "#3  @@ -6,1 +5,0 @@\n-six\n"
            + "#4  @@ -8,0 +8,1 @@\n+after eight\n"
            + "#5  @@ -10,1 +10,1 @@\n-ten\n+updated ten\n",
            CodingHunkReviewPlanner.FormatAcceptedChanges(hunks, decisions));
    }

    [Fact]
    public void Rejected_deletion_keeps_its_original_line_and_only_accepted_insertions_shift_the_result()
    {
        IReadOnlyList<CodingReviewHunk> hunks = CodingHunkReviewPlanner.Parse(Diff);
        CodingReviewChoice[] decisions = Choose(hunks, rejectIndex: 2);
        CodingHunkPreviewResult preview = CodingSelectiveHunkPreview.Create("example.txt", Original, hunks, decisions);
        Assert.True(preview.Ready);
        Assert.Equal("one\nextra A\nextra B\ntwo\nthree\nupdated four\nfive\nsix\nseven\neight\nafter eight\nnine\nupdated ten\n", preview.CandidateText);
        Assert.Equal("#1  @@ -1,0 +2,2 @@\n+extra A\n+extra B\n"
            + "#2  @@ -4,1 +6,1 @@\n-four\n+updated four\n"
            + "#4  @@ -8,0 +11,1 @@\n+after eight\n"
            + "#5  @@ -10,1 +13,1 @@\n-ten\n+updated ten\n",
            CodingHunkReviewPlanner.FormatAcceptedChanges(hunks, decisions));
    }

    [Fact]
    public void All_accepted_ranges_keep_full_diff_positions_and_empty_ranges_can_start_at_zero()
    {
        IReadOnlyList<CodingReviewHunk> hunks = CodingHunkReviewPlanner.Parse(Diff);
        Assert.Contains("#5  @@ -10,1 +12,1 @@", CodingHunkReviewPlanner.FormatAcceptedChanges(hunks, Choose(hunks, -1)));

        var insertion = new CodingReviewHunk("prepend", "example.txt", 0, 0, 1, 1, "@@ -0,0 +1 @@", "+prefix");
        Assert.Equal("#1  @@ -0,0 +1,1 @@\n+prefix\n",
            CodingHunkReviewPlanner.FormatAcceptedChanges([insertion], Choose([insertion], -1)));
        CodingHunkPreviewResult prepended = CodingSelectiveHunkPreview.Create("example.txt", "all\n",
            [insertion], Choose([insertion], -1));
        Assert.True(prepended.Ready);
        Assert.Equal("prefix\nall\n", prepended.CandidateText);
        var deletion = new CodingReviewHunk("delete", "example.txt", 1, 1, 0, 0, "@@ -1 +0,0 @@", "-all");
        Assert.Equal("#1  @@ -1,1 +0,0 @@\n-all\n",
            CodingHunkReviewPlanner.FormatAcceptedChanges([deletion], Choose([deletion], -1)));
        CodingHunkPreviewResult deleted = CodingSelectiveHunkPreview.Create("example.txt", "all\n",
            [deletion], Choose([deletion], -1));
        Assert.True(deleted.Ready);
        Assert.Equal(string.Empty, deleted.CandidateText);
    }

    [Fact]
    public void End_of_file_insertion_uses_the_retained_preimage_length_after_a_rejected_removal()
    {
        const string changes = """
            diff --git a/example.txt b/example.txt
            --- a/example.txt
            +++ b/example.txt
            @@ -1 +0,0 @@
            -first
            @@ -2,0 +2 @@
            +last
            """ + "\n";
        IReadOnlyList<CodingReviewHunk> hunks = CodingHunkReviewPlanner.Parse(changes);
        CodingReviewChoice[] decisions = Choose(hunks, rejectIndex: 0);
        CodingHunkPreviewResult preview = CodingSelectiveHunkPreview.Create("example.txt", "first\nsecond\n", hunks, decisions);
        Assert.True(preview.Ready);
        Assert.Equal("first\nsecond\nlast\n", preview.CandidateText);
        Assert.Equal("#2  @@ -2,0 +3,1 @@\n+last\n", CodingHunkReviewPlanner.FormatAcceptedChanges(hunks, decisions));
    }

    [Fact]
    public void Result_ranges_outside_representable_coordinates_are_refused_not_clipped()
    {
        var tooLate = new CodingReviewHunk("at-limit", "example.txt", int.MaxValue, 0,
            int.MaxValue, 1, "@@ limit @@", "+out of range");
        Assert.Null(CodingHunkReviewPlanner.FormatAcceptedChanges([tooLate], Choose([tooLate], -1)));
    }

    private static CodingReviewChoice[] Choose(IReadOnlyList<CodingReviewHunk> hunks, int rejectIndex) =>
        hunks.Select((hunk, index) => new CodingReviewChoice(hunk.Id,
            index == rejectIndex ? CodingHunkDecision.Reject : CodingHunkDecision.Accept)).ToArray();
}
