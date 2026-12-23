using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Guided first-run media setup: installs ComfyUI, downloads the prompt-assistant model and a checkpoint that has a real
/// download source, activates it and fetches its companions. Every step is observable, cancellable and bounded; a failure
/// stops the run with the step's own reason and never reports Ready.
/// </summary>
public sealed class MediaSetupService
{
    private static readonly TimeSpan StepTimeout = TimeSpan.FromHours(3);
    private readonly RuntimeInstallService _runtime;
    private readonly ModelDownloadService _downloads;
    private readonly InternetSettingsService _internet;
    private readonly SpeechService? _speech;
    private readonly ThreedService? _threed;
    private readonly CutoutService? _cutout;
    private readonly MediaSetupInventoryCache<(bool Runtime, bool Model, bool Conflict)> _cutoutStatus = new();
    private readonly MediaSetupInventoryCache<SpeechEngineStatus> _speechStatus = new();
    private readonly MediaSetupInventoryCache<ThreedEngineStatus> _threedStatus = new();
    private readonly object _gate = new();
    private sealed record SetupRequest(string Type, bool Discover, string? Offer, bool VerifyOnly, CancellationToken InternetEpoch,
        string? VerificationStamp, GuidedMediaDiscoveryPin? InstalledPin, CancellationToken ComfyInternetEpoch, LocalAiPaths.GuidedMediaOverrideSnapshot? PriorMediaOverride,
        bool RequiresCudaBootstrap, ComfyBuildIdentity? ReviewedOfferBuild);
    private readonly Queue<SetupRequest> _queuedTypes = new();
    private CancellationTokenSource? _cts;
    // True from the moment a run is started until the drain under _gate finds nothing queued. Decisions read this flag
    // (never the task's IsCompleted), so a Start/Cancel can't enqueue a type that no drain will pick up.
    private bool _running;
    private MediaSetupStatus _last = new();
    private readonly Dictionary<string, MediaSetupStatus> _latestByType = new(StringComparer.Ordinal);
    // The optional Image evidence is a historical local Verify result, not a live runtime grant.
    internal sealed record CompanionCheck(string? Checkpoint, string? Stamp, DateTime Utc,
        GuidedMediaDiscoveryPin? DiscoveryPin, Guid? MusicReviewId,
        GuidedImageVerificationEvidence.Receipt? GuidedImageReceipt);
    private readonly Dictionary<string, CompanionCheck> _companionChecks = new(StringComparer.Ordinal);
    private string _lastType = "image";

    internal Func<string, bool, MediaSetupPlan>? PlanOverride { get; init; }
    internal Func<GuidedMediaDiscoveryPin, GuidedImageVerificationEvidence.Selection?>? ObserveGuidedImageSelectionOverride { get; init; }
    internal Func<GuidedImageVerificationEvidence.Selection, CancellationToken, GuidedImageVerificationEvidence>? VerifyGuidedImageOverride { get; init; }
    internal Func<MediaSetupStep, string, CancellationToken, Task>? StepOverride { get; init; }
    internal Func<string, CancellationToken, Task<string>>? MusicVerifyOverride { get; init; }
    internal Func<string, GuidedMediaDiscoveryPin, CancellationToken, Task<FileStream>>? InstalledDiscoveryVerifyOverride { get; init; }
    internal Func<DateTime>? MusicStatusObservationClock { get; init; }
    internal Func<MediaDiscoveryLive.Snapshot>? FixedOfferSnapshotOverride { get; init; }

    internal Func<ComfyBuildIdentity?>? InstalledComfyOfferBuildOverride { get; init; }
    internal Func<MediaHardware>? InstalledComfyOfferHardwareOverride { get; init; }

    public MediaSetupService(RuntimeInstallService runtime, ModelDownloadService downloads, SpeechService? speech = null,
        ThreedService? threed = null, CutoutService? cutout = null, InternetSettingsService? internet = null)
    {
        _cutout = cutout;
        _runtime = runtime;
        _downloads = downloads;
        _internet = internet ?? new InternetSettingsService();
        _speech = speech;
        _threed = threed;
    }

    public bool IsBusy
    {
        get
        {
            lock (_gate) return _running || _queuedTypes.Count > 0;
        }
    }

    internal Func<CancellationToken, Task<ThreedEngineStatus>>? ThreedInventoryOverride { get; init; }
    internal Func<CancellationToken, Task<bool>>? ThreedVerifyOverride { get; init; }

    private ThreedEngineStatus ReadThreedInventory(bool fresh, CancellationToken ct)
    {
        if (ThreedInventoryOverride is { } observe)
            return _threedStatus.Read(fresh, () => observe(ct).GetAwaiter().GetResult());
        if (_threed is not { } threed) return new ThreedEngineStatus();
        bool managed = LocalDepthPackStorage.IsSelected();
        return _threedStatus.Read(fresh, () => threed.GetStatusAsync(managed, ct).GetAwaiter().GetResult(),
            status => status.ManagedDepthPackSelected == managed);
    }

    private (bool Runtime, bool Model, bool Conflict) ReadCutoutFacts(bool fresh = false)
    {
        if (_cutout is not { } cutout) return (false, false, false);
        return _cutoutStatus.Read(fresh, () =>
        {
            CutoutEngineStatus status = cutout.GetStatusAsync(CancellationToken.None).GetAwaiter().GetResult();
            return (status.RuntimeInstalled, status.ModelInstalled, status.ModelConflict);
        });
    }

    /// <summary>The Python probe costs about a second, so polling reads a short-lived cache.</summary>
    private SpeechEngineStatus ReadSpeechStatus(bool fresh = false)
    {
        if (_speech is not { } speech) return new SpeechEngineStatus();
        return _speechStatus.Read(fresh, () =>
            speech.GetStatusAsync(CancellationToken.None).GetAwaiter().GetResult());
    }

    private MediaSetupPlan PlanFor(string type, bool freshSpeech = false, bool discover = false, CancellationToken ct = default, bool observeOnly = false)
    {
        if (PlanOverride is { } planOverride) return planOverride(type, freshSpeech);
        if (type == "3d")
        {
            ThreedEngineStatus inventory = ReadThreedInventory(freshSpeech, ct);
            return MediaSetupPlanner.PlanThreed(inventory.Installed, inventory.DepthInventoryStamp);
        }
        if (type == "cutout")
        {
            (bool runtime, bool model, bool conflict) = ReadCutoutFacts(freshSpeech);
            if (!discover) return MediaSetupPlanner.PlanCutout(runtime, model, conflict);
            MediaDiscoveryLive.Snapshot snapshot = MediaDiscoveryLive.ReadSnapshot();
            bool usable = !GamingHardOffWatch.MarkerActive() && MediaDiscoveryLive.IsDiscoveryUsable(snapshot.Status, internetEnabled: _internet.GetEnabled);
            var (hardware, _, _) = MediaCatalogueLive.DetectHardware();
            return MediaSetupPlanner.PlanGuidedCutout(runtime, model, hardware.RamBytes, snapshot.ReviewedCutout,
                snapshot.Status.LastSuccess is { } observed && observed <= DateTime.UtcNow ? observed : null, usable, conflict);
        }
        if (type == "music")
        {
            bool comfy = File.Exists(LocalAiPaths.ComfyMain) && File.Exists(LocalAiPaths.ComfyPython);
            MusicCheckpointInventory checkpoint = MusicService.InspectCheckpoint(MusicService.CheckpointPath, MusicWorkflow.CheckpointBytes);
            string? stamp = checkpoint == MusicCheckpointInventory.ExpectedSize
                ? MusicService.ReadCheckpointVerificationStamp(MusicService.CheckpointPath, MusicWorkflow.CheckpointBytes) : null;
            if (!discover)
                return MediaSetupPlanner.WithMusicVerification(MediaSetupPlanner.PlanMusic(comfy, checkpoint), checkpoint, stamp);
            MediaDiscoveryLive.Snapshot snapshot = MediaDiscoveryLive.ReadSnapshot();
            bool usable = !GamingHardOffWatch.MarkerActive() && MediaDiscoveryLive.IsDiscoveryUsable(snapshot.Status, internetEnabled: _internet.GetEnabled);
            var (hardware, _, _) = MediaCatalogueLive.DetectHardware();
            ComfyBuildIdentity? build = comfy ? ReadInstalledComfyOfferBuild() : null;
            return MediaSetupPlanner.WithMusicVerification(
                MediaSetupPlanner.PlanGuidedMusic(comfy, checkpoint, hardware, snapshot.ReviewedMusic,
                    snapshot.Status.LastSuccess is { } observed && observed <= DateTime.UtcNow ? observed : null, usable,
                    comfy ? hardware.ForInstalledComfyPortable(build) : null, build),
                checkpoint, stamp);
        }
        if (type != "speech") return CurrentPlan(type, discover, _internet.GetEnabled, observeOnly);
        SpeechEngineStatus engine = ReadSpeechStatus(freshSpeech);
        return MediaSetupPlanner.PlanSpeech(engine.SttInstalled, engine.TtsInstalled);
    }

