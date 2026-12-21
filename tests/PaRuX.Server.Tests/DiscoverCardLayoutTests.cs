using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoverCardLayoutTests
{
    [Theory]
    [InlineData(600, 160, true)]
    [InlineData(382, 160, true)]
    [InlineData(381.99, 160, false)]
    [InlineData(410, 210, false)]
    [InlineData(450, 210, true)]
    [InlineData(200, 30, false)]
    [InlineData(0, 98, false)]
    [InlineData(double.NaN, 98, false)]
    [InlineData(440, double.PositiveInfinity, false)]
    [InlineData(440, -5, false)]
    public void Details_keep_readable_width_before_putting_actions_alongside(
        double width, double measuredActions, bool inline) =>
        Assert.Equal(inline ? (double?)measuredActions : null, DiscoverCardLayout.InlineActionsWidth(width, measuredActions));

    [Fact]
    public void Layout_retains_the_same_reachable_actions_and_transfer_guards()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.Discover.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("private DiscoverCardView BuildDiscoverCard", StringComparison.Ordinal);
        int end = view.IndexOf("private void UpdateDiscoverCard", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string card = view[start..end];
        Assert.Contains("Child = new DiscoverCardPanel(text, actions)", card);
        Assert.Contains("v.Primary.Click += async (_, _) => await DiscoverPrimaryAsync(v)", card);
        Assert.Contains("v.Cancel.Click += async (_, _) => await DiscoverCancelAsync(v)", card);
        Assert.Contains("v.CheckSpeed.Click += async (_, _) => await CheckDiscoverSpeedAsync(v)", card);
        Assert.Contains("TextWrapping = TextWrapping.Wrap", card);
        Assert.Contains("DiscoverCardLayout.InlineActionsWidth(availableSize.Width, _actions.DesiredSize.Width)", card);
        Assert.Contains("Children.Add(details);", card);
        Assert.Contains("Children.Add(actions);", card);
        string measure = card[card.IndexOf("protected override Size MeasureOverride", StringComparison.Ordinal)..];
        Assert.DoesNotContain("Children.Add", measure);
        Assert.DoesNotContain("Children.Clear", measure);
        Assert.DoesNotContain(".Focus(", measure);
        Assert.DoesNotContain("RasterizationScale", measure);
    }
    [Fact]
    public void Discover_search_keeps_the_same_labeled_query_and_dispatch_in_the_measured_adaptive_panel()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.Discover.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("_discoverSearch.PlaceholderText", StringComparison.Ordinal);
        int end = view.IndexOf("AutomationProperties.SetAutomationId(_discoverOnlineNote", start, StringComparison.Ordinal);
        string search = view[start..end];
        Assert.Contains("panel.Children.Add(new DiscoverCardPanel(_discoverSearch, _discoverSearchButton))", search);
        Assert.Contains("WrappedCardActionLabel(searchOnline)", search);
        Assert.Contains("AutomationProperties.SetName(_discoverSearchButton, searchOnline)", search);
        Assert.Contains("ModelHub_Discover_Search_Button", search);
        Assert.Contains("ModelHub_Discover_Search", search);
        Assert.Contains("_discoverSearch.KeyDown += OnDiscoverSearchKeyDown", search);
        Assert.Contains("_discoverSearchButton.Click += async (_, _) => await DiscoverSearchOnlineAsync()", search);
        Assert.DoesNotContain("GridLength.Auto", search);
    }

    [Fact]
    public void Speed_action_cancels_only_its_current_card_and_never_renders_a_late_measurement()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.Discover.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int from = view.IndexOf("private bool OwnsDiscoverSpeedRead", StringComparison.Ordinal);
        int to = view.IndexOf("private MediaDiscoverTransfer.Observation?", StringComparison.Ordinal);
        Assert.True(from >= 0 && to > from);
        string action = view[from..to];
        Assert.Contains("ReferenceEquals(_discoverSpeedReadCard, card)", action);
        Assert.Contains("ReferenceEquals(current, card)", action);
        Assert.Contains("TryStopFromOwner(OwnsDiscoverSpeedRead(card))", action);
        Assert.Contains("Cancel speed check", action);
        Assert.Contains("bool MayPublish() => !request.Token.IsCancellationRequested && OwnsCard();", action);
        Assert.Contains("if (!MayPublish()) return;", action);
        Assert.Contains("else if (request.OwnerStopRequested)", action);
        Assert.Contains("CurrentDiscoverSpeedTarget(card.Entry) == target", action);
        Assert.DoesNotContain("BenchmarkAsync", action);
    }

    [Fact]
    public void Transfer_actions_rescue_only_owned_focus_before_controls_become_unavailable()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.Discover.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));

        int polling = view.IndexOf("private void UpdateDiscoverCard(", StringComparison.Ordinal);
        int helper = view.IndexOf("private void PreserveDiscoverTransferFocus(", StringComparison.Ordinal);
        int fit = view.IndexOf("private void UpdateDiscoverFit(", StringComparison.Ordinal);
        Assert.True(polling >= 0 && helper > polling && fit > helper);
        string update = view[polling..helper];
        int rescue = update.IndexOf("PreserveDiscoverTransferFocus(v,", StringComparison.Ordinal);
        Assert.True(rescue >= 0 && rescue < update.IndexOf("v.Primary.IsEnabled = enabled", StringComparison.Ordinal)
            && rescue < update.IndexOf("v.Cancel.Visibility = canCancel", StringComparison.Ordinal));

        string move = view[helper..fit];
        Assert.Contains("!OwnsDiscoverOnlineView()", move);
        Assert.Contains("ReferenceEquals(visible, card)", move);
        Assert.Contains("ReferenceEquals(focused, card.Cancel)", move);
        Assert.Contains("ReferenceEquals(focused, card.Primary)", move);
        Assert.Contains("ReferenceEquals(control.XamlRoot, root)", move);
        Assert.Contains("CanFocus(_discoverSearch)", move);
        Assert.DoesNotContain("card.Cancel.Focus", move);
        Assert.DoesNotContain("DownloadAsync", move);
        Assert.DoesNotContain("Invoke", move);
        Assert.Contains("PreserveDiscoverTransferFocus(v, primaryAvailable: false, cancelAvailable: true);", view);
        Assert.Contains("PreserveDiscoverTransferFocus(v, primaryAvailable: true, cancelAvailable: false, preferSearch: true);", view);
    }

    [Fact]
    public void Media_search_reuses_the_measured_layout_without_changing_the_action()
    {
        const string relative = "src/PaRuX.App/Views/ModelHubView.MediaCatalogue.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative)))
            root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        int start = view.IndexOf("var discoveryRow =", StringComparison.Ordinal);
        int end = view.IndexOf("_mediaSearchStatusLine = new TextBlock", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        string controls = view[start..end];
        Assert.Contains("new DiscoverCardPanel(searchBox, searchButton)", controls);
        Assert.Contains("Content = WrappedCardActionLabel", controls);
        Assert.Contains("await SearchMediaDiscoveryAsync(searchBox.Text, searchButton)", controls);
        Assert.Contains("await RefreshMediaDiscoveryAsync(refresh, refreshLine)", controls);
        Assert.Contains("ModelHub_MediaDiscovery_Search_Button", controls);
        Assert.DoesNotContain("Width = 320", controls);
        Assert.DoesNotContain("Orientation = Orientation.Horizontal", controls);
    }
}
