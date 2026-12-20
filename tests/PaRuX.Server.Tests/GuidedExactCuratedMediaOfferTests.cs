using PaRuX.Server;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class GuidedExactCuratedMediaOfferTests
{
    private static readonly DateTime Published = new(2026, 12, 11, 8, 0, 0, DateTimeKind.Utc);
    private const long GiB = 1L << 30;

    [Theory]
    [InlineData("image", "z-image-turbo-nvfp4", 16)]
    [InlineData("edit", "flux2-klein-4b", 24)]
    [InlineData("video", "wan2.2-ti2v-5b-fp16", 24)]
    public void Cold_guided_setup_can_review_the_only_current_canonical_publisher_offer(
        string type, string variantId, int vram)
    {
        var (family, curated) = Canonical(variantId);
        var snapshot = Snapshot(PublisherRow(family, curated));

        Assert.False(snapshot.Catalogue.FindByFileName(curated.FileName)!.Value.Variant.IsDiscovered);
        var guided = snapshot.CatalogueForGuidedSetup(Published);
        var (reviewFamily, reviewedVariant) = guided.FindByFileName(curated.FileName)!.Value;
        Assert.Equal(family.RegistryFamily, reviewFamily.RegistryFamily);
        Assert.Equal(family.MinimumHardware, reviewFamily.MinimumHardware);
        Assert.Equal(family.DefaultJob, reviewFamily.DefaultJob);
        Assert.Equal(curated, reviewedVariant with { Discovery = null, License = curated.License });
        var (plan, step) = Planned(snapshot, type, Published, vram);
        Assert.Equal(MediaSetupStepState.Pending, step.State);
        Assert.True(step.IsDiscovered);
        Assert.Equal(curated.FileName, step.FileName);
        Assert.Equal(curated.Repository, step.RepoId);
        Assert.Equal(curated.Revision, step.Revision);
        Assert.Equal(curated.SizeBytes, step.SizeBytes);
        Assert.Equal(curated.Sha256, step.Sha256);
        Assert.Equal(reviewedVariant.License, step.License);
        Assert.Equal(curated.Path, step.DiscoveryPin?.PublisherPath);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(plan, type));
        Assert.True(MediaSetupPlanner.IsCurrentGuidedCheckpointOffer(guided, Published, step, type));
        Assert.False(MediaSetupPlanner.IsCurrentGuidedCheckpointOffer(snapshot.Catalogue, Published, step, type));
    }

    [Theory]
    [InlineData("wrong-sha")]
    [InlineData("missing-sha")]
    [InlineData("wrong-size")]
    [InlineData("wrong-revision")]
    [InlineData("changed-path")]
    [InlineData("different-repo")]
    [InlineData("wrong-licence")]
    [InlineData("wrong-lane")]
    [InlineData("wrong-workflow")]
    [InlineData("wrong-precision")]
    [InlineData("stale-row")]
    [InlineData("stale-batch")]
    [InlineData("failed-batch")]
    [InlineData("unsupported-access-epoch")]
    [InlineData("ambiguous")]
    [InlineData("no-ram-fit")]
    public void Missing_conflicting_ineligible_or_stale_evidence_cannot_open_setup(string scenario)
    {
        var (family, curated) = Canonical("z-image-turbo-nvfp4");
        var candidate = PublisherRow(family, curated);
        var additional = new List<MediaDiscoveredCandidate>();
        DateTime now = Published;
        switch (scenario)
        {
            case "wrong-sha": candidate.Sha256 = new string('f', 64); break;
            case "missing-sha": candidate.Sha256 = null; break;
            case "wrong-size": candidate.SizeBytes++; break;
            case "wrong-revision": candidate.Revision = new string('e', 40); break;
            case "changed-path": candidate.Path = "other/" + candidate.FileName; break;
            case "different-repo": candidate.RepoId = "other/fixture"; break;
            case "wrong-licence": candidate.License = "MIT"; break;
            case "wrong-lane": candidate.Lane = "uncensored"; candidate.LaneEvidence = "fixture evidence"; break;
            case "wrong-workflow": candidate.Capability = "image.edit"; break;
            case "wrong-precision": candidate.Precision = "bf16"; break;
            case "stale-row": candidate.LastSeenUtc = Published.AddTicks(-1); break;
            case "stale-batch": now = Published.AddDays(1).AddTicks(1); break;
            case "ambiguous":
                var rival = PublisherRow(family, curated);
                rival.RepoId = "other/fixture";
                rival.Key = MediaDiscoveredCandidate.MakeKey(rival.RepoId, rival.Revision, rival.Path);
                additional.Add(rival);
                break;
        }
        candidate.Key = MediaDiscoveredCandidate.MakeKey(candidate.RepoId, candidate.Revision, candidate.Path);

        var snapshot = Snapshot(candidate, additional,
            error: scenario == "failed-batch" ? "timeout" : null,
            currentProof: scenario != "unsupported-access-epoch");
        var (plan, step) = Planned(snapshot, "image", now, scenario == "no-ram-fit" ? 1 : 16);
        Assert.Equal(MediaSetupStepState.Blocked, step.State);
        Assert.Null(step.DownloadUrl);
        Assert.Null(MediaSetupPlanner.CheckpointOfferToken(plan, "image"));
    }

    [Fact]
    public void Last_chance_offer_review_fails_on_retired_publisher_evidence_or_scope()
    {
        var (family, curated) = Canonical("flux2-klein-4b");
        var candidate = PublisherRow(family, curated);
        var owned = Snapshot(candidate);
        var (_, step) = Planned(owned, "edit", Published, 24);
        Assert.True(MediaSetupPlanner.IsCurrentGuidedCheckpointOffer(owned.CatalogueForGuidedSetup(Published),
            Published, step, "edit"));

        candidate.Sha256 = new string('d', 64);
        var replaced = Snapshot(candidate);
        Assert.False(MediaSetupPlanner.IsCurrentGuidedCheckpointOffer(replaced.CatalogueForGuidedSetup(Published),
            Published, step, "edit"));
        Assert.False(MediaSetupPlanner.IsCurrentGuidedCheckpointOffer(owned.CatalogueForGuidedSetup(Published.AddDays(2)),
            Published, step, "edit"));
        Assert.False(MediaSetupPlanner.IsCurrentGuidedCheckpointOffer(owned.CatalogueForGuidedSetup(Published),
            Published, step, "image"));
    }

    [Theory]
    [InlineData("image", "z-image-turbo-nvfp4", 16)]
    [InlineData("edit", "flux2-klein-4b", 24)]
    [InlineData("video", "wan2.2-ti2v-5b-fp16", 24)]
    public void RecheckDoesNotTransferOrActivateAnExactOfferAfterItsEstimatedFitIsLost(
        string type, string variantId, int vram)
    {
        var (family, curated) = Canonical(variantId);
        var snapshot = Snapshot(PublisherRow(family, curated));
        var catalogue = snapshot.CatalogueForGuidedSetup(Published);
        var (_, reviewed) = Planned(snapshot, type, Published, vram);
        Assert.True(MediaSetupPlanner.IsCurrentGuidedCheckpointOffer(catalogue, Published, reviewed, type));

        Assert.Equal(MediaSetupPlanner.GuidedOfferReview.Ready, Review(new MediaHardware(vram * GiB, 32 * GiB)));
        Assert.Equal(MediaSetupPlanner.GuidedOfferReview.HardwareNotAdmitted, Review(new MediaHardware(1 * GiB, 32 * GiB)));
        Assert.Equal(MediaSetupPlanner.GuidedOfferReview.HardwareNotAdmitted, Review(new MediaHardware(null, 32 * GiB)));
        Assert.Equal(MediaSetupPlanner.GuidedOfferReview.NotCurrent,
            MediaSetupPlanner.ReviewGuidedCheckpointOffer(catalogue, Published.AddTicks(1), reviewed, type,
                new MediaHardware(vram * GiB, 32 * GiB)));

        MediaSetupPlanner.GuidedOfferReview Review(MediaHardware fresh) =>
            MediaSetupPlanner.ReviewGuidedCheckpointOffer(catalogue, Published, reviewed, type, fresh);
    }

    [Fact]
    public void RecheckForTheSameCudaBootstrapCannotBorrowAnotherAdaptersDedicatedMemory()
    {
        var (family, curated) = Canonical("z-image-turbo-nvfp4");
        var snapshot = Snapshot(PublisherRow(family, curated));
        var catalogue = snapshot.CatalogueForGuidedSetup(Published);
        var (_, reviewed) = Planned(snapshot, "image", Published, 16);
        var amd = new PaRuX.Contracts.GpuAdapterStatus { Index = 0, VendorId = 0x1002, DedicatedVideoMemoryBytes = 24 * GiB };
        var nvidia = new PaRuX.Contracts.GpuAdapterStatus { Index = 1, VendorId = GpuInventoryService.NvidiaVendorId,
            DedicatedVideoMemoryBytes = 16 * GiB };
        var mixed = MediaHardware.From(GpuInventoryService.BuildStatus([amd, nvidia], "dxgi"), 32 * GiB);
        var disconnected = MediaHardware.From(GpuInventoryService.BuildStatus([amd], "dxgi"), 32 * GiB);
        Assert.Equal(MediaSetupPlanner.GuidedOfferReview.Ready, Review(mixed, bootstrap: true));
        Assert.Equal(MediaSetupPlanner.GuidedOfferReview.HardwareNotAdmitted, Review(disconnected, bootstrap: true));
        Assert.Equal(MediaSetupPlanner.GuidedOfferReview.Ready, Review(disconnected, bootstrap: false));

        MediaSetupPlanner.GuidedOfferReview Review(MediaHardware fresh, bool bootstrap) =>
            MediaSetupPlanner.ReviewGuidedCheckpointOffer(catalogue, Published, reviewed, "image", fresh, bootstrap);
    }

    [Theory]
    [InlineData("image", "z-image-turbo-nvfp4")]
    [InlineData("edit", "flux2-klein-4b")]
    [InlineData("video", "wan2.2-ti2v-5b-fp16")]
    public void Installed_managed_offer_uses_the_portable_build_capacity_for_review_and_admission(string type, string variantId)
    {
        var (family, curated) = Canonical(variantId);
        var snapshot = Snapshot(PublisherRow(family, curated));
        var catalogue = snapshot.CatalogueForGuidedSetup(Published);
        var mixed = MediaHardware.From(GpuInventoryService.BuildStatus([
            Adapter(0, 0x1002, 4), Adapter(1, 0x8086, 3), Adapter(2, 0x10de, 32)], "dxgi"), 32 * GiB);
        ComfyBuildIdentity nvidia = new("vA", "nvidia");
        ComfyBuildIdentity newer = new("vB", "nvidia");
        var admitted = Plan(nvidia);
        var step = Assert.Single(admitted.Steps, row => row.Id == type + "-checkpoint");
        Assert.Equal(MediaSetupStepState.Pending, step.State);
        Assert.NotNull(MediaSetupPlanner.CheckpointOfferToken(admitted, type));
        Assert.NotEqual(MediaSetupPlanner.CheckpointOfferToken(admitted, type), MediaSetupPlanner.CheckpointOfferToken(Plan(newer), type));
        Assert.Equal(MediaSetupPlanner.GuidedOfferReview.Ready, Review(nvidia));
        foreach (ComfyBuildIdentity? retired in new ComfyBuildIdentity?[] { new("vB", "amd"), new("vB", "intel"), null })
        {
            Assert.Null(MediaSetupPlanner.CheckpointOfferToken(Plan(retired), type));
            Assert.Equal(MediaSetupPlanner.GuidedOfferReview.HardwareNotAdmitted, Review(retired));
        }
        // Already installed inventory/Verify and manually configured setup are
        // not permission to promote a new downloaded offer.
        var existing = MediaSetupPlanner.Plan(catalogue, mixed,
            new MediaSetupFacts(true, true, new HashSet<string> { curated.FileName }, 0)
            { CompanionCheckpointName = curated.FileName, SupportedCompanionCheckpointFamily = family.RegistryFamily },
            _ => null, type, true, Published, true, mixed.ForInstalledComfyPortable(null));
        Assert.Equal(MediaSetupStepState.Done, Assert.Single(existing.Steps, row => row.Id == type + "-checkpoint").State);

        MediaSetupPlan Plan(ComfyBuildIdentity? build) => MediaSetupPlanner.Plan(catalogue, mixed,
            new MediaSetupFacts(true, true, new HashSet<string>()), _ => null, type, true, Published, true,
            mixed.ForInstalledComfyPortable(build), build);
        MediaSetupPlanner.GuidedOfferReview Review(ComfyBuildIdentity? build) => MediaSetupPlanner.ReviewGuidedCheckpointOffer(
            catalogue, Published, step, type, mixed.ForInstalledComfyPortable(build));
    }

    [Fact]
    public void Ambiguous_same_vendor_uma_and_untrusted_inventory_cannot_borrow_capacity()
    {
        var amd = new ComfyBuildIdentity("vA", "amd");
        var nvidia = Adapter(2, 0x10de, 32);
        var discrete = Adapter(1, 0x1002, 16);
        PaRuX.Contracts.GpuAdapterStatus integrated = Adapter(0, 0x1002, 8);
        integrated.Name = "AMD Radeon 780M";
        integrated.SharedSystemMemoryBytes = 16 * GiB;
        Assert.Equal(16 * GiB, Scope([nvidia, discrete]));
        Assert.Equal(16 * GiB, Scope([discrete, nvidia]));
        Assert.Null(Scope([nvidia, discrete, integrated]));
        Assert.Null(Scope([nvidia, integrated]));
        Assert.Null(Scope([nvidia, Adapter(2, 0x1002, 32)]));
        Assert.Null(Scope([nvidia, discrete], "unsupported-platform"));
        Assert.Null(Scope([nvidia]));
        long? Scope(PaRuX.Contracts.GpuAdapterStatus[] adapters, string source = "dxgi") =>
            MediaHardware.From(GpuInventoryService.BuildStatus(adapters, source), 32 * GiB).ForInstalledComfyPortable(amd).VramBytes;
    }

    private static PaRuX.Contracts.GpuAdapterStatus Adapter(int index, uint vendor, int gib) => new()
    {
        Index = index, VendorId = vendor, DedicatedVideoMemoryBytes = gib * GiB
    };

    [Fact]
    public void MediaSetupWiringRechecksFitBeforePreparationAndBeforeSavingTheSelection()
    {
        DirectoryInfo? root = new DirectoryInfo(Environment.CurrentDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "PaRuX.sln"))) root = root.Parent;
        Assert.NotNull(root);
        string service = File.ReadAllText(Path.Combine(root!.FullName, "src", "PaRuX.Server", "MediaSetupService.cs"));

        const string reviewCall = "RequireCurrentGuidedCheckpointOffer(request, step);";
        int transfer = service.IndexOf("prepared = await PrepareCheckpointAsync", StringComparison.Ordinal);
        int startReview = service.IndexOf(reviewCall, StringComparison.Ordinal);
        int activationBody = service.IndexOf("private async Task ActivatePreparedCheckpointAsync", StringComparison.Ordinal);
        int finalReview = service.IndexOf(reviewCall, activationBody, StringComparison.Ordinal);
        int commit = service.IndexOf("LocalAiPaths.TryCommitGuidedMediaOverride", activationBody, StringComparison.Ordinal);
        Assert.True(startReview >= 0 && transfer > startReview);
        Assert.True(finalReview >= 0 && commit > finalReview);
        Assert.Contains("? CurrentInstalledComfyOfferHardware(build) : MediaCatalogueLive.DetectHardware().Hardware,", service);
        Assert.Contains("request.RequiresCudaBootstrap || RequiresGuidedCudaBootstrap(plan)", service);
    }

    private static (MediaCatalogueFamily Family, MediaCatalogueVariant Variant) Canonical(string id) =>
        MediaCatalogue.Shipped.Families.SelectMany(family => family.Variants.Select(variant => (Family: family, Variant: variant)))
            .Single(row => row.Variant.Id == id);

    private static MediaDiscoveredCandidate PublisherRow(MediaCatalogueFamily family, MediaCatalogueVariant variant) => new()
    {
        Key = MediaDiscoveredCandidate.MakeKey(variant.Repository!, variant.Revision!, variant.Path!),
        RepoId = variant.Repository!, Revision = variant.Revision!, Path = variant.Path!, FileName = variant.FileName,
        Sha256 = variant.Sha256, SizeBytes = variant.SizeBytes!.Value, License = variant.License.ToLowerInvariant(),
        Lane = "standard", RegistryFamilyId = family.RegistryFamily!, Capability = family.Capability,
        Precision = variant.Precision, ParametersBillion = family.ParametersBillion, Downloads = 20,
        FirstSeenUtc = Published, LastSeenUtc = Published
    };

    private static MediaDiscoveryLive.Snapshot Snapshot(MediaDiscoveredCandidate candidate,
        IReadOnlyList<MediaDiscoveredCandidate>? companions = null, string? error = null, bool currentProof = true)
    {
        using var temp = new TempDirectory();
        var saved = new MediaDiscoveryStore(temp.Path);
        saved.Save(new MediaDiscoveryCatalog
        {
            AccessProofVersion = MediaDiscoveryCatalog.CurrentAccessProofVersion - (currentProof ? 0 : 1),
            LastSuccessUtc = Published, LastAttemptUtc = Published, LastErrorCode = error,
            Candidates = [candidate, ..companions ?? []]
        });
        string? previous = MediaDiscoveryLive.DirectoryOverride;
        try
        {
            MediaDiscoveryLive.DirectoryOverride = temp.Path;
            return MediaDiscoveryLive.ReadSnapshot();
        }
        finally { MediaDiscoveryLive.DirectoryOverride = previous; }
    }

    private static (MediaSetupPlan, MediaSetupStep) Planned(MediaDiscoveryLive.Snapshot snapshot,
        string type, DateTime now, int vram)
    {
        var plan = MediaSetupPlanner.Plan(snapshot.CatalogueForGuidedSetup(now), new MediaHardware(vram * GiB, 32 * GiB),
            new MediaSetupFacts(true, true, new HashSet<string>()), _ => null, type,
            allowDiscovered: MediaDiscoveryLive.IsCurrentDiscovery(snapshot.Status, now),
            discoveryLastSuccessUtc: Published, requireCurrentDiscovery: true);
        return (plan, Assert.Single(plan.Steps, row => row.Id == type + "-checkpoint"));
    }

    private sealed class TempDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("parux-media-guided-pin-fixture-").FullName;
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
