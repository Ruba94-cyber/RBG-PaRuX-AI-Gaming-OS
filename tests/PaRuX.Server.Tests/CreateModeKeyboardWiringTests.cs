using Xunit;

namespace PaRuX.Server.Tests;

/// <summary>Source wiring for native keyboard smoke, not a substitute for WinUI focus evidence.</summary>
public sealed class CreateModeKeyboardWiringTests
{
    [Theory]
    [InlineData("Image", "_imagePrompt")]
    [InlineData("Video", "_videoPrompt")]
    [InlineData("Music", "_musicPrompt")]
    [InlineData("Edit", "_editMode")]
    [InlineData("3D", "_threedMode")]
    [InlineData("Speech", "_ttsText")]
    [InlineData("Workflows", "_importWorkflow")]
    [InlineData("Gallery", "gallery.SearchInput")]
    public void The_existing_mode_has_its_own_primary_focus_target(string mode, string target)
    {
        string view = Read("CreateWorkspaceView.cs");
        string row = Assert.Single(view.Split('\n'), line => line.Contains($"(\"{mode}\",", StringComparison.Ordinal));
        Assert.Contains(", " + target + ",", row, StringComparison.Ordinal);
    }

    [Fact]
    public void Focus_button_is_between_the_mode_selector_and_panel_and_does_not_change_modes()
    {
        string view = Read("CreateWorkspaceView.Tabs.cs");
        int selector = view.IndexOf("root.Children.Add(_modeBar);", StringComparison.Ordinal);
        int shortcut = view.IndexOf("root.Children.Add(_focusModeInput);", StringComparison.Ordinal);
        int panel = view.IndexOf("root.Children.Add(host);", StringComparison.Ordinal);
        Assert.True(selector >= 0 && shortcut > selector && panel > shortcut);
        Assert.Contains("\"Create_Focus_Mode_Input_Button\"", view);
        Assert.Contains("_focusModeInput.Click += (_, _) => FocusActiveModeInput();", view);
        Assert.Contains("_modeBar.SelectionChanged += (_, _) => ShowSelectedMode();", view);
        int start = view.IndexOf("private void FocusActiveModeInput()", StringComparison.Ordinal);
        int end = view.IndexOf("/// <summary>Visible tab label;", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string handler = view[start..end];
        Assert.Contains("if (reachedThisView) input.Target.Focus(FocusState.Programmatic);", handler);
        Assert.DoesNotContain("SelectMode(", handler);
        Assert.DoesNotContain(".Click", handler);
        Assert.DoesNotContain(".Text =", handler);
    }

    private static string Read(string name)
    {
        string path = Path.Combine("src", "PaRuX.App", "Views", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, path))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, path));
    }
}
