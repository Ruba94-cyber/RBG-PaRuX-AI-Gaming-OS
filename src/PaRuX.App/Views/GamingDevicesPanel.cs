using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using PaRuX.Contracts;
using PaRuX.Services;
using PaRuX.Server.Orchestration.Gaming.Providers.VirtualPad;

namespace PaRuX.Views;

/// <summary>
/// Display-mode change and controller-profile panel of the Games workspace. Every action is explicit:
/// a display change is temporary until confirmed (the Core reverts it by itself), calibration samples
/// the resting sticks once, and nothing here polls. Timers exist only while a display change is pending
/// or while the owner-started virtual-controller forwarding is running.
/// </summary>
internal sealed partial class GamingDevicesPanel : StackPanel
{
    private static bool Italian => CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "it";
    private static string T(string en, string it) => Italian ? it : en;

    private readonly ComboBox _modes = new() { MinWidth = 280 };
    private readonly Button _loadModes = new();
    private readonly Button _apply = new();
    private readonly Button _confirm = new();
    private readonly Button _revert = new();
    private readonly TextBlock _displayStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly DispatcherTimer _countdown = new() { Interval = TimeSpan.FromSeconds(1) };
    private string? _displayId;
    private bool _advancedColorProtected = true;
    private int _secondsLeft;

