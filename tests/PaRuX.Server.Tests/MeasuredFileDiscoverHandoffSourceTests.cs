using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MeasuredFileDiscoverHandoffSourceTests
{
    [Fact]
    public void Advanced_measured_controls_offer_read_only_exact_file_navigation()
    {
        string hub = Read("ModelHubView.cs");
        Assert.Contains("BuildMeasuredFileDiscoverHandoff(discoverTarget, discoverPeer)", hub);
        string action = Read("ModelHubView.MeasuredDiscoverHandoff.cs");
        Assert.Contains("_measuredShortlistVisit.Owns(reviewVisit, _activeTab == ModelHubTab.Text)", action);
        Assert.Contains("GetPinnedShortlistChallenger(target.CandidateKey) != target", action);
        Assert.Contains("_discoverSearch.Text = target.LocalFile.FileName", action);
        Assert.Contains("ShowHubTab(ModelHubTab.Discover)", action);
        Assert.Contains("CurrentDiscoverSpeedTarget(card.Entry) == target", action);
        Assert.Contains("ReviewedDiscoverInventoryPeer(card.Entry) == peer", action);
        Assert.Contains("exact.Length != 1 || !OwnsReviewedPairPeer(peer)", action);
        Assert.Contains("exact[0].CheckSpeed.Focus(FocusState.Programmatic)", action);
        Assert.DoesNotContain("CheckDiscoverSpeedAsync", action);
        Assert.DoesNotContain("SearchAsync(", action);
        Assert.DoesNotContain("SetRoleAsync(", action);
    }

    [Fact]
    public void Typing_again_retires_pending_focus_even_if_the_query_returns_to_the_same_filename()
    {
        Assert.Contains("_measuredDiscoverSearchRevision++", Read("ModelHubView.Discover.cs"));
        Assert.Contains("_measuredDiscoverSearchRevision != searchRevision", Read("ModelHubView.MeasuredDiscoverHandoff.cs"));
    }

    private static string Read(string file)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", file);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
