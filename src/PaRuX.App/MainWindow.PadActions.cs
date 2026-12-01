using System.Linq;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using H.NotifyIcon.Core;
using Microsoft.UI.Windowing;
using PaRuX.Contracts;
using PaRuX.Services;
using WinRT.Interop;

namespace PaRuX;

/// <summary>
/// Runs the PaRuX actions bound to controller buttons (Settings > Controller buttons). The pad is read by <see cref="PadActionListener"/>;
/// this partial only decides (through <see cref="PadActionPolicy"/>, the Gaming hard-off rules) and executes on the UI thread. Nothing is
/// ever injected into a game, a game is never closed or suspended by "Open PaRuX menu", and a refusal shows a short tray balloon.
/// </summary>
public sealed partial class MainWindow
{
    private bool _padActionsStarted;
    private bool _padActionBusy;

    internal void StartPadActions()
    {
        if (_padActionsStarted) return;
        _padActionsStarted = true;
        PadActionListener.Current.ActionFired += OnPadActionFired;
        PadActionListener.Current.SetProfileProvider(() => PadControllerProfileResolver.Resolve(
            GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive(),
            _playniteConsoleHandoffActive || _playniteConsoleLauncherActive));
        PadActionListener.Current.Start(_dispatcher);
    }

    private static bool PadItalian => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";
    private static string PadT(string en, string it) => PadItalian ? it : en;

    private void PadToast(string message)
    {
        if (_trayDisposed) return;
        try { TrayIcon.ShowNotification("PaRuX", message, NotificationIcon.Info); }
        catch (Exception ex) { Log.Write("PadActions: notification failed: " + ex.GetType().Name); }
    }

    private void OnPadActionFired(PadButtonBinding binding, string device)
    {
        if (App.IsShuttingDown || _padActionBusy) return;   // one action at a time: a press during a running action is dropped
        _ = RunPadActionAsync(binding.ActionId, binding);
    }

    private static bool IsPadExtraAction(PadActionId action) =>
        action is PadActionId.OnScreenKeyboard or PadActionId.SendHotkey or PadActionId.RunProgram or PadActionId.CloseForegroundWindow;

    /// <summary>While a game is active, the desktop-input actions run only from a row the owner put in the Gaming table, so a Desktop
    /// shortcut or program never reaches a game by accident.</summary>
    /// Sending keys and closing windows are never allowed while a game is active: PaRuX does not inject input into a game.
    private static bool PadExtraAllowedWhileGaming(PadActionId action, PadButtonBinding? binding, bool gamingActive) =>
        !gamingActive || !IsPadExtraAction(action)
        || (action is not (PadActionId.SendHotkey or PadActionId.CloseForegroundWindow)
            && binding is not null && SettingsStore.Current.Data.PadActions.EffectiveBindingsFor(PadControllerProfile.Gaming).Any(b => b == binding));

    /// <summary>True while the Games home (slim Games tools page) or its install/import sub-page is the visible workspace.</summary>
    private bool GamesWorkspaceVisible() =>
        IsLazyPageVisible(StudioWorkspace.GamesTools) || GameLibraryPageIfCreated?.Visibility == Microsoft.UI.Xaml.Visibility.Visible;

