using PaRuX.Contracts;

namespace PaRuX.Server;

internal enum MediaSetupStepState { Done, Pending, Blocked }

/// <summary>One thing a clean PC still needs before Create can generate. Download fields are set only for pending steps that download.</summary>
internal sealed record MediaSetupStep(
    string Id, string Title, MediaSetupStepState State, long SizeBytes, string Detail,
    string? FileName = null, string? RepoId = null, string? DownloadUrl = null, string? Revision = null, string License = "",
    string? Sha256 = null, bool IsDiscovered = false, string? FamilyId = null, string? RegistryFamilyId = null)
{
    internal UiNote? DetailNote { get; init; }
    internal string? PublisherFilePath { get; init; }
    internal GuidedMediaDiscoveryPin? DiscoveryPin { get; init; }
}

internal sealed record MediaSetupPlan(IReadOnlyList<MediaSetupStep> Steps, DateTime? DiscoveryLastSuccessUtc = null,
    string? HistoricalCheckpointName = null, DateTime? HistoricalCheckpointObservedUtc = null)
{
    internal string? CompanionInventoryStamp { get; init; }
    internal ComfyBuildIdentity? ReviewedOfferBuild { get; init; }
    internal bool Ready => Steps.All(s => s.State == MediaSetupStepState.Done);
}

