using System.Text.RegularExpressions;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Source contracts for defects first seen in screenshots; the views themselves need a window.</summary>
public sealed class VisualDefectRegressionTests
{
    // A themed key read from Application resources follows the Windows theme, not the theme chosen in Settings,
    // which gave dark text on a dark bar in the Light app theme. Code must go through ThemeUi.Paint.
    [Fact]
    public void Code_built_views_never_read_theme_brushes_from_application_resources()
    {
        var themedRead = new Regex("Application\\.Current\\.Resources(\\.TryGetValue\\(|\\[)\\s*\"\\w*(Brush|Color)\"");
        string[] offenders = Directory.EnumerateFiles(App(), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)
                && !path.EndsWith("ThemeUi.cs", StringComparison.Ordinal)
                && themedRead.IsMatch(File.ReadAllText(path)))
            .Select(path => Path.GetFileName(path))
            .ToArray();
        Assert.Empty(offenders);
    }

    [Fact]
    public void Painted_brushes_follow_a_theme_change_while_the_page_is_open()
    {
        string helper = File.ReadAllText(Path.Combine(App(), "Views", "ThemeUi.cs"));
        Assert.Contains("element.ActualThemeChanged +=", helper);
        Assert.Contains("element.Loaded +=", helper);
        // A stock brush fetched by code can keep the application theme's colour; the literal colour entry does not.
        Assert.Contains("value is Windows.UI.Color", helper);
    }

    // A centred column is as wide as its content, so its left edge moved from tab to tab.
    [Theory]
    [InlineData("CreateWorkspaceView.cs")]
    [InlineData("ModelHubView.cs")]
    [InlineData("LifecycleLabView.cs")]
    [InlineData("ModelRoutingPanel.cs")]
    [InlineData("ObservabilityView.cs")]
    [InlineData("RuntimeManagerView.cs")]
    [InlineData("ToolsAutomationView.cs")]
    [InlineData("WorkflowWorkspaceView.cs")]
    public void Page_column_keeps_one_width_and_left_edge(string view)
    {
        string source = File.ReadAllText(Path.Combine(App(), "Views", view));
        Assert.Matches(@"MaxWidth = \d+,\s*HorizontalAlignment = HorizontalAlignment\.Stretch", source);
        Assert.DoesNotMatch(@"MaxWidth = \d+,\s*HorizontalAlignment = HorizontalAlignment\.Center", source);
    }

    [Fact]
    public void Create_takes_no_room_for_status_lines_with_nothing_to_say()
    {
        string view = File.ReadAllText(Path.Combine(App(), "Views", "CreateWorkspaceView.cs"));
        Assert.Contains("WhenTextChanges(_status,", view);
        Assert.Contains("WhenTextChanges(_lastOutput,", view);
        string tuning = File.ReadAllText(Path.Combine(App(), "Views", "ModelTuningStatusControl.cs"));
        Assert.Contains("_line.Visibility = Visibility = Visibility.Collapsed", tuning);
    }

    [Theory]
    [InlineData("ModelSelector", "No model yet", "Ancora nessun modello")]
    [InlineData("SkillSelector", "No skills yet", "Ancora nessuna skill")]
    public void Chat_selectors_say_why_they_are_empty_in_both_languages(string name, string english, string italian)
    {
        string xaml = File.ReadAllText(Path.Combine(App(), "Views", "ChatView.xaml"));
        int start = xaml.IndexOf("x:Name=\"" + name + "\"", StringComparison.Ordinal);
        Assert.True(start >= 0);
        string combo = xaml[start..xaml.IndexOf("/>", start, StringComparison.Ordinal)];
        Assert.Contains("PlaceholderText=\"" + english + "\" loc:Loc.ItPlaceholder=\"" + italian + "\"", combo);
    }

    [Fact]
    public void Every_dialog_uses_the_theme_chosen_in_settings()
    {
        string app = File.ReadAllText(Path.Combine(App(), "App.xaml"));
        Assert.Contains("<Style TargetType=\"ContentDialog\" BasedOn=\"{StaticResource DefaultContentDialogStyle}\">", app);
        Assert.Contains("<Setter Property=\"views:ThemeUi.UsesAppTheme\" Value=\"True\" />", app);
        // A local Style would replace the application-wide one and lose the theme.
        Assert.DoesNotContain(Directory.EnumerateFiles(App(), "*.cs", SearchOption.AllDirectories),
            path => Regex.IsMatch(File.ReadAllText(path), @"new ContentDialog\s*\{[^;]*?\bStyle = [^;]*?ContentDialogStyle"));
    }

    [Fact]
    public void Pill_radii_stay_small_enough_not_to_become_ellipses()
    {
        string theme = File.ReadAllText(Path.Combine(App(), "Styles", "Theme.xaml"));
        foreach (Match radius in Regex.Matches(theme, "<CornerRadius x:Key=\"(\\w+)\">(\\d+)</CornerRadius>"))
            Assert.InRange(int.Parse(radius.Groups[2].Value), 0, 18);
    }

    private static string App()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln")))
            root = root.Parent;
        Assert.NotNull(root);
        return Path.Combine(root.FullName, "src", "PaRuX.App");
    }
}
