using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using System.Net;
using System.Text;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchScheduleViewTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed class HasBody : IHttpRequestBodyDetectionFeature { public bool CanHaveBody => true; }

    private readonly string _root = Directory.CreateTempSubdirectory("parux-goal-owner-view-").FullName;
    private readonly Clock _clock = new();
    private GoalResearchApprovalStore Approvals => new(Path.Combine(_root, "approvals"));
    private GoalResearchScheduleStore Schedules => new(Approvals, Path.Combine(_root, "schedules"), _clock);
    private string Approve(int interval = 60) => Approvals.Approve(
        new(new("public design research", ["one.example.com"], 4), interval, true)).Revision;

    [Fact]
    public void List_includes_saved_inactive_approvals_and_enabling_needs_exact_revision_and_confirmation()
    {
        string one = Approve(), two = Approve(120);
        var list = GoalResearchScheduleView.List(Approvals, Schedules);
        Assert.Equal(2, list.Count);
        Assert.All(list, entry => Assert.False(entry.Enabled));
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            GoalResearchScheduleView.SetEnabled(Approvals, Schedules, one, new(null, false)));
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            GoalResearchScheduleView.SetEnabled(Approvals, Schedules, one, new(true, false)));
        Assert.Null(GoalResearchScheduleView.SetEnabled(Approvals, Schedules, new string('f', 64), new(true, true)));
        Assert.Null(Schedules.Read(one));
        var enabled = GoalResearchScheduleView.SetEnabled(Approvals, Schedules, one, new(true, true))!;
        Assert.True(enabled.Overview.Enabled);
        Assert.Equal(_clock.Now.AddHours(1), enabled.Overview.NextDueUtc);
        Assert.Null(Schedules.Read(two));
    }

    [Fact]
    public void Pause_reports_active_collection_until_terminal_and_details_identify_saved_observation()
    {
        string revision = Approve();
        Schedules.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Schedules.TryClaim(revision)!;
        var paused = GoalResearchScheduleView.SetEnabled(Approvals, Schedules, revision, new(false, false))!;
        Assert.False(paused.Overview.Enabled);
        Assert.True(paused.Overview.Running);
        Assert.Null(paused.LastCollection);
        Assert.True(run.TrySaveCollection(new([new("https://one.example.com/article", "Source", "Evidence", false, _clock.Now)], 1, 0, 0, 0)));
        var details = GoalResearchScheduleView.Read(Approvals, Schedules, revision)!;
        Assert.False(details.Overview.Enabled);
        Assert.False(details.Overview.Running);
        Assert.Equal("collected", details.Overview.LastOutcome);
        Assert.Equal(run.Claim.RunId, details.LastCollection!.RunId);
        Assert.Equal("Evidence", Assert.Single(details.LastCollection.Result.Pages).Excerpt);
    }

    [Fact]
    public async Task Schedule_routes_require_a_desktop_owner_and_only_exact_explicit_confirmation_can_activate()
    {
        string revision = Approve();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Approvals);
        builder.Services.AddSingleton(Schedules);
        builder.Services.AddSingleton<WebSearchService>();
        builder.Services.AddSingleton<InternetSettingsService>();
        // Register dependency metadata for other goal routes without resolving their services.
        builder.Services.AddSingleton<LocalRuntimeService>(_ => throw new InvalidOperationException("Never resolved in schedule routes."));
        await using var app = builder.Build();
        app.MapGoalResearchDiscovery();
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToArray();
        const string listPath = "/api/v1/workflows/goal-research/schedules";
        RouteEndpoint list = Pick("GET", listPath);
        RouteEndpoint details = Pick("GET", listPath + "/{revision}");
        RouteEndpoint update = Pick("PUT", listPath + "/{revision}");
        const string enable = """{"enabled":true,"confirmEnable":true}""";
        foreach (var owner in new[] { "paired-device", "browser", "key", "" })
        {
            Assert.Equal(403, (await Invoke(list, "GET", owner)).Response.StatusCode);
            Assert.Equal(403, (await Invoke(details, "GET", owner)).Response.StatusCode);
            Assert.Equal(403, (await Invoke(update, "PUT", owner, enable)).Response.StatusCode);
        }
        Assert.Equal(403, (await Invoke(update, "PUT", "desktop", enable, IPAddress.Parse("192.0.2.1"))).Response.StatusCode);
        Assert.Equal(400, (await Invoke(update, "PUT", "desktop", """{"enabled":true}""")).Response.StatusCode);
        Assert.Null(Schedules.Read(revision));
        var listed = await Invoke(list, "GET", "desktop");
        Assert.Equal(200, listed.Response.StatusCode);
        Assert.Equal("no-store", listed.Response.Headers.CacheControl.ToString());
        var changed = await Invoke(update, "PUT", "desktop", enable);
        Assert.Equal(200, changed.Response.StatusCode);
        Assert.Equal("no-store", changed.Response.Headers.CacheControl.ToString());
        Assert.True(Schedules.Read(revision)!.Enabled);

        RouteEndpoint Pick(string method, string path) => routes.Single(route => route.RoutePattern.RawText == path
            && route.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method));

        async Task<DefaultHttpContext> Invoke(RouteEndpoint endpoint, string method, string owner, string? json = null, IPAddress? from = null)
        {
            using var scope = app.Services.CreateScope();
            var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            ctx.Connection.RemoteIpAddress = from ?? IPAddress.Loopback;
            ctx.Items["PaRuXOwner"] = owner;
            ctx.Request.Method = method;
            ctx.Request.RouteValues["revision"] = revision;
            using var response = new MemoryStream();
            ctx.Response.Body = response;
            if (json is not null)
            {
                ctx.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
                ctx.Request.ContentType = "application/json";
                ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
            }
            await endpoint.RequestDelegate!(ctx);
            return ctx;
        }
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
