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

    [Fact]
    public void Explicit_paging_can_rescue_the_focused_outgoing_button_but_passive_refresh_cannot()
    {
        string view = ReadView();
        int begin = view.IndexOf("private async Task NavigateFolderPageAsync", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        int middle = view.IndexOf("private void ApplyFolderPager", begin, StringComparison.Ordinal);
        int end = view.IndexOf("public async void OnShown", middle, StringComparison.Ordinal);
        string request = view[begin..middle];
        InOrder(request, "outgoing.FocusState == FocusState.Keyboard",
            "ReferenceEquals(FocusManager.GetFocusedElement(root), outgoing)",
            "_folderPageIndex = requested", "RefreshFoldersAsync(false, retryIfBusy: true)");
        string apply = view[middle..end];
        InOrder(apply, "_folderPagerFocus = null", "anchor.Visit == _folderVisit", "anchor.Filter == _folderFilter.Text",
            "anchor.RequestedPage == page.PageIndex", "ReferenceEquals(XamlRoot, anchor.Root)",
            "ReferenceEquals(FocusManager.GetFocusedElement(anchor.Root), anchor.Button)",
            "reverse.IsEnabled = true", "reverse.Focus(FocusState.Keyboard)",
            "_previousFolderPage.IsEnabled = previousEnabled", "_nextFolderPage.IsEnabled = nextEnabled");
        Assert.DoesNotContain("SearchAsync(", apply);
        Assert.DoesNotContain("RefreshFoldersAsync(", apply);
    }

    [Fact]
    public void Query_enter_claims_only_a_current_plain_nonrepeating_search_action()
    {
        string view = ReadView();
        Assert.Contains("_query.KeyDown += OnQueryKeyDown;", view);
        Assert.Contains("go.Click += async (_, _) => await SearchAsync();", view);
        int start = view.IndexOf("private async void OnQueryKeyDown", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = view.IndexOf("private async Task SearchAsync()", start, StringComparison.Ordinal);
        Assert.True(end > start);
        InOrder(view[start..end], "e.Handled || e.Key != Windows.System.VirtualKey.Enter || e.KeyStatus.WasKeyDown",
            "_shown || !IsLoaded || Visibility != Visibility.Visible", "ReferenceEquals(sender, _query)",
            "ReferenceEquals(FocusManager.GetFocusedElement(root), _query)", "_activeSearch is not null",
            "string.IsNullOrWhiteSpace(_query.Text)", "DocumentSearchResultLimit.Resolve(_resultLimit.SelectedIndex) is null",
            "VirtualKey.Control", "VirtualKey.Shift", "VirtualKey.Menu", "VirtualKey.LeftWindows",
            "VirtualKey.RightWindows", "e.Handled = true;", "await SearchAsync();");
    }

    [Fact]
    public void Search_controls_stack_when_the_localized_labels_cannot_share_the_viewport()
    {
        Assert.True(PaRuX.Services.MediaGalleryActionLayout.FitsSingleRow(320, [218, 90]));
        Assert.False(PaRuX.Services.MediaGalleryActionLayout.FitsSingleRow(300, [218, 90]));

        string view = ReadView();
        int start = view.IndexOf("_query.PlaceholderText", StringComparison.Ordinal);
        int end = view.IndexOf("string limitLabel", start, StringComparison.Ordinal);
        string controls = view[start..end];
        InOrder(controls, "Tag = tag,", "TextWrapping = TextWrapping.Wrap",
            "AutomationProperties.SetName(option, label)", "_mode.Items.Add(option)", "_mode.SelectedIndex = 0",
            "_mode.SelectionChanged += (_, _) => InvalidateEditedSearch();",
            "DocSearch_Mode_ComboBox", "SetFolderActionLabel(go, T(", "DocSearch_Search_Button",
            "go.Click += async (_, _) => await SearchAsync();", "root.Children.Add(_query);",
            "var searchActions = new MediaOutputActionPanel();", "DocSearch_SearchActions_Panel",
            "searchActions.Children.Add(_mode);", "searchActions.Children.Add(go);", "root.Children.Add(searchActions);");
        Assert.DoesNotContain("Grid.SetColumn", controls);
        Assert.DoesNotContain(".Focus(", controls);
        InOrder(view, "Content = new ScrollViewer", "VerticalScrollBarVisibility = ScrollBarVisibility.Auto",
            "HorizontalScrollMode = ScrollMode.Disabled", "HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled");
        InOrder(view, "string mode = (_mode.SelectedItem as ComboBoxItem)?.Tag as string ?? ",
            "SearchAsync(q, mode, requested, search.Token, scope)");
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
