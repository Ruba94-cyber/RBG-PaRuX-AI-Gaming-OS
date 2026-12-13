using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConsoleComponentsReviewSourceTests
{
    [Fact]
    public void Optional_component_reviews_retire_when_hidden_and_cannot_cancel_a_global_install()
    {
        const string relative = "src/PaRuX.App/Views/ConsoleComponentsPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("Root.Unloaded +=", view);
        Assert.Contains("VisualTreeHelper.GetParent(node)", view);
        Assert.Contains("UnregisterPropertyChangedCallback", view);
        Assert.Contains("revision != _reviewRevision", view);
        Assert.Contains("() => InstallThemeAsync(plan)", view);
        Assert.Contains("PlayniteSetupFlow.InstallAsync(plan,", view);
        Assert.DoesNotContain("CancelThemeInstallAsync(", view);
    }
}
