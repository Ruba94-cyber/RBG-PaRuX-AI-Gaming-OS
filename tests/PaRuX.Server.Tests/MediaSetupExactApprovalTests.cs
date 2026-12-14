using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaSetupExactApprovalTests
{
    [Fact]
    public void Fresh_equivalent_poll_keeps_approval_but_companion_or_exact_offer_change_does_not()
    {
        var shown = Status();
        var approval = MediaSetupPresenter.CheckpointApproval.Capture("video", shown);
        Assert.NotNull(approval);
        Assert.True(approval.Matches("video", Status()));
        shown.Steps[0].SizeBytes += 1;
        Assert.False(approval.Matches("video", shown));
        var different = Status();
        different.CheckpointReview = different.CheckpointReview! with { Revision = new string('c', 40) };
        Assert.False(approval.Matches("video", different));
        Assert.False(approval.Matches("image", Status()));
    }

    [Theory]
    [InlineData("running")]
    [InlineData("queued")]
    [InlineData("blocked")]
    [InlineData("completed")]
    public void Non_reviewable_states_cannot_keep_an_old_approval(string state)
    {
        var shown = Status();
        var approval = MediaSetupPresenter.CheckpointApproval.Capture("video", shown);
        Assert.NotNull(approval);
        shown.State = state;
        Assert.False(approval.Matches("video", shown));
        Assert.Null(MediaSetupPresenter.CheckpointApproval.Capture("video", shown));
    }

    [Fact]
    public void Late_unavailable_or_stale_discovery_does_not_reuse_confirmed_checkpoint()
    {
        var shown = Status();
        var approval = MediaSetupPresenter.CheckpointApproval.Capture("video", shown);
        Assert.NotNull(approval);
        Assert.False(approval.Matches("video", null));
        shown.InventoryReady = true;
        Assert.False(approval.Matches("video", shown));
        shown.InventoryReady = false;
        shown.CheckpointOfferSource = "discovered";
        shown.CheckpointReview = shown.CheckpointReview! with { Source = "discovered" };
        shown.DiscoveryLastSuccessUtc = DateTime.UtcNow.AddDays(-2);
        Assert.Null(MediaSetupPresenter.CheckpointApproval.Capture("video", shown));
    }

    [Fact]
    public void Create_confirmation_is_scoped_through_dispatch_and_not_used_for_inventory_only_checks()
    {
        const string relative = "src/PaRuX.App/Views/MediaSetupCard.cs";
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, relative))) root = root.Parent;
        Assert.NotNull(root);
        string view = File.ReadAllText(Path.Combine(root.FullName, relative));
        Assert.Contains("if (_checkpointApproval is { } pending && !pending.Offer.Matches(_type, status))", view);
        Assert.Contains("await dialog.ShowAsync() == ContentDialogResult.Primary && Owns()", view);
        Assert.Contains("await dispatch(Owns, approvalLifetime.Token)", view);
        Assert.Contains("framework.Unloaded += OnUnloaded", view);
        Assert.Contains("CreateLinkedTokenSource(lifetime.Token, approvalToken)", view);
        Assert.Contains("verifyOnly: verifyMusicCheckpoint || shown.InventoryReady", view);
    }

    private static MediaSetupStatus Status()
    {
        var offer = new string('a', 64);
        return new MediaSetupStatus
        {
            State = "idle", CheckpointOffer = offer, CheckpointOfferName = "wan.safetensors", CheckpointOfferSource = "seed",
            CheckpointReview = new(offer, "video", "wan.safetensors", "fixture/model", new string('b', 40),
                1234, new string('e', 64), "Apache-2.0", "seed"),
            Steps =
            [
                new() { Id = "runtime", State = "pending", SizeBytes = 500, License = "MIT" },
                new() { Id = "video-checkpoint", State = "pending", SizeBytes = 1234, License = "Apache-2.0" }
            ]
        };
    }
}
