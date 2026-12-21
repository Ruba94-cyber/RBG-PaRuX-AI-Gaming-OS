using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedDiffSearchTests
{
    private static string File(string path, string body) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n" + body;

    [Fact]
    public void Sole_matching_file_gets_an_exact_shortcut_only_from_all_saved_files()
    {
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(
            File("one.cs", "@@ -1 +1 @@\n-old\n+other\n")
            + File("two.cs", "@@ -1 +1 @@\n-before\n+needle\n"))!;
        var result = snapshot.SearchChangedLines("needle")!;
        Assert.Equal(2, result.MatchingFileScope(-1, currentScope: 0, scopeCount: 3));
        Assert.Null(result.MatchingFileScope(-1, currentScope: 2, scopeCount: 3));
        Assert.Null(result.MatchingFileScope(-1, currentScope: 0, scopeCount: 2));
        Assert.Null(snapshot.SearchChangedLines("absent")!.MatchingFileScope(-1, 0, 3));
        var both = snapshot.SearchChangedLines("e")!;
        Assert.Equal(2, both.MatchingFiles.Count);
        Assert.Null(both.MatchingFileScope(-1, 0, 3));
        Assert.Equal(1, both.MatchingFileScope(0, 0, 3));
        Assert.Equal(2, both.MatchingFileScope(1, 0, 3));
        Assert.Null(both.MatchingFileScope(2, 0, 3));
    }

    [Fact]
    public void Widening_restores_the_exact_selected_saved_record_across_result_pages()
    {
        string many = string.Concat(Enumerable.Repeat("+Needle\n", 129));
        string diff = File("early.cs", "@@ -1 +1,130 @@\n same\n" + many)
            + File("other.cs", "@@ -20,2 +20,2 @@\n same\n-Needle old\n+Needle new\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        var scoped = snapshot.SearchAllLines("needle", 2, ignoreCase: true)!;
        var all = snapshot.SearchAllLines("needle", ignoreCase: true)!;
        var moved = snapshot.LocateWidenedMatch(all, scoped, 1, 2);
        Assert.NotNull(moved);
        var target = moved.Value;
        Assert.Equal(131, target.Page.FirstOffset + target.Index + 1);
        Assert.Equal(scoped.Results[1], target.Page.Results[target.Index]);
        Assert.Equal("+Needle new", Assert.Single(snapshot.ReadMatchContext(target.Page.Results[target.Index])!,
            item => item.IsMatch).EscapedRecord);

        // A report with the same displayed spelling/coordinates from another
        // snapshot, a different file, or a changed query cannot locate this row.
        var foreign = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!.SearchAllLines("needle", 2, ignoreCase: true)!;
        Assert.Null(snapshot.LocateWidenedMatch(all, foreign, 1, 2));
        Assert.Null(snapshot.LocateWidenedMatch(all, scoped, 1, 1));
        Assert.Null(snapshot.LocateWidenedMatch(snapshot.SearchAllLines("old")!, scoped, 1, 2));
        Assert.Null(snapshot.LocateWidenedMatch(all, scoped, 2, 2));
    }

    [Fact]
    public void Narrowing_rebases_a_late_exact_match_and_refuses_a_lookalike_or_changed_search()
    {
        string many = string.Concat(Enumerable.Repeat("+Needle\n", 129));
        string diff = File("early.cs", "@@ -1 +1 @@\n-Previous\n+Needle\n")
            + File("other.cs", "@@ -1 +1,130 @@\n same\n" + many);
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        var all = snapshot.SearchAllLines("needle", ignoreCase: true)!.GoToMatch("130")!.Value;
        var scoped = snapshot.SearchAllLines("needle", 2, ignoreCase: true)!;
        var narrowed = snapshot.LocateNarrowedMatch(scoped, all.Page, all.Index, 2);
        Assert.NotNull(narrowed);
        var target = narrowed.Value;
        Assert.Equal(129, target.Page.FirstOffset + target.Index + 1);
        Assert.Equal(130, target.Page.Results[target.Index].Line);
        Assert.Equal(all.Page.Results[all.Index], target.Page.Results[target.Index]);
        Assert.Equal("+Needle", Assert.Single(snapshot.ReadMatchContext(target.Page.Results[target.Index])!,
            item => item.IsMatch).EscapedRecord);

        Assert.Null(snapshot.LocateNarrowedMatch(scoped, all.Page, all.Index, 1));
        Assert.Null(snapshot.LocateNarrowedMatch(scoped, all.Page, all.Index + 1, 2));
        Assert.Null(snapshot.LocateNarrowedMatch(snapshot.SearchAllLines("Needle", 2, ignoreCase: true)!, all.Page, all.Index, 2));
        Assert.Null(snapshot.LocateNarrowedMatch(snapshot.SearchAllLines("needle", 2)!, all.Page, all.Index, 2));
        Assert.Null(snapshot.LocateNarrowedMatch(snapshot.SearchChangedLines("needle", fileScopeIndex: 2, ignoreCase: true)!,
            all.Page, all.Index, 2));
        Assert.Null(snapshot.LocateNarrowedMatch(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!
            .SearchAllLines("needle", 2, ignoreCase: true)!, all.Page, all.Index, 2));
        Assert.Null(snapshot.LocateNarrowedMatch(scoped, all.Page with { }, all.Index, 2));
    }

    [Fact]
    public void Opt_in_case_insensitive_search_preserves_scope_paging_and_exact_rows()
    {
        string many = string.Concat(Enumerable.Repeat("+Needle\n", 129));
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(
            File("one.cs", "@@ -1 +1,130 @@\n Needle context\n" + many)
            + File("two.cs", "@@ -1 +1 @@\n-Needle old\n+other\n"))!;
        Assert.Empty(snapshot.SearchChangedLines("needle")!.Results);
        var page = snapshot.SearchChangedLines("needle", CodingHunkReviewPlanner.SavedDiffSearchSide.Added, 1, ignoreCase: true)!;
        Assert.Equal(129, page.Total);
        var later = page.AdjacentPage(forward: true)!;
        Assert.Equal("+Needle", Assert.Single(later.Results).EscapedRecord);
        Assert.Equal(130, Assert.Single(later.Results).Line);
        Assert.Single(snapshot.SearchContextLines("needle", 1, ignoreCase: true)!.Results);
        Assert.Single(snapshot.SearchAllLines("needle", 2, ignoreCase: true)!.Results);
    }

    [Fact]
    public void Saved_lifecycle_files_are_searchable_in_order_without_becoming_applicable_hunks()
    {
        const string added = "diff --git a/new.cs b/new.cs\nnew file mode 100644\nindex 0000000..1ab2cd3\n"
            + "--- /dev/null\n+++ b/new.cs\n@@ -0,0 +1,2 @@\n+needle start\n+needle tail\n"
            + CodingHunkReviewPlanner.NoFinalNewline + "\n";
        const string gone = "diff --git a/old file.cs b/old file.cs\ndeleted file mode 100755\nindex 1ab2cd3..0000000\n"
            + "--- a/old file.cs\t\n+++ /dev/null\n@@ -1 +0,0 @@\n-needle before\n";
        string diff = added + File("edited.cs", "@@ -8 +8 @@\n-needle edit\n+other\n") + gone;
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        Assert.Equal(new[] { "new.cs", "edited.cs", "old file.cs" },
            snapshot.NavigationFiles!.Select(file => file.Label));
        Assert.Collection(snapshot.SearchAllLines("needle")!.Results,
            row => Assert.Equal(new("new.cs", 1, true, "+needle start", false), row),
            row => Assert.Equal(new("new.cs", 2, true, "+needle tail", true), row),
            row => Assert.Equal(new("edited.cs", 8, false, "-needle edit", false), row),
            row => Assert.Equal(new("old file.cs", 1, false, "-needle before", false), row));
        var match = Assert.Single(snapshot.SearchChangedLines("needle",
            CodingHunkReviewPlanner.SavedDiffSearchSide.Removed, 3)!.Results);
        Assert.Equal(new(1, null, true, "-needle before", false), Assert.Single(snapshot.ReadMatchContext(match)!));
        var firstFile = snapshot.NavigationFiles![0];
        Assert.Equal(added, diff.Substring(firstFile.Offset, firstFile.Length));
        var lastFile = snapshot.NavigationFiles![2];
        Assert.Equal(gone, diff.Substring(lastFile.Offset, lastFile.Length));
        Assert.Empty(snapshot.SearchContextLines("needle", 1)!.Results);
        Assert.NotNull(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(added));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(added));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.ParseExactSpacedFileForReadOnlyReview(gone, "old file.cs"));
    }

    [Theory]
    [InlineData("new file mode 120000\nindex 0000000..1ab2cd3\n", "--- /dev/null\n+++ b/new.cs\n", "@@ -0,0 +1 @@\n+needle\n")]
    [InlineData("new file mode 100644\nindex 1ab2cd3..0000000\n", "--- /dev/null\n+++ b/new.cs\n", "@@ -0,0 +1 @@\n+needle\n")]
    [InlineData("new file mode 100644\nindex 0000000..0000000\n", "--- /dev/null\n+++ b/new.cs\n", "@@ -0,0 +1 @@\n+needle\n")]
    [InlineData("new file mode 100644\nindex 0000000..1ab2cd3\n", "--- /dev/null\n+++ b/not-new.cs\n", "@@ -0,0 +1 @@\n+needle\n")]
    [InlineData("new file mode 100644\nindex 0000000..1ab2cd3\n", "--- a/new.cs\n+++ b/new.cs\n", "@@ -0,0 +1 @@\n+needle\n")]
    [InlineData("new file mode 100644\nindex 0000000..1ab2cd3\n", "--- /dev/null\n+++ b/new.cs\n", "@@ -1 +1 @@\n-old\n+needle\n")]
    [InlineData("new file mode 100644\nindex 0000000..1ab2cd3\n", "--- /dev/null\n+++ b/new.cs\n", "@@ -0,0 +1 @@\n+needle\n@@ -0,0 +2 @@\n+tail\n")]
    [InlineData("deleted file mode 100644\nindex 1ab2cd3..0000000\n", "--- a/new.cs\n+++ /dev/null\n", "@@ -1 +1 @@\n-old\n+needle\n")]
    public void Inconsistent_lifecycle_section_leaves_whole_snapshot_unprojected(
        string metadata, string markers, string hunk)
    {
        string diff = File("early.cs", "@@ -1 +1 @@\n-old\n+needle\n")
            + "diff --git a/new.cs b/new.cs\n" + metadata + markers + hunk;
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff));
    }

    [Fact]
    public void All_saved_lines_come_from_one_snapshot_in_original_order_with_exact_coordinates()
    {
        string diff = File("one/same.cs", "@@ -10,2 +10,2 @@ needle header\n needle before\n-needle old\n+needle new\n")
            + File("two/same.cs", "@@ -30,2 +30,3 @@\n other\n+needle later addition\n needle later context\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        var result = snapshot.SearchAllLines("needle")!;
        Assert.Equal(5, result.Total);
        Assert.Collection(result.Results,
            row => { Assert.Equal("one/same.cs", row.FileLabel); Assert.Equal(10, row.OldContextLine); Assert.Equal(10, row.Line); },
            row => Assert.Equal(new("one/same.cs", 11, false, "-needle old", false), row),
            row => Assert.Equal(new("one/same.cs", 11, true, "+needle new", false), row),
            row => Assert.Equal(new("two/same.cs", 31, true, "+needle later addition", false), row),
            row => { Assert.Equal("two/same.cs", row.FileLabel); Assert.Equal(31, row.OldContextLine); Assert.Equal(32, row.Line); });
        Assert.Collection(result.MatchingFiles, file => Assert.Equal(new(1, "one/same.cs", 3), file),
            file => Assert.Equal(new(2, "two/same.cs", 2), file));
        var selected = snapshot.SearchAllLines("needle", 2)!;
        Assert.Empty(selected.MatchingFiles);
        Assert.Equal(2, selected.Total);
        Assert.All(selected.Results, row => Assert.Equal("two/same.cs", row.FileLabel));
        Assert.Equal(new(null, 31, true, "+needle later addition", false),
            Assert.Single(snapshot.ReadMatchContext(selected.Results[0])!, row => row.IsMatch));
        Assert.Null(snapshot.SearchAllLines("needle\nold"));
        Assert.Null(snapshot.SearchAllLines("needle", 3));
        Assert.Equal(3, snapshot.SearchChangedLines("needle")!.Total);
        Assert.Equal(2, snapshot.SearchContextLines("needle")!.Total);
    }

    [Fact]
    public void All_mode_counts_later_files_beyond_shared_result_cap_even_when_earlier_context_fills_it()
    {
        string diff = File("early.cs", "@@ -1,129 +1,130 @@\n"
                + string.Concat(Enumerable.Repeat(" needle context\n", 129)) + "+other\n")
            + File("later.cs", "@@ -1 +1 @@\n-no hit\n+needle later\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        var result = snapshot.SearchAllLines("needle")!;
        Assert.Equal(130, result.Total);
        Assert.Equal(CodingHunkReviewPlanner.SavedDiffSnapshot.MaximumSearchResults, result.Results.Count);
        Assert.All(result.Results, row => Assert.Equal("early.cs", row.FileLabel));
        Assert.Collection(result.MatchingFiles, file => Assert.Equal(new(1, "early.cs", 129), file),
            file => Assert.Equal(new(2, "later.cs", 1), file));
        Assert.Equal(new("later.cs", 1, true, "+needle later", false),
            Assert.Single(snapshot.SearchAllLines("needle", result.MatchingFiles[1].ScopeIndex)!.Results));
    }

    [Theory]
    [InlineData(false, 130, 2, 0)]
    [InlineData(true, 130, 2, 1)]
    public void Matching_file_counts_include_late_records_beyond_the_display_cap(
        bool context, int earlyCount, int lateCount, int lateOldLineOffset)
    {
        string earlyBody = context
            ? "@@ -1,131 +1,131 @@\n-old\n+new\n" + string.Concat(
                Enumerable.Range(1, earlyCount).Select(_ => " needle early context\n"))
            : "@@ -0,0 +1,130 @@\n" + string.Concat(
                Enumerable.Range(1, earlyCount).Select(_ => "+needle early change\n"));
        string lateBody = context
            ? "@@ -50,3 +50,3 @@\n-old\n+new\n needle late context\n needle late context\n"
            : "@@ -50 +50,2 @@\n-old\n+needle late change\n+needle late change\n";
        string diff = File("early/same.cs", earlyBody)
            + File("empty/same.cs", "@@ -1 +1 @@\n-no hit\n+no match\n")
            + File("late/same.cs", lateBody);
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        CodingHunkReviewPlanner.SavedDiffSearchResult? Find(int scope) => context
            ? snapshot.SearchContextLines("needle", scope)
            : snapshot.SearchChangedLines("needle", CodingHunkReviewPlanner.SavedDiffSearchSide.Added, scope);

        var all = Find(0)!;
        Assert.Equal(earlyCount + lateCount, all.Total);
        Assert.Equal(CodingHunkReviewPlanner.SavedDiffSnapshot.MaximumSearchResults, all.Results.Count);
        Assert.All(all.Results, row => Assert.Equal("early/same.cs", row.FileLabel));
        Assert.Collection(all.MatchingFiles,
            file => Assert.Equal(new(1, "early/same.cs", earlyCount), file),
            file => Assert.Equal(new(3, "late/same.cs", lateCount), file));

        var narrowed = Find(all.MatchingFiles[1].ScopeIndex)!;
        Assert.Equal(lateCount, narrowed.Total);
        Assert.Empty(narrowed.MatchingFiles);
        Assert.All(narrowed.Results, row => Assert.Equal("late/same.cs", row.FileLabel));
        Assert.Equal(50 + lateOldLineOffset, narrowed.Results[0].Line);
        Assert.Equal(context ? 51 : (int?)null, narrowed.Results[0].OldContextLine);
        Assert.Empty(Find(2)!.MatchingFiles);
        Assert.Empty(Find(2)!.Results);
    }

    [Fact]
    public void A_busy_single_file_can_reach_late_matches_and_return_with_exact_context()
    {
        const int count = 258;
        string diff = File("single.cs", $"@@ -0,0 +1,{count} @@\n" +
            string.Concat(Enumerable.Range(1, count).Select(i => "+needle " + i + "\n"))
            + CodingHunkReviewPlanner.NoFinalNewline + "\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        Assert.Null(snapshot.NavigationFiles);
        var first = snapshot.SearchAllLines("needle")!;
        Assert.Empty(first.MatchingFiles);
        Assert.Equal(count, first.Total);
        Assert.Equal(0, first.FirstOffset);
        Assert.Equal(128, first.Results.Count);
        Assert.Null(first.AdjacentPage(forward: false));

        var second = first.AdjacentPage(forward: true)!;
        Assert.Equal(count, second.Total);
        Assert.Equal(128, second.FirstOffset);
        Assert.Equal(Enumerable.Range(129, 128), second.Results.Select(item => item.Line));
        var last = second.AdjacentPage(forward: true)!;
        Assert.Equal(256, last.FirstOffset);
        Assert.Equal(new[] { 257, 258 }, last.Results.Select(item => item.Line));
        Assert.False(last.HasLaterPage);
        Assert.Null(last.AdjacentPage(forward: true));
        Assert.True(last.Results[1].HasNoFinalNewline);
        var context = snapshot.ReadMatchContext(last.Results[1])!;
        var target = Assert.Single(context, item => item.IsMatch);
        Assert.Equal(new(null, 258, true, "+needle 258", true), target);
        Assert.Null(snapshot.ReadMatchContext(last.Results[1] with { }));
        Assert.Equal(256, last.AdjacentPage(forward: false)!.Results[^1].Line);
        Assert.Equal(128, second.AdjacentPage(forward: false)!.Results[^1].Line);
    }

    [Fact]
    public void Later_pages_keep_the_exact_numbered_file_scope_and_removed_side()
    {
        string diff = File("before.cs", "@@ -1 +1 @@\n-needle outside\n+new\n")
            + File("focus.cs", "@@ -40,129 +40 @@\n"
                + string.Concat(Enumerable.Repeat("-needle exact\n", 129)) + "+needle added\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        var first = snapshot.SearchChangedLines("needle", CodingHunkReviewPlanner.SavedDiffSearchSide.Removed, 2)!;
        Assert.Equal(129, first.Total);
        Assert.Empty(first.MatchingFiles);
        var last = first.AdjacentPage(forward: true)!;
        Assert.Equal(129, last.Total);
        Assert.Equal(new("focus.cs", 168, false, "-needle exact", false), Assert.Single(last.Results));
        Assert.True(last.HasEarlierPage);
        Assert.Empty(last.MatchingFiles);
        Assert.Empty(snapshot.SearchContextLines("needle", fileScopeIndex: 2)!.Results);
    }

    [Fact]
    public void Direct_match_navigation_preserves_file_side_case_and_exact_context()
    {
        const int count = 258;
        string diff = File("outside.cs", "@@ -1 +1 @@\n-NEEDLE outside\n+new\n")
            + File("focus.cs", $"@@ -40,{count} +40 @@\n"
                + string.Concat(Enumerable.Range(1, count).Select(i => "-NEEDLE " + i + "\n"))
                + "+NEEDLE addition\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        var first = snapshot.SearchChangedLines("needle", CodingHunkReviewPlanner.SavedDiffSearchSide.Removed,
            fileScopeIndex: 2, ignoreCase: true)!;
        var jump = first.GetType().GetMethod("GoToMatch",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(jump);
        var go = Assert.IsType<(CodingHunkReviewPlanner.SavedDiffSearchResult Page, int Index)>(jump.Invoke(first, ["258"]));
        Assert.Equal(256, go.Page.FirstOffset);
        Assert.Equal(1, go.Index);
        var match = go.Page.Results[go.Index];
        Assert.Equal(new("focus.cs", 297, false, "-NEEDLE 258", false), match);
        Assert.Equal(new(297, null, true, "-NEEDLE 258", false),
            Assert.Single(snapshot.ReadMatchContext(match)!, item => item.IsMatch));
        var back = Assert.IsType<(CodingHunkReviewPlanner.SavedDiffSearchResult Page, int Index)>(jump.Invoke(go.Page, ["1"]));
        Assert.Equal(0, back.Index);
        Assert.Equal(40, back.Page.Results[back.Index].Line);
        foreach (string invalid in new[] { "", "0", "259", " 12", "1.0", "1,000", "+1", "١", "2147483648" })
            Assert.Null(jump.Invoke(first, [invalid]));
    }

    [Fact]
    public void Matching_file_counts_respect_existing_side_and_empty_filters()
    {
        string diff = File("old.cs", "@@ -1 +1 @@\n-needle\n+new\n")
            + File("new.cs", "@@ -1 +1 @@\n-old\n+needle\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        Assert.Equal(new(2, "new.cs", 1), Assert.Single(snapshot.SearchChangedLines("needle",
            CodingHunkReviewPlanner.SavedDiffSearchSide.Added)!.MatchingFiles));
        Assert.Equal(new(1, "old.cs", 1), Assert.Single(snapshot.SearchChangedLines("needle",
            CodingHunkReviewPlanner.SavedDiffSearchSide.Removed)!.MatchingFiles));
        Assert.Empty(snapshot.SearchContextLines("needle")!.MatchingFiles);
        var oneFile = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("old.cs", "@@ -1 +1 @@\n-needle\n+new\n"))!;
        Assert.Empty(oneFile.SearchChangedLines("needle")!.MatchingFiles);
    }

    [Fact]
    public void Find_changed_rows_across_files_keeps_exact_side_coordinates_and_ignores_context_and_headers()
    {
        string first = File("one/config.cs", "@@ -1 +1,2 @@\n breadcrumb\n+extra\n@@ -10,3 +11,3 @@ needle header\n context needle\n-needle old\n+needle new\n tail\n");
        string second = File("two/config.cs", "@@ -50 +50 @@\n-no match\n+needle second\n");
        var captured = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(first + second));
        Assert.Equal(2, captured.NavigationFiles?.Count);
        var result = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSearchResult>(captured.SearchChangedLines("needle"));
        Assert.Equal(3, result.Total);
        Assert.Collection(result.Results,
            row => Assert.Equal(new("one/config.cs", 11, false, "-needle old", false), row),
            row => Assert.Equal(new("one/config.cs", 12, true, "+needle new", false), row),
            row => Assert.Equal(new("two/config.cs", 50, true, "+needle second", false), row));
    }

    [Fact]
    public void Saved_context_finds_breadcrumbs_with_both_coordinates_without_claiming_a_change()
    {
        string first = File("one/config.cs",
            "@@ -10,3 +10,4 @@ needle header\n needle unchanged\n-old needle\n+new needle\n+extra\n needle tail\n");
        string second = File("two/config.cs", "@@ -50,2 +50,2 @@\n needle second\n-no match\n+other\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(first + second)!;
        var context = snapshot.SearchContextLines("needle")!;
        Assert.Equal(3, context.Total);
        Assert.Collection(context.Results,
            row => { Assert.Equal("one/config.cs", row.FileLabel); Assert.Equal(10, row.OldContextLine); Assert.Equal(10, row.Line); },
            row => { Assert.Equal("one/config.cs", row.FileLabel); Assert.Equal(12, row.OldContextLine); Assert.Equal(13, row.Line); },
            row => { Assert.Equal("two/config.cs", row.FileLabel); Assert.Equal(50, row.OldContextLine); Assert.Equal(50, row.Line); });
        Assert.All(context.Results, row => Assert.False(row.IsAddition));
        Assert.DoesNotContain(context.Results, row => row.EscapedRecord!.Contains("header"));
        Assert.Single(snapshot.SearchContextLines("needle", fileScopeIndex: 2)!.Results);
        Assert.All(snapshot.SearchChangedLines("needle")!.Results, row => Assert.Null(row.OldContextLine));

        var exact = context.Results[1];
        var surrounding = snapshot.ReadMatchContext(exact)!;
        var selected = Assert.Single(surrounding, row => row.IsMatch);
        Assert.Equal(12, selected.OldLine);
        Assert.Equal(13, selected.NewLine);
        Assert.Equal(" needle tail", selected.EscapedRecord);
        Assert.Null(snapshot.ReadMatchContext(exact with { }));
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(first + second)!.ReadMatchContext(exact));
    }

    [Fact]
    public void Saved_context_respects_the_exact_file_and_bound_and_keeps_final_line_metadata()
    {
        string early = File("early.cs", "@@ -1,135 +1,135 @@\n-needle old\n+needle new\n" + string.Concat(
            Enumerable.Range(1, 134).Select(i => " needle nearby " + i + "\n")));
        string late = File("late.cs", "@@ -2,2 +2,2 @@\n-old\n+new\n needle EOF\n" + CodingHunkReviewPlanner.NoFinalNewline + "\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(early + late)!;
        var whole = snapshot.SearchContextLines("needle")!;
        Assert.Equal(135, whole.Total);
        Assert.Equal(128, whole.Results.Count);
        Assert.All(whole.Results, record => Assert.Equal("early.cs", record.FileLabel));

        var exact = Assert.Single(snapshot.SearchContextLines("needle", fileScopeIndex: 2)!.Results);
        Assert.Equal("late.cs", exact.FileLabel);
        Assert.True(exact.HasNoFinalNewline);
        Assert.True(Assert.Single(snapshot.ReadMatchContext(exact)!, row => row.IsMatch).HasNoFinalNewline);
        Assert.Null(snapshot.SearchContextLines("needle", fileScopeIndex: 3));
        Assert.Null(snapshot.SearchContextLines("needle\nEOF"));
    }

    [Fact]
    public void A_single_file_can_be_searched_without_a_redundant_file_picker_and_live_paths_are_not_inferred()
    {
        string exact = File("src/test.txt", "@@ -0,0 +1,2 @@\n+case Sensitive\n+tab\tand trailing  \n" + CodingHunkReviewPlanner.NoFinalNewline + "\n");
        var captured = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact));
        Assert.Null(captured.NavigationFiles);
        Assert.Empty(captured.SearchChangedLines("sensitive")!.Results);
        Assert.Empty(captured.SearchChangedLines("src/test.txt")!.Results);
        Assert.Empty(captured.SearchChangedLines(@"\t")!.Results);
        var row = Assert.Single(captured.SearchChangedLines("\t")!.Results);
        Assert.Equal(2, row.Line);
        Assert.True(row.IsAddition);
        Assert.True(row.HasNoFinalNewline);
        Assert.Equal(@"+tab\tand trailing\s\s", row.EscapedRecord);
        Assert.Equal(1, captured.SearchChangedLines("  ")!.Total);
    }

    [Theory]
    [InlineData("My Project/notes.cs")]
    [InlineData("folder b/sub dir/notes.cs")]
    public void A_canonical_single_spaced_path_is_searchable_without_an_apply_or_file_picker(string path)
    {
        string exact = SpacedFile(path);
        var saved = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact));
        Assert.Null(saved.NavigationFiles);
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(exact));

        var changed = Assert.Single(saved.SearchChangedLines("needle",
            CodingHunkReviewPlanner.SavedDiffSearchSide.Added)!.Results);
        Assert.Equal(new CodingHunkReviewPlanner.SavedDiffChangedLine(path, 8, true, "+needle new", false), changed);
        var unchanged = Assert.Single(saved.SearchContextLines("needle")!.Results);
        Assert.Equal(7, unchanged.OldContextLine);
        Assert.Equal(7, unchanged.Line);
        Assert.Contains(saved.ReadMatchContext(changed)!, row => row.IsMatch && row.NewLine == 8);
    }

    [Fact]
    public void Mixed_spaced_and_ordinary_saved_files_are_searchable_in_exact_snapshot_order()
    {
        const string firstPath = "A Project/notes.cs", lastPath = "folder b/sub dir/notes.cs";
        string first = SpacedFile(firstPath);
        string middle = File("other.cs", "@@ -20 +20 @@\n-old\n+needle ordinary\n");
        string last = SpacedFile(lastPath);
        string exact = first + middle + last;
        var snapshot = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(exact));
        Assert.Equal(exact, string.Concat(snapshot.NavigationFiles!.Select(file => exact.Substring(file.Offset, file.Length))));
        Assert.Equal(new[] { first, middle, last },
            snapshot.NavigationFiles!.Select(file => exact.Substring(file.Offset, file.Length)));
        var matches = snapshot.SearchAllLines("needle")!;
        Assert.Equal(5, matches.Total);
        Assert.Equal(new[] { firstPath, "other.cs", lastPath },
            matches.MatchingFiles.Select(file => file.FileLabel));
        Assert.Equal(new[] { 7, 8, 20, 7, 8 }, matches.Results.Select(item => item.Line));
        Assert.Equal(8, Assert.Single(snapshot.SearchChangedLines("needle",
            CodingHunkReviewPlanner.SavedDiffSearchSide.Added, fileScopeIndex: 3)!.Results).Line);
        Assert.Contains(snapshot.ReadMatchContext(matches.Results[^1])!, row => row.IsMatch && row.NewLine == 8);
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("case-alias")]
    [InlineData("malformed-ordinary-tail")]
    [InlineData("malformed-spaced-tail")]
    [InlineData("binary-tail")]
    [InlineData("too-many-files")]
    public void Mixed_sections_refuse_partial_review_when_any_section_or_global_budget_is_invalid(string defect)
    {
        string first = SpacedFile("A Project/notes.cs");
        string tail = defect switch
        {
            "duplicate" => SpacedFile("A Project/notes.cs"),
            "case-alias" => SpacedFile("a project/notes.CS"),
            "malformed-ordinary-tail" => File("ordinary.cs", "@@ -1 +1,2 @@\n-old\n+new\n"),
            "malformed-spaced-tail" => SpacedFile("B Project/notes.CS").Replace("\t\n", "\n", StringComparison.Ordinal),
            "binary-tail" => "diff --git a/b.cs b/b.cs\nBinary files a/b.cs and b/b.cs differ\n",
            _ => string.Concat(Enumerable.Range(1, 64).Select(i => File(i + ".cs", "@@ -1 +1 @@\n-old\n+new\n")))
        };
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(first + tail));
    }

    [Theory]
    [InlineData("untabbed")]
    [InlineData("wrong-header")]
    [InlineData("wrong-marker")]
    [InlineData("reserved-segment")]
    [InlineData("terminator")]
    public void Spaced_saved_file_search_does_not_weaken_exact_diff_admission(string defect)
    {
        const string path = "My Project/notes.cs";
        string exact = SpacedFile(path);
        exact = defect switch
        {
            "untabbed" => exact.Replace("\t\n", "\n", StringComparison.Ordinal),
            "wrong-header" => exact.Replace($" b/{path}\n", " b/Xy Project/notes.cs\n", StringComparison.Ordinal),
            "wrong-marker" => exact.Replace("+++ b/My Project/", "+++ b/Xy Project/", StringComparison.Ordinal),
            "reserved-segment" => SpacedFile("CON.txt/My Project/notes.cs"),
            _ => exact[..^1]
        };
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact));
    }

    private static string SpacedFile(string path) =>
        $"diff --git a/{path} b/{path}\n--- a/{path}\t\n+++ b/{path}\t\n"
        + "@@ -7,2 +7,2 @@\n needle stays\n-old\n+needle new\n";

    [Fact]
    public void Long_changed_record_keeps_true_position_but_never_looks_like_a_complete_clipped_line()
    {
        var captured = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(File("wide.cs",
            "@@ -10 +10,2 @@\n-before\n+" + new string('x', 2_000) + "needle\n+needle bounded\n"))!;
        var result = captured.SearchChangedLines("needle")!;
        Assert.Equal(2, result.Total);
        Assert.Equal(10, result.Results[0].Line);
        Assert.Null(result.Results[0].EscapedRecord);
        Assert.Equal(11, result.Results[1].Line);
        Assert.Equal("+needle bounded", result.Results[1].EscapedRecord);
    }

    [Fact]
    public void Search_counts_all_admitted_matches_but_only_materializes_a_bounded_prefix()
    {
        string exact = File("bounded.cs", "@@ -12 +12,160 @@\n-old\n" + string.Concat(
            Enumerable.Range(1, 160).Select(i => "+match " + i + "\n")));
        var result = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact)!.SearchChangedLines("match")!;
        Assert.Equal(160, result.Total);
        Assert.Equal(128, result.Results.Count);
        Assert.Equal(12, result.Results[0].Line);
        Assert.Equal(139, result.Results[^1].Line);
    }

    [Fact]
    public void Change_type_filters_before_counting_and_capping_without_moving_coordinates()
    {
        string early = File("early.cs", "@@ -0,0 +1,160 @@\n" + string.Concat(
            Enumerable.Range(1, 160).Select(i => "+needle " + i + "\n")));
        string later = File("later.cs", "@@ -50,3 +50,2 @@\n context\n-needle removed\n-needle another\n+needle replacement\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(early + later)!;
        var both = snapshot.SearchChangedLines("needle")!;
        var added = snapshot.SearchChangedLines("needle", CodingHunkReviewPlanner.SavedDiffSearchSide.Added)!;
        var removed = snapshot.SearchChangedLines("needle", CodingHunkReviewPlanner.SavedDiffSearchSide.Removed)!;
        Assert.Equal(163, both.Total);
        Assert.Equal(161, added.Total);
        Assert.Equal(128, added.Results.Count);
        Assert.All(both.Results, row => Assert.True(row.IsAddition));
        Assert.Equal(2, removed.Total);
        Assert.Collection(removed.Results,
            row => Assert.Equal(new("later.cs", 51, false, "-needle removed", false), row),
            row => Assert.Equal(new("later.cs", 52, false, "-needle another", false), row));
        Assert.Null(snapshot.SearchChangedLines("needle", (CodingHunkReviewPlanner.SavedDiffSearchSide)99));
    }

    [Fact]
    public void Selected_saved_file_and_change_type_are_applied_before_capping_results()
    {
        string earlier = File("early/page.cs", "@@ -1,160 +1,160 @@\n" + string.Concat(
            Enumerable.Range(1, 160).Select(i => "-needle " + i + "\n"))
            + string.Concat(Enumerable.Repeat("+replacement\n", 160)));
        string later = File("later/page.cs",
            "@@ -40,3 +40,3 @@\n context\n-needle before\n+needle after\n context\n");
        var snapshot = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(earlier + later));
        Assert.Equal(161, snapshot.SearchChangedLines("needle", CodingHunkReviewPlanner.SavedDiffSearchSide.Removed)!.Total);
        var chosen = snapshot.SearchChangedLines("needle", CodingHunkReviewPlanner.SavedDiffSearchSide.Removed,
            fileScopeIndex: 2)!;
        Assert.Equal(1, chosen.Total);
        Assert.Equal(new("later/page.cs", 41, false, "-needle before", false), Assert.Single(chosen.Results));
        Assert.Equal(0, snapshot.SearchChangedLines("needle", CodingHunkReviewPlanner.SavedDiffSearchSide.Added,
            fileScopeIndex: 1)!.Total);
        Assert.Null(snapshot.SearchChangedLines("needle", fileScopeIndex: -1));
        Assert.Null(snapshot.SearchChangedLines("needle", fileScopeIndex: 3));
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(later)!.SearchChangedLines("needle", fileScopeIndex: 1));
    }

    [Fact]
    public void Exact_match_context_uses_original_coordinates_not_a_text_search_or_the_other_file()
    {
        const string firstBody = "@@ -1 +1,2 @@\n before unrelated\n+insert unrelated\n@@ -10,5 +11,5 @@\n before A\n unique first\n-needle\n+needle\n after A\n end A\n";
        string first = File("one/same.cs", firstBody);
        string second = File("two/same.cs", firstBody.Replace("first", "second", StringComparison.Ordinal));
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(first + second)!;
        var found = snapshot.SearchChangedLines("needle", CodingHunkReviewPlanner.SavedDiffSearchSide.Removed)!;
        Assert.Equal(2, found.Total);
        Assert.Collection(snapshot.ReadMatchContext(found.Results[0])!,
            row => Assert.Equal(new(10, 11, false, " before A", false), row),
            row => Assert.Equal(new(11, 12, false, " unique first", false), row),
            row => Assert.Equal(new(12, null, true, "-needle", false), row),
            row => Assert.Equal(new(null, 13, false, "+needle", false), row),
            row => Assert.Equal(new(13, 14, false, " after A", false), row));
        Assert.Equal(" unique second", snapshot.ReadMatchContext(found.Results[1])![1].EscapedRecord);
        Assert.Null(snapshot.ReadMatchContext(found.Results[1] with { }));
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(first + second)!.ReadMatchContext(found.Results[0]));
    }

    [Fact]
    public void Context_keeps_hunk_boundary_escaped_whitespace_and_final_newline_evidence()
    {
        string exact = File("wide.cs",
            "@@ -1 +1,2 @@\n-old prior block\n+new prior block\n+new prior block tail\n@@ -40,2 +41,2 @@\n "
            + new string('x', 2_000) + "\n-before\n+needle\t  \n" + CodingHunkReviewPlanner.NoFinalNewline + "\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(exact)!;
        var match = Assert.Single(snapshot.SearchChangedLines("needle")!.Results);
        Assert.Collection(snapshot.ReadMatchContext(match)!,
            row => Assert.Equal(new(40, 41, false, null, false), row),
            row => Assert.Equal(new(41, null, false, "-before", false), row),
            row => Assert.Equal(new(null, 42, true, @"+needle\t\s\s", true), row));
    }

    [Fact]
    public void Queries_that_cannot_be_exact_one_line_and_unadmitted_snapshots_never_yield_results()
    {
        string valid = File("first.cs", "@@ -1 +1 @@\n-old\n+needle\n");
        var captured = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(valid)!;
        foreach (string query in new[] { "", "two\nlines", "\r", "\u2028", "\u202e", "x\0y", new string('x', 121), "\uD800" })
            Assert.Null(captured.SearchChangedLines(query));
        string malformed = File("last.cs", "@@ -1 +1,2 @@\n-old\n+needle\n");
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(valid + malformed));
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(valid + File("FIRST.cs", "@@ -1 +1 @@\n-old\n+needle\n")));
    }
    [Theory]
    [InlineData(1024)]
    [InlineData(1025)]
    public void Adjacent_search_witness_keeps_full_scope_counts_and_exact_rows_at_and_over_the_bound(int total)
    {
        const int earlier = 300;
        int later = total - earlier;
        string first = File("early.cs", $"@@ -0,0 +1,{earlier} @@\n" +
            string.Concat(Enumerable.Repeat("+q\n", earlier)));
        string last = File("late.cs", $"@@ -0,0 +1,{later} @@\n" +
            string.Concat(Enumerable.Repeat("+q\n", later - 1)) + "+q\t \n" +
            CodingHunkReviewPlanner.NoFinalNewline + "\n");
        var snapshot = Assert.IsType<CodingHunkReviewPlanner.SavedDiffSnapshot>(
            CodingHunkReviewPlanner.ReadSavedDiffSnapshot(first + last));
        var page = snapshot.SearchChangedLines("q", CodingHunkReviewPlanner.SavedDiffSearchSide.Added)!;
        Assert.Equal(total, page.Total);
        Assert.Equal(new[]
        {
            new CodingHunkReviewPlanner.SavedDiffMatchingFile(1, "early.cs", earlier),
            new CodingHunkReviewPlanner.SavedDiffMatchingFile(2, "late.cs", later)
        }, page.MatchingFiles);
        var second = page.AdjacentPage(forward: true)!;
        Assert.Equal(129, second.Results[0].Line);
        var end = page.GoToMatch(total.ToString(System.Globalization.CultureInfo.InvariantCulture))!.Value;
        var lastRow = end.Page.Results[end.Index];
        Assert.Equal(new("late.cs", later, true, @"+q\t\s", true), lastRow);
        Assert.Equal(page.MatchingFiles, end.Page.MatchingFiles);
        Assert.Equal(new(null, later, true, @"+q\t\s", true),
            Assert.Single(snapshot.ReadMatchContext(lastRow)!, row => row.IsMatch));
        Assert.False(end.Page.HasLaterPage);
        Assert.Null(end.Page.AdjacentPage(forward: true));
        Assert.Null(snapshot.ReadMatchContext(lastRow with { }));
        Assert.Equal(page.Results.ToArray(), second.AdjacentPage(forward: false)!.Results.ToArray());
    }

    [Fact]
    public void An_evicted_page_keeps_its_original_query_side_case_scope_and_snapshot()
    {
        const int count = 170;
        string diff = File("first.cs", $"@@ -1,{count} +1,{count} @@\n"
            + string.Concat(Enumerable.Repeat("-q old\n", count))
            + string.Concat(Enumerable.Repeat("+Q new\n", count)))
            + File("second.cs", "@@ -20 +20 @@\n-Q old in another file\n+q new in another file\n");
        var snapshot = CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!;
        var first = snapshot.SearchChangedLines("q", CodingHunkReviewPlanner.SavedDiffSearchSide.Removed,
            fileScopeIndex: 1)!;
        var other = snapshot.SearchChangedLines("Q", CodingHunkReviewPlanner.SavedDiffSearchSide.Added,
            ignoreCase: true)!;
        Assert.Equal(count + 1, other.Total);
        var oldPage = first.AdjacentPage(forward: true)!;
        Assert.Equal(count, oldPage.Total);
        Assert.Empty(oldPage.MatchingFiles);
        Assert.All(oldPage.Results, row =>
        {
            Assert.Equal("first.cs", row.FileLabel);
            Assert.False(row.IsAddition);
            Assert.Equal("-q old", row.EscapedRecord);
        });
        var context = snapshot.ReadMatchContext(oldPage.Results[0]);
        Assert.Equal(129, Assert.Single(context!, row => row.IsMatch).OldLine);
        Assert.Equal(129, first.GoToMatch("129")!.Value.Page.Results[0].Line);
        Assert.True(Assert.Single(other.AdjacentPage(forward: true)!.MatchingFiles.Where(file => file.ScopeIndex == 2)).Total == 1);
        Assert.Null(CodingHunkReviewPlanner.ReadSavedDiffSnapshot(diff)!.ReadMatchContext(oldPage.Results[0]));
    }

}
