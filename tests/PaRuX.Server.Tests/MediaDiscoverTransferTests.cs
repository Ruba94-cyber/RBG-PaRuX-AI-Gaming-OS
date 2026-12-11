using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaDiscoverTransferTests
{
    private static RecommendedCheckpoint Offer() => new()
    { FileName = "checkpoint.safetensors", Revision = new string('a', 40), Sha256 = new string('b', 64), EstimatedSizeBytes = 128 };

    private static ModelDownloadStatus Job(string state = "completed") => new()
    {
        Id = "11111111111111111111111111111111",
        FileName = "checkpoint.safetensors", Revision = new string('a', 40), Sha256 = new string('b', 64),
        BytesDownloaded = state == "completed" ? 128 : 64, TotalBytes = 128, Status = state,
        VerificationStatus = state == "completed" ? "verified" : null
    };

    [Fact]
    public void No_saved_transfer_does_not_block_the_existing_new_publisher_review()
    {
        var offer = Offer();
        offer.Revision = null;
        offer.Sha256 = null;
        var state = MediaDiscoverTransfer.Observe(offer, []);
        Assert.False(state.Unavailable);
        Assert.Null(state.Job);
        Assert.Null(MediaDiscoverTransfer.Describe(state, false));
    }

    [Fact]
    public void Exact_verified_completion_is_historical_and_opens_media_without_claiming_installation()
    {
        var observation = MediaDiscoverTransfer.Observe(Offer(), [Job()]);
        var presented = MediaDiscoverTransfer.Describe(observation, italian: false)!;
        Assert.Equal("Verified transfer", presented.Headline);
        Assert.Contains("does not confirm", presented.Fix);
        Assert.Equal(ModelDiscoverPolicy.CardAction.Use, presented.Primary);
    }

    [Theory]
    [InlineData("old-revision")]
    [InlineData("foreign-sha")]
    [InlineData("case-alias")]
    [InlineData("length")]
    [InlineData("unverified")]
    [InlineData("ambiguous")]
    [InlineData("invalid-id")]
    [InlineData("duplicate-id")]
    [InlineData("unknown-pin")]
    public void Same_name_never_lends_control_or_a_verified_badge(string kind)
    {
        RecommendedCheckpoint offer = Offer();
        ModelDownloadStatus job = Job();
        ModelDownloadStatus[] records = [job];
        switch (kind)
        {
            case "old-revision": job.Revision = new string('c', 40); break;
            case "foreign-sha": job.Sha256 = new string('d', 64); job.Status = "paused"; break;
            case "case-alias": job.FileName = "CHECKPOINT.safetensors"; break;
            case "length": job.TotalBytes++; break;
            case "unverified": job.VerificationStatus = "unavailable"; break;
            case "ambiguous": records = [job, Job("paused")]; break;
            case "invalid-id": job.Id = "../paused"; break;
            case "duplicate-id":
                ModelDownloadStatus other = Job();
                other.FileName = "different.safetensors";
                records = [job, other];
                break;
            case "unknown-pin": offer.Revision = null; break;
        }
        var observation = MediaDiscoverTransfer.Observe(offer, records);
        Assert.Null(observation.Job);
        Assert.False(observation.Authorizes(job));
        Assert.Equal("Transfer not confirmed", MediaDiscoverTransfer.Describe(observation, italian: false)?.Headline);
    }

    [Fact]
    public void Settings_recommendation_reports_the_verified_download_but_never_selects_by_basename()
    {
        const string relativePath = "src/PaRuX.App/Views/SettingsView.xaml.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relativePath))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relativePath));
        int start = source.IndexOf("private async Task RefreshRecommendedCheckpointsAsync()", StringComparison.Ordinal);
        int end = source.IndexOf("private static bool PathsMatch(", start, StringComparison.Ordinal);
        string flow = source[start..end];
        Assert.Contains("Download checkpoint", flow, StringComparison.Ordinal);
        Assert.Contains("reviewed.MatchesVerifiedTransfer(id, status)", flow, StringComparison.Ordinal);
        Assert.Contains("no checkpoint was selected here", flow, StringComparison.Ordinal);
        Assert.DoesNotContain("ActivateAsync", flow, StringComparison.Ordinal);
        Assert.DoesNotContain("SetCheckpointAsync", flow, StringComparison.Ordinal);
        Assert.DoesNotContain("InstallForAutomaticAsync", flow, StringComparison.Ordinal);
    }

    [Fact]
    public void Discover_transfer_controls_do_not_guess_a_text_job_by_similar_name()
    {
        const string relativePath = "src/PaRuX.App/Views/ModelHubView.Discover.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relativePath))) root = root.Parent;
        Assert.NotNull(root);
        string source = File.ReadAllText(Path.Combine(root.FullName, relativePath));
        Assert.DoesNotContain("FindJobForFile(", source, StringComparison.Ordinal);
        Assert.Equal(2, source.Split("ModelDownloadStatus? job = media?.Job;", StringSplitOptions.None).Length - 1);
        Assert.Contains("DiscoverMediaTransfer(card.Entry)?.Authorizes(card.Job) == true", source, StringComparison.Ordinal);
        Assert.Contains("ShowHubTab(ModelHubTab.Downloads)", source, StringComparison.Ordinal);
    }

    [Fact]
    public void Exact_active_job_is_actionable_but_new_snapshot_cannot_reuse_old_button()
    {
        var original = Job("paused");
        Assert.True(MediaDiscoverTransfer.Observe(Offer(), [original]).Authorizes(original));
        Assert.False(MediaDiscoverTransfer.Observe(Offer(), [Job("paused")]).Authorizes(original));
        var revised = Offer();
        revised.Revision = new string('c', 40);
        Assert.False(MediaDiscoverTransfer.Observe(revised, [original]).Authorizes(original));
        Assert.Null(MediaDiscoverTransfer.Describe(MediaDiscoverTransfer.Observe(Offer(), []), italian: true));
    }
}
