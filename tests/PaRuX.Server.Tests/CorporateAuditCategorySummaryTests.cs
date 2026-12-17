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
            ..view.IndexOf("private void ShowEarlierAuditPage(", StringComparison.Ordinal)];
        Assert.DoesNotContain("Clipboard", summary);
        Assert.DoesNotContain("Hash", summary);
        Assert.DoesNotContain("Subject", summary);
        Assert.DoesNotContain("Detail", summary);
    }

    [Fact]
    public void Earlier_category_filter_reads_only_its_displayed_verified_page()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "SettingsView.OwnerRecords.cs"));
        Assert.Contains("AuditVerifiedPageFilter.Capture(cursor, page)", view);
        string handler = view[view.IndexOf("private void ShowEarlierAuditPage(", StringComparison.Ordinal)
            ..view.IndexOf("private void ShowEarlierAuditCursor(", StringComparison.Ordinal)];
        Assert.Contains("Settings_AuditLog_Earlier_Category", handler);
        Assert.Contains("panel.Children.Contains(filter)", handler);
        Assert.Contains("page.CategoriesIncluding(_auditEarlierCategory)", handler);
        Assert.Contains("filter.SelectedIndex = filter.Items.Count - 1;", handler);
        Assert.Contains("_auditEarlierCategory = index == 0 ? null : categories[index - 1];", handler);
        Assert.Contains("page.RowsFor(_auditEarlierCategory, entryNumber.Text, utcDay.Text)", handler);
        string reset = view[view.IndexOf("private void ResetEarlierAudit(", StringComparison.Ordinal)
            ..view.IndexOf("private string AuditCategoryLabel(", StringComparison.Ordinal)];
        Assert.Contains("_auditEarlierCategory = null;", reset);
        Assert.DoesNotContain("OwnerRecordsClient", handler);
        Assert.DoesNotContain("SetAuditCategorySummary", handler);
    }

    [Fact]
    public void Earlier_page_filter_keeps_sequence_order_totals_and_an_immutable_snapshot()
    {
        var snapshot = Snapshot(104);
        var cursor = AuditHistoryCursor.FromLatest(snapshot)!;
        var category = AuditHistoryCategory.Backup;
        var page = Page(cursor, category);
        var rows = page.Rows.ToArray();
        rows[1] = rows[1] with { Category = AuditHistoryCategory.Access };
        page = page with { Rows = rows };
        var filter = Assert.IsType<AuditVerifiedPageFilter>(AuditVerifiedPageFilter.Capture(cursor, page));
        Assert.Equal(new[] { AuditHistoryCategory.Access, category }, filter.Categories);
        Assert.Equal(new[] { 4, 3, 2, 1 }, filter.RowsFor(null).Select(row => row.Sequence));
        Assert.Equal(new[] { 4, 2, 1 }, filter.RowsFor(category).Select(row => row.Sequence));
        Assert.Equal(3, Assert.Single(filter.RowsFor(AuditHistoryCategory.Access)).Sequence);
        Assert.Empty(filter.RowsFor(AuditHistoryCategory.Documents));

        var summary = AuditVerifiedCategorySummary.FromLatest(snapshot)!.Append(cursor, page)!;
        Assert.Equal(104, summary.ReviewedCount);
        Assert.Contains(summary.CategoryTotals(), item => item.Category == category && item.Count == 3);
        rows[1] = rows[1] with { Category = AuditHistoryCategory.Other };
        Assert.Equal(3, Assert.Single(filter.RowsFor(AuditHistoryCategory.Access)).Sequence);
        Assert.Equal(4, filter.Count);
    }

    [Fact]
    public void Earlier_category_filter_keeps_active_category_even_when_next_page_has_no_matches()
    {
        var cursor = AuditHistoryCursor.FromLatest(Snapshot(205))!;
        var firstPage = Page(cursor, AuditHistoryCategory.Backup);
        var first = AuditVerifiedPageFilter.Capture(cursor, firstPage)!;
        Assert.Same(first.Categories, first.CategoriesIncluding(AuditHistoryCategory.Backup));

        var next = firstPage.Next!;
        var second = AuditVerifiedPageFilter.Capture(next, Page(next, AuditHistoryCategory.Access))!;
        Assert.Equal(new[] { AuditHistoryCategory.Access, AuditHistoryCategory.Backup },
            second.CategoriesIncluding(AuditHistoryCategory.Backup));
        Assert.Empty(second.RowsFor(AuditHistoryCategory.Backup));
        Assert.Equal(new[] { AuditHistoryCategory.Access }, second.Categories);
        Assert.Same(second.Categories, second.CategoriesIncluding(null));
        Assert.Same(second.Categories, second.CategoriesIncluding((AuditHistoryCategory)42));
    }

    [Fact]
    public void Earlier_page_filter_rejects_an_invalid_page()
    {
        var cursor = AuditHistoryCursor.FromLatest(Snapshot(205))!;
        var page = Page(cursor, AuditHistoryCategory.Access);
        Assert.Null(AuditVerifiedPageFilter.Capture(cursor, page with { Rows = page.Rows.Reverse().ToArray() }));
        Assert.Null(AuditVerifiedPageFilter.Capture(cursor, page with { Next = page.Next! with { HeadHash = new string('b', 64) } }));
        Assert.Null(AuditVerifiedPageFilter.Capture(cursor, Page(cursor, (AuditHistoryCategory)42)));
    }

    [Fact]
    public void Earlier_redacted_copy_contains_only_visible_rows_in_stable_utc_order()
    {
        var cursor = AuditHistoryCursor.FromLatest(Snapshot(104))!;
        var page = Page(cursor, AuditHistoryCategory.Access);
        var rows = page.Rows.ToArray();
        rows[1] = rows[1] with { Category = AuditHistoryCategory.Backup };
        var projection = AuditVerifiedPageFilter.Capture(cursor, page with { Rows = rows })!;
        rows[1] = rows[1] with { Category = AuditHistoryCategory.Documents };

        Assert.Equal("#3 · 1970-01-01T00:00:00.0000000Z · Backup",
            projection.BuildRedactedCopy(AuditHistoryCategory.Backup));
        Assert.Equal(new[] { "#4", "#3", "#2", "#1" },
            projection.BuildRedactedCopy(null)!.Split('\n').Select(line => line.Split(' ')[0]));
        Assert.Null(projection.BuildRedactedCopy(AuditHistoryCategory.Documents));
    }

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Utc)]
    public void Earlier_redacted_copy_does_not_label_unknown_clock_as_utc(DateTimeKind kind)
    {
        var cursor = AuditHistoryCursor.FromLatest(Snapshot(104))!;
        var page = Page(cursor, AuditHistoryCategory.Access);
        var rows = page.Rows.ToArray();
        rows[0] = rows[0] with { Category = AuditHistoryCategory.Backup, TimestampUtc = DateTime.SpecifyKind(DateTime.MinValue, kind) };
        var projection = AuditVerifiedPageFilter.Capture(cursor, page with { Rows = rows })!;

        Assert.Null(AuditVerifiedPageFilter.FormatObservedUtc(rows[0].TimestampUtc));
        Assert.Null(projection.BuildRedactedCopy(null));
        Assert.Null(projection.BuildRedactedCopy(AuditHistoryCategory.Backup));
        Assert.NotNull(projection.BuildRedactedCopy(AuditHistoryCategory.Access));
    }

    [Theory]
    [InlineData("3", true)]
    [InlineData("#3", true)]
    [InlineData("#30", false)]
    [InlineData("03", false)]
    [InlineData("3 ", false)]
    [InlineData("+3", false)]
    [InlineData("٣", false)]
    [InlineData("#", false)]
    [InlineData("2147483648", false)]
    public void Earlier_entry_lookup_and_copy_share_the_exact_displayed_page_and_category(string input, bool matched)
    {
        var cursor = AuditHistoryCursor.FromLatest(Snapshot(104))!;
        var page = Page(cursor, AuditHistoryCategory.Access);
        var rows = page.Rows.ToArray();
        rows[1] = rows[1] with { Category = AuditHistoryCategory.Backup };
        var reviewed = AuditVerifiedPageFilter.Capture(cursor, page with { Rows = rows })!;

        Assert.Equal(4, reviewed.RowsFor(null, "").Count);
        Assert.Empty(reviewed.RowsFor(AuditHistoryCategory.Access, input));
        Assert.Null(reviewed.BuildRedactedCopy(AuditHistoryCategory.Access, input));
        Assert.Equal(matched ? new[] { 3 } : Array.Empty<int>(),
            reviewed.RowsFor(AuditHistoryCategory.Backup, input).Select(row => row.Sequence));
        Assert.Equal(matched ? "#3 · 1970-01-01T00:00:00.0000000Z · Backup" : null,
            reviewed.BuildRedactedCopy(AuditHistoryCategory.Backup, input));
    }

    [Theory]
    [InlineData("1970-01-01", true)]
    [InlineData("1970-01-02", false)]
    [InlineData("1970-01-1", false)]
    [InlineData("1970-02-30", false)]
    [InlineData("1970-01-01 ", false)]
    [InlineData("01/01/1970", false)]
    public void Earlier_day_review_intersects_number_and_category_without_guessing_utc(string day, bool matched)
    {
        var cursor = AuditHistoryCursor.FromLatest(Snapshot(104))!;
        var page = Page(cursor, AuditHistoryCategory.Access);
        var rows = page.Rows.ToArray();
        rows[0] = rows[0] with { TimestampUtc = DateTime.SpecifyKind(DateTime.UnixEpoch, DateTimeKind.Unspecified) };
        rows[1] = rows[1] with { Category = AuditHistoryCategory.Backup };
        rows[2] = rows[2] with { TimestampUtc = DateTime.UnixEpoch.AddDays(1) };
        var reviewed = AuditVerifiedPageFilter.Capture(cursor, page with { Rows = rows })!;

        Assert.Equal(matched ? new[] { 3 } : Array.Empty<int>(),
            reviewed.RowsFor(AuditHistoryCategory.Backup, "#3", day).Select(row => row.Sequence));
        Assert.Equal(matched ? "#3 · 1970-01-01T00:00:00.0000000Z · Backup" : null,
            reviewed.BuildRedactedCopy(AuditHistoryCategory.Backup, "#3", day));
        Assert.Empty(reviewed.RowsFor(null, "#4", day));
        Assert.Equal(4, reviewed.RowsFor(null, "", "").Count);
        Assert.Equal(new[] { 2 }, reviewed.RowsFor(null, "", "1970-01-02").Select(row => row.Sequence));
    }

    [Theory]
    [InlineData("1970-01-02..1970-01-03", true)]
    [InlineData("1970-01-03..1970-01-02", false)]
    [InlineData("1970-01-02...1970-01-03", false)]
    [InlineData("1970-01-02 ..1970-01-03", false)]
    [InlineData("1970-01-02..1970-02-30", false)]
    public void Date_range_intersects_both_verified_windows_and_only_observed_utc(string range, bool valid)
    {
        var cursor = AuditHistoryCursor.FromLatest(Snapshot(104))!;
        var page = Page(cursor, AuditHistoryCategory.Backup);
        var rows = new AuditVerifiedHistoryRow[]
        {
            new(4, DateTime.UnixEpoch.AddDays(2).AddHours(23), AuditHistoryCategory.Backup),
            new(3, DateTime.SpecifyKind(DateTime.UnixEpoch.AddDays(1), DateTimeKind.Local), AuditHistoryCategory.Backup),
            new(2, DateTime.UnixEpoch.AddDays(1), AuditHistoryCategory.Access),
            new(1, DateTime.UnixEpoch.AddDays(3), AuditHistoryCategory.Backup)
        };
        var earlier = AuditVerifiedPageFilter.Capture(cursor, page with { Rows = rows })!;
        var recent = AuditVerifiedRecentFilter.Capture(rows.Select(row => new AuditEntry
        {
            Sequence = row.Sequence,
            TimestampUtc = row.TimestampUtc,
            Action = row.Category == AuditHistoryCategory.Backup ? "backup.export" : "access.denied"
        }).ToArray())!;
        Assert.Equal(valid, AuditReviewRowSelection.TryParse(null, range, out _));
        var expected = valid ? new[] { 4, 2 } : Array.Empty<int>();
        Assert.Equal(expected, earlier.RowsFor(null, utcDay: range).Select(row => row.Sequence));
        Assert.Equal(expected.Select(sequence => (long)sequence), recent.RowsFor(null, utcDay: range).Select(row => row.Sequence));
        Assert.Equal(valid ? new[] { 4 } : Array.Empty<int>(),
            earlier.RowsFor(AuditHistoryCategory.Backup, "#4", range).Select(row => row.Sequence));
        Assert.Equal(valid ? "#4 · 1970-01-03T23:00:00.0000000Z · Backup" : null,
            earlier.BuildRedactedCopy(AuditHistoryCategory.Backup, "#4", range));
        Assert.Empty(earlier.RowsFor(null, "#3", range));
        Assert.Empty(recent.RowsFor(null, "#1", range));
    }

    [Fact]
    public void Current_verified_panels_explain_invalid_filters_without_expanding_the_window()
    {
        const string viewPath = "src/PaRuX.App/Views/SettingsView.OwnerRecords.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        string recent = view[view.IndexOf("private void ShowAuditRows(", StringComparison.Ordinal)
            ..view.IndexOf("private void AddEarlierAuditControls(", StringComparison.Ordinal)];
        string earlier = view[view.IndexOf("private void ShowEarlierAuditPage(", StringComparison.Ordinal)
            ..view.IndexOf("private void ShowEarlierAuditCursor(", StringComparison.Ordinal)];
        foreach (string panel in new[] { recent, earlier })
        {
            Assert.Contains("!OwnsAuditVisit(visit)", panel);
            Assert.Contains("YYYY-MM-DD..YYYY-MM-DD (inclusive)", panel);
            Assert.Contains("AuditReviewRowSelection.TryParse(entryNumber.Text, utcDay.Text, out _)", panel);
            Assert.Contains(": InvalidAuditFilters();", panel);
            Assert.DoesNotContain("OwnerRecordsClient", panel);
        }
    }

    [Fact]
    public void Earlier_page_timestamp_matches_the_copy_and_does_not_infer_a_timezone()
    {
        var time = new DateTime(2026, 12, 13, 9, 8, 7, DateTimeKind.Utc).AddTicks(123);
        const string expected = "2026-12-13T09:08:07.0000123Z";
        Assert.Equal(expected, AuditVerifiedPageFilter.FormatObservedUtc(time));
        Assert.Null(AuditVerifiedPageFilter.FormatObservedUtc(DateTime.SpecifyKind(time, DateTimeKind.Local)));
        Assert.Null(AuditVerifiedPageFilter.FormatObservedUtc(DateTime.SpecifyKind(time, DateTimeKind.Unspecified)));

        var cursor = AuditHistoryCursor.FromLatest(Snapshot(101))!;
        var page = new AuditVerifiedHistoryPage([new(1, time, AuditHistoryCategory.Access)], null) { TerminalCursor = cursor };
        var projection = AuditVerifiedPageFilter.Capture(cursor, page)!;
        Assert.Equal($"#1 · {expected} · Access", projection.BuildRedactedCopy(null));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("another-checkpoint")]
    [InlineData("another-head-sequence")]
    [InlineData("another-position")]
    public void Terminal_page_requires_exact_checkpoint_and_position_for_projection_and_totals(string fault)
    {
        var latest = Snapshot(104);
        var cursor = AuditHistoryCursor.FromLatest(latest)!;
        var summary = AuditVerifiedCategorySummary.FromLatest(latest)!;
        var page = Page(cursor, AuditHistoryCategory.Access);
        Assert.NotNull(summary.Append(cursor, page));
        var shown = AuditVerifiedPageFilter.Capture(cursor, page);
        Assert.NotNull(shown);
        Assert.DoesNotContain(cursor.HeadHash, shown.BuildRedactedCopy(null)!);
        var disputed = page with
        {
            TerminalCursor = fault switch
            {
                "missing" => null,
                "another-checkpoint" => cursor with { HeadHash = new string('b', 64) },
                "another-head-sequence" => cursor with { HeadSequence = cursor.HeadSequence + 1 },
                _ => cursor with { BeforeSequence = cursor.BeforeSequence + 1 }
            }
        };
        Assert.Null(summary.Append(cursor, disputed));
        Assert.Null(AuditVerifiedPageFilter.Capture(cursor, disputed));
    }

    [Fact]
    public void Nonterminal_page_does_not_admit_a_second_terminal_binding()
    {
        var latest = Snapshot(205);
        var cursor = AuditHistoryCursor.FromLatest(latest)!;
        var page = Page(cursor, AuditHistoryCategory.Access);
        Assert.True(page.Matches(cursor));
        Assert.False((page with { TerminalCursor = cursor }).Matches(cursor));
    }

    [Fact]
    public void Earlier_page_view_never_guesses_a_timezone_for_a_verified_row()
    {
        const string viewPath = "src/PaRuX.App/Views/SettingsView.OwnerRecords.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        int from = view.IndexOf("private void ShowEarlierAuditPage", StringComparison.Ordinal);
        int to = view.IndexOf("private void ShowEarlierAuditCursor", StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from);
        string earlier = view[from..to];
        Assert.Contains("AuditVerifiedPageFilter.FormatObservedUtc(row.TimestampUtc)", earlier);
        Assert.Contains("UTC time unavailable", earlier);
        Assert.DoesNotContain("ToLocalTime()", earlier);
    }

    [Fact]
    public void Earlier_redacted_copy_is_explicit_local_and_retires_with_the_verified_panel()
    {
        const string viewPath = "src/PaRuX.App/Views/SettingsView.OwnerRecords.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, viewPath))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, viewPath));
        int from = view.IndexOf("Settings_AuditLog_Earlier_CopyVisible", StringComparison.Ordinal);
        int to = view.IndexOf("private void ShowEarlierAuditCursor", StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from);
        string copy = view[from..to];
        Assert.Contains("!panel.Children.Contains(copy)", copy);
        Assert.Contains("!ReferenceEquals(panel, _auditEarlierPanel)", copy);
        Assert.Contains("page.BuildRedactedCopy(_auditEarlierCategory, entryNumber.Text, utcDay.Text)", copy);
        Assert.Contains("copy.Click +=", copy);
        Assert.Contains("IsAllowedInHistory = false", copy);
        Assert.Contains("IsRoamable = false", copy);
        Assert.DoesNotContain("OwnerRecordsClient", copy);
        Assert.DoesNotContain("Clipboard.SetContent(", copy);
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
        bool terminal = rows[^1].Sequence == 1;
        return new(rows, terminal ? null : cursor with { BeforeSequence = rows[^1].Sequence })
        {
            TerminalCursor = terminal ? cursor : null
        };
    }
}
