using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHubStartManualChoiceWiringTests
{
    [Fact]
    public void Start_action_transfers_focus_from_the_current_card_to_the_disclosure()
    {
        string start = Read("ModelHubView.Start.cs");
        int begin = start.IndexOf("case StartActionKind.ChooseInstalledChatModel:", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string branch = start[begin..start.IndexOf("case StartActionKind.OpenRuntimeSettings:", begin, StringComparison.Ordinal)];
        Assert.Contains("OwnsStartNavigation(button)", branch);
        Assert.Contains("if (!profiles.TryFocusManualChoice()) profiles.StartBringIntoView();", branch);
        Assert.DoesNotContain("SetRoleAsync", branch);

        int guard = start.IndexOf("private bool OwnsStartNavigation(", StringComparison.Ordinal);
        Assert.True(guard >= 0);
        string body = start[guard..start.IndexOf("private void RetireStartEngineReview(", guard, StringComparison.Ordinal)];
        Assert.Contains("_activeTab != ModelHubTab.Start", body);
        Assert.Contains("ReferenceEquals(source.XamlRoot, root)", body);
        Assert.Contains("VisualTreeHelper.GetParent(element)", body);
        Assert.Contains("ReferenceEquals(element, _startCards)", body);
    }

    [Fact]
    public void Manual_disclosure_precedes_role_choices_and_focus_does_not_toggle_or_assign()
    {
        string panel = Read("RoleProfilePanel.cs");
        int layout = panel.IndexOf("public RoleProfilePanel(bool startAdvanced", StringComparison.Ordinal);
        int disclosure = panel.IndexOf("root.Children.Add(_advanced);", layout, StringComparison.Ordinal);
        int roles = panel.IndexOf("root.Children.Add(_rows);", layout, StringComparison.Ordinal);
        Assert.True(layout >= 0 && disclosure > layout && roles > disclosure);
        Assert.Contains("TextWrapping = TextWrapping.Wrap", panel[layout..disclosure]);

        int start = panel.IndexOf("internal bool TryFocusManualChoice()", StringComparison.Ordinal);
        Assert.True(start > roles);
        string navigation = panel[start..panel.IndexOf("public async Task RefreshAsync()", start, StringComparison.Ordinal)];
        Assert.Contains("_chatAssignmentOnly || CorporateMode.IsActive", navigation);
        Assert.Contains("ReferenceEquals(_advanced.XamlRoot, root)", navigation);
        Assert.Contains("if (!_advanced.Focus(FocusState.Programmatic)) return false;", navigation);
        Assert.Contains("_advanced.StartBringIntoView();", navigation);
        Assert.DoesNotContain("IsOn", navigation);
        Assert.DoesNotContain("ApplyAsync", navigation);
    }

    private static string Read(string name)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
