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
    public void SharedPhoneReceivesDraftOnlyLabelWithoutStructuredSocialPayloadOrNewPermissions()
    {
        const string quote = "The museum tested lightweight replica mounts.";
        var approval = Approvals.ApproveDraft(new(new("public design research", ["one.example.com"], 4), 60, true),
            new(1, "Create a private post draft.", 2, OutputFormat: ApproveGoalResearchDraftRequest.SocialPostFormat), true);
        string revision = approval.Revision;
        string device = Guid.NewGuid().ToString("N");
        Schedules.SetPhoneGrant(revision, device, default);
        Schedules.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Schedules.TryClaim(revision, allowLocalDraft: true)!;
        var source = new GoalResearchPage("https://one.example.com/article", "Source", quote, false, _clock.Now);
        var post = new GoalResearchSocialPostView("Compare two mounts", "Try a small removable mount", "What would you test?");
        var draft = new GoalResearchDraft([new(1, quote)],
            [new($"{post.Hook}\n{post.Body}\n{post.CallToAction}", "Demand is unknown.", [1], SocialPost: post)],
            "extract.gguf", "draft.gguf", false, false);
        Assert.True(run.TrySaveDraft(new([source], 1, 0, 0, 0), new(GoalResearchDraftOutcome.Ready, draft), default));

        var hidden = GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, device, false)!;
        Assert.Null(hidden.LastDraft);
        Assert.Equal("draft_finished", hidden.Overview.Schedule.LastOutcome);
        Assert.Equal("draft_finished", Assert.Single(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, device, false)).Schedule.LastOutcome);
        Schedules.SetPhoneGrant(revision, device, default, shareDraft: true);
        var mobile = GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, device, false)!;
        Assert.False(mobile.Overview.CanChangeSchedule);
        Assert.Equal("draft_ready", mobile.Overview.Schedule.LastOutcome);
        Assert.Equal("draft_ready", Assert.Single(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, device, false)).Schedule.LastOutcome);
        Assert.True(mobile.LastDraft!.SocialDraftOnly);
        Assert.Null(Assert.Single(mobile.LastDraft.Ideas!).SocialPost);
        Assert.Null(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, Guid.NewGuid().ToString("N"), false));
    }

    [Fact]
    public void A_settled_run_without_a_draft_does_not_claim_readiness_on_the_phone()
    {
        var approval = Approvals.ApproveDraft(new(new("public design research", ["one.example.com"], 4), 60, true),
            new(1, "Create a private draft.", 2), true);
        string revision = approval.Revision;
        string device = Guid.NewGuid().ToString("N");
        Schedules.SetPhoneGrant(revision, device, default, shareDraft: true);
        Schedules.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Schedules.TryClaim(revision, allowLocalDraft: true)!;
        Assert.True(run.TrySaveDraft(new([], 1, 0, 0, 1), new(GoalResearchDraftOutcome.NoEvidence, null), default));

        var detail = GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, device, false)!;
        Assert.Equal("failed", detail.Overview.Schedule.LastOutcome);
        Assert.Equal(run.Claim.RunId, detail.Overview.Schedule.LastSettledRunId);
        Assert.Equal("no_evidence", detail.LastDraft!.Outcome);
        Assert.Equal("failed", Assert.Single(GoalResearchScheduleView.ListForPhone(Approvals, Schedules, device, false)).Schedule.LastOutcome);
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
    public void Owner_sees_saved_progress_for_the_active_run_without_sharing_checkpoint_data()
    {
        string revision = Approvals.ApproveDraft(new(new("public design research", ["one.example.com"], 4), 60, true),
            new(1, "Propose a 3D printable desk stand.", 2), true).Revision;
        string device = Guid.NewGuid().ToString("N");
        Schedules.SetPhoneGrant(revision, device, default, shareDraft: true);
        Schedules.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Schedules.TryClaim(revision, allowLocalDraft: true)!;
        GoalResearchScheduleDetails Owner() => GoalResearchScheduleView.Read(Approvals, Schedules, revision)!;
        Assert.True(Owner().Overview.Running);
        Assert.Null(Owner().Overview.LastCompletedCheckpoint);

        const string quote = "A compact stand was tested on a desk.";
        var page = new GoalResearchPage("https://one.example.com/article", "Source", quote, false, _clock.Now,
            new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"));
        var batch = new GoalResearchBatchResult([page], 1, 0, 0, 0);
        var draft = new GoalResearchDraft([new(1, quote)], [new("A compact stand.", "Dimensions not confirmed.", [1])],
            "fixture.gguf", "fixture.gguf", false, false, PrintableDesignRequested: true);
        Assert.True(run.TryStageCollection(batch));
        Assert.Equal(GoalResearchCheckpointNames.SourcesSaved, Owner().Overview.LastCompletedCheckpoint);
        Assert.True(run.TryStageExtraction(new(_clock.Now, draft.Evidence, draft.ExtractionModel, false, null)));
        Assert.Equal(GoalResearchCheckpointNames.EvidenceSelected, Owner().Overview.LastCompletedCheckpoint);
        Assert.True(run.TryStagePrintableDraft(draft, _clock.Now));
        Assert.Equal(GoalResearchCheckpointNames.PrintableDraftSaved, Owner().Overview.LastCompletedCheckpoint);
        Assert.Null(Owner().OwnerDraft!.LastDraft);

        var phone = GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, device, false)!;
        Assert.True(phone.Overview.CanReadDraft);
        Assert.Null(phone.Overview.Schedule.LastCompletedCheckpoint);
        Assert.Null(phone.LastDraft);
        Assert.True(run.TrySaveDraft(batch, new(GoalResearchDraftOutcome.Ready, draft), default));
        Assert.Null(Owner().Overview.LastCompletedCheckpoint);
        Assert.Equal("ready", Owner().OwnerDraft!.LastDraft!.Outcome);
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
        RouteEndpoint approveDraft = Pick("POST", "/api/v1/workflows/goal-research/draft-approvals");
        RouteEndpoint reviseDraft = Pick("POST", "/api/v1/workflows/goal-research/draft-revisions");
        const string approveBody = """
            {"scope":{"searchPhrase":"public design research","approvedHosts":["one.example.com"],"maxPages":4},
             "intervalMinutes":60,"confirmStandingScope":true,"privateGoal":"Private exhibition goal","maximumIdeas":2,"confirmLocalDraft":true}
            """;
        const string enable = """{"enabled":true,"confirmEnable":true}""";
        foreach (var owner in new[] { "paired-device", "browser", "key", "" })
        {
            Assert.Equal(403, (await Invoke(list, "GET", owner)).Response.StatusCode);
            Assert.Equal(403, (await Invoke(details, "GET", owner)).Response.StatusCode);
            Assert.Equal(403, (await Invoke(update, "PUT", owner, enable)).Response.StatusCode);
            Assert.Equal(403, (await Invoke(approveDraft, "POST", owner, approveBody)).Response.StatusCode);
            Assert.Equal(403, (await Invoke(reviseDraft, "POST", owner, approveBody)).Response.StatusCode);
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

        Assert.Equal(403, (await Invoke(approveDraft, "POST", "desktop", approveBody, IPAddress.Parse("192.0.2.1"))).Response.StatusCode);
        Assert.Equal(400, (await Invoke(approveDraft, "POST", "desktop",
            approveBody.Replace("\"confirmLocalDraft\":true", "\"confirmLocalDraft\":false"))).Response.StatusCode);
        Assert.Equal(400, (await Invoke(approveDraft, "POST", "desktop",
            approveBody.Replace("\"confirmStandingScope\":true", "\"confirmStandingScope\":false"))).Response.StatusCode);
        var savedDraft = await Invoke(approveDraft, "POST", "desktop", approveBody);
        Assert.Equal(200, savedDraft.Response.StatusCode);
        Assert.Equal("no-store", savedDraft.Response.Headers.CacheControl.ToString());
        string draftRevision = Assert.Single(Approvals.ListRevisions().Where(id => id != revision));
        Assert.False(draftRevision == revision);
        Assert.Equal("Private exhibition goal", Approvals.ReadDraftRecipe(draftRevision)!.PrivateGoal);
        Assert.Null(Schedules.Read(draftRevision));

        string device = Guid.NewGuid().ToString("N");
        Schedules.SetPhoneGrant(draftRevision, device, default, shareDraft: true);
        Schedules.SetEnabled(draftRevision, true);
        string revisedBody = approveBody.Replace("Private exhibition goal", "Private local summary", StringComparison.Ordinal);

        Assert.Equal(403, (await Invoke(reviseDraft, "POST", "desktop", revisedBody, IPAddress.Parse("192.0.2.1"))).Response.StatusCode);
        Assert.Equal(400, (await Invoke(reviseDraft, "POST", "desktop",
            revisedBody.Replace("\"confirmStandingScope\":true", "\"confirmStandingScope\":false"))).Response.StatusCode);
        Assert.Equal(400, (await Invoke(reviseDraft, "POST", "desktop",
            revisedBody.Replace("\"confirmLocalDraft\":true", "\"confirmLocalDraft\":false"))).Response.StatusCode);
        Assert.Equal(409, (await Invoke(reviseDraft, "POST", "desktop", approveBody)).Response.StatusCode);

        // A missing approval must not let the editor rebind an existing schedule or phone grant.
        string receipt = Path.Combine(_root, "approvals", draftRevision + ".json");
        string stagedReceipt = receipt + ".held";
        File.Move(receipt, stagedReceipt);
        try
        {
            Assert.Equal(409, (await Invoke(reviseDraft, "POST", "desktop", approveBody)).Response.StatusCode);
            Assert.False(File.Exists(receipt));
        }
        finally { File.Move(stagedReceipt, receipt, overwrite: false); }
        Assert.Equal(2, Approvals.ListRevisions().Count);

        var revisedDraft = await Invoke(reviseDraft, "POST", "desktop", revisedBody);
        Assert.Equal(200, revisedDraft.Response.StatusCode);
        Assert.Equal("no-store", revisedDraft.Response.Headers.CacheControl.ToString());
        string newRevision = Assert.Single(Approvals.ListRevisions().Where(id => id != revision && id != draftRevision));
        Assert.Equal("Private local summary", Approvals.ReadDraftRecipe(newRevision)!.PrivateGoal);
        Assert.Equal(Approvals.Read(draftRevision)!.Scope.SearchPhrase, Approvals.Read(newRevision)!.Scope.SearchPhrase);
        Assert.Equal(Approvals.Read(draftRevision)!.Scope.ApprovedHosts.AsEnumerable(), Approvals.Read(newRevision)!.Scope.ApprovedHosts);
        Assert.Null(Schedules.Read(newRevision));
        Assert.Null(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, newRevision, device, true));
        Assert.Equal(409, (await Invoke(reviseDraft, "POST", "desktop", revisedBody)).Response.StatusCode);

        Assert.Equal("Private exhibition goal", Approvals.ReadDraftRecipe(draftRevision)!.PrivateGoal);
        Assert.True(Schedules.Read(draftRevision)!.Enabled);
        Assert.True(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, draftRevision, device, true)!.Overview.CanReadDraft);
        Assert.Equal(3, Approvals.ListRevisions().Count);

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

    [Fact]
    public void Citation_count_tracks_distinct_hosts_without_counting_repeated_passages()
    {
        var pages = new GoalResearchPage[]
        {
            new("https://one.example.com/article", "Fixture", "Example", false, _clock.Now),
            new("https://ONE.example.com/other", "Fixture", "Example", false, _clock.Now),
            new("https://two.example.com/article", "Fixture", "Example", false, _clock.Now),
            new("http://three.example.com/article", "Fixture", "Example", false, _clock.Now)
        };
        GoalResearchDraftQuote[] quotes = [new(1, "A"), new(1, "B"), new(2, "C"), new(3, "D"), new(4, "E")];
        Assert.Equal(1, GoalResearchScheduleView.CountCitedHosts([1, 2, 3], quotes, pages));
        Assert.Equal(2, GoalResearchScheduleView.CountCitedHosts([1, 2, 3, 4], quotes, pages));
        Assert.Null(GoalResearchScheduleView.CountCitedHosts([1, 5], quotes, pages));
        Assert.Null(GoalResearchScheduleView.CountCitedHosts([0], quotes, pages));
    }

    [Fact]
    public void Owner_can_review_exact_draft_while_paired_projection_keeps_private_content_on_pc()
    {
        const string privateGoal = "Private exhibition goal.";
        const string quote = "The museum tested lightweight replica mounts.";
        var approval = Approvals.ApproveDraft(new(new("public trends", ["one.example.com"], 4), 60, true),
            new(1, privateGoal, 2), true);
        string revision = approval.Revision;
        string device = Guid.NewGuid().ToString("N");
        Schedules.SetPhoneGrant(revision, device, default);
        Schedules.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Schedules.TryClaim(revision, allowLocalDraft: true)!;
        var source = new GoalResearchPage("https://one.example.com/article", "Source", quote, false, _clock.Now);
        string configurationFingerprint = "ld1-sha256:" + new string('a', 64);
        string verifiedSha = new('c', 64);
        var stageRoute = new GoalResearchStageRouteView("reasoning", "standard", "text-vulkan",
            configurationFingerprint, verifiedSha);
        var observed = new GoalResearchDesignObservation("local_model", "design-observed.gguf", false,
            new("coding", "coding", "text-cuda", configurationFingerprint, verifiedSha));
        var draft = new GoalResearchDraft([new(1, quote)],
            [new("Private generated idea.", "Uncertain popularity.", [1], "idea-1.stl", Design: observed)],
            "extract.gguf", "draft.gguf", false, true, SynthesisRoute: stageRoute);
        var folder = Schedules.ObjectsDirectory(revision);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "idea-1.stl"), "synthetic STL fixture");
        string preview = Path.Combine(folder, "idea-1.png");
        File.WriteAllText(preview, "synthetic preview fixture");
        Assert.True(run.TrySaveDraft(new([source], 1, 0, 0, 0), new(GoalResearchDraftOutcome.Ready, draft), default));

        Assert.True(Assert.Single(GoalResearchScheduleView.List(Approvals, Schedules)).LocalDraft);
        var desk = GoalResearchScheduleView.Read(Approvals, Schedules, revision)!;
        Assert.Equal("draft_ready", desk.Overview.LastOutcome);
        Assert.Equal(privateGoal, desk.OwnerDraft!.PrivateGoal);
        Assert.Equal(desk.LastCollection!.RunId, desk.OwnerDraft.LastDraft!.RunId);
        Assert.Equal(quote, Assert.Single(desk.OwnerDraft.LastDraft.Evidence!).Quote);
        Assert.True(desk.OwnerDraft.LastDraft.SynthesisUsedFallback);
        Assert.Equal(stageRoute, desk.OwnerDraft.LastDraft.SynthesisRoute);
        Assert.Equal(observed, Assert.Single(desk.OwnerDraft.LastDraft.Ideas!).Design);
        Assert.Equal(1, Assert.Single(desk.OwnerDraft.LastDraft.Ideas!).CitedHostCount);
        Assert.Equal(Path.Combine(folder, "idea-1.stl"), Assert.Single(desk.OwnerDraft.LastDraft.Ideas!).StlPath);

        GoalResearchDraftIdeaView RefreshIdea() => Assert.Single(
            GoalResearchScheduleView.Read(Approvals, Schedules, revision)!.OwnerDraft!.LastDraft!.Ideas!);
        File.Delete(preview);
        Assert.Null(RefreshIdea().StlPath);
        Assert.True(RefreshIdea().PrintablePairRecorded);
        Assert.Equal("Private generated idea.", RefreshIdea().Idea);
        File.WriteAllText(preview, string.Empty);
        Assert.Null(RefreshIdea().StlPath);
        File.Delete(preview);
        Directory.CreateDirectory(preview);
        Assert.Null(RefreshIdea().StlPath);
        Directory.Delete(preview);
        File.WriteAllText(preview, "synthetic preview fixture restored");
        Assert.Equal(Path.Combine(folder, "idea-1.stl"), RefreshIdea().StlPath);
        File.Create(Path.Combine(folder, "idea-1.stl")).Dispose();
        Assert.Null(RefreshIdea().StlPath);
        File.WriteAllText(Path.Combine(folder, "idea-1.stl"), "synthetic STL fixture restored");
        Assert.Equal(Path.Combine(folder, "idea-1.stl"), RefreshIdea().StlPath);

        var phone = GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, device, true)!;
        string payload = System.Text.Json.JsonSerializer.Serialize(phone);
        Assert.False(payload.Contains(privateGoal));
        Assert.False(payload.Contains("Private generated idea."));
        Assert.DoesNotContain("text-vulkan", payload);
        Assert.DoesNotContain("design-observed.gguf", payload);
        Assert.Equal(quote, Assert.Single(phone.LastCollection!.Result.Pages).Excerpt);
        Assert.False(phone.Overview.CanReadDraft);
        Assert.True(phone.Overview.Schedule.LocalDraft);
        Assert.Null(phone.LastDraft);

        Schedules.SetPhoneGrant(revision, device, default, shareDraft: true);
        var shared = GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, device, false)!;
        Assert.False(shared.Overview.CanChangeSchedule);
        Assert.True(shared.Overview.CanReadDraft);
        Assert.Equal(shared.LastCollection!.RunId, shared.LastDraft!.RunId);
        Assert.Equal("Private generated idea.", Assert.Single(shared.LastDraft.Ideas!).Idea);
        Assert.Equal(new GoalResearchStageRouteView("reasoning", "standard", "text-vulkan"),
            shared.LastDraft.SynthesisRoute);
        Assert.Equal(observed with { Route = new("coding", "coding", "text-cuda") },
            Assert.Single(shared.LastDraft.Ideas!).Design);
        string sharedPayload = System.Text.Json.JsonSerializer.Serialize(shared);
        Assert.DoesNotContain(configurationFingerprint, sharedPayload);
        Assert.DoesNotContain(verifiedSha, sharedPayload);
        Assert.Equal(1, Assert.Single(shared.LastDraft.Ideas!).CitedHostCount);
        Assert.True(Assert.Single(shared.LastDraft.Ideas!).PrintablePairRecorded);
        Assert.Null(Assert.Single(shared.LastDraft.Ideas!).StlPath);
        Assert.False(System.Text.Json.JsonSerializer.Serialize(shared).Contains(privateGoal));
        var replacement = Guid.NewGuid().ToString("N");
        Schedules.SetPhoneGrant(revision, replacement, default);
        Assert.Null(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, device, true));
        Assert.Null(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, replacement, true)!.LastDraft);
        Assert.Throws<InvalidGoalResearchRequestException>(() =>
            Schedules.SetPhoneGrant(revision, null, default, shareDraft: true));
        Schedules.SetPhoneGrant(revision, null, default);
        Assert.Null(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, replacement, true));

    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
