using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingPublishedFindingDiffTests
{
    private const string FindingId = "0123456789abcdef";
    private const string FileName = "src/Worker.cs";
    private const string TaskId = "coding-fixture";
    private static readonly string Fingerprint = new('a', 64);
    private static readonly string OtherFingerprint = new('b', 64);
    private const string Diff = """
        diff --git a/src/Worker.cs b/src/Worker.cs
        index 1234..5678 100644
        --- a/src/Worker.cs
        +++ b/src/Worker.cs
        @@ -9 +9 @@
        -old
        +new
        """ + "\n";

    [Theory]
    [InlineData("-old\n+new", 1, 1)]
    [InlineData("+first\n+second\n", 2, 0)]
    [InlineData(" ++context\n --context\n actual context", 0, 0)]
    [InlineData("-before\n\\ No newline at end of file\n+after", 1, 1)]
    public void Snapshot_counts_only_diff_body_change_markers(string body, int added, int removed)
    {
        CodingHunkReviewPlanner.PickerHunkText[] hunks = [
            new("+not an addition", body), new("-not a removal", "+extra\n-last")
        ];
        Assert.Equal((added + 1, removed + 1), CodingHunkReviewPlanner.CountSnapshotChanges(hunks));
    }

    [Fact]
    public void Summary_uses_only_admitted_snapshot_and_does_not_change_with_filters()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views",
            "ChatView.SelectiveHunkReview.cs"));
        int admitted = view.IndexOf("finding.ReadOnlyPreview(first, repeated, verified, finalFingerprint)", StringComparison.Ordinal);
        int summary = view.IndexOf("CodingHunkReviewPlanner.CountSnapshotChanges(hunks)", StringComparison.Ordinal);
        int filter = view.IndexOf("void ApplyFindingDiffFilters()", StringComparison.Ordinal);
        Assert.True(admitted >= 0 && summary > admitted && filter > summary);
        Assert.Contains("Chat_CodingTask_FindingDiffSnapshotSummary", view[summary..filter], StringComparison.Ordinal);
        Assert.DoesNotContain("snapshotSummary", view[filter..], StringComparison.Ordinal);
    }

    [Fact]
    public void Unique_current_finding_binds_the_exact_file_and_published_line_range()
    {
        AgentReviewFindingStatusDto row = Finding();
        var target = Target(row);
        Assert.Equal(FileName, target.RelativePath);
        Assert.Equal(FileName, target.DisplayPath);
        Assert.Equal((9, 10), (target.StartLine, target.EndLine));
        Assert.Equal(FileName, target.ExactChangedPath(["src/Other.cs", FileName]));
        Assert.Null(target.ExactChangedPath(["src/Other.cs"]));
        Assert.Null(target.ExactChangedPath(["src/worker.cs"]));
        Assert.Null(target.ExactChangedPath([FileName, "src/worker.cs"]));
        Assert.Null(target.ExactChangedPath([FileName, FileName]));
    }

    private const string SpacedFileName = "My Project/notes [1].cs";

    // Git emits a delimiter tab after each spaced ---/+++ path, not in the path.
    private const string SpacedDiff = "diff --git a/" + SpacedFileName + " b/" + SpacedFileName + "\n"
        + "index 30306bd..41e3f15 100644\n"
        + "--- a/" + SpacedFileName + "\t\n"
        + "+++ b/" + SpacedFileName + "\t\n"
        + "@@ -1,2 +1,2 @@\n context\n-old\n+new\n";

    [Fact]
    public void Published_finding_can_review_the_only_spaced_file_without_selective_apply_eligibility()
    {
        var manifest = Assert.IsType<CodingHunkReviewDiffReader.ChangedPathReview>(
            CodingHunkReviewDiffReader.InspectPathList(SpacedFileName + "\0"));
        Assert.Empty(manifest.Paths);
        Assert.Null(CodingHunkReviewDiffReader.ExactFileDiffArguments(SpacedFileName));
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.Parse(SpacedDiff));

        var row = Finding();
        row.File = SpacedFileName;
        row.StartLine = row.EndLine = 2;
        var target = Target(row);
        Assert.Equal(SpacedFileName, target.DisplayPath);
        Assert.Equal(SpacedFileName, target.ExactChangedPath(manifest.OrdinarySpacedPaths));
        Assert.Null(target.ExactChangedPath(["My Project/notes 1.cs"]));
        Assert.Null(target.ExactChangedPath(["my Project/notes [1].cs"]));
        Assert.Null(CodingHunkReviewDiffReader.InspectPathList(SpacedFileName + "\0my Project/notes [1].cs\0"));

        var observed = ReadSpaced(SpacedDiff);
        var hunks = Assert.Single(target.ReadOnlyPreview(observed, ReadSpaced(SpacedDiff), Fingerprint, Fingerprint)!);
        Assert.Equal(" context\n-old\n+new", hunks.Body);
        Assert.True(target.CoversReportedLines(Assert.Single(observed.Hunks)));
        Assert.Null(target.ReadOnlyPreview(observed, ReadSpaced(SpacedDiff), Fingerprint, OtherFingerprint));
        Assert.Null(target.ReadOnlyPreview(observed,
            ReadSpaced(SpacedDiff.Replace("+new", "+different", StringComparison.Ordinal)), Fingerprint, Fingerprint));
    }

    [Theory]
    [InlineData("other-file-header")]
    [InlineData("other-original-marker")]
    [InlineData("extra-destination-marker-content")]
    [InlineData("second-file-section")]
    public void Read_only_spaced_diff_rejects_a_nonexact_file_record(string scenario)
    {
        string diff = scenario switch
        {
            "other-file-header" => SpacedDiff.Replace(" b/" + SpacedFileName, " b/My Project/notes 1.cs"),
            "other-original-marker" => SpacedDiff.Replace("--- a/" + SpacedFileName, "--- a/My Project/notes 1.cs"),
            "extra-destination-marker-content" => SpacedDiff.Replace("+++ b/" + SpacedFileName + "\t",
                "+++ b/" + SpacedFileName + "\tother"),
            _ => SpacedDiff + SpacedDiff,
        };
        Assert.Throws<FormatException>(() => CodingHunkReviewPlanner.ParseExactSpacedFileForReadOnlyReview(diff, SpacedFileName));
    }

    private static CodingHunkDiffRead ReadSpaced(string diff) =>
        new(true, "", diff, CodingHunkReviewPlanner.ParseExactSpacedFileForReadOnlyReview(diff, SpacedFileName));

    [Theory]
    [InlineData("fixed", "src/Worker.cs", 9, 10, null)]
    [InlineData("rejected", "src/Worker.cs", 9, 10, null)]
    [InlineData("open", "src/Worker.cs", 9, 10, "moved")]
    [InlineData("open", "src/Worker.cs", 0, 10, null)]
    [InlineData("open", "src/Worker.cs", 10, 9, null)]
    [InlineData("open", "../Worker.cs", 9, 10, null)]
    [InlineData("open", "src\\Worker.cs", 9, 10, null)]
    [InlineData("open", "src/Work\u2028er.cs", 9, 10, null)]
    public void Non_current_or_unrepresentable_findings_never_offer_navigation(
        string state, string path, int first, int last, string? outdated)
    {
        var row = Finding();
        row.State = state;
        row.File = path;
        row.StartLine = first;
        row.EndLine = last;
        row.OutdatedReason = outdated;
        Assert.Null(CodingPublishedFindingTarget.From(row, CodingPublishedFindingTarget.UniquePublishedIds([row])));
    }

    [Fact]
    public void Duplicate_publication_ids_cannot_select_either_row()
    {
        var row = Finding();
        var other = Finding();
        other.File = "src/Other.cs";
        var unique = CodingPublishedFindingTarget.UniquePublishedIds([row, other]);
        Assert.Empty(unique);
        Assert.Null(CodingPublishedFindingTarget.From(row, unique));
        Assert.Null(CodingPublishedFindingTarget.From(other, unique));
        row.Id = "malformed";
        Assert.Empty(CodingPublishedFindingTarget.UniquePublishedIds([row]));
    }

    [Theory]
    [InlineData("matched", true)]
    [InlineData("different-diff", false)]
    [InlineData("different-fingerprint", false)]
    [InlineData("different-path", false)]
    [InlineData("unsupported", false)]
    public void Preview_requires_two_equal_reads_and_same_verified_workspace(string scenario, bool shown)
    {
        var target = Target(Finding());
        var first = Read(Diff);
        var repeated = scenario switch
        {
            "different-diff" => Read(Diff.Replace("+new", "+changed", StringComparison.Ordinal)),
            "different-path" => first with { Hunks = [first.Hunks[0] with { RelativePath = "src/Other.cs" }] },
            "unsupported" => first with { Ready = false },
            _ => Read(Diff)
        };
        var rows = target.ReadOnlyPreview(first, repeated, Fingerprint,
            scenario == "different-fingerprint" ? OtherFingerprint : Fingerprint);
        if (!shown) Assert.Null(rows);
        else
        {
            var hunk = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<CodingHunkReviewPlanner.PickerHunkText>>(rows));
            Assert.Contains("-old", hunk.Body);
            Assert.Contains("+new", hunk.Body);
        }
    }

    [Theory]
    [InlineData("matched", true)]
    [InlineData("changed-review", false)]
    [InlineData("different-id", false)]
    [InlineData("failed-verification", false)]
    [InlineData("different-fingerprint", false)]
    public void Fresh_review_must_match_the_shown_publication_and_task_verification(string scenario, bool allowed)
    {
        const string shownReview = """{"findings":[]}""";
        string currentFingerprint = scenario == "different-fingerprint" ? OtherFingerprint : Fingerprint;
        var task = new AgentTaskDto
        {
            Id = scenario == "different-id" ? "other" : TaskId,
            Role = "coding", Status = AgentTaskStatus.Completed,
            Goal = "Synthetic finding review", CreatedUtc = DateTime.UnixEpoch, UpdatedUtc = DateTime.UnixEpoch,
            VerificationStatus = scenario == "failed-verification" ? "fail" : "pass",
            ReviewStatusJson = scenario == "changed-review" ? """{"findings":[{}]}""" : shownReview,
            ResultJson = $$"""
                {"goalReported":true,"verifiedByCommand":true,"verificationPending":false,
                "browserPostconditionPending":false,"checkpointSessionId":"{{TaskId}}",
                "verifiedWorkspaceFingerprint":"{{currentFingerprint}}"}
                """
        };
        Assert.Equal(allowed, CodingPublishedFindingTarget.MatchesPublishedReview(task, TaskId, Fingerprint, shownReview));
    }

    [Fact]
    public void Published_action_enters_the_read_only_dialog_before_any_selective_apply_control()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string views = Path.Combine(root.FullName, "src", "PaRuX.App", "Views");
        string handoff = File.ReadAllText(Path.Combine(views, "ChatView.NativeCodingHandoff.cs"));
        Assert.Contains("await ReviewSingleFileHunksAsync(message, preview, target, observedReview);", handoff);

        string view = File.ReadAllText(Path.Combine(views, "ChatView.SelectiveHunkReview.cs"));
        int previewBranch = view.IndexOf("await ViewPublishedFindingFileDiffAsync", StringComparison.Ordinal);
        int picker = view.IndexOf("var filePicker = new ComboBox", StringComparison.Ordinal);
        Assert.True(previewBranch >= 0 && picker > previewBranch);
        Assert.Contains("return;", view[previewBranch..picker]);
        string dialog = view[view.IndexOf("private async Task ViewPublishedFindingFileDiffAsync", StringComparison.Ordinal)..];
        Assert.Contains("finding.ReadOnlyPreview(first, repeated, verified, finalFingerprint)", dialog);
        Assert.Contains("if (isCurrent()) await preview.ShowAsync();", dialog);
        Assert.DoesNotContain("PrimaryButtonText", dialog);
        Assert.DoesNotContain("ApplyAsync", dialog);
    }

    [Theory]
    [InlineData("removedValue", true)]
    [InlineData("nEw[vAlUe]", true)]
    [InlineData("headerOnly", false)]
    [InlineData("contextOnly", false)]
    [InlineData("\\ No newline", false)]
    [InlineData("+New[Value]", false)]
    [InlineData("oldSuffix\nnewPrefix", false)]
    [InlineData("new.*", false)]
    [InlineData(" ", true)]
    [InlineData("", true)]
    public void Read_only_find_in_diff_matches_literal_displayed_changed_text_only(string query, bool expected)
    {
        const string body = """
            diff --git a/src/Worker.cs b/src/Worker.cs
            index 1234..5678 100644
            --- a/src/Worker.cs
            +++ b/src/Worker.cs
            @@ -9,2 +9,2 @@ headerOnly
             contextOnly
            -removedValue oldSuffix
            +newPrefix New[Value]
            \ No newline at end of file
            """ + "\n";
        var first = Read(body);
        var target = Target(Finding());
        var hunks = target.ReadOnlyPreview(first, first, Fingerprint, Fingerprint);
        Assert.NotNull(hunks);
        var hunk = Assert.Single(hunks);
        Assert.Equal(expected, CodingHunkReviewPlanner.MatchesChangedText(hunk, query));
        Assert.Contains("contextOnly", hunk.Body);
    }

    [Theory]
    [InlineData(0, "added", true)]
    [InlineData(1, "added", true)]
    [InlineData(1, "removed", false)]
    [InlineData(2, "added", false)]
    [InlineData(2, "rEmOvEd", true)]
    [InlineData(2, "contextOnly", false)]
    [InlineData(1, "", true)]
    [InlineData(2, " ", false)]
    [InlineData(9, "", false)]
    public void Direction_and_literal_query_apply_to_the_same_changed_line(int side, string query, bool expected)
    {
        var hunk = new CodingHunkReviewPlanner.PickerHunkText("@@ -9,2 +9,2 @@",
            " contextOnly\n-removed\n+added");
        Assert.Equal(expected, CodingHunkReviewPlanner.MatchesChangedText(hunk, query, (CodingHunkReviewPlanner.ChangedSide)side));
        Assert.Contains("contextOnly", hunk.Body);
    }

    [Fact]
    public void Direction_without_text_requires_a_change_on_the_selected_side()
    {
        var onlyRemoved = new CodingHunkReviewPlanner.PickerHunkText("@@ -9 +9,0 @@", "-old");
        var onlyAdded = new CodingHunkReviewPlanner.PickerHunkText("@@ -9,0 +9 @@", "+new");
        var both = new CodingHunkReviewPlanner.PickerHunkText("@@ -9 +9 @@", "-old\n+new");
        var items = new[] { onlyRemoved, onlyAdded, both };
        Assert.Equal(new[] { onlyAdded, both }, items.Where(h => CodingHunkReviewPlanner.MatchesChangedText(
            h, "", CodingHunkReviewPlanner.ChangedSide.Additions)).ToArray());
        Assert.Equal(new[] { onlyRemoved, both }, items.Where(h => CodingHunkReviewPlanner.MatchesChangedText(
            h, null, CodingHunkReviewPlanner.ChangedSide.Removals)).ToArray());
    }

    [Fact]
    public void Filtering_keeps_original_hunk_order_and_context_and_clear_restores_all()
    {
        const string body = """
            diff --git a/src/Worker.cs b/src/Worker.cs
            index 1234..5678 100644
            --- a/src/Worker.cs
            +++ b/src/Worker.cs
            @@ -9,2 +9,2 @@
             first context
            -old
            +visibleTarget
            @@ -19 +19 @@ visibleTarget in header
            -old
            +other
            @@ -29,2 +29,2 @@
             third context
            -visibleTarget
            +something else
            """ + "\n";
        var first = Read(body);
        var hunks = Target(Finding()).ReadOnlyPreview(first, first, Fingerprint, Fingerprint);
        Assert.NotNull(hunks);
        var visible = hunks.Where(h => CodingHunkReviewPlanner.MatchesChangedText(h, "visibleTarget")).ToArray();
        Assert.Equal(new[] { hunks[0], hunks[2] }, visible);
        Assert.Contains("first context", visible[0].Body);
        Assert.Contains("third context", visible[1].Body);
        Assert.Equal(hunks, hunks.Where(h => CodingHunkReviewPlanner.MatchesChangedText(h, "")).ToArray());
        Assert.False(CodingHunkReviewPlanner.MatchesChangedText(hunks[0],
            new string('x', CodingHunkReviewPlanner.MaximumChangedTextFilterLength + 1)));
    }

    [Fact]
    public void Clearing_published_finding_filters_renders_only_the_final_combination()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views",
            "ChatView.SelectiveHunkReview.cs"));
        int apply = view.IndexOf("void ApplyFindingDiffFilters()", StringComparison.Ordinal);
        int clear = view.IndexOf("clearFilter.Click += (_, _) =>", apply, StringComparison.Ordinal);
        int end = view.IndexOf("var preview = new ContentDialog", clear, StringComparison.Ordinal);
        Assert.True(apply >= 0 && clear > apply && end > clear);
        string rebuild = view[apply..clear];
        int guard = rebuild.IndexOf("if (!isCurrent() || clearingFindingDiffFilters) return;", StringComparison.Ordinal);
        Assert.InRange(guard, 0, rebuild.IndexOf("matchingRows.Clear()", StringComparison.Ordinal) - 1);

        string reset = view[clear..end];
        int begin = reset.IndexOf("clearingFindingDiffFilters = true;", StringComparison.Ordinal);
        int update = reset.IndexOf("lineFilter.IsChecked = false;", StringComparison.Ordinal);
        int finalControl = reset.IndexOf("filter.Text = string.Empty;", StringComparison.Ordinal);
        int release = reset.IndexOf("clearingFindingDiffFilters = false;", StringComparison.Ordinal);
        int render = reset.IndexOf("ApplyFindingDiffFilters();", StringComparison.Ordinal);
        Assert.True(begin >= 0 && update > begin && finalControl > update && release > finalControl && render > release);
        Assert.Equal(render, reset.LastIndexOf("ApplyFindingDiffFilters();", StringComparison.Ordinal));
    }

    [Fact]
    public void Native_filter_consumes_only_admitted_snapshot_never_a_new_request_or_apply()
    {
        const string relativePath = "src/PaRuX.App/Views/ChatView.SelectiveHunkReview.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relativePath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relativePath));
        int admission = view.IndexOf("finding.ReadOnlyPreview(first, repeated, verified, finalFingerprint)", StringComparison.Ordinal);
        int start = view.IndexOf("void ApplyFindingDiffFilters()", admission, StringComparison.Ordinal);
        int end = view.IndexOf("var preview = new ContentDialog", start, StringComparison.Ordinal);
        string filter = view[start..end];
        Assert.Contains("if (!isCurrent() || clearingFindingDiffFilters) return;", filter);
        Assert.Contains("(!onlyReportedLines || coversReportedLines)", filter);
        Assert.Contains("MatchesChangedText(hunk, filter.Text, side)", filter);
        Assert.Contains("sideFilter.SelectionChanged += (_, _) => ApplyFindingDiffFilters();", filter);
        Assert.Contains("sideFilter.SelectedIndex = 0;", filter);
        Assert.Contains("lineFilter.Checked += (_, _) => ApplyFindingDiffFilters();", filter);
        Assert.Contains("lineFilter.IsChecked = false;", filter);
        Assert.Contains("finding.CoversReportedLines(repeated.Hunks[i])", view[admission..start]);
        Assert.Contains("if (visible) matchingRows.Add(i);", filter);
        Assert.Contains("RenderFindingDiffSelection(0);", filter);
        int render = view.IndexOf("void RenderFindingDiffSelection(int direction)", admission, StringComparison.Ordinal);
        Assert.True(render >= 0 && render < start);
        string navigation = view[render..start];
        Assert.Contains("if (!isCurrent()) return;", navigation);
        Assert.Contains("SelectSnapshotBlock(matchingRows, selectedBlock, direction)", navigation);
        Assert.Contains("rows[i].Block.Visibility = matches && (!oneAtATime || selectedBlock == i)", navigation);
        Assert.Contains("previousBlock.Click += (_, _) => RenderFindingDiffSelection(-1);", navigation);
        Assert.Contains("nextBlock.Click += (_, _) => RenderFindingDiffSelection(1);", navigation);
        Assert.Contains("chosen.OriginalIndex + 1", navigation);
        Assert.DoesNotContain("GetAsync", navigation);
        Assert.DoesNotContain("ReadAsync", navigation);
        Assert.DoesNotContain("ApplyAsync", navigation);
        Assert.Contains("filter.Text = string.Empty;", filter);
        Assert.DoesNotContain("GetAsync", filter);
        Assert.DoesNotContain("ReadAsync", filter);
        Assert.DoesNotContain("ApplyAsync", filter);
        Assert.DoesNotContain("Fingerprint", filter);
        Assert.Contains("Chat_CodingTask_FindingDiffFilter", view[admission..start]);
    }

    [Theory]
    [InlineData("src/Worker.cs", 9, 1, true)]
    [InlineData("src/Worker.cs", 10, 1, true)]
    [InlineData("src/Worker.cs", 8, 2, true)]
    [InlineData("src/Worker.cs", 8, 1, false)]
    [InlineData("src/Worker.cs", 11, 1, false)]
    [InlineData("src/Worker.cs", 9, 0, false)]
    [InlineData("src/Worker.cs", 0, 10, false)]
    [InlineData("src/Worker.cs", 9, int.MaxValue, false)]
    [InlineData("src/worker.cs", 9, 2, false)]
    [InlineData("src/Other.cs", 9, 2, false)]
    public void Reported_line_filter_matches_only_exact_new_side_snapshot_ranges(
        string path, int newStart, int newCount, bool expected)
    {
        CodingReviewHunk original = Assert.Single(Read(Diff).Hunks);
        var hunk = original with { RelativePath = path, NewStart = newStart, NewCount = newCount };
        Assert.Equal(expected, Target(Finding()).CoversReportedLines(hunk));
    }

    private static CodingHunkDiffRead Read(string diff) => new(true, "", diff, CodingHunkReviewPlanner.Parse(diff));

    private static CodingPublishedFindingTarget Target(AgentReviewFindingStatusDto row) =>
        Assert.IsType<CodingPublishedFindingTarget>(
            CodingPublishedFindingTarget.From(row, CodingPublishedFindingTarget.UniquePublishedIds([row])));

    private static AgentReviewFindingStatusDto Finding() =>
        new() { Id = FindingId, File = FileName, StartLine = 9, EndLine = 10, State = "open" };
}
