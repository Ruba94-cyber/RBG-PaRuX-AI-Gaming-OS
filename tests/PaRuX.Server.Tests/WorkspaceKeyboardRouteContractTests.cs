using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Source-level bridge between the real navigation policy, keyboard switch and declared XAML items; not WinUI automation.</summary>
public sealed class WorkspaceKeyboardRouteContractTests
{
    [Theory]
    [InlineData(WorkspaceNavigationOrder.ChatAutomationId, false)]
    [InlineData(WorkspaceNavigationOrder.SettingsAutomationId, true)]
    public void Corporate_document_search_resolves_from_both_keyboard_neighbors(string start, bool previous)
    {
        string? target = previous
            ? WorkspaceNavigationOrder.GetPrevious(start, isAdvancedMode: false, setupProfile: SetupProfile.AiOnly, corporateMode: true)
            : WorkspaceNavigationOrder.GetNext(start, isAdvancedMode: false, setupProfile: SetupProfile.AiOnly, corporateMode: true);
        Assert.Equal(WorkspaceNavigationOrder.DocumentSearchAutomationId, target);

        var (bindings, xamlItems) = ReadNativeBindings();
        Assert.Equal("DocumentSearchNavItem", bindings[target!]);
        var item = xamlItems[bindings[target!]];
        Assert.Equal(WorkspaceNavigationOrder.DocumentSearchAutomationId, (string?)item.Attribute("AutomationProperties.AutomationId"));
        Assert.Equal(WorkspaceNavigationOrder.DocumentSearchWorkspaceTag, (string?)item.Attribute("Tag"));
    }

    [Fact]
    public void Every_workspace_returned_by_arrow_policy_resolves_to_its_actual_xaml_item()
    {
        var (bindings, xamlItems) = ReadNativeBindings();
        foreach (SetupProfile profile in Enum.GetValues<SetupProfile>())
        foreach (bool advanced in new[] { false, true })
        foreach (bool corporate in new[] { false, true })
        foreach (var workspace in WorkspaceNavigationOrder.GetEntries(advanced, setupProfile: profile, corporateMode: corporate))
        {
            Assert.True(bindings.TryGetValue(workspace.AutomationId, out string? nativeName),
                $"No keyboard target for {workspace.AutomationId} in {profile}/{advanced}/{corporate}.");
            Assert.True(xamlItems.TryGetValue(nativeName!, out var item), $"No XAML item named {nativeName}.");
            Assert.Equal(workspace.AutomationId, (string?)item!.Attribute("AutomationProperties.AutomationId"));
            Assert.Equal(workspace.Tag, (string?)item.Attribute("Tag"));
        }
    }

    private static (Dictionary<string, string> Bindings, Dictionary<string, XElement> XamlItems) ReadNativeBindings()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string app = Path.Combine(root.FullName, "src", "PaRuX.App");
        string shell = File.ReadAllText(Path.Combine(app, "MainWindow.Accessibility.cs"));
        Assert.Contains("FindWorkspaceNavigationItem(targetAutomationId)", shell, StringComparison.Ordinal);
        Assert.Contains("targetItem.Focus(FocusState.Keyboard)", shell, StringComparison.Ordinal);
        var routing = Regex.Match(shell,
            @"FindWorkspaceNavigationItem\(string automationId\)\s*=>\s*automationId switch\s*\{(?<arms>[^}]*)\}");
        Assert.True(routing.Success, "The WinUI keyboard lookup could not be inspected.");
        var bindings = Regex.Matches(routing.Groups["arms"].Value,
            @"WorkspaceNavigationOrder\.(?<constant>\w+)\s*=>\s*(?<element>\w+),")
            .ToDictionary(match => (string)typeof(WorkspaceNavigationOrder)
                .GetField(match.Groups["constant"].Value, BindingFlags.Public | BindingFlags.Static)!
                .GetRawConstantValue()!, match => match.Groups["element"].Value, StringComparer.Ordinal);

        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        string xaml = Path.Combine(app, "MainWindow.xaml");
        var items = XDocument.Load(xaml).Descendants(ui + "NavigationViewItem")
            .Where(item => item.Attribute(x + "Name") is not null &&
                (item.Parent?.Name == ui + "NavigationView.MenuItems" || item.Parent?.Name == ui + "NavigationView.FooterMenuItems"))
            .ToDictionary(item => (string)item.Attribute(x + "Name")!, StringComparer.Ordinal);
        return (bindings, items);
    }
}
