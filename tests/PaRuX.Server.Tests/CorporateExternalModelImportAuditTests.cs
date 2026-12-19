using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateExternalModelImportAuditTests
{
    [Theory]
    [InlineData("desktop", 200, "success http=200")]
    [InlineData("desktop", 400, "rejected http=400")]
    [InlineData("desktop", 409, "rejected http=409")]
    [InlineData("device:fixture-private-pair", 403, "denied http=403")]
    public async Task Records_only_the_fixed_http_outcome_for_the_external_import(
        string principal, int status, string outcome)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "POST";
        ctx.Request.Path = ExternalModelImportRoute.Path;
        ctx.Request.QueryString = new("?source=fixture-private-query");
        using var requestBody = new MemoryStream(
            """{"sourcePath":"fixture-private-source","copyConsent":true}"""u8.ToArray());
        using var responseBody = new MemoryStream();
        ctx.Request.Body = requestBody;
        ctx.Response.Body = responseBody;
        ctx.Items["PaRuXOwner"] = principal;
        ctx.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask,
            RoutePatternFactory.Parse(ExternalModelImportRoute.Path), 0, EndpointMetadataCollection.Empty, "synthetic"));
        var entries = new List<(string Action, string Actor, string Detail)>();

        await CorporateAuditMiddleware.InvokeAsync(ctx, async c =>
        {
            c.Response.StatusCode = status;
            await c.Response.WriteAsync("fixture-private-result");
        }, (eventName, actor, detail) => entries.Add((eventName, actor, detail)));

        Assert.Equal(status, ctx.Response.StatusCode);
        Assert.Equal(0, requestBody.Position);
        Assert.True(responseBody.Length > 0);
        var entry = Assert.Single(entries);
        Assert.Equal(("http.model.library.import_external.request", CorporateAuditMiddleware.Actor(principal), outcome), entry);
        Assert.Equal(AuditHistoryCategory.Models, AuditHistoryCategoryClassifier.Classify(entry.Action));
        Assert.DoesNotContain("fixture-private", entry.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("GET", "/api/v1/models/library/external")]
    [InlineData("GET", "/api/v1/models/library/external/stores")]
    [InlineData("GET", ExternalModelImportRoute.Path)]
    [InlineData("POST", ExternalModelImportRoute.Path + "/preview")]
    public void Read_only_or_unreviewed_routes_are_not_audited(string method, string route) =>
        Assert.Null(CorporateAuditMiddleware.ActionFor(method, route));
}
