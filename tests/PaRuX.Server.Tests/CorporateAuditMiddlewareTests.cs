using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateAuditMiddlewareTests
{
    private static DefaultHttpContext Context(string method, string route, string principal = "desktop")
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = "/private-file-name";
        ctx.Request.QueryString = new QueryString("?token=secret");
        ctx.Request.Headers.Authorization = "Bearer secret-token";
        ctx.Request.Body = new MemoryStream(System.Text.Encoding.UTF8.GetBytes("private prompt"));
        ctx.Response.Body = new MemoryStream();
        ctx.Items["PaRuXOwner"] = principal;
        ctx.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(route),
            0, EndpointMetadataCollection.Empty, route));
        return ctx;
    }

    [Theory]
    [InlineData(202, "accepted http=202")]
    [InlineData(204, "success http=204")]
    [InlineData(403, "denied http=403")]
    [InlineData(503, "rejected http=503")]
    public async Task Records_only_reviewed_action_pseudonymous_actor_and_outcome(int status, string outcome)
    {
        var ctx = Context("DELETE", "/api/v1/knowledge/sources/{id}", "device:private-id");
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (a, s, d) => entries.Add((a, s, d)));
        var entry = Assert.Single(entries);
        Assert.Equal("http.knowledge.source.delete", entry.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor("device:private-id"), entry.Actor);
        Assert.StartsWith("device:", entry.Actor);
        Assert.DoesNotContain("private", entry.Actor);
        Assert.Equal(outcome, entry.Detail);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("POST", "/api/v1/remote/config", "remote.policy.request", 403)]
    [InlineData("POST", "/api/v1/remote/pair/start", "remote.pair.start.request", 409)]
    [InlineData("DELETE", "/api/v1/remote/devices/{id}", "remote.device.revoke.request", 204)]
    [InlineData("DELETE", "/api/v1/remote/devices", "remote.device.revoke_all.request", 200)]
    [InlineData("POST", "/api/v1/desktop/integrations/{id}/connect", "desktop.integration.connect.request", 403)]
    [InlineData("DELETE", "/api/v1/desktop/integrations/{id}", "desktop.integration.disconnect.request", 204)]
    [InlineData("POST", "/api/v1/skills/{id}/permissions", "skills.permissions.request", 400)]
    public async Task Access_changes_log_only_the_reviewed_route_and_outcome(
        string method, string route, string action, int status)
    {
        var ctx = Context(method, route, "device:private-id");
        ctx.Request.RouteValues["id"] = "private-resource";
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (a, s, d) => entries.Add((a, s, d)));

        var entry = Assert.Single(entries);
        Assert.Equal("http." + action, entry.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor("device:private-id"), entry.Actor);
        Assert.Equal((status < 300 ? "success" : status == 403 ? "denied" : "rejected") + " http=" + status,
            entry.Detail);
        Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", entry.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("POST", "/api/v1/workflows/goal-research/approvals", "goal.scope.approve.request", 200)]
    [InlineData("POST", "/api/v1/workflows/goal-research/draft-approvals", "goal.draft.approve.request", 403)]
    [InlineData("POST", "/api/v1/workflows/goal-research/draft-revisions", "goal.draft.revise.request", 200)]
    [InlineData("PUT", "/api/v1/workflows/goal-research/schedules/{revision}", "goal.schedule.policy.request", 200)]
    [InlineData("POST", "/api/v1/workflows/goal-research/schedules/{revision}/stop", "goal.run.stop.request", 202)]
    [InlineData("PUT", "/api/v1/workflows/goal-research/schedules/{revision}/phone", "goal.phone.access.request", 400)]
    [InlineData("POST", "/api/v1/workflows/goal-research/proposals/{proposalId}/review", "goal.proposal.review.request", 404)]
    [InlineData("PUT", PaRuX.Server.Workflow.GoalResearchEndpoints.MobileSchedules + "/{revision}", "goal.phone.schedule.request", 403)]
    [InlineData("POST", PaRuX.Server.Workflow.GoalResearchEndpoints.MobileSchedules + "/{revision}/stop", "goal.phone.stop.request", 403)]
    [InlineData("POST", PaRuX.Server.Workflow.GoalResearchEndpoints.MobileProposals, "goal.phone.propose.request", 403)]
    public async Task Goal_controls_do_not_persist_workflow_inputs_or_assert_completion(
        string method, string route, string action, int status)
    {
        var ctx = Context(method, route, route.StartsWith("/api/v2/", StringComparison.Ordinal) ? "device:private-phone" : "desktop");
        ctx.Request.RouteValues["revision"] = "private-revision";
        ctx.Request.RouteValues["proposalId"] = "private-proposal";
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return c.Response.WriteAsync("private result");
        }, (a, s, d) => entries.Add((a, s, d)));
        var entry = Assert.Single(entries);
        Assert.Equal("http." + action, entry.Action);
        Assert.Equal(status switch
        {
            200 => "success http=200", 202 => "accepted http=202",
            403 => "denied http=403", _ => "rejected http=" + status,
        }, entry.Detail);
        Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", entry.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Theory]
    [InlineData("POST", "/api/v1/automations", "automation.create.request", 200)]
    [InlineData("POST", "/api/v1/automations/{id}/enabled", "automation.policy.request", 403)]
    [InlineData("DELETE", "/api/v1/automations/{id}", "automation.delete.request", 204)]
    [InlineData("POST", "/api/v1/automations/tick", "automation.tick.request", 204)]
    [InlineData("POST", "/api/v1/workflows", "workflow.create.request", 400)]
    [InlineData("DELETE", "/api/v1/workflows/{id}", "workflow.delete.request", 404)]
    [InlineData("POST", "/api/v1/workflows/{id}/run", "workflow.run.request", 202)]
    [InlineData("POST", "/api/v1/system/stop-all", "automation.stop_all.request", 200)]
    [InlineData("POST", "/api/v1/system/resume-automations", "automation.resume_all.request", 403)]
    public async Task Generic_workflow_controls_log_only_http_outcomes(
        string method, string route, string action, int status)
    {
        var ctx = Context(method, route, "device:private-id");
        ctx.Request.RouteValues["id"] = "private-workflow";
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return status == 204 ? Task.CompletedTask : c.Response.WriteAsync("private result");
        }, (a, s, d) => entries.Add((a, s, d)));

        var entry = Assert.Single(entries);
        Assert.Equal("http." + action, entry.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor("device:private-id"), entry.Actor);
        Assert.Equal(status switch
        {
            202 => "accepted http=202", 403 => "denied http=403",
            _ => (status < 300 ? "success" : "rejected") + " http=" + status,
        }, entry.Detail);
        Assert.DoesNotContain("private", entry.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("secret", entry.ToString(), StringComparison.Ordinal);
        Assert.Equal(0, ctx.Request.Body.Position);
    }

    [Fact]
    public async Task Read_only_workflow_views_and_goal_discovery_are_not_in_the_control_audit()
    {
        foreach (var (method, route) in new[]
        {
            ("GET", "/api/v1/automations"),
            ("GET", "/api/v1/automations/{id}"),
            ("GET", "/api/v1/workflows"),
            ("GET", "/api/v1/workflows/{id}"),
            ("POST", "/api/v1/workflows/goal-research/discover"),
            ("POST", "/api/v1/workflows/goal-research/read"),
            ("GET", "/api/v1/workflows/goal-research/schedules/{revision}"),
            ("GET", PaRuX.Server.Workflow.GoalResearchEndpoints.MobileSchedules + "/{revision}"),
        })
        {
            var ctx = Context(method, route);
            await CorporateAuditMiddleware.InvokeAsync(ctx, _ => Task.CompletedTask,
                (_, _, _) => throw new InvalidOperationException("A read was not part of the reviewed control set."));
        }
    }

    [Fact]
    public async Task Exception_and_cancellation_are_recorded_without_exception_message()
    {
        var ctx = Context("POST", "/api/v1/backup/import");
        var details = new List<string>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => CorporateAuditMiddleware.InvokeAsync(
            ctx, _ => throw new InvalidOperationException("private file"), (_, _, detail) => details.Add(detail)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CorporateAuditMiddleware.InvokeAsync(
            ctx, _ => throw new OperationCanceledException("private token"), (_, _, detail) => details.Add(detail)));
        Assert.Equal(new[] { "exception", "cancelled" }, details);
    }

    [Fact]
    public async Task Unknown_routes_and_unclassified_principals_are_not_logged()
    {
        var ctx = Context("POST", "/api/v1/chat/completions");
        int writes = 0, reached = 0;
        Task Next(HttpContext _) { reached++; return Task.CompletedTask; }
        await CorporateAuditMiddleware.InvokeAsync(ctx, Next, (_, _, _) => writes++);
        var anonymous = Context("POST", "/api/v1/backup/import");
        anonymous.Items.Remove("PaRuXOwner");
        await CorporateAuditMiddleware.InvokeAsync(anonymous, Next, (_, _, _) => writes++);
        Assert.Equal(2, reached);
        Assert.Equal(0, writes);
    }

    [Fact]
    public void Reviewed_routes_exist_in_the_registered_application()
    {
        using var factory = new ApiSecurityTests.PaRuXFactory();
        var actual = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>().SelectMany(e =>
                (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? Array.Empty<string>())
                    .Select(m => m + " " + e.RoutePattern.RawText))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Empty(CorporateAuditMiddleware.ReviewedRoutes.Where(r => !actual.Contains(r)));
    }
}
