using System;
using System.Threading.Tasks;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PaRuX.Services;
using Windows.System;
using Windows.UI.Core;

namespace PaRuX
{
    public sealed partial class MainWindow
    {
        private string? _workspaceNavigationFocusedAutomationId;
        private string? _workspaceNavigationSelectedAutomationIdAtFocus;

        private void InitializeAccessibilityKeyboardHandling()
        {
            if (RootGrid == null) return;
            RootGrid.KeyDown += RootGrid_AccessibilityKeyDown;
            var chatSearch = new KeyboardAccelerator { Key = VirtualKey.F, Modifiers = VirtualKeyModifiers.Control };
            chatSearch.Invoked += (_, args) => { if (TryFocusChatHistorySearch()) args.Handled = true; };
            RootGrid.KeyboardAccelerators.Add(chatSearch);
            // NavigationView items consume Up/Down for their own XY focus move (which can skip or overshoot
            // neighbouring workspaces), so the deterministic workspace order is applied on the tunnelling event.
            RootGrid.PreviewKeyDown += RootGrid_WorkspaceArrowPreviewKeyDown;

            // Observe every focus change (including programmatic and UI Automation focus) rather than per-item
            // GotFocus, so the remembered origin cannot lag behind the element that really holds focus.
            FocusManager.GotFocus += (_, focusArgs) =>
            {
                string? focusedId = FindFocusedWorkspaceAutomationId(focusArgs.NewFocusedElement as UIElement);
                // GotFocus is delivered after the focus move. A burst of arrow presses can therefore deliver the
                // event of an earlier item after focus already advanced; such a stale event must not overwrite the
                // origin, so only the element that still holds focus is remembered.
                if (focusedId != null
                    && string.Equals(
                        focusedId,
                        FindFocusedWorkspaceAutomationId(FocusManager.GetFocusedElement(RootGrid.XamlRoot) as UIElement),
                        StringComparison.Ordinal))
                {
                    RememberWorkspaceNavigationFocus(focusedId);
                }
            };
        }

        // Reuse the labeled history search even when a compact layout has
        // collapsed the pane. This is a focus action, not a workspace or
        // conversation change; only a successful focus keeps the pane open.
        private bool TryFocusChatHistorySearch()
        {
            if (NavView is not { } navigation || SearchBox is not { } search || RootGrid?.XamlRoot is not { } root)
                return false;

            bool CanFocus() => !App.IsShuttingDown && !FirstRunSetupScreenOpen
                && CurrentSetupPlan.ShowAiWorkspaces && OverlayEscapeManager.Instance.ActiveCount == 0
                && navigation.IsPaneVisible && search.IsLoaded && search.IsEnabled
                && search.Visibility == Visibility.Visible && ReferenceEquals(root, RootGrid?.XamlRoot)
                && ReferenceEquals(search.XamlRoot, root);

            if (!CanFocus()) return false;
            if (navigation.IsPaneOpen) return search.Focus(FocusState.Keyboard);

            bool previousProgrammatic = _isProgrammaticPaneChange;
            bool focused = false;
            _isProgrammaticPaneChange = true;
            try
            {
                navigation.IsPaneOpen = true;
                navigation.UpdateLayout();
                focused = CanFocus() && navigation.IsPaneOpen && search.Focus(FocusState.Keyboard);
                if (focused) _userExplicitlyToggledPane = true;
                return focused;
            }
            finally
            {
                if (!focused && navigation.IsPaneOpen) navigation.IsPaneOpen = false;
                _isProgrammaticPaneChange = previousProgrammatic;
            }
        }

        private void RootGrid_WorkspaceArrowPreviewKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Handled || (e.Key != VirtualKey.Up && e.Key != VirtualKey.Down))
            {
                return;
            }

            CoreVirtualKeyStates ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            if ((ctrlState & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down)
            {
                return;
            }

            if (HandleWorkspaceArrowNavigation(e.Key))
            {
                e.Handled = true;
            }
        }

