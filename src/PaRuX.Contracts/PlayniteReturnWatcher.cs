namespace PaRuX.Contracts;

/// <summary>What the return watch should do after one status sample.</summary>
public enum PlayniteReturnDecision
{
    /// <summary>Nothing to act on yet (Playnite still open, no answer, or not started by PaRuX).</summary>
    KeepWatching,
    /// <summary>Playnite Fullscreen already closed but a game it started is still running: do not touch the focus.</summary>
    WaitForGame,
    /// <summary>The PaRuX-started Playnite and every tracked game have ended and the owner wants PaRuX back: bring it forward.</summary>
    ReturnToPaRuX,
    /// <summary>Playnite ended but PaRuX must not come forward (preference off, or Playnite was started by the user): only clean up.</summary>
    SettledNoReturn
}

public enum PlayniteReturnWatchOutcome { Returned, SettledNoReturn, TimedOut, Cancelled }

public enum PlayniteReturnAdmission { Retry, Retire, Ready, Dispatched }

/// <summary>One observed owned close; a newer process observation may confirm it, not replace it.</summary>
public sealed record PlayniteReturnWitness(Guid LauncherEpoch, long BeforeCloseCounter, long ClosedCounter,
    long ProcessSequence, long ObservedAt, bool ForceReturn)
{
    internal static readonly TimeSpan Freshness = TimeSpan.FromSeconds(8);

    internal bool IsFresh(TimeProvider clock)
    {
        long now = clock.GetTimestamp();
        return now >= ObservedAt && clock.GetElapsedTime(ObservedAt, now) <= Freshness;
    }

    internal bool WasSuperseded(PlayniteStatusDto status) =>
        status.Session.LauncherEpoch != LauncherEpoch || status.Session.PaRuXLaunchedClosedCounter != ClosedCounter
        || status.Session.PaRuXLaunchedPlaynite || status.Session.PlayniteRunning || status.Component.Running;

    internal PlayniteReturnAdmission Check(PlayniteStatusDto status, long minimumSequence, TimeProvider clock)
    {
        if (!IsFresh(clock) || status.Session.ProcessSnapshotUnavailable) return PlayniteReturnAdmission.Retry;
        if (status.Session.LauncherEpoch != LauncherEpoch) return PlayniteReturnAdmission.Retire;
        if (status.Session.ProcessObservationSequence <= ProcessSequence
            || status.Session.ProcessObservationSequence < minimumSequence) return PlayniteReturnAdmission.Retry;
        if (WasSuperseded(status) || (!ForceReturn && !status.Settings.ReturnToPaRuXOnClose))
            return PlayniteReturnAdmission.Retire;
        return PlayniteReturnWatchPolicy.ShouldBringForward(BeforeCloseCounter, status, ForceReturn)
            && string.IsNullOrEmpty(status.Session.GameProcessName)
            ? PlayniteReturnAdmission.Ready : PlayniteReturnAdmission.Retry;
    }
}

/// <summary>Pure, single decision of the Playnite return watch. No I/O, no clock: fully unit-testable.</summary>
public static class PlayniteConsoleReturnPolicy
{
    /// <param name="baseline">Closed counter captured before the launch.</param>
    /// <param name="externalOwned">Playnite was already running and was not started by PaRuX (never resume for it).</param>
    /// <param name="observedExternalRunning">An external Playnite was seen running at least once.</param>
    /// <param name="forceReturn">An explicit Console handoff always comes back, independent of the optional preference.</param>
    public static PlayniteReturnDecision Decide(long? baseline, PlayniteStatusDto? status, bool forceReturn,
        bool externalOwned = false, bool observedExternalRunning = false)
    {
        if (status is null || status.Session.ProcessSnapshotUnavailable) return PlayniteReturnDecision.KeepWatching;
        if (externalOwned)
            return PlayniteReturnWatchPolicy.ExternalCloseSettled(status, observedExternalRunning)
                ? PlayniteReturnDecision.SettledNoReturn
                : PlayniteReturnDecision.KeepWatching;
        if (PlayniteReturnWatchPolicy.OwnedCloseSettled(baseline, status))
            return PlayniteReturnWatchPolicy.ShouldBringForward(baseline, status, forceReturn)
                ? PlayniteReturnDecision.ReturnToPaRuX
                : PlayniteReturnDecision.SettledNoReturn;
        return PlayniteReturnWatchPolicy.KeepPendingClose(baseline, status, forceReturn)
            ? PlayniteReturnDecision.WaitForGame
            : PlayniteReturnDecision.KeepWatching;
    }
}

