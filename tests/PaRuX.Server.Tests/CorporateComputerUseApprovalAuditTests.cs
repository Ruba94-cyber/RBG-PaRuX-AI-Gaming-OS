using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateComputerUseApprovalAuditTests
{
    private const string Prefix = "/api/v1/orchestrator/tasks";
    private const string Current = Prefix + "/{taskId}/computer-use/approve-once";
    private const string Legacy = Prefix + "/{id}/status";
    private const string Paired = "device:private-pairing";
    private const string Action = "http.computer_use.approval.approve_once.request";

    [Theory]
    [InlineData(Current, "/computer-use/approve-once", "POST", Paired, 204, "success http=204")]
    [InlineData(Current, "/computer-use/approve-once", "POST", Paired, 409, "rejected http=409")]
    [InlineData(Current, "/computer-use/approve-once", "POST", "desktop", 403, "denied http=403")]
    [InlineData(Legacy, "/status", "POST", Paired, 204, "success http=204")]
    [InlineData(Legacy, "/status", "POST", Paired, 429, "rejected http=429")]
    [InlineData(Legacy, "/status", "POST", "desktop", 204, null)]
    [InlineData(Legacy, "/status", "POST", "web:private-session", 403, null)]
    [InlineData(Legacy, "/status", "POST", "device:", 401, null)]
    [InlineData(Legacy, "/status", "POST", null, 401, null)]
    [InlineData(Legacy, "/status", "PUT", Paired, 404, null)]
    [InlineData(Legacy, "/private-extra/status", "POST", Paired, 404, null)]
    [InlineData(Prefix + "/{id}/other", "/status", "POST", Paired, 404, null)]
    [InlineData(Current, "/computer-use/approve-once", "GET", Paired, 404, null)]
    [InlineData(Current, "/computer-use/approve-once", "POST", null, 401, null)]
    public async Task Records_only_the_fixed_request_outcome_for_the_exact_reviewed_control(
        string template, string suffix, string method, string? principal, int status, string? expected)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = Prefix + "/private-task" + suffix;
        context.Request.QueryString = new("?choice=private-choice");
        context.Request.RouteValues["id"] = "private-task";
        context.Request.Body = new MemoryStream([1, 2, 3]);
        if (principal is not null) context.Items["PaRuXOwner"] = principal;
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(template), 0,
            EndpointMetadataCollection.Empty, "synthetic"));

        int calls = 0;
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(context, c =>
        {
            calls++;
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (a, s, d) => entries.Add((a, s, d)));

        Assert.Equal(1, calls);
        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(0, context.Request.Body.Position);
        if (expected is null) Assert.Empty(entries);
        else
        {
            var entry = Assert.Single(entries);
            Assert.Equal((Action, CorporateAuditMiddleware.Actor(principal!), expected), entry);
            Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
            Assert.Equal(AuditHistoryCategory.Access, AuditHistoryCategoryClassifier.Classify(entry.Action));
        }
    }

    [Fact]
    public void Does_not_classify_unreviewed_computer_use_claims_as_access()
    {
        Assert.Equal(AuditHistoryCategory.Other, AuditHistoryCategoryClassifier.Classify("http.computer_use.action.completed"));
        Assert.Null(CorporateAuditMiddleware.ActionFor("POST", Legacy));
    }
}