    internal static MediaSetupFacts ReadFacts(string type = "image", bool observeOnly = false)
    {
        bool comfy = File.Exists(LocalAiPaths.ComfyMain) && File.Exists(LocalAiPaths.ComfyPython);
        var assistant = LocalAiPaths.ObserveStandardMediaAssistant().State;
        HashSet<string> checkpoints = MediaCatalogueLive.InstalledFiles();
        long? missingCompanions = null;
        string? companionInventoryStamp = null;
        string? companionCheckpoint = null;
        string? supportedCompanionCheckpointFamily = null;
        string? companionBlockReason = null;
        if (comfy && checkpoints.Count > 0)
        {
            try
            {
                MediaCompanionPlan plan = MediaCompanionPlanReader.Build(type, observeOnly);
                companionCheckpoint = plan.MainFileName;
                supportedCompanionCheckpointFamily = plan.Support == "supported" ? plan.FamilyId : null;
                missingCompanions = MediaSetupFacts.CompanionBytes(plan);
                companionBlockReason = plan.Missing
                    .FirstOrDefault(item => item.State == MediaCompanionResolver.AmbiguousLocalMatch)?.Why;
                companionInventoryStamp = CompanionInventoryStamp(plan);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        return new MediaSetupFacts(comfy, assistant == LocalAiPaths.MediaAssistantFileState.ReadableHeader, checkpoints, missingCompanions)
        {
            AssistantModelBlocked = assistant == LocalAiPaths.MediaAssistantFileState.OccupiedUnusable,
            CompanionInventoryStamp = companionInventoryStamp,
            CompanionCheckpointName = companionCheckpoint,
            SupportedCompanionCheckpointFamily = supportedCompanionCheckpointFamily,
            CompanionBlockReason = companionBlockReason
        };
    }

    private static string? CompanionInventoryStamp(MediaCompanionPlan plan)
    {
        if (plan.Support != "supported" || plan.Missing.Count != 0) return null;
        // Only file metadata is sampled; this is a change detector, not proof
        // against a replacement preserving size and modification time.
        string models = Path.Combine(LocalAiPaths.ComfyApp, "models");
        try
        {
            var entries = new List<object>();
            var main = new FileInfo(LocalAiPaths.MainModelPath(plan.MainFileName));
            if (!main.Exists) return null;
            entries.Add(new { plan.MainFileName, plan.FamilyId, main.Length, main.LastWriteTimeUtc });
            foreach (MediaCompanionItem item in plan.Companions)
            {
                var info = new FileInfo(Path.Combine(models, item.Folder, item.FileName));
                if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0) return null;
                entries.Add(new { item.Folder, item.FileName, item.Role, item.Sha256, info.Length, info.LastWriteTimeUtc });
            }
            byte[] metadata = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(entries);
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(metadata));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    internal static MediaSetupPlan CurrentPlan(string type = "image", bool discover = false, Func<bool>? internetEnabled = null, bool observeOnly = false)
    {
        var (hw, _, _) = MediaCatalogueLive.DetectHardware();
        MediaCatalogue catalogue = MediaCatalogue.Shipped;
        DateTime? lastSuccess = null;
        bool usable = false;
        if (discover)
        {
            MediaDiscoveryLive.Snapshot snapshot = MediaDiscoveryLive.ReadSnapshot();
            DateTime now = DateTime.UtcNow;
            if (snapshot.Status.LastSuccess is { } observed && observed <= now)
            {
                lastSuccess = observed;
                usable = !GamingHardOffWatch.MarkerActive() && MediaDiscoveryLive.IsDiscoveryUsable(snapshot.Status, now, internetEnabled);
                catalogue = usable ? snapshot.CatalogueForGuidedSetup(now) : snapshot.Catalogue;
            }
        }
        MediaSetupFacts facts = ReadFacts(type, observeOnly);
        bool installedOffer = discover && facts.ComfyInstalled;
        ComfyBuildIdentity? build = installedOffer ? ReadInstalledComfyOfferBuild() : null;
        return MediaSetupPlanner.Plan(catalogue, hw, facts,
            MediaCatalogueLive.NoVerifiedJobTiming, type, usable, lastSuccess, requireCurrentDiscovery: discover,
            installedOfferHardware: installedOffer ? hw.ForInstalledComfyPortable(build) : null, offerBuild: build);
    }

    private static ComfyBuildIdentity? ReadInstalledComfyOfferBuild()
    {
        try
        {
            ComfyBuildIdentity? active = new ComfyRuntimeStore().GetActiveIdentity();
            return active is not null && ComfyBuildCatalog.NormalizeVariant(active.Variant) == active.Variant
                && active.Tag != "legacy" ? active : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private MediaHardware CurrentInstalledComfyOfferHardware(ComfyBuildIdentity reviewed)
    {
        Func<ComfyBuildIdentity?> read = InstalledComfyOfferBuildOverride ?? ReadInstalledComfyOfferBuild;
        ComfyBuildIdentity? before = read();
        MediaHardware observed = InstalledComfyOfferHardwareOverride?.Invoke() ?? MediaCatalogueLive.DetectHardware().Hardware;
        ComfyBuildIdentity? after = read();
        return observed.ForInstalledComfyPortable(before == reviewed && after == reviewed ? reviewed : null);
    }

    internal static string NormalizeType(string? type) => type is "video" or "edit" or "speech" or "3d" or "music" or "cutout" ? type : "image";

    private static bool SharesComfyUi(string type) => type is "image" or "edit" or "video" or "music";

    private static string QueuedMessage(string type, string activeType, bool includeSharedNote)
    {
        string baseMsg = "Queued — starts automatically after " + activeType + " finishes.";
        if (includeSharedNote && SharesComfyUi(type) && SharesComfyUi(activeType))
            return baseMsg + " Shares ComfyUI with " + activeType + ", so already-installed engine steps will be skipped.";
        return baseMsg;
    }

    public MediaSetupStatus GetStatus(string? type = null, bool discover = false)
    {
        type = NormalizeType(type);
        DateTime observedAtUtc = type == "music" && MusicStatusObservationClock is { } observe
            ? observe() : DateTime.UtcNow;
        MediaSetupPlan plan = PlanFor(type, discover: discover, observeOnly: true);
        bool canImportDepth = type == "3d" && _threed is not null && !GamingHardOffWatch.MarkerActive()
            && LocalDepthPackStorage.CanImportAtManagedLocation();
        bool canImportCutout = type == "cutout" && _cutout is not null && !plan.Ready
            && !GamingHardOffWatch.MarkerActive() && LocalCutoutModelStorage.CanImportAtManagedLocation();
        lock (_gate)
        {
            // A run belongs to one media type; queued types report "queued", other types report only what is installed.
            MediaSetupStatus status = _lastType == type ? Clone(_last)
                : _latestByType.TryGetValue(type, out MediaSetupStatus? previous) ? Clone(previous) : new MediaSetupStatus();
            if (_lastType != type && _running && _queuedTypes.Any(request => request.Type == type))
            {
                status.State = "queued";
                status.Message = QueuedMessage(type, _lastType, includeSharedNote: true);
            }
            status.Steps = plan.Steps.Select(ToDto).ToList();
            bool tracksCompanions = HasVerificationStep(plan, type);
            // Polling is inventory only. Reuse an in-session, point-in-time receipt
            // only while the same checkpoint is still listed and inventory is complete.
            status.InventoryReady = plan.Ready;
            bool canObserveReceipt = type == "music" ? CanVerifyOnly(plan, type) : plan.Ready;
            GuidedMediaDiscoveryPin? discoveryPin = InstalledDiscoveryPin(plan, type);
            if ((tracksCompanions || type == "music") && _companionChecks.TryGetValue(type, out var seen)
                && seen.Utc <= observedAtUtc && (!canObserveReceipt
                    || !string.Equals(seen.Checkpoint, CheckpointName(plan, type), StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(seen.Stamp, plan.CompanionInventoryStamp, StringComparison.Ordinal)
                    || !GuidedMediaDiscoveryPin.AllowsReceipt(discoveryPin, seen.DiscoveryPin)))
                _companionChecks.Remove(type);
            DateTime? verifiedUtc = tracksCompanions && canObserveReceipt && _companionChecks.TryGetValue(type, out var receipt)
                && (type != "music" || observedAtUtc.Kind == DateTimeKind.Utc
                    && receipt.Utc.Kind == DateTimeKind.Utc && receipt.Utc <= observedAtUtc)
                && string.Equals(receipt.Checkpoint, CheckpointName(plan, type), StringComparison.OrdinalIgnoreCase)
                && string.Equals(receipt.Stamp, plan.CompanionInventoryStamp, StringComparison.Ordinal)
                && GuidedMediaDiscoveryPin.AllowsReceipt(discoveryPin, receipt.DiscoveryPin)
                && status.State is not ("running" or "queued" or "failed" or "cancelled")
                ? receipt.Utc : null;
            status.CompanionsVerifiedUtc = type is ("3d" or "music") ? null : verifiedUtc;
            status.LocalMusicCheckpointVerificationAvailable = type == "music" && canObserveReceipt;
            status.LocalMusicCheckpointVerifiedUtc = type == "music" ? verifiedUtc : null;
            status.LocalMusicCheckpointReviewId = type == "music" && plan.Ready && verifiedUtc is not null
                && _companionChecks.TryGetValue("music", out var music) ? music.MusicReviewId : null;
            // Newly visible files do not settle a running/queued operation.
            // Keep its progress and cancellation visible until the worker reports a terminal result.
            status.Ready = status.State is not ("running" or "queued" or "waiting")
                && plan.Ready && (!tracksCompanions || verifiedUtc is not null);
            if (discover && status.State is not ("running" or "queued"))
            {
                status.CheckpointOffer = MediaSetupPlanner.CheckpointOfferToken(plan, type);
                status.DiscoveryLastSuccessUtc = plan.DiscoveryLastSuccessUtc;
                status.HistoricalCheckpointName = plan.HistoricalCheckpointName;
                status.HistoricalCheckpointObservedUtc = plan.HistoricalCheckpointObservedUtc;
                if (status.CheckpointOffer is { } offer)
                {
                    var checkpoint = plan.Steps.Single(step => step.Id == MediaSetupPlanner.GuidedCheckpointStepId(type));
                    status.CheckpointOfferName = checkpoint.FileName;
                    string source = checkpoint.IsDiscovered ? "discovered" : "seed";
                    status.CheckpointOfferSource = source;
                    if (checkpoint.FileName is { } file && checkpoint.RepoId is { } repository &&
                        checkpoint.Revision is { } revision && checkpoint.Sha256 is { } sha256)
                        status.CheckpointReview = new(offer, type, file, repository, revision, checkpoint.SizeBytes, sha256,
                            checkpoint.License, source)
                        {
                            PublisherFilePath = type == "music" && checkpoint.IsDiscovered ? checkpoint.PublisherFilePath : null,
                            VisualPublisherFilePath = checkpoint.IsDiscovered && type is ("image" or "edit" or "video")
                                ? checkpoint.DiscoveryPin?.PublisherPath : null
                        };
                }
            }
            // A settled block described the old plan. A current fit/offer or
            // installed inventory can recover without restarting Core. This only
            // reprojects the status clone and never resumes the previous request.
            if (status.State is "idle" or "completed" or "blocked")
            {
                MediaSetupStep? blocker = plan.Steps.FirstOrDefault(s => s.State == MediaSetupStepState.Blocked);
                if (status.State == "blocked")
                {
                    status.CurrentStepId = blocker?.Id;
                    status.Error = null;
                }
                status.State = status.Ready ? "completed" : blocker is not null ? "blocked" : "idle";
                status.Message = plan.Ready
                    ? status.Ready ? SetupCompleteMessage(type) : type == "3d"
                        ? "Local depth model files are present. Verify their checksums without downloading anything."
                        : type == "music" ? MusicFilesPresentMessage
                        : discoveryPin is not null ? "Verify the installed checkpoint and its pinned companions without downloading anything."
                        : Label(type) + " files are present. Verify the pinned companions before using this setup."
                    : blocker is not null ? blocker.Detail
                    : Label(type) + " needs " + string.Join(", ", plan.Steps.Where(s => s.State == MediaSetupStepState.Pending).Select(s => s.Title)) + ".";
                status.MessageNote = plan.Ready
                    ? status.Ready ? UiNote.Of("setup_complete", type) : UiNote.Of("setup_verify_files", type)
                    : blocker is not null ? blocker.DetailNote : null;
            }
            status.LocalDepthPackImportAvailable = canImportDepth && !status.InventoryReady
                && status.State is ("idle" or "failed" or "cancelled" or "blocked");
            status.LocalCutoutModelImportAvailable = canImportCutout && !_running && !status.InventoryReady
                && status.State is ("idle" or "failed" or "cancelled" or "blocked");
            return status;
        }
    }

    private static string SetupCompleteMessage(string type) => type switch
    {
        "speech" => MediaSetupPlanner.SpeechPackagesReady,
        "3d" => MediaSetupPlanner.ThreedReady,
        "music" => MusicVerifiedMessage,
        _ => Label(type) + " is set up."
    };

    private static string Label(string type) => type switch
    {
        "video" => "Video generation",
        "edit" => "Image editing",
        "speech" => "Speech",
        "3d" => "Image to 3D",
        "music" => "Music",
        "cutout" => "Background removal",
        _ => "Image generation"
    };

    internal CompanionCheck? ReadMusicGenerationVerification(Guid expected)
    {
        if (expected == Guid.Empty) return null;
        lock (_gate)
        {
            if ((_lastType == "music" && _running) || _queuedTypes.Any(request => request.Type == "music")
                || !_latestByType.TryGetValue("music", out var status) || status.State != "completed")
                return null;
            return _companionChecks.TryGetValue("music", out var proof) && proof.MusicReviewId == expected
                && proof.Checkpoint == MusicWorkflow.CheckpointFileName && VerifiedDownload.IsValidSha256(proof.Stamp)
                ? proof : null;
        }
    }

    private static string? CheckpointName(MediaSetupPlan plan, string type) =>
        plan.Steps.FirstOrDefault(step => step.Id == MediaSetupPlanner.GuidedCheckpointStepId(type))?.FileName;

    private static bool RequiresGuidedCudaBootstrap(MediaSetupPlan? plan) =>
        plan?.Steps.Any(step => step.Id == MediaSetupPlanner.ComfyStepId && step.State == MediaSetupStepState.Pending) == true;

    private static GuidedMediaDiscoveryPin? InstalledDiscoveryPin(MediaSetupPlan plan, string type) =>
        plan.Steps.FirstOrDefault(step => step.Id == MediaSetupPlanner.GuidedCheckpointStepId(type)
            && step.State == MediaSetupStepState.Done)?.DiscoveryPin;

    public MediaSetupStatus Start(string? type = null, bool discover = false, string? checkpointOffer = null, bool verifyOnly = false)
    {
        type = NormalizeType(type);
        // Retain the permission from admission, even when this request waits behind another setup.
        bool supportsComfy = !verifyOnly && SharesComfyUi(type);
        bool bindOtherSetup = discover && !verifyOnly && (supportsComfy || type is "cutout" or "speech" or "3d");
        CancellationToken currentEpoch = supportsComfy || bindOtherSetup ? _internet.SwitchOffToken : CancellationToken.None;
        CancellationToken epoch = bindOtherSetup ? currentEpoch : CancellationToken.None;
        bool discoverSetup = discover && !(verifyOnly && type == "music");
        LocalAiPaths.GuidedMediaOverrideSnapshot? prior =
            !verifyOnly && type is ("image" or "edit" or "video") && StepOverride is null
                ? LocalAiPaths.ReadGuidedMediaOverride(type) : null;
        MediaSetupPlan? current = discover || verifyOnly ? PlanFor(type, discover: discoverSetup, observeOnly: verifyOnly) : null;
        GuidedMediaDiscoveryPin? installedPin = current is not null && (verifyOnly || discoverSetup)
            ? InstalledDiscoveryPin(current, type) : null;
        var request = new SetupRequest(type, discoverSetup, checkpointOffer, verifyOnly, epoch,
            verifyOnly && (type == "music" || installedPin is not null) ? current?.CompanionInventoryStamp : null,
            installedPin, supportsComfy ? currentEpoch : CancellationToken.None, prior,
            RequiresGuidedCudaBootstrap(current), current?.ReviewedOfferBuild);
        if (verifyOnly && !CanVerifyOnly(current!, type)) return InventoryChanged();
        if (discoverSetup && !verifyOnly && type is ("image" or "edit" or "video")
            && current?.Steps.FirstOrDefault(step => step.Id == MediaSetupPlanner.GuidedCheckpointStepId(type)
                && step.State == MediaSetupStepState.Blocked) is { } blockedCheckpoint)
        {
            // A missing admitted model is not a request to stage the engine or
            // assistant. Refuse before the setup can enter the worker queue.
            return new MediaSetupStatus { State = "blocked", Message = blockedCheckpoint.Detail, MessageNote = blockedCheckpoint.DetailNote };
        }
        if (current?.Steps.FirstOrDefault(step => RequiresInternetEpoch(request, step)) is not null
            && !IsCurrentInternetEpoch(request))
            return new MediaSetupStatus { State = "failed", Message = InternetRevokedMessage };
        if (discoverSetup && !OfferMatches(current!, request))
            return StaleOffer();
        lock (_gate)
        {
            if (_running)
            {
                if (_lastType == type)
                    return GetStatusUnlocked();
                if (!_queuedTypes.Any(request => request.Type == type))
                    _queuedTypes.Enqueue(request);
                return new MediaSetupStatus
                {
                    State = "queued",
                    Message = QueuedMessage(type, _lastType, includeSharedNote: false)
                };
            }
            StartRunLocked(request);
        }
        return GetStatus(type, discoverSetup);
    }

    private void StartRunLocked(SetupRequest request)
    {
        _lastType = request.Type;
        // An existing exact music-file receipt is independent of installing
        // ComfyUI. A new explicit file check supersedes the older confirmation.
        if (request.Type != "music" || request.VerifyOnly) _companionChecks.Remove(request.Type);
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        _last = new MediaSetupStatus { State = "running", Message = "Starting media setup." };
        _running = true;
        CancellationToken token = _cts.Token;
        _ = Task.Run(() => RunAsync(request, token));
    }

    /// <summary>Cancels the running setup or removes a queued setup for <paramref name="type"/>.</summary>
    public void Cancel(string? type = null)
    {
        string normalized = NormalizeType(type);
        lock (_gate)
        {
            if (_lastType == normalized && _running)
            {
                _cts?.Cancel();
            }
            else if (_queuedTypes.Any(request => request.Type == normalized))
            {
                List<SetupRequest> remaining = _queuedTypes.Where(request => request.Type != normalized).ToList();
                _queuedTypes.Clear();
                foreach (SetupRequest t in remaining) _queuedTypes.Enqueue(t);
            }
        }
    }

    private MediaSetupStatus GetStatusUnlocked() => Clone(_last);

    private static bool OfferMatches(MediaSetupPlan plan, SetupRequest request) =>
        (request.Offer is null || ModelDiscoveryIdentity.IsSafeKey(request.Offer))
        && string.Equals(request.Offer, MediaSetupPlanner.CheckpointOfferToken(plan, request.Type), StringComparison.Ordinal);

    private static MediaSetupStatus StaleOffer() => new()
    {
        State = "failed", Message = "The checkpoint offer changed. Review the refreshed setup before retrying."
    };

    private static string VerificationStepId(string type) => type switch
    {
        "3d" => MediaSetupPlanner.ThreedDepthStepId,
        "music" => MediaSetupPlanner.MusicVerificationStepId,
        _ => MediaSetupPlanner.CompanionsStepIdFor(type)
    };

    private static bool HasVerificationStep(MediaSetupPlan plan, string type) =>
        plan.Steps.Any(step => step.Id == VerificationStepId(type));

    private static bool CanVerifyOnly(MediaSetupPlan plan, string type) =>
        HasVerificationStep(plan, type) && (type != "music" ? plan.Ready
            && (InstalledDiscoveryPin(plan, type) is null || plan.CompanionInventoryStamp is not null)
            : plan.CompanionInventoryStamp != null && CheckpointName(plan, type) == MusicWorkflow.CheckpointFileName
              && plan.Steps.Any(step => step.Id == MediaSetupPlanner.MusicVerificationStepId
                  && step.State == MediaSetupStepState.Done)
              && plan.Steps.Any(step => step.Id == MediaSetupPlanner.MusicStepId && step.State == MediaSetupStepState.Done));

    private static MediaSetupStatus InventoryChanged() => new()
    {
        State = "failed", Message = "The installed files changed. Review setup again; no download was started."
    };

    private const string MusicVerifiedMessage = "The installed ACE-Step checkpoint matched its pinned size and SHA-256.";

    private const string MusicFilesPresentMessage =
        "The local ACE-Step checkpoint is present. Use Verify files to check its pinned SHA-256 without downloading anything.";

    private const string InternetRevokedMessage =
        "Internet permission changed. Review the current media setup before retrying; the previous setup will not resume automatically.";

    private static bool RequiresInternetEpoch(SetupRequest request, MediaSetupStep step) =>
        request.InternetEpoch.CanBeCanceled && step.State == MediaSetupStepState.Pending;

    private bool IsCurrentInternetEpoch(SetupRequest request) =>
        !request.InternetEpoch.IsCancellationRequested && _internet.SwitchOffToken == request.InternetEpoch;

    private void RequireCurrentInternetEpoch(SetupRequest request, string stepId)
    {
        if (!IsCurrentInternetEpoch(request))
            throw new MediaSetupException(stepId, InternetRevokedMessage);
    }

    private async Task RunAsync(SetupRequest request, CancellationToken ct)
    {
        string type = request.Type;
        MediaCompanionActivationLease? heldCompanions = null;
        FileStream? heldInstalledCheckpoint = null;
        try
        {
            MediaSetupPlan plan = PlanFor(type, freshSpeech: true, discover: request.Discover, ct: ct, observeOnly: request.VerifyOnly);
            // A portable CUDA runtime installed for this request does not
            // become a generic established runtime just because prerequisites finished.
            request = request with { RequiresCudaBootstrap = request.RequiresCudaBootstrap || RequiresGuidedCudaBootstrap(plan) };
            GuidedMediaDiscoveryPin? plannedInstalledPin = InstalledDiscoveryPin(plan, type);
            if (((request.VerifyOnly || request.Discover) && request.InstalledPin != plannedInstalledPin)
                || (request.VerifyOnly && (!CanVerifyOnly(plan, type)
                    || ((type == "music" || plannedInstalledPin is not null)
                        && !string.Equals(request.VerificationStamp, plan.CompanionInventoryStamp, StringComparison.Ordinal)))))
            {
                Finish("failed", InventoryChanged().Message, null, VerificationStepId(type));
                return;
            }
            ct.ThrowIfCancellationRequested();
            if (type == "music" && request.VerifyOnly)
            {
                await VerifyMusicSetupAsync(request, plan, ct);
                return;
            }
            MediaSetupStep? acquisition = plan.Steps.FirstOrDefault(step => RequiresInternetEpoch(request, step));
            if (acquisition is not null) RequireCurrentInternetEpoch(request, acquisition.Id);
            if (request.Discover && !OfferMatches(plan, request))
            {
                Finish("failed", StaleOffer().Message, null, MediaSetupPlanner.GuidedCheckpointStepId(type));
                return;
            }
            foreach (MediaSetupStep step in plan.Steps)
            {
                if (step.State == MediaSetupStepState.Blocked) { Finish("blocked", step.Detail, step.Detail, step.Id); return; }
            }
            if (request.VerifyOnly && request.Discover && type == "image" && plannedInstalledPin is { } imagePin
                && acquisition is null && (VerifyGuidedImageOverride is not null || (OperatingSystem.IsWindows() && PlanOverride is null))
                && ObserveGuidedImageSelection(imagePin) is { } currentImage)
            {
                await VerifyGuidedImageSetupAsync(request, currentImage, ct);
                return;
            }
            // An installed same-name checkpoint may be a user's different copy.
            // Before repairing dependencies, hold the exact publisher file without changing it.
            bool repairInstalledPinnedCheckpoint = request.Discover && !request.VerifyOnly
                && acquisition is not null && plannedInstalledPin is not null;
            if (plannedInstalledPin is not null && (request.VerifyOnly || repairInstalledPinnedCheckpoint))
            {
                string checkpointStep = MediaSetupPlanner.GuidedCheckpointStepId(type);
                Update(checkpointStep, "Verifying the exact installed checkpoint (no downloads).", 0, 0);
                using var verifyBudget = CancellationTokenSource.CreateLinkedTokenSource(ct,
                    acquisition is null ? CancellationToken.None : request.InternetEpoch);
                verifyBudget.CancelAfter(StepTimeout);
                try
                {
                    heldInstalledCheckpoint = await (InstalledDiscoveryVerifyOverride is { } verify
                        ? verify(type, plannedInstalledPin, verifyBudget.Token)
                        : GuidedMediaCheckpointIdentity.OpenInstalledDiscoveryProofAsync(
                            Path.Combine(LocalAiPaths.ComfyApp, "models"), type, plannedInstalledPin, verifyBudget.Token));
                }
                catch (OperationCanceledException) when (acquisition is not null && !ct.IsCancellationRequested
                    && !IsCurrentInternetEpoch(request))
                {
                    throw new MediaSetupException(checkpointStep, InternetRevokedMessage);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                    || (ex is OperationCanceledException && !ct.IsCancellationRequested))
                {
                    throw new MediaSetupException(checkpointStep,
                        "The installed checkpoint could not be verified against the reviewed publisher bytes. No file was changed.");
                }
            }
            string companionsStepId = VerificationStepId(type);
            if (type == "3d" && !request.VerifyOnly && plan.Ready)
            {
                Finish("idle", "Local depth model files are present. Use Verify files to check the model without downloads.", null, null);
                return;
            }
            string? verifiedCheckpoint = null;
            string? verifiedStamp = null;
            PreparedGuidedCheckpoint? prepared = null;
            foreach (MediaSetupStep step in plan.Steps.Where(s => s.State == MediaSetupStepState.Pending || (type != "music" && s.Id == companionsStepId)))
            {
                bool verifyOnly = step.Id == companionsStepId && step.State == MediaSetupStepState.Done;
                bool requiresInternet = RequiresInternetEpoch(request, step);
                using var stepTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct,
                    requiresInternet ? request.InternetEpoch : CancellationToken.None);
                stepTimeout.CancelAfter(StepTimeout);
                Update(step.Id, (verifyOnly ? "Verifying: " : "Setting up: ") + step.Title, 0, step.SizeBytes);
                try
                {
                    ct.ThrowIfCancellationRequested();
                    if (requiresInternet) RequireCurrentInternetEpoch(request, step.Id);
                    stepTimeout.Token.ThrowIfCancellationRequested();
                    if (repairInstalledPinnedCheckpoint && step.State == MediaSetupStepState.Pending)
                    {
                        // No setup receives a different local publisher selection while verification or
                        // earlier dependencies were in flight. This read never starts setup or discovery.
                        MediaSetupPlan observed = PlanFor(type, discover: true, ct: stepTimeout.Token, observeOnly: true);
                        if (InstalledDiscoveryPin(observed, type) != plannedInstalledPin)
                            throw new MediaSetupException(step.Id,
                                "The reviewed installed checkpoint changed. Remaining setup steps were not started; review setup again.");
                        stepTimeout.Token.ThrowIfCancellationRequested();
                        if (requiresInternet) RequireCurrentInternetEpoch(request, step.Id);
                    }
                    if (request.Discover && step.IsDiscovered
                        && step.Id is MediaSetupPlanner.MusicStepId or MediaSetupPlanner.CutoutModelStepId)
                    {
                        // A prerequisite install may have outlived the reviewed listing.
                        // Reobserve only the passive catalogue; do not refresh or choose a replacement.
                        var snapshot = FixedOfferSnapshotOverride?.Invoke() ?? MediaDiscoveryLive.ReadSnapshot();
                        if (!MediaSetupPlanner.IsCurrentGuidedFixedCheckpointOffer(type, step, snapshot, DateTime.UtcNow))
                            throw new MediaSetupException(step.Id, "The reviewed publisher offer is no longer current. Review setup again; no model download was started.");
                        if (type == "music" && request.ReviewedOfferBuild is { } musicBuild
                            && !MediaSetupPlanner.GuidedMusicOfferFits(snapshot.ReviewedMusic!, CurrentInstalledComfyOfferHardware(musicBuild)))
                            throw GuidedOfferHardwareChanged(step);
                        stepTimeout.Token.ThrowIfCancellationRequested();
                    }
                    if (StepOverride is { } stepOverride) await stepOverride(step, type, stepTimeout.Token);
                    else if (step.Id == MediaSetupPlanner.CutoutRuntimeStepId) await InstallCutoutRuntimeAsync(step, stepTimeout.Token);
                    else if (step.Id == MediaSetupPlanner.CutoutModelStepId) await InstallCutoutModelAsync(step, stepTimeout.Token);
                    else if (step.Id == MediaSetupPlanner.MusicStepId) await InstallMusicModelAsync(step, stepTimeout.Token);
                    else if (step.Id == MediaSetupPlanner.ThreedStepId) await InstallThreedAsync(step, stepTimeout.Token, requiresInternet ? request.InternetEpoch : null);
                    else if (step.Id == MediaSetupPlanner.SpeechStepId) await InstallSpeechAsync(step, stepTimeout.Token, requiresInternet ? request.InternetEpoch : null);
                    else if (step.Id == MediaSetupPlanner.ComfyStepId)
                        await InstallComfyAsync(step, request.ComfyInternetEpoch, stepTimeout.Token, ct);
                    else if (step.Id == MediaSetupPlanner.AssistantStepId) await DownloadAssistantAsync(step, stepTimeout.Token);
                    else if (step.Id == MediaSetupPlanner.CheckpointStepIdFor(type))
                    {
                        if (request.PriorMediaOverride is null)
                            throw new MediaSetupException(step.Id, "The current model selection could not be read. Review setup again.");
                        RequireCurrentGuidedCheckpointOffer(request, step);
                        prepared = await PrepareCheckpointAsync(step, type, stepTimeout.Token);
                    }
                    else if (step.Id == companionsStepId && type == "3d")
                    {
                        await VerifyThreedDepthAsync(step, stepTimeout.Token);
                        verifiedStamp = plan.CompanionInventoryStamp;
                    }
                    else if (step.Id == companionsStepId)
                        (verifiedCheckpoint, verifiedStamp, heldCompanions) = await FetchCompanionsAsync(step, type, verifyOnly,
                            CheckpointName(plan, type), prepared, stepTimeout.Token, observeOnly: request.VerifyOnly);
                    ct.ThrowIfCancellationRequested();
                    if (requiresInternet) RequireCurrentInternetEpoch(request, step.Id);
                }
                catch (OperationCanceledException) when (requiresInternet && !ct.IsCancellationRequested && !IsCurrentInternetEpoch(request))
                {
                    throw new MediaSetupException(step.Id, InternetRevokedMessage);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Not the user: either the step budget ran out or a network request timed out. Say which.
                    throw new MediaSetupException(step.Id, stepTimeout.IsCancellationRequested
                        ? step.Title + " did not finish within " + StepTimeout.TotalHours + " hours."
                        : "A network request timed out while setting up " + step.Title + ". Check the connection and try again; downloads resume.");
                }
            }

            MediaSetupPlan after = PlanFor(type, freshSpeech: true, discover: request.Discover, ct: ct, observeOnly: request.VerifyOnly);
            ct.ThrowIfCancellationRequested();
            if (acquisition is not null) RequireCurrentInternetEpoch(request, acquisition.Id);
            if (prepared is not null)
            {
                if (heldCompanions is null || verifiedStamp is null || verifiedCheckpoint != prepared.Identity.FileName
                    || after.Steps.Any(step => step.Id != prepared.Step.Id && step.Id != companionsStepId
                        && step.State != MediaSetupStepState.Done))
                    throw new MediaSetupException(prepared.Step.Id, "Setup evidence is incomplete. The previous checkpoint was not changed.");
                await ActivatePreparedCheckpointAsync(request, prepared, heldCompanions, verifiedStamp, ct);
                // After the commit, never turn a later polling failure into a claim that selection was unchanged.
                Finish("completed", SetupCompleteMessage(type), null, null, true, verifiedCheckpoint, verifiedStamp,
                    prepared.Step.DiscoveryPin);
                if (prepared.Published)
                    NotifyAfterGuidedCheckpointCommit(() => _downloads.NotifyVerifiedMediaCheckpointInstalled(prepared.Destination));
                return;
            }
            if (type == "3d" && !request.VerifyOnly)
            {
                MediaSetupStep? missingDepth = after.Steps.FirstOrDefault(step => step.Id == companionsStepId
                    && step.State == MediaSetupStepState.Blocked);
                if (missingDepth is not null)
                    Finish("blocked", missingDepth.Detail, null, missingDepth.Id);
                else if (after.Ready)
                    Finish("idle", "Local depth model files are present. Use Verify files to check the model without downloads.", null, null);
                else
                    Finish("failed", "The Image-to-3D runtime packages are still unavailable.", null, MediaSetupPlanner.ThreedStepId);
                return;
            }
            if (type == "music" && after.Ready)
            {
                Finish("idle", MusicFilesPresentMessage, null, null);
                return;
            }
            GuidedMediaDiscoveryPin? afterPin = InstalledDiscoveryPin(after, type);
            if (plannedInstalledPin != afterPin)
            {
                Finish("failed", InventoryChanged().Message, null, MediaSetupPlanner.GuidedCheckpointStepId(type));
                return;
            }
            if (after.Ready && afterPin is not null && !request.VerifyOnly)
            {
                Finish("idle", "Verify the installed checkpoint and its pinned companions without downloading anything.", null, null);
                return;
            }
            bool checkedCompanions = plan.Steps.Any(step => step.Id == companionsStepId);
            bool checkpointMatches = StepOverride is not null
                || (verifiedStamp != null && string.Equals(verifiedStamp, after.CompanionInventoryStamp, StringComparison.Ordinal)
                    && string.Equals(verifiedCheckpoint, CheckpointName(after, type), StringComparison.OrdinalIgnoreCase));
            if (after.Ready && (!checkedCompanions || checkpointMatches))
                Finish("completed", SetupCompleteMessage(type), null, null,
                    checkedCompanions, CheckpointName(after, type), after.CompanionInventoryStamp, afterPin);
            else if (after.Ready)
                Finish("failed", type == "3d" ? "The local depth model files changed during verification. Verify them again."
                    : "The active checkpoint changed during verification. Verify the setup again.", null, companionsStepId);
            else Finish("failed", "Setup finished but something is still missing.",
                string.Join(" ", after.Steps.Where(s => s.State != MediaSetupStepState.Done).Select(s => s.Title + ": " + s.Detail)), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            Finish("cancelled", type == "music" && request.VerifyOnly ? "Local music verification was cancelled."
                : "Media setup was cancelled. Downloads resume where they stopped.", null, null);
        }
        catch (MediaSetupException ex)
        {
            Finish("failed", ex.Message, ex.Message, ex.StepId);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Finish("failed", "Media setup failed: " + ex.Message, ex.Message, null);
        }
        finally
        {
            heldInstalledCheckpoint?.Dispose();
            heldCompanions?.Dispose();
            // Decide under the same lock Start/Cancel use: either hand off to the next queued type (still running),
            // or clear the flag. Nothing can be enqueued between "queue empty" and "not running".
            lock (_gate)
            {
                if (_queuedTypes.Count > 0) StartRunLocked(_queuedTypes.Dequeue());
                else _running = false;
            }
        }
    }

    private GuidedImageVerificationEvidence.Selection? ObserveGuidedImageSelection(GuidedMediaDiscoveryPin pin)
    {
        if (ObserveGuidedImageSelectionOverride is { } observe) return observe(pin);
        try
        {
            return GuidedImageVerificationEvidence.Selection.Observe(pin, MediaCompanionPlanReader.Build("image", observeOnly: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private async Task VerifyGuidedImageSetupAsync(SetupRequest request,
        GuidedImageVerificationEvidence.Selection selected, CancellationToken ct)
    {
        string step = VerificationStepId("image");
        using var watch = new GamingHardOffWatch(GamingHardOffWatch.MarkerActive, ct);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(watch.Token);
        budget.CancelAfter(StepTimeout);
        CancellationToken token = budget.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            Update(step, "Verifying the exact installed Image checkpoint and companions (no downloads).", 0, 0);
            using GuidedImageVerificationEvidence held = await Task.Run(() =>
                VerifyGuidedImageOverride is { } verify ? verify(selected, token)
                    : GuidedImageVerificationEvidence.Verify(Path.Combine(LocalAiPaths.ComfyApp, "models"),
                        selected, LocalDepthPackStorage.VerifyAndHoldWindowsAsset, token), token);
            MediaSetupPlan after = PlanFor("image", discover: request.Discover, ct: token, observeOnly: true);
            GuidedMediaDiscoveryPin pin = selected.Main;
            var current = ObserveGuidedImageSelection(pin);
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (GamingHardOffWatch.MarkerActive())
                    throw new MediaSetupException(step, "Gaming Mode stopped the local Image verification.");
                if (!CanVerifyOnly(after, "image") || InstalledDiscoveryPin(after, "image") != pin
                    || !string.Equals(request.VerificationStamp, after.CompanionInventoryStamp, StringComparison.Ordinal)
                    || held.TrySeal(current, token) is not { } evidence)
                    throw GuidedImageVerificationEvidence.Refused();
                Finish("completed", SetupCompleteMessage("image"), null, null, true, pin.FileName,
                    after.CompanionInventoryStamp, pin, evidence);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MediaSetupException(step, watch.Triggered
                ? "Gaming Mode stopped the local Image verification." : "The local Image verification did not finish in time.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            throw new MediaSetupException(step, GuidedImageVerificationEvidence.Refused().Message);
        }
    }

    private async Task VerifyMusicSetupAsync(SetupRequest request, MediaSetupPlan plan, CancellationToken ct)
    {
        const string step = MediaSetupPlanner.MusicVerificationStepId;
        using var watch = new GamingHardOffWatch(GamingHardOffWatch.MarkerActive, ct);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(watch.Token);
        budget.CancelAfter(StepTimeout);
        try
        {
            budget.Token.ThrowIfCancellationRequested();
            Update(step, "Verifying the local ACE-Step checkpoint (no downloads).", 0, 0);
            string expected = request.VerificationStamp!;
            string verified = MusicVerifyOverride is { } verify
                ? await verify(expected, budget.Token)
                : await MusicService.VerifyInstalledCheckpointAsync(MusicService.CheckpointPath,
                    MusicWorkflow.CheckpointBytes, MusicWorkflow.CheckpointSha256, expected, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            MediaSetupPlan after = PlanFor("music", freshSpeech: true, discover: request.Discover, ct: budget.Token);
            lock (_gate)
            {
                budget.Token.ThrowIfCancellationRequested();
                if (GamingHardOffWatch.MarkerActive())
                    throw new MediaSetupException(step, "Gaming Mode stopped the local music verification.");
                if (!CanVerifyOnly(after, "music")
                    || !string.Equals(expected, verified, StringComparison.Ordinal)
                    || !string.Equals(expected, after.CompanionInventoryStamp, StringComparison.Ordinal))
                    throw new MediaSetupException(step, "The local music checkpoint changed during verification. Verify it again.");
                Finish("completed", MusicVerifiedMessage, null, null, true, CheckpointName(plan, "music"), verified);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MediaSetupException(step, watch.Triggered
                ? "Gaming Mode stopped the local music verification."
                : "The local music verification did not finish in time.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new MediaSetupException(step, "The installed ACE-Step checkpoint could not be verified: " + ex.Message);
        }
    }

    private async Task InstallMusicModelAsync(MediaSetupStep step, CancellationToken ct)
    {
        string? repositoryPath = step.IsDiscovered
            ? MusicDiscoveryOffer.ReviewedStepPath(step) : MusicWorkflow.RepositoryPath;
        if (repositoryPath is null)
            throw new MediaSetupException(step.Id, "The reviewed music checkpoint offer is no longer valid.");
        string source = Path.Combine(ModelDownloadService.ModelsDirectory, MusicWorkflow.CheckpointFileName);
        string destination = MusicService.CheckpointPath;
        try
        {
            if (await MediaCheckpointPlacement.IsVerifiedFilePresentAsync(destination, MusicWorkflow.CheckpointBytes, MusicWorkflow.CheckpointSha256, ct)) return;
            if (!await MediaCheckpointPlacement.IsVerifiedFilePresentAsync(source, MusicWorkflow.CheckpointBytes, MusicWorkflow.CheckpointSha256, ct))
            {
                var item = new MediaCompanionItem
                {
                    Role = "music", Folder = "checkpoints", FileName = MusicWorkflow.CheckpointFileName, Fetchable = true,
                    Repository = step.IsDiscovered ? step.RepoId : MusicWorkflow.Repository,
                    RepositoryPath = repositoryPath,
                    Revision = step.IsDiscovered ? step.Revision : MusicWorkflow.Revision,
                    PinnedSizeBytes = MusicWorkflow.CheckpointBytes, Sha256 = MusicWorkflow.CheckpointSha256
                };
                ModelDownloadStatus job = await _downloads.CreateCompanionDownloadAsync(item, ct, deferGuidedMediaPlacement: true);
                await WaitForDownloadsAsync(step, new List<string> { job.Id }, ct);
            }
            await MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(source, destination, MusicWorkflow.CheckpointBytes, MusicWorkflow.CheckpointSha256, ct);
        }
        catch (IOException ex) { throw new MediaSetupException(step.Id, step.Title + " could not be installed: " + ex.Message); }
    }

    private async Task InstallCutoutRuntimeAsync(MediaSetupStep step, CancellationToken ct)
    {
        if (_cutout is null) throw new MediaSetupException(step.Id, "Background removal is not available in this build.");
        Update(step.Id, "Installing the background removal engine (onnxruntime, Pillow, NumPy); this takes a few minutes.", 0, 0);
        try { await _cutout.InstallRuntimeAsync(ct); }
        catch (InvalidOperationException ex) { throw new MediaSetupException(step.Id, "The background removal engine could not be installed: " + ex.Message); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            throw new MediaSetupException(step.Id, "The background removal engine could not be installed: " + ex.Message);
        }
    }

    private async Task InstallCutoutModelAsync(MediaSetupStep step, CancellationToken ct)
    {
        if (_cutout is null) throw new MediaSetupException(step.Id, "Background removal is not available in this build.");
        var progress = new Progress<(long Done, long Total)>(p => Update(step.Id, "Downloading " + step.Title + ".", p.Done, p.Total));
        Uri? reviewedSource = null;
        if (step.IsDiscovered)
        {
            if (!CutoutDiscoveryOffer.IsSupportedSource(step.RepoId, step.Revision, CutoutModel.RepositoryPath,
                step.SizeBytes, step.Sha256, step.License)
                || step.FileName != CutoutModel.FileName || step.FamilyId != CutoutDiscoveryOffer.Family
                || step.DownloadUrl != ModelDiscoveryIdentity.PinnedUrl(step.RepoId!, step.Revision!, CutoutModel.RepositoryPath))
                throw new MediaSetupException(step.Id, "The reviewed background-removal offer is no longer valid.");
            reviewedSource = new Uri(step.DownloadUrl!);
        }
        try { await _cutout.DownloadModelAsync(progress, ct, reviewedSource); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or HttpRequestException or TimeoutException)
        {
            throw new MediaSetupException(step.Id, step.Title + " could not be downloaded: " + ex.Message);
        }
    }

    private async Task VerifyThreedDepthAsync(MediaSetupStep step, CancellationToken ct)
    {
        if (GamingHardOffWatch.MarkerActive())
            throw new MediaSetupException(step.Id, "Exit Gaming Mode before verifying the local depth model.");
        bool verified = ThreedVerifyOverride is { } verify ? await verify(ct)
            : _threed is { } threed && await threed.VerifyDepthInputsAsync(ct);
        if (!verified) throw new MediaSetupException(step.Id, ThreedService.DepthCacheUnavailableMessage);
    }

    private async Task InstallThreedAsync(MediaSetupStep step, CancellationToken ct, CancellationToken? expectedEpoch)
    {
        if (_threed is null) throw new MediaSetupException(step.Id, "The 3D engine is not available in this build.");
        Update(step.Id, "Installing the image-to-3D engine (PyTorch and mesh tools); this takes several minutes.", 0, 0);
        try { await _threed.InstallEngineAsync(ct, expectedEpoch); }
        catch (InvalidOperationException ex) { throw new MediaSetupException(step.Id, "The 3D engine could not be installed: " + ex.Message); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            throw new MediaSetupException(step.Id, "The 3D engine could not be installed: " + ex.Message);
        }
    }

    private async Task InstallSpeechAsync(MediaSetupStep step, CancellationToken ct, CancellationToken? expectedEpoch)
    {
        if (_speech is null) throw new MediaSetupException(step.Id, "The speech engine is not available in this build.");
        Update(step.Id, "Installing the speech engine (PyTorch and speech packages); this takes several minutes.", 0, 0);
        try { await _speech.InstallEngineAsync(ct, expectedEpoch); }
        catch (InvalidOperationException ex) { throw new MediaSetupException(step.Id, "The speech engine could not be installed: " + ex.Message); }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or TimeoutException)
        {
            throw new MediaSetupException(step.Id, "The speech engine could not be installed: " + ex.Message);
        }
    }

    internal sealed record ComfyInstallHooks(
        Func<RuntimeDependencyInternetAdmission, CancellationToken, Task<List<RuntimeBuildOption>>> List,
        Func<RuntimeInstallRequest, RuntimeDependencyInternetAdmission, RuntimeInstallStatus> Create,
        Func<string, RuntimeInstallStatus?> Get,
        Func<string, bool> Cancel,
        Func<CancellationToken, Task> Delay);
    internal ComfyInstallHooks? ComfyInstallOverride { get; init; }

    private async Task InstallComfyAsync(MediaSetupStep step, CancellationToken expectedEpoch,
        CancellationToken stepToken, CancellationToken caller)
    {
        void RefuseWhileGaming()
        {
            if (GamingHardOffWatch.MarkerActive())
                throw new MediaSetupException(step.Id, "ComfyUI setup is unavailable while Gaming Mode is active.");
        }
        stepToken.ThrowIfCancellationRequested();
        RefuseWhileGaming();
        RuntimeDependencyInternetAdmission admission = RuntimeDependencyInternetAdmission.Capture(_internet, expectedEpoch)
            ?? throw new MediaSetupException(step.Id, InternetRevokedMessage);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stepToken, admission.Epoch);
        CancellationToken ct = linked.Token;
        ComfyInstallHooks hooks = ComfyInstallOverride ?? new(
            (permission, token) => _runtime.ListAvailableAsync("media-comfyui", null, token, permission),
            _runtime.CreateGuidedComfyInstallWithAdmission, _runtime.GetJob, _runtime.CancelJob,
            token => Task.Delay(1500, token));
        string? ownedJob = null;
        try
        {
            List<RuntimeBuildOption> available = await hooks.List(admission, ct).ConfigureAwait(false);
            RuntimeBuildOption? pick = ComfyBuildCatalog.PickGuidedOption(available);
            ct.ThrowIfCancellationRequested();
            if (!admission.IsCurrent) throw new MediaSetupException(step.Id, InternetRevokedMessage);
            RefuseWhileGaming();
            if (pick is null) throw new MediaSetupException(step.Id,
                "No compatible ComfyUI build could be selected automatically. Choose a compatible build or locate an existing runtime in Runtime Manager.");
            RuntimeInstallStatus job = hooks.Create(new RuntimeInstallRequest
            {
                Backend = "media-comfyui", Tag = pick.Tag, Variant = pick.Variant
            }, admission);
            ownedJob = job.Id;
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                RuntimeInstallStatus? now = hooks.Get(ownedJob);
                if (now is null || !string.Equals(now.Id, ownedJob, StringComparison.Ordinal))
                    throw new MediaSetupException(step.Id, "The ComfyUI install job could not be confirmed.");
                Update(step.Id, "Installing ComfyUI (" + now.Stage + ").", now.BytesDownloaded, now.TotalBytes);
                if (now.Stage == "completed") return;
                if (now.Stage == RuntimeInstallJobStore.InterruptedStage)
                    throw new MediaSetupException(step.Id, "The ComfyUI install is interrupted. Check Runtime Manager and resume it explicitly if needed.");
                if (now.Stage is "failed" or "cancelled")
                    throw new MediaSetupException(step.Id, "ComfyUI could not be installed: " + (now.Error ?? now.Stage));
                await hooks.Delay(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (caller.IsCancellationRequested || admission.IsCurrent)
        {
            // An explicit stop or timeout applies only to the exact child this
            // call queued, not to an install observed in another session.
            if (ownedJob is not null) hooks.Cancel(ownedJob);
            throw;
        }
        catch (OperationCanceledException) when (!admission.IsCurrent)
        {
            // The child owns its original enable period and its own cleanup. Do
            // not convert a recoverable permission interruption to user cancel.
            throw new MediaSetupException(step.Id, InternetRevokedMessage);
        }
    }

    private async Task DownloadAssistantAsync(MediaSetupStep step, CancellationToken ct)
    {
        // The runtime only looks for the standard assistant leaf. A quantization
        // alone can match a different file or become ambiguous when the repo grows.
        string setName = Path.GetFileNameWithoutExtension(LocalAiPaths.StandardAssistantFileName);
        ModelDownloadPlan plan = await _downloads.PlanModelDownloadAsync(step.RepoId!, "Q4_K_M", ct,
            setName: setName, partCount: 1);
        IReadOnlyList<RecommendedModelPublisherFile> reviewedFiles = RequireAssistantPublisherPins(plan);
        IReadOnlyList<ModelDownloadStatus> jobs = await _downloads.StartModelDownloadPlanAsync(
            step.RepoId!, "Q4_K_M", null, ct, setName: setName, expectedRevision: plan.Revision,
            directory: plan.Directory, partCount: 1, expectedPublisherFiles: reviewedFiles);
        // The plan start may reuse jobs admitted by another caller. This setup may stop
        // observing those jobs, but does not own their transfer lifecycle.
        await WaitForDownloadsAsync(step, jobs.Select(j => j.Id).ToList(), ct, ownsJobs: false);
    }

    internal static IReadOnlyList<RecommendedModelPublisherFile> RequireAssistantPublisherPins(ModelDownloadPlan plan)
    {
        if (!plan.Complete || plan.PartCount != 1 || plan.Parts.Count != 1
            || !string.Equals(plan.Parts[0].FileName, LocalAiPaths.StandardAssistantFileName, StringComparison.Ordinal))
            throw new InvalidDataException("The guided prompt assistant requires its exact standalone GGUF file.");

        // Preserve the planner's existing matched-projector behavior, but never silently add or
        // change it on replan. Supplying these pins also requires the immutable publisher-tree check.
        IEnumerable<ModelDownloadPlanFile> files = plan.Projector is { } projector
            ? plan.Parts.Append(projector) : plan.Parts;
        var pins = new List<RecommendedModelPublisherFile>(2);
        foreach (var file in files)
        {
            string? digest = ModelDiscoveryIdentity.NormalizeSha256(file.Sha256);
            if (!ModelDiscoveryIdentity.IsSafeRepoFilePath(file.RepoFilePath) || file.SizeBytes <= 0 || digest is null)
                throw new InvalidDataException("Every guided prompt assistant file requires an exact publisher size and SHA-256.");
            pins.Add(new() { Path = file.RepoFilePath, SizeBytes = file.SizeBytes, Sha256 = digest });
        }
        return pins;
    }

    private sealed record PreparedGuidedCheckpoint(MediaSetupStep Step, GuidedMediaCheckpointIdentity Identity,
        MediaFamilyDetection VerifiedDetection, string ExpectedFolder, string OtherFolder, string Destination, bool Published);

    private async Task<PreparedGuidedCheckpoint> PrepareCheckpointAsync(MediaSetupStep step, string type, CancellationToken ct)
    {
        if (step.Sha256 is null) throw new MediaSetupException(step.Id, step.Title + " has no pinned checksum, so it is not downloaded.");
        try
        {
            GuidedMediaCheckpointIdentity reviewed = GuidedMediaCheckpointIdentity.Require(
                step.RegistryFamilyId, step.FileName, type, MediaCompanionRegistry.Shipped);
            string source = Path.Combine(ModelDownloadService.ModelsDirectory, reviewed.FileName);
            string expectedFolder = LocalAiPaths.MainModelFolderPath(reviewed.Folder);
            string otherFolder = reviewed.Folder == "checkpoints" ? LocalAiPaths.DiffusionModelsPath : LocalAiPaths.CheckpointsPath;
            string destination = Path.Combine(expectedFolder, reviewed.FileName);
            reviewed.RequireUnambiguousLoaderPaths(expectedFolder, otherFolder, requireExisting: false);

            MediaFamilyDetection? verifiedDetection = null;
            void ObservePinnedHeader(Stream input) => verifiedDetection = reviewed.ReadRequiredHeader(input);
            await using FileStream? installed = await MediaCheckpointPlacement.OpenVerifiedFileAsync(
                destination, step.SizeBytes, step.Sha256, ct, ObservePinnedHeader);
            if (installed is not null) return Prepared(Published: false);

            if (!File.Exists(source))
            {
                ModelDownloadStatus job = await _downloads.CreateMediaCheckpointDownloadAsync(new ModelDownloadRequest
                {
                    RepoId = step.RepoId!, Revision = step.Revision, FileName = reviewed.FileName, DownloadUrl = step.DownloadUrl!,
                    SizeBytes = step.SizeBytes, MediaCheckpointType = type
                }, step.Sha256, ct);
                await WaitForDownloadsAsync(step, new List<string> { job.Id }, ct);
            }
            // Validate the private copy's exact bytes and loader before any final-name publication.
            reviewed.RequireUnambiguousLoaderPaths(expectedFolder, otherFolder, requireExisting: false);
            await MediaCheckpointPlacement.CopyVerifiedIntoPlaceAsync(
                source, destination, step.SizeBytes, step.Sha256, ct, ObservePinnedHeader);
            return Prepared(Published: true);

            PreparedGuidedCheckpoint Prepared(bool Published) =>
                new(step, reviewed, verifiedDetection ?? throw new InvalidDataException("No reviewed model header was verified."),
                    expectedFolder, otherFolder, destination, Published);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        { throw new MediaSetupException(step.Id, step.Title + " could not be installed: " + ex.Message); }
    }

    private MediaCompanionPlan ReadGuidedCompanionPlan(PreparedGuidedCheckpoint prepared, string type)
    {
        prepared.Identity.RequireUnambiguousLoaderPaths(prepared.ExpectedFolder, prepared.OtherFolder, requireExisting: true);
        MediaCompanionPlan plan = MediaCompanionPlanReader.BuildForDetection(type,
            prepared.Identity.FileName, prepared.VerifiedDetection);
        if (plan.FamilyId != prepared.Identity.FamilyId || plan.Support != "supported")
            throw new MediaSetupException(prepared.Step.Id, "The reviewed checkpoint family changed. The previous checkpoint was not changed.");
        return plan;
    }

    private void RequireCurrentGuidedCheckpointOffer(SetupRequest request, MediaSetupStep step)
    {
        if (!request.Discover || !step.IsDiscovered) return;
        // Passive local catalogue read only. The existing internet epoch, byte/companion
        // checks, Gaming fence and settings CAS remain separate requirements.
        MediaDiscoveryLive.Snapshot snapshot = MediaDiscoveryLive.ReadSnapshot();
        DateTime now = DateTime.UtcNow;
        var review = MediaDiscoveryLive.IsCurrentDiscovery(snapshot.Status, now)
            ? MediaSetupPlanner.ReviewGuidedCheckpointOffer(snapshot.CatalogueForGuidedSetup(now), snapshot.Status.LastSuccess,
                step, request.Type, request.ReviewedOfferBuild is { } build
                    ? CurrentInstalledComfyOfferHardware(build) : MediaCatalogueLive.DetectHardware().Hardware,
                request.RequiresCudaBootstrap)
            : MediaSetupPlanner.GuidedOfferReview.NotCurrent;
        if (review == MediaSetupPlanner.GuidedOfferReview.HardwareNotAdmitted)
            throw GuidedOfferHardwareChanged(step);
        if (review != MediaSetupPlanner.GuidedOfferReview.Ready)
            throw new MediaSetupException(step.Id, "The reviewed publisher offer is no longer current. Review setup again; the previous checkpoint was not changed.");
    }

    private static MediaSetupException GuidedOfferHardwareChanged(MediaSetupStep step) => new(step.Id,
        "The installed runtime or detected hardware no longer confirms estimated fit for the reviewed model. Review setup again; the previous checkpoint was not changed.");

    private async Task ActivatePreparedCheckpointAsync(SetupRequest request, PreparedGuidedCheckpoint prepared,
        MediaCompanionActivationLease heldCompanions, string verifiedStamp,
        CancellationToken ct)
    {
        MediaSetupStep step = prepared.Step;
        var reviewed = prepared.Identity;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct,
            RequiresInternetEpoch(request, step) ? request.InternetEpoch : CancellationToken.None);
        budget.CancelAfter(StepTimeout);
        try
        {
            await using FileStream? installed = await MediaCheckpointPlacement.OpenVerifiedFileAsync(
                prepared.Destination, step.SizeBytes, step.Sha256!, budget.Token, reviewed.RequireHeader);
            if (installed is null || ReadGuidedCompanionPlan(prepared, request.Type) is not { Missing.Count: 0 } observed
                || !heldCompanions.Matches(observed)
                || !string.Equals(CompanionInventoryStamp(observed), verifiedStamp, StringComparison.Ordinal)
                || !CandidateLaunchScope.SamePath(LocalAiPaths.MainModelPath(reviewed.FileName), prepared.Destination))
                throw new MediaSetupException(step.Id, "The reviewed model or companion inventory changed. The previous checkpoint was not changed.");
            RequireCurrentGuidedCheckpointOffer(request, step);
            if (RequiresInternetEpoch(request, step)) RequireCurrentInternetEpoch(request, step.Id);
            if (GamingHardOffWatch.MarkerActive())
                throw new MediaSetupException(step.Id, "Gaming Mode started before setup completed. The previous checkpoint was not changed.");
            budget.Token.ThrowIfCancellationRequested();
            if (!LocalAiPaths.TryCommitGuidedMediaOverride(request.Type, reviewed.FileName, request.PriorMediaOverride!, budget.Token))
                throw new MediaSetupException(step.Id, "The saved model selection changed or could not be read. Your current checkpoint choice was kept.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new MediaSetupException(step.Id, RequiresInternetEpoch(request, step) && !IsCurrentInternetEpoch(request)
                ? InternetRevokedMessage : "Final setup verification expired. The previous checkpoint was not changed.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new MediaSetupException(step.Id, "The reviewed checkpoint could not be verified and selected.");
        }
    }

    internal static void NotifyAfterGuidedCheckpointCommit(Action notify)
    {
        // The existing callback may itself handle a failure by calling a Trace listener.
        // Neither the callback nor diagnostics may retroactively fail the committed selection.
        try { notify(); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    private async Task<(string Checkpoint, string? Stamp, MediaCompanionActivationLease? Lease)> FetchCompanionsAsync(MediaSetupStep step, string type, bool verifyOnly,
        string? expectedCheckpoint, PreparedGuidedCheckpoint? prepared, CancellationToken ct, bool observeOnly)
    {
        string modelsRoot = Path.Combine(LocalAiPaths.ComfyApp, "models");
        var fetcher = new MediaCompanionFetcher(_downloads, modelsRoot);
        MediaCompanionPlan plan = prepared is null ? MediaCompanionPlanReader.Build(type, observeOnly) : ReadGuidedCompanionPlan(prepared, type);
        if (!MediaSetupFacts.MatchesCheckpoint(plan.MainFileName, expectedCheckpoint))
            throw new MediaSetupException(step.Id, "The active checkpoint changed. Review setup again; no companion download was started.");
        if (plan.Support != "supported")
            throw new MediaSetupException(step.Id, "The installed " + type + " model is not a family PaRuX can run: " + (plan.Reason ?? plan.Support) + ".");
        var request = new MediaCompanionFetchRequest { Type = type, PlanHash = plan.PlanHash, Consent = true };
        if (verifyOnly && plan.Missing.Count != 0)
            throw new MediaSetupException(step.Id, "Installed companion files changed since planning. Review setup again.");
        if (plan.Missing.Count == 0)
            return await VerifyCompanionPassAsync(step, fetcher, plan, plan.MainFileName, prepared is not null ? modelsRoot : null, ct);
        DateTime startedUtc = DateTime.UtcNow;
        using var progressStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task progress = Task.Run(async () =>
        {
            // The fetch call blocks until every file is done, so report progress from the download jobs it created.
            while (!progressStop.IsCancellationRequested)
            {
                var jobs = _downloads.List().Where(j => j.CreatedUtc >= startedUtc.AddSeconds(-1)).ToList();
                Update(step.Id, "Downloading " + step.Title + ".", jobs.Sum(j => j.BytesDownloaded), jobs.Sum(j => j.TotalBytes));
                try { await Task.Delay(1500, progressStop.Token); } catch (OperationCanceledException) { }
            }
        }, CancellationToken.None);
        try
        {
            MediaCompanionFetchResult result = await fetcher.FetchAsync(plan, request, ct);
            if (!result.Ok) throw new MediaSetupException(step.Id, "The model's companion files could not be fetched: " + result.Message);
        }
        finally
        {
            progressStop.Cancel();
            await progress;
        }

        // Existing companions can change while another file downloads. Take a
        // new inventory baseline and recheck all pinned local bytes after transfer.
        MediaCompanionPlan installed = prepared is null ? MediaCompanionPlanReader.Build(type, observeOnly) : ReadGuidedCompanionPlan(prepared, type);
        Update(step.Id, "Verifying: " + step.Title, 0, 0);
        return await VerifyCompanionPassAsync(step, fetcher, installed, plan.MainFileName, prepared is not null ? modelsRoot : null, ct);
    }

    private static async Task<(string Checkpoint, string? Stamp, MediaCompanionActivationLease? Lease)> VerifyCompanionPassAsync(
        MediaSetupStep step, MediaCompanionFetcher fetcher, MediaCompanionPlan plan,
        string expectedCheckpoint, string? guidedModelsRoot, CancellationToken ct)
    {
        if (guidedModelsRoot is not null)
        {
            try
            {
                var guided = await MediaCompanionActivationLease.VerifyForActivationAsync(
                    plan, expectedCheckpoint, guidedModelsRoot, CompanionInventoryStamp, ct);
                return (plan.MainFileName, guided.Stamp, guided.Lease);
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                throw new MediaSetupException(step.Id,
                    "The exact model companion files could not be verified. The previous checkpoint was not changed.");
            }
        }
        (string? stamp, string? failure) = await VerifyCompleteCompanionsAsync(
            fetcher, plan, expectedCheckpoint, CompanionInventoryStamp, ct);
        if (failure != null) throw new MediaSetupException(step.Id, "The model's companion files could not be verified: " + failure);
        return (plan.MainFileName, stamp, null);
    }

    internal static async Task<(string? Stamp, string? Failure)> VerifyCompleteCompanionsAsync(
        MediaCompanionFetcher fetcher, MediaCompanionPlan plan, string expectedCheckpoint,
        Func<MediaCompanionPlan, string?> inventoryStamp, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (plan.Support != "supported" || plan.Missing.Count != 0
            || !string.Equals(plan.MainFileName, expectedCheckpoint, StringComparison.OrdinalIgnoreCase))
            return (null, "The checkpoint or installed companions changed. Review setup again.");
        string? stamp = inventoryStamp(plan);
        if (stamp == null) return (null, "The local companion inventory could not be confirmed.");

        // A complete plan cannot start a transfer. Files that disappeared or
        // failed verification are refused instead of being silently fetched again.
        MediaCompanionFetchResult verified = await fetcher.FetchAsync(plan,
            new MediaCompanionFetchRequest { Type = plan.Type, PlanHash = plan.PlanHash, Consent = true }, ct);
        if (!verified.Ok) return (null, verified.Message);
        if (!string.Equals(stamp, inventoryStamp(plan), StringComparison.Ordinal))
            return (null, "The local companion inventory changed during verification.");
        return (stamp, null);
    }

    private async Task WaitForDownloadsAsync(MediaSetupStep step, IReadOnlyList<string> ids, CancellationToken ct,
        bool ownsJobs = true)
    {
        while (true)
        {
            if (ct.IsCancellationRequested)
            {
                if (ownsJobs)
                    foreach (string id in ids) _downloads.Cancel(id);
                ct.ThrowIfCancellationRequested();
            }
            long done = 0, total = 0;
            bool allDone = true;
            foreach (string id in ids)
            {
                ModelDownloadStatus? job = _downloads.Get(id);
                if (job is null) throw new MediaSetupException(step.Id, "A download job disappeared.");
                if (job.Status is "failed" or "cancelled")
                    throw new MediaSetupException(step.Id, step.Title + " could not be downloaded: " + (job.Error ?? job.Status)
                        + (string.IsNullOrWhiteSpace(job.Remediation) ? string.Empty : " " + job.Remediation));
                done += job.BytesDownloaded;
                total += job.TotalBytes;
                if (job.Status != "completed") allDone = false;
            }
            Update(step.Id, "Downloading " + step.Title + ".", done, total);
            if (allDone) return;
            try { await Task.Delay(1500, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (ownsJobs)
                    foreach (string id in ids) _downloads.Cancel(id);
                throw;
            }
        }
    }

    private void Update(string stepId, string message, long done, long total)
    {
        lock (_gate)
        {
            _last.State = "running";
            _last.CurrentStepId = stepId;
            _last.Message = message;
            _last.BytesDownloaded = done;
            _last.TotalBytes = total;
        }
    }

    private void Finish(string state, string message, string? error, string? stepId,
        bool checkedCompanions = false, string? checkpoint = null, string? stamp = null,
        GuidedMediaDiscoveryPin? discoveryPin = null, GuidedImageVerificationEvidence.Receipt? imageReceipt = null)
    {
        lock (_gate)
        {
            _last = new MediaSetupStatus { State = state, Message = message, Error = error, CurrentStepId = stepId };
            _latestByType[_lastType] = _last;
            if (checkedCompanions)
                _companionChecks[_lastType] = new(checkpoint, stamp, DateTime.UtcNow, discoveryPin,
                    _lastType == "music" ? Guid.NewGuid() : null, imageReceipt);
        }
    }

    private static MediaSetupStepDto ToDto(MediaSetupStep s) => new()
    {
        Id = s.Id, Title = s.Title, State = s.State.ToString().ToLowerInvariant(), SizeBytes = s.SizeBytes, Detail = s.Detail, DetailNote = s.DetailNote, License = s.License
    };

    private static MediaSetupStatus Clone(MediaSetupStatus s) => new()
    {
        State = s.State, Ready = s.Ready, InventoryReady = s.InventoryReady, CompanionsVerifiedUtc = s.CompanionsVerifiedUtc, CurrentStepId = s.CurrentStepId, Message = s.Message, MessageNote = s.MessageNote, Error = s.Error,
        LocalMusicCheckpointVerificationAvailable = s.LocalMusicCheckpointVerificationAvailable,
        LocalMusicCheckpointVerifiedUtc = s.LocalMusicCheckpointVerifiedUtc,
        LocalMusicCheckpointReviewId = s.LocalMusicCheckpointReviewId,
        BytesDownloaded = s.BytesDownloaded, TotalBytes = s.TotalBytes, Steps = s.Steps.ToList()
    };

    private sealed class MediaSetupException : Exception
    {
        public string StepId { get; }
        public MediaSetupException(string stepId, string message) : base(message) { StepId = stepId; }
    }
}
