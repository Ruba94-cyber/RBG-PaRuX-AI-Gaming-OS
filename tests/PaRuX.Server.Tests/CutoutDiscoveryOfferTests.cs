using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class CutoutDiscoveryOfferTests
{
    private static readonly DateTime Now = new(2026, 12, 8, 0, 0, 0, DateTimeKind.Utc);
    private static MediaRepoSummary Repo(string repo = CutoutModel.Repository, string? revision = null, string license = "mit") => new()
    {
        Id = repo, Sha = revision ?? new string('a', 40), License = license, PipelineTag = CutoutDiscoveryOffer.Pipeline
    };

    private static MediaRepoFile File(string? sha = CutoutModel.Sha256, long size = CutoutModel.Bytes,
        string path = CutoutModel.RepositoryPath) => new(path, size, sha);

    [Fact]
    public void Open_segmentation_repository_and_a_model_name_do_not_prove_runnable_onnx()
    {
        Assert.True(CutoutDiscoveryOffer.IsEligible(CutoutDiscoveryOffer.FromListing(Repo(), new[] { File() }, Now)!));
        Assert.Null(CutoutDiscoveryOffer.FromListing(Repo("mirror/cutout"), new[] { File() }, Now));
        Assert.Null(CutoutDiscoveryOffer.FromListing(Repo(revision: "main"), new[] { File() }, Now));
        Assert.Null(CutoutDiscoveryOffer.FromListing(Repo(license: "other"), new[] { File() }, Now));
        Assert.Null(CutoutDiscoveryOffer.FromListing(Repo(), new[] { File(sha: null) }, Now));
        Assert.Null(CutoutDiscoveryOffer.FromListing(Repo(), new[] { File(sha: new string('b', 64)) }, Now));
        Assert.Null(CutoutDiscoveryOffer.FromListing(Repo(), new[] { File(size: CutoutModel.Bytes + 1) }, Now));
        Assert.Null(CutoutDiscoveryOffer.FromListing(Repo(), new[] { File(path: "onnx/model_fp16.onnx") }, Now));
        Assert.Null(CutoutDiscoveryOffer.FromListing(Repo(), new[] { File(), File() }, Now));
    }

    [Fact]
    public void Fresh_offers_require_cpu_ram_check_and_bind_immutable_revision_and_sha()
    {
        var item = CutoutDiscoveryOffer.FromListing(Repo(), new[] { File() }, Now)!;
        long minimumRam = MediaSetupPlanner.CutoutGuidedRamFloor;
        var listed = MediaSetupPlanner.PlanGuidedCutout(true, false, minimumRam, item, Now, usable: true);
        MediaSetupStep step = Assert.Single(listed.Steps.Where(s => s.State == MediaSetupStepState.Pending));
        Assert.Equal(MediaSetupPlanner.CutoutModelStepId, step.Id);
        Assert.True(step.IsDiscovered);
        Assert.Equal(item.Revision, step.Revision);
        Assert.Equal(CutoutModel.Sha256, step.Sha256);
        Assert.Equal(CutoutModel.Bytes, step.SizeBytes);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(listed, "cutout"));

        var changed = CutoutDiscoveryOffer.FromListing(Repo(revision: new string('b', 40)), new[] { File() }, Now)!;
        Assert.NotEqual(MediaSetupPlanner.CheckpointOfferToken(listed, "cutout"), MediaSetupPlanner.CheckpointOfferToken(
            MediaSetupPlanner.PlanGuidedCutout(true, false, minimumRam, changed, Now, usable: true), "cutout"));
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(
            MediaSetupPlanner.PlanGuidedCutout(true, false, minimumRam - 1, item, Now, usable: true), "cutout"));
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(
            MediaSetupPlanner.PlanGuidedCutout(true, false, null, item, Now, usable: true), "cutout"));
        Assert.True(MediaSetupPlanner.PlanGuidedCutout(true, true, null, null, null, usable: false).Ready);
    }

    [Fact]
    public void Offline_or_missing_current_candidate_never_turns_history_into_download_consent()
    {
        var item = CutoutDiscoveryOffer.FromListing(Repo(), new[] { File() }, Now)!;
        var offline = MediaSetupPlanner.PlanGuidedCutout(false, false, 32L << 30, item, Now, usable: false);
        Assert.Equal(Now, offline.DiscoveryLastSuccessUtc);
        Assert.Equal(CutoutModel.FileName, offline.HistoricalCheckpointName);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(offline, "cutout"));

        var missingNow = MediaSetupPlanner.PlanGuidedCutout(false, false, 32L << 30, item, Now.AddHours(1), usable: true);
        Assert.Equal(CutoutModel.FileName, missingNow.HistoricalCheckpointName);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(missingNow, "cutout"));
    }

    [Fact]
    public void Fresh_publisher_metadata_does_not_offer_replacement_of_an_unverified_local_entry()
    {
        var guided = MediaSetupPlanner.PlanGuidedCutout(false, false, 32L << 30, CutoutDiscoveryOffer.FromListing(Repo(), new[] { File() }, Now), Now,
            usable: true, modelConflict: true);
        var legacy = MediaSetupPlanner.PlanCutout(false, false, modelConflict: true);
        foreach (var plan in new[] { guided, legacy })
        {
            var step = Assert.Single(plan.Steps, step => step.Id == MediaSetupPlanner.CutoutModelStepId);
            Assert.Equal(MediaSetupStepState.Blocked, step.State);
            Assert.Contains("left unchanged", step.Detail);
            Assert.False(plan.Ready);
            Assert.Null(MediaSetupPlanner.CheckpointOfferToken(plan, "cutout"));
        }
    }
}
