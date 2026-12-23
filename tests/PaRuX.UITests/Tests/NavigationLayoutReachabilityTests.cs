using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using PaRuX.UITests.Infrastructure;
using PaRuX.UITests.PageObjects;
using Xunit;
using Xunit.Abstractions;

namespace PaRuX.UITests.Tests;

/// <summary>
/// BIC-06: every workspace in the navigation model must be reachable by real mouse input and by
/// keyboard at minimum, compact and wide window sizes, with no clipped or off-window items.
/// Window sizes always; the opt-in matrix also verifies a preconfigured native monitor scale.
/// </summary>
[Collection(UiTestCollection.Name)]
public sealed class NavigationLayoutReachabilityTests
{
    private readonly ITestOutputHelper _output;

    public NavigationLayoutReachabilityTests(ITestOutputHelper output) => _output = output;

    private void CheckNativeDpi(UiTestApplication app, NativeDpiAcceptance.Cell cell, uint? expectedDpi, int width, int height, string phase)
    {
        if (expectedDpi is not uint dpi) return;
        nint hwnd = new(app.MainWindow.Properties.NativeWindowHandle.ValueOrDefault);
        _output.WriteLine(phase + ": " + NativeDpiAcceptance.RequireOwnedWindow(cell, hwnd, app.OwnedProcessId, dpi, width, height));
        if (cell.ObserveArtifactOnce(app.OwnedProcessId, Repository.AppExecutable) is { } artifact)
            _output.WriteLine(artifact);
    }

    private static readonly string[] SimpleWorkspaces =
    {
        "Navigation_Create_Item", "Navigation_Projects_Item", "Navigation_GameLibrary_Item",
        "Navigation_ModelHub_Item", "Navigation_Settings_Item", "Navigation_Help_Item"
    };

    private static readonly string[] AdvancedWorkspaces =
    {
        "Navigation_Create_Item", "Navigation_Projects_Item", "Navigation_GameLibrary_Item",
        "Navigation_ModelHub_Item", "Navigation_ModelRouting_Item", "Navigation_Lifecycle_Item",
        "Navigation_Workflows_Item", "Navigation_Tools_Item", "Navigation_Observability_Item",
        "Navigation_Updates_Item", "Navigation_Runtime_Item", "Navigation_Settings_Item", "Navigation_Help_Item"
    };

    private static readonly string[] CorporateWorkspaces =
    {
        "Navigation_DocumentSearch_Item", "Navigation_Settings_Item", "Navigation_Help_Item"
    };

    private const string ChatWorkspace = "Navigation_Chat_Item";
    private const string HelpItem = "Navigation_Help_Item";
    private const string HelpDialog = "MainWindow_InAppHelp_Dialog";

    private static string LandmarkForWorkspace(string navigationId) => navigationId switch
    {
        ChatWorkspace => "Chat_Prompt_TextBox",
        "Navigation_Create_Item" => "Workspace_Create_Page",
        "Navigation_Projects_Item" => "Workspace_Projects_Page",
        "Navigation_GameLibrary_Item" => "Workspace_GamesTools_Page",
        // A SelectorBar has no automation peer of its own, so its first tab is the observable landmark.
        "Navigation_ModelHub_Item" => "ModelHub_Tab_Start",
        "Navigation_ModelRouting_Item" => "Workspace_ModelRouting_Page",
        "Navigation_Lifecycle_Item" => "Workspace_Lifecycle_Page",
        "Navigation_Workflows_Item" => "Workspace_Workflows_Page",
        "Navigation_Tools_Item" => "Workspace_Tools_Page",
        "Navigation_Observability_Item" => "Workspace_Observability_Page",
        "Navigation_Updates_Item" => "Workspace_Updates_Page",
        "Navigation_Runtime_Item" => "Workspace_Runtime_Page",
        "Navigation_Settings_Item" => "Settings_Search_Box",
        "Navigation_DocumentSearch_Item" => "Workspace_DocumentSearch_Page",
        _ => throw new ArgumentOutOfRangeException(nameof(navigationId), "No workspace landmark was declared.")
    };

