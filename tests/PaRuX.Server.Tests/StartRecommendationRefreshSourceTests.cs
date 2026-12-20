using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StartRecommendationRefreshSourceTests
{
    private static string Source(string file)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", file));
    }

    private static string Slice(string source, string first, string last)
    {
        int start = source.IndexOf(first, StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = source.IndexOf(last, start + first.Length, StringComparison.Ordinal);
        Assert.True(end > start);
        return source[start..end];
    }

    [Fact]
    public void Start_checks_public_metadata_only_on_its_explicit_control()
    {
        string start = Source("ModelHubView.Start.cs");
        Assert.Contains("refresh.Click += async (_, _) => await RefreshStartRecommendationOnClickAsync(refresh, status)", start);
        Assert.Equal(1, start.Split("ModelDownloadClient.Current.RefreshDiscoveryAsync").Length - 1);
        string passive = Slice(start, "private void RefreshStart(bool all)", "private void UpdateStartHardware()");
        Assert.DoesNotContain("RecommendationMetadataRefresh", passive);
        string chat = Source("ChatView.SimpleMode.cs");
        Assert.Contains("HomeSetup_Click(object sender, RoutedEventArgs e) => App.MainWin?.ShowModelHub()", chat);
    }

    [Fact]
    public void Click_does_not_send_chat_content_or_admit_private_or_destructive_actions()
    {
        string method = Slice(Source("ModelHubView.Start.cs"),
            "private async Task RefreshStartRecommendationOnClickAsync", "internal void ShowChatModelsTab");
        Assert.Contains("CorporateMode.IsActive", method);
        Assert.Contains("GamingManager.Current.IsActive", method);
        Assert.Contains("InternetClient.Current.GetStatusIfRunningAsync", method);
        Assert.Contains("ModelDownloadClient.Current.RefreshDiscoveryAsync", method);
        Assert.Contains("ModelDownloadClient.Current.GetAdviceForThisPcAsync", method);
        Assert.DoesNotContain("ChooseRecommendedFileAsync", method);
        Assert.DoesNotContain("CandidateEvaluation", method);
        Assert.DoesNotContain("ChatSession", method);
    }

    [Fact]
    public void Retired_start_or_global_refresh_cannot_publish_new_advice()
    {
        string start = Source("ModelHubView.Start.cs");
        string method = Slice(start, "private async Task RefreshStartRecommendationOnClickAsync",
            "internal void ShowChatModelsTab");
        Assert.Contains("visit == _startChatOfferVisit && generation == _refreshGeneration", method);
        Assert.Contains("!lifetime.IsCancellationRequested", method);
        Assert.Contains("if (!OwnsVisit()) return;", method);
        Assert.True(method.IndexOf("if (!OwnsVisit()) return;", StringComparison.Ordinal)
            < method.IndexOf("_firstAdvice = result.Advice;", StringComparison.Ordinal));
        Assert.Contains("status.Text = string.Empty;", Slice(start, "private void RetireStartRecommendationRefresh", "private void RetireStartEngineReview"));
        Assert.Contains("RetireStartRecommendationRefresh();", Slice(start, "private void RetireStartEngineReview", "private async Task InstallStartEngineAsync"));
        Assert.Contains("RetireStartRecommendationRefresh();", Slice(Source("ModelHubView.cs"), "private async Task RefreshAllAsync", "_refreshBusy = true;"));
    }
}
