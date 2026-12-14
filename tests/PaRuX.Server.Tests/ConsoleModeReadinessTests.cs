using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConsoleModeReadinessTests
{
    private static PlayniteComponentDto Installed() => new()
    {
        Detected = true,
        FullscreenExe = @"C:\Program Files\Playnite\Playnite.FullscreenApp.exe",
        Version = "10.0"
    };

    [Theory]
    [InlineData(true, "started", PlayniteModes.Console, null, true)]
    [InlineData(true, "already-running", PlayniteModes.Console, true, true)]
    [InlineData(true, "already-running", PlayniteModes.Console, false, false)]
    [InlineData(true, "already-running", PlayniteModes.Console, null, false)]
    [InlineData(true, "already-running", PlayniteModes.Desktop, true, false)]
    [InlineData(false, "already-running", PlayniteModes.Console, true, false)]
    public void Console_return_ownership_requires_the_accepted_dispatch_result(
        bool ok, string outcome, string mode, bool? existingOwned, bool expected) =>
        Assert.Equal(expected, ConsoleModeReadiness.IsOwnedConsoleHandoff(new PlayniteLaunchResultDto
        {
            Ok = ok, Outcome = outcome, Mode = mode, ExistingProcessOwnedByPaRuX = existingOwned
        }));

    [Fact]
    public void Settings_console_test_is_bound_to_its_card_and_reports_only_classified_fullscreen()
    {
        string view = ReadViewSource("SettingsView.Playnite.cs");
        string method = view[view.IndexOf("private async Task TestConsoleModeAsync(", StringComparison.Ordinal)
            ..view.IndexOf("// Streaming screen, mode and consent", StringComparison.Ordinal)];
        Assert.Contains("TestConsoleModeAsync(consoleTestOutput)", view);
        Assert.Contains("ReferenceEquals(output, _plConsoleTestStatus)", method);
        Assert.Contains("ConsoleModeReadiness.ClassifyStart(result.Value)", method);
        Assert.Contains("ConsolePlayniteStartResult.DesktopFallback", method);
        Assert.Contains("PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(result.Value)", method);
        Assert.Contains("BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, forceReturn: true,", method);
        Assert.Contains("expectedLauncherEpoch: anchor.LauncherEpoch", method);
        Assert.DoesNotContain("status.Value.Session", method);
        Assert.DoesNotContain("SetPlayniteStatus", method);
    }

    [Fact]
    public void Manual_launch_surfaces_arm_return_only_from_the_accepted_owned_launch()
    {
        string settings = ReadViewSource("SettingsView.Playnite.cs");
        string settingsLaunch = settings[settings.IndexOf("private async Task LaunchPlayniteAsync(", StringComparison.Ordinal)
            ..settings.IndexOf("private bool _plSwitching;", StringComparison.Ordinal)];
        Assert.Contains("result.Succeeded && !App.IsShuttingDown", settingsLaunch);
        Assert.Contains("ConfirmOwnedLaunchReturn(result.Value)", settingsLaunch);
        Assert.DoesNotContain("GetStatusAsync", settingsLaunch);
        Assert.Contains("BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch)", settingsLaunch);

        string launcher = ReadViewSource("PlayniteLauncherSurface.cs");
        string manualLaunch = launcher[launcher.IndexOf("private async Task LaunchAsync(string mode, bool fromRequest)", StringComparison.Ordinal)
            ..launcher.IndexOf("private async Task SwitchAsync()", StringComparison.Ordinal)];
        Assert.Contains("if (!IsCurrent()) return;", manualLaunch);
        Assert.Contains("|| receipt.Mode != mode", manualLaunch);
        Assert.Contains("ConfirmOwnedLaunchReturn(receipt)", manualLaunch);
        Assert.DoesNotContain("current?.Session", manualLaunch);
        Assert.Contains("BeginPlayniteReturnWatch(anchor.BeforeCloseCounter, expectedLauncherEpoch: anchor.LauncherEpoch)", manualLaunch);
    }

    private static string ReadViewSource(string filename)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", filename);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }

    private static string T(string en, string it) => en;

    private const string TvId = "ABC1234-010203040506";
    private const string Alias = "display:fixture";

    private static ConsoleTvEntry ChosenTv(string stable = TvId) => new()
    {
        Selected = true, StableId = stable, LastDisplayId = Alias, MonitorCode = "ABC1234", Name = "Synthetic TV"
    };

    private static GamingDisplayModeDto Screen(string? stable = TvId, string alias = Alias) =>
        new(alias, true, 0, 0, 1920, 1080, 60) { StableId = stable, MonitorCode = "ABC1234" };

    [Fact]
    public void TV_connection_notice_distinguishes_the_preference_selection_and_missing_identity()
    {
        var complete = new GamingDisplaySnapshotDto(true, "", [Screen()]);
        Assert.Contains("off. This is separate from TV mode at app startup",
            ConsoleModeReadiness.DescribeTvConnectionPrerequisite(false, [ChosenTv()], complete, T));
        Assert.Contains("Choose a TV",
            ConsoleModeReadiness.DescribeTvConnectionPrerequisite(true, [], complete, T));
        Assert.Contains("no verified hardware identity",
            ConsoleModeReadiness.DescribeTvConnectionPrerequisite(true, [ChosenTv("win:display:fixture")], complete, T));
    }

    [Fact]
    public void TV_connection_notice_requires_exact_presence_without_same_model_fallback_or_a_launch_claim()
    {
        var complete = new GamingDisplaySnapshotDto(true, "", [Screen(TvId, "display:newport")]);
        string exact = ConsoleModeReadiness.DescribeTvConnectionPrerequisite(true, [ChosenTv()], complete, T);
        Assert.Contains("matched its exact hardware identity in the last reading", exact);
        Assert.Contains("existing connection by itself does not trigger", exact);
        Assert.Contains("Playnite was not tested", exact);
        string italian = ConsoleModeReadiness.DescribeTvConnectionPrerequisite(true, [ChosenTv()], complete, (_, it) => it);
        Assert.Contains("Playnite non è stato provato", italian);
        Assert.DoesNotContain(TvId, exact);

        var sameModel = complete with { Displays = [Screen("ABC1234-aabbccddeeff")] };
        Assert.Contains("No TV with the saved exact identity appeared",
            ConsoleModeReadiness.DescribeTvConnectionPrerequisite(true, [ChosenTv()], sameModel, T));
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("partial")]
    [InlineData("duplicate-alias")]
    [InlineData("duplicate-hardware")]
    [InlineData("active-alias-without-identity")]
    public void TV_connection_notice_leaves_ambiguous_evidence_unconfirmed(string observation)
    {
        GamingDisplaySnapshotDto? topology = observation switch
        {
            "unavailable" => null,
            "partial" => new(true, "", [Screen()]) { InventoryIncomplete = true },
            "duplicate-alias" => new(true, "", [Screen(), Screen("ABC1234-aabbccddeeff")]),
            "duplicate-hardware" => new(true, "", [Screen(), Screen(TvId, "display:other")]),
            _ => new(true, "", [Screen(stable: null)])
        };
        string actual = ConsoleModeReadiness.DescribeTvConnectionPrerequisite(true, [ChosenTv()], topology, T);
        Assert.Contains("could not confirm the TV connection", actual);
        Assert.DoesNotContain("matched its exact hardware identity", actual);
        Assert.DoesNotContain("No TV with the saved exact identity", actual);
    }

    [Fact]
    public void TV_connection_notice_uses_only_the_latest_settings_observation_not_the_routing_cache()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "SettingsView.ConsoleDisplays.cs"));
        int render = view.IndexOf("private void RenderTvConnectionReadiness()", StringComparison.Ordinal);
        int next = view.IndexOf("ConsoleDisplaysUseCurrent_Click", render, StringComparison.Ordinal);
        Assert.True(render >= 0 && next > render);
        var notice = view[render..next];
        Assert.Contains("_tvConnectionReadinessSnapshot", notice);
        Assert.DoesNotContain("_lastConsoleDisplaySnapshot", notice);
        Assert.DoesNotContain("GetDisplayTopologyAsync", notice);
        Assert.DoesNotContain("SettingsStore.Current.Save", notice);
        Assert.Contains("_tvConnectionReadinessSnapshot = null;", view);
        Assert.Contains("_tvConnectionReadinessSnapshot = snapshot;", view);
        Assert.Contains("Connection status for the selected TVs is not confirmed.", view);
    }

    [Fact]
    public void Console_start_uses_optional_Playnite_and_never_assumes_it_is_installed()
    {
        var options = new PlayniteSettingsDto { ConsoleStartsPlaynite = true };
        var installed = Installed();

        Assert.True(ConsoleModeReadiness.ShouldStartWithConsole(options, installed));
        Assert.True(ConsoleModeReadiness.CanTest(installed));

        options.ConsoleStartsPlaynite = false;
        Assert.False(ConsoleModeReadiness.ShouldStartWithConsole(options, installed));
        options.ConsoleStartsPlaynite = true;
        options.Skipped = true;
        Assert.False(ConsoleModeReadiness.ShouldStartWithConsole(options, installed));
        options.Skipped = false;
        installed.Skipped = true;
        Assert.False(ConsoleModeReadiness.ShouldStartWithConsole(options, installed));
        Assert.False(ConsoleModeReadiness.CanTest(installed));
        installed.Skipped = false;
        installed.FullscreenExe = null;
        Assert.False(ConsoleModeReadiness.ShouldStartWithConsole(options, installed));
        Assert.False(ConsoleModeReadiness.CanTest(installed));
        installed.Detected = false;
        Assert.False(ConsoleModeReadiness.ShouldStartWithConsole(options, installed));
    }

    [Fact]
    public void Console_first_handoff_never_accepts_a_desktop_fallback_or_an_unconfirmed_launch()
    {
        Assert.True(ConsoleModeReadiness.AcceptedConsoleHandoff(new PlayniteLaunchResultDto
        {
            Ok = true, Outcome = "started", Mode = PlayniteModes.Console
        }));
        Assert.True(ConsoleModeReadiness.AcceptedConsoleHandoff(new PlayniteLaunchResultDto
        {
            Ok = true, Outcome = "already-running", Mode = PlayniteModes.Console
        }));

        Assert.False(ConsoleModeReadiness.AcceptedConsoleHandoff(null));
        Assert.False(ConsoleModeReadiness.AcceptedConsoleHandoff(new PlayniteLaunchResultDto
        {
            Ok = true, Outcome = "started", Mode = PlayniteModes.Desktop
        }));
        Assert.False(ConsoleModeReadiness.AcceptedConsoleHandoff(new PlayniteLaunchResultDto
        {
            Ok = false, Outcome = "already-running", Mode = PlayniteModes.Console
        }));
        Assert.False(ConsoleModeReadiness.AcceptedConsoleHandoff(new PlayniteLaunchResultDto
        {
            Ok = true, Outcome = "refused", Mode = PlayniteModes.Console
        }));
        Assert.False(ConsoleModeReadiness.AcceptedConsoleHandoff(new PlayniteLaunchResultDto
        {
            Ok = true, Outcome = "started", Mode = null
        }));
    }

    [Fact]
    public void Playnite_desktop_fallback_is_not_mistaken_for_fullscreen_or_unavailable()
    {
        Assert.Equal(ConsolePlayniteStartResult.Unavailable, ConsoleModeReadiness.ClassifyStart(null));
        Assert.Equal(ConsolePlayniteStartResult.Fullscreen, ConsoleModeReadiness.ClassifyStart(new()
        { Ok = true, Outcome = "started", Mode = PlayniteModes.Console }));
        Assert.Equal(ConsolePlayniteStartResult.DesktopFallback, ConsoleModeReadiness.ClassifyStart(new()
        { Ok = true, Outcome = "started", Mode = PlayniteModes.Desktop }));
        Assert.Equal(ConsolePlayniteStartResult.DesktopFallback, ConsoleModeReadiness.ClassifyStart(new()
        { Ok = true, Outcome = "already-running", Mode = PlayniteModes.Desktop }));
        Assert.Equal(ConsolePlayniteStartResult.Unavailable, ConsoleModeReadiness.ClassifyStart(new()
        { Ok = false, Outcome = "refused", Mode = PlayniteModes.Desktop }));
    }

    [Fact]
    public void Readiness_shows_missing_theme_and_missing_pad_without_claiming_console_is_ready()
    {
        var rows = ConsoleModeReadiness.Build(Installed(), null, false, System.Array.Empty<string>(), T);

        Assert.Contains(rows, r => r.Id == "Playnite" && r.State == ConsoleReadinessState.Ok);
        Assert.Contains(rows, r => r.Id == "ThemeInstalled" && r.State == ConsoleReadinessState.Attention);
        Assert.Contains(rows, r => r.Id == "ThemeSelected" && r.State == ConsoleReadinessState.Attention);
        Assert.Contains(rows, r => r.Id == "AnikiHelper" && r.State == ConsoleReadinessState.Attention);
        Assert.Contains(rows, r => r.Id == "Display" && r.State == ConsoleReadinessState.Attention);
        Assert.Contains(rows, r => r.Id == "Controller" && r.State == ConsoleReadinessState.Attention);
    }

    [Fact]
    public void Readiness_reports_selected_Aniki_and_generic_controller_without_brand_restrictions()
    {
        var theme = new PlayniteThemeComponentDto
        {
            Detected = true,
            Selected = true,
            Version = "3.6.0",
            ConfigReadable = true,
            PlayniteDataFolderFound = true,
            AnikiHelperFoundOnDisk = true,
            AnikiHelperVersion = "1.3.6"
        };
        var rows = ConsoleModeReadiness.Build(Installed(), theme, true, new[] { "Wireless Controller" }, T);

        Assert.Contains(rows, r => r.Id == "ThemeInstalled" && r.State == ConsoleReadinessState.Ok);
        Assert.Contains(rows, r => r.Id == "ThemeSelected" && r.State == ConsoleReadinessState.Ok);
        Assert.Contains(rows, r => r.Id == "AnikiHelper" && r.State == ConsoleReadinessState.Attention && r.Detail.Contains("manifest found"));
        Assert.Contains(rows, r => r.Id == "Controller" && r.State == ConsoleReadinessState.Ok && r.Detail.Contains("Wireless Controller"));
    }

    [Theory]
    [InlineData(true, false, ConsoleReadinessState.Attention, "No compatible raw controller")]
    [InlineData(false, false, ConsoleReadinessState.Attention, "could not be confirmed")]
    [InlineData(true, true, ConsoleReadinessState.Ok, "input not tested")]
    [InlineData(false, true, ConsoleReadinessState.Attention, "partial Windows list; input not tested")]
    public void Normal_Console_readiness_differentiates_inventory_from_controller_input(
        bool complete, bool found, ConsoleReadinessState state, string detail)
    {
        var rows = ConsoleModeReadiness.Build(Installed(), null, false,
            found ? new[] { "Fixture controller" } : System.Array.Empty<string>(), T, controllerInventoryComplete: complete);
        ConsoleReadinessRow controller = Assert.Single(rows, row => row.Id == "Controller");
        Assert.Equal(state, controller.State);
        Assert.Contains(detail, controller.Detail);
        if (found) Assert.Contains("Fixture controller", controller.Detail);
    }

    [Fact]
    public void Playnite_settings_links_existing_controller_controls_and_passes_actual_enumeration_completeness()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string app = Path.Combine(root.FullName, "src", "PaRuX.App");
        string view = File.ReadAllText(Path.Combine(app, "Views", "SettingsView.Playnite.cs"));
        Assert.Contains("ShowPadButtons();", view);
        Assert.Contains("PadButtonsEnabledSwitch.Focus(FocusState.Programmatic);", view);
        Assert.Contains("controllerInventoryComplete: padInventory.Complete", view);
        string reader = File.ReadAllText(Path.Combine(app, "Services", "WindowsRawGamepadSource.cs"));
        Assert.Contains("if (list.Count >= 16) return (list, false);", reader);
        Assert.Contains("catch (Exception) { return (list, false); }", reader);
        Assert.Contains("complete &= !readFailed;", reader);
    }

    [Fact]
    public void An_explicit_Console_request_ignores_the_TV_start_switch_but_never_Playnite_that_cannot_start()
    {
        var options = new PlayniteSettingsDto { ConsoleStartsPlaynite = false };
        Assert.False(ConsoleModeReadiness.ShouldStartWithConsole(options, Installed()));
        Assert.True(ConsoleModeReadiness.ShouldStartWithConsole(options, Installed(), explicitRequest: true));

        options.Skipped = true;
        Assert.False(ConsoleModeReadiness.ShouldStartWithConsole(options, Installed(), explicitRequest: true));
        options.Skipped = false;
        var noFullscreen = Installed();
        noFullscreen.FullscreenExe = null;
        Assert.False(ConsoleModeReadiness.ShouldStartWithConsole(options, noFullscreen, explicitRequest: true));
        Assert.False(ConsoleModeReadiness.ShouldStartWithConsole(options, new PlayniteComponentDto(), explicitRequest: true));
    }

    [Theory]
    [InlineData(ConsolePlayniteStartResult.Fullscreen, true, ConsoleStartFollowUp.MinimizePaRuX)]
    [InlineData(ConsolePlayniteStartResult.Fullscreen, false, ConsoleStartFollowUp.MinimizePaRuX)]
    [InlineData(ConsolePlayniteStartResult.DesktopFallback, true, ConsoleStartFollowUp.StayOpen)]
    [InlineData(ConsolePlayniteStartResult.DesktopFallback, false, ConsoleStartFollowUp.StayOpen)]
    [InlineData(ConsolePlayniteStartResult.Unavailable, true, ConsoleStartFollowUp.StayOpen)]
    [InlineData(ConsolePlayniteStartResult.Unavailable, false, ConsoleStartFollowUp.LegacyConsoleFallback)]
    public void Only_a_confirmed_Fullscreen_hides_PaRuX_and_always_Console_never_opens_a_native_TV_takeover(
        ConsolePlayniteStartResult result, bool alwaysConsole, ConsoleStartFollowUp expected) =>
        Assert.Equal(expected, ConsoleModeReadiness.FollowUp(result, alwaysConsole));

    [Fact]
    public void Theme_advice_is_honest_and_silent_when_nothing_is_wrong_or_the_owner_skipped_it()
    {
        Assert.Null(ConsoleModeReadiness.ThemeAdvice(null, T));
        Assert.Null(ConsoleModeReadiness.ThemeAdvice(new PlayniteThemeComponentDto { Skipped = true }, T));
        Assert.Null(ConsoleModeReadiness.ThemeAdvice(new PlayniteThemeComponentDto { Detected = true, Selected = true, ConfigReadable = true }, T));
        Assert.Null(ConsoleModeReadiness.ThemeAdvice(new PlayniteThemeComponentDto { Detected = true, ConfigReadable = false }, T));
        Assert.Contains("not installed", ConsoleModeReadiness.ThemeAdvice(new PlayniteThemeComponentDto(), T));
        string? other = ConsoleModeReadiness.ThemeAdvice(
            new PlayniteThemeComponentDto { Detected = true, ConfigReadable = true, SelectedTheme = "Default" }, T);
        Assert.Contains("Default", other);
        Assert.Contains("Select it", other);
    }

    [Fact]
    public void Always_Console_start_is_off_by_default_and_needs_no_TV_choice()
    {
        // The option lives in AppSettings (App project); the pure decision above never reads a display.
        Assert.False(new PlayniteSettingsDto().LaunchAtStartup);
        Assert.True(ConsoleModeReadiness.ShouldStartWithConsole(new PlayniteSettingsDto { ConsoleStartsPlaynite = false }, Installed(), explicitRequest: true));
    }
}