    public static IEnumerable<object[]> Sizes() => new[]
    {
        new object[] { "narrow", 560, 560 },
        new object[] { "compact", 800, 720 },
        new object[] { "wide", 1400, 900 }
    };

    [Theory, MemberData(nameof(Sizes)), Trait("Category", "Regression"), Trait("Category", "Navigation"), Trait("Category", "Accessibility")]
    public void Every_workspace_is_reachable_by_mouse_and_keyboard_at_each_window_size(string label, int width, int height)
    {
        string testName = "Bic06_nav_reachability_" + label;
        uint? expectedDpi = NativeDpiAcceptance.GetExpectedDpi();
        var nativeCell = new NativeDpiAcceptance.Cell();
        if (expectedDpi is null) _output.WriteLine("Native DPI acceptance NOT RUN: no expected scale configured.");
        using var app = new UiTestApplication(testName, seedConversationHistoryCount: 60);
        try
        {
            var main = new MainWindowPage(app.MainWindow);
            app.ResizeMainWindow(width, height);
            UiWait.ById(app.MainWindow, "Chat_Prompt_TextBox", ControlType.Edit);
            CheckNativeDpi(app, nativeCell, expectedDpi, width, height, "after initial resize");

            bool nativeInput = expectedDpi.HasValue;
            AssertAllReachable(app, SimpleWorkspaces, "simple/" + label, nativeInput);
            EnableAdvancedFromNavigation(app, main);
            foreach (string id in AdvancedWorkspaces) UiWait.ById(app.MainWindow, id, ControlType.ListItem);
            app.ResizeMainWindow(width, height);
            CheckNativeDpi(app, nativeCell, expectedDpi, width, height, "after advanced resize");
            AssertAllReachable(app, AdvancedWorkspaces, "advanced/" + label, nativeInput);
            AssertKeyboardTraversal(app, [ChatWorkspace, .. AdvancedWorkspaces], label, nativeInput);
            CheckNativeDpi(app, nativeCell, expectedDpi, width, height, "after keyboard traversal");
            if (expectedDpi is null) app.CaptureSnapshot("bic06-nav-" + label);
        }
        catch (Exception ex) { if (expectedDpi is null) app.CaptureFailure(testName, ex); throw; }
    }

    [Theory, Trait("Category", "Regression"), Trait("Category", "Navigation"), Trait("Category", "Accessibility")]
    [InlineData("tiny", 420, 480)]
    [InlineData("compact", 800, 720)]
    public void Collapsed_navigation_pane_keeps_every_workspace_reachable_and_can_be_reopened(string label, int width, int height)
    {
        string testName = "Bic06_nav_collapsed_pane_" + label;
        uint? expectedDpi = NativeDpiAcceptance.GetExpectedDpi();
        var nativeCell = new NativeDpiAcceptance.Cell();
        if (expectedDpi is null) _output.WriteLine("Native DPI acceptance NOT RUN: no expected scale configured.");
        using var app = new UiTestApplication(testName, seedConversationHistoryCount: 60);
        try
        {
            var main = new MainWindowPage(app.MainWindow);
            EnableAdvancedFromNavigation(app, main);
            app.ResizeMainWindow(width, height);
            UiWait.ById(app.MainWindow, "Chat_Prompt_TextBox", ControlType.Edit);
            CheckNativeDpi(app, nativeCell, expectedDpi, width, height, "after initial resize");
            bool nativeInput = expectedDpi.HasValue;
            SetNavigationPane(app, open: false);
            AssertCtrlFReopensChatSearchWithoutChangingDraft(app,
                nativeInput ? () => CheckNativeDpi(app, nativeCell, expectedDpi, width, height, "after focusing composer") : null,
                nativeInput ? () => CheckNativeDpi(app, nativeCell, expectedDpi, width, height, "after focusing history search") : null);
            AssertAllReachable(app, AdvancedWorkspaces, "collapsed-pane", nativeInput);
            SetNavigationPane(app, open: true);
            AssertAllReachable(app, AdvancedWorkspaces, "reopened-pane", nativeInput);
            CheckNativeDpi(app, nativeCell, expectedDpi, width, height, "after reopening pane");
            if (expectedDpi is null) app.CaptureSnapshot("bic06-nav-reopened");
        }
        catch (Exception ex) { if (expectedDpi is null) app.CaptureFailure(testName, ex); throw; }
    }

