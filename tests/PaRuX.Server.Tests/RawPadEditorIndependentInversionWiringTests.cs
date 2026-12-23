using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RawPadEditorIndependentInversionWiringTests
{
    [Fact]
    public void The_existing_raw_editor_places_and_names_both_right_stick_inversion_controls()
    {
        string source = Read();
        Assert.Contains("_rawInvertRightY.Content = T(\"Invert right stick Y\", \"Inverti Y levetta destra\");", source);
        Assert.Contains("rawFlags.Children.Add(_rawInvertRightY);", source);
        Assert.Contains("\"GameDevices_RawMapping_InvertRightY_CheckBox\"", source);
        Assert.Contains("_rawInvertRightX.Content = T(\"Invert right stick X\", \"Inverti X levetta destra\");", source);
        Assert.Contains("rowC.Children.Add(_rawInvertRightX);", source);
        Assert.Contains("\"GameDevices_RawMapping_InvertRightX_CheckBox\"", source);
        Assert.Contains("_rawInvertY.Content = T(\"Invert left stick Y\", \"Inverti Y levetta sinistra\");", source);
        Assert.Contains("_rawInvertX.Content = T(\"Invert left stick X\", \"Inverti X levetta sinistra\");", source);
    }

    [Fact]
    public void Device_and_game_profile_actions_share_exact_independent_projection()
    {
        string source = Read();
        Assert.Contains("_rawInvertX.IsChecked = loaded.InvertLeftX;", source);
        Assert.Contains("_rawInvertRightX.IsChecked = loaded.InvertRightX;", source);
        Assert.Contains("_rawInvertY.IsChecked = loaded.InvertLeftY;", source);
        Assert.Contains("_rawInvertRightY.IsChecked = loaded.InvertRightY;", source);
        Assert.Contains("InvertRightX = _rawInvertRightX.IsChecked == true", source);
        Assert.Contains("InvertRightY = _rawInvertRightY.IsChecked == true", source);
        // Both saves now run behind the guard that refuses to flatten an unrepresentable stored mapping (1cb99056d).
        Assert.Contains("var profiles = VirtualPadActivationController.Current.Profiles;", source);
        Assert.Contains("() => profiles.Save(game, device, mapping, out _)", source);
        Assert.Contains("var store = new RawPadMappingStore();", source);
        Assert.Contains("() => store.Save(id, mapping, out saveError)", source);
        Assert.Equal(2, source.Split("RawMappingWizardModel.SaveWithoutFlatteningStoredButtons(").Length - 1);
    }

    [Fact]
    public void Each_guided_up_step_teaches_only_its_own_stick_polarity()
    {
        string source = Read().ReplaceLineEndings("\n");
        Assert.Contains("new MappingStep(\"the left stick up\", \"la levetta sinistra in su\", _rawLy, false)\n"
            + "                { Control = WizardControl.StickUp, OnDetected = d => FillGuidedVerticalInversion(left: true, RawMappingWizardModel.StickUpNeedsInvert(d)) },", source);
        Assert.Contains("new MappingStep(\"the right stick up\", \"la levetta destra in su\", _rawRy, false)\n"
            + "                { Control = WizardControl.StickUp, OnDetected = d => FillGuidedVerticalInversion(left: false, RawMappingWizardModel.StickUpNeedsInvert(d)) },", source);
        Assert.Contains("if (left) _rawInvertY.IsChecked = invert;\n        else _rawInvertRightY.IsChecked = invert;", source);
    }

    private static string Read()
    {
        string path = Path.Combine("src", "PaRuX.App", "Views", "GamingDevicesPanel.cs");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }
}
