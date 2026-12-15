using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StartChatOfferReviewWiringTests
{
    [Fact]
    public void Chat_button_captures_its_displayed_offer_instead_of_using_the_next_recommendation()
    {
        string start = Read("ModelHubView.Start.cs");
        Assert.Contains("RecommendedModel? displayedOffer = _startTextOffer;", start);
        Assert.Contains("FirstModelAdvice? displayedAdvice = _firstAdvice;", start);
        Assert.Contains("button, displayedOffer, displayedAdvice, displayedGeneration, displayedVisit", start);
        Assert.DoesNotContain("ChooseRecommendedFileAsync(_startTextOffer)", start);
    }

    [Fact]
    public void The_existing_consent_path_keeps_the_exact_Start_offer_boundary()
    {
        string start = Read("ModelHubView.Start.cs");
        Assert.Contains("visit == _startChatOfferVisit && OwnsStartNavigation(button)", start);
        Assert.Contains("generation == _refreshGeneration && !_refreshBusy", start);
        Assert.Contains("ReferenceEquals(reviewedOffer, _startTextOffer)", start);
        Assert.Contains("advice, _firstAdvice, reviewedOffer, DateTimeOffset.UtcNow", start);
        Assert.Contains("ChooseRecommendedFileAsync(reviewedOffer, OwnsOffer)", start);
        Assert.Contains("_startChatOfferVisit++;", start);
        Assert.Contains("if (tabChanged && _activeTab == ModelHubTab.Start) RetireStartEngineReview();",
            Read("ModelHubView.Tabs.cs"));
        string hub = Read("ModelHubView.cs");
        Assert.Contains("stillOwnsSource?.Invoke() != false", hub);
        Assert.Contains("ChooseQuantChoiceAsync(selected.RepoId, selected.Choice, recommendation, RecommendationIsCurrent)", hub);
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
