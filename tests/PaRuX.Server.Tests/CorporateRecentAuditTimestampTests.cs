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
        Assert.DoesNotContain("OwnerRecordsClient", section);
        Assert.DoesNotContain("Clipboard", section);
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