        private async void RootGrid_AccessibilityKeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == VirtualKey.Escape)
            {
                var result = OverlayEscapeManager.Instance.HandleEscape();
                if (result.Handled)
                {
                    e.Handled = true;
                    if (result.Dismissed
                        && string.Equals(result.DismissedOverlayId, "GuidedTour", StringComparison.OrdinalIgnoreCase))
                    {
                        EndGuidedTour();
                    }
                }
                // Console/TV keeps the pane open and owns Escape (exit), exactly like gamepad B.
                else if (NavView?.IsPaneOpen == true)
                {
                    NavView.IsPaneOpen = false;
                    _userExplicitlyToggledPane = true;
                    e.Handled = true;
                }
                return;
            }

            if (e.Key == VirtualKey.F1)
            {
                e.Handled = true;
                await ShowKeyboardShortcutsDialogAsync();
                return;
            }

            // Check if Ctrl is held down
            CoreVirtualKeyStates ctrlState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
            bool ctrlDown = (ctrlState & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down;

            if (ctrlDown && e.Key == VirtualKey.M)
            {
                e.Handled = true;
                if (StudioModeToggle != null && !PaRuX.Contracts.CorporateMode.IsActive
                    && SetupProfilePolicy.Parse(SettingsStore.Current.Data.SetupProfileId) != SetupProfile.GamingOnly
                    && !IsGamingModeTab)
                {
                    StudioModeToggle.IsOn = !StudioModeToggle.IsOn;
                }
                return;
            }

            if (ctrlDown && e.Key == VirtualKey.N)
            {
                e.Handled = true;
                if (CurrentSetupPlan.ShowAiWorkspaces)
                    NewChat_Click(NewChatButton, new RoutedEventArgs());
                return;
            }

            if (!e.Handled && !ctrlDown && (e.Key == VirtualKey.Up || e.Key == VirtualKey.Down))
            {
                if (HandleWorkspaceArrowNavigation(e.Key))
                {
                    e.Handled = true;
                    return;
                }
            }
        }

        private bool HandleWorkspaceArrowNavigation(VirtualKey key)
        {
            CoreVirtualKeyStates altState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu);
            if ((altState & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down)
            {
                return false;
            }

            CoreVirtualKeyStates shiftState = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift);
            if ((shiftState & CoreVirtualKeyStates.Down) == CoreVirtualKeyStates.Down)
            {
                return false;
            }

            if (RootGrid?.XamlRoot == null)
            {
                return false;
            }

            object? focusedObj = FocusManager.GetFocusedElement(RootGrid.XamlRoot);
            UIElement? focused = focusedObj as UIElement;

            // Never intercept arrow keys while the user is typing in a text field
            if (focused is TextBox || focused is RichEditBox)
            {
                return false;
            }

            // The root also sees keys from ordinary workspace content. A
            // selection cannot admit the key without actual sidebar focus.
            string? focusedAutomationId = FindFocusedWorkspaceAutomationId(focused);
            if (focusedAutomationId == null)
            {
                return false;
            }

            bool isAdvanced = StudioModeToggle != null && StudioModeToggle.IsOn;
            string? selectedAutomationId = GetSelectedWorkspaceAutomationId();
            // Focus is current while the selected workspace is still the one that was selected when focus landed.
            // A late SelectionChanged that re-selects the same item (e.g. the Chat home restore) is not a newer choice.
            bool keyboardFocusIsCurrent =
                string.Equals(focusedAutomationId, _workspaceNavigationFocusedAutomationId, StringComparison.Ordinal)
                && string.Equals(selectedAutomationId, _workspaceNavigationSelectedAutomationIdAtFocus, StringComparison.Ordinal);
            SetupProfile activeProfile = SetupProfilePolicy.Parse(SettingsStore.Current.Data.SetupProfileId);
            bool corporate = PaRuX.Contracts.CorporateMode.IsActive;
            string? currentAutomationId = WorkspaceNavigationOrder.ResolveNavigationOrigin(
                focusedAutomationId,
                selectedAutomationId,
                keyboardFocusIsCurrent,
                isAdvanced,
                IsGamingModeTab,
                activeProfile, corporate);
            if (currentAutomationId == null)
            {
                return false;
            }

            string? targetAutomationId = key == VirtualKey.Up
                ? WorkspaceNavigationOrder.GetPrevious(currentAutomationId, isAdvanced, IsGamingModeTab, activeProfile, corporate)
                : WorkspaceNavigationOrder.GetNext(currentAutomationId, isAdvanced, IsGamingModeTab, activeProfile, corporate);

            if (string.IsNullOrEmpty(targetAutomationId))
            {
                // Defined end of navigation list (e.g. Chat at top on Up, or Help/last item at bottom on Down).
                // Returning true stops focus from jumping unpredictably to other parts of the window.
                return true;
            }

            NavigationViewItem? targetItem = FindWorkspaceNavigationItem(targetAutomationId);
            if (targetItem != null && targetItem.Visibility == Visibility.Visible)
            {
                targetItem.StartBringIntoView();
                // A visible target can still refuse keyboard focus while the
                // pane is being brought into view. Do not remember or consume
                // a move that did not occur; leave normal navigation available.
                if (!targetItem.Focus(FocusState.Keyboard)) return false;
                RememberWorkspaceNavigationFocus(targetAutomationId);
                return true;
            }

            return false;
        }

        private string? FindFocusedWorkspaceAutomationId(UIElement? element)
        {
            DependencyObject? current = element;
            while (current != null)
            {
                if (current is NavigationViewItem item)
                {
                    string id = AutomationProperties.GetAutomationId(item);
                    // Only this window's declared sidebar items are trusted.
                    // A nested content control can reuse a string AutomationId.
                    return ReferenceEquals(FindWorkspaceNavigationItem(id), item) ? id : null;
                }

                current = VisualTreeHelper.GetParent(current);
            }

            return null;
        }

        private string? GetSelectedWorkspaceAutomationId()
        {
            if (NavView?.SelectedItem is not NavigationViewItem selectedItem)
            {
                return null;
            }

            string id = AutomationProperties.GetAutomationId(selectedItem);
            return WorkspaceNavigationOrder.IsWorkspaceAutomationId(id) ? id : null;
        }

        private void RememberWorkspaceNavigationFocus(string automationId)
        {
            if (!WorkspaceNavigationOrder.IsWorkspaceAutomationId(automationId)) return;

            _workspaceNavigationFocusedAutomationId = automationId;
            _workspaceNavigationSelectedAutomationIdAtFocus = GetSelectedWorkspaceAutomationId();
        }

        private NavigationViewItem? FindWorkspaceNavigationItem(string automationId) => automationId switch
        {
            WorkspaceNavigationOrder.ChatAutomationId => ChatNavItem,
            WorkspaceNavigationOrder.CreateAutomationId => CreateNavItem,
            WorkspaceNavigationOrder.ProjectsAutomationId => ProjectsNavItem,
            WorkspaceNavigationOrder.GameLibraryAutomationId => GameLibraryNavItem,
            WorkspaceNavigationOrder.DocumentSearchAutomationId => DocumentSearchNavItem,
            WorkspaceNavigationOrder.ModelHubAutomationId => ModelHubNavItem,
            WorkspaceNavigationOrder.ModelRoutingAutomationId => ModelRoutingNavItem,
            WorkspaceNavigationOrder.LifecycleAutomationId => LifecycleNavItem,
            WorkspaceNavigationOrder.WorkflowAutomationId => WorkflowNavItem,
            WorkspaceNavigationOrder.ToolsAutomationId => ToolsNavItem,
            WorkspaceNavigationOrder.ObservabilityAutomationId => ObservabilityNavItem,
            WorkspaceNavigationOrder.UpdatesAutomationId => UpdatesNavItem,
            WorkspaceNavigationOrder.RuntimeAutomationId => RuntimeNavItem,
            WorkspaceNavigationOrder.SettingsAutomationId => SettingsNavItem,
            WorkspaceNavigationOrder.HelpAutomationId => HelpNavItem,
            _ => null
        };

        public async Task ShowKeyboardShortcutsDialogAsync()
        {
            if (Content == null || Content.XamlRoot == null) return;

            const string overlayId = "KeyboardShortcutsDialog";
            OverlayEscapeManager.Instance.Push(new OverlayDescriptor(
                overlayId,
                OverlayKind.Dialog,
                isDismissibleOnEscape: true,
                triggeringControlAutomationId: "MainWindow_Shortcuts_Button",
                accessibleLabel: "Keyboard Shortcuts"));

            try
            {
                string markdown = AccessibleKeyboardRegistry.Default.GenerateCheatSheetMarkdown();
                var dialog = new ContentDialog
                {
                    Title = T("Keyboard Shortcuts", "Scorciatoie da tastiera"),
                    Content = new ScrollViewer
                    {
                        MaxHeight = 450,
                        Content = RenderMarkdownPanel(markdown)
                    },
                    CloseButtonText = T("Close", "Chiudi"),
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = Content.XamlRoot
                };

                await dialog.ShowAsync();
            }
            finally
            {
                OverlayEscapeManager.Instance.Pop(overlayId);
            }
        }
    }
}
