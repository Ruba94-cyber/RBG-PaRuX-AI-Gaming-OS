using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CodingSavedFindingDiffTests
{
    private const string Id = "1234567890abcdef";
    private const string TaskId = "synthetic-task";
    private const string Path = "My Project/model.cs";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Fact]
    public void Exact_published_finding_opens_only_its_saved_file_and_marks_verified_new_side_coordinates()
    {
        string selected = File(Path, "@@ -4,3 +4,3 @@\n prefix\n-old body\n+new body\n suffix\n");
        string other = File("another.cs", "@@ -5 +5 @@\n-unrelated-one\n+unrelated-two\n");
        var finding = Finding(Path, 5, 6);
        var task = Verified(other + selected, finding);
        var offer = For(task, finding);

        var opened = Assert.IsType<CodingHunkReviewPlanner.SavedFindingDiff>(offer.Resolve(task, TaskId, task.ResultJson!, other + selected));
        Assert.Equal(Path, opened.FileLabel);
        Assert.Equal(selected, opened.ExactFileDiff);
        Assert.DoesNotContain("unrelated", opened.ExactFileDiff);
        Assert.NotNull(opened.ReportedLineContext);
        Assert.Equal(new int?[] { 5, 6 }, opened.ReportedLineContext.Where(row => row.IsMatch).Select(row => row.NewLine));
        Assert.Contains(opened.ReportedLineContext, row => row.IsMatch && row.EscapedRecord == "+new body");
        Assert.All(opened.ReportedLineContext.Where(row => row.NewLine == null), row => Assert.False(row.IsMatch));
    }

    [Theory]
    [InlineData("out-of-snapshot")]
    [InlineData("partial-range")]
    [InlineData("old-side-only")]
    [InlineData("deleted-only")]
    [InlineData("range-too-wide")]
    [InlineData("overlapping-hunks")]
    [InlineData("across-two-hunks")]
    public void Incomplete_or_ambiguous_reported_ranges_do_not_guess_a_focus(string scenario)
    {
        string body = "@@ -4,3 +4,3 @@\n prefix\n-old body\n+new body\n suffix\n";
        (int first, int last) = scenario switch
        {
            "out-of-snapshot" => (18, 19), "partial-range" => (5, 8),
            "old-side-only" => (9, 9), "range-too-wide" => (4, 12),
            "across-two-hunks" => (6, 9), _ => (5, 5)
        };
        if (scenario == "deleted-only")
        {
            first = last = 1;
            body = "@@ -1 +0,0 @@\n-removed\n";
        }
        if (scenario == "old-side-only")
            body = "@@ -1 +0,0 @@\n-removed opening\n@@ -7,3 +6,3 @@\n unchanged\n-old body\n+new body\n unchanged end\n";
        if (scenario == "overlapping-hunks") body += "@@ -5 +5 @@\n-old known\n+new competing\n";
        if (scenario == "across-two-hunks") body += "@@ -9 +9 @@\n-old known\n+new competing\n";
        string diff = File("model.cs", body);
        var finding = Finding("model.cs", first, last);
        var task = Verified(diff, finding);
        var opened = For(task, finding).Resolve(task, TaskId, task.ResultJson!, diff);
        if (scenario == "overlapping-hunks")
        {
            // The common verified parser rejects an overlapping saved file entirely.
            Assert.Null(opened);
            return;
        }
        Assert.NotNull(opened);
        Assert.Equal(diff, opened.ExactFileDiff);
        Assert.Null(opened.ReportedLineContext);
    }

    [Theory]
    [InlineData("different-file")]
    [InlineData("case-alias")]
    [InlineData("duplicate-id")]
    [InlineData("case-aliased-id-value")]
    [InlineData("case-aliased-id-field")]
    [InlineData("missing-state")]
    [InlineData("new-review")]
    [InlineData("new-result")]
    [InlineData("wrong-task")]
    [InlineData("different-diff")]
    [InlineData("forged-fingerprint")]
    public void Saved_review_never_uses_an_unconfirmed_finding_or_a_different_snapshot(string variant)
    {
        string diff = File("model.cs", "@@ -1 +1 @@\n-old\n+new\n");
        var finding = Finding(variant == "different-file" ? "another.cs" : variant == "case-alias" ? "Model.cs" : "model.cs", 1, 1);
        var task = Verified(diff, finding);
        task.ReviewStatusJson = variant switch
        {
            "duplicate-id" => JsonSerializer.Serialize(new { findings = new[] { finding, finding } }, Wire),
            "case-aliased-id-value" => JsonSerializer.Serialize(new { findings = new[]
            {
                finding, new AgentReviewFindingStatusDto { Id = Id.ToUpperInvariant(), File = "elsewhere.cs" }
            } }, Wire),
            "case-aliased-id-field" => task.ReviewStatusJson!.Replace("\"id\":", "\"ID\":", StringComparison.Ordinal),
            "missing-state" => task.ReviewStatusJson!.Replace(",\"state\":\"open\"", "", StringComparison.Ordinal),
            _ => task.ReviewStatusJson
        };
        var offer = For(task, finding);
        string previous = task.ResultJson!;
        switch (variant)
        {
            case "new-review": task.ReviewStatusJson = task.ReviewStatusJson!.Replace("\"open\"", "\"accepted\"", StringComparison.Ordinal); break;
            case "new-result": task.ResultJson += " "; break;
            case "forged-fingerprint":
                task.ResultJson = previous.Replace(CodingWorkspaceVerificationFingerprint.FingerprintDiff(diff)!, new string('a', 64), StringComparison.Ordinal);
                previous = task.ResultJson!;
                break;
        }
        Assert.Null(offer.Resolve(task, variant == "wrong-task" ? "different-task" : TaskId,
            previous, variant == "different-diff" ? diff + "\n" : diff));
    }

    [Theory]
    [InlineData("exact", true)]
    [InlineData("different-finding-document", false)]
    [InlineData("different-receipt", false)]
    [InlineData("unverified-receipt", false)]
    [InlineData("different-task", false)]
    public void Render_attestation_requires_the_same_review_and_exact_valid_receipt(string scenario, bool accepted)
    {
        string diff = File("model.cs", "@@ -1 +1 @@\n-old\n+new\n");
        var finding = Finding("model.cs", 1, 1);
        var original = Verified(diff, finding);
        var reviewed = Verified(diff, finding);
        if (scenario == "different-finding-document") reviewed.ReviewStatusJson += " ";
        if (scenario == "different-receipt") reviewed.ResultJson += " ";
        if (scenario == "unverified-receipt") reviewed.VerificationStatus = "fail";
        if (scenario == "different-task") reviewed.Id += "-other";
        Assert.Equal(accepted, CodingSavedFindingOffer.MatchesRenderedReview(original, reviewed, TaskId));
    }

    [Theory]
    [InlineData("current", 1, true)]
    [InlineData("pane-retired-before", 0, false)]
    [InlineData("peer-replaced-before-identical-bytes", 0, false)]
    [InlineData("hidden-pane-before", 0, false)]
    [InlineData("hidden-pane-after", 1, false)]
    [InlineData("finding-pane-replaced", 1, false)]
    [InlineData("conversation-retired", 1, false)]
    [InlineData("different-peer", 1, false)]
    [InlineData("retired-at-publication", 1, false)]
    [InlineData("cancelled-after-read", 1, false)]
    public async Task Production_review_callback_never_borrows_a_live_conversation_or_a_sibling_pane(
        string scenario, int expectedReads, bool expectedPreview)
    {
        string diff = File("model.cs", "@@ -1 +1 @@\n-old\n+new\n");
        var finding = Finding("model.cs", 1, 1);
        var task = Verified(diff, finding);
        var offer = For(task, finding);
        object pane = new(), selectedPane = pane;
        bool currentConversation = true, currentPeer = scenario != "peer-replaced-before-identical-bytes";
        bool visible = scenario != "hidden-pane-before";
        int reads = 0, checks = 0;
        using var request = new CancellationTokenSource();
        if (scenario == "pane-retired-before") selectedPane = new();
        var result = await offer.ReadOwnedAsync(TaskId, task.ResultJson!, diff,
            () => ++checks < (scenario == "retired-at-publication" ? 3 : int.MaxValue) && currentConversation
                && visible && currentPeer && ReferenceEquals(pane, selectedPane),
            async token =>
            {
                reads++;
                Assert.Equal(request.Token, token);
                await Task.Yield();
                if (scenario == "finding-pane-replaced") selectedPane = new(); // Other finding panes can be live.
                if (scenario == "conversation-retired") currentConversation = false;
                if (scenario == "different-peer") currentPeer = false;
                if (scenario == "hidden-pane-after") visible = false;
                if (scenario == "cancelled-after-read") request.Cancel();
                return task;
            }, request.Token);
        Assert.Equal(expectedReads, reads);
        Assert.Equal(expectedPreview, result is not null);
    }

    private static CodingSavedFindingOffer For(AgentTaskDto task, AgentReviewFindingStatusDto finding) =>
        new(finding.Id, CodingPublishedFindingTarget.From(finding, new HashSet<string> { finding.Id })!, task.ReviewStatusJson!);

    private static AgentReviewFindingStatusDto Finding(string path, int first, int last) =>
        new() { Id = Id, File = path, StartLine = first, EndLine = last, State = "open", Message = "Synthetic finding" };

    private static AgentTaskDto Verified(string diff, AgentReviewFindingStatusDto finding)
    {
        string head = new('c', 40);
        string digest = CodingWorkspaceVerificationFingerprint.FingerprintDiff(diff)!;
        string fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(".:" + head + ":" + digest)));
        return new AgentTaskDto
        {
            Id = TaskId, Role = "coding", VerificationStatus = "pass", Status = AgentTaskStatus.Completed,
            Goal = "Synthetic saved review", CreatedUtc = DateTime.UnixEpoch, UpdatedUtc = DateTime.UnixEpoch,
            ReviewStatusJson = JsonSerializer.Serialize(new { findings = new[] { finding } }, Wire),
            ResultJson = JsonSerializer.Serialize(new
            {
                goalReported = true, verifiedByCommand = true, verificationPending = false, browserPostconditionPending = false,
                checkpointSessionId = TaskId, workspaceMode = "single-repository",
                verifiedWorkspaceFingerprint = fingerprint, diff, verifiedInlineDiff = new { version = 1, head, diffSha256 = digest }
            }, Wire)
        };
    }

    private static string File(string path, string body)
    {
        string marker = path.Contains(' ') ? "\t\n" : "\n";
        return "diff --git a/" + path + " b/" + path + "\nindex 1111111..2222222 100644\n--- a/" + path + marker
            + "+++ b/" + path + marker + body;
    }
}
