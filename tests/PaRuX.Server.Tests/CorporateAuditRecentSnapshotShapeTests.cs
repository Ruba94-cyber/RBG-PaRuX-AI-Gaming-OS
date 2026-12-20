using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditRecentSnapshotShapeTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(100, true)]
    [InlineData(105, true)]
    public void Complete_contiguous_existing_review_windows_remain_admitted(int count, bool checkpointed)
    {
        var snapshot = Snapshot(count, checkpointed);
        Assert.True(ActivityLogReviewWindow.MatchesRecentSnapshot(snapshot));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("too-many")]
    [InlineData("order")]
    [InlineData("duplicated-sequence")]
    [InlineData("hash")]
    [InlineData("internal-link")]
    [InlineData("oldest-link")]
    [InlineData("null-row")]
    [InlineData("null-rows")]
    [InlineData("null-verification")]
    [InlineData("conflicting-break")]
    [InlineData("failed-checkpoint")]
    [InlineData("fake-empty")]
    [InlineData("negative-failures")]
    public void Inconsistent_recent_reviews_cannot_be_credited(string fault)
    {
        var snapshot = Snapshot(104);
        AuditEntry[] rows = snapshot.Recent.ToArray();
        switch (fault)
        {
            case "short": snapshot = snapshot with { Recent = rows[..^1] }; break;
            case "too-many": snapshot = snapshot with { Recent = [..rows, new AuditEntry()] }; break;
            case "order": (rows[0], rows[1]) = (rows[1], rows[0]); snapshot = snapshot with { Recent = rows }; break;
            case "duplicated-sequence": rows[1].Sequence = rows[0].Sequence; break;
            case "hash": rows[0].Hash = "not-a-hash"; break;
            case "internal-link": rows[0].PreviousHash = new string('f', 64); break;
            case "oldest-link": rows[^1].PreviousHash = ""; break;
            case "null-row": rows[^1] = null!; snapshot = snapshot with { Recent = rows }; break;
            case "null-rows": snapshot = snapshot with { Recent = null! }; break;
            case "null-verification": snapshot = snapshot with { Verification = null! }; break;
            case "conflicting-break": snapshot.Verification.FirstBrokenSequence = 2; break;
            case "failed-checkpoint": snapshot = new(new AuditVerification { Checkpointed = true }, []); break;
            case "fake-empty": snapshot = Snapshot(0, true); break;
            case "negative-failures": snapshot.Verification.ObservedWriteFailures = -1; break;
        }
        Assert.False(ActivityLogReviewWindow.MatchesRecentSnapshot(snapshot));
    }

    [Fact]
    public void Honest_core_failure_still_allows_the_bounded_mismatch_diagnostic_without_rows()
    {
        var snapshot = new AuditReviewedSnapshot(new AuditVerification
            { Entries = 25, FirstBrokenSequence = 26, ObservedWriteFailures = 2 }, []);
        Assert.True(ActivityLogReviewWindow.MatchesRecentSnapshot(snapshot));
        Assert.Equal("First mismatch at entry 26.", ActivityLogReviewWindow.FailurePositionNotice(snapshot.Verification, false));
        Assert.False(ActivityLogReviewWindow.MatchesRecentSnapshot(snapshot with { Recent = Snapshot(1).Recent }));
    }

    [Fact]
    public void The_existing_verified_view_checks_one_reply_before_rows_status_totals_or_cursor()
    {
        const string relative = "src/PaRuX.App/Views/SettingsView.OwnerRecords.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int from = view.IndexOf("private async Task VerifyAuditAsync()", StringComparison.Ordinal);
        Assert.True(from >= 0);
        string verify = view[from..];
        int pinnedRead = verify.IndexOf("ReviewRecentAuditAtPeerAsync(peer, ActivityLogReviewWindow.Limit, ct)", StringComparison.Ordinal);
        int own = verify.IndexOf("if (!OwnsAuditVisit(visit) || snapshot is null) return;", StringComparison.Ordinal);
        int guard = verify.IndexOf("if (!ActivityLogReviewWindow.MatchesRecentSnapshot(snapshot))", StringComparison.Ordinal);
        int rows = verify.IndexOf("if (v.Intact) ShowAuditRows(snapshot.Recent", StringComparison.Ordinal);
        int generation = verify.IndexOf("if (earlierGeneration == _auditEarlierGeneration", StringComparison.Ordinal);
        int cursorBasis = verify.IndexOf("AuditHistoryCursor? earlier = AuditHistoryCursor.FromLatest(snapshot);", StringComparison.Ordinal);
        int cursor = verify.IndexOf("ShowEarlierAuditCursor(corporate && peer is null ? null : earlier);", StringComparison.Ordinal);
        int totals = verify.IndexOf("SetAuditCategorySummary(AuditVerifiedCategorySummary.FromLatest(snapshot));", StringComparison.Ordinal);
        int verdict = verify.IndexOf("_auditStatus.Text = !v.Intact", StringComparison.Ordinal);
        Assert.True(pinnedRead >= 0 && own > pinnedRead && guard > own && rows > guard
            && generation > rows && cursorBasis > generation && cursor > cursorBasis && totals > cursor && verdict > totals);
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() != peer", verify[own..guard], StringComparison.Ordinal);
        Assert.Contains("ClearAuditRows();", verify[guard..rows], StringComparison.Ordinal);
        Assert.Contains("return;", verify[guard..rows], StringComparison.Ordinal);
    }

    internal static AuditReviewedSnapshot Snapshot(int count, bool checkpointed = true)
    {
        static string Hash(int sequence) => sequence.ToString("x64", System.Globalization.CultureInfo.InvariantCulture);
        var rows = Enumerable.Range(1, count).Reverse().Take(ActivityLogReviewWindow.Limit).Select(sequence => new AuditEntry
        {
            Sequence = sequence,
            TimestampUtc = new DateTime(2026,1,1,0,0,0,DateTimeKind.Utc),
            Action = "role.set", Subject = "desktop",
            Detail = "target=device:abcdef012345abcdef012345 from=operator to=viewer",
            Hash = Hash(sequence), PreviousHash = sequence > 1 ? Hash(sequence - 1) : "",
        }).ToArray();
        return new(new AuditVerification { Intact = true, Checkpointed = checkpointed, Entries = count }, rows);
    }
}
