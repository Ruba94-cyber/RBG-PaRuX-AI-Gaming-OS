using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GameDownloadRetryVisitTests
{
    [Fact]
    public void Portable_retry_remains_explicit_and_scoped_to_its_exact_rendered_review()
    {
        const string relative = "src/PaRuX.App/Views/GameDownloadsPanel.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root!.FullName, relative));
        int begin = view.IndexOf("private async Task RetryPortableInstallAsync(", StringComparison.Ordinal);
        int end = view.IndexOf("private async Task StageCompletedAsync(", StringComparison.Ordinal);
        Assert.True(begin >= 0 && end > begin);
        string retry = view[begin..end];
        Assert.Contains("job.State == GameDownloadStates.Completed && job.IntegrityChecked", view);
        Assert.Contains("RetryPortableInstallAsync(job, card, retry)", view);
        Assert.Contains("VisualTreeHelper.GetParent(node)", retry);
        Assert.Contains("path.Contains(card) || !path.Contains(this)", retry);
        Assert.Contains("_jobs.Children.Contains(card)", retry);
        Assert.Contains("if (element is Expander expander) Observe(expander, Expander.IsExpandedProperty);", retry);
        Assert.Contains("retry.Unloaded += detached;", retry);
        Assert.Contains("retired = true;", retry);
        int consent = retry.IndexOf("await confirm.ShowAsync() != ContentDialogResult.Primary || !OwnsReview() || _busy", StringComparison.Ordinal);
        int submit = retry.IndexOf("await GamingOrchestratorClient.Current.RetryPortableInstallAsync(job.Id)", StringComparison.Ordinal);
        int receipt = retry.IndexOf("updated.Id == job.Id", StringComparison.Ordinal);
        Assert.True(consent >= 0 && submit > consent && receipt > submit);
        Assert.Contains("if (!OwnsReview()) return;", retry[submit..receipt]);
        Assert.Contains("UnregisterPropertyChangedCallback(property, token)", retry);
        Assert.DoesNotContain("StageCompletedGameDownloadAsync", retry);
        Assert.DoesNotContain("StartGameDownload", retry);
    }
}
