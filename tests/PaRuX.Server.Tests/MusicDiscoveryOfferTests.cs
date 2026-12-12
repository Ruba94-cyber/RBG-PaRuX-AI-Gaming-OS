using PaRuX.Contracts;
using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class MusicDiscoveryOfferTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc);
    private static readonly MediaHardware ReferencePc = new(16L << 30, 32L << 30);

    private static MediaRepoSummary Repo(string repo = MusicDiscoveryOffer.PublisherRepository, string? revision = null,
        string license = "apache-2.0") => new()
    {
        Id = repo, Sha = revision ?? new string('a', 40), License = license, PipelineTag = "text-to-audio"
    };

    private static MediaRepoFile File(string? sha = MusicWorkflow.CheckpointSha256,
        long size = MusicWorkflow.CheckpointBytes, string path = MusicWorkflow.RepositoryPath) => new(path, size, sha);

    [Theory]
    [InlineData(4, false)]
    [InlineData(16, true)]
    public void Fresh_music_cuda_bootstrap_uses_nvidia_capacity_without_changing_installed_engine_plan(
        int nvidiaGiB, bool offerExpected)
    {
        const long gib = 1L << 30;
        var inventory = GpuInventoryService.BuildStatus(new[]
        {
            new GpuAdapterStatus { Index = 0, VendorId = 0x1002, DedicatedVideoMemoryBytes = 24 * gib },
            new GpuAdapterStatus { Index = 1, VendorId = GpuInventoryService.NvidiaVendorId, DedicatedVideoMemoryBytes = nvidiaGiB * gib }
        }, "dxgi");
        var hardware = MediaHardware.From(inventory, 64 * gib);
        MediaDiscoveredCandidate item = MusicDiscoveryOffer.FromListing(Repo(), new[] { File() }, Now)!;
        var fresh = MediaSetupPlanner.PlanGuidedMusic(false, MusicCheckpointInventory.Missing, hardware, item, Now, usable: true);
        var established = MediaSetupPlanner.PlanGuidedMusic(true, MusicCheckpointInventory.Missing, hardware, item, Now, usable: true);
        Assert.Equal(offerExpected, MediaSetupPlanner.CheckpointOfferToken(fresh, "music") is not null);
        Assert.Contains("CUDA engine", fresh.Steps.Single(step => step.Id == MediaSetupPlanner.MusicStepId).Detail);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(established, "music"));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void Guided_music_with_local_checkpoint_does_not_offer_an_unqualified_cuda_install(int nvidiaGiB)
    {
        const long gib = 1L << 30;
        var inventory = GpuInventoryService.BuildStatus(new[]
        {
            new GpuAdapterStatus { Index = 0, VendorId = 0x1002, DedicatedVideoMemoryBytes = 24 * gib },
            new GpuAdapterStatus { Index = 1, VendorId = GpuInventoryService.NvidiaVendorId,
                DedicatedVideoMemoryBytes = Math.Max(0, nvidiaGiB) * gib, SharedSystemMemoryBytes = 32 * gib }
        }, "dxgi");
        if (nvidiaGiB == -1) inventory.Available = false;
        MediaHardware hardware = MediaHardware.From(inventory, 64 * gib);
        MediaSetupPlan plan = MediaSetupPlanner.PlanGuidedMusic(false, MusicCheckpointInventory.ExpectedSize,
            hardware, null, null, usable: false);
        MediaSetupStep engine = plan.Steps.Single(step => step.Id == MediaSetupPlanner.ComfyStepId);

        Assert.Equal(nvidiaGiB < 2 ? MediaSetupStepState.Blocked : MediaSetupStepState.Pending, engine.State);
        if (nvidiaGiB < 2)
        {
            Assert.Equal(0, engine.SizeBytes);
            Assert.Contains(nvidiaGiB == -1 ? "Cannot confirm" : "2 GiB", engine.Detail);
        }
        Assert.Equal(MediaSetupStepState.Done, plan.Steps.Single(step => step.Id == MediaSetupPlanner.MusicStepId).State);
        Assert.True(MediaSetupPlanner.PlanGuidedMusic(true, MusicCheckpointInventory.ExpectedSize,
            hardware, null, null, usable: false).Ready);
        Assert.Equal(MediaSetupStepState.Pending,
            MediaSetupPlanner.PlanMusic(false, MusicCheckpointInventory.ExpectedSize).Steps[0].State);
    }

    [Fact]
    public void Only_the_exact_reviewed_public_aio_bytes_are_a_music_candidate()
    {
        MediaDiscoveredCandidate accepted = Assert.IsType<MediaDiscoveredCandidate>(
            MusicDiscoveryOffer.FromListing(Repo(), new[] { File() }, Now));
        Assert.True(MusicDiscoveryOffer.IsEligible(accepted));
        Assert.Null(MusicDiscoveryOffer.FromListing(Repo("other/ace-step"), new[] { File() }, Now));
        Assert.Null(MusicDiscoveryOffer.FromListing(Repo(revision: "main"), new[] { File() }, Now));
        Assert.Null(MusicDiscoveryOffer.FromListing(Repo(license: "other"), new[] { File() }, Now));
        Assert.Null(MusicDiscoveryOffer.FromListing(Repo(), new[] { File(sha: null) }, Now));
        Assert.Null(MusicDiscoveryOffer.FromListing(Repo(), new[] { File(sha: new string('b', 64)) }, Now));
        Assert.Null(MusicDiscoveryOffer.FromListing(Repo(), new[] { File(size: MusicWorkflow.CheckpointBytes + 1) }, Now));
        Assert.Null(MusicDiscoveryOffer.FromListing(Repo(), new[] { File(path: "split_files/" + MusicWorkflow.CheckpointFileName) }, Now));
        Assert.Null(MusicDiscoveryOffer.FromListing(Repo(), new[] { File(), File() }, Now));
    }

    [Fact]
    public void Guide_binds_exact_current_revision_and_hardware_without_switching_the_installed_model()
    {
        var item = MusicDiscoveryOffer.FromListing(Repo(), new[] { File() }, Now)!;
        var listed = MediaSetupPlanner.PlanGuidedMusic(true, MusicCheckpointInventory.Missing, ReferencePc, item, Now, usable: true);
        MediaSetupStep step = Assert.Single(listed.Steps.Where(s => s.State == MediaSetupStepState.Pending));
        Assert.Equal("music-model", step.Id);
        Assert.True(step.IsDiscovered);
        Assert.Equal(item.Revision, step.Revision);
        Assert.Equal(MusicWorkflow.CheckpointSha256, step.Sha256);
        Assert.Equal(MusicWorkflow.CheckpointBytes, step.SizeBytes);
        Assert.Equal(MusicWorkflow.CheckpointFileName, step.FileName);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(listed, "music"));
        var changed = MusicDiscoveryOffer.FromListing(Repo(revision: new string('b', 40)), new[] { File() }, Now)!;
        Assert.NotEqual(MediaSetupPlanner.CheckpointOfferToken(listed, "music"), MediaSetupPlanner.CheckpointOfferToken(
            MediaSetupPlanner.PlanGuidedMusic(true, MusicCheckpointInventory.Missing, ReferencePc, changed, Now, usable: true), "music"));
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(
            MediaSetupPlanner.PlanGuidedMusic(true, MusicCheckpointInventory.Missing, new MediaHardware(null, null), item, Now, usable: true), "music"));
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(
            MediaSetupPlanner.PlanGuidedMusic(true, MusicCheckpointInventory.Missing, new MediaHardware(4L << 30, 16L << 30), item, Now, usable: true), "music"));
        Assert.True(MediaSetupPlanner.PlanGuidedMusic(true, MusicCheckpointInventory.ExpectedSize, ReferencePc, changed, Now, usable: true).Ready);
    }

    [Fact]
    public void Unusable_installed_checkpoint_blocks_even_a_fresh_matching_online_offer()
    {
        var item = MusicDiscoveryOffer.FromListing(Repo(), new[] { File() }, Now)!;
        var plan = MediaSetupPlanner.PlanGuidedMusic(true, MusicCheckpointInventory.Unusable, ReferencePc, item, Now, usable: true);
        MediaSetupStep step = Assert.Single(plan.Steps.Where(step => step.Id == MediaSetupPlanner.MusicStepId));
        Assert.False(plan.Ready);
        Assert.Equal(MediaSetupStepState.Blocked, step.State);
        Assert.Contains("left unchanged", step.Detail);
        Assert.Null(step.DownloadUrl);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(plan, "music"));
    }

    [Fact]
    public void Past_listing_is_dated_history_only_and_never_used_as_a_download_offer()
    {
        var previous = MusicDiscoveryOffer.FromListing(Repo(), new[] { File() }, Now)!;
        var offline = MediaSetupPlanner.PlanGuidedMusic(false, MusicCheckpointInventory.Missing, ReferencePc, previous, Now, usable: false);
        Assert.Equal(Now, offline.DiscoveryLastSuccessUtc);
        Assert.Equal(MusicWorkflow.CheckpointFileName, offline.HistoricalCheckpointName);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(offline, "music"));

        var absentOnLatest = MediaSetupPlanner.PlanGuidedMusic(false, MusicCheckpointInventory.Missing, ReferencePc, previous, Now.AddHours(1), usable: true);
        Assert.Equal(MusicWorkflow.CheckpointFileName, absentOnLatest.HistoricalCheckpointName);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(absentOnLatest, "music"));
        Assert.Null(MediaSetupPlanner.PlanGuidedMusic(false, MusicCheckpointInventory.Missing, ReferencePc, null, null, usable: false).HistoricalCheckpointName);
    }
}
