using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class AuditIntegrityFailureEvidenceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-audit-diagnosis-");
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Theory]
    [InlineData("edited-entry", AuditVerificationFailureKind.BrokenChain, 1, "integrity chain")]
    [InlineData("unreadable-entry", AuditVerificationFailureKind.UnreadableRecords, null, "entries cannot be read")]
    [InlineData("truncated-chain", AuditVerificationFailureKind.CheckpointMismatch, 2, "does not match the saved checkpoint")]
    [InlineData("unreadable-checkpoint", AuditVerificationFailureKind.StorageUnavailable, null, "could not be read")]
    public void Actual_local_ledger_failure_distinguishes_causes_preserves_bytes_and_suppresses_rows(
        string problem, AuditVerificationFailureKind expected, int? position, string label)
    {
        string path = Path.Combine(_root.FullName, "audit.jsonl");
        string head = path + ".head";
        var ledger = new AuditLogService(path);
        ledger.Append("role.set", "desktop", "synthetic-entry-one");
        ledger.Append("role.set", "desktop", "synthetic-entry-two");
        string[] entries = File.ReadAllLines(path);
        switch (problem)
        {
            case "edited-entry":
                entries[0] = entries[0].Replace("synthetic-entry-one", "synthetic-entry-modified", StringComparison.Ordinal);
                File.WriteAllLines(path, entries);
                break;
            case "unreadable-entry": File.AppendAllText(path, "{ malformed record }\n"); break;
            case "truncated-chain": File.WriteAllLines(path, [entries[0]]); break;
            case "unreadable-checkpoint": File.WriteAllText(head, "{ malformed checkpoint }"); break;
        }
        byte[] beforeLog = File.ReadAllBytes(path);
        byte[] beforeHead = File.ReadAllBytes(head);

        // Review the actual JSON receipt, as the owner view does.
        var wire = JsonSerializer.Serialize(ledger.ReviewRecent(1), Wire);
        var snapshot = Assert.IsType<AuditReviewedSnapshot>(JsonSerializer.Deserialize<AuditReviewedSnapshot>(wire, Wire));

        Assert.False(snapshot.Verification.Intact);
        Assert.False(snapshot.Verification.Checkpointed);
        Assert.Equal(expected, snapshot.Verification.FailureKind);
        Assert.Equal((long?)position, snapshot.Verification.FirstBrokenSequence);
        Assert.Empty(snapshot.Recent);
        Assert.True(ActivityLogReviewWindow.MatchesRecentSnapshot(snapshot));
        string displayed = ActivityLogReviewWindow.FailureStatus(snapshot.Verification, italian: false);
        Assert.Contains(label, displayed);
        Assert.DoesNotContain("synthetic-entry", displayed);
        Assert.DoesNotContain(path, displayed);
        Assert.Equal(beforeLog, File.ReadAllBytes(path));
        Assert.Equal(beforeHead, File.ReadAllBytes(head));
    }

    [Fact]
    public void An_unavailable_log_path_is_not_an_empty_intact_ledger()
    {
        string path = Directory.CreateDirectory(Path.Combine(_root.FullName, "audit.jsonl")).FullName;
        var snapshot = new AuditLogService(path).ReviewRecent(1);
        Assert.False(snapshot.Verification.Intact);
        Assert.Equal(AuditVerificationFailureKind.StorageUnavailable, snapshot.Verification.FailureKind);
        Assert.True(ActivityLogReviewWindow.MatchesRecentSnapshot(snapshot));
        Assert.Empty(snapshot.Recent);
        Assert.Empty(Directory.GetFileSystemEntries(path));
    }

    [Fact]
    public void Successful_and_legacy_receipts_keep_the_existing_wire_and_generic_legacy_failure_label()
    {
        var ledger = new AuditLogService(Path.Combine(_root.FullName, "audit.jsonl"));
        Assert.Null(ledger.ReviewRecent().Verification.FailureKind);
        ledger.Append("runtime.updated", "local");
        var review = ledger.ReviewRecent();
        Assert.True(review.Verification.Intact);
        Assert.True(ActivityLogReviewWindow.MatchesRecentSnapshot(review));
        Assert.DoesNotContain("failureKind", JsonSerializer.Serialize(review, Wire));

        var legacy = new AuditVerification { Intact = false, Message = "unreviewed free text" };
        Assert.True(ActivityLogReviewWindow.MatchesRecentSnapshot(new(legacy, [])));
        Assert.Equal("Integrity check failed. Preserve the log for review.",
            ActivityLogReviewWindow.FailureStatus(legacy, italian: false));
    }

    [Theory]
    [InlineData(AuditVerificationFailureKind.BrokenChain, null)]
    [InlineData(AuditVerificationFailureKind.BrokenChain, 3)]
    [InlineData(AuditVerificationFailureKind.CheckpointMismatch, null)]
    [InlineData(AuditVerificationFailureKind.UnreadableRecords, 2)]
    [InlineData(AuditVerificationFailureKind.CheckpointChangedDuringRead, 2)]
    [InlineData(AuditVerificationFailureKind.StorageUnavailable, 1)]
    [InlineData((AuditVerificationFailureKind)99, null)]
    public void Refuses_inconsistent_or_unknown_typed_failure_receipts(AuditVerificationFailureKind kind, int? position)
    {
        var receipt = new AuditVerification { Entries = 2, Intact = false, FailureKind = kind, FirstBrokenSequence = position };
        Assert.False(ActivityLogReviewWindow.MatchesRecentSnapshot(new(receipt, [])));
        Assert.False(ActivityLogReviewWindow.MatchesRecentSnapshot(
            new(new AuditVerification { Intact = true, FailureKind = kind }, [])));
    }

    [Fact]
    public void A_changed_checkpoint_is_transient_and_uses_only_fixed_bilingual_guidance()
    {
        var verification = new AuditVerification
        {
            Intact = false, FailureKind = AuditVerificationFailureKind.CheckpointChangedDuringRead,
            Message = "synthetic untrusted message"
        };
        Assert.True(ActivityLogReviewWindow.MatchesRecentSnapshot(new(verification, [])));
        Assert.Equal("The checkpoint changed during the read. Check again.",
            ActivityLogReviewWindow.FailureStatus(verification, italian: false));
        Assert.Equal("Il checkpoint è cambiato durante la lettura. Ripeti la verifica.",
            ActivityLogReviewWindow.FailureStatus(verification, italian: true));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
