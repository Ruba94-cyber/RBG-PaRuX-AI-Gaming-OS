using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using PaRuX.Views;

namespace PaRuX;

/// <summary>
/// Hosts the "Playnite Console Mode" launcher surface: from the tray, from Settings, from a command-line argument
/// (--playnite-console, --playnite-desktop, --streaming, --playnite-settings, --playnite-launcher), from a shortcut or Jump List task, or
/// from another PaRuX process (single-instance request). One launcher at a time; a request that arrives while it is open runs inside it.
/// The surface lives in a ContentDialog, so the existing Console/TV pad navigation (and the raw-pad reader for pads WinUI does not drive)
/// operates it: directions move, A accepts, B goes back or closes.
/// </summary>
public sealed partial class MainWindow
{
    private PlayniteLauncherSurface? _plSurface;
    private ContentDialog? _plDialog;
    private int _playniteLauncherOpening;
    private int _playniteLauncherClosing;
    private PlayniteLauncherAction? _pendingLauncherAction;
    private bool _pendingLauncherGamepad;
    private bool _pendingLauncherFromRequest;

    // True only while the Console launcher surface is active. The established
    // handoff flag remains the source of truth once Playnite Fullscreen owns
    // the screen; this covers the real launcher interval, including raw-pad
    // navigation before the handoff completes.
    private volatile bool _playniteConsoleLauncherActive;

    /// <summary>True while the launcher is what the pad is operating (so the Console navigation code also acts outside fullscreen Console mode).</summary>
    private bool PlayniteLauncherOpen => _plSurface is not null;

    internal void ShowPlayniteLauncher(PlayniteLauncherAction action, bool gamepad = false, bool fromRequest = false) =>
        _ = ShowPlayniteLauncherAsync(action, gamepad, fromRequest);

