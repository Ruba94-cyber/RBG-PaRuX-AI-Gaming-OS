using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoverSearchKeyboardWiringTests
{
    [Fact]
    public void Online_search_key_uses_only_the_current_focused_enabled_action()
    {
        string view = ReadView();
        Assert.Contains("_discoverSearch.KeyDown += OnDiscoverSearchKeyDown;", view);
        int start = view.IndexOf("private async void OnDiscoverSearchKeyDown", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = view.IndexOf("private async Task DiscoverSearchOnlineAsync", start, StringComparison.Ordinal);
        Assert.True(end > start);
        InOrder(view[start..end], "e.Handled || e.Key != Windows.System.VirtualKey.Enter || e.KeyStatus.WasKeyDown",
            "!OwnsDiscoverOnlineView()", "ReferenceEquals(sender, _discoverSearch)",
            "ReferenceEquals(FocusManager.GetFocusedElement(root), _discoverSearch)",
            "!_discoverSearchButton.IsLoaded || !_discoverSearchButton.IsEnabled",
            "ReferenceEquals(_discoverSearchButton.XamlRoot, root)",
            "!_discoverInternetKnown || !_discoverInternetOn || _discoverSearching",
            "string.IsNullOrWhiteSpace(_discoverSearch.Text)",
            "VirtualKey.Control", "VirtualKey.Shift", "VirtualKey.Menu",
            "VirtualKey.LeftWindows", "VirtualKey.RightWindows", "e.Handled = true;",
            "await DiscoverSearchOnlineAsync();");
    }

    [Fact]
    public void Click_and_existing_online_admission_stay_independent_of_keyboard_focus()
    {
        string view = ReadView();
        Assert.Contains("_discoverSearchButton.Click += async (_, _) => await DiscoverSearchOnlineAsync();", view);
        int start = view.IndexOf("private async Task DiscoverSearchOnlineAsync", StringComparison.Ordinal);
        int end = view.IndexOf("private static async Task<bool?> ReadDiscoverInternetAsync", start, StringComparison.Ordinal);
        InOrder(view[start..end], "query.Length == 0 || !OwnsDiscoverOnlineView()", "ReadDiscoverInternetAsync(ct)",
            "if (internetOn != true || !OwnsQuery())", "ModelDownloadClient.Current.SearchAsync");
    }

    [Fact]
    public void Search_refusal_distinguishes_confirmed_off_from_unavailable_status()
    {
        string view = ReadView();
        int start = view.IndexOf("private async Task DiscoverSearchOnlineAsync", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task RefreshDiscoverInternetForVisitAsync", start, StringComparison.Ordinal);
        string search = view[start..end];
        InOrder(search, "SetDiscoverInternetObservation(result.internetOn)", "result.internetOn == false",
            "Search not sent: the Internet switch is off.", "Search not sent: the Internet switch could not be verified.",
            "_discoverInternetKnown = enabled.HasValue;", "_discoverInternetOn = enabled == true;",
            "_discoverInternetReadFailed = !enabled.HasValue;", "catch { return null; }");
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
        const string relative = "src/PaRuX.App/Views/ModelHubView.Discover.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
