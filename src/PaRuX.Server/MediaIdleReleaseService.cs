using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Hosting;

namespace PaRuX.Server;

/// <summary>
/// After a completed media job, share one ten-minute idle timer for ComfyUI's cached weights
/// and the dedicated text assistant. A passive maintenance lease is acquired only when admitted work has drained.
/// ComfyUI can stay warm without its cached weights; the assistant is not replaced until needed.
/// Gaming already hard-stops local AI. Partial and failed release attempts are reported separately.
/// </summary>
public sealed class MediaIdleReleaseService
{
    internal static readonly TimeSpan IdleExpiry = TimeSpan.FromMinutes(10);
    internal static readonly TimeSpan BusyRetryDelay = TimeSpan.FromSeconds(5);
    internal const int BusyRetryCount = 6;
    /// <summary>Owner prefix of the exclusive lease a generation holds; the release lease ("media-idle:release") does not match.</summary>
    internal const string JobOwnerPrefix = "media:";
    internal const string MusicJobOwner = "music-generate";
    internal const string ImageRaceJobOwner = "engine-race:image";
    internal const string ExplicitMediaStartWriter = "runtime-action:media-start";
    internal const string ExplicitMediaStartCompleted = "runtime-action:media-start-completed";
    internal const string MediaRoleTransitionPrefix = "media-transition:role:";
    internal const string OwnedMediaRuntimeReplaced = "runtime-action:owned-media-runtime-replaced";

    // Actual user generation holds this writer for the complete admitted job.
    // Runtime observations may retire/arm idle release but are not generation activity.
    internal static bool TracksUserGeneration(string owner, StringComparison prefixComparison = StringComparison.Ordinal) =>
        owner.StartsWith(JobOwnerPrefix, prefixComparison)
        || owner is MusicJobOwner or ImageRaceJobOwner;

    internal static bool TracksJob(string owner) =>
        TracksUserGeneration(owner) || owner is ExplicitMediaStartCompleted or OwnedMediaRuntimeReplaced;

    public sealed record AssistantRootIdentity(int ProcessId, long StartUtcTicks);

    public sealed record IdleReleaseStatus(string State, string Message, DateTime? AtUtc,
        bool? CachedModelsReleased = null, bool? AssistantUnloaded = null,
        Guid ObservationScope = default, long? Cycle = null, bool? ImageCycle = null,
        // A quiescent explicit-start observation is not a job cycle, release, or measurement.
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        long? ExplicitIdleStartTransition = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? NotAttemptedReason = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        AssistantRootIdentity? ObservedAssistant = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        AssistantRootIdentity? ExitedAssistant = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        int? AssistantObservationVersion = null);

    internal sealed record AssistantReleaseAttempt(bool? Confirmed,
        Func<CancellationToken, Task<AssistantReleaseAttempt>>? RetryBeforeStop = null,
        bool ProcessGateBusy = false, bool SlotsBusy = false, AssistantRootIdentity? Exited = null)
    {
        internal static AssistantReleaseAttempt BusyBeforeProbe(
            Func<CancellationToken, Task<AssistantReleaseAttempt>>? retry) => new(false, retry, ProcessGateBusy: true);

        internal static AssistantReleaseAttempt BusySlotsBeforeStop(
            Func<CancellationToken, Task<AssistantReleaseAttempt>> retry) => new(false, retry, SlotsBusy: true);
    }

    internal sealed record Hooks(
        Func<bool> GamingActive,
        Func<CancellationToken, Func<bool>?, Task<bool>> Free,
        Func<CancellationToken, Func<bool>?, Task<AssistantReleaseAttempt>> ReleaseAssistant,
        Func<long, (MediaExecutionCoordinator.IdleReleaseAdmission Outcome, MediaExecutionCoordinator.Lease? Lease)> TryAcquireLease,
        Func<TimeSpan, CancellationToken, Task> Delay,
        Func<DateTime> UtcNow,
        TimeSpan IdleExpiry,
        Func<Func<bool>>? CaptureGamingEpochRetirement = null,
        Func<long, Func<bool>?>? ReadExplicitStartProof = null,
        Func<long, Func<bool>?>? ReadAssistantDrainProof = null,
        Func<long, CancellationToken, Task<MediaExecutionCoordinator.IdleReleaseDrain>>? WaitForDrain = null,
        Func<CancellationToken>? CaptureGamingCancellation = null,
        CancellationToken Shutdown = default);

