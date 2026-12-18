using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateIndexRunAuditTests
{
    [Theory]
    [InlineData("pause-run", "pause", 204, "success http=204")]
    [InlineData("resume-run", "resume", 409, "rejected http=409")]
    [InlineData("cancel-run", "cancel", 204, "success http=204")]
    public async Task Records_fixed_index_control_outcome_without_source_or_revision(string route, string action, int status, string outcome)
    {
        const string prefix = "/api/v1/knowledge/sources/";
        var context = new DefaultHttpContext();
        context.Items["PaRuXOwner"] = "desktop";
        context.Request.Method = "POST";
        context.Request.Path = prefix + "private-source/" + route;
        context.Request.QueryString = new("?revision=private-revision");
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask,
            RoutePatternFactory.Parse(prefix + "{id}/" + route), 0, EndpointMetadataCollection.Empty, "synthetic"));
        var entries = new List<(string Action, string Actor, string Detail)>();
        await CorporateAuditMiddleware.InvokeAsync(context, c =>
        {
            c.Response.StatusCode = status;
            return Task.CompletedTask;
        }, (a, who, detail) => entries.Add((a, who, detail)));
        var entry = Assert.Single(entries);
        Assert.Equal(("http.knowledge.index." + action, CorporateAuditMiddleware.Actor("desktop"), outcome), entry);
        Assert.Equal(AuditHistoryCategoryClassifier.Classify("http.knowledge.index"), AuditHistoryCategoryClassifier.Classify(entry.Action));
        Assert.DoesNotContain("private", entry.ToString());
    }
}
