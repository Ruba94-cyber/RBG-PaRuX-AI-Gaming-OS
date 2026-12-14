using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelHubStartEngineReviewWiringTests
{
    [Fact]
    public void Start_engine_uses_one_current_guided_plan_and_dispatches_only_the_reviewed_offer()
    {
        string start = Read("ModelHubView.Start.cs");
        int begin = start.IndexOf("private async Task InstallStartEngineAsync", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string review = start[begin..];
        int get = review.IndexOf("await MediaSetupClient.Current.GetGuidedAsync(type, ct)", StringComparison.Ordinal);
        int details = review.IndexOf("MediaSetupPresenter.CheckpointReviewNote(reviewed, it)", StringComparison.Ordinal);
        int confirmation = review.IndexOf("await dialog.ShowAsync()", StringComparison.Ordinal);
        int current = review.IndexOf("ReferenceEquals(latest, status)", StringComparison.Ordinal);
        int dispatch = review.IndexOf("await MediaSetupClient.Current.StartGuidedAsync(type, reviewed?.Offer, ct, verifyOnly)", StringComparison.Ordinal);
        Assert.True(get >= 0 && get < details && details < confirmation && confirmation < current && current < dispatch);
        Assert.Contains("|| !Owns()", review[confirmation..dispatch]);
        Assert.Contains("reviewed is { Source: not \"discovered\" }", review[get..details]);
        Assert.Contains("verifyOnly = status.InventoryReady", review[get..details]);
        Assert.DoesNotContain("MediaSetupClient.Current.StartAsync(", review);
        Assert.Contains("RetireStartEngineReview();", start[..begin]);
        string tabs = Read("ModelHubView.Tabs.cs");
        Assert.Contains("if (tabChanged && _activeTab == ModelHubTab.Start) RetireStartEngineReview();", tabs);
        Assert.Contains("await MediaSetupClient.Current.StartAsync(type, CancellationToken.None)", tabs);
    }

    private static string Read(string name)
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", name);
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, relative));
    }
}
