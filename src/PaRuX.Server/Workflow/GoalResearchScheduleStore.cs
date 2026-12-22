using System.Security.Cryptography;
using PaRuX.Contracts;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PaRuX.Server.Workflow;

internal enum GoalResearchRunOutcome { Completed = 1, Failed, Interrupted }

internal sealed record GoalResearchRunClaim(string Revision, Guid RunId, DateTimeOffset ClaimedUtc);
internal sealed record GoalResearchCollectionReceipt(GoalResearchRunClaim Run, DateTimeOffset SavedUtc,
    GoalResearchBatchResult Result, GoalResearchDraftResult? DraftResult = null);
internal sealed record GoalResearchDraftCheckpoint(GoalResearchRunClaim Run, string SourceSha256,
    DateTimeOffset StartedUtc, DateTimeOffset SavedUtc, GoalResearchDraft Draft,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalResearchPrintableProgress? PrintableProgress = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TextSha256 = null);
internal sealed record GoalResearchPrintableProgress(string DraftSha256, IReadOnlyList<GoalResearchPrintablePair> Pairs);
internal sealed record GoalResearchExtractionCheckpoint(GoalResearchRunClaim Run, string SourceSha256,
    DateTimeOffset SavedUtc, GoalResearchDraftExtraction Extraction);
internal sealed record GoalResearchScheduleState(
    [property: JsonRequired] int Schema, [property: JsonRequired] string Revision, [property: JsonRequired] bool Enabled,
    [property: JsonRequired] DateTimeOffset? NextDueUtc, [property: JsonRequired] GoalResearchRunClaim? ActiveRun,
    [property: JsonRequired] GoalResearchRunOutcome? LastOutcome, GoalResearchCollectionReceipt? LastCollection = null, GoalResearchRunClaim? LastSettledRun = null,
    string? PairedDeviceId = null, Guid? StopRequestedRunId = null, bool ShareDraftWithPhone = false,
    GoalResearchCollectionReceipt? StagedCollection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalResearchDraftCheckpoint? StagedDraft = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ParkedForAvailability = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GoalResearchExtractionCheckpoint? StagedExtraction = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long PolicyRevision = 0);

/// <summary>Private recurring schedule and claim journal. A live filesystem lease ties
/// completion and orphan recovery to the exact run; this store does not dispatch work.</summary>
internal sealed class GoalResearchScheduleStore
{
    private const int Schema = 1;
    private const int MaximumStateBytes = 512 * 1024; // Completed draft plus a private in-progress collection and text.
    private readonly GoalResearchApprovalStore _approvals;
    private readonly string _directory;
    private readonly TimeProvider _clock;
    private readonly object _gate = new();

    public GoalResearchScheduleStore(GoalResearchApprovalStore approvals)
        : this(approvals, Path.Combine(ServerState.StateDirectory, "goal-research-schedules"), TimeProvider.System) { }

    internal GoalResearchScheduleStore(GoalResearchApprovalStore approvals, string directory, TimeProvider clock)
    {
        _approvals = approvals;
        _directory = Path.GetFullPath(directory);
        _clock = clock;
    }

    /// <summary>Printable files of the latest draft of each approval, beside the schedule records and never inside them.</summary>
    internal string ObjectsDirectory(string revision) =>
        Path.Combine(Path.GetDirectoryName(_directory)!, "goal-research-objects", revision);

    internal IReadOnlyList<string> ListRevisions()
    {
        if (!GoalResearchApprovalStore.CheckDirectory(_directory, InvalidState)) return [];
        var files = Directory.EnumerateFiles(_directory, "*.json").Take(GoalResearchApprovalStore.MaximumApprovals + 1).ToArray();
        if (files.Length > GoalResearchApprovalStore.MaximumApprovals) throw InvalidState();
        return files.Select(Path.GetFileNameWithoutExtension).OfType<string>()
            .Where(GoalResearchApprovalStore.IsRevision).ToArray();
    }

