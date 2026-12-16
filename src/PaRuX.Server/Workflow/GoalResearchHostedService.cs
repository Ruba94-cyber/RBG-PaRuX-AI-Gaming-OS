using PaRuX.Contracts;
using PaRuX.Server.Automation;

namespace PaRuX.Server.Workflow;

/// <summary>One read-only research collection at a time for an exact, explicitly enabled
/// Desktop approval. Only an explicitly approved local draft can use the two-step model pipeline.</summary>
internal sealed class GoalResearchHostedService : BackgroundService
{
    private readonly GoalResearchScheduleStore _schedules;
    private readonly Func<bool> _available;
    private readonly Func<bool> _gamingMarkerActive;
    private readonly Func<(CancellationToken Gaming, CancellationToken Internet, CancellationToken Stop)> _capture;
    private readonly Func<string, int, CancellationToken, Task<List<WebSearchResult>>> _search;
    private readonly Func<GoalResearchPageRequest, CancellationToken, Task<GoalResearchPage>> _read;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _timeout;
    private readonly ILogger<GoalResearchHostedService> _log;
    private readonly GoalResearchDraftPipeline? _drafts;
    private readonly Func<string, CancellationToken, Task<PrintableModelResponse>>? _design;
    private readonly SemaphoreSlim _tick = new(1, 1);
    // Only the serialized tick owns this bounded set of claims observed at unavailable startup.
    private bool _initialRecoveryPending = true;
    private readonly Dictionary<string, GoalResearchRunClaim> _startupRecovery = new(StringComparer.Ordinal);

    // One exact parked claim per saved revision (approval inventory is bounded).
    // Only the serialized host tick uses these in-process consent generations.
    private sealed class ParkedConsent(GoalResearchRunClaim claim, CancellationToken internet, CancellationToken stop)
    {
        internal GoalResearchRunClaim Claim { get; } = claim;
        private bool _retired;

        internal bool IsRetired(CancellationToken currentInternet, CancellationToken currentStop)
        {
            // Do not un-retire on a later observation if the execution lease was still held.
            _retired |= internet.IsCancellationRequested || stop.IsCancellationRequested
                || currentInternet.IsCancellationRequested || currentStop.IsCancellationRequested
                || currentInternet != internet || currentStop != stop;
            return _retired;
        }
    }

    private readonly Dictionary<string, ParkedConsent> _parkedConsent = new(StringComparer.Ordinal);

    public GoalResearchHostedService(GoalResearchScheduleStore schedules, LocalRuntimeService runtime, InternetSettingsService internet,
        AutomationEngine automations, WebSearchService web, SmartRouterService router, PrintableDesignService designer,
        ILogger<GoalResearchHostedService> log)
        : this(schedules, () => !runtime.GamingMode && internet.GetEnabled() && !automations.IsPaused,
            () => (runtime.GamingCancellationToken, internet.SwitchOffToken, automations.PauseCancellationToken),
            web.SearchAsync, web.ReadApprovedGoalPageAsync, TimeProvider.System, TimeSpan.FromSeconds(90), log,
            new GoalResearchDraftPipeline(new GoalResearchLocalStage(router, runtime)), designer.DesignAsync, GamingHardOffWatch.MarkerActive) { }