/// <summary>What exists on this PC right now (all read from disk by the caller; this type never touches it).</summary>
/// <param name="MissingCompanionBytes">Bytes of the active image checkpoint's missing text encoder and VAE; 0 when none are
/// missing; null when it cannot be known yet because no image checkpoint is installed.</param>
internal sealed record MediaSetupFacts(
    bool ComfyInstalled, bool AssistantModelPresent, ISet<string> InstalledCheckpoints, long? MissingCompanionBytes = null)
{
    internal bool AssistantModelBlocked { get; init; }
    internal string? CompanionInventoryStamp { get; init; }
    internal string? CompanionCheckpointName { get; init; }
    internal string? SupportedCompanionCheckpointFamily { get; init; }
    internal string? CompanionBlockReason { get; init; }

    internal static bool MatchesCheckpoint(string? observed, string? expected) =>
        !string.IsNullOrEmpty(observed) && !string.IsNullOrEmpty(expected)
        && string.Equals(observed, expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Missing companion bytes for a companion plan: null when the plan cannot say (family not supported/identified, so "nothing missing" would be
    /// a false all-clear); 0 only for a supported family with nothing missing; at least 1 when something is missing but has no recorded size.
    /// </summary>
    internal static long? CompanionBytes(PaRuX.Contracts.MediaCompanionPlan plan) =>
        plan.Support != "supported" ? null
        : plan.Missing.Count == 0 ? 0
        : Math.Max(1, plan.Missing.Sum(m => m.PinnedSizeBytes ?? m.ApproxSizeBytes ?? 0));
}

/// <summary>
/// Pure planner for the guided "Set up image generation" flow. Only catalogue variants that really have a download source are
/// proposed: the catalogue's bundled defaults (nvfp4, flux-2-klein-4b, wan2.2) have none and cannot exist on a clean PC.
/// </summary>
internal static class MediaSetupPlanner
{
    internal const string ComfyStepId = "comfyui";
    internal const string AssistantStepId = "assistant-model";
    internal const string CheckpointStepId = "image-checkpoint";
    internal const string CompanionsStepId = "image-companions";
    internal const string ComfyLicense = "GPL-3.0";
    internal const string AssistantLicense = "Apache-2.0";
    /// <summary>The licence recorded for the pinned text encoders and VAEs in the companion registry (checked against each repository card).</summary>
    internal const string CompanionLicense = "Apache-2.0";

    internal static string CheckpointStepIdFor(string type) => type + "-checkpoint";
    internal static string CompanionsStepIdFor(string type) => type + "-companions";

    internal static string CapabilityFor(string type) => type switch
    {
        "video" => PaRuX.Contracts.ModelCapabilityIds.VideoGenerate,
        "edit" => PaRuX.Contracts.ModelCapabilityIds.ImageEdit,
        _ => PaRuX.Contracts.ModelCapabilityIds.ImageGenerate
    };

    /// <summary>Approximate sizes shown before the real download plan is read; the live start re-plans exactly.</summary>
    internal const long ComfyApproxBytes = 2_018_444_114;
    internal const long AssistantApproxBytes = 2_740_937_888;

    internal const string SpeechStepId = "speech-engine";
    /// <summary>Approximate package download budget; this setup does not fetch the model weights.</summary>
    internal const long SpeechApproxBytes = 4_000_000_000;

    internal const string SpeechPackagesReady =
        "Speech runtime packages are installed. Local voice and transcription models are not verified by setup; inference does not download assets.";

    /// <summary>Setup installs packages only, not speech models or their validation evidence.</summary>
    internal static MediaSetupPlan PlanSpeech(bool sttInstalled, bool ttsInstalled) => new(new[]
    {
        sttInstalled && ttsInstalled
            ? new MediaSetupStep(SpeechStepId, "Speech runtime packages (Kokoro + Parakeet)", MediaSetupStepState.Done, 0,
                SpeechPackagesReady, License: SpeechLicense) { DetailNote = UiNote.Of("speech_packages_ready") }
            : new MediaSetupStep(SpeechStepId, "Speech runtime packages (Kokoro + Parakeet)", MediaSetupStepState.Pending, SpeechApproxBytes,
                "Installs a private Python speech runtime only. Inference uses local model files and does not download missing assets.",
                License: SpeechLicense) { DetailNote = UiNote.Of("speech_packages_install") }
    });

    internal const string MusicStepId = "music-model";
    internal const string MusicVerificationStepId = "music-verify";

    internal static MediaSetupPlan WithMusicVerification(MediaSetupPlan plan, MusicCheckpointInventory checkpoint, string? stamp)
    {
        if (checkpoint != MusicCheckpointInventory.ExpectedSize) return plan;
        var verify = new MediaSetupStep(MusicVerificationStepId, "Local ACE-Step checkpoint inventory",
            stamp == null ? MediaSetupStepState.Blocked : MediaSetupStepState.Done, 0,
            stamp == null ? "The local music checkpoint could not be inspected safely. It was left unchanged."
                : "Use Verify files to read the installed checkpoint against its pinned SHA-256 without downloading anything.")
        { DetailNote = UiNote.Of(stamp == null ? "music_inventory_failed" : "music_inventory_verify") };
        return plan with { Steps = plan.Steps.Append(verify).ToArray(), CompanionInventoryStamp = stamp };
    }

    /// <summary>Music (ACE-Step 1.5) runs in ComfyUI: the engine plus one pinned all-in-one checkpoint. No prompt assistant is needed.</summary>
    internal static MediaSetupPlan PlanMusic(bool comfyInstalled, MusicCheckpointInventory checkpoint) => new(new[]
    {
        comfyInstalled
            ? new MediaSetupStep(ComfyStepId, "Image engine (ComfyUI)", MediaSetupStepState.Done, 0, "Installed.", License: ComfyLicense) { DetailNote = UiNote.Of("installed") }
            : new MediaSetupStep(ComfyStepId, "Image engine (ComfyUI)", MediaSetupStepState.Pending, ComfyApproxBytes,
                "PaRuX installs the official portable ComfyUI build with CUDA PyTorch.", License: ComfyLicense) { DetailNote = UiNote.Of("comfy_install") },
        checkpoint switch
        {
            MusicCheckpointInventory.ExpectedSize => new MediaSetupStep(MusicStepId, "Music model (ACE-Step 1.5)",
                MediaSetupStepState.Done, 0, "Local file present at the expected size; inventory does not recheck its SHA-256.",
                MusicWorkflow.CheckpointFileName, License: MusicWorkflow.License) { DetailNote = UiNote.Of("music_file_present") },
            MusicCheckpointInventory.Missing => new MediaSetupStep(MusicStepId, "Music model (ACE-Step 1.5)",
                MediaSetupStepState.Pending, MusicWorkflow.CheckpointBytes,
                "One checksum-verified all-in-one checkpoint that writes full songs with vocals and instruments on this PC.",
                MusicWorkflow.CheckpointFileName, MusicWorkflow.Repository, null, MusicWorkflow.Revision, MusicWorkflow.License,
                MusicWorkflow.CheckpointSha256) { DetailNote = UiNote.Of("music_checkpoint") },
            _ => new MediaSetupStep(MusicStepId, "Music model (ACE-Step 1.5)", MediaSetupStepState.Blocked, 0,
                "The existing music checkpoint is not a local file of the expected size. It was left unchanged.",
                MusicWorkflow.CheckpointFileName, License: MusicWorkflow.License) { DetailNote = UiNote.Of("music_checkpoint_bad") }
        }
    });

    private const string InstalledComfyOfferEstimate =
        " This estimate uses the installed package's matching adapter capacity, not a loaded device or current free VRAM.";

    internal const string InstalledComfyOfferUnverified =
        "Simple setup could not confirm a single dedicated adapter for the installed ComfyUI package. Review the runtime in Runtime Manager or choose a model manually.";

    internal static MediaSetupPlan PlanGuidedMusic(bool comfyInstalled, MusicCheckpointInventory checkpoint, MediaHardware hardware,
        MediaDiscoveredCandidate? candidate, DateTime? lastSuccess, bool usable, MediaHardware? installedOfferHardware = null,
        ComfyBuildIdentity? offerBuild = null)
    {
        MediaSetupPlan seed = PlanMusic(comfyInstalled, checkpoint);
        bool cudaBootstrap = !comfyInstalled;
        if (cudaBootstrap) hardware = hardware.ForManagedCudaBootstrap();
        MediaSetupStep engine = cudaBootstrap ? GuidedCudaEngineStep(seed.Steps[0], hardware) : seed.Steps[0];
        if (checkpoint != MusicCheckpointInventory.Missing)
            return seed with { Steps = new[] { engine, seed.Steps[1] }, DiscoveryLastSuccessUtc = lastSuccess };
        bool listed = candidate is not null && MusicDiscoveryOffer.IsEligible(candidate)
            && lastSuccess is { } success && candidate.LastSeenUtc <= success;
        bool current = listed && usable && candidate!.LastSeenUtc == lastSuccess;
        MediaFitResult? fit = current ? MusicDiscoveryOffer.Estimate(candidate!, installedOfferHardware ?? hardware) : null;
        MediaSetupStep step;
        if (fit is not null && AllowsGuidedFit(fit))
        {
            MediaDiscoveredCandidate chosen = candidate!;
            step = new MediaSetupStep(MusicStepId, "Music model (ACE-Step 1.5)", MediaSetupStepState.Pending,
                chosen.SizeBytes, "Current publisher listing matches the reviewed AIO checkpoint. " + fit.Reason
                    + (cudaBootstrap ? CudaBootstrapFitNote(hardware) : installedOfferHardware is null ? string.Empty : InstalledComfyOfferEstimate),
                chosen.FileName, chosen.RepoId, ModelDiscoveryIdentity.PinnedUrl(chosen.RepoId, chosen.Revision, chosen.Path),
                chosen.Revision, chosen.License, chosen.Sha256, true, MusicDiscoveryOffer.Family)
            {
                PublisherFilePath = chosen.Path,
                DetailNote = UiNote.Of("music_listing").Then(fit.Note).Then(cudaBootstrap ? CudaBootstrapNote(hardware)
                    : installedOfferHardware is null ? null : UiNote.Of("installed_estimate"))
            };
        }
        else
        {
            string reason = current && installedOfferHardware is { VramBytes: null }
                ? InstalledComfyOfferUnverified : fit is not null ? fit.Reason + (cudaBootstrap ? CudaBootstrapFitNote(hardware) : string.Empty) : !usable
                ? "No current music listing is available. Refresh the catalogue when Internet access is permitted."
                : "No currently listed checkpoint matches the supported music workflow.";
            UiNote? reasonNote = current && installedOfferHardware is { VramBytes: null } ? UiNote.Of("offer_unverified")
                : fit is not null ? cudaBootstrap ? fit.Note?.Then(CudaBootstrapNote(hardware)) : fit.Note
                : UiNote.Of(!usable ? "music_no_listing" : "music_no_match");
            step = new MediaSetupStep(MusicStepId, "Music model (ACE-Step 1.5)", MediaSetupStepState.Blocked,
                0, reason, License: MusicWorkflow.License) { DetailNote = reasonNote };
        }
        bool historical = listed && !current;
        return new MediaSetupPlan(new[] { engine, step },
            lastSuccess, historical ? candidate!.FileName : null, historical ? candidate!.LastSeenUtc : null)
        { ReviewedOfferBuild = offerBuild };
    }

    internal static string GuidedCheckpointStepId(string type) => type switch
    {
        "music" => MusicStepId,
        "cutout" => CutoutModelStepId,
        _ => CheckpointStepIdFor(type)
    };

    internal const string ThreedStepId = "threed-engine";
    internal const long ThreedApproxBytes = 3_500_000_000;
    internal const string ThreedLicense = "BSD-3 (PyTorch), MIT (trimesh), Apache-2.0 (transformers)";

    internal const string ThreedDepthStepId = "threed-depth-model";
    internal const string ThreedReady =
        "Image-to-3D runtime packages and the local depth model were verified. Generate a mesh to validate inference.";

    /// <summary>The runtime can be installed separately; neither setup nor generation downloads the depth model.</summary>
    internal static MediaSetupPlan PlanThreed(bool installed, string? depthInventoryStamp)
    {
        const string runtimeTitle = "Image to 3D engine";
        if (!installed)
            return new MediaSetupPlan(new[]
            {
                new MediaSetupStep(ThreedStepId, runtimeTitle, MediaSetupStepState.Pending, ThreedApproxBytes,
                    "Installs a private Python environment with PyTorch and mesh tools only. A verified local depth model is required separately.",
                    License: ThreedLicense) { DetailNote = UiNote.Of("threed_install") }
            });

        return new MediaSetupPlan(new[]
        {
            new MediaSetupStep(ThreedStepId, runtimeTitle, MediaSetupStepState.Done, 0,
                "Runtime packages detected.", License: ThreedLicense) { DetailNote = UiNote.Of("runtime_detected") },
            depthInventoryStamp is not null
                ? new MediaSetupStep(ThreedDepthStepId, "Local depth model", MediaSetupStepState.Done, 0,
                    "Local model inputs are present. Verify their checksums without downloading anything.") { DetailNote = UiNote.Of("depth_present") }
                : new MediaSetupStep(ThreedDepthStepId, "Local depth model", MediaSetupStepState.Blocked, 0,
                    ThreedService.DepthCacheUnavailableMessage) { DetailNote = UiNote.Of("depth_unavailable") }
        }) { CompanionInventoryStamp = depthInventoryStamp };
    }

    internal const string CutoutRuntimeStepId = "cutout-engine";
    internal const string CutoutModelStepId = "cutout-model";
    internal const long CutoutRuntimeApproxBytes = 120_000_000;

    /// <summary>Background removal: a small private Python runtime (onnxruntime on the CPU) plus one pinned, checksum-verified ONNX model.</summary>
    internal static MediaSetupPlan PlanCutout(bool runtimeInstalled, bool modelInstalled, bool modelConflict = false) => new(new[]
    {
        runtimeInstalled
            ? new MediaSetupStep(CutoutRuntimeStepId, "Background removal engine", MediaSetupStepState.Done, 0, "Installed.", License: CutoutModel.RuntimeLicense) { DetailNote = UiNote.Of("installed") }
            : new MediaSetupStep(CutoutRuntimeStepId, "Background removal engine", MediaSetupStepState.Pending, CutoutRuntimeApproxBytes,
                "PaRuX installs a private Python environment with onnxruntime (CPU), Pillow and NumPy. Nothing is sent anywhere.",
                License: CutoutModel.RuntimeLicense) { DetailNote = UiNote.Of("cutout_engine_install") },
        modelConflict
            ? new MediaSetupStep(CutoutModelStepId, "Background removal model (" + CutoutModel.Title + ")", MediaSetupStepState.Blocked,
                0, PinnedFileDownloader.OccupiedDestinationMessage, License: CutoutModel.License) { DetailNote = UiNote.Of("cutout_occupied") }
            : modelInstalled
            ? new MediaSetupStep(CutoutModelStepId, "Background removal model (" + CutoutModel.Title + ")", MediaSetupStepState.Done, 0, "Installed and verified.",
                CutoutModel.FileName, License: CutoutModel.License) { DetailNote = UiNote.Of("installed_verified") }
            : new MediaSetupStep(CutoutModelStepId, "Background removal model (" + CutoutModel.Title + ")", MediaSetupStepState.Pending, CutoutModel.Bytes,
                "One checksum-verified model that cuts the subject out of a picture on this PC; a download is kept only if its SHA-256 matches.",
                CutoutModel.FileName, CutoutModel.Repository, CutoutModel.DownloadUri.AbsoluteUri, CutoutModel.Revision, CutoutModel.License, CutoutModel.Sha256) { DetailNote = UiNote.Of("cutout_model") }
    });

    internal const long CutoutGuidedRamFloor = 8L * 1024 * 1024 * 1024;

    internal static MediaSetupPlan PlanGuidedCutout(bool runtimeInstalled, bool modelInstalled, long? detectedRamBytes,
        MediaDiscoveredCandidate? candidate, DateTime? lastSuccess, bool usable, bool modelConflict = false)
    {
        MediaSetupPlan seed = PlanCutout(runtimeInstalled, modelInstalled, modelConflict);
        if (modelInstalled || modelConflict) return seed with { DiscoveryLastSuccessUtc = lastSuccess };
        bool listed = candidate is not null && CutoutDiscoveryOffer.IsEligible(candidate)
            && lastSuccess is { } success && candidate.LastSeenUtc <= success;
        bool current = listed && usable && candidate!.LastSeenUtc == lastSuccess;
        const string title = "Background removal model (BiRefNet-lite ONNX)";
        MediaSetupStep step;
        if (current && detectedRamBytes is >= CutoutGuidedRamFloor)
        {
            var chosen = candidate!;
            step = new MediaSetupStep(CutoutModelStepId, title, MediaSetupStepState.Pending,
                chosen.SizeBytes, "Current publisher listing matches the reviewed CPU ONNX model. The conservative 8 GiB total RAM floor is met; live memory use is unmeasured.",
                chosen.FileName, chosen.RepoId, ModelDiscoveryIdentity.PinnedUrl(chosen.RepoId, chosen.Revision, chosen.Path),
                chosen.Revision, chosen.License, chosen.Sha256, true, CutoutDiscoveryOffer.Family) { DetailNote = UiNote.Of("cutout_listing") };
        }
        else
        {
            string reason = !usable ? "No current background-removal listing is available. Refresh the catalogue when Internet access is permitted."
                : !current ? "No currently listed checkpoint matches the supported CPU background-removal graph."
                : "This guided CPU setup requires at least 8 GiB of detected system RAM. GPU memory is not used.";
            step = new MediaSetupStep(CutoutModelStepId, title, MediaSetupStepState.Blocked,
                0, reason, License: CutoutModel.License)
            { DetailNote = UiNote.Of(!usable ? "cutout_no_listing" : !current ? "cutout_no_match" : "cutout_needs_ram") };
        }
        bool historical = listed && !current;
        return new MediaSetupPlan(new[] { seed.Steps[0], step },
            lastSuccess, historical ? candidate!.FileName : null, historical ? candidate!.LastSeenUtc : null);
    }

    internal const string SpeechLicense = "Apache-2.0 (Kokoro), CC-BY-4.0 (Parakeet), BSD-3 (PyTorch)";

    internal static MediaSetupPlan Plan(
        MediaCatalogue catalogue, MediaHardware hw, MediaSetupFacts facts, Func<string, double?> lastJobSeconds,
        string type = "image", bool allowDiscovered = false, DateTime? discoveryLastSuccessUtc = null,
        bool requireCurrentDiscovery = false, MediaHardware? installedOfferHardware = null,
        ComfyBuildIdentity? offerBuild = null)
    {
        // Only this discovery-first clean setup installs the known CUDA portable
        // build at the same time. Leave established runtime and legacy routes alone.
        bool cudaBootstrap = requireCurrentDiscovery && allowDiscovered && !facts.ComfyInstalled;
        if (cudaBootstrap) hw = hw.ForManagedCudaBootstrap();
        MediaSetupStep checkpoint = CheckpointStep(catalogue, hw, facts, lastJobSeconds, type,
            allowDiscovered, discoveryLastSuccessUtc, requireCurrentDiscovery, installedOfferHardware,
            out MediaCatalogueVariant? historicalCheckpoint);
        if (cudaBootstrap && (checkpoint.State == MediaSetupStepState.Pending
            || checkpoint.State == MediaSetupStepState.Blocked && allowDiscovered && discoveryLastSuccessUtc is not null))
            checkpoint = checkpoint with { Detail = checkpoint.Detail + CudaBootstrapFitNote(hw),
                DetailNote = checkpoint.DetailNote?.Then(CudaBootstrapNote(hw)) };
        var steps = new List<MediaSetupStep>
        {
            facts.ComfyInstalled
                ? new(ComfyStepId, "Image engine (ComfyUI)", MediaSetupStepState.Done, 0, "Installed.", License: ComfyLicense) { DetailNote = UiNote.Of("installed") }
                : new(ComfyStepId, "Image engine (ComfyUI)", MediaSetupStepState.Pending, ComfyApproxBytes,
                    "PaRuX installs the official portable ComfyUI build with CUDA PyTorch.", License: ComfyLicense) { DetailNote = UiNote.Of("comfy_install") },
            facts.AssistantModelBlocked
                ? new(AssistantStepId, "Prompt assistant model", MediaSetupStepState.Blocked, 0,
                    LocalAiPaths.UnusableMediaAssistant, License: AssistantLicense) { DetailNote = UiNote.Of("assistant_unreadable") }
                : facts.AssistantModelPresent
                ? new(AssistantStepId, "Prompt assistant model", MediaSetupStepState.Done, 0,
                    "Installed (local GGUF header checked).", License: AssistantLicense) { DetailNote = UiNote.Of("assistant_installed") }
                : new(AssistantStepId, "Prompt assistant model", MediaSetupStepState.Pending, AssistantApproxBytes,
                    "A small local text model (Qwen3.5-4B Q4_K_M) that prepares prompts for the image engine.",
                    LocalAiPaths.StandardAssistantFileName, "unsloth/Qwen3.5-4B-GGUF", License: AssistantLicense) { DetailNote = UiNote.Of("assistant_model") },
            checkpoint
        };
        if (requireCurrentDiscovery && !facts.ComfyInstalled)
            steps[0] = GuidedCudaEngineStep(steps[0], hw.ForManagedCudaBootstrap());
        steps.Add(CompanionsStep(catalogue, hw, facts, steps[^1], type));
        return new MediaSetupPlan(steps, discoveryLastSuccessUtc, historicalCheckpoint?.FileName,
            historicalCheckpoint?.Discovery?.LastObservedUtc)
        {
            ReviewedOfferBuild = offerBuild,
            CompanionInventoryStamp = checkpoint.State == MediaSetupStepState.Done
                && MediaSetupFacts.MatchesCheckpoint(facts.CompanionCheckpointName, checkpoint.FileName)
                    ? facts.CompanionInventoryStamp : null
        };
    }

    private static MediaSetupStep GuidedCudaEngineStep(MediaSetupStep engine, MediaHardware cudaHardware)
    {
        if (cudaHardware.VramBytes is >= MediaFitEstimator.MinimumUsableVramBytes) return engine;
        string detail = cudaHardware.VramBytes is null
            ? "Cannot confirm NVIDIA dedicated memory for this guided CUDA engine installation. Check the detected adapters or locate a compatible installed runtime."
            : "This guided CUDA engine installation requires at least 2 GiB of detected NVIDIA dedicated memory. Other adapters and shared memory do not meet that requirement.";
        return engine with { State = MediaSetupStepState.Blocked, SizeBytes = 0, Detail = detail,
            DetailNote = UiNote.Of(cudaHardware.VramBytes is null ? "cuda_unconfirmed" : "cuda_needs_2gib") };
    }

    private static UiNote CudaBootstrapNote(MediaHardware hardware) => UiNote.Of(hardware.VramBytes switch
    {
        null => "cuda_fit_unconfirmed",
        0 => "cuda_fit_none",
        _ => "cuda_fit_estimate"
    });

    private static string CudaBootstrapFitNote(MediaHardware hardware) => hardware.VramBytes switch
    {
        null => " For this CUDA engine installation, NVIDIA dedicated memory could not be confirmed.",
        0 => " The CUDA engine installation needs an NVIDIA adapter with dedicated video memory; none was reported.",
        _ => " This CUDA engine estimate uses the largest observed NVIDIA dedicated capacity, not a measured runtime device."
    };

    private static MediaSetupStep CompanionsStep(
        MediaCatalogue catalogue, MediaHardware hw, MediaSetupFacts facts, MediaSetupStep checkpoint, string type)
    {
        const string title = "Text encoder and VAE";
        string companionsId = CompanionsStepIdFor(type);
        if (checkpoint.State == MediaSetupStepState.Blocked)
            return new(companionsId, title, MediaSetupStepState.Blocked, 0, "Needs a supported model first.", License: CompanionLicense) { DetailNote = UiNote.Of("needs_model") };
        bool matched = checkpoint.State == MediaSetupStepState.Done
            && MediaSetupFacts.MatchesCheckpoint(facts.CompanionCheckpointName, checkpoint.FileName);
        if (checkpoint.State == MediaSetupStepState.Done && !matched && facts.CompanionCheckpointName is not null)
            return new(companionsId, title, MediaSetupStepState.Blocked, 0,
                "The active checkpoint differs from the Standard setup checkpoint. Select the setup checkpoint, then review its companion files.",
                License: CompanionLicense) { DetailNote = UiNote.Of("checkpoint_differs") };
        if (matched && facts.CompanionBlockReason is { } blocked)
            return new(companionsId, title, MediaSetupStepState.Blocked, 0, blocked, License: CompanionLicense);
        if (matched && facts.MissingCompanionBytes == 0)
            return new(companionsId, title, MediaSetupStepState.Done, 0, "Installed.", License: CompanionLicense) { DetailNote = UiNote.Of("installed") };
        long bytes = matched && facts.MissingCompanionBytes is > 0 and var known
            ? known : EstimateCompanionBytes(catalogue, checkpoint, type);
        return new(companionsId, title, MediaSetupStepState.Pending, bytes,
            "The text encoder and VAE this model needs; downloaded from their pinned, checksum-verified sources.", License: CompanionLicense) { DetailNote = UiNote.Of("companions_needed") };
    }

    private static long EstimateCompanionBytes(MediaCatalogue catalogue, MediaSetupStep checkpoint, string type)
    {
        MediaCatalogueFamily? family = catalogue.VariantsFor(CapabilityFor(type))
            .Where(x => string.Equals(x.Variant.FileName, checkpoint.FileName, StringComparison.OrdinalIgnoreCase)
                && (checkpoint.FamilyId is null || x.Family.Id == checkpoint.FamilyId))
            .Select(x => x.Family).FirstOrDefault();
        return (long)(((family?.TextEncoderGb ?? 8.0) + (family?.VaeGb ?? 0.33)) * 1024 * 1024 * 1024);
    }

    private static MediaSetupStep CheckpointStep(
        MediaCatalogue catalogue, MediaHardware hw, MediaSetupFacts facts, Func<string, double?> lastJobSeconds, string type, bool allowDiscovered,
        DateTime? batchObservedUtc, bool requireCurrentDiscovery, MediaHardware? installedOfferHardware,
        out MediaCatalogueVariant? historicalCheckpoint)
    {
        historicalCheckpoint = null;
        string title = type switch { "video" => "Video model", "edit" => "Image editing model", _ => "Image model" };
        string checkpointId = CheckpointStepIdFor(type);
        MediaSelection selection = MediaSelectionEngine.Select(
            catalogue, CapabilityFor(type), "standard", hw, facts.InstalledCheckpoints, lastJobSeconds);

        // Beginner setup requires an automatic Standard choice within the
        // hardware budget; merely installing an opt-in model is not readiness.
        // An inventory name is not a usable existing choice when the observed
        // companion plan is for a different checkpoint. Let the current exact
        // discovery review run instead of blocking later on the old choice.
        MediaEvaluatedVariant? installed = selection.Ranked.Where(v =>
            v.Variant.Lane == "standard" && v.AutomaticCandidate && v.Installed && v.Eligible
            && !MediaCheckpointResolution.IsGguf(v.Variant.FileName)
            && (!requireCurrentDiscovery || (FitsGuidedSetup(v)
                && (facts.CompanionCheckpointName is null
                    || MediaSetupFacts.MatchesCheckpoint(facts.CompanionCheckpointName, v.Variant.FileName))
                && (!v.Variant.IsDiscovered || IsReviewedLocalDiscovery(v, facts)))))
            .OrderByDescending(v => MediaSetupFacts.MatchesCheckpoint(facts.CompanionCheckpointName, v.Variant.FileName))
            .FirstOrDefault();
        if (installed is not null)
            return new(checkpointId, title, MediaSetupStepState.Done, 0, installed.Variant.Title + " is installed.", installed.Variant.FileName,
                License: installed.Variant.License) 
            {
                DetailNote = UiNote.Of("variant_installed", installed.Variant.Title),
                DiscoveryPin = requireCurrentDiscovery && installed.Variant.IsDiscovered ? DiscoveryPin(installed) : null
            };

        // Guided setup installs the standard lane only: an uncensored variant is never the default a user gets by
        // pressing "Set up"; it stays an explicit choice in Model Hub.
        MediaSelection offerSelection = installedOfferHardware is null ? selection : MediaSelectionEngine.Select(
            catalogue, CapabilityFor(type), "standard", installedOfferHardware, facts.InstalledCheckpoints, lastJobSeconds);
        MediaEvaluatedVariant[] eligible = offerSelection.Ranked.Where(IsGuidedDiscoveryOffer).ToArray();
        // A present but inactive checkpoint may be reviewed from a current
        // publisher listing. Keep it Pending: the guided executor must verify
        // bytes, loader and companions before activating it, like a new file.
        MediaEvaluatedVariant? pick = allowDiscovered
            ? MediaDiscoveryRanking.BestProposed(eligible.Where(v =>
                MediaDiscoveryCatalogue.IsCurrentOffer(v.Variant, batchObservedUtc)), "standard",
                allowInstalledForReview: requireCurrentDiscovery)
            : null;
        if (pick is null && batchObservedUtc is { Kind: DateTimeKind.Utc } batch)
        {
            // A retained discovery is a dated reference, not a transfer option. A later
            // explicit search cannot borrow the timestamp or authority of this full refresh.
            historicalCheckpoint = MediaDiscoveryRanking.BestProposed(eligible.Where(v =>
                v.Variant.Discovery?.LastObservedUtc is { Kind: DateTimeKind.Utc } seen
                && seen != default && seen <= batch), "standard")?.Variant;
        }
        // The curated catalogue stays available to explicit/legacy setup. A
        // discovery-first review cannot substitute its seed for a missing or
        // ineligible current publisher offer.
        if (pick is null && !requireCurrentDiscovery)
            pick = selection.Ranked.FirstOrDefault(v =>
                !v.Variant.IsDiscovered && v.Variant.Lane == "standard" && v.AutomaticCandidate && v.Variant.ListingVerified && !v.Variant.Bundled
                && v.Variant.DownloadUrl is not null && VerifiedDownload.IsValidSha256(v.Variant.Sha256));
        if (pick is null)
        {
            string reason = !requireCurrentDiscovery
                ? $"No Standard {type} model is eligible for guided setup. {selection.Explanation}"
                : !allowDiscovered || batchObservedUtc is null
                    ? "No current discovery can be used. Refresh the catalogue when Internet access is permitted, or review models manually in Model Hub."
                    : installedOfferHardware is { VramBytes: null } ? InstalledComfyOfferUnverified
                    : CurrentStandardFitRefusal(offerSelection.Ranked, batchObservedUtc)
                        ?? "No file in the current discovery meets the Standard setup checks for this PC. Review the catalogue in Model Hub.";
            if (requireCurrentDiscovery && selection.Ranked.Any(v => v.Installed
                && v.Variant.IsDiscovered && v.Variant.Lane == "standard"))
                reason = "An installed discovery checkpoint could not be verified for Simple setup. "
                    + "Review its active family, publisher license, and estimated fit in Model Hub. " + reason;
            if (requireCurrentDiscovery && selection.Ranked.Any(v => v.Installed && !v.Variant.IsDiscovered
                && v.Variant.Lane == "standard" && v.AutomaticCandidate && !FitsGuidedSetup(v)))
                reason = "The installed Standard checkpoint has unconfirmed fit or needs more than light offload. "
                    + "Review a smaller checkpoint in Model Hub. " + reason;
            return new(checkpointId, title, MediaSetupStepState.Blocked, 0, reason)
            { DetailNote = StandardRefusalNote(reason, type, selection) };
        }

        var chosen = pick.Variant;
        string? download = chosen.IsDiscovered
            ? ModelDiscoveryIdentity.PinnedUrl(chosen.Repository!, chosen.Revision!, chosen.Path!)
            : chosen.DownloadUrl;
        return new(checkpointId, title, MediaSetupStepState.Pending, chosen.SizeBytes ?? pick.Fit.WeightBytes,
            chosen.Title + ": " + pick.Fit.Reason + (installedOfferHardware is null ? string.Empty : InstalledComfyOfferEstimate),
            chosen.FileName, chosen.Repository, download,
            chosen.Revision, chosen.License, chosen.Sha256, chosen.IsDiscovered, pick.Family.Id, pick.Family.RegistryFamily)
        {
            DetailNote = pick.Fit.Note is { } fitNote
                ? UiNote.Of("chosen_model", chosen.Title).Then(fitNote)
                    .Then(installedOfferHardware is null ? null : UiNote.Of("installed_estimate"))
                : null,
            DiscoveryPin = requireCurrentDiscovery && chosen.IsDiscovered ? DiscoveryPin(pick) : null
        };
    }

    private static GuidedMediaDiscoveryPin DiscoveryPin(MediaEvaluatedVariant value)
    {
        var file = value.Variant;
        return new(value.Family.RegistryFamily!, file.FileName, file.Repository!, file.Revision!,
            file.Path!, file.SizeBytes!.Value, file.Sha256!, file.License);
    }

    private static bool IsReviewedLocalDiscovery(MediaEvaluatedVariant value, MediaSetupFacts facts) =>
        // A basename in inventory is not evidence that the actual active
        // checkpoint can use the discovered offer's supported graph.
        IsGuidedDiscoveryOffer(value)
        && string.Equals(facts.CompanionCheckpointName, value.Variant.FileName, StringComparison.Ordinal)
        && string.Equals(facts.SupportedCompanionCheckpointFamily, value.Family.RegistryFamily, StringComparison.Ordinal);

    /// <summary>Code for a refusal sentence built above. A refusal prefixed with an installed checkpoint keeps English.</summary>
    private static UiNote? StandardRefusalNote(string reason, string type, MediaSelection selection)
    {
        if (reason.StartsWith("No Standard ", StringComparison.Ordinal))
            return UiNote.Of("no_standard_model", type).Then(selection.ExplanationNote);
        string? code = reason switch
        {
            InstalledComfyOfferUnverified => "offer_unverified",
            NoCurrentDiscovery => "no_current_discovery",
            NoDiscoveredFileFits => "no_discovered_fit",
            ListingsTooLarge => "listings_too_large",
            ListingsNeedOffload => "listings_need_offload",
            ListingsUnknownFit => "listings_unknown_fit",
            _ => null
        };
        return code is null ? null : UiNote.Of(code);
    }

    private const string NoCurrentDiscovery =
        "No current discovery can be used. Refresh the catalogue when Internet access is permitted, or review models manually in Model Hub.";
    private const string NoDiscoveredFileFits =
        "No file in the current discovery meets the Standard setup checks for this PC. Review the catalogue in Model Hub.";
    private const string ListingsTooLarge =
        "The reviewed Standard listings exceed this PC's estimated memory budget for this workflow. Review a smaller file in Model Hub.";
    private const string ListingsNeedOffload =
        "The reviewed Standard listings need more than the light offload allowed by Simple setup. Review a smaller file in Model Hub.";
    private const string ListingsUnknownFit =
        "Simple setup could not confirm the detected memory is sufficient for the current reviewed Standard listings. Check the detected GPU and RAM in Model Hub.";

    private static string? CurrentStandardFitRefusal(IEnumerable<MediaEvaluatedVariant> ranked, DateTime? batchObservedUtc)
    {
        // Only distinguish hardware outcomes for a nonempty cohort with current exact
        // publisher evidence and all other guided-offer requirements satisfied.
        MediaFitClass[] fitClasses = ranked.Where(v => !v.Installed
                && MediaDiscoveryCatalogue.IsCurrentOffer(v.Variant, batchObservedUtc)
                && HasGuidedDiscoveryMetadata(v.Family, v.Variant))
            .Select(v => FitsGuidedSetup(v) ? MediaFitClass.Fits : v.Fit.Class).Distinct().ToArray();
        return fitClasses switch
        {
            [MediaFitClass.TooLarge] =>
                "The reviewed Standard listings exceed this PC's estimated memory budget for this workflow. Review a smaller file in Model Hub.",
            [MediaFitClass.Offload] =>
                "The reviewed Standard listings need more than the light offload allowed by Simple setup. Review a smaller file in Model Hub.",
            [MediaFitClass.Unknown] =>
                "Simple setup could not confirm the detected memory is sufficient for the current reviewed Standard listings. Check the detected GPU and RAM in Model Hub.",
            _ => null
        };
    }

    private static bool AllowsGuidedFit(MediaFitResult fit) =>
        fit.Class == MediaFitClass.Fits || fit.IsLightOffload;

    internal static bool GuidedMusicOfferFits(MediaDiscoveredCandidate candidate, MediaHardware hw) =>
        AllowsGuidedFit(MusicDiscoveryOffer.Estimate(candidate, hw));

    private static bool FitsGuidedSetup(MediaEvaluatedVariant value) => AllowsGuidedFit(value.Fit);

    private static bool IsGuidedDiscoveryOffer(MediaEvaluatedVariant value) =>
        FitsGuidedSetup(value) && HasGuidedDiscoveryMetadata(value.Family, value.Variant);

    internal static bool HasGuidedDiscoveryMetadata(MediaCatalogueFamily catalogueFamily, MediaCatalogueVariant v) =>
        v.IsDiscovered && v.Lane == "standard" && catalogueFamily.AutoSelect
            && v.ListingVerified && !v.Bundled && v.SizeBasis == "exact_listing"
            && v.SizeBytes is >= MediaDiscoveryPolicy.MinFileBytes and <= MediaDiscoveryPolicy.MaxFileBytes
            && v.Path is { } path && ModelDiscoveryIdentity.IsSafeRepoFilePath(path)
            && ModelDiscoveryIdentity.IsSafeRepoId(v.Repository) && ModelRevisionIdentity.Normalize(v.Revision) is not null
            && VerifiedDownload.IsValidSha256(v.Sha256)
            && path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
            && path[(path.LastIndexOf('/') + 1)..] == v.FileName
            && ModelDownloadProvenanceManifestStore.IsSafeFileName(v.FileName)
            && catalogueFamily.RegistryFamily is { } family
            && MediaCatalogue.PipelineOf(catalogueFamily.Capability) is { } pipeline
            && MediaCompanionRegistry.Shipped.FindFamily(family) is { IsSupported: true } registry
            && registry.Pipelines.Contains(pipeline, StringComparer.Ordinal)
            && MediaDiscoveryPolicy.LiveExecutionBlock(path, v.Precision) is null
            && ModelLicenseReviewRules.IsConservativePermissiveSpdx(v.License);

    internal enum GuidedOfferReview { NotCurrent, HardwareNotAdmitted, Ready }

    internal static bool IsCurrentGuidedCheckpointOffer(MediaCatalogue catalogue, DateTime? batch, MediaSetupStep reviewed, string type) =>
        ReviewGuidedCheckpointOffer(catalogue, batch, reviewed, type) == GuidedOfferReview.Ready;

    // Check the reviewed artifact, not the current winner or its installed flag: a
    // valid independent offer can reorder, and setup may already have copied this file.
    internal static GuidedOfferReview ReviewGuidedCheckpointOffer(MediaCatalogue catalogue, DateTime? batch,
        MediaSetupStep reviewed, string type, MediaHardware? hardware = null, bool requiresCudaBootstrap = false)
    {
        if (type is not ("image" or "edit" or "video") || !reviewed.IsDiscovered || reviewed.Id != CheckpointStepIdFor(type))
            return GuidedOfferReview.NotCurrent;
        var matches = catalogue.VariantsFor(CapabilityFor(type)).Where(row =>
        {
            var (family, variant) = row;
            return family.Id == reviewed.FamilyId && family.RegistryFamily == reviewed.RegistryFamilyId
                && variant.FileName == reviewed.FileName && variant.Repository == reviewed.RepoId
                && variant.Revision == reviewed.Revision && variant.SizeBytes == reviewed.SizeBytes
                && variant.Sha256 == reviewed.Sha256 && variant.License == reviewed.License
                && HasGuidedDiscoveryMetadata(family, variant) && MediaDiscoveryCatalogue.IsCurrentOffer(variant, batch)
                && ModelDiscoveryIdentity.PinnedUrl(variant.Repository!, variant.Revision!, variant.Path!) == reviewed.DownloadUrl;
        }).Take(2).ToArray();
        if (matches.Length != 1) return GuidedOfferReview.NotCurrent;
        if (hardware is null) return GuidedOfferReview.Ready;

        if (requiresCudaBootstrap) hardware = hardware.ForManagedCudaBootstrap();
        var (fitFamily, fitVariant) = matches[0];
        var evaluated = MediaSelectionEngine.Evaluate(catalogue, fitFamily, fitVariant, hardware,
            new HashSet<string>(), _ => null);
        return FitsGuidedSetup(evaluated) ? GuidedOfferReview.Ready : GuidedOfferReview.HardwareNotAdmitted;
    }

    // Music and cutout have exact workflow-specific artefacts, not an
    // arbitrary media-registry loader. Reuse their existing publisher rules.
    internal static bool IsCurrentGuidedFixedCheckpointOffer(
        string type, MediaSetupStep reviewed, MediaDiscoveryLive.Snapshot snapshot, DateTime nowUtc)
    {
        if (!reviewed.IsDiscovered || reviewed.State != MediaSetupStepState.Pending || reviewed.RegistryFamilyId is not null
            || !MediaDiscoveryLive.IsCurrentDiscovery(snapshot.Status, nowUtc))
            return false;

        MediaDiscoveredCandidate? candidate = type switch
        {
            "music" when reviewed.Id == MusicStepId && snapshot.ReviewedMusic is { } music
                && MusicDiscoveryOffer.IsEligible(music)
                && MusicDiscoveryOffer.ReviewedStepPath(reviewed) == music.Path => music,
            "cutout" when reviewed.Id == CutoutModelStepId && snapshot.ReviewedCutout is { } cutout
                && CutoutDiscoveryOffer.IsEligible(cutout) => cutout,
            _ => null
        };
        return candidate is { LastSeenUtc.Kind: DateTimeKind.Utc }
            && candidate.LastSeenUtc == snapshot.Status.LastSuccess
            && candidate.RegistryFamilyId == reviewed.FamilyId && candidate.FileName == reviewed.FileName
            && candidate.RepoId == reviewed.RepoId && candidate.Revision == reviewed.Revision
            && candidate.SizeBytes == reviewed.SizeBytes && candidate.Sha256 == reviewed.Sha256 && candidate.License == reviewed.License
            && ModelDiscoveryIdentity.PinnedUrl(candidate.RepoId, candidate.Revision, candidate.Path) == reviewed.DownloadUrl;
    }

    /// <summary>Binds the owner click to exactly what the setup would download, not the current winner at worker start.</summary>
    internal static string? CheckpointOfferToken(MediaSetupPlan plan, string type)
    {
        MediaSetupStep? step = plan.Steps.FirstOrDefault(s => s.Id == GuidedCheckpointStepId(type) && s.State == MediaSetupStepState.Pending);
        if (step is null || (type == "music" && step.IsDiscovered && MusicDiscoveryOffer.ReviewedStepPath(step) is null)) return null;
        var file = new { type, step.FileName, step.RepoId, step.DownloadUrl, step.Revision, step.SizeBytes,
            step.Sha256, step.License, step.IsDiscovered, step.FamilyId, step.RegistryFamilyId };
        byte[] offer = plan.ReviewedOfferBuild is { } build
            ? System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { file, build })
            : System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(file);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(offer)).ToLowerInvariant();
    }
}