    [Theory, MemberData(nameof(Sizes)), Trait("Category", "Regression"), Trait("Category", "Navigation"), Trait("Category", "Accessibility")]
    public void Corporate_workspaces_are_reachable_in_the_same_window_matrix(string label, int width, int height)
    {
        uint? expectedDpi = NativeDpiAcceptance.GetExpectedDpi();
        var nativeCell = new NativeDpiAcceptance.Cell();
        if (expectedDpi is null) _output.WriteLine("Native DPI acceptance NOT RUN: no expected scale configured.");
        using var app = new UiTestApplication("Bic06_corporate_reachability_" + label,
            extraEnvironment: new Dictionary<string, string> { ["PARUX_CORPORATE"] = "1" });
        app.ResizeMainWindow(width, height);
        UiWait.ById(app.MainWindow, "Chat_Prompt_TextBox", ControlType.Edit);
        CheckNativeDpi(app, nativeCell, expectedDpi, width, height, "after Corporate resize");
        AssertAllReachable(app, CorporateWorkspaces, "corporate/" + label, expectedDpi.HasValue);
        AssertKeyboardTraversal(app, [ChatWorkspace, .. CorporateWorkspaces], "corporate/" + label, expectedDpi.HasValue);
        CheckNativeDpi(app, nativeCell, expectedDpi, width, height, "after Corporate keyboard traversal");
    }

