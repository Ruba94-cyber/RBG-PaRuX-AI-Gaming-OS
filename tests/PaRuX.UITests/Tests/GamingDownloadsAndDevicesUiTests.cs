using System.Net.NetworkInformation;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using PaRuX.UITests.Infrastructure;
using PaRuX.UITests.PageObjects;
using Xunit;

namespace PaRuX.UITests.Tests;

/// <summary>
/// Reachability, enabled state, accessible names and invalid-input handling of the Downloads, Save backup and
/// Devices panels of the Games workspace. Only inputs that are rejected before any consent dialog or Core call are
/// exercised: no download, network request, driver call, display change or file deletion can happen here.
/// Status texts are asserted language-neutrally (the app follows the machine UI language, EN or IT).
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class GamingDownloadsAndDevicesUiTests
{
    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI")]
    public void Downloads_panel_is_accessible_and_rejects_invalid_input_without_starting_a_transfer()
    {
        const string name = nameof(Downloads_panel_is_accessible_and_rejects_invalid_input_without_starting_a_transfer);
        WaitForPort();
        using var app = new UiTestApplication(name);
        try
        {
            OpenDownloads(app);
            var sourceKind = UiWait.ById(app.MainWindow, "GameDownloads_Kind", ControlType.ComboBox);
            var torrentStatus = UiWait.ById(app.MainWindow, "GameDownloads_TorrentEngine_Status", ControlType.Text);
            var portableInstall = UiWait.ById(app.MainWindow, "GameDownloads_AutoPortable", ControlType.CheckBox);
            var url = UiWait.ById(app.MainWindow, "GameDownloads_Url", ControlType.Edit);
            var destination = UiWait.ById(app.MainWindow, "GameDownloads_Destination", ControlType.Edit);
            var browse = UiWait.ById(app.MainWindow, "GameDownloads_Browse", ControlType.Button);
            var fileName = UiWait.ById(app.MainWindow, "GameDownloads_FileName", ControlType.Edit);
            var sha = UiWait.ById(app.MainWindow, "GameDownloads_SHA256", ControlType.Edit);
            var priority = UiWait.ById(app.MainWindow, "GameDownloads_Priority", ControlType.ComboBox);
            var speed = UiWait.ById(app.MainWindow, "GameDownloads_SpeedKiB", ControlType.Edit);
            var applySpeed = UiWait.ById(app.MainWindow, "GameDownloads_ApplySpeed", ControlType.Button);
            var start = UiWait.ById(app.MainWindow, "GameDownloads_Start", ControlType.Button);
            var refresh = UiWait.ById(app.MainWindow, "GameDownloads_Refresh", ControlType.Button);
            var status = UiWait.ById(app.MainWindow, "GameDownloads_Status", ControlType.Text);

            foreach (AutomationElement control in new[] { sourceKind, portableInstall, url, destination, browse, fileName, sha, priority, speed, applySpeed, start, refresh })
                Assert.False(string.IsNullOrWhiteSpace(control.Name));
            Assert.False(string.IsNullOrWhiteSpace(status.Name));
            Assert.False(string.IsNullOrWhiteSpace(torrentStatus.Name));
            // The .torrent picker must remain collapsed in the default HTTPS mode.
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("GameDownloads_TorrentBrowse")));
            // Auto-deployment must never be selected by default. Its executable
            // and game-title controls are deliberately collapsed until the owner
            // opts in, so no post-download code path runs after an ordinary download.
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("GameDownloads_PortableExe")));
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("GameDownloads_PortableTitle")));

            // The initial read must finish first, otherwise it could overwrite the validation message below.
            UiWait.For(() => refresh.Properties.IsEnabled.ValueOrDefault, "the downloads panel finished its initial read");
            UiWait.AssertEnabled(start);
            UiWait.AssertEnabled(applySpeed);
            UiWait.AssertEnabled(browse);

            // Empty URL and destination: validation message, no consent dialog, nothing created.
            string before = status.Name;
            start.Patterns.Invoke.Pattern.Invoke();
            UiWait.For(() => status.Name.Contains("SHA-256", StringComparison.Ordinal),
                "validation message for the empty download form");
            Assert.NotEqual(before, status.Name);
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("CloseButton")));
            UiWait.AssertEnabled(start);

            // Valid loopback URL and folder but a malformed checksum is still refused before the consent dialog.
            url.AsTextBox().Text = "http://127.0.0.1:9/not-a-real-game.bin";
            destination.AsTextBox().Text = app.DataRoot;
            sha.AsTextBox().Text = "not-a-sha256";
            start.Patterns.Invoke.Pattern.Invoke();
            UiWait.For(() => status.Name.Contains("SHA-256", StringComparison.Ordinal),
                "validation message for the malformed checksum");
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("CloseButton")));

            // A speed outside the allowed range is refused locally, without calling the Core.
            speed.AsTextBox().Text = "abc";
            // The status text above re-flowed the panel; take a fresh element before invoking.
            var freshApplySpeed = UiWait.ById(app.MainWindow, "GameDownloads_ApplySpeed", ControlType.Button);
            UiWait.For(() => freshApplySpeed.Properties.IsEnabled.ValueOrDefault, "speed button enabled");
            freshApplySpeed.Patterns.Invoke.Pattern.Invoke();
            UiWait.For(() => status.Name.Contains("000", StringComparison.Ordinal),
                "validation message for the invalid speed limit");

            Assert.Empty(Directory.GetFiles(app.DataRoot, "*.parux-part", SearchOption.AllDirectories));
            Assert.Empty(Directory.GetFiles(app.DataRoot, "*.parux-part.validator", SearchOption.AllDirectories));
        }
        catch (Exception ex) { app.CaptureFailure(name, ex); throw; }
    }

    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI")]
    public void Save_backup_panel_is_accessible_and_refuses_an_empty_folder_without_creating_a_backup()
    {
        const string name = nameof(Save_backup_panel_is_accessible_and_refuses_an_empty_folder_without_creating_a_backup);
        WaitForPort();
        using var app = new UiTestApplication(name);
        try
        {
            OpenSaveBackups(app);
            var source = UiWait.ById(app.MainWindow, "GameSaves_Source", ControlType.Edit);
            var browse = UiWait.ById(app.MainWindow, "GameSaves_Browse", ControlType.Button);
            var label = UiWait.ById(app.MainWindow, "GameSaves_Label", ControlType.Edit);
            var create = UiWait.ById(app.MainWindow, "GameSaves_Create", ControlType.Button);
            var refresh = UiWait.ById(app.MainWindow, "GameSaves_Refresh", ControlType.Button);
            var cancel = UiWait.ById(app.MainWindow, "GameSaves_Cancel", ControlType.Button);
            var status = UiWait.ById(app.MainWindow, "GameSaves_Status", ControlType.Text);

            foreach (AutomationElement control in new[] { source, browse, label, create, refresh, cancel })
                Assert.False(string.IsNullOrWhiteSpace(control.Name));
            UiWait.AssertEnabled(create);
            UiWait.AssertEnabled(refresh);
            UiWait.AssertEnabled(browse);
            // No operation is running, so there is nothing to cancel.
            Assert.False(cancel.Properties.IsEnabled.ValueOrDefault);

            // With no save folder chosen, Create refuses locally: message shown, no confirmation dialog, no operation.
            source.AsTextBox().Text = "";
            create.Patterns.Invoke.Pattern.Invoke();
            UiWait.For(() => !string.IsNullOrWhiteSpace(status.Name), "validation message for the empty save folder");
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("CloseButton")));
            UiWait.AssertEnabled(create);
            Assert.False(cancel.Properties.IsEnabled.ValueOrDefault);
        }
        catch (Exception ex) { app.CaptureFailure(name, ex); throw; }
    }

    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI")]
    public void Save_folder_suggestion_is_read_only_and_says_so_when_nothing_is_found()
    {
        const string name = nameof(Save_folder_suggestion_is_read_only_and_says_so_when_nothing_is_found);
        WaitForPort();
        using var app = new UiTestApplication(name);
        try
        {
            OpenSaveBackups(app);
            var suggest = UiWait.ById(app.MainWindow, "GameSaves_Suggest", ControlType.Button);
            var label = UiWait.ById(app.MainWindow, "GameSaves_Label", ControlType.Edit);
            var source = UiWait.ById(app.MainWindow, "GameSaves_Source", ControlType.Edit);
            var status = UiWait.ById(app.MainWindow, "GameSaves_Status", ControlType.Text);
            Assert.False(string.IsNullOrWhiteSpace(suggest.Name));
            UiWait.AssertEnabled(suggest);

            // An invented title has no save folder anywhere: the answer is typed, nothing is selected and nothing is created.
            label.AsTextBox().Text = "Zzyzx Synthetic Nonexistent Title 8841";
            source.AsTextBox().Text = "";
            suggest.Patterns.Invoke.Pattern.Invoke();
            UiWait.For(() => status.Name.Contains("No known save folder", StringComparison.Ordinal), "the no-suggestion message");
            Assert.Equal(string.Empty, source.AsTextBox().Text);
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("GameSaves_UseHint_0")));
            UiWait.AssertEnabled(suggest);
        }
        catch (Exception ex) { app.CaptureFailure(name, ex); throw; }
    }

    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI")]
    public void Live_controller_view_refuses_politely_when_no_controller_is_chosen()
    {
        const string name = nameof(Live_controller_view_refuses_politely_when_no_controller_is_chosen);
        WaitForPort();
        using var app = new UiTestApplication(name);
        try
        {
            OpenControllerTools(app);
            var toggle = UiWait.ById(app.MainWindow, "GameDevices_RawLive_Toggle");
            toggle.Patterns.Toggle.Pattern.Toggle();
            // Nothing is selected, so the switch returns to off and the status says what to do; no reading is started.
            UiWait.For(() => toggle.Patterns.Toggle.Pattern.ToggleState.Value == FlaUI.Core.Definitions.ToggleState.Off, "the live view switches itself off");
            var status = UiWait.ById(app.MainWindow, "GameDevices_Raw_Status_Text", ControlType.Text);
            UiWait.For(() => status.Name.Contains("Choose a controller first", StringComparison.Ordinal), "the status explains the next step");
        }
        catch (Exception ex) { app.CaptureFailure(name, ex); throw; }
    }

    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI")]
    public void Devices_panel_exposes_display_and_controller_controls_and_apply_without_a_mode_changes_nothing()
    {
        const string name = nameof(Devices_panel_exposes_display_and_controller_controls_and_apply_without_a_mode_changes_nothing);
        WaitForPort();
        using var app = new UiTestApplication(name);
        try
        {
            OpenControllerTools(app);
            var modes = UiWait.ById(app.MainWindow, "GameDevices_DisplayModes_ComboBox", ControlType.ComboBox);
            var loadModes = UiWait.ById(app.MainWindow, "GameDevices_DisplayModes_Load_Button", ControlType.Button);
            var apply = UiWait.ById(app.MainWindow, "GameDevices_Display_Apply_Button", ControlType.Button);
            var displayStatus = UiWait.ById(app.MainWindow, "GameDevices_Display_Status_Text", ControlType.Text);
            var controllerLoad = UiWait.ById(app.MainWindow, "GameDevices_Controller_Load_Button", ControlType.Button);
            var calibrate = UiWait.ById(app.MainWindow, "GameDevices_Controller_Calibrate_Button", ControlType.Button);
            var save = UiWait.ById(app.MainWindow, "GameDevices_Controller_Save_Button", ControlType.Button);
            var reset = UiWait.ById(app.MainWindow, "GameDevices_Controller_Reset_Button", ControlType.Button);
            var rawDetect = UiWait.ById(app.MainWindow, "GameDevices_Raw_Detect_Button", ControlType.Button);
            var rawRead = UiWait.ById(app.MainWindow, "GameDevices_Raw_Read_Button", ControlType.Button);
            var rawSelect = UiWait.ById(app.MainWindow, "GameDevices_RawController_ComboBox", ControlType.ComboBox);
            var hidStatus = UiWait.ById(app.MainWindow, "GameDevices_HidHide_Status_Button", ControlType.Button);
            var hidRestore = UiWait.ById(app.MainWindow, "GameDevices_HidHide_Restore_Button", ControlType.Button);
            var mappingLoad = UiWait.ById(app.MainWindow, "GameDevices_RawMapping_Load_Button", ControlType.Button);
            var mappingSave = UiWait.ById(app.MainWindow, "GameDevices_RawMapping_Save_Button", ControlType.Button);

            foreach (AutomationElement control in new[]
                     { modes, loadModes, apply, controllerLoad, calibrate, save, reset, rawDetect, rawRead,
                       rawSelect, hidStatus, hidRestore, mappingLoad, mappingSave })
                Assert.False(string.IsNullOrWhiteSpace(control.Name));
            foreach (AutomationElement button in new[] { loadModes, apply, controllerLoad, calibrate, save, reset,
                                                         rawDetect, rawRead, hidStatus, hidRestore, mappingLoad, mappingSave })
                UiWait.AssertEnabled(button);

            // Number boxes are reachable by their AutomationId (same convention as the existing raw-mapping checks).
            foreach (string id in new[]
                     { "GameDevices_LeftDeadzone_NumberBox", "GameDevices_RightDeadzone_NumberBox",
                       "GameDevices_TriggerThreshold_NumberBox", "GameDevices_RawMapping_A_Index",
                       "GameDevices_RawMapping_B_Index", "GameDevices_RawMapping_LeftX_Index",
                       "GameDevices_RawMapping_Deadzone" })
                Assert.False(string.IsNullOrWhiteSpace(
                    UiWait.ById(app.MainWindow, id, ControlType.Spinner).Properties.AutomationId.ValueOrDefault));

            // No pending display change exists, so the confirm/revert actions are not offered at all.
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("GameDevices_Display_Confirm_Button")));
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("GameDevices_Display_Revert_Button")));

            // Apply with no mode loaded is refused locally (no Core call, no driver call, no display change).
            apply.Patterns.Invoke.Pattern.Invoke();
            UiWait.For(() => !string.IsNullOrWhiteSpace(displayStatus.Name), "message for applying without a loaded mode");
            UiWait.For(() => apply.Properties.IsEnabled.ValueOrDefault, "apply button idle again");
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("GameDevices_Display_Confirm_Button")));
            Assert.Null(app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId("GameDevices_Display_Revert_Button")));
            // Device enumeration, calibration, saving and HidHide actions are deliberately not invoked.
        }
        catch (Exception ex) { app.CaptureFailure(name, ex); throw; }
    }

    [Fact, Trait("Category", "Regression"), Trait("Category", "FlaUI")]
    public void Guided_find_controllers_never_claims_no_controller_while_a_raw_pad_is_listed_and_offers_forwarding_setup()
    {
        const string name = nameof(Guided_find_controllers_never_claims_no_controller_while_a_raw_pad_is_listed_and_offers_forwarding_setup);
        WaitForPort();
        using var app = new UiTestApplication(name);
        try
        {
            OpenControllerTools(app);
            var setup = UiWait.ById(app.MainWindow, "GameDevices_Guided_Setup_Button", ControlType.Button);
            UiWait.AssertEnabled(setup);
            var detect = UiWait.ById(app.MainWindow, "GameDevices_Guided_Detect_Button", ControlType.Button);
            var step1 = UiWait.ById(app.MainWindow, "GameDevices_Guided_Step1_Text", ControlType.Text);
            var combo = UiWait.ById(app.MainWindow, "GameDevices_RawController_ComboBox", ControlType.ComboBox);
            detect.Patterns.Invoke.Pattern.Invoke();
            UiWait.For(() => detect.Properties.IsEnabled.ValueOrDefault, "controller check finished");
            UiWait.For(() => step1.Name.Contains("XInput", StringComparison.OrdinalIgnoreCase),
                "step 1 reports separate XInput and raw results");
            string observation = step1.Name;
            Assert.Contains("Windows raw controller", observation, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Playnite input were not tested", observation, StringComparison.OrdinalIgnoreCase);
            if (combo.AsComboBox().Items.Length > 0)
                Assert.Contains("Windows raw controllers detected for PaRuX", observation, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) { app.CaptureFailure(name, ex); throw; }
    }

    private static void WaitForPort() =>
        UiTestApplication.WaitForCorePortReleased();

    private static void OpenGames(UiTestApplication app, bool advanced = false)
    {
        var page = new InstallProgressPage(app);
        if (advanced) page.EnableAdvancedMode();
        var navigation = UiWait.ById(app.MainWindow, "Navigation_GameLibrary_Item", ControlType.ListItem);
        page.Invoke(navigation);
    }

    private static void OpenDownloads(UiTestApplication app)
    {
        OpenGames(app);
        UiWait.ExpandById(app.MainWindow, "GamesToolsPage_Downloads_Expander");
    }

    private static void OpenSaveBackups(UiTestApplication app)
    {
        OpenGames(app, advanced: true);
        UiWait.ExpandById(app.MainWindow, "GamesToolsPage_SaveBackups_Expander");
    }

    private static void OpenControllerTools(UiTestApplication app)
    {
        OpenGames(app, advanced: true);
        UiWait.ExpandById(app.MainWindow, "GamesToolsPage_ControllerTools_Expander");
    }
}
