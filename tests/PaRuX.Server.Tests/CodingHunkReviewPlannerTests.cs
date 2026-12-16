using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingHunkReviewPlannerTests
{
    [Theory]
    [InlineData(2, 2, true)]
    [InlineData(2, 1, false)]
    [InlineData(null, 2, false)]
    [InlineData(-1, -1, false)]
    [InlineData(3, 3, false)]
    public void Snapshot_copy_uses_original_selected_index_and_full_context(int? selected, int matched, bool allowed)
    {
        var copy = typeof(CodingHunkReviewPlanner).GetMethod("ReadSnapshotBlockForCopy",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(copy);
        var chosen = new CodingHunkReviewPlanner.PickerHunkText("@@ -3,2 +3,2 @@", " context\n-old\n+new");
        CodingHunkReviewPlanner.PickerHunkText[] hunks = [new("first", "+first"), new("second", "-second"), chosen];
        object? actual = copy.Invoke(null, new object?[] { hunks, new[] { matched }, selected });
        Assert.Equal(allowed ? chosen.Header + "\n" + chosen.Body : null, actual);
    }

    [Theory]
    [InlineData(null, 0, 0, 1)]
    [InlineData(0, -1, 0, 1)]
    [InlineData(0, 1, 3, 2)]
    [InlineData(3, 0, 3, 2)]
    [InlineData(3, int.MaxValue, 8, 3)]
    [InlineData(8, 1, 8, 3)]
    [InlineData(7, -1, 0, 1)]
    public void One_block_navigation_only_visits_original_indexes_in_active_filter_order(
        int? current, int direction, int expectedIndex, int expectedPosition)
    {
        var navigate = typeof(CodingHunkReviewPlanner).GetMethod("SelectSnapshotBlock",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(navigate);
        object? selection = navigate.Invoke(null, new object?[] { new[] { 0, 3, 8 }, current, direction });
        Assert.NotNull(selection);
        Type type = selection.GetType();
        Assert.Equal(expectedIndex, type.GetProperty("OriginalIndex")!.GetValue(selection));
        Assert.Equal(expectedPosition, type.GetProperty("MatchPosition")!.GetValue(selection));
        Assert.Equal(3, type.GetProperty("MatchCount")!.GetValue(selection));
        Assert.Null(navigate.Invoke(null, new object?[] { Array.Empty<int>(), current, direction }));
    }

    private const string Diff =
        "diff --git a/src/demo.cs b/src/demo.cs\n" +
        "--- a/src/demo.cs\n+++ b/src/demo.cs\n" +
        "@@ -1,2 +1,2 @@\n one\n-old\n+new\n" +
        "@@ -5 +5 @@\n-before\n+after\n";

    [Fact]
    public void Reconsidered_blocks_require_a_new_exact_candidate_and_keep_the_original_hunk_identity()
    {
        const string original = "one\nold\nthree\nfour\nbefore\n";
        var hunks = CodingHunkReviewPlanner.Parse(Diff);
        // Retained decisions can be bound by hunk ID rather than list position.
        CodingReviewChoice[] retained = hunks.Reverse()
            .Select(h => new CodingReviewChoice(h.Id, CodingHunkDecision.Accept)).ToArray();
        var retainedPlan = CodingHunkReviewPlanner.Plan(hunks, retained);
        Assert.True(retainedPlan.Ready);
        Assert.Equal(hunks, retainedPlan.Accepted);
        var both = CodingSelectiveHunkPreview.Create("src/demo.cs", original, hunks, retained);

        CodingReviewChoice[] changed =
        [
            new(hunks[0].Id, CodingHunkDecision.Reject),
            new(hunks[1].Id, CodingHunkDecision.Accept)
        ];
        var preview = CodingSelectiveHunkPreview.Create("src/demo.cs", original, hunks, changed);
        Assert.True(both.Ready, both.Explanation);
        Assert.True(preview.Ready, preview.Explanation);
        Assert.Equal("one\nold\nthree\nfour\nafter\n", preview.CandidateText);
        Assert.Equal(both.PreimageSha256, preview.PreimageSha256);
        Assert.NotEqual(both.CandidateSha256, preview.CandidateSha256);
        Assert.False(CodingHunkReviewPlanner.Plan(hunks, [changed[0], new("stale", CodingHunkDecision.Accept)]).Ready);
        Assert.False(CodingHunkReviewPlanner.Plan(hunks,
            hunks.Select(h => new CodingReviewChoice(h.Id, CodingHunkDecision.Reject)).ToArray()).Ready);
    }

    [Fact]
    public void Returning_to_block_selection_cannot_reuse_confirmation_or_dispatch_apply()
    {
        const string relative = "src/PaRuX.App/Views/ChatView.SelectiveHunkReview.cs";
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, relative)))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, relative));
        int loop = view.IndexOf("CodingReviewChoice[]? retainedDecisions", StringComparison.Ordinal);
        int checkboxes = view.IndexOf("retainedIds.Contains(fetched.Hunks[index].Id)", loop, StringComparison.Ordinal);
        int preview = view.IndexOf("CodingSelectiveHunkApplyService.PreparePreview", checkboxes, StringComparison.Ordinal);
        int back = view.IndexOf("if (action == ContentDialogResult.Secondary)", preview, StringComparison.Ordinal);
        int confirm = view.IndexOf("if (action != ContentDialogResult.Primary) return;", back, StringComparison.Ordinal);
        int recheck = view.IndexOf("GetFreshCodingTaskApplyApprovalAsync(taskId)", confirm, StringComparison.Ordinal);
        int apply = view.IndexOf("CodingSelectiveHunkApplyService.Apply(", recheck, StringComparison.Ordinal);
        Assert.True(loop >= 0 && checkboxes > loop && preview > checkboxes && back > preview
            && confirm > back && recheck > confirm && apply > recheck);
        Assert.Contains("retainedDecisions = decisions;", view[back..confirm]);
        Assert.Contains("continue;", view[back..confirm]);
        Assert.DoesNotContain("GetFreshCodingTaskApplyApprovalAsync", view[back..confirm]);
        Assert.Contains("if (!IsCurrent()) return;", view[preview..back]);
        Assert.Contains("freshCandidate.CandidateSha256", view[recheck..apply]);
    }

    [Theory]
    [InlineData(" context\n-old\\s\n+new\\t\n context", "-old\\s\n+new\\t")]
    [InlineData(" \n-before\n\\ No newline at end of file\n+after\n\\ No newline at end of file\n", "-before\n\\ No newline at end of file\n+after\n\\ No newline at end of file")]
    [InlineData(" context begins with + and -\n+\n-\n context", "+\n-")]
    public void Compact_diff_body_preserves_all_change_lines_and_associated_eof_markers(string input, string expected)
    {
        var hunk = new CodingHunkReviewPlanner.PickerHunkText("@@ -3 +3 @@", input);
        var projector = typeof(CodingHunkReviewPlanner).GetMethod("WithoutContext",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(projector);
        Assert.Equal(expected, projector.Invoke(null, new object[] { hunk }));
        Assert.Equal(input, hunk.Body);
    }

    [Fact]
    public void Compact_finding_preview_leaves_hunk_filters_and_review_authority_unchanged()
    {
        string path = Path.Combine(AppContext.BaseDirectory, "src", "PaRuX.App", "Views", "ChatView.SelectiveHunkReview.cs");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (!File.Exists(path) && root?.Parent is { } parent)
        {
            root = parent;
            path = Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ChatView.SelectiveHunkReview.cs");
        }
        string source = File.ReadAllText(path);
        int start = source.IndexOf("void ToggleContext()", StringComparison.Ordinal);
        int end = source.IndexOf("filter.TextChanged +=", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string toggle = source[start..end];
        Assert.Contains("if (!isCurrent()) return;", toggle);
        Assert.Contains("CodingHunkReviewPlanner.WithoutContext(hunk) : hunk.Body", toggle);
        Assert.Contains("This preview is not a patch.", source);
        Assert.Contains("compactNotice.Visibility", toggle);
        Assert.DoesNotContain("block.Visibility", toggle);
        Assert.DoesNotContain("ReadAsync", toggle);
        Assert.DoesNotContain("ApplyAsync", toggle);
    }

    [Fact]
    public void Numbered_finding_diff_keeps_snapshot_coordinates_when_context_is_hidden()
    {
        const string prefix = "diff --git a/src/demo.cs b/src/demo.cs\n--- a/src/demo.cs\n+++ b/src/demo.cs\n";
        var exact = CodingHunkReviewPlanner.Parse(prefix +
            "@@ -1,3 +1,4 @@\n begin\n-old \n+new\t\n+extra\n end\n" +
            "@@ -5 +6 @@\n-before\n\\ No newline at end of file\n+after\n\\ No newline at end of file\n");
        var display = CodingHunkReviewPlanner.FormatPickerHunks(exact)!;
        var numbered = CodingHunkReviewPlanner.NumberPickerHunks(display, exact);
        Assert.NotNull(numbered);
        Assert.Equal(2, numbered.Count);
        Assert.Equal(new[]
        {
            "         1          1  |  begin", "         2             | -old\\s",
            "                    2  | +new\\t", "                    3  | +extra",
            "         3          4  |  end"
        }, numbered[0].WithContext.Split('\n'));
        Assert.Equal(numbered[0].WithContext.Split('\n').Skip(1).Take(3), numbered[0].ChangesOnly.Split('\n'));
        Assert.Equal(new[]
        {
            "         5             | -before", "                       | \\ No newline at end of file",
            "                    6  | +after", "                       | \\ No newline at end of file"
        }, numbered[1].ChangesOnly.Split('\n'));
        Assert.Equal((3, 2), CodingHunkReviewPlanner.CountSnapshotChanges(display));
        Assert.False(CodingHunkReviewPlanner.MatchesChangedText(display[0], "begin"));
    }

    [Theory]
    [InlineData("@@ -0,0 +1 @@\n+added\n", "                    1  | +added")]
    [InlineData("@@ -1 +0,0 @@\n-removed\n", "         1             | -removed")]
    public void Empty_hunk_side_gets_no_phantom_line_number(string hunk, string expected)
    {
        var exact = CodingHunkReviewPlanner.Parse("diff --git a/src/demo.cs b/src/demo.cs\n--- a/src/demo.cs\n+++ b/src/demo.cs\n" + hunk);
        var display = CodingHunkReviewPlanner.FormatPickerHunks(exact)!;
        Assert.Equal(expected, Assert.Single(CodingHunkReviewPlanner.NumberPickerHunks(display, exact)!).ChangesOnly);
    }

    [Fact]
    public void Numbered_display_can_decline_without_truncating_the_original_preview()
    {
        string payload = new('x', 17_000);
        var exact = CodingHunkReviewPlanner.Parse(
            "diff --git a/src/demo.cs b/src/demo.cs\n--- a/src/demo.cs\n+++ b/src/demo.cs\n@@ -1 +1 @@\n-before\n+" + payload + "\n");
        var display = CodingHunkReviewPlanner.FormatPickerHunks(exact)!;
        Assert.Contains(payload, Assert.Single(display).Body);
        Assert.Null(CodingHunkReviewPlanner.NumberPickerHunks(display, exact));
        Assert.Null(CodingHunkReviewPlanner.NumberPickerHunks(new[] { new CodingHunkReviewPlanner.PickerHunkText("", "+one") }, exact));
    }

    [Theory]
    [InlineData("src/a.txt", "src/a.txt")]
    [InlineData("src/a\u200B.txt", @"src/a\u200B.txt")]
    [InlineData("src/\u00E9.txt", @"src/\u00E9.txt")]
    [InlineData("src/\U0001F680.txt", @"src/\U0001F680.txt")]
    public void Picker_path_shows_exact_unicode_without_altering_ascii(string path, string expected)
    {
        Assert.Equal(expected, CodingHunkReviewPlanner.FormatPickerPath(path));
    }

    [Theory]
    [InlineData("src/a\u202E.txt")]
    [InlineData("src/a\u2066.txt")]
    [InlineData("../file.txt")]
    public void Picker_path_refuses_unsafe_or_unrepresentable_names(string path)
    {
        Assert.Null(CodingHunkReviewPlanner.FormatPickerPath(path));
    }

    [Fact]
    public void Picker_path_refuses_unpaired_surrogate_and_oversized_input()
    {
        Assert.Null(CodingHunkReviewPlanner.FormatPickerPath("src/" + (char)0xD800 + ".txt"));
        Assert.Null(CodingHunkReviewPlanner.FormatPickerPath(new string('a', 513)));
    }

    [Fact]
    public void Selective_review_shows_escaped_path_but_dispatches_the_literal_identity()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views",
            "ChatView.SelectiveHunkReview.cs"));
        Assert.Contains("CodingHunkReviewPlanner.FormatPickerPath(file)", view, StringComparison.Ordinal);
        Assert.Contains("Content = display, Tag = file", view, StringComparison.Ordinal);
        Assert.Contains("Tag: string relativePath, Content: string displayPath", view, StringComparison.Ordinal);
        Assert.Contains(@"""One file: "", ""Un solo file: "") + displayPath", view, StringComparison.Ordinal);
        Assert.Contains("targetRoot, relativePath, fetched.Diff, decisions", view, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("100644")]
    [InlineData("100755")]
    public void Ordinary_text_index_modes_are_reviewable(string mode)
    {
        string diff = "diff --git a/file.txt b/file.txt\nindex 1234abcd..5678abcd " + mode
            + "\n--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+new\n";
        Assert.Single(CodingHunkReviewPlanner.Parse(diff));
    }

    [Theory]
    [InlineData("index 1234abcd..5678abcd 120000")]
    [InlineData("index 1234abcd..5678abcd 160000")]
    [InlineData("index 1234abcd..5678abcd")]
    [InlineData("index 1234abcd..5678abcd 100644 extra")]
    [InlineData("index 1234abcd..5678abcd 100644\nindex 1234abcd..5678abcd 100644")]
    public void Nonordinary_or_ambiguous_index_records_require_full_file_review(string metadata)
    {
        string diff = "diff --git a/file.txt b/file.txt\n" + metadata
            + "\n--- a/file.txt\n+++ b/file.txt\n@@ -1 +1 @@\n-old\n+new\n";
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(diff));
    }

    [Theory]
    [InlineData("@@ -0 +1 @@\n-before\n+after")]
    [InlineData("@@ -1 +0 @@\n-before\n+after")]
    [InlineData("@@ -2147483647,2 +1,2 @@\n context\n-before\n+after")]
    [InlineData("@@ -1,2 +2147483647,2 @@\n context\n-before\n+after")]
    [InlineData("@@ -0,0 +0,0 @@")]
    [InlineData("@@ -1 +1 @@\n context only")]
    public void Invalid_ranges_and_hunks_without_changes_are_not_reviewable(string hunk)
    {
        const string prefix = "diff --git a/demo.cs b/demo.cs\n--- a/demo.cs\n+++ b/demo.cs\n";
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(prefix + hunk + "\n"));
    }

    [Theory]
    [InlineData("@@ -0,0 +1 @@\n+opening", 0, 0, 1, 1)]
    [InlineData("@@ -1 +0,0 @@\n-opening", 1, 1, 0, 0)]
    [InlineData("@@ -2147483647 +2147483647 @@\n-before\n+after", int.MaxValue, 1, int.MaxValue, 1)]
    public void Exact_boundary_ranges_keep_their_git_coordinates(string hunk, int oldStart, int oldCount, int newStart, int newCount)
    {
        const string prefix = "diff --git a/demo.cs b/demo.cs\n--- a/demo.cs\n+++ b/demo.cs\n";
        var parsed = Assert.Single(CodingHunkReviewPlanner.Parse(prefix + hunk + "\n"));
        Assert.Equal((oldStart, oldCount, newStart, newCount),
            (parsed.OldStart, parsed.OldCount, parsed.NewStart, parsed.NewCount));
    }

    [Fact]
    public void Final_review_contains_every_selected_changed_line_including_late_blocks()
    {
        const string changes = "diff --git a/demo.cs b/demo.cs\n--- a/demo.cs\n+++ b/demo.cs\n"
            + "@@ -1 +1 @@\n-rejected\n+also rejected\n"
            + "@@ -9000,2 +9000,2 @@ context label\n context line\n-before\n+after\n"
            + "@@ -10000 +10000 @@\n-original tail\n+updated tail\n";
        var hunks = CodingHunkReviewPlanner.Parse(changes);
        var choices = new[]
        {
            new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Reject),
            new CodingReviewChoice(hunks[1].Id, CodingHunkDecision.Accept),
            new CodingReviewChoice(hunks[2].Id, CodingHunkDecision.Accept)
        };
        Assert.Equal("#2  @@ -9000,2 +9000,2 @@\n-before\n+after\n"
            + "#3  @@ -10000,1 +10000,1 @@\n-original tail\n+updated tail\n",
            CodingHunkReviewPlanner.FormatAcceptedChanges(hunks, choices));
        Assert.Null(CodingHunkReviewPlanner.FormatAcceptedChanges(hunks, [choices[2]]));
    }

    [Fact]
    public void Final_review_fails_closed_instead_of_truncating_the_selected_tail()
    {
        var parsed = CodingHunkReviewPlanner.Parse(Diff);
        var hunks = new[] { parsed[0], parsed[1] with { Text = "-before\n+" + new string('x', 32_000) } };
        Assert.Null(CodingHunkReviewPlanner.FormatAcceptedChanges(hunks,
            [new(hunks[0].Id, CodingHunkDecision.Accept), new(hunks[1].Id, CodingHunkDecision.Accept)]));
        Assert.Contains("+new", CodingHunkReviewPlanner.FormatAcceptedChanges(hunks,
            [new(hunks[0].Id, CodingHunkDecision.Accept), new(hunks[1].Id, CodingHunkDecision.Reject)]));
        Assert.Null(CodingHunkReviewPlanner.FormatAcceptedChanges(hunks,
            [new(hunks[0].Id, CodingHunkDecision.Reject), new(hunks[1].Id, CodingHunkDecision.Reject)]));
    }

    [Fact]
    public void Final_review_distinguishes_invisible_changes_from_literal_escape_text()
    {
        var hunk = CodingHunkReviewPlanner.Parse(Diff)[0] with
        {
            Text = "-\tfoo\\t  \n+ foo\u00A0\u200B\U000E0020\\s"
        };
        Assert.Equal("#1  @@ -1,2 +1,2 @@\n" +
            @"-\tfoo\\t\s\s" + "\n" + @"+ foo\u00A0\u200B\U000E0020\\s" + "\n",
            CodingHunkReviewPlanner.FormatAcceptedChanges([hunk], [new(hunk.Id, CodingHunkDecision.Accept)]));
    }

    [Fact]
    public void Picker_distinguishes_invisible_changes_and_preserves_every_original_block()
    {
        const string label = "@@ -1,3 +1,3 @@ label\t\\s  ";
        const string raw = " \n \tcontext\u00A0  \n-\tfoo\\t  \n+ foo\u200B\U000E0020\\s";
        var hunk = CodingHunkReviewPlanner.Parse(Diff)[0] with { Header = label, Text = raw };
        var other = CodingHunkReviewPlanner.Parse(Diff)[1];
        var rendered = Assert.IsAssignableFrom<IReadOnlyList<CodingHunkReviewPlanner.PickerHunkText>>(
            CodingHunkReviewPlanner.FormatPickerHunks([hunk, other]));

        Assert.Equal(2, rendered.Count);
        Assert.Equal(@"@@ -1,3 +1,3 @@ label\t\\s\s\s", rendered[0].Header);
        Assert.Equal(" \n" + @" \tcontext\u00A0\s\s" + "\n"
            + @"-\tfoo\\t\s\s" + "\n" + @"+ foo\u200B\U000E0020\\s", rendered[0].Body);
        Assert.Equal(other.Text, rendered[1].Body);
        Assert.Equal(raw, hunk.Text);
        Assert.Equal(label, hunk.Header);
        Assert.Equal(CodingHunkReviewPlanner.Parse(Diff)[0].Id, hunk.Id);
    }

    [Fact]
    public void Picker_refuses_if_expanded_text_across_all_blocks_exceeds_its_budget()
    {
        var parsed = CodingHunkReviewPlanner.Parse(Diff);
        string text = " " + new string('\u00a0', 3_000) + "\n-before\n+after";
        var first = parsed[0] with { Text = text };
        var second = parsed[1] with { Text = text };
        Assert.NotNull(CodingHunkReviewPlanner.FormatPickerHunks([first]));
        Assert.NotNull(CodingHunkReviewPlanner.FormatPickerHunks([second]));
        Assert.Null(CodingHunkReviewPlanner.FormatPickerHunks([first, second]));
    }

    [Theory]
    [InlineData("\u202e")]
    [InlineData("\u001b")]
    public void Picker_refuses_unsafe_header_labels_or_unchanged_context(string control)
    {
        var hunk = CodingHunkReviewPlanner.Parse(Diff)[0];
        Assert.Null(CodingHunkReviewPlanner.FormatPickerHunks([hunk with { Header = hunk.Header + control }]));
        Assert.Null(CodingHunkReviewPlanner.FormatPickerHunks([hunk with { Text = " context" + control + "\n-before\n+after" }]));
    }

    [Fact]
    public void Final_review_rejects_changes_that_only_exceed_the_cap_after_escaping()
    {
        var hunk = CodingHunkReviewPlanner.Parse(Diff)[0] with
        {
            Text = "-old\n+" + new string('\u00a0', 6_000)
        };
        Assert.Null(CodingHunkReviewPlanner.FormatAcceptedChanges([hunk], [new(hunk.Id, CodingHunkDecision.Accept)]));
    }

    [Theory]
    [InlineData("\u202e")]
    [InlineData("\u001b")]
    public void Final_review_refuses_text_that_can_reorder_or_hide_approved_lines(string control)
    {
        var hunk = CodingHunkReviewPlanner.Parse(Diff)[0] with { Text = "-old\n+new" + control };
        Assert.Null(CodingHunkReviewPlanner.FormatAcceptedChanges([hunk], [new(hunk.Id, CodingHunkDecision.Accept)]));
    }

    [Fact]
    public void Parses_two_hunks_and_separately_accepts_only_one()
    {
        var hunks = CodingHunkReviewPlanner.Parse(Diff);
        Assert.Equal(2, hunks.Count);
        Assert.Equal("src/demo.cs", hunks[0].RelativePath);
        Assert.Equal(2, hunks[0].OldCount);
        var result = CodingHunkReviewPlanner.Plan(hunks, new[]
        {
            new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Reject),
            new CodingReviewChoice(hunks[1].Id, CodingHunkDecision.Accept)
        });
        Assert.True(result.Ready);
        Assert.Single(result.Accepted);
        Assert.Single(result.Rejected);
        Assert.Equal(hunks[1].Id, result.Accepted[0].Id);
    }

    [Fact]
    public void Rejects_unscoped_or_malformed_hunks()
    {
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            "@@ -1 +1 @@\n-old\n+new"));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            "diff --git a/x b/x\n+++ b/../outside\n@@ -1 +1 @@\n-old\n+new"));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            "diff --git a/x b/x\n--- a/x\n+++ b/x\n@@ -1,2 +1 @@\n-old\n+new"));
    }

    [Fact]
    public void Forbids_missing_or_mismatched_git_preimage_paths_and_overflowed_line_numbers()
    {
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            "+++ b/x\n@@ -1 +1 @@\n-old\n+new\n"));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            "diff --git a/x b/y\n--- a/x\n+++ b/y\n@@ -1 +1 @@\n-old\n+new\n"));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            "diff --git a/x b/x\n--- a/x\n+++ b/x\n" +
            "@@ -999999999999999999999 +1 @@\n-old\n+new\n"));
    }

    [Fact]
    public void Git_header_must_match_both_metadata_paths_and_disallow_rename_preview()
    {
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            "diff --git a/x b/x\n--- a/y\n+++ b/y\n@@ -1 +1 @@\n-old\n+new\n"));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            "diff --git a/x b/y\n--- a/y\n+++ b/y\n@@ -1 +1 @@\n-old\n+new\n"));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(
            "diff --git a/folder name b/folder name\n" +
            "--- a/folder name\n+++ b/folder name\n@@ -1 +1 @@\n-old\n+new\n"));
    }

    [Theory]
    [InlineData("GIT binary patch")]
    [InlineData("Binary files a/demo.txt and b/demo.txt differ")]
    [InlineData("new file mode 100644")]
    [InlineData("deleted file mode 100644")]
    [InlineData("rename from other.txt")]
    [InlineData("copy to second.txt")]
    public void Unsupported_Git_metadata_never_silently_discards_changes(string metadata)
    {
        string diff = "diff --git a/demo.txt b/demo.txt\n" +
            metadata + "\n--- a/demo.txt\n+++ b/demo.txt\n@@ -1 +1 @@\n-old\n+new\n";
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(diff));
    }

    [Fact]
    public void Bounded_review_refuses_more_than_five_hundred_hunks()
    {
        var builder = new System.Text.StringBuilder();
        builder.Append("diff --git a/demo.txt b/demo.txt\n--- a/demo.txt\n+++ b/demo.txt\n");
        for (int line = 1; line <= 501; line++)
            builder.Append("@@ -").Append(line).Append(" +").Append(line)
                .Append(" @@\n-old\n+new\n");
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(builder.ToString()));
    }

    [Fact]
    public void Refuses_unreviewable_changed_file_after_an_otherwise_valid_file()
    {
        const string first = "diff --git a/first.txt b/first.txt\n" +
            "--- a/first.txt\n+++ b/first.txt\n@@ -1 +1 @@\n-old\n+new\n";
        const string secondWithoutHunks = "diff --git a/second.txt b/second.txt\n" +
            "index 1234567..7654321 100644\n--- a/second.txt\n+++ b/second.txt\n";
        Assert.Throws<FormatException>(() =>
            CodingHunkReviewPlanner.Parse(first + secondWithoutHunks));
        Assert.Throws<FormatException>(() =>
            CodingHunkReviewPlanner.Parse(secondWithoutHunks + first));
        Assert.Throws<FormatException>(() =>
            CodingHunkReviewPlanner.Parse(secondWithoutHunks));
    }

    [Fact]
    public void Unexpected_git_metadata_does_not_disappear_from_a_review()
    {
        const string valid = "diff --git a/example.txt b/example.txt\n" +
            "index 1234567..7654321 100644\n" +
            "--- a/example.txt\n+++ b/example.txt\n@@ -1 +1 @@\n-old\n+new\n";
        Assert.Single(CodingHunkReviewPlanner.Parse(valid));

        const string unsupportedModeChange = "diff --git a/example.txt b/example.txt\n" +
            "old mode 100644\nnew mode 100755\n" +
            "--- a/example.txt\n+++ b/example.txt\n@@ -1 +1 @@\n-old\n+new\n";
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(unsupportedModeChange));
        Assert.Throws<FormatException>(() =>
            CodingHunkReviewPlanner.Parse(valid + "unexpected trailing patch metadata\n"));
        Assert.Throws<FormatException>(() =>
            CodingHunkReviewPlanner.Parse(valid + "index 1111111..2222222 100644\n"));
    }

    [Fact]
    public void Repeated_file_headers_cannot_rebind_an_existing_hunk()
    {
        const string duplicateHeader = "diff --git a/x b/x\n" +
            "--- a/x\n+++ b/x\n+++ b/x\n@@ -1 +1 @@\n-old\n+new\n";
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(duplicateHeader));
    }

    [Fact]
    public void All_hunks_must_be_reviewed_once_and_pending_cannot_apply()
    {
        var hunks = CodingHunkReviewPlanner.Parse(Diff);
        Assert.False(CodingHunkReviewPlanner.Plan(hunks, Array.Empty<CodingReviewChoice>()).Ready);
        Assert.False(CodingHunkReviewPlanner.Plan(hunks, new[]
        {
            new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept),
            new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept)
        }).Ready);
        Assert.False(CodingHunkReviewPlanner.Plan(hunks, new[]
        {
            new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Pending),
            new CodingReviewChoice(hunks[1].Id, CodingHunkDecision.Reject)
        }).Ready);
    }

    [Fact]
    public void Auto_requires_verified_sandbox_and_read_only_maps_to_existing_plan()
    {
        var read = CodingReviewApprovalPresenter.Select(CodingReviewApprovalLevel.ReadOnly, false);
        Assert.True(read.Allowed);
        Assert.Equal(CodingAgentPermissionMode.Plan, read.ExistingMode);
        Assert.False(CodingReviewApprovalPresenter.Select(
            CodingReviewApprovalLevel.AutoInSandbox, false).Allowed);
        var insufficient = CodingReviewApprovalPresenter.Select(
            CodingReviewApprovalLevel.AutoInSandbox, true);
        Assert.False(insufficient.Allowed);
        Assert.Equal(CodingAgentPermissionMode.Plan, insufficient.ExistingMode);
        var automatic = CodingReviewApprovalPresenter.Select(
            CodingReviewApprovalLevel.AutoInSandbox, true, allMutationToolsSandboxed: true);
        Assert.True(automatic.Allowed);
        Assert.Equal(CodingAgentPermissionMode.Bypass, automatic.ExistingMode);
        Assert.False(CodingReviewApprovalPresenter.Select(
            CodingReviewApprovalLevel.AutoInSandbox, false, allMutationToolsSandboxed: true).Allowed);
    }

    [Fact]
    public void Repair_requires_observed_failure_and_stops_at_bounded_limit()
    {
        var state = CodingRepairCycle.Start(1);
        Assert.Equal(0, state.BeginRepair().AttemptsUsed);
        state = state.ObserveVerification(1).BeginRepair();
        Assert.Equal(1, state.AttemptsUsed);
        Assert.False(state.VerificationPassed);
        state = state.ObserveVerification(1);
        Assert.Contains("limit", state.State, StringComparison.Ordinal);
        Assert.Equal(state, state.BeginRepair());
        Assert.True(CodingRepairCycle.Start().ObserveVerification(0).VerificationPassed);
    }
    [Fact]
    public void Deleted_and_added_lines_with_header_looking_prefixes_are_not_misparsed()
    {
        const string diff = "diff --git a/demo.txt b/demo.txt\n" +
            "--- a/demo.txt\n+++ b/demo.txt\n" +
            "@@ -1 +1 @@\n---- original\n++++ replacement\n";
        var hunks = CodingHunkReviewPlanner.Parse(diff);
        Assert.Single(hunks);
        Assert.Equal("---- original\n++++ replacement", hunks[0].Text);
        var preview = CodingSelectiveHunkPreview.Create("demo.txt", "--- original\n", hunks,
            new[] { new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept) });
        Assert.True(preview.Ready, preview.Explanation);
        Assert.Equal("+++ replacement\n", preview.CandidateText);
    }

    [Fact]
    public void Selective_preview_checks_all_hunks_but_changes_only_accepted_ones()
    {
        var hunks = CodingHunkReviewPlanner.Parse(Diff);
        const string before = "one\nold\nmiddle\nx\nbefore\nlast\n";
        var preview = CodingSelectiveHunkPreview.Create("src/demo.cs", before, hunks,
            new[]
            {
                new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept),
                new CodingReviewChoice(hunks[1].Id, CodingHunkDecision.Reject)
            });
        Assert.True(preview.Ready, preview.Explanation);
        Assert.Equal("one\nnew\nmiddle\nx\nbefore\nlast\n", preview.CandidateText);
        Assert.True(CodingSelectiveHunkPreview.PreimageMatches(preview.PreimageSha256, before));
        Assert.False(CodingSelectiveHunkPreview.PreimageMatches(
            preview.PreimageSha256, "one\nchanged\nmiddle\nx\nbefore\nlast\n"));
        Assert.NotEqual(preview.PreimageSha256, preview.CandidateSha256);
    }

    [Fact]
    public void Preview_preserves_crlf_without_changing_the_original()
    {
        const string diff = "diff --git a/test.cs b/test.cs\n" +
            "--- a/test.cs\n+++ b/test.cs\n@@ -1 +1 @@\n-old\n+new\n";
        var h = Assert.Single(CodingHunkReviewPlanner.Parse(diff));
        const string original = "old\r\n";
        var preview = CodingSelectiveHunkPreview.Create("test.cs", original, new[] { h },
            new[] { new CodingReviewChoice(h.Id, CodingHunkDecision.Accept) });
        Assert.True(preview.Ready, preview.Explanation);
        Assert.Equal("new\r\n", preview.CandidateText);
        Assert.Equal("old\r\n", original);
    }

    [Fact]
    public void Preview_fails_closed_for_stale_source_unreviewed_hunks_and_missing_preimage_eof_marker()
    {
        var hunks = CodingHunkReviewPlanner.Parse(Diff);
        Assert.False(CodingSelectiveHunkPreview.Create("src/demo.cs",
            "one\nchanged\nmiddle\nx\nbefore\nlast\n", hunks,
            new[]
            {
                new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept),
                new CodingReviewChoice(hunks[1].Id, CodingHunkDecision.Reject)
            }).Ready);
        Assert.False(CodingSelectiveHunkPreview.Create("src/demo.cs", "one\nold\n", hunks,
            new[] { new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept) }).Ready);

        const string diff = "diff --git a/test.cs b/test.cs\n" +
            "--- a/test.cs\n+++ b/test.cs\n@@ -1 +1 @@\n-old\n+new\n" +
            "\\ No newline at end of file\n";
        var h = Assert.Single(CodingHunkReviewPlanner.Parse(diff));
        Assert.False(CodingSelectiveHunkPreview.Create("test.cs", "old", new[] { h },
            new[] { new CodingReviewChoice(h.Id, CodingHunkDecision.Accept) }).Ready);
    }

    [Fact]
    public void Selective_preview_refuses_unsafe_whitespace_and_control_character_paths()
    {
        var originalHunk = Assert.Single(CodingHunkReviewPlanner.Parse(
            "diff --git a/demo.txt b/demo.txt\n--- a/demo.txt\n+++ b/demo.txt\n" +
            "@@ -1 +1 @@\n-old\n+new\n"));
        foreach (string unsafePath in new[] { "folder name/demo.txt", "tab\tname/demo.txt" })
        {
            var hunk = originalHunk with { RelativePath = unsafePath };
            var preview = CodingSelectiveHunkPreview.Create(unsafePath, "old\n",
                new[] { hunk }, new[]
                {
                    new CodingReviewChoice(hunk.Id, CodingHunkDecision.Accept)
                });
            Assert.False(preview.Ready);
            Assert.Null(preview.CandidateText);
        }
    }

    [Fact]
    public void Empty_preimage_can_still_be_compared_but_paths_must_be_scoped()
    {
        string emptyHash = Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("")));
        Assert.True(CodingSelectiveHunkPreview.PreimageMatches(emptyHash, ""));
        var hunks = CodingHunkReviewPlanner.Parse(Diff);
        Assert.False(CodingSelectiveHunkPreview.Create("../untrusted.cs", "one\nold\n", hunks,
            new[]
            {
                new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept),
                new CodingReviewChoice(hunks[1].Id, CodingHunkDecision.Reject)
            }).Ready);
    }
}