    // Requested HWND bounds are test-host coordinates, not the WinUI layout width in DIPs.
    // Read the pane state from its rendered search control rather than guessing it from pixels.
    private static bool IsVisible(UiTestApplication app, string id) =>
        app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(id)) is { } element
        && !element.Properties.IsOffscreen.ValueOrDefault;

    private static bool IsPaneOpen(UiTestApplication app) => IsVisible(app, "MainWindow_ChatSearch_TextBox");

    private static void SetNavigationPane(UiTestApplication app, bool open)
    {
        // Focusing the page closes an overlay pane with an animation: the toggle already says "Open" while the pane is still
        // drawn. Toggling in between would open it again, so decide only once both agree.
        app.MainWindow.SetForeground();
        UiWait.ForStable(() => UiWait.ById(app.MainWindow, "TogglePaneButton", ControlType.Button).Name
            .StartsWith("Close", StringComparison.Ordinal) == IsPaneOpen(app), "navigation pane finished opening or closing");
        if (IsPaneOpen(app) != open)
        {
            AutomationElement toggle = UiWait.ById(app.MainWindow, "TogglePaneButton", ControlType.Button);
            toggle.Patterns.Invoke.Pattern.Invoke();
        }
        UiWait.For(() => IsPaneOpen(app) == open, open
            ? "navigation pane open with chat search visible" : "navigation pane collapsed with chat search hidden");
    }

    private void AssertCtrlFReopensChatSearchWithoutChangingDraft(UiTestApplication app,
        Action? observeNativeComposer, Action? observeNativeFocus)
    {
        const string searchId = "MainWindow_ChatSearch_TextBox";
        const string query = "0007";
        const string draft = "Unsent synthetic keyboard matrix draft";
        AutomationElement? FindSearchEdit() => app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(searchId))
            ?.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit));

        // Set up only isolated fixture state, then exercise the actual key chord from the composer.
        SetNavigationPane(app, open: true);
        UiWait.For(() => FindSearchEdit() is { } edit && !edit.Properties.IsOffscreen.ValueOrDefault,
            "history search editor visible before shortcut fixture setup");
        FindSearchEdit()!.AsTextBox().Text = query;
        var chat = new ChatPage(app.MainWindow);
        chat.EnterPrompt(draft);
        SetNavigationPane(app, open: false);
        var prompt = chat.Prompt;
        app.MainWindow.SetForeground();
        prompt.Focus();
        UiWait.ForStable(() => !IsPaneOpen(app) && prompt.Properties.HasKeyboardFocus.ValueOrDefault,
            "collapsed history pane and focused unsent Chat composer");
        observeNativeComposer?.Invoke();

        // No UIA invocation or focus fallback can satisfy this keyboard assertion.
        bool SearchHasFocus() => FindSearchEdit() is { } edit && !edit.Properties.IsOffscreen.ValueOrDefault
            && edit.Properties.HasKeyboardFocus.ValueOrDefault;
        UiWait.InputUntil(() => Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_F),
            SearchHasFocus, "Ctrl+F opens the pane and focuses its existing history search");
        UiWait.ForStable(SearchHasFocus, "history search keyboard focus after Ctrl+F");
        var search = FindSearchEdit()!.AsTextBox();
        Assert.Equal(query, search.Text);
        var window = app.MainWindow.Properties.BoundingRectangle.ValueOrDefault;
        var bounds = search.Properties.BoundingRectangle.ValueOrDefault;
        Assert.True(bounds.Width > 0 && bounds.Height > 0 && bounds.Left >= window.Left
            && bounds.Right <= window.Right && bounds.Top >= window.Top && bounds.Bottom <= window.Bottom,
            "Focused history search must fit inside the owned window.");

        if (observeNativeFocus is not null)
        {
            // Refetch around the native observation. A lost/replaced focus cannot
            // borrow either the earlier wait or an observation after pane cleanup.
            bool HasOwnedFocus()
            {
                var focused = FindSearchEdit();
                return focused is not null
                    && focused.Properties.ControlType.TryGetValue(out var controlType)
                    && focused.Properties.HasKeyboardFocus.TryGetValue(out bool keyboardFocus)
                    && focused.Properties.IsEnabled.TryGetValue(out bool enabled)
                    && focused.Properties.IsOffscreen.TryGetValue(out bool offscreen)
                    && focused.Properties.BoundingRectangle.TryGetValue(out var currentEdit)
                    && app.MainWindow.Properties.BoundingRectangle.TryGetValue(out var currentWindow)
                    && NativeDpiAcceptance.IsOwnedHistorySearchFocus(
                        new(currentWindow.Left, currentWindow.Top, currentWindow.Right, currentWindow.Bottom),
                        new(currentEdit.Left, currentEdit.Top, currentEdit.Right, currentEdit.Bottom),
                        controlType == ControlType.Edit, keyboardFocus, enabled, !offscreen);
            }
            const string failure = "BLOCKED: the exact history search Edit was not provably enabled, focused and inside the owned window.";
            Assert.Equal(draft, chat.Prompt.Text);
            Assert.True(HasOwnedFocus(), failure);
            observeNativeFocus();
            Assert.True(HasOwnedFocus(), failure);
            Assert.Equal(draft, chat.Prompt.Text);
            _output.WriteLine(NativeDpiAcceptance.HistorySearchFocusWitness);
        }

        search.Text = string.Empty;
        SetNavigationPane(app, open: false);
        AssertWorkspaceLanding(app, ChatWorkspace, "after Ctrl+F");
        Assert.Equal(draft, chat.Prompt.Text);
        chat.EnterPrompt(string.Empty);
    }

    private static void EnableAdvancedFromNavigation(UiTestApplication app, MainWindowPage main)
    {
        bool startedOpen = IsPaneOpen(app);
        SetNavigationPane(app, open: true);
        UiWait.For(() => IsVisible(app, "MainWindow_StudioMode_Toggle"), "visible Interface toggle");
        main.EnableAdvanced();
        SetNavigationPane(app, startedOpen);
    }

    private static void AssertWorkspaceLanding(UiTestApplication app, string id, string context)
    {
        string landmark = LandmarkForWorkspace(id);
        UiWait.For(() => IsVisible(app, landmark) && !IsVisible(app, "Workspace_LoadError_Text"),
            id + " opened exact workspace landmark " + landmark + " (" + context + ")");
    }

    private static void AssertHelpDismissed(UiTestApplication app, string precedingWorkspace,
        string context, bool requireNativeInput, bool verifyInvokerFocus)
    {
        var page = new KeyboardTraversalPage(app.MainWindow, app);
        UiWait.For(() => page.FindDialog(HelpDialog) is { } help && !help.Properties.IsOffscreen.ValueOrDefault,
            "exact Help dialog displayed (" + context + ")");
        Tap(VirtualKeyShort.ESCAPE, requireNativeInput);
        UiWait.For(() => page.FindDialog(HelpDialog) is null, "Help dialog dismissed by Escape (" + context + ")");
        AssertWorkspaceLanding(app, precedingWorkspace, context + "/after Help");
        if (verifyInvokerFocus)
            UiWait.For(() => app.MainWindow.FindFirstDescendant(cf => cf.ByAutomationId(HelpItem))
                ?.Properties.HasKeyboardFocus.ValueOrDefault == true, "keyboard focus restored to Help (" + context + ")");
    }

    private static void AssertAllReachable(UiTestApplication app, string[] ids, string context, bool requireNativeInput)
    {
        string precedingWorkspace = ChatWorkspace;
        foreach (string id in ids)
        {
            AutomationElement item = UiWait.ById(app.MainWindow, id, ControlType.ListItem);
            item.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            UiWait.For(() => !item.Properties.IsOffscreen.ValueOrDefault, id + " visible (" + context + ")");
            var window = app.MainWindow.Properties.BoundingRectangle.ValueOrDefault;
            var bounds = item.Properties.BoundingRectangle.ValueOrDefault;
            Assert.True(bounds.Width > 0 && bounds.Height > 0, id + " has empty bounds (" + context + ")");
            Assert.True(bounds.Left >= window.Left && bounds.Right <= window.Right
                && bounds.Top >= window.Top && bounds.Bottom <= window.Bottom,
                id + " is clipped outside the window (" + context + "): " + bounds + " vs " + window);

            WaitUntilLayoutIsStable(item, id + " layout settled (" + context + ")");
            // Real mouse activation at the element's clickable point.
            app.MainWindow.SetForeground();
            if (id == HelpItem)
            {
                ClickWorkspace(item, requireNativeInput);
                AssertHelpDismissed(app, precedingWorkspace, context, requireNativeInput, verifyInvokerFocus: false);
                continue;
            }

            UiWait.InputUntil(() => ClickWorkspace(item, requireNativeInput),
                () => item.Patterns.SelectionItem.PatternOrDefault?.IsSelected == true,
                id + " selected by mouse click (" + context + ")");
            AssertWorkspaceLanding(app, id, context);
            precedingWorkspace = id;
        }

        AutomationElement home = UiWait.ById(app.MainWindow, ChatWorkspace, ControlType.ListItem);
        home.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        UiWait.ForOnScreen(home, "Chat workspace");
        WaitUntilLayoutIsStable(home, "Chat workspace layout settled");
        app.MainWindow.SetForeground();
        UiWait.InputUntil(() => ClickWorkspace(home, requireNativeInput),
            () => home.Patterns.SelectionItem.PatternOrDefault?.IsSelected == true &&
                IsVisible(app, "Chat_Prompt_TextBox"), "Chat home restored (" + context + ")");
    }

    private static void ClickWorkspace(AutomationElement item, bool requireNativeInput)
    {
        try { item.Click(); }
        catch (System.ComponentModel.Win32Exception) when (!requireNativeInput)
        {
            if (item.Patterns.SelectionItem.PatternOrDefault != null)
                item.Patterns.SelectionItem.Pattern.Select();
            else
                item.Click(moveMouse: false);
        }
    }

    // Pane open/close and scroll animations move items for a few frames; clicking a moving target is not a
    // product defect, so wait (bounded) for two identical consecutive bounds before the real mouse click.
    private static void WaitUntilLayoutIsStable(AutomationElement element, string description)
    {
        var previous = element.Properties.BoundingRectangle.ValueOrDefault;
        UiWait.For(() =>
        {
            Thread.Sleep(150);
            var current = element.Properties.BoundingRectangle.ValueOrDefault;
            bool stable = current == previous;
            previous = current;
            return stable;
        }, description, TimeSpan.FromSeconds(5));
    }

    // A human key press holds the key for tens of milliseconds. FlaUI's zero-duration Press can lose the
    // WinUI NavigationViewItem KeyUp, after which the next Space/Enter activation is ignored (verified:
    // 1 of N activations with Press, N of N with a 120 ms hold). Tap models a real key press.
    private static void Tap(VirtualKeyShort key, bool requireNativeInput, AutomationElement? fallbackTarget = null,
        Action? fallbackAction = null)
    {
        try
        {
            Keyboard.Pressing(key);
            Thread.Sleep(120);
            Keyboard.Release(key);
        }
        catch (System.ComponentModel.Win32Exception) when (!requireNativeInput)
        {
            if (fallbackTarget != null) fallbackTarget.Focus();
            fallbackAction?.Invoke();
        }
    }

    private static void AssertKeyboardTraversal(UiTestApplication app, string[] ids, string context, bool requireNativeInput)
    {
        AutomationElement first = UiWait.ById(app.MainWindow, ids[0], ControlType.ListItem);
        first.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
        app.MainWindow.SetForeground();
        first.Focus();
        UiWait.For(() => first.Properties.HasKeyboardFocus.ValueOrDefault, ids[0] + " focused (" + context + ")");
        string precedingWorkspace = ids[0];
        AssertWorkspaceLanding(app, precedingWorkspace, context);
        for (int index = 1; index < ids.Length; index++)
        {
            string id = ids[index];
            AutomationElement current = UiWait.ById(app.MainWindow, id, ControlType.ListItem);
            // The first key after a UIA Focus() can be delivered to the host window before the XAML island owns
            // keyboard focus (the app never sees it), so an effect-less press is repeated, bounded.
            UiWait.InputUntil(() => Tap(VirtualKeyShort.DOWN, requireNativeInput, current),
                () => app.MainWindow.FindFirstDescendant(cf =>
                    cf.ByAutomationId(id).And(cf.ByControlType(ControlType.ListItem)))
                ?.Properties.HasKeyboardFocus.ValueOrDefault == true, id + " focused by Down (" + context + ")");
            Tap(VirtualKeyShort.SPACE, requireNativeInput, current, () => current.Patterns.SelectionItem.PatternOrDefault?.Select());
            if (id == HelpItem)
            {
                AssertHelpDismissed(app, precedingWorkspace, context, requireNativeInput, verifyInvokerFocus: true);
                continue;
            }
            UiWait.For(() => current.Patterns.SelectionItem.PatternOrDefault?.IsSelected == true,
                id + " activated by Space (" + context + ")");
            AssertWorkspaceLanding(app, id, context);
            precedingWorkspace = id;
            current.Patterns.ScrollItem.PatternOrDefault?.ScrollIntoView();
            UiWait.For(() => !current.Properties.IsOffscreen.ValueOrDefault,
                id + " visible after keyboard activation (" + context + ")", TimeSpan.FromSeconds(5));
        }
    }
}
