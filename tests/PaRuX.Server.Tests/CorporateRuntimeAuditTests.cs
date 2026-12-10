using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateRuntimeAuditTests
{
    [Theory]
    [InlineData("/api/v1/runtime/actions", "action", 200, "success http=200")]
    [InlineData("/api/v1/runtime/components/{id}/locate", "component.locate", 400, "rejected http=400")]
    [InlineData("/api/v1/runtime/components/{id}/remove-location", "component.remove_location", 200, "success http=200")]
    [InlineData("/api/v1/runtime/components/{id}/skip", "component.skip", 200, "success http=200")]
    [InlineData("/api/v1/runtime/components/{id}/unskip", "component.unskip", 200, "success http=200")]
    [InlineData("/api/v1/runtime/components/{id}/remove-managed", "component.remove_managed", 403, "denied http=403")]
    [InlineData("/api/v1/runtime/builds/install", "build.install", 202, "accepted http=202")]
    [InlineData("/api/v1/runtime/builds/install/{id}/cancel", "build.install.cancel", 200, "success http=200")]
    [InlineData("/api/v1/runtime/builds/install/{id}/resume", "build.install.resume", 202, "accepted http=202")]
    [InlineData("/api/v1/runtime/builds/rollback", "build.rollback", 409, "rejected http=409")]
    [InlineData("/api/v1/runtime/builds/reset", "build.reset", 200, "success http=200")]
    public async Task Runtime_controls_record_only_the_http_outcome(
        string template, string action, int status, string outcome)
    {
        const string principal = "device:runtime-audit-fixture";
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/private-actual-path";
        ctx.Request.QueryString = new QueryString("?backend=private-backend");
        ctx.Request.RouteValues["id"] = "private-job-or-component";
        ctx.Request.Headers.Authorization = "Bearer fixture-token";
        using var requestBody = new MemoryStream(Encoding.UTF8.GetBytes("""{"path":"private-runtime-source"}"""));
        using var responseBody = new MemoryStream();
        ctx.Request.Body = requestBody;
        ctx.Response.Body = responseBody;
        ctx.Items["PaRuXOwner"] = principal;
        ctx.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(template),
            0, EndpointMetadataCollection.Empty, template));
        var entries = new List<(string Action, string Actor, string Detail)>();

        await CorporateAuditMiddleware.InvokeAsync(ctx, c =>
        {
            c.Response.StatusCode = status;
            return c.Response.WriteAsync("private runtime result");
        }, (eventName, actor, detail) => entries.Add((eventName, actor, detail)));

        Assert.Equal(("http.runtime." + action + ".request", CorporateAuditMiddleware.Actor(principal), outcome),
            Assert.Single(entries));
        Assert.Equal(0, requestBody.Position);
    }

    [Theory]
    [InlineData("GET", "/api/v1/runtime/components")]
    [InlineData("GET", "/api/v1/runtime/builds/install")]
    [InlineData("GET", "/api/v1/runtime/builds/install/{id}")]
    [InlineData("GET", "/api/v1/runtime/builds/available")]
    [InlineData("POST", "/api/v1/runtime/components/{id}/inventory")]
    [InlineData("POST", "/api/v1/runtime/builds/install/{id}")]
    public void Runtime_reads_and_unreviewed_routes_are_not_audited(string method, string route) =>
        Assert.Null(CorporateAuditMiddleware.ActionFor(method, route));
}
