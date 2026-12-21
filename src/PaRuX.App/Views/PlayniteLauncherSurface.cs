using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PaRuX.Contracts;
using PaRuX.Services;
using Page = PaRuX.Contracts.PlayniteLauncherPage;

namespace PaRuX.Views
{
    /// <summary>
    /// The compact "Playnite Console Mode" launcher: big Console / Desktop / Streaming / Settings buttons, live status of each piece, the
    /// Detect / Locate / Install / Skip setup when Playnite is missing, a plain-language settings page and the optional shortcuts page.
    /// It is only a surface: every decision comes from Core (PlayniteClient), <see cref="ConsoleStartupPolicy"/> and the launcher
    /// contracts, and it never claims what it did not get back. It lives inside a ContentDialog, so the existing Console/TV pad
    /// navigation (directions, A to accept, B to close or go back) operates it exactly like any other dialog; mouse and keyboard work too.
    /// </summary>
    public sealed class PlayniteLauncherSurface
    {
        private static string T(string en, string it) => System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it" ? it : en;
        private const string Id = "PlayniteLauncher";

        private readonly DispatcherQueue _queue;
        private readonly DispatcherQueueTimer _timer;
        private readonly bool _large;
        private readonly Action _closeDialog;
        private readonly Action _openControllerSettings;
        private readonly Action<bool> _titleBack;
        private readonly Func<bool> _mayPlaceLauncherFocus;

        private readonly StackPanel _root = new() { Spacing = 12 };
        private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, MinHeight = 24 };
        private readonly StackPanel _rows = new() { Spacing = 4 };
        private readonly StackPanel _home = new() { Spacing = 10 };
        private readonly StackPanel _setup = new() { Spacing = 8 };
        private readonly StackPanel _settingsPage = new() { Spacing = 10, Visibility = Visibility.Collapsed };
        private readonly StackPanel _shortcutsPage = new() { Spacing = 10, Visibility = Visibility.Collapsed };
        private Button _console = null!, _desktop = null!, _streaming = null!, _settingsButton = null!, _switch = null!, _stopStreaming = null!;
        private Button _skip = null!, _installConfirm = null!, _shortcutsEntry = null!;
        private TextBox _path = null!;
        private TextBlock _installText = null!, _setupTitle = null!, _setupHint = null!;
        private ToggleSwitch _yield = null!, _onlyTv = null!, _return = null!, _startup = null!;
        private ComboBox _startMode = null!, _fallback = null!;
        private TextBlock _shortcutPreview = null!;
        private TextBlock _controllerObservation = null!;
        private bool _controllerObservationBusy;
        private CheckBox[] _shortcutBoxes = Array.Empty<CheckBox>();
        private CheckBox _desktopBox = null!, _jumpBox = null!;
        private Button _shortcutsApply = null!, _shortcutsRemove = null!;
        private IReadOnlyList<PlannedShortcut> _plannedShortcuts = Array.Empty<PlannedShortcut>();
        private PlayniteShortcutRemovalPlan? _plannedRemovals;

        private PlayniteStatusDto? _status;
        private PlayniteInstallPlanDto? _plan;
        private ReviewedStreamingRecovery? _streamingReview;
        private readonly PlayniteLauncherTvObservation _tvObservation = new();
        private int _tick;
        private int _focusEpoch;
        private bool _savingPreferences;
        private long _preferenceSaveFocusEpoch;
        private long _refreshRevision;
        private int _refreshesInFlight;
        private PlayniteReviewedPreferences? _reviewedPreferences;
        private bool _busy, _applying, _disposed, _settingsOnly;
        private Page _page = Page.Home;
        private readonly CancellationTokenSource _lifetime = new();

        public FrameworkElement Root => _root;
        internal int InputPageVisit => _focusEpoch;
        public bool IsOnSubPage => _page == Page.Shortcuts || (_page == Page.Settings && !_settingsOnly);

        public PlayniteLauncherSurface(DispatcherQueue queue, bool large, bool settingsOnly, Action closeDialog, Action<bool> titleBack, Action openControllerSettings,
            Func<bool> mayPlaceLauncherFocus)
        {
            _settingsOnly = settingsOnly;
            _queue = queue;
            _large = large;
            _closeDialog = closeDialog;
            _openControllerSettings = openControllerSettings;
            _titleBack = titleBack;
            _mayPlaceLauncherFocus = mayPlaceLauncherFocus;
            _timer = queue.CreateTimer();
            _timer.Interval = TimeSpan.FromMilliseconds(2500);
            _timer.Tick += (_, _) => PollStatus();
            Build();
        }

        public void SetWindowWidth(double winUiWidth) =>
            _root.Width = PlayniteLauncherLayoutPolicy.ContentWidth(winUiWidth, _large);

        // ---- lifetime ---------------------------------------------------------------------------------------------------------
        public void Start()
        {
            SettingsStore.Current.Changed -= OnTvSettingsChanged;
            SettingsStore.Current.Changed += OnTvSettingsChanged;
            _ = RefreshAsync();
            _timer.Start();
        }

        public void Dispose()
        {
            _disposed = true;
            SettingsStore.Current.Changed -= OnTvSettingsChanged;
            _timer.Stop();
            _lifetime.Cancel();
            _controllerObservation.Text = string.Empty;
        }

        /// <summary>Back from Settings or Shortcuts to the main buttons. False when already on the main page (the dialog may close).</summary>
        public bool TryBack()
        {
            if (!IsOnSubPage) return false;
            Show(_page == Page.Shortcuts ? Page.Settings : Page.Home);
            return true;
        }

        /// <summary>Runs one requested action. <paramref name="fromRequest"/>: it came from an argument, shortcut or another process.</summary>
        public async Task RunAsync(PlayniteLauncherAction action, bool fromRequest)
        {
            switch (action)
            {
                case PlayniteLauncherAction.Settings:
                    Show(Page.Settings);
                    break;
                case PlayniteLauncherAction.Console: await LaunchAsync(PlayniteModes.Console, fromRequest); break;
                case PlayniteLauncherAction.Desktop: await LaunchAsync(PlayniteModes.Desktop, fromRequest); break;
                case PlayniteLauncherAction.Streaming: await StreamingAsync(start: true, fromRequest); break;
                default: Show(Page.Home); break;
            }
        }

