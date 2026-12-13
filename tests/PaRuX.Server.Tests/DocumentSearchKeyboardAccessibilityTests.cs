using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DocumentSearchKeyboardAccessibilityTests
{
    [Fact]
    public void Document_search_status_uses_a_polite_live_setting_without_moving_focus()
    {
        string view = ReadView();
        int status = view.IndexOf("AutomationProperties.SetAutomationId(_status, \"DocSearch_Status_Text\");",
            StringComparison.Ordinal);
        Assert.True(status >= 0);
        int next = view.IndexOf("root.Children.Add(_status);", status, StringComparison.Ordinal);
        Assert.True(next > status);
        Assert.Contains("AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);", view[status..next]);
        Assert.DoesNotContain("_status.Focus(", view);
    }

    [Fact]
    public void Stop_removal_rescues_only_its_current_keyboard_focus_before_hiding_the_button()
    {
        string view = ReadView();
        int start = view.IndexOf("private void HideSearchStop()", StringComparison.Ordinal);
        int end = view.IndexOf("private void OfferSearchStop(", start, StringComparison.Ordinal);
        string body = view[start..end];
        InOrder(body, "object? previous = _searchStop.Content", "_shown && IsLoaded && Visibility == Visibility.Visible",
            "_searchStop.Visibility == Visibility.Visible", "ReferenceEquals(stop.XamlRoot, root)",
            "ReferenceEquals(FocusManager.GetFocusedElement(root), stop)", "FocusDocumentControl(_query)",
            "if (!ReferenceEquals(_searchStop.Content, previous)) return;", "_searchStop.Content = null",
            "_searchStop.Visibility = Visibility.Collapsed");
        Assert.DoesNotContain("SearchAsync(", body);
        Assert.DoesNotContain("CancelSearch(", body);
    }

    private static void InOrder(string content, params string[] snippets)
    {
        int position = 0;
        foreach (string snippet in snippets)
        {
            int next = content.IndexOf(snippet, position, StringComparison.Ordinal);
            Assert.True(next >= 0, "Missing or out-of-order: " + snippet);
            position = next + snippet.Length;
        }
    }

    private static string ReadView()
    {
        const string relative = "src/PaRuX.App/Views/DocumentSearchView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root!.FullName, relative));
    }
}
