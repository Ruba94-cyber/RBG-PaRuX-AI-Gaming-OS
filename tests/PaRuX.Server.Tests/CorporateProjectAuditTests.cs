using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateProjectAuditTests
{
    private const string Projects = "/api/v1/projects";
    private const string DesktopProject = Projects + "/desktop";
    private const string ProjectTasks = Projects + "/{projectId}/tasks";

    [Theory]
    [InlineData("POST", Projects, "device:fixture-private", 200, "create", "success http=200")]
    [InlineData("POST", DesktopProject, "desktop", 200, "create_desktop", "success http=200")]
    [InlineData("POST", DesktopProject, "device:fixture-private", 403, "create_desktop", "denied http=403")]
    [InlineData("POST", ProjectTasks, "device:fixture-private", 200, "attach_task", "success http=200")]
    [InlineData("POST", ProjectTasks, "desktop", 400, "attach_task", "rejected http=400")]
    [InlineData("GET", Projects, "desktop", 200, null, null)]
    [InlineData("GET", Projects + "/{projectId}", "desktop", 200, null, null)]
    [InlineData("POST", ProjectTasks + "/{taskId}", "desktop", 404, null, null)]
    [InlineData("POST", Projects, null, 401, null, null)]
    public async Task Records_only_fixed_project_mutation_outcomes(
        string method, string route, string? principal, int status, string? action, string? outcome)
    {
        var context = new DefaultHttpContext();
        if (principal is not null) context.Items["PaRuXOwner"] = principal;
        context.Request.Method = method;
        context.Request.Path = route.Replace("{projectId}", "fixture-private-project")
            .Replace("{taskId}", "fixture-private-task");
        context.Request.RouteValues["projectId"] = "fixture-private-project";
        context.Request.QueryString = new("?q=fixture-private-query");
        using var requestBody = new MemoryStream(
            """{"goal":"fixture-private-goal","workspaceRoot":"fixture-private-root","taskId":"fixture-private-task"}"""u8.ToArray());
        context.Request.Body = requestBody;
        using var responseBody = new MemoryStream();
        context.Response.Body = responseBody;
        var entries = new List<(string Action, string Actor, string Detail)>();
        context.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask,
            RoutePatternFactory.Parse(route), 0, EndpointMetadataCollection.Empty, "synthetic"));

        await CorporateAuditMiddleware.InvokeAsync(context, async c =>
        {
            c.Response.StatusCode = status;
            await c.Response.WriteAsync("fixture-private-result");
        }, (eventName, actor, detail) => entries.Add((eventName, actor, detail)));

        Assert.Equal(status, context.Response.StatusCode);
        Assert.Equal(0L, requestBody.Position);
        Assert.True(responseBody.Length > 0);
        if (action is null)
        {
            Assert.Empty(entries);
            return;
        }
        var entry = Assert.Single(entries);
        Assert.Equal("http.automation.project." + action + ".request", entry.Action);
        Assert.Equal(CorporateAuditMiddleware.Actor(principal!), entry.Actor);
        Assert.Equal(outcome, entry.Detail);
        Assert.Equal(AuditHistoryCategory.Automation, AuditHistoryCategoryClassifier.Classify(entry.Action));
        Assert.DoesNotContain("fixture-private", entry.ToString(), StringComparison.Ordinal);
    }
}
