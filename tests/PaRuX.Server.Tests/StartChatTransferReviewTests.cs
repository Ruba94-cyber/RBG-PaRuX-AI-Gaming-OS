using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class StartChatTransferReviewTests
{
    private const string Name = "explicit-Q4.gguf";
    private static readonly string Revision = new('a', 40);
    private static readonly string Digest = new('b', 64);

    private static RecommendedModel Offer() => new()
    {
        SourceKind = "discovered",
        PublicUngatedVerified = true,
        ProviderRevision = Revision,
        ProviderFiles = [new() { Path = "quant/" + Name, Sha256 = Digest, SizeBytes = 100 }]
    };

    private static ModelDownloadStatus Job(string name = Name, string status = "downloading") => new()
    {
        FileName = name, Status = status, Id = Guid.NewGuid().ToString("N"),
        Revision = Revision, Sha256 = Digest, TotalBytes = 100, BytesDownloaded = 40, CreatedUtc = DateTime.UtcNow
    };

    [Theory]
    [InlineData("queued")]
    [InlineData("downloading")]
    [InlineData("retrying")]
    [InlineData("paused")]
    [InlineData("failed")]
    public void Exact_transfer_remains_reachable_even_after_an_unrelated_gguf(string status)
    {
        ModelDownloadStatus exact = Job(status: status);
        Assert.Same(exact, StartChatTransferReview.Find(Offer(), [Job("unrelated.gguf"), exact]));
        Assert.NotEqual(StartChatTransferState.None, StartChatTransferReview.State(exact));
        var review = StartChatTransferReview.From(exact);
        exact.BytesDownloaded += 10;
        Assert.True(review.Matches(exact));
        exact.CreatedUtc = exact.CreatedUtc.AddTicks(1);
        Assert.False(review.Matches(exact));
    }

    [Theory]
    [InlineData("unrelated")]
    [InlineData("same-name-revision")]
    [InlineData("same-name-hash")]
    [InlineData("same-name-size")]
    [InlineData("bounds")]
    [InlineData("duplicate")]
    [InlineData("case-alias")]
    [InlineData("completed")]
    [InlineData("synthetic")]
    [InlineData("multipart")]
    [InlineData("alternate")]
    public void Unrelated_ambiguous_wrong_or_untrusted_transfer_never_owns_the_start_card(string scenario)
    {
        var offer = Offer();
        var job = Job();
        ModelDownloadStatus[] jobs = [job];
        switch (scenario)
        {
            case "unrelated": job.FileName = "unrelated.gguf"; break;
            case "same-name-revision": job.Revision = new string('c', 40); break;
            case "same-name-hash": job.Sha256 = new string('d', 64); break;
            case "same-name-size": job.TotalBytes++; break;
            case "bounds": job.BytesDownloaded = job.TotalBytes + 1; break;
            case "duplicate": jobs = [job, Job()]; break;
            case "case-alias": jobs = [job, Job(Name.ToUpperInvariant())]; break;
            case "completed": job.Status = "completed"; break;
            case "synthetic": job.Id = "local-resume-fixture"; break;
            case "multipart": offer.ProviderFiles.Add(new() { Path = "other.gguf", SizeBytes = 50, Sha256 = Digest }); break;
            case "alternate": offer.ContentProfileId = ModelContentProfileIds.Uncensored; break;
        }
        Assert.Null(StartChatTransferReview.Find(offer, jobs));
    }

    [Theory]
    [InlineData(StartChatTransferState.Downloading, true, "Downloading")]
    [InlineData(StartChatTransferState.Paused, false, "Download paused")]
    [InlineData(StartChatTransferState.Failed, false, "Transfer failed")]
    public void Board_offers_review_not_second_download_without_marking_chat_loaded(
        StartChatTransferState state, bool active, string label)
    {
        var card = ModelHubStartPresenter.Build([new("chat", ModelHubStartPresenter.ChatRuntime(true, true, true, false, false, false),
            new(true, null, "Suggested", 100, null, true, active, .4, false,
                ChatTransfer: state, ChatTransferFileName: Name))], false).Single();
        Assert.Contains(label, card.Steps.Last().Detail);
        Assert.Contains(Name, card.Steps.Last().Detail);
        Assert.Equal("OpenExactChatTransfer", card.Primary.Kind.ToString());
        Assert.NotEqual(StartReadiness.Ready, card.Readiness);
    }

    [Fact]
    public void Transfer_navigation_remains_separate_when_the_chat_engine_still_needs_setup()
    {
        var card = ModelHubStartPresenter.Build([new("chat", ModelHubStartPresenter.ChatRuntime(true, false, false, false, false, false),
            new(true, null, "Suggested", 100, null, true, false, .4, false, ChatTransfer: StartChatTransferState.Paused))], false).Single();
        Assert.Equal(StartActionKind.OpenRuntimeSettings, card.Primary.Kind);
        Assert.Equal("OpenExactChatTransfer", card.Secondary?.Kind.ToString());
    }

    [Fact]
    public void Navigation_rechecks_exact_displayed_transfer_and_never_requeues_or_cancels()
    {
        string relative = Path.Combine("src", "PaRuX.App", "Views", "ModelHubView.Start.cs");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("StartChatTransferReview.Find(offer, _downloadJobs)", view);
        Assert.DoesNotContain("_downloadJobs.FirstOrDefault(j => IsActive(j)", view);
        int begin = view.IndexOf("case StartActionKind.OpenExactChatTransfer:", StringComparison.Ordinal);
        Assert.True(begin >= 0);
        string action = view[begin..view.IndexOf("case StartActionKind.OpenRuntimeSettings:", begin, StringComparison.Ordinal)];
        Assert.Contains("OwnsStartNavigation(button)", action);
        Assert.Contains("TryReadReviewedCoreIdentity() != reviewedPeer", action);
        Assert.Contains("!reviewedTransfer.Matches(latest)", action);
        Assert.Contains("RenderDownloads(_downloadJobs, latest);", action);
        Assert.DoesNotContain("StartDownloadAsync", action);
        Assert.DoesNotContain("PauseDownloadAsync", action);
        Assert.DoesNotContain("CancelDownloadAsync", action);
    }
}
