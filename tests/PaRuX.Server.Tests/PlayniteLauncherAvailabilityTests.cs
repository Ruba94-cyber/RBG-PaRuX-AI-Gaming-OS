using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteLauncherAvailabilityTests
{
    [Theory]
    [InlineData(true, false, null, null, false, false)]
    [InlineData(true, false, "desktop.exe", null, true, false)]
    [InlineData(true, false, null, "fullscreen.exe", false, true)]
    [InlineData(true, false, "desktop.exe", "fullscreen.exe", true, true)]
    [InlineData(true, false, " ", "\t", false, false)]
    [InlineData(true, true, "desktop.exe", "fullscreen.exe", false, false)]
    [InlineData(false, false, "desktop.exe", "fullscreen.exe", false, false)]
    public void Detected_modes_are_independent_and_repair_stays_visible_until_both_exist(
        bool detected, bool skipped, string? desktop, string? fullscreen, bool canDesktop, bool canConsole)
    {
        var status = Status(detected, skipped, desktop, fullscreen);
        var available = PlayniteLauncherAvailability.FromStatus(status);

        Assert.True(available.StatusKnown);
        Assert.Equal(skipped, available.Skipped);
        Assert.Equal(canDesktop, available.CanLaunch(PlayniteModes.Desktop));
        Assert.Equal(canConsole, available.CanLaunch(PlayniteModes.Console));
        Assert.False(available.CanLaunch("invalid"));
        Assert.Equal(canDesktop != canConsole, available.IsPartial);
        Assert.Equal(!canDesktop || !canConsole, available.ShowSetup);
        Assert.Equal(PlayniteModes.Desktop, status.Settings.StartMode); // no rewrite or automatic mode selection
    }

    [Theory]
    [InlineData(true, PlayniteModes.Desktop, "desktop.exe", "fullscreen.exe", true)]
    [InlineData(true, PlayniteModes.Console, "desktop.exe", "fullscreen.exe", true)]
    [InlineData(true, PlayniteModes.Console, "desktop.exe", null, true)]
    [InlineData(true, PlayniteModes.Desktop, null, "fullscreen.exe", true)]
    [InlineData(true, PlayniteModes.Console, null, "fullscreen.exe", false)]
    [InlineData(true, PlayniteModes.Desktop, "desktop.exe", null, false)]
    [InlineData(true, null, "desktop.exe", "fullscreen.exe", false)]
    [InlineData(true, "unknown", "desktop.exe", "fullscreen.exe", false)]
    [InlineData(false, PlayniteModes.Console, "desktop.exe", "fullscreen.exe", false)]
    public void Switch_requires_owner_known_current_mode_and_exact_opposite_executable(
        bool owned, string? current, string? desktop, string? fullscreen, bool canSwitch)
    {
        var status = Status(true, false, desktop, fullscreen);
        status.Session.PaRuXLaunchedPlaynite = owned;
        status.Session.LaunchedMode = current;
        Assert.Equal(canSwitch, PlayniteLauncherAvailability.FromStatus(status).CanSwitch);
        status.Component.Skipped = true;
        Assert.False(PlayniteLauncherAvailability.FromStatus(status).CanSwitch);
    }

    [Fact]
    public void Unknown_status_has_no_launch_or_switch_evidence()
    {
        var available = PlayniteLauncherAvailability.FromStatus(null);
        Assert.False(available.StatusKnown);
        Assert.False(available.CanLaunch(PlayniteModes.Desktop));
        Assert.False(available.CanLaunch(PlayniteModes.Console));
        Assert.False(available.CanSwitch);
        Assert.True(available.ShowSetup);
    }

    [Fact]
    public void Source_checks_current_mode_before_dispatch_and_updates_console_state_only_after_success()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "PaRuX.App"))) root = root.Parent;
        Assert.NotNull(root);
        string app = Path.Combine(root.FullName, "src", "PaRuX.App");
        string view = File.ReadAllText(Path.Combine(app, "Views", "PlayniteLauncherSurface.cs"));
        int launchStart = view.IndexOf("private async Task LaunchAsync(", StringComparison.Ordinal);
        int switchStart = view.IndexOf("private async Task SwitchAsync(", StringComparison.Ordinal);
        Assert.True(launchStart >= 0 && switchStart > launchStart);
        string launch = view[launchStart..switchStart];
        AssertOrdered(launch, "await ReadActionStatusAsync()", "if (!available.CanLaunch(mode))",
            "return;", "PlayniteClient.Current.LaunchAsync(", "if (ok && !_disposed)", "SetPlayniteConsoleLauncherActive(");
        // Assert the refusal itself returns before the call, not merely an earlier guard.
        string refused = launch[launch.IndexOf("if (!available.CanLaunch(mode))", StringComparison.Ordinal)..];
        AssertOrdered(refused, "return;", "PlayniteClient.Current.LaunchAsync(");
        Assert.Contains("GetLiveStatusAsync(_lifetime.Token)", view, StringComparison.Ordinal);
        AssertOrdered(view[switchStart..], "await ReadActionStatusAsync()", ".CanSwitch", "PlayniteClient.Current.SwitchAsync(");
        Assert.Contains("_setup.Visibility = available.ShowSetup", view, StringComparison.Ordinal);
        Assert.Contains("una modalità di avvio trovata", view, StringComparison.Ordinal);

        string interop = File.ReadAllText(Path.Combine(app, "MainWindow.PlayniteLauncher.cs"));
        Assert.DoesNotContain("_playniteConsoleLauncherActive = action", interop, StringComparison.Ordinal);
        string startup = File.ReadAllText(Path.Combine(app, "MainWindow.PlayniteStartup.cs"));
        int padSwitch = startup.IndexOf("private async Task PadSwitchPlayniteAsync()", StringComparison.Ordinal);
        Assert.True(padSwitch >= 0);
        AssertOrdered(startup[padSwitch..], "GetLiveStatusAsync()", ".CanSwitch", "PlayniteClient.Current.SwitchAsync(");
    }

    private static void AssertOrdered(string source, params string[] probes)
    {
        int position = 0;
        foreach (string probe in probes)
        {
            int found = source.IndexOf(probe, position, StringComparison.Ordinal);
            Assert.True(found >= 0, "Missing ordered source marker: " + probe);
            position = found + probe.Length;
        }
    }

    private static PlayniteStatusDto Status(bool detected, bool skipped, string? desktop, string? fullscreen) => new()
    {
        Component = new PlayniteComponentDto { Detected = detected, Skipped = skipped, DesktopExe = desktop, FullscreenExe = fullscreen }
    };
}
