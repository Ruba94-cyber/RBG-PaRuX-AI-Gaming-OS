using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests
{
    public sealed class WorkspaceNavigationOrderTests
    {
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

        [Theory]
        [InlineData(false, SetupProfile.Both, false, true, true, "__chat__")]
        [InlineData(true, SetupProfile.Both, false, true, true, "__games__")]
        [InlineData(true, SetupProfile.AiOnly, false, true, true, null)]
        [InlineData(false, SetupProfile.GamingOnly, false, true, true, null)]
        [InlineData(false, SetupProfile.GamingOnly, true, true, true, "__chat__")]
        [InlineData(true, SetupProfile.Both, true, true, true, null)]
        [InlineData(false, SetupProfile.Both, false, false, true, null)]
        [InlineData(true, SetupProfile.Both, false, true, false, null)]
        public void Home_shortcuts_use_the_visible_profile_policy_and_preserve_unclaimed_keys(
            bool games, SetupProfile profile, bool corporate, bool ready, bool paneVisible, string? expected) =>
            Assert.Equal(expected, WorkspaceNavigationOrder.ResolveHomeShortcutTarget(
                games, profile, corporate, ready, paneVisible));

        [Fact]
        public void Corporate_navigation_is_chat_documents_settings_and_help_only()
        {
            string[] wanted =
            {
                WorkspaceNavigationOrder.ChatAutomationId,
                WorkspaceNavigationOrder.DocumentSearchAutomationId,
                WorkspaceNavigationOrder.SettingsAutomationId,
                WorkspaceNavigationOrder.HelpAutomationId
            };
            foreach (bool advanced in new[] { false, true })
            foreach (bool gamingTab in new[] { false, true })
            {
                Assert.Equal(wanted, WorkspaceNavigationOrder.GetOrderedAutomationIds(
                    advanced, gamingTab, SetupProfile.AiOnly, corporateMode: true));
            }
            Assert.True(WorkspaceNavigationOrder.CanOpenWorkspace("__modelhub__", SetupProfile.AiOnly, corporateMode: true));
            Assert.False(WorkspaceNavigationOrder.CanOpenWorkspace("__create__", SetupProfile.AiOnly, corporateMode: true));
            Assert.False(WorkspaceNavigationOrder.CanOpenWorkspace("__games__", SetupProfile.AiOnly, corporateMode: true));
            Assert.False(WorkspaceNavigationOrder.CanOpenWorkspace("__workflows__", SetupProfile.AiOnly, corporateMode: true));
            Assert.Equal(WorkspaceNavigationOrder.DocumentSearchAutomationId,
                WorkspaceNavigationOrder.GetNext(WorkspaceNavigationOrder.ChatAutomationId,
                    true, isGamingMode: false, SetupProfile.AiOnly, corporateMode: true));
            Assert.Equal(WorkspaceNavigationOrder.SettingsAutomationId,
                WorkspaceNavigationOrder.GetNext(WorkspaceNavigationOrder.DocumentSearchAutomationId,
                    true, isGamingMode: false, SetupProfile.AiOnly, corporateMode: true));
            Assert.Null(WorkspaceNavigationOrder.GetPrevious(WorkspaceNavigationOrder.ChatAutomationId,
                true, isGamingMode: false, SetupProfile.AiOnly, corporateMode: true));
        }

        [Fact]
        public void Ai_only_and_gaming_only_profiles_never_show_each_others_workspaces()
        {
            IReadOnlyList<string> ai = WorkspaceNavigationOrder.GetOrderedAutomationIds(
                true, isGamingMode: true, SetupProfile.AiOnly, corporateMode: false);
            Assert.Contains(WorkspaceNavigationOrder.ChatAutomationId, ai);
            Assert.Contains(WorkspaceNavigationOrder.CreateAutomationId, ai);
            Assert.DoesNotContain(WorkspaceNavigationOrder.GameLibraryAutomationId, ai);

            IReadOnlyList<string> games = WorkspaceNavigationOrder.GetOrderedAutomationIds(
                true, isGamingMode: false, SetupProfile.GamingOnly, corporateMode: false);
            Assert.Equal(new[]
            {
                WorkspaceNavigationOrder.GameLibraryAutomationId,
                WorkspaceNavigationOrder.SettingsAutomationId,
                WorkspaceNavigationOrder.HelpAutomationId
            }, games);
            Assert.False(WorkspaceNavigationOrder.CanOpenWorkspace("__chat__", SetupProfile.GamingOnly, false));
            Assert.False(WorkspaceNavigationOrder.CanOpenWorkspace("__modelhub__", SetupProfile.GamingOnly, false));
            Assert.True(WorkspaceNavigationOrder.CanOpenWorkspace("__games__", SetupProfile.GamingOnly, false));
            Assert.False(WorkspaceNavigationOrder.CanOpenWorkspace("__games__", SetupProfile.AiOnly, false));
        }

        [Theory]
        [InlineData("SimpleWorkspaces", false, false)]
        [InlineData("AdvancedWorkspaces", true, false)]
        [InlineData("CorporateWorkspaces", false, true)]
        public void Dpi_reachability_fixtures_cover_every_visible_workspace_in_order(string array, bool advanced, bool corporate)
        {
            string root = FindRepositoryRoot();
            string test = File.ReadAllText(Path.Combine(root, "tests", "PaRuX.UITests", "Tests", "NavigationLayoutReachabilityTests.cs"));
            Match list = Regex.Match(test, array + @"\s*=\s*\{(?<ids>[^}]*)\}");
            Assert.True(list.Success);
            var ids = Regex.Matches(list.Groups["ids"].Value, "Navigation_[A-Za-z]+_Item")
                .Select(match => match.Value).ToArray();
            Assert.Equal(WorkspaceNavigationOrder.GetOrderedAutomationIds(advanced, setupProfile: SetupProfile.Both, corporateMode: corporate)
                .Where(id => id != WorkspaceNavigationOrder.ChatAutomationId), ids);
            Assert.Contains("ChatWorkspace = \"" + WorkspaceNavigationOrder.ChatAutomationId + "\"", test);
        }

        [Fact]
        public void Collapsed_pane_matrix_requires_real_history_shortcut_and_preserves_chat_draft()
        {
            string root = FindRepositoryRoot();
            string ui = File.ReadAllText(Path.Combine(root, "tests", "PaRuX.UITests", "Tests", "NavigationLayoutReachabilityTests.cs"));
            int collapsed = ui.IndexOf("public void Collapsed_navigation_pane_keeps_every_workspace_reachable_and_can_be_reopened", StringComparison.Ordinal);
            Assert.True(collapsed >= 0);
            int call = ui.IndexOf("AssertCtrlFReopensChatSearchWithoutChangingDraft(app,", collapsed, StringComparison.Ordinal);
            Assert.True(call > collapsed);
            int phase = ui.IndexOf("CheckNativeDpi(app, nativeCell, expectedDpi, width, height, \"after reopening pane\");", call, StringComparison.Ordinal);
            Assert.True(phase > call);
            int method = ui.IndexOf("private void AssertCtrlFReopensChatSearchWithoutChangingDraft(", phase, StringComparison.Ordinal);
            Assert.True(method > phase);
            int next = ui.IndexOf("private static void EnableAdvancedFromNavigation(", method, StringComparison.Ordinal);
            Assert.True(next > method);
            string body = ui[method..next];
            Assert.Contains("Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_F)", body);
            Assert.Contains("edit.Properties.HasKeyboardFocus.ValueOrDefault", body);
            Assert.Contains("Assert.Equal(query, search.Text);", body);
            Assert.Contains("Assert.Equal(draft, chat.Prompt.Text);", body);
            Assert.DoesNotContain("search.Focus()", body);
            // The only Invoke calls are the optional native observers, never a UIA invocation standing in for the keys.
            Assert.DoesNotContain(".Invoke(", body.Replace("observeNativeComposer?.Invoke();", string.Empty, StringComparison.Ordinal));
        }

        [Fact]
        public void CanonicalOrder_Equals_NavigationViewItem_Order_In_MainWindowXaml()
        {
            // Acceptance (1): the canonical order equals the NavigationViewItem order in MainWindow.xaml
            // (the test reads the XAML text and extracts AutomationId values in order)
            string root = FindRepositoryRoot();
            string xamlPath = Path.Combine(root, "src", "PaRuX.App", "MainWindow.xaml");
            Assert.True(File.Exists(xamlPath), $"MainWindow.xaml not found at {xamlPath}");

            string xamlContent = File.ReadAllText(xamlPath);

            // Extract AutomationIds of all NavigationViewItem elements from XAML in order
            var matches = Regex.Matches(xamlContent, @"<NavigationViewItem[^>]*AutomationProperties\.AutomationId=""([^""]+)""");
            var extractedAutomationIds = matches.Select(m => m.Groups[1].Value).ToList();

            Assert.NotEmpty(extractedAutomationIds);
            Assert.Equal(WorkspaceNavigationOrder.CanonicalOrder, extractedAutomationIds);
            Assert.Equal(WorkspaceNavigationOrder.CanonicalAutomationIds, extractedAutomationIds);
        }

        [Fact]
        public void Previous_From_Projects_Is_Create_In_Both_Simple_And_Advanced_Modes()
        {
            // Acceptance (2): Previous from Projects is Create
            string? previousInAdvanced = WorkspaceNavigationOrder.Previous(
                WorkspaceNavigationOrder.ProjectsAutomationId, isAdvancedMode: true);
            string? previousInSimple = WorkspaceNavigationOrder.Previous(
                WorkspaceNavigationOrder.ProjectsAutomationId, isAdvancedMode: false);

            Assert.Equal(WorkspaceNavigationOrder.CreateAutomationId, previousInAdvanced);
            Assert.Equal(WorkspaceNavigationOrder.CreateAutomationId, previousInSimple);

            // Verify GetPrevious method matches Previous
            Assert.Equal(WorkspaceNavigationOrder.CreateAutomationId,
                WorkspaceNavigationOrder.GetPrevious(WorkspaceNavigationOrder.ProjectsAutomationId, isAdvancedMode: true));
            Assert.Equal(WorkspaceNavigationOrder.CreateAutomationId,
                WorkspaceNavigationOrder.GetPrevious(WorkspaceNavigationOrder.ProjectsAutomationId, isAdvancedMode: false));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Previous_From_Selected_Projects_Uses_Create_When_Chat_Focus_Is_Stale(bool isAdvancedMode)
        {
            string? origin = WorkspaceNavigationOrder.ResolveNavigationOrigin(
                WorkspaceNavigationOrder.ChatAutomationId,
                WorkspaceNavigationOrder.ProjectsAutomationId,
                keyboardFocusIsCurrent: false,
                isAdvancedMode);

            Assert.Equal(WorkspaceNavigationOrder.ProjectsAutomationId, origin);
            Assert.Equal(WorkspaceNavigationOrder.CreateAutomationId,
                WorkspaceNavigationOrder.GetPrevious(origin!, isAdvancedMode));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Arrow_Traversal_Continues_From_Keyboard_Focus_When_Selection_Is_Unchanged(bool isAdvancedMode)
        {
            string? origin = WorkspaceNavigationOrder.ResolveNavigationOrigin(
                WorkspaceNavigationOrder.CreateAutomationId,
                WorkspaceNavigationOrder.ProjectsAutomationId,
                keyboardFocusIsCurrent: true,
                isAdvancedMode);

            Assert.Equal(WorkspaceNavigationOrder.CreateAutomationId, origin);
            Assert.Equal(WorkspaceNavigationOrder.ChatAutomationId,
                WorkspaceNavigationOrder.GetPrevious(origin!, isAdvancedMode));
        }

        [Theory]
        [InlineData(null, false)]
        [InlineData("", true)]
        [InlineData("Content_Results_List", false)]
        [InlineData("Navigation_Unknown_Item", true)]
        [InlineData("navigation_chat_item", true)]
        public void Selected_sidebar_item_never_anchors_arrows_from_unrecognized_focus(string? focusedId, bool current)
        {
            Assert.Null(WorkspaceNavigationOrder.ResolveNavigationOrigin(
                focusedId, WorkspaceNavigationOrder.ProjectsAutomationId, current, isAdvancedMode: true,
                setupProfile: SetupProfile.Both, corporateMode: false));
        }

        [Fact]
        public void Known_but_now_hidden_sidebar_focus_can_fall_back_to_visible_selection()
        {
            Assert.Equal(WorkspaceNavigationOrder.ProjectsAutomationId, WorkspaceNavigationOrder.ResolveNavigationOrigin(
                WorkspaceNavigationOrder.WorkflowAutomationId, WorkspaceNavigationOrder.ProjectsAutomationId,
                keyboardFocusIsCurrent: true, isAdvancedMode: false, corporateMode: false));
            Assert.Null(WorkspaceNavigationOrder.ResolveNavigationOrigin(
                WorkspaceNavigationOrder.WorkflowAutomationId, WorkspaceNavigationOrder.ModelRoutingAutomationId,
                keyboardFocusIsCurrent: false, isAdvancedMode: false, corporateMode: false));
        }

        [Fact]
        public void Both_root_routes_use_same_actual_sidebar_focus_gate_before_selected_fallback()
        {
            string source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "PaRuX.App", "MainWindow.Accessibility.cs"));
            int preview = source.IndexOf("private void RootGrid_WorkspaceArrowPreviewKeyDown", StringComparison.Ordinal);
            int root = source.IndexOf("private async void RootGrid_AccessibilityKeyDown", StringComparison.Ordinal);
            int handler = source.IndexOf("private bool HandleWorkspaceArrowNavigation", StringComparison.Ordinal);
            int lookup = source.IndexOf("private string? FindFocusedWorkspaceAutomationId", StringComparison.Ordinal);
            int selected = source.IndexOf("private string? GetSelectedWorkspaceAutomationId", StringComparison.Ordinal);
            Assert.True(preview >= 0 && root > preview && handler > root && lookup > handler && selected > lookup);

            const string call = "HandleWorkspaceArrowNavigation(e.Key)";
            Assert.Contains(call, source[preview..root], StringComparison.Ordinal);
            foreach (string modifier in new[] { "Control", "Shift", "Menu", "LeftWindows", "RightWindows" })
                Assert.Contains("KeyDown(VirtualKey." + modifier + ")", source[preview..root], StringComparison.Ordinal);
            Assert.Contains(call, source[root..handler], StringComparison.Ordinal);
            Assert.Contains("!e.Handled && !ctrlDown && exactModifiers", source[root..handler], StringComparison.Ordinal);
            string gate = source[handler..lookup];
            int focusRead = gate.IndexOf("FocusManager.GetFocusedElement(RootGrid.XamlRoot)", StringComparison.Ordinal);
            int focusedNonNull = gate.IndexOf("focusedAutomationId == null", StringComparison.Ordinal);
            int selection = gate.IndexOf("GetSelectedWorkspaceAutomationId()", StringComparison.Ordinal);
            Assert.True(focusRead >= 0 && focusedNonNull > focusRead && selection > focusedNonNull);
            Assert.Contains("current is NavigationViewItem item", source[lookup..selected], StringComparison.Ordinal);
            Assert.Contains("ReferenceEquals(FindWorkspaceNavigationItem(id), item)", source[lookup..selected], StringComparison.Ordinal);
        }

        [Fact]
        public void Workspace_arrow_does_not_consume_or_remember_refused_keyboard_focus()
        {
            string source = File.ReadAllText(Path.Combine(FindRepositoryRoot(), "src", "PaRuX.App", "MainWindow.Accessibility.cs"));
            int handler = source.IndexOf("private bool HandleWorkspaceArrowNavigation", StringComparison.Ordinal);
            int next = source.IndexOf("private string? FindFocusedWorkspaceAutomationId", StringComparison.Ordinal);
            Assert.True(handler >= 0 && next > handler);

            string gate = source[handler..next];
            int reveal = gate.IndexOf("targetItem.StartBringIntoView()", StringComparison.Ordinal);
            int accepted = gate.IndexOf("if (!targetItem.Focus(FocusState.Keyboard)) return false;", StringComparison.Ordinal);
            int remembered = gate.IndexOf("RememberWorkspaceNavigationFocus(targetAutomationId)", StringComparison.Ordinal);
            Assert.True(reveal >= 0 && accepted > reveal && remembered > accepted);
        }

        [Fact]
        public void Simple_And_Advanced_Filtering_Keep_Relative_Order()
        {
            // Acceptance (3): Simple and Advanced filtering keep the relative order
            IReadOnlyList<string> simple = WorkspaceNavigationOrder.GetOrderedAutomationIds(isAdvancedMode: false);
            IReadOnlyList<string> advanced = WorkspaceNavigationOrder.GetOrderedAutomationIds(isAdvancedMode: true);

            Assert.NotEmpty(simple);
            Assert.NotEmpty(advanced);
            Assert.True(advanced.Count > simple.Count);

            var advancedList = advanced.ToList();
            // Every item in Simple mode must be in Advanced mode and appear in the exact same relative order
            int lastAdvancedIndex = -1;
            foreach (string simpleId in simple)
            {
                int currentAdvancedIndex = advancedList.IndexOf(simpleId);
                Assert.True(currentAdvancedIndex >= 0, $"Expected {simpleId} to exist in Advanced mode");
                Assert.True(currentAdvancedIndex > lastAdvancedIndex,
                    $"Expected relative order preserved: {simpleId} index {currentAdvancedIndex} must be > previous index {lastAdvancedIndex}");
                lastAdvancedIndex = currentAdvancedIndex;
            }

            // Verify specific members of Simple mode (Both profile includes Games as a regular workspace)
            Assert.Equal(new[]
            {
                WorkspaceNavigationOrder.ChatAutomationId,
                WorkspaceNavigationOrder.CreateAutomationId,
                WorkspaceNavigationOrder.ProjectsAutomationId,
                WorkspaceNavigationOrder.GameLibraryAutomationId,
                WorkspaceNavigationOrder.ModelHubAutomationId,
                WorkspaceNavigationOrder.SettingsAutomationId,
                WorkspaceNavigationOrder.HelpAutomationId
            }, simple);

            // Advanced-only items must not be in Simple
            string[] advancedOnlyIds =
            {
                WorkspaceNavigationOrder.ModelRoutingAutomationId,
                WorkspaceNavigationOrder.LifecycleAutomationId,
                WorkspaceNavigationOrder.WorkflowAutomationId,
                WorkspaceNavigationOrder.ToolsAutomationId,
                WorkspaceNavigationOrder.ObservabilityAutomationId,
                WorkspaceNavigationOrder.UpdatesAutomationId,
                WorkspaceNavigationOrder.RuntimeAutomationId
            };
            foreach (string advId in advancedOnlyIds)
            {
                Assert.DoesNotContain(advId, simple);
                Assert.Contains(advId, advanced);
            }
        }

        [Fact]
        public void Chat_Remains_First_In_Both_Simple_And_Advanced_Modes()
        {
            // Acceptance (4): Chat remains first
            IReadOnlyList<string> simple = WorkspaceNavigationOrder.GetOrderedAutomationIds(isAdvancedMode: false);
            IReadOnlyList<string> advanced = WorkspaceNavigationOrder.GetOrderedAutomationIds(isAdvancedMode: true);

            Assert.Equal(WorkspaceNavigationOrder.ChatAutomationId, simple[0]);
            Assert.Equal(WorkspaceNavigationOrder.ChatAutomationId, advanced[0]);
            Assert.Equal(WorkspaceNavigationOrder.ChatAutomationId, WorkspaceNavigationOrder.CanonicalOrder[0]);

            // Up/Previous from Chat has defined end (null, cannot navigate above Chat)
            Assert.Null(WorkspaceNavigationOrder.Previous(WorkspaceNavigationOrder.ChatAutomationId, isAdvancedMode: false));
            Assert.Null(WorkspaceNavigationOrder.Previous(WorkspaceNavigationOrder.ChatAutomationId, isAdvancedMode: true));
            Assert.Null(WorkspaceNavigationOrder.GetPrevious(WorkspaceNavigationOrder.ChatAutomationId, isAdvancedMode: false));
            Assert.Null(WorkspaceNavigationOrder.GetPrevious(WorkspaceNavigationOrder.ChatAutomationId, isAdvancedMode: true));

            // Down/Next from Chat is Create
            Assert.Equal(WorkspaceNavigationOrder.CreateAutomationId,
                WorkspaceNavigationOrder.Next(WorkspaceNavigationOrder.ChatAutomationId, isAdvancedMode: false));
            Assert.Equal(WorkspaceNavigationOrder.CreateAutomationId,
                WorkspaceNavigationOrder.Next(WorkspaceNavigationOrder.ChatAutomationId, isAdvancedMode: true));
        }

        [Fact]
        public void Next_And_Previous_Defined_Ends_Boundary_Conditions()
        {
            // Top end boundary: Chat has no previous
            Assert.Null(WorkspaceNavigationOrder.GetPrevious(WorkspaceNavigationOrder.ChatAutomationId, false));
            Assert.Null(WorkspaceNavigationOrder.GetPrevious(WorkspaceNavigationOrder.ChatAutomationId, true));

            // Bottom end boundary: Help has no next
            Assert.Null(WorkspaceNavigationOrder.GetNext(WorkspaceNavigationOrder.HelpAutomationId, false));
            Assert.Null(WorkspaceNavigationOrder.GetNext(WorkspaceNavigationOrder.HelpAutomationId, true));

            // Unknown and invalid IDs return null
            Assert.Null(WorkspaceNavigationOrder.GetNext("NonExistentItem", false));
            Assert.Null(WorkspaceNavigationOrder.GetNext("NonExistentItem", true));
            Assert.Null(WorkspaceNavigationOrder.GetPrevious("NonExistentItem", false));
            Assert.Null(WorkspaceNavigationOrder.GetPrevious("NonExistentItem", true));
            Assert.Null(WorkspaceNavigationOrder.GetNext("", false));
            Assert.Null(WorkspaceNavigationOrder.GetPrevious(null!, false));
        }

        [Fact]
        public void Full_Sequential_Down_And_Up_Traversal_Visits_Every_Item()
        {
            // Traversal in Advanced mode
            IReadOnlyList<string> advanced = WorkspaceNavigationOrder.AdvancedOrder;
            string current = advanced[0];
            for (int i = 1; i < advanced.Count; i++)
            {
                string? next = WorkspaceNavigationOrder.Next(current, isAdvancedMode: true);
                Assert.Equal(advanced[i], next);
                current = next!;
            }
            Assert.Null(WorkspaceNavigationOrder.Next(current, isAdvancedMode: true));

            // Reverse traversal in Advanced mode
            for (int i = advanced.Count - 2; i >= 0; i--)
            {
                string? prev = WorkspaceNavigationOrder.Previous(current, isAdvancedMode: true);
                Assert.Equal(advanced[i], prev);
                current = prev!;
            }
            Assert.Null(WorkspaceNavigationOrder.Previous(current, isAdvancedMode: true));

            // Traversal in Simple mode
            IReadOnlyList<string> simple = WorkspaceNavigationOrder.SimpleOrder;
            current = simple[0];
            for (int i = 1; i < simple.Count; i++)
            {
                string? next = WorkspaceNavigationOrder.Next(current, isAdvancedMode: false);
                Assert.Equal(simple[i], next);
                current = next!;
            }
            Assert.Null(WorkspaceNavigationOrder.Next(current, isAdvancedMode: false));

            // Reverse traversal in Simple mode
            for (int i = simple.Count - 2; i >= 0; i--)
            {
                string? prev = WorkspaceNavigationOrder.Previous(current, isAdvancedMode: false);
                Assert.Equal(simple[i], prev);
                current = prev!;
            }
            Assert.Null(WorkspaceNavigationOrder.Previous(current, isAdvancedMode: false));
        }

        [Theory]
        [InlineData("Navigation_Chat_Item", true)]
        [InlineData("Navigation_Create_Item", true)]
        [InlineData("Navigation_Projects_Item", true)]
        [InlineData("Navigation_ModelHub_Item", true)]
        [InlineData("Navigation_ModelRouting_Item", true)]
        [InlineData("Navigation_Lifecycle_Item", true)]
        [InlineData("Navigation_Workflows_Item", true)]
        [InlineData("Navigation_Tools_Item", true)]
        [InlineData("Navigation_Observability_Item", true)]
        [InlineData("Navigation_Updates_Item", true)]
        [InlineData("Navigation_Runtime_Item", true)]
        [InlineData("Navigation_Settings_Item", true)]
        [InlineData("Navigation_Help_Item", true)]
        [InlineData("Navigation_Unknown_Item", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void IsWorkspaceAutomationId_Identifies_Known_Ids(string? automationId, bool expected)
        {
            Assert.Equal(expected, WorkspaceNavigationOrder.IsWorkspaceAutomationId(automationId));
        }

        [Fact]
        public void Chat_history_keyboard_action_reuses_the_existing_labeled_search_on_compact_layouts()
        {
            const string relative = "src/PaRuX.App/MainWindow.Accessibility.cs";
            DirectoryInfo? root = new(AppContext.BaseDirectory);
            while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
            Assert.NotNull(root);
            string shell = Path.Combine(root.FullName, "src", "PaRuX.App");
            string code = File.ReadAllText(Path.Combine(shell, "MainWindow.Accessibility.cs"));
            string markup = File.ReadAllText(Path.Combine(shell, "MainWindow.xaml"));
            string palette = File.ReadAllText(Path.Combine(shell, "MainWindow.CommandPalette.cs"));
            Assert.Contains("Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control", code);
            Assert.Contains("if (TryFocusChatHistorySearch()) args.Handled = true;", code);
            Assert.Contains("case QuickActionCatalog.SearchChats: TryFocusChatHistorySearch(); break;", palette);
            int search = markup.IndexOf("MainWindow_ChatSearch_TextBox", StringComparison.Ordinal);
            Assert.True(search >= 0);
            Assert.Contains("AutomationProperties.AcceleratorKey=\"Ctrl+F\"", markup[search..markup.IndexOf("/>", search, StringComparison.Ordinal)]);
            int method = code.IndexOf("private bool TryFocusChatHistorySearch()", StringComparison.Ordinal);
            int end = code.IndexOf("private void RootGrid_WorkspaceArrowPreviewKeyDown", method, StringComparison.Ordinal);
            string focus = code[method..end];
            Assert.Contains("OverlayEscapeManager.Instance.ActiveCount == 0", focus);
            Assert.Contains("ReferenceEquals(search.XamlRoot, root)", focus);
            Assert.Contains("if (!focused && navigation.IsPaneOpen) navigation.IsPaneOpen = false;", focus);
            Assert.DoesNotContain("TryNavigateWorkspace", focus);
            Assert.DoesNotContain(".Text =", focus);
        }
    }
}
