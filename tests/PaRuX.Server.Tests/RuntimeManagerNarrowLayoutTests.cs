using Xunit;

namespace PaRuX.Server.Tests;

public sealed class RuntimeManagerNarrowLayoutTests
{
    [Theory]
    [InlineData("BuildPhysicalContextSection()", "BuildExecutionProfileSection()", "controls", "_contextLength", "apply", "reset")]
    [InlineData("BuildExecutionProfileSection()", "BuildPluginBundleSection()", "controls", "_executionQuality", "apply", "refresh")]
    [InlineData("BuildPluginBundleSection()", "RefreshContextOptionsAsync(", "pathRow", "_pluginBundlePath", "browse", "inspect")]
    [InlineData("BuildPluginBundleSection()", "RefreshContextOptionsAsync(", "installRow", "install", "refreshTrust", null)]
    public void Runtime_action_rows_wrap_without_reordering_their_controls(string section, string next,
        string row, string first, string second, string? third)
    {
        string source = ReadView();
        int start = source.IndexOf("private UIElement " + section, StringComparison.Ordinal);
        int end = source.IndexOf(next, start + section.Length, StringComparison.Ordinal);
        string body = source[start..end];
        int panel = body.IndexOf("var " + row + " = new WrapRowPanel", StringComparison.Ordinal);
        int a = body.IndexOf(row + ".Children.Add(" + first + ")", StringComparison.Ordinal);
        int b = body.IndexOf(row + ".Children.Add(" + second + ")", StringComparison.Ordinal);
        Assert.True(panel >= 0 && a > panel && b > a);
        if (third is not null)
        {
            int c = body.IndexOf(row + ".Children.Add(" + third + ")", StringComparison.Ordinal);
            Assert.True(c > b);
        }
    }

    [Fact]
    public void Path_and_trust_text_do_not_force_the_action_row_wider_than_its_viewport()
    {
        string source = ReadView();
        int pathStart = source.IndexOf("_pluginBundlePath = new TextBox", StringComparison.Ordinal);
        int pathEnd = source.IndexOf("private readonly TextBlock _pluginInspectionSummary", pathStart, StringComparison.Ordinal);
        Assert.DoesNotContain("MinWidth", source[pathStart..pathEnd]);
        int trust = source.IndexOf("foreach (PluginPublisherTrustDto publisher", StringComparison.Ordinal);
        int revoke = source.IndexOf("var revoke = new Button", trust, StringComparison.Ordinal);
        Assert.Contains("new WrapRowPanel", source[trust..revoke]);
        Assert.Contains("TextWrapping = TextWrapping.Wrap", source[trust..revoke]);
        Assert.DoesNotContain("MinWidth", source[trust..revoke]);
        Assert.Contains("row.Children.Add(revoke);", source[revoke..]);
    }

    [Fact]
    public void Review_is_named_and_vertical_with_unchanged_explicit_confirmation()
    {
        string source = ReadView();
        int install = source.IndexOf("private async Task InstallPluginBundleAsync()", StringComparison.Ordinal);
        int dialog = source.IndexOf("var dialog = new ContentDialog", install, StringComparison.Ordinal);
        int dispatch = source.IndexOf("InstallPluginAsync(new PluginInstallRequest", dialog, StringComparison.Ordinal);
        string review = source[install..dialog];
        Assert.Contains("new ScrollViewer", review);
        Assert.Contains("IsTabStop = true", review);
        Assert.Contains("HorizontalScrollMode = ScrollMode.Disabled", review);
        Assert.Contains("VerticalScrollMode = ScrollMode.Enabled", review);
        Assert.Contains("BuildPermissionSummary(inspection.EffectivePermissions)", review);
        Assert.Contains("AutomationProperties.SetName(review,", review);
        Assert.Contains("Content = review,", source[dialog..dispatch]);
        Assert.Contains("DefaultButton = ContentDialogButton.Close", source[dialog..dispatch]);
        Assert.Contains("if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;", source[dialog..dispatch]);
    }

    private static string ReadView()
    {
        const string relative = "src/PaRuX.App/Views/RuntimeManagerView.ContextWindow.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
