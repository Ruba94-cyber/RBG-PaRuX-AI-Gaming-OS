using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameLibraryPagerKeyboardWiringTests
{
    [Fact]
    public void Only_explicit_pager_actions_pass_their_own_focus_origin()
    {
        string view = Read("ManualGameLibraryView.cs");
        Assert.Contains("_page--; RenderGames(_previous);", view);
        Assert.Contains("_page++; RenderGames(_next);", view);
        Assert.Contains("_detectedPage--; RenderDiscoveredGames(_detectedPrevious);", view);
        Assert.Contains("_detectedPage++; RenderDiscoveredGames(_detectedNext);", view);
        Assert.Contains("_filter.TextChanged += (_, _) => { _page = 0; _detectedPage = 0; RenderGames(); RenderDiscoveredGames(); };", view);
        Assert.Contains("_storeFilter.SelectionChanged += (_, _) => { _detectedPage = 0; RenderDiscoveredGames(); };", view);
        Assert.Contains("_stateFilter.SelectionChanged += (_, _) => { _detectedPage = 0; RenderDiscoveredGames(); };", view);
    }

    [Fact]
    public void Both_pagers_transfer_only_exact_owned_focus_before_disabling_an_outgoing_control()
    {
        string cards = Read("ManualGameLibraryView.Cards.cs");
        Assert.Contains("requestedBy, ref _manualPagerRevision);", cards);
        Assert.Contains("requestedBy, ref _storePagerRevision);", cards);
        Assert.Contains("ReferenceEquals(FocusManager.GetFocusedElement(root), requestedBy)", cards);
        Assert.Contains("ReferenceEquals(element, this)", cards);
        Assert.Contains("element.Visibility != Visibility.Visible", cards);
        int enable = cards.IndexOf("remaining.IsEnabled = true;", StringComparison.Ordinal);
        int transfer = cards.IndexOf("remaining.Focus(FocusState.Programmatic);", StringComparison.Ordinal);
        int retire = cards.IndexOf("previous.IsEnabled = hasPrevious;", StringComparison.Ordinal);
        Assert.True(enable >= 0 && transfer > enable && retire > transfer);
        Assert.Contains("if (currentRevision != revision) return;", cards);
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
