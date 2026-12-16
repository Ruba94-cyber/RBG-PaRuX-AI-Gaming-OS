using PaRuX.Contracts;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GuidedFixedCheckpointReadmissionTests
{
    [Theory]
    [InlineData("music", "unchanged", true)]
    [InlineData("cutout", "unchanged", true)]
    [InlineData("music", "retained", false)]
    [InlineData("cutout", "retained", false)]
    [InlineData("music", "replaced-revision", false)]
    [InlineData("cutout", "replaced-revision", false)]
    [InlineData("music", "unavailable", false)]
    [InlineData("cutout", "unavailable", false)]
    [InlineData("music", "expired", false)]
    [InlineData("cutout", "expired", false)]
    [InlineData("music", "same-artifact-new-batch", true)]
    [InlineData("music", "same-bytes-relocated", false)]
    [InlineData("cutout", "same-artifact-new-batch", true)]
    public async Task Before_model_acquisition_the_existing_workflow_rechecks_its_exact_publisher_offer(
        string type, string change, bool expectedAdmission)
    {
        using var directory = new Scratch();
        var internet = new InternetSettingsService(directory.Path);
        internet.SetEnabled(true);
        DateTime batch = DateTime.UtcNow.AddMinutes(-5);
        var initial = Candidate(type, batch, 'a');
        var live = Snapshot(type, initial, batch);
        int prerequisites = 0, modelSteps = 0;
        string checkpointId = MediaSetupPlanner.GuidedCheckpointStepId(type);
        var service = new MediaSetupService(new RuntimeInstallService(new LocalAiProcessManager(0)),
            new ModelDownloadService(), internet: internet)
        {
            PlanOverride = (_, _) => type == "music"
                ? MediaSetupPlanner.PlanGuidedMusic(Volatile.Read(ref prerequisites) > 0,
                    Volatile.Read(ref modelSteps) > 0 ? MusicCheckpointInventory.ExpectedSize : MusicCheckpointInventory.Missing,
                    MediaHardware.From(new GpuInventoryStatus
                    {
                        Available = true, Source = "dxgi",
                        Adapters = [new() { Index = 0, VendorId = 0x10de, DedicatedVideoMemoryBytes = 24L << 30 }]
                    }, 64L << 30),
                    initial, batch, usable: true)
                : MediaSetupPlanner.PlanGuidedCutout(Volatile.Read(ref prerequisites) > 0,
                    Volatile.Read(ref modelSteps) > 0, 64L << 30, initial, batch, usable: true),
            FixedOfferSnapshotOverride = () => live,
            StepOverride = async (step, _, token) =>
            {
                if (step.Id == checkpointId)
                {
                    Interlocked.Increment(ref modelSteps);
                    return;
                }

                Interlocked.Increment(ref prerequisites);
                await Task.Yield(); // A bounded stand-in for the prerequisite taking time.
                token.ThrowIfCancellationRequested();
                DateTime newer = batch.AddMinutes(1);
                live = change switch
                {
                    "retained" => Snapshot(type, initial, newer),
                    "replaced-revision" => Snapshot(type, Candidate(type, newer, 'b'), newer),
                    "unavailable" => Snapshot(type, null, newer, "fixture unavailable"),
                    "expired" => Snapshot(type, Candidate(type, batch.AddDays(-2), 'a'), batch.AddDays(-2)),
                    "same-artifact-new-batch" => Snapshot(type, Candidate(type, newer, 'a'), newer),
                    "same-bytes-relocated" => Snapshot(type, Relocated(newer), newer),
                    _ => live
                };
            }
        };

        static MediaDiscoveredCandidate Relocated(DateTime newer)
        {
            var changed = Candidate("music", newer, 'a');
            changed.Path = "assets/models/" + MusicWorkflow.CheckpointFileName;
            return changed;
        }

        string offer = Assert.IsType<string>(service.GetStatus(type, discover: true).CheckpointOffer);
        service.Start(type, discover: true, checkpointOffer: offer);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (service.IsBusy) await Task.Delay(10, deadline.Token);

        Assert.Equal(1, Volatile.Read(ref prerequisites));
        Assert.Equal(expectedAdmission ? 1 : 0, Volatile.Read(ref modelSteps));
        if (!expectedAdmission)
        {
            var status = service.GetStatus(type, discover: true);
            Assert.Equal("failed", status.State);
            Assert.Equal(checkpointId, status.CurrentStepId);
            Assert.Contains("no model download was started", status.Message, StringComparison.Ordinal);
        }
    }

    private static MediaDiscoveryLive.Snapshot Snapshot(
        string type, MediaDiscoveredCandidate? candidate, DateTime time, string? error = null) =>
        new(MediaCatalogue.Shipped, (time, time, error, error is null ? "ok" : "failed_cached"),
            ReviewedMusic: type == "music" ? candidate : null,
            ReviewedCutout: type == "cutout" ? candidate : null);

    private static MediaDiscoveredCandidate Candidate(string type, DateTime seen, char revisionMarker)
    {
        bool music = type == "music";
        return new()
        {
            RepoId = music ? MusicDiscoveryOffer.PublisherRepository : CutoutModel.Repository,
            Revision = new string(revisionMarker, 40),
            Path = music ? MusicWorkflow.RepositoryPath : CutoutModel.RepositoryPath,
            FileName = music ? MusicWorkflow.CheckpointFileName : CutoutModel.FileName,
            SizeBytes = music ? MusicWorkflow.CheckpointBytes : CutoutModel.Bytes,
            Sha256 = music ? MusicWorkflow.CheckpointSha256 : CutoutModel.Sha256,
            License = music ? MusicWorkflow.License : CutoutModel.License,
            Lane = "standard",
            Capability = music ? MusicDiscoveryOffer.Capability : CutoutDiscoveryOffer.Capability,
            RegistryFamilyId = music ? MusicDiscoveryOffer.Family : CutoutDiscoveryOffer.Family,
            Precision = music ? "bf16" : "fp32",
            LastSeenUtc = seen,
            MusicSourcePathReviewVersion = music ? MusicDiscoveryOffer.SourcePathReviewVersion : 0
        };
    }

    private sealed class Scratch : IDisposable
    {
        private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("parux-fixed-media-review-");
        internal string Path => _directory.FullName;
        public void Dispose() => _directory.Delete(recursive: true);
    }
}
