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
    public void Device_and_game_profile_actions_share_exact_projection_and_guided_Y_keeps_both_sticks()
    {
        string source = Read();
        Assert.Contains("OnDetected = d => FillGuidedVerticalInversion(RawMappingWizardModel.StickUpNeedsInvert(d))", source);
        Assert.Contains("_rawInvertRightY.IsChecked = invert;", source);
        Assert.Contains("_rawInvertX.IsChecked = loaded.InvertLeftX;", source);
        Assert.Contains("_rawInvertRightX.IsChecked = loaded.InvertRightX;", source);
        Assert.Contains("_rawInvertY.IsChecked = loaded.InvertLeftY;", source);
        Assert.Contains("_rawInvertRightY.IsChecked = loaded.InvertRightY;", source);
        Assert.Contains("InvertRightX = _rawInvertRightX.IsChecked == true", source);
        Assert.Contains("InvertRightY = _rawInvertRightY.IsChecked == true", source);
        Assert.Contains("Profiles.Save(game, device, mapping, out _)", source);
        Assert.Contains("new RawPadMappingStore().Save(id, mapping, out string? saveError)", source);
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
