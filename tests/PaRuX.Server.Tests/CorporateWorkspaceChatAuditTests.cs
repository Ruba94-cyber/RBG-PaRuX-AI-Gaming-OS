using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateWorkspaceChatAuditTests : IDisposable
{
    private const string SettingsRoute = "/api/v1/projects/{projectId}/chat-settings";
    private const string Action = "http.documents.workspace_chat_settings.request";
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("parux-workspace-audit-fixture-");
    private string LogPath => Path.Combine(_root.FullName, "audit.jsonl");

    [Theory]
    [InlineData(200, "success http=200")]
    [InlineData(400, "rejected http=400")]
    [InlineData(403, "denied http=403")]
    public async Task Workspace_context_change_records_a_verified_documents_outcome_not_project_or_prompt(
        int status, string outcome)
    {
        var log = new AuditLogService(LogPath);
        var context = Request("PUT", SettingsRoute, "desktop");
        await CorporateAuditMiddleware.InvokeAsync(context, c =>
        {
            c.Response.StatusCode = status;
            return c.Response.WriteAsync("synthetic private response");
        }, (action, subject, detail) => log.Append(action, subject, detail));

        var snapshot = log.ReviewRecent();
        Assert.True(snapshot.Verification is { Intact: true, Checkpointed: true });
        AuditEntry row = Assert.Single(snapshot.Recent);
        Assert.Equal(Action, row.Action);
        Assert.Equal("desktop", row.Subject);
        Assert.Equal(outcome, row.Detail);
        Assert.Equal(AuditHistoryCategory.Documents, AuditHistoryCategoryClassifier.Classify(row.Action));
        Assert.Equal(0L, context.Request.Body.Position);
        Assert.DoesNotContain("private", File.ReadAllText(LogPath), StringComparison.Ordinal);

        // Review the same event beyond the recent window without retrieving
        // actor/template details or claiming the settings were applied.
        if (status != 200) return;
        for (int i = 0; i < AuditHistoryCursor.PageSize; i++)
            log.Append("runtime.synthetic", "fixture", "fixture");
        var cursor = Assert.IsType<AuditHistoryCursor>(AuditHistoryCursor.FromLatest(log.ReviewRecent(100)));
        var earlier = Assert.IsType<AuditVerifiedHistoryPage>(log.ReviewEarlier(cursor));
        Assert.True(earlier.Matches(cursor));
        Assert.Equal(AuditHistoryCategory.Documents, Assert.Single(earlier.Rows).Category);
        string wire = JsonSerializer.Serialize(earlier);
        Assert.DoesNotContain(Action, wire);
        Assert.DoesNotContain(outcome, wire);
        Assert.DoesNotContain("desktop", wire);
    }

    [Theory]
    [InlineData("GET", SettingsRoute, "desktop")]
    [InlineData("GET", SettingsRoute + "/documents", "desktop")]
    [InlineData("GET", "/api/v1/projects/{projectId}/knowledge", "desktop")]
    [InlineData("PUT", SettingsRoute, null)]
    public async Task Workspace_context_reads_and_unauthenticated_requests_are_not_added_to_the_audit(
        string method, string route, string? principal)
    {
        int invoked = 0;
        var context = Request(method, route, principal);
        await CorporateAuditMiddleware.InvokeAsync(context, _ =>
        {
            invoked++;
            return Task.CompletedTask;
        }, (_, _, _) => throw new InvalidOperationException("Unexpected audit event."));
        Assert.Equal(1, invoked);
        Assert.Equal(0L, context.Request.Body.Position);
    }

    private static DefaultHttpContext Request(string method, string route, string? principal)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = "/api/v1/projects/private-project/chat-settings";
        context.Request.RouteValues["projectId"] = "private-project";
        context.Request.QueryString = new QueryString("?q=private-query");
        context.Request.Headers.Authorization = "Bearer private-token";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"template":"private prompt","pinned":"private fixture"}"""));
        context.Response.Body = new MemoryStream();
        if (principal is not null) context.Items["PaRuXOwner"] = principal;
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(route),
            0, EndpointMetadataCollection.Empty, route));
        return context;
    }

    public void Dispose() => _root.Delete(recursive: true);
}
