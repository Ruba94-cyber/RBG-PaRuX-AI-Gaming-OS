using System.Globalization;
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
