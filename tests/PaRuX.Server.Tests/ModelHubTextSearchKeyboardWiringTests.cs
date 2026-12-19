using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHubTextSearchKeyboardWiringTests
{
    [Fact]
    public void Text_search_key_uses_the_current_focused_enabled_action()
    {
        string view = ReadView();
        Assert.Contains("_search.KeyDown += async (sender, e) => await HandleTextSearchKeyDownAsync(sender, e, searchButton);", view);
        int start = view.IndexOf("private async Task HandleTextSearchKeyDownAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = view.IndexOf("private async Task SearchAsync", start, StringComparison.Ordinal);
        Assert.True(end > start);
        InOrder(view[start..end], "e.Handled || e.Key != Windows.System.VirtualKey.Enter || e.KeyStatus.WasKeyDown",
            "_activeTab != ModelHubTab.Text", "_refreshBusy || _candidateIgnoreInFlight.Count > 0",
            "ReferenceEquals(sender, _search)", "ReferenceEquals(FocusManager.GetFocusedElement(root), _search)",
            "!searchButton.IsLoaded || !searchButton.IsEnabled", "ReferenceEquals(searchButton.XamlRoot, root)",
            "VirtualKey.Control", "VirtualKey.Shift", "VirtualKey.Menu", "VirtualKey.LeftWindows",
            "VirtualKey.RightWindows", "e.Handled = true;", "await SearchAsync();");
    }

    [Fact]
    public void Click_and_existing_search_admission_do_not_require_keyboard_focus()
    {
        string view = ReadView();
        Assert.Contains("searchButton.Click += async (_, _) => await SearchAsync();", view);
        int start = view.IndexOf("private async Task SearchAsync(", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = view.IndexOf("private List<ModelSearchResult> FilterSearch()", start, StringComparison.Ordinal);
        Assert.True(end > start);
        InOrder(view[start..end], "_candidateIgnoreInFlight.Count > 0", "_refreshBusy && !expectedRefreshGeneration.HasValue",
            "if (query.Length == 0)", "ModelDownloadClient.Current.SearchAsync");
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
        const string relative = "src/PaRuX.App/Views/ModelHubView.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
