using System;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX;

/// <summary>
/// Playnite Console Mode glue: optional Playnite start with PaRuX, the pad "switch Console/Desktop" action and returning to PaRuX when a
/// Playnite that PaRuX started closes. Core owns every decision (display connected? fallback? single instance?); this partial only asks
/// and then brings PaRuX forward. Nothing here touches Playnite's files or any process PaRuX did not start.
/// </summary>
public sealed partial class MainWindow
{
    private int _playniteWatchRunning;
    private long _playniteConsoleEpoch;
    private long _retiredPlayniteForegroundEpoch;
    private readonly SemaphoreSlim _consoleLaunchAdmission = new(1, 1);
    private readonly ConsoleSupportAppLifecycle _consoleSupportApps = new(Log.Write);

    internal static string? PlayniteDisplayId()
    {
        string id = SettingsStore.Current.Data.ConsoleTargetDisplayId ?? string.Empty;
        return string.IsNullOrWhiteSpace(id) ? null : id;
    }

    /// <summary>Called once after the Console/TV start decision. Does nothing unless the owner turned "Start Playnite with PaRuX" on.</summary>
    internal async Task ApplyPlayniteStartupAsync(bool hasPlayRequest)
    {
        long consoleEpoch = Volatile.Read(ref _playniteConsoleEpoch);
        bool IsCurrent() => !App.IsShuttingDown && !_playniteConsoleHandoffActive &&
            !_playniteDesktopFallbackAtStartup && !_reviewedTvStartupClaimed && !_playniteAcceptedWithoutDesktopHandoff && consoleEpoch == Volatile.Read(ref _playniteConsoleEpoch);
        bool CanDispatch() => IsCurrent() && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive();

        try
        {
            if (hasPlayRequest || !IsCurrent()) return;
            var status = await PlayniteClient.Current.GetStatusAsync();
            if (!status.Succeeded || status.Value is not { } s) return;
            if (!s.Settings.LaunchAtStartup || s.Settings.Skipped || !s.Component.Detected) return;

            // Prefer a manual/TV Console request already in progress. Do not hold this
            // gate during optional status discovery, and never retry a retired startup.
            if (!_consoleLaunchAdmission.Wait(0)) return;
            try
            {
                if (!CanDispatch()) return;
                var result = await PlayniteClient.Current.LaunchAtStartupAsync(PlayniteDisplayId());
                Log.Write("Playnite startup: " + (result.Value?.Outcome ?? result.Error ?? "no answer"));
                if (IsCurrent() && result.Succeeded &&
                    PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(result.Value) is { } anchor)
                    BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch);
            }
            finally { _consoleLaunchAdmission.Release(); }
        }
        catch (Exception ex) { Log.Write("Playnite startup failed: " + ex.GetType().Name); }
    }

    // The TV-facing game library belongs to Playnite, not to PaRuX's legacy WinUI
    // fullscreen presenter. This flag also prevents the independent startup hook from
    // opening a second Playnite instance or re-selecting the Desktop mode.
    private volatile bool _playniteConsoleHandoffActive;
    private long _ownedPlayniteConsoleHandoffEpoch;
    private volatile bool _playniteDesktopFallbackAtStartup;
    // A selected-TV startup never falls through to the independent generic startup hook.
    private volatile bool _reviewedTvStartupClaimed;
    // Suppresses only the independent optional app-start hook, not future manual visits.
    private volatile bool _playniteAcceptedWithoutDesktopHandoff;

    /// <summary>
    /// Console-first startup: open the already installed Playnite Fullscreen directly.
    /// No native PaRuX Gaming Home is constructed on success; no Playnite theme or
    /// controller files are altered. On failure the caller retains its safe legacy fallback.
    /// </summary>
    internal async Task<ConsolePlayniteStartResult> TryStartPlayniteConsoleAsync(bool explicitRequest = false,
        PlayniteConnectedTvLaunchRequest? automaticTv = null, CancellationToken cancellationToken = default,
        Func<bool>? ownsAutomaticTv = null, Func<bool>? ownsStartupPreference = null,
        PlayniteConnectedTvLaunchRequest? reviewedStartupTv = null, WorkflowQueueIdentity? reviewedAutomaticTvCore = null)
    {
        bool ConsoleVisitAlive() => !App.IsShuttingDown && !cancellationToken.IsCancellationRequested;
        bool CanDispatchManual() => ConsoleVisitAlive() && !GamingManager.Current.IsActive
            && !LocalAiController.Current.IsGameActive() && (ownsStartupPreference?.Invoke() ?? true);
        bool CanDispatchAutomaticTv() => automaticTv != null && ownsAutomaticTv?.Invoke() == true
            && reviewedAutomaticTvCore is not null
            && PaRuXServerController.TryReadReviewedCoreIdentity() == reviewedAutomaticTvCore
            && MayLaunchForSelectedTv(automaticTv, cancellationToken);
        if (!_consoleLaunchAdmission.Wait(0)) return ConsolePlayniteStartResult.Unavailable;
        try
        {
            if (App.IsShuttingDown || _playniteConsoleHandoffActive)
                return ConsolePlayniteStartResult.Unavailable;
            if (automaticTv == null && !CanDispatchManual())
                return ConsolePlayniteStartResult.Unavailable;
            if (automaticTv != null && !CanDispatchAutomaticTv())
                return ConsolePlayniteStartResult.Unavailable;
            GamingCallResult<PlayniteLaunchResultDto> result;
            if (reviewedStartupTv != null)
            {
                if (automaticTv != null || explicitRequest || ownsStartupPreference is null
                    || PaRuXServerController.TryReadReviewedCoreIdentity() is not { } peer)
                    return ConsolePlayniteStartResult.Unavailable;
                bool CanDispatchExactStartup() => CanDispatchManual()
                    && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
                if (!CanDispatchExactStartup() || !await PlayniteClient.Current.IsReviewedStartupTvStillPresentAsync(
                        peer, reviewedStartupTv, cancellationToken) || !CanDispatchExactStartup())
                    return ConsolePlayniteStartResult.Unavailable;
                result = await PlayniteClient.Current.LaunchReviewedTvStartupAsync(
                    peer, reviewedStartupTv, CanDispatchExactStartup, cancellationToken);
                if (!result.Succeeded || result.Value is not { Ok: true, Outcome: "started", Mode: PlayniteModes.Console })
                    return ConsolePlayniteStartResult.Unavailable;
                // The exact launch may already have committed. A late preference,
                // Core or display change must not minimize or apply Console side effects.
                if (!CanDispatchExactStartup() || !await PlayniteClient.Current.IsReviewedStartupTvStillPresentAsync(
                        peer, reviewedStartupTv, cancellationToken) || !CanDispatchExactStartup())
                {
                    _playniteAcceptedWithoutDesktopHandoff = true;
                    return ConsolePlayniteStartResult.AcceptedWithoutDesktopHandoff;
                }
            }
            else
            {
                PlayniteStatusDto? status;
                if (automaticTv == null)
                {
                    var before = await PlayniteClient.Current.GetStatusAsync(cancellationToken);
                    status = before.Succeeded ? before.Value : null;
                }
                else
                    status = await PlayniteClient.Current.ReadConnectedTvStatusAsync(
                        reviewedAutomaticTvCore!, CanDispatchAutomaticTv, cancellationToken);
                if (status is null) return ConsolePlayniteStartResult.Unavailable;
                if (automaticTv == null)
                {
                    // A manual or app-start Console request keeps its existing behavior and fallback policy.
                    if (!CanDispatchManual()) return ConsolePlayniteStartResult.Unavailable;
                    var topology = await GamingCoreTopologyProvider.Provider.ReadAsync(cancellationToken);
                    if (!CanDispatchManual()) return ConsolePlayniteStartResult.Unavailable;
                    RefreshTvSettingsFromSnapshot(topology);
                }
                else if (status.Component.Running || status.Session.PlayniteRunning || status.Session.TrackedProcessCount != 0)
                    return ConsolePlayniteStartResult.Unavailable;
                if (!ConsoleModeReadiness.ShouldStartWithConsole(status.Settings, status.Component, explicitRequest)) return ConsolePlayniteStartResult.Unavailable;

                if (automaticTv == null && !CanDispatchManual())
                    return ConsolePlayniteStartResult.Unavailable;
                if (automaticTv != null && !CanDispatchAutomaticTv())
                    return ConsolePlayniteStartResult.Unavailable;

                result = automaticTv == null
                    ? await PlayniteClient.Current.LaunchAsync(PlayniteModes.Console, PlayniteDisplayId(), cancellationToken, explicitRequest)
                    : await PlayniteClient.Current.LaunchForConnectedTvAsync(
                        automaticTv, reviewedAutomaticTvCore!, CanDispatchAutomaticTv, cancellationToken);
            }
            // The Core request may already have committed. A retired automatic
            // ticket cannot start a second, Desktop-side handoff; do not retry,
            // stop Playnite, or disturb any already-owned session.
            if (automaticTv != null && (!result.Succeeded
                || result.Value is not { Ok: true, Outcome: "started", Mode: PlayniteModes.Console }
                || !CanDispatchAutomaticTv()))
                return ConsolePlayniteStartResult.Unavailable;
            if (automaticTv != null)
            {
                // Topology events are deliberately coalesced while the Core launch
                // is in flight. Reobserve passively before applying local effects;
                // the accepted launch itself is never retried, moved, or stopped.
                var currentTopology = await PlayniteClient.Current.ReadConnectedTvTopologyAsync(
                    reviewedAutomaticTvCore!, CanDispatchAutomaticTv, cancellationToken);
                if (!CanDispatchAutomaticTv() || !PlayniteTvConnectionGate.Matches(currentTopology, automaticTv))
                    return ConsolePlayniteStartResult.Unavailable;
            }
            // An accepted Core launch may already have committed. A retired
            // manual request cannot start local focus, power or helper changes.
            if (automaticTv == null && !ConsoleVisitAlive())
                return ConsolePlayniteStartResult.Unavailable;
            Log.Write("Playnite-first Console handoff: " + (result.Value?.Outcome ?? result.Error ?? "no answer"));
            ConsolePlayniteStartResult outcome = result.Succeeded
                ? ConsoleModeReadiness.ClassifyStart(result.Value)
                : ConsolePlayniteStartResult.Unavailable;
            if (automaticTv == null && !CanDispatchManual())
            {
                if (outcome == ConsolePlayniteStartResult.Unavailable) return outcome;
                // Core retains its existing process tracking and ownership.
                // No Desktop effects need restoration, so do not start a
                // return watcher or supplement this accepted result.
                _playniteAcceptedWithoutDesktopHandoff = true;
                return ConsolePlayniteStartResult.AcceptedWithoutDesktopHandoff;
            }
            if (outcome == ConsolePlayniteStartResult.DesktopFallback)
            {
                // The TV can disconnect between the shell probe and Core's final
                // launch check. Playnite already started Desktop: do not start it
                // again or overlay another fullscreen UI on the wrong monitor.
                _playniteDesktopFallbackAtStartup = true;
                return outcome;
            }
            if (outcome != ConsolePlayniteStartResult.Fullscreen)
                return ConsolePlayniteStartResult.Unavailable;

            var anchor = ConsoleModeReadiness.IsOwnedConsoleHandoff(result.Value)
                ? PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(result.Value) : null;
            long foregroundEpoch = Interlocked.Increment(ref _playniteConsoleEpoch);
            Volatile.Write(ref _ownedPlayniteConsoleHandoffEpoch, anchor is not null ? foregroundEpoch : 0);
            _playniteConsoleHandoffActive = true;
            // The automatic route never raises an unrelated Playnite window by process name.
            if (automaticTv == null && reviewedStartupTv == null && PlayniteFullscreenFocusPolicy.FromLaunch(result.Value) is { } focus)
                RaisePlayniteFullscreen(foregroundEpoch, focus);
            Task powerApply = ApplyConsolePowerProfileAsync();
            _ = ApplyConsoleGameBarBlockAsync();
            Guid supportSession = Guid.NewGuid();
            ConsoleSupportAppLifecycle.Session? support = _consoleSupportApps.TryBegin(
                CanStartConsoleSupportAppsAsync, () => StartConsoleSupportAppsAsync(supportSession),
                () => StopConsoleSupportAppsAsync(supportSession));
            // Only the accepted launch can supply a counter from its own Core lifetime.
            // Legacy replies and external Fullscreen can still drive cleanup, not focus return.
            // Console owns a dedicated watch even if the generic return watch is running.
            bool cleanupOnly = anchor is null;
            BeginPlayniteReturnWatchCore(anchor?.BeforeCloseCounter, forceReturn: false,
                watchExternalClose: cleanupOnly,
                externalInitiallyRunning: cleanupOnly,
                consoleHandoffWatcher: true, support: support,
                mayReleaseOnOwnedDesktop: anchor != null && explicitRequest && result.Value!.Outcome == "started",
                expectedLauncherEpoch: anchor?.LauncherEpoch, powerApply: powerApply);
            return ConsolePlayniteStartResult.Fullscreen;
        }
        catch (Exception ex)
        {
            Log.Write("Playnite-first Console handoff failed: " + ex.GetType().Name);
            return ConsolePlayniteStartResult.Unavailable;
        }
        finally { _consoleLaunchAdmission.Release(); }
    }

    private static bool CanChangePlayniteForeground() => !App.IsShuttingDown
        && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive();

    /// <summary>Hides PaRuX behind Playnite only while the foreground is still safe. The AI keeps running.</summary>
    internal bool TryMinimizeForPlayniteConsole()
    {
        if (!CanChangePlayniteForeground() || AppWindow.Presenter is not Microsoft.UI.Windowing.OverlappedPresenter p)
            return false;
        p.Minimize();
        return true;
    }

    /// <summary>
    /// "Start PaRuX in Console mode" (Settings): no TV needed, any controller. Starts Playnite Fullscreen and minimizes PaRuX; if Playnite
    /// is missing, skipped, refuses or a game is active, PaRuX just opens normally (never a native TV takeover). True when this handled the start.
    /// </summary>
    internal async Task<bool> ApplyAlwaysConsoleStartupAsync()
    {
        if (!SettingsStore.Current.Data.StartInConsoleMode) return false;
        if (GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive()) return true;   // a game is running: never take the screen
        ConsolePlayniteStartResult result = await TryStartPlayniteConsoleAsync(explicitRequest: true,
            ownsStartupPreference: () => ConsoleStartupPreferenceStillEnabled(alwaysConsole: true));
        switch (ConsoleModeReadiness.FollowUp(result, alwaysConsole: true))
        {
            case ConsoleStartFollowUp.MinimizePaRuX:
                if (ConsoleStartupPreferenceStillEnabled(alwaysConsole: true) && TryMinimizeForPlayniteConsole())
                    Log.Write("Console mode start: Playnite Fullscreen accepted; PaRuX minimized, AI stays available.");
                break;
            default:
                if (result != ConsolePlayniteStartResult.AcceptedWithoutDesktopHandoff)
                    Log.Write("Console mode start: Playnite Fullscreen was not started (" + result + "); PaRuX stays open.");
                break;
        }
        return true;
    }

    private static bool ConsoleStartupPreferenceStillEnabled(bool alwaysConsole)
    {
        var current = SettingsStore.Current.Data;
        return ConsoleStartupPolicy.PreferenceStillEnabled(alwaysConsole, current.StartInConsoleMode,
            current.ConsoleStartOnTvWhenPresent);
    }

    /// <summary>
    /// An explicit Console request (--playnite-console, pad action, second launch): start Playnite Fullscreen straight away, like the owner's
    /// Console Mode shortcut. True when Fullscreen is now up (PaRuX minimized); false means the caller should show the launcher so the
    /// reason or the Detect / Locate / Install / Skip setup is visible.
    /// </summary>
    internal async Task<bool> TryDirectPlayniteConsoleAsync()
    {
        ConsolePlayniteStartResult result = await TryStartPlayniteConsoleAsync(explicitRequest: true);
        if (ConsoleModeReadiness.FollowUp(result, alwaysConsole: true) != ConsoleStartFollowUp.MinimizePaRuX)
            return result is ConsolePlayniteStartResult.DesktopFallback or ConsolePlayniteStartResult.AcceptedWithoutDesktopHandoff;
        TryMinimizeForPlayniteConsole();
        return true;
    }

    /// <summary>Pad action: Console &lt;-&gt; Desktop for a Playnite PaRuX started. A refusal is shown as a short toast.</summary>
    private async Task PadSwitchPlayniteAsync()
    {
        long consoleEpoch = Volatile.Read(ref _playniteConsoleEpoch);
        bool IsCurrent() => !App.IsShuttingDown && consoleEpoch == Volatile.Read(ref _playniteConsoleEpoch)
            && !GamingManager.Current.IsActive && !LocalAiController.Current.IsGameActive();
        if (!IsCurrent()) return;

        string? displayId = PlayniteDisplayId();
        bool SameDisplay() => string.Equals(displayId, PlayniteDisplayId(), StringComparison.Ordinal);
        bool OwnsAction() => IsCurrent() && SameDisplay();
        var peer = await PlayniteClient.Current.AdmitControllerSwitchCoreAsync(OwnsAction, CancellationToken.None);
        if (!IsCurrent()) return;
        bool SameCore() => peer is not null && PaRuXServerController.TryReadReviewedCoreIdentity() == peer;
        bool CanDispatch() => OwnsAction() && SameCore();
        if (peer is null || !CanDispatch())
        {
            PadToast(PadT("The reviewed Core or display is unavailable. Check Playnite status before switching again.",
                "Il Core o lo schermo verificato non è disponibile. Controlla lo stato di Playnite prima di riprovare."));
            return;
        }
        var before = await PlayniteClient.Current.ReadControllerSwitchStatusAsync(peer, CanDispatch);
        if (!IsCurrent() || !SameCore()) return;
        if (!SameDisplay())
        {
            PadToast(PadT("The selected display changed. Check Playnite status before switching again.",
                "Lo schermo scelto è cambiato. Controlla lo stato di Playnite prima di riprovare."));
            return;
        }
        if (PlayniteLauncherAvailability.ReviewSwitch(before) is not { } reviewedSource)
        {
            PadToast(PadT("Switching requires a known PaRuX-started mode and the other Playnite mode.",
                "Per cambiare modalità, PaRuX deve aver avviato quella attuale e l’altra deve essere disponibile."));
            return;
        }

        var result = await PlayniteClient.Current.SwitchControllerAtReviewedCoreAsync(peer, displayId, reviewedSource, CanDispatch);
        if (!CanDispatch()) return;
        var anchor = PlayniteLauncherAvailability.ConfirmSwitchReturn(before, result);
        if (anchor is null)
        {
            PadToast((result is { Ok: false, Outcome: "refused" } refusal ? refusal.Message : null)
                ?? PadT("The switch was not confirmed. Check Playnite status before trying again.",
                    "Il cambio modalità non è confermato. Controlla lo stato di Playnite prima di riprovare."));
            return;
        }

        BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch);
        PadToast(result?.Mode == PlayniteModes.Console ? "Playnite Console" : "Playnite Desktop");
    }

    /// <summary>
    /// Watches (bounded, one loop) until the Playnite that PaRuX started closes, then returns to PaRuX. The decision, the idle bound and the
    /// "wait for the game" rule live in <see cref="PlayniteReturnWatcher"/> (unit-tested with a fake status source). An explicit Console
    /// handoff always returns; Playnite started by the user, or while a game runs, never moves PaRuX.
    /// </summary>
    internal void BeginPlayniteReturnWatch(long? beforeLaunchCounter = null, bool forceReturn = false,
        bool watchExternalClose = false, bool externalInitiallyRunning = false, Guid? expectedLauncherEpoch = null) =>
        BeginPlayniteReturnWatchCore(beforeLaunchCounter, forceReturn, watchExternalClose, externalInitiallyRunning,
            consoleHandoffWatcher: false, support: null, expectedLauncherEpoch: expectedLauncherEpoch);

    private void BeginPlayniteReturnWatchCore(long? beforeLaunchCounter, bool forceReturn,
        bool watchExternalClose, bool externalInitiallyRunning, bool consoleHandoffWatcher,
        ConsoleSupportAppLifecycle.Session? support, bool mayReleaseOnOwnedDesktop = false, Guid? expectedLauncherEpoch = null,
        Task? powerApply = null)
    {
        long consoleEpoch = Volatile.Read(ref _playniteConsoleEpoch);
        if (!consoleHandoffWatcher &&
            (_playniteConsoleHandoffActive || Interlocked.Exchange(ref _playniteWatchRunning, 1) == 1)) return;

        bool CanReturn() => !App.IsShuttingDown && consoleEpoch == Volatile.Read(ref _playniteConsoleEpoch)
            && (consoleHandoffWatcher || !_playniteConsoleHandoffActive);

        bool force = forceReturn || (consoleHandoffWatcher && !watchExternalClose);
        string returnLine = consoleHandoffWatcher
            ? "Playnite-first Console handoff: Playnite closed, returning to PaRuX"
            : "Playnite closed, returning to PaRuX";
        _ = Task.Run(async () =>
        {
            bool confirmedConsoleExit = false;
            try
            {
                PlayniteReturnWatchOutcome outcome = await PlayniteReturnWatcher.RunAsync(
                    PlayniteClient.Current.ObserveRunningReturnStatusAsync,
                    (delay, ct) => Task.Delay(delay, ct),
                    () => App.IsShuttingDown || (!consoleHandoffWatcher && consoleEpoch != Volatile.Read(ref _playniteConsoleEpoch)),
                    Log.Write,
                    beforeLaunchCounter, force, watchExternalClose, externalInitiallyRunning,
                    returnLine, TimeSpan.FromSeconds(3),
                    releaseOnOwnedDesktopReplacement: mayReleaseOnOwnedDesktop && support is not null
                        ? () => support.TryEndAfterStartupAsync(() => CanReturn() && !GamingManager.Current.IsActive)
                        : null,
                    expectedLauncherEpoch: expectedLauncherEpoch,
                    confirmForeground: (witness, sequence, ct) =>
                        ConfirmPlayniteForegroundAsync(witness, sequence, consoleEpoch, CanReturn, ct));
                if (consoleHandoffWatcher) Volatile.Write(ref _retiredPlayniteForegroundEpoch, consoleEpoch);
                confirmedConsoleExit = consoleHandoffWatcher && CanReturn() &&
                    outcome is PlayniteReturnWatchOutcome.Returned or PlayniteReturnWatchOutcome.SettledNoReturn;
            }
            catch (Exception ex) { Log.Write("Playnite return watch stopped: " + ex.GetType().Name); }
            finally
            {
                if (consoleHandoffWatcher)
                {
                    Volatile.Write(ref _retiredPlayniteForegroundEpoch, consoleEpoch);
                    try
                    {
                        Task powerRestore = RestoreConsolePowerProfileAsync(powerApply ?? Task.CompletedTask);
                        Task gameBarRestore = RestoreConsoleGameBarBlockAsync(consoleEpoch);
                        try
                        {
                            if (support is not null) await support.EndAsync(retryUnconfirmedEarlyStop: confirmedConsoleExit);
                        }
                        finally { await Task.WhenAll(powerRestore, gameBarRestore).ConfigureAwait(false); }
                    }
                    finally
                    {
                        // Do not admit another Console start while the old support-app Stop
                        // or power and Game Bar restores could still run. A provider failure/timeout must not stick the UI.
                        Volatile.Write(ref _ownedPlayniteConsoleHandoffEpoch, 0);
                        _playniteConsoleHandoffActive = false;
                    }
                }
                else Interlocked.Exchange(ref _playniteWatchRunning, 0);
            }
        });
    }

    private async Task<PlayniteReturnAdmission> ConfirmPlayniteForegroundAsync(PlayniteReturnWitness witness,
        long minimumSequence, long consoleEpoch, Func<bool> ownsVisit, CancellationToken ct)
    {
        if (!ownsVisit() || !witness.IsFresh(TimeProvider.System)
            || PaRuXServerController.TryReadReviewedCoreIdentity() is not { } exactCore)
            return PlayniteReturnAdmission.Retry;

        var latest = await PlayniteClient.Current.ObserveReviewedForegroundAsync(exactCore, ct).ConfigureAwait(false);
        if (latest is null || !ownsVisit() || PaRuXServerController.TryReadReviewedCoreIdentity() != exactCore)
            return PlayniteReturnAdmission.Retry;

        PlayniteReturnAdmission decision = witness.Check(latest, minimumSequence, TimeProvider.System);
        if (decision != PlayniteReturnAdmission.Ready) return decision;
        return await PlayniteReturnObservation.QueueForegroundAsync(witness,
            run => _dispatcher.TryEnqueue(() => run()),
            () => ownsVisit() && PaRuXServerController.TryReadReviewedCoreIdentity() == exactCore
                && ownsVisit() && CanChangePlayniteForeground(),
            () => ReturnToPaRuXAfterPlaynite(consoleEpoch), TimeProvider.System, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Playnite (and any game it started) has ended: show the main window again (Chat/Home), restoring it from minimized or hidden
    /// state. The window object lives for the whole process (closing only hides it), so "recreating" is a plain show.
    /// </summary>
    private bool ReturnToPaRuXAfterPlaynite(long consoleEpoch)
    {
        try
        {
            if (App.IsShuttingDown) return false;
            // The Core marker and the Desktop Gaming projection may update on
            // different ticks. Recheck both on the dispatcher before taking focus.
            if (GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive())
            {
                Log.Write("Playnite return skipped: a game became active.");
                return false;
            }
            // Retire deferred Fullscreen focus before moving this window.
            Volatile.Write(ref _retiredPlayniteForegroundEpoch, consoleEpoch);
            PadBringForward();
            ShowChat();
        }
        catch (Exception ex) { Log.Write("Playnite return failed: " + ex.GetType().Name); }
        return true; // An admitted native focus attempt is not replayed.
    }

    /// <summary>
    /// Raises Playnite Fullscreen above the windows that were already open (an Explorer window must not stay in front of the
    /// Console). Nothing is minimized and nothing is done while a game is running.
    /// </summary>
    private void RaisePlayniteFullscreen(long consoleEpoch, PlayniteOwnedFullscreenFocus target)
    {
        bool MayRaise() => _playniteConsoleHandoffActive
            && consoleEpoch == Volatile.Read(ref _playniteConsoleEpoch)
            && consoleEpoch == Volatile.Read(ref _ownedPlayniteConsoleHandoffEpoch)
            && consoleEpoch != Volatile.Read(ref _retiredPlayniteForegroundEpoch)
            && CanChangePlayniteForeground();
        _ = Task.Run(async () =>
        {
            try
            {
                bool ok = await ForegroundWindowHelper.BringOwnedFullscreenForwardAsync(target,
                    MayRaise, TimeSpan.FromSeconds(12));
                Log.Write(ok ? "Playnite Fullscreen raised to the foreground." : "Playnite Fullscreen could not be raised (Windows kept the focus or a game is active).");
            }
            catch (Exception ex) { Log.Write("Playnite Fullscreen raise failed: " + ex.GetType().Name); }
        });
    }
}
