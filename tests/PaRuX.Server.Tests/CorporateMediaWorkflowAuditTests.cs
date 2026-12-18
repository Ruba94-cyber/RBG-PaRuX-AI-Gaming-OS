using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateMediaWorkflowAuditTests
{
    [Theory]
    [InlineData("POST", "/api/v1/media/workflows", "media.import", 200, "success http=200")]
    [InlineData("DELETE", "/api/v1/media/workflows/{id}", "media.delete", 204, "success http=204")]
    [InlineData("POST", "/api/v1/media/comfy-workflows", "comfy.save", 400, "rejected http=400")]
    [InlineData("DELETE", "/api/v1/media/comfy-workflows/{id}", "comfy.delete", 403, "denied http=403")]
    [InlineData("GET", "/api/v1/media/workflows", null, 200, null)]
    [InlineData("GET", "/api/v1/media/comfy-workflows/{id}", null, 200, null)]
    [InlineData("POST", "/api/v1/media/comfy-workflows/preview", null, 200, null)]
    [InlineData("POST", "/api/v1/media/comfy-workflows/{id}", null, 200, null)]
    public async Task Records_only_fixed_registry_change_outcomes(
        string method, string route, string? action, int status, string? outcome)
    {
        var context = new DefaultHttpContext();
        context.Items["PaRuXOwner"] = "desktop";
        context.Request.Method = method;
        context.Request.Path = route.Replace("{id}", "private-graph-id");
        context.Request.RouteValues["id"] = "private-graph-id";
        context.Request.QueryString = new("?name=private-graph");
        using var requestBody = new MemoryStream("private graph definition"u8.ToArray());
        context.Request.Body = requestBody;
        var entries = new List<(string Action, string Actor, string Detail)>();
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask,
            RoutePatternFactory.Parse(route), 0, EndpointMetadataCollection.Empty, "synthetic"));
        await CorporateAuditMiddleware.InvokeAsync(context, async c =>
        {
            c.Response.StatusCode = status;
            if (status != 204) await c.Response.WriteAsync("private result");
        }, (a, who, detail) => entries.Add((a, who, detail)));

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(0, requestBody.Position);
        if (action is null)
        {
            Assert.Empty(entries);
            return;
        }
        var entry = Assert.Single(entries);
        Assert.Equal(("http.workflow." + action + ".request", "desktop", outcome), entry);
        Assert.Equal(AuditHistoryCategory.Automation, AuditHistoryCategoryClassifier.Classify(entry.Action));
        Assert.DoesNotContain("private", entry.ToString());
    }
}
