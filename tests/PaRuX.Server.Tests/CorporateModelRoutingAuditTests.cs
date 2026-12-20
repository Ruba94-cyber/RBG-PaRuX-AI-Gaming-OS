using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateModelRoutingAuditTests
{
    [Theory]
    [InlineData("POST", "", "selection", "desktop", 200, "success http=200")]
    [InlineData("POST", "/reviewed-intent", "reviewed_local", "desktop", 200, "success http=200")]
    [InlineData("POST", "/reviewed-intent", "reviewed_local", "desktop", 409, "rejected http=409")]
    [InlineData("POST", "/reviewed-local", "reviewed_local", "desktop", 200, "success http=200")]
    [InlineData("POST", "/reviewed-local", "reviewed_local", "desktop", 409, "rejected http=409")]
    [InlineData("POST", "/reviewed-local", "reviewed_local", "device:fixture-private", 403, "denied http=403")]
    [InlineData("POST", "/tuning", "tuning", "desktop", 400, "rejected http=400")]
    [InlineData("DELETE", "/tuning", "tuning.reset", "desktop", 200, "success http=200")]
    public async Task Records_fixed_model_control_outcomes_without_reading_selection_data(
        string method, string suffix, string control, string principal, int status, string outcome)
    {
        var ctx = Context(method, suffix, principal);
        var recorded = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (action, actor, detail) => recorded.Add((action, actor, detail)));

        var entry = Assert.Single(recorded);
        Assert.Equal("http.model.routing." + control + ".request", entry.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor(principal), entry.Actor);
        Assert.Equal(outcome, entry.Detail);
        Assert.Equal(AuditHistoryCategory.Models, AuditHistoryCategoryClassifier.Classify(entry.Action));
        Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
        Assert.Equal(0L, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("GET", "", "desktop")]
    [InlineData("GET", "/tuning", "desktop")]
    [InlineData("DELETE", "/reviewed-local", "desktop")]
    [InlineData("POST", "/reviewed-local-extra", "desktop")]
    [InlineData("POST", "/reviewed-local", null)]
    public async Task Reads_wrong_controls_and_unauthenticated_requests_are_not_recorded(
        string method, string suffix, string? principal)
    {
        var ctx = Context(method, suffix, principal);
        int next = 0, records = 0;
        await CorporateAuditMiddleware.InvokeAsync(ctx, _ =>
        {
            next++;
            return Task.CompletedTask;
        }, (_, _, _) => records++);
        Assert.Equal(1, next);
        Assert.Equal(0, records);
        Assert.Equal(0L, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("promote", "desktop", 200, "success http=200")]
    [InlineData("promote", "desktop", 400, "rejected http=400")]
    [InlineData("rollback", "desktop", 409, "rejected http=409")]
    [InlineData("rollback", "device:fixture-private", 403, "denied http=403")]
    [InlineData("withdraw", "desktop", 200, "success http=200")]
    [InlineData("withdraw", "desktop", 503, "rejected http=503")]
    public async Task Recommendation_transitions_log_fixed_http_outcomes_without_proof_bytes(
        string transition, string principal, int status, string outcome)
    {
        var ctx = Context("POST", "/" + transition, principal, "/api/v1/models/candidate-recommendation");
        ctx.Response.Body = new MemoryStream();
        byte[] response = Encoding.UTF8.GetBytes("fixture-private proof/model data");
        var recorded = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, async c =>
        {
            c.Response.StatusCode = status;
            await c.Response.Body.WriteAsync(response);
        }, (action, actor, detail) => recorded.Add((action, actor, detail)));

        var entry = Assert.Single(recorded);
        Assert.Equal(("http.model.recommendation." + transition + ".request",
            CorporateAuditMiddleware.Actor(principal), outcome), entry);
        Assert.Equal(AuditHistoryCategory.Models, AuditHistoryCategoryClassifier.Classify(entry.Action));
        Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
        Assert.Equal(0L, ctx.Request.Body.Position);
        Assert.Equal(response.Length, ctx.Response.Body.Position);
    }

    [Theory]
    [InlineData("GET", "/status", "desktop")]
    [InlineData("GET", "/promote", "desktop")]
    [InlineData("POST", "/promote-extra", "desktop")]
    [InlineData("POST", "/withdraw", null)]
    public async Task Recommendation_reads_unknown_routes_and_anonymous_attempts_are_not_logged(
        string method, string suffix, string? principal)
    {
        var ctx = Context(method, suffix, principal, "/api/v1/models/candidate-recommendation");
        int reached = 0, records = 0;
        await CorporateAuditMiddleware.InvokeAsync(ctx, _ =>
        {
            reached++;
            return Task.CompletedTask;
        }, (_, _, _) => records++);
        Assert.Equal(1, reached);
        Assert.Equal(0, records);
    }

    private static DefaultHttpContext Context(string method, string suffix, string? principal,
        string route = "/api/v1/chat/model-routing")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = "/fixture-private";
        ctx.Request.QueryString = new("?model=fixture-private");
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("fixture-private.gguf"));
        if (principal is not null) ctx.Items["PaRuXOwner"] = principal;
        ctx.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask,
            RoutePatternFactory.Parse(route + suffix), 0,
            EndpointMetadataCollection.Empty, "synthetic"));
        return ctx;
    }
}