    private readonly Hooks _hooks;
    private readonly object _gate = new();
    private readonly Guid _observationScope = Guid.NewGuid();
    private IdleReleaseStatus _status;
    private CancellationTokenSource? _timer;
    private Task _running = Task.CompletedTask;
    private long _lastJobTransition;
    private string? _busyOwner;
    private Func<bool>? _gamingEpochRetired;
    private CancellationToken _gamingCancellation;
    private Func<bool>? _assistantDrainScope;

    public MediaIdleReleaseService(LocalRuntimeService runtime, LocalAiProcessManager process, IHostApplicationLifetime lifetime)
        : this(new Hooks(
            () => runtime.GamingMode,
            process.TryFreeOwnedIdleMediaCacheAsync,
            process.AttemptIdleMediaAssistantReleaseAsync,
            MediaExecutionCoordinator.Current.TryAcquireIdleRelease,
            (delay, ct) => Task.Delay(delay, ct),
            () => DateTime.UtcNow,
            IdleExpiry,
            ReadExplicitStartProof: MediaExecutionCoordinator.Current.ReadExplicitMediaStartProof,
            ReadAssistantDrainProof: MediaExecutionCoordinator.Current.ReadPassiveAssistantDrainProof,
            WaitForDrain: MediaExecutionCoordinator.Current.WaitForIdleReleaseDrainAsync,
            CaptureGamingCancellation: () => runtime.GamingCancellationToken,
            Shutdown: lifetime.ApplicationStopping))
    {
        MediaExecutionCoordinator.Current.RegisterPassiveAssistantDrainCapture(process.CapturePassiveAssistantDrain);
        MediaExecutionCoordinator.Current.MediaLeaseChanged += OnLeaseChanged;
    }

    internal MediaIdleReleaseService(Hooks hooks)
    {
        _hooks = hooks;
        _status = new("idle", "No media job has finished yet.", null, ObservationScope: _observationScope);
    }

    public IdleReleaseStatus Snapshot()
    {
        lock (_gate)
        {
            // Do not display a retired timer as armed while cancellation settles.
            // Historical acknowledgements are not passive-only recovery evidence.
            if (_status.State is "armed" or "released" or "partially-released"
                && _gamingEpochRetired?.Invoke() == true)
                return _status with { State = "skipped", Message = GamingInterruptedObservation, ExitedAssistant = null };
            return _status;
        }
    }

    /// <summary>Project a live, exactly owned assistant only for an unchanged image observation.
    /// No path, model, runtime operation or admission is exposed.</summary>
    internal IdleReleaseStatus ObserveAssistant(Func<AssistantRootIdentity?> observe)
    {
        IdleReleaseStatus before = Snapshot();
        if (before.ImageCycle != true || before.State is not ("busy" or "armed"))
            return before with { AssistantObservationVersion = 1 };
        Func<bool>? drain;
        lock (_gate)
        {
            if (!ReferenceEquals(before, _status)) return Snapshot() with { AssistantObservationVersion = 1 };
            drain = _assistantDrainScope;
        }
        if (drain?.Invoke() == false)
            return before with { AssistantObservationVersion = 1 };
        AssistantRootIdentity? assistant;
        try { assistant = observe(); }
        catch (Exception ex) when (IsObservationFailure(ex)) { assistant = null; }
        IdleReleaseStatus after = Snapshot();
        return after with
        {
            ObservedAssistant = ReferenceEquals(before, after) && drain?.Invoke() != false ? assistant : null,
            AssistantObservationVersion = 1
        };
    }

    /// <summary>Test seam: completes when the timer task armed most recently has finished.</summary>
    internal Task WhenIdleForTests() { lock (_gate) return _running; }