    internal GoalResearchHostedService(GoalResearchScheduleStore schedules, Func<bool> available,
        Func<(CancellationToken Gaming, CancellationToken Internet, CancellationToken Stop)> capture,
        Func<string, int, CancellationToken, Task<List<WebSearchResult>>> search,
        Func<GoalResearchPageRequest, CancellationToken, Task<GoalResearchPage>> read, TimeProvider clock, TimeSpan timeout,
        ILogger<GoalResearchHostedService> log, GoalResearchDraftPipeline? drafts = null,
        Func<string, CancellationToken, Task<PrintableModelResponse>>? design = null, Func<bool>? gamingMarkerActive = null)
    {
        _design = design;
        _schedules = schedules;
        _available = available;
        _gamingMarkerActive = gamingMarkerActive ?? (static () => false);
        _capture = capture;
        _search = search;
        _read = read;
        _clock = clock;
        _timeout = timeout;
        _log = log;
        _drafts = drafts;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        try
        {
            do { await TickAsync(stoppingToken).ConfigureAwait(false); }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal async Task TickAsync(CancellationToken stoppingToken)
    {
        if (!await _tick.WaitAsync(0, stoppingToken).ConfigureAwait(false)) return;
        try
        {
            bool initial = _initialRecoveryPending;
            _initialRecoveryPending = false;
            var gates = _capture();
            ReconcileRetiredConsentEpochs(gates.Internet, gates.Stop, stoppingToken);
            // Separate deadline evidence from suspension so a coincidence cannot turn a timeout into replay.
            using var deadline = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, gates.Gaming, gates.Internet,
                gates.Stop, deadline.Token);
            if (linked.IsCancellationRequested || !IsAvailable())
            {
                if (!stoppingToken.IsCancellationRequested)
                {
                    ReconcileWhileUnavailable(stoppingToken,
                        globalStopObservedUtc: gates.Stop.IsCancellationRequested ? _clock.GetUtcNow() : null);
                    if (initial) CaptureStartupRecovery(stoppingToken);
                    if (!gates.Stop.IsCancellationRequested) RetryStartupRecovery(stoppingToken);
                }
                return;
            }
            var now = _clock.GetUtcNow();
            var candidates = new List<(string Revision, DateTimeOffset Due)>();
            foreach (var revision in _schedules.ListRevisions())
            {
                if (linked.IsCancellationRequested) return;
                try
                {
                    var state = _schedules.Read(revision);
                    if (state?.ActiveRun is { } run) candidates.Add((revision, run.ClaimedUtc)); // Recover possible orphans.
                    else if (state is { Enabled: true, NextDueUtc: { } due } && due <= now)
                        candidates.Add((revision, due));
                }
                catch (Exception ex) when (IsStateFailure(ex)) { WarnState(); }
            }

            foreach (var candidate in candidates.OrderBy(c => c.Due).ThenBy(c => c.Revision, StringComparer.Ordinal))
            {
                if (linked.IsCancellationRequested || !IsAvailable()) return;
                // A failed exact reconciliation (e.g. another host holds the lease) must
                // not turn a retired run back into a resumable one on this tick.
                if (_parkedConsent.TryGetValue(candidate.Revision, out var parked))
                {
                    var current = _capture();
                    if (parked.IsRetired(current.Internet, current.Stop)) continue;
                }
                bool admitted = false;
                try
                {
                    using var run = _schedules.TryClaim(candidate.Revision, allowLocalDraft: _drafts is not null);
                    if (run is null) continue;
                    _parkedConsent.Remove(candidate.Revision);
                    _startupRecovery.Remove(candidate.Revision);
                    admitted = true;
                    deadline.CancelAfter(_timeout);
                    await RunAsync(run, linked, deadline, stoppingToken, gates).ConfigureAwait(false);
                }
                catch (Exception ex) when (IsStateFailure(ex)) { WarnState(); }
                if (admitted) return; // A tick can start at most one collection, even on failure.
            }
        }
        catch (Exception ex) when (IsStateFailure(ex)) { WarnState(); }
        finally { _tick.Release(); }
    }

    private void ReconcileRetiredConsentEpochs(CancellationToken currentInternet, CancellationToken currentStop,
        CancellationToken stoppingToken)
    {
        foreach (var (revision, parked) in _parkedConsent.ToArray())
        {
            if (stoppingToken.IsCancellationRequested) return;
            if (!parked.IsRetired(currentInternet, currentStop)) continue;
            try
            {
                if (_schedules.ReconcileRetiredConsentClaim(parked.Claim))
                    _parkedConsent.Remove(revision);
            }
            catch (Exception ex) when (IsStateFailure(ex)) { WarnState(); }
        }
    }

    // Exact STOP or Universal STOP always runs before any startup orphan retry.
    private void ReconcileWhileUnavailable(CancellationToken stoppingToken,
        DateTimeOffset? globalStopObservedUtc)
    {
        foreach (string revision in _schedules.ListRevisions())
        {
            if (stoppingToken.IsCancellationRequested) return;
            try { _schedules.ReconcileInterruptedRun(revision, stoppedOnly: true, globalStopObservedUtc); }
            catch (Exception ex) when (IsStateFailure(ex)) { WarnState(); }
        }
    }

    private void CaptureStartupRecovery(CancellationToken stoppingToken)
    {
        foreach (string revision in _schedules.ListRevisions())
        {
            if (stoppingToken.IsCancellationRequested) return;
            try
            {
                if (_schedules.Read(revision) is { ActiveRun: { } claim })
                    _startupRecovery.TryAdd(revision, claim);
            }
            catch (Exception ex) when (IsStateFailure(ex)) { WarnState(); }
        }
    }

    private void RetryStartupRecovery(CancellationToken stoppingToken)
    {
        foreach (var (revision, claim) in _startupRecovery.ToArray())
        {
            // A newer Universal STOP takes precedence over ordinary checkpoint recovery.
            if (stoppingToken.IsCancellationRequested || _capture().Stop.IsCancellationRequested) return;
            try
            {
                if (_schedules.ReconcileStartupClaim(claim)) _startupRecovery.Remove(revision);
            }
            catch (Exception ex) when (IsStateFailure(ex)) { WarnState(); } // A busy lease keeps the exact retry.
        }
    }

    private async Task RunAsync(GoalResearchScheduleStore.ClaimedGoalResearchRun run, CancellationTokenSource cancellation,
        CancellationTokenSource deadline, CancellationToken hostStopping,
        (CancellationToken Gaming, CancellationToken Internet, CancellationToken Stop) gates)
    {
        var ct = cancellation.Token;
        bool hasCheckpoint = run.RecoveredCollection is not null;
        var suspension = new SuspensionEvidence();
        using var watchDone = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bool ConsentEpochRetired()
        {
            // Gate replacement can become visible before its earlier token's
            // cancellation reaches the linked token (e.g. Internet off/on).
            var current = _capture();
            return gates.Internet.IsCancellationRequested || gates.Stop.IsCancellationRequested
                || current.Internet.IsCancellationRequested || current.Stop.IsCancellationRequested
                || current.Internet != gates.Internet || current.Stop != gates.Stop;
        }

        bool VetoPark() => ConsentEpochRetired() || deadline.IsCancellationRequested || run.MustStop;
        var watch = WatchRunStopAsync(run, cancellation, suspension, ConsentEpochRetired, watchDone.Token);

        try
        {
            CheckAvailable(run, cancellation, suspension, ConsentEpochRetired);
            var result = run.RecoveredCollection ?? await GoalResearchBatch.RunApprovedAsync(run.Approval,
                (query, count, token) => { CheckAvailable(run, cancellation, suspension, ConsentEpochRetired); return _search(query, count, token); },
                (request, token) => { CheckAvailable(run, cancellation, suspension, ConsentEpochRetired); return _read(request, token); }, ct).ConfigureAwait(false);
            CheckAvailable(run, cancellation, suspension, ConsentEpochRetired);
            if (run.Recipe is not { } recipe)
            {
                if (!run.TrySaveCollection(result, ct)) WarnState();
                return;
            }

            if (!hasCheckpoint && !run.TryStageCollection(result, ct))
            {
                WarnState();
                return;
            }
            hasCheckpoint = true;
            CheckAvailable(run, cancellation, suspension, ConsentEpochRetired);

            // Keep the exact claim and the same Stop/Gaming/Internet/host gates
            // while extending the budget for two bounded local steps.
            deadline.CancelAfter(TimeSpan.FromMinutes(12));
            DateTimeOffset draftStarted = run.RecoveredExtraction?.StartedUtc ?? _clock.GetUtcNow();
            GoalResearchDraftResult draft = run.RecoveredDraft is { } recoveredDraft
                ? new(GoalResearchDraftOutcome.Ready, recoveredDraft)
                : await _drafts!.RunAsync(recipe, result, draftStarted, ct,
                    () => CheckAvailable(run, cancellation, suspension, ConsentEpochRetired), run.RecoveredExtraction,
                    extraction =>
                    {
                        CheckAvailable(run, cancellation, suspension, ConsentEpochRetired);
                        return run.TryStageExtraction(extraction, ct);
                    }).ConfigureAwait(false);
            CheckAvailable(run, cancellation, suspension, ConsentEpochRetired);
            bool printing = !recipe.IsSocial && GoalResearchObjects.Wanted(recipe.PrivateGoal);
            if (printing && draft.Draft is { } body)
                draft = draft with { Draft = body with { PrintableDesignRequested = true } };
            if (printing && _design is not null && draft.Draft is { } printable)
            {
                if (run.RecoveredDraft is null && !run.TryStagePrintableDraft(printable, draftStarted, ct))
                {
                    WarnState();
                    return;
                }
                CheckAvailable(run, cancellation, suspension, ConsentEpochRetired);
                // Printable files take minutes each; running out of that time keeps the ideas and the files already made.
                deadline.CancelAfter(GoalResearchObjects.Budget + TimeSpan.FromMinutes(2));
                string folder = _schedules.ObjectsDirectory(run.Approval.Revision);
                var prepared = await GoalResearchObjects.PrepareAsync(printable, folder, _design,
                    () => CheckAvailable(run, cancellation, suspension, ConsentEpochRetired), GoalResearchObjects.Budget, ct, run.RecoveredPrintablePairs,
                    pair =>
                    {
                        CheckAvailable(run, cancellation, suspension, ConsentEpochRetired);
                        return run.TryStagePrintablePair(pair, ct);
                    }).ConfigureAwait(false);
                bool attemptedSave = false;
                GoalResearchDraft? replaced;
                try
                {
                    CheckAvailable(run, cancellation, suspension, ConsentEpochRetired);
                    attemptedSave = true;
                    // False is a stale claim; cancellation is checked before the atomic state move.
                    // An uncertain I/O failure during the move is not proof of non-publication.
                    if (!run.TrySaveDraft(result, draft with { Draft = prepared.Draft }, ct, out replaced))
                    {
                        prepared.DiscardUnpublishedFiles();
                        WarnState();
                        return;
                    }
                }
                catch (Exception ex) when (!attemptedSave || ex is OperationCanceledException)
                {
                    prepared.DiscardUnpublishedFiles();
                    throw;
                }
                if (replaced is not null && prepared.Draft.Ideas.Any(idea => idea.StlFile is not null))
                    GoalResearchObjects.PruneSuperseded(folder, replaced, prepared.Draft);
                return;
            }
            if (!printing && run.RecoveredDraft is null && draft.Draft is { } completed)
            {
                if (!run.TryStageTextDraft(completed, draftStarted, ct))
                {
                    WarnState();
                    return;
                }
                CheckAvailable(run, cancellation, suspension, ConsentEpochRetired);
            }
            if (!run.TrySaveDraft(result, draft, ct, out _)) WarnState();
        }
        catch (Exception ex) when (ex is OperationCanceledException or InternetAccessDisabledException)
        {
            // These gates suspend work, not the owner's consent. Park only a
            // complete private checkpoint; never replay an unfinished search.
            // Releasing this execution lease leaves the same claim available
            // when the gates reopen. Stop, revocation and deadlines still settle.
            bool park = ex is OperationCanceledException && hasCheckpoint
                && (hostStopping.IsCancellationRequested || gates.Gaming.IsCancellationRequested || suspension.GamingMarkerObserved)
                && !VetoPark();
            // TryPark verifies the exact durable claim and Stop under the store lock. An
            // independent gate can still close during that write; settle before releasing the lease.
            // If the bounded bookkeeping is full, settle rather than park a claim
            // whose consent generations could not be retained.
            bool canRemember = _parkedConsent.ContainsKey(run.Claim.Revision)
                || _parkedConsent.Count < GoalResearchApprovalStore.MaximumApprovals;
            if (park && canRemember && run.TryParkForAvailability() && !VetoPark())
            {
                _parkedConsent[run.Claim.Revision] = new(run.Claim, gates.Internet, gates.Stop);
                return;
            }
            if (!run.TryComplete(GoalResearchRunOutcome.Interrupted)) WarnState();
        }
        catch (Exception ex) when (IsStateFailure(ex) || ex is HttpRequestException)
        {
            if (!run.TryComplete(GoalResearchRunOutcome.Failed)) WarnState();
        }
        finally
        {
            await watchDone.CancelAsync().ConfigureAwait(false);
            await watch.ConfigureAwait(false);
        }
    }

    private async Task WatchRunStopAsync(GoalResearchScheduleStore.ClaimedGoalResearchRun run,
        CancellationTokenSource cancellation, SuspensionEvidence suspension, Func<bool> consentEpochRetired, CancellationToken watchDone)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
            while (await timer.WaitForNextTickAsync(watchDone).ConfigureAwait(false))
                CheckAvailable(run, cancellation, suspension, consentEpochRetired);
        }
        catch (OperationCanceledException) when (watchDone.IsCancellationRequested || cancellation.IsCancellationRequested) { }
        catch (Exception ex) when (IsStateFailure(ex))
        {
            WarnState();
            _ = cancellation.CancelAsync();
        }
    }

    private bool IsAvailable() => !_gamingMarkerActive() && _available();

    private sealed class SuspensionEvidence
    {
        private int _gamingMarkerObserved;
        internal bool GamingMarkerObserved => Volatile.Read(ref _gamingMarkerObserved) != 0;
        internal void ObserveGamingMarker() => Interlocked.Exchange(ref _gamingMarkerObserved, 1);
    }

    private void CheckAvailable(GoalResearchScheduleStore.ClaimedGoalResearchRun run, CancellationTokenSource cancellation,
        SuspensionEvidence suspension, Func<bool> consentEpochRetired)
    {
        cancellation.Token.ThrowIfCancellationRequested();
        // Do not infer Gaming from generic unavailability or a failed marker read. Only a
        // positively observed marker can park a checkpoint before the runtime token flips.
        bool marker = _gamingMarkerActive();
        if (marker) suspension.ObserveGamingMarker();
        if (marker || !_available() || consentEpochRetired() || run.MustStop) _ = cancellation.CancelAsync();
        cancellation.Token.ThrowIfCancellationRequested();
    }

    private void WarnState() => _log.LogWarning("A scheduled research record could not be processed safely.");
    private static bool IsStateFailure(Exception error) => error is IOException or UnauthorizedAccessException or InvalidOperationException;
}
