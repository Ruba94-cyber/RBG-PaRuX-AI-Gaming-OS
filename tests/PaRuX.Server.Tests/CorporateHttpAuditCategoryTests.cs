using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateHttpAuditCategoryTests
{
    [Theory]
    [InlineData("http.role.unpaired_grant.block.request", AuditHistoryCategory.Access)]
    [InlineData("http.role.set", AuditHistoryCategory.Access)]
    [InlineData("http.remote.device.revoke.request", AuditHistoryCategory.Access)]
    [InlineData("http.internet.request", AuditHistoryCategory.Access)]
    [InlineData("http.chat_code.approval.deny.request", AuditHistoryCategory.Access)]
    [InlineData("http.runtime.build.reset.request", AuditHistoryCategory.Runtime)]
    [InlineData("http.provider.remote.policy", AuditHistoryCategory.Runtime)]
    [InlineData("http.model.library.import.request", AuditHistoryCategory.Models)]
    [InlineData("http.documents.output.policy", AuditHistoryCategory.Documents)]
    [InlineData("http.memory.delete_all", AuditHistoryCategory.Documents)]
    [InlineData("http.knowledge.index.cancel", AuditHistoryCategory.Documents)]
    [InlineData("http.group_chat.regenerate", AuditHistoryCategory.Automation)]
    [InlineData("http.workflow.recoverable_run.request", AuditHistoryCategory.Automation)]
    [InlineData("http.backup.import", AuditHistoryCategory.Backup)]
    [InlineData("http.desktop.integration.connect.request", AuditHistoryCategory.Integrations)]
    [InlineData("http.mcp.tools.policy", AuditHistoryCategory.Integrations)]
    [InlineData("http.skills.mobile.create_or_update.request", AuditHistoryCategory.Integrations)]
    [InlineData("role.set", AuditHistoryCategory.RoleChanged)]
    [InlineData("http.chat_code.approval.unknown.request", AuditHistoryCategory.Other)]
    [InlineData("http.unknown.request", AuditHistoryCategory.Other)]
    [InlineData("http.runtime", AuditHistoryCategory.Other)]
    [InlineData("http.runtime..request", AuditHistoryCategory.Other)]
    [InlineData("http.runtime.action.\nrequest", AuditHistoryCategory.Other)]
    public void Reviewed_http_domains_are_redacted_without_conflating_role_effects(
        string action, AuditHistoryCategory category) =>
        Assert.Equal(category, AuditHistoryCategoryClassifier.Classify(action));

    [Fact]
    public void All_current_reviewed_http_controls_have_a_redacted_non_effect_category()
    {
        foreach (string route in CorporateAuditMiddleware.ReviewedRoutes)
        {
            int boundary = route.IndexOf(' ');
            string action = Assert.IsType<string>(CorporateAuditMiddleware.ActionFor(route[..boundary], route[(boundary + 1)..]));
            Assert.DoesNotContain(AuditHistoryCategoryClassifier.Classify("http." + action),
                new[] { AuditHistoryCategory.Other, AuditHistoryCategory.RoleChanged });
        }
    }

    [Fact]
    public void Latest_summary_and_older_pages_keep_redacted_categories_without_rewriting_history()
    {
        using var root = new ScratchAudit();
        var log = new AuditLogService(root.Path);
        log.Append("http.backup.import", "device-test", "accepted http=202");
        log.Append("role.set", "desktop", "synthetic");
        for (int i = 0; i < AuditHistoryCursor.PageSize; i++)
            log.Append("http.role.request", "desktop", "rejected http=409");
        var checkpoint = File.ReadAllBytes(root.Path + ".head");
        var bytes = File.ReadAllBytes(root.Path);

        var latest = log.ReviewRecent(AuditHistoryCursor.PageSize);
        var summary = Assert.IsType<AuditVerifiedCategorySummary>(AuditVerifiedCategorySummary.FromLatest(latest));
        var cursor = Assert.IsType<AuditHistoryCursor>(AuditHistoryCursor.FromLatest(latest));
        Assert.Equal((AuditHistoryCategory.Access, 100), Assert.Single(summary.CategoryTotals()));
        var page = Assert.IsType<AuditVerifiedHistoryPage>(log.ReviewEarlier(cursor));
        Assert.Equal(new[] { AuditHistoryCategory.RoleChanged, AuditHistoryCategory.Backup }, page.Rows.Select(row => row.Category));
        var complete = Assert.IsType<AuditVerifiedCategorySummary>(summary.Append(cursor, page));
        Assert.Equal(102, complete.ReviewedCount);
        Assert.Equal(checkpoint, File.ReadAllBytes(root.Path + ".head"));
        Assert.Equal(bytes, File.ReadAllBytes(root.Path));
    }

    private sealed class ScratchAudit : IDisposable
    {
        private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-http-audit-");
        public string Path => System.IO.Path.Combine(_root.FullName, "audit.jsonl");
        public void Dispose() => _root.Delete(recursive: true);
    }
}
