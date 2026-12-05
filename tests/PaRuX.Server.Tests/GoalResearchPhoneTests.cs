using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text;
using PaRuX.Contracts;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchPhoneTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("parux-research-phone-").FullName;
    private static readonly string First = Guid.NewGuid().ToString("N");
    private static readonly string Second = Guid.NewGuid().ToString("N");
    private GoalResearchApprovalStore Approvals => new(Path.Combine(_root, "approvals"));
    private GoalResearchScheduleStore Schedules => new(Approvals, Path.Combine(_root, "schedules"), TimeProvider.System);

    private string Approve(int interval = 60) => Approvals.Approve(
        new(new("public search", ["one.example.com"], 4), interval, true)).Revision;

    [Fact]
    public void Phone_grant_is_revision_and_device_specific_and_does_not_activate_the_schedule()
    {
        string selected = Approve(), other = Approve(120);
        Assert.Empty(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, First, true));
        Assert.False(Schedules.SetPhoneGrant(selected, First, default).Enabled);
        Assert.Equal(selected, Assert.Single(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, First, true)).Schedule.Approval.Revision);
        Assert.Empty(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, Second, true));
        Assert.Null(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, other, First, true));
        Assert.Null(GoalResearchScheduleView.SetEnabledFromPhone(Approvals, Schedules, selected, Second, new(true, true), default));
        Assert.False(Schedules.Read(selected)!.Enabled);
        Schedules.SetPhoneGrant(selected, Second, default);
        Assert.Null(GoalResearchScheduleView.SetEnabledFromPhone(Approvals, Schedules, selected, First, new(true, true), default));
        Assert.True(GoalResearchScheduleView.SetEnabledFromPhone(Approvals, Schedules, selected, Second, new(true, true), default)!.Overview.Schedule.Enabled);
        Schedules.SetPhoneGrant(selected, null, default);
        Assert.Null(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, selected, Second, true));
        Assert.True(Schedules.Read(selected)!.Enabled); // Removing phone access is not a schedule pause.
    }

    [Fact]
    public void Cancelled_phone_mutation_preserves_the_persisted_schedule()
    {
        string selected = Approve();
        Schedules.SetPhoneGrant(selected, First, default);
        Assert.Throws<OperationCanceledException>(() => Schedules.SetEnabledFromPhone(selected, First, true, new CancellationToken(true)));
        Assert.False(Schedules.Read(selected)!.Enabled);
    }

    [Fact]
    public void Paired_policy_exposes_only_narrow_mobile_paths_not_desktop_control()
    {
        const string mobile = GoalResearchEndpoints.MobileSchedules;
        const string owner = "/api/v1/workflows/goal-research/schedules/";
        string revision = Approve();
        Assert.True(PairedDeviceEndpointPolicy.IsAllowed("GET", mobile));
        Assert.True(PairedDeviceEndpointPolicy.IsAllowed("GET", mobile + "/" + revision));
        Assert.True(PairedDeviceEndpointPolicy.IsAllowed("PUT", mobile + "/" + revision));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("PUT", mobile));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", mobile + "/" + revision));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", owner + revision + "/phone"));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("PUT", owner + revision + "/phone"));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("PUT", owner + revision));
    }

    [Fact]
    public async Task Endpoint_permissions_depend_on_exact_live_device_and_viewer_or_operator_role()
    {
        string revision = Approve();
        var remote = new RemoteAccessService(Path.Combine(_root, "remote.json"), () => DateTime.UtcNow, _ => false, () => "");
        var granted = remote.IssueDevice("Phone one", null).DeviceId;
        var other = remote.IssueDevice("Phone two", null).DeviceId;
        string ownerId = "device:" + granted;
        var roles = new PrincipalRoleStore(Path.Combine(_root, "roles.json"), false);
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Approvals);
        builder.Services.AddSingleton(Schedules);
        builder.Services.AddSingleton(remote);
        builder.Services.AddSingleton(roles);
        await using var app = builder.Build();
        app.MapGoalResearchPhones();
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToArray();
        const string mobile = GoalResearchEndpoints.MobileSchedules + "/{revision}";
        const string grantPath = "/api/v1/workflows/goal-research/schedules/{revision}/phone";
        const string enable = """{"enabled":true,"confirmEnable":true}""";
        var share = System.Text.Json.JsonSerializer.Serialize(new { deviceId = granted, confirmChange = true });
        Assert.Equal(403, (await Invoke("PUT", grantPath, ownerId, share)).Status);
        Assert.Equal(404, (await Invoke("GET", mobile, ownerId)).Status);
        Assert.Equal(200, (await Invoke("PUT", grantPath, "desktop", share)).Status);
        Assert.Equal(404, (await Invoke("GET", mobile, "device:" + other)).Status);
        Assert.Equal(403, (await Invoke("GET", mobile, "web:known")).Status);
        Assert.Null(roles.Set(ownerId, PrincipalRoles.Viewer));
        var viewer = await Invoke("GET", mobile, ownerId);
        Assert.Equal(200, viewer.Status);
        using (var json = System.Text.Json.JsonDocument.Parse(viewer.Body))
            Assert.False(json.RootElement.GetProperty("overview").GetProperty("canChangeSchedule").GetBoolean());
        Assert.DoesNotContain(granted, viewer.Body);
        Assert.Equal(403, (await Invoke("PUT", mobile, ownerId, enable)).Status);
        Assert.False(Schedules.Read(revision)!.Enabled);
        Assert.Null(roles.Set(ownerId, PrincipalRoles.Operator));
        Assert.Equal(200, (await Invoke("PUT", mobile, ownerId, enable)).Status);
        Assert.True(Schedules.Read(revision)!.Enabled);
        Assert.True(remote.Revoke(granted));
        Assert.Equal(403, (await Invoke("GET", mobile, ownerId)).Status);

        async Task<(int Status, string Body)> Invoke(string method, string path, string principal, string? json = null)
        {
            var endpoint = routes.Single(route => route.RoutePattern.RawText == path
                && route.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method));
            using var scope = app.Services.CreateScope();
            var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            ctx.Connection.RemoteIpAddress = principal == "desktop" ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
            ctx.Items["PaRuXOwner"] = principal;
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
            if (path == mobile || ctx.Response.StatusCode == 200)
                Assert.Equal("no-store", ctx.Response.Headers.CacheControl.ToString());
            return (ctx.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()));
        }
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature { public bool CanHaveBody => true; }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
