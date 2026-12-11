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
        """;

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

    private static CodingHunkDiffRead Read(string diff) => new(true, "", diff, CodingHunkReviewPlanner.Parse(diff));

    private static CodingPublishedFindingTarget Target(AgentReviewFindingStatusDto row) =>
        Assert.IsType<CodingPublishedFindingTarget>(
            CodingPublishedFindingTarget.From(row, CodingPublishedFindingTarget.UniquePublishedIds([row])));

    private static AgentReviewFindingStatusDto Finding() =>
        new() { Id = FindingId, File = FileName, StartLine = 9, EndLine = 10, State = "open" };
}