    private readonly NumberBox _leftDeadzone = new() { Minimum = 0, Maximum = GamingControllerProfile.MaxDeadzone, SmallChange = 250, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly NumberBox _rightDeadzone = new() { Minimum = 0, Maximum = GamingControllerProfile.MaxDeadzone, SmallChange = 250, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly NumberBox _trigger = new() { Minimum = 0, Maximum = 254, SmallChange = 5, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly NumberBox _slot = new() { Minimum = 1, Maximum = 4, Value = 1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly CheckBox _invertLeft = new();
    private readonly CheckBox _invertRight = new();
    private readonly CheckBox _swapAb = new();
    private readonly Button _save = new();
    private readonly Button _reset = new();
    private readonly TextBlock _controllerStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox _rawDevices = new() { MinWidth = 280 };
    private bool _refreshingRawDeviceChoices;
    private Action<bool>? _onRawEditorSelectionChanged;
    private bool _rawSelectionRequiresChoice;
    private string? _hideConsentDeviceId;
    private ControllerMappingWizard? _rawMappingWizard;
    private readonly TextBlock _rawDeviceStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly NumberBox _rawA = RawIndex(0);
    private readonly NumberBox _rawB = RawIndex(1);
    private readonly NumberBox _rawLx = RawIndex(-1);
    private readonly NumberBox _rawLy = RawIndex(-1);
    private readonly NumberBox _rawRx = RawIndex(-1);
    private readonly NumberBox _rawRy = RawIndex(-1);
    private readonly NumberBox _rawLt = RawIndex(-1);
    private readonly NumberBox _rawRt = RawIndex(-1);
    private readonly NumberBox _rawDeadzone = new() { Minimum = 0, Maximum = 0.6, Value = 0.1, SmallChange = 0.02, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact };
    private readonly CheckBox _rawInvertY = new() { IsChecked = true };
    private readonly CheckBox _rawInvertRightY = new() { IsChecked = true };
    private readonly CheckBox _rawDpad = new() { IsChecked = true };

    // Full mapping (beyond A/B): every Xbox button, digital triggers, X inversion and where the hat goes.
    private readonly NumberBox _rawX = RawIndex(-1);
    private readonly NumberBox _rawY = RawIndex(-1);
    private readonly NumberBox _rawLb = RawIndex(-1);
    private readonly NumberBox _rawRb = RawIndex(-1);
    private readonly NumberBox _rawBack = RawIndex(-1);
    private readonly NumberBox _rawStart = RawIndex(-1);
    private readonly NumberBox _rawL3 = RawIndex(-1);
    private readonly NumberBox _rawR3 = RawIndex(-1);
    private readonly NumberBox _rawGuide = RawIndex(-1);
    private readonly NumberBox _rawLtButton = RawIndex(-1);
    private readonly NumberBox _rawRtButton = RawIndex(-1);
    // D-pad that is not a hat: two digital axes, or four plain buttons (guided mapping detects which).
    private readonly NumberBox _rawDpadX = RawIndex(-1);
    private readonly NumberBox _rawDpadY = RawIndex(-1);
    private readonly CheckBox _rawInvertDpadX = new() { IsChecked = false };
    private readonly CheckBox _rawInvertDpadY = new() { IsChecked = false };
    private readonly NumberBox _rawDpadUp = RawIndex(-1);
    private readonly NumberBox _rawDpadDown = RawIndex(-1);
    private readonly NumberBox _rawDpadLeft = RawIndex(-1);
    private readonly NumberBox _rawDpadRight = RawIndex(-1);
    // The existing normalized Windows fallback remains the default. Keep
    // learned side-specific observations bound to their physical axis index.
    private bool _triggerSigned = true;
    private (int? Axis, bool? Signed, bool Inverted) _leftTriggerRange;
    private (int? Axis, bool? Signed, bool Inverted) _rightTriggerRange;
    private readonly CheckBox _rawInvertX = new() { IsChecked = false };
    private readonly CheckBox _rawInvertRightX = new() { IsChecked = false };
    private readonly ComboBox _rawHatTarget = new();
    private readonly ComboBox _gameChoice = new() { MinWidth = 260 };

    // Guided virtual-controller activation.
    private readonly CheckBox _hideConsent = new();
    private readonly TextBlock _guidedStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _stepDevice = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _stepDriver = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _stepIsolation = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _stepTest = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _noHideWarning = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
    private readonly HyperlinkButton _driverLink = new() { Visibility = Visibility.Collapsed };
    private readonly HyperlinkButton _hidHideLink = new() { Visibility = Visibility.Collapsed };
    private Button? _startForwarding, _stopForwarding, _rearmForwarding;
    private enum GuidedControl { Start, Stop, Rearm }
    private readonly HashSet<GuidedControl> _guidedControlsInFlight = new();
    private readonly DispatcherTimer _guidedTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private (NumberBox Box, ushort Bit)[] ButtonBoxes => new[]
    {
        (_rawA, Xbox360Report.A), (_rawB, Xbox360Report.B), (_rawX, Xbox360Report.X), (_rawY, Xbox360Report.Y),
        (_rawLb, Xbox360Report.LeftShoulder), (_rawRb, Xbox360Report.RightShoulder),
        (_rawBack, Xbox360Report.Back), (_rawStart, Xbox360Report.Start),
        (_rawL3, Xbox360Report.LeftThumb), (_rawR3, Xbox360Report.RightThumb), (_rawGuide, Xbox360Report.Guide),
        (_rawDpadUp, Xbox360Report.DpadUp), (_rawDpadDown, Xbox360Report.DpadDown),
        (_rawDpadLeft, Xbox360Report.DpadLeft), (_rawDpadRight, Xbox360Report.DpadRight)
    };

    private static NumberBox RawIndex(int value) => new()
    {
        Minimum = -1, Maximum = 63, Value = value, SmallChange = 1,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact
    };
    private static int? SelectedIndex(NumberBox n) =>
        double.IsNaN(n.Value) || n.Value < 0 ? null : (int)Math.Clamp(Math.Round(n.Value), 0, 63);

    public GamingDevicesPanel()
    {
        Spacing = 8;
        BuildDisplaySection();
        BuildControllerSection();
        _countdown.Tick += async (_, _) => await OnCountdownAsync();
        _guidedTimer.Tick += (_, _) => RefreshGuided();
        Loaded += (_, _) =>
        {
            VirtualPadActivationController.Current.Changed += OnPadStateChanged;
            RefreshGuided();
        };
        Unloaded += (_, _) =>
        {
            _controllerDetectionVisit++;
            RetireGameFeelReview();
            _countdown.Stop();
            _guidedTimer.Stop();
            VirtualPadActivationController.Current.Changed -= OnPadStateChanged;
        };
    }

    private void OnPadStateChanged() => DispatcherQueue?.TryEnqueue(RefreshGuided);

    private static Button MakeButton(string text, string id, Func<Task> action)
    {
        var b = new Button { Content = text, MinHeight = 36 };
        AutomationProperties.SetAutomationId(b, id);
        b.Click += async (_, _) =>
        {
            b.IsEnabled = false;
            try { await action(); }
            finally { b.IsEnabled = true; }
        };
        return b;
    }

    private void BuildDisplaySection()
    {
        Children.Add(new TextBlock
        {
            Text = T("Display mode (resolution and refresh rate)", "Modo schermo (risoluzione e frequenza)"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        Children.Add(new TextBlock
        {
            Text = T(
                "A mode change is temporary until confirmed within 15 seconds. PaRuX now uses your explicitly selected Console TV, if any. HDR/WCG displays are protected from unsafe mode changes; VRR is not configured here.",
                "La modifica del modo è temporanea finché non la confermi entro 15 secondi. PaRuX usa la TV Console selezionata, se presente. I display HDR/WCG sono protetti da modifiche non sicure; VRR non viene configurato qui."),
            TextWrapping = TextWrapping.Wrap
        });
        AutomationProperties.SetAutomationId(_modes, "GameDevices_DisplayModes_ComboBox");
        AutomationProperties.SetName(_modes, T("Available display modes", "Modi schermo disponibili"));

        var loadModes = MakeButton(T("Load selected TV / monitor modes", "Carica i modi TV / monitor selezionato"),
            "GameDevices_DisplayModes_Load_Button", LoadModesAsync);
        var apply = MakeButton(T("Apply temporarily", "Applica temporaneamente"), "GameDevices_Display_Apply_Button", ApplyAsync);
        var confirm = MakeButton(T("Keep this mode", "Mantieni questo modo"), "GameDevices_Display_Confirm_Button", ConfirmAsync);
        var revert = MakeButton(T("Revert now", "Ripristina ora"), "GameDevices_Display_Revert_Button", RevertAsync);
        confirm.Visibility = Visibility.Collapsed;
        revert.Visibility = Visibility.Collapsed;
        _confirmButton = confirm;
        _revertButton = revert;
        _applyButton = apply;

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(loadModes);
        row.Children.Add(_modes);
        row.Children.Add(apply);
        row.Children.Add(confirm);
        row.Children.Add(revert);
        Children.Add(row);
        AutomationProperties.SetAutomationId(_displayStatus, "GameDevices_Display_Status_Text");
        AutomationProperties.SetLiveSetting(_displayStatus, AutomationLiveSetting.Polite);
        Children.Add(_displayStatus);
    }

    private Button? _confirmButton, _revertButton, _applyButton;

    private async Task LoadModesAsync()
    {
        _displayStatus.Text = T("Reading display modes…", "Lettura dei modi schermo…");
        _displayId = null;
        _advancedColorProtected = true;
        _modes.Items.Clear();
        if (_applyButton is not null) _applyButton.IsEnabled = false;
        // Do not hide an already pending 15-second restore confirmation.
        try
        {
            var topology = await GamingOrchestratorClient.Current.GetDisplayTopologyAsync();
            var preferences = SettingsStore.Current.Data;
            string? selectedTvId = preferences.ConsoleTargetDisplayId;
            GamingDisplayModeDto? selected = topology.Succeeded
                ? GameDisplayModeTargetPolicy.Select(topology.Value,
                    preferences.ConsoleDisplays, selectedTvId)
                : null;
            if (selected is null)
            {
                _displayStatus.Text = string.IsNullOrWhiteSpace(selectedTvId)
                    ? T("The primary display could not be identified uniquely.", "Lo schermo principale non è identificabile in modo univoco.")
                    : T("The selected Console TV is disconnected, changed identity or is no longer assigned as TV. No other monitor was selected.",
                        "La TV Console scelta è scollegata, ha cambiato identità o non è più assegnata come TV. Nessun altro schermo è stato selezionato.");
                return;
            }
            var modes = await GamingOrchestratorClient.Current.GetDisplayModesAsync(selected.DisplayId);
            if (!modes.Succeeded || modes.Value is not { Count: > 0 } list)
            {
                _displayStatus.Text = T("The driver did not list selectable modes.", "Il driver non ha elencato modi selezionabili.");
                return;
            }
            _displayId = selected.DisplayId;
            _advancedColorProtected = GameDisplayModeTargetPolicy.NeedsColorSafeTransaction(selected);
            _modes.Items.Clear();
            foreach (var mode in list)
                _modes.Items.Add(new ComboBoxItem
                {
                    Content = $"{mode.Width} × {mode.Height} @ {mode.RefreshRateHz} Hz",
                    Tag = mode
                });
            _modes.SelectedIndex = list.FindIndex(m => m.Width == selected.Width && m.Height == selected.Height && m.RefreshRateHz == selected.RefreshRateHz) is var i and >= 0 ? i : 0;
            var existingChange = await GamingOrchestratorClient.Current.GetDisplayChangeAsync();
            SetPendingUi(existingChange.Value?.Pending == true);
            string label = string.IsNullOrWhiteSpace(selected.FriendlyName) ? selected.DisplayId : selected.FriendlyName;
            _displayStatus.Text = T(
                $"{list.Count} modes for {label}. HDR/WCG: {selected.ColorMode}.",
                $"{list.Count} modi disponibili per {label}. HDR/WCG: {selected.ColorMode}.")
                + (_advancedColorProtected ? T(
                    " Windows advanced color is active. Mode changes are disabled here to protect HDR/WCG; use Windows Display Settings.",
                    " Il colore avanzato di Windows è attivo. Le modifiche al modo sono disabilitate per proteggere HDR/WCG; usa le impostazioni schermo di Windows.")
                    : string.Empty);
        }
        catch (Exception)
        {
            _displayStatus.Text = T("Could not read display modes.", "Impossibile leggere i modi schermo.");
        }
    }

    private async Task ApplyAsync()
    {
        if (_advancedColorProtected)
        {
            _displayStatus.Text = T(
                "HDR/WCG must not be changed through this incomplete display transaction. Use Windows Display Settings.",
                "Non è sicuro modificare HDR/WCG con questa procedura. Usa le impostazioni schermo di Windows.");
            return;
        }
        if (_displayId is null || (_modes.SelectedItem as ComboBoxItem)?.Tag is not GamingDisplayModeOptionDto mode)
        {
            _displayStatus.Text = T("Load and select a mode first.", "Carica e seleziona prima un modo.");
            return;
        }
        try
        {
            var result = await GamingOrchestratorClient.Current.RequestDisplayChangeAsync(
                new GamingDisplayModeChangeRequest(_displayId, mode.Width, mode.Height, mode.RefreshRateHz));
            if (!result.Succeeded || result.Value is null)
            {
                _displayStatus.Text = T("The change was not applied. Leave Gaming, confirm or revert any pending change, and choose a listed mode.",
                                        "La modifica non è stata applicata. Esci dal Gaming, conferma o ripristina eventuali modifiche in sospeso e scegli un modo elencato.");
                return;
            }
            ShowPending(result.Value);
        }
        catch (Exception)
        {
            _displayStatus.Text = T("Could not change the display mode.", "Impossibile cambiare il modo schermo.");
        }
    }

    private async Task ConfirmAsync()
    {
        var result = await GamingOrchestratorClient.Current.ConfirmDisplayChangeAsync();
        _countdown.Stop();
        SetPendingUi(false);
        _displayStatus.Text = result.Succeeded && result.Value is not null
            ? result.Value.Message
            : T("Nothing to confirm.", "Niente da confermare.");
    }

    private async Task RevertAsync()
    {
        var result = await GamingOrchestratorClient.Current.RevertDisplayChangeAsync();
        _countdown.Stop();
        SetPendingUi(result.Value?.Pending == true);
        _displayStatus.Text = result.Value?.Message ?? T("Could not revert.", "Impossibile ripristinare.");
    }

    private void ShowPending(GamingDisplayChangeStatusDto status)
    {
        if (!status.Pending)
        {
            SetPendingUi(false);
            _displayStatus.Text = status.Message;
            return;
        }
        _secondsLeft = status.SecondsRemaining;
        SetPendingUi(true);
        UpdatePendingText();
        _countdown.Start();
    }

    private void UpdatePendingText() => _displayStatus.Text = T(
        $"Keep this mode? Reverting automatically in {_secondsLeft} s.",
        $"Mantenere questo modo? Ripristino automatico tra {_secondsLeft} s.");

    private async Task OnCountdownAsync()
    {
        if (--_secondsLeft > 0) { UpdatePendingText(); return; }
        _countdown.Stop();
        // The Core owns the revert timer; ask it for the truth instead of assuming.
        var status = await GamingOrchestratorClient.Current.GetDisplayChangeAsync();
        SetPendingUi(status.Value?.Pending == true);
        _displayStatus.Text = status.Value?.Message ?? T("The previous mode was restored.", "Il modo precedente è stato ripristinato.");
    }

    private void SetPendingUi(bool pending)
    {
        if (_confirmButton is not null) _confirmButton.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        if (_revertButton is not null) _revertButton.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        if (_applyButton is not null) _applyButton.IsEnabled = !pending && !_advancedColorProtected && _displayId != null;
        if (pending) _confirmButton?.Focus(FocusState.Programmatic);
    }

    private void BuildControllerSection()
    {
        Children.Add(new TextBlock
        {
            Text = T("Controller profile (diagnostics and Console navigation)", "Profilo controller (diagnostica e navigazione Console)"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 0)
        });
        Children.Add(new TextBlock
        {
            Text = T("Saved locally. It is never injected into games and does not create a virtual controller.",
                     "Salvato in locale. Non viene iniettato nei giochi e non crea un controller virtuale."),
            TextWrapping = TextWrapping.Wrap
        });

        _leftDeadzone.Header = T("Left stick deadzone", "Deadzone levetta sinistra");
        _rightDeadzone.Header = T("Right stick deadzone", "Deadzone levetta destra");
        _trigger.Header = T("Trigger threshold", "Soglia grilletti");
        _slot.Header = T("Controller slot", "Slot controller");
        _invertLeft.Content = T("Invert left stick Y", "Inverti Y levetta sinistra");
        _invertRight.Content = T("Invert right stick Y", "Inverti Y levetta destra");
        _swapAb.Content = T("Swap A and B", "Scambia A e B");
        AutomationProperties.SetAutomationId(_leftDeadzone, "GameDevices_LeftDeadzone_NumberBox");
        AutomationProperties.SetAutomationId(_rightDeadzone, "GameDevices_RightDeadzone_NumberBox");
        AutomationProperties.SetAutomationId(_trigger, "GameDevices_TriggerThreshold_NumberBox");

        var numbers = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        foreach (var n in new UIElement[] { _leftDeadzone, _rightDeadzone, _trigger, _slot }) numbers.Children.Add(n);
        Children.Add(numbers);
        var toggles = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        foreach (var c in new UIElement[] { _invertLeft, _invertRight, _swapAb }) toggles.Children.Add(c);
        Children.Add(toggles);

        var load = MakeButton(T("Load saved profile", "Carica profilo salvato"), "GameDevices_Controller_Load_Button", LoadProfileAsync);
        var calibrate = MakeButton(T("Calibrate (leave sticks untouched)", "Calibra (non toccare le levette)"), "GameDevices_Controller_Calibrate_Button", CalibrateAsync);
        var save = MakeButton(T("Save profile", "Salva profilo"), "GameDevices_Controller_Save_Button", SaveProfileAsync);
        var reset = MakeButton(T("Reset to defaults", "Ripristina predefiniti"), "GameDevices_Controller_Reset_Button", ResetProfileAsync);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var b in new[] { load, calibrate, save, reset }) actions.Children.Add(b);
        Children.Add(actions);
        AutomationProperties.SetAutomationId(_controllerStatus, "GameDevices_Controller_Status_Text");
        AutomationProperties.SetLiveSetting(_controllerStatus, AutomationLiveSetting.Polite);
        Children.Add(_controllerStatus);

        Children.Add(new TextBlock
        {
            Text = T("Other controllers (RawGameController)", "Altri controller (RawGameController)"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 0)
        });
        Children.Add(new TextBlock
        {
            Text = T("Find and sample Windows-compatible HID devices on demand. Nothing is injected into games; a virtual Xbox pad needs a separately installed driver and confirmed input isolation.",
                "Rileva e campiona i dispositivi HID compatibili su richiesta. Nessun input viene iniettato nei giochi; un controller Xbox virtuale richiede un driver separato e l'isolamento verificato dell'input."),
            TextWrapping = TextWrapping.Wrap
        });
        _rawDevices.Header = T("Physical controller", "Controller fisico");
        AutomationProperties.SetAutomationId(_rawDevices, "GameDevices_RawController_ComboBox");
        var detectRaw = MakeButton(T("Find controllers", "Trova controller"),
            "GameDevices_Raw_Detect_Button", DetectRawAsync);
        var readRaw = MakeButton(T("Read once", "Leggi una volta"),
            "GameDevices_Raw_Read_Button", SampleRawAsync);
        var rawActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        rawActions.Children.Add(detectRaw);
        rawActions.Children.Add(_rawDevices);
        rawActions.Children.Add(readRaw);
        Children.Add(rawActions);
        AutomationProperties.SetAutomationId(_rawDeviceStatus, "GameDevices_Raw_Status_Text");
        AutomationProperties.SetLiveSetting(_rawDeviceStatus, AutomationLiveSetting.Polite);
        Children.Add(_rawDeviceStatus);

        // Live view: see the pad react while you choose which button or axis number goes where.
        var liveView = new ControllerLiveView { Visibility = Visibility.Collapsed };
        var liveToggle = new ToggleSwitch
        {
            Header = T("Live view (see the controller react)", "Vista dal vivo (guarda il controller reagire)"),
            OnContent = T("On", "Attiva"), OffContent = T("Off", "Spenta"),
        };
        AutomationProperties.SetAutomationId(liveToggle, "GameDevices_RawLive_Toggle");
        liveToggle.Toggled += (_, _) =>
        {
            if (!liveToggle.IsOn) { liveView.Stop(); liveView.Visibility = Visibility.Collapsed; return; }
            liveView.Visibility = Visibility.Visible;
            string? id = (_rawDevices.SelectedItem as ComboBoxItem)?.Tag as string;
            if (!liveView.Start(id))
            {
                liveToggle.IsOn = false;
                _rawDeviceStatus.Text = T("Choose a controller first (Find controllers).", "Scegli prima un controller (Trova controller).");
            }
        };
        Children.Add(liveToggle);
        Children.Add(liveView);

        // Guided mapping (XOutput style): press each control when asked; the numbers below fill themselves.
        var dpadVisit = new RawMappingDpadVisit();
        var wizard = _rawMappingWizard = new ControllerMappingWizard(new[]
        {
            new MappingStep("button A", "il pulsante A", _rawA, true), new MappingStep("button B", "il pulsante B", _rawB, true),
            new MappingStep("button X", "il pulsante X", _rawX, true), new MappingStep("button Y", "il pulsante Y", _rawY, true),
            new MappingStep("the left bumper (LB)", "il dorsale sinistro (LB)", _rawLb, true), new MappingStep("the right bumper (RB)", "il dorsale destro (RB)", _rawRb, true),
            new MappingStep("Back / Select", "Back / Select", _rawBack, true), new MappingStep("Start", "Start", _rawStart, true),
            new MappingStep("the left stick click (L3)", "il clic della levetta sinistra (L3)", _rawL3, true), new MappingStep("the right stick click (R3)", "il clic della levetta destra (R3)", _rawR3, true),
            new MappingStep("the left stick sideways", "la levetta sinistra di lato", _rawLx, false),
            new MappingStep("the left stick up", "la levetta sinistra in su", _rawLy, false)
                { Control = WizardControl.StickUp, OnDetected = d => FillGuidedVerticalInversion(left: true, RawMappingWizardModel.StickUpNeedsInvert(d)) },
            new MappingStep("the right stick sideways", "la levetta destra di lato", _rawRx, false),
            new MappingStep("the right stick up", "la levetta destra in su", _rawRy, false)
                { Control = WizardControl.StickUp, OnDetected = d => FillGuidedVerticalInversion(left: false, RawMappingWizardModel.StickUpNeedsInvert(d)) },
            new MappingStep("the left trigger (LT)", "il grilletto sinistro (LT)", null, false)
                { Control = WizardControl.Trigger, OnDetected = d => ApplyDetected(m => RawMappingWizardModel.ApplyTrigger(m, true, d)) },
            new MappingStep("the right trigger (RT)", "il grilletto destro (RT)", null, false)
                { Control = WizardControl.Trigger, OnDetected = d => ApplyDetected(m => RawMappingWizardModel.ApplyTrigger(m, false, d)) },
            DpadStep(dpadVisit, DpadDirection.Up, "up", "su"), DpadStep(dpadVisit, DpadDirection.Down, "down", "giù"),
            DpadStep(dpadVisit, DpadDirection.Left, "left", "sinistra"), DpadStep(dpadVisit, DpadDirection.Right, "right", "destra"),
        });
        var startWizard = MakeButton(T("Guided mapping: press each control", "Mappatura guidata: premi ogni controllo"), "GameDevices_Wizard_Start_Button", () =>
        {
            if (!CanReviewManualMapping(_rawDeviceStatus)) return Task.CompletedTask;
            string? id = (_rawDevices.SelectedItem as ComboBoxItem)?.Tag as string;
            var info = SelectedDeviceInfo();
            var preset = info is null ? null : PadMappingPresets.Find(info.VendorId, info.ProductId)
                ?? RawMappingWizardModel.GenericStart(T("Generic HID layout", "Layout HID generico"), info.VendorId, info.ProductId,
                    info.ButtonCount, info.AxisCount, info.SwitchCount);
            dpadVisit.Reset();
            if (!wizard.Begin(id, preset, p => ApplyRawMapping(p.Mapping.Clone())))
                _rawDeviceStatus.Text = T("Choose a controller first (Find controllers).", "Scegli prima un controller (Trova controller).");
            return System.Threading.Tasks.Task.CompletedTask;
        });
        wizard.Ended += message =>
        {
            dpadVisit.Reset();
            _rawDeviceStatus.Text = message;
        };
        _onRawEditorSelectionChanged = append => OnRawEditorSelectionChanged(wizard, liveView, liveToggle, append);
        _rawDevices.SelectionChanged += (_, _) =>
        {
            if (_refreshingRawDeviceChoices) return;
            if (SelectedDeviceId is not null) _rawSelectionRequiresChoice = false;
            _onRawEditorSelectionChanged?.Invoke(false);
        };
        Children.Add(startWizard);
        Children.Add(wizard);

        Children.Add(new TextBlock
        {
            Text = T("Raw controller mapping — manual, -1 disables a control", "Mappatura controller — manuale, -1 disabilita un controllo"),
            TextWrapping = TextWrapping.Wrap,
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
        });
        _rawA.Header = "A"; _rawB.Header = "B";
        _rawLx.Header = T("Left X", "X sinistra"); _rawLy.Header = T("Left Y", "Y sinistra");
        _rawRx.Header = T("Right X", "X destra"); _rawRy.Header = T("Right Y", "Y destra");
        _rawLt.Header = "LT"; _rawRt.Header = "RT";
        _rawDeadzone.Header = T("Stick deadzone", "Deadzone levette");
        _rawInvertY.Content = T("Invert left stick Y", "Inverti Y levetta sinistra");
        _rawInvertRightY.Content = T("Invert right stick Y", "Inverti Y levetta destra");
        _rawDpad.Content = T("Use first hat as D-pad", "Usa prima croce direzionale");
        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var stickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var triggerRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (NumberBox n in new[] { _rawA, _rawB }) buttonRow.Children.Add(n);
        foreach (NumberBox n in new[] { _rawLx, _rawLy, _rawRx, _rawRy }) stickRow.Children.Add(n);
        foreach (NumberBox n in new[] { _rawLt, _rawRt, _rawDeadzone }) triggerRow.Children.Add(n);
        Children.Add(buttonRow);
        Children.Add(stickRow);
        Children.Add(triggerRow);
        var rawFlags = new WrapRowPanel { ColumnSpacing = 8, RowSpacing = 8 };
        rawFlags.Children.Add(_rawInvertY);
        rawFlags.Children.Add(_rawInvertRightY);
        rawFlags.Children.Add(_rawDpad);
        Children.Add(rawFlags);
        var loadMapping = MakeButton(T("Load mapping", "Carica mappatura"),
            "GameDevices_RawMapping_Load_Button", LoadRawMappingAsync);
        var saveMapping = MakeButton(T("Save mapping", "Salva mappatura"),
            "GameDevices_RawMapping_Save_Button", SaveRawMappingAsync);
        var mappingActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        mappingActions.Children.Add(loadMapping);
        mappingActions.Children.Add(saveMapping);
        Children.Add(mappingActions);
        Children.Add(BuildFullMappingExpander());
        Children.Add(BuildGameProfileRow());

        Children.Add(new TextBlock
        {
            Text = T("Physical input recovery (HidHide)", "Recupero input fisico (HidHide)"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 0)
        });
        Children.Add(new TextBlock
        {
            Text = T("If PaRuX closed unexpectedly after hiding a controller, check recovery before using a virtual pad. This never modifies unrelated HidHide settings.",
                "Se PaRuX si è chiuso dopo aver nascosto un controller, verifica il ripristino prima di usare un pad virtuale. Non modifica impostazioni HidHide estranee a PaRuX."),
            TextWrapping = TextWrapping.Wrap
        });
        var checkIsolation = MakeButton(T("Check recovery", "Controlla ripristino"),
            "GameDevices_HidHide_Status_Button", CheckHidHideAsync);
        var restoreIsolation = MakeButton(T("Restore PaRuX changes", "Ripristina modifiche PaRuX"),
            "GameDevices_HidHide_Restore_Button", RestoreHidHideAsync);
        var restoreActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        restoreActions.Children.Add(checkIsolation);
        restoreActions.Children.Add(restoreIsolation);
        Children.Add(restoreActions);
        AutomationProperties.SetAutomationId(_rawA, "GameDevices_RawMapping_A_Index");
        AutomationProperties.SetAutomationId(_rawB, "GameDevices_RawMapping_B_Index");
        AutomationProperties.SetAutomationId(_rawLx, "GameDevices_RawMapping_LeftX_Index");
        AutomationProperties.SetAutomationId(_rawLy, "GameDevices_RawMapping_LeftY_Index");
        AutomationProperties.SetAutomationId(_rawRx, "GameDevices_RawMapping_RightX_Index");
        AutomationProperties.SetAutomationId(_rawRy, "GameDevices_RawMapping_RightY_Index");
        AutomationProperties.SetAutomationId(_rawLt, "GameDevices_RawMapping_LT_Index");
        AutomationProperties.SetAutomationId(_rawRt, "GameDevices_RawMapping_RT_Index");
        AutomationProperties.SetAutomationId(_rawDeadzone, "GameDevices_RawMapping_Deadzone");
        AutomationProperties.SetAutomationId(_rawDpad, "GameDevices_RawMapping_HatEnabled_CheckBox");
        AutomationProperties.SetAutomationId(_rawInvertY, "GameDevices_RawMapping_InvertY_CheckBox");
        AutomationProperties.SetAutomationId(_rawInvertRightY, "GameDevices_RawMapping_InvertRightY_CheckBox");
        BuildDriverlessSection();
        BuildGuidedSection();
        ApplyToUi(GamingControllerProfile.Default);
    }

    // Retire setup reads when leaving this panel or starting another check.
    private long _controllerDetectionVisit;

    private Task DetectRawAsync() => DetectControllersAsync(guided: false);

    private async Task DetectControllersAsync(bool guided)
    {
        if (!IsLoaded) return;
        long visit = ++_controllerDetectionVisit;
        string checking = T("Checking Windows controller connections…", "Verifica delle connessioni dei controller Windows…");
        _rawDeviceStatus.Text = checking;
        _stepDevice.Text = guided ? checking : string.Empty;
        var inventory = WindowsRawGamepadSource.ReadSetupInventory();
        // Windows may fill the raw list after the first request. An empty or
        // incomplete read never stands in for a verified absence.
        for (int attempt = 0; inventory.Devices.Count == 0 && attempt < 4; attempt++)
        {
            await Task.Delay(350);
            if (!IsLoaded || visit != _controllerDetectionVisit) return;
            inventory = WindowsRawGamepadSource.ReadSetupInventory();
        }
        if (!IsLoaded || visit != _controllerDetectionVisit) return;

        string summary = ConsoleRawPadNavigator.ObserveControllerConnections(
            (inventory.Devices.Count, inventory.Complete), T);
        _rawDeviceStatus.Text = summary;
        PublishRawDeviceChoices(inventory.Devices);
        if (!guided) return;

        // Give next-step guidance only for the exact selected row in this
        // observation. Do not query again and substitute an earlier pad.
        string? selected = SelectedDeviceId;
        var matches = inventory.Devices.Where(d => string.Equals(d.Id, selected, StringComparison.Ordinal)).Take(2).ToArray();
        _stepDevice.Text = matches.Length == 1
            ? summary + Environment.NewLine + DescribeGuidedController(matches[0])
            : summary + (matches.Length > 1 ? Environment.NewLine + T(
                "Windows reported an ambiguous raw controller selection. Disconnect the duplicate and check again before setting up forwarding.",
                "Windows ha segnalato una selezione ambigua del controller raw. Scollega il duplicato e ripeti la verifica prima di configurare l’inoltro.") : string.Empty);
    }

    private static string DescribeGuidedController(RawGamepadDeviceInfo device) =>
        PadMappingPresets.Classify(device.VendorId, device.ProductId) == RawPadRoute.XInputDirect
            ? T($"{device.Name}: this controller type normally uses XInput directly; forwarding is not usually needed.",
                $"{device.Name}: questo tipo di controller normalmente usa XInput direttamente; l’inoltro di solito non serve.")
            : T($"{device.Name}: to configure a virtual controller, choose this device and select “Set up forwarding for this pad”.",
                $"{device.Name}: per configurare un controller virtuale, scegli questo dispositivo e seleziona «Configura l’inoltro per questo pad».");

    private void PublishRawDeviceChoices(IReadOnlyList<RawGamepadDeviceInfo> list)
    {
        string? previous = SelectedDeviceId;
        var choice = RawMappingWizardModel.ProjectDeviceSelection(list.Select(d => d.Id).ToArray(),
            previous, _rawSelectionRequiresChoice);
        _rawSelectionRequiresChoice = choice.RequiresChoice;
        _refreshingRawDeviceChoices = true;
        try
        {
            _rawDevices.Items.Clear();
            foreach (int row in choice.Rows)
            {
                RawGamepadDeviceInfo device = list[row];
                bool direct = PadMappingPresets.Classify(device.VendorId, device.ProductId) == RawPadRoute.XInputDirect;
                _rawDevices.Items.Add(new ComboBoxItem
                {
                    Content = $"{device.Name} (VID {device.VendorId:X4}, PID {device.ProductId:X4}) - "
                        + (direct ? T("works directly (XInput)", "funziona direttamente (XInput)")
                                  : T("needs forwarding", "richiede inoltro")),
                    Tag = device.Id
                });
            }
            _rawDevices.SelectedIndex = choice.SelectedIndex;
        }
        finally { _refreshingRawDeviceChoices = false; }

        if (!string.Equals(previous, SelectedDeviceId, StringComparison.Ordinal))
            _onRawEditorSelectionChanged?.Invoke(true);
        if (_rawSelectionRequiresChoice && SelectedDeviceId is null)
            _rawDeviceStatus.Text += " " + T(
                "The previous controller is not uniquely available. Select a controller explicitly before using the retained mapping draft.",
                "Il controller precedente non è disponibile in modo univoco. Seleziona esplicitamente un controller prima di usare la bozza conservata.");
    }

    /// <summary>One click after "Find controllers": loads the built-in preset (if any) for the chosen pad into the mapping boxes and says what comes next.</summary>
    private Task SetUpForwardingForSelectedAsync()
    {
        if (!CanReviewManualMapping(_stepDevice)) return Task.CompletedTask;
        if (SelectedDeviceInfo() is not { } device)
        {
            _stepDevice.Text = T("Press \"1. Find controllers\" first, then choose a pad.", "Premi prima \"1. Trova controller\", poi scegli un pad.");
            return Task.CompletedTask;
        }
        if (PadMappingPresets.Classify(device.VendorId, device.ProductId) == RawPadRoute.XInputDirect)
        {
            _stepDevice.Text = T("This pad is read directly by games through XInput: no forwarding is needed.",
                                 "Questo pad è letto direttamente dai giochi tramite XInput: l'inoltro non serve.");
            return Task.CompletedTask;
        }
        string next = T("Next: check the numbers (Live view or \"Read once\"), press Save mapping, then steps 2 to 4 below.",
                        "Poi: controlla i numeri (Vista dal vivo o \"Leggi una volta\"), premi Salva mappatura, quindi i passi da 2 a 4 qui sotto.");
        if (PadMappingPresets.Find(device.VendorId, device.ProductId) is { } preset)
        {
            ApplyRawMapping(preset.Mapping.Clone());
            _stepDevice.Text = T($"Proposed mapping \"{preset.Name}\" loaded into the mapping boxes. It is unverified: confirm it on your pad. ",
                                 $"Mappatura proposta \"{preset.Name}\" caricata nelle caselle. Non è verificata: confermala sul tuo pad. ") + next;
        }
        else
        {
            _stepDevice.Text = T("This pad has no built-in preset. Run \"Guided mapping: press each control\" above, then Save mapping, then steps 2 to 4 below.",
                                 "Per questo pad non c'è un preset integrato. Esegui \"Mappatura guidata: premi ogni controllo\" qui sopra, poi Salva mappatura e i passi da 2 a 4 qui sotto.");
        }
        return Task.CompletedTask;
    }

    private Task SampleRawAsync()
    {
        string? selected = (_rawDevices.SelectedItem as ComboBoxItem)?.Tag as string;
        var source = selected is null ? null : WindowsRawGamepadSource.TryOpen(selected);
        if (source is null || !source.TryRead(out var sample) || sample is null)
        {
            _rawDeviceStatus.Text = T("The selected controller is no longer available.",
                "Il controller selezionato non è più disponibile.");
            return Task.CompletedTask;
        }
        string pressed = string.Join(", ", sample.Buttons.Select((pressed, index) => (pressed, index))
            .Where(x => x.pressed).Take(16).Select(x => x.index.ToString(CultureInfo.InvariantCulture)));
        string axes = string.Join(", ", sample.Axes.Take(12)
            .Select((value, index) => $"{index}:{value.ToString("F2", CultureInfo.CurrentCulture)}"));
        _rawDeviceStatus.Text = T(
            $"Read-only sample — pressed button indices [{pressed}], axis indices/values [{axes}], hat {sample.HatDirection}.",
            $"Lettura manuale — indici pulsanti premuti [{pressed}], indici/valori assi [{axes}], direzione {sample.HatDirection}.");
        return Task.CompletedTask;
    }

    private async Task CheckHidHideAsync()
    {
        try
        {
            var status = await GamingOrchestratorClient.Current.GetHidHideStatusAsync();
            _rawDeviceStatus.Text = status.Succeeded && status.Value is { } value
                ? value.RecoveryRequired
                    ? T("Recovery is pending. Leave Gaming and use Restore PaRuX changes.",
                        "Ripristino necessario. Esci dal Gaming e usa Ripristina modifiche PaRuX.")
                    : value.Available
                        ? T("HidHide available; no PaRuX recovery pending.",
                            "HidHide disponibile; nessun ripristino PaRuX in sospeso.")
                        : T("HidHide is not installed; optional virtual mapping unavailable.",
                            "HidHide non installato; mappatura virtuale opzionale non disponibile.")
                : T("Could not check HidHide.", "Impossibile controllare HidHide.");
        }
        catch (Exception)
        {
            _rawDeviceStatus.Text = T("Could not check HidHide.", "Impossibile controllare HidHide.");
        }
    }

    private async Task RestoreHidHideAsync()
    {
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = T("Restore PaRuX controller visibility changes?", "Ripristinare la visibilità dei controller modificata da PaRuX?"),
            Content = T("Only changes recorded in PaRuX's recovery journal will be reversed. This operation is refused during Gaming.",
                "Verranno annullate solo le modifiche registrate nel journal di PaRuX. Durante il Gaming l'operazione viene rifiutata."),
            PrimaryButtonText = T("Restore", "Ripristina"),
            CloseButtonText = T("Cancel", "Annulla"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            var result = await GamingOrchestratorClient.Current.RecoverHidHideAsync();
            _rawDeviceStatus.Text = result.Succeeded
                ? T("PaRuX controller visibility recovery completed.", "Ripristino della visibilità dei controller PaRuX completato.")
                : T("Recovery incomplete or refused. The journal was kept; check HidHide before using virtual input.",
                    "Ripristino incompleto o rifiutato. Journal preservato; controlla HidHide prima di usare input virtuale.");
        }
        catch (Exception)
        {
            _rawDeviceStatus.Text = T("Could not restore controllers; check HidHide manually.",
                "Impossibile ripristinare i controller; controlla HidHide manualmente.");
        }
    }

    private UIElement BuildFullMappingExpander()
    {
        _rawX.Header = "X"; _rawY.Header = "Y";
        _rawLb.Header = "LB"; _rawRb.Header = "RB";
        _rawBack.Header = T("Back", "Indietro"); _rawStart.Header = T("Start", "Start");
        _rawL3.Header = "L3"; _rawR3.Header = "R3"; _rawGuide.Header = T("Guide", "Guida");
        _rawLtButton.Header = T("LT as button", "LT come pulsante");
        _rawRtButton.Header = T("RT as button", "RT come pulsante");
        _rawInvertX.Content = T("Invert left stick X", "Inverti X levetta sinistra");
        _rawInvertRightX.Content = T("Invert right stick X", "Inverti X levetta destra");
        _rawHatTarget.Header = T("Hat switch goes to", "La croce direzionale va a");
        _rawHatTarget.Items.Add(new ComboBoxItem { Content = T("D-pad", "Croce direzionale"), Tag = PadHatTarget.Dpad });
        _rawHatTarget.Items.Add(new ComboBoxItem { Content = T("Left stick", "Levetta sinistra"), Tag = PadHatTarget.LeftStick });
        _rawHatTarget.Items.Add(new ComboBoxItem { Content = T("Right stick", "Levetta destra"), Tag = PadHatTarget.RightStick });
        _rawHatTarget.SelectedIndex = 0;
        AutomationProperties.SetAutomationId(_rawX, "GameDevices_RawMapping_X_Index");
        AutomationProperties.SetAutomationId(_rawY, "GameDevices_RawMapping_Y_Index");
        AutomationProperties.SetAutomationId(_rawLb, "GameDevices_RawMapping_LB_Index");
        AutomationProperties.SetAutomationId(_rawRb, "GameDevices_RawMapping_RB_Index");
        AutomationProperties.SetAutomationId(_rawBack, "GameDevices_RawMapping_Back_Index");
        AutomationProperties.SetAutomationId(_rawStart, "GameDevices_RawMapping_Start_Index");
        AutomationProperties.SetAutomationId(_rawL3, "GameDevices_RawMapping_L3_Index");
        AutomationProperties.SetAutomationId(_rawR3, "GameDevices_RawMapping_R3_Index");
        AutomationProperties.SetAutomationId(_rawGuide, "GameDevices_RawMapping_Guide_Index");
        AutomationProperties.SetAutomationId(_rawLtButton, "GameDevices_RawMapping_LtButton_Index");
        AutomationProperties.SetAutomationId(_rawRtButton, "GameDevices_RawMapping_RtButton_Index");
        AutomationProperties.SetAutomationId(_rawInvertX, "GameDevices_RawMapping_InvertX_CheckBox");
        AutomationProperties.SetAutomationId(_rawInvertRightX, "GameDevices_RawMapping_InvertRightX_CheckBox");
        AutomationProperties.SetAutomationId(_rawHatTarget, "GameDevices_RawMapping_HatTarget_ComboBox");
        _rawDpadX.Header = T("D-pad X axis", "Asse X croce"); _rawDpadY.Header = T("D-pad Y axis", "Asse Y croce");
        _rawInvertDpadX.Content = T("Invert D-pad X", "Inverti X croce"); _rawInvertDpadY.Content = T("Invert D-pad Y", "Inverti Y croce");
        _rawDpadUp.Header = T("D-pad up button", "Pulsante croce su"); _rawDpadDown.Header = T("D-pad down button", "Pulsante croce giù");
        _rawDpadLeft.Header = T("D-pad left button", "Pulsante croce sinistra"); _rawDpadRight.Header = T("D-pad right button", "Pulsante croce destra");
        AutomationProperties.SetAutomationId(_rawDpadX, "GameDevices_RawMapping_DpadX_Index");
        AutomationProperties.SetAutomationId(_rawDpadY, "GameDevices_RawMapping_DpadY_Index");
        AutomationProperties.SetAutomationId(_rawInvertDpadX, "GameDevices_RawMapping_InvertDpadX_CheckBox");
        AutomationProperties.SetAutomationId(_rawInvertDpadY, "GameDevices_RawMapping_InvertDpadY_CheckBox");
        AutomationProperties.SetAutomationId(_rawDpadUp, "GameDevices_RawMapping_DpadUp_Index");
        AutomationProperties.SetAutomationId(_rawDpadDown, "GameDevices_RawMapping_DpadDown_Index");
        AutomationProperties.SetAutomationId(_rawDpadLeft, "GameDevices_RawMapping_DpadLeft_Index");
        AutomationProperties.SetAutomationId(_rawDpadRight, "GameDevices_RawMapping_DpadRight_Index");
        var rowD = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (UIElement n in new UIElement[] { _rawDpadX, _rawDpadY, _rawInvertDpadX, _rawInvertDpadY }) rowD.Children.Add(n);
        var rowE = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (NumberBox n in new[] { _rawDpadUp, _rawDpadDown, _rawDpadLeft, _rawDpadRight }) rowE.Children.Add(n);

        var rowA = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (NumberBox n in new[] { _rawX, _rawY, _rawLb, _rawRb }) rowA.Children.Add(n);
        var rowB = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (NumberBox n in new[] { _rawBack, _rawStart, _rawL3, _rawR3, _rawGuide }) rowB.Children.Add(n);
        var rowC = new WrapRowPanel { ColumnSpacing = 8, RowSpacing = 8 };
        rowC.Children.Add(_rawLtButton);
        rowC.Children.Add(_rawRtButton);
        rowC.Children.Add(_rawHatTarget);
        rowC.Children.Add(_rawInvertX);
        rowC.Children.Add(_rawInvertRightX);
        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = T("Physical button numbers from \"Read once\". -1 leaves a control unmapped. Two Xbox buttons cannot share one physical button.",
                     "Numeri dei pulsanti fisici da \"Leggi una volta\". -1 lascia il controllo non mappato. Due pulsanti Xbox non possono usare lo stesso pulsante fisico."),
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(rowA);
        body.Children.Add(rowB);
        body.Children.Add(rowC);
        body.Children.Add(rowD);
        body.Children.Add(rowE);
        var expander = new Expander
        {
            Header = T("All buttons, triggers and hat (advanced)", "Tutti i pulsanti, grilletti e croce (avanzato)"),
            Content = body,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        AutomationProperties.SetAutomationId(expander, "GameDevices_RawMapping_Full_Expander");
        return expander;
    }

    private void OnRawEditorSelectionChanged(ControllerMappingWizard wizard, ControllerLiveView liveView, ToggleSwitch liveToggle, bool append)
    {
        _hideConsentDeviceId = null;
        _hideConsent.IsChecked = false;
        bool retired = wizard.StopForSelectionChange();
        bool liveUnavailable = false;
        if (liveToggle.IsOn && !liveView.Start(SelectedDeviceId))
        {
            // The existing toggle handler stops/collapses the old live view.
            liveToggle.IsOn = false;
            liveUnavailable = true;
        }

        string notice = retired
            ? T("Controller selection changed. Guided mapping stopped. The boxes still contain the previous edits; check them for the selected controller before saving.",
                "La selezione del controller è cambiata. Mappatura guidata interrotta. Le caselle contengono ancora le modifiche precedenti: controllale per il controller selezionato prima di salvare.")
            : "";
        if (liveUnavailable)
            notice += (retired ? " " : "") + T("Live view is off: the selected controller could not be opened.",
                "Vista dal vivo disattivata: impossibile aprire il controller selezionato.");
        if (notice.Length > 0) _rawDeviceStatus.Text = append ? _rawDeviceStatus.Text + " " + notice : notice;
    }

    private UIElement BuildGameProfileRow()
    {
        var panel = new StackPanel { Spacing = 8, Margin = new Thickness(0, 8, 0, 0) };
        var guidance = new TextBlock
        {
            Text = ManualGamePadProfilePicker.Help(Italian),
            TextWrapping = TextWrapping.Wrap
        };
        AutomationProperties.SetAutomationId(guidance, "GameDevices_GameProfile_Guidance_Text");
        panel.Children.Add(guidance);
        _gameChoice.Header = T("Saved library entry", "Voce salvata in libreria");
        AutomationProperties.SetAutomationId(_gameChoice, "GameDevices_GameProfile_Game_ComboBox");
        var load = MakeButton(T("List library entries", "Elenca voci della libreria"), "GameDevices_GameProfile_ListGames_Button", LoadGameChoicesAsync);
        var loadProfile = MakeButton(T("Load profile", "Carica profilo"), "GameDevices_GameProfile_Load_Button", LoadGameProfileAsync);
        var saveProfile = MakeButton(T("Save profile", "Salva profilo"), "GameDevices_GameProfile_Save_Button", SaveGameProfileAsync);
        var deleteProfile = MakeButton(T("Delete profile", "Elimina profilo"), "GameDevices_GameProfile_Delete_Button", DeleteGameProfileAsync);
        var row = new WrapRowPanel { ColumnSpacing = 8, RowSpacing = 8 };
        row.Children.Add(load);
        row.Children.Add(_gameChoice);
        row.Children.Add(loadProfile);
        row.Children.Add(saveProfile);
        row.Children.Add(deleteProfile);
        panel.Children.Add(row);
        AddGameFeelControls(panel);
        return panel;
    }

    private async Task LoadGameChoicesAsync()
    {
        RetireGameFeelReview();
        _gameFeelChoicesCurrent = false;
        try
        {
            var games = await GamingOrchestratorClient.Current.ListManualGamesAsync();
            if (!games.Succeeded || games.Value is not { } entries)
            {
                _rawDeviceStatus.Text = ManualGamePadProfilePicker.ListStatus(false, 0, Italian);
                return;
            }

            // Preserve explicit/manual mappings for applications and older entries, too.
            var choices = entries.ToList();
            int selection = ManualGamePadProfilePicker.SelectionIndex(choices, SelectedGameId);
            _gameChoice.Items.Clear();
            _gameChoice.Items.Add(new ComboBoxItem { Content = T("(none — controller mapping)", "(nessuno — mappatura del controller)"), Tag = null });
            foreach (var entry in choices)
                _gameChoice.Items.Add(new ComboBoxItem { Content = ManualGamePadProfilePicker.ChoiceLabel(entry, Italian), Tag = entry.Id });
            _gameChoice.SelectedIndex = selection;
            _gameFeelChoicesCurrent = true;
            _rawDeviceStatus.Text = ManualGamePadProfilePicker.ListStatus(true, choices.Count, Italian);
        }
        catch (Exception)
        {
            _rawDeviceStatus.Text = ManualGamePadProfilePicker.ListStatus(false, 0, Italian);
        }
    }

    private readonly TextBlock _driverlessStatus = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
    private readonly TextBlock _shimStatus = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };
    private readonly TextBox _shimFolder = new() { PlaceholderText = @"C:\Games\My Game" };

    /// <summary>
    /// The driverless way (what HidHide plus ViGEmBus plus XOutput do together, for games that read XInput): PaRuX publishes the
    /// pad, and a small shim placed in that one game's folder hands it to the game as an Xbox pad. No driver, nothing system-wide.
    /// </summary>
    private void BuildDriverlessSection()
    {
        Children.Add(new TextBlock
        {
            Text = T("Xbox pad without a driver", "Pad Xbox senza driver"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 0),
        });
        Children.Add(new TextBlock
        {
            Text = T("Makes your controller look like an Xbox pad to games that use XInput, with no driver to install. Two steps: put the PaRuX file next to the game, then start the pad. Games that read DirectInput or raw HID are not covered, and games with an anti-cheat are refused because anti-cheat treats the file as tampering.",
                     "Fa apparire il tuo controller come un pad Xbox ai giochi che usano XInput, senza installare driver. Due passi: metti il file di PaRuX accanto al gioco, poi avvia il pad. I giochi che usano DirectInput o HID grezzo non sono coperti e i giochi con anti-cheat vengono rifiutati, perché l'anti-cheat considera il file una manomissione."),
            TextWrapping = TextWrapping.Wrap,
        });

        AutomationProperties.SetAutomationId(_shimFolder, "GameDevices_Shim_Folder_TextBox");
        var browse = MakeButton(T("Choose the game folder…", "Scegli la cartella del gioco…"), "GameDevices_Shim_Browse_Button", async () =>
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FolderPicker();
                picker.FileTypeFilter.Add("*");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(App.MainWin));
                var folder = await picker.PickSingleFolderAsync();
                if (folder is not null) _shimFolder.Text = folder.Path;
            }
            catch (Exception) { _shimStatus.Text = T("Folder selection is unavailable.", "Selezione cartella non disponibile."); }
        });
        var install = MakeButton(T("Put the file next to this game", "Metti il file accanto a questo gioco"), "GameDevices_Shim_Install_Button", async () =>
        {
            try
            {
                XInputShimResult r = await OwnerRecordsClient.Current.InstallXInputShimAsync(_shimFolder.Text.Trim(), CancellationToken.None);
                _shimStatus.Text = r.Message;
            }
            catch (Exception ex) { _shimStatus.Text = ex.Message; }
        });
        var remove = MakeButton(T("Remove it from this game", "Rimuovilo da questo gioco"), "GameDevices_Shim_Remove_Button", async () =>
        {
            try
            {
                XInputShimResult r = await OwnerRecordsClient.Current.UninstallXInputShimAsync(_shimFolder.Text.Trim(), CancellationToken.None);
                _shimStatus.Text = r.Message;
            }
            catch (Exception ex) { _shimStatus.Text = ex.Message; }
        });
        AutomationProperties.SetAutomationId(_shimStatus, "GameDevices_Shim_Status_Text");
        AutomationProperties.SetLiveSetting(_shimStatus, AutomationLiveSetting.Polite);
        var folderRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _shimFolder.MinWidth = 320;
        folderRow.Children.Add(_shimFolder);
        folderRow.Children.Add(browse);
        Children.Add(folderRow);
        var fileRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        fileRow.Children.Add(install);
        fileRow.Children.Add(remove);
        Children.Add(fileRow);
        Children.Add(_shimStatus);

        var start = MakeButton(T("Start the Xbox pad", "Avvia il pad Xbox"), "GameDevices_Driverless_Start_Button", () =>
        {
            if (SelectedDeviceId is not { } id)
            {
                _driverlessStatus.Text = T("Choose a controller first (Find controllers above).", "Scegli prima un controller (Trova controller qui sopra).");
                return Task.CompletedTask;
            }
            var resolved = VirtualPadActivationController.Current.Profiles.Resolve(id, SelectedGameId);
            if (resolved.Mapping is null)
            {
                _driverlessStatus.Text = T("Save a mapping for this controller first (Guided mapping, then Save mapping).", "Salva prima una mappatura per questo controller (Mappatura guidata, poi Salva mappatura).");
                return Task.CompletedTask;
            }
            var status = XInputShimBridge.Current.Start(id, resolved.Mapping);
            _driverlessStatus.Text = status.Running
                ? T("The Xbox pad is on. Games that have the PaRuX file see this controller as an Xbox pad.", "Il pad Xbox è attivo. I giochi che hanno il file di PaRuX vedono questo controller come un pad Xbox.")
                    + (XInputShimBridge.Current.PadHasRumble
                        ? T(" Game vibration is passed to the controller.", " La vibrazione del gioco viene inviata al controller.")
                        : T(" This controller reports no vibration motor, so game vibration is ignored.", " Questo controller non dichiara un motore di vibrazione, quindi la vibrazione del gioco viene ignorata."))
                : status.Message;
            return Task.CompletedTask;
        });
        var stop = MakeButton(T("Stop the Xbox pad", "Ferma il pad Xbox"), "GameDevices_Driverless_Stop_Button", async () =>
        {
            var status = await XInputShimBridge.Current.StopAsync();
            _driverlessStatus.Text = status.Running ? status.Message : T("The Xbox pad is off. Games see Windows' own controllers again.", "Il pad Xbox è spento. I giochi tornano a vedere i controller di Windows.");
        });
        AutomationProperties.SetAutomationId(_driverlessStatus, "GameDevices_Driverless_Status_Text");
        AutomationProperties.SetLiveSetting(_driverlessStatus, AutomationLiveSetting.Polite);
        _driverlessStatus.Text = T("The Xbox pad is off.", "Il pad Xbox è spento.");
        var padRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        padRow.Children.Add(start);
        padRow.Children.Add(stop);
        Children.Add(padRow);
        Children.Add(_driverlessStatus);
    }

    private string? SelectedGameId => (_gameChoice.SelectedItem as ComboBoxItem)?.Tag as string;
    private string? SelectedDeviceId => (_rawDevices.SelectedItem as ComboBoxItem)?.Tag as string;

    private Task LoadGameProfileAsync()
    {
        if (!CanReviewManualMapping(_rawDeviceStatus)) return Task.CompletedTask;
        if (SelectedDeviceId is not { } device || SelectedGameId is not { } game)
        {
            _rawDeviceStatus.Text = T("Select a controller and a game first.", "Seleziona prima un controller e un gioco.");
            return Task.CompletedTask;
        }
        ResolvedPadMapping resolved = VirtualPadActivationController.Current.Profiles.Resolve(device, game);
        if (resolved.Error is not null)
            _rawDeviceStatus.Text = T("A saved mapping could not be read. The editor and saved files were left unchanged.",
                "Impossibile leggere una mappatura salvata. L’editor e i file salvati non sono stati modificati.");
        else if (resolved.Mapping is not { } loaded)
            _rawDeviceStatus.Text = T("No game profile or controller mapping is saved. The editor was left unchanged.",
                "Nessun profilo di gioco o mappatura del controller salvati. L’editor non è stato modificato.");
        else if (!CanShowStoredRawMapping(loaded))
            ReportUnrepresentableRawMapping();
        else
        {
            ApplyRawMapping(loaded);
            _rawDeviceStatus.Text = resolved.Source == PadMappingSource.DeviceMapping
                ? T("This game has no override. The saved controller mapping was loaded into the editor; forwarding did not change.",
                    "Questo gioco non ha un profilo specifico. La mappatura salvata del controller è stata caricata nell’editor; l’inoltro non è cambiato.")
                : T("Game profile loaded. No virtual controller was started.",
                    "Profilo del gioco caricato. Nessun controller virtuale è stato avviato.");
        }
        return Task.CompletedTask;
    }

    private Task SaveGameProfileAsync()
    {
        if (!CanReviewManualMapping(_rawDeviceStatus)) return Task.CompletedTask;
        if (SelectedDeviceId is not { } device || SelectedGameId is not { } game)
        {
            _rawDeviceStatus.Text = T("Select a controller and a game first.", "Seleziona prima un controller e un gioco.");
            return Task.CompletedTask;
        }
        PadMapping? mapping = BuildRawMapping(out string? problem);
        if (mapping is null) { _rawDeviceStatus.Text = problem; return Task.CompletedTask; }
        var profiles = VirtualPadActivationController.Current.Profiles;
        var result = RawMappingWizardModel.SaveWithoutFlatteningStoredButtons(
            () => (profiles.Load(game, device, out string? error), error),
            ButtonBoxes.Select(box => box.Bit), () => profiles.Save(game, device, mapping, out _));
        if (result == RawMappingWizardModel.StoredEditResult.Unrepresentable)
        {
            ReportUnrepresentableRawMapping();
            return Task.CompletedTask;
        }
        _rawDeviceStatus.Text = result == RawMappingWizardModel.StoredEditResult.Saved
            ? T("Profile saved locally. Saving does not start forwarding or change the current mapping.",
                "Profilo salvato in locale. Il salvataggio non avvia l’inoltro e non cambia la mappatura attiva.")
            : T("Invalid mapping or the saved file is damaged; nothing was overwritten.",
                "Mappatura non valida o file danneggiato; nessun dato è stato sovrascritto.");
        return Task.CompletedTask;
    }

    private Task DeleteGameProfileAsync()
    {
        if (SelectedDeviceId is not { } device || SelectedGameId is not { } game)
        {
            _rawDeviceStatus.Text = T("Select a controller and a game first.", "Seleziona prima un controller e un gioco.");
            return Task.CompletedTask;
        }
        _rawDeviceStatus.Text = VirtualPadActivationController.Current.Profiles.Delete(game, device)
            ? T("Game profile removed; the game uses the controller mapping.", "Profilo del gioco rimosso; il gioco usa la mappatura del controller.")
            : T("The game profile could not be removed.", "Impossibile rimuovere il profilo del gioco.");
        return Task.CompletedTask;
    }

    // The guided pass owns the editable draft while taking samples. A
    // second load or a save would otherwise race a later detected control
    // and replace or persist a draft the owner has not finished reviewing.
    private bool CanReviewManualMapping(TextBlock status)
    {
        if (_rawMappingWizard?.IsRunning != true) return true;
        status.Text = T("Finish guided mapping or press Stop, then review the values before loading or saving a mapping.",
            "Completa la mappatura guidata o premi Interrompi, poi controlla i valori prima di caricare o salvare una mappatura.");
        return false;
    }

    private Task LoadRawMappingAsync()
    {
        if (!CanReviewManualMapping(_rawDeviceStatus)) return Task.CompletedTask;
        if (SelectedDeviceId is not { } id)
        {
            _rawDeviceStatus.Text = T("Select a physical controller first.", "Seleziona prima un controller fisico.");
            return Task.CompletedTask;
        }
        var loaded = new RawPadMappingStore().Load(id, out string? error);
        if (error is not null)
        {
            _rawDeviceStatus.Text = T("The saved mapping could not be loaded; its file was preserved.",
                "Impossibile caricare la mappatura; il file originale è stato preservato.");
            return Task.CompletedTask;
        }
        if (loaded is null)
        {
            _rawDeviceStatus.Text = T("No mapping has been saved for this controller.",
                "Nessuna mappatura salvata per questo controller.");
            return Task.CompletedTask;
        }
        if (!CanShowStoredRawMapping(loaded))
        {
            ReportUnrepresentableRawMapping();
            return Task.CompletedTask;
        }
        ApplyRawMapping(loaded);
        _rawDeviceStatus.Text = T("Mapping loaded. No virtual controller was started.",
            "Mappatura caricata. Nessun controller virtuale è stato avviato.");
        return Task.CompletedTask;
    }

    /// <summary>Applies one pure-model change on top of the mapping the boxes currently describe (conflicts are tolerated while the wizard runs).</summary>
    private int ApplyDetected(Action<PadMapping> change)
    {
        PadMapping mapping = BuildRawMapping(out _, lenient: true) ?? new PadMapping();
        change(mapping);
        ApplyRawMapping(mapping);
        return 0;
    }

    private MappingStep DpadStep(RawMappingDpadVisit visit, DpadDirection direction, string english, string italian) =>
        new(english, italian, null, false)
        {
            Control = WizardControl.Dpad,
            RequestedDpadDirection = direction,
            // A hat answers all four directions at once: the remaining steps of the D-pad are skipped.
            OnDetected = d =>
            {
                bool all = false;
                ApplyDetected(m => all = visit.Apply(m, direction, d));
                return all ? 3 - DpadIndexOf(direction) : 0;
            }
        };

    private static int DpadIndexOf(DpadDirection d) => d switch { DpadDirection.Up => 0, DpadDirection.Down => 1, DpadDirection.Left => 2, _ => 3 };

    private int FillGuidedVerticalInversion(bool left, bool invert)
    {
        if (left) _rawInvertY.IsChecked = invert;
        else _rawInvertRightY.IsChecked = invert;
        return 0;
    }

    private bool CanShowStoredRawMapping(PadMapping mapping) =>
        RawMappingWizardModel.CanRepresentStoredButtons(mapping, ButtonBoxes.Select(box => box.Bit));

    private void ReportUnrepresentableRawMapping() =>
        _rawDeviceStatus.Text = T(
            "This saved mapping has button bindings the editor cannot show. The editor, saved file and forwarding were left unchanged.",
            "Questa mappatura salvata contiene associazioni che l’editor non può mostrare. Editor, file salvato e inoltro non sono stati modificati.");

    private void ApplyRawMapping(PadMapping loaded)
    {
        foreach (var (box, bit) in ButtonBoxes)
        {
            var hit = loaded.Buttons.Where(x => x.Value == bit).Select(x => (int?)x.Key).FirstOrDefault();
            box.Value = hit ?? -1;
        }
        _rawLx.Value = loaded.LeftXAxis ?? -1;
        _rawLy.Value = loaded.LeftYAxis ?? -1;
        _rawRx.Value = loaded.RightXAxis ?? -1;
        _rawRy.Value = loaded.RightYAxis ?? -1;
        _rawLt.Value = loaded.LeftTriggerAxis ?? -1;
        _rawRt.Value = loaded.RightTriggerAxis ?? -1;
        _rawLtButton.Value = loaded.LeftTriggerButton ?? -1;
        _rawRtButton.Value = loaded.RightTriggerButton ?? -1;
        _rawDpadX.Value = loaded.DpadXAxis ?? -1;
        _rawDpadY.Value = loaded.DpadYAxis ?? -1;
        _rawInvertDpadX.IsChecked = loaded.InvertDpadX;
        _rawInvertDpadY.IsChecked = loaded.InvertDpadY;
        _triggerSigned = loaded.TriggerAxisIsSigned;
        _leftTriggerRange = (loaded.LeftTriggerAxis, loaded.LeftTriggerAxisIsSigned, loaded.InvertLeftTriggerAxis);
        _rightTriggerRange = (loaded.RightTriggerAxis, loaded.RightTriggerAxisIsSigned, loaded.InvertRightTriggerAxis);
        _rawDeadzone.Value = loaded.StickDeadzone;
        _rawInvertY.IsChecked = loaded.InvertLeftY;
        _rawInvertRightY.IsChecked = loaded.InvertRightY;
        _rawInvertX.IsChecked = loaded.InvertLeftX;
        _rawInvertRightX.IsChecked = loaded.InvertRightX;
        _rawDpad.IsChecked = loaded.HatIsDpad;
        int target = Math.Clamp((int)loaded.HatTarget, 0, _rawHatTarget.Items.Count - 1);
        _rawHatTarget.SelectedIndex = target;
    }

    /// <summary>Reads every mapping control. Returns null with a user-readable reason when the entries conflict.</summary>
    private PadMapping? BuildRawMapping(out string? problem, bool lenient = false)
    {
        problem = null;
        int? leftTriggerAxis = SelectedIndex(_rawLt);
        int? rightTriggerAxis = SelectedIndex(_rawRt);
        var mapping = new PadMapping
        {
            LeftXAxis = SelectedIndex(_rawLx), LeftYAxis = SelectedIndex(_rawLy),
            RightXAxis = SelectedIndex(_rawRx), RightYAxis = SelectedIndex(_rawRy),
            LeftTriggerAxis = leftTriggerAxis, RightTriggerAxis = rightTriggerAxis,
            LeftTriggerButton = SelectedIndex(_rawLtButton), RightTriggerButton = SelectedIndex(_rawRtButton),
            TriggerAxisIsSigned = _triggerSigned,
            LeftTriggerAxisIsSigned = leftTriggerAxis.HasValue && leftTriggerAxis == _leftTriggerRange.Axis ? _leftTriggerRange.Signed : null,
            InvertLeftTriggerAxis = leftTriggerAxis.HasValue && leftTriggerAxis == _leftTriggerRange.Axis && _leftTriggerRange.Inverted,
            RightTriggerAxisIsSigned = rightTriggerAxis.HasValue && rightTriggerAxis == _rightTriggerRange.Axis ? _rightTriggerRange.Signed : null,
            InvertRightTriggerAxis = rightTriggerAxis.HasValue && rightTriggerAxis == _rightTriggerRange.Axis && _rightTriggerRange.Inverted,
            DpadXAxis = SelectedIndex(_rawDpadX), DpadYAxis = SelectedIndex(_rawDpadY),
            InvertDpadX = _rawInvertDpadX.IsChecked == true, InvertDpadY = _rawInvertDpadY.IsChecked == true,
            InvertLeftY = _rawInvertY.IsChecked == true,
            InvertRightY = _rawInvertRightY.IsChecked == true,
            InvertLeftX = _rawInvertX.IsChecked == true,
            InvertRightX = _rawInvertRightX.IsChecked == true,
            HatIsDpad = _rawDpad.IsChecked == true,
            HatTarget = (_rawHatTarget.SelectedItem as ComboBoxItem)?.Tag is PadHatTarget t ? t : PadHatTarget.Dpad,
            StickDeadzone = double.IsNaN(_rawDeadzone.Value) ? double.NaN : _rawDeadzone.Value
        };
        var used = new HashSet<int>();
        foreach (var (box, bit) in ButtonBoxes)
        {
            if (SelectedIndex(box) is not { } index) continue;
            if (!used.Add(index) && !lenient)
            {
                problem = T("Two Xbox buttons cannot use the same physical button.", "Due pulsanti Xbox non possono usare lo stesso pulsante fisico.");
                return null;
            }
            mapping.Buttons[index] = bit;
        }
        if (!lenient && mapping.Validate() is not null)
        {
            problem = T("Invalid mapping values.", "Valori di mappatura non validi.");
            return null;
        }
        return mapping;
    }

    private Task SaveRawMappingAsync()
    {
        if (!CanReviewManualMapping(_rawDeviceStatus)) return Task.CompletedTask;
        if (SelectedDeviceId is not { } id)
        {
            _rawDeviceStatus.Text = T("Select a physical controller first.", "Seleziona prima un controller fisico.");
            return Task.CompletedTask;
        }
        PadMapping? mapping = BuildRawMapping(out string? problem);
        if (mapping is null) { _rawDeviceStatus.Text = problem; return Task.CompletedTask; }
        var store = new RawPadMappingStore();
        string? saveError = null;
        var result = RawMappingWizardModel.SaveWithoutFlatteningStoredButtons(
            () => (store.Load(id, out saveError), saveError),
            ButtonBoxes.Select(box => box.Bit), () => store.Save(id, mapping, out saveError));
        if (result == RawMappingWizardModel.StoredEditResult.Unrepresentable)
        {
            ReportUnrepresentableRawMapping();
            return Task.CompletedTask;
        }
        _rawDeviceStatus.Text = result == RawMappingWizardModel.StoredEditResult.Saved
            ? T("Mapping saved locally. Virtual forwarding is still off.", "Mappatura salvata in locale. L'inoltro virtuale resta disattivato.")
            : T("Invalid mapping or saved file is damaged; nothing was overwritten.",
                "Mappatura non valida o file danneggiato; nessun dato è stato sovrascritto.")
              + (string.IsNullOrWhiteSpace(saveError) ? string.Empty : " (" + saveError + ")");
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------------- guided virtual-controller activation

    private void BuildGuidedSection()
    {
        Children.Add(new TextBlock
        {
            Text = T("Guided virtual controller (optional)", "Controller virtuale guidato (opzionale)"),
            FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 0)
        });
        Children.Add(new TextBlock
        {
            Text = T("For pads Windows games do not understand. Every step is yours to take: PaRuX never installs a driver, never hides a controller without your consent, and never starts by itself. Only the ViGEmBus driver is required; HidHide is optional. Experimental: not yet verified with a physical pad.",
                     "Per controller che i giochi Windows non riconoscono. Ogni passo è tuo: PaRuX non installa mai un driver, non nasconde un controller senza il tuo consenso e non parte da solo. Serve solo il driver ViGEmBus; HidHide è facoltativo. Sperimentale: non ancora verificato con un controller fisico."),
            TextWrapping = TextWrapping.Wrap
        });

        // 1. Detect the pad (uses the controller list above).
        var detect = MakeButton(T("1. Find controllers", "1. Trova controller"),
            "GameDevices_Guided_Detect_Button", () => DetectControllersAsync(guided: true));
        AddGuidedRow(detect, _stepDevice, "GameDevices_Guided_Step1_Text");
        var setup = MakeButton(T("Set up forwarding for this pad", "Configura l'inoltro per questo pad"),
            "GameDevices_Guided_Setup_Button", SetUpForwardingForSelectedAsync);
        Children.Add(setup);

        // 2. Virtual driver: detect only; if absent, explain and link, never install.
        var driver = MakeButton(T("2. Check virtual driver", "2. Verifica driver virtuale"), "GameDevices_Guided_Driver_Button", () =>
        {
            CheckDriverStep();
            return Task.CompletedTask;
        });
        _driverLink.Content = T("Official ViGEmBus project page", "Pagina ufficiale del progetto ViGEmBus");
        _driverLink.NavigateUri = new Uri("https://github.com/nefarius/ViGEmBus");
        AutomationProperties.SetAutomationId(_driverLink, "GameDevices_Guided_DriverLink");
        AddGuidedRow(driver, _stepDriver, "GameDevices_Guided_Step2_Text");
        Children.Add(_driverLink);

        // 3. Optional HidHide isolation with explicit consent.
        var hidHide = MakeButton(T("3. Check HidHide (optional)", "3. Verifica HidHide (facoltativo)"), "GameDevices_Guided_HidHide_Button", CheckHidHideForGuidedAsync);
        _hidHideLink.Content = T("Official HidHide project page", "Pagina ufficiale del progetto HidHide");
        _hidHideLink.NavigateUri = new Uri("https://github.com/nefarius/HidHide");
        AutomationProperties.SetAutomationId(_hidHideLink, "GameDevices_Guided_HidHideLink");
        AddGuidedRow(hidHide, _stepIsolation, "GameDevices_Guided_Step3_Text");
        Children.Add(_hidHideLink);
        _hideConsent.Content = T("Hide the physical controller from games with HidHide (recommended; recorded, and undone with \"Restore PaRuX changes\" below). Needs HidHide. Leave it off to forward without hiding anything.",
                                 "Nascondi il controller fisico ai giochi con HidHide (consigliato; registrato e annullabile con \"Ripristina modifiche PaRuX\" qui sotto). Richiede HidHide. Lascialo spento per inoltrare senza nascondere nulla.");
        AutomationProperties.SetAutomationId(_hideConsent, "GameDevices_Guided_HideConsent_CheckBox");
        _hideConsent.Checked += (_, _) =>
        {
            _hideConsentDeviceId = SelectedDeviceId;
            if (_hideConsentDeviceId is null) _hideConsent.IsChecked = false;
            UpdateNoHideWarning();
        };
        _hideConsent.Unchecked += (_, _) =>
        {
            _hideConsentDeviceId = null;
            UpdateNoHideWarning();
        };
        Children.Add(_hideConsent);
        _noHideWarning.Text = NoHideWarningText();
        AutomationProperties.SetAutomationId(_noHideWarning, "GameDevices_Guided_NoHideWarning_Text");
        AutomationProperties.SetLiveSetting(_noHideWarning, AutomationLiveSetting.Polite);
        Children.Add(_noHideWarning);

        // 4. Start / stop / re-arm.
        _startForwarding = MakeGuidedButton(T("4. Start forwarding", "4. Avvia inoltro"), "GameDevices_Guided_Start_Button",
            GuidedControl.Start, StartForwardingAsync);
        _stopForwarding = MakeGuidedButton(T("Stop forwarding", "Ferma inoltro"), "GameDevices_Guided_Stop_Button",
            GuidedControl.Stop, StopForwardingAsync);
        _rearmForwarding = MakeGuidedButton(T("Re-arm after reconnect", "Riarma dopo la riconnessione"), "GameDevices_Guided_Rearm_Button",
            GuidedControl.Rearm, RearmForwardingAsync);
        _stopForwarding.IsEnabled = false;
        _rearmForwarding.Visibility = Visibility.Collapsed;
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        controls.Children.Add(_startForwarding);
        controls.Children.Add(_stopForwarding);
        controls.Children.Add(_rearmForwarding);
        Children.Add(controls);

        // 5. Test input.
        var test = MakeButton(T("5. Test input", "5. Prova input"), "GameDevices_Guided_Test_Button", TestInputAsync);
        AddGuidedRow(test, _stepTest, "GameDevices_Guided_Step5_Text");

        AutomationProperties.SetAutomationId(_guidedStatus, "GameDevices_Guided_Status_Text");
        AutomationProperties.SetLiveSetting(_guidedStatus, AutomationLiveSetting.Polite);
        _guidedStatus.Text = T("Not active.", "Non attivo.");
        Children.Add(_guidedStatus);
    }

    private Button MakeGuidedButton(string text, string id, GuidedControl control, Func<Task> action)
    {
        var button = new Button { Content = text, MinHeight = 36 };
        AutomationProperties.SetAutomationId(button, id);
        button.Click += async (_, _) => await RunGuidedControlAsync(control, action);
        return button;
    }

    private async Task RunGuidedControlAsync(GuidedControl control, Func<Task> action)
    {
        VirtualPadServiceStatus status = VirtualPadActivationController.Current.Service.Status;
        if (!GuidedControlAvailable(control, status))
        {
            UpdateGuidedControls(status);
            return;
        }
        _guidedControlsInFlight.Add(control);
        try
        {
            RefreshGuidedControls();
            await action();
        }
        finally
        {
            _guidedControlsInFlight.Remove(control);
            // Do not unconditionally enable a button: its action or an
            // intervening reconnect can have changed the forwarding phase.
            RefreshGuidedControls();
        }
    }

    private void RefreshGuidedControls() => UpdateGuidedControls(VirtualPadActivationController.Current.Service.Status);

    private bool GuidedControlAvailable(GuidedControl control, VirtualPadServiceStatus status)
    {
        if (_guidedControlsInFlight.Contains(control)) return false;
        return control switch
        {
            GuidedControl.Start => status.Phase is not (VirtualPadPhase.Running or VirtualPadPhase.Starting),
            GuidedControl.Stop => status.Phase is VirtualPadPhase.Running or VirtualPadPhase.Starting or VirtualPadPhase.PausedRemoved,
            GuidedControl.Rearm => status.CanRearm,
            _ => false
        };
    }

    private void UpdateGuidedControls(VirtualPadServiceStatus status)
    {
        if (_startForwarding is not null)
            _startForwarding.IsEnabled = GuidedControlAvailable(GuidedControl.Start, status);
        if (_stopForwarding is not null)
            _stopForwarding.IsEnabled = GuidedControlAvailable(GuidedControl.Stop, status);
        if (_rearmForwarding is not null)
        {
            _rearmForwarding.Visibility = status.CanRearm ? Visibility.Visible : Visibility.Collapsed;
            _rearmForwarding.IsEnabled = GuidedControlAvailable(GuidedControl.Rearm, status);
        }
    }

    private void AddGuidedRow(Button button, TextBlock text, string textId)
    {
        AutomationProperties.SetAutomationId(text, textId);
        AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Polite);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        row.Children.Add(button);
        Children.Add(row);
        Children.Add(text);
    }

    private void CheckDriverStep()
    {
        var (present, _) = VirtualPadActivationController.ProbeDriver();
        _driverLink.Visibility = present ? Visibility.Collapsed : Visibility.Visible;
        _stepDriver.Text = present
            ? T("The virtual controller driver (ViGEmBus) is installed.", "Il driver del controller virtuale (ViGEmBus) è installato.")
            : T("The virtual controller driver (ViGEmBus) was not found. It is the only driver forwarding needs. It is a separate driver from its official project: PaRuX will not install it. Download and install it yourself, then check again.",
                "Il driver del controller virtuale (ViGEmBus) non è stato trovato. È l'unico driver che serve all'inoltro. È un driver separato del suo progetto ufficiale: PaRuX non lo installa. Scaricalo e installalo tu, poi ricontrolla.");
    }

    private async Task CheckHidHideForGuidedAsync()
    {
        try
        {
            var status = await GamingOrchestratorClient.Current.GetHidHideStatusAsync();
            if (!status.Succeeded || status.Value is not { } value)
            {
                _stepIsolation.Text = T("Could not check HidHide.", "Impossibile controllare HidHide.");
                return;
            }
            _hidHideLink.Visibility = value.Available ? Visibility.Collapsed : Visibility.Visible;
            _stepIsolation.Text = value.RecoveryRequired
                ? T("A previous PaRuX hiding has not been restored yet. Use \"Restore PaRuX changes\" below first.",
                    "Un precedente nascondimento di PaRuX non è stato ancora ripristinato. Usa prima \"Ripristina modifiche PaRuX\" qui sotto.")
                : value.Available
                    ? T("HidHide is installed. PaRuX will only hide this controller after proving which device it is, and only with your consent.",
                        "HidHide è installato. PaRuX nasconderà questo controller solo dopo aver dimostrato quale dispositivo è, e solo con il tuo consenso.")
                    : T("HidHide is not installed. It is a separate, optional driver from its official project; PaRuX will not install it. Hiding is optional: forwarding works without it, but some games may see both the physical and the virtual pad.",
                        "HidHide non è installato. È un driver separato e opzionale del suo progetto ufficiale; PaRuX non lo installa. Il nascondimento è facoltativo: l'inoltro funziona anche senza, ma alcuni giochi potrebbero vedere sia il pad fisico sia quello virtuale.");
        }
        catch (Exception)
        {
            _stepIsolation.Text = T("Could not check HidHide.", "Impossibile controllare HidHide.");
        }
    }

    private RawGamepadDeviceInfo? SelectedDeviceInfo()
    {
        if (SelectedDeviceId is not { } id) return null;
        var exact = WindowsRawGamepadSource.ListDevices().Where(d => string.Equals(d.Id, id, StringComparison.Ordinal)).Take(2).ToArray();
        return exact is [var only] ? only : null;
    }

    private async Task StartForwardingAsync()
    {
        if (SelectedDeviceInfo() is not { } device)
        {
            _guidedStatus.Text = T("Choose an available controller first (step 1).", "Scegli prima un controller disponibile (passo 1).");
            return;
        }
        // Forwarding only needs the ViGEmBus driver. Say precisely what is missing and reuse the existing guided step (no downloads here).
        var (driverPresent, _) = VirtualPadActivationController.ProbeDriver();
        if (!driverPresent)
        {
            CheckDriverStep();
            _guidedStatus.Text = T("Forwarding cannot start: the virtual controller driver (ViGEmBus) is not installed. Step 2 above explains how to get it from its official project page. HidHide is not required.",
                                   "L'inoltro non può partire: il driver del controller virtuale (ViGEmBus) non è installato. Il passo 2 qui sopra spiega come ottenerlo dalla pagina ufficiale del progetto. HidHide non è richiesto.");
            return;
        }
        bool requestedHide = _hideConsent.IsChecked == true;
        bool hide = RawMappingWizardModel.HideConsentApplies(requestedHide, _hideConsentDeviceId, device.Id);
        if (requestedHide && !hide)
        {
            _hideConsent.IsChecked = false;
            _guidedStatus.Text = T("Confirm hiding for this controller before starting forwarding.",
                "Conferma il nascondimento per questo controller prima di avviare l’inoltro.");
            return;
        }
        _guidedStatus.Text = T("Starting…", "Avvio…");
        // Hiding is only ever done with the checked consent; unchecked forwards without touching HidHide at all.
        var status = await VirtualPadActivationController.Current.StartAsync(device, hide, SelectedGameId, allowUnhidden: true);
        ShowGuided(status);
    }

    private string NoHideWarningText() => _hideConsent.IsChecked == true
        ? T("The physical controller will be hidden from games (recommended). Undo it any time with \"Restore PaRuX changes\".",
            "Il controller fisico verrà nascosto ai giochi (consigliato). Puoi annullarlo quando vuoi con \"Ripristina modifiche PaRuX\".")
        : T("Warning: with hiding off, some games may see both the physical and the virtual pad (doubled input). Turning hiding on is recommended.",
            "Attenzione: con il nascondimento spento alcuni giochi potrebbero vedere sia il pad fisico sia quello virtuale (input doppio). Si consiglia di attivarlo.");

    private void UpdateNoHideWarning() => _noHideWarning.Text = NoHideWarningText();

    private async Task StopForwardingAsync() => ShowGuided(await VirtualPadActivationController.Current.StopAsync());

    private async Task RearmForwardingAsync() => ShowGuided(await VirtualPadActivationController.Current.RearmAsync());

    private Task TestInputAsync()
    {
        if (SelectedDeviceId is not { } id || WindowsRawGamepadSource.TryOpen(id) is not { } source ||
            !source.TryRead(out var sample) || sample is null)
        {
            _stepTest.Text = T("The selected controller is not available.", "Il controller selezionato non è disponibile.");
            return Task.CompletedTask;
        }
        var resolved = VirtualPadActivationController.Current.Profiles.Resolve(id, SelectedGameId);
        if (resolved.Mapping is null)
        {
            _stepTest.Text = T("Save a mapping for this controller first.", "Salva prima una mappatura per questo controller.");
            return Task.CompletedTask;
        }
        var report = GenericPadMapper.Map(sample, resolved.Mapping);
        string phase = VirtualPadActivationController.Current.Service.Status.Phase == VirtualPadPhase.Running
            ? T("Forwarding is active: this is what the virtual pad sends.", "L'inoltro è attivo: questo è ciò che invia il pad virtuale.")
            : T("Forwarding is off: preview only, nothing is sent.", "L'inoltro è spento: solo anteprima, nulla viene inviato.");
        _stepTest.Text = $"{phase} Buttons 0x{report.Buttons:X4}, LT {report.LeftTrigger}, RT {report.RightTrigger}, " +
                         $"L({report.LeftX},{report.LeftY}) R({report.RightX},{report.RightY}). " +
                         T("Hold a button, then press Test input again.", "Tieni premuto un pulsante, poi premi di nuovo Prova input.");
        return Task.CompletedTask;
    }

    private void ShowGuided(VirtualPadServiceStatus status)
    {
        string phase = status.Phase switch
        {
            VirtualPadPhase.Running => T("Active", "Attivo"),
            VirtualPadPhase.Starting => T("Starting", "Avvio"),
            VirtualPadPhase.PausedRemoved => T("Paused (controller removed)", "In pausa (controller rimosso)"),
            VirtualPadPhase.Failed => T("Stopped", "Fermo"),
            _ => T("Off", "Spento")
        };
        string message = status.Message.Replace(VirtualPadForwardingService.UnhiddenWarning,
            " " + T("The physical pad is NOT hidden: some games may see both the physical and the virtual pad. Turning hiding on is recommended.",
                    "Il pad fisico NON è nascosto: alcuni giochi potrebbero vedere sia il pad fisico sia quello virtuale. Si consiglia di attivare il nascondimento."), StringComparison.Ordinal);
        _guidedStatus.Text = $"{phase}: {message}";
        UpdateGuidedControls(status);
        // The only periodic work: notice a worker that ended by itself (unplugged pad, lost isolation).
        if (status.Phase is VirtualPadPhase.Running or VirtualPadPhase.Starting) _guidedTimer.Start();
        else _guidedTimer.Stop();
    }

    private void RefreshGuided() => ShowGuided(VirtualPadActivationController.Current.Service.Status);

    private void ApplyToUi(GamingControllerProfile p)
    {
        _leftDeadzone.Value = p.LeftDeadzone;
        _rightDeadzone.Value = p.RightDeadzone;
        _trigger.Value = p.TriggerThreshold;
        _invertLeft.IsChecked = p.InvertLeftY;
        _invertRight.IsChecked = p.InvertRightY;
        _swapAb.IsChecked = p.ButtonRemap.TryGetValue(0x1000, out ushort b) && b == 0x2000
                            && p.ButtonRemap.TryGetValue(0x2000, out ushort a) && a == 0x1000;
    }

    private GamingControllerProfile FromUi() => new()
    {
        LeftDeadzone = (int)Math.Round(double.IsNaN(_leftDeadzone.Value) ? GamingControllerProfile.DefaultLeftDeadzone : _leftDeadzone.Value),
        RightDeadzone = (int)Math.Round(double.IsNaN(_rightDeadzone.Value) ? GamingControllerProfile.DefaultRightDeadzone : _rightDeadzone.Value),
        TriggerThreshold = (int)Math.Round(double.IsNaN(_trigger.Value) ? GamingControllerProfile.DefaultTriggerThreshold : _trigger.Value),
        InvertLeftY = _invertLeft.IsChecked == true,
        InvertRightY = _invertRight.IsChecked == true,
        ButtonRemap = _swapAb.IsChecked == true
            ? new Dictionary<ushort, ushort> { [0x1000] = 0x2000, [0x2000] = 0x1000 }
            : new Dictionary<ushort, ushort>()
    };

    private async Task LoadProfileAsync()
    {
        var result = await GamingOrchestratorClient.Current.GetControllerProfileAsync();
        if (!result.Succeeded || result.Value is null)
        {
            _controllerStatus.Text = T("The controller profile is unavailable.", "Il profilo controller non è disponibile.");
            return;
        }
        ApplyToUi(result.Value.Profile);
        _controllerStatus.Text = result.Value.LoadError is null
            ? T("Profile loaded.", "Profilo caricato.")
            : T("The saved profile was unreadable; defaults are shown and the file was not overwritten.",
                "Il profilo salvato non era leggibile; sono mostrati i valori predefiniti e il file non è stato sovrascritto.");
    }

    private async Task CalibrateAsync()
    {
        _controllerStatus.Text = T("Calibrating… keep the sticks at rest.", "Calibrazione… lascia le levette a riposo.");
        int slot = (int)Math.Clamp(double.IsNaN(_slot.Value) ? 1 : _slot.Value, 1, 4) - 1;
        var result = await GamingOrchestratorClient.Current.CalibrateControllerAsync(slot);
        if (!result.Succeeded || result.Value is null)
        {
            _controllerStatus.Text = T("No readable XInput controller in that slot, or Gaming is active.",
                                       "Nessun controller XInput leggibile in quello slot, oppure il Gaming è attivo.");
            return;
        }
        _leftDeadzone.Value = result.Value.LeftDeadzone;
        _rightDeadzone.Value = result.Value.RightDeadzone;
        _controllerStatus.Text = T("Recommended deadzones filled in. Save the profile to keep them.",
                                   "Deadzone consigliate inserite. Salva il profilo per mantenerle.");
    }

    private async Task SaveProfileAsync()
    {
        var result = await GamingOrchestratorClient.Current.SaveControllerProfileAsync(FromUi());
        _controllerStatus.Text = result.Succeeded
            ? T("Profile saved.", "Profilo salvato.")
            : T("The profile was not saved. Check the values.", "Profilo non salvato. Controlla i valori.");
    }

    private async Task ResetProfileAsync()
    {
        var result = await GamingOrchestratorClient.Current.ResetControllerProfileAsync();
        if (result.Succeeded)
        {
            ApplyToUi(GamingControllerProfile.Default);
            _controllerStatus.Text = T("Defaults restored.", "Valori predefiniti ripristinati.");
            return;
        }

        _controllerStatus.Text = T("Reset not confirmed. Reload the profile before trying again.",
            "Ripristino non confermato. Ricarica il profilo prima di riprovare.");
    }
}
