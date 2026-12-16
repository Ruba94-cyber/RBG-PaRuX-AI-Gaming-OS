using System.Xml.Linq;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class SettingsDiagnosticsRefreshContractTests
{
    [Fact]
    public void Read_admission_requires_the_visible_advanced_section()
    {
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        XElement panel = Assert.Single(XDocument.Load(AppPath("Views", "SettingsView.xaml"))
            .Descendants().Where(element => (string?)element.Attribute(xaml + "Name") == "AdvancedDiagnosticsSection"));
        Assert.Equal("Advanced", (string?)panel.Attribute("Tag"));
        Assert.Contains(panel.Descendants(), element => (string?)element.Attribute("Click") == "RefreshDiagnostics_Click");

        string source = Code();
        string gate = Between(source, "private bool IsDiagnosticsVisible()", "private async Task RefreshDiagnosticsAsync()");
        Assert.Contains("IsLoaded && Visibility == Visibility.Visible", gate);
        Assert.Contains("_selectedSettingsCategory == \"Advanced\"", gate);
        Assert.Contains("AdvancedDiagnosticsSection.Visibility == Visibility.Visible", gate);
        string refresh = Between(source, "private async Task RefreshDiagnosticsAsync()", "private async Task ReadDiagnosticsAsync");
        Assert.Contains("if (_diagnosticRefresh != null || !IsDiagnosticsVisible()) return;", refresh);
        Assert.Contains("finally { _diagnosticRefresh = null; }", refresh);
    }

    [Fact]
    public void Retiring_a_visit_cancels_the_read_and_reopening_restarts_the_same_timer()
    {
        string source = Code();
        string hidden = Between(source, "RegisterPropertyChangedCallback(VisibilityProperty", "DiagEndpoint.Text =");
        string unloaded = Between(source, "Unloaded += (_, _) =>", "_backupRestoreViewRevision++");
        foreach (string retired in new[] { hidden, unloaded })
        {
            Assert.Contains("_diagnosticRefresh?.Cancel();", retired);
            Assert.Contains("_diagTimer.Stop();", retired);
        }

        string selection = Between(source, "_selectedSettingsCategory = category;", "if (SettingsCompactCategoryPicker != null)");
        Assert.Contains("if (category != \"Advanced\")", selection);
        Assert.Contains("_diagnosticRefresh?.Cancel();", selection);
        string shown = Between(source, "public void OnShown()", "private void RefreshVisibleSettingsCategory()");
        Assert.Contains("RefreshVisibleSettingsCategory();", shown);
        Assert.Contains("if (!_diagTimer.IsRunning) _diagTimer.Start();", shown);
        string shell = File.ReadAllText(AppPath("MainWindow.xaml.cs"));
        Assert.Contains("settingsPage.Visibility = Visibility.Visible;",
            Between(shell, "// Workspace pages are siblings in the shell Grid", "settingsPage.OnShown();"));
    }

    [Fact]
    public void Diagnostics_gating_does_not_change_the_three_second_agents_poll()
    {
        string source = Code();
        Assert.Contains("_diagTimer.Interval = TimeSpan.FromSeconds(3);", source);
        string tick = Between(source, "private void OnDiagTick(", "private void LoadFromSettings()");
        int agents = tick.IndexOf("if (_selectedSettingsCategory == \"Agents\")", StringComparison.Ordinal);
        Assert.True(agents >= 0);
        Assert.Contains("_ = RefreshDiagnosticsAsync();", tick[..agents]);
        Assert.Contains("_ = RefreshAgentTasksAsync();", tick[agents..]);
        Assert.Contains("_ = RefreshPendingAutopilotRunsAsync();", tick[agents..]);
        Assert.DoesNotContain("if (!IsDiagnosticsVisible())", tick);
    }

    private static string Code() => File.ReadAllText(AppPath("Views", "SettingsView.xaml.cs"));

    private static string AppPath(params string[] parts)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null)
        {
            string path = Path.Combine(new[] { root.FullName, "src", "PaRuX.App" }.Concat(parts).ToArray());
            if (File.Exists(path)) return path;
            root = root.Parent;
        }
        throw new FileNotFoundException("PaRuX.App source not found.");
    }

    private static string Between(string source, string start, string end)
    {
        int begin = source.IndexOf(start, StringComparison.Ordinal);
        Assert.True(begin >= 0, start);
        int limit = source.IndexOf(end, begin + start.Length, StringComparison.Ordinal);
        Assert.True(limit >= 0, end);
        return source[begin..limit];
    }
}
