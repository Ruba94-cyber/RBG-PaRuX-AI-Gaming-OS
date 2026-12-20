using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using PaRuX.Contracts;
using PaRuX.Server.Orchestration.Gaming.Playnite;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteForegroundAdmissionTests
{
    [Fact]
    public void A_tracked_game_blocks_another_Playnite_launch_and_focus()
    {
        PlayniteLaunchResultDto blocked = Assert.IsType<PlayniteLaunchResultDto>(
            PlayniteForegroundAdmission.Check(gameRunning: true));
        Assert.False(blocked.Ok);
        Assert.Equal("refused", blocked.Outcome);
        Assert.Contains("game is running", blocked.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_finished_game_does_not_block_a_new_Playnite_launch()
    {
        Assert.Null(PlayniteForegroundAdmission.Check(gameRunning: false));
    }

    [Fact]
    public void PaRuX_native_gaming_hard_off_also_blocks_a_frontend_launch()
    {
        PlayniteLaunchResultDto blocked = Assert.IsType<PlayniteLaunchResultDto>(
            PlayniteForegroundAdmission.Check(gameRunning: false, gamingHardOff: true));
        Assert.False(blocked.Ok);
        Assert.Equal("refused", blocked.Outcome);
    }

    [Theory]
    [InlineData("idle", 0, true)]
    [InlineData("disabled", 0, true)]
    [InlineData("idle", 1, false)]
    [InlineData("game-detected", 0, false)]
    [InlineData("yielding", 0, false)]
    [InlineData("yielded", 0, false)]
    [InlineData("restoring", 0, false)]
    [InlineData("failed", 0, false)]
    [InlineData("user-override", 0, false)]
    [InlineData("future-state", 0, false)]
    public void Controller_and_hub_playnite_preflight_is_strict(string state, int processes, bool allowed)
    {
        var dto = new PlayniteStatusDto
        {
            Session = new PlayniteSessionDto { State = state, TrackedProcessCount = processes }
        };
        Assert.Equal(allowed, PlayniteLauncherForegroundPolicy.MayOpen(
            PlayniteLauncherAction.Console, nativeGameActive: false, status: dto));
        Assert.Equal(allowed, PlayniteLauncherForegroundPolicy.MayOpen(
            PlayniteLauncherAction.Desktop, nativeGameActive: false, status: dto));
    }

    [Fact]
    public void Controller_preflight_refuses_unknown_core_and_paRuX_native_game_before_focus()
    {
        var ready = new PlayniteStatusDto
        {
            Session = new PlayniteSessionDto { State = "idle", TrackedProcessCount = 0 }
        };
        Assert.False(PlayniteLauncherForegroundPolicy.MayOpen(
            PlayniteLauncherAction.Console, nativeGameActive: false, status: null));
        Assert.False(PlayniteLauncherForegroundPolicy.MayOpen(
            PlayniteLauncherAction.Console, nativeGameActive: true, status: ready));
        Assert.True(PlayniteLauncherForegroundPolicy.MayOpen(
            PlayniteLauncherAction.Open, nativeGameActive: true, status: null));
        Assert.True(PlayniteLauncherForegroundPolicy.MayOpen(
            PlayniteLauncherAction.Settings, nativeGameActive: true, status: null));
    }
}

public sealed class PlayniteLocatorTests
{
    // IsSafeHelperPath needs real files, so the folder fixtures below are real temp folders.
    private static string MakeFolder(bool desktop = true, bool fullscreen = true, bool portable = false)
    {
        string dir = Path.Combine(Path.GetTempPath(), "parux-pl-loc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        if (desktop) File.WriteAllBytes(Path.Combine(dir, "Playnite.DesktopApp.exe"), new byte[] { 1 });
        if (fullscreen) File.WriteAllBytes(Path.Combine(dir, "Playnite.FullscreenApp.exe"), new byte[] { 1 });
        if (portable) File.WriteAllText(Path.Combine(dir, "portable.dat"), "");
        return dir;
    }

    private static FakeEnv EnvWith(string dir)
    {
        var env = new FakeEnv();
        foreach (string f in Directory.GetFiles(dir)) env.Files.Add(f);
        return env;
    }

    [Fact]
    public void Nothing_found_is_reported_as_not_detected_with_install_offered()
    {
        PlayniteComponentDto c = new PlayniteLocator(new FakeEnv()).Detect();
        Assert.False(c.Detected);
        Assert.Contains("install", c.Actions);
        Assert.Contains("locate", c.Actions);
        Assert.Contains("skip", c.Actions);
    }

    [Fact]
    public void Registry_install_is_found_with_version_and_both_executables()
    {
        string dir = MakeFolder();
        FakeEnv env = EnvWith(dir);
        env.Versions[Path.Combine(dir, "Playnite.DesktopApp.exe")] = "10.65";
        env.Uninstall.Add(new PlayniteUninstallEntry("Playnite", dir, "10.0", null));
        PlayniteComponentDto c = new PlayniteLocator(env).Detect();
        Assert.True(c.Detected);
        Assert.Equal("registry", c.Source);
        Assert.Equal("installed", c.InstallKind);
        Assert.Equal("10.65", c.Version);
        Assert.NotNull(c.DesktopExe);
        Assert.NotNull(c.FullscreenExe);
        Assert.Equal(ComponentOwnership.SYSTEM_DETECTED, c.Ownership);
    }

    [Fact]
    public void Registry_entry_without_install_location_uses_the_icon_folder_and_version_hint()
    {
        string dir = MakeFolder();
        FakeEnv env = EnvWith(dir);
        env.Uninstall.Add(new PlayniteUninstallEntry("Playnite", null, "9.9", "\"" + Path.Combine(dir, "Playnite.DesktopApp.exe") + "\",0"));
        PlayniteComponentDto c = new PlayniteLocator(env).Detect();
        Assert.True(c.Detected);
        Assert.Equal("9.9", c.Version);
    }

    [Fact]
    public void Local_app_data_install_is_found()
    {
        string dir = MakeFolder();
        FakeEnv env = EnvWith(dir);
        env.LocalAppData = Path.GetDirectoryName(dir)!;
        string target = Path.Combine(env.LocalAppData, "Playnite");
        Directory.CreateDirectory(target);
        try
        {
            File.Copy(Path.Combine(dir, "Playnite.DesktopApp.exe"), Path.Combine(target, "Playnite.DesktopApp.exe"), true);
            env.Files.Add(Path.Combine(target, "Playnite.DesktopApp.exe"));
            PlayniteComponentDto c = new PlayniteLocator(env).Detect();
            Assert.True(c.Detected);
            Assert.Equal("local-app-data", c.Source);
            Assert.Null(c.FullscreenExe);
        }
        finally { Directory.Delete(target, true); }
    }

    [Fact]
    public void Program_files_install_is_identified_with_the_correct_source()
    {
        string root = MakeFolder();
        string installed = Path.Combine(root, "Playnite");
        Directory.CreateDirectory(installed);
        try
        {
            string desktop = Path.Combine(installed, "Playnite.DesktopApp.exe");
            File.WriteAllBytes(desktop, new byte[] { 1 });
            var env = new FakeEnv { ProgramFiles = root };
            env.Files.Add(desktop);

            PlayniteComponentDto component = new PlayniteLocator(env).Detect();

            Assert.True(component.Detected);
            Assert.Equal("program-files", component.Source);
            Assert.Equal(installed, component.Folder);
            Assert.Equal(ComponentOwnership.SYSTEM_DETECTED, component.Ownership);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void Portable_folder_with_portable_marker_is_classified_portable()
    {
        string dir = MakeFolder(portable: true);
        FakeEnv env = EnvWith(dir);
        var loc = new PlayniteLocator(env);
        PlayniteComponentDto c = loc.Detect(dir);
        Assert.True(c.Detected);
        Assert.Equal(ComponentOwnership.USER_MANAGED, c.Ownership);
    }

    [Fact]
    public void Running_process_is_enough_to_detect_when_nothing_else_is_known()
    {
        string dir = MakeFolder();
        FakeEnv env = EnvWith(dir);
        env.Running.Add(new PlayniteRunningProcess(10, Path.Combine(dir, "Playnite.DesktopApp.exe")));
        PlayniteComponentDto c = new PlayniteLocator(env).Detect();
        Assert.True(c.Detected);
        Assert.Equal("process", c.Source);
        Assert.True(c.Running);
    }

    [Fact]
    public void A_folder_without_the_official_executables_is_rejected()
    {
        string dir = MakeFolder(desktop: false, fullscreen: false);
        Assert.Null(new PlayniteLocator(EnvWith(dir)).FromFolder(dir, "located", "user-located"));
    }

    [Theory]
    [InlineData(@"\\server\share\Playnite")]
    [InlineData("relative\\path")]
    [InlineData("")]
    public void Network_relative_and_empty_paths_are_rejected(string path) =>
        Assert.Null(new PlayniteLocator(new FakeEnv()).FromFolder(path, "located", "user-located"));
}

public sealed class PlayniteLauncherTests
{
    private static (PlayniteLauncher L, FakeHost H, FakeEnv E, PlayniteComponentDto C, string Dir) Make(bool displayConnected = true)
    {
        string dir = Path.Combine(Path.GetTempPath(), "parux-pl-launch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "Playnite.DesktopApp.exe"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(dir, "Playnite.FullscreenApp.exe"), new byte[] { 1 });
        var env = new FakeEnv();
        var host = new FakeHost();
        foreach (string f in Directory.GetFiles(dir)) env.Files.Add(f);
        var comp = new PlayniteLocator(env).FromFolder(dir, "installed", "registry")!;
        return (new PlayniteLauncher(host, env, _ => displayConnected,
            (id, stable) => displayConnected && id == "display:fixture" && stable == "ABC1234-001122334455"), host, env, comp, dir);
    }


    [Theory]
    [InlineData("initially-absent", false, false)]
    [InlineData("before-close", false, false)]
    [InlineData("after-close", false, true)]
    [InlineData("during-inventory", false, true)]
    [InlineData("after-close", true, true)]
    [InlineData("during-inventory", true, true)]
    [InlineData("stays-connected", false, true)]
    public void Reviewed_console_switch_does_not_start_desktop_if_the_required_tv_disappears(
        string scenario, bool minimizeFallback, bool closesSource)
    {
        var (_, host, env, component, directory) = Make();
        try
        {
            bool connected = scenario != "initially-absent";
            var launcher = new PlayniteLauncher(host, env, _ => connected);
            var settings = new PlayniteSettingsDto
            {
                ConsoleOnlyWhenTargetConnected = true, TargetDisplayId = "TV1",
                FallbackWithoutDisplay = minimizeFallback ? ConsoleStartupPolicy.FallbackMinimized : ConsoleStartupPolicy.FallbackNormal
            };
            var opened = launcher.Launch(component, settings, PlayniteModes.Desktop, null, explicitRequest: true);
            var anchor = Assert.IsType<PlayniteOwnedLaunchReturnAnchor>(opened.OwnedLaunchReturnAnchor);
            var source = host.Last!;
            var reviewed = new PlayniteSwitchReturnAnchor(anchor.LauncherEpoch, anchor.BeforeCloseCounter, PlayniteModes.Desktop);
            source.OnWait = () =>
            {
                if (scenario == "after-close") connected = false;
                if (scenario == "during-inventory") env.OnProcessSnapshot = () => connected = false;
            };
            var result = launcher.Switch(component, settings, false, null, stillKnownIdle: () =>
                {
                    if (scenario == "before-close") connected = false;
                    return true;
                }, reviewedSource: reviewed, reviewedDispatchAllowed: () => true);
            bool success = scenario == "stays-connected";
            Assert.Equal(success, result.Ok);
            Assert.Equal(closesSource ? 1 : 0, source.CloseCalls);
            Assert.Equal(success ? 2 : 1, host.Starts.Count);
            if (success) Assert.Equal(PlayniteModes.Console, result.Mode);
            else
            {
                Assert.Contains("display", result.Message!, StringComparison.OrdinalIgnoreCase);
                Assert.Null(result.SwitchReturnAnchor);
            }
            Assert.Empty(host.Focused);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("same-install")]
    [InlineData("other-install")]
    [InlineData("canceled-after-close")]
    [InlineData("canceled-during-inventory")]
    [InlineData("unavailable-inventory")]
    [InlineData("legacy-same-install")]
    public void Reviewed_switch_never_focuses_a_separate_successor_after_close(string scenario)
    {
        var (launcher, host, env, component, directory) = Make();
        try
        {
            var settings = new PlayniteSettingsDto();
            var opened = launcher.Launch(component, settings, PlayniteModes.Desktop, null, explicitRequest: true);
            var anchor = Assert.IsType<PlayniteOwnedLaunchReturnAnchor>(opened.OwnedLaunchReturnAnchor);
            var source = host.Last!;
            var reviewed = new PlayniteSwitchReturnAnchor(anchor.LauncherEpoch, anchor.BeforeCloseCounter, PlayniteModes.Desktop);
            bool dispatch = true;
            bool legacy = scenario == "legacy-same-install";
            source.OnWait = () =>
            {
                if (scenario is "same-install" or "other-install" or "canceled-after-close" or "legacy-same-install")
                    env.Running.Add(new(77, Path.Combine(scenario == "other-install" ? Path.Combine(directory, "other") : directory,
                        "Playnite.FullscreenApp.exe")));
                if (scenario == "canceled-after-close") dispatch = false;
                env.OnProcessSnapshot = () =>
                {
                    if (scenario == "canceled-during-inventory") dispatch = false;
                    if (scenario == "unavailable-inventory") throw new System.ComponentModel.Win32Exception("Unavailable fixture inventory.");
                };
            };

            var result = launcher.Switch(component, settings, false, null, reviewedSource: legacy ? null : reviewed,
                reviewedDispatchAllowed: legacy ? null : () => dispatch);

            Assert.Equal(legacy, result.Ok);
            Assert.Equal(1, source.CloseCalls);
            Assert.Single(host.Starts);
            Assert.Null(result.SwitchReturnAnchor);
            if (legacy) Assert.Equal(77, Assert.Single(host.Focused));
            else
            {
                Assert.Empty(host.Focused);
                Assert.Contains("no successor was started or focused", result.Message);
            }
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("exact")]
    [InlineData("other-core")]
    [InlineData("wrong-mode")]
    [InlineData("older-replaced")]
    [InlineData("replaced-during-preflight")]
    [InlineData("late-game")]
    [InlineData("cancel-after-close")]
    public void Reviewed_switch_cannot_close_or_replace_a_generation_it_did_not_review(string scenario)
    {
        var (launcher, host, _, component, directory) = Make();
        try
        {
            var settings = new PlayniteSettingsDto();
            var opening = launcher.Launch(component, settings, PlayniteModes.Desktop, null, explicitRequest: true);
            Assert.True(opening.Ok);
            var owned = host.Last!;
            var exact = Assert.IsType<PlayniteOwnedLaunchReturnAnchor>(opening.OwnedLaunchReturnAnchor);
            var review = new PlayniteSwitchReturnAnchor(exact.LauncherEpoch, exact.BeforeCloseCounter, PlayniteModes.Desktop);
            if (scenario == "other-core") review = review with { LauncherEpoch = Guid.NewGuid() };
            if (scenario == "wrong-mode") review = review with { PreviousMode = PlayniteModes.Console };
            if (scenario == "older-replaced")
            {
                owned.ExitNow();
                Assert.True(launcher.Launch(component, settings, PlayniteModes.Desktop, null, explicitRequest: true).Ok);
                owned = host.Last!;
            }
            int starts = host.Starts.Count;
            bool dispatch = scenario != "late-game";
            if (scenario == "cancel-after-close") owned.OnWait = () => dispatch = false;
            var result = launcher.Switch(component, settings, gameRunning: false, displayId: null,
                stillKnownIdle: () =>
                {
                    if (scenario == "replaced-during-preflight")
                    {
                        owned.ExitNow();
                        Assert.True(launcher.Launch(component, settings, PlayniteModes.Desktop, null, explicitRequest: true).Ok);
                    }
                    return true;
                }, reviewedSource: review, reviewedDispatchAllowed: () => dispatch);
            Assert.Equal(scenario == "exact", result.Ok);
            if (scenario == "replaced-during-preflight") Assert.Equal(0, host.Last!.CloseCalls);
            Assert.Equal(scenario is "exact" or "cancel-after-close" ? 1 : 0, owned.CloseCalls);
            Assert.Equal(starts + (scenario is "exact" or "replaced-during-preflight" ? 1 : 0), host.Starts.Count);
            Assert.Equal(scenario == "exact" ? review : null, result.SwitchReturnAnchor);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Fact]
    public void A_second_review_cannot_close_the_same_generation_while_graceful_switch_is_pending()
    {
        var (launcher, host, _, component, directory) = Make();
        try
        {
            var settings = new PlayniteSettingsDto();
            var opening = launcher.Launch(component, settings, PlayniteModes.Desktop, null, explicitRequest: true);
            var identity = Assert.IsType<PlayniteOwnedLaunchReturnAnchor>(opening.OwnedLaunchReturnAnchor);
            var review = new PlayniteSwitchReturnAnchor(identity.LauncherEpoch, identity.BeforeCloseCounter, PlayniteModes.Desktop);
            var source = host.Last!;
            source.ExitsOnClose = false;
            PlayniteLaunchResultDto? nested = null;
            source.OnWait = () =>
            {
                nested = launcher.Switch(component, settings, false, null, reviewedSource: review, reviewedDispatchAllowed: () => true);
                source.ExitNow();
            };
            var result = launcher.Switch(component, settings, false, null, reviewedSource: review, reviewedDispatchAllowed: () => true);
            Assert.True(result.Ok);
            Assert.False(Assert.IsType<PlayniteLaunchResultDto>(nested).Ok);
            Assert.Equal(1, source.CloseCalls);
            Assert.Equal(2, host.Starts.Count);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("pid")]
    [InlineData("generation")]
    [InlineData("exits-during-observation")]
    public void Missing_optional_focus_observation_never_reverses_an_accepted_launch(string fault)
    {
        var (_, _, env, component, directory) = Make();
        try
        {
            var host = new FocusReceiptHost(fault);
            var launcher = new PlayniteLauncher(host, env, _ => true);
            var launch = launcher.Launch(component, new(), PlayniteModes.Console, null, explicitRequest: true);
            Assert.True(launch.Ok);
            Assert.Equal("started", launch.Outcome);
            Assert.Equal(PlayniteModes.Console, launch.Mode);
            Assert.NotNull(launch.OwnedLaunchReturnAnchor);
            Assert.Null(launch.OwnedFullscreenFocus);
            Assert.Equal(1, host.StartCount);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private sealed class FocusReceiptHost(string fault) : IPlayniteProcessHost
    {
        public int StartCount;
        public IOwnedPlayniteProcess Start(string exePath, string workingDirectory, bool minimized)
        {
            StartCount++;
            return new FocusReceiptProcess(fault);
        }
        public bool Focus(int pid) => throw new InvalidOperationException("An optional receipt must not focus the process.");

        private sealed class FocusReceiptProcess(string fault) : IOwnedPlayniteProcess
        {
            public int Id => fault == "pid" ? throw new InvalidOperationException("Synthetic PID observation failed.") : 42;
            public DateTime StartUtc
            {
                get
                {
                    if (fault == "generation") throw new System.ComponentModel.Win32Exception("Synthetic generation unavailable.");
                    if (fault == "exits-during-observation") { HasExited = true; Exited?.Invoke(); }
                    return new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                }
            }
            public bool HasExited { get; private set; }
            public bool CloseMainWindow() => false;
            public bool WaitForExit(int milliseconds) => HasExited;
            public event Action? Exited;
            public void Dispose() { }
        }
    }

    [Theory]
    [InlineData("new-console", true)]
    [InlineData("existing-console", false)]
    [InlineData("automatic-tv", false)]
    [InlineData("new-desktop", false)]
    public void Only_new_manually_admitted_owned_fullscreen_issues_an_exact_delayed_focus_identity(string request, bool expected)
    {
        var (launcher, host, _, component, directory) = Make();
        try
        {
            var settings = new PlayniteSettingsDto { ConsoleStartsPlaynite = true };
            PlayniteLaunchResultDto result;
            if (request == "automatic-tv")
            {
                var store = new PlayniteSettingsStore(Path.Combine(directory, "focus-settings.json"));
                Assert.NotNull(store.Save(settings).Saved);
                result = launcher.LaunchForConnectedTv(component, store, "display:fixture", "ABC1234-001122334455", () => true);
            }
            else
            {
                string mode = request == "new-desktop" ? PlayniteModes.Desktop : PlayniteModes.Console;
                result = launcher.Launch(component, settings, mode, null, explicitRequest: true);
                if (request == "existing-console")
                    result = launcher.Launch(component, settings, mode, null, explicitRequest: true);
            }
            Assert.True(result.Ok);
            Assert.Single(host.Starts);
            if (!expected) { Assert.Null(result.OwnedFullscreenFocus); return; }

            var focus = Assert.IsType<PlayniteOwnedFullscreenFocus>(result.OwnedFullscreenFocus);
            Assert.Equal(host.Last!.Id, focus.Pid);
            Assert.Equal(host.Last.StartUtc, focus.StartedUtc);
            Assert.Equal(Path.Combine(directory, "Playnite.FullscreenApp.exe"), focus.ExecutablePath);
            var wire = System.Text.Json.JsonSerializer.Serialize(result);
            Assert.Equal(focus, PlayniteFullscreenFocusPolicy.FromLaunch(System.Text.Json.JsonSerializer.Deserialize<PlayniteLaunchResultDto>(wire)));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("off")]
    [InlineData("off-on")]
    [InlineData("skip-unskip")]
    [InlineData("mode")]
    [InlineData("located-folder")]
    public void Optional_sign_in_refuses_a_retired_saved_startup_choice_before_start(string change)
    {
        var (launcher, host, env, component, dir) = Make();
        try
        {
            var store = new PlayniteSettingsStore(Path.Combine(dir, "settings.json"));
            Assert.NotNull(store.Save(new() { LaunchAtStartup = true }).Saved);
            env.OnProcessSnapshot = () =>
            {
                if (change == "skip-unskip")
                {
                    Assert.True(store.SetSkipped(true));
                    Assert.True(store.SetSkipped(false));
                }
                else if (change == "located-folder")
                    Assert.True(store.SetLocatedFolder(dir));
                else
                {
                    var edited = store.Get();
                    if (change == "mode") edited.StartMode = PlayniteModes.Console;
                    else edited.LaunchAtStartup = false;
                    Assert.NotNull(store.Save(edited).Saved);
                    if (change == "off-on")
                    {
                        edited.LaunchAtStartup = true;
                        Assert.NotNull(store.Save(edited).Saved);
                    }
                }
            };
            PlayniteLaunchResultDto result = launcher.LaunchAtStartup(
                () => component, store, displayId: null, canDispatch: () => true);
            Assert.False(result.Ok);
            Assert.Empty(host.Starts);
            Assert.Empty(host.Focused);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public void Optional_sign_in_never_steals_focus_after_opt_out_or_late_game(bool owned, bool lateGame)
    {
        var (launcher, host, env, component, dir) = Make();
        try
        {
            var store = new PlayniteSettingsStore(Path.Combine(dir, "settings.json"));
            Assert.NotNull(store.Save(new() { LaunchAtStartup = true }).Saved);
            if (owned)
                Assert.True(launcher.Launch(component, store.Get(), PlayniteModes.Desktop, null).Ok);
            else
                env.Running.Add(new(71, component.DesktopExe!));
            PlayniteLaunchResultDto result = launcher.LaunchAtStartup(() =>
            {
                if (!lateGame) Assert.NotNull(store.Save(new() { LaunchAtStartup = false }).Saved);
                return component;
            }, store, displayId: null, canDispatch: () => !lateGame);
            Assert.False(result.Ok);
            Assert.Empty(host.Focused);
            Assert.Equal(owned ? 1 : 0, host.Starts.Count);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Optional_sign_in_keeps_the_saved_display_fallback_and_ignores_unrelated_prefs()
    {
        var (launcher, host, _, component, dir) = Make(displayConnected: false);
        try
        {
            var store = new PlayniteSettingsStore(Path.Combine(dir, "settings.json"));
            Assert.NotNull(store.Save(new()
            {
                LaunchAtStartup = true, StartMode = PlayniteModes.Console, ConsoleOnlyWhenTargetConnected = true,
                TargetDisplayId = "display:fixture", FallbackWithoutDisplay = ConsoleStartupPolicy.FallbackMinimized
            }).Saved);
            PlayniteLaunchResultDto result = launcher.LaunchAtStartup(() =>
            {
                var same = store.Get();
                same.AiYieldEnabled = false;
                Assert.NotNull(store.Save(same).Saved);
                return component;
            }, store, displayId: null, canDispatch: () => true);
            Assert.True(result.Ok);
            Assert.Equal(PlayniteModes.Desktop, result.Mode);
            Assert.True(Assert.Single(host.Starts).Minimized);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Startup_opt_out_does_not_disable_an_explicit_manual_launch()
    {
        var (launcher, host, _, component, dir) = Make();
        try
        {
            var store = new PlayniteSettingsStore(Path.Combine(dir, "settings.json"));
            Assert.False(launcher.LaunchAtStartup(() => throw new InvalidOperationException("Startup must not probe"),
                store, displayId: null, canDispatch: () => true).Ok);
            Assert.True(launcher.Launch(component, store.Get(), PlayniteModes.Console, null, explicitRequest: true).Ok);
            Assert.EndsWith("Playnite.FullscreenApp.exe", Assert.Single(host.Starts).Exe);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("exact", 200)]
    [InlineData("alias-rebound", 409)]
    [InlineData("weak", 400)]
    [InlineData("cancelled", 409)]
    [InlineData("opt-out", 409)]
    [InlineData("browser", 403)]
    [InlineData("already-running", 409)]
    public void Reviewed_tv_startup_owner_dispatch_never_falls_back_to_another_screen(string scenario, int status)
    {
        var (_, host, env, component, dir) = Make();
        try
        {
            var settings = new PlayniteSettingsStore(Path.Combine(dir, "fixture-settings.json"));
            Assert.Null(settings.Save(new PlayniteSettingsDto
            {
                ConsoleOnlyWhenTargetConnected = false,
                TargetDisplayId = "display:other",
                StartMode = PlayniteModes.Desktop,
                FallbackWithoutDisplay = ConsoleStartupPolicy.FallbackMinimized
            }).Error);
            int inspected = 0, boosted = 0, inventoryReads = 0;
            const string observed = "ABC1234-001122334455";
            string hardware = observed;
            var context = new DefaultHttpContext();
            context.Connection.RemoteIpAddress = IPAddress.Loopback;
            context.Items["PaRuXOwner"] = scenario == "browser" ? "browser" : "desktop";
            using var cancelled = new CancellationTokenSource();
            context.RequestAborted = cancelled.Token;
            env.OnProcessSnapshot = () =>
            {
                if (++inventoryReads != 2) return;
                if (scenario == "alias-rebound") hardware = "ABC1234-554433221100";
                if (scenario == "cancelled") cancelled.Cancel();
                if (scenario == "opt-out") Assert.True(settings.SetSkipped(true));
            };
            if (scenario == "already-running")
                env.Running.Add(new PlayniteRunningProcess(321, Path.Combine(dir, "Playnite.FullscreenApp.exe")));
            var launcher = new PlayniteLauncher(host, env, _ => true, (alias, stable) =>
                alias == "display:fixture" && stable == hardware);
            var outcome = PlayniteEndpoints.LaunchReviewedTvStartup(context,
                new("display:fixture", scenario == "weak" ? "win:display:fixture" : observed), launcher, settings,
                () => { inspected++; return component; }, () => false, () => true, () => boosted++);
            Assert.Equal(status, Assert.IsAssignableFrom<IStatusCodeHttpResult>(outcome).StatusCode);
            Assert.Equal("no-store", context.Response.Headers.CacheControl.ToString());
            Assert.Equal(status is 403 or 400 ? 0 : 1, inspected);
            Assert.Empty(host.Focused);
            Assert.Equal(status == 200 ? 1 : 0, boosted);
            if (status == 200) Assert.EndsWith("Playnite.FullscreenApp.exe", Assert.Single(host.Starts).Exe);
            else Assert.Empty(host.Starts);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData(null, true, false)]
    [InlineData("display:fixture", false, false)]
    [InlineData("display:fixture", true, true)]
    public void Connected_tv_never_uses_saved_fallback_or_guesses_the_display(string? requested, bool connected, bool launch)
    {
        var (l, h, _, c, dir) = Make(connected);
        try
        {
            var result = l.LaunchForConnectedTv(c, new PlayniteSettingsDto
            {
                ConsoleOnlyWhenTargetConnected = true, TargetDisplayId = "display:other",
                StartMode = PlayniteModes.Desktop, FallbackWithoutDisplay = ConsoleStartupPolicy.FallbackMinimized
            }, requested, "ABC1234-001122334455");
            Assert.Equal(launch, result.Ok);
            if (launch) Assert.EndsWith("Playnite.FullscreenApp.exe", Assert.Single(h.Starts).Exe);
            else Assert.Empty(h.Starts);
            Assert.Empty(h.Focused);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Connected_tv_does_not_focus_or_restart_existing_playnite(bool owned)
    {
        var (l, h, e, c, dir) = Make();
        try
        {
            if (owned) Assert.True(l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null).Ok);
            else e.Running.Add(new PlayniteRunningProcess(321, Path.Combine(dir, "Playnite.FullscreenApp.exe")));
            var result = l.LaunchForConnectedTv(c, new PlayniteSettingsDto(), "display:fixture", "ABC1234-001122334455");
            Assert.Equal("refused", result.Outcome);
            Assert.Equal(owned ? 1 : 0, h.Starts.Count);
            Assert.Empty(h.Focused);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Connected_tv_never_overrides_disabled_automatic_console_start()
    {
        var (l, h, _, c, dir) = Make();
        try
        {
            var result = l.LaunchForConnectedTv(c, new PlayniteSettingsDto { ConsoleStartsPlaynite = false }, "display:fixture", "ABC1234-001122334455");
            Assert.Equal("refused", result.Outcome);
            Assert.Empty(h.Starts);
            Assert.Empty(h.Focused);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Connected_tv_topology_rejects_reassigned_names_and_ambiguous_stable_ids()
    {
        const string stable = "ABC1234-001122334455";
        var tv = new GamingDisplayModeDto("display:fixture", false, 0, 0, 1920, 1080, 60) { StableId = stable };
        var reassigned = tv with { StableId = "ABC1234-554433221100" };
        var second = tv with { DisplayId = "display:other" };
        Assert.True(PlayniteLauncher.MatchesConnectedTv(new(true, "", new[] { tv }), tv.DisplayId, stable));
        Assert.False(PlayniteLauncher.MatchesConnectedTv(new(true, "", new[] { reassigned }), tv.DisplayId, stable));
        Assert.False(PlayniteLauncher.MatchesConnectedTv(new(true, "", new[] { tv, second }), tv.DisplayId, stable));
        Assert.False(PlayniteLauncher.MatchesConnectedTv(new(true, "", new[] { tv, reassigned }), tv.DisplayId, stable));
        Assert.False(PlayniteLauncher.MatchesConnectedTv(new(false, "", new[] { tv }), tv.DisplayId, stable));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("win:display:fixture")]
    [InlineData("ABC1234-554433221100")]
    public void Connected_tv_never_launches_for_missing_weak_or_mismatched_stable_identity(string? identity)
    {
        var (l, h, _, c, dir) = Make();
        try
        {
            var result = l.LaunchForConnectedTv(c, new PlayniteSettingsDto(), "display:fixture", identity);
            Assert.Equal("refused", result.Outcome);
            Assert.Empty(h.Starts);
            Assert.Empty(h.Focused);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Connected_tv_does_not_launch_after_the_process_inventory_observes_departure()
    {
        var (_, host, env, component, dir) = Make();
        try
        {
            bool connected = true;
            int processSnapshots = 0;
            env.OnProcessSnapshot = () =>
            {
                if (++processSnapshots == 2) connected = false;
            };
            var launcher = new PlayniteLauncher(host, env, _ => true, (_, _) => connected);
            var result = launcher.LaunchForConnectedTv(component, new PlayniteSettingsDto(),
                "display:fixture", "ABC1234-001122334455");
            Assert.Equal(2, processSnapshots);
            Assert.Equal("refused", result.Outcome);
            Assert.Empty(host.Starts);
            Assert.Empty(host.Focused);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Connected_tv_rechecks_cancellation_and_gaming_at_dispatch()
    {
        var (l, h, _, c, dir) = Make();
        try
        {
            var result = l.LaunchForConnectedTv(c, new PlayniteSettingsDto(), "display:fixture",
                "ABC1234-001122334455", canDispatch: () => false);
            Assert.Equal("refused", result.Outcome);
            Assert.Empty(h.Starts);
            Assert.Empty(h.Focused);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Theory]
    [InlineData("disable")]
    [InlineData("skip")]
    [InlineData("cancelled")]
    [InlineData("unchanged")]
    public void Connected_tv_rechecks_persisted_opt_in_after_the_exact_display_probe(string change)
    {
        var (_, host, env, component, dir) = Make();
        try
        {
            var settings = new PlayniteSettingsStore(Path.Combine(dir, "fixture-settings.json"));
            Assert.Null(settings.Save(new PlayniteSettingsDto { ConsoleStartsPlaynite = true }).Error);
            int observed = 0;
            using var cancellation = new CancellationTokenSource();
            var launcher = new PlayniteLauncher(host, env, _ => true, (_, _) =>
            {
                observed++;
                if (change == "disable")
                {
                    PlayniteSettingsDto current = settings.Get();
                    current.ConsoleStartsPlaynite = false;
                    Assert.Null(settings.Save(current).Error);
                }
                else if (change == "skip") Assert.True(settings.SetSkipped(true));
                else if (change == "cancelled") cancellation.Cancel();
                return true;
            });
            PlayniteLaunchResultDto result = launcher.LaunchForConnectedTv(component, settings,
                "display:fixture", "ABC1234-001122334455", canDispatch: () => !cancellation.IsCancellationRequested);

            Assert.Equal(1, observed);
            Assert.Empty(host.Focused);
            if (change == "unchanged")
            {
                Assert.Equal("started", result.Outcome);
                Assert.EndsWith("Playnite.FullscreenApp.exe", Assert.Single(host.Starts).Exe);
            }
            else
            {
                Assert.Equal("refused", result.Outcome);
                Assert.Empty(host.Starts);
            }
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Desktop_start_uses_the_install_folder_as_working_directory()
    {
        var (l, h, _, c, dir) = Make();
        var r = l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null);
        Assert.True(r.Ok);
        Assert.Equal("started", r.Outcome);
        Assert.EndsWith("Playnite.DesktopApp.exe", h.Starts.Single().Exe);
        Assert.Equal(dir, h.Starts.Single().Dir);
        Assert.True(l.PaRuXLaunched);
    }

    [Fact]
    public void Console_start_uses_the_fullscreen_executable()
    {
        var (l, h, _, c, _) = Make();
        var r = l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Console, null);
        Assert.Equal(PlayniteModes.Console, r.Mode);
        Assert.EndsWith("Playnite.FullscreenApp.exe", h.Starts.Single().Exe);
    }

    [Fact]
    public void Saved_start_mode_applies_when_no_mode_is_requested()
    {
        var (l, h, _, c, _) = Make();
        l.Launch(c, new PlayniteSettingsDto { StartMode = PlayniteModes.Console }, null, null);
        Assert.EndsWith("Playnite.FullscreenApp.exe", h.Starts.Single().Exe);
    }

    [Fact]
    public void Second_launch_focuses_the_running_instance_instead_of_starting_another()
    {
        var (l, h, e, c, dir) = Make();
        e.Running.Add(new PlayniteRunningProcess(321, Path.Combine(dir, "Playnite.DesktopApp.exe")));
        var r = l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null);
        Assert.True(r.Ok);
        Assert.Equal("already-running", r.Outcome);
        Assert.False(r.ExistingProcessOwnedByPaRuX);
        Assert.Empty(h.Starts);
        Assert.Equal(new[] { 321 }, h.Focused);
    }

    [Fact]
    public void A_just_started_owned_playnite_is_not_started_twice_when_discovery_lags()
    {
        var (l, h, e, c, _) = Make();
        Assert.True(l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Console, null).Ok);
        Assert.Empty(e.Running); // The Windows discovery snapshot has not caught up yet.

        PlayniteLaunchResultDto again = l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Console, null);

        Assert.True(again.Ok);
        Assert.Equal("already-running", again.Outcome);
        Assert.True(again.ExistingProcessOwnedByPaRuX);
        Assert.Equal(PlayniteModes.Console, again.Mode);
        Assert.Single(h.Starts);
        Assert.Equal(new[] { h.Last!.Id }, h.Focused);
    }

    [Fact]
    public void A_just_started_owned_playnite_refuses_the_other_mode_without_focusing_or_creating_an_instance()
    {
        var (l, h, e, c, _) = Make();
        Assert.True(l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null).Ok);
        Assert.Empty(e.Running);

        PlayniteLaunchResultDto result = l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Console, null);

        Assert.False(result.Ok);
        Assert.Equal("already-running", result.Outcome);
        Assert.Null(result.ExistingProcessOwnedByPaRuX);
        Assert.Equal(PlayniteModes.Desktop, result.Mode);
        Assert.Single(h.Starts);
        Assert.Equal(0, h.Last!.CloseCalls);
        Assert.Null(result.OwnedLaunchReturnAnchor);
        Assert.Empty(h.Focused);
    }

    [Fact]
    public void An_exited_owned_playnite_can_be_restarted_when_windows_discovery_is_empty()
    {
        var (l, h, e, c, _) = Make();
        Assert.True(l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Console, null).Ok);
        h.Last!.ExitNow();
        Assert.Empty(e.Running);

        PlayniteLaunchResultDto result = l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null);

        Assert.True(result.Ok);
        Assert.Equal("started", result.Outcome);
        Assert.Equal(2, h.Starts.Count);
        Assert.Equal(PlayniteModes.Desktop, l.LaunchedMode);
    }

    [Fact]
    public void External_Playnite_in_the_other_mode_is_not_focused_duplicated_or_claimed_as_success()
    {
        var (l, h, e, c, dir) = Make();
        e.Running.Add(new PlayniteRunningProcess(321, Path.Combine(dir, "Playnite.DesktopApp.exe")));
        var r = l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Console, null);
        Assert.False(r.Ok);
        Assert.Equal("already-running", r.Outcome);
        Assert.Equal(PlayniteModes.Desktop, r.Mode);
        Assert.Null(r.OwnedLaunchReturnAnchor);
        Assert.Empty(h.Starts);
        Assert.Empty(h.Focused);
    }

    [Fact]
    public void Console_when_the_chosen_display_is_missing_falls_back_to_desktop()
    {
        var (l, h, _, c, _) = Make(displayConnected: false);
        var s = new PlayniteSettingsDto { ConsoleOnlyWhenTargetConnected = true, TargetDisplayId = "TV1" };
        var r = l.Launch(c, s, PlayniteModes.Console, null);
        Assert.Equal(PlayniteModes.Desktop, r.Mode);
        Assert.False(h.Starts.Single().Minimized);
        Assert.NotNull(r.Message);
    }

    [Fact]
    public void Console_when_the_display_is_missing_can_fall_back_to_minimized()
    {
        var (l, h, _, c, _) = Make(displayConnected: false);
        var s = new PlayniteSettingsDto { ConsoleOnlyWhenTargetConnected = true, TargetDisplayId = "TV1", FallbackWithoutDisplay = ConsoleStartupPolicy.FallbackMinimized };
        l.Launch(c, s, PlayniteModes.Console, null);
        Assert.True(h.Starts.Single().Minimized);
    }

    [Fact]
    public void An_explicit_console_request_starts_fullscreen_even_with_no_tv_connected()
    {
        // "Console always starts": the owner asked for it now, so the "only when the TV is connected" rule does not apply.
        var (l, h, _, c, _) = Make(displayConnected: false);
        var s = new PlayniteSettingsDto { ConsoleOnlyWhenTargetConnected = true, TargetDisplayId = "TV1" };
        var r = l.Launch(c, s, PlayniteModes.Console, null, explicitRequest: true);
        Assert.Equal(PlayniteModes.Console, r.Mode);
        Assert.EndsWith("Playnite.FullscreenApp.exe", h.Starts.Single().Exe);
    }

    [Fact]
    public void An_explicit_console_request_with_no_display_chosen_at_all_still_starts_fullscreen()
    {
        var (l, h, _, c, _) = Make(displayConnected: false);
        var s = new PlayniteSettingsDto { ConsoleOnlyWhenTargetConnected = true };
        Assert.Equal(PlayniteModes.Console, l.Launch(c, s, PlayniteModes.Console, null, explicitRequest: true).Mode);
        Assert.Single(h.Starts);
    }

    [Fact]
    public void Console_when_the_display_is_connected_starts_fullscreen()
    {
        var (l, h, _, c, _) = Make(displayConnected: true);
        var s = new PlayniteSettingsDto { ConsoleOnlyWhenTargetConnected = true, TargetDisplayId = "TV1" };
        l.Launch(c, s, PlayniteModes.Console, null);
        Assert.EndsWith("Playnite.FullscreenApp.exe", h.Starts.Single().Exe);
    }

    [Fact]
    public void Skipped_or_missing_playnite_is_refused_without_starting_anything()
    {
        var (l, h, _, c, _) = Make();
        Assert.Equal("refused", l.Launch(c, new PlayniteSettingsDto { Skipped = true }, null, null).Outcome);
        Assert.Equal("refused", l.Launch(new PlayniteComponentDto(), new PlayniteSettingsDto(), null, null).Outcome);
        Assert.Empty(h.Starts);
    }

    [Fact]
    public void Closing_a_playnite_that_paRuX_started_is_counted_for_the_return_to_paRuX()
    {
        var (l, h, _, c, _) = Make();
        l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null);
        long before = l.ClosedCounter;
        h.Last!.ExitNow();
        Assert.Equal(before + 1, l.ClosedCounter);
        Assert.False(l.PaRuXLaunched);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Owned_launch_receipt_anchors_the_exact_Core_and_pre_exit_counter(bool connectedTv, bool alreadyOwned)
    {
        var (launcher, host, _, component, dir) = Make();
        try
        {
            var settings = new PlayniteSettingsDto();
            Assert.True(launcher.Launch(component, settings, PlayniteModes.Desktop, null).Ok);
            host.Last!.ExitNow();
            Assert.Equal(1, launcher.ClosedCounter);
            if (alreadyOwned) Assert.True(launcher.Launch(component, settings, PlayniteModes.Console, null).Ok);

            var reply = connectedTv
                ? launcher.LaunchForConnectedTv(component, settings, "display:fixture", "ABC1234-001122334455")
                : launcher.Launch(component, settings, PlayniteModes.Console, null);
            host.Last!.ExitNow();
            Assert.Equal(2, launcher.ClosedCounter);

            var anchor = Assert.IsType<PlayniteOwnedLaunchReturnAnchor>(
                PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(reply));
            Assert.Equal(launcher.ObservationEpoch, anchor.LauncherEpoch);
            Assert.Equal(1, anchor.BeforeCloseCounter); // not the later count in status

            Task<PlayniteReturnWatchOutcome> ObserveClose(Guid observedEpoch) => PlayniteReturnWatcher.RunAsync(
                _ => Task.FromResult<PlayniteStatusDto?>(new() { Session = new()
                {
                    LauncherEpoch = observedEpoch,
                    ProcessObservationSequence = 1,
                    PaRuXLaunchedClosedCounter = launcher.ClosedCounter
                } }),
                (_, _) => Task.CompletedTask, () => false, _ => { },
                anchor.BeforeCloseCounter, forceReturn: true, externalOwned: false, externalInitiallyRunning: false,
                "fixture return", TimeSpan.Zero, maxIdle: 1, expectedLauncherEpoch: anchor.LauncherEpoch);
            Assert.Equal(PlayniteReturnWatchOutcome.Cancelled, await ObserveClose(Guid.NewGuid()));
            Assert.Equal(PlayniteReturnWatchOutcome.Returned, await ObserveClose(launcher.ObservationEpoch));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void A_delayed_predecessor_callback_cannot_advance_a_new_launch_anchor()
    {
        var (launcher, host, _, component, dir) = Make();
        try
        {
            var settings = new PlayniteSettingsDto();
            Assert.True(launcher.Launch(component, settings, PlayniteModes.Desktop, null).Ok);
            var prior = host.Last!;
            prior.HasExited = true; // process exited; its event thread has not run
            Assert.Equal(0, launcher.ClosedCounter);

            var reply = launcher.LaunchForConnectedTv(component, settings, "display:fixture", "ABC1234-001122334455");
            var anchor = Assert.IsType<PlayniteOwnedLaunchReturnAnchor>(
                PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(reply));
            Assert.Equal(1, anchor.BeforeCloseCounter);
            Assert.Equal(anchor.BeforeCloseCounter, launcher.ClosedCounter);
            prior.ExitNow();
            Assert.Equal(anchor.BeforeCloseCounter, launcher.ClosedCounter);
            Assert.True(launcher.PaRuXLaunched);

            host.Last!.ExitNow();
            Assert.Equal(anchor.BeforeCloseCounter + 1, launcher.ClosedCounter);
            prior.ExitNow();
            Assert.Equal(anchor.BeforeCloseCounter + 1, launcher.ClosedCounter);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void External_or_legacy_launch_cannot_nominate_an_owned_return_anchor()
    {
        var (launcher, _, env, component, dir) = Make();
        try
        {
            env.Running.Add(new PlayniteRunningProcess(321, Path.Combine(dir, "Playnite.FullscreenApp.exe")));
            var reply = launcher.Launch(component, new(), PlayniteModes.Console, null);
            Assert.True(reply.Ok);
            Assert.Null(reply.OwnedLaunchReturnAnchor);
            reply.OwnedLaunchReturnAnchor = new(launcher.ObservationEpoch, 0);
            Assert.Null(PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(reply));
            Assert.Null(PlayniteLauncherAvailability.ConfirmOwnedLaunchReturn(new()
                { Ok = true, Outcome = "started", Mode = PlayniteModes.Console }));
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void An_owned_process_exit_event_is_counted_only_once_even_if_it_is_reported_twice()
    {
        var (l, h, _, c, _) = Make();
        Assert.True(l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null).Ok);
        long initial = l.ClosedCounter;

        h.Last!.ExitNow();
        h.Last.ExitNow();

        Assert.Equal(initial + 1, l.ClosedCounter);
    }

    [Fact]
    public void Switch_closes_only_a_playnite_paRuX_started_and_starts_the_other_mode()
    {
        var (l, h, _, c, _) = Make();
        l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null);
        var r = l.Switch(c, new PlayniteSettingsDto(), gameRunning: false, null);
        Assert.True(r.Ok);
        Assert.Equal(PlayniteModes.Console, r.Mode);
        Assert.Equal(1, h.Starts.Count - 1);
    }

    [Fact]
    public void Switch_refuses_a_playnite_paRuX_did_not_start()
    {
        var (l, h, e, c, dir) = Make();
        e.Running.Add(new PlayniteRunningProcess(321, Path.Combine(dir, "Playnite.DesktopApp.exe")));
        var r = l.Switch(c, new PlayniteSettingsDto(), false, null);
        Assert.False(r.Ok);
        Assert.Empty(h.Starts);
    }

    [Fact]
    public void Switch_refuses_while_a_game_runs()
    {
        var (l, h, _, c, _) = Make();
        l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null);
        var r = l.Switch(c, new PlayniteSettingsDto(), gameRunning: true, null);
        Assert.False(r.Ok);
        Assert.Equal(0, h.Last!.CloseCalls);
    }

    [Fact]
    public void Switch_rechecks_game_observation_after_preflight_without_closing_a_working_window()
    {
        var (l, h, _, c, _) = Make();
        var settings = new PlayniteSettingsDto();
        Assert.True(l.Launch(c, settings, PlayniteModes.Desktop, null).Ok);
        var original = h.Last!;
        int observations = 0;
        var unknown = new PlayniteSessionDto { State = "idle", ProcessSnapshotUnavailable = true };

        var result = l.Switch(c, settings, gameRunning: false, displayId: null, stillKnownIdle: () =>
        {
            observations++;
            return PlayniteLauncherForegroundPolicy.HasKnownNoGame(unknown);
        });

        Assert.False(result.Ok);
        Assert.Equal("refused", result.Outcome);
        Assert.Contains("not confirmed idle", result.Message);
        Assert.Equal(0, original.CloseCalls);
        Assert.Equal(1, observations);
        Assert.Single(h.Starts);
        Assert.True(l.PaRuXLaunched);
        Assert.Equal(PlayniteModes.Desktop, l.LaunchedMode);

        unknown.ProcessSnapshotUnavailable = false;
        Assert.True(l.Switch(c, settings, false, null, () => PlayniteLauncherForegroundPolicy.HasKnownNoGame(unknown)).Ok);
        Assert.Equal(1, original.CloseCalls);
        Assert.Equal(PlayniteModes.Console, l.LaunchedMode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Switch_cannot_close_a_retired_process_or_focus_its_replacement(bool duringWait)
    {
        var (launcher, host, _, component, dir) = Make();
        try
        {
            var settings = new PlayniteSettingsDto();
            Assert.True(launcher.Launch(component, settings, PlayniteModes.Desktop, null).Ok);
            FakeHost.Proc original = host.Last!;
            void Replace()
            {
                original.ExitNow();
                Assert.True(launcher.Launch(component, settings, PlayniteModes.Console, null).Ok);
            }

            if (duringWait) original.OnWait = Replace;
            var result = launcher.Switch(component, settings, false, null, stillKnownIdle: () =>
            {
                if (!duringWait) Replace();
                return true;
            });

            Assert.Equal("refused", result.Outcome);
            Assert.Equal(duringWait ? 1 : 0, original.CloseCalls);
            Assert.Equal(0, host.Last!.CloseCalls);
            Assert.Equal(2, host.Starts.Count);
            Assert.Empty(host.Focused);
            Assert.Equal(PlayniteModes.Console, launcher.LaunchedMode);
        }
        finally { Directory.Delete(dir, recursive: true); }
    }

    [Fact]
    public void Switch_does_not_close_desktop_when_required_tv_is_disconnected()
    {
        var (l, h, _, c, _) = Make(displayConnected: false);
        var settings = new PlayniteSettingsDto { ConsoleOnlyWhenTargetConnected = true, TargetDisplayId = "TV1" };
        Assert.True(l.Launch(c, settings, PlayniteModes.Desktop, null).Ok);

        PlayniteLaunchResultDto result = l.Switch(c, settings, gameRunning: false, displayId: null);

        Assert.False(result.Ok);
        Assert.Equal("refused", result.Outcome);
        Assert.Contains("display", result.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.Single(h.Starts);
        Assert.Equal(0, h.Last!.CloseCalls);
        Assert.True(l.PaRuXLaunched);
        Assert.Equal(PlayniteModes.Desktop, l.LaunchedMode);
    }

    [Fact]
    public void Switch_does_not_close_desktop_when_fullscreen_executable_is_missing()
    {
        var (l, h, _, c, _) = Make();
        Assert.True(l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null).Ok);
        c.FullscreenExe = null;

        PlayniteLaunchResultDto result = l.Switch(c, new PlayniteSettingsDto(), gameRunning: false, displayId: null);

        Assert.False(result.Ok);
        Assert.Single(h.Starts);
        Assert.Equal(0, h.Last!.CloseCalls);
        Assert.True(l.PaRuXLaunched);
    }

    [Fact]
    public void Switch_does_not_close_desktop_when_playnite_was_skipped()
    {
        var (l, h, _, c, _) = Make();
        Assert.True(l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null).Ok);

        PlayniteLaunchResultDto result = l.Switch(c,
            new PlayniteSettingsDto { Skipped = true }, gameRunning: false, displayId: null);

        Assert.False(result.Ok);
        Assert.Single(h.Starts);
        Assert.Equal(0, h.Last!.CloseCalls);
        Assert.True(l.PaRuXLaunched);
    }

    [Fact]
    public void Switch_does_not_close_desktop_if_playnite_component_disappears()
    {
        var (l, h, _, c, _) = Make();
        Assert.True(l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null).Ok);
        c.Detected = false;

        PlayniteLaunchResultDto result = l.Switch(c, new PlayniteSettingsDto(), gameRunning: false, displayId: null);

        Assert.False(result.Ok);
        Assert.Single(h.Starts);
        Assert.Equal(0, h.Last!.CloseCalls);
        Assert.True(l.PaRuXLaunched);
    }

    [Fact]
    public void Switch_never_force_closes_a_playnite_that_ignores_the_close_request()
    {
        var (l, h, _, c, _) = Make();
        l.Launch(c, new PlayniteSettingsDto(), PlayniteModes.Desktop, null);
        h.Last!.ExitsOnClose = false;
        var r = l.Switch(c, new PlayniteSettingsDto(), false, null);
        Assert.False(r.Ok);
        Assert.Single(h.Starts);
    }
}

public sealed class PlayniteSettingsStoreTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "parux-pl-set-" + Guid.NewGuid().ToString("N") + ".json");
    public void Dispose() { try { File.Delete(_path); } catch (IOException) { } }

    [Fact]
    public void Defaults_have_ai_yield_on_and_desktop_mode()
    {
        var s = new PlayniteSettingsStore(_path).Get();
        Assert.True(s.AiYieldEnabled);
        Assert.Equal(PlayniteModes.Desktop, s.StartMode);
        Assert.False(s.Skipped);
    }

    [Fact]
    public void Saved_settings_survive_a_restart_and_invalid_values_are_refused()
    {
        var store = new PlayniteSettingsStore(_path);
        Assert.NotNull(store.Save(new PlayniteSettingsDto { AiYieldEnabled = false, StartMode = PlayniteModes.Console }).Saved);
        Assert.Null(store.Save(new PlayniteSettingsDto { StartMode = "weird" }).Saved);
        Assert.Null(store.Save(new PlayniteSettingsDto { FallbackWithoutDisplay = "hide" }).Saved);
        var again = new PlayniteSettingsStore(_path).Get();
        Assert.False(again.AiYieldEnabled);
        Assert.Equal(PlayniteModes.Console, again.StartMode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Saving_stale_preferences_cannot_reverse_a_newer_owner_skip_decision(bool skipped)
    {
        var store = new PlayniteSettingsStore(_path);
        Assert.True(store.SetSkipped(!skipped));
        PlayniteSettingsDto earlier = store.Get();
        earlier.StartMode = PlayniteModes.Console;
        earlier.ReturnToPaRuXOnClose = false;
        Assert.True(store.SetSkipped(skipped));

        var (saved, error) = store.Save(earlier);

        Assert.Null(error);
        Assert.NotNull(saved);
        Assert.Equal(skipped, saved!.Skipped);
        Assert.Equal(!skipped, earlier.Skipped);
        Assert.Equal(PlayniteModes.Console, saved.StartMode);
        Assert.False(saved.ReturnToPaRuXOnClose);
        var reloaded = new PlayniteSettingsStore(_path).Get();
        Assert.Equal(skipped, reloaded.Skipped);
        Assert.Equal(PlayniteModes.Console, reloaded.StartMode);
        Assert.False(reloaded.ReturnToPaRuXOnClose);
    }

    [Fact]
    public void A_damaged_file_means_defaults_and_is_not_overwritten_by_reading()
    {
        File.WriteAllText(_path, "{ not json");
        Assert.True(new PlayniteSettingsStore(_path).Get().AiYieldEnabled);
        Assert.Equal("{ not json", File.ReadAllText(_path));
    }
}

public sealed class PlayniteReturnWatchPolicyTests
{
    [Fact]
    public void A_playnite_that_exits_before_first_poll_still_triggers_return()
    {
        var status = new PlayniteStatusDto
        {
            Settings = new PlayniteSettingsDto { ReturnToPaRuXOnClose = true },
            Session = new PlayniteSessionDto
            {
                PaRuXLaunchedPlaynite = false,
                PaRuXLaunchedClosedCounter = 8
            }
        };

        Assert.True(PlayniteReturnWatchPolicy.ShouldBringForward(7, status));
    }

    [Fact]
    public void A_mode_switch_does_not_return_while_the_replacement_playnite_is_running()
    {
        var status = new PlayniteStatusDto
        {
            Session = new PlayniteSessionDto
            {
                PaRuXLaunchedPlaynite = true,
                PaRuXLaunchedClosedCounter = 12
            }
        };

        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(11, status));
        status.Session.PaRuXLaunchedPlaynite = false;
        status.Session.PaRuXLaunchedClosedCounter++;
        Assert.True(PlayniteReturnWatchPolicy.ShouldBringForward(12, status));
    }

    [Fact]
    public void A_game_surviving_playnite_close_defers_return_until_the_game_exits()
    {
        var status = new PlayniteStatusDto
        {
            Session = new PlayniteSessionDto
            {
                PaRuXLaunchedPlaynite = false,
                PaRuXLaunchedClosedCounter = 4,
                TrackedProcessCount = 1
            }
        };

        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(3, status));
        Assert.True(PlayniteReturnWatchPolicy.KeepPendingClose(3, status));

        status.Session.TrackedProcessCount = 0;

        Assert.True(PlayniteReturnWatchPolicy.ShouldBringForward(3, status));
        Assert.False(PlayniteReturnWatchPolicy.KeepPendingClose(3, status));
    }

    [Fact]
    public void Explicit_console_test_return_never_steals_focus_from_a_running_game()
    {
        var status = new PlayniteStatusDto
        {
            Settings = new PlayniteSettingsDto { ReturnToPaRuXOnClose = false },
            Session = new PlayniteSessionDto
            {
                PaRuXLaunchedClosedCounter = 9,
                PaRuXLaunchedPlaynite = false,
                TrackedProcessCount = 1
            }
        };

        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(8, status, forceReturn: true));
        Assert.True(PlayniteReturnWatchPolicy.KeepPendingClose(8, status, forceReturn: true));

        status.Session.TrackedProcessCount = 0;
        Assert.True(PlayniteReturnWatchPolicy.ShouldBringForward(8, status, forceReturn: true));
        Assert.False(PlayniteReturnWatchPolicy.KeepPendingClose(8, status, forceReturn: true));
    }

    [Fact]
    public void Explicit_console_test_requires_a_real_new_close_and_no_running_playnite()
    {
        var status = new PlayniteStatusDto
        {
            Settings = new PlayniteSettingsDto { ReturnToPaRuXOnClose = false },
            Session = new PlayniteSessionDto
            {
                PaRuXLaunchedClosedCounter = 5,
                PaRuXLaunchedPlaynite = true
            }
        };
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(4, status, forceReturn: true));
        status.Session.PaRuXLaunchedPlaynite = false;
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(null, status, forceReturn: true));
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(5, status, forceReturn: true));
        Assert.True(PlayniteReturnWatchPolicy.ShouldBringForward(4, status, forceReturn: true));
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(4, status)); // owner setting still respected by normal mode
    }

    [Fact]
    public void Owned_console_handoff_clears_on_verified_exit_even_when_auto_return_is_disabled()
    {
        var status = new PlayniteStatusDto
        {
            Settings = new PlayniteSettingsDto { ReturnToPaRuXOnClose = false },
            Session = new PlayniteSessionDto
            {
                PaRuXLaunchedClosedCounter = 18,
                TrackedProcessCount = 1
            }
        };
        Assert.False(PlayniteReturnWatchPolicy.OwnedCloseSettled(17, status));
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(17, status));
        status.Session.TrackedProcessCount = 0;
        Assert.True(PlayniteReturnWatchPolicy.OwnedCloseSettled(17, status));
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(17, status));
        Assert.False(PlayniteReturnWatchPolicy.OwnedCloseSettled(18, status));
        Assert.False(PlayniteReturnWatchPolicy.OwnedCloseSettled(null, status));
    }

    [Fact]
    public void User_managed_Playnite_closure_clears_state_but_never_authorizes_foreground()
    {
        var status = new PlayniteStatusDto
        {
            Session = new PlayniteSessionDto { PlayniteRunning = true, TrackedProcessCount = 0 }
        };
        Assert.False(PlayniteReturnWatchPolicy.ExternalCloseSettled(status, observedRunning: true));
        status.Session.PlayniteRunning = false;
        status.Session.TrackedProcessCount = 1; // a game outlived the launcher
        Assert.False(PlayniteReturnWatchPolicy.ExternalCloseSettled(status, observedRunning: true));
        status.Session.TrackedProcessCount = 0;
        Assert.True(PlayniteReturnWatchPolicy.ExternalCloseSettled(status, observedRunning: true));
        Assert.False(PlayniteReturnWatchPolicy.ExternalCloseSettled(status, observedRunning: false));
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(null, status));
    }

    [Fact]
    public void User_opened_playnite_stays_observed_beyond_the_idle_budget()
    {
        var status = new PlayniteStatusDto();
        Assert.False(PlayniteReturnWatchPolicy.HasActiveFrontendOrGames(null));
        Assert.False(PlayniteReturnWatchPolicy.HasActiveFrontendOrGames(status));
        status.Session.PlayniteRunning = true;
        Assert.True(PlayniteReturnWatchPolicy.HasActiveFrontendOrGames(status));
        status.Session.PlayniteRunning = false;
        status.Component.Running = true;
        Assert.True(PlayniteReturnWatchPolicy.HasActiveFrontendOrGames(status));
        Assert.False(PlayniteReturnWatchPolicy.ExternalCloseSettled(status, observedRunning: true));
        status.Component.Running = false;
        status.Session.TrackedProcessCount = 1;
        Assert.True(PlayniteReturnWatchPolicy.HasActiveFrontendOrGames(status));
        status.Session.TrackedProcessCount = 0;
        Assert.False(PlayniteReturnWatchPolicy.HasActiveFrontendOrGames(status));
        Assert.True(PlayniteReturnWatchPolicy.ExternalCloseSettled(status, observedRunning: true));
    }

    [Fact]
    public void A_different_running_playnite_prevents_foreground_return_even_after_owned_close()
    {
        var status = new PlayniteStatusDto
        {
            Settings = new PlayniteSettingsDto { ReturnToPaRuXOnClose = true },
            Session = new PlayniteSessionDto { PaRuXLaunchedClosedCounter = 4, PlayniteRunning = true }
        };
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(3, status));
        Assert.False(PlayniteReturnWatchPolicy.OwnedCloseSettled(3, status));
        status.Session.PlayniteRunning = false;
        status.Component.Running = true;
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(3, status));
        Assert.False(PlayniteReturnWatchPolicy.OwnedCloseSettled(3, status));
        status.Component.Running = false;
        Assert.True(PlayniteReturnWatchPolicy.ShouldBringForward(3, status));
        Assert.True(PlayniteReturnWatchPolicy.OwnedCloseSettled(3, status));
    }

    [Fact]
    public void Return_is_refused_when_disabled_or_counter_unknown_or_unchanged()
    {
        var status = new PlayniteStatusDto
        {
            Settings = new PlayniteSettingsDto { ReturnToPaRuXOnClose = false },
            Session = new PlayniteSessionDto { PaRuXLaunchedClosedCounter = 3 }
        };

        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(2, status));
        status.Settings.ReturnToPaRuXOnClose = true;
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(null, status));
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(3, status));
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(4, status));
        Assert.False(PlayniteReturnWatchPolicy.ShouldBringForward(2, null));
    }
}

public sealed class PlayniteInstallerTests : IDisposable
{
    private const string Url = "https://github.com/JosefNemec/Playnite/releases/download/10.65/Playnite1065.exe";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "parux-pl-inst-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { try { Directory.Delete(_root, true); } catch (IOException) { } }

    private static string ReleaseJson(string? digest, string tag = "10.65", string url = Url, bool prerelease = false, string name = "Playnite1065.exe", int size = 5) =>
        "{\"tag_name\":\"" + tag + "\",\"prerelease\":" + (prerelease ? "true" : "false") + ",\"draft\":false,\"assets\":[" +
        "{\"name\":\"10.65.7z\",\"size\":9,\"browser_download_url\":\"https://github.com/JosefNemec/Playnite/releases/download/10.65/10.65.7z\"}," +
        "{\"name\":\"" + name + "\",\"size\":" + size + ",\"digest\":" + (digest is null ? "null" : "\"" + digest + "\"") +
        ",\"browser_download_url\":\"" + url + "\"}]}";

    private sealed class Handler : HttpMessageHandler
    {
        public string Release = "";
        public byte[] Payload = Array.Empty<byte>();
        public int Downloads;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri!.Host == "api.github.com")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Release), RequestMessage = request });
            Downloads++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Payload), RequestMessage = request });
        }
    }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private (PlayniteInstaller I, Handler H, List<string[]> Runs) Make(byte[] payload, string? digest, bool makeInstallerCreateFiles = true)
    {
        var h = new Handler { Payload = payload, Release = ReleaseJson(digest, size: payload.Length) };
        var runs = new List<string[]>();
        string target = Path.Combine(_root, "Playnite");
        var installer = new PlayniteInstaller(new HttpClient(h), target, Path.Combine(_root, "work"), (exe, args, ct) =>
        {
            runs.Add(args);
            if (makeInstallerCreateFiles) { Directory.CreateDirectory(target); File.WriteAllBytes(Path.Combine(target, "Playnite.DesktopApp.exe"), new byte[] { 1 }); }
            return Task.FromResult(0);
        });
        return (installer, h, runs);
    }

    [Fact]
    public void Parser_picks_the_installer_with_its_published_checksum()
    {
        PlayniteInstallPlanDto p = PlayniteReleaseParser.Parse(ReleaseJson("sha256:" + new string('a', 64)), @"C:\t");
        Assert.True(p.Available);
        Assert.Equal("10.65", p.Version);
        Assert.Equal("Playnite1065.exe", p.AssetName);
        Assert.Equal(new string('a', 64), p.Sha256);
    }

    [Fact]
    public void Parser_reports_a_release_without_checksum_as_unverifiable()
    {
        PlayniteInstallPlanDto p = PlayniteReleaseParser.Parse(ReleaseJson(null), @"C:\t");
        Assert.True(p.Available);
        Assert.Null(p.Sha256);
        Assert.NotNull(p.Message);
    }

    [Fact]
    public void Parser_refuses_prereleases_untrusted_hosts_and_missing_installers()
    {
        Assert.False(PlayniteReleaseParser.Parse(ReleaseJson(null, prerelease: true), "x").Available);
        Assert.False(PlayniteReleaseParser.Parse(ReleaseJson(null, url: "https://evil.example/Playnite1065.exe"), "x").Available);
        Assert.False(PlayniteReleaseParser.Parse(ReleaseJson(null, url: "https://github.com/other/repo/releases/download/1/Playnite1065.exe"), "x").Available);
        Assert.False(PlayniteReleaseParser.Parse(ReleaseJson(null, url: "http://github.com/JosefNemec/Playnite/releases/download/10.65/Playnite1065.exe"), "x").Available);
        Assert.False(PlayniteReleaseParser.Parse(ReleaseJson(null, name: "Other.exe"), "x").Available);
        Assert.False(PlayniteReleaseParser.Parse("{ nope", "x").Available);
    }

    [Fact]
    public async Task Verified_download_runs_the_per_user_installer_once()
    {
        byte[] payload = Encoding.ASCII.GetBytes("hello");
        var (i, h, runs) = Make(payload, "sha256:" + Sha(payload));
        await i.InstallAsync(new PlayniteInstallRequest { Consent = true, Version = "10.65", Sha256 = Sha(payload) }, CancellationToken.None);
        Assert.Equal("completed", i.Status.Stage);
        string[] args = Assert.Single(runs);
        Assert.Contains("/CURRENTUSER", args);
        Assert.Contains(args, a => a.StartsWith("/DIR=", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(_root, "work", "Playnite1065.exe")));
    }

    [Fact]
    public async Task Checksum_mismatch_deletes_the_file_and_never_runs_the_installer()
    {
        byte[] payload = Encoding.ASCII.GetBytes("hello");
        var (i, h, runs) = Make(payload, "sha256:" + new string('b', 64));
        await i.InstallAsync(new PlayniteInstallRequest { Consent = true, Version = "10.65", Sha256 = new string('b', 64) }, CancellationToken.None);
        Assert.Equal("failed", i.Status.Stage);
        Assert.Empty(runs);
        Assert.False(File.Exists(Path.Combine(_root, "work", "Playnite1065.exe")));
    }

    [Fact]
    public async Task A_checksum_the_owner_did_not_confirm_is_refused_before_downloading()
    {
        byte[] payload = Encoding.ASCII.GetBytes("hello");
        var (i, h, runs) = Make(payload, "sha256:" + Sha(payload));
        await i.InstallAsync(new PlayniteInstallRequest { Consent = true, Version = "10.65", Sha256 = new string('c', 64) }, CancellationToken.None);
        Assert.Equal("failed", i.Status.Stage);
        Assert.Equal(0, h.Downloads);
        Assert.Empty(runs);
    }

    [Fact]
    public async Task Release_without_checksum_needs_explicit_unverified_acceptance()
    {
        byte[] payload = Encoding.ASCII.GetBytes("hello");
        var (i, h, runs) = Make(payload, null);
        await i.InstallAsync(new PlayniteInstallRequest { Consent = true, Version = "10.65" }, CancellationToken.None);
        Assert.Equal("failed", i.Status.Stage);
        Assert.Equal(0, h.Downloads);
        await i.InstallAsync(new PlayniteInstallRequest { Consent = true, Version = "10.65", AcceptUnverified = true }, CancellationToken.None);
        Assert.Equal("completed", i.Status.Stage);
        Assert.Single(runs);
    }

    [Fact]
    public async Task A_version_that_changed_since_the_owner_confirmed_is_refused()
    {
        byte[] payload = Encoding.ASCII.GetBytes("hello");
        var (i, h, runs) = Make(payload, "sha256:" + Sha(payload));
        await i.InstallAsync(new PlayniteInstallRequest { Consent = true, Version = "10.60", Sha256 = Sha(payload) }, CancellationToken.None);
        Assert.Equal("failed", i.Status.Stage);
        Assert.Empty(runs);
    }

    [Fact]
    public async Task An_existing_playnite_folder_is_never_overwritten()
    {
        byte[] payload = Encoding.ASCII.GetBytes("hello");
        var (i, h, runs) = Make(payload, "sha256:" + Sha(payload));
        Directory.CreateDirectory(Path.Combine(_root, "Playnite"));
        File.WriteAllText(Path.Combine(_root, "Playnite", "mine.txt"), "x");
        PlayniteInstallPlanDto plan = await i.ResolveAsync(CancellationToken.None);
        Assert.False(plan.Available);
        await i.InstallAsync(new PlayniteInstallRequest { Consent = true, Version = "10.65", Sha256 = Sha(payload) }, CancellationToken.None);
        Assert.Equal("failed", i.Status.Stage);
        Assert.Empty(runs);
        Assert.Equal(0, h.Downloads);
    }

    [Fact]
    public void Begin_without_consent_is_refused()
    {
        var (i, _, runs) = Make(new byte[] { 1 }, null);
        Assert.NotNull(i.Begin(new PlayniteInstallRequest { Consent = false, Version = "10.65" }));
        Assert.Empty(runs);
    }

    [Fact]
    public async Task Installer_that_fails_or_leaves_nothing_is_reported_as_failed()
    {
        byte[] payload = Encoding.ASCII.GetBytes("hello");
        var (i, _, runs) = Make(payload, "sha256:" + Sha(payload), makeInstallerCreateFiles: false);
        await i.InstallAsync(new PlayniteInstallRequest { Consent = true, Version = "10.65", Sha256 = Sha(payload) }, CancellationToken.None);
        Assert.Equal("failed", i.Status.Stage);
        Assert.Single(runs);
    }
}
