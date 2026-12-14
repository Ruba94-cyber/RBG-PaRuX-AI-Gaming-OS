using Xunit;

namespace PaRuX.Server.Tests;

public sealed class ModelDiscoverSpeedPeerWiringTests
{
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
