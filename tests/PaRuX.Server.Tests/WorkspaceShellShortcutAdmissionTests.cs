using Xunit;

namespace PaRuX.Server.Tests;

public sealed class WorkspaceShellShortcutAdmissionTests
{
    [Fact]
    public void The_shell_does_not_claim_handled_modified_or_unavailable_commands()
    {
        string source = ReadWindow();
        int start = source.IndexOf("private async void RootGrid_AccessibilityKeyDown", StringComparison.Ordinal);
        int end = source.IndexOf("private bool HandleWorkspaceArrowNavigation", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string root = source[start..end];
        Assert.Contains("if (e.Handled) return;", root);
        Assert.Contains("!KeyDown(VirtualKey.Shift) && !KeyDown(VirtualKey.Menu)", root);
        Assert.Contains("!KeyDown(VirtualKey.LeftWindows) && !KeyDown(VirtualKey.RightWindows)", root);
        Assert.Contains("ctrlDown && exactModifiers && canRunShellShortcut", root);
        Assert.Contains("StudioModeToggle is { IsEnabled: true, Visibility: Visibility.Visible }", root);
        Assert.Contains("e.Key == VirtualKey.N && CurrentSetupPlan.ShowAiWorkspaces", root);
        Assert.Contains("SetupProfilePolicy.Parse(SettingsStore.Current.Data.SetupProfileId) != SetupProfile.GamingOnly", root);
    }

    [Fact]
    public void Keyboard_help_is_single_flight_and_releases_the_same_overlay()
    {
        string source = ReadWindow();
        Assert.Contains("e.Key == VirtualKey.F1 && !ctrlDown && exactModifiers && CanOpenKeyboardShortcuts()", source);
        Assert.Contains("!FirstRunSetupScreenOpen && OverlayEscapeManager.Instance.ActiveCount == 0", source);
        int method = source.IndexOf("public async Task ShowKeyboardShortcutsDialogAsync()", StringComparison.Ordinal);
        int admit = source.IndexOf("if (!CanOpenKeyboardShortcuts()", method, StringComparison.Ordinal);
        int claim = source.IndexOf("_keyboardShortcutsDialogOpen = true;", method, StringComparison.Ordinal);
        int push = source.IndexOf("OverlayEscapeManager.Instance.Push", method, StringComparison.Ordinal);
        int show = source.IndexOf("await dialog.ShowAsync();", method, StringComparison.Ordinal);
        int pop = source.IndexOf("OverlayEscapeManager.Instance.Pop(overlayId);", method, StringComparison.Ordinal);
        int release = source.IndexOf("_keyboardShortcutsDialogOpen = false;", method, StringComparison.Ordinal);
        Assert.True(method >= 0 && admit > method && claim > admit && push > claim && show > push && pop > show && release > pop);
    }

    [Fact]
    public void Help_secondary_releases_help_before_reapplying_the_normal_shortcuts_gate()
    {
        string source = ReadWindow("MainWindow.Tour.cs");
        int method = source.IndexOf("internal async Task ShowInAppHelpDialogAsync(Control invoker)", StringComparison.Ordinal);
        Assert.True(method >= 0);
        string help = source[method..];
        int show = help.IndexOf("await dialog.ShowAsync();", StringComparison.Ordinal);
        int secondary = help.IndexOf("showKeyboardShortcuts = true;", StringComparison.Ordinal);
        int release = help.IndexOf("OverlayEscapeManager.Instance.Pop(overlayId);", StringComparison.Ordinal);
        int rootMatch = help.IndexOf("if (showKeyboardShortcuts && Content?.XamlRoot == root && invoker.XamlRoot == root", StringComparison.Ordinal);
        int gate = help.IndexOf("&& CanOpenKeyboardShortcuts())", StringComparison.Ordinal);
        int followUp = help.IndexOf("await ShowKeyboardShortcutsDialogAsync();", StringComparison.Ordinal);
        Assert.True(show >= 0 && secondary > show && release > secondary && rootMatch > release
            && gate > rootMatch && followUp > gate);
        Assert.Contains("invoker.Focus(FocusState.Keyboard);", help[..release]);
    }

    private static string ReadWindow(string file = "MainWindow.Accessibility.cs")
    {
        string relative = Path.Combine("src", "PaRuX.App", file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