    /// <summary>Controller entry to Games: the slim Games tools page with focus on its first Playnite action. Nothing is scanned or started.</summary>
    private void ShowGamesHomeFromController()
    {
        if (!IsWorkspaceAllowedForSetup(WorkspaceNavigationOrder.GamesWorkspaceTag)) return;
        ShowGamesHome();
        if (PeekPage(StudioWorkspace.GamesTools) is PaRuX.Views.GamesToolsView tools && !tools.FocusPrimaryAction())
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => tools.FocusPrimaryAction());
    }

    internal async Task RunPadActionAsync(PadActionId action, PadButtonBinding? binding = null)
    {
        _padActionBusy = true;
        try
        {
            // Carry the live Playnite Console handoff into policy evaluation. Existing bindings stay unchanged;
            // mode-aware controller profiles can now consume this runtime fact.
            // Keep the action gate aligned with the profile resolver: a locally launched game also
            // owns the Gaming hard-off boundary, even before GamingManager has observed it.
            bool gamingActive = GamingManager.Current.IsActive || LocalAiController.Current.IsGameActive();
            var ctx = new PadActionContext(gamingActive, _playniteConsoleHandoffActive, GamesWorkspaceVisible());
            PadActionDecision decision = PadActionPolicy.Decide(action, ctx);
            if (!decision.Allowed)
            {
                PadToast(decision.Reason(PadItalian));
                return;
            }
            if (!PadExtraAllowedWhileGaming(action, binding, gamingActive))
            {
                PadToast(PadT("Gaming is active: this action runs only from a row in the Gaming table.",
                    "Gaming è attivo: questa azione funziona solo da una riga della tabella Gaming."));
                return;
            }
            switch (action)
            {
                case PadActionId.OpenMenu:
                    PadBringForward();
                    break;
                case PadActionId.GamingLibrary:
                    PadBringForward();
                    ShowGamesHomeFromController();
                    break;
                case PadActionId.SwitchWorkspace:
                    PadBringForward();
                    if (GamesWorkspaceVisible()) ShowChat();
                    else ShowGamesHomeFromController();
                    break;
                case PadActionId.MiniAgent:
                    if (App.BubbleWin is { } bubble) bubble.ShowExpanded();
                    else PadToast(PadT("The mini agent is not ready yet.", "Il mini agente non è ancora pronto."));
                    break;
                case PadActionId.Dictation:
                    PadBringForward();
                    ShowChat();
                    ChatPage.ToggleDictationFromPad();   // refuses itself while Gaming is active
                    break;
                case PadActionId.Screenshot:
                    await PadScreenshotAsync();
                    break;
                case PadActionId.PauseResumeGame:
                    await PadPauseResumeAsync();
                    break;
                case PadActionId.LaunchPlayniteConsole:
                    // PaRuX owns the button binding and opens its controller-friendly
                    // launcher; Playnite remains the optional games frontend.
                    ShowPlayniteLauncher(PlayniteLauncherAction.Console, gamepad: true, fromRequest: true);
                    break;
                case PadActionId.LaunchPlayniteDesktop:
                    ShowPlayniteLauncher(PlayniteLauncherAction.Desktop, gamepad: true, fromRequest: true);
                    break;
                case PadActionId.SwitchPlaynite:
                    await PadSwitchPlayniteAsync();
                    break;
                case PadActionId.OnScreenKeyboard:
                    if (!PadExtraActions.ShowOnScreenKeyboard())
                        PadToast(PadT("The on-screen keyboard is not available on this PC.", "La tastiera su schermo non è disponibile su questo PC."));
                    break;
                case PadActionId.SendHotkey:
                    PadSendHotkey(binding);
                    break;
                case PadActionId.RunProgram:
                    PadRunProgram(binding);
                    break;
                case PadActionId.CloseForegroundWindow:
                    PadCloseForegroundWindow();
                    break;
                case PadActionId.OpenSettings:
                    ShowPadControllerSettings();
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Write("PadActions: " + action + " failed: " + ex.GetType().Name + ": " + ex.Message);
            PadToast(PadT("The controller action failed.", "L'azione del controller non è riuscita."));
        }
        finally { _padActionBusy = false; }
    }

    // ---- desktop input actions (OSK, hotkey, run program, close window): helpers live in PadExtraActions ------------------------
    private readonly PadExtraActions.ConfirmWindow _closeConfirm = new();

    private void PadSendHotkey(PadButtonBinding? binding)
    {
        if (binding?.Argument is not string combo || !PadExtraActions.TryParseHotkey(combo, out ushort[] keys))
        {
            PadToast(PadT("This shortcut row has no valid key combination.", "Questa riga di scorciatoia non ha una combinazione valida."));
            return;
        }
        if (!PadExtraActions.SendHotkey(keys))
            PadToast(PadT("The shortcut could not be sent.", "La scorciatoia non è stata inviata."));
    }

    private void PadRunProgram(PadButtonBinding? binding)
    {
        string? path = binding?.Argument;
        if (!PadExtraActions.IsRunPathUsable(path))
        {
            PadToast(PadT("That program is missing or is not a full path to an .exe or .lnk file.",
                "Quel programma non c'è, oppure il percorso non è un file .exe o .lnk completo."));
            return;
        }
        if (!PadExtraActions.RunProgram(path))
            PadToast(PadT("The program could not be started.", "Il programma non è stato avviato."));
    }

    /// <summary>First press arms ("press again within 3 s"), the second press on the same window sends WM_CLOSE. Never a kill.</summary>
    private void PadCloseForegroundWindow()
    {
        PadExtraActions.CloseRefusal refusal = PadExtraActions.CheckForegroundForClose(out IntPtr hwnd, out string title);
        if (refusal != PadExtraActions.CloseRefusal.None)
        {
            _closeConfirm.Disarm();
            PadToast(refusal switch
            {
                PadExtraActions.CloseRefusal.OwnWindow => PadT("PaRuX is the focused window, so it was not closed.", "PaRuX è la finestra attiva, quindi non è stata chiusa."),
                PadExtraActions.CloseRefusal.Shell => PadT("The desktop and taskbar cannot be closed.", "Desktop e barra delle applicazioni non si possono chiudere."),
                _ => PadT("No window to close.", "Nessuna finestra da chiudere."),
            });
            return;
        }
        if (_closeConfirm.Press(hwnd.ToInt64()) == PadExtraActions.ConfirmResult.Armed)
        {
            string name = title.Length == 0 ? PadT("this window", "questa finestra") : title.Length > 60 ? title[..60] + "…" : title;
            PadToast(PadT("Press again within 3 s to close " + name, "Premi di nuovo entro 3 s per chiudere " + name));
            return;
        }
        PadToast(PadExtraActions.PostCloseRequest(hwnd)
            ? PadT("Close request sent.", "Richiesta di chiusura inviata.")
            : PadT("The window did not accept the close request.", "La finestra non ha accettato la richiesta di chiusura."));
    }

    /// <summary>One shared entry for explicit controller settings requests from Games tools and pad actions.</summary>
    internal void ShowPadControllerSettings()
    {
        PadBringForward();
        ShowSettings();
        SettingsPage.ShowPadButtons();
    }

    // ---- bring PaRuX forward (only ever called because the owner pressed the bound button) --------------------------------------
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int cmd);
    [DllImport("user32.dll")] private static extern void SwitchToThisWindow(IntPtr hWnd, bool altTab);

    private void PadBringForward()
    {
        App.ShowMainWindow();
        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        if (!ForegroundWindowHelper.BringToForeground(hwnd))
            PadToast(PadT("Windows kept the focus on the game; PaRuX is ready in the taskbar.", "Windows ha lasciato il focus al gioco; PaRuX è pronto nella barra delle applicazioni."));
    }

    // ---- pause / resume through the existing owner-only Core API (only a game PaRuX launched) -----------------------------------
    private async Task PadPauseResumeAsync()
    {
        var client = GamingOrchestratorClient.Current;
        GamingStatusDto? status = await client.GetStatusAsync();
        bool suspended = string.Equals(status?.State, "GameSuspended", StringComparison.Ordinal);
        // The owner's "never pause" list only adds a refusal for pausing; a game that is already paused can always be resumed.
        if (!suspended && PadFreezeExclusion.IsExcluded(SettingsStore.Current.Data.PadFreezeExcludedGames, status?.ActiveProfileName, status?.SuspendedProcessName))
        {
            PadToast(PadT("This game is on your \"never pause\" list.", "Questo gioco è nell'elenco \"non mettere mai in pausa\"."));
            return;
        }
        var result = suspended ? await client.ResumeGameAsync() : await client.SuspendGameAsync();
        if (result.Error is { } error) PadToast(error);
        else PadToast(suspended ? PadT("Game resumed.", "Gioco ripreso.") : PadT("Game paused.", "Gioco in pausa."));
    }

    // ---- screenshot of the focused window into a PaRuX-managed folder (GDI copy of what is on screen; nothing is injected or hooked) ----
    [StructLayout(LayoutKind.Sequential)] private struct PadRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct PadBitmapInfoHeader
    {
        public uint Size; public int Width, Height; public ushort Planes, BitCount; public uint Compression, SizeImage;
        public int XPels, YPels; public uint ClrUsed, ClrImportant;
    }
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hWnd, out PadRect r);
    [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hWnd, IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int w, int h);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, uint rop);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(IntPtr dc, IntPtr bmp, uint start, uint lines, byte[]? bits, ref PadBitmapInfoHeader bi, uint usage);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);

    private async Task PadScreenshotAsync()
    {
        string folder = Path.Combine(AppPaths.PaRuXRoot, "Screenshots");
        if (!PadActionPolicy.ScreenshotFolderHasRoom(folder))
        {
            PadToast(PadT("The screenshot folder is full; clean it up first.", "La cartella degli screenshot è piena; svuotala prima."));
            return;
        }
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || IsIconic(hwnd) || !GetWindowRect(hwnd, out PadRect r)) { PadToast(PadT("No window to capture.", "Nessuna finestra da catturare.")); return; }
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w < 16 || h < 16 || w > 16384 || h > 16384) { PadToast(PadT("No window to capture.", "Nessuna finestra da catturare.")); return; }

        byte[] pixels = new byte[checked(w * h * 4)];
        IntPtr screen = GetDC(IntPtr.Zero), mem = IntPtr.Zero, bmp = IntPtr.Zero;
        try
        {
            mem = CreateCompatibleDC(screen);
            bmp = CreateCompatibleBitmap(screen, w, h);
            IntPtr old = SelectObject(mem, bmp);
            bool ok = BitBlt(mem, 0, 0, w, h, screen, r.Left, r.Top, 0x00CC0020 /* SRCCOPY */ | 0x40000000 /* CAPTUREBLT */);
            SelectObject(mem, old);
            var bi = new PadBitmapInfoHeader { Size = (uint)Marshal.SizeOf<PadBitmapInfoHeader>(), Width = w, Height = -h, Planes = 1, BitCount = 32 };
            if (!ok || GetDIBits(mem, bmp, 0, (uint)h, pixels, ref bi, 0) == 0) { PadToast(PadT("The capture failed.", "La cattura non è riuscita.")); return; }
        }
        finally
        {
            if (bmp != IntPtr.Zero) DeleteObject(bmp);
            if (mem != IntPtr.Zero) DeleteDC(mem);
            ReleaseDC(IntPtr.Zero, screen);
        }
        for (int i = 3; i < pixels.Length; i += 4) pixels[i] = 255;   // GDI leaves alpha undefined

        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, PadActionPolicy.ScreenshotFileName(DateTime.Now));
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        {
            using var ras = stream.AsRandomAccessStream();
            var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, ras);
            encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8, Windows.Graphics.Imaging.BitmapAlphaMode.Ignore,
                (uint)w, (uint)h, 96, 96, pixels);
            await encoder.FlushAsync();
        }
        PadToast(PadT("Screenshot saved: ", "Screenshot salvato: ") + Path.GetFileName(path));
    }
}
