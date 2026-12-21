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

        string expectedSha = type == "music" ? MusicWorkflow.CheckpointSha256 : PublisherSha;
        MediaSetupStep validOffer;
        if (type == "music")
        {
            // The pinned ACE-Step workflow accepts only its exact publisher file.
            string path = "checkpoints/" + MusicWorkflow.CheckpointFileName;
            validOffer = new MediaSetupStep(checkpoint, "Checkpoint", MediaSetupStepState.Pending,
                MusicWorkflow.CheckpointBytes, "Fresh fit.", MusicWorkflow.CheckpointFileName,
                MusicDiscoveryOffer.PublisherRepository,
                ModelDiscoveryIdentity.PinnedUrl(MusicDiscoveryOffer.PublisherRepository, Revision, path),
                Revision, MusicWorkflow.License, expectedSha, IsDiscovered: true, FamilyId: MusicDiscoveryOffer.Family)
            { PublisherFilePath = path };
        }
        else
            validOffer = new MediaSetupStep(checkpoint, "Checkpoint", MediaSetupStepState.Pending,
                1_000_000_000, "Fresh fit.", type == "cutout" ? "model.onnx" : "model.safetensors",
                "fixture/models", "https://example.invalid/model", Revision, "apache-2.0", expectedSha,
                IsDiscovered: true);
        plan = new(new[] { validOffer }, now);
        var recovered = service.GetStatus(type, discover: true);
        Assert.Equal("idle", recovered.State);
        Assert.False(recovered.Ready);
        Assert.Null(recovered.Error);
        Assert.Null(recovered.CurrentStepId);
        Assert.True(MediaSetupPresenter.Present(recovered).ButtonEnabled);
        Assert.Equal(MediaSetupPresenter.CheckpointReviewState.Confirmed,
            MediaSetupPresenter.ReadCheckpointReview(type, recovered, out var review, now));
        Assert.Equal(expectedSha, review!.Sha256);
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

    [Theory]
    [InlineData("speech")]
    [InlineData("cutout")]
    public async Task Newly_visible_files_keep_the_active_setup_card_until_the_worker_finishes(string type)
    {
        string stepId = type == "speech" ? MediaSetupPlanner.SpeechStepId : MediaSetupPlanner.CutoutModelStepId;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int installed = 0;
        var service = new MediaSetupService(null!, null!, internet: new InternetSettingsService(
            Path.Combine(Path.GetTempPath(), "media-setup-status-" + Guid.NewGuid().ToString("N"))))
        {
            PlanOverride = (_, _) => SingleSetupStep(stepId, Volatile.Read(ref installed) == 1),
            StepOverride = async (_, _, token) =>
            {
                Volatile.Write(ref installed, 1);
                started.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        };

        service.Start(type);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var status = service.GetStatus(type, discover: true);
            Assert.Equal("running", status.State);
            Assert.True(status.InventoryReady);
            Assert.False(status.Ready);
            var card = MediaSetupPresenter.Present(status);
            Assert.True(card.Visible);
            Assert.True(card.ShowProgress);
            Assert.True(card.ButtonEnabled);
            Assert.Equal("Cancel setup", card.ButtonLabel);
        }
        finally { release.TrySetResult(); }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (service.IsBusy) await Task.Delay(1, timeout.Token);
        var settled = service.GetStatus(type, discover: true);
        Assert.Equal("completed", settled.State);
        Assert.True(settled.Ready);
        Assert.False(MediaSetupPresenter.Present(settled).Visible);
    }

    [Fact]
    public async Task Newly_visible_queued_inventory_does_not_hide_that_setup_is_waiting()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int firstInstalled = 0, secondInstalled = 0;
        var service = new MediaSetupService(null!, null!, internet: new InternetSettingsService(
            Path.Combine(Path.GetTempPath(), "media-setup-status-" + Guid.NewGuid().ToString("N"))))
        {
            PlanOverride = (type, _) => type == "speech"
                ? SingleSetupStep(MediaSetupPlanner.SpeechStepId, Volatile.Read(ref firstInstalled) == 1)
                : SingleSetupStep(MediaSetupPlanner.CutoutModelStepId, Volatile.Read(ref secondInstalled) == 1),
            StepOverride = async (_, type, token) =>
            {
                if (type != "speech") throw new InvalidOperationException("Queued setup should reuse its now-present inventory.");
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
                Volatile.Write(ref firstInstalled, 1);
            }
        };

        service.Start("speech");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("queued", service.Start("cutout").State);
            Volatile.Write(ref secondInstalled, 1);
            var status = service.GetStatus("cutout", discover: true);
            Assert.Equal("queued", status.State);
            Assert.True(status.InventoryReady);
            Assert.False(status.Ready);
            var card = MediaSetupPresenter.Present(status);
            Assert.True(card.Visible);
            Assert.False(card.ButtonEnabled);
        }
        finally { release.TrySetResult(); }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (service.IsBusy) await Task.Delay(1, timeout.Token);
        var settled = service.GetStatus("cutout", discover: true);
        Assert.Equal("completed", settled.State);
        Assert.True(settled.Ready);
    }

    private static MediaSetupPlan SingleSetupStep(string id, bool installed) => new(new[]
    {
        new MediaSetupStep(id, "Fixture", installed ? MediaSetupStepState.Done : MediaSetupStepState.Pending,
            0, "Inert synthetic inventory.")
    });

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
            new object?[] { state, "Earlier result.", "Earlier error.", "old-step", false, null, null, (GuidedMediaDiscoveryPin?)null, null });
    }
}