    internal void OnLeaseChanged(string owner, bool acquired, long transition)
    {
        if (!TracksJob(owner)) return;
        // The runtime's token getter owns the Gaming gate. Never take that gate while
        // holding the observer lock; Gaming cancellation may be settling the previous wait.
        CancellationToken observedGaming = _hooks.CaptureGamingCancellation?.Invoke() ?? default;
        lock (_gate)
        {
            if (transition <= _lastJobTransition) return;
            // The coordinator records exclusive acquisition and release in consecutive
            // transitions. An out-of-order callback may arm cleanup, but cannot certify
            // a cycle whose matching start this observer never saw.
            long? cycle = acquired ? transition :
                _status.State == "busy" && _status.Cycle == transition - 1 &&
                string.Equals(_busyOwner, owner, StringComparison.Ordinal) ? _status.Cycle : null;
            if (acquired || !cycle.HasValue)
            {
                _gamingCancellation = observedGaming;
                _gamingEpochRetired = observedGaming.CanBeCanceled
                    ? () => observedGaming.IsCancellationRequested : _hooks.CaptureGamingEpochRetirement?.Invoke();
            }
            bool? imageCycle = cycle.HasValue ? owner == "media:image" : null;
            _busyOwner = acquired ? owner : null;
            _lastJobTransition = transition;
            bool explicitStart = owner == ExplicitMediaStartCompleted;
            Func<bool>? explicitScope = explicitStart ? _hooks.ReadExplicitStartProof?.Invoke(transition) : null;
            bool explicitStartWithoutPendingJob = explicitStart && (_timer is null || explicitScope is null);
            CancelTimerUnderLock();
            _assistantDrainScope = acquired || _hooks.ReadAssistantDrainProof is null ? null
                : _hooks.ReadAssistantDrainProof(transition) ?? (() => false);
            if (owner == OwnedMediaRuntimeReplaced)
            {
                _status = new IdleReleaseStatus("not-released", "The owned media runtime changed; no release was admitted for the prior media job.",
                    _hooks.UtcNow(), ObservationScope: _observationScope, NotAttemptedReason: "runtime-replaced");
                return;
            }
            if (explicitStartWithoutPendingJob)
            {
                _status = new IdleReleaseStatus("idle", "The media runtime was started explicitly; no media job idle release is pending.",
                    _hooks.UtcNow(), ObservationScope: _observationScope,
                    ExplicitIdleStartTransition: explicitScope is null ? null : transition);
                return;
            }
            if (acquired)
            {
                _status = new IdleReleaseStatus("busy", "A media job is running.", _hooks.UtcNow(), ObservationScope: _observationScope, Cycle: cycle, ImageCycle: imageCycle);
                return;
            }

            CancellationTokenSource timer = _hooks.Shutdown.CanBeCanceled
                ? CancellationTokenSource.CreateLinkedTokenSource(_hooks.Shutdown)
                : new CancellationTokenSource();
            _timer = timer;
            _status = new IdleReleaseStatus("armed", "Idle release will be checked after " + (int)_hooks.IdleExpiry.TotalMinutes + " idle minutes; no unload or memory recovery has been confirmed.", _hooks.UtcNow(), ObservationScope: _observationScope, Cycle: cycle, ImageCycle: imageCycle);
            Func<bool>? epochRetired = _gamingEpochRetired;
            Func<bool>? assistantScope = _assistantDrainScope;
            CancellationToken gamingCancellation = _gamingCancellation;
            bool matchedMediaCycle = cycle.HasValue && !explicitStart;
            _running = Task.Run(() => RunAsync(timer, transition, epochRetired, explicitScope, assistantScope,
                matchedMediaCycle, gamingCancellation));
        }
    }