    internal async Task ShowPlayniteLauncherAsync(PlayniteLauncherAction action, bool gamepad, bool fromRequest)
    {
        bool ownsOpening = false;
        bool ownsSurface = false;
        PlayniteLauncherSurface? surface = null;
        try
        {
            if (App.IsShuttingDown || CorporateMode.IsActive) return;
            if (action == PlayniteLauncherAction.None) action = PlayniteLauncherAction.Open;
            bool AlreadyHandledConsoleRequest() => PlayniteLauncherForegroundPolicy.AlreadyHandledConsoleRequest(
                action, fromRequest, _playniteConsoleHandoffActive, Volatile.Read(ref _playniteConsoleEpoch),
                Volatile.Read(ref _ownedPlayniteConsoleHandoffEpoch));
            if (AlreadyHandledConsoleRequest()) return;
            var requestedSurface = _plSurface;
            bool BorrowedVisitIsCurrent() => requestedSurface is null
                || (ReferenceEquals(_plSurface, requestedSurface) && Volatile.Read(ref _playniteLauncherClosing) == 0);
            PlayniteLauncherRequestDisposition disposition = PlayniteLauncherRequestPolicy.Decide(
                requestedSurface is not null,
                Volatile.Read(ref _playniteLauncherOpening) != 0,
                Volatile.Read(ref _playniteLauncherClosing) != 0);
            if (disposition == PlayniteLauncherRequestDisposition.QueueLatest)
            {
                // The current surface is being disposed. Keep only the latest
                // request and replay it after the owner releases the gate.
                _pendingLauncherAction = action;
                _pendingLauncherGamepad = gamepad;
                _pendingLauncherFromRequest = fromRequest;
                return;
            }
            if (disposition == PlayniteLauncherRequestDisposition.Ignore) return;
            // Requests arriving while a surface is being created must not
            // race the async preflight into creating a second dialog. Once a
            // surface exists, requests continue to run inside that surface.
            if (requestedSurface is null)
            {
                if (Interlocked.Exchange(ref _playniteLauncherOpening, 1) != 0) return;
                ownsOpening = true;
            }
            // A direct controller, tray shortcut or second-instance request
            // MUST NOT move PaRuX over a running game before Core can refuse
            // the actual Playnite start. Reject here before PadBringForward.
            if (PlayniteLauncherForegroundPolicy.RequiresGamePreflight(action))
            {
                if (GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive())
                {
                    PadToast(PadT("Finish the active game before opening another Playnite mode.",
                        "Termina il gioco attivo prima di aprire un'altra modalità Playnite."));
                    return;
                }
                GamingCallResult<PlayniteStatusDto> before = await PlayniteClient.Current.GetStatusAsync();
                // A request forwarded to an open launcher belongs only to that dialog visit.
                // Its status read must not foreground, reopen, or run inside a replacement.
                if (!BorrowedVisitIsCurrent() || App.IsShuttingDown || CorporateMode.IsActive || AlreadyHandledConsoleRequest()) return;
                if (!before.Succeeded ||
                    !PlayniteLauncherForegroundPolicy.MayOpen(action,
                        GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive(), before.Value))
                {
                    PadToast(PadT("Cannot safely open Playnite while a game is active or its status is unknown.",
                        "Impossibile aprire Playnite in sicurezza mentre un gioco è attivo o lo stato è sconosciuto."));
                    return;
                }
            }
            // Explicit Console request (argument, shortcut, pad action, second launch): go straight to Playnite Fullscreen like the owner's
            // Console Mode shortcut, without a dialog. If it cannot start, the launcher below shows the reason and the setup.
            if (action == PlayniteLauncherAction.Console && fromRequest && _plSurface is null && await TryDirectPlayniteConsoleAsync())
                return;
            if (!BorrowedVisitIsCurrent() || App.IsShuttingDown || CorporateMode.IsActive) return;
            // Direct Console preflight can refuse after a game starts. Do not
            // turn that refusal into a foreground launcher on top of the game.
            if (PlayniteLauncherForegroundPolicy.RequiresGamePreflight(action) && !CanChangePlayniteForeground()) return;
            if (AlreadyHandledConsoleRequest()) return;
            PadBringForward();
            if (!BorrowedVisitIsCurrent() || App.IsShuttingDown || CorporateMode.IsActive) return;
            if (_plSurface is { } open)
            {
                if (Volatile.Read(ref _playniteLauncherClosing) != 0)
                {
                    _pendingLauncherAction = action;
                    _pendingLauncherGamepad = gamepad;
                    _pendingLauncherFromRequest = fromRequest;
                    return;
                }
                await open.RunAsync(action, fromRequest);   // already open: the request runs inside it
                return;
            }
            if (RootGrid.XamlRoot is null) return;

            bool settingsOnly = action == PlayniteLauncherAction.Settings && fromRequest;
            bool large = gamepad;
            var dialog = new ContentDialog
            {
                XamlRoot = RootGrid.XamlRoot,
                Title = PadT("Playnite Console Mode", "Playnite Modalità Console"),
                CloseButtonText = PadT("Close", "Chiudi"),
                DefaultButton = ContentDialogButton.None
            };
            bool openControllerSettings = false;
            void RequestControllerSettings()
            {
                if (openControllerSettings || surface is null || !ReferenceEquals(_plSurface, surface)
                    || !ReferenceEquals(_plDialog, dialog) || Volatile.Read(ref _playniteLauncherClosing) != 0
                    || CorporateMode.IsActive || !CanChangePlayniteForeground()) return;
                openControllerSettings = true;
                try { dialog.Hide(); }
                catch (Exception ex)
                {
                    openControllerSettings = false;
                    Log.Write("Playnite launcher controller settings close failed: " + ex.GetType().Name);
                }
            }

            bool MayRestorePreferenceFocus()
            {
                if (surface is null || !ReferenceEquals(_plSurface, surface) || !ReferenceEquals(_plDialog, dialog)
                    || App.IsShuttingDown || !IsConsoleLauncherForeground()) return false;
                var (scope, _) = ConsoleFocusScope();
                // The in-app keyboard and any nested interactive popup belong to
                // their own input visit, not to the underlying preference.
                if (scope is null) return false;
                DependencyObject? element = surface.Root;
                for (int depth = 0; depth < 256 && element is not null; depth++)
                {
                    if (ReferenceEquals(element, scope)) return true;
                    element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element);
                }
                return false;
            }

            surface = new PlayniteLauncherSurface(DispatcherQueue, large, settingsOnly,
                () => { try { dialog.Hide(); } catch (Exception ex) { Log.Write("Playnite launcher close failed: " + ex.GetType().Name); } },
                onSubPage => dialog.CloseButtonText = onSubPage ? PadT("Back", "Indietro") : PadT("Close", "Chiudi"),
                RequestControllerSettings, MayRestorePreferenceFocus);
            ownsSurface = true;
            dialog.Resources["ContentDialogMaxWidth"] = large ? 740d : 620d;
            dialog.Content = new ScrollViewer
            {
                Content = surface.Root, MaxHeight = large ? 720 : 560,
                HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            surface.SetWindowWidth(RootGrid.ActualWidth);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(dialog, "PlayniteLauncher_Dialog");
            // B / Escape / the close button: on Settings or Shortcuts they go back one page first; only on the main page they close.
            dialog.Closing += (_, args) =>
            {
                if (!ReferenceEquals(_plSurface, surface) || !ReferenceEquals(_plDialog, dialog)) return;
                if (!openControllerSettings && args.Result == ContentDialogResult.None && surface.TryBack()) args.Cancel = true;
                // The dialog has accepted closing but ShowAsync may not have resumed yet.
                if (!args.Cancel) Interlocked.Exchange(ref _playniteLauncherClosing, 1);
            };
            dialog.Opened += (_, _) =>
            {
                if (App.IsShuttingDown || !ReferenceEquals(_plSurface, surface) || !ReferenceEquals(_plDialog, dialog)
                    || Volatile.Read(ref _playniteLauncherClosing) != 0) return;
                (Microsoft.UI.Xaml.Input.FocusManager.FindFirstFocusableElement(surface.Root) as Control)?.Focus(FocusState.Programmatic);
            };

            _plSurface = surface;
            _plDialog = dialog;
            StartConsoleRawPad();   // pads WinUI does not drive (for example Stadia) can operate the launcher too
            surface.Start();
            _ = surface.RunAsync(action, fromRequest);
            void ResizeLauncher(object sender, SizeChangedEventArgs args)
            {
                if (surface is not null && ReferenceEquals(_plSurface, surface)) surface.SetWindowWidth(args.NewSize.Width);
            }
            RootGrid.SizeChanged += ResizeLauncher;
            bool dialogCompleted = false;
            try
            {
                await dialog.ShowAsync();
                dialogCompleted = true;
            }
            catch (InvalidOperationException)
            {
                // Another dialog is already open: never stack two; say so instead of failing silently.
                PadToast(PadT("Close the open dialog first, then open Console Mode again.", "Chiudi prima la finestra aperta, poi riapri la modalità Console."));
            }
            finally
            {
                RootGrid.SizeChanged -= ResizeLauncher;
                Interlocked.Exchange(ref _playniteLauncherClosing, 1);
                CleanupPlayniteLauncherSurface(surface, clearOwner: true);
            }
            // Only a completed close initiated by this exact Settings visit may
            // open the existing PaRuX settings after the raw-pad owner is torn down.
            if (dialogCompleted && openControllerSettings && _plSurface is null && _plDialog is null
                && _pendingLauncherAction is null && !CorporateMode.IsActive && CanChangePlayniteForeground())
                ShowPadControllerSettings();
        }
        catch (Exception ex)
        {
            Log.Write("Playnite launcher failed: " + ex.GetType().Name + ": " + ex.Message);
            // A request routed into an already-open surface must not tear down
            // that surface or its raw-pad reader when only its action failed.
            if (surface is not null)
            {
                CleanupPlayniteLauncherSurface(surface, clearOwner: ownsSurface);
            }
            if (ownsSurface)
            {
                _plSurface = null;
                _plDialog = null;
                _playniteConsoleLauncherActive = false;
                StopConsoleRawPad();
            }
        }
        finally
        {
            if (ownsOpening)
            {
                Interlocked.Exchange(ref _playniteLauncherOpening, 0);
                if (!App.IsShuttingDown && _pendingLauncherAction is PlayniteLauncherAction pending)
                {
                    _pendingLauncherAction = null;
                    _ = ShowPlayniteLauncherAsync(pending, _pendingLauncherGamepad, _pendingLauncherFromRequest);
                }
            }
        }
    }

