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
