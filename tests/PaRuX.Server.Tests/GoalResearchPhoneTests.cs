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
    public void Malformed_sibling_does_not_hide_healthy_phone_schedule_or_expose_other_grants()
    {
        string healthy = Approve(), malformed = Approve(120), healthyOther = Approve(180);
        Schedules.SetPhoneGrant(healthy, First, default);
        Schedules.SetPhoneGrant(malformed, Second, default);
        Schedules.SetPhoneGrant(healthyOther, Second, default);
        Schedules.SetEnabled(healthy, true);
        var clean = Assert.Single(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, First, true));
        string path = Path.Combine(_root, "schedules", malformed + ".json");
        const string broken = "{ malformed private schedule";
        File.WriteAllText(path, broken);

        var first = Assert.Single(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, First, true));
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(clean), System.Text.Json.JsonSerializer.Serialize(first));
        Assert.Equal(healthy, first.Schedule.Approval.Revision);
        Assert.True(first.CanChangeSchedule);
        var other = Assert.Single(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, Second, false));
        Assert.Equal(healthyOther, other.Schedule.Approval.Revision);
        Assert.False(other.CanChangeSchedule);
        Assert.Empty(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, Guid.NewGuid().ToString("N"), true));

        Assert.False(GoalResearchScheduleView.SetEnabledFromPhone(Approvals, Schedules,
            healthy, First, new(false, false), default)!.Overview.Schedule.Enabled);
        Assert.Throws<InvalidOperationException>(() =>
            GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, malformed, Second, true));
        Assert.Equal(broken, File.ReadAllText(path));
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
        Assert.True(PairedDeviceEndpointPolicy.IsAllowed("POST", mobile + "/" + revision + "/stop"));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", owner + revision + "/stop"));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", owner + revision + "/phone"));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("PUT", owner + revision + "/phone"));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("PUT", owner + revision));
        Assert.False(PaRuX.Server.Tunnel.TunnelEndpointPolicy.IsAllowed("POST", GoalResearchEndpoints.MobileProposals));
        Assert.False(PaRuX.Server.Tunnel.TunnelEndpointPolicy.IsAllowed("POST", GoalResearchEndpoints.MobileProposals.ToUpperInvariant() + "/"));
        Assert.True(PaRuX.Server.Tunnel.TunnelEndpointPolicy.IsAllowed("GET", "/api/v2/mobile/research-schedules"));
        Assert.True(PairedDeviceEndpointPolicy.IsAllowed("POST", GoalResearchEndpoints.MobileProposals));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", GoalResearchEndpoints.MobileProposals));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("POST", GoalResearchEndpoints.DesktopProposals + "/" + revision + "/review"));
        Assert.False(PairedDeviceEndpointPolicy.IsAllowed("GET", GoalResearchEndpoints.DesktopProposals));
    }

    [Fact]
    public void A_phone_can_request_stop_only_while_its_exact_grant_is_current()
    {
        var revision = Approve();
        var clock = new TestClock();
        var store = new GoalResearchScheduleStore(Approvals, Path.Combine(_root, "schedules"), clock);
        store.SetPhoneGrant(revision, First, default);
        store.SetEnabled(revision, true);
        clock.Now = clock.Now.AddHours(1);
        using var run = store.TryClaim(revision)!;
        Assert.False(store.RequestRunStop(revision, run.Claim.RunId, Second, default));
        store.SetPhoneGrant(revision, Second, default);
        Assert.False(store.RequestRunStop(revision, run.Claim.RunId, First, default));
        Assert.False(run.MustStop);
        Assert.True(store.RequestRunStop(revision, run.Claim.RunId, Second, default));
        Assert.True(run.MustStop);
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 05, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Endpoint_permissions_depend_on_exact_live_device_and_viewer_or_operator_role(bool localDraft)
    {
        string revision = !localDraft ? Approve() : Approvals.ApproveDraft(
            new(new("public design research", ["one.example.com"], 4), 60, true),
            new(1, "Private draft goal", 3), true).Revision;
        var remote = new RemoteAccessService(Path.Combine(_root, "remote.json"), () => DateTime.UtcNow, _ => false, () => "");
        var granted = remote.IssueDevice("Phone one", null).DeviceId;
        var other = remote.IssueDevice("Phone two", null).DeviceId;
        string ownerId = "device:" + granted;
        var roles = new PrincipalRoleStore(Path.Combine(_root, "roles.json"), false);
        var clock = new TestClock();
        var schedules = new GoalResearchScheduleStore(Approvals, Path.Combine(_root, "schedules"), clock);
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Approvals);
        builder.Services.AddSingleton(schedules);
        builder.Services.AddSingleton(remote);
        builder.Services.AddSingleton(roles);
        await using var app = builder.Build();
        app.MapGoalResearchPhones();
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToArray();
        const string mobile = GoalResearchEndpoints.MobileSchedules + "/{revision}";
        const string mobileStop = mobile + "/stop";
        const string grantPath = "/api/v1/workflows/goal-research/schedules/{revision}/phone";
        const string enable = """{"enabled":true,"confirmEnable":true}""";
        var share = System.Text.Json.JsonSerializer.Serialize(new { deviceId = granted, confirmChange = true });
        var shareDraft = System.Text.Json.JsonSerializer.Serialize(new { deviceId = granted, confirmChange = true, shareDraft = true });
        Assert.Equal(403, (await Invoke("PUT", grantPath, ownerId, share)).Status);
        Assert.Equal(403, (await Invoke("PUT", grantPath, ownerId, shareDraft)).Status);
        Assert.Equal(404, (await Invoke("GET", mobile, ownerId)).Status);
        Assert.Equal(200, (await Invoke("PUT", grantPath, "desktop", share)).Status);
        Assert.False(schedules.Read(revision)!.ShareDraftWithPhone);
        Assert.Equal(localDraft ? 200 : 400, (await Invoke("PUT", grantPath, "desktop", shareDraft)).Status);
        Assert.Equal(localDraft, schedules.Read(revision)!.ShareDraftWithPhone);
        Assert.Equal(404, (await Invoke("GET", mobile, "device:" + other)).Status);
        Assert.Equal(403, (await Invoke("GET", mobile, "web:known")).Status);
        Assert.Null(roles.Set(ownerId, PrincipalRoles.Viewer));
        var viewer = await Invoke("GET", mobile, ownerId);
        Assert.Equal(200, viewer.Status);
        using (var json = System.Text.Json.JsonDocument.Parse(viewer.Body))
        {
            var overview = json.RootElement.GetProperty("overview");
            Assert.False(overview.GetProperty("canChangeSchedule").GetBoolean());
            Assert.Equal(localDraft, overview.GetProperty("canReadDraft").GetBoolean());
        }
        Assert.DoesNotContain(granted, viewer.Body);
        Assert.Equal(403, (await Invoke("PUT", mobile, ownerId, enable)).Status);
        Assert.False(Schedules.Read(revision)!.Enabled);
        Assert.Null(roles.Set(ownerId, PrincipalRoles.Operator));
        Assert.Equal(200, (await Invoke("PUT", mobile, ownerId, enable)).Status);
        Assert.True(schedules.Read(revision)!.Enabled);
        clock.Now = clock.Now.AddHours(1);
        using var run = schedules.TryClaim(revision, allowLocalDraft: localDraft)!;
        var stop = System.Text.Json.JsonSerializer.Serialize(new { runId = run.Claim.RunId });
        Assert.Equal(404, (await Invoke("POST", mobileStop, "device:" + other, stop)).Status);
        Assert.Null(roles.Set(ownerId, PrincipalRoles.Viewer));
        Assert.Equal(403, (await Invoke("POST", mobileStop, ownerId, stop)).Status);
        Assert.False(run.MustStop);
        Assert.Null(roles.Set(ownerId, PrincipalRoles.Operator));
        Assert.Equal(202, (await Invoke("POST", mobileStop, ownerId, stop)).Status);
        Assert.True(run.MustStop);
        Assert.NotNull(schedules.Read(revision)!.ActiveRun);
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
            if (path == mobile || path == mobileStop || ctx.Response.StatusCode == 200)
                Assert.Equal("no-store", ctx.Response.Headers.CacheControl.ToString());
            return (ctx.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()));
        }
    }

    [Fact]
    public async Task Reviewed_phone_put_is_strict_and_retires_across_grant_changes()
    {
        string revision = Approve();
        var remote = new RemoteAccessService(Path.Combine(_root, "reviewed-remote.json"), () => DateTime.UtcNow, _ => false, () => "");
        string first = remote.IssueDevice("Phone one", null).DeviceId;
        string second = remote.IssueDevice("Phone two", null).DeviceId;
        string owner = "device:" + first;
        var roles = new PrincipalRoleStore(Path.Combine(_root, "reviewed-roles.json"), false);
        var schedules = Schedules;
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Approvals);
        builder.Services.AddSingleton(schedules);
        builder.Services.AddSingleton(remote);
        builder.Services.AddSingleton(roles);
        await using var core = builder.Build();
        core.MapGoalResearchPhones();
        var data = ((IEndpointRouteBuilder)core).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToArray();
        const string mobile = GoalResearchEndpoints.MobileSchedules + "/{revision}";
        var web = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        var granted = schedules.SetPhoneGrant(revision, first, default);
        var before = new ReviewedGoalResearchScheduleChange(granted.PolicyRevision, false, null, null, false, false, true, true);
        string payload = System.Text.Json.JsonSerializer.Serialize(new { reviewedPolicy = before }, web);

        Assert.Null(roles.Set(owner, PrincipalRoles.Viewer));
        var viewer = await Invoke("GET", mobile);
        Assert.Equal(200, viewer.Status);
        Assert.DoesNotContain("reviewedPolicyVersion", viewer.Body);
        Assert.DoesNotContain("policyRevision", viewer.Body);
        Assert.Equal(403, (await Invoke("PUT", mobile, payload)).Status);

        Assert.Null(roles.Set(owner, PrincipalRoles.Operator));
        var detail = await Invoke("GET", mobile);
        Assert.Equal(200, detail.Status);
        using (var json = System.Text.Json.JsonDocument.Parse(detail.Body))
        {
            Assert.Equal(1, json.RootElement.GetProperty("reviewedPolicyVersion").GetInt32());
            Assert.Equal(granted.PolicyRevision, json.RootElement.GetProperty("policyRevision").GetInt64());
        }
        Assert.DoesNotContain("reviewedPolicyVersion", (await Invoke("GET", GoalResearchEndpoints.MobileSchedules)).Body);
        foreach (string malformed in new[]
        {
            payload.Insert(1, "\"enabled\":true,"),
            payload.Replace("reviewedPolicy", "ReviewedPolicy"),
            payload.Replace($"\"observedPolicyRevision\":{granted.PolicyRevision}",
                $"\"observedPolicyRevision\":\"{granted.PolicyRevision}\""),
            payload.Replace("\"activeRunId\":null,", ""),
            payload.Replace("\"enabled\":true", "\"enabled\":false,\"enabled\":true"),
            payload.Insert(1, "\"reviewedPolicy\":null,"),
            payload.Replace("\"waitingToResume\":false", "\"waitingToResume\":true"),
            payload.Insert(1, new string(' ', 641))
        })
            Assert.Equal(400, (await Invoke("PUT", mobile, malformed)).Status);
        Assert.Equal(granted, schedules.Read(revision));
        Assert.Equal(granted, schedules.SetPhoneGrant(revision, first, default)); // no change keeps the review.

        schedules.SetPhoneGrant(revision, second, default);
        Assert.Equal(404, (await Invoke("PUT", mobile, payload)).Status);
        var regranted = schedules.SetPhoneGrant(revision, first, default);
        Assert.Equal(granted.PolicyRevision + 2, regranted.PolicyRevision);
        Assert.Equal(regranted.NextDueUtc, granted.NextDueUtc);
        var stale = await Receipt(payload, before);
        Assert.Equal("review-changed", stale.Outcome);
        Assert.False(schedules.Read(revision)!.Enabled);

        var current = before with { ObservedPolicyRevision = regranted.PolicyRevision };
        string active = System.Text.Json.JsonSerializer.Serialize(new { reviewedPolicy = current }, web);
        Assert.Equal("applied", (await Receipt(active, current)).Outcome);
        Assert.True(schedules.Read(revision)!.Enabled);
        Assert.Null(schedules.Read(revision)!.ActiveRun);
        var pending = schedules.Read(revision)!;
        var noChange = current with { ObservedPolicyRevision = pending.PolicyRevision, ObservedEnabled = true };
        Assert.Equal("no-change", (await Receipt(
            System.Text.Json.JsonSerializer.Serialize(new { reviewedPolicy = noChange }, web), noChange)).Outcome);
        Assert.Equal(pending.NextDueUtc, schedules.Read(revision)!.NextDueUtc);
        Assert.Equal(pending.PolicyRevision, schedules.Read(revision)!.PolicyRevision);

        // A conventional legacy request has not negotiated the new receipt.
        var legacy = await Invoke("PUT", mobile, """{"Enabled":false,"ConfirmEnable":false}""");
        Assert.Equal(200, legacy.Status);
        Assert.Contains("overview", legacy.Body);
        Assert.False(schedules.Read(revision)!.Enabled);

        // Distinguish cancellation from a refused or applied transition.
        Assert.Throws<OperationCanceledException>(() => schedules.SetEnabledFromPhoneReviewed(
            revision, first, current, new CancellationToken(true)));
        Assert.False(schedules.Read(revision)!.Enabled);

        async Task<ReviewedGoalResearchScheduleReceipt> Receipt(string body, ReviewedGoalResearchScheduleChange change)
        {
            var response = await Invoke("PUT", mobile, body);
            Assert.Equal(200, response.Status);
            Assert.InRange(Encoding.UTF8.GetByteCount(response.Body), 1, ReviewedGoalResearchScheduleReceipt.MaximumResponseBytes);
            var receipt = System.Text.Json.JsonSerializer.Deserialize<ReviewedGoalResearchScheduleReceipt>(response.Body, web)!;
            Assert.True(receipt.Matches(revision, change));
            return receipt;
        }

        async Task<(int Status, string Body)> Invoke(string method, string route, string? json = null)
        {
            var endpoint = data.Single(endpoint => endpoint.RoutePattern.RawText == route
                && endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method));
            using var scope = core.Services.CreateScope();
            var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            ctx.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.1");
            ctx.Items["PaRuXOwner"] = owner;
            ctx.Request.Method = method;
            ctx.Request.RouteValues["revision"] = revision;
            using var output = new MemoryStream();
            ctx.Response.Body = output;
            if (json is not null)
            {
                ctx.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
                ctx.Request.ContentType = "application/json";
                ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
                ctx.Request.ContentLength = ctx.Request.Body.Length;
            }
            await endpoint.RequestDelegate!(ctx);
            Assert.Equal("no-store", ctx.Response.Headers.CacheControl.ToString());
            return (ctx.Response.StatusCode, Encoding.UTF8.GetString(output.ToArray()));
        }
    }

    [Fact]
    public void Grant_policy_revision_overflow_does_not_change_the_grant_or_cadence()
    {
        string revision = Approve();
        var store = Schedules;
        store.SetPhoneGrant(revision, First, default);
        store.SetEnabled(revision, true);
        string path = Path.Combine(_root, "schedules", revision + ".json");
        var persisted = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        persisted["PolicyRevision"] = long.MaxValue;
        File.WriteAllText(path, persisted.ToJsonString());
        var before = store.Read(revision)!;
        Assert.Equal(before, store.SetPhoneGrant(revision, First, default));
        Assert.Throws<InvalidOperationException>(() => store.SetPhoneGrant(revision, Second, default));
        Assert.Equal(before, store.Read(revision));
    }

    [Fact]
    public async Task Only_paired_operator_can_submit_and_only_desktop_owner_can_read_or_approve_proposal()
    {
        var remote = new RemoteAccessService(Path.Combine(_root, "remote.json"), () => DateTime.UtcNow, _ => false, () => "");
        string device = remote.IssueDevice("Proposal phone", null).DeviceId;
        string principal = "device:" + device;
        var roles = new PrincipalRoleStore(Path.Combine(_root, "roles.json"), false);
        var inbox = new GoalResearchProposalStore(Path.Combine(_root, "proposals"), new TestClock());
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(Approvals);
        builder.Services.AddSingleton(remote);
        builder.Services.AddSingleton(roles);
        builder.Services.AddSingleton(inbox);
        await using var app = builder.Build();
        app.MapGoalResearchProposals();
        var routes = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>().ToArray();
        const string mobile = GoalResearchEndpoints.MobileProposals;
        const string desktop = GoalResearchEndpoints.DesktopProposals;
        const string review = desktop + "/{proposalId}/review";
        string request = System.Text.Json.JsonSerializer.Serialize(new
        {
            requestId = Guid.NewGuid(),
            scope = new { searchPhrase = "public search", approvedHosts = new[] { "one.example.com" }, maxPages = 4 },
            intervalMinutes = 60, privateGoal = "Private goal about design.", maximumIdeas = 3
        });
        Assert.Null(roles.Set(principal, PrincipalRoles.Viewer));
        Assert.Equal(403, (await Invoke("POST", mobile, principal, request)).Status);
        Assert.Equal(403, (await Invoke("POST", mobile, "desktop", request)).Status);
        Assert.Null(roles.Set(principal, PrincipalRoles.Operator));
        var proposed = await Invoke("POST", mobile, principal, request);
        Assert.Equal(202, proposed.Status);
        Assert.DoesNotContain("Private goal", proposed.Body);
        Assert.Empty(Approvals.ListRevisions());
        string id = Assert.Single(inbox.ListForOwner()).ProposalId;
        Assert.Equal(403, (await Invoke("GET", desktop, principal)).Status);
        Assert.Equal(200, (await Invoke("GET", desktop, "desktop")).Status);
        const string decision = """{"approve":true,"confirmReview":true}""";
        Assert.Equal(403, (await Invoke("POST", review, principal, decision, id)).Status);
        Assert.Equal(200, (await Invoke("POST", review, "desktop", decision, id)).Status);
        Assert.Empty(Schedules.ListRevisions());

        async Task<(int Status, string Body)> Invoke(string method, string path, string owner, string? json = null, string? id = null)
        {
            var endpoint = routes.Single(route => route.RoutePattern.RawText == path
                && route.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Contains(method));
            using var scope = app.Services.CreateScope();
            var ctx = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            ctx.Connection.RemoteIpAddress = owner == "desktop" ? IPAddress.Loopback : IPAddress.Parse("192.0.2.1");
            ctx.Items["PaRuXOwner"] = owner;
            ctx.Request.Method = method;
            ctx.Request.RouteValues["proposalId"] = id;
            using var response = new MemoryStream();
            ctx.Response.Body = response;
            if (json is not null)
            {
                ctx.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
                ctx.Request.ContentType = "application/json";
                ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));
            }
            await endpoint.RequestDelegate!(ctx);
            return (ctx.Response.StatusCode, Encoding.UTF8.GetString(response.ToArray()));
        }
    }

    private sealed class HasBody : IHttpRequestBodyDetectionFeature { public bool CanHaveBody => true; }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
