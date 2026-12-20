using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditReadDenialWiringTests
{
    [Fact]
    public void Audit_denials_clear_only_the_current_review_without_reading_the_denial_body()
    {
        string client = Source("Services", "OwnerRecordsClient.cs");
        string view = Source("Views", "SettingsView.OwnerRecords.cs");
        int begin = client.IndexOf("private static async Task<T> ReadAuditAsync", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string read = client[begin..client.IndexOf("public Task<List<WebhookDto>>", begin, StringComparison.Ordinal)];
        Assert.Contains("HttpCompletionOption.ResponseHeadersRead", read);
        Assert.Contains("HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden", read);
        Assert.Contains("deadline.CancelAfter(Http.Timeout)", read);
        Assert.DoesNotContain("ReadError(", read);
        Assert.True(read.IndexOf("throw new AuditReadDeniedException()", StringComparison.Ordinal) <
            read.IndexOf("ReadFromJsonAsync", StringComparison.Ordinal));
        Assert.Contains("if (CanContinue()) ClearDeniedAuditReview();", view);
        Assert.Equal(2, view.Split("if (OwnsAuditVisit(visit)) ClearDeniedAuditReview();",
            StringSplitOptions.None).Length - 1);
        Assert.Contains("ResetEarlierAudit();\n            _auditList?.Children.Clear();", view.Replace("\r\n", "\n"));
    }

    [Fact]
    public void Only_an_interrupted_earlier_read_can_offer_manual_retry_for_the_same_visible_checkpoint()
    {
        string client = Source("Services", "OwnerRecordsClient.cs");
        string view = Source("Views", "SettingsView.OwnerRecords.cs");
        Assert.Contains("cursor, ct, 64 * 1024,", client);
        Assert.Contains("allowExplicitRetry: true);", client);
        Assert.Contains("allowExplicitRetry: true, peer: peer);", client);
        Assert.Equal(3, client.Split("allowExplicitRetry: true", StringSplitOptions.None).Length);
        Assert.Contains("readToken.IsCancellationRequested", client);
        Assert.Contains("ex.StatusCode is null && ex.HttpRequestError == HttpRequestError.ConnectionError", client);
        Assert.Equal(2, client.Split("when (allowExplicitRetry && !ct.IsCancellationRequested",
            StringSplitOptions.None).Length - 1);
        int handler = view.IndexOf("private async Task ReviewEarlierAuditAsync", StringComparison.Ordinal);
        Assert.True(handler >= 0);
        string earlier = view[handler..view.IndexOf("private async Task RefreshAuditAsync", handler, StringComparison.Ordinal)];
        Assert.Contains("ReferenceEquals(cursor, _auditEarlierCursor)", earlier);
        int interrupted = earlier.IndexOf("catch (AuditReadInterruptedException)", StringComparison.Ordinal);
        Assert.True(interrupted >= 0);
        string retry = earlier[interrupted..earlier.IndexOf("catch (Exception)", interrupted, StringComparison.Ordinal)];
        Assert.Contains("if (!CanContinue()) return;", retry);
        Assert.Contains("button.IsEnabled = true;", retry);
        Assert.DoesNotContain("ShowEarlierAuditCursor(", retry);
        Assert.DoesNotContain("SetAuditCategorySummary(", retry);
        Assert.DoesNotContain("ReviewEarlierAuditAsync(", retry);
        Assert.Contains("AuditVerifiedPageFilter.Capture(cursor, page)", earlier);
        Assert.Contains("ShowEarlierAuditCursor(null);", earlier);
    }

    [Fact]
    public void Corporate_paging_uses_only_the_peer_that_verified_the_current_checkpoint()
    {
        string client = Source("Services", "OwnerRecordsClient.cs");
        string view = Source("Views", "SettingsView.OwnerRecords.cs");
        int start = view.IndexOf("private async Task ReviewEarlierAuditAsync", StringComparison.Ordinal);
        string page = view[start..view.IndexOf("private async Task RefreshAuditAsync", start, StringComparison.Ordinal)];
        int settle = page.IndexOf("if (!CanContinue() || page is null) return;", StringComparison.Ordinal);
        Assert.True(settle > page.IndexOf("ReviewEarlierAuditAtPeerAsync(peer, cursor, ct)", StringComparison.Ordinal));
        Assert.True(page.IndexOf("ShowEarlierAuditPage(panel, reviewed, visit);", StringComparison.Ordinal) > settle);
        Assert.Contains("WorkflowQueueIdentity? peer = _auditEarlierPeer;", page);
        Assert.Contains("peer is null ? !CorporateMode.IsActive", page);
        Assert.Contains("TryReadReviewedCoreIdentity() == peer", page);
        Assert.Contains("if (!CanContinue()) return;", page[..page.IndexOf("ReadIfCurrentAsync(", StringComparison.Ordinal)]);
        Assert.Contains("ShowEarlierAuditCursor(null);", page);
        Assert.Contains("peer is null ? OwnerRecordsClient.Current.ReviewEarlierAuditAsync(cursor, ct)", page);
        Assert.Contains("_auditEarlierPeer = null;", view);
        Assert.Contains("_auditEarlierPeer = peer;", view);
        Assert.Contains("ShowEarlierAuditCursor(corporate && peer is null ? null : earlier);", view);
        Assert.Contains("ReviewEarlierAuditAtPeerAsync(peer, cursor, ct)", client);
        Assert.Contains("allowExplicitRetry: true, peer: peer);", client);
    }

    [Fact]
    public void Earlier_audit_keeps_the_utc_filter_only_within_the_same_review_visit()
    {
        string view = Source("Views", "SettingsView.OwnerRecords.cs");
        int reset = view.IndexOf("private void ResetEarlierAudit()", StringComparison.Ordinal);
        int start = view.IndexOf("private void ShowEarlierAuditPage(", StringComparison.Ordinal);
        Assert.True(reset >= 0 && start > reset);
        Assert.Contains("_auditEarlierUtcFilter = string.Empty;", view[reset..start]);
        string page = view[start..view.IndexOf("private string InvalidAuditFilters()", start, StringComparison.Ordinal)];
        Assert.Contains("new TextBox { Header = utcDayLabel, MaxLength = 32, Text = _auditEarlierUtcFilter }", page);
        Assert.Contains("new TextBox { Header = entryLabel, MaxLength = 64 };", page);
        int refresh = page.IndexOf("void RefreshRowsAndCopy()", StringComparison.Ordinal);
        Assert.True(refresh >= 0);
        string update = page[refresh..];
        int ownership = update.IndexOf("!OwnsAuditVisit(visit) || !ReferenceEquals(panel, _auditEarlierPanel)", StringComparison.Ordinal);
        int membership = update.IndexOf("!panel.Children.Contains(utcDay)) return;", StringComparison.Ordinal);
        int remember = update.IndexOf("_auditEarlierUtcFilter = utcDay.Text;", StringComparison.Ordinal);
        Assert.True(ownership >= 0 && membership > ownership && remember > membership);
        Assert.Contains("ShowRows();", update[remember..]);
    }

    [Fact]
    public void Attested_latest_older_and_exact_reads_check_one_bounded_body_before_publishing()
    {
        string client = Source("Services", "OwnerRecordsClient.cs");
        int begin = client.IndexOf("private static async Task<T> ReadAuditAsync", StringComparison.Ordinal);
        string read = client[begin..client.IndexOf("public Task<List<WebhookDto>>", begin, StringComparison.Ordinal)];
        int denial = read.IndexOf("throw new AuditReadDeniedException()", StringComparison.Ordinal);
        int parser = read.IndexOf("ReviewedAuditHttpBody.ReadAsync<T>(response", StringComparison.Ordinal);
        int recheck = read.LastIndexOf("RequireAuditPeer(peer, readToken);", StringComparison.Ordinal);
        Assert.True(denial >= 0 && parser > denial && recheck > parser);
        Assert.Contains("512 * 1024, peer: peer", client);
        Assert.Contains("64 * 1024, allowExplicitRetry: true, peer: peer", client);
        Assert.Contains("=> ReviewEarlierAuditAtPeerAsync(peer, cursor, ct)", client);
    }

    internal static string Source(string folder, string file)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PaRuX.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir, "src", "PaRuX.App", folder, file));
    }
}
