using System.Xml.Linq;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkspaceNavigationLayoutContractTests
{
    [Fact]
    public void Documents_can_skip_the_folder_controls_or_return_to_the_filter_without_invoking_an_action()
    {
        string view = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "PaRuX.App", "Views", "DocumentSearchView.cs"));
        int folderRows = view.IndexOf("root.Children.Add(_folders);", StringComparison.Ordinal);
        int searchJump = view.IndexOf("jumpToSearch.Click += (_, _) => FocusDocumentControl(_query);", StringComparison.Ordinal);
        int folderJump = view.IndexOf("jumpToFolders.Click += (_, _) => FocusDocumentControl(_folderFilter);", StringComparison.Ordinal);
        int query = view.IndexOf("root.Children.Add(_query);", StringComparison.Ordinal);
        Assert.True(searchJump >= 0 && searchJump < folderRows);
        Assert.True(folderRows < folderJump && folderJump < query);
        Assert.Contains("DocSearch_JumpToSearch_Button", view, StringComparison.Ordinal);
        Assert.Contains("DocSearch_JumpToFolders_Button", view, StringComparison.Ordinal);
        Assert.Contains("SetHeadingLevel(foldersHeading, AutomationHeadingLevel.Level2)", view, StringComparison.Ordinal);
        Assert.Contains("SetHeadingLevel(searchHeading, AutomationHeadingLevel.Level2)", view, StringComparison.Ordinal);
        int focus = view.IndexOf("private void FocusDocumentControl(", StringComparison.Ordinal);
        int shown = view.IndexOf("public async void OnShown()", focus, StringComparison.Ordinal);
        string body = view[focus..shown];
        Assert.Contains("_shown && IsLoaded", body, StringComparison.Ordinal);
        Assert.Contains("target.Focus(FocusState.Programmatic)", body, StringComparison.Ordinal);
        Assert.Contains("target.StartBringIntoView();", body, StringComparison.Ordinal);
        Assert.DoesNotContain("SearchAsync", body, StringComparison.Ordinal);
        Assert.DoesNotContain("SetSearchScope", body, StringComparison.Ordinal);
        Assert.DoesNotContain("KnowledgeClient", body, StringComparison.Ordinal);
    }

    [Fact]
    public void Permanent_workspaces_and_recent_chats_share_the_native_menu_scroll_surface()
    {
        string root = FindRepositoryRoot();
        string xamlPath = Path.Combine(root, "src", "PaRuX.App", "MainWindow.xaml");
        string shellPath = Path.Combine(root, "src", "PaRuX.App", "MainWindow.xaml.cs");
        XDocument document = XDocument.Load(xamlPath);
        XNamespace ui = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        // Contract update (44a827c, gaming-removal step 3): the pane footer is allowed for exactly one pinned, non-workspace
        // control, the Playnite Console button (Console mode is Playnite Fullscreen; the native Console / TV shell was removed). Workspaces and recent chats must still never live
        // in the footer: they share the MenuItems scroll surface.
        XElement paneFooter = Assert.Single(document.Descendants(ui + "NavigationView.PaneFooter"));
        XElement footerButton = Assert.Single(paneFooter.Elements());
        Assert.Equal("Button", footerButton.Name.LocalName);
        Assert.Equal("PlayniteConsoleButton", (string?)footerButton.Attribute(x + "Name"));
        Assert.Equal("MainWindow_PlayniteConsole_Button", (string?)footerButton.Attribute("AutomationProperties.AutomationId"));
        // Settings and Help are pinned in FooterMenuItems so they stay reachable in Advanced at 720 px height,
        // where the scrolling MenuItems list (workspaces + recent chats) would otherwise push them out of view.
        XElement footerMenu = Assert.Single(document.Descendants(ui + "NavigationView.FooterMenuItems"));
        Assert.Equal(new[] { "SettingsNavItem", "HelpNavItem" },
            footerMenu.Elements(ui + "NavigationViewItem").Select(e => (string?)e.Attribute(x + "Name")).ToArray());
        Assert.Equal(new[] { "Navigation_Settings_Item", "Navigation_Help_Item" },
            footerMenu.Elements(ui + "NavigationViewItem").Select(e => (string?)e.Attribute("AutomationProperties.AutomationId")).ToArray());
        Assert.All(footerMenu.Elements(ui + "NavigationViewItem"), item =>
        {
            Assert.Equal("True", (string?)item.Attribute("SelectsOnInvoked"));
            Assert.NotNull((string?)item.Attribute("Tag"));
        });
        XElement menuItems = Assert.Single(document.Descendants(ui + "NavigationView.MenuItems"));
        XElement workspaceHeader = Assert.Single(menuItems.Elements(ui + "NavigationViewItemHeader"));
        Assert.Equal("WorkspaceSectionHeader", (string?)workspaceHeader.Attribute(x + "Name"));
        string[] requiredNames =
        {
            "ChatNavItem", "CreateNavItem", "ProjectsNavItem", "GameLibraryNavItem", "DocumentSearchNavItem", "ModelHubNavItem", "ModelRoutingNavItem",
            "LifecycleNavItem", "WorkflowNavItem", "ToolsNavItem", "ObservabilityNavItem",
            "UpdatesNavItem", "RuntimeNavItem"
        };
        string[] actualNames = menuItems.Elements(ui + "NavigationViewItem")
            .Select(element => (string?)element.Attribute(x + "Name"))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Cast<string>()
            .ToArray();
        Assert.Equal(requiredNames, actualNames);
        Assert.All(menuItems.Elements(ui + "NavigationViewItem"), item =>
        {
            Assert.Equal("True", (string?)item.Attribute("SelectsOnInvoked"));
            Assert.NotNull((string?)item.Attribute("Tag"));
        });
        Assert.Empty(document.Descendants(ui + "Button")
            .Where(button => ((string?)button.Attribute(x + "Name"))?.EndsWith("NavItem", StringComparison.Ordinal) == true));

        string shell = File.ReadAllText(shellPath);
        Assert.Contains("NavView.MenuItems.Add(WorkspaceSectionHeader)", shell, StringComparison.Ordinal);
        Assert.Contains("foreach (NavigationViewItem workspaceItem in WorkspaceNavigationItems())", shell, StringComparison.Ordinal);
        Assert.Contains("NavView.MenuItems.Add(workspaceItem)", shell, StringComparison.Ordinal);
        Assert.Contains("!ReferenceEquals(workspaceItem, SettingsNavItem) && !ReferenceEquals(workspaceItem, HelpNavItem)", shell, StringComparison.Ordinal);
        Assert.Contains("new NavigationViewItemHeader { Content = T(\"Recent\", \"Recenti\") }", shell, StringComparison.Ordinal);
        Assert.Contains("previousSelection ?? (liveConversationItem ?? ChatNavItem)", shell, StringComparison.Ordinal);
    }

    [Fact]
    public void Workspace_selection_uses_real_members_of_the_navigation_view_menu()
    {
        string root = FindRepositoryRoot();
        string code = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "MainWindow.Workspaces.cs"));
        string shellCode = File.ReadAllText(Path.Combine(root, "src", "PaRuX.App", "MainWindow.xaml.cs"));

        Assert.Contains("private void SelectWorkspaceNavigationItem(NavigationViewItem? selected)", code, StringComparison.Ordinal);
        Assert.Contains("NavView.SelectedItem = selected", code, StringComparison.Ordinal);
        Assert.Contains("private NavigationViewItem[] WorkspaceNavigationItems()", code, StringComparison.Ordinal);
        Assert.Contains("TryNavigateWorkspace(tag)", shellCode, StringComparison.Ordinal);
        Assert.DoesNotContain("PaneFooter", code, StringComparison.Ordinal);
        Assert.DoesNotContain("WorkspaceNavigationScrollViewer", code, StringComparison.Ordinal);
        Assert.DoesNotContain("AutomationProperties.SetItemStatus", code, StringComparison.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "PaRuX.sln"))) return current.FullName;
            current = current.Parent;
        }
        current = new DirectoryInfo(Directory.GetCurrentDirectory());
        while (current != null)
        {
            if (File.Exists(Path.Combine(current.FullName, "PaRuX.sln"))) return current.FullName;
            current = current.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate PaRuX.sln from the test process.");
    }
}
