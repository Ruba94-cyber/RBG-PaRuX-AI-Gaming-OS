using Xunit;

namespace PaRuX.Server.Tests;

public sealed class DiscoverSpeedLocalReflowTests
{
    [Fact]
    public void Only_local_filter_search_and_reveal_opt_in_to_carrying_visible_speed()
    {
        string view = ViewSource();
        Assert.Equal(3, view.Split("retainVisibleSpeed: true", StringSplitOptions.None).Length - 1);
        Assert.Contains("bool retainVisibleSpeed = false", view);
        Assert.Contains("if (retainVisibleSpeed && OwnsDiscoverOnlineView() && !_refreshBusy && !GamingManager.Current.IsActive)", view);
        Assert.Contains("if (previousSpeed.Count > 0)", view);
    }

    [Fact]
    public void Local_card_rebuild_carries_only_completed_receipts_that_pass_the_existing_exact_scope_check()
    {
        string view = ViewSource();
        int start = view.IndexOf("private void RenderDiscover(", StringComparison.Ordinal);
        int end = view.IndexOf("private void RenderDiscoverOnlineNote()", StringComparison.Ordinal);
        string body = view[start..end];
        Assert.Contains("card.Root.IsLoaded && card.SpeedDisplayScope is not null && card.SpeedStatus is not null", body);
        Assert.Contains("observedCore = PaRuXServerController.TryReadReviewedCoreIdentity();", body);
        Assert.Contains("InvalidateDiscoverSpeed();", body);
        Assert.Contains("saved.Scope.TryRetain(card.SpeedTarget, ReviewedDiscoverInventoryPeer(entry), observedCore)", body);
        Assert.Contains("card.SpeedStatus = saved.Status;", body);
        Assert.DoesNotContain("ReadVerifiedCandidateSpeedAsync", body);
    }

    private static string ViewSource()
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", "ModelHubView.Discover.cs");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
