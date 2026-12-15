using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class PlayniteLauncherControllerObservationTests
{
    private static string En(string en, string it) => en;
    private static string It(string en, string it) => it;

    [Fact]
    public void Reads_each_slot_once_and_only_shows_confirmed_slot_numbers()
    {
        var seen = new List<int>();
        string text = PlayniteLauncherControllerObservation.Describe(slot =>
        {
            seen.Add(slot);
            return slot is 0 or 3 ? 0u : 1167u;
        }, En);
        Assert.Equal(new[] { 0, 1, 2, 3 }, seen);
        Assert.Equal("XInput slots detected: 1, 4. Other controller types and Playnite input were not tested.", text);
    }

    [Fact]
    public void No_controllers_requires_an_explicit_absent_response_from_all_slots()
    {
        string absent = PlayniteLauncherControllerObservation.Describe(_ => 1167, It);
        Assert.Equal("Nessun controller XInput rilevato. Gli altri tipi di controller e l’input in Playnite non sono stati verificati.", absent);
        string unknown = PlayniteLauncherControllerObservation.Describe(slot => slot == 1 ? 5u : 1167u, It);
        Assert.Equal("Impossibile verificare la disponibilità dei controller XInput.", unknown);
        Assert.Equal(unknown, PlayniteLauncherControllerObservation.Describe(null, It));
    }

    [Fact]
    public void Partial_observation_keeps_only_positive_slots_and_explains_the_limit()
    {
        string partial = PlayniteLauncherControllerObservation.Describe(slot => slot switch
        { 1 => 0u, 3 => 108u, _ => 1167u }, En);
        Assert.Equal("XInput slots detected: 2. Some slots could not be checked. Other controller types and Playnite input were not tested.", partial);
    }

    [Fact]
    public void Missing_runtime_is_not_no_connected_pad_and_does_not_retry()
    {
        int calls = 0;
        string text = PlayniteLauncherControllerObservation.Describe(_ =>
        {
            calls++;
            throw new DllNotFoundException("private fixture native detail");
        }, En);
        Assert.Equal(1, calls);
        Assert.Equal("XInput controller availability could not be verified.", text);
    }

    [Fact]
    public void Launcher_checks_only_from_its_existing_settings_and_clears_a_retired_observation()
    {
        string launcher = Read("Views", "PlayniteLauncherSurface.cs");
        int show = launcher.IndexOf("private async Task CheckXInputAsync()", StringComparison.Ordinal);
        Assert.True(show >= 0);
        string action = launcher[show..launcher.IndexOf("private ToggleSwitch Toggle(", show, StringComparison.Ordinal)];
        Assert.Contains("!_disposed && _page == Page.Settings && visit == _focusEpoch", action);
        Assert.Contains("Task.Run(() => ConsoleRawPadNavigator.ObserveXInputSlots(T))", action);
        Assert.Contains("_controllerObservationBusy", action);
        Assert.DoesNotContain("PlayniteClient", action);
        Assert.DoesNotContain("SettingsStore", action);
        Assert.Contains("Plain(\"CheckXInput\", T(\"Check XInput controllers\", \"Verifica controller XInput\"), CheckXInputAsync)", launcher);
        Assert.Contains("if (_page == Page.Settings && page != Page.Settings)\n                _controllerObservation.Text = string.Empty;", launcher);
        string navigator = Read("Services", "ConsoleRawPadNavigator.cs");
        int begin = navigator.IndexOf("internal static string ObserveXInputSlots(", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string probe = navigator[begin..navigator.IndexOf("private static bool TryReadXInput(", begin, StringComparison.Ordinal)];
        Assert.Contains("OperatingSystem.IsWindows() ? slot => XInputGetState((uint)slot, out _) : null", probe);
        Assert.DoesNotContain("Dispatch(", probe);
    }

    private static string Read(string folder, string name)
    {
        string relative = Path.Combine("src", "PaRuX.App", folder, name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
