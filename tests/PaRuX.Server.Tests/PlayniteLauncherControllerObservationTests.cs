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

    [Theory]
    [InlineData(0, true, "No Windows raw controllers matched")]
    [InlineData(0, false, "raw controller availability could not be verified")]
    [InlineData(2, false, "inventory check was incomplete")]
    [InlineData(1, true, "Windows raw controllers detected for PaRuX: 1.")]
    [InlineData(16, false, "Windows raw controllers detected for PaRuX: 16.")]
    [InlineData(17, true, "raw controller availability could not be verified")]
    public void Independent_windows_inventories_do_not_infer_absent_xinput_means_no_controller(
        int count, bool complete, string expected)
    {
        var describe = typeof(PlayniteLauncherControllerObservation)
            .GetMethod("DescribeBoth", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert.NotNull(describe);
        int reads = 0;
        Func<int, uint> xinput = _ => 1167u;
        Func<(int, bool)> raw = () => { reads++; return (count, complete); };
        string actual = Assert.IsType<string>(describe.Invoke(null, [xinput, raw, (Func<string, string, string>)En]));
        Assert.Contains("No XInput controllers were detected.", actual);
        Assert.Contains(expected, actual);
        Assert.Contains("inventories can include the same device", actual);
        Assert.Contains("Button bindings and Playnite input were not tested.", actual);
        Assert.DoesNotContain("Other controller types", actual);
        Assert.Equal(1, reads);
    }

    [Fact]
    public void Raw_inventory_fault_keeps_observed_XInput_slots_without_throwing()
    {
        int rawReads = 0;
        string text = PlayniteLauncherControllerObservation.DescribeBoth(
            slot => slot == 1 ? 0u : 1167u,
            () => { rawReads++; throw new InvalidOperationException("private native detail"); }, En);
        Assert.Equal(1, rawReads);
        Assert.Contains("XInput slots detected: 2.", text);
        Assert.Contains("Windows raw controller availability could not be verified.", text);
        Assert.DoesNotContain("private native detail", text);
    }

    [Fact]
    public void Later_XInput_probe_fault_keeps_observed_slots_and_reads_raw_inventory_once()
    {
        int slots = 0, rawReads = 0;
        string text = PlayniteLauncherControllerObservation.DescribeBoth(
            slot =>
            {
                slots++;
                if (slot == 2) throw new InvalidOperationException("private native detail");
                return slot == 1 ? 0u : 1167u;
            },
            () => { rawReads++; return (1, true); }, En);
        Assert.Equal(3, slots);
        Assert.Equal(1, rawReads);
        Assert.Contains("XInput slots detected: 2. Some slots could not be checked.", text);
        Assert.Contains("Windows raw controllers detected for PaRuX: 1.", text);
        Assert.DoesNotContain("private native detail", text);
    }

    [Fact]
    public void First_XInput_probe_fault_does_not_infer_absence_from_a_raw_positive()
    {
        string text = PlayniteLauncherControllerObservation.DescribeBoth(
            _ => throw new InvalidOperationException("private native detail"), () => (1, true), En);
        Assert.Contains("XInput controller availability could not be verified.", text);
        Assert.Contains("Windows raw controllers detected for PaRuX: 1.", text);
        Assert.DoesNotContain("No XInput controllers", text);
    }

    [Fact]
    public void Launcher_checks_only_from_its_existing_settings_and_clears_a_retired_observation()
    {
        string launcher = Read("Views", "PlayniteLauncherSurface.cs");
        int show = launcher.IndexOf("private async Task CheckXInputAsync()", StringComparison.Ordinal);
        Assert.True(show >= 0);
        string action = launcher[show..launcher.IndexOf("private ToggleSwitch Toggle(", show, StringComparison.Ordinal)];
        Assert.Contains("!_disposed && _page == Page.Settings && visit == _focusEpoch", action);
        Assert.Contains("Task.Run(() => ConsoleRawPadNavigator.ObserveControllerConnections(T))", action);
        Assert.Contains("_controllerObservationBusy", action);
        int failure = action.IndexOf("catch (Exception ex) when (ex is not OutOfMemoryException)", StringComparison.Ordinal);
        int release = action.IndexOf("finally", StringComparison.Ordinal);
        Assert.True(failure >= 0 && release > failure);
        Assert.Contains("!_disposed && _page == Page.Settings && visit == _focusEpoch", action[failure..release]);
        Assert.Contains("PlayniteLauncherControllerObservation.DescribeBoth(null, null, T)", action[failure..release]);
        Assert.DoesNotContain("ex.Message", action[failure..release]);
        Assert.DoesNotContain("PlayniteClient", action);
        Assert.DoesNotContain("SettingsStore", action);
        Assert.Contains("Plain(\"CheckXInput\", T(\"Check controller connections\", \"Verifica controller collegati\"), CheckXInputAsync)", launcher);
        int leave = launcher.IndexOf("if (_page == Page.Settings && page != Page.Settings)", StringComparison.Ordinal);
        Assert.True(leave >= 0);
        int nextFocusEpoch = launcher.IndexOf("_focusEpoch++", leave, StringComparison.Ordinal);
        Assert.True(nextFocusEpoch > leave);
        Assert.Contains("_controllerObservation.Text = string.Empty;", launcher[leave..nextFocusEpoch]);
        string navigator = Read("Services", "ConsoleRawPadNavigator.cs");
        int begin = navigator.IndexOf("internal static string ObserveControllerConnections(", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string probe = navigator[begin..navigator.IndexOf("private static bool TryReadXInput(", begin, StringComparison.Ordinal)];
        Assert.Contains("slot => XInputGetState((uint)slot, out _)", probe);
        Assert.Contains("WindowsRawGamepadSource.ReadSetupInventory()", probe);
        Assert.Contains("return (inventory.Devices.Count, inventory.Complete);", probe);
        Assert.DoesNotContain(".Id", probe);
        Assert.DoesNotContain(".Name", probe);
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
