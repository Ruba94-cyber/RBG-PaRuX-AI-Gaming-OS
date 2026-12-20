using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using PaRuX.Contracts;
using PaRuX.Server;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchScheduleStoreTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 05, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _root = Directory.CreateTempSubdirectory("parux-goal-schedule-").FullName;
    private readonly Clock _clock = new();
    private GoalResearchApprovalStore Approvals => new(Path.Combine(_root, "approvals"));
    private string ScheduleDirectory => Path.Combine(_root, "schedule");
    private GoalResearchScheduleStore Open() => new(Approvals, ScheduleDirectory, _clock);
    private GoalResearchScopeApproval Approve(int interval = 60) => Approvals.Approve(
        new(new("report design trends", ["one.example.com"], 4), interval, true));

    [Fact]
    public void Approval_alone_does_not_schedule_and_cadence_changes_do_not_inherit_activation()
    {
        var approval = Approve();
        Assert.Null(Open().Read(approval.Revision));
        Assert.Null(Open().TryClaim(approval.Revision));
        Assert.False(Open().SetEnabled(approval.Revision, false).Enabled);
        Assert.False(Directory.Exists(ScheduleDirectory));
        Assert.Throws<InvalidGoalResearchRequestException>(() => Open().SetEnabled(new string('f', 64), true));
        Assert.True(Open().SetEnabled(approval.Revision, true).Enabled);
        Assert.Null(Open().Read(Approve(120).Revision));
    }

    [Fact]
    public void Reviewed_schedule_policy_survives_restart_and_refuses_a_same_boolean_aba()
    {
        var approval = Approve();
        string id = approval.Revision;
        var store = Open();
        var legacyRead = GoalResearchScheduleView.ReadForOwnerReview(Approvals, store, id)!.Value;
        Assert.Equal(0, legacyRead.PolicyRevision);
        Assert.False(legacyRead.Details.Overview.Enabled);
        var old = new ReviewedGoalResearchScheduleChange(0, false, null, null, false, false, true, true);
        Assert.True(store.SetEnabled(id, true).Enabled);
        Assert.False(Open().SetEnabled(id, false).Enabled);
        var restarted = Open();
        var refused = restarted.SetEnabledReviewed(id, old, default);
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.ReviewChanged, refused.Outcome);
        Assert.True(refused.Matches(id, old));
        Assert.False(restarted.Read(id)!.Enabled);

        var current = old with { ObservedPolicyRevision = 2 };
        var accepted = restarted.SetEnabledReviewed(id, current, default);
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.Applied, accepted.Outcome);
        Assert.True(accepted.Matches(id, current));
        var after = Open().Read(id)!;
        Assert.Equal(3, after.PolicyRevision);
        Assert.True(after.Enabled);
        Assert.Null(after.ActiveRun); // The policy action does not claim or dispatch a run.

        _clock.Now = _clock.Now.AddMinutes(2);
        var idempotent = current with { ObservedPolicyRevision = 3, ObservedEnabled = true };
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.NoChange, Open().SetEnabledReviewed(id, idempotent, default).Outcome);
        Assert.Equal(3, GoalResearchScheduleView.ReadForOwnerReview(Approvals, restarted, id)!.Value.PolicyRevision);
        Assert.Equal(after.NextDueUtc, Open().Read(id)!.NextDueUtc);
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.ReviewChanged, restarted.SetEnabledReviewed(id, current, default).Outcome);

        // A pre-upgrade record has no policy field. It remains readable and
        // its first real policy change starts counting rather than migrating on read.
        string path = Path.Combine(ScheduleDirectory, id + ".json");
        var oldWire = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(oldWire.Remove("PolicyRevision"));
        File.WriteAllText(path, oldWire.ToJsonString());
        var upgraded = Open().Read(id)!;
        Assert.True(upgraded.Enabled);
        Assert.Equal(0, upgraded.PolicyRevision);
        var pause = new ReviewedGoalResearchScheduleChange(0, true, null, null, false, false, false, false);
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.Applied, Open().SetEnabledReviewed(id, pause, default).Outcome);
        Assert.Equal(1, Open().Read(id)!.PolicyRevision);
    }

    [Fact]
    public void Reviewed_enable_cannot_inherit_a_parked_run_or_undo_exact_stop_after_restart()
    {
        string id = Approvals.ApproveDraft(new(new("public trends", ["one.example.com"], 4), 60, true),
            new(1, "Fixture draft", 3), true).Revision;
        var store = Open();
        store.SetEnabled(id, true);
        _clock.Now = _clock.Now.AddHours(1);
        GoalResearchRunClaim parked;
        var page = new GoalResearchPage("https://one.example.com/example", "Fixture", "Fixture text", false, _clock.Now);
        using (var run = store.TryClaim(id, allowLocalDraft: true)!)
        {
            parked = run.Claim;
            Assert.True(run.TryStageCollection(new([page], 1, 0, 0, 0)));
            Assert.True(run.TryParkForAvailability());
        }
        store.SetEnabled(id, false);
        var exact = new ReviewedGoalResearchScheduleChange(2, false, parked.RunId, null, true, false, true, true);
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.ReviewChanged, Open().SetEnabledReviewed(id,
            exact with { ActiveRunId = Guid.NewGuid() }, default).Outcome);
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.ReviewChanged, Open().SetEnabledReviewed(id,
            exact with { WaitingToResume = false }, default).Outcome);
        Assert.Null(Open().TryClaim(id, allowLocalDraft: true));
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.Applied, Open().SetEnabledReviewed(id, exact, default).Outcome);
        var beforeExecution = Open().Read(id)!;
        Assert.Equal(parked, beforeExecution.ActiveRun);
        Assert.True(beforeExecution.ParkedForAvailability);
        Assert.Equal(page, Assert.Single(beforeExecution.StagedCollection!.Result.Pages));
        using (var resumed = Open().TryClaim(id, allowLocalDraft: true)!)
        {
            Assert.Equal(parked, resumed.Claim);
            Assert.Equal(page, Assert.Single(resumed.RecoveredCollection!.Pages));
            Assert.True(resumed.TryParkForAvailability());
        }
        Open().SetEnabled(id, false);
        var reviewed = exact with { ObservedPolicyRevision = 4 };
        Assert.True(Open().RequestRunStop(id, parked.RunId, null, default));
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.ReviewChanged, Open().SetEnabledReviewed(id, reviewed, default).Outcome);
        var persisted = Open().Read(id)!;
        Assert.Equal(parked.RunId, persisted.StopRequestedRunId);
        Assert.False(persisted.Enabled);
        Open().ReconcileInterruptedRun(id, stoppedOnly: true);
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.ReviewChanged, Open().SetEnabledReviewed(id, reviewed, default).Outcome);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, Open().Read(id)!.LastOutcome);
        Assert.Null(Open().TryClaim(id, allowLocalDraft: true));
    }

    [Fact]
    public async Task Actual_schedule_policy_route_is_bounded_owner_only_and_returns_scoped_outcomes()
    {
        string id = Approve().Revision;
        var store = Open();
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddSingleton(store);
        await using var core = builder.Build();
        core.MapReviewedGoalResearchSchedulePolicy();
        var endpoint = Assert.Single(((IEndpointRouteBuilder)core).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>());
        Assert.EndsWith("/reviewed-policy", endpoint.RoutePattern.RawText);
        var command = new ReviewedGoalResearchScheduleChange(0, false, null, null, false, false, true, true);
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string payload = JsonSerializer.Serialize(command, json);
        Assert.Equal(403, (await Invoke(payload, localOwner: false)).Status);
        Assert.Equal(400, (await Invoke(payload.PadRight(513))).Status);
        Assert.Equal(400, (await Invoke(payload.Replace("\"activeRunId\":null,", ""))).Status);
        Assert.Equal(400, (await Invoke(payload.Insert(payload.Length - 1, ",\"enabled\":false"))).Status);
        Assert.Null(store.Read(id));

        var accepted = await Invoke(payload);
        Assert.Equal(200, accepted.Status);
        Assert.Equal("no-store", accepted.Cache);
        var yes = JsonSerializer.Deserialize<ReviewedGoalResearchScheduleReceipt>(accepted.Body, json)!;
        Assert.True(yes.Matches(id, command));
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.Applied, yes.Outcome);
        var stale = JsonSerializer.Deserialize<ReviewedGoalResearchScheduleReceipt>((await Invoke(payload)).Body, json)!;
        Assert.Equal(ReviewedGoalResearchScheduleReceipt.ReviewChanged, stale.Outcome);
        Assert.True(stale.Matches(id, command));

        async Task<(int Status, string Body, string Cache)> Invoke(string body, bool localOwner = true)
        {
            using var result = new MemoryStream();
            var ctx = new DefaultHttpContext { RequestServices = core.Services };
            ctx.Connection.RemoteIpAddress = IPAddress.Loopback;
            ctx.Items["PaRuXOwner"] = localOwner ? "desktop" : "device:fixture";
            ctx.Request.Method = HttpMethods.Put;
            ctx.Request.RouteValues["revision"] = id;
            ctx.Request.ContentType = "application/json";
            ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
            ctx.Request.ContentLength = ctx.Request.Body.Length;
            ctx.Response.Body = result;
            ctx.SetEndpoint(endpoint);
            await endpoint.RequestDelegate!(ctx);
            return (ctx.Response.StatusCode, Encoding.UTF8.GetString(result.ToArray()), ctx.Response.Headers.CacheControl.ToString());
        }
    }

    [Fact]
    public void Draft_is_not_claimed_or_saved_as_collection_by_an_old_caller()
    {
        string revision = Approvals.ApproveDraft(new(new("public trends", ["one.example.com"], 4), 60, true),
            new(1, "Private draft goal", 3), true).Revision;
        var store = Open();
        Assert.Null(store.Read(revision));
        store.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        Assert.Null(store.TryClaim(revision));
        Assert.Null(store.Read(revision)!.ActiveRun);
        using var run = store.TryClaim(revision, allowLocalDraft: true)!;
        Assert.Equal("Private draft goal", run.Recipe!.PrivateGoal);
        Assert.Throws<InvalidOperationException>(() => run.TrySaveCollection(new([], 0, 0, 0, 0)));
        Assert.True(run.TrySaveDraft(new([], 0, 0, 0, 0), new(GoalResearchDraftOutcome.NoEvidence), default));
        Assert.Equal(GoalResearchRunOutcome.Failed, store.Read(revision)!.LastOutcome);
    }

    [Fact]
    public void Staged_sources_cannot_be_replaced_or_rebound_to_another_result()
    {
        string revision = Approvals.ApproveDraft(new(new("public trends", ["one.example.com"], 4), 60, true),
            new(1, "Private draft goal", 3), true).Revision;
        var store = Open();
        store.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = store.TryClaim(revision, allowLocalDraft: true)!;
        var original = new GoalResearchPage("https://one.example.com/article", "Source", "Observed paragraph", false, _clock.Now);
        var result = new GoalResearchBatchResult([original], 1, 0, 0, 0);
        var beforeClaim = result with { Pages = [original with { RetrievedUtc = _clock.Now.AddMinutes(-1) }] };
        Assert.Throws<OperationCanceledException>(() => run.TryStageCollection(beforeClaim));
        Assert.Null(store.Read(revision)!.StagedCollection);
        Assert.True(run.TryStageCollection(result));

        var changed = result with { Pages = [original with { Excerpt = "Different paragraph" }] };
        Assert.False(run.TryStageCollection(changed));
        Assert.Throws<InvalidOperationException>(() =>
            run.TrySaveDraft(changed, new(GoalResearchDraftOutcome.NoEvidence), default));
        Assert.Equal(original, Assert.Single(store.Read(revision)!.StagedCollection!.Result.Pages));
        Assert.True(run.TrySaveDraft(result, new(GoalResearchDraftOutcome.NoEvidence), default));
        Assert.Null(store.Read(revision)!.StagedCollection);
    }

    [Fact]
    public void Extraction_must_match_exact_passages_and_cannot_be_substituted_at_completion()
    {
        var (revision, batch, draft) = PrintableFixture();
        var store = Open();
        using var run = store.TryClaim(revision, allowLocalDraft: true)!;
        Assert.True(run.TryStageCollection(batch));
        var extraction = new GoalResearchDraftExtraction(_clock.Now, draft.Evidence, draft.ExtractionModel, false, null);
        var altered = extraction with { Evidence = [new(1, "A text not found in this exact source.")] };
        Assert.Throws<InvalidOperationException>(() => run.TryStageExtraction(altered));
        Assert.Null(store.Read(revision)!.StagedExtraction);
        Assert.True(run.TryStageExtraction(extraction));
        Assert.False(run.TryStageExtraction(extraction with { ModelFile = "another-model.gguf" }));

        var rebound = draft with { ExtractionModel = "another-model.gguf" };
        Assert.Throws<InvalidOperationException>(() => run.TryStagePrintableDraft(rebound, _clock.Now));
        Assert.Throws<InvalidOperationException>(() =>
            run.TrySaveDraft(batch, new(GoalResearchDraftOutcome.Ready, rebound), default));
        Assert.Null(store.Read(revision)!.LastCollection);
        Assert.True(run.TryStagePrintableDraft(draft, _clock.Now));
        Assert.True(run.TrySaveDraft(batch, new(GoalResearchDraftOutcome.Ready, draft), default));
        Assert.Null(store.Read(revision)!.StagedExtraction);
    }

    [Theory]
    [InlineData("same-clock", true, false)]
    [InlineData("exact-boundary", true, false)]
    [InlineData("expired", false, false)]
    [InlineData("newly-old-copy", false, false)]
    [InlineData("clock-before-checkpoint", false, false)]
    [InlineData("paused-expired", false, false)]
    [InlineData("same-clock", true, true)]
    [InlineData("exact-boundary", true, true)]
    [InlineData("expired", false, true)]
    [InlineData("newly-old-copy", false, true)]
    [InlineData("older-unique", true, true)]
    [InlineData("clock-before-checkpoint", false, true)]
    [InlineData("paused-expired", false, true)]
    public void Unpublished_text_recovery_requires_current_evidence_and_keeps_the_prior_draft(
        string recovery, bool resumes, bool stagedText)
    {
        string revision = Approvals.ApproveDraft(new(new("public trends", ["one.example.com"], 4), 60, true),
            new(1, "Private draft goal", 3), true).Revision;
        var store = Open();
        store.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        const string quote = "A compact stand was tested on a desk.";
        GoalResearchPage Page(string suffix, DateTimeOffset published, string excerpt = quote) =>
            new("https://one.example.com/" + suffix, "Source", excerpt, false, _clock.Now,
                new(published.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), "instant"));
        var priorBatch = new GoalResearchBatchResult([Page("earlier", _clock.Now)], 1, 0, 0, 0);
        var priorDraft = new GoalResearchDraft([new(1, quote)], [new("Earlier private draft", "One note.", [1])],
            "earlier-extract.gguf", "earlier-synthesis.gguf", false, false);
        GoalResearchRunClaim prior;
        using (var completed = store.TryClaim(revision, allowLocalDraft: true)!)
        {
            prior = completed.Claim;
            Assert.True(completed.TrySaveDraft(priorBatch, new(GoalResearchDraftOutcome.Ready, priorDraft), default));
        }

        _clock.Now = _clock.Now.AddHours(1);
        DateTimeOffset extracted = _clock.Now;
        GoalResearchPage source = Page("current", extracted);
        var batch = recovery is "newly-old-copy" or "older-unique"
            ? new GoalResearchBatchResult([source, Page("known-origin", extracted.AddDays(-29),
                recovery == "older-unique" ? "A different fixture text about a display." : quote)], 2, 0, 0, 0)
            : new GoalResearchBatchResult([source], 1, 0, 0, 0);
        GoalResearchRunClaim active;
        using (var abandoned = store.TryClaim(revision, allowLocalDraft: true)!)
        {
            active = abandoned.Claim;
            Assert.True(abandoned.TryStageCollection(batch));
            Assert.True(abandoned.TryStageExtraction(new(extracted, [new(1, quote)], "current-extract.gguf", false, null)));
            if (stagedText)
                Assert.True(abandoned.TryStageTextDraft(new([new(1, quote)],
                    [new("Staged private draft", "One note.", [1])],
                    "current-extract.gguf", "current-synthesis.gguf", false, false), extracted));
            Assert.True(abandoned.TryParkForAvailability());
        }
        if (recovery == "paused-expired") store.SetEnabled(revision, false);

        _clock.Now = recovery switch
        {
            "same-clock" => extracted,
            "exact-boundary" => extracted.AddDays(30),
            "expired" or "paused-expired" => extracted.AddDays(30).AddTicks(1),
            "newly-old-copy" or "older-unique" => extracted.AddDays(2),
            "clock-before-checkpoint" => extracted.AddTicks(-1),
            _ => throw new ArgumentOutOfRangeException(nameof(recovery))
        };
        // Open a separate store instance to exercise actual persisted checkpoint recovery.
        using var resumed = Open().TryClaim(revision, allowLocalDraft: true);
        var state = Open().Read(revision)!;
        Assert.Equal(prior, state.LastCollection?.Run);
        Assert.Equal("Earlier private draft", Assert.Single(state.LastCollection?.DraftResult?.Draft?.Ideas!).Idea);
        if (resumes)
        {
            Assert.NotNull(resumed);
            Assert.Equal(active, resumed.Claim);
            Assert.Equal(extracted, resumed.RecoveredExtraction?.StartedUtc);
            Assert.Equal(quote, Assert.Single(resumed.RecoveredExtraction!.Evidence).Quote);
            Assert.Equal("current-extract.gguf", resumed.RecoveredExtraction.ModelFile);
            if (stagedText)
                Assert.Equal("Staged private draft", Assert.Single(resumed.RecoveredDraft!.Ideas).Idea);
            else
                Assert.Null(resumed.RecoveredDraft);
            return;
        }

        Assert.Null(resumed);
        Assert.Null(state.ActiveRun);
        Assert.Equal(active, state.LastSettledRun);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, state.LastOutcome);
        Assert.Null(state.StagedExtraction);
        Assert.Null(state.StagedDraft);
        Assert.Null(state.StagedCollection);
        Assert.Null(Open().TryClaim(revision, allowLocalDraft: true));
    }

    [Fact]
    public void Recovery_of_completed_printable_text_keeps_its_existing_policy()
    {
        var (revision, batch, draft) = PrintableFixture();
        var store = Open();
        GoalResearchRunClaim prior;
        using (var run = store.TryClaim(revision, allowLocalDraft: true)!)
        {
            prior = run.Claim;
            Assert.True(run.TryStageCollection(batch));
            Assert.True(run.TryStageExtraction(new(_clock.Now, draft.Evidence, draft.ExtractionModel, false, null)));
            Assert.True(run.TryStagePrintableDraft(draft, _clock.Now));
            Assert.True(run.TryParkForAvailability());
        }
        // This is a saved printable design continuation, not a new text synthesis.
        _clock.Now = _clock.Now.AddDays(40);
        using var recovered = Open().TryClaim(revision, allowLocalDraft: true)!;
        Assert.Equal(prior, recovered.Claim);
        Assert.True(recovered.RecoveredDraft?.PrintableDesignRequested);
        Assert.Equal(draft.Evidence, recovered.RecoveredDraft!.Evidence);
    }

    [Fact]
    public void A_printable_checkpoint_cannot_use_expired_evidence_or_replace_its_saved_text()
    {
        var (revision, batch, draft) = PrintableFixture();
        var store = Open();
        using var run = store.TryClaim(revision, allowLocalDraft: true)!;
        Assert.True(run.TryStageCollection(batch));
        var started = _clock.Now;
        _clock.Now = _clock.Now.AddDays(31);
        Assert.Throws<InvalidOperationException>(() => run.TryStagePrintableDraft(draft, _clock.Now));
        Assert.Null(store.Read(revision)!.StagedDraft);
        _clock.Now = started;
        Assert.True(run.TryStagePrintableDraft(draft, started));
        Assert.False(run.TryStagePrintableDraft(draft, started));
        var changed = draft with { Ideas = [draft.Ideas[0] with { Idea = "A replacement approved by nobody." }] };
        Assert.Throws<InvalidOperationException>(() => run.TrySaveDraft(batch, new(GoalResearchDraftOutcome.Ready, changed), default));
        Assert.Null(store.Read(revision)!.LastCollection);
        Assert.True(run.TrySaveDraft(batch, new(GoalResearchDraftOutcome.Ready, draft), default));
        Assert.Null(store.Read(revision)!.StagedDraft);
    }

    [Fact]
    public void A_mismatched_collection_cannot_dispatch_a_recovered_printable_draft()
    {
        var (revision, batch, draft) = PrintableFixture();
        var store = Open();
        using (var run = store.TryClaim(revision, allowLocalDraft: true)!)
        {
            Assert.True(run.TryStageCollection(batch));
            Assert.True(run.TryStagePrintableDraft(draft, _clock.Now));
        }
        string journal = Path.Combine(ScheduleDirectory, revision + ".json");
        var state = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(journal))!.AsObject();
        // Keep the quote valid but change what was observed for that source.
        state["StagedCollection"]!["Result"]!["Pages"]![0]!["Title"] = "Misbound source";
        File.WriteAllText(journal, state.ToJsonString());

        Assert.Throws<InvalidOperationException>(() => Open().TryClaim(revision, allowLocalDraft: true));
        Assert.Null(Open().Read(revision)!.LastCollection);
    }

    private (string Revision, GoalResearchBatchResult Batch, GoalResearchDraft Draft) PrintableFixture()
    {
        string revision = Approvals.ApproveDraft(new(new("public trends", ["one.example.com"], 4), 60, true),
            new(1, "Propose a 3D printable desk stand.", 3), true).Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        const string quote = "A compact stand was tested on a desk.";
        var page = new GoalResearchPage("https://one.example.com/article", "Source", quote, false, _clock.Now,
            new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"));
        var draft = new GoalResearchDraft([new(1, quote)], [new("One compact stand.", "Dimensions not confirmed.", [1])],
            "fixture.gguf", "fixture.gguf", false, false, PrintableDesignRequested: true);
        return (revision, new([page], 1, 0, 0, 0), draft);
    }

    [Fact]
    public void First_due_time_is_inclusive_and_retrying_enable_does_not_defer_it()
    {
        var revision = Approve().Revision;
        var due = _clock.Now.AddHours(1);
        Assert.Equal(due, Open().SetEnabled(revision, true).NextDueUtc);
        _clock.Now = due.AddTicks(-1);
        Assert.Equal(due, Open().SetEnabled(revision, true).NextDueUtc);
        Assert.Null(Open().TryClaim(revision));
        _clock.Now = due;
        using var run = Open().TryClaim(revision)!;
        Assert.Equal(due, run.Claim.ClaimedUtc);
        Assert.Equal(revision, run.Approval.Revision);
        Assert.Equal(due.AddHours(1), Open().Read(revision)!.NextDueUtc);
        Assert.Throws<IOException>(() => Open().TryClaim(revision));
    }

    [Fact]
    public void Missed_slots_coalesce_and_a_persisted_claim_is_not_replayed_after_restart()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddDays(5);
        using var run = Open().TryClaim(revision)!;
        Assert.Equal(run.Claim, Open().Read(revision)!.ActiveRun);
        Assert.Equal(_clock.Now.AddHours(1), Open().Read(revision)!.NextDueUtc);
        _clock.Now = _clock.Now.AddDays(2);
        Assert.Throws<IOException>(() => Open().TryClaim(revision));
        Assert.Equal(run.Claim, Open().Read(revision)!.ActiveRun);
        run.Dispose();
        Assert.Null(Open().TryClaim(revision));
        Assert.Equal(GoalResearchRunOutcome.Interrupted, Open().Read(revision)!.LastOutcome);
        Assert.Null(Open().TryClaim(revision));
        Assert.False(run.TryComplete(GoalResearchRunOutcome.Failed));
        _clock.Now = _clock.Now.AddHours(1);
        using var next = Open().TryClaim(revision)!;
        Assert.NotEqual(run.Claim.RunId, next.Claim.RunId);
        Assert.False(run.TryComplete(GoalResearchRunOutcome.Failed));
        Assert.Equal(next.Claim, Open().Read(revision)!.ActiveRun);
    }

    [Fact]
    public void Pause_and_reenable_do_not_clear_the_live_claim_or_authorize_an_overlap()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Open().TryClaim(revision)!;
        var paused = Open().SetEnabled(revision, false);
        Assert.Null(paused.NextDueUtc);
        Assert.Equal(run.Claim, paused.ActiveRun);
        Assert.Throws<IOException>(() => Open().TryClaim(revision));
        var reenabled = Open().SetEnabled(revision, true);
        Assert.Equal(run.Claim, reenabled.ActiveRun);
        _clock.Now = _clock.Now.AddHours(1);
        Assert.Throws<IOException>(() => Open().TryClaim(revision));
        Assert.True(run.TryComplete(GoalResearchRunOutcome.Failed));
        Assert.False(run.TryComplete(GoalResearchRunOutcome.Failed));
        Assert.Equal(GoalResearchRunOutcome.Failed, Open().Read(revision)!.LastOutcome);
        Open().SetEnabled(revision, false);
        Assert.Null(Open().TryClaim(revision));
    }

    [Fact]
    public async Task Simultaneous_dispatchers_can_persist_at_most_one_claim()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 12).Select(async _ =>
        {
            await start.Task;
            try { return Open().TryClaim(revision); }
            catch (IOException) { return null; } // A competing writer may still hold the exclusive lease.
        }).ToArray();
        start.SetResult();
        using var run = Assert.Single((await Task.WhenAll(attempts)).OfType<GoalResearchScheduleStore.ClaimedGoalResearchRun>());
        Assert.Equal(run.Claim, Open().Read(revision)!.ActiveRun);
        Assert.Throws<IOException>(() => Open().TryClaim(revision));
    }

    [Theory]
    [InlineData("resume", false)]
    [InlineData("global-stop", false)]
    [InlineData("run-stop", false)]
    [InlineData("resume", true)]
    [InlineData("global-stop", true)]
    [InlineData("run-stop", true)]
    public void Pausing_around_parking_preserves_the_exact_work_without_executing_it(string action, bool pauseBeforeParking)
    {
        string revision = Approvals.ApproveDraft(new(new("public trends", ["one.example.com"], 4), 60, true),
            new(1, "Private draft goal", 3), true).Revision;
        var store = Open();
        store.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        GoalResearchRunClaim exact;
        var page = new GoalResearchPage("https://one.example.com/article", "Source", "Observed paragraph", false, _clock.Now);
        using (var run = store.TryClaim(revision, allowLocalDraft: true)!)
        {
            exact = run.Claim;
            Assert.True(run.TryStageCollection(new([page], 1, 0, 0, 0)));
            if (pauseBeforeParking) store.SetEnabled(revision, false);
            Assert.True(run.TryParkForAvailability());
        }
        if (!pauseBeforeParking) store.SetEnabled(revision, false);

        var reopened = Open();
        reopened.ReconcileInterruptedRun(revision);
        Assert.Null(reopened.TryClaim(revision, allowLocalDraft: true));
        reopened.ReconcileInterruptedRun(revision);
        var paused = reopened.Read(revision)!;
        Assert.False(paused.Enabled);
        Assert.True(paused.ParkedForAvailability);
        Assert.Null(paused.NextDueUtc);
        Assert.Equal(exact, paused.ActiveRun);
        Assert.Equal(page, Assert.Single(paused.StagedCollection!.Result.Pages));
        Assert.Null(paused.LastOutcome);

        if (action != "resume")
        {
            if (action == "global-stop")
                Assert.True(reopened.ReconcileRetiredConsentClaim(exact));
            else
            {
                Assert.True(reopened.RequestRunStop(revision, exact.RunId, null, default));
                reopened.ReconcileInterruptedRun(revision, stoppedOnly: true);
            }
            var final = reopened.Read(revision)!;
            Assert.Null(final.ActiveRun);
            Assert.Null(final.StagedCollection);
            Assert.Equal(GoalResearchRunOutcome.Interrupted, final.LastOutcome);
            Assert.False(final.Enabled);
        }
        else
        {
            reopened.SetEnabled(revision, true);
            using var resumed = reopened.TryClaim(revision, allowLocalDraft: true)!;
            Assert.Equal(exact, resumed.Claim);
            Assert.Equal(page, Assert.Single(resumed.RecoveredCollection!.Pages));
            Assert.False(reopened.Read(revision)!.ParkedForAvailability);
        }
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("run-stop")]
    [InlineData("global-stop")]
    [InlineData("expired-extraction")]
    [InlineData("wrong-checkpoint-run")]
    public void Paused_restart_before_parking_keeps_only_the_exact_resumable_checkpoint(string action)
    {
        string revision = Approvals.ApproveDraft(new(new("public trends", ["one.example.com"], 4), 60, true),
            new(1, "Private draft goal", 3), true).Revision;
        var store = Open();
        store.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        const string quote = "A compact stand was tested on a desk.";
        var page = new GoalResearchPage("https://one.example.com/article", "Source", quote, false, _clock.Now,
            new(_clock.Now.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), "instant"));
        GoalResearchRunClaim exact;
        using (var run = store.TryClaim(revision, allowLocalDraft: true)!)
        {
            exact = run.Claim;
            Assert.True(run.TryStageCollection(new([page], 1, 0, 0, 0)));
            Assert.True(run.TryStageExtraction(new(_clock.Now, [new(1, quote)], "fixture-extract.gguf", false, null)));
            var paused = store.SetEnabled(revision, false);
            Assert.False(paused.Enabled);
            Assert.False(paused.ParkedForAvailability);
            Assert.Throws<IOException>(() => Open().ReconcileInterruptedRun(revision));
            Assert.Equal(exact, Open().Read(revision)!.ActiveRun);
            if (action == "run-stop")
                Assert.True(store.RequestRunStop(revision, exact.RunId, null, default));
            // Releasing the execution lease without a park or outcome models process interruption.
        }

        if (action == "expired-extraction") _clock.Now = _clock.Now.AddDays(31);
        var reopened = Open();
        if (action == "wrong-checkpoint-run")
        {
            string path = Path.Combine(ScheduleDirectory, revision + ".json");
            var document = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
            document["StagedExtraction"]!["Run"]!["RunId"] = "1ef25c30-a068-4efa-8b7d-e397e265bc5a";
            string changed = document.ToJsonString();
            File.WriteAllText(path, changed);
            Assert.Throws<InvalidOperationException>(() => reopened.ReconcileInterruptedRun(revision));
            Assert.Throws<InvalidOperationException>(() => reopened.TryClaim(revision, allowLocalDraft: true));
            Assert.Equal(changed, File.ReadAllText(path));
            return;
        }
        if (action == "global-stop") reopened.ReconcileInterruptedRun(revision, globalStopObservedUtc: _clock.Now);
        else reopened.ReconcileInterruptedRun(revision);
        Assert.Null(reopened.TryClaim(revision, allowLocalDraft: true));
        var state = reopened.Read(revision)!;
        Assert.False(state.Enabled);
        Assert.Null(state.NextDueUtc);
        Assert.Null(state.LastCollection);

        if (action != "resume")
        {
            Assert.Null(state.ActiveRun);
            Assert.Null(state.StagedCollection);
            Assert.Null(state.StagedExtraction);
            Assert.Equal(exact, state.LastSettledRun);
            Assert.Equal(GoalResearchRunOutcome.Interrupted, state.LastOutcome);
            return;
        }

        Assert.True(state.ParkedForAvailability);
        Assert.Equal(exact, state.ActiveRun);
        Assert.Equal(exact, state.StagedCollection?.Run);
        Assert.Equal(exact, state.StagedExtraction?.Run);
        Assert.Equal(page, Assert.Single(state.StagedCollection!.Result.Pages));
        Assert.False(reopened.RequestRunStop(revision, new Guid("1ef25c30-a068-4efa-8b7d-e397e265bc5a"), null, default));
        Assert.Equal(exact, reopened.Read(revision)!.ActiveRun);

        reopened.SetEnabled(revision, true);
        using var resumed = reopened.TryClaim(revision, allowLocalDraft: true)!;
        Assert.Equal(exact, resumed.Claim);
        Assert.Equal(page, Assert.Single(resumed.RecoveredCollection!.Pages));
        Assert.Equal(quote, Assert.Single(resumed.RecoveredExtraction!.Evidence).Quote);
        Assert.False(reopened.Read(revision)!.ParkedForAvailability);
    }

    [Fact]
    public void Recovery_of_a_paused_schedule_records_interruption_without_reenabling_it()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using (var run = Open().TryClaim(revision)!)
            Assert.Equal(run.Claim, Open().SetEnabled(revision, false).ActiveRun);
        Assert.Null(Open().TryClaim(revision));
        var recovered = Open().Read(revision)!;
        Assert.False(recovered.Enabled);
        Assert.Null(recovered.NextDueUtc);
        Assert.Null(recovered.ActiveRun);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, recovered.LastOutcome);
    }

    [Fact]
    public void Recording_completion_does_not_release_the_execution_lease_before_cleanup()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Open().TryClaim(revision)!;
        Assert.True(run.TrySaveCollection(Collection()));
        _clock.Now = _clock.Now.AddHours(1);
        Assert.Throws<IOException>(() => Open().TryClaim(revision));
        Assert.Equal(GoalResearchRunOutcome.Completed, Open().Read(revision)!.LastOutcome);
        run.Dispose();
        using var next = Open().TryClaim(revision)!;
        Assert.NotEqual(run.Claim.RunId, next.Claim.RunId);
    }

    [Fact]
    public void One_atomic_result_is_bound_to_the_claim_and_survives_reopen()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Open().TryClaim(revision)!;
        var pages = new List<GoalResearchPage>(Collection().Pages);
        Assert.Throws<ArgumentOutOfRangeException>(() => run.TryComplete(GoalResearchRunOutcome.Completed));
        Assert.True(run.TrySaveCollection(Collection() with { Pages = pages }));
        pages.Clear();

        var state = Open().Read(revision)!;
        Assert.Equal(run.Claim, state.LastSettledRun);
        Assert.Equal(run.Claim, state.LastCollection!.Run);
        Assert.Equal(_clock.Now, state.LastCollection.SavedUtc);
        Assert.Equal(GoalResearchRunOutcome.Completed, state.LastOutcome);
        Assert.Equal("https://one.example.com/article", Assert.Single(state.LastCollection.Result.Pages).Url);
        Assert.Null(state.ActiveRun);
        Assert.False(run.TrySaveCollection(Collection()));
    }

    [Fact]
    public void Empty_observation_is_not_success_and_interruption_does_not_replace_it()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using (var run = Open().TryClaim(revision)!)
            Assert.True(run.TrySaveCollection(new([], 1, 0, 0, 1)));
        var empty = Open().Read(revision)!;
        Assert.Equal(GoalResearchRunOutcome.Failed, empty.LastOutcome);
        Assert.Empty(empty.LastCollection!.Result.Pages);
        Assert.Equal(1, empty.LastCollection.Result.UnreadablePages);

        _clock.Now = _clock.Now.AddHours(1);
        using (var second = Open().TryClaim(revision)!)
            Assert.True(second.TryComplete(GoalResearchRunOutcome.Interrupted));
        var interrupted = Open().Read(revision)!;
        Assert.Equal(GoalResearchRunOutcome.Interrupted, interrupted.LastOutcome);
        Assert.NotEqual(interrupted.LastCollection!.Run, interrupted.LastSettledRun);
        Assert.Equal(empty.LastCollection.Run, interrupted.LastCollection.Run);
    }

    [Theory]
    [InlineData("https://other.example.com/article", 1)]
    [InlineData("https://one.example.com/article#fragment", 1)]
    [InlineData("https://one.example.com/article", 0)]
    public void Invalid_observation_does_not_complete_claim_or_modify_the_record(string url, int attempts)
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Open().TryClaim(revision)!;
        var path = Path.Combine(ScheduleDirectory, revision + ".json");
        var before = File.ReadAllText(path);
        Assert.Throws<InvalidOperationException>(() => run.TrySaveCollection(Collection(url) with { AttemptedPages = attempts }));
        Assert.Equal(before, File.ReadAllText(path));
        Assert.Equal(run.Claim, Open().Read(revision)!.ActiveRun);
    }

    [Fact]
    public void Changed_saved_source_is_refused_when_reopened()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Open().TryClaim(revision)!;
        Assert.True(run.TrySaveCollection(Collection()));
        var path = Path.Combine(ScheduleDirectory, revision + ".json");
        var modified = File.ReadAllText(path).Replace("one.example.com", "other.example.com", StringComparison.Ordinal);
        File.WriteAllText(path, modified);
        Assert.Throws<InvalidOperationException>(() => Open().Read(revision));
        Assert.Equal(modified, File.ReadAllText(path));
    }

    [Fact]
    public void Full_bounded_collection_with_escaped_text_can_be_reloaded()
    {
        var revision = Approvals.Approve(new(new("public trends", ["one.example.com"], 6), 60, true)).Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Open().TryClaim(revision)!;
        var pages = Enumerable.Range(1, 6).Select(i => new GoalResearchPage(
            "https://one.example.com/" + i + "?" + new string('&', 2000),
            new string('界', 200), new string('証', 2500), true, _clock.Now)).ToArray();
        Assert.True(run.TrySaveCollection(new(pages, 6, 0, 0, 0)));
        Assert.Equal(6, Open().Read(revision)!.LastCollection!.Result.Pages.Count);
    }

    [Fact]
    public void A_completed_outcome_without_a_matching_settled_receipt_is_not_accepted()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Open().TryClaim(revision)!;
        Assert.True(run.TrySaveCollection(Collection()));
        var path = Path.Combine(ScheduleDirectory, revision + ".json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        json["LastSettledRun"]!["RunId"] = Guid.NewGuid().ToString();
        File.WriteAllText(path, json.ToJsonString());
        Assert.Throws<InvalidOperationException>(() => Open().Read(revision));
    }

    [Fact]
    public void Exact_stop_is_idempotent_and_fences_results_even_before_a_poll()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        Guid old;
        using (var run = Open().TryClaim(revision)!)
        {
            old = run.Claim.RunId;
            Assert.True(Open().RequestRunStop(revision, old, null, default));
            Assert.True(Open().RequestRunStop(revision, old, null, default));
            Assert.True(run.MustStop);
            Assert.Throws<OperationCanceledException>(() => run.TrySaveCollection(Collection()));
            Assert.True(run.TryComplete(GoalResearchRunOutcome.Failed));
            Assert.Equal(GoalResearchRunOutcome.Interrupted, Open().Read(revision)!.LastOutcome);
        }
        _clock.Now = _clock.Now.AddHours(1);
        using var next = Open().TryClaim(revision)!;
        Assert.False(Open().RequestRunStop(revision, old, null, default));
        Assert.False(next.MustStop);
        Assert.True(next.TrySaveCollection(Collection()));
    }

    [Fact]
    public void Stop_marker_cannot_be_applied_to_another_schedule_and_survives_abandoned_claim()
    {
        var a = Approve().Revision;
        var b = Approve(120).Revision;
        Open().SetEnabled(a, true);
        Open().SetEnabled(b, true);
        _clock.Now = _clock.Now.AddHours(2);
        Guid old;
        using (var run = Open().TryClaim(a)!)
        {
            old = run.Claim.RunId;
            Assert.False(Open().RequestRunStop(b, old, null, default));
            Assert.True(Open().RequestRunStop(a, old, null, default));
            Assert.Equal(old, Open().Read(a)!.StopRequestedRunId);
        }
        Assert.Null(Open().TryClaim(a)); // Recover orphan, do not replay it.
        Assert.Equal(GoalResearchRunOutcome.Interrupted, Open().Read(a)!.LastOutcome);
        Assert.Null(Open().Read(a)!.StopRequestedRunId);
        using var other = Open().TryClaim(b)!;
        Assert.False(other.MustStop);
    }

    [Fact]
    public void Completion_cannot_predate_a_durable_collection_only_checkpoint()
    {
        string revision = Approvals.ApproveDraft(new(new("public trends", ["one.example.com"], 4), 60, true),
            new(1, "Private draft goal", 3), true).Revision;
        var store = Open();
        store.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = store.TryClaim(revision, allowLocalDraft: true)!;
        var result = Collection();
        _clock.Now = _clock.Now.AddMinutes(2);
        Assert.True(run.TryStageCollection(result));
        string path = Path.Combine(ScheduleDirectory, revision + ".json");
        byte[] stagedBytes = File.ReadAllBytes(path);
        var stage = Open().Read(revision)!.StagedCollection!;
        _clock.Now = stage.SavedUtc.AddTicks(-1);
        var noEvidence = new GoalResearchDraftResult(GoalResearchDraftOutcome.NoEvidence);

        Assert.Throws<OperationCanceledException>(() => run.TrySaveDraft(result, noEvidence, default));
        Assert.Equal(stagedBytes, File.ReadAllBytes(path));
        Assert.Equal(run.Claim, Open().Read(revision)!.ActiveRun);
        Assert.Null(Open().Read(revision)!.LastCollection);

        _clock.Now = stage.SavedUtc; // the exact included boundary
        Assert.True(run.TrySaveDraft(result, noEvidence, default));
        Assert.Equal(stage.SavedUtc, Open().Read(revision)!.LastCollection!.SavedUtc);
        Assert.Null(Open().Read(revision)!.StagedCollection);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Collection_receipt_refuses_page_outside_the_run_and_preserves_a_previous_receipt(bool beforeClaim)
    {
        string revision = Approve().Revision;
        var store = Open();
        store.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using (var first = store.TryClaim(revision)!)
            Assert.True(first.TrySaveCollection(Collection("https://one.example.com/prior")));
        var prior = Open().Read(revision)!.LastCollection!;
        _clock.Now = _clock.Now.AddHours(1);
        using var run = store.TryClaim(revision)!;
        _clock.Now = _clock.Now.AddMinutes(2);
        var current = Collection();
        var page = Assert.Single(current.Pages);
        var invalid = current with
        {
            Pages = [page with { RetrievedUtc = beforeClaim ? run.Claim.ClaimedUtc.AddTicks(-1) : _clock.Now.AddTicks(1) }]
        };
        string path = Path.Combine(ScheduleDirectory, revision + ".json");
        byte[] originalBytes = File.ReadAllBytes(path);

        Assert.Throws<OperationCanceledException>(() => run.TrySaveCollection(invalid));
        Assert.Equal(originalBytes, File.ReadAllBytes(path));
        Assert.Equal(prior.Run, Open().Read(revision)!.LastCollection!.Run);
        Assert.Equal(run.Claim, Open().Read(revision)!.ActiveRun);
        var boundaryPages = new[]
        {
            page with { RetrievedUtc = run.Claim.ClaimedUtc },
            page with { Url = "https://one.example.com/another", Excerpt = "Another observed excerpt." }
        };
        Assert.True(run.TrySaveCollection(current with { Pages = boundaryPages, AttemptedPages = boundaryPages.Length }));
        Assert.Equal(run.Claim, Open().Read(revision)!.LastCollection!.Run);
    }

    [Fact]
    public void Publication_not_valid_at_retrieval_cannot_be_saved_as_evidence()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var run = Open().TryClaim(revision)!;
        var collection = Collection();
        var page = Assert.Single(collection.Pages);
        Assert.Throws<InvalidOperationException>(() => run.TrySaveCollection(collection with
        {
            Pages = [page with { DeclaredPublication = new("2026-12-06", "date") }]
        }));
        Assert.Equal(run.Claim, Open().Read(revision)!.ActiveRun);
        var older = new GoalResearchDeclaredPublication("2026-12-01", "date");
        Assert.True(run.TrySaveCollection(collection with { Pages = [page with { DeclaredPublication = older }] }));
        var saved = Assert.Single(Open().Read(revision)!.LastCollection!.Result.Pages);
        Assert.Equal(older, saved.DeclaredPublication);
        Assert.Equal(page.RetrievedUtc, saved.RetrievedUtc);
    }

    private GoalResearchBatchResult Collection(string url = "https://one.example.com/article") =>
        new([new(url, "Article", "Observed excerpt.", false, _clock.Now)], 1, 0, 0, 0);

    [Theory]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("""{"Schema":1,"Enabled":false,"NextDueUtc":null,"ActiveRun":null,"LastOutcome":null}""")]
    public void Corrupt_schedule_refuses_claim_and_is_never_reinitialized(string invalid)
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        string file = Path.Combine(ScheduleDirectory, revision + ".json");
        File.WriteAllText(file, invalid);
        _clock.Now = _clock.Now.AddHours(2);
        Assert.Throws<InvalidOperationException>(() => Open().TryClaim(revision));
        Assert.Throws<InvalidOperationException>(() => Open().SetEnabled(revision, false));
        Assert.Equal(invalid, File.ReadAllText(file));
    }

    [Fact]
    public void Claim_rechecks_the_exact_approval_and_never_uses_changed_scope()
    {
        var revision = Approve().Revision;
        Open().SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        string path = Path.Combine(_root, "approvals", revision + ".json");
        File.WriteAllText(path, File.ReadAllText(path).Replace("report design trends", "other data", StringComparison.Ordinal));
        var statePath = Path.Combine(ScheduleDirectory, revision + ".json");
        var before = File.ReadAllText(statePath);
        Assert.Throws<InvalidOperationException>(() => Open().TryClaim(revision));
        Assert.Equal(before, File.ReadAllText(statePath));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
