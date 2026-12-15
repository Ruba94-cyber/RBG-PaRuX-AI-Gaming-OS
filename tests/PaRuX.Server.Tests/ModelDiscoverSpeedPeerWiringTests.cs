using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoverSpeedPeerWiringTests
{
    [Theory]
    [InlineData("same")]
    [InlineData("peer-restarted")]
    [InlineData("peer-unavailable")]
    [InlineData("review-replaced")]
    [InlineData("target-changed")]
    public void A_measured_label_retires_when_its_core_or_exact_review_changes(string scenario)
    {
        var peer = new WorkflowQueueIdentity(new Uri("http://127.0.0.1:51123/"), "synthetic", 12, 30, 40, "fixture", "fixture");
        var changedPeer = peer with { ProcessStartUtcTicks = 31 };
        var target = new DiscoverSpeedTarget(new string('a', 64), new("demo.gguf", "fixture", 10, DateTime.UnixEpoch),
            "fixture/model", new string('b', 40), "demo.gguf", "fixture", new string('c', 64));
        var display = new DiscoverSpeedDisplayScope(target, peer);
        Assert.True(display.TryRetain(target, peer, peer));
        bool same = scenario == "same";
        Assert.Equal(same, display.TryRetain(
            scenario == "target-changed" ? target with { Sha256 = new string('d', 64) } : target,
            scenario == "review-replaced" ? changedPeer : peer,
            scenario == "peer-unavailable" ? null : scenario == "peer-restarted" ? changedPeer : peer));
        Assert.Equal(same, display.TryRetain(target, peer, peer)); // No resurrection on a restored observation.
    }

    [Fact]
    public void Existing_visible_poll_retires_receipts_before_waiting_on_downloads()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, "src", "PaRuX.App", "Views", "ModelHubView.Discover.cs"));
        int start = view.IndexOf("private async Task PollDiscoverAsync()", StringComparison.Ordinal);
        int ownership = view.IndexOf("if (!OwnsPoll()) return;", start, StringComparison.Ordinal);
        int retire = view.IndexOf("RetireChangedDiscoverSpeedDisplays();", start, StringComparison.Ordinal);
        int busy = view.IndexOf("if (_discoverPollBusy) return;", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && ownership > start && retire > ownership && busy > retire);
        string retirement = view[view.IndexOf("private void RetireChangedDiscoverSpeedDisplays()", StringComparison.Ordinal)
            ..view.IndexOf("private async Task CheckDiscoverSpeedAsync", StringComparison.Ordinal)];
        Assert.Contains("card.Root.IsLoaded && card.SpeedDisplayScope is not null", retirement);
        Assert.Contains("TryReadReviewedCoreIdentity()", retirement);
        Assert.Contains("CurrentDiscoverSpeedTarget(card.Entry)", retirement);
        Assert.Contains("card.SpeedDisplayScope = null;", retirement);
        Assert.Contains("UpdateDiscoverSpeed(card);", retirement);
        Assert.DoesNotContain("ReadVerifiedCandidateSpeedAsync", retirement);
        Assert.DoesNotContain("EnsureRunningAsync", retirement);
        Assert.Equal(2, view.Split("card.SpeedDisplayScope = new(target, reviewedCore);", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Card_speed_uses_the_rendered_inventory_peer_and_never_starts_Core()
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var app = Path.Combine(root.FullName, "src", "PaRuX.App");
        string view = File.ReadAllText(Path.Combine(app, "Views", "ModelHubView.Discover.cs"));
        Assert.Contains("_discoverReviewedPeers.TryGetValue(entry, out WorkflowQueueIdentity? reviewedPeer)", view);
        Assert.Contains("ReviewedDiscoverInventoryPeer(card.Entry) is not { } reviewedCore", view);
        Assert.Contains("bool ReviewedCoreChanged() => ReviewedDiscoverInventoryPeer(card.Entry) != reviewedCore", view);
        Assert.DoesNotContain("&& ReviewedDiscoverInventoryPeer(card.Entry) == reviewedCore;", view);
        Assert.Contains("target, reviewedCore, request.Token", view);
        Assert.Contains("response.Status == \"review_core_changed\" || ReviewedCoreChanged()", view);
        Assert.Contains("card.SpeedStatus = ReviewedCoreChanged() ? DiscoverSpeedCoreChanged()", view);

        string client = File.ReadAllText(Path.Combine(app, "Services", "ModelDownloadClient.cs"));
        int start = client.IndexOf("Task<DiscoverSpeedRead> ReadVerifiedCandidateSpeedAsync", StringComparison.Ordinal);
        Assert.True(start >= 0);
        int end = client.IndexOf("/// <summary>Owner click only:", start, StringComparison.Ordinal);
        Assert.True(end > start);
        string read = client[start..end];
        int before = read.IndexOf("TryReadReviewedCoreIdentity() != reviewedCore", StringComparison.Ordinal);
        int sends = read.IndexOf("MediaCheckpointsClient.SendReviewedAsync<DiscoverSpeedRead>", StringComparison.Ordinal);
        int after = read.IndexOf("TryReadReviewedCoreIdentity() == reviewedCore", StringComparison.Ordinal);
        Assert.True(before >= 0 && sends > before && after > sends);
        Assert.Contains("reviewedCore, \"/api/v1/models/candidate-utility/verified-speed\"", read);
        Assert.Contains("maximumResponseBytes: 8192", read);
        Assert.DoesNotContain("EnsureRunningAsync", read);
    }
}