        // ---- layout -----------------------------------------------------------------------------------------------------------
        private void Build()
        {
            AutomationProperties.SetAutomationId(_root, Id + "_Root");
            AutomationProperties.SetLiveSetting(_message, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            AutomationProperties.SetAutomationId(_message, Id + "_Message_Text");
            _root.Children.Add(_message);
            _root.Children.Add(_rows);
            AutomationProperties.SetAutomationId(_rows, Id + "_Status_List");

            BuildHome();
            BuildSettings();
            BuildShortcuts();
            _root.Children.Add(_home);
            _root.Children.Add(_settingsPage);
            _root.Children.Add(_shortcutsPage);
            _message.Text = T("Looking at Playnite, the TV and streaming...", "Controllo Playnite, la TV e lo streaming...");
            SetBusy(false);
        }

        private Button Big(string id, string title, string subtitle, Func<Task> run)
        {
            var text = new StackPanel { Spacing = 2 };
            text.Children.Add(new TextBlock { Text = title, FontSize = _large ? 26 : 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
            text.Children.Add(new TextBlock { Text = subtitle, FontSize = _large ? 15 : 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap });
            var button = new Button
            {
                Content = text, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                MinHeight = _large ? 112 : 84, Padding = new Thickness(16, 10, 16, 10), UseSystemFocusVisuals = true
            };
            AutomationProperties.SetAutomationId(button, Id + "_" + id + "_Button");
            AutomationProperties.SetName(button, title + ". " + subtitle);
            button.Click += async (_, _) => await run();
            return button;
        }

        private Button Plain(string id, string label, Func<Task> run)
        {
            var b = new Button { Content = Note(label, 1), MinHeight = _large ? 56 : 40, Padding = new Thickness(14, 6, 14, 6) };
            AutomationProperties.SetAutomationId(b, Id + "_" + id + "_Button");
            b.Click += async (_, _) => await run();
            return b;
        }

        private static TextBlock Note(string text, double opacity = 0.75) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Opacity = opacity };

        private void BuildHome()
        {
            // Locate and repair also stay available when only one Playnite mode is detected.
            _setupTitle = new TextBlock { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            _setupHint = Note(string.Empty);
            UpdateSetupCopy(partial: false);
            _setup.Children.Add(_setupTitle);
            _setup.Children.Add(_setupHint);
            _setup.Children.Add(Plain("Detect", T("Look again", "Cerca di nuovo"), () => RefreshAsync()));
            _path = new TextBox { PlaceholderText = T(@"Folder of Playnite, e.g. D:\Apps\Playnite", @"Cartella di Playnite, es. D:\Apps\Playnite"), MinHeight = 40 };
            AutomationProperties.SetAutomationId(_path, Id + "_LocatePath_TextBox");
            _setup.Children.Add(_path);
            var locateRow = new WrapRowPanel { ColumnSpacing = 8, RowSpacing = 6 };
            locateRow.Children.Add(Plain("Browse", T("Choose the folder...", "Scegli la cartella..."), BrowseAsync));
            locateRow.Children.Add(Plain("Locate", T("Use this Playnite", "Usa questo Playnite"), LocateAsync));
            _setup.Children.Add(locateRow);
            _setup.Children.Add(Plain("Install", T("Install Playnite (official release)", "Installa Playnite (versione ufficiale)"), InstallPlanAsync));
            _installText = Note(string.Empty);
            _installText.Visibility = Visibility.Collapsed;
            _setup.Children.Add(_installText);
            _installConfirm = Plain("InstallConfirm", T("Confirm and install for my user", "Conferma e installa per il mio utente"), InstallConfirmAsync);
            _installConfirm.Visibility = Visibility.Collapsed;
            _setup.Children.Add(_installConfirm);
            _skip = Plain("Skip", T("Skip Playnite", "Salta Playnite"), ToggleSkipAsync);
            _setup.Children.Add(_skip);
            _home.Children.Add(_setup);

            _console = Big("Console", T("Console", "Console"), T("Playnite Fullscreen on your TV", "Playnite a schermo intero sulla TV"), () => LaunchAsync(PlayniteModes.Console, false));
            _desktop = Big("Desktop", T("Desktop", "Desktop"), T("Playnite in a normal window", "Playnite in una finestra normale"), () => LaunchAsync(PlayniteModes.Desktop, false));
            _streaming = Big("Streaming", T("Streaming", "Streaming"), T("Sunshine plus the display plan", "Sunshine più il piano degli schermi"), () => StreamingAsync(true, false));
            _settingsButton = Big("Settings", T("Settings", "Impostazioni"), T("Choose how Console Mode starts", "Scegli come parte la modalità Console"), () => { Show(Page.Settings); return Task.CompletedTask; });
            // Arrow keys move between the four tiles like the pad directions do; without this a keyboard user could only Tab.
            var grid = new Grid { ColumnSpacing = 10, RowSpacing = 10, XYFocusKeyboardNavigation = XYFocusKeyboardNavigationMode.Enabled };
            Button[] tiles = [_console, _desktop, _streaming, _settingsButton];
            foreach (Button tile in tiles) grid.Children.Add(tile);
            int currentColumns = 0;
            void Reflow(double width)
            {
                if (_disposed) return;
                int columns = PlayniteLauncherLayoutPolicy.TileColumns(width, _large);
                if (columns == currentColumns) return;
                currentColumns = columns;
                grid.ColumnDefinitions.Clear();
                grid.RowDefinitions.Clear();
                for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
                for (int i = 0; i < (tiles.Length + columns - 1) / columns; i++)
                    grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                for (int i = 0; i < tiles.Length; i++)
                {
                    Grid.SetRow(tiles[i], i / columns);
                    Grid.SetColumn(tiles[i], i % columns);
                }
            }

            // Changing rows never recreates focusable targets or invokes a tile.
            Reflow(double.NaN);
            grid.SizeChanged += (_, e) => Reflow(e.NewSize.Width);
            _home.Children.Add(grid);
            _switch = Plain("Switch", T("Switch Playnite between Console and Desktop", "Passa Playnite tra Console e Desktop"), SwitchAsync);
            _switch.Visibility = Visibility.Collapsed;
            _home.Children.Add(_switch);
            _stopStreaming = Plain("StopStreaming", T("Stop streaming and restore the display", "Ferma lo streaming e ripristina lo schermo"), () => StreamingAsync(false, false));
            _stopStreaming.Visibility = Visibility.Collapsed;
            _home.Children.Add(_stopStreaming);
        }

        private void UpdateSetupCopy(bool partial)
        {
            _setupTitle.Text = partial
                ? T("Only one Playnite mode was found", "È stata trovata solo una modalità di Playnite")
                : T("Playnite is not set up yet", "Playnite non è ancora configurato");
            _setupHint.Text = partial
                ? T("You can use the available mode, look again, or choose a Playnite folder that contains both modes.",
                    "Puoi usare la modalità disponibile, cercare di nuovo o scegliere una cartella di Playnite con entrambe le modalità.")
                : T("Look again, choose your Playnite folder, explicitly install the official release for your user, or skip Playnite.",
                    "Cerca di nuovo, scegli la cartella di Playnite, installa la versione ufficiale per il tuo utente oppure salta Playnite.");
        }

        private void BuildSettings()
        {
            _settingsPage.Children.Add(Plain("Back", T("< Back", "< Indietro"), () => { if (_settingsOnly) _closeDialog(); else Show(Page.Home); return Task.CompletedTask; }));
            _settingsPage.Children.Add(new TextBlock { Text = T("Settings", "Impostazioni"), FontSize = _large ? 24 : 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            _settingsPage.Children.Add(Note(T("Console Mode starts Playnite in Console (Fullscreen) or Desktop. PaRuX never changes Playnite, its themes or your library.",
                                              "La modalità Console avvia Playnite in Console (Fullscreen) o Desktop. PaRuX non modifica Playnite, i suoi temi o la tua libreria.")));
            _startMode = new ComboBox { Header = T("When PaRuX starts Playnite, open it as", "Quando PaRuX avvia Playnite, aprilo come"), MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 40 };
            _startMode.Items.Add(new ComboBoxItem { Content = T("Desktop", "Desktop"), Tag = PlayniteModes.Desktop });
            _startMode.Items.Add(new ComboBoxItem { Content = T("Console (Fullscreen)", "Console (Fullscreen)"), Tag = PlayniteModes.Console });
            AutomationProperties.SetAutomationId(_startMode, Id + "_StartMode_ComboBox");
            _startMode.SelectionChanged += async (_, _) => await SaveAsync(_startMode);
            _settingsPage.Children.Add(_startMode);
            _onlyTv = Toggle("OnlyWhenTv", T("Open Console only when my TV is connected", "Apri Console solo quando la mia TV è collegata"));
            _fallback = new ComboBox { Header = T("If my TV is not connected", "Se la mia TV non è collegata"), MinWidth = 0, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 40 };
            _fallback.Items.Add(new ComboBoxItem { Content = T("Open Desktop normally", "Apri Desktop normalmente"), Tag = ConsoleStartupPolicy.FallbackNormal });
            _fallback.Items.Add(new ComboBoxItem { Content = T("Open Desktop minimized", "Apri Desktop ridotto a icona"), Tag = ConsoleStartupPolicy.FallbackMinimized });
            AutomationProperties.SetAutomationId(_fallback, Id + "_Fallback_ComboBox");
            _fallback.SelectionChanged += async (_, _) => await SaveAsync(_fallback);
            _settingsPage.Children.Add(_fallback);
            _startup = Toggle("StartWithPaRuX", T("Start Playnite when PaRuX starts", "Avvia Playnite quando si avvia PaRuX"));
            _return = Toggle("ReturnToPaRuX", T("Come back to PaRuX when Playnite (started by PaRuX) closes", "Torna a PaRuX quando Playnite (avviato da PaRuX) si chiude"));
            _yield = Toggle("AiYield", T("Free the graphics card and stop PaRuX AI while a Playnite game runs", "Libera la scheda video e ferma l'IA di PaRuX mentre un gioco di Playnite è in corso"));
            _settingsPage.Children.Add(Note(T("Which screen is your TV, and what the controller buttons do, are chosen in PaRuX Settings > Gaming > Console / TV and Controller buttons.",
                                              "Quale schermo è la tua TV, e cosa fanno i pulsanti del controller, si sceglie in Impostazioni PaRuX > Gaming > Console / TV e Pulsanti del controller.")));
            _settingsPage.Children.Add(Plain("ControllerSettings", T("Open controller button settings",
                "Apri impostazioni pulsanti del controller"), () =>
                {
                    if (!_disposed && _page == Page.Settings) _openControllerSettings();
                    return Task.CompletedTask;
                }));
            var checkControllers = Plain("CheckXInput", T("Check controller connections", "Verifica controller collegati"), CheckXInputAsync);
            _settingsPage.Children.Add(checkControllers);
            _controllerObservation = Note(string.Empty);
            AutomationProperties.SetAutomationId(_controllerObservation, Id + "_XInputObservation_Text");
            AutomationProperties.SetLiveSetting(_controllerObservation, AutomationLiveSetting.Polite);
            _settingsPage.Children.Add(_controllerObservation);
            _shortcutsEntry = Plain("Shortcuts", T("Shortcuts and taskbar menu (optional)...", "Collegamenti e menu della barra (facoltativo)..."), () => { Show(Page.Shortcuts); return Task.CompletedTask; });
            _settingsPage.Children.Add(_shortcutsEntry);
            UpdatePreferenceControlAvailability();
        }

        private async Task CheckXInputAsync()
        {
            if (_disposed || _page != Page.Settings || _controllerObservationBusy) return;
            _controllerObservationBusy = true;
            int visit = _focusEpoch;
            _controllerObservation.Text = T("Checking Windows controller inventories…", "Verifica degli inventari dei controller Windows…");
            try
            {
                string text = await Task.Run(() => ConsoleRawPadNavigator.ObserveControllerConnections(T));
                if (!_disposed && _page == Page.Settings && visit == _focusEpoch)
                    _controllerObservation.Text = text;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // A failed native observation is unknown, not absent. Publish
                // only to the same settings visit, without provider details.
                if (!_disposed && _page == Page.Settings && visit == _focusEpoch)
                    _controllerObservation.Text = PlayniteLauncherControllerObservation.DescribeBoth(null, null, T);
            }
            finally { _controllerObservationBusy = false; }
        }

        private ToggleSwitch Toggle(string id, string header)
        {
            var t = new ToggleSwitch { Header = header, OnContent = T("On", "Acceso"), OffContent = T("Off", "Spento"), MinHeight = 48 };
            AutomationProperties.SetAutomationId(t, Id + "_" + id + "_Toggle");
            t.Toggled += async (_, _) => await SaveAsync(t);
            _settingsPage.Children.Add(t);
            return t;
        }

        private void BuildShortcuts()
        {
            _shortcutsPage.Children.Add(Plain("ShortcutsBack", T("< Back", "< Indietro"), () => { Show(Page.Settings); return Task.CompletedTask; }));
            _shortcutsPage.Children.Add(new TextBlock { Text = T("Shortcuts and taskbar menu", "Collegamenti e menu della barra"), FontSize = _large ? 24 : 18, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
            _shortcutsPage.Children.Add(Note(T("Nothing is created until you press the button. PaRuX never replaces a shortcut you already have: if a name is taken it uses the next free one. You can remove exactly what PaRuX created from here. Windows does not let an app pin itself to the taskbar, so the taskbar menu adds these actions to PaRuX's taskbar icon right-click menu instead.",
                                               "Non viene creato nulla finché non premi il pulsante. PaRuX non sostituisce mai un collegamento che hai già: se il nome è occupato usa il successivo libero. Da qui puoi rimuovere esattamente ciò che PaRuX ha creato. Windows non permette a un'app di fissarsi alla barra, quindi il menu della barra aggiunge queste azioni al menu del tasto destro sull'icona di PaRuX.")));
            var specs = PlayniteLauncherShortcuts.Specs;
            _shortcutBoxes = specs.Select(s => new CheckBox { Content = s.Name, IsChecked = true, MinHeight = 40, Tag = s.Action }).ToArray();
            foreach (CheckBox box in _shortcutBoxes)
            {
                AutomationProperties.SetAutomationId(box, Id + "_Shortcut_" + box.Tag + "_CheckBox");
                box.Checked += async (_, _) => await PreviewShortcutsAsync();
                box.Unchecked += async (_, _) => await PreviewShortcutsAsync();
                _shortcutsPage.Children.Add(box);
            }
            _desktopBox = new CheckBox { Content = T("Put them on my desktop", "Mettili sul mio desktop"), IsChecked = true, MinHeight = 40 };
            _jumpBox = new CheckBox { Content = T("Add them to PaRuX's taskbar icon menu", "Aggiungili al menu dell'icona di PaRuX nella barra"), IsChecked = false, MinHeight = 40 };
            AutomationProperties.SetAutomationId(_desktopBox, Id + "_DesktopTarget_CheckBox");
            AutomationProperties.SetAutomationId(_jumpBox, Id + "_JumpListTarget_CheckBox");
            _desktopBox.Checked += async (_, _) => await PreviewShortcutsAsync();
            _desktopBox.Unchecked += async (_, _) => await PreviewShortcutsAsync();
            _jumpBox.Checked += async (_, _) => await PreviewShortcutsAsync();
            _jumpBox.Unchecked += async (_, _) => await PreviewShortcutsAsync();
            _shortcutsPage.Children.Add(_desktopBox);
            _shortcutsPage.Children.Add(_jumpBox);
            _shortcutPreview = Note(string.Empty, 0.85);
            AutomationProperties.SetAutomationId(_shortcutPreview, Id + "_ShortcutPreview_Text");
            _shortcutsPage.Children.Add(_shortcutPreview);
            _shortcutsApply = Plain("ShortcutsCreate", T("Create what is ticked", "Crea ciò che è selezionato"), CreateShortcutsAsync);
            _shortcutsRemove = Plain("ShortcutsRemove", T("Remove what PaRuX created", "Rimuovi ciò che PaRuX ha creato"), RemoveShortcutsAsync);
            _shortcutsPage.Children.Add(_shortcutsApply);
            _shortcutsPage.Children.Add(_shortcutsRemove);
        }

        // ---- pages ------------------------------------------------------------------------------------------------------------
        private void Show(Page page)
        {
            if (_disposed) return;
            if (_page == Page.Settings && page != Page.Settings)
            {
                _controllerObservation.Text = string.Empty;
                if (_savingPreferences && _message.Text == SavingPreferenceMessage()) SetMessage(string.Empty);
            }
            var anchor = PlayniteLauncherFocusPolicy.ForTransition(_page, page);
            _page = page;
            _focusEpoch++;
            _home.Visibility = page == Page.Home ? Visibility.Visible : Visibility.Collapsed;
            _settingsPage.Visibility = page == Page.Settings ? Visibility.Visible : Visibility.Collapsed;
            _shortcutsPage.Visibility = page == Page.Shortcuts ? Visibility.Visible : Visibility.Collapsed;
            _rows.Visibility = page == Page.Home ? Visibility.Visible : Visibility.Collapsed;
            _titleBack(IsOnSubPage);
            if (page == Page.Shortcuts) _ = PreviewShortcutsAsync();
            if (page == Page.Settings && _savingPreferences) SetMessage(SavingPreferenceMessage());
            QueueFocus(anchor);
            if (page == Page.Home) _ = RefreshAsync();
        }

        internal void FocusInitialPage() => QueueFocus(PlayniteLauncherFocusAnchor.FirstFocusable);

        private StackPanel FocusTargetForPage() => _page == Page.Home ? _home : _page == Page.Settings ? _settingsPage : _shortcutsPage;

        private void QueueFocus(PlayniteLauncherFocusAnchor anchor, bool rescueOnly = false,
            Func<bool>? stillOwnsFocus = null, Control? exactPreferred = null)
        {
            if (_disposed || _root.XamlRoot is not { } xamlRoot) return;
            int epoch = _focusEpoch;
            StackPanel target = FocusTargetForPage();
            DependencyObject? focusWhenQueued = CurrentFocus();
            _queue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (_disposed || epoch != _focusEpoch || !ReferenceEquals(_root.XamlRoot, xamlRoot)
                    || !ReferenceEquals(FocusTargetForPage(), target) || !ReferenceEquals(target.XamlRoot, xamlRoot)
                    || !_mayPlaceLauncherFocus() || (stillOwnsFocus is not null && !stillOwnsFocus())) return;

                DependencyObject? currentFocus = CurrentFocus();
                bool hasValidFocus = IsUsableFocus(currentFocus);
                if (!PlayniteLauncherFocusPolicy.ShouldApply(epoch, _focusEpoch, _disposed, rescueOnly, hasValidFocus)
                    || (hasValidFocus && !ReferenceEquals(currentFocus, focusWhenQueued)
                        && IsInside(currentFocus, target))) return;

                Control? preferred = exactPreferred ?? (anchor switch
                {
                    PlayniteLauncherFocusAnchor.SettingsTile => _settingsButton,
                    PlayniteLauncherFocusAnchor.ShortcutsEntry => _shortcutsEntry,
                    _ => null
                });
                bool CanFocusInTarget(Control control) =>
                    ReferenceEquals(control.XamlRoot, xamlRoot) && IsInside(control, target) && IsUsableFocus(control);
                if (preferred is not null && CanFocusInTarget(preferred) && preferred.Focus(FocusState.Programmatic)) return;

                if (FocusManager.FindFirstFocusableElement(target) is Control first && CanFocusInTarget(first))
                    first.Focus(FocusState.Programmatic);
            });
        }

        private DependencyObject? CurrentFocus() => _root.XamlRoot is { } root
            ? FocusManager.GetFocusedElement(root) as DependencyObject : null;

        private static bool IsInside(DependencyObject? element, DependencyObject ancestor)
        {
            for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
                if (ReferenceEquals(current, ancestor)) return true;
            return false;
        }

        private bool LosesHomeFocus(bool showSetup, bool fullscreenAvailable, bool desktopAvailable,
            bool canSwitch, bool streamOn)
        {
            if (_page != Page.Home || CurrentFocus() is not { } focused) return false;
            return (!showSetup && _setup.Visibility == Visibility.Visible && IsInside(focused, _setup))
                || (!fullscreenAvailable && IsInside(focused, _console))
                || (!desktopAvailable && IsInside(focused, _desktop))
                || (!canSwitch && _switch.Visibility == Visibility.Visible && IsInside(focused, _switch))
                || (!streamOn && _stopStreaming.Visibility == Visibility.Visible && IsInside(focused, _stopStreaming));
        }

        private static bool IsUsableFocus(DependencyObject? element)
        {
            if (element is not UIElement { XamlRoot: not null }) return false;
            for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
                if (current is UIElement { Visibility: Visibility.Collapsed } or Control { IsEnabled: false }) return false;
            return true;
        }

        private void SetMessage(string text) { if (!_disposed) _message.Text = text; }

        private void SetBusy(bool busy)
        {
            Button[] actions = [_console, _desktop, _streaming, _switch, _stopStreaming];
            // WinUI can drop keyboard/controller focus synchronously when the
            // current action becomes disabled. Do not steal a replacement focus.
            var focused = busy && !_busy && !_disposed && _page == Page.Home ? CurrentFocus() : null;
            bool lostFocus = IsUsableFocus(focused) && actions.Any(action => IsInside(focused, action));
            _busy = busy;
            foreach (Button action in actions) action.IsEnabled = !busy && ActionEnabled(action);
            if (lostFocus)
                QueueFocus(PlayniteLauncherFocusAnchor.FirstFocusable, rescueOnly: true);
        }

        private bool ActionEnabled(Button b)
        {
            var available = PlayniteLauncherAvailability.FromStatus(_status);
            if (ReferenceEquals(b, _console)) return available.FullscreenDetected;
            if (ReferenceEquals(b, _desktop)) return available.DesktopDetected;
            if (ReferenceEquals(b, _switch)) return PlayniteLauncherAvailability.ReviewSwitch(_status) is not null;
            return true;
        }

        // ---- status -----------------------------------------------------------------------------------------------------------
        private void PollStatus()
        {
            if (!_busy && !_savingPreferences && _refreshesInFlight == 0) _ = RefreshAsync();
        }

        private async Task RefreshAsync(bool preferenceReadback = false)
        {
            if (_disposed || (_savingPreferences && !preferenceReadback)) return;
            long revision = ++_refreshRevision;
            bool IsCurrent() => !_disposed && revision == _refreshRevision;
            _refreshesInFlight++;
            if (_tvObservation.AbandonPendingProbe()) _tick = 0;
            try
            {
                var status = await PlayniteClient.Current.GetStatusAsync(_lifetime.Token);
                if (!IsCurrent()) return;
                if (!status.Succeeded || status.Value is null)
                {
                    SetMessage(T("PaRuX could not read the Playnite state: ", "PaRuX non ha potuto leggere lo stato di Playnite: ") + status.Error);
                    return;
                }
                // Streaming state is read only; a slower read of the TV runs every few ticks so the list stays calm.
                var streamingReview = await ReviewedStreamingRecovery.ReadAsync(_lifetime.Token);
                if (!IsCurrent()) return;
                var selection = CurrentTvSelection();
                bool selectionChanged = _tvObservation.UpdateSelection(selection);
                bool scheduled = _tick++ % 4 == 0;
                if (selectionChanged || scheduled)
                {
                    var ticket = _tvObservation.BeginProbe();
                    if (ticket is not null)
                    {
                        GamingDisplaySnapshotDto? snapshot = null;
                        try
                        {
                            var topology = await GamingOrchestratorClient.Current.GetDisplayTopologyAsync(_lifetime.Token);
                            if (topology.Succeeded) snapshot = topology.Value;
                        }
                        catch (Exception ex) when (!_lifetime.IsCancellationRequested && ex is not OutOfMemoryException)
                        {
                            // Complete with an unknown sample and render it, rather
                            // than leaving the last TV state visible after this read failed.
                            Log.Write("Playnite launcher TV observation failed: " + ex.GetType().Name);
                        }
                        finally
                        {
                            if (IsCurrent())
                                _tvObservation.CompleteProbe(ticket, CurrentTvSelection(), snapshot);
                        }
                    }
                }
                if (!IsCurrent()) return;
                // Commit the bundle together. A late timer or earlier explicit
                // refresh must not overwrite a newer Detect/action readback.
                _status = status.Value;
                _streamingReview = streamingReview?.OwnsCurrentCore() == true ? streamingReview : null;
                if (preferenceReadback) Render(preferenceReadback: true);
                else Render();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Log.Write("Playnite launcher refresh failed: " + ex.GetType().Name); }
            finally { _refreshesInFlight--; }
        }

        private static PlayniteLauncherTvObservation.Selection CurrentTvSelection()
        {
            var settings = SettingsStore.Current.Data;
            return PlayniteLauncherTvObservation.Capture(settings.ConsoleTvs, settings.ConsoleTvsMigrated,
                settings.ConsoleTargetDisplayId, settings.ConsoleDisplays);
        }

        private void OnTvSettingsChanged(object? sender, EventArgs args)
        {
            void Observe()
            {
                if (_disposed || !_tvObservation.UpdateSelection(CurrentTvSelection())) return;
                _tick = 0;
                _queue.TryEnqueue(() =>
                {
                    if (!_disposed && _status is not null) Render(preferenceReadback: false, publishPreferences: false);
                });
            }
            if (_queue.HasThreadAccess) Observe();
            else _queue.TryEnqueue(Observe);
        }

        private void Row(string key, string state, string label, string value)
        {
            // A horizontal StackPanel would measure labels and values without a width limit.
            // Keep both text columns inside the dialog even at narrow widths and high DPI.
            var row = new Grid { ColumnSpacing = 10 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            var color = state switch
            {
                "ok" => Windows.UI.Color.FromArgb(255, 0x2E, 0x9D, 0x4F),
                "warn" => Windows.UI.Color.FromArgb(255, 0xD9, 0xA2, 0x00),
                _ => Windows.UI.Color.FromArgb(255, 0x9A, 0x9A, 0x9A)
            };
            var indicator = new Microsoft.UI.Xaml.Shapes.Ellipse
            {
                Width = 14, Height = 14, Fill = new SolidColorBrush(color),
                VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 3, 0, 0)
            };
            var labelText = new TextBlock
            {
                Text = label, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap
            };
            var valueText = new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
            Grid.SetColumn(labelText, 1);
            Grid.SetColumn(valueText, 2);
            row.Children.Add(indicator);
            row.Children.Add(labelText);
            row.Children.Add(valueText);
            AutomationProperties.SetAutomationId(row, Id + "_Row_" + key);
            AutomationProperties.SetName(row, label + ": " + value);
            _rows.Children.Add(row);
        }

        private void Render() => Render(preferenceReadback: false);

        private void Render(bool preferenceReadback, bool publishPreferences = true)
        {
            PlayniteStatusDto st = _status!;
            PlayniteComponentDto c = st.Component;
            _rows.Children.Clear();
            var available = PlayniteLauncherAvailability.FromStatus(st);
            bool anyMode = available.DesktopDetected || available.FullscreenDetected;
            string found = available.Skipped ? T("skipped by you", "saltato da te")
                : !anyMode ? T("no launch mode found", "nessuna modalità di avvio trovata")
                : available.IsPartial ? T("one launch mode found", "una modalità di avvio trovata")
                : (c.Version is { Length: > 0 } v ? v + " " : string.Empty) + (c.Running ? T("running", "in esecuzione") : T("ready", "pronto"));
            Row("Playnite", available.Skipped ? "off" : available.ShowSetup ? "warn" : "ok", "Playnite", found);
            if (!available.Skipped)
            {
                Row("PlayniteDesktop", available.DesktopDetected ? "ok" : "warn", "Playnite Desktop",
                    available.DesktopDetected ? T("detected", "rilevato") : T("not detected", "non rilevato"));
                Row("PlayniteFullscreen", available.FullscreenDetected ? "ok" : "warn", "Playnite Fullscreen",
                    available.FullscreenDetected ? T("detected", "rilevato") : T("not detected", "non rilevato"));
            }
            PlayniteSessionDto se = st.Session;
            Row("Game", se.State is "yielded" or "yielding" ? "ok" : se.State == "failed" ? "warn" : "off", T("Game session", "Sessione di gioco"), SessionText(se));
            var chosenTvs = CurrentTvSelection();
            string tvState = _tvObservation.ForSelection(chosenTvs);
            string tvStatus = tvState switch
            {
                "connected" => T("connected", "collegata"),
                "absent" => T("chosen but not connected", "scelta ma non collegata"),
                "unknown" => T("could not read the displays", "impossibile leggere gli schermi"),
                _ => T("not chosen (Settings > Gaming > Console / TV)", "non scelta (Impostazioni > Gaming > Console / TV)")
            };
            if (_tvObservation.ModeDetailForSelection(chosenTvs, T) is { } observedMode)
                tvStatus += " · " + observedMode;
            Row("Tv", tvState == "connected" ? "ok" : tvState == "absent" ? "warn" : "off", T("TV for Console", "TV per Console"), tvStatus);
            var streaming = _streamingReview?.Observation;
            bool streamOn = streaming?.State == "Active";
            bool canStopStreaming = streaming?.CanStop == true;
            bool needsCleanup = !streamOn && canStopStreaming;
            string streamingText = needsCleanup
                ? T("cleanup pending", "ripristino in sospeso")
                : streaming?.State switch
                {
                    "Active" => T("active", "attivo"),
                    "Idle" => T("off", "disattivato"),
                    "Starting" => T("starting", "avvio in corso"),
                    "Stopping" => T("stopping", "arresto in corso"),
                    "Failed" => T("not confirmed", "non confermato"),
                    _ => T("not available", "non disponibile")
                };
            Row("Streaming", streamOn ? "ok" : needsCleanup ? "warn" : "off", T("Streaming", "Streaming"), streamingText);
            bool padOn = SettingsStore.Current.Data.PadActions?.Enabled ?? true;
            Row("Pad", padOn ? "ok" : "off", T("Controller buttons", "Pulsanti del controller"), padOn ? T("on (any pad)", "attivi (qualsiasi pad)") : T("off", "spenti"));
            if (!string.IsNullOrEmpty(se.LastError)) Row("Error", "warn", T("Last problem", "Ultimo problema"), se.LastError);

            // Record the focused control while it is still visible. WinUI can
            // discard it synchronously when a status refresh hides or disables it.
            bool canSwitch = PlayniteLauncherAvailability.ReviewSwitch(st) is not null;
            bool lostFocus = LosesHomeFocus(available.ShowSetup, available.FullscreenDetected,
                available.DesktopDetected, canSwitch, canStopStreaming);
            UpdateSetupCopy(available.IsPartial);
            _setup.Visibility = available.ShowSetup ? Visibility.Visible : Visibility.Collapsed;
            _skip.Content = available.Skipped ? T("Use Playnite again", "Usa di nuovo Playnite") : T("Skip Playnite", "Salta Playnite");
            _switch.Visibility = canSwitch ? Visibility.Visible : Visibility.Collapsed;
            _stopStreaming.Content = needsCleanup
                ? T("Retry streaming cleanup", "Riprova il ripristino dello streaming")
                : T("Stop streaming and restore the display", "Ferma lo streaming e ripristina lo schermo");
            _stopStreaming.Visibility = canStopStreaming ? Visibility.Visible : Visibility.Collapsed;
            if (_message.Text.StartsWith(T("Looking at", "Controllo"), StringComparison.Ordinal))
                SetMessage(!anyMode
                    ? T("No Playnite mode is available. You can look again, choose a folder, install the official release or skip Playnite.",
                        "Nessuna modalità di Playnite è disponibile. Puoi cercare di nuovo, scegliere una cartella, installare la versione ufficiale o saltare Playnite.")
                    : available.IsPartial
                    ? T("One Playnite mode is available. Use it or choose a folder with both modes.", "È disponibile una modalità di Playnite. Usala o scegli una cartella con entrambe.")
                    : T("Both Playnite modes are available.", "Sono disponibili entrambe le modalità di Playnite."));
            SetBusy(_busy);
            if (lostFocus)
                QueueFocus(PlayniteLauncherFocusAnchor.FirstFocusable, rescueOnly: true);

            // A TV repaint uses cached status, not a new preference observation.
            // While saving, only the exact post-save status can publish preferences.
            if (!publishPreferences || (_savingPreferences && !preferenceReadback)) return;
            _applying = true;
            try
            {
                _yield.IsOn = st.Settings.AiYieldEnabled;
                _onlyTv.IsOn = st.Settings.ConsoleOnlyWhenTargetConnected;
                _return.IsOn = st.Settings.ReturnToPaRuXOnClose;
                _startup.IsOn = st.Settings.LaunchAtStartup;
                Select(_startMode, st.Settings.StartMode);
                Select(_fallback, st.Settings.FallbackWithoutDisplay);
                // _status can change during a poll before those values actually reach the controls.
                _reviewedPreferences = PlayniteReviewedPreferences.Capture(st.Settings);
            }
            finally { _applying = false; }
            UpdatePreferenceControlAvailability();
        }

        private void UpdatePreferenceControlAvailability()
        {
            bool enabled = !_disposed && !_savingPreferences && _reviewedPreferences is not null;
            foreach (Control control in new Control[] { _yield, _onlyTv, _return, _startup, _startMode, _fallback })
                control.IsEnabled = enabled;
        }

        private static void Select(ComboBox box, string tag)
        {
            foreach (object item in box.Items)
                if (item is ComboBoxItem { Tag: string t } ci && t == tag) { if (!ReferenceEquals(box.SelectedItem, ci)) box.SelectedItem = ci; return; }
        }

        private static string SessionText(PlayniteSessionDto s) => s.State switch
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

        // ---- actions ----------------------------------------------------------------------------------------------------------
        private async Task<PlayniteStatusDto?> ReadActionStatusAsync()
        {
            try
            {
                var observed = await PlayniteClient.Current.GetLiveStatusAsync(_lifetime.Token);
                if (!observed.Succeeded ||
                    observed.Value is not { Component: not null, Session: not null, Settings: not null } status)
                    return null;
                if (!_disposed && !_busy && !_savingPreferences)
                {
                    _status = status;
                    Render();
                }
                return status;
            }
            catch (OperationCanceledException) { return null; }
        }

        private async Task LaunchAsync(string mode, bool fromRequest)
        {
            if (_busy || _disposed || App.IsShuttingDown) return;
            Show(Page.Home);
            int pageEpoch = _focusEpoch;
            string? displayId = MainWindow.PlayniteDisplayId();
            var tv = mode == PlayniteModes.Console ? CurrentTvSelection() : null;
            bool IsCurrent() => !_disposed && !App.IsShuttingDown && _page == Page.Home && _focusEpoch == pageEpoch;
            bool SameTarget() => tv is null ||
                (string.Equals(displayId, MainWindow.PlayniteDisplayId(), StringComparison.Ordinal) && tv.SameAs(CurrentTvSelection()));
            // Reserve the action before awaiting the live Core preflight.
            SetBusy(true);
            try
            {
                var current = await ReadActionStatusAsync();
                if (!IsCurrent()) return;
                if (!SameTarget())
                {
                    SetMessage(T("The selected TV changed. Check the selection before opening Playnite again.",
                        "La TV scelta è cambiata. Controlla la selezione prima di riaprire Playnite."));
                    return;
                }
                var available = PlayniteLauncherAvailability.FromStatus(current);
                if (!available.CanLaunch(mode))
                {
                    SetMessage(!available.StatusKnown
                        ? T("Playnite availability could not be confirmed. Look again before opening it.",
                            "La disponibilità di Playnite non è stata confermata. Cerca di nuovo prima di aprirlo.")
                        : available.Skipped
                        ? T("Playnite is skipped. Choose Use Playnite again first.", "Playnite è stato saltato. Scegli prima Usa di nuovo Playnite.")
                        : mode == PlayniteModes.Console
                        ? T("Playnite Fullscreen was not detected. Locate a Playnite folder that contains it.",
                            "Playnite Fullscreen non è stato rilevato. Indica una cartella di Playnite che lo contiene.")
                        : T("Playnite Desktop was not detected. Locate a Playnite folder that contains it.",
                            "Playnite Desktop non è stato rilevato. Indica una cartella di Playnite che lo contiene."));
                    return;
                }
                SetMessage(mode == PlayniteModes.Console
                    ? T("Starting Playnite in Console mode...", "Avvio Playnite in modalità Console...")
                    : T("Starting Playnite in Desktop mode...", "Avvio Playnite in modalità Desktop..."));
                var result = await PlayniteClient.Current.LaunchAsync(mode, displayId, _lifetime.Token, explicitRequest: true);
                if (!IsCurrent()) return;
                bool sameTarget = SameTarget();
                var receipt = result.Value;
                if (!sameTarget || !result.Succeeded || receipt is not { Ok: true, Outcome: "started" or "already-running" }
                    || receipt.Mode != mode)
                {
                    if (sameTarget && receipt is { Ok: false, Outcome: "refused" or "already-running" })
                        SetMessage(receipt.Message ?? T("Playnite did not open the requested mode.", "Playnite non ha aperto la modalità richiesta."));
                    else
                    {
                        string notice = T("Opening Playnite was not confirmed for this selection. Check its status before trying again.",
                            "L’apertura di Playnite non è confermata per questa selezione. Controlla lo stato prima di riprovare.");
                        SetMessage(sameTarget && !string.IsNullOrWhiteSpace(result.Error) ? notice + " " + result.Error : notice);
                    }
                    return;
                }

                App.MainWin?.SetPlayniteConsoleLauncherActive(mode == PlayniteModes.Console);
                SetMessage(receipt.Message ?? (receipt.Outcome == "started"
                    ? T("Playnite started.", "Playnite avviato.")
                    : T("Playnite is already running.", "Playnite è già in esecuzione.")));
                if (PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(receipt) is { } anchor)
                    App.MainWin?.BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch);
                if (fromRequest)
                {
                    await Task.Delay(1500, _lifetime.Token);
                    if (IsCurrent() && SameTarget()) _closeDialog();
                }
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (!_disposed) SetBusy(false);
            }
            if (IsCurrent()) await RefreshAsync();
        }

        private async Task SwitchAsync()
        {
            if (_busy || _disposed || App.IsShuttingDown || _page != Page.Home) return;
            int pageEpoch = _focusEpoch;
            string? displayId = MainWindow.PlayniteDisplayId();
            bool IsCurrent() => !_disposed && !App.IsShuttingDown && _page == Page.Home && _focusEpoch == pageEpoch;
            bool SameDisplay() => string.Equals(displayId, MainWindow.PlayniteDisplayId(), StringComparison.Ordinal);

            // Reserve this action before reading Core so repeated input cannot
            // start another switch from the same observation.
            SetBusy(true);
            try
            {
                var current = await ReadActionStatusAsync();
                if (!IsCurrent()) return;
                if (!SameDisplay())
                {
                    SetMessage(T("The selected display changed. Check Playnite status before switching again.",
                        "Lo schermo scelto è cambiato. Controlla lo stato di Playnite prima di riprovare."));
                    return;
                }
                if (PlayniteLauncherAvailability.ReviewSwitch(current) is not { } reviewedSource)
                {
                    SetMessage(T("Switching requires a known PaRuX-started mode and the other Playnite mode.",
                        "Per cambiare modalità, PaRuX deve aver avviato quella attuale e l’altra deve essere disponibile."));
                    return;
                }
                var result = await PlayniteClient.Current.SwitchReviewedAsync(displayId, reviewedSource, _lifetime.Token);
                if (!IsCurrent()) return;
                var anchor = result.Succeeded && SameDisplay()
                    ? PlayniteLauncherAvailability.ConfirmSwitchReturn(current, result.Value) : null;
                if (anchor is not null)
                    App.MainWin?.BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch);
                SetMessage(anchor is not null
                    ? result.Value?.Message ?? T("Switched.", "Cambiato.")
                    : result.Error ?? (result.Value is { Ok: false, Outcome: "refused" } refusal ? refusal.Message : null)
                        ?? T("The switch was not confirmed. Refresh Playnite status before trying again.",
                            "Il cambio modalità non è confermato. Aggiorna lo stato di Playnite prima di riprovare."));
            }
            catch (OperationCanceledException) { }
            finally
            {
                if (!_disposed) SetBusy(false);
            }
            if (IsCurrent()) await RefreshAsync();
        }

        private async Task StopReviewedStreamingAsync()
        {
            if (_busy || _disposed || App.IsShuttingDown || _page != Page.Home
                || _streamingReview is not { Observation.CanStop: true } review) return;
            int visit = _focusEpoch;
            var root = Root.XamlRoot;
            bool OwnsView() => !_disposed && !App.IsShuttingDown && _page == Page.Home
                && _focusEpoch == visit && root is not null && ReferenceEquals(Root.XamlRoot, root);
            if (!OwnsView()) return;
            SetBusy(true);
            SetMessage(T("Checking streaming recovery…", "Verifica del ripristino dello streaming…"));
            try
            {
                var outcome = await review.StopAsync(OwnsView, _lifetime.Token);
                if (!OwnsView()) return;
                SetMessage(outcome is { IsClear: true }
                    ? T("Streaming is off. No restoration remains recorded.", "Streaming disattivato. Non risultano ripristini in sospeso.")
                    : outcome is { CanStop: true }
                    ? T("Cleanup is still pending. Review the current status before retrying.", "Il ripristino è ancora in sospeso. Controlla lo stato prima di riprovare.")
                    : T("Streaming cleanup was not confirmed. Check its current status before retrying.", "Ripristino dello streaming non confermato. Controlla lo stato prima di riprovare."));
            }
            catch (OperationCanceledException) { }
            finally { if (!_disposed) SetBusy(false); }
            if (OwnsView()) await RefreshAsync();
        }

        private async Task StreamingAsync(bool start, bool fromRequest)
        {
            if (!start) { await StopReviewedStreamingAsync(); return; }
            if (_busy) return;
            Show(Page.Home);
            SetBusy(true);
            SetMessage(T("Starting streaming mode...", "Avvio la modalità streaming..."));
            try
            {
                // Same saved choice as Settings > Streaming: screen, mode and the owner's consent (off by default = no display change).
                var data = SettingsStore.Current.Data;
                StreamingDisplayMode? mode = StreamingDisplayMode.Options.FirstOrDefault(o => o.Kind == data.StreamingModeKind && o.Value == data.StreamingModeValue);
                StreamingStartChoice choice = StreamingDisplayChoice.Build(data.ConsoleTvs,
                    string.IsNullOrWhiteSpace(data.StreamingScreenStableId) ? null : data.StreamingScreenStableId, mode, data.StreamingDisplayConsent);
                var result = await PlayniteClient.Current.StartStreamingAsync(false, choice, choice.AllowDisplayChange, _lifetime.Token);
                string text = result.Error ?? T("Streaming mode updated.", "Modalità streaming aggiornata.");
                if (result.Succeeded && result.Value.ValueKind == JsonValueKind.Object && result.Value.TryGetProperty("message", out JsonElement m) && m.GetString() is { Length: > 0 } msg) text = msg;
                SetMessage(text);
            }
            catch (OperationCanceledException) { }
            finally { SetBusy(false); }
            await RefreshAsync();
        }

        private async Task ToggleSkipAsync()
        {
            bool skip = _status?.Component.Skipped != true;
            var result = await PlayniteClient.Current.SkipAsync(skip, _lifetime.Token);
            SetMessage(result.Succeeded ? (skip ? T("Playnite is skipped. You can use it again at any time.", "Playnite è saltato. Puoi riusarlo in qualsiasi momento.") : T("Playnite is back on.", "Playnite è di nuovo attivo."))
                                       : result.Error ?? string.Empty);
            await RefreshAsync();
        }

        private async Task LocateAsync()
        {
            string path = _path.Text?.Trim() ?? string.Empty;
            if (path.Length == 0) { SetMessage(T("Type or choose the Playnite folder first.", "Scrivi o scegli prima la cartella di Playnite.")); return; }
            var result = await PlayniteClient.Current.LocateAsync(path, _lifetime.Token);
            SetMessage(result.Succeeded ? T("Your Playnite was found. PaRuX will only read and start it.", "Il tuo Playnite è stato trovato. PaRuX lo leggerà e avvierà soltanto.") : result.Error ?? string.Empty);
            await RefreshAsync();
        }

        private async Task BrowseAsync()
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FolderPicker { SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.ComputerFolder };
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                Windows.Storage.StorageFolder? folder = await picker.PickSingleFolderAsync();
                if (folder is not null) _path.Text = folder.Path;
            }
            catch (Exception ex) { SetMessage(T("The folder picker could not open: ", "Il selettore cartelle non si è aperto: ") + ex.Message); }
        }

        private async Task InstallPlanAsync()
        {
            SetMessage(T("Checking the latest official Playnite release...", "Controllo l'ultima versione ufficiale di Playnite..."));
            (PlayniteInstallPlanDto? plan, string text) = PlayniteSetupFlow.Describe(await PlayniteClient.Current.GetInstallPlanAsync(_lifetime.Token));
            _plan = plan;
            _installText.Text = text;
            _installText.Visibility = Visibility.Visible;
            _installConfirm.Visibility = plan is null ? Visibility.Collapsed : Visibility.Visible;
            SetMessage(string.Empty);
        }

        private async Task InstallConfirmAsync()
        {
            if (_plan is not { Available: true } plan) return;
            _installConfirm.Visibility = Visibility.Collapsed;
            SetMessage(await PlayniteSetupFlow.InstallAsync(plan, SetMessage));
            await RefreshAsync();
        }

        private static string SavingPreferenceMessage() =>
            T("Saving Playnite preferences…", "Salvataggio delle preferenze Playnite…");

        private bool WasFocusedPreference(Control origin, XamlRoot root)
        {
            if (!ReferenceEquals(origin.XamlRoot, root) || !IsInside(origin, _settingsPage)
                || CurrentFocus() is not UIElement focused || !ReferenceEquals(focused.XamlRoot, root)
                || !IsUsableFocus(focused)) return false;
            if (IsInside(focused, origin)) return true;

            // When raw-pad Accept sets SelectedIndex inside an open ComboBox,
            // SelectionChanged can run before the actual dropdown closes.
            return origin is ComboBox { IsDropDownOpen: true } combo && focused is ComboBoxItem item
                && ReferenceEquals(ItemsControl.ItemsControlFromItemContainer(item), combo);
        }

        private async Task SaveAsync(Control origin)
        {
            if (_applying || _disposed || _savingPreferences || _reviewedPreferences is not { } expected
                || _startMode is null || _page != Page.Settings) return;
            var desired = expected with
            {
                AiYieldEnabled = _yield.IsOn,
                StartMode = (_startMode.SelectedItem as ComboBoxItem)?.Tag as string ?? PlayniteModes.Desktop,
                ConsoleOnlyWhenTargetConnected = _onlyTv.IsOn,
                FallbackWithoutDisplay = (_fallback.SelectedItem as ComboBoxItem)?.Tag as string ?? ConsoleStartupPolicy.FallbackNormal,
                ReturnToPaRuXOnClose = _return.IsOn,
                LaunchAtStartup = _startup.IsOn
                // ConsoleStartsPlaynite is set in Settings > Console mode; do not edit it here.
            };
            if (desired == expected) return;
            int pageEpoch = _focusEpoch;
            long saveFocusEpoch = ++_preferenceSaveFocusEpoch;
            var focusRoot = _root.XamlRoot;
            Control? restoreFocus = focusRoot is not null && WasFocusedPreference(origin, focusRoot) ? origin : null;
            bool IsCurrent() => pageEpoch == _focusEpoch && !_disposed && _page == Page.Settings;
            bool StillOwnsFocus() => IsCurrent() && saveFocusEpoch == _preferenceSaveFocusEpoch
                && !_savingPreferences && focusRoot is not null
                && ReferenceEquals(_root.XamlRoot, focusRoot);

            // Reserve the entire set of controls: two whole-snapshot saves from the
            // same baseline cannot both succeed, even when they edit different fields.
            _savingPreferences = true;
            _refreshRevision++; // A poll that sampled before this save cannot repaint it.
            UpdatePreferenceControlAvailability();
            SetMessage(SavingPreferenceMessage());
            bool acknowledged = false;
            try
            {
                var saved = await PlayniteClient.Current.SaveReviewedSettingsAsync(new(expected, desired), _lifetime.Token);
                acknowledged = saved.Succeeded && saved.Value == desired;
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                Log.Write("Playnite launcher preference save failed: " + ex.GetType().Name);
            }
            finally
            {
                try
                {
                    if (!_disposed)
                    {
                        // Require a new readback even if the request was refused or its
                        // response was lost. Never reopen on the previous optimistic draft.
                        _reviewedPreferences = null;
                        await RefreshAsync(preferenceReadback: true);
                        if (IsCurrent())
                        {
                            SetMessage(acknowledged && _reviewedPreferences == desired ? T("Saved.", "Salvato.") :
                                T("Save not confirmed. Check the current Playnite preferences before editing again.",
                                    "Salvataggio non confermato. Controlla le preferenze Playnite attuali prima di riprovare."));
                        }
                    }
                }
                finally
                {
                    _savingPreferences = false;
                    if (!_disposed)
                    {
                        UpdatePreferenceControlAvailability();
                        if (IsCurrent())
                        {
                            QueueFocus(PlayniteLauncherFocusAnchor.FirstFocusable, rescueOnly: true,
                                stillOwnsFocus: StillOwnsFocus, exactPreferred: restoreFocus);
                        }
                        else if (_message.Text == SavingPreferenceMessage()) SetMessage(string.Empty);
                    }
                }
            }
        }

        // ---- shortcuts --------------------------------------------------------------------------------------------------------
        private IEnumerable<PlayniteLauncherAction> TickedActions() =>
            _shortcutBoxes.Where(b => b.IsChecked == true).Select(b => (PlayniteLauncherAction)b.Tag);

        private Task PreviewShortcutsAsync()
        {
            _plannedRemovals = null;
            _plannedShortcuts = Array.Empty<PlannedShortcut>();
            string? exe = PlayniteLauncherShortcutService.ExecutableOrReason(out string? reason);
            if (exe is null)
            {
                _shortcutPreview.Text = reason ?? string.Empty;
                _shortcutsApply.IsEnabled = _shortcutsRemove.IsEnabled = false;
                return Task.CompletedTask;
            }
            var lines = new List<string>();
            var selected = TickedActions().ToArray();
            bool addToTaskbar = _jumpBox.IsChecked == true && selected.Length > 0;
            if (_desktopBox.IsChecked == true)
            {
                _plannedShortcuts = PlayniteLauncherShortcutService.Plan(PlayniteLauncherShortcutService.DesktopFolder, exe, selected);
                foreach (PlannedShortcut p in _plannedShortcuts)
                    lines.Add((p.State == PlannedShortcutState.Create ? T("Will create: ", "Verrà creato: ") : T("Already there: ", "Già presente: ")) + p.Path);
            }
            if (addToTaskbar) lines.Add(T("Will add to the taskbar menu: ", "Verrà aggiunto al menu della barra: ") + string.Join(", ", selected.Select(NameOf)));
            _plannedRemovals = PlayniteLauncherShortcutService.PlanRemoval(PlayniteLauncherShortcutService.DesktopFolder, exe);
            lines.Add(_plannedRemovals is not { Entries.Count: > 0 } removals ? T("PaRuX found no launcher shortcuts of its own on your desktop.", "PaRuX non ha trovato suoi collegamenti del launcher sul desktop.")
                : T("PaRuX launcher shortcuts found on the desktop (removal touches only these): ", "Collegamenti del launcher di PaRuX sul desktop (la rimozione tocca solo questi): ") + string.Join(", ", removals.Entries.Select(e => System.IO.Path.GetFileName(e.Path))));
            _shortcutPreview.Text = string.Join(Environment.NewLine, lines);
            _shortcutsApply.IsEnabled = _plannedShortcuts.Any(p => p.State == PlannedShortcutState.Create) || addToTaskbar;
            _shortcutsRemove.IsEnabled = true;
            return Task.CompletedTask;
        }

        private static string NameOf(PlayniteLauncherAction a) => PlayniteLauncherShortcuts.Specs.First(s => s.Action == a).Name;

        private async Task CreateShortcutsAsync()
        {
            string? exe = PlayniteLauncherShortcutService.ExecutableOrReason(out string? reason);
            if (exe is null) { SetMessage(reason ?? string.Empty); return; }
            var done = new List<string>();
            if (_desktopBox.IsChecked == true)
            {
                var results = PlayniteLauncherShortcutService.Create(_plannedShortcuts, exe);
                done.Add(T("Desktop: ", "Desktop: ") + results.Count(r => r.Ok && r.Message == "created") + T(" created, ", " creati, ") + results.Count(r => !r.Ok) + T(" problem(s)", " problema/i"));
            }
            if (_jumpBox.IsChecked == true)
            {
                string? err = PlayniteJumpList.TryApply(exe, PlayniteLauncherShortcuts.Specs.Where(s => TickedActions().Contains(s.Action)).ToArray());
                done.Add(err ?? T("Taskbar menu updated.", "Menu della barra aggiornato."));
            }
            SetMessage(string.Join(" ", done));
            await PreviewShortcutsAsync();
        }

        private async Task RemoveShortcutsAsync()
        {
            string? exe = PlayniteLauncherShortcutService.ExecutableOrReason(out _);
            var done = new List<string>();
            if (exe is not null && _plannedRemovals is { Entries.Count: > 0 } plan)
            {
                _plannedRemovals = null;
                var results = PlayniteLauncherShortcutService.Remove(plan, PlayniteLauncherShortcutService.DesktopFolder, exe);
                done.Add(T("Removed ", "Rimossi ") + results.Count(r => r.Ok) + T(" shortcut(s).", " collegamento/i."));
                int skipped = results.Count(r => !r.Ok);
                if (skipped > 0)
                    done.Add(skipped + T(" shortcut(s) could not be removed from this review.", " collegamento/i non rimossi con questa verifica."));
            }
            string? jump = PlayniteJumpList.TryRemove();
            done.Add(jump ?? T("Taskbar menu cleared.", "Menu della barra svuotato."));
            SetMessage(string.Join(" ", done));
            await PreviewShortcutsAsync();
        }
    }
}
