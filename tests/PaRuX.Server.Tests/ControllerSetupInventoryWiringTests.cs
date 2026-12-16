using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ControllerSetupInventoryWiringTests
{
    [Fact]
    public void Both_setup_buttons_use_the_same_desktop_read_only_probe()
    {
        string view = Read("Views", "GamingDevicesPanel.cs");
        Assert.Contains("DetectRawAsync() => DetectControllersAsync(guided: false)", view);
        Assert.Contains("\"GameDevices_Guided_Detect_Button\", () => DetectControllersAsync(guided: true)", view);
        Assert.Contains("WindowsRawGamepadSource.ReadSetupInventory()", view);
        Assert.Contains("(inventory.Devices.Count, inventory.Complete), T", view);
        Assert.DoesNotContain("CountXInputPadsAsync", view);
        Assert.DoesNotContain("GetControllersAsync()", view);
    }

    [Fact]
    public void An_older_setup_scan_cannot_publish_after_a_newer_check_or_unload()
    {
        string view = Read("Views", "GamingDevicesPanel.cs");
        Assert.Contains("Unloaded += (_, _) =>\n        {\n            _controllerDetectionVisit++;", view);
        Assert.Contains("long visit = ++_controllerDetectionVisit", view);
        Assert.Contains("await Task.Delay(350);\n            if (!IsLoaded || visit != _controllerDetectionVisit) return;", view);
        Assert.Contains("if (!IsLoaded || visit != _controllerDetectionVisit) return;\n\n        string summary", view);
        Assert.Contains("PublishRawDeviceChoices(inventory.Devices);", view);
        Assert.Contains("matches.Length == 1", view);
        Assert.Contains("matches.Length > 1", view);
        Assert.DoesNotContain("_detected[0]", view);
    }

    private static string Read(string folder, string name)
    {
        string relative = Path.Combine("src", "PaRuX.App", folder, name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative)).Replace("\r\n", "\n");
    }
}
