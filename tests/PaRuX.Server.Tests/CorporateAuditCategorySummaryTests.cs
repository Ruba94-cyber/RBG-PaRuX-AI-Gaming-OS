using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditCategorySummaryTests
{
    private static readonly string HeadHash = new('a', 64);

    [Fact]
    public void Summary_combines_only_contiguous_verified_pages_and_retains_only_coverage_and_counts()
    {
        var latest = Snapshot(205);
        var first = Assert.IsType<AuditVerifiedCategorySummary>(AuditVerifiedCategorySummary.FromLatest(latest));
        Assert.Equal((106, 205, 100), (first.FirstSequence, first.HeadSequence, first.ReviewedCount));
        Assert.Equal(50, first.CategoryTotals().Single(item => item.Category == AuditHistoryCategory.RoleChanged).Count);
        Assert.Equal(50, first.CategoryTotals().Single(item => item.Category == AuditHistoryCategory.Runtime).Count);

        var cursor = AuditHistoryCursor.FromLatest(latest)!;
        var earlier = Page(cursor, AuditHistoryCategory.Backup);
        var next = Assert.IsType<AuditVerifiedCategorySummary>(first.Append(cursor, earlier));
        Assert.Equal((6, 205, 200), (next.FirstSequence, next.HeadSequence, next.ReviewedCount));
        Assert.Equal(100, next.CategoryTotals().Single(item => item.Category == AuditHistoryCategory.Backup).Count);
        Assert.Null(next.Append(cursor, earlier)); // Replayed page cannot increase the total.
        Assert.Equal(100, first.ReviewedCount);

        var lastCursor = earlier.Next!;
        var last = Page(lastCursor, AuditHistoryCategory.Access);
        var full = Assert.IsType<AuditVerifiedCategorySummary>(next.Append(lastCursor, last));
        Assert.Equal((1, 205, 205), (full.FirstSequence, full.HeadSequence, full.ReviewedCount));
        Assert.Equal(205, full.CategoryTotals().Sum(item => item.Count));
        Assert.Equal(5, full.CategoryTotals().Single(item => item.Category == AuditHistoryCategory.Access).Count);
        Assert.Null(full.Append(lastCursor, last));
        string redacted = System.Text.Json.JsonSerializer.Serialize(full.CategoryTotals()
            .Select(item => new { item.Category, item.Count }));
        Assert.DoesNotContain("private-data-canary", redacted);
        Assert.DoesNotContain(HeadHash, redacted);
        Assert.DoesNotContain("role.set", redacted);
    }

    [Theory]
    [InlineData("bad-chain")]
    [InlineData("not-checkpointed")]
    [InlineData("broken-sequence")]
    [InlineData("hash-invalid")]
    [InlineData("reordered")]
    [InlineData("partial")]
    [InlineData("empty")]
    public void Unverified_or_incomplete_latest_window_never_enables_totals(string mutation)
    {
        var snapshot = Snapshot(mutation == "empty" ? 0 : 120);
        switch (mutation)
        {
            case "bad-chain": snapshot.Verification.Intact = false; break;
            case "not-checkpointed": snapshot.Verification.Checkpointed = false; break;
            case "broken-sequence": snapshot.Verification.FirstBrokenSequence = 32; break;
            case "hash-invalid": snapshot.Recent[0].Hash = "malformed"; break;
            case "reordered": snapshot = snapshot with { Recent = snapshot.Recent.Reverse().ToArray() }; break;
            case "partial": snapshot = snapshot with { Recent = snapshot.Recent.Take(99).ToArray() }; break;
        }
        Assert.Null(AuditVerifiedCategorySummary.FromLatest(snapshot));
    }

    [Theory]
    [InlineData("different-head")]
    [InlineData("noncontiguous")]
    [InlineData("unknown-category")]
    [InlineData("invented-next")]
    public void Invalid_earlier_response_never_retires_or_expands_a_valid_summary(string mutation)
    {
        var snapshot = Snapshot(205);
        var summary = AuditVerifiedCategorySummary.FromLatest(snapshot)!;
        var cursor = AuditHistoryCursor.FromLatest(snapshot)!;
        var earlier = Page(cursor, AuditHistoryCategory.Backup);
        switch (mutation)
        {
            case "different-head": cursor = cursor with { HeadHash = new string('b', 64) }; break;
            case "noncontiguous": earlier = earlier with { Rows = earlier.Rows.Reverse().ToArray() }; break;
            case "unknown-category": earlier = Page(cursor, (AuditHistoryCategory)42); break;
            case "invented-next": earlier = earlier with { Next = earlier.Next! with { BeforeSequence = 2 } }; break;
        }
        Assert.Null(summary.Append(cursor, earlier));
        Assert.Equal(100, summary.ReviewedCount);
        Assert.Equal(100, summary.CategoryTotals().Sum(item => item.Count));
    }

    [Fact]
    public void A_short_complete_verified_log_needs_no_earlier_page()
    {
        var snapshot = Snapshot(3);
        var summary = Assert.IsType<AuditVerifiedCategorySummary>(AuditVerifiedCategorySummary.FromLatest(snapshot));
        Assert.Equal((1, 3, 3), (summary.FirstSequence, summary.HeadSequence, summary.ReviewedCount));
        Assert.Null(AuditHistoryCursor.FromLatest(snapshot));
        Assert.Equal(3, summary.CategoryTotals().Sum(item => item.Count));
    }

    [Fact]
    public void Corporate_owner_view_updates_totals_only_from_exact_verified_snapshot_and_cursor()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "SettingsView.OwnerRecords.cs"));
        Assert.Contains("if (CorporateMode.IsActive) AddEarlierAuditControls(audit);", view);
        Assert.Contains("SetAuditCategorySummary(AuditVerifiedCategorySummary.FromLatest(snapshot));", view);
        Assert.Contains("_auditCategorySummary?.Append(cursor, page)", view);
        Assert.Contains("SetAuditCategorySummary(null);", view);
        string summary = view[view.IndexOf("private void SetAuditCategorySummary(", StringComparison.Ordinal)
            ..view.IndexOf("private void ShowEarlierAuditCursor(", StringComparison.Ordinal)];
        Assert.DoesNotContain("Clipboard", summary);
        Assert.DoesNotContain("Hash", summary);
        Assert.DoesNotContain("Subject", summary);
        Assert.DoesNotContain("Detail", summary);
    }

    private static AuditReviewedSnapshot Snapshot(int head) =>
        new(new AuditVerification { Intact = true, Checkpointed = true, Entries = head },
            Enumerable.Range(0, Math.Min(head, 100)).Select(i => new AuditEntry
            {
                Sequence = head - i, Hash = HeadHash,
                Action = i % 2 == 0 ? "role.set" : "runtime.start",
                Subject = "private-data-canary", Detail = "private-data-canary"
            }).ToArray());

    private static AuditVerifiedHistoryPage Page(AuditHistoryCursor cursor, AuditHistoryCategory category)
    {
        int count = Math.Min(100, cursor.BeforeSequence - 1);
        var rows = Enumerable.Range(1, count).Select(i => new AuditVerifiedHistoryRow(
            cursor.BeforeSequence - i, DateTime.UnixEpoch, category)).ToArray();
        return new(rows, rows[^1].Sequence == 1 ? null : cursor with { BeforeSequence = rows[^1].Sequence });
    }
}
