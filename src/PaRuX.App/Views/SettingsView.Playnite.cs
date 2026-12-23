using System;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX.Views
{
    /// <summary>
    /// Settings > Gaming > Playnite Console Mode. Playnite is an OPTIONAL component the owner keeps (USER_MANAGED when located, SYSTEM_DETECTED when
    /// found): PaRuX detects it, can launch Desktop or Fullscreen, hands the GPU to a running game and gives AI back afterwards, and never edits
    /// Playnite, its config, themes or library. Core owns every decision; this panel shows its answers and never claims what it did not get.
    /// </summary>
    public sealed partial class SettingsView
    {
        private const string PlayniteIdPrefix = "Settings_Playnite";
        private StackPanel? _plRows;
        private TextBlock? _plStatus;
        private ToggleSwitch? _plYield, _plOnlyWhenTv, _plReturn, _plStartup;
        private ComboBox? _plMode, _plFallback;
        private TextBox? _plPath;
        private Button? _plInstallConfirm, _plSkip;
        private ToggleSwitch? _plConsoleStarts, _plStartConsole;
        private ConsoleComponentsPanel? _plTheme;
        private TextBlock? _plReadiness;
        private TextBlock? _plConsoleTestStatus;
        private int _plConsoleTestVisit;
        private bool _plConsoleTestBusy;
        private PlayniteStatusDto? _plState;
        private PlayniteInstallPlanDto? _plPlan;
        private bool _plApplying;
        private object? _plRefreshTicket;
        private int _plSaveRevision;
        private PlayniteReviewedPreferences? _plReviewedPreferences;

        private static Button PlayniteSettingsAction(string label)
        {
            var button = new Button { Content = new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetName(button, label);
            return button;
        }

        private StackPanel BuildPlayniteSection()
        {
            var consoleTestOutput = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
            _plConsoleTestStatus = consoleTestOutput;
            _plRefreshTicket = null;
            _plReviewedPreferences = null;
            StackPanel section = OwnerSection("Gaming & AI Sharing", T("PLAYNITE CONSOLE MODE", "PLAYNITE MODALITÀ CONSOLE"),
                T("Playnite is optional and stays yours: PaRuX finds it, can open it as Desktop or Fullscreen (Console) on the TV you chose, and while a Playnite game runs it stops PaRuX's own AI and frees the graphics card, then gives AI back when the game ends. PaRuX never changes your Playnite library; it only installs or selects the optional Aniki ReMake theme after your explicit confirmation and can restore the previous choice. It never closes programs it did not start.",
                  "Playnite è facoltativo e resta tuo: PaRuX lo trova, può aprirlo come Desktop o Fullscreen (Console) sulla TV scelta e, mentre un gioco di Playnite è in corso, ferma l'IA di PaRuX e libera la scheda video, poi restituisce l'IA a fine gioco. PaRuX non modifica la tua libreria Playnite; installa o seleziona il tema Aniki ReMake solo dopo una tua conferma esplicita e può ripristinare la scelta precedente. Non chiude programmi che non ha avviato."),
                out _plRows, out _plStatus, PlayniteIdPrefix,
                (T("Refresh", "Aggiorna"), () => _ = RefreshPlayniteAsync()),
                (T("Open Playnite Desktop", "Apri Playnite Desktop"), () => _ = LaunchPlayniteAsync(PlayniteModes.Desktop)),
                (T("Open Playnite Console", "Apri Playnite Console"), () => _ = LaunchPlayniteAsync(PlayniteModes.Console)),
                (T("Switch Console / Desktop", "Passa Console / Desktop"), () => _ = SwitchPlayniteAsync()),
                (T("Skip Playnite", "Salta Playnite"), () => _ = TogglePlayniteSkipAsync()),
                (T("Install Playnite (official release)", "Installa Playnite (versione ufficiale)"), () => _ = PlayniteInstallPlanAsync()),
                (T("Open the Console Mode launcher", "Apri il launcher Console Mode"), () => App.MainWin?.ShowPlayniteLauncher(PlayniteLauncherAction.Open)),
                (T("Test console mode", "Prova la modalità console"), () => _ = TestConsoleModeAsync(consoleTestOutput)),
                (T("Open controller button settings", "Apri impostazioni pulsanti del controller"), () =>
                {
                    ShowPadButtons();
                    PadButtonsEnabledSwitch.Focus(FocusState.Programmatic);
                }));
            AutomationProperties.SetAutomationId(section, PlayniteIdPrefix + "_Section");
            var card = (StackPanel)((Border)section.Children[1]).Child;

            if (card.Children.LastOrDefault() is StackPanel buttons)
            {
                string[] ids = { "Refresh", "LaunchDesktop", "LaunchConsole", "Switch", "Skip", "Install", "OpenLauncher", "TestConsole", "ControllerSettings" };
                for (int i = 0; i < buttons.Children.Count && i < ids.Length; i++)
                    AutomationProperties.SetAutomationId(buttons.Children[i], PlayniteIdPrefix + "_" + ids[i] + "_Button");
                _plSkip = buttons.Children[4] as Button;
            }

            // Locate an existing Playnite (USER_MANAGED): a folder or one of the two official executables.
            _plPath = new TextBox
            {
                PlaceholderText = T(@"Folder of Playnite, e.g. D:\Apps\Playnite", @"Cartella di Playnite, es. D:\Apps\Playnite")
            };
            AutomationProperties.SetAutomationId(_plPath, PlayniteIdPrefix + "_LocatePath_TextBox");
            AutomationProperties.SetName(_plPath, T("Playnite folder or executable", "Cartella o eseguibile Playnite"));
            var locate = PlayniteSettingsAction(T("Use this Playnite", "Usa questo Playnite"));
            AutomationProperties.SetAutomationId(locate, PlayniteIdPrefix + "_Locate_Button");
            locate.Click += async (_, _) => await LocatePlayniteAsync();
            var locateRow = new StackPanel { Spacing = 8 };
            locateRow.Children.Add(_plPath);
            locateRow.Children.Add(locate);
            card.Children.Insert(card.Children.Count - 1, locateRow);

            _plInstallConfirm = new Button { Content = T("Confirm and install per user", "Conferma e installa per l'utente"), Visibility = Visibility.Collapsed };
            AutomationProperties.SetAutomationId(_plInstallConfirm, PlayniteIdPrefix + "_InstallConfirm_Button");
            _plInstallConfirm.Click += async (_, _) => await PlayniteInstallConfirmAsync();
            card.Children.Insert(card.Children.Count - 1, _plInstallConfirm);

            // The AI-yield policy and the console profile.
            _plYield = PlayniteToggle(card, "AiYield", T("Pause PaRuX AI and free the graphics card when the next Playnite game starts", "Metti in pausa l’IA di PaRuX e libera la scheda video all’avvio del prossimo gioco in Playnite"));
            _plMode = new ComboBox { Header = T("Start Playnite as", "Avvia Playnite come"), MinWidth = 260 };
            _plMode.Items.Add(new ComboBoxItem { Content = T("Desktop", "Desktop"), Tag = PlayniteModes.Desktop });
            _plMode.Items.Add(new ComboBoxItem { Content = T("Console (Fullscreen)", "Console (Fullscreen)"), Tag = PlayniteModes.Console });
            AutomationProperties.SetAutomationId(_plMode, PlayniteIdPrefix + "_StartMode_ComboBox");
            _plMode.SelectionChanged += async (_, _) => await SavePlayniteSettingsAsync();
            card.Children.Insert(card.Children.Count - 1, _plMode);
            _plOnlyWhenTv = PlayniteToggle(card, "OnlyWhenTv", T("Console only when the chosen TV is connected", "Console solo quando la TV scelta è collegata"));
            _plFallback = new ComboBox { Header = T("When the TV is not connected", "Quando la TV non è collegata"), MinWidth = 260 };
            _plFallback.Items.Add(new ComboBoxItem { Content = T("Open Desktop normally", "Apri Desktop normalmente"), Tag = ConsoleStartupPolicy.FallbackNormal });
            _plFallback.Items.Add(new ComboBoxItem { Content = T("Open Desktop minimized", "Apri Desktop ridotto a icona"), Tag = ConsoleStartupPolicy.FallbackMinimized });
            AutomationProperties.SetAutomationId(_plFallback, PlayniteIdPrefix + "_Fallback_ComboBox");
            _plFallback.SelectionChanged += async (_, _) => await SavePlayniteSettingsAsync();
            card.Children.Insert(card.Children.Count - 1, _plFallback);
            _plReturn = PlayniteToggle(card, "ReturnToPaRuX", T("Return to PaRuX when Playnite (started by PaRuX) closes", "Torna a PaRuX quando Playnite (avviato da PaRuX) si chiude"));
            _plStartup = PlayniteToggle(card, "StartWithPaRuX", T("Start Playnite when PaRuX starts", "Avvia Playnite quando si avvia PaRuX"));
            _plConsoleStarts = PlayniteToggle(card, "ConsoleStartsPlaynite", T("Start Playnite Fullscreen (Aniki ReMake) in Console mode", "Avvia Playnite Fullscreen (Aniki ReMake) in modalità Console"));

            // The simple switch: every PaRuX start opens Playnite Fullscreen (theme chosen in Playnite), no TV needed, any controller.
            _plStartConsole = new ToggleSwitch
            {
                Header = T("Start PaRuX in Console mode (Playnite Fullscreen, any controller)", "Avvia PaRuX in modalità Console (Playnite Fullscreen, qualsiasi controller)"),
                OnContent = T("On", "Acceso"), OffContent = T("Off", "Spento")
            };
            AutomationProperties.SetAutomationId(_plStartConsole, PlayniteIdPrefix + "_StartInConsoleMode_Toggle");
            _plStartConsole.IsOn = SettingsStore.Current.Data.StartInConsoleMode;
            _plStartConsole.Toggled += AlwaysConsole_Toggled;
            card.Children.Insert(card.Children.Count - 1, _plStartConsole);

            // Optional Aniki ReMake theme component (Detect -> Locate / Install / Skip) and the live state rows of the whole Console flow.
            _plReadiness = new TextBlock { TextWrapping = TextWrapping.Wrap, Opacity = 0.85,
                Text = T("Console mode starts Playnite Fullscreen with the theme you selected in Playnite, on the TV you chose, for any controller.",
                         "La modalità Console avvia Playnite Fullscreen con il tema che hai selezionato in Playnite, sulla TV scelta, per qualsiasi controller.") };
            AutomationProperties.SetAutomationId(_plReadiness, PlayniteIdPrefix + "_ConsoleFlow_Text");
            card.Children.Insert(card.Children.Count - 1, _plReadiness);
            AutomationProperties.SetAutomationId(consoleTestOutput, PlayniteIdPrefix + "_ConsoleTest_Status");
            AutomationProperties.SetLiveSetting(consoleTestOutput, AutomationLiveSetting.Polite);
            card.Children.Insert(card.Children.Count - 1, consoleTestOutput);
            _plTheme = new ConsoleComponentsPanel(PlayniteIdPrefix + "_Theme", includePlaynite: false);
            _plTheme.StateChanged += () => _ = RefreshPlayniteAsync();
            card.Children.Insert(card.Children.Count - 1, _plTheme.Root);
            _ = _plTheme.RefreshAsync();

            // Pieces that already exist elsewhere: shown here so the whole Console Mode is one page.
            var streamStart = PlayniteSettingsAction(T("Start streaming mode (Sunshine already installed)", "Avvia la modalità streaming (Sunshine già installato)"));
            AutomationProperties.SetAutomationId(streamStart, PlayniteIdPrefix + "_StreamingStart_Button");
            streamStart.Click += async (_, _) => await StreamingActionAsync(start: true);
            var streamStop = PlayniteSettingsAction(T("Stop streaming mode and restore the display", "Ferma la modalità streaming e ripristina lo schermo"));
            AutomationProperties.SetAutomationId(streamStop, PlayniteIdPrefix + "_StreamingStop_Button");
            streamStop.Click += async (_, _) => await StreamingActionAsync(start: false);
            var extras = new MediaOutputActionPanel();
            extras.Children.Add(streamStart);
            extras.Children.Add(streamStop);
            AddStreamingChoiceControls(card);
            card.Children.Insert(card.Children.Count - 1, extras);

            StackPanel? reviewedRows = _plRows;
            section.Unloaded += (_, _) =>
            {
                if (!ReferenceEquals(reviewedRows, _plRows)) return;
                _plSaveRevision++;
                _plRefreshTicket = null;
                _plReviewedPreferences = null;
                _plConsoleTestVisit++;
                if (_plConsoleTestStatus is { } testStatus) testStatus.Text = string.Empty;
            };
            section.Loaded += (_, _) =>
            {
                if (ReferenceEquals(reviewedRows, _plRows) && _plReviewedPreferences is null)
                    _ = RefreshPlayniteAsync();
            };
            _ = RefreshPlayniteAsync();
            return section;
        }

        private void AlwaysConsole_Toggled(object sender, RoutedEventArgs e)
        {
            if (_plApplying || sender is not ToggleSwitch toggle || !ReferenceEquals(toggle, _plStartConsole)) return;
            var data = SettingsStore.Current.Data;
            var result = ConsoleStartupPreferenceCommit.TryApply(data,
                ConsoleStartupPreferenceCommit.Preference.AlwaysConsole, toggle.IsOn, SettingsStore.Current.TrySave);
            if (result == ConsoleStartupPreferenceCommit.Result.Unchanged) return;
            if (result == ConsoleStartupPreferenceCommit.Result.NotSaved)
            {
                _plApplying = true;
                try { toggle.IsOn = data.StartInConsoleMode; }
                finally { _plApplying = false; }
                SetPlayniteStatus(T("The Console startup preference could not be saved. The previous setting is still in effect.",
                    "Impossibile salvare la preferenza di avvio in modalità Console. Resta attiva l’impostazione precedente."));
                return;
            }

            SetPlayniteStatus(data.StartInConsoleMode
                ? T("PaRuX will open Playnite Fullscreen at every start and stay minimized for the AI. If Playnite is missing it opens normally. Command line: PaRuX.exe --playnite-console.",
                    "PaRuX aprirà Playnite Fullscreen a ogni avvio e resterà ridotto a icona per l'IA. Se Playnite manca si apre normalmente. Riga di comando: PaRuX.exe --playnite-console.")
                : T("PaRuX starts normally.", "PaRuX si avvia normalmente."));
        }

        private ToggleSwitch PlayniteToggle(StackPanel card, string id, string header)
        {
            var toggle = new ToggleSwitch { Header = header, OnContent = T("On", "Acceso"), OffContent = T("Off", "Spento") };
            AutomationProperties.SetAutomationId(toggle, PlayniteIdPrefix + "_" + id + "_Toggle");
            toggle.Toggled += async (_, _) => await SavePlayniteSettingsAsync();
            card.Children.Insert(card.Children.Count - 1, toggle);
            return toggle;
        }

        private void SetPlayniteStatus(string text) { if (_plStatus is not null) _plStatus.Text = text; }

        private void AddPlayniteRow(string id, string label, string value)
        {
            if (_plRows is null) return;
            var row = Line(label + ": " + value);
            AutomationProperties.SetAutomationId(row, PlayniteIdPrefix + "_Row_" + id);
            _plRows.Children.Add(row);
        }

        private async Task RefreshPlayniteAsync()
        {
            if (_plRefreshTicket is not null || _plRows is not { } rows || App.IsShuttingDown) return;
            object ticket = new();
            _plRefreshTicket = ticket;
            bool OwnsRefresh() => ReferenceEquals(ticket, _plRefreshTicket) && ReferenceEquals(rows, _plRows)
                && !App.IsShuttingDown;
            try
            {
                var status = await PlayniteClient.Current.GetStatusAsync();
                if (!OwnsRefresh()) return;
                if (!status.Succeeded || status.Value is null)
                {
                    SetPlayniteStatus(T("PaRuX could not read the Playnite state: ", "PaRuX non ha potuto leggere lo stato di Playnite: ") + status.Error);
                    return;
                }
                _plState = status.Value;
                RenderPlaynite(status.Value);
                // Streaming and sign-in apps already have their own services; their state is read, never faked.
                string streaming = T("not available", "non disponibile");
                var s = await PlayniteClient.Current.GetStreamingStatusAsync();
                if (!OwnsRefresh()) return;
                if (s.Succeeded && s.Value.ValueKind == JsonValueKind.Object &&
                    (s.Value.TryGetProperty("state", out JsonElement st) || s.Value.TryGetProperty("State", out st)))
                    streaming = st.GetString() is { } state
                        ? PaRuX.Services.BuiltInText.StreamingState(state, PaRuX.Services.UiText.IsItalian) : streaming;
                AddPlayniteRow("Streaming", T("Streaming mode", "Modalità streaming"), streaming);
                try
                {
                    SignInAppListStatus apps = await SignInAppListClient.Current.GetAsync(System.Threading.CancellationToken.None);
                    if (!OwnsRefresh()) return;
                    AddPlayniteRow("SignInApps", T("After-sign-in apps (skipped in Console when set)", "App dopo l'accesso (saltate in Console se impostato)"),
                        apps.Enabled ? T("on, ", "attivo, ") + apps.Apps.Count + T(" apps", " app") : T("off", "spento"));
                }
                catch (Exception)
                {
                    if (!OwnsRefresh()) return;
                    AddPlayniteRow("SignInApps", T("After-sign-in apps", "App dopo l'accesso"), T("not available", "non disponibile"));
                }
                var pad = SettingsStore.Current.Data.PadActions;
                AddPlayniteRow("Pad", T("Controller buttons (any pad)", "Pulsanti del controller (qualsiasi pad)"),
                    (pad?.Enabled ?? true) ? T("on - set actions in Controller buttons", "attivo - imposta le azioni in Pulsanti del controller") : T("off", "spento"));
                await AddConsoleReadinessRowsAsync(status.Value, OwnsRefresh);
            }
            finally
            {
                if (ReferenceEquals(ticket, _plRefreshTicket)) _plRefreshTicket = null;
            }
        }

        private void RenderPlaynite(PlayniteStatusDto st)
        {
            if (_plRows is null) return;
            _plRows.Children.Clear();
            PlayniteComponentDto c = st.Component;
            string found = !c.Detected ? T("not found", "non trovato")
                : c.Version is { Length: > 0 } v ? v + " (" + c.InstallKind + ", " + c.Source + ")" : c.InstallKind + ", " + c.Source;
            if (c.Skipped) found = T("skipped by you", "saltato da te");
            AddPlayniteRow("Component", T("Playnite", "Playnite"), found + " - " + c.Ownership);
            if (c.Folder is not null) AddPlayniteRow("Folder", T("Folder", "Cartella"), c.Folder);
            AddPlayniteRow("Running", T("Running now", "In esecuzione ora"), c.Running ? T("yes", "sì") : T("no", "no"));
            PlayniteSessionDto se = st.Session;
            AddPlayniteRow("Session", T("Game session", "Sessione di gioco"), PlayniteStateText(se));
            if (!string.IsNullOrEmpty(se.GameProcessName)) AddPlayniteRow("Game", T("Game process", "Processo del gioco"), se.GameProcessName + " (" + se.TrackedProcessCount + ")");
            if (!string.IsNullOrEmpty(se.LastError)) AddPlayniteRow("Error", T("Last problem", "Ultimo problema"), se.LastError);

            _plApplying = true;
            try
            {
                _plYield!.IsOn = st.Settings.AiYieldEnabled;
                _plOnlyWhenTv!.IsOn = st.Settings.ConsoleOnlyWhenTargetConnected;
                _plReturn!.IsOn = st.Settings.ReturnToPaRuXOnClose;
                _plStartup!.IsOn = st.Settings.LaunchAtStartup;
                _plConsoleStarts!.IsOn = st.Settings.ConsoleStartsPlaynite;
                if (_plStartConsole is not null) _plStartConsole.IsOn = SettingsStore.Current.Data.StartInConsoleMode;
                SelectByTag(_plMode!, st.Settings.StartMode);
                SelectByTag(_plFallback!, st.Settings.FallbackWithoutDisplay);
                _plReviewedPreferences = PlayniteReviewedPreferences.Capture(st.Settings);
            }
            finally { _plApplying = false; }
            if (_plSkip is not null) _plSkip.Content = c.Skipped ? T("Use Playnite again", "Usa di nuovo Playnite") : T("Skip Playnite", "Salta Playnite");
            SetPlayniteStatus(c.Detected || c.Skipped ? string.Empty
                : T("Playnite was not found. Locate your copy, install the official release, or skip.", "Playnite non è stato trovato. Indica la tua copia, installa la versione ufficiale o salta."));
        }

        private static string PlayniteStateText(PlayniteSessionDto s) => s.State switch
        {
            "idle" => T("idle", "inattivo"),
            "game-detected" => T("game detected, preparing", "gioco rilevato, preparazione"),
            "yielding" => T("freeing the graphics card", "libero la scheda video"),
            "yielded" => T("game running, AI stopped", "gioco in corso, IA ferma"),
            "restoring" => T("restoring AI", "ripristino l'IA"),
            "restore-deferred" => T("AI restore waiting for game exit confirmation", "Ripristino IA in attesa di conferma della chiusura del gioco"),
            "user-override" => T("you returned to AI during the game", "sei tornato all'IA durante il gioco"),
            "failed" => T("failed (see the problem below)", "non riuscito (vedi il problema sotto)"),
            "disabled" when s.TrackedProcessCount > 0 =>
                T("game detected, automatic AI pause off", "gioco rilevato, pausa automatica IA disattivata"),
            "disabled" => T("automatic AI pause off or Playnite skipped", "pausa automatica IA disattivata o Playnite saltato"),
            _ => s.State
        };

        private async Task SavePlayniteSettingsAsync()
        {
            if (_plApplying || _plReviewedPreferences is not { } expected || _plMode is null
                || _plRows is not { } rows || !IsLoaded || App.IsShuttingDown) return;
            var desired = expected with
            {
                AiYieldEnabled = _plYield!.IsOn,
                StartMode = (_plMode.SelectedItem as ComboBoxItem)?.Tag as string ?? PlayniteModes.Desktop,
                ConsoleOnlyWhenTargetConnected = _plOnlyWhenTv!.IsOn,
                FallbackWithoutDisplay = (_plFallback!.SelectedItem as ComboBoxItem)?.Tag as string ?? ConsoleStartupPolicy.FallbackNormal,
                ReturnToPaRuXOnClose = _plReturn!.IsOn,
                LaunchAtStartup = _plStartup!.IsOn,
                ConsoleStartsPlaynite = _plConsoleStarts!.IsOn
            };
            int revision = ++_plSaveRevision;
            bool IsCurrent() => revision == _plSaveRevision && ReferenceEquals(rows, _plRows) && IsLoaded && !App.IsShuttingDown;
            var saved = await PlayniteClient.Current.SaveReviewedSettingsAsync(new(expected, desired));
            if (!IsCurrent()) return;
            await RefreshPlayniteAsync();
            if (IsCurrent())
                SetPlayniteStatus(saved.Succeeded && saved.Value == desired ? T("Saved.", "Salvato.") :
                    T("Save not confirmed. Check the current Playnite preferences before editing again.",
                        "Salvataggio non confermato. Controlla le preferenze Playnite attuali prima di riprovare."));
        }

        private async Task LaunchPlayniteAsync(string mode)
        {
            var result = await PlayniteClient.Current.LaunchAsync(mode, MainWindow.PlayniteDisplayId());
            SetPlayniteStatus(result.Error ?? result.Value?.Message ?? (result.Value?.Outcome == "started" ? T("Playnite started.", "Playnite avviato.") : T("Done.", "Fatto.")));
            if (result.Succeeded && !App.IsShuttingDown &&
                PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(result.Value) is { } anchor)
                App.MainWin?.BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch);
            await RefreshPlayniteAsync();
        }

        private bool _plSwitching;

        private async Task SwitchPlayniteAsync()
        {
            bool retired = false;
            int displayReview = _consoleCurrentMonitorRevision;
            bool IsCurrent() => !retired && IsLoaded && Visibility == Visibility.Visible
                && !App.IsShuttingDown && _selectedSettingsCategory == "Gaming & AI Sharing"
                && displayReview == _consoleCurrentMonitorRevision;
            if (_plSwitching || !IsCurrent()) return;
            _plSwitching = true;
            RoutedEventHandler onUnload = (_, _) => retired = true;
            Unloaded += onUnload;
            long visibilityCallback = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
            {
                if (Visibility != Visibility.Visible) retired = true;
            });
            try
            {
                string? displayId = MainWindow.PlayniteDisplayId();
                var before = await PlayniteClient.Current.GetLiveStatusAsync();
                if (!IsCurrent()) return;
                if (!string.Equals(displayId, MainWindow.PlayniteDisplayId(), StringComparison.Ordinal))
                {
                    SetPlayniteStatus(T("The selected display changed. Check Playnite status before switching again.",
                        "Lo schermo scelto è cambiato. Controlla lo stato di Playnite prima di riprovare."));
                    return;
                }
                if (!before.Succeeded || PlayniteLauncherAvailability.ReviewSwitch(before.Value) is not { } reviewedSource)
                {
                    SetPlayniteStatus(before.Error ?? T("Switching requires a known PaRuX-started mode and the other Playnite mode.",
                        "Per cambiare modalità, PaRuX deve aver avviato quella attuale e l’altra deve essere disponibile."));
                    return;
                }

                var result = await PlayniteClient.Current.SwitchReviewedAsync(displayId, reviewedSource);
                if (!IsCurrent() || !string.Equals(displayId, MainWindow.PlayniteDisplayId(), StringComparison.Ordinal)) return;
                var anchor = result.Succeeded ? PlayniteLauncherAvailability.ConfirmSwitchReturn(before.Value, result.Value) : null;
                if (anchor is not null)
                    App.MainWin?.BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch);
                SetPlayniteStatus(anchor is not null
                    ? result.Value?.Message ?? T("Switched.", "Cambiato.")
                    : result.Error ?? (result.Value is { Ok: false, Outcome: "refused" } refusal ? refusal.Message : null)
                        ?? T("The switch was not confirmed. Refresh Playnite status before trying again.",
                            "Il cambio modalità non è confermato. Aggiorna lo stato di Playnite prima di riprovare."));
                await RefreshPlayniteAsync();
            }
            finally
            {
                Unloaded -= onUnload;
                UnregisterPropertyChangedCallback(VisibilityProperty, visibilityCallback);
                _plSwitching = false;
            }
        }

        private async Task TogglePlayniteSkipAsync()
        {
            bool skip = _plState?.Component.Skipped != true;
            var result = await PlayniteClient.Current.SkipAsync(skip);
            if (!result.Succeeded) SetPlayniteStatus(result.Error ?? string.Empty);
            await RefreshPlayniteAsync();
        }

        private async Task LocatePlayniteAsync()
        {
            string path = _plPath?.Text?.Trim() ?? string.Empty;
            if (path.Length == 0) { SetPlayniteStatus(T("Type or paste the Playnite folder first.", "Scrivi o incolla prima la cartella di Playnite.")); return; }
            var result = await PlayniteClient.Current.LocateAsync(path);
            SetPlayniteStatus(result.Succeeded ? T("Your Playnite was found. PaRuX will only read and start it.", "Il tuo Playnite è stato trovato. PaRuX lo leggerà e avvierà soltanto.") : result.Error ?? string.Empty);
            await RefreshPlayniteAsync();
        }

        // Install: show the exact release, size and SHA-256 first; nothing is downloaded until the owner confirms.
        private async Task PlayniteInstallPlanAsync()
        {
            SetPlayniteStatus(T("Checking the latest official Playnite release...", "Controllo l'ultima versione ufficiale di Playnite..."));
            (PlayniteInstallPlanDto? plan, string text) = PlayniteSetupFlow.Describe(await PlayniteClient.Current.GetInstallPlanAsync());
            _plPlan = plan;
            SetPlayniteStatus(text);
            if (_plInstallConfirm is not null) _plInstallConfirm.Visibility = plan is null ? Visibility.Collapsed : Visibility.Visible;
        }

        private async Task PlayniteInstallConfirmAsync()
        {
            if (_plPlan is not { Available: true } plan) return;
            if (_plInstallConfirm is not null) _plInstallConfirm.Visibility = Visibility.Collapsed;
            SetPlayniteStatus(await PlayniteSetupFlow.InstallAsync(plan, SetPlayniteStatus));
            await RefreshPlayniteAsync();
        }

        // The state rows of the Console flow come from Core (Playnite, theme), the saved display and the existing pad services (any pad).
        private async Task AddConsoleReadinessRowsAsync(PlayniteStatusDto status, Func<bool> ownsRefresh)
        {
            PlayniteThemeComponentDto? theme = null;
            try { theme = (await PlayniteClient.Current.GetThemeStatusAsync()).Value?.Component; }
            catch (Exception) { /* shown as "not checked yet" */ }
            if (!ownsRefresh()) return;
            bool displayChosen = !string.IsNullOrWhiteSpace(SettingsStore.Current.Data.ConsoleTargetDisplayId);
            var padInventory = WindowsRawGamepadSource.ReadSetupInventory();
            string[] pads = padInventory.Devices.Select(d => string.IsNullOrWhiteSpace(d.Name)
                ? T("Unnamed controller", "Controller senza nome") : d.Name).ToArray();
            foreach (ConsoleReadinessRow row in ConsoleModeReadiness.Build(status.Component, theme, displayChosen,
                pads, T, controllerInventoryComplete: padInventory.Complete))
            {
                if (row.Id == "Playnite") continue;   // already shown as the Playnite component row above
                string mark = row.State switch { ConsoleReadinessState.Ok => "[OK] ", ConsoleReadinessState.Missing => "[x] ", ConsoleReadinessState.Skipped => "[-] ", _ => "[!] " };
                AddPlayniteRow(row.Id, mark + row.Label, row.Detail);
            }
        }

        // One button: start Playnite Fullscreen exactly as Console mode would, and come back to PaRuX when it closes.
        private async Task TestConsoleModeAsync(TextBlock output)
        {
            if (_plConsoleTestBusy || !IsLoaded || !output.IsLoaded || App.IsShuttingDown
                || !ReferenceEquals(output, _plConsoleTestStatus)) return;
            int visit = _plConsoleTestVisit;
            string? display = MainWindow.PlayniteDisplayId();
            bool IsCurrent() => IsLoaded && output.IsLoaded && !App.IsShuttingDown
                && visit == _plConsoleTestVisit && ReferenceEquals(output, _plConsoleTestStatus);
            bool SameDisplay() => string.Equals(display, MainWindow.PlayniteDisplayId(), StringComparison.Ordinal);

            _plConsoleTestBusy = true;
            try
            {
                var status = await PlayniteClient.Current.GetLiveStatusAsync();
                if (!IsCurrent()) return;
                if (!SameDisplay())
                {
                    output.Text = T("The selected display changed. Run the Console test again for that display.",
                        "Lo schermo scelto è cambiato. Ripeti la prova Console per quello schermo.");
                    return;
                }
                if (!status.Succeeded || status.Value?.Component is not { } component)
                {
                    output.Text = T("PaRuX could not read the Playnite state.", "PaRuX non ha potuto leggere lo stato di Playnite.");
                    return;
                }
                if (!ConsoleModeReadiness.CanTest(component))
                {
                    output.Text = T("Playnite with its Fullscreen app is needed first: locate it or install it above.",
                        "Serve prima Playnite con la sua app Fullscreen: indicalo o installalo qui sopra.");
                    return;
                }

                output.Text = T("Requesting Playnite Fullscreen…", "Richiesta di Playnite Fullscreen…");
                var result = await PlayniteClient.Current.LaunchAsync(PlayniteModes.Console, display, default, explicitRequest: true);
                if (!IsCurrent()) return;
                var classification = result.Succeeded && SameDisplay()
                    ? ConsoleModeReadiness.ClassifyStart(result.Value) : ConsolePlayniteStartResult.Unavailable;
                output.Text = classification switch
                {
                    ConsolePlayniteStartResult.Fullscreen when result.Value?.Outcome == "started" =>
                        T("Playnite Fullscreen started. Use Playnite menu > Exit to close it.",
                            "Playnite Fullscreen avviato. Per chiuderlo, usa il menu di Playnite > Esci."),
                    ConsolePlayniteStartResult.Fullscreen =>
                        T("Playnite Fullscreen was already running. The test did not start another copy.",
                            "Playnite Fullscreen era già in esecuzione. La prova non ne ha avviato un’altra copia."),
                    ConsolePlayniteStartResult.DesktopFallback =>
                        T("Core reported Playnite Desktop, not Fullscreen. The Console test did not confirm Fullscreen.",
                            "Core ha riportato Playnite Desktop, non Fullscreen. La prova Console non ha confermato Fullscreen."),
                    _ => SameDisplay() && result is { Succeeded: true, Value: { Ok: false, Outcome: "refused", Message: { Length: > 0 } reason } }
                        ? reason
                        : T("PaRuX could not confirm the Console test. Check Playnite before trying again.",
                            "PaRuX non ha potuto confermare la prova Console. Controlla Playnite prima di riprovare.")
                };
                if (classification == ConsolePlayniteStartResult.Fullscreen && result.Value?.Outcome == "started"
                    && PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(result.Value) is { } anchor)
                    App.MainWin?.BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, forceReturn: true,
                        expectedLauncherEpoch: anchor.LauncherEpoch);
                await RefreshPlayniteAsync();
            }
            finally { _plConsoleTestBusy = false; }
        }

        // Streaming screen, mode and consent are persisted in AppSettings (off / unchanged by default).
        private static string? _streamScreenStableId
        {
            get => string.IsNullOrWhiteSpace(SettingsStore.Current.Data.StreamingScreenStableId) ? null : SettingsStore.Current.Data.StreamingScreenStableId;
        }
        private static StreamingDisplayMode? _streamMode
        {
            get => StreamingDisplayMode.Options.FirstOrDefault(m =>
                m.Kind == SettingsStore.Current.Data.StreamingModeKind && m.Value == SettingsStore.Current.Data.StreamingModeValue);
        }
        private static bool _streamConsentGiven => SettingsStore.Current.Data.StreamingDisplayConsent;
        private ComboBox? _stScreen, _stMode;
        private CheckBox? _stConsent;

        /// <summary>The streaming screen and mode controls. The screen list is the TVs the owner selected; "leave unchanged" is the default.</summary>
        private void AddStreamingChoiceControls(StackPanel card)
        {
            _stScreen = new ComboBox { Header = T("Streaming screen", "Schermo per lo streaming"), MinWidth = 260 };
            AutomationProperties.SetAutomationId(_stScreen, "Settings_Streaming_Screen_Combo");
            _stScreen.SelectionChanged += (_, _) =>
            {
                if (_plApplying || _stScreen.SelectedItem is not ComboBoxItem it) return;
                SaveStreamingChoice(it.Tag as string, _streamMode);
            };
            card.Children.Insert(card.Children.Count - 1, _stScreen);

            _stMode = new ComboBox { Header = T("Mode while streaming", "Modalità durante lo streaming"), MinWidth = 260 };
            _stMode.Items.Add(new ComboBoxItem { Content = T("Unchanged", "Invariata"), Tag = null });
            foreach (StreamingDisplayMode mode in StreamingDisplayMode.Options)
                _stMode.Items.Add(new ComboBoxItem { Content = T(mode.LabelEn, mode.LabelIt), Tag = mode });
            AutomationProperties.SetAutomationId(_stMode, "Settings_Streaming_Mode_Combo");
            _stMode.SelectionChanged += (_, _) =>
            {
                if (_plApplying || _stMode.SelectedItem is not ComboBoxItem it) return;
                SaveStreamingChoice(_streamScreenStableId, it.Tag as StreamingDisplayMode);
            };
            card.Children.Insert(card.Children.Count - 1, _stMode);

            _stConsent = new CheckBox
            {
                Content = T("Allow this display setting while streaming (reverts when streaming stops). Changing the screen or mode asks again.",
                    "Consenti questa impostazione durante lo streaming (ripristinata allo stop). Se cambi schermo o modalità, conferma di nuovo."),
                IsChecked = _streamConsentGiven
            };
            AutomationProperties.SetAutomationId(_stConsent, "Settings_Streaming_DisplayConsent_Check");
            _stConsent.Checked += (_, _) => { if (!_plApplying) SaveStreamingConsent(true); };
            _stConsent.Unchecked += (_, _) => { if (!_plApplying) SaveStreamingConsent(false); };
            card.Children.Insert(card.Children.Count - 1, _stConsent);

            RebuildStreamingScreenItems();
        }

        private void SaveStreamingChoice(string? screen, StreamingDisplayMode? mode)
        {
            bool changed = !string.Equals(_streamScreenStableId, screen, StringComparison.OrdinalIgnoreCase)
                || _streamMode != mode;
            CommitStreamingChoice(screen, mode, consent: !changed && _streamConsentGiven);
        }

        private void SaveStreamingConsent(bool consent) =>
            CommitStreamingChoice(_streamScreenStableId, _streamMode, consent, revokeForSessionOnFailure: !consent);

        private void CommitStreamingChoice(string? screen, StreamingDisplayMode? mode, bool consent, bool revokeForSessionOnFailure = false)
        {
            var settings = SettingsStore.Current;
            bool saved = StreamingDisplaySettings.TryCommit(settings.Data, screen, mode, consent, settings.TrySave, revokeForSessionOnFailure);
            bool applying = _plApplying;
            _plApplying = true;
            try
            {
                if (_stScreen is not null)
                {
                    var choices = _stScreen.Items.OfType<ComboBoxItem>();
                    _stScreen.SelectedItem = choices.FirstOrDefault(item =>
                        string.Equals(item.Tag as string, _streamScreenStableId, StringComparison.OrdinalIgnoreCase))
                        ?? choices.FirstOrDefault();
                }
                if (_stMode is not null)
                    _stMode.SelectedIndex = _streamMode is null ? 0 : StreamingDisplayMode.Options.ToList().IndexOf(_streamMode) + 1;
                if (_stConsent is not null)
                {
                    bool canConsent = _stScreen?.SelectedItem is ComboBoxItem { Tag: string } && _streamMode is not null;
                    _stConsent.IsChecked = canConsent && _streamConsentGiven;
                    _stConsent.IsEnabled = canConsent;
                }
            }
            finally { _plApplying = applying; }
            if (!saved && revokeForSessionOnFailure)
                SetPlayniteStatus(T("Display consent is off in this session, but the change could not be saved.",
                    "Il consenso allo schermo è disattivato in questa sessione, ma non è stato possibile salvarlo."));
            else if (!saved)
                SetPlayniteStatus(T("Display preferences could not be saved. The previous choice is unchanged.",
                    "Impossibile salvare le preferenze dello schermo. La scelta precedente non è stata modificata."));
        }

        /// <summary>Refills the screen list from the TVs the owner selected, keeping the session choice when that TV is still there.</summary>
        private void RebuildStreamingScreenItems()
        {
            if (_stScreen is null) return;
            bool applying = _plApplying;
            _plApplying = true;
            try
            {
                _stScreen.Items.Clear();
                _stScreen.Items.Add(new ComboBoxItem { Content = T("Leave the display unchanged", "Lascia lo schermo invariato"), Tag = null });
                ComboBoxItem? selected = null;
                var tvs = SettingsStore.Current.Data.ConsoleTvs ?? new System.Collections.Generic.List<ConsoleTvEntry>();
                foreach (var known in tvs.Where(tv => tv is { Selected: true } && !string.IsNullOrWhiteSpace(tv.StableId))
                    .GroupBy(tv => tv.StableId.Trim(), StringComparer.OrdinalIgnoreCase))
                {
                    if (known.Key.Length > 128 || known.Count() != 1) continue;
                    ConsoleTvEntry tv = known.First();
                    var item = new ComboBoxItem { Content = string.IsNullOrWhiteSpace(tv.Name) ? known.Key : tv.Name, Tag = known.Key };
                    _stScreen.Items.Add(item);
                    if (string.Equals(known.Key, _streamScreenStableId?.Trim(), StringComparison.OrdinalIgnoreCase)) selected = item;
                }
                _stScreen.SelectedItem = selected ?? _stScreen.Items[0];
                SaveStreamingChoice(selected?.Tag as string, _streamMode);
                _stMode!.SelectedIndex = _streamMode is null ? 0 : StreamingDisplayMode.Options.ToList().IndexOf(_streamMode) + 1;
            }
            finally { _plApplying = applying; }
        }

        private async Task StreamingActionAsync(bool start)
        {
            StreamingStartChoice? choice = null;
            string? notice = null;
            if (start)
            {
                RebuildStreamingScreenItems();
                bool consent = _stConsent?.IsChecked == true && _streamConsentGiven;
                choice = StreamingDisplayChoice.Build(SettingsStore.Current.Data.ConsoleTvs, _streamScreenStableId, _streamMode, consent);
                if (_streamScreenStableId is not null && _streamMode is not null && !consent)
                    notice = T("Display consent is off, so the display stays unchanged. ", "Il consenso allo schermo è disattivato: lo schermo resta invariato. ");
            }
            var result = start
                ? await PlayniteClient.Current.StartStreamingAsync(allowStartSunshine: false, choice!, allowDisplayChange: choice!.AllowDisplayChange)
                : await PlayniteClient.Current.StopStreamingAsync();
            // A refusal (for example "Chosen display is not connected ...") is shown as the status line, never hidden.
            string text = result.Error ?? T("Streaming mode updated.", "Modalità streaming aggiornata.");
            if (result.Succeeded && result.Value.ValueKind == JsonValueKind.Object && result.Value.TryGetProperty("message", out JsonElement m) && m.GetString() is { Length: > 0 } msg) text = msg;
            SetPlayniteStatus(notice is null ? text : notice + text);
            await RefreshPlayniteAsync();
        }
    }
}
