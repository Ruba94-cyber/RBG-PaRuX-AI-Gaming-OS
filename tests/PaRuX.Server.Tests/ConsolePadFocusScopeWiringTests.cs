using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ConsolePadFocusScopeWiringTests
{
    [Fact]
    public void Actual_raw_accept_binding_refuses_focus_outside_the_live_console_scope_before_any_control_effect()
    {
        string navigation = Read("MainWindow.PadNavigation.cs");
        Assert.Contains("_consoleRawPad.AcceptRequested += AcceptFocusedConsoleControl;", navigation);
        string accept = navigation[navigation.IndexOf("private void AcceptFocusedConsoleControl()", StringComparison.Ordinal)..];
        int scope = accept.IndexOf("var (root, popup) = ConsoleFocusScope();", StringComparison.Ordinal);
        int outside = accept.IndexOf("!OwnsInteractiveFocus(", StringComparison.Ordinal);
        int recover = accept.IndexOf("if (popup is not null) RescueOverlayFocus(popup);", StringComparison.Ordinal);
        Assert.True(scope >= 0 && outside > scope && recover > outside);
        int stop = accept.IndexOf("return;", recover, StringComparison.Ordinal);
        int apply = accept.IndexOf("TryAcceptSpecialConsoleControl(focused)", StringComparison.Ordinal);
        int peer = accept.IndexOf("CreatePeerForElement(focused)", StringComparison.Ordinal);
        Assert.True(stop > recover && apply > stop && peer > apply);
    }

    [Fact]
    public void Raw_and_WinUI_directions_share_the_scope_fence_before_slider_effects()
    {
        string navigation = Read("MainWindow.PadNavigation.cs");
        Assert.Contains("_consoleRawPad.ActionRaised += action => { if (PlayniteLauncherOpen) ApplyConsoleAction(action); };", navigation);
        Assert.Contains("if (ApplyConsoleAction(action)) e.Handled = true;", navigation);
        Assert.Contains("OwnsInteractiveFocus(focused, root) && TryAdjustFocusedSlider(action, focused)", navigation);
        string overlays = Read("MainWindow.ConsolePad.cs");
        int scope = overlays.IndexOf("private (DependencyObject? Root, Popup? Popup) ConsoleFocusScope()", StringComparison.Ordinal);
        Assert.True(scope >= 0);
        int keyboard = overlays.IndexOf("_keyboardOverlay is { IsOpen: true } keyboard", scope, StringComparison.Ordinal);
        int popup = overlays.IndexOf("var popup = TopInteractivePopup();", scope, StringComparison.Ordinal);
        int handler = overlays.IndexOf("private bool HandleConsoleOverlayAction", scope, StringComparison.Ordinal);
        Assert.True(handler > popup && popup > keyboard && keyboard > scope);
        int admit = overlays.IndexOf("if (!OwnsInteractiveFocus(focused, root))", handler, StringComparison.Ordinal);
        int slider = overlays.IndexOf("TryAdjustFocusedSlider(action, focused)", handler, StringComparison.Ordinal);
        Assert.True(admit > handler && slider > admit);
    }

    [Fact]
    public void Actual_raw_keyboard_callback_and_routed_directions_stay_with_their_console_visit()
    {
        string navigation = Read("MainWindow.PadNavigation.cs");
        Assert.Contains("_consoleRawPad.PadKeyRaised += HandleRawConsoleKeyboardKey;", navigation);
        int keyboard = navigation.IndexOf("private void HandleRawConsoleKeyboardKey", StringComparison.Ordinal);
        Assert.True(keyboard >= 0);
        string direct = navigation[keyboard..];
        Assert.Contains("ReferenceEquals(ConsoleFocusScope().Root, keyboard)", direct);
        Assert.Contains("if (!ConsolePadInputActive) return true;", navigation);
        Assert.DoesNotContain("return TryMoveConsoleFocus(direction.Value, root);", navigation);
        string overlays = Read("MainWindow.ConsolePad.cs");
        Assert.Contains("FocusManager.GetFocusedElement(root) as UIElement", overlays);
        Assert.Contains("depth < 256 && element is UIElement visual", overlays);
    }

    [Fact]
    public void The_current_overlay_must_own_a_visible_enabled_focus_chain_and_the_live_combo_item()
    {
        string overlays = Read("MainWindow.ConsolePad.cs");
        int focus = overlays.IndexOf("private static bool OwnsInteractiveFocus(", StringComparison.Ordinal);
        int visibility = overlays.IndexOf("visual.Visibility != Visibility.Visible", focus, StringComparison.Ordinal);
        int disabled = overlays.IndexOf("visual is Control { IsEnabled: false }", focus, StringComparison.Ordinal);
        int ownership = overlays.IndexOf("ReferenceEquals(visual, container)", focus, StringComparison.Ordinal);
        Assert.True(focus >= 0 && visibility > focus && disabled > focus && ownership > disabled);
        Assert.Contains("OwnsInteractiveFocus(first, child) && first.Focus", overlays);
        int accept = overlays.IndexOf("private bool TryAcceptSpecialConsoleControl", StringComparison.Ordinal);
        int owner = overlays.IndexOf("owner is not { IsEnabled: true, Visibility: Visibility.Visible, IsDropDownOpen: true }", accept, StringComparison.Ordinal);
        int index = overlays.IndexOf("if (index < 0) return true;", accept, StringComparison.Ordinal);
        int select = overlays.IndexOf("owner.SelectedIndex = index;", accept, StringComparison.Ordinal);
        Assert.True(accept >= 0 && owner > accept && index > owner && select > index);
    }

    [Fact]
    public void Dialog_rescue_that_fails_to_focus_its_target_never_reaches_generic_popup_focus()
    {
        string overlays = Read("MainWindow.ConsolePad.cs");
        int rescue = overlays.IndexOf("private bool RescueOverlayFocus", StringComparison.Ordinal);
        Assert.True(rescue >= 0);
        string body = overlays[rescue..];
        int declared = body.IndexOf("target.Focus(FocusState.Programmatic)", StringComparison.Ordinal);
        int safeFallback = body.IndexOf("return close != null && !ReferenceEquals(target, close)", StringComparison.Ordinal);
        int generic = body.IndexOf("return FocusManager.FindFirstFocusableElement(child)", StringComparison.Ordinal);
        Assert.True(declared >= 0 && safeFallback > declared && generic > safeFallback);
        Assert.Contains("OwnsInteractiveFocus(close, child) && close.Focus(FocusState.Programmatic);", body[safeFallback..generic]);
    }

    [Fact]
    public void Back_can_use_the_attached_launcher_without_an_interactive_popup()
    {
        string overlays = Read("MainWindow.ConsolePad.cs");
        Assert.Contains("ConsoleOverlayOpen => ConsoleFocusScope().Root is not null", overlays);
        Assert.Contains("_plDialog is not { IsLoaded: true } launcher", overlays);
        string close = overlays.Split("private void CloseTopConsoleOverlay()")[1]
            .Split("private static ContentDialog? FindDialog")[0];
        Assert.Contains("var (root, popup) = ConsoleFocusScope();", close);
        Assert.Contains("ReferenceEquals(root, keyboard)", close);
        Assert.Contains("if (popup is null)", close);
        Assert.Contains("if (root is ContentDialog launcher) launcher.Hide();", close);
        Assert.Contains("if (popup.Child is not DependencyObject child || !ReferenceEquals(child, root)) return;", close);
    }

    [Fact]
    public void Attached_launcher_focus_recovery_is_Close_only_on_the_exact_live_foreground_scope()
    {
        string navigation = Read("MainWindow.PadNavigation.cs");
        string accept = navigation.Split("private void AcceptFocusedConsoleControl()")[1];
        int rescue = accept.IndexOf("else if (root is ContentDialog launcher) RescueLauncherFocus(launcher);", StringComparison.Ordinal);
        int stop = accept.IndexOf("return; // Recovery or refusal", StringComparison.Ordinal);
        int invoke = accept.IndexOf("invoke.Invoke()", StringComparison.Ordinal);
        Assert.True(rescue >= 0 && stop > rescue && invoke > stop);

        string overlays = Read("MainWindow.ConsolePad.cs");
        Assert.Contains("else if (root is ContentDialog launcher) RescueLauncherFocus(launcher);", overlays);
        string body = overlays.Split("private bool RescueLauncherFocus(ContentDialog launcher)")[1]
            .Split("private bool RescueOverlayFocus")[0];
        Assert.Contains("FindDescendant<Button>(launcher, \"CloseButton\")", body);
        Assert.Contains("ReferenceEquals(FindDialog(close), launcher)", body);
        Assert.Contains("popup is null && ReferenceEquals(scope, launcher)", body);
        Assert.Contains("!OwnsInteractiveFocus(ConsoleFocusedElement(), launcher)", body);
        Assert.Contains("ReferenceEquals(close.XamlRoot, launcher.XamlRoot) && OwnsInteractiveFocus(close, launcher)", body);
        Assert.Contains("IsConsoleLauncherForeground() && ReferenceEquals(_plDialog, launcher)", body);
        Assert.Contains("close.Focus(FocusState.Programmatic)", body);
        Assert.DoesNotContain("FindFirstFocusableElement", body);
        Assert.DoesNotContain(".Hide()", body);
    }

    private static string Read(string name)
    {
        string path = Path.Combine("src", "PaRuX.App", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }
}