/// <summary>
/// The bounded, single-loop Playnite return watch, with its status source, delay and clock injected so tests can drive it with a fake
/// watcher. It never returns more than once, never loops after a decision, and ends by itself when nothing of Playnite is alive for
/// <c>maxIdle</c> consecutive samples.
/// </summary>
public static class PlayniteReturnWatcher
{
    // At the normal three-second polling cadence this permits ordinary
    // jitter but not a machine sleep or long stall between idle witnesses.
    public static async Task<PlayniteReturnWatchOutcome> RunAsync(
        Func<CancellationToken, Task<PlayniteStatusDto?>> poll,
        Func<TimeSpan, CancellationToken, Task> delay,
        Func<bool> shuttingDown,
        Action<string> log,
        long? baseline,
        bool forceReturn,
        bool externalOwned,
        bool externalInitiallyRunning,
        string returnLogLine,
        TimeSpan interval,
        int maxIdle = 40,
        CancellationToken ct = default,
        Func<Task<bool>>? releaseOnOwnedDesktopReplacement = null,
        Guid? expectedLauncherEpoch = null,
        TimeProvider? clock = null,
        Func<PlayniteReturnWitness, long, CancellationToken, Task<PlayniteReturnAdmission>>? confirmForeground = null)
    {
        // Keep the original close counter even when the regular return watcher follows the
        // replacement. Never infer a replacement from an unknown Console baseline.
        long? fullscreenBaseline = externalOwned ? null : baseline;
        clock ??= TimeProvider.System;
        (long Counter, long ObservedAt)? lastIdleDesktop = null;
        PlayniteReturnWitness? returnWitness = null;
        bool foregroundRetired = false;
        bool returnNeedsFreshPair = false;
        bool InObservationWindow(long from, long to) =>
            to >= from && clock.GetElapsedTime(from, to) <= PlayniteReturnWitness.Freshness;
        Guid? observationEpoch = null;
        long latestObservation = 0;
        bool desktopReleaseHandled = false;
        Task<bool>? pendingDesktopRelease = null;
        bool observedExternalRunning = externalInitiallyRunning;
        int idle = 0;
        bool waitingLogged = false;
        while (!shuttingDown() && !ct.IsCancellationRequested && idle < maxIdle)
        {
            // Do not wait on support cleanup while deciding whether the frontend closed.
            // A completed refusal/error can retry on another positive observation.
            if (pendingDesktopRelease is { IsCompleted: true })
            {
                desktopReleaseHandled = await pendingDesktopRelease.ConfigureAwait(false);
                pendingDesktopRelease = null;
            }

            long pollStartedAt = clock.GetTimestamp();
            PlayniteStatusDto? status;
            try { status = await poll(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return PlayniteReturnWatchOutcome.Cancelled;
            }

            // The status request can complete after the desktop retires this watch.
            // A late sample must not authorize Console cleanup or a return.
            if (ct.IsCancellationRequested) return PlayniteReturnWatchOutcome.Cancelled;
            if (shuttingDown()) return PlayniteReturnWatchOutcome.TimedOut;
            if (status is not null && expectedLauncherEpoch is { } epoch && status.Session.LauncherEpoch != epoch)
                return PlayniteReturnWatchOutcome.Cancelled; // a different owned-process lifetime cannot prove this return

            // Do not seed/advance a close counter or continue confirmation across an
            // unavailable sample. Treat it as a missing reply, within the same idle bound.
            if (status is not null && !status.Session.ProcessSnapshotUnavailable)
            {
                var session = status.Session;
                if (observationEpoch != session.LauncherEpoch)
                {
                    observationEpoch = session.LauncherEpoch;
                    latestObservation = 0;
                    lastIdleDesktop = null;
                }
                long sequence = session.ProcessObservationSequence;
                bool freshObservation = sequence > latestObservation;
                bool legacyObservation = sequence == 0 && latestObservation == 0;
                if (freshObservation) latestObservation = sequence;

                long now = clock.GetTimestamp();
                bool timelyObservation = InObservationWindow(pollStartedAt, now);
                if (!timelyObservation)
                {
                    // A suspended or stalled request can return pre-resume idle state.
                    // Keep the modern sequence watermark, so a quick replay of this
                    // same sample also cannot restore PaRuX or release support apps.
                    lastIdleDesktop = null;
                    returnNeedsFreshPair = true;
                }
                else if (!desktopReleaseHandled && releaseOnOwnedDesktopReplacement is not null &&
                    fullscreenBaseline is { } knownCounter)
                {
                    long counter = session.PaRuXLaunchedClosedCounter;
                    if (lastIdleDesktop is { } prior && (!InObservationWindow(prior.ObservedAt, pollStartedAt)
                        || !InObservationWindow(prior.ObservedAt, now)))
                        lastIdleDesktop = null;
                    if (counter > knownCounter && session.PaRuXLaunchedPlaynite && session.PlayniteRunning &&
                        session.LaunchedMode == PlayniteModes.Desktop && !PlayniteReturnWatchPolicy.HasActiveGame(session) &&
                        string.IsNullOrEmpty(session.GameProcessName) && session.ProcessObservationSequence > 0 &&
                        session.ProcessObservationSequence >= latestObservation)
                    {
                        // Repeated reads of one Core result cannot confirm that no game
                        // has started since the first read. Keep waiting for a later tick.
                        if (freshObservation)
                        {
                            if (lastIdleDesktop?.Counter == counter && pendingDesktopRelease is null && !ct.IsCancellationRequested)
                                pendingDesktopRelease = ObserveDesktopReleaseAsync(releaseOnOwnedDesktopReplacement, log);
                            lastIdleDesktop = (counter, now);
                        }
                        else if (lastIdleDesktop?.Counter != counter) lastIdleDesktop = null;
                    }
                    else lastIdleDesktop = null;
                }
                // The live ownership counter can change between reads of the same
                // process snapshot. Do not settle or move the close anchor until
                // a new observation also covers the tracked game state.
                if (timelyObservation && (freshObservation || legacyObservation))
                {
                    baseline ??= status.Session.PaRuXLaunchedClosedCounter;
                    if (externalOwned) observedExternalRunning |= status.Session.PlayniteRunning || status.Component.Running;
                    if (returnWitness is { } witnessed && witnessed.WasSuperseded(status)) foregroundRetired = true;
                    switch (PlayniteConsoleReturnPolicy.Decide(baseline, status, forceReturn, externalOwned, observedExternalRunning))
                    {
                        case PlayniteReturnDecision.ReturnToPaRuX:
                            if (confirmForeground is null)
                            {
                                log(returnLogLine);
                                return PlayniteReturnWatchOutcome.Returned;
                            }

                            // Cleanup may still settle normally if a replacement or newer
                            // unobserved close retires the original foreground obligation.
                            if (foregroundRetired || expectedLauncherEpoch is not { } exactEpoch || exactEpoch == Guid.Empty
                                || !baseline.HasValue || baseline.Value < 0 || baseline.Value == long.MaxValue
                                || session.PaRuXLaunchedClosedCounter != baseline.Value + 1)
                                return PlayniteReturnWatchOutcome.SettledNoReturn;
                            if (!freshObservation || !string.IsNullOrEmpty(session.GameProcessName)) break;
                            if (returnWitness is null || returnNeedsFreshPair || !returnWitness.IsFresh(clock))
                            {
                                returnWitness = new(exactEpoch, baseline.Value, session.PaRuXLaunchedClosedCounter,
                                    sequence, now, forceReturn);
                                returnNeedsFreshPair = false;
                                break;
                            }
                            if (sequence <= returnWitness.ProcessSequence) break;

                            PlayniteReturnAdmission admission;
                            try { admission = await confirmForeground(returnWitness, sequence, ct).ConfigureAwait(false); }
                            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return PlayniteReturnWatchOutcome.Cancelled; }
                            if (ct.IsCancellationRequested || shuttingDown()) return PlayniteReturnWatchOutcome.Cancelled;
                            if (admission == PlayniteReturnAdmission.Dispatched)
                            {
                                log(returnLogLine);
                                return PlayniteReturnWatchOutcome.Returned;
                            }
                            if (admission == PlayniteReturnAdmission.Retire) foregroundRetired = true;
                            break;
                        case PlayniteReturnDecision.SettledNoReturn:
                            log(externalOwned
                                ? "Playnite closed (started by the user): PaRuX stays where it is."
                                : "Playnite closed: PaRuX stays where it is (return preference is off).");
                            return PlayniteReturnWatchOutcome.SettledNoReturn;
                        case PlayniteReturnDecision.WaitForGame:
                            if (!waitingLogged) { log("Playnite closed while a game is still running: waiting for the game before returning to PaRuX."); waitingLogged = true; }
                            break;
                        default:
                            // A mode switch closes one owned Playnite and starts another: follow the new counter only while the replacement is
                            // alive. Never advance it merely because the counter moved: the close may still be settling (a stale process
                            // snapshot) and swallowing that bump is exactly what silently cancelled the return.
                            if (!externalOwned && status.Session.PaRuXLaunchedPlaynite)
                                baseline = status.Session.PaRuXLaunchedClosedCounter;
                            break;
                    }
                    idle = PlayniteReturnWatchPolicy.HasActiveFrontendOrGames(status) ? 0 : idle + 1;
                }
                else idle++;
            }
            else
            {
                lastIdleDesktop = null;
                returnNeedsFreshPair = true;
                idle++;
            }
            try { await delay(interval, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return PlayniteReturnWatchOutcome.Cancelled; }
        }
        return ct.IsCancellationRequested ? PlayniteReturnWatchOutcome.Cancelled : PlayniteReturnWatchOutcome.TimedOut;
    }

    private static async Task<bool> ObserveDesktopReleaseAsync(Func<Task<bool>> release, Action<string> log)
    {
        try { return await release().ConfigureAwait(false); }
        catch (Exception ex)
        {
            // Even if the watch settles before this task, own its exception here.
            try { log("Playnite Console support cleanup could not be completed: " + ex.GetType().Name); }
            catch { /* A diagnostic callback must not create an unobserved task failure. */ }
            return false;
        }
    }
}
