using PaRuX.Contracts;
using PaRuX.Services;
using System.Reflection;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MediaSetupBlockedRecoveryTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly string PublisherSha = new('b', 64);
    private static readonly string Revision = new('a', 40);

    [Theory]
    [InlineData("image")]
    [InlineData("edit")]
    [InlineData("video")]
    [InlineData("music")]
    [InlineData("cutout")]
    public void Fresh_review_replaces_a_settled_block_without_starting_setup(string type)
    {
        string checkpoint = MediaSetupPlanner.GuidedCheckpointStepId(type);
        var now = DateTime.UtcNow;
        MediaSetupPlan plan = new(new[] { new MediaSetupStep(checkpoint, "Checkpoint", MediaSetupStepState.Blocked,
            0, "The current fit is still unconfirmed.") });
        var service = Service(type, () => plan);
        SeedSettledState(service, "blocked");
        var blocked = service.GetStatus(type, discover: true);
        Assert.Equal("blocked", blocked.State);
        Assert.Null(blocked.CheckpointReview);
        Assert.False(MediaSetupPresenter.Present(blocked).ButtonEnabled);

        plan = new(new[] { new MediaSetupStep(checkpoint, "Checkpoint", MediaSetupStepState.Pending,
            1_000_000_000, "Fresh fit.", type == "cutout" ? "model.onnx" : "model.safetensors", "fixture/models", "https://example.invalid/model",
            Revision, "apache-2.0", PublisherSha, IsDiscovered: true) }, now);
        var recovered = service.GetStatus(type, discover: true);
        Assert.Equal("idle", recovered.State);
        Assert.False(recovered.Ready);
        Assert.Null(recovered.Error);
        Assert.Null(recovered.CurrentStepId);
        Assert.True(MediaSetupPresenter.Present(recovered).ButtonEnabled);
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Confirmed,
            MediaSetupPresenter.ReadCheckpointReview(type, recovered, out var review, now));
        Assert.Equal(PublisherSha, review!.Sha256);
        Assert.False(service.IsBusy);
    }

    [Fact]
    public void Complete_inventory_after_a_block_offers_verification_without_claiming_ready()
    {
        var plan = new MediaSetupPlan(new[] {
            new MediaSetupStep("image-checkpoint", "Checkpoint", MediaSetupStepState.Done, 0, "Installed."),
            new MediaSetupStep("image-companions", "Companions", MediaSetupStepState.Done, 0, "Present.") });
        var service = Service("image", () => plan);
        SeedSettledState(service, "blocked");

        var status = service.GetStatus("image", discover: true);
        Assert.Equal("idle", status.State);
        Assert.True(status.InventoryReady);
        Assert.False(status.Ready);
        Assert.Null(status.CheckpointOffer);
        Assert.Equal("Verify files", MediaSetupPresenter.Present(status).ButtonLabel);
        Assert.False(service.IsBusy);
    }

    [Theory]
    [InlineData("failed")]
    [InlineData("cancelled")]
    [InlineData("running")]
    [InlineData("queued")]
    public void Fresh_inventory_does_not_replace_other_run_states(string state)
    {
        var service = Service("image", () => new(new[] {
            new MediaSetupStep("image-checkpoint", "Checkpoint", MediaSetupStepState.Pending, 1, "Pending.") }));
        SeedSettledState(service, state);
        var status = service.GetStatus("image", discover: true);
        Assert.Equal(state, status.State);
        Assert.Equal("Earlier result.", status.Message);
        Assert.False(service.IsBusy);
    }

    private static MediaSetupService Service(string type, Func<MediaSetupPlan> plan)
    {
        // GetStatus uses only this fixture plan; no runtime, network, or worker is needed.
        var service = new MediaSetupService(null!, null!, internet: new InternetSettingsService(
            Path.Combine(Path.GetTempPath(), "media-setup-status-" + Guid.NewGuid().ToString("N"))))
        { PlanOverride = (_, _) => plan() };
        typeof(MediaSetupService).GetField("_lastType", PrivateInstance)!.SetValue(service, type);
        return service;
    }

    private static void SeedSettledState(MediaSetupService service, string state)
    {
        // Seed the existing worker result without enqueueing or running a setup step.
        typeof(MediaSetupService).GetMethod("Finish", PrivateInstance)!.Invoke(service,
            new object?[] { state, "Earlier result.", "Earlier error.", "old-step", false, null, null });
    }
}
