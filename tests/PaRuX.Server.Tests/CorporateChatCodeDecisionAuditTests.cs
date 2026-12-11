using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateChatCodeDecisionAuditTests
{
    [Theory]
    [InlineData("approve", "desktop", 204, "success http=204")]
    [InlineData("deny", "desktop", 204, "success http=204")]
    [InlineData("approve", "desktop", 404, "rejected http=404")]
    [InlineData("deny", "desktop", 404, "rejected http=404")]
    [InlineData("approve", "device:private-credential", 403, "denied http=403")]
    [InlineData("deny", "device:private-credential", 403, "denied http=403")]
    public async Task Records_only_the_fixed_decision_and_status(string decision, string principal, int status, string outcome)
    {
        var ctx = Context("POST", "/api/v1/chat/code/approvals/{id}/" + decision, principal);
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (a, s, d) => entries.Add((a, s, d)));
        var record = Assert.Single(entries);
        Assert.Equal("http.chat_code.approval." + decision + ".request", record.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor(principal), record.Actor);
        Assert.Equal(outcome, record.Detail);
        Assert.Equal(AuditHistoryCategory.Access, AuditHistoryCategoryClassifier.Classify(record.Action));
        Assert.DoesNotContain("private", record.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("GET", "/api/v1/chat/code/approvals/{id}/approve", "desktop")]
    [InlineData("GET", "/api/v1/chat/code/approvals", "desktop")]
    [InlineData("GET", "/api/v1/chat/code/runs/{id}", "desktop")]
    [InlineData("POST", "/api/v1/chat/code/approvals/{id}/approve-extra", "desktop")]
    [InlineData("POST", "/api/v1/chat/code/approvals/{id}/approve", null)]
    public async Task Reads_unreviewed_routes_and_unauthenticated_attempts_do_not_enter_this_audit(
        string method, string route, string? principal)
    {
        var ctx = Context(method, route, principal);
        int next = 0, records = 0;
        await CorporateAuditMiddleware.InvokeAsync(ctx, _ =>
        {
            next++;
            return Task.CompletedTask;
        }, (_, _, _) => records++);
        Assert.Equal(1, next);
        Assert.Equal(0, records);
        Assert.Equal(0, ctx.Request.Body.Position);
        Assert.Equal(AuditHistoryCategory.Other, AuditHistoryCategoryClassifier.Classify("http.chat_code.approval.unknown.request"));
    }

    private static DefaultHttpContext Context(string method, string route, string? principal)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = "/private-path";
        ctx.Request.QueryString = new("?code=private-argument");
        ctx.Request.RouteValues["id"] = "private-approval";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("private input"));
        if (principal is not null) ctx.Items["PaRuXOwner"] = principal;
        ctx.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(route), 0,
            EndpointMetadataCollection.Empty, "synthetic"));
        return ctx;
    }
}
