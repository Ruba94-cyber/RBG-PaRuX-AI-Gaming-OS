using Microsoft.Extensions.Logging.Abstractions;
using PaRuX.Contracts;
using PaRuX.Server.Automation;
using PaRuX.Server.Workflow;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GoalResearchHostedServiceTests : IDisposable
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly string _root = Directory.CreateTempSubdirectory("parux-goal-tick-").FullName;
    private readonly Clock _clock = new();
    private readonly CancellationTokenSource _gaming = new();
    private readonly CancellationTokenSource _internet = new();
    private readonly AutomationPauseSignal _pause = new();
    private bool _available = true;

    private GoalResearchApprovalStore Approvals => new(Path.Combine(_root, "approvals"));
    private GoalResearchScheduleStore Schedules => new(Approvals, Path.Combine(_root, "schedules"), _clock);
    private string Approve(bool activate, string query = "public design research")
    {
        var revision = Approvals.Approve(new(new(query, ["one.example.com"], 4), 60, true)).Revision;
        if (activate) Schedules.SetEnabled(revision, true);
        return revision;
    }

    private GoalResearchHostedService Host(Func<string, int, CancellationToken, Task<List<WebSearchResult>>> search,
        Func<GoalResearchPageRequest, CancellationToken, Task<GoalResearchPage>>? read = null, TimeSpan? timeout = null,
        GoalResearchDraftPipeline? drafts = null, Func<string, CancellationToken, Task<PrintableModelResponse>>? design = null)
        => new(Schedules, () => _available && !_pause.IsPaused, () => (_gaming.Token, _internet.Token, _pause.Token),
            search, read ?? Page, _clock, timeout ?? TimeSpan.FromSeconds(90), NullLogger<GoalResearchHostedService>.Instance, drafts, design);

    private Task<GoalResearchPage> Page(GoalResearchPageRequest request, CancellationToken _) =>
        Task.FromResult(new GoalResearchPage(request.Url, "Source", "Bounded observation", false, _clock.Now));

    private static List<WebSearchResult> Leads() =>
        [new() { Url = "https://other.example.com/outside" }, new() { Url = "https://one.example.com/article" }];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replaced_consent_epoch_stops_before_the_next_read_without_waiting_for_old_token_cancellation(bool internet)
    {
        string revision = Approve(true);
        using var oldEpoch = new CancellationTokenSource();
        using var nextEpoch = new CancellationTokenSource();
        CancellationToken epoch = oldEpoch.Token;
        int searches = 0, reads = 0;
        using var host = new GoalResearchHostedService(Schedules, () => true,
            () => (default, internet ? epoch : default, internet ? default : epoch),
            (_, _, _) =>
            {
                searches++;
                // The new generation is visible, but cancellation of the old
                // source has not yet reached this async operation.
                epoch = nextEpoch.Token;
                return Task.FromResult(Leads());
            },
            (request, ct) => { reads++; return Page(request, ct); },
            _clock, TimeSpan.FromSeconds(90), NullLogger<GoalResearchHostedService>.Instance);

        _clock.Now = _clock.Now.AddHours(1);
        await host.TickAsync(default);

        Assert.False(oldEpoch.IsCancellationRequested);
        Assert.Equal(1, searches);
        Assert.Equal(0, reads);
        var saved = Assert.IsType<GoalResearchScheduleState>(Schedules.Read(revision));
        Assert.Null(saved.ActiveRun);
        Assert.Null(saved.LastCollection);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, saved.LastOutcome);
    }

    [Fact]
    public async Task Tick_uses_only_exact_enabled_scope_and_saves_observed_page_to_its_claim()
    {
        string enabled = Approve(true), disabled = Approve(false, "not enabled");
        var queries = new List<string>();
        var pages = new List<string>();
        using var host = Host((query, _, _) => { queries.Add(query); return Task.FromResult(Leads()); },
            (request, ct) => { pages.Add(request.Url); return Page(request, ct); });
        await host.TickAsync(default);
        Assert.Empty(queries);
        _clock.Now = _clock.Now.AddHours(1);
        await host.TickAsync(default);
        await host.TickAsync(default);
        Assert.Equal("public design research site:one.example.com", Assert.Single(queries));
        Assert.Equal("https://one.example.com/article", Assert.Single(pages));
        Assert.Null(Schedules.Read(disabled));
        var state = Schedules.Read(enabled)!;
        Assert.Equal(GoalResearchRunOutcome.Completed, state.LastOutcome);
        Assert.Equal(state.LastSettledRun, state.LastCollection!.Run);
        Assert.Equal("Bounded observation", Assert.Single(state.LastCollection.Result.Pages).Excerpt);
    }

    [Fact]
    public async Task Offline_ticks_settle_a_later_exact_stop_without_replaying_work_or_retiring_other_claims()
    {
        string stopped = ApproveDraft("First private test goal");
        string unstopped = ApproveDraft("Second private test goal");
        string due = Approve(true, "Ready but not admitted");
        _clock.Now = _clock.Now.AddHours(1);
        using var held = Assert.IsType<GoalResearchScheduleStore.ClaimedGoalResearchRun>(Schedules.TryClaim(stopped, allowLocalDraft: true));
        using var other = Assert.IsType<GoalResearchScheduleStore.ClaimedGoalResearchRun>(Schedules.TryClaim(unstopped, allowLocalDraft: true));
        var page = new GoalResearchPage("https://one.example.com/article", "Source", "Inert local observation", false, _clock.Now);
        var batch = new GoalResearchBatchResult([page], 1, 0, 0, 0);
        Assert.True(held.TryStageCollection(batch));
        Assert.True(other.TryStageCollection(batch));
        Assert.True(held.TryParkForAvailability());
        Assert.True(other.TryParkForAvailability());
        other.Dispose();

        _available = false;
        using var host = Host((_, _, _) => throw new Exception("Research must not start."),
            (_, _) => throw new Exception("Page read must not start."));
        await host.TickAsync(default); // Consume startup recovery before the operator presses Stop.
        Assert.True(Schedules.RequestRunStop(stopped, held.Claim.RunId, null, default));
        Assert.False(Schedules.RequestRunStop(unstopped, held.Claim.RunId, null, default));

        await host.TickAsync(default);
        Assert.Equal(held.Claim, Schedules.Read(stopped)!.ActiveRun);
        Assert.Equal(held.Claim.RunId, Schedules.Read(stopped)!.StopRequestedRunId);
        held.Dispose();

        await host.TickAsync(default);
        var settled = Schedules.Read(stopped)!;
        Assert.Equal(held.Claim, settled.LastSettledRun);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, settled.LastOutcome);
        Assert.Null(settled.ActiveRun);
        Assert.Null(settled.StagedCollection);
        Assert.Null(settled.StopRequestedRunId);
        Assert.False(settled.ParkedForAvailability);
        Assert.Equal(other.Claim, Schedules.Read(unstopped)!.ActiveRun);
        Assert.True(Schedules.Read(unstopped)!.ParkedForAvailability);
        Assert.NotNull(Schedules.Read(unstopped)!.StagedCollection);
        Assert.Null(Schedules.Read(due)!.ActiveRun);
        Assert.Equal(_clock.Now, Schedules.Read(due)!.NextDueUtc);
    }

    [Fact]
    public async Task Observed_universal_stop_retires_parked_draft_without_a_per_run_stop_or_replay()
    {
        string parkedRevision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        string dueRevision = Approve(true, "Unrelated due fixture");
        GoalResearchRunClaim previous;
        using (var published = Schedules.TryClaim(parkedRevision, allowLocalDraft: true)!)
        {
            previous = published.Claim;
            const string phrase = "A private synthetic prior observation.";
            var source = new GoalResearchPage("https://one.example.com/article", "Source", phrase, false, _clock.Now,
                new("2026-12-05", "date"));
            var draft = new GoalResearchDraft([new(1, phrase)], [new("Previous draft", "Unknown", [1])],
                "fixture.gguf", "fixture.gguf", false, false);
            Assert.True(published.TrySaveDraft(new([source], 1, 0, 0, 0),
                new(GoalResearchDraftOutcome.Ready, draft), default));
        }
        var due = _clock.Now = _clock.Now.AddHours(1);
        GoalResearchRunClaim exact;
        using (var run = Assert.IsType<GoalResearchScheduleStore.ClaimedGoalResearchRun>(
            Schedules.TryClaim(parkedRevision, allowLocalDraft: true)))
        {
            exact = run.Claim;
            var page = new GoalResearchPage("https://one.example.com/article", "Source", "Private local observation", false, _clock.Now);
            Assert.True(run.TryStageCollection(new([page], 1, 0, 0, 0)));
            Assert.True(run.TryParkForAvailability());
        }
        const string noReplay = "No provider, local model or due slot may run while blocked.";
        using var host = Host((_, _, _) => throw new Exception(noReplay), (_, _) => throw new Exception(noReplay),
            drafts: new GoalResearchDraftPipeline((_, _, _, _, _) => throw new Exception(noReplay)));
        _available = false;
        await host.TickAsync(default); // Passive first observation does not stop the checkpoint.
        Assert.Equal(exact, Schedules.Read(parkedRevision)!.ActiveRun);
        Assert.True(Schedules.Read(parkedRevision)!.ParkedForAvailability);

        _pause.IsPaused = true;
        await host.TickAsync(default);
        var stopped = Schedules.Read(parkedRevision)!;
        Assert.Equal(exact, stopped.LastSettledRun);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, stopped.LastOutcome);
        Assert.Null(stopped.ActiveRun);
        Assert.Equal(previous, stopped.LastCollection!.Run);
        Assert.Equal("Previous draft", stopped.LastCollection.DraftResult!.Draft!.Ideas.Single().Idea);
        Assert.Null(stopped.StagedCollection);
        Assert.False(stopped.ParkedForAvailability);
        Assert.Null(Schedules.Read(dueRevision)!.ActiveRun);
        Assert.Equal(due, Schedules.Read(dueRevision)!.NextDueUtc);
    }

    [Fact]
    public void Universal_stop_recovery_waits_for_the_exact_lease_and_refuses_a_later_claim()
    {
        string revision = ApproveDraft();
        var due = _clock.Now = _clock.Now.AddHours(1);
        using var run = Schedules.TryClaim(revision, allowLocalDraft: true)!;
        var page = new GoalResearchPage("https://one.example.com/article", "Source", "Private local observation", false, _clock.Now);
        Assert.True(run.TryStageCollection(new([page], 1, 0, 0, 0)));
        Assert.True(run.TryParkForAvailability());
        Schedules.ReconcileInterruptedRun(revision, globalStopObservedUtc: due.AddTicks(-1));
        Assert.Null(Schedules.Read(revision)!.StopRequestedRunId);
        Assert.Throws<IOException>(() => Schedules.ReconcileInterruptedRun(revision, globalStopObservedUtc: due));
        Assert.Equal(run.Claim, Schedules.Read(revision)!.ActiveRun);
        Assert.Equal(run.Claim.RunId, Schedules.Read(revision)!.StopRequestedRunId);
        Assert.True(run.MustStop);
        run.Dispose();
        Schedules.ReconcileInterruptedRun(revision, globalStopObservedUtc: due.AddTicks(-1));
        Assert.Equal(run.Claim, Schedules.Read(revision)!.ActiveRun);
        Schedules.ReconcileInterruptedRun(revision, globalStopObservedUtc: due);
        Assert.Equal(run.Claim, Schedules.Read(revision)!.LastSettledRun);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, Schedules.Read(revision)!.LastOutcome);

        _clock.Now = due.AddHours(1);
        using var later = Schedules.TryClaim(revision, allowLocalDraft: true)!;
        Assert.NotEqual(run.Claim.RunId, later.Claim.RunId);
        Schedules.ReconcileInterruptedRun(revision, globalStopObservedUtc: due);
        Assert.Equal(later.Claim, Schedules.Read(revision)!.ActiveRun);
        Assert.Null(Schedules.Read(revision)!.StopRequestedRunId);
        Assert.False(later.MustStop);
    }

    [Fact]
    public async Task Universal_stop_survives_a_busy_execution_lease_and_the_next_host_without_replaying_the_draft()
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        GoalResearchRunClaim previous;
        const string priorPhrase = "A private synthetic prior observation.";
        using (var complete = Schedules.TryClaim(revision, allowLocalDraft: true)!)
        {
            previous = complete.Claim;
            var priorSource = new GoalResearchPage("https://one.example.com/article", "Source", priorPhrase, false,
                _clock.Now, new("2026-12-05", "date"));
            var priorDraft = new GoalResearchDraft([new(1, priorPhrase)], [new("Prior private draft", "Unknown", [1])],
                "fixture.gguf", "fixture.gguf", false, false);
            Assert.True(complete.TrySaveDraft(new([priorSource], 1, 0, 0, 0),
                new(GoalResearchDraftOutcome.Ready, priorDraft), default));
        }
        _clock.Now = _clock.Now.AddHours(1);
        using var held = Schedules.TryClaim(revision, allowLocalDraft: true)!;
        var staged = new GoalResearchPage("https://one.example.com/article", "Source", "Private current observation",
            false, _clock.Now, new("2026-12-05", "date"));
        Assert.True(held.TryStageCollection(new([staged], 1, 0, 0, 0)));
        Assert.True(held.TryParkForAvailability());
        int calls = 0;
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) =>
        {
            calls++;
            return Task.FromResult<GoalResearchStageOutput?>(null);
        });
        GoalResearchHostedService Build() => Host((_, _, _) => { calls++; return Task.FromResult(Leads()); },
            (request, ct) => { calls++; return Page(request, ct); }, drafts: pipeline);
        _pause.IsPaused = true;
        using (var firstHost = Build())
            await firstHost.TickAsync(default); // The still-held lease refuses settlement, not STOP intent.
        var stopped = Schedules.Read(revision)!;
        Assert.Equal(held.Claim, stopped.ActiveRun);
        Assert.Equal(previous, stopped.LastCollection!.Run);
        Assert.Equal(0, calls);
        _pause.IsPaused = false;
        held.Dispose(); // Simulate the other Core releasing the exact abandoned claim.
        using (var secondHost = Build())
            await secondHost.TickAsync(default);

        var final = Schedules.Read(revision)!;
        Assert.Equal(0, calls);
        Assert.Equal(held.Claim.RunId, stopped.StopRequestedRunId);
        Assert.Null(final.ActiveRun);
        Assert.Null(final.StopRequestedRunId);
        Assert.Null(final.StagedCollection);
        Assert.False(final.ParkedForAvailability);
        Assert.Equal(held.Claim, final.LastSettledRun);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, final.LastOutcome);
        Assert.Equal(previous, final.LastCollection!.Run);
        Assert.Equal("Prior private draft", final.LastCollection.DraftResult!.Draft!.Ideas.Single().Idea);
    }

    [Theory]
    [InlineData("stop-pause", false)]
    [InlineData("stop-pause", true)]
    [InlineData("stop-replaced", false)]
    [InlineData("stop-replaced", true)]
    [InlineData("internet-replaced", false)]
    [InlineData("internet-replaced", true)]
    public async Task A_retired_consent_epoch_cannot_revive_this_hosts_parked_draft(string gate, bool holdLease)
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        using var gaming = new CancellationTokenSource();
        using var previous = new CancellationTokenSource();
        using var replacement = new CancellationTokenSource();
        CancellationToken epoch = previous.Token;
        CancellationToken gamingToken = gaming.Token;
        bool shouldPark = true;
        int reads = 0;
        using var host = new GoalResearchHostedService(Schedules, () =>
        {
            if (shouldPark && Schedules.Read(revision)?.StagedCollection is not null) gaming.Cancel();
            return !gamingToken.IsCancellationRequested && !_pause.IsPaused;
        }, () => (gamingToken, gate == "internet-replaced" ? epoch : default,
            gate == "stop-replaced" ? epoch : _pause.Token),
            (_, _, _) => shouldPark ? Task.FromResult(Leads()) : throw new Exception("No search replay."),
            (source, _) =>
            {
                reads++;
                return Page(source, default);
            }, _clock, TimeSpan.FromSeconds(90), NullLogger<GoalResearchHostedService>.Instance,
            new GoalResearchDraftPipeline((_, _, _, _, _) => throw new Exception("No local model may start.")));

        await host.TickAsync(default);
        var parked = Schedules.Read(revision)!;
        Assert.True(parked.ParkedForAvailability);
        Assert.NotNull(parked.StagedCollection);
        Assert.Equal(1, reads);

        using var holder = holdLease ? Schedules.TryClaim(revision, allowLocalDraft: true) : null;
        if (holdLease) Assert.Equal(parked.ActiveRun, holder!.Claim);
        if (gate == "stop-pause")
        {
            _pause.IsPaused = true;
            _pause.IsPaused = false; // No host tick while Stop is visibly closed.
        }
        else
        {
            // The replacement is visible before cancellation of the old source.
            epoch = replacement.Token;
        }
        shouldPark = false;
        gamingToken = CancellationToken.None;
        await host.TickAsync(default);
        if (holder is not null)
        {
            var stillHeld = Schedules.Read(revision)!;
            Assert.Equal(parked.ActiveRun, stillHeld.ActiveRun);
            Assert.Null(stillHeld.LastSettledRun);
            holder.Dispose();
            // A failed exact settlement does not re-open the old parked admission.
            epoch = previous.Token;
            await host.TickAsync(default);
        }

        var retired = Schedules.Read(revision)!;
        Assert.Equal(parked.ActiveRun, retired.LastSettledRun);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, retired.LastOutcome);
        Assert.Null(retired.LastCollection);
        Assert.Null(retired.ActiveRun);
        Assert.Null(retired.StagedCollection);
        Assert.Equal(1, reads);
        Assert.False(previous.IsCancellationRequested);
    }

    [Fact]
    public void A_retired_stop_epoch_does_not_replace_an_actively_held_or_newer_claim()
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        var store = Schedules;
        using var original = store.TryClaim(revision, allowLocalDraft: true)!;
        var page = new GoalResearchPage("https://one.example.com/article", "Source", "Synthetic local observation", false, _clock.Now);
        Assert.True(original.TryStageCollection(new([page], 1, 0, 0, 0)));
        Assert.True(original.TryParkForAvailability());
        Assert.Throws<IOException>(() => store.ReconcileRetiredConsentClaim(original.Claim));
        Assert.Equal(original.Claim, store.Read(revision)!.ActiveRun);
        original.Dispose();
        Assert.True(store.ReconcileRetiredConsentClaim(original.Claim));
        Assert.Equal(original.Claim, store.Read(revision)!.LastSettledRun);

        _clock.Now = _clock.Now.AddHours(1);
        using var replacement = store.TryClaim(revision, allowLocalDraft: true)!;
        Assert.True(store.ReconcileRetiredConsentClaim(original.Claim));
        Assert.NotEqual(original.Claim, replacement.Claim);
        Assert.Equal(replacement.Claim, store.Read(revision)!.ActiveRun);
    }

    [Theory]
    [InlineData("gaming")]
    [InlineData("internet")]
    [InlineData("unavailable")]
    [InlineData("stop")]
    public async Task A_closed_gate_leaves_the_due_slot_unclaimed(string closed)
    {
        var revision = Approve(true);
        var due = _clock.Now = _clock.Now.AddHours(1);
        if (closed == "gaming") _gaming.Cancel();
        if (closed == "internet") _internet.Cancel();
        if (closed == "unavailable") _available = false;
        if (closed == "stop") _pause.IsPaused = true;
        using var host = Host((_, _, _) => throw new Exception("Research must not start."));
        await host.TickAsync(default);
        Assert.Equal(due, Schedules.Read(revision)!.NextDueUtc);
        Assert.Null(Schedules.Read(revision)!.LastOutcome);
    }

    [Theory]
    [InlineData("gaming")]
    [InlineData("internet")]
    [InlineData("stop")]
    public async Task Offline_startup_settles_only_an_exact_orphan_without_replaying_work(string closed)
    {
        string abandoned = Approve(true), ready = Approve(true, "different scope");
        DateTimeOffset initialDue = _clock.Now = _clock.Now.AddHours(1);
        GoalResearchRunClaim prior;
        using (var claim = Assert.IsType<GoalResearchScheduleStore.ClaimedGoalResearchRun>(Schedules.TryClaim(abandoned)))
            prior = claim.Claim;
        _clock.Now = _clock.Now.AddHours(2);
        if (closed == "gaming") _gaming.Cancel();
        if (closed == "internet") _internet.Cancel();
        if (closed == "stop") _pause.IsPaused = true;

        using var host = Host((_, _, _) => throw new Exception("Recovery must not start a search."),
            (_, _) => throw new Exception("Recovery must not read a page."));
        await host.TickAsync(default);
        await host.TickAsync(default);

        var settled = Schedules.Read(abandoned)!;
        Assert.Null(settled.ActiveRun);
        Assert.Equal(prior, settled.LastSettledRun);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, settled.LastOutcome);
        Assert.Null(settled.LastCollection);
        Assert.Equal(_clock.Now.AddHours(1), settled.NextDueUtc);
        var untouched = Schedules.Read(ready)!;
        Assert.Null(untouched.ActiveRun);
        Assert.Null(untouched.LastOutcome);
        Assert.Equal(initialDue, untouched.NextDueUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_reuses_an_exact_saved_collection_without_network_unless_explicitly_stopped(bool stop)
    {
        string revision = ApproveDraft();
        string deviceId = Guid.NewGuid().ToString("N");
        Schedules.SetPhoneGrant(revision, deviceId, default, shareDraft: true);
        _clock.Now = _clock.Now.AddHours(1);
        var page = new GoalResearchPage("https://one.example.com/article", "Source", Passage, false, _clock.Now,
            new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"));
        GoalResearchRunClaim prior;
        using (var claim = Assert.IsType<GoalResearchScheduleStore.ClaimedGoalResearchRun>(
            Schedules.TryClaim(revision, allowLocalDraft: true)))
        {
            prior = claim.Claim;
            Assert.True(claim.TryStageCollection(new([page], 1, 0, 0, 0)));
            Assert.Throws<IOException>(() => Schedules.TryClaim(revision, allowLocalDraft: true));
            if (stop) Assert.True(Schedules.RequestRunStop(revision, prior.RunId, null, default));
        }
        _clock.Now = _clock.Now.AddHours(2);
        _available = false;
        int localCalls = 0;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
        {
            localCalls++;
            return Task.FromResult<GoalResearchStageOutput?>(
                new(stage == GoalResearchStage.ExtractEvidence ? Evidence : Idea, "fixture.gguf", "standard", false));
        });
        using var host = Host((_, _, _) => throw new Exception("Recovery must not start a search."),
            (_, _) => throw new Exception("Recovery must not read a page."), drafts: pipeline);
        await host.TickAsync(default);
        Assert.Equal(0, localCalls);
        var waiting = Schedules.Read(revision)!;
        Assert.Null(waiting.LastCollection);
        Assert.Null(GoalResearchScheduleView.Read(Approvals, Schedules, revision)!.LastCollection);
        var phone = GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, deviceId, canChange: true)!;
        Assert.Null(phone.LastCollection);
        Assert.Null(phone.LastDraft);
        if (!stop)
        {
            Assert.Equal(prior, waiting.ActiveRun);
            Assert.Equal(page, Assert.Single(waiting.StagedCollection!.Result.Pages));
        }
        else
        {
            Assert.Null(waiting.ActiveRun);
            Assert.Null(waiting.StagedCollection);
            Assert.Equal(GoalResearchRunOutcome.Interrupted, waiting.LastOutcome);
        }

        _available = true;
        await host.TickAsync(default);
        await host.TickAsync(default);
        var settled = Schedules.Read(revision)!;
        Assert.Null(settled.ActiveRun);
        Assert.Null(settled.StagedCollection);
        Assert.Equal(prior, settled.LastSettledRun);
        Assert.Equal(_clock.Now.AddHours(1), settled.NextDueUtc);
        Assert.Equal(stop ? 0 : 2, localCalls);
        if (stop) Assert.Null(settled.LastCollection);
        else
        {
            Assert.Equal(GoalResearchRunOutcome.Completed, settled.LastOutcome);
            Assert.Equal(page, Assert.Single(settled.LastCollection!.Result.Pages));
        }
    }

    [Fact]
    public async Task Offline_startup_retries_only_after_the_live_research_lease_releases()
    {
        var revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        using var claim = Assert.IsType<GoalResearchScheduleStore.ClaimedGoalResearchRun>(Schedules.TryClaim(revision));
        _internet.Cancel();
        using var host = Host((_, _, _) => throw new Exception("Recovery must not start new work."));

        await host.TickAsync(default);
        Assert.Equal(claim.Claim, Schedules.Read(revision)!.ActiveRun);
        Assert.Null(Schedules.Read(revision)!.LastOutcome);

        claim.Dispose();
        await host.TickAsync(default);
        var ended = Schedules.Read(revision)!;
        Assert.Null(ended.ActiveRun);
        Assert.Equal(claim.Claim, ended.LastSettledRun);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, ended.LastOutcome);
    }

    [Fact]
    public async Task Offline_startup_retry_parks_the_exact_usable_checkpoint_without_dispatch()
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        using var claim = Assert.IsType<GoalResearchScheduleStore.ClaimedGoalResearchRun>(
            Schedules.TryClaim(revision, allowLocalDraft: true));
        var page = new GoalResearchPage("https://one.example.com/article", "Source", Passage, false, _clock.Now,
            new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"));
        Assert.True(claim.TryStageCollection(new([page], 1, 0, 0, 0)));
        _available = false;
        using var host = Host((_, _, _) => throw new Exception("Recovery must not search."),
            (_, _) => throw new Exception("Recovery must not read."));
        await host.TickAsync(default);
        Assert.False(Schedules.Read(revision)!.ParkedForAvailability);
        claim.Dispose();

        await host.TickAsync(default);
        var parked = Schedules.Read(revision)!;
        Assert.Equal(claim.Claim, parked.ActiveRun);
        Assert.True(parked.ParkedForAvailability);
        Assert.Equal(page, Assert.Single(parked.StagedCollection!.Result.Pages));
        Assert.Null(parked.LastCollection);
        await host.TickAsync(default);
        Assert.Equal(claim.Claim, Schedules.Read(revision)!.ActiveRun);
    }

    [Fact]
    public async Task Offline_startup_retry_never_settles_a_replacement_claim()
    {
        string revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        using var initial = Assert.IsType<GoalResearchScheduleStore.ClaimedGoalResearchRun>(Schedules.TryClaim(revision));
        _available = false;
        using var host = Host((_, _, _) => throw new Exception("Recovery must not dispatch."));
        await host.TickAsync(default);
        initial.Dispose();

        Schedules.ReconcileInterruptedRun(revision);
        _clock.Now = _clock.Now.AddHours(2);
        GoalResearchRunClaim replacement;
        using (var later = Assert.IsType<GoalResearchScheduleStore.ClaimedGoalResearchRun>(Schedules.TryClaim(revision)))
            replacement = later.Claim;

        await host.TickAsync(default);
        await host.TickAsync(default);
        var untouched = Schedules.Read(revision)!;
        Assert.Equal(replacement, untouched.ActiveRun);
        Assert.Null(untouched.LastSettledRun);
        Assert.Null(untouched.LastOutcome);
        Assert.False(untouched.ParkedForAvailability);
    }

    [Theory]
    [InlineData("gaming")]
    [InlineData("internet")]
    [InlineData("stop-and-resume")]
    [InlineData("late-content")]
    public async Task Inflight_shutdown_never_creates_a_successful_receipt(string signal)
    {
        var revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = Host((_, _, _) => Task.FromResult(Leads()), async (request, ct) =>
        {
            entered.SetResult();
            if (signal == "late-content") await release.Task;
            else await Task.Delay(Timeout.Infinite, ct);
            return await Page(request, ct);
        });
        var ticking = host.TickAsync(default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        if (signal == "gaming") _gaming.Cancel();
        if (signal is "internet" or "late-content") _internet.Cancel();
        if (signal == "stop-and-resume") { _pause.IsPaused = true; _pause.IsPaused = false; }
        release.SetResult();
        await ticking.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(Schedules.Read(revision)!.LastCollection);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, Schedules.Read(revision)!.LastOutcome);
    }

    [Fact]
    public async Task An_empty_search_is_honest_and_only_one_due_scope_runs_per_tick()
    {
        string a = Approve(true), b = Approve(true, "second topic");
        _clock.Now = _clock.Now.AddHours(1);
        int searchCount = 0;
        using var host = Host((_, _, _) => { searchCount++; return Task.FromResult(new List<WebSearchResult>()); });
        await host.TickAsync(default);
        Assert.Equal(1, searchCount);
        await host.TickAsync(default);
        Assert.Equal(2, searchCount);
        foreach (var revision in new[] { a, b })
        {
            var state = Schedules.Read(revision)!;
            Assert.Equal(GoalResearchRunOutcome.Failed, state.LastOutcome);
            Assert.Empty(state.LastCollection!.Result.Pages);
        }
    }

    [Fact]
    public async Task A_gaming_marker_observed_between_requests_is_latched()
    {
        var revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        using var host = Host((_, _, _) =>
        {
            _available = false;
            return Task.FromResult(Leads());
        }, (_, _) => throw new Exception("The marker must prevent reading."));
        await host.TickAsync(default);
        Assert.Null(Schedules.Read(revision)!.LastCollection);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, Schedules.Read(revision)!.LastOutcome);
    }

    [Fact]
    public async Task The_tick_deadline_cancels_the_collection_without_success()
    {
        var revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        using var host = Host(async (_, _, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return Leads();
        }, timeout: TimeSpan.FromMilliseconds(50));
        await host.TickAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(GoalResearchRunOutcome.Interrupted, Schedules.Read(revision)!.LastOutcome);
        Assert.Null(Schedules.Read(revision)!.LastCollection);
    }

    [Fact]
    public async Task Exact_run_stop_cancels_an_inflight_read_without_pausing_future_runs()
    {
        var revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var host = Host((_, _, _) => Task.FromResult(Leads()), async (request, ct) =>
        {
            reading.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return await Page(request, ct);
        });
        var ticking = host.TickAsync(default);
        await reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var active = Schedules.Read(revision)!.ActiveRun!;
        Assert.False(Schedules.RequestRunStop(revision, Guid.NewGuid(), null, default));
        Assert.False(ticking.IsCompleted);
        Assert.True(Schedules.RequestRunStop(revision, active.RunId, null, default));
        await ticking.WaitAsync(TimeSpan.FromSeconds(5));
        var settled = Schedules.Read(revision)!;
        Assert.True(settled.Enabled);
        Assert.Equal(_clock.Now.AddHours(1), settled.NextDueUtc);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, settled.LastOutcome);
        Assert.Equal(active, settled.LastSettledRun);
        Assert.Null(settled.LastCollection);
        Assert.Null(settled.StopRequestedRunId);
    }

    [Fact]
    public async Task Recovery_of_interrupted_draft_does_not_require_a_model_pipeline_or_replay()
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        GoalResearchRunClaim abandoned;
        using (var run = Schedules.TryClaim(revision, allowLocalDraft: true)!)
            abandoned = run.Claim;
        _clock.Now = _clock.Now.AddHours(2);
        int searchCalls = 0;
        using var host = Host((_, _, _) => { searchCalls++; return Task.FromResult(Leads()); });
        await host.TickAsync(default);
        var recovered = Schedules.Read(revision)!;
        Assert.Equal(0, searchCalls);
        Assert.Equal(abandoned, recovered.LastSettledRun);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, recovered.LastOutcome);
        Assert.Null(recovered.ActiveRun);
        Assert.Null(recovered.LastCollection);
        Assert.Equal(_clock.Now.AddHours(1), recovered.NextDueUtc);
        _clock.Now = recovered.NextDueUtc!.Value;
        await host.TickAsync(default);
        Assert.Equal(0, searchCalls);
        Assert.Null(Schedules.Read(revision)!.ActiveRun);
    }

    [Fact]
    public async Task A_backward_clock_at_publication_preserves_previous_collection_and_settles_exact_run()
    {
        string revision = Approve(true);
        var firstDue = _clock.Now = _clock.Now.AddHours(1);
        using var first = Host((_, _, _) => Task.FromResult(Leads()));
        await first.TickAsync(default);
        var previouslySaved = Schedules.Read(revision)!.LastCollection!;
        var secondDue = _clock.Now = firstDue.AddHours(1);
        using var second = Host((_, _, _) => Task.FromResult(Leads()), async (request, ct) =>
        {
            var page = await Page(request, ct);
            _clock.Now = secondDue.AddTicks(-1);
            return page;
        });
        await second.TickAsync(default);
        var settled = Schedules.Read(revision)!;
        Assert.Equal(GoalResearchRunOutcome.Interrupted, settled.LastOutcome);
        Assert.Null(settled.ActiveRun);
        Assert.Equal(secondDue, settled.LastSettledRun!.ClaimedUtc);
        Assert.Equal(secondDue.AddHours(1), settled.NextDueUtc);
        Assert.Equal(previouslySaved.Run, settled.LastCollection!.Run);
        Assert.Equal(previouslySaved.SavedUtc, settled.LastCollection.SavedUtc);
    }

    [Theory]
    [InlineData(false, false, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, true)]
    public async Task Completed_local_text_survives_gaming_interruption_without_resynthesis_or_replay(bool social, bool stop, bool damaged, bool stale)
    {
        var request = new GoalResearchDraftRecipe(1, DraftGoal, 1, social ? ApproveGoalResearchDraftRequest.SocialPostFormat : null);
        string revision = Approvals.ApproveDraft(new(new("public design research", ["one.example.com"], 4), 60, true),
            request, true).Revision;
        Schedules.SetEnabled(revision, true);
        _clock.Now = _clock.Now.AddHours(1);
        using var gaming = new CancellationTokenSource();
        int models = 0, searches = 0, reads = 0;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
        {
            models++;
            string data = stage == GoalResearchStage.ExtractEvidence ? Evidence : social
                ? """[{"hook":"What changed?","body":"Try a lightweight mount.","callToAction":"Check the source.","uncertainty":"Weight has not been measured here.","evidence":[1]}]"""
                : Idea;
            return Task.FromResult<GoalResearchStageOutput?>(new(data, "fixture.gguf", "standard", false));
        });
        bool shouldPark = !stale;
        using (var host = new GoalResearchHostedService(Schedules, () =>
        {
            if (shouldPark && Schedules.Read(revision)?.StagedDraft is not null) gaming.Cancel();
            return !gaming.IsCancellationRequested;
        }, () => (gaming.Token, CancellationToken.None, CancellationToken.None),
            (_, _, _) => { searches++; return Task.FromResult(Leads()); },
            (source, _) =>
            {
                reads++;
                return Task.FromResult(new GoalResearchPage(source.Url, "Fixture", Passage, false, _clock.Now,
                    new("2026-12-05", "date")));
            },
            _clock, TimeSpan.FromSeconds(90), NullLogger<GoalResearchHostedService>.Instance, pipeline))
        {
            if (stale)
            {
                await host.TickAsync(default); // Keep one verified result before the next pending run.
                Assert.NotNull(Schedules.Read(revision)!.LastCollection);
                shouldPark = true;
                _clock.Now = _clock.Now.AddHours(1);
            }
            await host.TickAsync(default);
        }

        var parked = Schedules.Read(revision)!;
        Assert.True(parked.ParkedForAvailability);
        Assert.NotNull(parked.StagedExtraction);
        Assert.NotNull(parked.StagedDraft);
        var previous = parked.LastCollection;
        if (stale)
        {
            Assert.NotNull(previous);
            Assert.NotEqual(parked.ActiveRun, previous.Run);
        }
        else Assert.Null(previous); // It is not a displayed result before the commit.
        Assert.Equal(stale ? 4 : 2, models);
        Assert.Equal(stale ? 2 : 1, searches);
        Assert.Equal(stale ? 2 : 1, reads);
        string text = parked.StagedDraft.Draft.Ideas.Single().Idea;

        if (stop) Assert.True(Schedules.RequestRunStop(revision, parked.ActiveRun!.RunId, null, default));
        if (damaged)
        {
            string path = Path.Combine(_root, "schedules", revision + ".json");
            string original = File.ReadAllText(path);
            string changed = original.Replace("Weight has not been measured here.", "A different observation.", StringComparison.Ordinal);
            Assert.NotEqual(original, changed);
            File.WriteAllText(path, changed);
            Assert.Throws<InvalidOperationException>(() => Schedules.Read(revision));
            Assert.Equal(changed, File.ReadAllText(path));
        }
        _clock.Now = stale ? _clock.Now.AddDays(40) : _clock.Now.AddMinutes(2);
        const string noReplay = "No model, search or read should run after this exact local checkpoint.";
        using var resumed = Host((_, _, _) => throw new Exception(noReplay), (_, _) => throw new Exception(noReplay),
            drafts: new GoalResearchDraftPipeline((_, _, _, _, _) => throw new Exception(noReplay)));
        await resumed.TickAsync(default);
        if (damaged)
        {
            Assert.Throws<InvalidOperationException>(() => Schedules.Read(revision));
            return;
        }
        var settled = Schedules.Read(revision)!;
        Assert.Equal(parked.ActiveRun, settled.LastSettledRun);
        Assert.Null(settled.ActiveRun);
        Assert.Null(settled.StagedDraft);
        if (stop || stale)
        {
            Assert.Equal(previous?.Run, settled.LastCollection?.Run);
            Assert.Equal(previous?.DraftResult?.Draft?.Ideas.Single().Idea,
                settled.LastCollection?.DraftResult?.Draft?.Ideas.Single().Idea);
            Assert.Equal(GoalResearchRunOutcome.Interrupted, settled.LastOutcome);
        }
        else
        {
            Assert.Equal(GoalResearchRunOutcome.Completed, settled.LastOutcome);
            Assert.Equal(text, settled.LastCollection!.DraftResult!.Draft!.Ideas.Single().Idea);
        }
    }

    private const string DraftGoal = "Private brief for an exhibition.";
    private const string Passage = "The museum tested lightweight replica mounts.";
    private const string Evidence = "[1]";
    private const string Idea = """[{"idea":"Try a lightweight mount.","uncertainty":"Weight has not been measured here.","evidence":[1]}]""";

    private string ApproveDraft(string goal = DraftGoal)
    {
        var approval = Approvals.ApproveDraft(new(new("public design research", ["one.example.com"], 4), 60, true),
            new(1, goal, 1), true);
        Schedules.SetEnabled(approval.Revision, true);
        return approval.Revision;
    }

    [Fact]
    public async Task Scheduled_draft_keeps_collection_but_does_not_dispatch_expired_evidence()
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) =>
            throw new InvalidOperationException("Expired evidence must not reach a model."));
        using var host = Host((_, _, _) => Task.FromResult(Leads()), (request, _) =>
        {
            var retrieved = _clock.Now;
            var publication = GoalResearchPublicationMetadata.Parse(
                retrieved.AddDays(-30).UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture), retrieved);
            Assert.NotNull(publication);
            _clock.Now = retrieved.AddMinutes(1);
            return Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, retrieved, publication));
        }, drafts: pipeline);

        await host.TickAsync(default);
        var collection = Schedules.Read(revision)!.LastCollection!;
        Assert.Equal(Passage, Assert.Single(collection.Result.Pages).Excerpt);
        Assert.Equal(GoalResearchDraftOutcome.NoEvidence, collection.DraftResult!.Outcome);
        Assert.Null(collection.DraftResult.Draft);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Opted_in_schedule_persists_draft_result_with_same_sources_and_no_public_goal_leak(bool modelAvailable)
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        List<GoalResearchStage> stages = [];
        var pipeline = new GoalResearchDraftPipeline((stage, goal, _, _, _) =>
        {
            Assert.Equal(DraftGoal, goal);
            stages.Add(stage);
            return Task.FromResult<GoalResearchStageOutput?>(!modelAvailable ? null :
                new(stage == GoalResearchStage.ExtractEvidence ? Evidence : Idea, "fixture.gguf", "standard", false));
        });
        using var host = Host((query, _, _) =>
        {
            Assert.Equal("public design research site:one.example.com", query);
            return Task.FromResult(Leads());
        }, (request, _) => Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now,
                new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"))),
            drafts: pipeline);
        await host.TickAsync(default);
        var state = Schedules.Read(revision)!;
        Assert.Equal(state.LastSettledRun, state.LastCollection!.Run);
        Assert.Equal(Passage, Assert.Single(state.LastCollection.Result.Pages).Excerpt);
        Assert.Equal(modelAvailable ? GoalResearchRunOutcome.Completed : GoalResearchRunOutcome.Failed, state.LastOutcome);
        Assert.Equal(modelAvailable ? GoalResearchDraftOutcome.Ready : GoalResearchDraftOutcome.ModelUnavailable,
            state.LastCollection.DraftResult!.Outcome);
        Assert.Equal(modelAvailable ? 2 : 1, stages.Count);
        if (!modelAvailable) Assert.Null(state.LastCollection.DraftResult.Draft);
        else Assert.Equal(Passage, Assert.Single(state.LastCollection.DraftResult.Draft!.Evidence).Quote);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    public async Task Completed_extraction_resumes_only_synthesis_if_current_and_not_stopped(bool stopped, bool expired, bool unavailableRestart)
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        using var shutdown = new CancellationTokenSource();
        var synthesisEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        List<GoalResearchStage> initialStages = [];
        var firstPipeline = new GoalResearchDraftPipeline(async (stage, _, _, _, token) =>
        {
            initialStages.Add(stage);
            if (stage == GoalResearchStage.ExtractEvidence)
                return new(Evidence, "initial-extract.gguf", "standard", false);
            synthesisEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        });
        using var initial = Host((_, _, _) => Task.FromResult(Leads()),
            (request, _) => Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now,
                new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"))),
            drafts: firstPipeline);
        Task running = initial.TickAsync(shutdown.Token);
        GoalResearchRunClaim prior;
        try
        {
            await synthesisEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var inProgress = Schedules.Read(revision)!;
            prior = Assert.IsType<GoalResearchRunClaim>(inProgress.ActiveRun);
            var checkpoint = Assert.IsType<GoalResearchExtractionCheckpoint>(inProgress.StagedExtraction);
            Assert.Equal(Passage, Assert.Single(checkpoint.Extraction.Evidence).Quote);
            Assert.Null(inProgress.LastCollection);
            Assert.Null(GoalResearchScheduleView.Read(Approvals, Schedules, revision)!.LastCollection);
            if (stopped) Assert.True(Schedules.RequestRunStop(revision, prior.RunId, null, default));
        }
        finally
        {
            await shutdown.CancelAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(new[] { GoalResearchStage.ExtractEvidence, GoalResearchStage.SynthesizeDraft }, initialStages);
        var settledOrParked = Schedules.Read(revision)!;
        Assert.Equal(!stopped, settledOrParked.ParkedForAvailability);
        Assert.Equal(!stopped, settledOrParked.StagedExtraction is not null);

        _clock.Now = expired ? _clock.Now.AddDays(31) : _clock.Now.AddMinutes(2);
        List<GoalResearchStage> resumedStages = [];
        var secondPipeline = new GoalResearchDraftPipeline((stage, _, _, data, _) =>
        {
            resumedStages.Add(stage);
            Assert.Equal(GoalResearchStage.SynthesizeDraft, stage);
            Assert.Contains(Passage, data, StringComparison.Ordinal);
            return Task.FromResult<GoalResearchStageOutput?>(new(Idea, "resumed-synthesis.gguf", "reasoning", false));
        });
        using var next = Host((_, _, _) => throw new InvalidOperationException("Research must not be repeated."),
            (_, _) => throw new InvalidOperationException("Reading must not be repeated."), drafts: secondPipeline);
        if (unavailableRestart) _available = false;
        await next.TickAsync(default);
        var finished = Schedules.Read(revision)!;
        Assert.Equal(stopped || expired ? GoalResearchRunOutcome.Interrupted : GoalResearchRunOutcome.Completed, finished.LastOutcome);
        Assert.Equal(prior, finished.LastSettledRun);
        Assert.Null(finished.StagedExtraction);
        if (stopped || expired)
        {
            Assert.Empty(resumedStages);
            Assert.Null(finished.LastCollection);
            return;
        }
        Assert.Equal(GoalResearchStage.SynthesizeDraft, Assert.Single(resumedStages));
        var draft = Assert.IsType<GoalResearchDraft>(finished.LastCollection?.DraftResult?.Draft);
        Assert.Equal("initial-extract.gguf", draft.ExtractionModel);
        Assert.Equal("resumed-synthesis.gguf", draft.SynthesisModel);
        Assert.Equal(Passage, Assert.Single(draft.Evidence).Quote);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Orphaned_printable_text_resumes_design_without_repeating_models_or_search(bool stopped)
    {
        string revision = ApproveDraft("Propose a 3D printable mount.");
        string phone = Guid.NewGuid().ToString("N");
        Schedules.SetPhoneGrant(revision, phone, default, shareDraft: true);
        _clock.Now = _clock.Now.AddHours(1);
        var page = new GoalResearchPage("https://one.example.com/article", "Source", Passage, false, _clock.Now,
            new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"));
        var result = new GoalResearchBatchResult([page], 1, 0, 0, 0);
        GoalResearchRunClaim prior;
        using (var claim = Assert.IsType<GoalResearchScheduleStore.ClaimedGoalResearchRun>(
            Schedules.TryClaim(revision, allowLocalDraft: true)))
        {
            prior = claim.Claim;
            Assert.True(claim.TryStageCollection(result));
            var text = new GoalResearchDraft([new(1, Passage)], [new("Try a lightweight mount.", "Not measured.", [1])],
                "fixture.gguf", "fixture.gguf", false, false, PrintableDesignRequested: true);
            Assert.True(claim.TryStagePrintableDraft(text, _clock.Now));
            Assert.Null(GoalResearchScheduleView.Read(Approvals, Schedules, revision)!.LastCollection);
            Assert.Null(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, phone, true)!.LastDraft);
            if (stopped) Assert.True(Schedules.RequestRunStop(revision, prior.RunId, phone, default));
        }

        _clock.Now = _clock.Now.AddHours(2);
        _available = false;
        int designs = 0;
        var noRepeat = new GoalResearchDraftPipeline((_, _, _, _, _) =>
            throw new InvalidOperationException("Checkpoint recovery must not call the draft model."));
        using var host = Host((_, _, _) => throw new InvalidOperationException("Checkpoint recovery must not search."),
            (_, _) => throw new InvalidOperationException("Checkpoint recovery must not read pages."), drafts: noRepeat,
            design: (idea, _) =>
            {
                designs++;
                Assert.Equal("Try a lightweight mount.", idea);
                return Task.FromResult(new PrintableModelResponse { StlBase64 = "c3Rs", PreviewPngBase64 = "cG5n" });
            });
        await host.TickAsync(default);
        Assert.Equal(0, designs);
        var waiting = Schedules.Read(revision)!;
        Assert.Equal(stopped ? null : prior, waiting.ActiveRun);
        Assert.Equal(!stopped, waiting.ParkedForAvailability);
        _available = true;
        await host.TickAsync(default);
        var finished = Schedules.Read(revision)!;
        Assert.Equal(prior, finished.LastSettledRun);
        Assert.Null(finished.StagedCollection);
        Assert.Null(finished.StagedDraft);
        Assert.Equal(stopped ? GoalResearchRunOutcome.Interrupted : GoalResearchRunOutcome.Completed, finished.LastOutcome);
        Assert.Equal(stopped ? 0 : 1, designs);
        if (!stopped)
        {
            var saved = Assert.IsType<GoalResearchCollectionReceipt>(finished.LastCollection);
            Assert.Equal(page, Assert.Single(saved.Result.Pages));
            Assert.Equal(Passage, Assert.Single(saved.DraftResult!.Draft!.Evidence).Quote);
            Assert.NotNull(Assert.Single(saved.DraftResult.Draft.Ideas).StlFile);
        }
        else Assert.Null(finished.LastCollection);
    }

    [Theory]
    [InlineData("gaming", true)]
    [InlineData("shutdown", true)]
    [InlineData("explicit-stop", false)]
    [InlineData("internet-off", false)]
    public async Task A_confirmed_temporary_gate_parks_a_checkpoint_but_stop_and_revocation_settle(
        string interrupt, bool shouldResume)
    {
        string revision = ApproveDraft("Propose a 3D printable mount.");
        string phone = Guid.NewGuid().ToString("N");
        Schedules.SetPhoneGrant(revision, phone, default, shareDraft: true);
        _clock.Now = _clock.Now.AddHours(1);
        using var gaming = new CancellationTokenSource();
        using var internet = new CancellationTokenSource();
        using var shutdown = new CancellationTokenSource();
        CancellationToken gamingGate = gaming.Token, internetGate = internet.Token;
        int localCalls = 0, searchCalls = 0, pageCalls = 0, designCalls = 0;
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
        {
            localCalls++;
            return Task.FromResult<GoalResearchStageOutput?>(new(stage == GoalResearchStage.ExtractEvidence ? Evidence : Idea,
                "fixture.gguf", "standard", false));
        });
        using var host = new GoalResearchHostedService(Schedules,
            () => !gamingGate.IsCancellationRequested && !internetGate.IsCancellationRequested,
            () => (gamingGate, internetGate, CancellationToken.None),
            (_, _, _) => { searchCalls++; return Task.FromResult(Leads()); },
            (request, _) =>
            {
                pageCalls++;
                return Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now,
                    new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date")));
            },
            _clock, TimeSpan.FromSeconds(90), NullLogger<GoalResearchHostedService>.Instance, pipeline, async (_, ct) =>
            {
                if (++designCalls == 1)
                {
                    if (interrupt == "explicit-stop")
                    {
                        var active = Schedules.Read(revision)!.ActiveRun!;
                        Assert.True(Schedules.RequestRunStop(revision, active.RunId, null, default));
                    }
                    if (interrupt == "shutdown") await shutdown.CancelAsync();
                    else if (interrupt == "internet-off")
                    {
                        await internet.CancelAsync();
                        await gaming.CancelAsync();
                    }
                    else await gaming.CancelAsync();
                    ct.ThrowIfCancellationRequested();
                }
                Assert.False(Schedules.Read(revision)!.ParkedForAvailability);
                return new PrintableModelResponse { StlBase64 = "c3Rs", PreviewPngBase64 = "cG5n" };
            });

        await host.TickAsync(shutdown.Token);
        var interrupted = Schedules.Read(revision)!;
        Assert.Null(interrupted.LastCollection);
        Assert.Equal(shouldResume, interrupted.ActiveRun is not null);
        Assert.Equal(shouldResume, interrupted.StagedDraft is not null);
        Assert.Equal(shouldResume, interrupted.ParkedForAvailability);
        var owner = GoalResearchScheduleView.Read(Approvals, Schedules, revision)!;
        var shared = GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, phone, canChange: true)!;
        Assert.Equal(shouldResume, owner.Overview.WaitingToResume);
        Assert.Equal(shouldResume, shared.Overview.Schedule.WaitingToResume);
        Assert.Equal(shouldResume, shared.Overview.Schedule.Running);
        Assert.Equal(interrupted.ActiveRun?.RunId, shared.Overview.Schedule.ActiveRunId);
        Assert.Null(shared.LastDraft);
        var json = System.Text.Json.JsonSerializer.Serialize(shared,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        using var wire = System.Text.Json.JsonDocument.Parse(json);
        var schedule = wire.RootElement.GetProperty("overview").GetProperty("schedule");
        Assert.Equal(shouldResume, schedule.TryGetProperty("waitingToResume", out var waitingFlag));
        if (shouldResume) Assert.True(waitingFlag.GetBoolean());
        Assert.DoesNotContain("staged", json, StringComparison.OrdinalIgnoreCase);
        Assert.Null(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, Guid.NewGuid().ToString("N"), true));
        Assert.Equal(shouldResume ? null : GoalResearchRunOutcome.Interrupted, interrupted.LastOutcome);
        Assert.Equal(1, designCalls);

        // A closed Gaming/Internet epoch cannot dispatch the parked task.
        if (interrupt != "shutdown") await host.TickAsync(default);
        Assert.Equal(1, designCalls);
        gamingGate = CancellationToken.None; // Gaming resume does not replace the Internet consent generation.
        await host.TickAsync(default);

        var final = Schedules.Read(revision)!;
        Assert.Null(final.ActiveRun);
        Assert.Null(final.StagedDraft);
        Assert.False(final.ParkedForAvailability);
        Assert.Equal(1, searchCalls);
        Assert.Equal(1, pageCalls);
        Assert.Equal(2, localCalls);
        Assert.Equal(shouldResume ? 2 : 1, designCalls);
        if (shouldResume)
        {
            Assert.Equal(GoalResearchRunOutcome.Completed, final.LastOutcome);
            Assert.Equal(interrupted.ActiveRun, final.LastCollection!.Run);
        }
        else Assert.Null(final.LastCollection);
    }

    [Theory]
    [InlineData("marker", true)]
    [InlineData("marker-internet-epoch", false)]
    [InlineData("marker-current-internet", false)]
    [InlineData("marker-replaced-internet-epoch", false)]
    [InlineData("marker-replaced-stop-epoch", false)]
    [InlineData("marker-global-stop", false)]
    [InlineData("marker-owner-stop", false)]
    [InlineData("generic-unavailable", false)]
    public async Task Positive_marker_without_gaming_token_parks_only_the_unrevoked_exact_checkpoint(
        string interruption, bool shouldPark)
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        using var abort = new CancellationTokenSource();
        var synthesisEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var newInternet = new CancellationTokenSource();
        using var newStop = new CancellationTokenSource();
        var existingInternet = _internet.Token;
        int pulse = 0, genericUnavailable = 0, currentInternetClosed = 0, markerObservations = 0, searches = 0, reads = 0;
        int replaceInternet = 0, replaceStop = 0;
        GoalResearchRunClaim? currentRun = null;
        bool Marker()
        {
            // The fake marker is gone before cancellation settles in RunAsync. Its cause
            // must be retained by the execution, not guessed from later availability.
            if (Interlocked.Exchange(ref pulse, 0) == 0) return false;
            Interlocked.Increment(ref markerObservations);
            if (interruption == "marker-internet-epoch") _internet.Cancel();
            if (interruption == "marker-current-internet") Volatile.Write(ref currentInternetClosed, 1);
            if (interruption == "marker-replaced-internet-epoch")
            {
                Assert.False(existingInternet.IsCancellationRequested);
                Assert.False(newInternet.IsCancellationRequested);
                Volatile.Write(ref replaceInternet, 1);
            }
            if (interruption == "marker-replaced-stop-epoch")
            {
                Assert.False(_pause.Token.IsCancellationRequested);
                Assert.False(newStop.IsCancellationRequested);
                Volatile.Write(ref replaceStop, 1);
            }
            if (interruption == "marker-global-stop")
            {
                _pause.IsPaused = true;
                _pause.IsPaused = false; // The originally captured epoch still forbids parking.
            }
            if (interruption == "marker-owner-stop")
                Assert.True(Schedules.RequestRunStop(revision, currentRun!.RunId, null, default));
            return true;
        }

        var pipeline = new GoalResearchDraftPipeline(async (stage, _, _, _, token) =>
        {
            if (stage == GoalResearchStage.ExtractEvidence) return new(Evidence, "extract.gguf", "standard", false);
            synthesisEntered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        });
        using var initial = new GoalResearchHostedService(Schedules,
            () => Volatile.Read(ref genericUnavailable) == 0,
            () => (CancellationToken.None, Volatile.Read(ref currentInternetClosed) != 0
                ? new CancellationToken(true) : Volatile.Read(ref replaceInternet) != 0 ? newInternet.Token : existingInternet,
                Volatile.Read(ref replaceStop) != 0 ? newStop.Token : _pause.Token),
            (_, _, _) => { searches++; return Task.FromResult(Leads()); },
            (request, _) =>
            {
                reads++;
                return Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now,
                    new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date")));
            }, _clock, TimeSpan.FromSeconds(90), NullLogger<GoalResearchHostedService>.Instance, pipeline,
            gamingMarkerActive: Marker);

        Task running = initial.TickAsync(abort.Token);
        try
        {
            await synthesisEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var inProgress = Schedules.Read(revision)!;
            currentRun = Assert.IsType<GoalResearchRunClaim>(inProgress.ActiveRun);
            Assert.NotNull(inProgress.StagedCollection);
            Assert.NotNull(inProgress.StagedExtraction);
            if (interruption == "generic-unavailable") Volatile.Write(ref genericUnavailable, 1);
            else Volatile.Write(ref pulse, 1);
            await running.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally
        {
            if (!running.IsCompleted) await abort.CancelAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(10));
        }

        var state = Schedules.Read(revision)!;
        Assert.Equal(interruption == "generic-unavailable" ? 0 : 1, markerObservations);
        Assert.Equal(shouldPark, state.ParkedForAvailability);
        Assert.Equal(shouldPark, state.StagedCollection is not null);
        Assert.Equal(shouldPark, state.StagedExtraction is not null);
        Assert.Null(state.LastCollection);
        Assert.Equal(1, searches);
        Assert.Equal(1, reads);

        if (!shouldPark)
        {
            Assert.Null(state.ActiveRun);
            Assert.Equal(currentRun, state.LastSettledRun);
            Assert.Equal(GoalResearchRunOutcome.Interrupted, state.LastOutcome);
            return;
        }

        Assert.Equal(currentRun, state.ActiveRun);
        Assert.Null(state.LastOutcome);
        int resumedStages = 0;
        var resumePipeline = new GoalResearchDraftPipeline((stage, _, _, data, _) =>
        {
            resumedStages++;
            Assert.Equal(GoalResearchStage.SynthesizeDraft, stage);
            Assert.Contains(Passage, data, StringComparison.Ordinal);
            return Task.FromResult<GoalResearchStageOutput?>(new(Idea, "resume.gguf", "standard", false));
        });
        using var resumed = Host((_, _, _) => throw new Xunit.Sdk.XunitException("A parked run must not restart its search."),
            (_, _) => throw new Xunit.Sdk.XunitException("A parked run must not reread sources."), drafts: resumePipeline);
        await resumed.TickAsync(default);

        var completed = Schedules.Read(revision)!;
        Assert.Equal(1, resumedStages);
        Assert.Equal(GoalResearchRunOutcome.Completed, completed.LastOutcome);
        Assert.Equal(currentRun, completed.LastCollection!.Run);
        Assert.Null(completed.ActiveRun);
    }

    [Fact]
    public async Task Positive_marker_during_unfinished_collection_never_replays_external_search()
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        int marker = 0, searches = 0;
        var unusedPipeline = new GoalResearchDraftPipeline((_, _, _, _, _) =>
            throw new Xunit.Sdk.XunitException("The incomplete search must not enter the draft pipeline."));
        using var initial = new GoalResearchHostedService(Schedules, () => true, () => (default, default, default),
            (_, _, _) => { searches++; Volatile.Write(ref marker, 1); return Task.FromResult(Leads()); },
            (_, _) => throw new Xunit.Sdk.XunitException("The phase gate must stop before reading pages."),
            _clock, TimeSpan.FromSeconds(90), NullLogger<GoalResearchHostedService>.Instance, unusedPipeline,
            gamingMarkerActive: () => Interlocked.Exchange(ref marker, 0) != 0);
        await initial.TickAsync(default);
        var state = Schedules.Read(revision)!;
        Assert.Equal(1, searches);
        Assert.Null(state.ActiveRun);
        Assert.Null(state.StagedCollection);
        Assert.False(state.ParkedForAvailability);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, state.LastOutcome);
        using var next = Host((_, _, _) => throw new Xunit.Sdk.XunitException("No unfinished search can be replayed."),
            drafts: unusedPipeline);
        await next.TickAsync(default);
        Assert.Equal(state.LastSettledRun, Schedules.Read(revision)!.LastSettledRun);
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("changed-preview")]
    [InlineData("stop")]
    public async Task Parked_printable_run_reuses_only_exact_pairs_without_exposing_pending_files(string action)
    {
        const string firstIdea = "Try a lightweight mount.";
        const string laterIdea = "Try an adjustable prop.";
        const string bothIdeas = """
            [{"idea":"Try a lightweight mount.","uncertainty":"Weight has not been measured here.","evidence":[1]},
             {"idea":"Try an adjustable prop.","uncertainty":"Travel has not been measured here.","evidence":[1]}]
            """;
        var approval = Approvals.ApproveDraft(new(new("public design research", ["one.example.com"], 4), 60, true),
            new(1, "Propose STL designs for a mount.", 2), true);
        string revision = approval.Revision;
        string phone = Guid.NewGuid().ToString("N");
        Schedules.SetEnabled(revision, true);
        Schedules.SetPhoneGrant(revision, phone, default, shareDraft: true);
        _clock.Now = _clock.Now.AddHours(1);
        int searches = 0, inference = 0;
        var designs = new List<string>();
        using var gaming = new CancellationTokenSource();
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
        {
            inference++;
            return Task.FromResult<GoalResearchStageOutput?>(new(stage == GoalResearchStage.ExtractEvidence ? Evidence : bothIdeas,
                "fixture.gguf", "standard", false));
        });
        GoalResearchHostedService NewHost(CancellationToken game) => new(Schedules, () => !game.IsCancellationRequested,
            () => (game, CancellationToken.None, CancellationToken.None),
            (_, _, _) => { searches++; return Task.FromResult(Leads()); },
            (request, _) => Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now,
                new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"))),
            _clock, TimeSpan.FromSeconds(90), NullLogger<GoalResearchHostedService>.Instance, pipeline, async (idea, ct) =>
            {
                designs.Add(idea);
                if (designs.Count == 2)
                {
                    Assert.Equal(laterIdea, idea);
                    await gaming.CancelAsync();
                    ct.ThrowIfCancellationRequested();
                }
                return new PrintableModelResponse { StlBase64 = "c3Rs", PreviewPngBase64 = "cG5n" };
            });

        using (var host = NewHost(gaming.Token)) await host.TickAsync(default);
        var parked = Schedules.Read(revision)!;
        Assert.True(parked.ParkedForAvailability);
        var pair = Assert.Single(parked.StagedDraft!.PrintableProgress!.Pairs);
        Assert.Equal(0, pair.IdeaIndex);
        Assert.All(parked.StagedDraft.Draft.Ideas, idea => Assert.Null(idea.StlFile));
        Assert.Null(GoalResearchScheduleView.ReadForPhone(Approvals, Schedules, revision, phone, canChange: true)!.LastDraft);
        Assert.Null(parked.LastCollection);
        string original = Path.Combine(Schedules.ObjectsDirectory(revision), pair.StlFile);
        string preview = Path.ChangeExtension(original, ".png");
        Assert.Equal("stl", await File.ReadAllTextAsync(original));
        Assert.Equal("png", await File.ReadAllTextAsync(preview));
        if (action == "changed-preview") await File.WriteAllTextAsync(preview, "bad"); // Same length, wrong SHA-256.
        if (action == "stop") Assert.True(Schedules.RequestRunStop(revision, parked.ActiveRun!.RunId, null, default));

        using (var resumed = NewHost(default)) await resumed.TickAsync(default);
        var final = Schedules.Read(revision)!;
        Assert.Null(final.ActiveRun);
        Assert.Null(final.StagedDraft);
        Assert.Equal(parked.ActiveRun, final.LastSettledRun);
        Assert.False(final.ParkedForAvailability);
        Assert.Equal(1, searches);
        Assert.Equal(2, inference);
        if (action == "stop")
        {
            Assert.Equal(GoalResearchRunOutcome.Interrupted, final.LastOutcome);
            Assert.Null(final.LastCollection);
            Assert.False(File.Exists(original));
            Assert.False(File.Exists(preview));
            Assert.Equal(new[] { firstIdea, laterIdea }, designs);
            return;
        }

        Assert.Equal(GoalResearchRunOutcome.Completed, final.LastOutcome);
        var published = final.LastCollection!.DraftResult!.Draft!.Ideas;
        Assert.Equal(2, published.Count);
        Assert.NotNull(published[1].StlFile);
        if (action == "changed-preview")
        {
            Assert.Equal(new[] { firstIdea, laterIdea, firstIdea, laterIdea }, designs);
            Assert.NotEqual(pair.StlFile, published[0].StlFile);
            Assert.Equal("bad", await File.ReadAllTextAsync(preview));
            Assert.Equal("stl", await File.ReadAllTextAsync(original));
        }
        else
        {
            Assert.Equal(new[] { firstIdea, laterIdea, laterIdea }, designs);
            Assert.Equal(pair.StlFile, published[0].StlFile);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Draft_save_keeps_only_the_proven_new_or_previous_pair_and_leaves_unowned_files(bool reject)
    {
        string revision = ApproveDraft("Propose a 3D printable mount.");
        _clock.Now = _clock.Now.AddHours(1);
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
            Task.FromResult<GoalResearchStageOutput?>(new(stage == GoalResearchStage.ExtractEvidence ? Evidence : Idea,
                "fixture.gguf", "standard", false)));
        int designs = 0;
        using var host = Host((_, _, _) => Task.FromResult(Leads()),
            (request, _) => Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now,
                new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"))),
            drafts: pipeline, design: (_, _) =>
            {
                var pending = Assert.IsType<GoalResearchDraftCheckpoint>(Schedules.Read(revision)!.StagedDraft);
                Assert.Equal("Try a lightweight mount.", Assert.Single(pending.Draft.Ideas).Idea);
                if (++designs == 2 && reject) _clock.Now = _clock.Now.AddMinutes(-1);
                return Task.FromResult(new PrintableModelResponse { StlBase64 = "c3Rs", PreviewPngBase64 = "cG5n" });
            });

        string folder = Schedules.ObjectsDirectory(revision);
        await host.TickAsync(default);
        var before = Schedules.Read(revision)!;
        Assert.Equal(GoalResearchRunOutcome.Completed, before.LastOutcome);
        string previous = Assert.Single(before.LastCollection!.DraftResult!.Draft!.Ideas).StlFile!;
        string previousStl = Path.Combine(folder, previous);
        string previousPreview = Path.ChangeExtension(previousStl, ".png");
        Assert.Equal("stl", await File.ReadAllTextAsync(previousStl));
        Assert.Equal("png", await File.ReadAllTextAsync(previousPreview));

        string unowned = Path.Combine(folder, "idea-9-11223344.stl");
        await File.WriteAllTextAsync(unowned, "unowned");
        _clock.Now = before.NextDueUtc!.Value;
        await host.TickAsync(default);
        var after = Schedules.Read(revision)!;
        Assert.Equal(2, designs);
        Assert.Equal("unowned", await File.ReadAllTextAsync(unowned));
        Assert.Equal(3, Directory.GetFiles(folder).Length);
        string kept = Assert.Single(after.LastCollection!.DraftResult!.Draft!.Ideas).StlFile!;
        if (reject)
        {
            Assert.Equal(GoalResearchRunOutcome.Interrupted, after.LastOutcome);
            Assert.Equal(before.LastCollection.Run, after.LastCollection.Run);
            Assert.NotEqual(before.LastCollection.Run, after.LastSettledRun);
            Assert.Equal(previous, kept);
        }
        else
        {
            Assert.Equal(GoalResearchRunOutcome.Completed, after.LastOutcome);
            Assert.NotEqual(before.LastCollection.Run, after.LastCollection.Run);
            Assert.Equal(after.LastCollection.Run, after.LastSettledRun);
            Assert.NotEqual(previous, kept);
            Assert.False(File.Exists(previousStl));
            Assert.False(File.Exists(previousPreview));
        }
        string keptStl = Path.Combine(folder, kept);
        Assert.Equal("stl", await File.ReadAllTextAsync(keptStl));
        Assert.Equal("png", await File.ReadAllTextAsync(Path.ChangeExtension(keptStl, ".png")));
    }

    [Fact]
    public async Task Text_only_3d_goal_saves_the_draft_without_running_the_printable_designer()
    {
        string revision = ApproveDraft("Find trends in 3D printing without generating files.");
        _clock.Now = _clock.Now.AddHours(1);
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
            Task.FromResult<GoalResearchStageOutput?>(new(stage == GoalResearchStage.ExtractEvidence ? Evidence : Idea,
                "fixture.gguf", "standard", false)));
        using var host = Host((_, _, _) => Task.FromResult(Leads()),
            (request, _) => Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now,
                new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"))),
            drafts: pipeline, design: (_, _) => throw new InvalidOperationException("Text-only goal must not start design."));

        await host.TickAsync(default);
        var state = Schedules.Read(revision)!;
        Assert.Equal(GoalResearchRunOutcome.Completed, state.LastOutcome);
        var draft = state.LastCollection!.DraftResult!.Draft!;
        Assert.False(draft.PrintableDesignRequested);
        Assert.Null(Assert.Single(draft.Ideas).StlFile);
        Assert.False(Directory.Exists(Schedules.ObjectsDirectory(revision)));
    }

    [Fact]
    public async Task Printing_goal_keeps_text_and_the_missing_asset_fact_when_designer_is_unavailable()
    {
        string revision = ApproveDraft("Propose useful ideas for 3D printing.");
        _clock.Now = _clock.Now.AddHours(1);
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) =>
            Task.FromResult<GoalResearchStageOutput?>(new(stage == GoalResearchStage.ExtractEvidence ? Evidence : Idea,
                "fixture.gguf", "standard", false)));
        using var host = Host((_, _, _) => Task.FromResult(Leads()),
            (request, _) => Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now,
                new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"))),
            drafts: pipeline);
        await host.TickAsync(default);
        var desk = GoalResearchScheduleView.Read(Approvals, Schedules, revision)!.OwnerDraft!.LastDraft!;
        Assert.Equal("ready", desk.Outcome);
        Assert.True(desk.PrintableDesignRequested);
        var idea = Assert.Single(desk.Ideas!);
        Assert.Null(idea.StlPath);
        Assert.False(idea.PrintablePairRecorded);
    }

    [Fact]
    public async Task Scheduled_draft_keeps_undated_source_receipt_but_does_not_invoke_local_model()
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) =>
            throw new InvalidOperationException("The model must not see an undated page."));
        using var host = Host((_, _, _) => Task.FromResult(Leads()),
            (request, _) => Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now)),
            drafts: pipeline);
        await host.TickAsync(default);
        var saved = Schedules.Read(revision)!.LastCollection!;
        Assert.Equal(Passage, Assert.Single(saved.Result.Pages).Excerpt);
        Assert.Equal(GoalResearchDraftOutcome.NoEvidence, saved.DraftResult!.Outcome);
        Assert.Null(saved.DraftResult.Draft);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_refuses_persisted_draft_with_wrong_quote_or_wrong_run(bool wrongQuote)
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        var pipeline = new GoalResearchDraftPipeline((stage, _, _, _, _) => Task.FromResult<GoalResearchStageOutput?>(
            new(stage == GoalResearchStage.ExtractEvidence ? Evidence : Idea, "fixture.gguf", "standard", false)));
        using var host = Host((_, _, _) => Task.FromResult(Leads()),
            (request, _) => Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now,
                new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"))),
            drafts: pipeline);
        await host.TickAsync(default);
        Assert.Equal(GoalResearchRunOutcome.Completed, Schedules.Read(revision)!.LastOutcome);
        string file = Path.Combine(_root, "schedules", revision + ".json");
        var data = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        if (wrongQuote)
            data["LastCollection"]!["DraftResult"]!["Draft"]!["Evidence"]![0]!["Quote"] = "This was never printed in the article.";
        else
            data["LastCollection"]!["Run"]!["RunId"] = Guid.NewGuid().ToString();
        File.WriteAllText(file, data.ToJsonString());
        Assert.Throws<InvalidOperationException>(() => Schedules.Read(revision));
    }

    [Fact]
    public async Task Stop_between_stages_refuses_synthesis_and_keeps_cadence()
    {
        string revision = ApproveDraft();
        _clock.Now = _clock.Now.AddHours(1);
        int calls = 0;
        var pipeline = new GoalResearchDraftPipeline((_, _, _, _, _) =>
        {
            calls++;
            var run = Schedules.Read(revision)!.ActiveRun!;
            Assert.True(Schedules.RequestRunStop(revision, run.RunId, null, default));
            return Task.FromResult<GoalResearchStageOutput?>(new(Evidence, "fixture.gguf", "fast", false));
        });
        using var host = Host((_, _, _) => Task.FromResult(Leads()),
            (request, _) => Task.FromResult(new GoalResearchPage(request.Url, "Source", Passage, false, _clock.Now,
                new(_clock.Now.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), "date"))),
            drafts: pipeline);
        await host.TickAsync(default);
        var state = Schedules.Read(revision)!;
        Assert.Equal(1, calls);
        Assert.Equal(GoalResearchRunOutcome.Interrupted, state.LastOutcome);
        Assert.Null(state.LastCollection);
        Assert.Equal(_clock.Now.AddHours(1), state.NextDueUtc);
    }

    [Fact]
    public async Task Legacy_collection_does_not_dispatch_inference_even_when_drafting_is_available()
    {
        string revision = Approve(true);
        _clock.Now = _clock.Now.AddHours(1);
        using var host = Host((_, _, _) => Task.FromResult(Leads()),
            drafts: new GoalResearchDraftPipeline((_, _, _, _, _) => throw new Exception("Collection must not use a model.")));
        await host.TickAsync(default);
        Assert.Equal(GoalResearchRunOutcome.Completed, Schedules.Read(revision)!.LastOutcome);
        Assert.Null(Schedules.Read(revision)!.LastCollection!.DraftResult);
    }

    public void Dispose()
    {
        _gaming.Dispose();
        _internet.Dispose();
        Directory.Delete(_root, recursive: true);
    }
}