    /// <summary>Bind the explicitly started Comfy peer and exact assistant launch.
    /// This proof observes ownership only; it confers no stop authority.</summary>
    internal static Func<bool>? CaptureExplicitStartOwnership<TMedia, TAssistant>(
        Func<bool> admitted, Func<TMedia?> readMedia, Func<TAssistant?> readAssistant,
        Func<TMedia, bool> ownsMediaListener, Func<TAssistant, bool> ownsAssistantListener)
        where TMedia : class where TAssistant : class
    {
        try
        {
            if (!admitted() || readMedia() is not { } media || readAssistant() is not { } assistant) return null;
            bool Current()
            {
                try
                {
                    bool Matches() => admitted() && EqualityComparer<TMedia>.Default.Equals(readMedia(), media)
                        && ReferenceEquals(readAssistant(), assistant);
                    return Matches() && ownsMediaListener(media) && ownsAssistantListener(assistant) && Matches();
                }
                catch (Exception ex) when (IsObservationFailure(ex)) { return false; }
            }
            return Current() ? Current : null;
        }
        catch (Exception ex) when (IsObservationFailure(ex)) { return null; }
    }

    internal static Func<bool>? CaptureManagedAssistantDrain<T>(Func<T?> readLaunch, Func<long> readLifecycle,
        Func<int> readPort) where T : class
    {
        long lifecycle = readLifecycle();
        T? launch = readLaunch();
        int port = readPort();
        bool Current() => launch is not null && port is > 0 and <= 65535
            && readLifecycle() == lifecycle && ReferenceEquals(readLaunch(), launch)
            && readPort() == port && readLifecycle() == lifecycle;
        return Current() ? Current : null;
    }

    internal static bool HasNewOwnedRuntime<T>(T? before, T? after,
        Func<T, (int Pid, long StartUtcTicks)> identify, Func<T, bool> owns,
        DateTime dispatchUtc, Func<DateTime> utcNow) where T : class
    {
        if (after is null) return false;
        var next = identify(after);
        if (next.Pid <= 0 || next.StartUtcTicks <= 0 || next.StartUtcTicks > DateTime.MaxValue.Ticks)
            return false;
        if (before is not null)
        {
            var previous = identify(before);
            if (previous.Pid > 0 && previous.StartUtcTicks > 0 && previous.StartUtcTicks <= DateTime.MaxValue.Ticks)
                return previous != next && owns(after);
        }

        // An absent record may have been denied or unreadable: its later
        // recovery cannot certify a change. Only a proved process created
        // strictly after dispatch and no later than this observation can.
        if (dispatchUtc.Kind != DateTimeKind.Utc || dispatchUtc.Ticks <= 0 ||
            dispatchUtc.Ticks >= next.StartUtcTicks || !owns(after))
            return false;
        DateTime observed = utcNow();
        return observed.Kind == DateTimeKind.Utc && observed.Ticks >= next.StartUtcTicks;
    }

    internal static bool IsObservationFailure(Exception ex) =>
        ex is IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or NotSupportedException;

    /// <summary>Acknowledge only a timely response for the still-owned listener; this is not a VRAM measurement.</summary>
    internal static bool ConfirmCacheRequest(bool success, Func<bool> isCurrent, Func<bool> ownsPort,
        CancellationToken caller, CancellationToken budget)
    {
        caller.ThrowIfCancellationRequested();
        if (!success || budget.IsCancellationRequested || !isCurrent() || !ownsPort() || !isCurrent())
        {
            caller.ThrowIfCancellationRequested();
            return false;
        }
        caller.ThrowIfCancellationRequested();
        return !budget.IsCancellationRequested;
    }

    public void CancelPending()
    {
        lock (_gate) CancelTimerUnderLock();
    }

    private void CancelTimerUnderLock()
    {
        _timer?.Cancel();
        _timer = null; // RunAsync owns disposal.
    }

    private bool IsCurrent(CancellationTokenSource timer) { lock (_gate) return ReferenceEquals(_timer, timer); }

