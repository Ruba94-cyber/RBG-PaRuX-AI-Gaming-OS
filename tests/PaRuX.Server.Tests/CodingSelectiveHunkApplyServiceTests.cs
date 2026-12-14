using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using PaRuX.Services;
using PaRuX.Models;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>
/// Real local-file transaction tests on disposable synthetic folders.
/// These do not invoke a real coding model, Git push or the Windows UI.
/// </summary>
public sealed class CodingSelectiveHunkApplyServiceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "parux-hunk-apply-test-" + Guid.NewGuid().ToString("N"));
    private string Target => Path.Combine(_root, "code.txt");

    private const string Diff =
        "diff --git a/code.txt b/code.txt\n" +
        "--- a/code.txt\n+++ b/code.txt\n" +
        "@@ -1,2 +1,2 @@\n one\n-old\n+new\n" +
        "@@ -4 +4 @@\n-last\n+changed\n";

    public CodingSelectiveHunkApplyServiceTests() =>
        Directory.CreateDirectory(_root);

    [Fact]
    public void Selective_review_requires_exact_chat_card_task_and_loaded_anchor()
    {
        var message = new ChatMessage { MessageId = "message", CodeTaskId = "task" };
        var owner = new Conversation { Messages = [message] };
        var anchor = new object();
        var claim = new CodingSelectiveHunkReviewOwnership(owner, message, "task", anchor);

        Assert.True(claim.Matches(owner, anchor));
        Assert.False(claim.Matches(new Conversation { Id = owner.Id, Messages = [message] }, anchor));
        Assert.False(claim.Matches(owner, null));
        Assert.False(claim.Matches(owner, new object()));
        message.CodeTaskId = "TASK";
        Assert.False(claim.Matches(owner, anchor));
        message.CodeTaskId = "task";
        owner.Messages[0] = new ChatMessage { MessageId = message.MessageId, CodeTaskId = "task" };
        Assert.False(claim.Matches(owner, anchor));
    }

    [Fact]
    public void Selective_review_invalidation_is_sticky_even_after_return_to_the_same_chat()
    {
        var message = new ChatMessage { CodeTaskId = "task" };
        var owner = new Conversation { Messages = [message] };
        var anchor = new object();
        var claim = new CodingSelectiveHunkReviewOwnership(owner, message, "task", anchor);

        Assert.True(claim.Matches(owner, anchor));
        claim.Invalidate(); // ConversationChanged or Unloaded, even if the same references return.
        Assert.False(claim.Matches(owner, anchor));
        Assert.True(new CodingSelectiveHunkReviewOwnership(owner, message, "task", anchor).Matches(owner, anchor));
    }

    private static string Sha(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private (CodingReviewChoice[] Decisions, CodingHunkPreviewResult Preview)
        Approve(string before, bool takeSecond = false)
    {
        var hunks = CodingHunkReviewPlanner.Parse(Diff);
        var decisions = new[]
        {
            new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept),
            new CodingReviewChoice(hunks[1].Id,
                takeSecond ? CodingHunkDecision.Accept : CodingHunkDecision.Reject)
        };
        var preview = CodingSelectiveHunkPreview.Create("code.txt", before, hunks, decisions);
        Assert.True(preview.Ready, preview.Explanation);
        return (decisions, preview);
    }

    [Fact]
    public void Preview_is_read_only_and_binds_exact_source_and_result_digests()
    {
        const string before = "one\nold\nmiddle\nlast\n";
        File.WriteAllText(Target, before);
        var reviewed = Approve(before);
        CodingHunkPreviewResult preview =
            CodingSelectiveHunkApplyService.PreparePreview(_root, "code.txt", Diff, reviewed.Decisions);
        Assert.True(preview.Ready, preview.Explanation);
        Assert.Equal(reviewed.Preview.PreimageSha256, preview.PreimageSha256);
        Assert.Equal(reviewed.Preview.CandidateSha256, preview.CandidateSha256);
        Assert.Equal(before, File.ReadAllText(Target));

        CodingSelectiveHunkApplyResult result = CodingSelectiveHunkApplyService.Apply(
            _root, "code.txt", Diff, reviewed.Decisions,
            preview.PreimageSha256, preview.CandidateSha256!,
            explicitOneShotApproval: true);
        Assert.True(result.Applied, result.Explanation);
        Assert.Equal(preview.CandidateText, File.ReadAllText(Target));
    }

    [Fact]
    public void Prior_same_project_journal_is_forwarded_without_leaking_it_in_the_status_or_writing_files()
    {
        const string before = "one\nold\nmiddle\nlast\n";
        File.WriteAllText(Target, before);
        string previousTarget = Path.Combine(_root, "prior.txt");
        File.WriteAllText(previousTarget, "prior before");
        DirectoryInfo stage = Directory.CreateTempSubdirectory("parux-prior-journal-fixture");
        string? pending = null;
        try
        {
            File.WriteAllText(Path.Combine(stage.FullName, "prior.txt"), "prior planned");
            using (var prior = ShadowApplyTransaction.Begin(_root, stage.FullName,
                [new ShadowApplyTransaction.Mutation("Modified", "prior.txt")]))
            {
                pending = prior.RecoveryPath;
                // Simulate an ordinary newer edit with synthetic local text.
                File.WriteAllText(previousTarget, "newer editor change");
                Assert.False(prior.TryRollback());
            }
            string journal = Path.Combine(pending!, "PENDING.json");
            byte[] previousJournal = File.ReadAllBytes(journal);
            var projectJournals = ShadowApplyRecoveryService.ListPendingJournals(_root);
            Assert.Equal(pending, Assert.Single(projectJournals).RecoveryDirectory);

            var reviewed = Approve(before);
            var unapproved = CodingSelectiveHunkApplyService.Apply(_root, "code.txt", Diff, reviewed.Decisions,
                reviewed.Preview.PreimageSha256, reviewed.Preview.CandidateSha256!, explicitOneShotApproval: false);
            Assert.False(unapproved.Applied);
            Assert.Null(unapproved.UnresolvedRecoveryPath);
            var result = CodingSelectiveHunkApplyService.Apply(_root, "code.txt", Diff, reviewed.Decisions,
                reviewed.Preview.PreimageSha256, reviewed.Preview.CandidateSha256!, explicitOneShotApproval: true);

            Assert.False(result.Applied);
            Assert.Equal(pending, result.UnresolvedRecoveryPath);
            Assert.DoesNotContain(pending!, result.Explanation);
            Assert.Equal(previousJournal, File.ReadAllBytes(journal));
            Assert.Equal(before, File.ReadAllText(Target));
            Assert.Equal("newer editor change", File.ReadAllText(previousTarget));
            Assert.Single(ShadowApplyRecoveryService.ListPendingJournals(_root));
            Assert.Empty(ShadowApplyRecoveryService.ListPendingJournals(stage.FullName));
            using var lease = ShadowApplyTransaction.AcquireProjectLease(_root);
        }
        finally
        {
            if (pending != null && Directory.Exists(pending)) Directory.Delete(pending, recursive: true);
            stage.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_live_locked_project_does_not_claim_to_have_an_unresolved_journal()
    {
        const string before = "one\nold\nmiddle\nlast\n";
        File.WriteAllText(Target, before);
        var reviewed = Approve(before);
        using var lease = ShadowApplyTransaction.AcquireProjectLease(_root);
        var result = CodingSelectiveHunkApplyService.Apply(_root, "code.txt", Diff, reviewed.Decisions,
            reviewed.Preview.PreimageSha256, reviewed.Preview.CandidateSha256!, explicitOneShotApproval: true);

        Assert.False(result.Applied);
        Assert.Null(result.UnresolvedRecoveryPath);
        Assert.Equal(before, File.ReadAllText(Target));
        Assert.Empty(ShadowApplyRecoveryService.ListPendingJournals(_root));
    }

    [Theory]
    [InlineData("one\r\nold\r\nmiddle\nlast\r\n")]
    [InlineData("one\nold\nmiddle\r\nlast\n")]
    public void Mixed_newlines_are_not_normalized_by_selective_preview_or_apply(string original)
    {
        byte[] source = Encoding.UTF8.GetBytes(original);
        File.WriteAllBytes(Target, source);
        var hunks = CodingHunkReviewPlanner.Parse(Diff);
        var decisions = new[]
        {
            new CodingReviewChoice(hunks[0].Id, CodingHunkDecision.Accept),
            new CodingReviewChoice(hunks[1].Id, CodingHunkDecision.Reject)
        };
        var preview = CodingSelectiveHunkApplyService.PreparePreview(_root, "code.txt", Diff, decisions);
        Assert.False(preview.Ready);
        Assert.Null(preview.CandidateText);
        Assert.Contains("Mixed or unsupported line endings", preview.Explanation);

        var result = CodingSelectiveHunkApplyService.Apply(_root, "code.txt", Diff, decisions,
            Sha(original), Sha("one\r\nnew\r\nmiddle\r\nlast\r\n"), explicitOneShotApproval: true);
        Assert.False(result.Applied);
        Assert.Equal(source, File.ReadAllBytes(Target));
    }

    [Fact]
    public void Preview_refuses_file_changed_from_worktree_diff_and_invalid_utf8()
    {
        File.WriteAllText(Target, "unrelated\n");
        var reviewed = Approve("one\nold\nmiddle\nlast\n");
        var stale = CodingSelectiveHunkApplyService.PreparePreview(
            _root, "code.txt", Diff, reviewed.Decisions);
        Assert.False(stale.Ready);
        Assert.Equal("unrelated\n", File.ReadAllText(Target));

        byte[] invalid = { 0xFF, 0xFE, 0x00 };
        File.WriteAllBytes(Target, invalid);
        Assert.False(CodingSelectiveHunkApplyService.PreparePreview(
            _root, "code.txt", Diff, reviewed.Decisions).Ready);
        Assert.Equal(invalid, File.ReadAllBytes(Target));
    }

    private sealed class ReportedLengthStream(byte[] data, long reportedLength) : MemoryStream(data)
    {
        public override long Length => reportedLength;
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(4_000_001)]
    public void A_snapshot_that_disagrees_with_the_open_file_size_returns_no_review_bytes(long length)
    {
        using var stream = new ReportedLengthStream([1, 2, 3], length);
        Assert.Throws<InvalidDataException>(() => CodingSelectiveHunkApplyService.ReadSizedSnapshot(stream));
        if (length > 4_000_000) Assert.Equal(0, stream.Position);
    }

    [Fact]
    public void Previewing_an_ordinary_small_file_does_not_allocate_the_full_limit()
    {
        const string before = "one\nold\nmiddle\nlast\n";
        File.WriteAllText(Target, before);
        var reviewed = Approve(before);
        CodingHunkPreviewResult Read() =>
            CodingSelectiveHunkApplyService.PreparePreview(_root, "code.txt", Diff, reviewed.Decisions);
        Assert.True(Read().Ready);
        Assert.True(Read().Ready);

        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var preview = Read();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;

        Assert.True(preview.Ready, preview.Explanation);
        Assert.Equal(reviewed.Preview.CandidateSha256, preview.CandidateSha256);
        Assert.InRange(bytes, 0, 1_000_000);
        Assert.Equal(before, File.ReadAllText(Target));
    }

    [Fact]
    public void Exact_one_shot_approval_applies_only_selected_hunk_through_journal()
    {
        const string before = "one\nold\nmiddle\nlast\n";
        File.WriteAllText(Target, before);
        var approved = Approve(before);
        var result = CodingSelectiveHunkApplyService.Apply(
            _root, "code.txt", Diff, approved.Decisions,
            approved.Preview.PreimageSha256, approved.Preview.CandidateSha256!,
            explicitOneShotApproval: true);

        Assert.True(result.Applied, result.Explanation);
        Assert.Equal("one\nnew\nmiddle\nlast\n", File.ReadAllText(Target));
        Assert.Null(result.UnresolvedRecoveryPath);
        Assert.False(Directory.EnumerateFiles(_root, "*.tmp", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public void Missing_approval_or_wrong_candidate_digest_never_changes_user_file()
    {
        const string before = "one\nold\nmiddle\nlast\n";
        File.WriteAllText(Target, before);
        var approved = Approve(before);
        var refused = CodingSelectiveHunkApplyService.Apply(
            _root, "code.txt", Diff, approved.Decisions,
            approved.Preview.PreimageSha256, approved.Preview.CandidateSha256!,
            explicitOneShotApproval: false);
        Assert.False(refused.Applied);

        refused = CodingSelectiveHunkApplyService.Apply(
            _root, "code.txt", Diff, approved.Decisions,
            approved.Preview.PreimageSha256, Sha("unexpected"),
            explicitOneShotApproval: true);
        Assert.False(refused.Applied);
        Assert.Equal(before, File.ReadAllText(Target));
    }

    [Fact]
    public void Human_edit_since_review_is_preserved_instead_of_overwritten()
    {
        const string before = "one\nold\nmiddle\nlast\n";
        File.WriteAllText(Target, before);
        var approved = Approve(before);
        File.WriteAllText(Target, "outside modification\n");
        var refused = CodingSelectiveHunkApplyService.Apply(
            _root, "code.txt", Diff, approved.Decisions,
            approved.Preview.PreimageSha256, approved.Preview.CandidateSha256!,
            explicitOneShotApproval: true);
        Assert.False(refused.Applied);
        Assert.Equal("outside modification\n", File.ReadAllText(Target));
    }

    [Fact]
    public void No_patch_may_target_git_metadata_or_a_different_reviewed_path()
    {
        const string before = "one\nold\nmiddle\nlast\n";
        File.WriteAllText(Target, before);
        var approved = Approve(before);
        var wrong = CodingSelectiveHunkApplyService.Apply(
            _root, ".git/config", Diff, approved.Decisions,
            approved.Preview.PreimageSha256, approved.Preview.CandidateSha256!,
            explicitOneShotApproval: true);
        Assert.False(wrong.Applied);
        wrong = CodingSelectiveHunkApplyService.Apply(
            _root, "another.txt", Diff, approved.Decisions,
            approved.Preview.PreimageSha256, approved.Preview.CandidateSha256!,
            explicitOneShotApproval: true);
        Assert.False(wrong.Applied);
        Assert.Equal(before, File.ReadAllText(Target));
    }

    [Fact]
    public void Concurrent_file_edit_at_final_replace_gate_keeps_the_human_edit_and_journal()
    {
        const string before = "one\nold\nmiddle\nlast\n";
        File.WriteAllText(Target, before);
        var approved = Approve(before);
        using (ShadowApplyFaults.Install((point, _) =>
        {
            if (point == "shadow.before-replace")
                File.WriteAllText(Target, "human edit during replace\n");
        }))
        {
            var result = CodingSelectiveHunkApplyService.Apply(
                _root, "code.txt", Diff, approved.Decisions,
                approved.Preview.PreimageSha256, approved.Preview.CandidateSha256!,
                explicitOneShotApproval: true);
            Assert.False(result.Applied);
            Assert.Equal("human edit during replace\n", File.ReadAllText(Target));
            Assert.NotNull(result.UnresolvedRecoveryPath);
            Assert.True(File.Exists(Path.Combine(result.UnresolvedRecoveryPath!, "PENDING.json")));
            // Test-only cleanup of a synthetic unresolved journal. Production
            // requires owner recovery review and never deletes it automatically.
            Directory.Delete(result.UnresolvedRecoveryPath!, recursive: true);
        }
    }

    [Fact]
    public void Invalid_utf8_with_even_a_matching_hash_is_not_modified()
    {
        byte[] bytes = { 0xFF, 0xFE, 0x00, 0x80 };
        File.WriteAllBytes(Target, bytes);
        var approved = Approve("one\nold\nmiddle\nlast\n");
        var result = CodingSelectiveHunkApplyService.Apply(
            _root, "code.txt", Diff, approved.Decisions,
            Convert.ToHexString(SHA256.HashData(bytes)),
            approved.Preview.CandidateSha256!, true);
        Assert.False(result.Applied);
        Assert.Equal(bytes, File.ReadAllBytes(Target));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
    }
}
