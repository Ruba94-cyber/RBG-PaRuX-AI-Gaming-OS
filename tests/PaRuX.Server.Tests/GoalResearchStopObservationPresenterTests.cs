using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchStopObservationPresenterTests
{
    private const string Revision = "reviewed-revision";
    private const string Unknown = "The outcome of this exact run could not be confirmed.";
    private static readonly Guid Run = new("731d9493-5046-42db-9bbb-5d22f70e4d14");
    private static readonly Guid OtherRun = new("4a41aea1-2577-40f9-83a8-f05c61034210");

    private static GoalResearchScheduleOverview Read(bool running, Guid? active = null, Guid? settled = null,
        bool stop = false, bool parked = false, string revision = Revision) =>
        new(new(revision, new("fixture", Array.Empty<string>(), 1), 60, default), true, null,
            running, "interrupted", active, stop, settled, WaitingToResume: parked);

    private static string Present(GoalResearchScheduleOverview? observed, bool italian = false) =>
        GoalResearchSavedCollectionPresenter.PresentStopObservation(Revision, Run, observed, italian);

    [Fact]
    public void Only_the_exact_current_active_claim_observes_Stop_and_parked_same_claim_is_not_terminal()
    {
        Assert.Equal("Stop is pending for this run.", Present(Read(true, active: Run, stop: true)));
        Assert.Equal("This run is still active; Stop is not confirmed.", Present(Read(true, active: Run)));
        Assert.Equal("This run is waiting to resume; Stop is not confirmed.", Present(Read(true, active: Run, parked: true)));
        Assert.Equal("Stop is pending for this run.", Present(Read(true, active: Run, stop: true, parked: true)));
        Assert.Equal(Unknown, Present(Read(true, active: OtherRun, stop: true)));
        Assert.Equal(Unknown, Present(Read(true, active: Run, stop: true, revision: "another-revision")));
    }

    [Fact]
    public void Polling_a_pending_stop_keeps_the_exact_run_fenced_across_later_reads()
    {
        bool ReadStop(bool retained, GoalResearchScheduleOverview? observed) =>
            GoalResearchSavedCollectionPresenter.RetainStopEvidence(retained, Revision, Run, observed);
        Assert.False(ReadStop(false, Read(true, active: OtherRun, stop: true)));
        Assert.False(ReadStop(false, Read(true, active: Run, stop: true, revision: "another-revision")));
        Assert.False(ReadStop(false, Read(true, active: Run, stop: true) with { StateUnavailable = true }));

        bool retained = ReadStop(false, Read(true, active: Run, stop: true, parked: true));
        Assert.True(retained);
        retained = ReadStop(retained, null);
        Assert.True(retained);
        var older = Read(true, active: Run);
        retained = ReadStop(retained, older);
        Assert.True(retained);
        Assert.False(!retained && GoalResearchSavedCollectionPresenter.MayRequestStop(Revision, Run, older));
        Assert.Contains("does not establish that Stop caused it", GoalResearchSavedCollectionPresenter.PresentRunObservation(
            Revision, Run, Read(false, settled: Run), false, afterStop: retained));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Exact_ended_observation_disallows_stop_after_a_stale_or_unavailable_poll(bool italian, bool afterStop)
    {
        var ended = Read(false, settled: Run);
        var active = Read(true, active: Run) with { LastCompletedCheckpoint = GoalResearchCheckpointNames.SourcesSaved };
        Assert.False(GoalResearchSavedCollectionPresenter.RetainEndedEvidence(false, Revision, Run, ended with { StateUnavailable = true }));
        Assert.False(GoalResearchSavedCollectionPresenter.RetainEndedEvidence(false, Revision, Run, Read(false, settled: OtherRun)));
        Assert.False(GoalResearchSavedCollectionPresenter.RetainEndedEvidence(false, Revision, Run, Read(false, settled: Run, revision: "other")));
        Assert.False(GoalResearchSavedCollectionPresenter.RetainEndedEvidence(false, Revision, Run, active));
        Assert.True(GoalResearchSavedCollectionPresenter.MayRequestStop(Revision, Run, active));

        bool retained = GoalResearchSavedCollectionPresenter.RetainEndedEvidence(false, Revision, Run, ended);
        Assert.True(retained);
        foreach (var reply in new[] { null, active, active with { StopRequested = true }, ended with { StateUnavailable = true } })
        {
            retained = GoalResearchSavedCollectionPresenter.RetainEndedEvidence(retained, Revision, Run, reply);
            Assert.True(retained);
            Assert.False(GoalResearchSavedCollectionPresenter.MayRequestStop(Revision, Run, reply, previouslyEnded: retained));
            Assert.Equal(italian
                    ? "Era già stato confermato che questa esecuzione era terminata. Non è stato possibile confermare lo stato più recente."
                    : "This run was previously confirmed to have ended. The latest status could not be confirmed.",
                GoalResearchSavedCollectionPresenter.PresentRunObservation(Revision, Run, reply, italian,
                    afterStop: afterStop, previouslyEnded: retained));
        }
        Assert.Equal(GoalResearchSavedCollectionPresenter.PresentRunObservation(Revision, Run, ended, italian, afterStop),
            GoalResearchSavedCollectionPresenter.PresentRunObservation(Revision, Run, ended, italian, afterStop,
                previouslyEnded: retained));
    }

    [Fact]
    public void Exact_matching_terminal_observation_does_not_infer_causation()
    {
        Assert.Equal("This run has ended. The recorded state does not establish that Stop caused it.",
            Present(Read(false, settled: Run)));
        Assert.Contains("non dimostra", Present(Read(false, settled: Run), italian: true));
    }

    [Fact]
    public void Another_terminal_or_conflicting_activity_does_not_confirm_this_run()
    {
        Assert.Equal(Unknown, Present(null));
        Assert.Equal(Unknown, Present(Read(false, settled: OtherRun)));
        Assert.Equal(Unknown, Present(Read(true, active: OtherRun, settled: Run)));
        Assert.Equal(Unknown, Present(Read(true, active: Run, settled: Run)));
        Assert.Equal(Unknown, Present(Read(true, active: Run, settled: Run, stop: true, parked: true)));
        Assert.Equal(Unknown, Present(Read(false, settled: Run, stop: true)));
        Assert.Equal(Unknown, Present(Read(false, active: OtherRun, settled: Run)));
        Assert.Equal(Unknown, GoalResearchSavedCollectionPresenter.PresentStopObservation(Revision, Guid.Empty,
            Read(false, settled: Guid.Empty), false));
    }

    [Fact]
    public void A_parked_run_on_a_paused_schedule_names_the_missing_enable_step_without_changing_Stop()
    {
        var paused = Read(true, active: Run, parked: true) with
        {
            Enabled = false, LastCompletedCheckpoint = GoalResearchCheckpointNames.SourcesSaved
        };
        string review = GoalResearchSavedCollectionPresenter.PresentRunObservation(Revision, Run, paused, false);
        Assert.Contains("Enable the schedule before it can resume.", review);
        Assert.Contains("Sources saved for this run.", review);
        Assert.Contains("Riattiva la pianificazione", GoalResearchSavedCollectionPresenter.PresentRunObservation(Revision, Run, paused, true));
        Assert.Contains("enable it before this run can resume", GoalResearchSavedCollectionPresenter.PresentParkedSchedule(paused, false));
        Assert.Contains("riattivala", GoalResearchSavedCollectionPresenter.PresentParkedSchedule(paused, true));
        Assert.True(GoalResearchSavedCollectionPresenter.MayRequestStop(Revision, Run, paused));
        Assert.Equal("This run is waiting while the schedule is paused. Stop is not confirmed.", Present(paused));
        Assert.Equal("Stop is pending for this run.", Present(paused with { StopRequested = true }));
        Assert.False(GoalResearchSavedCollectionPresenter.MayRequestStop(Revision, Run, paused with { StopRequested = true }));
        Assert.Equal("Waiting for the PC to resume", GoalResearchSavedCollectionPresenter.PresentParkedSchedule(paused with { Enabled = true }, false));
    }

    [Fact]
    public void Unavailable_state_has_no_exact_run_or_result_even_when_fields_look_coherent()
    {
        var active = Read(true, active: Run, parked: true) with
        {
            StateUnavailable = true, LastCompletedCheckpoint = GoalResearchCheckpointNames.EvidenceSelected
        };
        Assert.False(GoalResearchSavedCollectionPresenter.MatchesAvailableRevision(Revision, active));
        Assert.False(GoalResearchSavedCollectionPresenter.MayRequestStop(Revision, Run, active));
        Assert.Equal(Unknown, Present(active));
        Assert.Equal(Unknown, GoalResearchSavedCollectionPresenter.PresentRunObservation(Revision, Run, active, false));
        Assert.Equal("Run status unavailable", GoalResearchSavedCollectionPresenter.PresentParkedSchedule(active, false));

        var freshlySettled = SavedResult();
        Assert.Null(GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run,
            freshlySettled with { Overview = freshlySettled.Overview with { StateUnavailable = true } }, false));
        Assert.True(GoalResearchSavedCollectionPresenter.MatchesAvailableRevision(Revision, freshlySettled.Overview));
        Assert.False(GoalResearchSavedCollectionPresenter.MatchesAvailableRevision("different revision", freshlySettled.Overview));
    }

    [Fact]
    public void Desktop_rechecks_availability_before_review_and_after_schedule_change()
    {
        const string relative = "src/PaRuX.App/Views/WorkflowWorkspaceView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int detailCheck = view.IndexOf("MatchesReviewedApproval(selectedApproval, details.Overview)", StringComparison.Ordinal);
        int controls = view.IndexOf("Title = T(\"Review recurring research", StringComparison.Ordinal);
        int mutation = view.IndexOf("SetGoalResearchScheduleReviewedAsync(reviewPeer, revision,", controls, StringComparison.Ordinal);
        int confirmation = view.IndexOf("result.Matches(revision, proposed)", mutation, StringComparison.Ordinal);
        Assert.True(detailCheck >= 0 && controls > detailCheck && mutation > controls && confirmation > mutation);
        Assert.Contains("IsPrimaryButtonEnabled = policy.PolicyRevision.HasValue", view[controls..mutation]);
        Assert.Contains("policy.PolicyRevision is not long observedPolicyRevision", view[controls..mutation]);
        Assert.Contains("overview.ActiveRunId, overview.LastSettledRunId, overview.WaitingToResume, overview.StopRequested", view[controls..mutation]);
        Assert.Contains("PresentParkedSchedule(overview,", view);
        int poll = view.IndexOf("checkRun.Click +=", StringComparison.Ordinal);
        int retain = view.IndexOf("RetainStopEvidence(stopAttempted, revision, runId, latest)", poll, StringComparison.Ordinal);
        int render = view.IndexOf("afterStop: stopAttempted", retain, StringComparison.Ordinal);
        int enable = view.IndexOf("stopControl.IsEnabled = !stopAttempted", render, StringComparison.Ordinal);
        Assert.True(poll >= 0 && retain > poll && render > retain && enable > render);
    }

    private static GoalResearchScopeApproval ReviewedApproval =>
        new(Revision, new("fixture", new[] { "approved.example" }, 1), 60, default);

    private static GoalResearchScheduleDetails SavedResult(string outcome = "draft_ready", Guid? collectionRun = null,
        Guid? draftRun = null, string address = "https://approved.example/source")
    {
        var overview = Read(false, settled: Run) with { Approval = ReviewedApproval, LastOutcome = outcome, LocalDraft = true };
        var page = new GoalResearchPage(address, "Synthetic source", "A synthetic exact quotation.", false, default);
        var collection = new GoalResearchSavedCollection(collectionRun ?? Run, default,
            new GoalResearchBatchResult(new[] { page }, 1, 0, 0, 0));
        var draft = new GoalResearchSavedDraft(draftRun ?? Run, "ready",
            new[] { new GoalResearchDraftQuoteView(1, "A synthetic exact quotation.") },
            new[] { new GoalResearchDraftIdeaView("Draft idea", "Uncertain.", new[] { 1 }) });
        return new(overview, collection, new GoalResearchOwnerDraft("private fixture", 1, draft));
    }

    [Fact]
    public void Exact_settled_ready_review_returns_its_same_run_sources_and_local_draft()
    {
        var reply = SavedResult();
        var result = GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run, reply, false);
        Assert.NotNull(result);
        Assert.Same(reply.LastCollection, result.Value.Collection);
        Assert.Same(reply.OwnerDraft!.LastDraft, result.Value.Draft);
        Assert.Contains("from this exact run", result.Value.Summary);
        Assert.Equal("This run has ended. Its recorded outcome is shown below.",
            GoalResearchSavedCollectionPresenter.PresentRunObservation(Revision, Run, reply.Overview, false, exactResultShown: true));
    }

    [Theory]
    [InlineData("wrong-revision")]
    [InlineData("active-replacement")]
    [InlineData("wrong-host-scope")]
    [InlineData("pending-stop")]
    public void Same_id_or_payload_cannot_borrow_a_different_review_or_unsettled_claim(string drift)
    {
        var reply = SavedResult();
        var overview = drift switch
        {
            "wrong-revision" => reply.Overview with { Approval = ReviewedApproval with { Revision = "other-revision" } },
            "active-replacement" => reply.Overview with { ActiveRunId = OtherRun, Running = true },
            "wrong-host-scope" => reply.Overview with
                { Approval = ReviewedApproval with { Scope = ReviewedApproval.Scope with { ApprovedHosts = new[] { "other.example" } } } },
            "pending-stop" => reply.Overview with { StopRequested = true },
            _ => throw new InvalidOperationException()
        };
        Assert.Null(GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run,
            reply with { Overview = overview }, false));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void The_exact_saved_receipt_stays_reviewable_when_the_next_claim_starts(bool parked, bool nextStop)
    {
        var lastRun = SavedResult();
        var later = lastRun with { Overview = lastRun.Overview with
        {
            ActiveRunId = OtherRun, Running = true, WaitingToResume = parked, StopRequested = nextStop,
            LastSettledRunId = null, LastOutcome = null, LastCompletedCheckpoint = GoalResearchCheckpointNames.SourcesSaved
        } };
        var historical = GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run, later, false);
        Assert.NotNull(historical);
        Assert.Contains("exact earlier run", historical.Value.Summary);
        Assert.Same(lastRun.LastCollection, historical.Value.Collection);
        Assert.Same(lastRun.OwnerDraft!.LastDraft, historical.Value.Draft);
        Assert.Contains("A different run is now current", historical.Value.Summary);
        Assert.Contains("Un’altra esecuzione è ora quella corrente",
            GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run, later, true)!.Value.Summary);
        Assert.False(MayStop(later.Overview));
        Assert.False(GoalResearchSavedCollectionPresenter.RetainStopEvidence(false, Revision, Run, later.Overview));
        Assert.Null(GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, OtherRun, later, false));
    }

    [Theory]
    [InlineData("wrong-revision")]
    [InlineData("changed-scope")]
    [InlineData("missing-receipt")]
    [InlineData("foreign-receipt")]
    [InlineData("unapproved-source")]
    [InlineData("contradictory-settled-id")]
    [InlineData("contradictory-outcome")]
    [InlineData("empty-active-id")]
    [InlineData("state-unavailable")]
    public void Historical_sources_need_the_same_exact_receipt_and_a_coherent_new_claim(string drift)
    {
        var lastRun = SavedResult(collectionRun: drift == "foreign-receipt" ? OtherRun : null,
            address: drift == "unapproved-source" ? "https://other.example/source" : "https://approved.example/source");
        var overview = lastRun.Overview with { Running = true, ActiveRunId = OtherRun, LastSettledRunId = null, LastOutcome = null };
        overview = drift switch
        {
            "wrong-revision" => overview with { Approval = ReviewedApproval with { Revision = "drift" } },
            "changed-scope" => overview with { Approval = ReviewedApproval with { IntervalMinutes = 90 } },
            "contradictory-settled-id" => overview with { LastSettledRunId = Run },
            "contradictory-outcome" => overview with { LastOutcome = "draft_ready" },
            "empty-active-id" => overview with { ActiveRunId = Guid.Empty },
            "state-unavailable" => overview with { StateUnavailable = true },
            _ => overview
        };
        var newer = lastRun with { Overview = overview, LastCollection = drift == "missing-receipt" ? null : lastRun.LastCollection };
        Assert.Null(GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run, newer, false));
    }

    [Fact]
    public void Historical_sources_do_not_borrow_the_next_runs_draft()
    {
        var lastRun = SavedResult(draftRun: OtherRun);
        var overview = lastRun.Overview with { Running = true, ActiveRunId = OtherRun, LastSettledRunId = null, LastOutcome = null };
        var result = GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run,
            lastRun with { Overview = overview }, false);
        Assert.NotNull(result);
        Assert.Contains("exact earlier run", result.Value.Summary);
        Assert.Same(lastRun.LastCollection, result.Value.Collection);
        Assert.Null(result.Value.Draft);
    }

    [Theory]
    [InlineData("archived-collection")]
    [InlineData("unapproved-source")]
    [InlineData("failed")]
    [InlineData("interrupted")]
    [InlineData("unknown-outcome")]
    public void A_confirmed_end_cannot_show_archived_foreign_or_incomplete_output_as_this_run(string drift)
    {
        var reply = drift switch
        {
            "archived-collection" => SavedResult(collectionRun: OtherRun),
            "unapproved-source" => SavedResult(address: "https://other.example/source"),
            "failed" or "interrupted" => SavedResult(outcome: drift),
            _ => SavedResult(outcome: "future-value")
        };
        var result = GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run, reply, false);
        Assert.NotNull(result);
        Assert.Null(result.Value.Collection);
        Assert.Null(result.Value.Draft);
        if (drift == "failed") Assert.Contains("did not produce", result.Value.Summary);
        if (drift == "interrupted") Assert.Contains("interrupted", result.Value.Summary);
    }

    [Theory]
    [InlineData("no_evidence", false, "not enough eligible saved evidence")]
    [InlineData("model_unavailable", true, "local model did not return usable output")]
    [InlineData("rejected", true, "did not match the evidence format")]
    public void Exact_failed_run_explains_a_saved_draft_outcome_and_keeps_only_its_approved_sources(
        string outcome, bool keepSources, string expected)
    {
        var reply = SavedResult(outcome: "failed");
        var collection = reply.LastCollection!;
        if (!keepSources) collection = collection with { Result = collection.Result with { Pages = [] } };
        var owner = reply.OwnerDraft!;
        var exact = reply with
        {
            LastCollection = collection,
            OwnerDraft = owner with { LastDraft = new(Run, outcome) }
        };
        var result = GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run, exact, false);
        Assert.NotNull(result);
        Assert.Contains(expected, result.Value.Summary);
        Assert.Same(keepSources ? collection : null, result.Value.Collection);
        Assert.Null(result.Value.Draft);
    }

    [Theory]
    [InlineData("prior-collection")]
    [InlineData("prior-draft")]
    [InlineData("unapproved-source")]
    [InlineData("not-local-draft")]
    [InlineData("unexpected-outcome")]
    [InlineData("contradictory-payload")]
    public void An_unverified_draft_failure_cannot_explain_or_expose_saved_sources(string mismatch)
    {
        var reply = SavedResult(outcome: "failed", collectionRun: mismatch == "prior-collection" ? OtherRun : null,
            address: mismatch == "unapproved-source" ? "https://other.example/source" : "https://approved.example/source");
        var owner = reply.OwnerDraft!;
        var draft = new GoalResearchSavedDraft(mismatch == "prior-draft" ? OtherRun : Run, "model_unavailable");
        if (mismatch == "unexpected-outcome") draft = draft with { Outcome = "ready" };
        if (mismatch == "contradictory-payload") draft = draft with { Ideas = owner.LastDraft!.Ideas };
        var result = GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run,
            reply with { Overview = reply.Overview with { LocalDraft = mismatch != "not-local-draft" },
                OwnerDraft = owner with { LastDraft = draft } }, false);
        Assert.NotNull(result);
        Assert.Equal("Recorded result: this run did not produce a usable result.", result.Value.Summary);
        Assert.Null(result.Value.Collection);
        Assert.Null(result.Value.Draft);
    }

    [Fact]
    public void Exact_sources_are_kept_without_a_confirmed_same_run_draft()
    {
        var reply = SavedResult(draftRun: OtherRun);
        var result = GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run, reply, false);
        Assert.NotNull(result);
        Assert.NotNull(result.Value.Collection);
        Assert.Null(result.Value.Draft);
        Assert.Contains("draft could not be confirmed", result.Value.Summary);
    }

    [Theory]
    [InlineData("unmatched-quote")]
    [InlineData("wrong-page")]
    [InlineData("missing-citations")]
    [InlineData("unknown-citation")]
    [InlineData("duplicate-citation")]
    public void Ready_draft_requires_exact_saved_citations_without_hiding_confirmed_sources(string drift)
    {
        var reply = SavedResult();
        var owner = reply.OwnerDraft!;
        var draft = owner.LastDraft!;
        var idea = draft.Ideas![0];
        var changed = drift switch
        {
            "unmatched-quote" => draft with { Evidence = [new(1, "A different synthetic quotation.")] },
            "wrong-page" => draft with { Evidence = [draft.Evidence![0] with { SourceIndex = 2 }] },
            "missing-citations" => draft with { Ideas = [idea with { EvidenceIds = [] }] },
            "unknown-citation" => draft with { Ideas = [idea with { EvidenceIds = [2] }] },
            "duplicate-citation" => draft with { Ideas = [idea with { EvidenceIds = [1, 1] }] },
            _ => throw new InvalidOperationException()
        };
        var incomplete = reply with { OwnerDraft = owner with { LastDraft = changed } };
        var collection = reply.LastCollection!;
        Assert.Null(GoalResearchSavedCollectionPresenter.ReviewSavedDraft(changed, collection, ReviewedApproval.Scope));
        var exact = GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run, incomplete, false);
        Assert.NotNull(exact);
        Assert.Same(collection, exact.Value.Collection);
        Assert.Null(exact.Value.Draft);
    }

    [Fact]
    public void Historical_quotes_need_an_identified_approved_collection_and_no_evidence_remains_visible()
    {
        var reply = SavedResult();
        var draft = reply.OwnerDraft!.LastDraft!;
        var collection = reply.LastCollection!;
        var scope = ReviewedApproval.Scope;
        Assert.Same(draft, GoalResearchSavedCollectionPresenter.ReviewSavedDraft(draft, collection, scope));
        Assert.False(GoalResearchSavedCollectionPresenter.HasReviewableSavedSources(
            collection with { RunId = Guid.Empty }, scope, allowEmpty: true));
        Assert.False(GoalResearchSavedCollectionPresenter.HasReviewableSavedSources(
            SavedResult(address: "https://other.example/source").LastCollection!, scope, allowEmpty: true));
        var excessive = collection with { Result = collection.Result with { Pages = [collection.Result.Pages[0], collection.Result.Pages[0]] } };
        Assert.False(GoalResearchSavedCollectionPresenter.HasReviewableSavedSources(excessive, scope));
        var empty = collection with { Result = collection.Result with { Pages = [] } };
        Assert.Null(GoalResearchSavedCollectionPresenter.ReviewSavedDraft(draft, empty, scope));
        var noEvidence = draft with { Outcome = "no_evidence", Evidence = null, Ideas = null };
        Assert.Same(noEvidence, GoalResearchSavedCollectionPresenter.ReviewSavedDraft(noEvidence, empty, scope));
    }

    [Fact]
    public void Saved_output_from_before_the_current_active_run_is_explicitly_previous()
    {
        var archived = SavedResult(collectionRun: OtherRun);
        var active = Read(true, active: Run) with { Approval = ReviewedApproval };
        var observed = archived with { Overview = active };
        var result = GoalResearchSavedCollectionPresenter.Present(observed, false);
        Assert.NotNull(result);
        Assert.Equal("Sources retained from a previous run.", result.Value.Heading);
        Assert.Null(GoalResearchSavedCollectionPresenter.PresentExactRunResult(ReviewedApproval, Run, observed, false));
    }

    [Fact]
    public void Active_and_parked_runs_can_be_checked_before_stop_with_their_exact_saved_checkpoint()
    {
        var active = Read(true, active: Run) with { LastCompletedCheckpoint = GoalResearchCheckpointNames.SourcesSaved };
        var parked = active with { WaitingToResume = true, LastCompletedCheckpoint = GoalResearchCheckpointNames.EvidenceSelected };
        Assert.Equal("This run is active. Sources saved for this run.", PresentRun(active));
        Assert.Equal("This run is waiting to resume. Evidence selected and saved.", PresentRun(parked));
        Assert.Contains("Evidenze selezionate", PresentRun(parked, italian: true));
        Assert.Equal("This run is active.", PresentRun(active with { LastCompletedCheckpoint = "arbitrary text" }));
        Assert.True(MayStop(active));
        Assert.True(MayStop(parked));
        Assert.False(MayStop(parked with { StopRequested = true }));
    }

    [Fact]
    public void Settled_or_unconfirmed_observations_cannot_leave_stop_enabled_for_the_old_run()
    {
        var exactEnded = Read(false, settled: Run) with { LastCompletedCheckpoint = GoalResearchCheckpointNames.SourcesSaved };
        Assert.Equal("This run has ended. Reopen this schedule to see its recorded result.", PresentRun(exactEnded));
        Assert.False(MayStop(exactEnded));
        Assert.False(MayStop(null));
        Assert.False(MayStop(Read(true, active: OtherRun, settled: Run)));
        Assert.False(MayStop(Read(true, active: Run, revision: "another-revision")));
        Assert.Equal(Unknown, PresentRun(exactEnded with { Running = true, ActiveRunId = OtherRun }));
        Assert.Equal(Unknown, PresentRun(exactEnded with { Running = true, ActiveRunId = Run }));
    }

    private static string PresentRun(GoalResearchScheduleOverview? observed, bool italian = false) =>
        GoalResearchSavedCollectionPresenter.PresentRunObservation(Revision, Run, observed, italian);

    private static bool MayStop(GoalResearchScheduleOverview? observed) =>
        GoalResearchSavedCollectionPresenter.MayRequestStop(Revision, Run, observed);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stop_retires_an_owned_one_shot_or_watch_before_late_status_can_publish(bool follow)
    {
        var lane = new GoalResearchSavedCollectionPresenter.RunReviewReadLane();
        using var lifetime = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unblock = new TaskCompletionSource<GoalResearchScheduleDetails?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = Read(true, active: Run) with { Approval = ReviewedApproval };
        GoalResearchScheduleOverview? latest = active;
        int publishes = 0, stops = 0;
        var read = Assert.IsType<GoalResearchSavedCollectionPresenter.RunReviewReadLane.Lease>(
            lane.Begin(follow, lifetime.Token, TimeSpan.FromSeconds(30)));
        Task pending = GoalResearchSavedCollectionPresenter.ReadExactRunStatusAsync(ReviewedApproval, Run, follow,
            _ => { entered.SetResult(); return unblock.Task; }, details =>
            {
                publishes++;
                latest = details?.Overview;
                return true;
            }, () => read.IsCurrent, _ => throw new InvalidOperationException("Retired read cannot delay."), read.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.False(lane.TryAdmitStop(false, false, Revision, Run, latest, ended: false));
            Assert.True(read.IsCurrent); // No stop or read retirement on a replacement Core.
            if (lane.TryAdmitStop(true, false, Revision, Run, latest, ended: false)) stops++;
            Assert.Equal(1, stops);
            Assert.False(read.IsCurrent);
            Assert.True(read.Token.IsCancellationRequested);
            Assert.False(pending.IsCompleted); // Existing Stop does not wait for transport cancellation or a late reply.
            Assert.False(lane.TryAdmitStop(true, false, Revision, Run, latest, ended: false));
            await using var later = Assert.IsType<GoalResearchSavedCollectionPresenter.RunReviewReadLane.Lease>(
                lane.Begin(false, lifetime.Token, TimeSpan.FromSeconds(30)));
            unblock.SetResult(new(active, null));
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
            await read.DisposeAsync();
            Assert.True(later.IsCurrent);
            Assert.Equal(0, publishes);
            Assert.Same(active, latest);
        }
        finally
        {
            unblock.TrySetResult(null);
            await pending.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData("ended")]
    [InlineData("other-run")]
    [InlineData("stop-pending")]
    public async Task Completing_an_exact_read_retires_an_older_active_witness_when_not_stop_eligible(string state)
    {
        var lane = new GoalResearchSavedCollectionPresenter.RunReviewReadLane();
        await using var read = Assert.IsType<GoalResearchSavedCollectionPresenter.RunReviewReadLane.Lease>(
            lane.Begin(false, CancellationToken.None, TimeSpan.FromSeconds(30)));
        GoalResearchScheduleOverview? latest = Read(true, active: Run) with { Approval = ReviewedApproval };
        var observation = state switch
        {
            "ended" => Read(false, settled: Run) with { Approval = ReviewedApproval },
            "stop-pending" => latest with { StopRequested = true },
            "other-run" => latest with { ActiveRunId = OtherRun },
            _ => null
        };
        bool ended = false, attempted = false;
        await GoalResearchSavedCollectionPresenter.ReadExactRunStatusAsync(ReviewedApproval, Run, false,
            _ => Task.FromResult(observation is null ? null : new GoalResearchScheduleDetails(observation, null)),
            details =>
            {
                latest = details?.Overview;
                ended = GoalResearchSavedCollectionPresenter.RetainEndedEvidence(ended, Revision, Run, latest);
                attempted = GoalResearchSavedCollectionPresenter.RetainStopEvidence(attempted, Revision, Run, latest);
                return true;
            }, () => read.IsCurrent, _ => throw new InvalidOperationException("One-shot read cannot delay."), read.Token);
        Assert.False(lane.TryAdmitStop(true, attempted, Revision, Run, latest, ended));
        Assert.False(read.Token.IsCancellationRequested);
    }

    [Fact]
    public void Desktop_check_uses_only_the_existing_review_scoped_read_and_does_not_replay_stop()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "PaRuX.sln")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        string view = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Views", "WorkflowWorkspaceView.cs"));
        int begin = view.IndexOf("checkRun.Click +=", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int end = view.IndexOf("stop.Click +=", begin, StringComparison.Ordinal);
        Assert.True(end > begin);
        int controls = view.LastIndexOf("var statusReads = ", begin, StringComparison.Ordinal);
        Assert.True(controls >= 0);
        string check = view[controls..end];
        Assert.Contains("GetGoalResearchScheduleReviewedAsync(reviewPeer, revision, deadline.Token)", check);
        Assert.Contains("latest = exactDetails?.Overview;", check);
        Assert.Contains("deadline.Token.ThrowIfCancellationRequested();", check);
        Assert.Contains("PresentExactRunResult(approval, runId, exactDetails, italian)", check);
        Assert.Contains("resultPanel.Children.Clear();", check);
        int historical = check.IndexOf("exactResult is { Historical: true }", StringComparison.Ordinal);
        Assert.True(historical >= 0);
        int freeze = check.IndexOf("endedObserved = true;", historical, StringComparison.Ordinal);
        Assert.True(freeze > historical);

        Assert.Contains("revision, runId, latest, italian, afterStop: stopAttempted", check);
        Assert.Contains("approval, runId, follow, ReadStatusAsync, ShowRunStatus, OwnsStatusRead,", check);
        Assert.Contains("stopControl.IsEnabled = !stopAttempted", check);
        int retainEnd = check.IndexOf("RetainEndedEvidence(endedObserved, revision, runId, latest)", StringComparison.Ordinal);
        int updateLabel = check.IndexOf("previouslyEnded: endedObserved", retainEnd, StringComparison.Ordinal);
        Assert.True(retainEnd >= 0 && updateLabel > retainEnd);
        Assert.Contains("MayRequestStop(revision, runId, latest, previouslyEnded: endedObserved)", check);
        Assert.Contains("stopAttempted, revision, runId, latest, endedObserved)) return;", view[end..]);
        Assert.Contains("statusReads.TryAdmitStop(PaRuXServerController.TryReadReviewedCoreIdentity() == reviewPeer", view[end..]);
        Assert.Contains("statusReads.Begin(follow, reviewLifetime.Token", check);
        Assert.Contains("read.IsCurrent && OwnsReview()", check);
        Assert.Contains("if (OwnsStatusRead())", check);
        Assert.Contains("if (OwnsStatusRead() && stopControl != null)", check);
        Assert.DoesNotContain("stopControl.IsEnabled = false", check);

        Assert.DoesNotContain("Visibility = overview.StopRequested", view[..begin]);
        int method = view.IndexOf("private async Task ManageGoalSchedulesAsync()", StringComparison.Ordinal);
        int retire = view.IndexOf("void RetireReview()", method, StringComparison.Ordinal);
        int hook = view.IndexOf("RegisterPropertyChangedCallback(VisibilityProperty", method, StringComparison.Ordinal);
        int listRead = view.IndexOf("await WorkflowClient.Current.ListGoalResearchSchedulesReviewedAsync", method, StringComparison.Ordinal);
        int firstDetail = view.IndexOf("await WorkflowClient.Current.GetGoalResearchPolicyReviewAsync", method, StringComparison.Ordinal);
        Assert.True(method >= 0 && retire > method && hook > retire && listRead > hook && firstDetail > listRead && firstDetail < begin);
        Assert.Contains("reviewRetired = true;", view[retire..hook]);
        Assert.Contains("visitLifetime.Cancel();", view[retire..hook]);
        Assert.Contains("openDialog?.Hide();", view[retire..hook]);
        Assert.Contains("Unloaded += onReviewUnloaded;", view[retire..hook]);
        Assert.Contains("if (Visibility != Visibility.Visible) RetireReview();", view[hook..listRead]);
        Assert.Contains("if (!IsCurrentVisit()) return;", view[firstDetail..begin]);
        Assert.DoesNotContain("StopGoalResearchRunReviewedAsync", check);
        Assert.DoesNotContain("SetGoalResearchScheduleReviewedAsync", check);
        int afterStop = view.IndexOf("action = await review.ShowAsync();", end, StringComparison.Ordinal);
        Assert.True(afterStop > end);
        Assert.DoesNotContain("review.Hide()", view[end..afterStop]);
        Assert.Contains("stopAttempted = true;", view[end..afterStop]);
        Assert.Contains("if (OwnsReview() && PaRuXServerController.TryReadReviewedCoreIdentity() == reviewPeer)", view[end..afterStop]);
        Assert.Contains("checkRun.IsEnabled = false;", view[end..afterStop]);
        Assert.Contains("reviewLifetime.Cancel();", view[..begin]);
        int authority = view.IndexOf("if (!IsCurrentVisit()) return;", afterStop, StringComparison.Ordinal);
        int change = view.IndexOf("SetGoalResearchScheduleReviewedAsync(", afterStop, StringComparison.Ordinal);
        int dispose = view.IndexOf("UnregisterPropertyChangedCallback(VisibilityProperty, reviewVisibility);", afterStop, StringComparison.Ordinal);
        Assert.True(authority > afterStop && change > authority && dispose > change);
        Assert.Contains("review.Closed -= OnReviewClosed;", view[afterStop..authority]);
        Assert.Contains("TryReadReviewedCoreIdentity() is not { } reviewPeer", view[hook..listRead]);
        Assert.Contains("ListGoalResearchSchedulesReviewedAsync(reviewPeer, deadline.Token)", view[listRead..firstDetail]);
        Assert.Contains("StopGoalResearchRunReviewedAsync(reviewPeer, revision, runId, deadline.Token)", view[end..afterStop]);
        Assert.Contains("SetGoalResearchScheduleReviewedAsync(reviewPeer, revision,", view[change..dispose]);
        Assert.Contains("ReviseGoalResearchDraftAsync(reviewPeer, details)", view[authority..change]);
        int revision = view.IndexOf("private async Task ReviseGoalResearchDraftAsync(WorkflowQueueIdentity reviewPeer,", change, StringComparison.Ordinal);
        int next = view.IndexOf("private static bool MatchesReviewedScope(", revision, StringComparison.Ordinal);
        Assert.True(revision > change && next > revision);
        string revisionReview = view[revision..next];
        Assert.Contains("CreateGoalResearchDraftRevisionReviewedAsync(reviewPeer, request, deadline.Token)", revisionReview);
        Assert.Contains("GetGoalResearchScheduleReviewedAsync(reviewPeer, saved.Revision, deadline.Token)", revisionReview);
        Assert.Contains("GetGoalResearchPhoneGrantReviewedAsync(reviewPeer, saved.Revision, deadline.Token)", revisionReview);

        string client = File.ReadAllText(Path.Combine(directory.FullName, "src", "PaRuX.App", "Services", "WorkflowClient.cs"));
        int reviewed = client.IndexOf("private static async Task<T> SendReviewedScheduleAsync<T>", StringComparison.Ordinal);
        int unrelated = client.IndexOf("public Task DeleteAsync", reviewed, StringComparison.Ordinal);
        Assert.True(reviewed >= 0 && unrelated > reviewed);
        string transport = client[reviewed..unrelated];
        Assert.Contains("MediaCheckpointsClient.SendReviewedAsync<T>(peer, route, body, ct", transport);
        Assert.DoesNotContain("EnsureRunningAsync", transport);
        Assert.Equal(2, transport.Split("RequireReviewedSchedulePeer(peer);", StringSplitOptions.None).Length - 1);
    }
}
