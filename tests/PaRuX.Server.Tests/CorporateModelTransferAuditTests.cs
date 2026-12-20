using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CorporateModelTransferAuditTests
{
    [Theory]
    [InlineData("POST", "/api/v1/models/downloads", "start", 200, "success http=200")]
    [InlineData("POST", "/api/v1/models/downloads/verified-gguf", "start_verified", 409, "rejected http=409")]
    [InlineData("POST", "/api/v1/models/download-plan/start", "plan_start", 200, "success http=200")]
    [InlineData("POST", "/api/v1/models/download-plan/start-verified", "plan_start_verified", 400, "rejected http=400")]
    [InlineData("POST", "/api/v1/models/download-plan/start-publisher-pinned", "plan_start_publisher_pinned", 403, "denied http=403")]
    [InlineData("POST", "/api/v1/models/downloads/{id}/pause", "pause", 204, "success http=204")]
    [InlineData("POST", "/api/v1/models/downloads/{id}/cancel", "cancel", 404, "rejected http=404")]
    [InlineData("DELETE", "/api/v1/models/downloads/{id}", "remove", 204, "success http=204")]
    [InlineData("PUT", "/api/v1/models/download-credentials", "credential_set", 400, "rejected http=400")]
    [InlineData("DELETE", "/api/v1/models/download-credentials", "credential_clear", 204, "success http=204")]
    [InlineData("PUT", "/api/v1/models/download-settings", "settings", 204, "success http=204")]
    public Task Managed_model_transfer_controls_record_only_the_http_outcome(
        string method, string template, string action, int status, string outcome) =>
        AssertRedactedOutcome(method, template, action, status, outcome, "device:transfer-audit-fixture");

    [Theory]
    [InlineData("desktop", 200, "success http=200")]
    [InlineData("desktop", 409, "rejected http=409")]
    [InlineData("device:transfer-audit-fixture", 403, "denied http=403")]
    public Task Exact_reviewed_start_records_the_http_outcome(
        string principal, int status, string outcome) =>
        AssertRedactedOutcome("POST", "/api/v1/models/download-plan/start-exact-reviewed",
            "plan_start_exact_reviewed", status, outcome, principal);

    private static async Task AssertRedactedOutcome(
        string method, string template, string action, int status, string outcome, string principal)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = method;
        ctx.Request.Path = "/private-actual-path";
        ctx.Request.QueryString = new QueryString("?publisher=private-repository");
        ctx.Request.RouteValues["id"] = "private-job";
        using var requestBody = new MemoryStream(Encoding.UTF8.GetBytes("""{"file":"private-model","sample":"opaque-value"}"""));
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
            return status == 204 ? Task.CompletedTask : c.Response.WriteAsync("private transfer result");
        }, (eventName, actor, detail) => entries.Add((eventName, actor, detail)));

        Assert.Equal(("http.model.transfer." + action + ".request", CorporateAuditMiddleware.Actor(principal), outcome),
            Assert.Single(entries));
        Assert.Equal(0, requestBody.Position);
        Assert.Equal(AuditHistoryCategory.Models, AuditHistoryCategoryClassifier.Classify(entries[0].Action));
    }

    [Theory]
    [InlineData("GET", "/api/v1/models/download-plan")]
    [InlineData("GET", "/api/v1/models/download-plan/exact-review")]
    [InlineData("POST", "/api/v1/models/download-plan/exact-review")]
    [InlineData("GET", "/api/v1/models/downloads")]
    [InlineData("GET", "/api/v1/models/downloads/{id}")]
    [InlineData("GET", "/api/v1/models/download-credentials")]
    [InlineData("GET", "/api/v1/models/download-settings")]
    [InlineData("POST", "/api/v1/models/downloads/{id}/resume")]
    public void Transfer_reads_and_unreviewed_routes_are_not_audited(string method, string route) =>
        Assert.Null(CorporateAuditMiddleware.ActionFor(method, route));
}
