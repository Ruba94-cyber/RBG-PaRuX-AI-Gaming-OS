using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditVisitTests
{
    [Fact]
    public async Task Hidden_or_rehosted_view_never_starts_an_audit_read()
    {
        var scope = new AuditReviewVisit();
        Assert.Null(scope.Begin(null));
        object original = new(), different = new();
        var visit = scope.Begin(original)!;
        Assert.Null(await scope.ReadIfCurrentAsync<string>(visit, () => null,
            _ => throw new InvalidOperationException("Hidden request.")));
        Assert.Null(await scope.ReadIfCurrentAsync<string>(visit, () => different,
            _ => throw new InvalidOperationException("Retired root.")));
        Assert.False(scope.Owns(visit, different));
        Assert.Equal("visible result", await scope.ReadIfCurrentAsync(visit, () => original,
            _ => Task.FromResult("visible result")));
        scope.Retire();
    }

    [Theory]
    [InlineData("recent")]
    [InlineData("integrity")]
    [InlineData("earlier")]
    public async Task Cancelled_visit_cannot_publish_after_same_root_is_visible_again(string lane)
    {
        var scope = new AuditReviewVisit();
        object root = new();
        var old = scope.Begin(root)!;
        var response = new TaskCompletionSource<string>();
        CancellationToken observed = default;
        var late = scope.ReadIfCurrentAsync(old, () => root, token => { observed = token; return response.Task; });
        scope.Retire();
        var fresh = scope.Begin(root)!;
        Assert.True(observed.IsCancellationRequested);
        Assert.True(scope.Owns(fresh, root));
        Assert.False(scope.Owns(old, root));
        response.SetResult(lane);
        Assert.Null(await late); // Fake transport ignored cancel.
        Assert.Equal(lane, await scope.ReadIfCurrentAsync(fresh, () => root, _ => Task.FromResult(lane)));
        scope.Retire();
    }

    [Fact]
    public async Task Delayed_denial_can_neither_retire_newer_visit_nor_reenable_copy()
    {
        var scope = new AuditReviewVisit();
        object root = new();
        var old = scope.Begin(root)!;
        var response = new TaskCompletionSource<string>();
        var checking = scope.ReadIfCurrentAsync(old, () => root, _ => response.Task);
        var fresh = scope.Begin(root)!; // Another explicit read, without leaving the section.
        Assert.True(old.Token.IsCancellationRequested);
        response.SetException(new AuditReadDeniedException());
        await Assert.ThrowsAsync<AuditReadDeniedException>(() => checking);
        if (scope.Owns(old, root)) scope.Retire(); // Same production denial fence.
        Assert.True(scope.Owns(fresh, root));
        scope.Retire();
        Assert.False(scope.Owns(fresh, root));
    }

    [Fact]
    public void Owner_audit_wiring_retires_parent_page_and_controls_and_does_not_read_on_initialization()
    {
        string view = CorporateAuditReadDenialWiringTests.Source("Views", "SettingsView.OwnerRecords.cs");
        int begin = view.IndexOf("private void AddOwnerRecordsSections()", StringComparison.Ordinal);
        int end = view.IndexOf("private StackPanel? _rolesList", begin, StringComparison.Ordinal);
        string setup = view[begin..end];
        Assert.Contains("audit.Unloaded += (_, _) => RetireAuditVisit();", setup);
        Assert.Contains("if (audit.Visibility != Visibility.Visible) RetireAuditVisit();", setup);
        Assert.Contains("Unloaded += (_, _) => RetireAuditVisit();", setup);
        Assert.Contains("if (Visibility != Visibility.Visible) RetireAuditVisit();", setup);
        Assert.Equal(1, setup.Split("_ = RefreshAuditAsync()", StringSplitOptions.None).Length - 1);
        Assert.Contains("() => _ = RefreshAuditAsync()", setup);
        Assert.Contains("() => _ = VerifyAuditAsync()", setup);
        Assert.Contains("_selectedSettingsCategory == \"Privacy & Network\"", view);
        Assert.Contains("ReferenceEquals(root, section.XamlRoot)", view);
        Assert.Contains("ResetEarlierAudit();\n            _auditList?.Children.Clear();", view.Replace("\r\n", "\n"));
        Assert.Contains("_auditVisit.Retire();\n            ClearAuditRows();", view.Replace("\r\n", "\n"));
        Assert.Contains("ct => OwnerRecordsClient.Current.RecentAuditAsync(15, ct)", view);
        Assert.Contains("ct => OwnerRecordsClient.Current.ReviewRecentAuditAsync(ActivityLogReviewWindow.Limit, ct)", view);
        int earlierStart = view.IndexOf("private async Task ReviewEarlierAuditAsync(", StringComparison.Ordinal);
        int earlierEnd = view.IndexOf("private async Task RefreshAuditAsync()", earlierStart, StringComparison.Ordinal);
        Assert.True(earlierStart >= 0 && earlierEnd > earlierStart);
        string earlier = view[earlierStart..earlierEnd];
        int beforeRead = earlier.IndexOf("if (!CanContinue()) return;", StringComparison.Ordinal);
        int read = earlier.IndexOf("_auditVisit.ReadIfCurrentAsync(visit, VisibleAuditRoot,", StringComparison.Ordinal);
        int afterRead = earlier.IndexOf("if (!CanContinue() || page is null) return;", StringComparison.Ordinal);
        int show = earlier.IndexOf("ShowEarlierAuditPage(panel, reviewed, visit);", StringComparison.Ordinal);
        Assert.True(beforeRead >= 0 && read > beforeRead && afterRead > read && show > afterRead);
        Assert.Contains("peer is null ? !CorporateMode.IsActive", earlier[..beforeRead]);
        Assert.Contains("PaRuXServerController.TryReadReviewedCoreIdentity() == peer", earlier[..beforeRead]);
        Assert.Contains("ct => peer is null ? OwnerRecordsClient.Current.ReviewEarlierAuditAsync(cursor, ct)", earlier[read..afterRead]);
        Assert.Contains("OwnerRecordsClient.Current.ReviewEarlierAuditAtPeerAsync(peer, cursor, ct)", earlier[read..afterRead]);
        int copyStart = view.IndexOf("copy.Click +=", StringComparison.Ordinal);
        int clipboard = view.IndexOf("Clipboard.SetContentWithOptions", copyStart, StringComparison.Ordinal);
        Assert.Contains("!OwnsAuditVisit(visit)", view[copyStart..clipboard]);
        Assert.Contains("IsAllowedInHistory = false", view);
        Assert.Contains("IsRoamable = false", view);
    }

    [Fact]
    public void Earlier_redacted_request_retains_its_existing_owner_and_checkpoint_gate()
    {
        const string relative = "src/PaRuX.Server/ProductV2Endpoints.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relative));
        int begin = source.IndexOf("app.MapPost(\"/api/v2/audit/snapshot/earlier\"", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = source.IndexOf("app.MapGet(\"/api/v2/plugins\"", begin, StringComparison.Ordinal);
        string endpoint = source[begin..end];
        Assert.Contains("context.Response.Headers.CacheControl = \"no-store\";", endpoint);
        int corporate = endpoint.IndexOf("if (!CorporateMode.IsActive)", StringComparison.Ordinal);
        int boundPosition = endpoint.IndexOf("if (!cursor.IsValid())", StringComparison.Ordinal);
        int read = endpoint.IndexOf("ReviewEarlier(cursor)", StringComparison.Ordinal);
        Assert.True(corporate >= 0 && boundPosition > corporate && read > boundPosition);
        Assert.Contains("return page is null ? Results.Conflict() : Results.Ok(page);", endpoint);
        Assert.Contains("}).RequireDesktopOwner();", endpoint);
    }

}