    private void Publish(CancellationTokenSource timer, string state, string message,
        bool? cachedModelsReleased = null, bool? assistantUnloaded = null, string? notAttemptedReason = null,
        AssistantRootIdentity? exitedAssistant = null, bool invalidateImageCycle = false)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_timer, timer)) return;
            // A retired in-flight phase cannot establish either a passive
            // release or a passive failure. Keep its raw acknowledgements.
            if (state != "skipped" && _gamingEpochRetired?.Invoke() == true)
            {
                state = "skipped";
                message = GamingInterruptedObservation;
                notAttemptedReason = null;
            }
            _status = new IdleReleaseStatus(state, message, _hooks.UtcNow(), cachedModelsReleased, assistantUnloaded,
                _observationScope, _status.Cycle, invalidateImageCycle ? null : _status.ImageCycle,
                NotAttemptedReason: notAttemptedReason,
                ExitedAssistant: (state is "released" or "partially-released") && assistantUnloaded == true ? exitedAssistant : null);
        }
        Trace.TraceInformation("Media idle release: " + state + " - " + message);
    }

    // A provider can cancel its own step without cancelling the shared idle
    // cycle. Do not mask an independent cache or assistant cleanup outcome.
    private static bool IsStepFailure(Exception error, CancellationToken timer) =>
        error is not OutOfMemoryException && (error is not OperationCanceledException || !timer.IsCancellationRequested);

    private const string GamingInterruptedObservation =
        "Gaming Mode interrupted passive-release observation. Any recorded acknowledgements do not establish passive memory recovery.";

    private async Task RunAsync(CancellationTokenSource timer, long endedTransition, Func<bool>? epochRetired,
        Func<bool>? explicitScope, Func<bool>? assistantDrainScope, bool matchedMediaCycle, CancellationToken gamingCancellation)
    {
        // Do not admit a new cleanup phase from a pre-Gaming cycle even if the
        // desktop has already reopened. A started callback keeps its own fences.
        bool GamingBlocksCleanup() => _hooks.GamingActive() || epochRetired?.Invoke() == true;
        bool ExplicitScopeRetired() => explicitScope?.Invoke() == false;
        // Carry the cycle's Gaming epoch into the ongoing listener and exact
        // assistant commit observations, including an ordinary generation cycle.
        // A transient Gaming interval can end while either observation waits.
        Func<bool>? actionScope = epochRetired is null ? explicitScope : () =>
            !epochRetired() && !ExplicitScopeRetired() && !epochRetired();
        Func<bool>? assistantScope = assistantDrainScope is null ? actionScope
            : () => assistantDrainScope() && actionScope?.Invoke() != false && assistantDrainScope();
        const string explicitRetired = "The explicitly started media runtime changed; its idle timer did not admit further release.";

        try
        {
            MediaExecutionCoordinator.Lease? acquired;
            bool quietAdmission = false;
            if (matchedMediaCycle && epochRetired is not null && assistantDrainScope?.Invoke() == true
                && _hooks.WaitForDrain is { } observeDrain)
            {
                // Starting with a sleep and testing only instantaneous admission
                // misses foreground work that both starts and ends in that sleep.
                // Reuse the same exact drain stamp as for the renewed interval.
                acquired = await AcquireAfterQuietIntervalAsync(observeDrain).ConfigureAwait(false);
                if (acquired is null) return;
                quietAdmission = true;
            }
            else
            {
                if (!await WaitBeforeFurtherWork(_hooks.IdleExpiry, null).ConfigureAwait(false)) return;
                // Keep the existing bounded admission for unmatched, explicit-
                // start or otherwise unproved cycles. Never join the writer queue.
                for (int attempt = 0; ; attempt++)
                {
                    if (!CanContinue("Gaming Mode interrupted this idle cycle; the timer did not attempt release.", null))
                        return;

                    var admission = _hooks.TryAcquireLease(endedTransition);
                    acquired = admission.Lease;
                    if (admission.Outcome == MediaExecutionCoordinator.IdleReleaseAdmission.Acquired && acquired is not null)
                        break;
                    if (PublishDrainRefusal(admission.Outcome)) return;
                    if (attempt == BusyRetryCount)
                    {
                        if (!matchedMediaCycle || epochRetired is null || assistantDrainScope?.Invoke() != true
                            || _hooks.WaitForDrain is not { } waitForDrain)
                        {
                            Publish(timer, "not-released", "Other GPU work did not become idle; no media release was attempted.",
                                notAttemptedReason: "gpu-busy");
                            return;
                        }

                        acquired = await AcquireAfterQuietIntervalAsync(waitForDrain).ConfigureAwait(false);
                        if (acquired is null) return;
                        quietAdmission = true;
                        break;
                    }

                    if (!await WaitBeforeFurtherWork(BusyRetryDelay, null).ConfigureAwait(false)) return;
                }
            }

            bool freed = false;
            string? freeError = null;
            string? assistantError = null;
            AssistantReleaseAttempt assistant = new(null);
            bool assistantScopeUnavailable = false;
            bool assistantAdmissionRetired = false;
            bool assistantDeferredByArrival = false;
            long? writerArrival = acquired.IdleAssistantWriterArrival;
            MediaExecutionCoordinator? assistantCoordinator = acquired.Coordinator;
            MediaExecutionCoordinator.Lease? assistantLease = acquired;
            bool OwnsAssistantPhase() => writerArrival is long arrival && assistantCoordinator is not null
                && assistantLease is { } held && assistantCoordinator.OwnsIdleAssistantPhase(held, endedTransition, arrival);
            bool CurrentAssistantScope() => OwnsAssistantPhase() && assistantScope?.Invoke() != false && OwnsAssistantPhase();
            await using (acquired)
            {
                if (!CanContinue("Gaming Mode interrupted this idle cycle; the timer did not attempt release.", null))
                    return;

                if (quietAdmission && assistantDrainScope?.Invoke() != true)
                {
                    Publish(timer, "not-released", "The exact media assistant changed before the quiet-interval release.",
                        notAttemptedReason: "runtime-replaced");
                    return;
                }
                try { freed = await _hooks.Free(timer.Token, quietAdmission ? assistantScope : actionScope).ConfigureAwait(false); }
                catch (Exception ex) when (IsStepFailure(ex, timer.Token))
                { freeError = ex.GetType().Name; }

                if (!CanContinue("Gaming Mode interrupted the idle cycle during cache release; the timer did not touch the media assistant.", freed))
                    return;

                // Comfy cache release is independent. A missing or retired
                // drain witness cannot hand the assistant lane to a new launch.
                assistantScopeUnavailable = assistantDrainScope?.Invoke() == false;
                assistantAdmissionRetired = !OwnsAssistantPhase();
                assistantDeferredByArrival = quietAdmission && !assistantScopeUnavailable && assistantAdmissionRetired;
                if (!assistantScopeUnavailable && !assistantAdmissionRetired)
                {
                    assistant = await AttemptAssistant(ct => _hooks.ReleaseAssistant(ct, CurrentAssistantScope)).ConfigureAwait(false);
                    assistantAdmissionRetired = assistant.Confirmed != true && !OwnsAssistantPhase();
                }
            }

            // The first admission cannot survive a writer arrival. If the
            // assistant phase never began, allow one independent quiet window
            // after actual drain, using the same launch and not repeating /free.
            if (assistantDeferredByArrival && assistantDrainScope?.Invoke() == true
                && _hooks.WaitForDrain is { } observeAssistantDrain)
            {
                var renewed = await AcquireAfterQuietIntervalAsync(observeAssistantDrain, priorCache: freed)
                    .ConfigureAwait(false);
                if (renewed is not null)
                {
                    await using (renewed)
                    {
                        if (!CanContinue(GamingInterruptedObservation, freed)) return;
                        assistantLease = renewed;
                        writerArrival = renewed.IdleAssistantWriterArrival;
                        if (CurrentAssistantScope())
                        {
                            assistant = await AttemptAssistant(ct => _hooks.ReleaseAssistant(ct, CurrentAssistantScope))
                                .ConfigureAwait(false);
                            assistantAdmissionRetired = assistant.Confirmed != true && !OwnsAssistantPhase();
                        }
                    }
                }
            }

            for (int attempt = 0; !assistantAdmissionRetired && (assistant.ProcessGateBusy || assistant.SlotsBusy)
                && assistant.RetryBeforeStop is { } retry
                && attempt < BusyRetryCount; attempt++)
            {
                // Do not hold maintenance capacity while the foreground
                // transition settles. Re-admit the same ended job, never ComfyUI.
                if (!await WaitBeforeFurtherWork(BusyRetryDelay, freed).ConfigureAwait(false)) return;
                if (!CanContinue(GamingInterruptedObservation, freed)) return;
                var admission = _hooks.TryAcquireLease(endedTransition);
                if (admission.Outcome is MediaExecutionCoordinator.IdleReleaseAdmission.Superseded
                    or MediaExecutionCoordinator.IdleReleaseAdmission.Quarantined)
                    break;
                if (admission.Outcome != MediaExecutionCoordinator.IdleReleaseAdmission.Acquired || admission.Lease is null)
                    continue;
                await using (admission.Lease)
                {
                    if (!CanContinue(GamingInterruptedObservation, freed)) return;
                    if (assistantDrainScope?.Invoke() == false)
                    {
                        assistantScopeUnavailable = true;
                        break;
                    }
                    assistantLease = admission.Lease;
                    if (!OwnsAssistantPhase())
                    {
                        assistantAdmissionRetired = true;
                        break;
                    }
                    assistant = await AttemptAssistant(retry).ConfigureAwait(false);
                    assistantAdmissionRetired = assistant.Confirmed != true && !OwnsAssistantPhase();
                }
            }

            bool? assistantReleased = assistant.Confirmed;

            bool PublishDrainRefusal(MediaExecutionCoordinator.IdleReleaseAdmission? outcome)
            {
                if (outcome is not (MediaExecutionCoordinator.IdleReleaseAdmission.Superseded
                    or MediaExecutionCoordinator.IdleReleaseAdmission.Quarantined)) return false;
                bool superseded = outcome == MediaExecutionCoordinator.IdleReleaseAdmission.Superseded;
                Publish(timer, "not-released", superseded
                    ? "New media work superseded the idle timer; no media release was attempted."
                    : "A media worker owns quarantined GPU state; no idle release was attempted.",
                    notAttemptedReason: superseded ? "superseded" : "worker-quarantined");
                return true;
            }

            bool CanContinueQuietWindow(bool? priorCache)
            {
                if (!CanContinue(GamingInterruptedObservation, priorCache)) return false;
                if (assistantDrainScope?.Invoke() == true) return true;
                if (priorCache is null)
                    Publish(timer, "not-released", "The exact media assistant changed before the quiet-interval release.",
                        notAttemptedReason: "runtime-replaced");
                return false;
            }

            async Task<MediaExecutionCoordinator.Lease?> AcquireAfterQuietIntervalAsync(
                Func<long, CancellationToken, Task<MediaExecutionCoordinator.IdleReleaseDrain>> waitForDrain,
                bool? priorCache = null)
            {
                using var episode = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, gamingCancellation);
                try
                {
                    while (CanContinueQuietWindow(priorCache))
                    {
                        var observation = await waitForDrain(endedTransition, episode.Token).ConfigureAwait(false);
                        if (!CanContinue(GamingInterruptedObservation, priorCache)
                            || (priorCache is null && PublishDrainRefusal(observation.Refusal))
                            || !CanContinueQuietWindow(priorCache))
                            return null;
                        if (observation.Activity is not { } activity || observation.AdmitAfterQuietInterval is not { } admit)
                            return null;

                        Publish(timer, "armed", priorCache is null
                            ? "The exact work drained. Idle release will be checked after a fresh full inactivity interval."
                            : "The exact work drained. Only assistant release will be checked after a fresh full inactivity interval.",
                            // The shared single-image hardware observation no longer
                            // applies: its cache request came from an earlier interval.
                            invalidateImageCycle: priorCache is not null);
                        using var interval = CancellationTokenSource.CreateLinkedTokenSource(episode.Token);
                        Task quietDelay = _hooks.Delay(_hooks.IdleExpiry, interval.Token);
                        if (await Task.WhenAny(quietDelay, activity).ConfigureAwait(false) == activity)
                        {
                            interval.Cancel();
                            try { await quietDelay.ConfigureAwait(false); }
                            catch (OperationCanceledException) when (interval.IsCancellationRequested) { }
                            if (priorCache is not null) return null;
                            // The same exact episode can observe the next drain; this is
                            // not a poll, a second cleanup or a new admission scope.
                            continue;
                        }
                        await quietDelay.ConfigureAwait(false);
                        if (!CanContinueQuietWindow(priorCache)) return null;

                        // Activity may have won just after the delay woke. The exact
                        // coordinator generation is still checked atomically here.
                        var admission = admit();
                        if (admission.Outcome == MediaExecutionCoordinator.IdleReleaseAdmission.Acquired
                            && admission.Lease is not null)
                            return admission.Lease;
                        if (priorCache is not null || PublishDrainRefusal(admission.Outcome)) return null;
                    }
                    return null;
                }
                catch (OperationCanceledException) when (!timer.IsCancellationRequested && gamingCancellation.IsCancellationRequested)
                {
                    Publish(timer, "skipped", GamingInterruptedObservation, priorCache);
                    return null;
                }
            }

            async Task<bool> WaitBeforeFurtherWork(TimeSpan delay, bool? cache)
            {
                if (!gamingCancellation.CanBeCanceled)
                {
                    await _hooks.Delay(delay, timer.Token).ConfigureAwait(false);
                    return true;
                }

                // Retire idle waits, not cache requests or an already admitted
                // assistant probe/stop. Those keep their exact action fences.
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, gamingCancellation);
                try
                {
                    wait.Token.ThrowIfCancellationRequested();
                    await _hooks.Delay(delay, wait.Token).ConfigureAwait(false);
                    return true;
                }
                catch (OperationCanceledException) when (!timer.IsCancellationRequested && gamingCancellation.IsCancellationRequested)
                {
                    Publish(timer, "skipped", GamingInterruptedObservation, cache);
                    return false;
                }
            }

            bool CanContinue(string gamingMessage, bool? cache)
            {
                timer.Token.ThrowIfCancellationRequested();
                if (!IsCurrent(timer)) return false;
                if (GamingBlocksCleanup())
                {
                    Publish(timer, "skipped", gamingMessage, cache);
                    return false;
                }
                if (!ExplicitScopeRetired()) return true;
                Publish(timer, "skipped", explicitRetired, cache);
                return false;
            }

            async Task<AssistantReleaseAttempt> AttemptAssistant(Func<CancellationToken, Task<AssistantReleaseAttempt>> attempt)
            {
                try { return await attempt(timer.Token).ConfigureAwait(false); }
                catch (Exception ex) when (IsStepFailure(ex, timer.Token))
                {
                    assistantError = ex.GetType().Name;
                    return new(false);
                }
            }

            timer.Token.ThrowIfCancellationRequested();
            if (GamingBlocksCleanup())
            {
                Publish(timer, "skipped", GamingInterruptedObservation, freed, assistantReleased);
                return;
            }

            string media = freed ? "ComfyUI acknowledged the cache unload request; memory recovery is not measured."
                : freeError is not null ? "ComfyUI cache release failed: " + freeError + "."
                : "The current ComfyUI listener did not confirm the cache unload request.";
            string assistantMessage = assistantScopeUnavailable
                ? " No assistant from the exact completed media job remained eligible; no assistant stop was attempted."
                : assistantAdmissionRetired
                    ? " No assistant stop was confirmed under the exact idle admission after foreground activity."
                    : assistantReleased switch
            {
                true => " The verified media assistant process exited; memory recovery is not measured.",
                false when assistantError is not null => " Media assistant release failed: " + assistantError + ".",
                false when assistant.ProcessGateBusy => " No media assistant probe was admitted; its process gate was busy.",
                false when assistant.SlotsBusy => " The same media assistant still reported occupied text slots at the last check; no stop was attempted.",
                false => " The media assistant could not be safely unloaded.",
                null => " No media assistant stop was confirmed."
            };
            string state = freed && assistantReleased == true ? "released"
                : freed || assistantReleased == true ? "partially-released"
                : freeError is not null || assistantError is not null ? "failed" : "not-released";
            Publish(timer, state, media + assistantMessage, freed, assistantReleased, exitedAssistant: assistant.Exited);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Publish(timer, "failed", "Releasing idle media models failed: " + ex.GetType().Name);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_timer, timer)) _timer = null;
                timer.Dispose();
            }
        }
    }
}
