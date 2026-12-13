using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ControllerMappingSelectionWiringTests
{
    [Fact]
    public void Selection_changes_retire_guided_mapping_and_refresh_preserves_the_exact_pad()
    {
        string panel = ReadView("GamingDevicesPanel.cs");
        string wizard = ReadView("ControllerMappingWizard.cs");
        Assert.Contains("if (!_refreshingRawDeviceChoices) _onRawEditorSelectionChanged?.Invoke(false);", panel);
        Assert.Contains("string.Equals(previous, device.Id, StringComparison.Ordinal)", panel);
        Assert.Contains("if (!string.Equals(previous, SelectedDeviceId, StringComparison.Ordinal))", panel);
        Assert.Contains("wizard.StopForSelectionChange()", panel);
        Assert.Contains("if (liveToggle.IsOn && !liveView.Start(SelectedDeviceId))", panel);
        Assert.Contains("liveToggle.IsOn = false;", panel);
        Assert.Contains("The boxes still contain the previous edits", panel);
        Assert.Contains("if (_source is null || _preset is null || _applyPreset is null) return;", wizard);
        Assert.Contains("_applyPreset = null;", wizard);
    }

    private static string ReadView(string name)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "PaRuX.sln"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        return File.ReadAllText(Path.Combine(dir, "src", "PaRuX.App", "Views", name));
    }
}
