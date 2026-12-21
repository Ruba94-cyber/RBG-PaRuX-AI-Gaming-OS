using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PaRuX.Contracts;
using PaRuX.Services;

namespace PaRuX;

/// <summary>
/// Gamepad operation of everything that is NOT the page itself while the Playnite launcher dialog is pad-driven: ContentDialogs, flyouts and ComboBox drop-downs
/// (they live in separate popup roots), the on-screen keyboard, text fields, sliders and toggles. It only calls the controls' own
/// public API (Hide, IsDropDownOpen, IsOn, Value, Focus) and the in-app on-screen keyboard; no mouse/keyboard input is synthesised.
/// Text entry deliberately uses the app's own pad-operable keyboard (<c>OnScreenKeyboardOverlay</c>) and NOT the Windows touch
/// keyboard (InputPane/TabTip): the touch keyboard is a touch-only surface that a gamepad cannot drive, so it would strand the owner.
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Open popups (ContentDialog, flyout, ComboBox list, suggestion list) that hold something a pad can focus, oldest first.
    /// Tooltips and other non-interactive popups are ignored.</summary>
    private List<Popup> OpenInteractivePopups()
    {
        var result = new List<Popup>();
        if (RootGrid.XamlRoot is null) return result;
        IReadOnlyList<Popup> popups = VisualTreeHelper.GetOpenPopupsForXamlRoot(RootGrid.XamlRoot);
        if (popups.Count == 0) return result;
        foreach (Popup popup in popups)
        {
            if (!popup.IsOpen || popup.Child is not UIElement child || child.Visibility != Visibility.Visible) continue;
            if (FocusManager.FindFirstFocusableElement(child) is null) continue;
            result.Add(popup);
        }
        return result;
    }

    private Popup? TopInteractivePopup()
    {
        List<Popup> popups = OpenInteractivePopups();
        return popups.Count > 0 ? popups[^1] : null;
    }

    /// <summary>The attached launcher is an overlay even when WinUI exposes no interactive popup.</summary>
    private bool ConsoleOverlayOpen => ConsoleFocusScope().Root is not null;

    private bool ConsolePadInputActive =>
        PlayniteLauncherOpen && System.Threading.Volatile.Read(ref _playniteLauncherClosing) == 0;

    /// <summary>Scope to the foremost live Console input surface, never the main window behind it.</summary>
    private (DependencyObject? Root, Popup? Popup) ConsoleFocusScope()
    {
        if (!ConsolePadInputActive || RootGrid.XamlRoot is not { } xamlRoot ||
            _plDialog is not { IsLoaded: true } launcher || !ReferenceEquals(launcher.XamlRoot, xamlRoot)) return (null, null);
        if (_keyboardOverlay is { IsOpen: true } keyboard)
            return ReferenceEquals(keyboard.XamlRoot, xamlRoot) ? (keyboard, null) : (null, null);
        var popup = TopInteractivePopup();
        return popup?.Child is { } popupChild ? (popupChild, popup) : (launcher, null);
    }

    /// <summary>Handles any pad action while an overlay is open. Returns true (the action is consumed): B closes the overlay,
    /// directions move inside it, everything else is ignored so it cannot act on the page underneath.</summary>
    private bool HandleConsoleOverlayAction(ConsoleNavigationAction action)
    {
        switch (action)
        {
            case ConsoleNavigationAction.Exit:
                CloseTopConsoleOverlay();
                return true;
            case ConsoleNavigationAction.Up or ConsoleNavigationAction.Down or ConsoleNavigationAction.Left or ConsoleNavigationAction.Right:
                var (root, popup) = ConsoleFocusScope();
                if (root is null) return true;
                var focused = ConsoleFocusedElement();
                if (!OwnsInteractiveFocus(focused, root))
                {
                    if (popup is not null) RescueOverlayFocus(popup);
                    else if (root is ContentDialog launcher) RescueLauncherFocus(launcher);
                    else TryMoveConsoleFocus(ToDirection(action), root);
                    return true; // An outside press can recover focus, never adjust the old control.
                }
                if (!TryAdjustFocusedSlider(action, focused)) TryMoveConsoleFocus(ToDirection(action), root);
                return true;
            default:
                return true;
        }
    }

    private static FocusNavigationDirection ToDirection(ConsoleNavigationAction action) => action switch
    {
        ConsoleNavigationAction.Up => FocusNavigationDirection.Up,
        ConsoleNavigationAction.Down => FocusNavigationDirection.Down,
        ConsoleNavigationAction.Left => FocusNavigationDirection.Left,
        _ => FocusNavigationDirection.Right
    };

    private UIElement? ConsoleFocusedElement() => RootGrid.XamlRoot is { } root
        ? FocusManager.GetFocusedElement(root) as UIElement : null;

    /// <summary>D-pad left/right on a focused Slider changes its value (a Slider owns the horizontal axis).</summary>
    private static bool TryAdjustFocusedSlider(ConsoleNavigationAction action, DependencyObject? focused)
    {
        if (action is not (ConsoleNavigationAction.Left or ConsoleNavigationAction.Right)) return false;
        if (focused is not Slider slider || !slider.IsEnabled) return false;
        double coarse = ConsolePadOverlayPolicy.CoarseSliderStep(slider.Minimum, slider.Maximum, slider.StepFrequency);
        slider.Value = ConsolePadOverlayPolicy.NextSliderValue(slider.Value, slider.Minimum, slider.Maximum, coarse,
            action == ConsoleNavigationAction.Right ? 1 : -1);
        return true;
    }

    // ---- Closing -------------------------------------------------------------------------------------------------------------
    private void CloseTopConsoleOverlay()
    {
        try
        {
            var (root, popup) = ConsoleFocusScope();
            if (root is null) return;
            if (_keyboardOverlay is { IsOpen: true } keyboard && ReferenceEquals(root, keyboard))
            {
                keyboard.Close(commit: false);
                return;
            }
            if (popup is null)
            {
                // Keep the existing Closing event and its Back-before-Close
                // decision. The owned launcher need not appear in the popup list.
                if (root is ContentDialog launcher) launcher.Hide();
                return;
            }
            if (popup.Child is not DependencyObject child || !ReferenceEquals(child, root)) return;
            if (FindDialog(child) is { } dialog) { dialog.Hide(); return; }
            if (ConsoleFocusedElement() is ComboBoxItem item && OwnsInteractiveFocus(item, child)
                && ItemsControl.ItemsControlFromItemContainer(item) is ComboBox { IsEnabled: true, Visibility: Visibility.Visible } combo)
            {
                combo.IsDropDownOpen = false;
                combo.Focus(FocusState.Programmatic);
                return;
            }
            popup.IsOpen = false;   // flyout / menu / suggestion list
        }
        catch (Exception ex)
        {
            Log.Write("Console overlay close failed: " + ex.GetType().Name + ": " + ex.Message);
        }
    }

    // ---- Dialog focus rescue -------------------------------------------------------------------------------------------------
    private static ContentDialog? FindDialog(DependencyObject root)
    {
        for (DependencyObject? up = root; up != null; up = VisualTreeHelper.GetParent(up))
            if (up is ContentDialog self) return self;
        return FindDescendant<ContentDialog>(root);
    }

    private static T? FindDescendant<T>(DependencyObject root, string? name = null) where T : FrameworkElement
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed && (name is null || typed.Name == name)) return typed;
            if (FindDescendant<T>(child, name) is { } nested) return nested;
        }
        return null;
    }

    private static bool OwnsInteractiveFocus(DependencyObject? element, DependencyObject container)
    {
        // Focus can outlive a hidden page or a disabled control. Only a bounded,
        // visible, enabled visual path inside the current overlay may own input.
        for (int depth = 0; depth < 256 && element is UIElement visual; depth++)
        {
            if (visual.Visibility != Visibility.Visible || visual is Control { IsEnabled: false }) return false;
            if (ReferenceEquals(visual, container)) return true;
            element = VisualTreeHelper.GetParent(visual);
        }
        return false;
    }

    /// <summary>When no interactive popup represents the exact attached launcher, recover only to its own safe Back/Close button.
    /// This press moves focus only. A missing, retired or unfocusable button does not fall through to a launch control.</summary>
    private bool RescueLauncherFocus(ContentDialog launcher)
    {
        if (!ReferenceEquals(_plDialog, launcher) || !IsConsoleLauncherForeground()) return false;
        if (FindDescendant<Button>(launcher, "CloseButton") is not { IsLoaded: true } close
            || !ReferenceEquals(FindDialog(close), launcher)) return false;

        // Focus lookup can observe a different popup, game window or launcher.
        // Reconfirm the exact foreground scope and never steal a now-valid owned focus.
        var (scope, popup) = ConsoleFocusScope();
        return popup is null && ReferenceEquals(scope, launcher)
            && !OwnsInteractiveFocus(ConsoleFocusedElement(), launcher)
            && ReferenceEquals(close.XamlRoot, launcher.XamlRoot) && OwnsInteractiveFocus(close, launcher)
            && IsConsoleLauncherForeground() && ReferenceEquals(_plDialog, launcher)
            && close.Focus(FocusState.Programmatic);
    }

    /// <summary>When a popup is open but the pad focus is still behind it, moves the focus into it: a dialog gets its default button
    /// (the SAFE one when the dialog named none), any other popup its first focusable element. Returns true when focus was moved.</summary>
    private bool RescueOverlayFocus(Popup popup)
    {
        if (RootGrid.XamlRoot is null || popup.Child is not DependencyObject child) return false;
        if (OwnsInteractiveFocus(ConsoleFocusedElement(), child)) return false;

        if (FindDialog(child) is { } dialog)
        {
            Button? Visible(string name) =>
                FindDescendant<Button>(child, name) is { } b && OwnsInteractiveFocus(b, child) ? b : null;
            Button? primary = Visible("PrimaryButton"), secondary = Visible("SecondaryButton"), close = Visible("CloseButton");
            ConsoleDialogButton declared = dialog.DefaultButton switch
            {
                ContentDialogButton.Primary => ConsoleDialogButton.Primary,
                ContentDialogButton.Secondary => ConsoleDialogButton.Secondary,
                ContentDialogButton.Close => ConsoleDialogButton.Close,
                _ => ConsoleDialogButton.None
            };
            Button? target = ConsolePadOverlayPolicy.PickDialogButton(declared, primary != null, secondary != null, close != null) switch
            {
                ConsoleDialogButton.Primary => primary,
                ConsoleDialogButton.Secondary => secondary,
                ConsoleDialogButton.Close => close,
                _ => null
            };
            if (target != null && target.Focus(FocusState.Programmatic)) return true;
            // A dialog that rejected focus must not fall through to an arbitrary
            // first control (which can be the confirmation button). Try only Close.
            return close != null && !ReferenceEquals(target, close)
                && OwnsInteractiveFocus(close, child) && close.Focus(FocusState.Programmatic);
        }
        return FocusManager.FindFirstFocusableElement(child) is Control first &&
            OwnsInteractiveFocus(first, child) && first.Focus(FocusState.Programmatic);
    }

    // ---- Accept (A) on controls that have no Invoke pattern ------------------------------------------------------------------
    /// <summary>Returns true when <paramref name="focused"/> was handled here (text field, ComboBox, drop-down item, ToggleSwitch, Slider).</summary>
    private bool TryAcceptSpecialConsoleControl(UIElement focused)
    {
        if (focused is ComboBoxItem item && ItemsControl.ItemsControlFromItemContainer(item) is ComboBox owner)
        {
            if (owner is not { IsEnabled: true, Visibility: Visibility.Visible, IsDropDownOpen: true }) return true;
            int index = owner.IndexFromContainer(item);
            if (index < 0) return true;
            owner.SelectedIndex = index;
            owner.IsDropDownOpen = false;
            owner.Focus(FocusState.Programmatic);
            return true;
        }
        if (focused is ComboBox combo) { combo.IsDropDownOpen = !combo.IsDropDownOpen; return true; }
        if (focused is ToggleSwitch toggle) { toggle.IsOn = !toggle.IsOn; return true; }
        if (focused is Slider) return true;   // left/right adjust it; A has nothing to do
        if (focused is RichEditBox rich) { rich.Focus(FocusState.Keyboard); return true; }
        if (_keyboardOverlay is not { IsOpen: true }
            && Views.OnScreenKeyboardOverlay.IsSupportedField(focused, out Control? field) && field is not null)
        {
            RequestConsoleKeyboard(field);
            return true;
        }
        return false;
    }

    /// <summary>Test seam: the number of times a pad asked for the on-screen keyboard (also written to the log).</summary>
    internal int ConsoleKeyboardRequests { get; private set; }

    private void RequestConsoleKeyboard(Control field)
    {
        ConsoleKeyboardRequests++;
        bool opened = EnsureOnScreenKeyboard().Open(field, RootGrid.ActualHeight);
        Log.Write("Console pad: A on a text field -> on-screen keyboard " + (opened ? "opened" : "could not open") + " (" + field.GetType().Name + ").");
    }
}