    /// <summary>Holds the schedule lease through creation of a new matching approval.
    /// An orphaned schedule, execution marker or output directory must never be attached to a fresh revision.</summary>
    internal IDisposable AcquireFreshRevisionLease(string revision)
    {
        if (!GoalResearchApprovalStore.IsRevision(revision)) throw InvalidState();
        if (!GoalResearchApprovalStore.CheckDirectory(_directory, InvalidState))
        {
            Directory.CreateDirectory(_directory);
            if (!GoalResearchApprovalStore.CheckDirectory(_directory, InvalidState)) throw InvalidState();
        }
        string leasePath = Path.Combine(_directory, ".schedule-lease");
        IsRegularFile(leasePath);
        var lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            if (IsRegularFile(StatePath(revision)) || IsRegularFile(Path.Combine(_directory, revision + ".running"))
                || GoalResearchApprovalStore.CheckDirectory(ObjectsDirectory(revision), InvalidState))
                throw InvalidState();
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal GoalResearchScheduleState? Read(string revision) =>
        WithSchedule(revision, create: false, (_, state) => state);

    internal GoalResearchScheduleState SetEnabled(string revision, bool enabled) =>
        WithSchedule(revision, create: enabled, (approval, state) =>
            ChangeEnabled(approval, state ?? new(Schema, revision, false, null, null, null), enabled, default));

    internal ReviewedGoalResearchScheduleReceipt SetEnabledReviewed(string revision,
        ReviewedGoalResearchScheduleChange request, CancellationToken ct)
    {
        if (!request.IsValid()) throw new InvalidGoalResearchRequestException("Review the current schedule policy before changing it.");
        ct.ThrowIfCancellationRequested();
        return WithSchedule<ReviewedGoalResearchScheduleReceipt>(revision, create: request.Enabled && !request.ObservedEnabled, (approval, state) =>
        {
            ct.ThrowIfCancellationRequested();
            state ??= new(Schema, revision, false, null, null, null);
            return ApplyReviewedPolicy(approval, state, request, ct);
        });
    }

    internal ReviewedGoalResearchScheduleReceipt? SetEnabledFromPhoneReviewed(string revision, string deviceId,
        ReviewedGoalResearchScheduleChange request, CancellationToken ct)
    {
        if (!request.IsValid()) throw new InvalidGoalResearchRequestException("Review the current schedule policy before changing it.");
        ct.ThrowIfCancellationRequested();
        // Grant and exact reviewed state are read under the same schedule
        // lease as the write. A retired grant cannot recreate a schedule.
        return WithSchedule<ReviewedGoalResearchScheduleReceipt?>(revision, create: false, (approval, state) =>
            DeviceMatches(state, deviceId) ? ApplyReviewedPolicy(approval, state!, request, ct) : null);
    }

    private ReviewedGoalResearchScheduleReceipt ApplyReviewedPolicy(GoalResearchScopeApproval approval,
        GoalResearchScheduleState state, ReviewedGoalResearchScheduleChange request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (state.PolicyRevision != request.ObservedPolicyRevision || state.Enabled != request.ObservedEnabled
            || state.ActiveRun?.RunId != request.ActiveRunId || state.LastSettledRun?.RunId != request.LastSettledRunId
            || state.ParkedForAvailability != request.WaitingToResume || state.StopRequestedRunId.HasValue != request.StopRequested)
            return new(state.Revision, ReviewedGoalResearchScheduleReceipt.ReviewChanged, null, null);

        if (state.Enabled == request.Enabled)
            return new(state.Revision, ReviewedGoalResearchScheduleReceipt.NoChange, state.Enabled, state.PolicyRevision);
        var changed = ChangeEnabled(approval, state, request.Enabled, ct);
        return new(state.Revision, ReviewedGoalResearchScheduleReceipt.Applied, changed.Enabled, changed.PolicyRevision);
    }

    internal static bool IsDeviceId(string? value) =>
        value is { Length: 32 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f')
        && Guid.TryParseExact(value, "N", out var id) && id != Guid.Empty;

    internal GoalResearchScheduleState SetPhoneGrant(string revision, string? deviceId, CancellationToken ct, bool shareDraft = false)
    {
        if (deviceId is not null && !IsDeviceId(deviceId))
            throw new InvalidGoalResearchRequestException("Choose a paired phone.");
        if (shareDraft && (deviceId is null || _approvals.ReadDraftRecipe(revision) is null))
            throw new InvalidGoalResearchRequestException("Draft access requires a selected phone and a draft revision.");
        return WithSchedule(revision, create: deviceId is not null, (_, state) =>
        {
            state ??= new(Schema, revision, false, null, null, null);
            ct.ThrowIfCancellationRequested();
            if (state.PairedDeviceId == deviceId && state.ShareDraftWithPhone == shareDraft) return state;
            if (state.PolicyRevision == long.MaxValue) throw InvalidState();
            // Count grant changes so A -> B -> A never resurrects a review
            // captured by A before losing access. Do not touch the cadence.
            var changed = state with
            {
                PairedDeviceId = deviceId, ShareDraftWithPhone = shareDraft,
                PolicyRevision = state.PolicyRevision + 1,
            };
            Write(changed, ct);
            return changed;
        });
    }

    internal GoalResearchScheduleState? ReadForPhone(string revision, string deviceId) =>
        WithSchedule(revision, create: false, (_, state) => DeviceMatches(state, deviceId) ? state : null);

    internal GoalResearchScheduleState? SetEnabledFromPhone(string revision, string deviceId, bool enabled, CancellationToken ct) =>
        WithSchedule(revision, create: false, (approval, state) =>
            DeviceMatches(state, deviceId) ? ChangeEnabled(approval, state!, enabled, ct) : null);

    internal bool RequestRunStop(string revision, Guid runId, string? deviceId, CancellationToken ct)
    {
        if (runId == Guid.Empty) throw new InvalidGoalResearchRequestException("Review the current run before requesting a stop.");
        return WithSchedule(revision, create: false, (_, state) =>
        {
            ct.ThrowIfCancellationRequested();
            if (state?.ActiveRun?.RunId != runId || (deviceId is not null && !DeviceMatches(state, deviceId)))
                return false;
            if (state.StopRequestedRunId != runId)
                Write(state with { StopRequestedRunId = runId }, ct);
            return true;
        });
    }

    private bool MustStop(GoalResearchRunClaim claim) => WithSchedule(claim.Revision, create: false, (_, state) =>
        state?.ActiveRun != claim || state.StopRequestedRunId == claim.RunId);

    private static bool DeviceMatches(GoalResearchScheduleState? state, string deviceId) =>
        IsDeviceId(deviceId) && state?.PairedDeviceId == deviceId;

    private GoalResearchScheduleState ChangeEnabled(GoalResearchScopeApproval approval,
        GoalResearchScheduleState state, bool enabled, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (state.Enabled == enabled) return state; // Retrying enable must not move the next due time.
        if (state.PolicyRevision == long.MaxValue) throw InvalidState();
        var changed = state with
        {
            Enabled = enabled,
            PolicyRevision = state.PolicyRevision + 1,
            NextDueUtc = enabled ? _clock.GetUtcNow().AddMinutes(approval.IntervalMinutes) : null,
        };
        // Pausing prevents new claims, but does not assert an in-flight run has stopped.
        Write(changed, ct);
        return changed;
    }

    private enum ReconciliationMode { None, AllOrphans, StoppedOrphans, RetiredConsentOrphans }

    internal ClaimedGoalResearchRun? TryClaim(string revision, bool allowLocalDraft = false) =>
        TryClaim(revision, allowLocalDraft, ReconciliationMode.None);

    // Offline startup may settle an abandoned claim, never execute a due slot or a staged draft.
    internal void ReconcileInterruptedRun(string revision, bool stoppedOnly = false,
        DateTimeOffset? globalStopObservedUtc = null) =>
        TryClaim(revision, allowLocalDraft: false,
            globalStopObservedUtc is not null ? ReconciliationMode.RetiredConsentOrphans
                : stoppedOnly ? ReconciliationMode.StoppedOrphans : ReconciliationMode.AllOrphans,
            globalStopObservedUtc);

    internal bool ReconcileRetiredConsentClaim(GoalResearchRunClaim exactClaim)
    {
        TryClaim(exactClaim.Revision, allowLocalDraft: false, ReconciliationMode.RetiredConsentOrphans,
            exactRetiredClaim: exactClaim);
        // TryClaim is not a settlement receipt. Only observing that the exact claim
        // is gone or replaced retires this caller's in-process consent generations.
        return WithSchedule(exactClaim.Revision, create: false, (_, current) => current?.ActiveRun != exactClaim);
    }

    internal bool ReconcileStartupClaim(GoalResearchRunClaim exactClaim)
    {
        TryClaim(exactClaim.Revision, allowLocalDraft: false, ReconciliationMode.AllOrphans,
            exactStartupClaim: exactClaim);
        return WithSchedule(exactClaim.Revision, create: false, (_, current) =>
            current?.ActiveRun != exactClaim || current.ParkedForAvailability);
    }

    private ClaimedGoalResearchRun? TryClaim(string revision, bool allowLocalDraft, ReconciliationMode reconciliation,
        DateTimeOffset? globalStopObservedUtc = null, GoalResearchRunClaim? exactRetiredClaim = null,
        GoalResearchRunClaim? exactStartupClaim = null)
    {
        FileStream? cleanupLease = null;
        IReadOnlyList<GoalResearchPrintablePair>? cleanup = null;
        try
        {
            var run = TryClaimWithSchedule(revision, allowLocalDraft, reconciliation, globalStopObservedUtc, exactRetiredClaim, exactStartupClaim, (lease, pairs) =>
            {
                cleanupLease = lease;
                cleanup = pairs;
            });
            if (cleanup is { Count: > 0 })
                GoalResearchObjects.DiscardVerifiedPairs(ObjectsDirectory(revision), cleanup);
            return run;
        }
        finally { cleanupLease?.Dispose(); }
    }

    private ClaimedGoalResearchRun? TryClaimWithSchedule(string revision, bool allowLocalDraft, ReconciliationMode reconciliation,
        DateTimeOffset? globalStopObservedUtc, GoalResearchRunClaim? exactRetiredClaim,
        GoalResearchRunClaim? exactStartupClaim, Action<FileStream, IReadOnlyList<GoalResearchPrintablePair>> deferCleanup) =>
        WithSchedule<ClaimedGoalResearchRun?>(revision, create: false, (approval, state) =>
        {
            if (state is null || (reconciliation != ReconciliationMode.None && state.ActiveRun is null)) return null;
            if (exactStartupClaim is not null && state.ActiveRun != exactStartupClaim)
                return null;
            if (reconciliation == ReconciliationMode.StoppedOrphans
                && (state.StopRequestedRunId is null || state.StopRequestedRunId != state.ActiveRun?.RunId))
                return null;
            if (reconciliation == ReconciliationMode.RetiredConsentOrphans
                && (state.ActiveRun is not { } target || (exactRetiredClaim is not null
                    ? target != exactRetiredClaim
                    : globalStopObservedUtc is not { } cutoff || target.ClaimedUtc > cutoff)))
                return null;
            // Persist an exact retirement before trying the long execution
            // lease. That lease can already be owned by another host; a later
            // release, restart or consent re-enable must not resurrect this run.
            // Universal STOP still only marks claims from its observed cutoff.
            if (reconciliation == ReconciliationMode.RetiredConsentOrphans
                && state.ActiveRun is { } stoppedRun && state.StopRequestedRunId != stoppedRun.RunId
                && (exactRetiredClaim == stoppedRun
                    || globalStopObservedUtc is { } observedStop && stoppedRun.ClaimedUtc <= observedStop))
            {
                state = state with { StopRequestedRunId = stoppedRun.RunId };
                Write(state);
            }
            var now = _clock.GetUtcNow();
            bool due = state.Enabled && state.NextDueUtc <= now;
            // Do not mistake a different approval purpose for a collection-only run,
            // even if an enabled state file is already present.
            if (!due && state.ActiveRun is null) return null;
            // Recover an orphan using the exact execution lease even when the
            // draft pipeline is unavailable. That path never runs a new collection.
            var recipe = state.ActiveRun is null ? _approvals.ReadDraftRecipe(approval.Revision) : null;
            if (!allowLocalDraft && recipe is not null) return null;

            // Unlike the short state lock, this separate lease stays open during the entire
            // operation (including cleanup). Never remove it, even when pausing a schedule.
            string executionPath = Path.Combine(_directory, revision + ".running");
            IsRegularFile(executionPath);
            FileStream? execution = new(executionPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            try
            {
                if (state.ActiveRun is not null)
                {
                    if (reconciliation != ReconciliationMode.RetiredConsentOrphans
                        && state.StopRequestedRunId is null && state.StagedCollection is { } stage
                        && stage.SavedUtc <= now && (state.StagedDraft?.SavedUtc ?? stage.SavedUtc) <= now
                        && (state.StagedExtraction?.SavedUtc ?? stage.SavedUtc) <= now
                        // A pending extraction or text draft is not yet a published trend result.
                        // Do not publish expired evidence or a repost with a newly aged-out original
                        // after interruption. Preserve completed printable draft recovery.
                        && (state.StagedDraft is not { Draft.PrintableDesignRequested: false } pendingText
                            || GoalResearchDraftPipeline.RecoveredEvidenceIsCurrent(pendingText.Draft.Evidence, stage.Result, now))
                        && (state.StagedDraft is not null || state.StagedExtraction is not { } pendingExtraction
                            || GoalResearchDraftPipeline.RecoveredExtractionIsCurrent(pendingExtraction.Extraction, stage.Result, now)))
                    {
                        // A complete, exact collection was already saved. No recovery path may
                        // repeat its public requests or execute a staged draft while unavailable.
                        if (state.StagedDraft is { } draftStage) VerifySourceBinding(draftStage, stage);
                        if (state.StagedExtraction is { } extractionStage) VerifyStagedExtraction(extractionStage, stage, exact: true);
                        // Pause does not revoke already staged work, including when Core
                        // stopped before it could mark the claim parked. Retain the verified
                        // checkpoint without dispatch. Explicit Stop still bypasses this branch.
                        if (!state.Enabled || reconciliation != ReconciliationMode.None || !allowLocalDraft)
                        {
                            if (!state.ParkedForAvailability) Write(state with { ParkedForAvailability = true });
                            return null;
                        }
                        var draftRecipe = _approvals.ReadDraftRecipe(revision) ?? throw InvalidState();
                        if (due || state.ParkedForAvailability)
                            Write(state with { NextDueUtc = due ? now.AddMinutes(approval.IntervalMinutes) : state.NextDueUtc,
                                ParkedForAvailability = false });
                        var resumed = new ClaimedGoalResearchRun(this, approval, state.ActiveRun, execution, draftRecipe,
                            stage.Result, state.StagedDraft?.Draft, state.StagedExtraction?.Extraction,
                            state.StagedDraft?.PrintableProgress?.Pairs);
                        execution = null;
                        return resumed;
                    }
                    // Without a usable checkpoint, settle rather than reissuing any requests.
                    Write(state with
                    {
                        ActiveRun = null,
                        LastOutcome = GoalResearchRunOutcome.Interrupted,
                        LastSettledRun = state.ActiveRun,
                        StopRequestedRunId = null,
                        StagedCollection = null,
                        StagedDraft = null,
                        StagedExtraction = null,
                        ParkedForAvailability = false,
                        NextDueUtc = due ? now.AddMinutes(approval.IntervalMinutes) : state.NextDueUtc,
                    });
                    var cleanup = UnpublishedPairs(state.StagedDraft, state.LastCollection?.DraftResult?.Draft);
                    if (cleanup.Count > 0)
                    {
                        deferCleanup(execution, cleanup);
                        execution = null; // Hold the exact run mutex until cleanup outside the state lock.
                    }
                    return null;
                }

                var claim = new GoalResearchRunClaim(revision, Guid.NewGuid(), now);
                var run = new ClaimedGoalResearchRun(this, approval, claim, execution, recipe);
                Write(state with { ActiveRun = claim, NextDueUtc = now.AddMinutes(approval.IntervalMinutes), LastOutcome = null, LastSettledRun = null });
                execution = null; // Ownership is transferred only after durable publication.
                return run;
            }
            finally { execution?.Dispose(); }
        });

    private bool TryStageCollection(GoalResearchRunClaim claim, GoalResearchBatchResult result, CancellationToken ct) =>
        WithSchedule(claim.Revision, create: false, (approval, state) =>
        {
            if (state?.ActiveRun != claim || state.StagedCollection is not null
                || _approvals.ReadDraftRecipe(claim.Revision) is null) return false;
            if (state.StopRequestedRunId == claim.RunId)
                throw new OperationCanceledException("Stop was requested for this research run.");
            GoalResearchBatchResult sources = VerifyResult(result, approval.Scope);
            DateTimeOffset saved = _clock.GetUtcNow();
            if (saved < claim.ClaimedUtc || sources.Pages.Any(page => page.RetrievedUtc < claim.ClaimedUtc || page.RetrievedUtc > saved))
                throw new OperationCanceledException("The research collection has inconsistent timestamps.");
            Write(state with { StagedCollection = new(claim, saved, sources) }, ct);
            return true;
        });

    private bool TryStageExtraction(GoalResearchRunClaim claim, GoalResearchDraftExtraction extraction,
        CancellationToken ct) => WithSchedule(claim.Revision, create: false, (_, state) =>
    {
        if (state?.ActiveRun != claim || state.StagedCollection is not { } sources
            || state.StagedExtraction is not null || state.StagedDraft is not null)
            return false;
        if (state.StopRequestedRunId == claim.RunId)
            throw new OperationCanceledException("Stop was requested for this research run.");
        var saved = _clock.GetUtcNow();
        if (extraction.StartedUtc < sources.SavedUtc || saved < extraction.StartedUtc)
            throw new OperationCanceledException("The extraction checkpoint has inconsistent timestamps.");
        var checkpoint = new GoalResearchExtractionCheckpoint(claim, CollectionSha256(sources), saved, extraction);
        VerifyStagedExtraction(checkpoint, sources, exact: true);
        Write(state with { StagedExtraction = checkpoint }, ct);
        return true;
    });

    private static void VerifyStagedExtraction(GoalResearchExtractionCheckpoint checkpoint, GoalResearchCollectionReceipt sources, bool exact)
    {
        if (checkpoint.Run != sources.Run || !GoalResearchApprovalStore.IsRevision(checkpoint.SourceSha256)
            || !string.Equals(checkpoint.SourceSha256, CollectionSha256(sources), StringComparison.Ordinal)
            || checkpoint.Extraction is not { } extraction || extraction.StartedUtc < sources.SavedUtc
            || checkpoint.SavedUtc < extraction.StartedUtc || !GoalResearchDraftPipeline.IsValidExtraction(extraction, sources.Result, exact))
            throw InvalidState();
    }

    private static void VerifyDraftExtraction(GoalResearchDraftCheckpoint draft, GoalResearchExtractionCheckpoint extraction)
    {
        if (draft.StartedUtc != extraction.Extraction.StartedUtc || draft.SavedUtc < extraction.SavedUtc
            || !GoalResearchDraftPipeline.MatchesExtraction(draft.Draft, extraction.Extraction))
            throw InvalidState();
    }

    private bool TryStageCompletedDraft(GoalResearchRunClaim claim, GoalResearchDraft draft, DateTimeOffset started,
        bool printable, CancellationToken ct) => WithSchedule(claim.Revision, create: false, (_, state) =>
    {
        if (state?.ActiveRun != claim || state.StagedCollection is not { } sources || state.StagedDraft is not null
            || draft.PrintableDesignRequested != printable || !printable && state.StagedExtraction is null)
            return false;
        if (state.StopRequestedRunId == claim.RunId)
            throw new OperationCanceledException("Stop was requested for this research run.");
        var saved = _clock.GetUtcNow();
        if (started < sources.SavedUtc || saved < started)
            throw new OperationCanceledException("The draft checkpoint has inconsistent timestamps.");
        var checkpoint = new GoalResearchDraftCheckpoint(claim, CollectionSha256(sources), started, saved, draft);
        if (!printable) checkpoint = checkpoint with { TextSha256 = DraftSha256(checkpoint) };
        VerifyStagedDraft(checkpoint, sources, _approvals.ReadDraftRecipe(claim.Revision));
        if (state.StagedExtraction is { } extraction) VerifyDraftExtraction(checkpoint, extraction);
        Write(state with { StagedDraft = checkpoint }, ct);
        return true;
    });

    private bool TryStagePrintablePair(GoalResearchRunClaim claim, GoalResearchPrintablePair pair, CancellationToken ct) =>
        WithSchedule(claim.Revision, create: false, (_, state) =>
        {
            if (state?.ActiveRun != claim || state.StagedDraft is not { Draft.PrintableDesignRequested: true } draft || state.StagedCollection is not { } sources)
                return false;
            if (state.StopRequestedRunId == claim.RunId || _clock.GetUtcNow() < draft.SavedUtc)
                throw new OperationCanceledException("The printable checkpoint can no longer be saved.");
            ct.ThrowIfCancellationRequested();
            VerifySourceBinding(draft, sources);
            if (!GoalResearchObjects.ValidPair(pair, draft.Draft.Ideas.Count)
                || PublishedName(state.LastCollection?.DraftResult?.Draft, pair))
                throw InvalidState();
            // Only the single execution lease can stage a pair. Its preparation
            // already proved this replacement file and refused a reusable prior pair.
            var pairs = draft.PrintableProgress?.Pairs ?? [];
            var progress = new GoalResearchPrintableProgress(DraftSha256(draft),
                pairs.Where(previous => previous.IdeaIndex != pair.IdeaIndex).Append(pair).ToArray());
            Write(state with { StagedDraft = draft with { PrintableProgress = progress } }, ct);
            return true;
        });

    private static string DraftSha256(GoalResearchDraftCheckpoint draft) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(draft with { PrintableProgress = null, TextSha256 = null })));

    private static bool PublishedName(GoalResearchDraft? published, GoalResearchPrintablePair pair) =>
        published?.Ideas.Any(idea => string.Equals(idea.StlFile, pair.StlFile, StringComparison.OrdinalIgnoreCase)) == true;

    private static IReadOnlyList<GoalResearchPrintablePair> UnpublishedPairs(GoalResearchDraftCheckpoint? checkpoint,
        GoalResearchDraft? published, GoalResearchDraft? preserved = null) =>
        checkpoint?.PrintableProgress?.Pairs
            .Where(pair => !PublishedName(published, pair) && !PublishedName(preserved, pair)).ToArray() ?? [];

    private static string CollectionSha256(GoalResearchCollectionReceipt stage) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(stage)));

    private static void VerifySourceBinding(GoalResearchDraftCheckpoint draft, GoalResearchCollectionReceipt sources)
    {
        if (!string.Equals(draft.SourceSha256, CollectionSha256(sources), StringComparison.Ordinal)) throw InvalidState();
    }

    private static void VerifyStagedDraft(GoalResearchDraftCheckpoint checkpoint, GoalResearchCollectionReceipt sources,
        GoalResearchDraftRecipe? recipe)
    {
        if (checkpoint.Run != sources.Run || !GoalResearchApprovalStore.IsRevision(checkpoint.SourceSha256)
            || checkpoint.StartedUtc < sources.SavedUtc || checkpoint.SavedUtc < checkpoint.StartedUtc
            || recipe is null || checkpoint.Draft is not { } draft
            || draft.PrintableDesignRequested != (!recipe.IsSocial && GoalResearchObjects.Wanted(recipe.PrivateGoal))
            || !draft.PrintableDesignRequested && checkpoint.PrintableProgress is not null
            || !GoalResearchDraftPipeline.IsValidDraftReceipt(draft, recipe, sources.Result)
            || draft.Ideas.Any(idea => idea.StlFile is not null || idea.Design is not null)
            || !GoalResearchDraftPipeline.DraftEvidenceWasRecent(draft, sources.Result, checkpoint.StartedUtc))
            throw InvalidState();
        if (draft.PrintableDesignRequested)
        {
            if (checkpoint.TextSha256 is not null) throw InvalidState(); // Preserve the existing printable receipt format.
        }
        else
        {
            VerifySourceBinding(checkpoint, sources);
            if (!string.Equals(checkpoint.TextSha256, DraftSha256(checkpoint), StringComparison.Ordinal))
                throw InvalidState();
        }
    }

    private static void VerifyPrintableProgress(GoalResearchDraftCheckpoint checkpoint, GoalResearchDraft? published)
    {
        if (checkpoint.PrintableProgress is not { } progress) return;
        if (progress.DraftSha256 != DraftSha256(checkpoint) || progress.Pairs is not { Count: > 0 } pairs
            || pairs.Count > checkpoint.Draft.Ideas.Count || pairs.Any(pair => pair is null
                || !GoalResearchObjects.ValidPair(pair, checkpoint.Draft.Ideas.Count) || PublishedName(published, pair))
            || pairs.Select(pair => pair.IdeaIndex).Distinct().Count() != pairs.Count)
            throw InvalidState();
    }

    private static void VerifyDraftCompletion(GoalResearchDraftCheckpoint checkpoint,
        GoalResearchCollectionReceipt sources, GoalResearchDraftResult? result)
    {
        VerifySourceBinding(checkpoint, sources);
        if (result is not { Outcome: GoalResearchDraftOutcome.Ready, Draft: { } draft }) throw InvalidState();
        var text = draft with { Ideas = draft.Ideas.Select(idea => idea with { StlFile = null, Design = null }).ToArray() };
        if (!JsonElement.DeepEquals(JsonSerializer.SerializeToElement(checkpoint.Draft), JsonSerializer.SerializeToElement(text)))
            throw InvalidState();
        for (int index = 0; index < draft.Ideas.Count; index++)
        {
            var idea = draft.Ideas[index];
            if (idea.StlFile is null) continue;
            if (!checkpoint.Draft.PrintableDesignRequested) throw InvalidState();
            var pair = checkpoint.PrintableProgress?.Pairs.FirstOrDefault(pair => pair.IdeaIndex == index);
            // The host hashes both members immediately before settling. The schedule
            // lock binds publication to that exact claim, immutable text and pair receipt.
            if (pair is null || pair.StlFile != idea.StlFile || pair.Design != idea.Design)
                throw InvalidState();
        }
    }

    private bool TryParkForAvailability(GoalResearchRunClaim claim) =>
        WithSchedule(claim.Revision, create: false, (_, state) =>
        {
            // Disabling new runs does not revoke the current claim. If it is
            // subsequently suspended, keep its private checkpoint; TryClaim
            // still requires an enabled schedule before granting execution.
            if (state?.ActiveRun != claim || state.StagedCollection is null
                || state.StopRequestedRunId is not null) return false;
            if (!state.ParkedForAvailability) Write(state with { ParkedForAvailability = true });
            return true;
        });

    private bool TryComplete(GoalResearchRunClaim claim, GoalResearchRunOutcome outcome, GoalResearchBatchResult? result = null,
        CancellationToken ct = default) => TryComplete(claim, outcome, result, ct, null, out _);

    private bool TryComplete(GoalResearchRunClaim claim, GoalResearchRunOutcome outcome, GoalResearchBatchResult? result,
        CancellationToken ct, GoalResearchDraftResult? draft, out GoalResearchDraft? replacedDraft)
    {
        if (!Enum.IsDefined(outcome) || (outcome == GoalResearchRunOutcome.Completed && result is null))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        GoalResearchDraft? previous = null;
        IReadOnlyList<GoalResearchPrintablePair> cleanup = [];
        bool written = WithSchedule(claim.Revision, create: false, (approval, state) =>
        {
            if (state?.ActiveRun != claim) return false;
            if (state.StopRequestedRunId == claim.RunId)
            {
                if (result is not null) throw new OperationCanceledException("Stop was requested for this research run.");
                outcome = GoalResearchRunOutcome.Interrupted;
            }
            var collection = state.LastCollection;
            if (result is not null)
            {
                GoalResearchBatchResult sources = VerifyResult(result, approval.Scope);
                if (state.StagedCollection is { } checkpoint
                    && ((sources with { Pages = checkpoint.Result.Pages }) != checkpoint.Result
                        || !sources.Pages.SequenceEqual(checkpoint.Result.Pages))) throw InvalidState();
                VerifyDraftResult(draft, _approvals.ReadDraftRecipe(claim.Revision), sources);
                if (state.StagedDraft is { } draftCheckpoint)
                    VerifyDraftCompletion(draftCheckpoint, state.StagedCollection ?? throw InvalidState(), draft);
                if (state.StagedExtraction is { } extraction && draft?.Draft is { } completed
                    && !GoalResearchDraftPipeline.MatchesExtraction(completed, extraction.Extraction)) throw InvalidState();
                DateTimeOffset savedUtc = _clock.GetUtcNow();
                // Completion must not predate any durable dependency, including a
                // source-only checkpoint from a draft that did not produce text.
                if (savedUtc < (state.StagedDraft?.SavedUtc ?? state.StagedExtraction?.SavedUtc
                    ?? state.StagedCollection?.SavedUtc ?? claim.ClaimedUtc)
                    || sources.Pages.Any(page => page.RetrievedUtc < claim.ClaimedUtc || page.RetrievedUtc > savedUtc))
                    throw new OperationCanceledException("The research receipt has inconsistent timestamps.");
                collection = new GoalResearchCollectionReceipt(claim, savedUtc, sources, draft);
                outcome = sources.Pages.Count > 0 && (draft is null || draft.Outcome == GoalResearchDraftOutcome.Ready)
                    ? GoalResearchRunOutcome.Completed : GoalResearchRunOutcome.Failed;
            }
            Write(state with { ActiveRun = null, LastOutcome = outcome, LastCollection = collection, LastSettledRun = claim,
                StopRequestedRunId = null, StagedCollection = null, StagedDraft = null, StagedExtraction = null,
                ParkedForAvailability = false }, ct);
            cleanup = UnpublishedPairs(state.StagedDraft, state.LastCollection?.DraftResult?.Draft, draft?.Draft);
            if (draft?.Draft is not null) previous = state.LastCollection?.DraftResult?.Draft;
            return true;
        });
        // Called under the claimed execution lease; other schedules and readers are not locked during file I/O.
        if (written && cleanup.Count > 0)
            GoalResearchObjects.DiscardVerifiedPairs(ObjectsDirectory(claim.Revision), cleanup);
        replacedDraft = previous;
        return written;
    }

    /// <summary>Hold through all work and cleanup, then record the outcome. Disposing
    /// without an outcome makes the journal eligible for interrupted recovery.</summary>
    internal sealed class ClaimedGoalResearchRun(GoalResearchScheduleStore owner, GoalResearchScopeApproval approval,
        GoalResearchRunClaim claim, FileStream execution, GoalResearchDraftRecipe? recipe,
        GoalResearchBatchResult? recoveredCollection = null, GoalResearchDraft? recoveredDraft = null,
        GoalResearchDraftExtraction? recoveredExtraction = null,
        IReadOnlyList<GoalResearchPrintablePair>? recoveredPrintablePairs = null) : IDisposable
    {
        private FileStream? _execution = execution;
        private readonly object _gate = new();

        internal GoalResearchScopeApproval Approval { get; } = approval;
        internal GoalResearchRunClaim Claim { get; } = claim;
        internal GoalResearchDraftRecipe? Recipe { get; } = recipe;
        internal GoalResearchBatchResult? RecoveredCollection { get; } = recoveredCollection;
        internal GoalResearchDraft? RecoveredDraft { get; } = recoveredDraft;
        internal GoalResearchDraftExtraction? RecoveredExtraction { get; } = recoveredExtraction;
        internal IReadOnlyList<GoalResearchPrintablePair>? RecoveredPrintablePairs { get; } = recoveredPrintablePairs;

        internal bool MustStop
        {
            get
            {
                lock (_gate) return _execution is null || owner.MustStop(Claim);
            }
        }

        internal bool TryParkForAvailability()
        {
            lock (_gate)
                return _execution is not null && owner.TryParkForAvailability(Claim);
        }

        internal bool TryComplete(GoalResearchRunOutcome outcome)
        {
            lock (_gate)
                return _execution is not null && owner.TryComplete(Claim, outcome);
        }

        internal bool TryStageCollection(GoalResearchBatchResult result, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(result);
            lock (_gate)
                return _execution is not null && owner.TryStageCollection(Claim, result, ct);
        }

        internal bool TryStageExtraction(GoalResearchDraftExtraction extraction, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(extraction);
            lock (_gate)
                return _execution is not null && owner.TryStageExtraction(Claim, extraction, ct);
        }

        internal bool TryStageTextDraft(GoalResearchDraft draft, DateTimeOffset started, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(draft);
            lock (_gate)
                return _execution is not null && owner.TryStageCompletedDraft(Claim, draft, started, printable: false, ct);
        }

        internal bool TryStagePrintableDraft(GoalResearchDraft draft, DateTimeOffset started, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(draft);
            lock (_gate)
                return _execution is not null && owner.TryStageCompletedDraft(Claim, draft, started, printable: true, ct);
        }

        internal bool TryStagePrintablePair(GoalResearchPrintablePair pair, CancellationToken ct)
        {
            lock (_gate)
                return _execution is not null && owner.TryStagePrintablePair(Claim, pair, ct);
        }

        internal bool TrySaveCollection(GoalResearchBatchResult result, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(result);
            lock (_gate)
                return _execution is not null && owner.TryComplete(Claim, GoalResearchRunOutcome.Completed, result, ct);
        }

        internal bool TrySaveDraft(GoalResearchBatchResult result, GoalResearchDraftResult draft, CancellationToken ct) =>
            TrySaveDraft(result, draft, ct, out _);

        internal bool TrySaveDraft(GoalResearchBatchResult result, GoalResearchDraftResult draft, CancellationToken ct,
            out GoalResearchDraft? replacedDraft)
        {
            ArgumentNullException.ThrowIfNull(result);
            ArgumentNullException.ThrowIfNull(draft);
            replacedDraft = null;
            lock (_gate)
                return _execution is not null && owner.TryComplete(Claim, GoalResearchRunOutcome.Completed, result, ct, draft, out replacedDraft);
        }

        public void Dispose()
        {
            lock (_gate)
            {
                _execution?.Dispose();
                _execution = null;
            }
        }
    }

    private T WithSchedule<T>(string revision, bool create,
        Func<GoalResearchScopeApproval, GoalResearchScheduleState?, T> act)
    {
        lock (_gate)
        {
            var approval = _approvals.Read(revision)
                ?? throw new InvalidGoalResearchRequestException("No saved approval matches this revision.");
            if (!GoalResearchApprovalStore.CheckDirectory(_directory, InvalidState))
            {
                if (!create) return act(approval, null);
                Directory.CreateDirectory(_directory);
                if (!GoalResearchApprovalStore.CheckDirectory(_directory, InvalidState)) throw InvalidState();
            }

            // Serialize read/modify/write across Core instances. Never unlink the lease.
            string leasePath = Path.Combine(_directory, ".schedule-lease");
            IsRegularFile(leasePath);
            using var lease = new FileStream(leasePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            return act(approval, ReadState(approval));
        }
    }

    private GoalResearchScheduleState? ReadState(GoalResearchScopeApproval approval)
    {
        string revision = approval.Revision;
        string path = StatePath(revision);
        if (!IsRegularFile(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        long length = stream.Length;
        if (length is <= 0 or > MaximumStateBytes) throw InvalidState();
        byte[] bytes = new byte[(int)length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1) throw InvalidState();
        GoalResearchScheduleState? state;
        try { state = JsonSerializer.Deserialize<GoalResearchScheduleState>(bytes); }
        catch (JsonException) { throw InvalidState(); }
        if (state is null || state.Schema != Schema || state.Revision != revision || state.PolicyRevision < 0 ||
            state.Enabled != state.NextDueUtc.HasValue || state.NextDueUtc == default(DateTimeOffset) ||
            state.PairedDeviceId is not null && !IsDeviceId(state.PairedDeviceId) ||
            state.StopRequestedRunId is { } stopId && (stopId == Guid.Empty || stopId != state.ActiveRun?.RunId) ||
            state.LastOutcome is { } outcome && !Enum.IsDefined(outcome) ||
            state.ParkedForAvailability && (state.ActiveRun is null || state.StagedCollection is null) ||
            state.ActiveRun is { } claim && (claim.Revision != revision || claim.RunId == Guid.Empty ||
                claim.ClaimedUtc == default || state.LastOutcome is not null))
            throw InvalidState();
        if (state.ShareDraftWithPhone && (state.PairedDeviceId is null || _approvals.ReadDraftRecipe(revision) is null))
            throw InvalidState();
        if (state.StagedCollection is { } stage)
        {
            if (state.ActiveRun is null || stage.Run != state.ActiveRun || stage.SavedUtc < state.ActiveRun.ClaimedUtc
                || stage.DraftResult is not null || _approvals.ReadDraftRecipe(revision) is null)
                throw InvalidState();
            var stagedSources = VerifyResult(stage.Result, approval.Scope);
            if (stagedSources.Pages.Any(page => page.RetrievedUtc < stage.Run.ClaimedUtc || page.RetrievedUtc > stage.SavedUtc))
                throw InvalidState();
            state = state with { StagedCollection = stage with { Result = stagedSources } };
        }
        if (state.StagedExtraction is { } extractionStage)
            VerifyStagedExtraction(extractionStage, state.StagedCollection ?? throw InvalidState(), exact: false);
        if (state.StagedDraft is { } draft)
        {
            VerifyStagedDraft(draft, state.StagedCollection ?? throw InvalidState(), _approvals.ReadDraftRecipe(revision));
            if (state.StagedExtraction is { } extraction) VerifyDraftExtraction(draft, extraction);
            else if (!draft.Draft.PrintableDesignRequested) throw InvalidState();
            VerifyPrintableProgress(draft, state.LastCollection?.DraftResult?.Draft);
        }
        if (state.LastCollection is { } receipt)
        {
            if (receipt.Run is not { RunId: var id, ClaimedUtc: var start } || id == Guid.Empty || start == default
                || receipt.Run.Revision != revision || receipt.SavedUtc == default || id == state.ActiveRun?.RunId)
                throw InvalidState();
            var sources = VerifyResult(receipt.Result, approval.Scope);
            VerifyDraftResult(receipt.DraftResult, _approvals.ReadDraftRecipe(revision), sources);
            state = state with { LastCollection = receipt with { Result = sources } };
        }
        if (state.LastSettledRun is { } settled && (settled.Revision != revision || settled.RunId == Guid.Empty
            || settled.ClaimedUtc == default || state.LastOutcome is null)
            || state.LastOutcome == GoalResearchRunOutcome.Completed && (state.LastCollection?.Result.Pages.Count is not > 0
                || state.LastSettledRun != state.LastCollection.Run
                || state.LastCollection.DraftResult is { Outcome: not GoalResearchDraftOutcome.Ready })
            || state.LastOutcome == GoalResearchRunOutcome.Failed && state.LastCollection?.Run == state.LastSettledRun
                && state.LastCollection?.DraftResult is { Outcome: GoalResearchDraftOutcome.Ready })
            throw InvalidState();
        return state;
    }

    private static void VerifyDraftResult(GoalResearchDraftResult? draft, GoalResearchDraftRecipe? recipe,
        GoalResearchBatchResult sources)
    {
        if (recipe is null && draft is null) return;
        if (recipe is null || draft is null || !Enum.IsDefined(draft.Outcome))
            throw InvalidState();
        if (draft.Outcome != GoalResearchDraftOutcome.Ready)
        {
            if (draft.Draft is not null || sources.Pages.Count == 0 && draft.Outcome != GoalResearchDraftOutcome.NoEvidence)
                throw InvalidState();
            return;
        }
        if (draft.Draft is not { } body || !GoalResearchDraftPipeline.IsValidDraftReceipt(body, recipe, sources))
            throw InvalidState();
    }

    private static GoalResearchBatchResult VerifyResult(GoalResearchBatchResult? result, GoalResearchScope scope)
    {
        if (result?.Pages is not { } pages || result.AttemptedPages < 0 || result.AttemptedPages > scope.MaxPages
            || pages.Count > result.AttemptedPages || result.UnavailableHosts < 0 || result.UnavailableHosts > scope.ApprovedHosts.Count
            || result.DuplicateExcerpts < 0 || result.DuplicateExcerpts > result.AttemptedPages
            || result.UnreadablePages < 0 || result.UnreadablePages > result.AttemptedPages
            || result.AttemptedPages != pages.Count + result.DuplicateExcerpts + result.UnreadablePages)
            throw InvalidState();
        var copy = new List<GoalResearchPage>(pages.Count);
        foreach (var page in pages)
        {
            if (copy.Count >= scope.MaxPages || page?.Url is not { Length: > 0 and <= 2048 }
                || !Uri.TryCreate(page.Url, UriKind.Absolute, out var url)
                || !scope.ApprovedHosts.Contains(url.IdnHost, StringComparer.Ordinal)
                || page.Title is not { Length: <= GoalResearchPageTransport.MaximumTitleCharacters }
                || page.Excerpt is not { Length: > 0 and <= GoalResearchPageTransport.MaximumExcerptCharacters }
                || string.IsNullOrWhiteSpace(page.Excerpt) || page.RetrievedUtc == default
                || page.DeclaredPublication is { } declared && GoalResearchPublicationMetadata.Parse(declared.Value, page.RetrievedUtc) != declared)
                throw InvalidState();
            try { GoalResearchDiscovery.ApprovePage(new(url.IdnHost, page.Url, true)); }
            catch (InvalidGoalResearchRequestException) { throw InvalidState(); }
            copy.Add(page);
        }
        if (copy.Count != pages.Count) throw InvalidState();
        return result with { Pages = copy.AsReadOnly() };
    }

    private void Write(GoalResearchScheduleState state, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(state);
        if (bytes.Length > MaximumStateBytes) throw InvalidState();
        string temporary = Path.Combine(_directory, ".schedule-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool owned = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                owned = true;
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, StatePath(state.Revision), overwrite: true);
            owned = false;
        }
        finally
        {
            if (owned)
                try { File.Delete(temporary); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private string StatePath(string revision) => Path.Combine(_directory, revision + ".json");

    private static bool IsRegularFile(string path)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(path); }
        catch (FileNotFoundException) { return false; }
        if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw InvalidState();
        return true;
    }

    private static InvalidOperationException InvalidState() =>
        new("The saved research schedule could not be verified and was not changed.");
}
