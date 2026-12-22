using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PaRuX.Contracts;

namespace PaRuX.Server;

public sealed class MediaJobService
{
    private const int MaximumVideoPromptCharacters = 32_000;
    internal const int MaximumRetainedTerminalJobs = 64;
    // Base64 expands binary data by roughly 4/3. Keeping this many encoded characters bounds the
    // retained terminal-job payload heap to about 96 MiB of raw media, plus at most one newest
    // oversized artifact so a just-finished job never disappears before its caller can fetch it.
    internal const long MaximumRetainedPayloadCharacters = 128L * 1024L * 1024L;
    // Restart recovery: a reattached prompt is polled at this interval for at most the reattach bound, and a
    // recovered output is read only up to the size limit below.
    internal static readonly TimeSpan ReattachPollInterval = TimeSpan.FromMilliseconds(500);
    internal static readonly TimeSpan DefaultReattachBound = TimeSpan.FromMinutes(30);
    // Assumption: 64 MiB bounds recovery memory while still allowing large image outputs; not hardware-validated.
    internal const long MaximumRecoveredImageBytes = 64L * 1024L * 1024L;
    internal const long MaximumRecoveredArtifactBytes = CompletedMediaArtifact.MaximumInlineBytes;

    private sealed class Entry
    {
        public readonly object Gate = new();
        public readonly CancellationTokenSource Cancellation = new();
        public required string Owner { get; init; }
        public required MediaJobStatus Status { get; init; }
        // The job's intent and its ComfyUI client and prompt ids. The ids change only under Gate.
        public required MediaJobRecord Intent { get; init; }
        public OwnedWork? Work;
        public Task<bool>? CancellationDispatch;

    }

    internal const string GamingAdmissionRefusal = "AI paused by Gaming — Return to AI.";
    private readonly Func<bool>? _isGamingActive;
    private readonly Func<CancellationToken>? _captureQueuedGamingEpoch;
    private readonly object _activityGate = new();
    private readonly HashSet<OwnedWork> _activity = new();
    private bool _gamingClosed;

    private sealed class OwnedWork
    {
        public readonly TaskCompletionSource Drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationToken QueuedGamingEpoch { get; init; }
        public volatile bool StopRequested;
        public Entry? EntryToCancel;
        public Task<bool>? GamingCancellation;
        public CancellationTokenSource? RecoveryCancellation;
        public CancellationTokenRegistration RecoveryHostStop;
    }

    private bool AdmissionClosedLocked() => _gamingClosed || _isGamingActive?.Invoke() == true;

    internal bool IsGamingAdmissionClosed
    {
        get { lock (_activityGate) return AdmissionClosedLocked(); }
    }

    private void ReleaseWork(OwnedWork work)
    {
        Task<bool>? cancellation;
        lock (_activityGate)
        {
            cancellation = work.GamingCancellation;
            if (cancellation is null && work.EntryToCancel is { } entry)
            {
                lock (entry.Gate) cancellation = entry.CancellationDispatch;
            }
            if (cancellation is null || cancellation.IsCompleted)
            {
                RemoveWorkLocked(work);
                return;
            }
        }
        _ = ReleaseAfterCancellationAsync(work, cancellation);
    }

    private async Task ReleaseAfterCancellationAsync(OwnedWork work, Task<bool> cancellation)
    {
        await cancellation.ConfigureAwait(false);
        lock (_activityGate) RemoveWorkLocked(work);
    }

    private void RemoveWorkLocked(OwnedWork work)
    {
        work.RecoveryHostStop.Unregister();
        work.RecoveryCancellation?.Dispose();
        _activity.Remove(work);
        work.Drained.TrySetResult();
    }

    private async Task<bool> SignalGamingStopAsync(Entry entry)
    {
        try
        {
            await Task.Run(() => CancelEntry(entry)).ConfigureAwait(false);
            Task<bool>? callbacks;
            lock (entry.Gate) callbacks = entry.CancellationDispatch;
            return callbacks is null || await callbacks.ConfigureAwait(false);
        }
        catch (Exception) { return false; }
    }

    private void RequestRecoveryStop(OwnedWork work)
    {
        lock (_activityGate)
        {
            if (!_activity.Contains(work) || work.RecoveryCancellation is not { } source) return;
            work.StopRequested = true;
            work.GamingCancellation ??= ObserveCancellationAsync(source.CancelAsync());
        }
    }

