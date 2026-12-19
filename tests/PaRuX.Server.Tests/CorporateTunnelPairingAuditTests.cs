using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateTunnelPairingAuditTests
{
    private const string Pending = "/api/v1/remote/tunnel/pending";

    [Theory]
    [InlineData("approve", "desktop", 204, "success http=204")]
    [InlineData("deny", "desktop", 204, "success http=204")]
    [InlineData("approve", "desktop", 404, "rejected http=404")]
    [InlineData("deny", "desktop", 404, "rejected http=404")]
    [InlineData("approve", "device:fixture-private-pair", 403, "denied http=403")]
    [InlineData("deny", "web:fixture-private-session", 403, "denied http=403")]
    public async Task Records_only_the_fixed_tunnel_pairing_decision_outcome(
        string decision, string principal, int status, string outcome)
    {
        var context = Context("POST", Pending + "/{id}/" + decision, principal);
        context.Request.Path = Pending + "/fixture-private-id/" + decision;
        context.Request.RouteValues["id"] = "fixture-private-id";
        context.Request.QueryString = new("?challenge=fixture-private-query");
        using var requestBody = new MemoryStream("""{"name":"fixture-private-name"}"""u8.ToArray());
        context.Request.Body = requestBody;
        using var responseBody = new MemoryStream();
        context.Response.Body = responseBody;
        var entries = new List<(string Action, string Actor, string Detail)>();

        await CorporateAuditMiddleware.InvokeAsync(context, async c =>
        {
            c.Response.StatusCode = status;
            if (status != 204) await c.Response.WriteAsync("fixture-private-result");
        }, (action, actor, detail) => entries.Add((action, actor, detail)));

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(0L, requestBody.Position);
        var entry = Assert.Single(entries);
        Assert.Equal("http.remote.tunnel.pairing." + decision + ".request", entry.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor(principal), entry.Actor);
        Assert.Equal(outcome, entry.Detail);
        Assert.Equal(AuditHistoryCategory.Access, AuditHistoryCategoryClassifier.Classify(entry.Action));
        Assert.DoesNotContain("fixture-private", entry.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET", Pending, "desktop")]
    [InlineData("POST", "/api/v1/remote/pair/poll", "device:fixture-private-pair")]
    [InlineData("POST", Pending + "/{id}/approve", null)]
    [InlineData("POST", Pending + "/{id}/deny-preview", "desktop")]
    [InlineData("GET", Pending + "/{id}/deny", "desktop")]
    public async Task Does_not_record_pending_reads_token_collection_or_unrelated_requests(
        string method, string route, string? principal)
    {
        var context = Context(method, route, principal);
        int downstream = 0;
        var entries = new List<string>();
        await CorporateAuditMiddleware.InvokeAsync(context, _ =>
        {
            downstream++;
            return Task.CompletedTask;
        }, (action, _, _) => entries.Add(action));
        Assert.Equal(1, downstream);
        Assert.Empty(entries);
    }

    private static DefaultHttpContext Context(string method, string route, string? principal)
    {
        var context = new DefaultHttpContext();
        if (principal is not null) context.Items["PaRuXOwner"] = principal;
        context.Request.Method = method;
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask,
            RoutePatternFactory.Parse(route), 0, EndpointMetadataCollection.Empty, "synthetic"));
        return context;
    }
}