    private void CleanupPlayniteLauncherSurface(PlayniteLauncherSurface surface, bool clearOwner)
    {
        Interlocked.Exchange(ref _playniteLauncherClosing, 1);
        try { surface.Dispose(); }
        catch (Exception cleanupEx) { Log.Write("Playnite launcher cleanup failed: " + cleanupEx.GetType().Name); }
        finally
        {
            if (clearOwner)
            {
                _plSurface = null;
                _plDialog = null;
                _playniteConsoleLauncherActive = false;
                StopConsoleRawPad();
            }
            Interlocked.Exchange(ref _playniteLauncherClosing, 0);
        }
    }

    /// <summary>Tracks the mode selected inside the generic launcher while its surface is open.</summary>
    internal void SetPlayniteConsoleLauncherActive(bool active) => _playniteConsoleLauncherActive = active;

    /// <summary>
    /// Start-up resolution (arguments, held Ctrl/Shift) for this process. An explicit launcher request replaces the automatic Console/TV
    /// start and the Playnite-with-PaRuX start for this launch only; nothing else about the app changes. True when the launcher took over.
    /// </summary>
    internal bool ApplyPlayniteLauncherStartup()
    {
        PlayniteLauncherResolution resolution = PlayniteLauncherModeResolver.Resolve(App.StartupLauncherRequest, App.StartupCtrlHeld, App.StartupShiftHeld);
        if (resolution.Action == PlayniteLauncherAction.None) return false;
        Log.Write("Playnite launcher start: " + resolution.Action + " (" + resolution.Reason + ").");
        ShowPlayniteLauncher(resolution.Action, App.StartupLauncherRequest.Gamepad, fromRequest: true);   // not awaited: the rest of start-up goes on behind the open launcher
        return true;
    }
}