    internal async Task<bool> StopForGamingAsync(CancellationToken ct, TimeSpan? maxWait = null)
    {
        Task[] workToDrain;
        Task<bool>[] stopSignals;
        lock (_activityGate)
        {
            _gamingClosed = true;
            var pending = new List<Task>(_activity.Count * 2);
            var signals = new List<Task<bool>>();
            foreach (OwnedWork work in _activity)
            {
                work.StopRequested = true;
                pending.Add(work.Drained.Task);
                if (work.EntryToCancel is { } entry)
                {
                    // A cancellation callback or diagnostic persistence must not hold the
                    // admission gate, or extend the caller's bounded wait.
                    work.GamingCancellation ??= SignalGamingStopAsync(entry);
                }
                else if (work.RecoveryCancellation is { } recoverySource)
                    work.GamingCancellation ??= ObserveCancellationAsync(recoverySource.CancelAsync());

                if (work.GamingCancellation is { } signal)
                {
                    pending.Add(signal);
                    signals.Add(signal);
                }
            }
            workToDrain = pending.ToArray();
            stopSignals = signals.ToArray();
        }
        try
        {
            await Task.WhenAll(workToDrain).WaitAsync(maxWait ?? TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return stopSignals.All(signal => signal.Result);
        }
        catch (TimeoutException) { return false; }
    }

    internal bool CanReopenAfterGaming
    {
        get { lock (_activityGate) return !_gamingClosed || _activity.Count == 0; }
    }

    internal bool TryReopenAfterGaming()
    {
        lock (_activityGate)
        {
            if (_gamingClosed && _activity.Count != 0) return false;
            _gamingClosed = false;
            return true;
        }
    }

    private readonly ConcurrentDictionary<string, Entry> _jobs = new();
    private readonly MediaGenerationService _generator;
    private readonly Func<MediaJobRequest, IProgress<(string Stage, int Percent, int? Eta)>?, CancellationToken, Task<MediaAsset>>? _generateOverride;
    private readonly Func<MediaJobRequest, IProgress<(string Stage, int Percent, int? Eta)>?, CancellationToken, Task<MediaGenerationOutcome>>? _generateOutcomeOverride;
    // Null when no job store is configured (tests, and hosts that keep jobs in memory only).
    private readonly MediaJobStore? _store;
    private readonly TimeSpan _reattachPollInterval;
    private readonly TimeSpan _cancelGateWait;
    private readonly Func<string, byte[]>? _recoveredOutputReader;
    private readonly ILogger<MediaJobService>? _logger;
    // ComfyUI (and the GPU it shares with the text model) can only do one generation at a
    // time - a real crash was found via live testing: two jobs created back-to-back ran
    // concurrently (Create fires each via Task.Run with no queueing), and the VRAM contention
    // between one job's diffusion inference and the other's post-completion text-model reload
    // took ComfyUI's own process down entirely (ECONNREFUSED on its port on the next request).
    // This serializes actual generation while still accepting every job immediately - a queued
    // job just waits its turn here instead of racing onto the GPU.
    private readonly SemaphoreSlim _executionGate = new(1, 1);

    public MediaJobService(MediaGenerationService generator) : this(generator, null) { }

    internal MediaJobService(
        MediaGenerationService generator,
        MediaJobStore? store,
        Func<MediaJobRequest, IProgress<(string Stage, int Percent, int? Eta)>?, CancellationToken, Task<MediaAsset>>? generateOverride = null,
        TimeSpan? reattachPollInterval = null,
        Func<string, byte[]>? recoveredOutputReader = null,
        ILogger<MediaJobService>? logger = null,
        Func<MediaJobRequest, IProgress<(string Stage, int Percent, int? Eta)>?, CancellationToken, Task<MediaGenerationOutcome>>? generateOutcomeOverride = null,
        TimeSpan? cancelGateWait = null,
        Func<bool>? isGamingActive = null,
        Func<CancellationToken>? captureQueuedGamingEpoch = null)
    {
        _generator = generator;
        _isGamingActive = isGamingActive;
        _captureQueuedGamingEpoch = captureQueuedGamingEpoch;
        _store = store;
        _generateOverride = generateOverride;
        _generateOutcomeOverride = generateOutcomeOverride;
        _reattachPollInterval = reattachPollInterval ?? ReattachPollInterval;
        _cancelGateWait = cancelGateWait ?? ComfyPromptCancellation.DefaultIdleBound;
        if (_cancelGateWait <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(cancelGateWait), "The cancel gate wait must be positive.");
        _recoveredOutputReader = recoveredOutputReader;
        _logger = logger;
        if (_reattachPollInterval <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(reattachPollInterval), "The reattach poll interval must be positive.");
    }

    internal TimeProvider ReattachTimeProvider { get; init; } = TimeProvider.System;

    internal Func<MediaCheckpointEffective>? VideoStartImageCheckpointOverride { get; init; }

    /// <summary>Set at startup by Character Studio: resolves a character id (or "active") for jobs that ask for a character's look.</summary>
    internal static Func<string, PaRuX.Contracts.CharacterProfile?>? CharacterLookup { get; set; }

    public MediaJobStatus Create(MediaJobRequest request, string owner = "desktop") =>
        Create(request, owner, isOrdinaryLocalDesktopJob: false);

    internal MediaJobStatus Create(MediaJobRequest request, string owner, bool isOrdinaryLocalDesktopJob)
    {
        // Capture the Core epoch before the job gate (the runtime's token
        // getter takes its own gate). A later Return to AI cannot revive it.
        var work = new OwnedWork { QueuedGamingEpoch = _captureQueuedGamingEpoch?.Invoke() ?? default };
        lock (_activityGate)
        {
            if (work.QueuedGamingEpoch.IsCancellationRequested || AdmissionClosedLocked())
                throw new InvalidDataException(GamingAdmissionRefusal);
            _activity.Add(work);
        }
        bool transferred = false;
        try { return CreateOwned(request, owner, work, ref transferred, isOrdinaryLocalDesktopJob); }
        finally { if (!transferred) ReleaseWork(work); }
    }

    private MediaJobStatus CreateOwned(MediaJobRequest request, string owner, OwnedWork work, ref bool transferred,
        bool isOrdinaryLocalDesktopJob)
    {
        string type = request.Type.Trim().ToLowerInvariant();
        if (type is not ("image" or "video" or "edit" or "img2img" or "inpaint" or "upscale" or "custom" or "imported"))
            throw new InvalidDataException("Media type must be image, video, edit, img2img, inpaint, upscale, custom, or imported.");
        if (type is not ("upscale" or "custom" or "imported") && string.IsNullOrWhiteSpace(request.Prompt))
            throw new InvalidDataException("A media prompt is required.");
        MediaNegativePrompt.ValidateRequest(request, type);
        if (type == "video" && (request.Prompt?.Trim().Length ?? 0) > MaximumVideoPromptCharacters)
            throw new InvalidDataException("A video prompt cannot exceed 32000 characters.");
        if ((type == "edit" || type == "img2img" || type == "inpaint" || type == "upscale") && string.IsNullOrWhiteSpace(request.SourceImageBase64))
            throw new InvalidDataException(type + " requires sourceImageBase64.");
        if (type == "image" && !string.IsNullOrWhiteSpace(request.CharacterId))
            CharacterStudio.CharacterBindingPolicy.Apply(request, CharacterLookup?.Invoke(request.CharacterId.Trim()));
        bool hasVideoStartImage = type == "video" && !string.IsNullOrWhiteSpace(request.SourceImageBase64);
        string? initialVideoLane = hasVideoStartImage ? MediaContentLaneStore.Get() : null;
        MediaCheckpointEffective? selected = MediaJobModelSelection.Resolve(type, request.MediaModelId);
        // The mask pair and the LoRA stack are checked now, so a bad request fails here and not on the GPU queue.
        MediaInpaintMask.Admission? inpaintReference = type == "inpaint"
            ? new(MediaInpaintMask.PreparedInput.FromRequest(request.SourceImageBase64, request.MaskImageBase64, CancellationToken.None))
            : null;
        if (request.Loras is { Count: > 0 })
        {
            if (type is not ("image" or "inpaint"))
                throw new InvalidDataException("LoRAs can only be used with image and inpaint jobs.");
            if (type == "image") MediaLoraStack.ResolveOrRefuse(selected ?? MediaCheckpointResolution.Resolve("image"), request.Loras);
            else if (MediaLoraStack.Validate(request.Loras, LoraLibrary.List(), null, null) is { Ok: false } bad)
                throw new InvalidDataException(bad.Reason); // structure only: the family is checked against the Z-Image model when the job runs
        }
        if (type is "custom" or "imported" && string.IsNullOrWhiteSpace(request.CustomWorkflowId))
            throw new InvalidDataException(type + " requires customWorkflowId.");
        // A start image belongs to the actual fitted graph, not the requested dimensions.
        // Keep only the identity of this bounded input while the job waits for execution.
        StoryClipBinding? storyBinding = StoryClipProvenance.Admit(request, owner, type);
        StoryCoreClip? storyClip = null;
        VideoStartImageAdmission? videoReference = null;
        if (hasVideoStartImage)
        {
            byte[] startImage = MediaStartImageValidator.DecodePayload(request.SourceImageBase64);
            using var routing = MediaRoutingContext.Begin(request.Prompt);
            try
            {
                MediaCheckpointEffective checkpoint = VideoFamilyContracts.RequireStartImageCheckpoint(selected
                    ?? (VideoStartImageCheckpointOverride ?? (() => MediaCheckpointResolution.ResolveForJob("video")))());
                VideoFamilyContract family = VideoFamilyContracts.For(checkpoint);
                VideoRenderPlan plan = family.PlanJob(
                    MediaGenerationService.NormalizeDimension(request.Width, 1280),
                    MediaGenerationService.NormalizeDimension(request.Height, 720),
                    MediaGenerationService.NormalizeDuration(request.DurationSeconds),
                    MediaGenerationService.NormalizeVideoFps(request.Fps), hasStartImage: true);
                QueuedVideoRouteObservation route = QueuedVideoRouteObservation.Observe(checkpoint, family, plan);
                if (route.Lane != initialVideoLane)
                    throw new InvalidDataException("The media lane changed during review. Review the start image and try again.");
                videoReference = VideoStartImageAdmission.Capture(family, plan, startImage, route);
            }
            catch (MediaRoutingRefusedException ex) { throw new InvalidDataException(ex.Message, ex); }
            if (storyBinding != null)
                storyClip = new StoryCoreClip(storyBinding, videoReference.Sha256, null, request.StoryClipPreferStreaming,
                    StoryClipProvenance.OutputShapeReviewVersionFor(videoReference.Route),
                    StoryClipProvenance.OutputShapeReviewVersionFor(videoReference.Route) == 0 ? 0 : StoryVideoContinuitySource.Version);
        }

        // Resolve with the same prompt-aware routing as the generator. Check
        // before admission, then again at actual submission if settings changed.
        if (MediaNegativePrompt.Normalize(request.NegativePrompt) != null)
        {
            using var routing = MediaRoutingContext.Begin(request.Prompt);
            try { MediaNegativePrompt.ValidateForImage(selected ?? MediaCheckpointResolution.ResolveForJob("image"), request.NegativePrompt); }
            catch (MediaRoutingRefusedException ex) { throw new InvalidDataException(ex.Message, ex); }
        }

        DateTime now = DateTime.UtcNow;
        string id = Guid.NewGuid().ToString("N");
        var entry = new Entry
        {
            Owner = owner,
            Status = new MediaJobStatus
            {
                Id = id, Type = type,
                CreatedUtc = now, UpdatedUtc = now
            },
            Intent = IntentOf(id, owner, type, request, now, storyClip, videoReference?.Route),
            Work = work
        };
        lock (_activityGate)
        {
            if (work.StopRequested || work.QueuedGamingEpoch.IsCancellationRequested || AdmissionClosedLocked())
                throw new InvalidDataException(GamingAdmissionRefusal);
            work.EntryToCancel = entry;
            _jobs[id] = entry;
        }
        PruneTerminalEntries();
        Persist();
        bool standardDesktopTextVideo = isOrdinaryLocalDesktopJob && owner == "desktop" && type == "video"
            && !hasVideoStartImage && request.StoryClip is null && !request.StoryClipPreferStreaming
            && MediaContentLaneStore.Get() == MediaContentLanes.Standard;
        _ = RunOwnedAsync(work, () => RunAsync(entry, request, videoReference, inpaintReference, standardDesktopTextVideo));
        transferred = true;
        return Snapshot(entry, includePayload: true);
    }

    // PaRuX is single-user: every paired device belongs to the same person as the
    // desktop, so the job queue is shared rather than partitioned per client. Owner
    // is still recorded on each entry (useful for diagnostics/attribution later),
    // it just no longer gates visibility or cancellation.
    //
    // IMPORTANT: list/poll surfaces intentionally omit Base64Data. Android polls this endpoint every
    // three seconds and a completed video can be tens of megabytes; returning every historical
    // payload on every poll made bandwidth, JSON allocations and managed heap grow with history.
    // Callers that need the actual asset use Get(id) or /api/v1/media/{id} on demand.
    public IReadOnlyList<MediaJobStatus> List(bool metadataOnly = false) => _jobs.Values
        .Select(entry => Snapshot(entry, includePayload: false))
        .Select(snapshot => metadataOnly ? MetadataStatus(snapshot) : snapshot)
        .OrderByDescending(x => x.CreatedUtc)
        .ToList();

    public MediaJobStatus? Get(string id) =>
        _jobs.TryGetValue(id, out Entry? entry) ? Snapshot(entry, includePayload: true) : null;

    /// <summary>Lightweight, path-free status for clients that poll a single job.</summary>
    public MediaJobStatus? GetMetadata(string id) =>
        _jobs.TryGetValue(id, out Entry? entry) ? MetadataStatus(Snapshot(entry, includePayload: false)) : null;

    private List<(StoryClipCheckItem Expected, StoryCoreOutput Output, StorySubmittedVideoRoute? Route)>? SelectStoryClipOutputs(
        StoryClipCheckRequest request, CancellationToken ct, bool requireStandardRoute = false)
    {
        if (!StoryClipProvenance.ValidRequest(request) || _store == null
            || (requireStandardRoute && MediaContentLaneStore.Get() != MediaContentLanes.Standard)) return null;
        var persisted = new Dictionary<string, MediaJobRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (MediaJobRecord record in _store.Load())
        {
            if (record.StoryClip != null && !persisted.TryAdd(record.Id, record)) return null;
        }
        var selected = new List<(StoryClipCheckItem Expected, StoryCoreOutput Output, StorySubmittedVideoRoute? Route)>();
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        long total = 0;
        foreach (StoryClipCheckItem expected in request.Clips)
        {
            ct.ThrowIfCancellationRequested();
            if (!persisted.TryGetValue(expected.JobId, out MediaJobRecord? entry)
                || !StoryClipProvenance.Matches(entry.StoryClip, entry.Owner, entry.Type, entry.Status, request.ScopeId, expected))
                return null;
            StoryCoreOutput witness = entry.StoryClip!.Output!;
            if (witness.SizeBytes < 12 || witness.SizeBytes > StoryClipProvenance.MaximumBytes - total || !paths.Add(witness.Path))
                return null;
            total += witness.SizeBytes;
            StorySubmittedVideoRoute? route = requireStandardRoute || request is { IncludeSubmittedVideoRoute: true, Clips.Count: 1 }
                ? ReadSubmittedStoryVideoRoute(entry) : null;
            if (requireStandardRoute
                && (entry.VideoStartImageRoute is not { Lane: MediaContentLanes.Standard, RuntimeBuild: { } build }
                    || build.Tag == "legacy" || build.Variant == "legacy" || route is null)) return null;
            selected.Add((expected, witness, route));
        }
        return selected;
    }

    internal static StorySubmittedVideoRoute? ReadSubmittedStoryVideoRoute(MediaJobRecord entry)
    {
        if (!entry.HasSourceImage || entry.VideoStartImageRoute is not { RuntimeBuild: { } build } queued
            || entry.Provenance is not { EngineFamily: "ComfyUI", Locality: "local", VideoCheckpointsObserved: true,
                FailureClass: null, ModelFileName: { } primary } provenance
            || VideoFamilyContracts.ForFamilyId(entry.VideoFamilyId) is not { } family
            || family.StartImageMode == VideoStartImageMode.None || queued.Family != family.FamilyId
            || queued.Capability != ModelCapabilityIds.VideoGenerate || queued.Checkpoint != primary
            || family.SecondaryCheckpoint.HasValue != (provenance.SecondaryModelFileName is not null)
            || entry.VideoClips is not { Count: > 0 and <= MediaJobStore.MaximumVideoClips } clips
            || clips.Any(clip => clip.FrameCount <= 0 || !CanonicalClient(clip.ClientId)
                || !CanonicalId(clip.PromptId) || !entry.ClientIds.Contains(clip.ClientId!, StringComparer.Ordinal)
                || !entry.PromptIds.Contains(clip.PromptId!, StringComparer.Ordinal))
            || clips.Select(clip => clip.ClientId).Distinct(StringComparer.Ordinal).Count() != clips.Count
            || clips.Select(clip => clip.PromptId).Distinct(StringComparer.Ordinal).Count() != clips.Count
            || clips.Count > 1 && (entry.VideoContinuationLoaders is not { } loaders
                || loaders.Primary != primary || loaders.Secondary != provenance.SecondaryModelFileName
                || loaders.LoaderBundleSha256 is not { Length: 64 } bundle || !bundle.All(char.IsAsciiHexDigit)))
            return null;
        var route = new StorySubmittedVideoRoute(primary, provenance.SecondaryModelFileName, build.Tag, build.Variant);
        return route.HasSafeLabels() && provenance.RuntimeIdentityHash == MediaJobProvenanceFactory.Create(
            "ComfyUI", "ComfyUI|" + build.Tag + "|" + build.Variant, null).RuntimeIdentityHash ? route : null;

        static bool CanonicalId(string? value) => Guid.TryParseExact(value, "N", out Guid guid) && guid != Guid.Empty
            || Guid.TryParseExact(value, "D", out guid) && guid != Guid.Empty;
        static bool CanonicalClient(string? value) => value is { Length: 38 }
            && value.StartsWith("parux-", StringComparison.Ordinal) && CanonicalId(value[6..]);
    }

    internal async Task<(FileStream Stream, StoryCoreOutput Witness)?> RecoverStoryClipAsync(
        StoryClipRecoveryRequest request, CancellationToken ct)
    {
        return _store is null ? null : await StoryClipProvenance.RecoverCurrentAsync(
            _store.Load, request, LocalAiPaths.ComfyOutputRoot, ct).ConfigureAwait(false);
    }

    internal async Task<StoryClipCheckResult?> VerifyStoryClipsAsync(StoryClipCheckRequest request, CancellationToken ct,
        string? outputRootOverride = null)
    {
        if (SelectStoryClipOutputs(request, ct) is not { } selected) return null;
        string outputRoot = outputRootOverride ?? LocalAiPaths.ComfyOutputRoot;
        var verified = new List<StoryClipCheckReceipt>(selected.Count);
        foreach (var (expected, witness, route) in selected)
        {
            ct.ThrowIfCancellationRequested();
            if (!await StoryClipProvenance.VerifyAsync(witness, outputRoot, ct).ConfigureAwait(false))
                return null;
            StorySubmittedVideoRoute? currentRoute = null;
            if (request is { IncludeSubmittedVideoRoute: true, Clips.Count: 1 })
            {
                ct.ThrowIfCancellationRequested();
                if (SelectStoryClipOutputs(request, ct) is not { Count: 1 } current
                    || current[0].Expected != expected || current[0].Output != witness) return null;
                if (current[0].Route == route) currentRoute = route;
            }
            verified.Add(new(expected.JobId, expected.RevisionId, witness.SizeBytes, witness.Sha256)
                { SubmittedVideoRoute = currentRoute });
        }
        return new("verified-not-assembled", verified.AsReadOnly());
    }

    // An owner-authorized caller must have an exact durable receipt before this backend runs.
    internal Task<StoryAssemblyOutput?> AssembleStoryClipsAsync(StoryClipCheckRequest request, CancellationToken ct,
        StoryNarrationTrack? narration = null, bool portrait = false, bool fadeJoins = false) =>
        narration?.HoldLastFrame == true || fadeJoins
            ? AssembleReviewedStandardStoryAsync(request, narration, ct, portrait, fadeJoins) :
        SelectStoryClipOutputs(request, ct) is { } selected
            ? AssembleSelectedStoryAsync(selected, ct, narration, portrait, fadeJoins)
            : Task.FromResult<StoryAssemblyOutput?>(null);

    private async Task<StoryAssemblyOutput?> AssembleReviewedStandardStoryAsync(StoryClipCheckRequest request,
        StoryNarrationTrack? narration, CancellationToken ct, bool portrait, bool fadeJoins)
    {
        if (portrait || (fadeJoins && (narration is not null || request.Clips is not { Count: >= 2 })) || SelectStoryClipOutputs(request, ct, requireStandardRoute: true) is not { } exact) return null;
        StoryAssemblyOutput? output = await AssembleSelectedStoryAsync(exact, ct, narration, portrait: false, fadeJoins: fadeJoins).ConfigureAwait(false);
        if (output is null) return null;
        bool current = false;
        try
        {
            ct.ThrowIfCancellationRequested();
            current = SelectStoryClipOutputs(request, ct, requireStandardRoute: true) is { } reviewed && reviewed.SequenceEqual(exact);
            return current ? output : null;
        }
        finally { if (!current) output.Dispose(); }
    }

    private static async Task<StoryAssemblyOutput?> AssembleSelectedStoryAsync(
        List<(StoryClipCheckItem Expected, StoryCoreOutput Output, StorySubmittedVideoRoute? Route)> selected, CancellationToken ct, StoryNarrationTrack? narration, bool portrait, bool fadeJoins = false) =>
        await new StoryClipAssembler().AssembleAsync(selected.Select(item => item.Output).ToArray(), ct, narration, portrait, fadeJoins)
            .ConfigureAwait(false);

    internal static MediaJobStatus MetadataStatus(MediaJobStatus snapshot)
    {
        // Only fixed stage vocabulary; runtime messages may contain paths or
        // private input. Keep diagnostic details in the existing desktop view.
        snapshot.Stage = snapshot.Status switch
        {
            "queued" => "Queued", "running" => "Running", "cancelling" => "Cancelling",
            "completed" => "Completed", "failed" => "Failed", "cancelled" => "Cancelled",
            _ => "Unknown"
        };
        snapshot.Error = null;
        snapshot.ErrorDetail = null;
        snapshot.ErrorCode = null;
        if (snapshot.Asset is { } asset)
        {
            asset.Base64Data = string.Empty;
            asset.FilePath = null;
            asset.FileName = asset.FileName.Replace('\\', '/').Split('/').Last();
        }
        return snapshot;
    }

    public bool Cancel(string id)
    {
        if (!_jobs.TryGetValue(id, out Entry? entry)) return false;
        return CancelEntry(entry);
    }

    private bool CancelEntry(Entry entry)
    {
        lock (entry.Gate)
        {
            if (entry.Status.Status is "completed" or "failed" or "cancelled") return false;
            entry.Status.Status = "cancelling";
            entry.Status.Stage = entry.Intent.ClientIds.Count > 0 || entry.Intent.PromptIds.Count > 0
                ? "Stop pending confirmation"
                : "Cancelling";
            entry.Status.UpdatedUtc = DateTime.UtcNow;
            entry.CancellationDispatch ??= ObserveCancellationAsync(entry.Cancellation.CancelAsync());
        }
        Persist();
        return true;
    }

    private static async Task<bool> ObserveCancellationAsync(Task dispatch)
    {
        try { await dispatch.ConfigureAwait(false); return true; }
        catch (Exception) { return false; }
    }

    public void CancelAllForGaming()
    {
        foreach (Entry entry in _jobs.Values) CancelEntry(entry);
    }

    private Task RunOwnedAsync(OwnedWork work, Func<Task> run) => Task.Run(async () =>
    {
        try { await run().ConfigureAwait(false); }
        finally { ReleaseWork(work); }
    });

    private static void ThrowIfStopped(Entry entry)
    {
        if (entry.Work?.StopRequested == true) throw new OperationCanceledException();
        entry.Cancellation.Token.ThrowIfCancellationRequested();
    }

    private async Task RunAsync(Entry entry, MediaJobRequest request, VideoStartImageAdmission? videoReference,
        MediaInpaintMask.Admission? inpaintReference, bool standardDesktopTextVideo)
    {
        CancellationToken epoch = entry.Work?.QueuedGamingEpoch ?? default;
        using var lifetime = epoch.CanBeCanceled
            ? CancellationTokenSource.CreateLinkedTokenSource(entry.Cancellation.Token, epoch) : null;
        CancellationToken runCt = lifetime?.Token ?? entry.Cancellation.Token;
        void RequireQueuedGeneration()
        {
            ThrowIfStopped(entry);
            runCt.ThrowIfCancellationRequested();
        }

        Update(entry, "queued", "Waiting for another generation to finish", 0, null);
        try
        {
            RequireQueuedGeneration();
            await _executionGate.WaitAsync(runCt);
        }
        catch (OperationCanceledException)
        {
            Update(entry, "cancelled", "Cancelled", 0, null);
            PruneTerminalEntries();
            return;
        }

        string reservationOwner = "media-job:" + entry.Status.Id;
        try
        {
            RequireQueuedGeneration();
            long reservedBytes = MediaVramReservationEstimator.EstimateBytes(request);
            GpuResidencyReservationStore.Set(
                reservationOwner,
                "media",
                reservedBytes,
                entry.Status.Type + " generation",
                ttl: TimeSpan.FromHours(2));

            Update(entry, "running", "Starting local media runtime", 2, null);
            var progress = new Progress<(string Stage, int Percent, int? Eta)>(value =>
                Update(entry, "running", value.Stage, value.Percent, value.Eta));
            // Every ComfyUI submission this job makes is recorded: the client id before its POST, the prompt id after it.
            SetJobObservers(entry);
            MediaGenerationOutcome? outcome = null;
            MediaAsset? asset = null;
            if (_generateOutcomeOverride != null)
                outcome = await _generateOutcomeOverride(request, progress, runCt).ConfigureAwait(false);
            else if (_generateOverride != null)
                asset = await _generateOverride(request, progress, runCt).ConfigureAwait(false);
            else
                outcome = await _generator.GenerateForJobAsync(request, progress, runCt, videoReference,
                    inpaintReference, standardDesktopTextVideo, queuedGamingEpoch: epoch).ConfigureAwait(false);

            RequireQueuedGeneration();
            if (outcome is { Succeeded: false })
            {
                lock (_activityGate)
                lock (entry.Gate)
                {
                    RequireQueuedGeneration();
                    entry.Status.Status = "failed";
                    entry.Status.Stage = "Failed";
                    entry.Status.Error = outcome.FailureMessage;
                    entry.Status.ErrorCode = outcome.ErrorCode;
                    entry.Status.ErrorDetail = outcome.ErrorDetail;
                    entry.Status.Provenance = CloneProvenance(outcome.Provenance);
                    entry.Status.EtaSeconds = null;
                    entry.Status.UpdatedUtc = DateTime.UtcNow;
                }
                Persist();
                return;
            }

            if (outcome != null) asset = outcome.Asset;
            if (asset == null) throw new InvalidOperationException("The media engine returned no result.");
            lock (_activityGate)
            lock (entry.Gate)
            {
                RequireQueuedGeneration();
                entry.Status.Status = "completed";
                entry.Status.Stage = "Completed";
                entry.Status.ProgressPercent = 100;
                entry.Status.EtaSeconds = 0;
                entry.Status.Asset = asset;
                BindStoryOutput(entry, asset);
                entry.Status.Provenance = outcome == null ? null : CloneProvenance(outcome.Provenance);
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            Persist();
        }
        catch (OperationCanceledException ex)
        {
            // Record whether ComfyUI confirmed the stop before the execution and GPU admission leases are released.
            ComfyCancellationException? cancellation = ex as ComfyCancellationException;
            Update(entry, "cancelled", "Cancelled", entry.Status.ProgressPercent, null,
                cancellation == null ? null : StopNotice(cancellation.Report));
        }
        catch (Exception ex)
        {
            lock (_activityGate)
            lock (entry.Gate)
            {
                bool interrupted = entry.Work?.StopRequested == true || epoch.IsCancellationRequested;
                entry.Status.Status = interrupted ? "cancelled" : "failed";
                entry.Status.Stage = interrupted ? "Cancelled" : "Failed";
                entry.Status.Error = interrupted ? null : ex.Message;
                // Carry the typed reason (missing file, node or value) to the client, not just its text.
                entry.Status.ErrorDetail = interrupted ? null : (ex as MediaDependencyException)?.Error;
                entry.Status.EtaSeconds = null;
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            Persist();
        }
        finally
        {
            ClearJobObservers();
            GpuResidencyReservationStore.Release(reservationOwner);
            _executionGate.Release();
            PruneTerminalEntries();
        }
    }

    private void Update(Entry entry, string status, string stage, int percent, int? eta, string? error = null)
    {
        bool changed;
        lock (entry.Gate)
        {
            if (status is "queued" or "running" &&
                (entry.Work?.StopRequested == true || IsTerminal(entry.Status.Status) || entry.Status.Status == "cancelling"))
                return;
            changed = entry.Status.Status != status || entry.Status.Stage != stage;
            entry.Status.Status = status;
            entry.Status.Stage = stage;
            entry.Status.ProgressPercent = Math.Clamp(percent, 0, 100);
            entry.Status.EtaSeconds = eta;
            if (error != null) entry.Status.Error = error;
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
        // Progress ticks only move the percentage, so the job file is written on status and stage changes instead.
        if (changed) Persist();
    }

    private void PruneTerminalEntries()
    {
        // Snapshot first; never hold one entry's lock while mutating the concurrent dictionary.
        List<(string Id, DateTime UpdatedUtc, long PayloadCharacters)> terminal = new();
        foreach ((string id, Entry entry) in _jobs)
        {
            lock (entry.Gate)
            {
                if (!IsTerminal(entry.Status.Status) || entry.Work?.Drained.Task.IsCompleted == false ||
                    entry.CancellationDispatch?.IsCompleted == false) continue;
                terminal.Add((
                    id,
                    entry.Status.UpdatedUtc,
                    StoryClipProvenance.LegacyTerminalCharge(entry.Status.Asset, entry.Intent.StoryClip)));
            }
        }

        HashSet<string> keep = SelectTerminalJobsToKeep(terminal);
        foreach ((string id, _, _) in terminal)
        {
            if (keep.Contains(id)) continue;
            if (_jobs.TryRemove(id, out Entry? removed))
            {
                try { removed.Cancellation.Dispose(); } catch { }
            }
        }
    }

    internal static HashSet<string> SelectTerminalJobsToKeep(
        IEnumerable<(string Id, DateTime UpdatedUtc, long PayloadCharacters)> jobs)
    {
        var keep = new HashSet<string>(StringComparer.Ordinal);
        long retainedCharacters = 0;
        int retainedJobs = 0;

        foreach ((string id, _, long payloadCharacters) in jobs
            .OrderByDescending(item => item.UpdatedUtc))
        {
            long boundedPayload = Math.Max(0, payloadCharacters);
            // Always keep the newest terminal result, even if that single artifact is larger than
            // the normal aggregate budget: the creator must get one fair chance to fetch it.
            bool retain = retainedJobs == 0
                || (retainedJobs < MaximumRetainedTerminalJobs
                    && retainedCharacters <= MaximumRetainedPayloadCharacters - boundedPayload);
            if (!retain) continue;

            keep.Add(id);
            retainedJobs++;
            retainedCharacters = boundedPayload > long.MaxValue - retainedCharacters
                ? long.MaxValue
                : retainedCharacters + boundedPayload;
        }
        return keep;
    }

    private static bool IsTerminal(string? status) =>
        status is "completed" or "failed" or "cancelled";

    private static MediaJobStatus Snapshot(Entry entry, bool includePayload)
    {
        lock (entry.Gate) return SnapshotStatus(entry.Status, includePayload);
    }

    internal static MediaJobStatus SnapshotStatus(MediaJobStatus s, bool includePayload)
    {
        // Read the original completed representation before omitting inline bytes.
        // Snapshot callers hold the entry gate; this is not a check of the referenced file.
        MobileContentAvailability? availability = s.Status != "completed" ? null
            : !string.IsNullOrEmpty(s.Asset?.Base64Data) ? MobileContentAvailability.Inline
            : !string.IsNullOrWhiteSpace(s.Asset?.FilePath) ? MobileContentAvailability.DesktopOnly
            : MobileContentAvailability.Unavailable;

        MediaAsset? asset = s.Asset == null ? null : new MediaAsset
        {
            FileName = s.Asset.FileName,
            MediaType = s.Asset.MediaType,
            Base64Data = includePayload ? s.Asset.Base64Data : string.Empty,
            FilePath = s.Asset.FilePath,
            Seed = s.Asset.Seed,
            Width = s.Asset.Width,
            Height = s.Asset.Height,
            DurationSeconds = s.Asset.DurationSeconds,
            Fps = s.Asset.Fps,
            Steps = s.Asset.Steps
        };

        return new MediaJobStatus
        {
            Id = s.Id,
            Type = s.Type,
            Status = s.Status,
            Stage = s.Stage,
            ProgressPercent = s.ProgressPercent,
            EtaSeconds = s.EtaSeconds,
            Error = s.Error,
            ErrorCode = s.ErrorCode,
            ErrorDetail = s.ErrorDetail,
            Provenance = CloneProvenance(s.Provenance),
            CreatedUtc = s.CreatedUtc,
            UpdatedUtc = s.UpdatedUtc,
            Asset = asset,
            MobileContentAvailability = availability
        };
    }

    // ---- Durable job state and restart recovery (MediaJobStore, ComfyPromptRecovery) ----

    // What was asked, without the source image: that is needed to start a job, never to recover one.
    private static MediaJobRecord IntentOf(string id, string owner, string type, MediaJobRequest request, DateTime now,
        StoryCoreClip? storyClip, QueuedVideoRouteObservation? videoStartImageRoute) => new()
    {
        Id = id,
        Type = type,
        Owner = owner,
        Status = "queued",
        Stage = "Queued",
        CreatedUtc = now,
        UpdatedUtc = now,
        Prompt = type == "video" ? (request.Prompt ?? string.Empty).Trim() : Clip(request.Prompt ?? string.Empty, 2000),
        CustomWorkflowId = request.CustomWorkflowId,
        MediaModelId = request.MediaModelId,
        HasSourceImage = !string.IsNullOrWhiteSpace(request.SourceImageBase64),
        StoryClip = storyClip,
        VideoStartImageRoute = videoStartImageRoute,
        Width = MediaGenerationService.NormalizeDimension(request.Width, type == "video" ? 1280 : 1024),
        Height = MediaGenerationService.NormalizeDimension(request.Height, type == "video" ? 720 : 1024),
        DurationSeconds = MediaGenerationService.NormalizeDuration(request.DurationSeconds),
        Fps = Math.Clamp(request.Fps <= 0 ? 24 : request.Fps, 8, 60),
        Steps = Math.Clamp(request.Steps <= 0 ? 30 : request.Steps, 8, 60),
        Seed = request.Seed
    };

    private static string Clip(string value, int maximum) => value.Length <= maximum ? value : value[..maximum];

    private static MediaJobRecord ToRecord(Entry entry)
    {
        lock (entry.Gate)
        {
            MediaJobRecord intent = entry.Intent;
            return new MediaJobRecord
            {
                Id = entry.Status.Id,
                Type = entry.Status.Type,
                Owner = entry.Owner,
                Status = entry.Status.Status,
                Stage = entry.Status.Stage,
                Error = entry.Status.Error,
                ErrorCode = entry.Status.ErrorCode,
                Provenance = CloneProvenance(entry.Status.Provenance),
                AssetFilePath = entry.Status.Asset?.FilePath,
                CreatedUtc = entry.Status.CreatedUtc,
                UpdatedUtc = entry.Status.UpdatedUtc,
                Prompt = intent.Prompt,
                CustomWorkflowId = intent.CustomWorkflowId,
                MediaModelId = intent.MediaModelId,
                SaveNodeId = intent.SaveNodeId,
                HasSourceImage = intent.HasSourceImage,
                StoryClip = intent.StoryClip,
                Width = intent.Width,
                Height = intent.Height,
                DurationSeconds = intent.DurationSeconds,
                Fps = intent.Fps,
                Steps = intent.Steps,
                Seed = intent.Seed,
                VideoClipSeeds = new List<long>(intent.VideoClipSeeds),
                ClientIds = new List<string>(intent.ClientIds),
                PromptIds = new List<string>(intent.PromptIds),
                VideoFamilyId = intent.VideoFamilyId,
                VideoContinuationLoaders = intent.VideoContinuationLoaders,
                VideoStartImageRoute = intent.VideoStartImageRoute,
                VideoRunId = intent.VideoRunId,
                VideoPrompt = intent.VideoPrompt,
                VideoRequestedFrames = intent.VideoRequestedFrames,
                VideoFinalPath = intent.VideoFinalPath,
                VideoClips = intent.VideoClips.Select(CloneVideoClip).ToList()
            };
        }
    }

    private static Entry EntryFromRecord(MediaJobRecord record) => new()
    {
        Owner = record.Owner,
        Status = new MediaJobStatus
        {
            Id = record.Id,
            Type = record.Type,
            Status = record.Status,
            Stage = record.Stage,
            Error = record.Error,
            ErrorCode = record.ErrorCode,
            Provenance = CloneProvenance(record.Provenance),
            Asset = record.AssetFilePath == null ? null : OutputReference(record.AssetFilePath, record),
            CreatedUtc = record.CreatedUtc,
            UpdatedUtc = record.UpdatedUtc
        },
        Intent = new MediaJobRecord
        {
            Id = record.Id,
            Type = record.Type,
            Owner = record.Owner,
            Prompt = record.Prompt,
            CustomWorkflowId = record.CustomWorkflowId,
            MediaModelId = record.MediaModelId,
            SaveNodeId = record.SaveNodeId,
            HasSourceImage = record.HasSourceImage,
            StoryClip = record.StoryClip,
            Width = record.Width,
            Height = record.Height,
            DurationSeconds = record.DurationSeconds,
            Fps = record.Fps,
            Steps = record.Steps,
            Seed = record.Seed,
            VideoClipSeeds = record.VideoClipSeeds == null ? new List<long>() : new List<long>(record.VideoClipSeeds),
            ClientIds = new List<string>(record.ClientIds),
            PromptIds = new List<string>(record.PromptIds),
            VideoFamilyId = record.VideoFamilyId,
            VideoContinuationLoaders = record.VideoContinuationLoaders,
            VideoStartImageRoute = record.VideoStartImageRoute,
            VideoRunId = record.VideoRunId,
            VideoPrompt = record.VideoPrompt,
            VideoRequestedFrames = record.VideoRequestedFrames,
            VideoFinalPath = record.VideoFinalPath,
            VideoClips = record.VideoClips.Select(CloneVideoClip).ToList()
        }
    };

    private static MediaVideoClipRecord CloneVideoClip(MediaVideoClipRecord clip) => new()
    {
        FrameCount = clip.FrameCount,
        ClientId = clip.ClientId,
        PromptId = clip.PromptId,
        OutputPath = clip.OutputPath,
        IntermediateWitness = clip.IntermediateWitness
    };

    // Status changes are saved best-effort: a failed write must not stop a job that is already running, and the next
    // save writes the whole set again, so the file catches up once the disk recovers. Submissions are stricter (below).
    private void Persist()
    {
        if (_store == null) return;
        try
        {
            PersistNow();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Intentionally not rethrown; see the comment above.
        }
    }

    private void PersistNow()
    {
        if (_store == null) return;
        _store.Save(() => _jobs.Values.Select(ToRecord).ToList());
    }

    // Called before each ComfyUI POST and after it (ComfyWorkflowRunner.SubmissionObserver). It throws when the record cannot
    // be written, so a submission PaRuX could not record is never sent, and a failed one is settled by the runner.
    private void RecordSubmission(Entry entry, string clientId, string? promptId, string saveNodeId)
    {
        lock (entry.Gate)
        {
            if (!entry.Intent.ClientIds.Contains(clientId)) entry.Intent.ClientIds.Add(clientId);
            if (promptId != null && !entry.Intent.PromptIds.Contains(promptId)) entry.Intent.PromptIds.Add(promptId);
            entry.Intent.SaveNodeId = saveNodeId;
        }
        PersistNow();
    }

    // Called before the first video clip is posted, so the job file contains the exact live prompt and every clip seed.
    private void RecordVideoPlan(Entry entry, string prompt, IReadOnlyList<long> clipSeeds)
    {
        if (clipSeeds.Count == 0)
            throw new InvalidDataException("A video plan must include at least one clip seed.");

        List<long> persistedSeeds = clipSeeds.ToList();
        lock (entry.Gate)
        {
            entry.Intent.Prompt = prompt;
            entry.Intent.Seed = persistedSeeds[0];
            entry.Intent.VideoClipSeeds = persistedSeeds;
        }

        PersistNow();
    }

    private void RecordVideoClipPlan(Entry entry, string runId, string prompt, VideoRenderPlan plan)
    {
        IReadOnlyList<int> frameCounts = plan.ClipFrameCounts;
        if (entry.Status.Type != "video" || !Guid.TryParseExact(runId, "N", out _)
            || plan.RequestedFrames < 1 || plan.Fps is < 1 or > 60 || plan.Width < 1 || plan.Height < 1
            || frameCounts.Count is < 1 or > MediaJobStore.MaximumVideoClips
            || frameCounts.Any(count => count < 1) || entry.Intent.VideoClipSeeds.Count != frameCounts.Count)
            throw new InvalidDataException("The video clip plan is invalid and was not submitted.");

        lock (entry.Gate)
        {
            entry.Intent.VideoRunId = runId;
            entry.Intent.VideoPrompt = prompt;
            entry.Intent.VideoRequestedFrames = plan.RequestedFrames;
            entry.Intent.Width = plan.Width;
            entry.Intent.Height = plan.Height;
            entry.Intent.Fps = plan.Fps;
            entry.Intent.DurationSeconds = plan.OutputDurationSeconds;
            entry.Intent.VideoFinalPath = null;
            entry.Intent.VideoContinuationLoaders = null;
            entry.Intent.VideoClips = frameCounts.Select(count => new MediaVideoClipRecord { FrameCount = count }).ToList();
        }
        PersistNow();
    }

    private void RecordVideoClip(Entry entry, int clipIndex, string? clientId, string? promptId, string? outputPath,
        StoryIntermediateClipWitness? witness)
    {
        lock (entry.Gate)
        {
            if (clipIndex < 0 || clipIndex >= entry.Intent.VideoClips.Count)
                throw new InvalidDataException("ComfyUI reported a clip outside the saved video plan.");
            MediaVideoClipRecord clip = entry.Intent.VideoClips[clipIndex];
            if (witness is not null && outputPath is null
                || clip.IntermediateWitness is { } saved && (witness is not null && witness != saved
                    || outputPath is not null && !string.Equals(clip.OutputPath, outputPath, StringComparison.Ordinal)))
                throw new VideoContinuityWitnessException();
            if (clientId != null) clip.ClientId = clientId;
            if (promptId != null) clip.PromptId = promptId;
            if (outputPath != null) clip.OutputPath = outputPath;
            if (witness is not null) clip.IntermediateWitness = witness;
            // Keep the general recovery lookup ids in the same durable snapshot as their clip association.
            if (clientId != null && !entry.Intent.ClientIds.Contains(clientId)) entry.Intent.ClientIds.Add(clientId);
            if (promptId != null && !entry.Intent.PromptIds.Contains(promptId)) entry.Intent.PromptIds.Add(promptId);
        }
        PersistNow();
    }

    private void RecordVideoContinuationLoaders(Entry entry, VideoSubmissionModels.Checkpoints loaders)
    {
        lock (entry.Gate)
        {
            if (entry.Intent.VideoRunId == null || entry.Intent.VideoClips.Count == 0
                || entry.Intent.VideoClips[0].ClientId is not null)
                throw new InvalidDataException("A video checkpoint receipt must be recorded before the first submission.");
            entry.Intent.VideoContinuationLoaders = loaders;
        }
        // The immediately following clip submission observer durably writes this
        // receipt and the clip's client ID together, before the HTTP request.
    }

    private void RecordVideoFinalOutput(Entry entry, string path)
    {
        lock (entry.Gate) entry.Intent.VideoFinalPath = path;
        PersistNow();
    }

    private void SetJobObservers(Entry entry)
    {
        ComfyWorkflowRunner.SubmissionObserver.Value = (clientId, promptId, saveNodeId) =>
            RecordSubmission(entry, clientId, promptId, saveNodeId);
        ComfyWorkflowRunner.VideoPlanObserver.Value = (prompt, seeds) => RecordVideoPlan(entry, prompt, seeds);
        ComfyWorkflowRunner.VideoClipPlanObserver.Value = (runId, prompt, plan) =>
            RecordVideoClipPlan(entry, runId, prompt, plan);
        ComfyWorkflowRunner.VideoFamilyObserver.Value = familyId => { lock (entry.Gate) entry.Intent.VideoFamilyId = familyId; };
        ComfyWorkflowRunner.VideoContinuationLoadersObserver.Value = loaders => RecordVideoContinuationLoaders(entry, loaders);
        ComfyWorkflowRunner.VideoClipObserver.Value = (index, clientId, promptId, outputPath, witness) =>
            RecordVideoClip(entry, index, clientId, promptId, outputPath, witness);
        ComfyWorkflowRunner.VideoFinalOutputObserver.Value = path => RecordVideoFinalOutput(entry, path);
    }

    private static void ClearJobObservers()
    {
        ComfyWorkflowRunner.SubmissionObserver.Value = null;
        ComfyWorkflowRunner.VideoPlanObserver.Value = null;
        ComfyWorkflowRunner.VideoClipPlanObserver.Value = null;
        ComfyWorkflowRunner.VideoFamilyObserver.Value = null;
        ComfyWorkflowRunner.VideoContinuationLoadersObserver.Value = null;
        ComfyWorkflowRunner.VideoClipObserver.Value = null;
        ComfyWorkflowRunner.VideoFinalOutputObserver.Value = null;
    }

    // Startup recovery, run once when Core starts. Jobs that had finished before the restart are not restored, because
    // their media existed only in memory. In-flight image prompts are reattached or collected; videos with a saved clip plan
    // resume the remaining clips and the same finalizer. Other jobs are failed with their last known stage, and their
    // prompts are stopped so the GPU is not left busy for nobody.
    public async Task RecoverAsync(ComfyWorkflowRunner comfy, CancellationToken ct, TimeSpan? reattachBound = null)
    {
        ArgumentNullException.ThrowIfNull(comfy);
        if (_store == null) return;

        // Hydrate the durable roster even when already Gaming. A later save
        // must not drop unfinished intents just because startup could not inspect them.
        var source = new CancellationTokenSource();
        var recovery = new OwnedWork { RecoveryCancellation = source };
        CancellationToken recoveryToken = source.Token;
        lock (_activityGate)
        {
            recovery.StopRequested = AdmissionClosedLocked();
            _activity.Add(recovery);
            // The host and Gaming share the same owned dispatch. A callback from
            // a previous recovery cannot signal or dispose its replacement.
            recovery.RecoveryHostStop = ct.Register(() => RequestRecoveryStop(recovery));
        }
        try
        {
            var inFlight = new List<Entry>();
            foreach (MediaJobRecord record in _store.Load())
            {
                bool terminal = IsTerminal(record.Status);
                if (terminal && string.IsNullOrWhiteSpace(record.AssetFilePath) && record.StoryClip?.Output == null) continue;
                Entry entry = EntryFromRecord(record);
                if (!terminal) entry.Work = recovery;
                _jobs[entry.Status.Id] = entry;
                if (!terminal) inFlight.Add(entry);
            }

            // The startup caller returns to routing after hydration, not after an
            // arbitrary external probe or synchronous recovered-output collection.
            await Task.Yield();
            foreach (Entry entry in inFlight)
            {
                ct.ThrowIfCancellationRequested();
                if (recovery.StopRequested) return;
                await DecideInterruptedAsync(entry, comfy, reattachBound ?? DefaultReattachBound, recoveryToken)
                    .ConfigureAwait(false);
            }
            ct.ThrowIfCancellationRequested();
            if (!recovery.StopRequested) Persist();
        }
        catch (OperationCanceledException) when (recovery.StopRequested && !ct.IsCancellationRequested)
        {
            // This is local recovery interruption, not a remote prompt stop.
            // Keep the unfinished durable record for the next authorized startup.
        }
        finally { ReleaseWork(recovery); }
    }

    private async Task DecideInterruptedAsync(
        Entry entry, ComfyWorkflowRunner comfy, TimeSpan reattachBound, CancellationToken recoveryToken)
    {
        if (entry.Work?.StopRequested == true) return;
        recoveryToken.ThrowIfCancellationRequested();
        string lastStage = StageOf(entry);
        if (entry.Intent.StoryClip is { OutputShapeReviewVersion: not 0 })
        {
            // A new reviewed story must not fall through to legacy path-only recovery
            // when its original clip plan or recorded route was not durably captured.
            try { _ = StoryClipProvenance.ReviewPendingOutputShape(entry.Intent); }
            catch (InvalidDataException ex)
            {
                FailInterrupted(entry, lastStage, ex.Message, "media_recovery_output_failed");
                return;
            }
        }
        // An ordinary final receipt, even if its file vanished, closes the
        // older submission lane. Story keeps its separate recovery behavior.
        if (entry.Status.Type == "video" && entry.Intent.VideoFinalPath != null
            && (entry.Intent.StoryClip == null || (!string.IsNullOrWhiteSpace(entry.Intent.VideoFinalPath)
                && File.Exists(entry.Intent.VideoFinalPath))))
        {
            try
            {
                recoveryToken.ThrowIfCancellationRequested();
                // A finished file may already exist when its job is still marked running.
                // Apply the same metadata gate as resumed clips without altering the file.
                if (entry.Intent.VideoFamilyId != null || HasVideoPlan(entry.Intent))
                    ComfyWorkflowRunner.ValidateRecoveredVideoClock(entry.Intent);
                string finalPath = comfy.ValidateRecoveredVideoFinalPath(entry.Intent.VideoFinalPath);
                MediaAsset recovered = await CollectVideoOutputAsync(entry, finalPath, recoveryToken).ConfigureAwait(false);
                recoveryToken.ThrowIfCancellationRequested();
                Complete(entry, recovered);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                LogRecoveryFailure(entry, "collecting the finished video output", ex);
                FailInterrupted(entry, lastStage,
                    "The finished media output could not be collected after restart.",
                    "media_recovery_output_failed");
            }
            return;
        }
        ComfyPromptRecovery.Probe probe = await comfy
            .ProbeRecoveryAsync(entry.Intent.ClientIds, entry.Intent.PromptIds, recoveryToken, entry.Intent.SaveNodeId)
            .ConfigureAwait(false);
        recoveryToken.ThrowIfCancellationRequested();
        if (entry.Work?.StopRequested == true) return;
        bool collectable = CanCollect(entry);

        switch (probe.State)
        {
            case ComfyPromptRecovery.State.Running when collectable:
                int runningClipIndex = entry.Status.Type == "video"
                    ? FindVideoClipIndex(entry.Intent, probe.PromptId, probe.ClientId)
                    : -1;
                if (entry.Status.Type == "video" && (runningClipIndex < 0 || probe.PromptId == null))
                {
                    FailInterrupted(entry, lastStage, "The running ComfyUI prompt could not be matched to a saved video clip.");
                    return;
                }
                OwnedWork child;
                lock (_activityGate)
                {
                    if (entry.Work?.StopRequested == true || AdmissionClosedLocked()) return;
                    child = new OwnedWork { EntryToCancel = entry };
                    entry.Work = child;
                    _activity.Add(child);
                }
                _ = RunOwnedAsync(child, async () =>
                {
                    Update(entry, "running", "Reattached to a ComfyUI prompt that is still running", entry.Status.ProgressPercent, null);
                    await ReattachAsync(entry, comfy, probe.PromptId!, runningClipIndex, probe.ClientId, reattachBound).ConfigureAwait(false);
                });
                return;
            case ComfyPromptRecovery.State.Finished when collectable:
                try
                {
                    if (entry.Status.Type == "video")
                    {
                        await MediaStartupContinuation.RunAsync(_executionGate,
                            entry.Cancellation.Token, recoveryToken, () => entry.Work?.StopRequested == true,
                            token => CompleteRecoveredVideoAsync(entry, comfy, probe.PromptId,
                                probe.OutputPath, -1, token, probe.ClientId),
                            recovered => Complete(entry, recovered)).ConfigureAwait(false);
                    }
                    else
                        Complete(entry, CollectOutput(entry, probe.OutputPath, recoveryToken));
                }
                catch (OperationCanceledException ex) when (entry.Cancellation.IsCancellationRequested)
                {
                    // A user cancel (or hard-off) during a resumed clip ends this job only; recovery of other jobs continues.
                    Update(entry, "cancelled", "Cancelled", entry.Status.ProgressPercent, null,
                        ex is ComfyCancellationException cancellation ? StopNotice(cancellation.Report) : null);
                }
                catch (VideoContinuationAlreadySubmittedException ex)
                {
                    FailInterrupted(entry, lastStage, ex.Message, "video_continuation_submission_unresolved");
                }
                catch (VideoContinuityWitnessException ex)
                {
                    FailInterrupted(entry, lastStage, ex.Message, "video_continuation_source_changed");
                }
                catch (VideoContinuationLoaderException ex)
                {
                    FailInterrupted(entry, lastStage, ex.Message, "video_continuation_checkpoint_changed");
                }
                catch (RecoveredImageTooLargeException)
                {
                    FailInterrupted(entry, lastStage,
                        "The recovered image exceeds the 64 MiB recovery limit and remains available by file path.",
                        "output_too_large_for_recovery",
                        OutputReference(probe.OutputPath!, entry.Intent));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException or HttpRequestException)
                {
                    LogRecoveryFailure(entry, "collecting the finished output", ex);
                    FailInterrupted(entry, lastStage,
                        "The finished media output could not be collected after restart.",
                        "media_recovery_output_failed");
                }
                return;
            case ComfyPromptRecovery.State.Finished when entry.Status.Type == "video":
                if (probe.OutputPath is not { } outputPath)
                {
                    FailInterrupted(entry, lastStage,
                        "ComfyUI finished a video prompt, but its output file is not available after restart.");
                    return;
                }
                try
                {
                    recoveryToken.ThrowIfCancellationRequested();
                    // Legacy jobs have no exact saved clip plan and must stay path-only.
                    // Existence alone does not establish that the output is usable even as a reference.
                    using var output = File.Open(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
                    long length = output.Length;
                    recoveryToken.ThrowIfCancellationRequested();
                    if (length <= 0)
                    {
                        FailInterrupted(entry, lastStage, "The finished video output is empty.",
                            "media_recovery_output_failed");
                        return;
                    }
                    Complete(entry, OutputReference(outputPath, entry.Intent));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    LogRecoveryFailure(entry, "opening the finished legacy video output", ex);
                    FailInterrupted(entry, lastStage,
                        "The finished media output could not be collected after restart.",
                        "media_recovery_output_failed");
                }
                return;
            case ComfyPromptRecovery.State.Running:
                ComfyCancelReport stop = await comfy
                    .SettleForCancelAsync(entry.Intent.ClientIds, entry.Intent.PromptIds)
                    .ConfigureAwait(false);
                FailInterrupted(entry, lastStage,
                    "ComfyUI was still running a prompt for this job, which PaRuX cannot collect after a restart. "
                    + (stop.Notice ?? "It was stopped."));
                return;
            case ComfyPromptRecovery.State.Finished:
                FailInterrupted(entry, lastStage, "ComfyUI finished a prompt for this job, but this job type cannot be collected after a restart.");
                return;
            case ComfyPromptRecovery.State.Failed:
                FailInterrupted(entry, lastStage, probe.Detail ?? "ComfyUI reported an error.");
                return;
            case ComfyPromptRecovery.State.Unreachable:
                FailInterrupted(entry, lastStage,
                    "ComfyUI could not be checked after the restart (" + probe.Detail + "), so its prompt may still be running.");
                return;
            default:
                FailInterrupted(entry, lastStage, "ComfyUI no longer holds a prompt for this job.");
                return;
        }
    }

    // Waits for a prompt that was still running when Core restarted, then collects its output as a normal run would. It holds
    // the execution gate while ComfyUI can be checked, but yields it between retries when ComfyUI is unreachable.
    private async Task ReattachAsync(Entry entry, ComfyWorkflowRunner comfy, string promptId, int clipIndex,
        string? recoveredClientId, TimeSpan bound)
    {
        bool gateHeld = false;
        try
        {
            ThrowIfStopped(entry);
            await _executionGate.WaitAsync(entry.Cancellation.Token).ConfigureAwait(false);
            gateHeld = true;
            TimeProvider clock = ReattachTimeProvider;
            long started = clock.GetTimestamp();
            bool video = entry.Status.Type == "video";
            while (true)
            {
                IReadOnlyCollection<string> clientIds = entry.Intent.ClientIds;
                if (video && !TryGetReattachedVideoClients(entry.Intent, promptId, clipIndex, recoveredClientId, out clientIds))
                {
                    Fail(entry, "The reattached ComfyUI prompt no longer matches an exact saved video clip.");
                    return;
                }
                ComfyPromptRecovery.Probe probe = await comfy
                    .ProbeRecoveryAsync(clientIds, new[] { promptId }, entry.Cancellation.Token, entry.Intent.SaveNodeId)
                    .ConfigureAwait(false);
                // Recheck the same scope after the wait. Neither collection nor
                // timeout settlement may act on replaced evidence or a sibling.
                if (video
                    && (!TryGetReattachedVideoClients(entry.Intent, promptId, clipIndex, recoveredClientId, out var currentClients)
                        || !clientIds.SequenceEqual(currentClients, StringComparer.Ordinal)
                        || (probe.State is ComfyPromptRecovery.State.Running or ComfyPromptRecovery.State.Finished
                            && (!string.Equals(probe.PromptId, promptId, StringComparison.Ordinal)
                                || (probe.ClientId is not null && recoveredClientId is not null
                                    && !string.Equals(probe.ClientId, recoveredClientId, StringComparison.Ordinal))
                                || FindVideoClipIndex(entry.Intent, promptId, probe.ClientId ?? recoveredClientId) != clipIndex))))
                {
                    Fail(entry, "The reattached ComfyUI prompt no longer matches an exact saved video clip.");
                    return;
                }
                if (probe.State == ComfyPromptRecovery.State.Finished)
                {
                    if (video)
                        Complete(entry, await CompleteRecoveredVideoAsync(entry, comfy, promptId, probe.OutputPath, clipIndex,
                            entry.Cancellation.Token, recoveredClientId: probe.ClientId ?? recoveredClientId).ConfigureAwait(false));
                    else
                    {
                        try
                        {
                            Complete(entry, CollectOutput(entry, probe.OutputPath));
                        }
                        catch (RecoveredImageTooLargeException)
                        {
                            Fail(entry,
                                "The recovered image exceeds the 64 MiB recovery limit and remains available by file path.",
                                "output_too_large_for_recovery", OutputReference(probe.OutputPath!, entry.Intent));
                        }
                    }
                    return;
                }
                if (probe.State is ComfyPromptRecovery.State.Failed or ComfyPromptRecovery.State.Gone)
                {
                    Fail(entry, probe.Detail ?? "ComfyUI no longer holds the prompt.");
                    return;
                }
                // A wall-clock correction must neither interrupt a valid watch early nor
                // indefinitely postpone settlement. Keep one final exact probe at the boundary.
                TimeSpan remaining = bound - clock.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    ComfyCancelReport stop = await comfy
                        .SettleForCancelAsync(clientIds, new[] { promptId })
                        .ConfigureAwait(false);
                    Fail(entry, "The reattached ComfyUI prompt was still running after " + (int)bound.TotalSeconds + " s. "
                        + (StopNotice(stop) ?? "It was stopped."));
                    return;
                }
                TimeSpan delay = remaining < _reattachPollInterval ? remaining : _reattachPollInterval;
                if (probe.State == ComfyPromptRecovery.State.Unreachable)
                {
                    _executionGate.Release();
                    gateHeld = false;
                    await Task.Delay(delay, clock, entry.Cancellation.Token).ConfigureAwait(false);
                    await _executionGate.WaitAsync(entry.Cancellation.Token).ConfigureAwait(false);
                    gateHeld = true;
                    continue;
                }
                await Task.Delay(delay, clock, entry.Cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            if (!gateHeld)
                gateHeld = await _executionGate.WaitAsync(_cancelGateWait).ConfigureAwait(false);
            ComfyCancelReport stop = await comfy
                .SettleForCancelAsync(entry.Intent.ClientIds, entry.Intent.PromptIds)
                .ConfigureAwait(false);
            string? notice = StopNotice(stop);
            // A stop that ran without the gate says so, so it is not read as held against new starts.
            if (!gateHeld && !stop.Idle) notice = "The media GPU gate stayed busy with another job, so this stop ran without holding it. " + notice;
            Update(entry, "cancelled", "Cancelled", entry.Status.ProgressPercent, null, notice);
        }
        catch (VideoContinuationAlreadySubmittedException ex)
        {
            Fail(entry, ex.Message, "video_continuation_submission_unresolved");
        }
        catch (VideoContinuityWitnessException ex)
        {
            Fail(entry, ex.Message, "video_continuation_source_changed");
        }
        catch (VideoContinuationLoaderException ex)
        {
            Fail(entry, ex.Message, "video_continuation_checkpoint_changed");
        }
        catch (Exception ex)
        {
            // Any failure leaves the job failed and visible, never stuck as "running" with nothing waiting for it.
            // The raw exception goes to the local log only; the job status carries a fixed message and a stable code.
            LogRecoveryFailure(entry, "reattaching the ComfyUI prompt", ex);
            Fail(entry, "The reattached media job could not be collected after restart.", "media_recovery_failed");
        }
        finally
        {
            if (gateHeld) _executionGate.Release();
        }
    }

    private static string? StopNotice(ComfyCancelReport report)
    {
        if (report.Idle) return report.Notice;
        return "ComfyUI stop unsettled after the bounded confirmation wait. "
            + (report.Notice ?? "ComfyUI did not confirm that the prompt stopped.");
    }

    // Single-prompt jobs with a saved output node are collectible directly; video also requires its persisted clip plan.
    private static bool CanCollect(Entry entry) => entry.Status.Type is "image" or "edit" or "img2img" or "inpaint" or "upscale"
        || (entry.Status.Type is "custom" or "imported" && !string.IsNullOrWhiteSpace(entry.Intent.CustomWorkflowId)
            && !string.IsNullOrWhiteSpace(entry.Intent.SaveNodeId))
        || (entry.Status.Type == "video" && HasVideoPlan(entry.Intent));

    private static bool HasVideoPlan(MediaJobRecord record) =>
        Guid.TryParseExact(record.VideoRunId, "N", out _)
        && !string.IsNullOrWhiteSpace(record.VideoPrompt)
        && record.VideoRequestedFrames > 0
        && record.VideoClips.Count is > 0 and <= MediaJobStore.MaximumVideoClips
        && record.VideoClips.All(clip => clip.FrameCount > 0);

    internal static int FindVideoClipIndex(MediaJobRecord record, string? promptId, string? clientId)
    {
        if (string.IsNullOrWhiteSpace(promptId) || record.VideoClips.Count is < 1 or > MediaJobStore.MaximumVideoClips)
            return -1;

        int promptClip = -1, clientClip = -1;
        for (int i = 0; i < record.VideoClips.Count; i++)
        {
            MediaVideoClipRecord clip = record.VideoClips[i];
            if (string.Equals(clip.PromptId, promptId, StringComparison.Ordinal))
            {
                if (promptClip >= 0) return -1;
                promptClip = i;
            }
            if (!string.IsNullOrWhiteSpace(clientId) && string.Equals(clip.ClientId, clientId, StringComparison.Ordinal))
            {
                if (clientClip >= 0) return -1;
                clientClip = i;
            }
        }

        if (promptClip >= 0)
        {
            string? savedClient = record.VideoClips[promptClip].ClientId;
            return (clientClip < 0 || clientClip == promptClip)
                && (clientId is null || savedClient is null || string.Equals(savedClient, clientId, StringComparison.Ordinal))
                ? promptClip : -1;
        }
        // The pre-POST client receipt can identify a lost acknowledgement,
        // but must never override a different persisted prompt identifier.
        return clientClip >= 0 && record.VideoClips[clientClip].PromptId is null ? clientClip : -1;
    }

    internal static bool TryGetReattachedVideoClients(MediaJobRecord record, string promptId, int clipIndex,
        string? recoveredClientId, out IReadOnlyCollection<string> clientIds)
    {
        clientIds = Array.Empty<string>();
        if (clipIndex < 0 || FindVideoClipIndex(record, promptId, recoveredClientId) != clipIndex)
            return false;

        // If the saved client is missing or shared, an exact known prompt can
        // still be polled. Never broaden that probe to a sibling's client.
        string? savedClient = record.VideoClips[clipIndex].ClientId;
        if (!string.IsNullOrWhiteSpace(savedClient) && FindVideoClipIndex(record, promptId, savedClient) == clipIndex)
            clientIds = new[] { savedClient };
        return true;
    }

    private async Task<MediaAsset> CompleteRecoveredVideoAsync(Entry entry, ComfyWorkflowRunner comfy,
        string? promptId, string? outputPath, int knownClipIndex, CancellationToken ct, string? recoveredClientId)
    {
        if (!HasVideoPlan(entry.Intent)) throw new InvalidDataException("The saved video clip plan is incomplete.");
        int clipIndex = FindVideoClipIndex(entry.Intent, promptId, recoveredClientId);
        if (clipIndex < 0 || (knownClipIndex >= 0 && knownClipIndex != clipIndex) || promptId == null || outputPath == null)
            throw new InvalidDataException("The completed ComfyUI prompt could not be matched to a saved video clip.");

        SetJobObservers(entry);
        try
        {
            string finalPath = await comfy.ResumeVideoAfterRestartAsync(entry.Intent, clipIndex, promptId, outputPath, ct)
                .ConfigureAwait(false);
            return await CollectVideoOutputAsync(entry, finalPath, ct).ConfigureAwait(false);
        }
        finally
        {
            ClearJobObservers();
        }
    }

    // Reads a finished ComfyUI image the way a normal run does, with the size limit applied. Throws when that is not possible.
    private sealed class RecoveredImageTooLargeException : IOException
    {
        public RecoveredImageTooLargeException(string path)
            : base("The finished ComfyUI image is larger than PaRuX collects after a restart.") { }
    }

    private MediaAsset CollectOutput(Entry entry, string? outputPath, CancellationToken recoveryToken = default)
    {
        recoveryToken.ThrowIfCancellationRequested();
        if (outputPath == null || !File.Exists(outputPath))
            throw new FileNotFoundException("The finished ComfyUI output is not on disk.", outputPath);
        if (new FileInfo(outputPath).Length > MaximumRecoveredImageBytes)
            throw new RecoveredImageTooLargeException(outputPath);
        recoveryToken.ThrowIfCancellationRequested();
        byte[] bytes = _recoveredOutputReader?.Invoke(outputPath) ?? ReadRecoveredImage(outputPath);
        recoveryToken.ThrowIfCancellationRequested();
        (int width, int height) = HeaderSize(bytes, entry.Intent);
        recoveryToken.ThrowIfCancellationRequested();
        return new MediaAsset
        {
            FileName = Path.GetFileName(outputPath),
            MediaType = MediaGenerationService.MediaTypeFor(outputPath),
            Base64Data = Convert.ToBase64String(bytes),
            FilePath = null,
            // A seed the request did not fix was chosen inside the original run and is not kept, so it is reported as 0.
            Seed = Math.Max(0, entry.Intent.Seed),
            Width = width,
            Height = height
        };
    }

    private static byte[] ReadRecoveredImage(string outputPath)
    {
        using var stream = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumRecoveredImageBytes)
            throw new RecoveredImageTooLargeException(outputPath);

        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        if (stream.ReadByte() != -1)
            throw new RecoveredImageTooLargeException(outputPath);
        return bytes;
    }

    private static MediaAsset OutputReference(string outputPath, MediaJobRecord intent) => new()
    {
        FileName = Path.GetFileName(outputPath),
        MediaType = MediaGenerationService.MediaTypeFor(outputPath),
        Base64Data = string.Empty,
        FilePath = outputPath,
        Seed = Math.Max(0, intent.Seed),
        Width = intent.Width,
        Height = intent.Height,
        DurationSeconds = intent.DurationSeconds,
        Fps = intent.Fps,
        Steps = intent.Steps
    };

    private static async Task<MediaAsset> CollectVideoOutputAsync(Entry entry, string outputPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        CompleteMp4Envelope.ReviewedStoryShape? reviewedStoryShape = StoryClipProvenance.ReviewPendingOutputShape(entry.Intent);
        if (entry.Intent.StoryClip is { PreferStreaming: true }
            && await StoryClipProvenance.CaptureForStreamingAsync(outputPath, LocalAiPaths.ComfyOutputRoot,
                MaximumRecoveredArtifactBytes, ct, reviewedStoryShape).ConfigureAwait(false) is { } witness)
        {
            // Path-only is not an attested result and must not escape this lane.
            MediaAsset streamed = OutputReference(outputPath, entry.Intent);
            streamed.FilePath = null;
            StoryClipProvenance.RecordStreamedOutput(streamed, witness);
            return streamed;
        }
        // Story has its own output provenance above and its existing inline
        // fallback below. Do not treat either lane as ordinary assembly proof.
        int? expectedJoinedSamples = entry.Intent.StoryClip == null
            ? ExpectedRecoveredJoinedSamples(entry.Intent, outputPath) : null;
        await using var stream = new FileStream(outputPath, FileMode.Open, FileAccess.Read, FileShare.Read,
            bufferSize: 64 * 1024, FileOptions.Asynchronous | FileOptions.RandomAccess);
        byte[]? bytes = await (reviewedStoryShape is { } storyShape
            ? ReadRecoveredVideoInlineAsync(stream, ct, expectedJoinedSamples, storyShape)
            : ReadRecoveredVideoInlineAsync(stream, ct, expectedJoinedSamples)).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // A larger artifact is kept as a path-only reference without collecting its bytes.
        if (bytes is null) return OutputReference(outputPath, entry.Intent);
        var asset = new MediaAsset
        {
            FileName = Path.GetFileName(outputPath),
            MediaType = MediaGenerationService.MediaTypeFor(outputPath),
            Base64Data = Convert.ToBase64String(bytes),
            Seed = Math.Max(0, entry.Intent.Seed),
            Width = entry.Intent.Width,
            Height = entry.Intent.Height,
            DurationSeconds = entry.Intent.DurationSeconds,
            Fps = entry.Intent.Fps,
            Steps = entry.Intent.Steps
        };
        if (entry.Intent.StoryClip != null)
            StoryClipProvenance.RecordOutput(asset, outputPath, bytes, LocalAiPaths.ComfyOutputRoot);
        ct.ThrowIfCancellationRequested();
        return asset;
    }

    internal static int? ExpectedRecoveredJoinedSamples(MediaJobRecord intent, string outputPath)
    {
        static InvalidDataException Invalid() =>
            new("The saved video does not have a consistent original clip plan and final output.");
        if (!HasVideoPlan(intent) || intent.VideoFinalPath != outputPath)
            throw Invalid();

        var contract = ComfyWorkflowRunner.ValidateRecoveredVideoClock(intent);
        try { contract.RequireContinuationPlan(intent); }
        catch (InvalidOperationException) { throw Invalid(); }
        int[] clipFrames = intent.VideoClips.Select(clip => clip.FrameCount).ToArray();

        // The intermediate clips can have been deleted after a successful
        // assembly. Verify the journal identities, never reopen the inputs.
        static bool Canonical(string? path)
        {
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)) return false;
            try { return string.Equals(path, Path.GetFullPath(path), StringComparison.Ordinal); }
            catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { return false; }
        }
        if (!Canonical(outputPath) || !string.Equals(Path.GetExtension(outputPath), ".mp4", StringComparison.OrdinalIgnoreCase))
            throw Invalid();
        string? directory = Path.GetDirectoryName(outputPath);
        for (int i = 0; i < intent.VideoClips.Count; i++)
        {
            string? clipPath = intent.VideoClips[i].OutputPath;
            string expectedPrefix = "PaRuX_" + intent.VideoRunId + "_clip_" +
                (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + "_";
            if (!Canonical(clipPath) || !SharesRecoveredVideoDirectory(Path.GetDirectoryName(clipPath), directory, OperatingSystem.IsWindows())
                || !string.Equals(Path.GetExtension(clipPath), ".mp4", StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(clipPath)!.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
                throw Invalid();
        }

        if (!VideoConcatFile.RequiresAssembly(clipFrames, intent.VideoRequestedFrames))
            return outputPath == intent.VideoClips[0].OutputPath ? null : throw Invalid();

        // The current assembler always publishes a fresh plain GUID filename,
        // never the preceding graph clip identity or an arbitrary older label.
        string? stem = Path.GetFileNameWithoutExtension(outputPath);
        if (stem == null || !stem.StartsWith("PaRuX_", StringComparison.Ordinal)
            || !Guid.TryParseExact(stem.AsSpan("PaRuX_".Length), "N", out _))
            throw Invalid();
        return intent.VideoRequestedFrames;
    }

    internal static bool SharesRecoveredVideoDirectory(string? clipDirectory, string? finalDirectory, bool windows)
    {
        if (clipDirectory == null || finalDirectory == null) return false;
        if (string.Equals(clipDirectory, finalDirectory, StringComparison.Ordinal)) return true;

        // The graph can preserve a different spelling of the fixed output
        // directory on Windows; the assembler always writes LocalAI_videos.
        // Match only this terminal alias under the exact same lexical parent,
        // never arbitrary case-folded directories or non-Windows aliases.
        return windows
            && string.Equals(Path.GetFileName(clipDirectory), "LocalAI_videos", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(finalDirectory), "LocalAI_videos", StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetDirectoryName(clipDirectory), Path.GetDirectoryName(finalDirectory), StringComparison.Ordinal);
    }

    internal static async Task<byte[]?> ReadRecoveredVideoInlineAsync(Stream stream, CancellationToken ct,
        int? expectedJoinedSamples = null, CompleteMp4Envelope.ReviewedStoryShape? reviewedStoryShape = null)
    {
        ct.ThrowIfCancellationRequested();
        long length = stream.Length;
        if (length <= 0) throw new InvalidDataException("The finished video output is empty.");
        if (length > MaximumRecoveredArtifactBytes)
        {
            // Inspect headers on the same open file before publishing a
            // path-only receipt; never allocate or read the video payload.
            if (reviewedStoryShape is { } shape)
                await CompleteMp4Envelope.RequireCompleteAsync(stream, ct, expectedJoinedSamples: expectedJoinedSamples,
                    reviewedStoryShape: shape).ConfigureAwait(false);
            else await VideoConcatFile.RequireCompleteMp4EnvelopeAsync(stream, ct, expectedJoinedSamples).ConfigureAwait(false);
            if (stream.Length != length)
                throw new InvalidDataException("The finished video output changed size during recovery.");
            ct.ThrowIfCancellationRequested();
            return null;
        }

        var bytes = new byte[(int)length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        // Reject growth instead of handing an incomplete prefix to the caller. A
        // one-byte read is the most extra work allowed by the inline length fence.
        var extra = new byte[1];
        if (await stream.ReadAsync(extra, ct).ConfigureAwait(false) != 0)
            throw new InvalidDataException("The finished video output changed size during recovery.");
        if (stream.Length != length)
            throw new InvalidDataException("The finished video output changed size during recovery.");
        // Validate the snapshot that is returned, not a second observation
        // of the file. Complete framing does not prove decodability.
        using var snapshot = new MemoryStream(bytes, writable: false);
        if (reviewedStoryShape is { } inlineShape)
            await CompleteMp4Envelope.RequireCompleteAsync(snapshot, ct, expectedJoinedSamples: expectedJoinedSamples,
                reviewedStoryShape: inlineShape).ConfigureAwait(false);
        else await VideoConcatFile.RequireCompleteMp4EnvelopeAsync(snapshot, ct, expectedJoinedSamples).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return bytes;
    }

    private static MediaJobProvenance? CloneProvenance(MediaJobProvenance? provenance) =>
        provenance == null ? null : MediaJobProvenanceFactory.Sanitize(provenance);

    // The pixel size from the image header when it can be read, otherwise the size the job was asked for.
    private static (int Width, int Height) HeaderSize(byte[] bytes, MediaJobRecord intent)
    {
        try
        {
            MediaStartImageValidator.ImageInfo info = MediaStartImageValidator.Inspect(bytes);
            return (info.Width, info.Height);
        }
        catch (InvalidDataException)
        {
            return (intent.Width, intent.Height);
        }
    }

    private void Complete(Entry entry, MediaAsset asset)
    {
        lock (_activityGate)
        lock (entry.Gate)
        {
            if (entry.Work?.StopRequested == true) return;
            entry.Status.Status = "completed";
            entry.Status.Stage = "Completed";
            entry.Status.ProgressPercent = 100;
            entry.Status.EtaSeconds = 0;
            entry.Status.Error = null;
            entry.Status.ErrorCode = null;
            entry.Status.Asset = asset;
            BindStoryOutput(entry, asset);
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
        Persist();
    }

    private static void BindStoryOutput(Entry entry, MediaAsset asset)
    {
        if (entry.Intent.StoryClip is { } clip && StoryClipProvenance.TakeOutput(asset) is { } witness)
            entry.Intent.StoryClip = clip with { Output = witness };
    }

    private void Fail(Entry entry, string error, string? errorCode = null, MediaAsset? asset = null)
    {
        lock (_activityGate)
        lock (entry.Gate)
        {
            if (entry.Work?.StopRequested == true) return;
            entry.Status.Status = "failed";
            entry.Status.Stage = "Failed";
            entry.Status.Error = error;
            entry.Status.ErrorCode = errorCode;
            entry.Status.Asset = asset;
            entry.Status.EtaSeconds = null;
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
        Persist();
    }

    private void FailInterrupted(Entry entry, string lastStage, string detail, string? errorCode = null, MediaAsset? asset = null)
    {
        string stage = string.IsNullOrWhiteSpace(lastStage) ? "unknown" : lastStage;
        lock (_activityGate)
        lock (entry.Gate)
        {
            if (entry.Work?.StopRequested == true) return;
            entry.Status.Status = "failed";
            entry.Status.Stage = "Interrupted by restart";
            entry.Status.Error = errorCode == null
                ? "PaRuX restarted before this job finished (last stage: " + stage + "). " + detail
                : detail;
            entry.Status.ErrorCode = errorCode;
            entry.Status.Asset = asset;
            entry.Status.EtaSeconds = null;
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
        Persist();
    }

    private void LogRecoveryFailure(Entry entry, string operation, Exception exception) =>
        _logger?.LogError(exception, "Media job {Operation} failed during recovery for job {JobId}", operation, entry.Status.Id);

    private static string StageOf(Entry entry)
    {
        lock (entry.Gate) return entry.Status.Stage;
    }
}
