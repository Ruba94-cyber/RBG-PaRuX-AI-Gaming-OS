using System.Globalization;
using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateRecentAuditTimestampTests
{
    [Theory]
    [InlineData("missing", false, "Time unavailable")]
    [InlineData("unspecified", false, "Time unavailable")]
    [InlineData("local", true, "Ora non disponibile")]
    [InlineData("utc-sentinel", true, "Ora non disponibile")]
    public void Recent_audit_does_not_invent_a_local_time_from_unobserved_utc(
        string scenario, bool italian, string expected)
    {
        DateTime timestamp = scenario switch
        {
            "missing" => default,
            "local" => new DateTime(2026, 12, 1, 11, 42, 0, DateTimeKind.Local),
            "unspecified" => new DateTime(2026, 12, 1, 11, 42, 0, DateTimeKind.Unspecified),
            _ => DateTime.SpecifyKind(default, DateTimeKind.Utc)
        };
        Assert.Equal(expected, ActivityLogReviewWindow.FormatRecentTimestamp(
            timestamp, CultureInfo.InvariantCulture, italian));
    }

    [Theory]
    [InlineData("en-US", false)]
    [InlineData("it-IT", true)]
    public void An_observed_utc_timestamp_is_still_shown_in_local_time(string culture, bool italian)
    {
        var observed = new DateTime(2026, 12, 1, 11, 42, 0, DateTimeKind.Utc);
        CultureInfo format = CultureInfo.GetCultureInfo(culture);
        Assert.Equal(observed.ToLocalTime().ToString("g", format),
            ActivityLogReviewWindow.FormatRecentTimestamp(observed, format, italian));
    }

    [Fact]
    public void The_recent_filter_keeps_the_reviewed_order_and_distinguishes_role_change_from_its_request()
    {
        AuditEntry[] entries =
        [
            new() { Sequence = 4, Action = "http.role.set", Hash = new('a', 64) },
            new() { Sequence = 3, Action = "role.set", Subject = "desktop" },
            new() { Sequence = 2, Action = "http.model.candidate_promote" },
            new() { Sequence = 1, Action = "http.role.set" }
        ];
        var window = Assert.IsType<AuditVerifiedRecentFilter>(AuditVerifiedRecentFilter.Capture(entries));
        entries[0].Action = "role.set";
        entries[1] = new AuditEntry { Sequence = 999, Action = "unrecognized" };
        Assert.Equal(new[] { AuditHistoryCategory.Access, AuditHistoryCategory.RoleChanged, AuditHistoryCategory.Models }, window.Categories);
        Assert.Equal(new long[] { 4, 3, 2, 1 }, window.RowsFor(null).Select(row => row.Sequence));
        Assert.Equal(new long[] { 4, 1 }, window.RowsFor(AuditHistoryCategory.Access).Select(row => row.Sequence));
        Assert.Equal(3, Assert.Single(window.RowsFor(AuditHistoryCategory.RoleChanged)).Sequence);
        Assert.Empty(window.RowsFor(AuditHistoryCategory.Backup));
        Assert.All(window.RowsFor(null), row => Assert.Empty(row.Hash));
        Assert.Equal(4, window.Count);
    }

    [Fact]
    public void Recent_entry_filter_accepts_the_full_displayed_sequence_range()
    {
        AuditEntry[] entries = [new() { Sequence = long.MaxValue, Action = "http.role.set" }];
        var window = Assert.IsType<AuditVerifiedRecentFilter>(AuditVerifiedRecentFilter.Capture(entries));
        Assert.Equal(long.MaxValue, Assert.Single(window.RowsFor(null, "#9223372036854775807")).Sequence);
        Assert.Empty(window.RowsFor(null, "#9223372036854775808"));
    }

    [Fact]
    public void Recent_exact_entry_and_observed_utc_day_filters_compose_without_using_local_or_missing_time()
    {
        AuditEntry[] entries =
        [
            new() { Sequence = 6, TimestampUtc = new DateTime(2026, 12, 16, 0, 0, 0, DateTimeKind.Utc), Action = "http.role.set" },
            new() { Sequence = 5, TimestampUtc = new DateTime(2026, 12, 15, 23, 59, 59, DateTimeKind.Utc), Action = "http.role.set" },
            new() { Sequence = 4, TimestampUtc = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc), Action = "http.model.candidate_promote" },
            new() { Sequence = 3, TimestampUtc = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Local), Action = "http.role.set" },
            new() { Sequence = 2, TimestampUtc = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Unspecified), Action = "http.role.set" },
            new() { Sequence = 1, Action = "http.role.set" }
        ];
        var window = Assert.IsType<AuditVerifiedRecentFilter>(AuditVerifiedRecentFilter.Capture(entries));
        Assert.Equal(new long[] { 5, 4 }, window.RowsFor(null, "", "2026-12-15").Select(row => row.Sequence));
        Assert.Equal(5, Assert.Single(window.RowsFor(AuditHistoryCategory.Access, "#5", "2026-12-15")).Sequence);
        Assert.Empty(window.RowsFor(AuditHistoryCategory.Models, "#5", "2026-12-15"));
        Assert.Empty(window.RowsFor(null, "#4", "2026-12-16"));
        Assert.Empty(window.RowsFor(null, "#300", ""));
        Assert.Equal(1, Assert.Single(window.RowsFor(null, "1")).Sequence);
        Assert.Equal(6, window.RowsFor(null).Count);
    }

    [Theory]
    [InlineData("#", null)]
    [InlineData("#06", null)]
    [InlineData(" 6", null)]
    [InlineData("６", null)]
    [InlineData("9223372036854775808", null)]
    [InlineData(null, "2026-02-29")]
    [InlineData(null, "2026-12-15 ")]
    [InlineData(null, "2026-2-03")]
    public void Malformed_recent_entry_or_day_never_broadens_the_results_in_a_single_category_window(
        string? number, string? day)
    {
        var window = Assert.IsType<AuditVerifiedRecentFilter>(AuditVerifiedRecentFilter.Capture(
            [new AuditEntry { Sequence = 6, TimestampUtc = new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc),
                Action = "http.role.set" }]));
        Assert.Single(window.Categories);
        Assert.Empty(window.RowsFor(null, number, day));
        Assert.Single(window.RowsFor(null, "#6", "2026-12-15"));
    }

    [Fact]
    public void Recent_copy_contains_only_the_exact_visible_sequences_utc_and_fixed_categories()
    {
        var utc = new DateTime(2026, 12, 15, 23, 59, 59, DateTimeKind.Utc);
        AuditEntry[] entries =
        [
            new() { Sequence = 4, TimestampUtc = utc.AddDays(1), Action = "http.role.set", Subject = "private-subject" },
            new() { Sequence = 3, TimestampUtc = utc, Action = "http.role.set",
                Subject = "private-subject", Detail = "private-detail", Hash = new('a', 64) },
            new() { Sequence = 2, TimestampUtc = utc, Action = "http.model.candidate_promote" },
            new() { Sequence = 1, TimestampUtc = utc, Action = "http.role.set" }
        ];
        var window = Assert.IsType<AuditVerifiedRecentFilter>(AuditVerifiedRecentFilter.Capture(entries));
        entries[1].Sequence = 999;
        entries[1].Action = "role.set";
        const string expected = "#3 · 2026-12-15T23:59:59.0000000Z · Access";
        Assert.Equal(expected, Copy(window, AuditHistoryCategory.Access, "#3", "2026-12-15"));
        Assert.Equal(expected + "\n#1 · 2026-12-15T23:59:59.0000000Z · Access",
            Copy(window, AuditHistoryCategory.Access, null, "2026-12-15"));
        Assert.Null(Copy(window, AuditHistoryCategory.Models, "#3", "2026-12-15"));
        Assert.Null(Copy(window, null, "#03", null));
        Assert.Null(Copy(window, null, null, "2026-12-16..2026-12-15"));
    }

    [Fact]
    public void Recent_copy_refuses_unknown_time_or_invalid_sequence_in_its_visible_selection()
    {
        AuditEntry[] entries =
        [
            new() { Sequence = 3, TimestampUtc = DateTime.UnixEpoch, Action = "http.role.set" },
            new() { Sequence = 2, TimestampUtc = new DateTime(2026, 12, 15), Action = "http.role.set" },
            new() { Sequence = 0, TimestampUtc = DateTime.UnixEpoch, Action = "http.backup.restore" }
        ];
        var window = Assert.IsType<AuditVerifiedRecentFilter>(AuditVerifiedRecentFilter.Capture(entries));
        Assert.Null(Copy(window, null, null, null));
        Assert.Null(Copy(window, AuditHistoryCategory.Access, "#2", null));
        Assert.Null(Copy(window, AuditHistoryCategory.Backup, null, null));
        Assert.Equal("#3 · 1970-01-01T00:00:00.0000000Z · Access",
            Copy(window, AuditHistoryCategory.Access, "#3", null));
    }

    private static string? Copy(AuditVerifiedRecentFilter filter, AuditHistoryCategory? category, string? number, string? day) =>
        filter.BuildRedactedCopy(category, number, day);

    [Fact]
    public void The_recent_filter_does_not_open_an_empty_or_out_of_contract_window()
    {
        Assert.Null(AuditVerifiedRecentFilter.Capture([]));
        Assert.Null(AuditVerifiedRecentFilter.Capture([null!]));
        Assert.Null(AuditVerifiedRecentFilter.Capture(Enumerable.Repeat(new AuditEntry(), 101).ToArray()));
        Assert.Single(Assert.IsType<AuditVerifiedRecentFilter>(AuditVerifiedRecentFilter.Capture(
            [new AuditEntry { Action = "http.workflow.run" }])).Categories);
    }

    [Fact]
    public void Recent_category_selection_requires_the_same_verified_display_visit()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "SettingsView.OwnerRecords.cs"));
        int begin = view.IndexOf("private void ShowAuditRows(", StringComparison.Ordinal);
        int end = view.IndexOf("private void AddEarlierAuditControls(", begin, StringComparison.Ordinal);
        string section = view[begin..end];
        Assert.Contains("!checkpointMatched || AuditVerifiedRecentFilter.Capture(entries)", section);
        Assert.Contains("!OwnsAuditVisit(visit) || !ReferenceEquals(_auditList, host) || !host.Children.Contains(filter)", section);
        Assert.Contains("of {projection.Count} recent verified entries", section);
        Assert.Contains("projection.RowsFor(selected, entryNumber.Text, utcDay.Text)", section);
        Assert.Contains("entryNumber.TextChanged += (_, _) => ShowSelection()", section);
        Assert.Contains("utcDay.TextChanged += (_, _) => ShowSelection()", section);
        Assert.Contains("Settings_AuditLog_Recent_EntryNumber", section);
        Assert.Contains("Settings_AuditLog_Recent_UtcDay", section);
        Assert.Contains("!host.Children.Contains(entryNumber) || !host.Children.Contains(utcDay)", section);
        Assert.Contains("showUtc: utcDay.Text.Length > 0", section);
        Assert.Contains("AuditVerifiedPageFilter.FormatObservedUtc(entry.TimestampUtc)", section);
        Assert.DoesNotContain("projection.Categories.Count < 2", section);
        Assert.DoesNotContain("OwnerRecordsClient", section);
        Assert.Contains("Settings_AuditLog_Recent_CopyVisible", section);
        Assert.Contains("if (!OwnsAuditVisit(visit) || !host.IsLoaded || !ReferenceEquals(_auditList, host)", section);
        Assert.Contains("projection.BuildRedactedCopy(selected, entryNumber.Text, utcDay.Text)", section);
        Assert.Contains("Clipboard.SetContentWithOptions", section);
        Assert.Contains("IsAllowedInHistory = false", section);
        Assert.Contains("IsRoamable = false", section);
        Assert.DoesNotContain("Clipboard.SetContent(", section);
        Assert.DoesNotContain("_auditCategorySummary", section);
    }

    [Fact]
    public void The_recent_row_uses_the_same_timestamp_rule_for_preview_and_checkpoint_review()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "SettingsView.OwnerRecords.cs"));
        Assert.Contains("ActivityLogReviewWindow.FormatRecentTimestamp(entry.TimestampUtc, CultureInfo.CurrentCulture, UiText.IsItalian)", source);
        Assert.DoesNotContain("entry.TimestampUtc.ToLocalTime()", source);
        Assert.Contains("ShowAuditRows(entries);", source);
        Assert.Contains("ShowAuditRows(snapshot.Recent, checkpointMatched: v.Checkpointed);", source);
    }
}
