using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateExternalProviderAuditTests
{
    private const string External = "/api/v1/ai/backends/external";

    [Theory]
    [InlineData("POST", External, "desktop", 204, "set", "success http=204")]
    [InlineData("POST", External, "desktop", 400, "set", "rejected http=400")]
    [InlineData("DELETE", External, "desktop", 204, "clear", "success http=204")]
    [InlineData("POST", External, "device:fixture-private-pair", 403, "set", "denied http=403")]
    [InlineData("DELETE", External, "web:fixture-private-pair", 403, "clear", "denied http=403")]
    [InlineData("GET", External, "desktop", 200, null, null)]
    [InlineData("POST", External + "/reachability", "desktop", 200, null, null)]
    [InlineData("POST", External, null, 401, null, null)]
    public async Task Records_only_fixed_external_provider_configuration_outcomes(
        string method, string route, string? principal, int status, string? action, string? outcome)
    {
        var context = new DefaultHttpContext();
        if (principal is not null) context.Items["PaRuXOwner"] = principal;
        context.Request.Method = method;
        context.Request.Path = route;
        context.Request.QueryString = new("?q=fixture-private-query");
        using var requestBody = new MemoryStream(
            """{"providerName":"fixture-private-provider","endpoint":"https://example.invalid/fixture-private-endpoint"}"""u8.ToArray());
        context.Request.Body = requestBody;
        using var responseBody = new MemoryStream();
        context.Response.Body = responseBody;
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask,
            RoutePatternFactory.Parse(route), 0, EndpointMetadataCollection.Empty, "synthetic"));

        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(context, async c =>
        {
            c.Response.StatusCode = status;
            if (status != 204) await c.Response.WriteAsync("fixture-private-result");
        }, (eventName, actor, detail) => entries.Add((eventName, actor, detail)));

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(0L, requestBody.Position);
        if (action is null)
        {
            Assert.Empty(entries);
            return;
        }

        var entry = Assert.Single(entries);
        Assert.Equal("http.provider.external." + action + ".request", entry.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor(principal!), entry.Actor);
        Assert.Equal(outcome, entry.Detail);
        Assert.Equal(AuditHistoryCategory.Runtime, AuditHistoryCategoryClassifier.Classify(entry.Action));
        Assert.DoesNotContain("fixture-private", entry.ToString(), StringComparison.Ordinal);
    }
}
