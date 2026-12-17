using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditExactEarlierEntryWiringTests
{
    [Fact]
    public void Direct_entry_uses_attested_recent_head_and_never_seeks_in_paging_or_exports()
    {
        string view = CorporateAuditReadDenialWiringTests.Source("Views", "SettingsView.OwnerRecords.cs");
        string client = CorporateAuditReadDenialWiringTests.Source("Services", "OwnerRecordsClient.cs");
        int exact = view.IndexOf("private async Task ReviewExactEarlierAuditAsync(", StringComparison.Ordinal);
        Assert.True(exact >= 0);
        string read = view[exact..view.IndexOf("private void ResetEarlierAudit(", exact, StringComparison.Ordinal)];
        Assert.Contains("OwnsAuditVisit(scope.Visit)", read);
        Assert.Contains("edit == _auditExactEarlierEdit", read);
        Assert.Contains("ReviewExactAuditEntryAtPeerAsync(scope.Peer, selection.Cursor", read);
        Assert.Contains("if (!SameCore() || selection.Select(page)", read);
        Assert.Contains("IsLoaded: true, IsExpanded: true", read);
        Assert.Contains("if (OwnsAuditVisit(scope.Visit) && _auditExactEarlierScope == scope) ClearDeniedAuditReview();", read);
        Assert.DoesNotContain("EnsureRunning", read);
        Assert.DoesNotContain("Clipboard", read);
        Assert.DoesNotContain("SetAuditCategorySummary", read);
        Assert.DoesNotContain("ShowEarlierAuditCursor", read);
        Assert.DoesNotContain(".Rows", read);

        string verify = view[view.IndexOf("private async Task VerifyAuditAsync()", StringComparison.Ordinal)..];
        int pinned = verify.IndexOf("ReviewRecentAuditAtPeerAsync(peer", StringComparison.Ordinal);
        int valid = verify.IndexOf("ActivityLogReviewWindow.MatchesRecentSnapshot(snapshot)", StringComparison.Ordinal);
        int scope = verify.IndexOf("SetExactEarlierAuditScope(visit, peer, _auditEarlierCursor)", StringComparison.Ordinal);
        Assert.True(pinned >= 0 && valid > pinned && scope > valid);
        Assert.Contains("allowUnattestedWhenPlatformUnsupported: false", client);
        Assert.Contains("peer is null ? null : CreateAuditPeerClient(peer)", client);
        Assert.Contains("BuildAuditPeerRequest(peer, method, path, body)", client);
        Assert.Contains("ResponseHeadersRead", client);
        Assert.Contains("if (PaRuXServerController.TryReadReviewedCoreIdentity() != peer)", client);
    }
}
