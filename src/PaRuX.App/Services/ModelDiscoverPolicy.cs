using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services;

/// <summary>Task group of the Model Hub "Discover" tab. Order is the display order.</summary>
public enum DiscoverTask { Chat, Coding, Reasoning, Vision, Uncensored, Image, Video, Embeddings, Audio, More }

/// <summary>How a model runs on THIS PC. Computed from the real detected hardware (see
/// <see cref="ModelDiscoverPolicy.FitFromEstimate"/>), never from a vendor claim. Order is best to worst for ranking.</summary>
public enum DiscoverFit { RunsFast, FitsGpu, NeedsOffload, CpuOnly, Unknown, TooBig }

/// <summary>Size check before a download starts.</summary>
public enum DiskVerdict { Ok, Tight, QuotaExceeded, NotEnoughSpace, Unknown }

public sealed record DiscoverDiskCheck(DiskVerdict Verdict, long RequiredBytes, long FreeBytes, long ShortfallBytes)
{
    public bool CanStart => Verdict is DiskVerdict.Ok or DiskVerdict.Tight or DiskVerdict.Unknown;
}

/// <summary>Motivated alternative pick for a task (fast, balanced, quality, or installed).</summary>
public sealed record DiscoverTierPick(
    string Tier,
    DiscoverEntry Entry,
    string Reason,
    string Tradeoff,
    string Confidence);

/// <summary>Source-agnostic card input: an installed model, a curated recommendation, a discovered HF candidate, a media checkpoint, or an online search result.</summary>
public sealed record DiscoverEntry(
    string Id,
    string Title,
    string Description,
    string RepoId,
    DiscoverTask Task,
    bool Curated,
    long SizeBytes,
    string Quant,
    string Params,
    long ContextLength,
    DiscoverFit Fit,
    double? SpeedTokensPerSecond,
    bool SpeedMeasured,
    bool Installed,
    bool Online,
    string EstimateConfidence = "medium",
    string EstimateBasis = "catalog-estimate",
    string LicenseStatus = "undeclared",
    string? DeclaredLicense = null,
    string BackendStatus = "ready",
    string? BackendNote = null,
    bool HasVisionProjector = false,
    bool IsCurrentlyAssigned = false,
    string SourceKind = "curated",
    DiscoverLocalFile? LocalFile = null)
{
    internal DiscoverObservedDedicatedFit? ObservedDedicatedFit { get; init; }
    internal bool SelectedVulkanCapacityUnconfirmed { get; init; }
}

internal sealed record DiscoverObservedDedicatedFit(DiscoverFit Fit, long RemainingBudgetBytes, DateTime StatusCheckedUtc);

internal sealed class DiscoverDedicatedFitLifetime(DateTime checkedUtc, DateTime firstPresentationUtc)
{
    internal static readonly TimeSpan MaximumAge = ModelHardwareFitEstimator.DedicatedStatusMaximumAge;
    private bool _retired;

    internal bool IsCurrent(DateTime nowUtc, TimeSpan elapsedSinceFirstPresentation)
    {
        if (_retired) return false;
        TimeSpan ageAtPresentation = firstPresentationUtc - checkedUtc;
        if (checkedUtc.Kind != DateTimeKind.Utc || firstPresentationUtc.Kind != DateTimeKind.Utc
            || nowUtc.Kind != DateTimeKind.Utc || nowUtc < checkedUtc || nowUtc - checkedUtc > MaximumAge
            || ageAtPresentation < TimeSpan.Zero || ageAtPresentation > MaximumAge
            || elapsedSinceFirstPresentation < TimeSpan.Zero || elapsedSinceFirstPresentation > MaximumAge - ageAtPresentation)
            _retired = true;
        return !_retired;
    }
}

public sealed record DiscoverGroup(DiscoverTask Task, IReadOnlyList<DiscoverEntry> Entries);

/// <summary>Local inventory identity for the Use action; not cryptographic or benchmark evidence.</summary>
public sealed record DiscoverLocalFile(string FileName, string FilePath, long SizeBytes, DateTime LastWriteTimeUtc);

/// <summary>Published inventory scope for showing a role row, not a byte or runtime witness.</summary>
internal sealed record DiscoverTaskProfileTarget(RoleProfile Profile, DiscoverLocalFile File, string RepoId,
    string? Projector, string? SetName, string[] Parts);

/// <summary>The exact installed, publisher-pinned file to ask Core to reverify.</summary>
public sealed record DiscoverSpeedTarget(string CandidateKey, DiscoverLocalFile LocalFile, string RepoId,
    string Revision, string RepoFilePath, string PinnedUrl, string Sha256);

/// <summary>Custody of a displayed historical speed receipt, not a new verification.</summary>
internal sealed class DiscoverSpeedDisplayScope(DiscoverSpeedTarget target, WorkflowQueueIdentity peer)
{
    private bool _retired;
    internal WorkflowQueueIdentity Peer { get; } = peer;

    internal bool TryRetain(DiscoverSpeedTarget? currentTarget, WorkflowQueueIdentity? inventoryPeer,
        WorkflowQueueIdentity? observedCore)
    {
        if (currentTarget != target || inventoryPeer != Peer || observedCore != Peer) _retired = true;
        return !_retired;
    }
}

/// <summary>Desktop's reviewed local inventory and stored licence, not a byte lease or evaluation authority.</summary>
internal sealed record GeneralChatCandidateReview(DiscoverSpeedTarget File, DateTime CandidateObservedUtc,
    string? DeclaredLicense, string LicenseStatus, string? StoredLicense, DateTime? LicenseObservedUtc,
    bool ReviewRequired, bool ReviewAcknowledged, DateTime? ReviewAcknowledgedUtc)
{
    internal bool PublisherPublicUngated { get; init; }
    internal string? PublisherPipeline { get; init; }
    internal string? PublisherArchitecture { get; init; }
    internal string? PublisherTags { get; init; }

    internal static bool Matches(GeneralChatCandidateReview? reviewed, GeneralChatCandidateReview? current) =>
        reviewed is not null && reviewed == current;
}

public sealed record DiscoverSpeedObservation(string CandidateKey, double? DecodeTokensPerSecond,
    DateTime RecordedUtc, string WorkloadId, int WorkloadVersion)
{
    public DateTime? VerifiedUtc { get; init; }
    public string? ManagedFileName { get; init; }
    public CandidateUtilityReviewedPublisherPin? ReviewedPublisherPin { get; init; }
}

public sealed record DiscoverSpeedRead(string Status, DiscoverSpeedObservation? Observation = null);

internal sealed record DiscoverMeasuredReviewReceipt(DiscoverSpeedTarget Target, string? EvaluationJobId,
    DateTime? EvaluationCompletedUtc)
{
    internal GeneralChatCandidateReview? PinnedObservation { get; init; }
    internal string? EvaluationStatus { get; init; }
}

/// <summary>Local owner-review identities observed when the shortlisted measurements were requested.
/// This receipt cannot refresh Core evidence or authorize any model action.</summary>
internal sealed class DiscoverMeasuredShortlistScope
{
    internal const int ChoiceLimit = 50;
    internal const int ChoiceFilterLimit = 160;
    internal static DiscoverSpeedTarget[] AdditionalChoices(DiscoverSpeedTarget first,
        IEnumerable<string> matchingKeys, Func<string, DiscoverSpeedTarget?> read) =>
        matchingKeys.Distinct(StringComparer.Ordinal)
            .Where(key => key != first.CandidateKey)
            .Select(key => (Key: key, Target: read(key)))
            .Where(item => item.Target is { } target && target.CandidateKey == item.Key
                && AreDistinctFiles(first, target))
            .Select(item => item.Target!).ToArray();

    // Expose the saved publisher pin being selected, not a local path or proof
    // of which model a runtime used. The existing read still checks the exact file.
    internal static string DescribeSelectedFile(DiscoverSpeedTarget target, bool italian)
    {
        string size = target.LocalFile.SizeBytes.ToString("D", CultureInfo.InvariantCulture);
        return target.RepoId + " · " + target.LocalFile.FileName
            + (italian ? "\nDimensione esatta: " : "\nExact size: ") + size + " bytes"
            + (italian ? "\nPercorso nel repository: " : "\nRepository file: ") + target.RepoFilePath
            + (italian ? "\nRevisione del fornitore: " : "\nPublisher revision: ") + target.Revision
            + "\nSHA-256: " + target.Sha256;
    }

    private static bool AreDistinctFiles(DiscoverSpeedTarget first, DiscoverSpeedTarget second) =>
        !string.Equals(first.LocalFile.FileName, second.LocalFile.FileName, StringComparison.OrdinalIgnoreCase)
        && !string.Equals(first.Sha256, second.Sha256, StringComparison.OrdinalIgnoreCase);

    internal static (DiscoverSpeedTarget[] Items, bool HasMore) FilterChoices(
        IEnumerable<DiscoverSpeedTarget> choices, string filter)
    {
        string text = filter.Trim();
        if (text.Length > ChoiceFilterLimit) return ([], false);
        bool exactPin = ModelRevisionIdentity.IsValid(text);
        // Full pin searches cannot match unrelated names containing those bytes.
        // Partial text still filters the human-readable repository and filenames.
        bool Matches(DiscoverSpeedTarget target) => exactPin
            ? string.Equals(text, target.Revision, StringComparison.OrdinalIgnoreCase)
                || (text.Length == 64 && string.Equals(text, target.Sha256, StringComparison.OrdinalIgnoreCase))
            : text.Length == 0 || target.RepoId.Contains(text, StringComparison.OrdinalIgnoreCase)
                || target.LocalFile.FileName.Contains(text, StringComparison.OrdinalIgnoreCase)
                || target.RepoFilePath.Contains(text, StringComparison.OrdinalIgnoreCase);
        DiscoverSpeedTarget[] matches = choices.Where(Matches).Take(ChoiceLimit + 1).ToArray();
        return (matches.Take(ChoiceLimit).ToArray(), matches.Length > ChoiceLimit);
    }

    private readonly DiscoverMeasuredReviewReceipt[] _reviewed;
    private bool _retired;

    private DiscoverMeasuredShortlistScope(DiscoverMeasuredReviewReceipt[] reviewed) => _reviewed = reviewed;

    internal static DiscoverMeasuredShortlistScope? Capture(IReadOnlyList<DiscoverSpeedTarget> target,
        Func<string, DiscoverMeasuredReviewReceipt?> read, bool allowWithoutJob = false)
    {
        if (target.Count is < 1 or > 2 || (target.Count == 2
            && (target[0].CandidateKey == target[1].CandidateKey || !AreDistinctFiles(target[0], target[1]))))
            return null;
        var receipts = new DiscoverMeasuredReviewReceipt[target.Count];
        for (int index = 0; index < target.Count; index++)
        {
            DiscoverSpeedTarget expected = target[index];
            if (read(expected.CandidateKey) is not { } current || current.Target != expected
                || (allowWithoutJob ? current.PinnedObservation?.File != expected : string.IsNullOrEmpty(current.EvaluationJobId)))
                return null;
            receipts[index] = current;
        }
        return new(receipts);
    }

    internal bool MatchesCurrent(Func<string, DiscoverMeasuredReviewReceipt?> read)
    {
        if (_retired) return false;
        // An observed withdrawal or replacement ends this review. A later
        // equal snapshot cannot restore the custody of an earlier comparison.
        _retired = !_reviewed.All(item => read(item.Target.CandidateKey) == item);
        return !_retired;
    }

    internal static bool IsManualReviewFresh(DateTimeOffset? verifiedUtc, DateTimeOffset now) =>
        verifiedUtc is { } verified && verified.Offset == TimeSpan.Zero && now.Offset == TimeSpan.Zero
        && verified > DateTimeOffset.UnixEpoch && verified <= now && now - verified <= TimeSpan.FromMinutes(2);

    // The caller must pass the leader and timestamp admitted by MeasuredShortlistText.
    // The fresh proof bounds consent to open manual review, not future Chat throughput.
    internal GeneralChatCandidateReview? SelectManualReview(string? admittedLeader, DateTimeOffset? verifiedUtc,
        DateTimeOffset now, Func<string, DiscoverMeasuredReviewReceipt?> read)
    {
        if (admittedLeader is null || !IsManualReviewFresh(verifiedUtc, now) || !MatchesCurrent(read)) return null;
        return _reviewed.SingleOrDefault(item => item.Target.CandidateKey == admittedLeader) is { } receipt
            && receipt.PinnedObservation is { } pinned && pinned.File == receipt.Target ? pinned : null;
    }
}

public sealed record CandidateMeasuredShortlistRow(string CandidateKey, bool Reference,
    double DecodeTokensPerSecond, DateTimeOffset MeasuredUtc, bool MeetsPolicyMargin)
{
    public CandidateUtilityReviewedPublisherPin? ReviewedPublisherPin { get; init; }
    public string? UnmetLatencyMargin { get; init; }
    public JsonElement? MatchedLatency { get; init; }
}

public sealed record CandidateMeasuredShortlistRead(string Disposition, string ReasonCode,
    IReadOnlyList<CandidateMeasuredShortlistRow>? Items, DateTimeOffset? VerifiedUtc,
    string? WorkloadId, int? WorkloadVersion, string? ReviewCandidateKey)
{
    public CandidateComparisonEvidenceRecovery? EvidenceRecovery { get; init; }
    public string? EvidenceRecoveryChallengerKey { get; init; }
    public IReadOnlyList<CandidateShortlistEvidenceGap>? EvidenceRecoveryItems { get; init; }
    public JsonElement? HistoricalRuntime { get; init; }
    public string? EnvironmentDiagnostic { get; init; }
}

/// <summary>
/// Pure policy of the Model Hub "Discover" tab: task grouping from model metadata, fit badges, ranking,
/// motivated Fast/Balanced/Quality/Installed alternatives, the disk-space &amp; Store-edition gates,
/// and strict separation of hardware compatibility from measured speed/quality.
/// </summary>
public static class ModelDiscoverPolicy
{
    private const long GiB = 1024L * 1024 * 1024;
    private const long MinTightMarginBytes = 2 * GiB;

    public static IReadOnlyList<DiscoverTask> TaskOrder { get; } = new[]
    {
        DiscoverTask.Chat, DiscoverTask.Coding, DiscoverTask.Reasoning, DiscoverTask.Vision,
        DiscoverTask.Uncensored, DiscoverTask.Image, DiscoverTask.Video, DiscoverTask.Embeddings,
        DiscoverTask.Audio, DiscoverTask.More
    };

    public static DiscoverTask Classify(string? category, IEnumerable<string>? capabilityIds, string? contentProfileId)
    {
        string cat = (category ?? string.Empty).Trim().ToLowerInvariant();
        if (string.Equals(contentProfileId, ModelContentProfileIds.Uncensored, StringComparison.OrdinalIgnoreCase)
            || cat is "uncensored-roleplay" or "abliterated" or "uncensored")
            return DiscoverTask.Uncensored;

        var caps = new HashSet<string>(capabilityIds ?? Enumerable.Empty<string>(), StringComparer.OrdinalIgnoreCase);
        if (caps.Contains(ModelCapabilityIds.ImageGenerate) || caps.Contains(ModelCapabilityIds.ImageEdit)) return DiscoverTask.Image;
        if (caps.Contains(ModelCapabilityIds.VideoGenerate)) return DiscoverTask.Video;
        if (caps.Contains(ModelCapabilityIds.AudioTranscribe) || caps.Contains(ModelCapabilityIds.AudioSpeak) || caps.Contains(ModelCapabilityIds.AudioMusic))
            return DiscoverTask.Audio;
        if (caps.Contains(ModelCapabilityIds.DocumentsRag)) return DiscoverTask.Embeddings;
        if (caps.Contains(ModelCapabilityIds.Coding)) return DiscoverTask.Coding;
        if (caps.Contains(ModelCapabilityIds.Vision)) return DiscoverTask.Vision;
        if (caps.Contains(ModelCapabilityIds.Reasoning)) return DiscoverTask.Reasoning;
        if (caps.Contains(ModelCapabilityIds.GeneralChat)) return DiscoverTask.Chat;

        return cat switch
        {
            "coding" => DiscoverTask.Coding,
            "vision" => DiscoverTask.Vision,
            "reasoning" => DiscoverTask.Reasoning,
            "embedding" or "reranker" => DiscoverTask.Embeddings,
            "image" => DiscoverTask.Image,
            "video" => DiscoverTask.Video,
            "audio" => DiscoverTask.Audio,
            _ => DiscoverTask.Chat
        };
    }

    public static string TaskTitle(DiscoverTask task, bool italian) => task switch
    {
        DiscoverTask.Chat => italian ? "Chat e scrittura" : "Chat & writing",
        DiscoverTask.Coding => italian ? "Programmazione" : "Coding",
        DiscoverTask.Reasoning => italian ? "Ragionamento" : "Reasoning",
        DiscoverTask.Vision => italian ? "Visione (immagini in ingresso)" : "Vision (understands pictures)",
        DiscoverTask.Uncensored => italian ? "Senza filtri" : "Unfiltered",
        DiscoverTask.Image => italian ? "Creare immagini" : "Image creation",
        DiscoverTask.Video => italian ? "Creare video" : "Video creation",
        DiscoverTask.Embeddings => italian ? "Documenti e ricerca (RAG)" : "Documents & search (RAG)",
        DiscoverTask.Audio => italian ? "Audio, voce e musica" : "Audio, speech & music",
        _ => italian ? "Altro" : "More"
    };

    public static string TaskHint(DiscoverTask task, bool italian) => task switch
    {
        DiscoverTask.Uncensored => italian
            ? "Modelli che rispondono senza le solite limitazioni. Li scegli tu e te ne assumi la responsabilità."
            : "Models that answer without the usual safeguards. Your choice, your responsibility.",
        DiscoverTask.Embeddings => italian
            ? "Servono per cercare nei tuoi documenti (RAG), non per chiacchierare."
            : "These power search over your documents (RAG); they do not chat.",
        DiscoverTask.Audio => italian
            ? "Trascrizione vocale, sintesi vocale e generazione musicale usano motori locali dedicati."
            : "Speech transcription, voice synthesis, and music generation use dedicated local engines.",
        _ => string.Empty
    };

    public static string TaskAutomationId(DiscoverTask task) => "ModelHub_Discover_Filter_" + task;

    public static DiscoverFit FitFromEstimate(ModelHardwareFitEstimate? estimate)
    {
        if (estimate == null) return DiscoverFit.Unknown;
        return estimate.Tier switch
        {
            ModelHardwareFitTier.ExcellentFullGpu => DiscoverFit.RunsFast,
            ModelHardwareFitTier.FullGpuLikely => DiscoverFit.FitsGpu,
            ModelHardwareFitTier.PartialOffload or ModelHardwareFitTier.MultiGpuSplitPossible =>
                // The estimate and badge must use the same selected backend.
                // Legacy GpuDetected can be true for unusable hardware or miss AMD/Intel.
                estimate.PreferredGpuMemoryLimitBytes > 0 ? DiscoverFit.NeedsOffload : DiscoverFit.CpuOnly,
            ModelHardwareFitTier.NotRecommended => DiscoverFit.TooBig,
            _ => DiscoverFit.Unknown
        };
    }

    internal static DiscoverObservedDedicatedFit? ObserveDedicatedTextFit(long modelBytes,
        RuntimeManagerHardwareStatus? hardware, DateTime nowUtc)
    {
        ModelHardwareFitEstimate? fit = ModelHardwareFitEstimator.EstimateWithObservedDedicatedBudget(
            modelBytes, hardware, nowUtc, out RuntimeDedicatedVramHeadroom? sample);
        return fit is not null && sample is not null
            ? new(FitFromEstimate(fit), sample.RemainingBudgetBytes, sample.StatusCheckedUtc)
            : null;
    }

    internal static DiscoverObservedDedicatedFit? CurrentObservedDedicatedFit(DiscoverEntry entry, DateTime nowUtc) =>
        entry.ObservedDedicatedFit is { } sample && ModelHardwareFitEstimator.IsCurrentDedicatedStatusCheck(sample.StatusCheckedUtc, nowUtc)
            ? sample : null;

    internal static string BrowseFitLabel(DiscoverEntry entry, bool italian, DateTime nowUtc)
    {
        if (entry.SelectedVulkanCapacityUnconfirmed)
            return SelectedVulkanCapacityUnconfirmedLabel(italian);
        if (CurrentObservedDedicatedFit(entry, nowUtc) is { } sample)
            return DescribeObservedDedicatedFit(sample, italian);
        if (entry.ObservedDedicatedFit is not null)
            return ExpiredDedicatedFitLabel(italian);
        string label = FitLabel(entry.Fit, italian);
        if (entry.Fit == DiscoverFit.Unknown
            || entry.Task is not (DiscoverTask.Chat or DiscoverTask.Coding or DiscoverTask.Reasoning or DiscoverTask.Vision))
            return label;
        // A hardware capacity budget is not a current free-memory status check.
        return (italian ? "Stima di capacità (non in tempo reale): " : "Capacity estimate (not a live check): ") + label;
    }

    internal static string SelectedVulkanCapacityUnconfirmedLabel(bool italian) => italian
        ? "L’inventario attuale non conferma la capacità dedicata dell’adattatore Vulkan selezionato."
        : "The current inventory does not confirm the selected Vulkan adapter’s dedicated capacity.";

    internal static bool UsesOrdinaryTextFit(DiscoverTask task) =>
        task is DiscoverTask.Chat or DiscoverTask.Coding or DiscoverTask.Reasoning or DiscoverTask.Vision or DiscoverTask.Uncensored;

    /// <summary>A dated snapshot for the exact download plan, not a live check or admission decision.</summary>
    internal static string? DownloadPlanDedicatedFitLabel(long totalBytes,
        RuntimeManagerHardwareStatus? hardware, bool italian, DateTime reviewedUtc) =>
        ObserveDedicatedTextFit(totalBytes, hardware, reviewedUtc) is { } sample
            ? DescribeObservedDedicatedFit(sample, italian)
            : null;

    private static string DescribeObservedDedicatedFit(DiscoverObservedDedicatedFit sample, bool italian)
    {
        CultureInfo culture = CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
        string headroom = (sample.RemainingBudgetBytes / (1024d * 1024 * 1024)).ToString("0.##", culture) + " GiB";
        string fit = sample.Fit == DiscoverFit.TooBig
            ? (italian ? "Margine GPU/RAM insufficiente al controllo" : "Not enough GPU/RAM headroom at the check")
            : FitLabel(sample.Fit, italian);
        return (italian ? "Stima dal controllo dello stato: " : "Estimate from the status check: ") + fit
            + (italian ? " · Margine residuo di VRAM dedicata: " : " · Dedicated VRAM budget remaining: ") + headroom
            + " (" + (italian ? "controllo dello stato: " : "status checked: ") + sample.StatusCheckedUtc.ToString(italian ? "dd/MM/yyyy HH:mm:ss" : "yyyy-MM-dd HH:mm:ss", culture) + " UTC)";
    }

    internal static string ExpiredDedicatedFitLabel(bool italian) => italian
        ? "Controllo della VRAM scaduto; aggiorna per verificare di nuovo."
        : "VRAM status check expired; refresh to check again.";

    /// <summary>Hardware compatibility label ONLY (never claims unmeasured speed).</summary>
    public static string FitLabel(DiscoverFit fit, bool italian) => fit switch
    {
        DiscoverFit.RunsFast => italian ? "Entra comodamente nella GPU" : "Comfortable GPU fit",
        DiscoverFit.FitsGpu => italian ? "Entra nella GPU (margine ridotto)" : "Fits GPU (tight headroom)",
        DiscoverFit.NeedsOffload => italian ? "GPU + RAM (offload parziale)" : "GPU + RAM offload",
        DiscoverFit.CpuOnly => italian ? "Solo CPU/RAM" : "CPU/RAM only",
        DiscoverFit.TooBig => italian ? "Troppo grande per questo PC" : "Too big for this PC",
        _ => italian ? "Compatibilità da verificare" : "Fit not checked"
    };

    public static string FitGlyph(DiscoverFit fit) => fit switch
    {
        DiscoverFit.RunsFast => "✔",
        DiscoverFit.FitsGpu => "✔",
        DiscoverFit.NeedsOffload => "⚠",
        DiscoverFit.CpuOnly => "⚠",
        DiscoverFit.TooBig => "✖",
        _ => "?"
    };

    public static bool IsRunnable(DiscoverFit fit) => fit is DiscoverFit.RunsFast or DiscoverFit.FitsGpu
        or DiscoverFit.NeedsOffload or DiscoverFit.CpuOnly;

    /// <summary>Only the advisor's explicit local-file row can be bound to the local inventory.
    /// A remote candidate does not become installed based on its repository, quant, or similar name.
    /// Separately fetched advice must still describe the inventory observation; older unstamped advice is not a review.</summary>
    public static DiscoverLocalFile? BindInstalledFile(RecommendedModel model, IEnumerable<ManagedModelInfo>? inventory)
    {
        if (inventory is null || model.SourceKind != "installed" || model.SizeBasis != "exact_local_file"
            || model.EstimatedSizeBytes <= 0 ||
            model.InstalledObservationWriteUtc is not { Kind: DateTimeKind.Utc } observedUtc || observedUtc == default)
            return null;

        ManagedModelInfo? match = null;
        foreach (ManagedModelInfo file in inventory)
        {
            string name = file.FileName;
            if (string.IsNullOrEmpty(name) || name.Contains('/') || name.Contains('\\')
                || !name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase) || name.Length <= 5
                || !string.Equals(model.Id, "local:" + name[..^5], StringComparison.OrdinalIgnoreCase))
                continue;
            if (match is not null) return null;
            match = file;
        }

        return match is not null && match.SizeBytes == model.EstimatedSizeBytes
            && match.LastWriteTimeUtc.Kind == DateTimeKind.Utc && match.LastWriteTimeUtc == observedUtc
            && string.Equals(model.HuggingFaceRepoId ?? string.Empty, match.RepoId ?? string.Empty, StringComparison.Ordinal)
            && model.HasVisionProjector == !string.IsNullOrWhiteSpace(match.ProjectorFileName)
            && match.SplitSet is not { Complete: false }
            && !string.IsNullOrWhiteSpace(match.FilePath)
            ? new DiscoverLocalFile(match.FileName, match.FilePath, match.SizeBytes, match.LastWriteTimeUtc)
            : null;
    }

    /// <summary>Do not silently rebind an already rendered Use action after an inventory refresh.</summary>
    public static ManagedModelInfo? ResolveBoundInstalledFile(DiscoverLocalFile? binding, IEnumerable<ManagedModelInfo>? inventory)
    {
        if (binding is null || inventory is null) return null;
        ManagedModelInfo? match = null;
        foreach (ManagedModelInfo file in inventory)
        {
            if (!string.Equals(file.FileName, binding.FileName, StringComparison.OrdinalIgnoreCase)) continue;
            if (match is not null) return null;
            match = file;
        }

        return match is not null && string.Equals(match.FilePath, binding.FilePath, StringComparison.Ordinal)
            && match.SizeBytes == binding.SizeBytes && match.LastWriteTimeUtc == binding.LastWriteTimeUtc
            ? match : null;
    }

    internal static RoleProfile? SpecialistProfile(DiscoverTask task) => task switch
    {
        DiscoverTask.Coding => RoleProfile.Coding,
        DiscoverTask.Reasoning => RoleProfile.Reasoning,
        DiscoverTask.Vision => RoleProfile.Vision,
        _ => null
    };

    internal static DiscoverTaskProfileTarget? BindTaskProfile(DiscoverEntry entry, RecommendedModel? source,
        IEnumerable<ManagedModelInfo> inventory)
    {
        if (SpecialistProfile(entry.Task) is not { } role
            || ResolveSpecialistModel(entry, source, inventory) is not { } managed
            || (role == RoleProfile.Vision && string.IsNullOrWhiteSpace(managed.ProjectorFileName))
            || !TryTaskProfileParts(managed, out string? set, out string[] parts)) return null;
        return new(role, entry.LocalFile!, entry.RepoId, managed.ProjectorFileName, set, parts);
    }

    private static ManagedModelInfo? ResolveSpecialistModel(DiscoverEntry entry, RecommendedModel? source,
        IEnumerable<ManagedModelInfo> inventory)
    {
        if (source is not { ContentProfileId: ModelContentProfileIds.Standard, SourceKind: "installed" }
            || !entry.Installed || entry.SourceKind != "installed" || entry.Id != source.Id
            || entry.RepoId != source.HuggingFaceRepoId || entry.SizeBytes != source.EstimatedSizeBytes
            || Classify(source.Category, source.CapabilityIds, source.ContentProfileId) != entry.Task
            || entry.LocalFile is not { } shown || BindInstalledFile(source, inventory) != shown
            || !SafeShortlistFileName(shown.FileName) || GgufFileNaming.IsProjector(shown.FileName)) return null;
        return ResolveBoundInstalledFile(shown, inventory);
    }

    internal static bool MatchesTaskProfileInventory(DiscoverTaskProfileTarget target, IEnumerable<ManagedModelInfo> inventory)
        => ResolveBoundInstalledFile(target.File, inventory) is { } model
            && string.Equals(model.RepoId ?? string.Empty, target.RepoId, StringComparison.Ordinal)
            && model.ProjectorFileName == target.Projector
            && TryTaskProfileParts(model, out string? set, out string[] parts)
            && set == target.SetName && target.Parts.SequenceEqual(parts, StringComparer.Ordinal);

    private static bool TryTaskProfileParts(ManagedModelInfo model, out string? setName, out string[] parts)
    {
        setName = null;
        parts = Array.Empty<string>();
        if (!GgufFileNaming.TryParseSplitPart(model.FileName, out var first))
            return model.SplitSet is null && GgufFileNaming.IsSinglePrimaryTextWeight(model.FileName);
        if (first.Index != 1 || model.SplitSet is not
                { Complete: true, MissingPartIndexes.Count: 0, PartFileNames: { } names } set
            || set.PartCount != first.Total || set.PartCount is < 2 or > 120 || names.Count != set.PartCount
            || names[0] != model.FileName || string.IsNullOrWhiteSpace(set.SetName)) return false;
        for (int i = 0; i < names.Count; i++)
            if (!SafeShortlistFileName(names[i])
                || !GgufFileNaming.TryParseSplitPart(names[i], out var part)
                || part.Index != i + 1 || part.Total != first.Total || part.SetKey != first.SetKey) return false;
        setName = set.SetName;
        parts = names.ToArray();
        return true;
    }

    internal static bool CanChooseSpecialistInChat(DiscoverEntry entry, RecommendedModel? source,
        IEnumerable<ManagedModelInfo> inventory) =>
        source?.CapabilityIds?.Contains(ModelCapabilityIds.GeneralChat, StringComparer.Ordinal) == true
        && SpecialistProfile(entry.Task) is not null
        && ResolveSpecialistModel(entry, source, inventory) is { } model
        && TryTaskProfileParts(model, out _, out _);

    public static DiscoverSpeedTarget? BindVerifiedSpeed(DiscoverEntry entry,
        IEnumerable<ManagedModelInfo>? inventory, IEnumerable<ModelDiscoveryCandidate>? candidates) =>
        entry.BackendStatus == "ready" && IsRunnable(entry.Fit)
            ? BindDiscoverInstalledChatPublisherFile(entry, inventory, candidates) : null;

    // File integrity does not require a ready runtime, hardware fit, or a saved benchmark.
    // The pinned source and exact ordinary installed file are still verified by Core.
    internal static GeneralChatCandidateReview? BindDiscoverInstalledFileCheck(DiscoverEntry entry,
        IReadOnlyList<ManagedModelInfo> inventory, IReadOnlyList<ModelDiscoveryCandidate> candidates, DateTime nowUtc)
    {
        if (BindDiscoverInstalledChatPublisherFile(entry, inventory, candidates) is not { } target
            || BindGeneralChatReview(target.CandidateKey, target.LocalFile.FileName, candidates, inventory) is not { } review
            || review.File != target)
            return null;
        return CandidateManualChatReview.Eligible(
            candidates.Single(candidate => candidate.Key == target.CandidateKey), review, nowUtc);
    }

    private static DiscoverSpeedTarget? BindDiscoverInstalledChatPublisherFile(DiscoverEntry entry,
        IEnumerable<ManagedModelInfo>? inventory, IEnumerable<ModelDiscoveryCandidate>? candidates)
    {
        if (!entry.Installed || entry.SourceKind != "installed" || entry.Task != DiscoverTask.Chat
            || entry.LocalFile is not { } binding
            || candidates is null || ResolveBoundInstalledFile(binding, inventory) is not { SplitSet: null } local
            || !HasObservedManagedWeight(local) || local.Provenance is not { IntegrityStatus: "verified" } pin
            || !SafeShortlistFileName(local.FileName) || !GgufFileNaming.IsSinglePrimaryTextWeight(local.FileName)
            || string.IsNullOrEmpty(pin.RepoFilePath) || !GgufFileNaming.IsSinglePrimaryTextWeight(pin.RepoFilePath)
            || !string.Equals(pin.RepoFilePath.Split('/')[^1], local.FileName, StringComparison.Ordinal)
            || pin.SizeBytes != local.SizeBytes || pin.FileLastWriteUtc != local.LastWriteTimeUtc
            || !IsCanonicalDigest(pin.ExpectedSha256) || pin.ComputedSha256 != pin.ExpectedSha256
            || string.IsNullOrEmpty(pin.PinnedSourceUrl)
            || string.IsNullOrEmpty(pin.RepoId) || pin.RepoId != entry.RepoId
            || ModelRevisionIdentity.Normalize(pin.Revision) is not { } revision || revision != pin.Revision)
            return null;

        var matching = candidates.Where(candidate =>
            candidate.Provider == "huggingface" && candidate.ProviderAdapterVersion == 1
            && HasActiveDiscoveryLifecycle(candidate)
            && IsCanonicalDigest(candidate.Key) && candidate.RepoId == pin.RepoId
            && candidate.Revision == revision && candidate.RepoFilePath == pin.RepoFilePath
            && candidate.PinnedUrl == pin.PinnedSourceUrl && candidate.DeclaredSizeBytes == local.SizeBytes
            && candidate.DeclaredSha256 == pin.ExpectedSha256).Take(2).ToArray();
        if (matching.Length != 1
            || !GeneralChatPublisherPipeline.AllowsGeneralChat(matching[0].DeclaredPipelineTag)
            || candidates.Count(candidate => candidate.Key == matching[0].Key) != 1) return null;
        return new DiscoverSpeedTarget(matching[0].Key, binding, pin.RepoId, revision,
            pin.RepoFilePath, pin.PinnedSourceUrl, pin.ExpectedSha256!);
    }

    // An explicit ignore marker is authoritative even when a retained catalogue
    // row still carries the generic active disposition.
    private static bool HasActiveDiscoveryLifecycle(ModelDiscoveryCandidate candidate) =>
        candidate is { Lifecycle: "Candidate", Disposition: "active", IgnoredUtc: null };

    private static bool IsCanonicalDigest(string? value) => value is { Length: 64 }
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    public static bool IsVerifiedSpeedFor(DiscoverSpeedTarget target, DiscoverSpeedRead result, DateTime requestedUtc, DateTime receivedUtc) =>
        result is { Status: "measured", Observation: { DecodeTokensPerSecond: { } rate } observation }
        && double.IsFinite(rate) && rate > 0 && MatchesSpeedScope(target, observation, requestedUtc, receivedUtc);

    public static bool IsCensoredSpeedFor(DiscoverSpeedTarget target, DiscoverSpeedRead result, DateTime requestedUtc, DateTime receivedUtc) =>
        result is { Status: "censored", Observation: { DecodeTokensPerSecond: null } observation }
        && MatchesSpeedScope(target, observation, requestedUtc, receivedUtc);

    private static bool MatchesSpeedScope(DiscoverSpeedTarget target, DiscoverSpeedObservation observation, DateTime requestedUtc, DateTime receivedUtc)
        => observation.CandidateKey == target.CandidateKey
            && string.Equals(observation.ManagedFileName, target.LocalFile.FileName, StringComparison.Ordinal)
            && observation.ReviewedPublisherPin is { } reviewed && reviewed.IsValid()
            && reviewed.Matches(target.Sha256, target.LocalFile.SizeBytes)
            && requestedUtc.Kind == DateTimeKind.Utc && receivedUtc.Kind == DateTimeKind.Utc
            && observation.VerifiedUtc is { Kind: DateTimeKind.Utc } verified
            && requestedUtc <= verified && verified <= receivedUtc
            && observation.RecordedUtc.Kind == DateTimeKind.Utc
            && observation.RecordedUtc > DateTime.UnixEpoch && observation.RecordedUtc <= verified
            && observation.WorkloadId == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId
            && observation.WorkloadVersion == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion;

    // A terminal status only invalidates an advisory result for the affected candidate and
    // compatible workload. It is not itself a measurement or permission to benchmark again.
    public static bool InvalidatesVerifiedSpeedHint(string candidateKey, CandidateEvaluationJobStatus status)
    {
        if (!IsCanonicalDigest(candidateKey) || status.CandidateKey != candidateKey
            || status.Status?.Trim().ToLowerInvariant() is not ("completed" or "failed" or "cancelled" or "interrupted" or "unavailable"))
            return false;
        return (status.PerformanceWorkloadId is null && status.PerformanceWorkloadVersion is null)
            || (status.PerformanceWorkloadId == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId
                && status.PerformanceWorkloadVersion == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion);
    }

    private static bool HasObservedManagedWeight(ManagedModelInfo local) =>
        local.SizeBytes > 0 && !string.IsNullOrWhiteSpace(local.FilePath)
        && local.LastWriteTimeUtc.Kind == DateTimeKind.Utc && local.LastWriteTimeUtc > DateTime.UnixEpoch;

    private static bool SafeShortlistFileName(string name) =>
        name is { Length: > 5 and <= 240 } && name.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
        && !name.Any(c => c is '/' or '\\' or ':' || char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format);

    public static DiscoverSpeedTarget? BindShortlistChallenger(ModelDiscoveryCandidate candidate, string fileName,
        IEnumerable<ManagedModelInfo> inventory)
    {
        if (!SafeShortlistFileName(fileName) || !GgufFileNaming.IsSinglePrimaryTextWeight(fileName)
            || string.IsNullOrWhiteSpace(candidate.RepoFilePath) || !GgufFileNaming.IsSinglePrimaryTextWeight(candidate.RepoFilePath)
            || candidate.RepoFilePath.Split('/')[^1] != fileName
            || string.IsNullOrWhiteSpace(candidate.RepoId) || string.IsNullOrWhiteSpace(candidate.PinnedUrl)
            || ModelRevisionIdentity.Normalize(candidate.Revision) is not { } revision || revision != candidate.Revision
            || !IsCanonicalDigest(candidate.Key) || candidate.Provider != "huggingface"
            || candidate.ProviderAdapterVersion != 1 || !HasActiveDiscoveryLifecycle(candidate)
            || !IsCanonicalDigest(candidate.DeclaredSha256)) return null;
        var matches = inventory.Where(file => string.Equals(file.FileName, fileName, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (matches.Length != 1 || matches[0] is not { SplitSet: null, Provenance: { IntegrityStatus: "verified" } pin } local
            || local.FileName != fileName || !HasObservedManagedWeight(local)
            || pin.SizeBytes != local.SizeBytes || pin.FileLastWriteUtc != local.LastWriteTimeUtc
            || candidate.DeclaredSizeBytes != local.SizeBytes || candidate.DeclaredSha256 != pin.ExpectedSha256
            || pin.ExpectedSha256 != pin.ComputedSha256 || candidate.PinnedUrl != pin.PinnedSourceUrl
            || candidate.RepoId != pin.RepoId || candidate.Revision != pin.Revision || candidate.RepoFilePath != pin.RepoFilePath)
            return null;
        return new(candidate.Key, new(local.FileName, local.FilePath, local.SizeBytes, local.LastWriteTimeUtc),
            candidate.RepoId, candidate.Revision, candidate.RepoFilePath, candidate.PinnedUrl, candidate.DeclaredSha256!);
    }

    internal static GeneralChatCandidateReview? BindGeneralChatReview(string candidateKey, string managedFileName,
        IEnumerable<ModelDiscoveryCandidate> candidates, IReadOnlyList<ManagedModelInfo> inventory)
    {
        ModelDiscoveryCandidate[] matches = candidates.Where(candidate => candidate.Key == candidateKey).Take(2).ToArray();
        if (matches.Length != 1 || string.IsNullOrEmpty(matches[0].RepoFilePath)
            || ModelRevisionIdentity.Normalize(matches[0].Revision) != matches[0].Revision
            || BindShortlistChallenger(matches[0], managedFileName, inventory) is not { } target)
            return null;

        var provenance = inventory.First(file => file.FileName == managedFileName).Provenance!;
        var candidate = matches[0];
        return new(target, candidate.LastSeenUtc, candidate.DeclaredLicense, provenance.LicenseMetadataStatus,
            provenance.PublisherDeclaredLicense, provenance.MetadataObservedUtc,
            provenance.ReviewRequired, provenance.ReviewAcknowledged, provenance.ReviewAcknowledgedUtc)
        {
            PublisherPublicUngated = candidate.PublicUngatedVerified,
            PublisherPipeline = candidate.DeclaredPipelineTag,
            PublisherArchitecture = candidate.DeclaredArchitecture,
            // Capture a value, not the mutable catalog list. A reorder is not new publisher evidence.
            PublisherTags = System.Text.Json.JsonSerializer.Serialize(candidate.DeclaredTags?
                .Distinct(StringComparer.Ordinal).OrderBy(tag => tag, StringComparer.Ordinal))
        };
    }

    // Old measurements can be useful, but the byte/configuration verification
    // must belong to this request to be published as comparable evidence.
    private static bool VerificationBelongsToRead(DateTimeOffset? verified,
        DateTimeOffset requestedUtc, DateTimeOffset receivedUtc) =>
        verified is { } observed && observed.Offset == TimeSpan.Zero
        && requestedUtc.Offset == TimeSpan.Zero && receivedUtc.Offset == TimeSpan.Zero
        && requestedUtc > DateTimeOffset.UnixEpoch && requestedUtc <= observed && observed <= receivedUtc;

    internal static CandidateMeasuredShortlistRead BindShortlistVerificationToRead(
        CandidateMeasuredShortlistRead response, DateTimeOffset requestedUtc, DateTimeOffset receivedUtc) =>
        (response.Items is { Count: > 0 } || response.EvidenceRecoveryItems is not null)
        && !VerificationBelongsToRead(response.VerifiedUtc, requestedUtc, receivedUtc)
            ? new("NoWinner", "measurement_time_inconsistent", [], null, null, null, null)
            : response;

    internal static CandidateUtilityComparisonResponse BindPairVerificationToRead(
        CandidateUtilityComparisonResponse response, DateTimeOffset requestedUtc, DateTimeOffset receivedUtc) =>
        response.DecodeSpeed is { } speed && !VerificationBelongsToRead(speed.VerifiedUtc, requestedUtc, receivedUtc)
            ? response with { DecodeSpeed = null }
            : response;

    public static string MeasuredShortlistText(CandidateMeasuredShortlistRead response, string challengerKey,
        DateTimeOffset now, bool italian) =>
        MeasuredShortlistText(response, new[] { new CandidateUtilityComparisonRequest(challengerKey, string.Empty) }, now, italian);

    public static string MeasuredShortlistText(CandidateMeasuredShortlistRead response,
        IReadOnlyList<CandidateUtilityComparisonRequest> challengers, DateTimeOffset now, bool italian) =>
        MeasuredShortlistText(response, challengers, now, italian, out _);

    internal static string MeasuredShortlistText(CandidateMeasuredShortlistRead response,
        IReadOnlyList<CandidateUtilityComparisonRequest> challengers, DateTimeOffset now, bool italian,
        out string? reviewCandidateKey) =>
        MeasuredShortlistText(response, challengers, now, italian, out reviewCandidateKey, out _);

    internal static string MeasuredShortlistText(CandidateMeasuredShortlistRead response,
        IReadOnlyList<CandidateUtilityComparisonRequest> challengers, DateTimeOffset now, bool italian,
        out string? reviewCandidateKey, out bool admitted)
    {
        reviewCandidateKey = null;
        admitted = false;
        string Text(string en, string it) => italian ? it : en;
        string noWinner = Text("No winner.", "Nessun vincitore.");
        string noChange = Text(" No activation, recommendation or routing change.", " Nessuna attivazione, raccomandazione o modifica dell'instradamento.");
        string unavailable = Text(" Comparable verified evidence is unavailable.", " Non sono disponibili prove verificate comparabili.");
        string reason = response.ReasonCode switch
        {
            "active_reference_unavailable" => Text(" There is no verified active comparison reference.",
                " Non c’è un riferimento attivo verificato per il confronto."),
            "policy_not_configured" => Text(" No explicit comparison policy is configured.",
                " Non sono configurati criteri espliciti di confronto."),
            "comparison_core_changed" => Text(" The local Core that supplied the reviewed inventory changed. Refresh Model Hub before trying again.",
                " Il Core locale che ha fornito l’inventario esaminato è cambiato. Aggiorna il Centro modelli prima di riprovare."),
            "quality_insufficient_runs" => Text(" The comparison lacks enough matching quality runs.",
                " Il confronto non dispone di abbastanza prove di qualità comparabili."),
            "quality_below_reliability_floor" => Text(" At least one model fell below the required reliability threshold.",
                " Almeno un modello non ha raggiunto la soglia di affidabilità richiesta."),
            "candidate_quality_below_incumbent" => Text(" A challenger was less reliable than the comparison reference.",
                " Un candidato si è dimostrato meno affidabile del modello di riferimento."),
            "performance_evidence_incomplete_or_incomparable" => Text(" The comparison lacks a complete comparable performance result.",
                " Il confronto non dispone di un risultato prestazionale completo e comparabile."),
            "performance_cache_conditions_differ" => Text(" A matched test repetition reported different prompt reuse conditions. Its timings cannot be compared.",
                " In una ripetizione abbinata è stato riportato un riuso del prompt diverso tra i modelli. I tempi non sono confrontabili."),
            "performance_cache_conditions_unverified" => Text(" At least one matched repetition did not confirm comparable prompt reuse. No relative speed or winner is verified.",
                " Almeno una ripetizione abbinata non ha confermato un riuso confrontabile del prompt. Non è stato verificato alcun vantaggio di velocità né un vincitore."),
            "shortlist_decode_measurement_unavailable" => Text(" The latency margins were met, but a comparable generation speed could not be verified.",
                " I margini di latenza sono stati raggiunti, ma non è stato possibile verificare una velocità di generazione comparabile."),
            "completion_latency_censored" => Text(" At least one response reached the test's answer limit. Completion times cannot be compared.",
                " Almeno una risposta ha raggiunto il limite del test. I tempi di completamento non sono confrontabili."),
            "candidate_does_not_meet_reference_margin" => Text(" The configured latency margins were not met.",
                " I margini di latenza configurati non sono stati raggiunti."),
            "not_current_trending_cohort" or "trending_cohort_changed" =>
                Text(" Refresh Trending and choose current Standard-lane candidates.",
                    " Aggiorna Tendenze e scegli candidati Standard della ricerca corrente."),
            "trending_publisher_pin_mismatch" =>
                Text(" The installed model does not match the publisher file currently listed in Trending.",
                    " Il modello installato non corrisponde al file del publisher attualmente in Tendenze."),
            "shortlist_reviewed_pin_missing" or "shortlist_reviewed_pin_changed" =>
                Text(" The selected publisher file could not be confirmed. Refresh the Model Hub and reopen the comparison.",
                    " Non è stato possibile confermare il file del publisher selezionato. Aggiorna il Model Hub e riapri il confronto."),
            "shortlist_requires_standard_candidate" =>
                Text(" Choose a Standard-lane model whose licence does not require separate review.",
                    " Scegli un modello della corsia Standard con una licenza che non richiede una revisione separata."),
            "installed_candidate_unavailable" or "publisher_pin_unavailable" or "comparison_identity_changed" =>
                Text(" The installed model could not be verified.", " Non è stato possibile verificare il modello installato."),
            "comparison_ledger_retention_limit" => Text(
                " The local measurement history is at its retention limit, so earlier attempts cannot be ruled out. Repeating the same evaluation will not make this comparison complete.",
                " La cronologia locale delle misure ha raggiunto il limite di conservazione e non è possibile escludere prove precedenti. Ripetere la stessa valutazione non rende completo questo confronto."),
            "measurement_time_inconsistent" => Text(" Measurement times are inconsistent with the local clock.", " Gli orari delle misurazioni non sono coerenti con l’orologio del PC."),
            "candidate_and_reference_are_not_distinct" =>
                Text(" Choose a different model file. Two names for the same model cannot be compared.",
                    " Scegli un file modello diverso. Due nomi per lo stesso modello non si possono confrontare."),
            "comparison_scope_changed" or "comparison_environment_not_exact" =>
                Text(" The comparison conditions do not match or have changed.", " Le condizioni del confronto non coincidono o sono cambiate."),
            "multiple_policy_qualified" => Text(" More than one challenger meets the policy.", " Più di un candidato rispetta i criteri."),
            "measured_throughput_tied" => Text(" The measured speeds are equal.", " Le velocità misurate sono uguali."),
            "no_unique_policy_qualified_leader" => Text(" The measurements do not identify a unique faster challenger that meets the policy.", " Nessun risultato dimostra che il candidato sia più veloce e rispetti i criteri."),
            "shortlist_byte_budget_exceeded" or "shortlist_time_budget_exceeded" =>
                Text(" The review exceeded its verification limits.", " La revisione ha superato i limiti di verifica."),
            _ => unavailable
        };

        if (challengers.Count is < 1 or > 2 || challengers.Any(item => !IsCanonicalDigest(item.CandidateKey)
                || (challengers.Count > 1 || item.ManagedFileName.Length > 0) && !SafeShortlistFileName(item.ManagedFileName))
            || challengers.Select(item => item.CandidateKey).Distinct(StringComparer.Ordinal).Count() != challengers.Count
            || challengers.Select(item => item.ManagedFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != challengers.Count)
            return noWinner + unavailable + noChange;
        if (response.EnvironmentDiagnostic is { } diagnostic)
        {
            // Diagnostics may explain only an exactly scoped refusal. Never
            // combine them with rankings, recovery or a manual review ticket.
            if (response is not { Disposition: "NoWinner", ReasonCode: "comparison_environment_not_exact",
                    Items.Count: 0, VerifiedUtc: null, ReviewCandidateKey: null, EvidenceRecovery: null,
                    EvidenceRecoveryChallengerKey: null, EvidenceRecoveryItems: null, HistoricalRuntime: null,
                    WorkloadId: null, WorkloadVersion: null }
                || challengers.Any(item => !SafeShortlistFileName(item.ManagedFileName)
                    || CandidateUtilityReviewedPublisherPin.FromRequest(item) is null)
                || challengers.Select(item => item.ReviewedPublisherSha256).Distinct(StringComparer.Ordinal).Count() != challengers.Count)
                return noWinner + unavailable + noChange;
            string detail = diagnostic switch
            {
                "launch_configuration_mismatch" => Text(" The verified reference is running with different launch settings from the saved evidence.",
                    " Il riferimento verificato usa impostazioni di avvio diverse da quelle delle prove salvate."),
                "host_attestation_unavailable" => Text(" PaRuX could not verify the current hardware and runtime. It cannot tell whether the historical setup matches.",
                    " PaRuX non ha potuto verificare hardware e runtime attuali e non può stabilire se coincidano con quelli delle prove storiche."),
                "hardware_changed" => Text(" The verified device profile differs from the saved evidence. This includes hardware, driver and system changes.",
                    " Il profilo verificato del dispositivo è diverso da quello delle prove salvate. Include hardware, driver e sistema."),
                "runtime_changed" => Text(" The verified text runtime version differs from the one used for the saved evidence.",
                    " La versione verificata del runtime testuale è diversa da quella usata per le prove salvate."),
                "runtime_dependencies_changed" => Text(" The verified text runtime files differ from those used for the saved evidence.",
                    " I file verificati del runtime testuale sono diversi da quelli usati per le prove salvate."),
                _ => unavailable
            };
            return noWinner + detail + noChange;
        }

        if (response.ReasonCode == CandidateShortlistEvidenceGap.CohortReason || response.EvidenceRecoveryItems is not null)
        {
            if (response is not { Disposition: "NoWinner", ReasonCode: CandidateShortlistEvidenceGap.CohortReason,
                    Items.Count: 0, ReviewCandidateKey: null, EvidenceRecovery: null, EvidenceRecoveryChallengerKey: null,
                    EvidenceRecoveryItems: { Count: 2 } gaps }
                || challengers.Count != 2
                || response.WorkloadId != CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId
                || response.WorkloadVersion != CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion
                || response.VerifiedUtc is not { } checkedAt
                || !DiscoverMeasuredShortlistScope.IsManualReviewFresh(checkedAt, now))
                return noWinner + unavailable + noChange;
            var repairs = new string[2];
            string? firstDigest = null;
            for (int i = 0; i < challengers.Count; i++)
            {
                CandidateUtilityComparisonRequest chosen = challengers[i];
                if (gaps[i] is not { } gap || gap.CandidateKey != chosen.CandidateKey
                    || CandidateUtilityReviewedPublisherPin.FromRequest(chosen) is not { } pin
                    || gap.ReviewedPublisherPin != pin || (i != 0 && firstDigest == pin.Sha256)
                    || ComparisonEvidenceRecoveryText(gap.ReasonCode, gap.Recovery, chosen.ManagedFileName, italian) is not { } repair)
                    return noWinner + unavailable + noChange;
                firstDigest ??= pin.Sha256;
                repairs[i] = repair;
            }
            if (gaps.All(gap => gap.Recovery.Side == "incumbent") && gaps[0].Recovery == gaps[1].Recovery)
                return noWinner + unavailable + noChange;
            admitted = true;
            return noWinner + Text(" Both comparisons need evidence. Verified at ", " Entrambi i confronti richiedono prove. Verifica del ")
                + checkedAt.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) + ":\n"
                + string.Join("\n", repairs) + "\n" + noChange.TrimStart();
        }
        if (response.Disposition == "NoWinner" && response.Items is { Count: 0 } && response.ReviewCandidateKey is null)
        {
            if (response.VerifiedUtc is not null || response.WorkloadId is not null || response.WorkloadVersion is not null)
                return noWinner + unavailable + noChange;
            CandidateUtilityComparisonRequest? affected = challengers.SingleOrDefault(item =>
                item.CandidateKey == response.EvidenceRecoveryChallengerKey);
            bool appropriateSide = response.EvidenceRecovery?.Side == "incumbent"
                ? response.EvidenceRecoveryChallengerKey is null
                : affected is not null && SafeShortlistFileName(affected.ManagedFileName);
            string? recovery = appropriateSide
                ? ComparisonEvidenceRecoveryText(response.ReasonCode, response.EvidenceRecovery, affected?.ManagedFileName, italian)
                : null;
            string guidance = response is { ReasonCode: "active_reference_unavailable" or "policy_not_configured",
                    VerifiedUtc: null, WorkloadId: null, WorkloadVersion: null, EvidenceRecovery: null,
                    EvidenceRecoveryChallengerKey: null }
                ? Text(" To check one installed file separately, open its Discover card and choose Check measured speed.",
                    " Per verificare separatamente un file installato, apri la scheda in Scopri e scegli Verifica velocità misurata.")
                : string.Empty;
            // The generic explanation is safe to show, but an orphaned or
            // contradictory recovery must not settle a reviewed batch.
            admitted = recovery is not null
                || response is { EvidenceRecovery: null, EvidenceRecoveryChallengerKey: null };
            return noWinner + (recovery is null ? reason : " " + recovery) + guidance + noChange;
        }
        if (response.Disposition is not ("NoWinner" or "ReviewOnly") || response.Items is not { } rows
            || rows.Count != challengers.Count + 1
            || response.EvidenceRecovery is not null || response.EvidenceRecoveryChallengerKey is not null
            || response.WorkloadId != CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadId
            || response.WorkloadVersion != CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadVersion
            || response.VerifiedUtc is not { } verified || verified <= DateTimeOffset.UnixEpoch || verified > now
            || rows.Any(row => row is null || !IsCanonicalDigest(row.CandidateKey) ||
                !double.IsFinite(row.DecodeTokensPerSecond) || row.DecodeTokensPerSecond <= 0 ||
                row.MeasuredUtc <= DateTimeOffset.UnixEpoch || row.MeasuredUtc > verified)
            || rows.Select(row => row.CandidateKey).Distinct(StringComparer.Ordinal).Count() != rows.Count
            || rows.Where((row, i) => i > 0 && rows[i - 1].DecodeTokensPerSecond < row.DecodeTokensPerSecond).Any()
            || rows.Count(row => row.Reference) != 1)
            return noWinner + unavailable + noChange;

        var byKey = challengers.ToDictionary(item => item.CandidateKey, StringComparer.Ordinal);
        var reference = rows.Single(row => row.Reference);
        if (byKey.ContainsKey(reference.CandidateKey) || reference.MeetsPolicyMargin
            || reference.ReviewedPublisherPin is not null || reference.UnmetLatencyMargin is not null
            || rows.Any(row => !row.Reference && (!byKey.TryGetValue(row.CandidateKey, out var selected)
                || CandidateUtilityReviewedPublisherPin.FromRequest(selected) is not { } expected
                || row.ReviewedPublisherPin != expected
                || (row.MeetsPolicyMargin ? row.UnmetLatencyMargin is not null
                    : row.UnmetLatencyMargin is not ("first_token" or "completion" or "both"))))
            || rows.Where(row => !row.Reference).Select(row => row.ReviewedPublisherPin!.Sha256)
                .Distinct(StringComparer.Ordinal).Count() != challengers.Count)
            return noWinner + unavailable + noChange;
        bool reviewable = response.Disposition == "ReviewOnly";
        bool uniqueLeader = rows[0].DecodeTokensPerSecond > rows[1].DecodeTokensPerSecond;
        int eligibleCount = rows.Count(row => row.MeetsPolicyMargin);
        bool hasReviewLeader = uniqueLeader && eligibleCount == 1 && rows[0].MeetsPolicyMargin;
        string expectedReason = hasReviewLeader ? "one_meets_policy_for_review"
            : !uniqueLeader ? "measured_throughput_tied"
            : eligibleCount > 1 ? "multiple_policy_qualified" : "no_unique_policy_qualified_leader";
        if (reviewable != hasReviewLeader || response.ReasonCode != expectedReason
            || response.ReviewCandidateKey != (hasReviewLeader ? rows[0].CandidateKey : null))
            return noWinner + unavailable + noChange;

        // Offer a handoff for review only after admitting the exact measured rows and their pins.
        bool expiredReview = reviewable && !DiscoverMeasuredShortlistScope.IsManualReviewFresh(verified, now);
        admitted = !expiredReview;
        reviewCandidateKey = reviewable && !expiredReview ? rows[0].CandidateKey : null;

        // Interpret only the already verified ordered rows. Empty or contradictory
        // receipts must never acquire a diagnosis from a row that was not admitted.
        string measuredReason = expectedReason switch
        {
            "measured_throughput_tied" when rows[^1].DecodeTokensPerSecond < rows[0].DecodeTokensPerSecond =>
                Text(" The fastest recorded speeds are tied.",
                    " Le velocità registrate più alte sono a pari merito."),
            "no_unique_policy_qualified_leader" when rows[0].Reference =>
                Text(" The reference model recorded the highest generation speed in this comparison.",
                    " Il modello di riferimento ha registrato la velocità di generazione più alta in questo confronto."),
            "no_unique_policy_qualified_leader" when rows[0].UnmetLatencyMargin is not null =>
                Text(" The fastest challenger did not meet the configured latency margins.",
                    " Il candidato più veloce non ha rispettato i margini di latenza configurati."),
            _ => reason
        };

        CultureInfo rateCulture = italian ? CultureInfo.GetCultureInfo("it-IT") : CultureInfo.InvariantCulture;
        string CompactRate(double rate) => rate.ToString("0.##", rateCulture);
        string DisplayRate(CandidateMeasuredShortlistRow row)
        {
            double rate = row.DecodeTokensPerSecond;
            string compact = CompactRate(rate);
            // Do not make a positive measurement display as zero or make
            // different verified rates look tied at the compact precision.
            return compact == "0" || rows.Any(other => other.DecodeTokensPerSecond != rate
                && CompactRate(other.DecodeTokensPerSecond) == compact)
                ? rate.ToString("G", rateCulture)
                : compact;
        }

        var latency = rows.Select(row => ReadHistoricalShortlistLatency(row.MatchedLatency)).ToArray();
        bool showLatency = admitted && DiscoverMeasuredShortlistScope.IsManualReviewFresh(verified, now)
            && latency.All(measurement => measurement.HasValue);
        string Metric(double value)
        {
            string compact = value.ToString("0.##", rateCulture);
            return compact == "0" ? value.ToString("G", rateCulture) : compact;
        }

        string Entry(CandidateMeasuredShortlistRow row, int index)
        {
            string label = row.Reference ? Text("Comparison reference", "Modello di riferimento")
                : Text("Installed challenger", "Candidato installato");
            if (!row.Reference && byKey[row.CandidateKey].ManagedFileName is { Length: > 0 } name)
                label += " " + name;
            string margin = row.UnmetLatencyMargin switch
            {
                null when row.MeetsPolicyMargin => Text(", configured comparison margin met", ", margine di confronto configurato raggiunto"),
                "first_token" => Text(", time-to-first-token margin not met", ", margine al primo token non raggiunto"),
                "completion" => Text(", response-completion margin not met", ", margine a risposta completata non raggiunto"),
                "both" => Text(", neither latency margin met", ", nessuno dei due margini di latenza raggiunto"),
                _ => string.Empty
            };
            string waiting = showLatency && latency[index] is { } timing
                ? Text("; mean first token: ", "; tempo medio al primo token: ") + Metric(timing.FirstToken) + " ms"
                    + Text(", mean completion: ", ", tempo medio per la risposta completa: ") + Metric(timing.Completion) + " ms"
                : string.Empty;
            return label + ": " + DisplayRate(row)
                + " tok/s (" + row.MeasuredUtc.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture) + margin + ")" + waiting;
        }
        string outcome = expiredReview
            ? noWinner + Text(" This comparison is no longer current. Reopen the comparison before reviewing a model.",
                " Il confronto non è più attuale. Riapri il confronto prima di esaminare un modello.")
            : reviewable ? Text("Eligible for human review only.", "Idoneo solo alla revisione umana.") : noWinner + measuredReason;
        return outcome
            + Text(" Historical decode measurements", " Misure storiche della velocità di generazione")
            + " (" + verified.ToUniversalTime().ToString("u", CultureInfo.InvariantCulture) + "): "
            + string.Join("; ", rows.Select(Entry)) + "."
            + (showLatency ? Text(" Latencies average three matching saved repetitions. This is not a live response-time test.",
                " Le latenze sono medie di tre ripetizioni salvate comparabili. Non sono tempi di risposta misurati dal vivo.") : string.Empty)
            + (admitted ? HistoricalShortlistRuntimeText(response.HistoricalRuntime, italian) : string.Empty) + noChange;
    }

    private static (double FirstToken, double Completion)? ReadHistoricalShortlistLatency(JsonElement? evidence)
    {
        if (evidence is not { ValueKind: JsonValueKind.Object } record) return null;
        int? repetitions = null;
        double? first = null, completion = null;
        foreach (JsonProperty property in record.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Number) return null;
            if (property.NameEquals("repetitions") && repetitions is null && property.Value.TryGetInt32(out int count))
                repetitions = count;
            else if (property.NameEquals("meanTimeToFirstTokenMilliseconds") && first is null
                && property.Value.TryGetDouble(out double ttft))
                first = ttft;
            else if (property.NameEquals("meanCompletionMilliseconds") && completion is null
                && property.Value.TryGetDouble(out double elapsed))
                completion = elapsed;
            else return null;
        }
        // Display only plausible bounded values from the known workload.
        return repetitions == CandidateEvaluationScope.ChatInstructionFollowingPerformanceWorkloadRepetitions
            && first is > 0 and <= 120_000 and double firstMs
            && completion is > 0 and <= 120_000 and double completionMs && firstMs <= completionMs
            ? (firstMs, completionMs) : null;
    }

    private static string HistoricalShortlistRuntimeText(JsonElement? evidence, bool italian)
    {
        if (evidence is not { ValueKind: JsonValueKind.Object } record) return string.Empty;
        string? backend = null;
        int? build = null;
        try
        {
            foreach (JsonProperty property in record.EnumerateObject())
            {
                if (property.NameEquals("backend") && backend is null && property.Value.ValueKind == JsonValueKind.String)
                    backend = property.Value.GetString();
                else if (property.NameEquals("buildNumber") && build is null
                    && property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out int number))
                    build = number;
                else return string.Empty;
            }
        }
        catch (InvalidOperationException) { return string.Empty; }

        if (build is not (> 0 and <= 999_999_999 and int verifiedBuild) || backend is not ("text-cuda" or "text-vulkan"))
            return string.Empty;
        string runtime = (backend == "text-cuda" ? "CUDA" : "Vulkan") + " b"
            + verifiedBuild.ToString(CultureInfo.InvariantCulture);
        return (italian ? " Runtime registrato nelle prove di testo: " : " Runtime recorded in the text tests: ") + runtime
            + (italian ? ". Non verifica la compatibilità del runtime attivo, l’offload o la modalità Vision."
                : ". This does not verify active runtime compatibility, offload, or Vision support.");
    }

    internal static string? ComparisonEvidenceRecoveryText(string reason, CandidateComparisonEvidenceRecovery? evidence,
        string? exactChallengerLabel, bool italian)
    {
        if (evidence is null) return null;
        string Text(string en, string it) => italian ? it : en;
        string? label = exactChallengerLabel is not null && SafeShortlistFileName(exactChallengerLabel)
            ? exactChallengerLabel : null;
        string challenger = label ?? Text("The reviewed challenger", "Il candidato esaminato");
        string? side = evidence.Side switch
        {
            "challenger" => challenger,
            "incumbent" => Text("The active reference model", "Il modello di riferimento attivo"),
            "both" => Text("Both the reviewed challenger", "Sia il candidato esaminato")
                + (label is null ? "" : " (" + label + ")")
                + Text(" and the active reference model", " sia il modello di riferimento attivo"),
            _ => null
        };
        if (side is null) return null;
        return (reason, evidence.Need) switch
        {
            ("quality_insufficient_runs", "fresh_quality_runs") => side + Text(
                " still needs matching fresh-process quality runs. Use General Chat evaluation for the affected model, then review again.",
                ": servono altre prove di qualità comparabili con processi nuovi. Usa la valutazione Chat generale per il modello interessato, poi ripeti il confronto."),
            ("performance_evidence_incomplete_or_incomparable", "completed_performance") => side + Text(
                " has no complete comparable performance result. Review its General Chat evaluation and rerun only if needed.",
                ": manca un risultato prestazionale completo e comparabile. Controlla la valutazione Chat generale e ripetila solo se necessario."),
            _ => null
        };
    }

    // A pin confirms the file, not the policy result. These declarations must
    // all describe the same positive pair before displaying or reviewing it.
    internal static bool IsPositivePairEvidence(CandidateUtilityComparisonResponse response,
        CandidateUtilityComparisonRequest request, string? reviewedCapability) =>
        !string.IsNullOrEmpty(reviewedCapability) && response.Capability == reviewedCapability
        && response is { Disposition: "CandidateMeetsReferenceMargin", ReasonCode: "candidate_meets_reference_margin",
            Interpretation: "configured_policy_margin_met_requires_human_review", RequiresHumanReview: true,
            IsRecommendation: false, PromotionPerformed: false, RoutingChanged: false, EvidenceRecovery: null }
        && response.ReviewedPublisherPin is { } reviewed
        && reviewed == CandidateUtilityReviewedPublisherPin.FromRequest(request);

    /// <summary>Shows only a complete Core-scoped pair. The speed order never determines a policy winner.</summary>
    public static string? VerifiedPairSpeedText(CandidateDecodeSpeedComparison? speed,
        DateTimeOffset checkedUtc, bool italian)
    {
        if (speed is null || !double.IsFinite(speed.CandidateTokensPerSecond)
            || !double.IsFinite(speed.ReferenceTokensPerSecond)
            || speed.CandidateTokensPerSecond <= 0 || speed.ReferenceTokensPerSecond <= 0
            || speed.CandidateRecordedUtc <= DateTimeOffset.UnixEpoch || speed.ReferenceRecordedUtc <= DateTimeOffset.UnixEpoch
            || speed.VerifiedUtc <= DateTimeOffset.UnixEpoch || speed.VerifiedUtc > checkedUtc
            || speed.CandidateRecordedUtc > speed.VerifiedUtc || speed.ReferenceRecordedUtc > speed.VerifiedUtc)
            return null;

        string expectedOrder = speed.CandidateTokensPerSecond == speed.ReferenceTokensPerSecond
            ? "EqualMeasuredThroughput" : speed.CandidateTokensPerSecond > speed.ReferenceTokensPerSecond
                ? "HigherCandidateMeasuredThroughput" : "HigherReferenceMeasuredThroughput";
        if (speed.Order != expectedOrder) return null;

        string order = expectedOrder switch
        {
            "HigherCandidateMeasuredThroughput" => italian ? "Il candidato ha registrato la velocità maggiore." : "The candidate recorded the higher speed.",
            "HigherReferenceMeasuredThroughput" => italian ? "Il riferimento ha registrato la velocità maggiore." : "The reference recorded the higher speed.",
            _ => italian ? "Stessa velocità misurata." : "Equal measured speed."
        };
        CultureInfo culture = CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
        string Measurement(double rate, DateTimeOffset stamp) =>
            rate.ToString("G", culture) + " " + (italian ? "token/s" : "tokens/s")
            + " (" + stamp.UtcDateTime.ToString("g", culture) + " UTC)";
        string candidate = Measurement(speed.CandidateTokensPerSecond, speed.CandidateRecordedUtc);
        string reference = Measurement(speed.ReferenceTokensPerSecond, speed.ReferenceRecordedUtc);
        return (italian ? "Velocità di generazione misurata nello stesso test: candidato " : "Measured decode speed on the same workload: candidate ")
            + candidate + (italian ? "; riferimento " : "; reference ")
            + reference + ". " + order
            + (italian ? " Misure verificate insieme il " : " Measurements verified together on ")
            + speed.VerifiedUtc.UtcDateTime.ToString("g", culture) + " UTC."
            + (italian ? " La velocità non determina l'esito della valutazione."
                : " Speed does not determine the policy outcome.");
    }

    public static string? VerifiedPairLatencyExplanation(string? reason, CandidateDecodeSpeedComparison? speed,
        DateTimeOffset checkedUtc, bool italian)
    {
        if (reason != "candidate_does_not_meet_reference_margin"
            || VerifiedPairSpeedText(speed, checkedUtc, italian) is null)
            return null;
        return speed?.UnmetLatencyMargin switch
        {
            "first_token" => italian ? "Il candidato ha mancato il margine richiesto per iniziare la risposta."
                : "The challenger missed the required time-to-first-token margin.",
            "completion" => italian ? "Il candidato ha mancato il margine richiesto per completare la risposta."
                : "The challenger missed the required response-completion margin.",
            "both" => italian ? "Il candidato ha mancato entrambi i margini: inizio e completamento della risposta."
                : "The challenger missed both margins: time to first token and time to complete the response.",
            _ => null
        };
    }

    public static string SpeedText(double? tokensPerSecond, bool measured, bool italian)
    {
        if (!measured || tokensPerSecond is not double v || !double.IsFinite(v) || v <= 0)
            return italian ? "Nessuna velocità verificata per questo file su questo PC" : "No verified speed for this file on this PC";
        CultureInfo culture = CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
        string number = v.ToString("G4", culture);
        return (italian ? "Velocità di generazione: " : "Decode speed: ")
            + number + (italian ? " token/s misurati su questo PC" : " tokens/s measured on this PC");
    }

    // Only call for an observation that passed the matching file, workload and clock checks.
    public static string SpeedEvidenceDatesText(DateTime recordedUtc, DateTime verifiedUtc, bool italian)
    {
        CultureInfo culture = CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
        string stamp = recordedUtc.ToString("g", culture) + " UTC";
        string check = verifiedUtc.ToString("g", culture) + " UTC";
        return italian ? "Test chat fisso, misurato il " + stamp + "; verificato il " + check
            : "Fixed chat test, measured " + stamp + "; checked " + check;
    }

    public static string ConfidenceLabel(string? confidence, bool italian) => (confidence ?? string.Empty).ToLowerInvariant() switch
    {
        "high" => italian ? "Affidabilità stima: alta" : "Estimate confidence: high",
        "medium" => italian ? "Affidabilità stima: media" : "Estimate confidence: medium",
        "low" => italian ? "Affidabilità stima: bassa" : "Estimate confidence: low",
        _ => italian ? "Affidabilità stima: sconosciuta" : "Estimate confidence: unknown"
    };

    public static string LicenseBadge(string? licenseStatus, string? declaredLicense, bool italian)
    {
        string lic = string.IsNullOrWhiteSpace(declaredLicense) ? string.Empty : " (" + declaredLicense + ")";
        return (licenseStatus ?? string.Empty).ToLowerInvariant() switch
        {
            "permissive" => (italian ? "Licenza permissiva" : "Permissive licence") + lic,
            "review_required" => (italian ? "Richiede accettazione licenza" : "Licence review required") + lic,
            "gated" => (italian ? "Repo ad accesso riservato (token HF)" : "Gated repository (HF token)") + lic,
            _ => italian ? "Licenza non dichiarata" : "Licence undeclared"
        };
    }

    public static IReadOnlyList<DiscoverEntry> Rank(IEnumerable<DiscoverEntry>? entries) =>
        RankByFit(entries, e => e.Fit);

    private static IReadOnlyList<DiscoverEntry> RankByFit(IEnumerable<DiscoverEntry>? entries,
        Func<DiscoverEntry, DiscoverFit> fit) =>
        (entries ?? Enumerable.Empty<DiscoverEntry>())
            .Where(e => e != null)
            .OrderBy(e => (int)fit(e))
            .ThenBy(e => e.Installed ? 0 : 1)
            .ThenBy(e => e.Curated ? 0 : 1)
            .ThenByDescending(e => e.SizeBytes)
            .ThenBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(e => e.Id, StringComparer.Ordinal)
            .ToList();

    public static IReadOnlyList<DiscoverEntry> Search(IEnumerable<DiscoverEntry>? entries, string? query)
    {
        string q = (query ?? string.Empty).Trim();
        IEnumerable<DiscoverEntry> all = (entries ?? Enumerable.Empty<DiscoverEntry>()).Where(e => e != null);
        if (q.Length == 0) return all.ToList();
        string[] words = q.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return all.Where(e => words.All(w =>
            e.Title.Contains(w, StringComparison.OrdinalIgnoreCase)
            || e.RepoId.Contains(w, StringComparison.OrdinalIgnoreCase)
            || e.Quant.Contains(w, StringComparison.OrdinalIgnoreCase)
            || e.Params.Contains(w, StringComparison.OrdinalIgnoreCase)
            || e.Description.Contains(w, StringComparison.OrdinalIgnoreCase)
            || e.Installed && e.LocalFile?.FileName.Contains(w, StringComparison.OrdinalIgnoreCase) == true)).ToList();
    }

    public static IReadOnlyList<DiscoverGroup> Group(IEnumerable<DiscoverEntry>? entries, DiscoverTask? only = null)
    {
        IReadOnlyList<DiscoverEntry> ranked = Rank(entries)
            .GroupBy(e => string.IsNullOrWhiteSpace(e.RepoId) && string.IsNullOrWhiteSpace(e.Quant)
                ? "id|" + e.Id
                : (e.RepoId + "|" + e.Quant).ToLowerInvariant())
            .SelectMany(Representatives)
            .ToList();
        // Reorder only the cards already selected for browsing. Local files
        // retain their individual action identities even at the same repo/quant.
        ranked = RankByFit(ranked, e => e.ObservedDedicatedFit?.Fit ?? e.Fit);
        var groups = new List<DiscoverGroup>();
        foreach (DiscoverTask task in TaskOrder)
        {
            if (only is DiscoverTask filter && filter != task) continue;
            List<DiscoverEntry> inGroup = ranked.Where(e => e.Task == task).ToList();
            if (inGroup.Count > 0) groups.Add(new DiscoverGroup(task, inGroup));
        }
        return groups;

        static IEnumerable<DiscoverEntry> Representatives(IEnumerable<DiscoverEntry> group)
        {
            DiscoverEntry[] installed = group.Where(e => e.Installed && e.LocalFile is not null)
                .DistinctBy(e => e.LocalFile!.FileName, StringComparer.OrdinalIgnoreCase).ToArray();
            if (installed.Length > 0) return installed;
            return [group.OrderBy(e => e.Installed ? 0 : 1).ThenBy(e => e.Curated ? 0 : 1).First()];
        }
    }

    /// <summary>
    /// Presents Core's exact general-chat advice or nothing; discovery cards remain available
    /// for manual comparison. This result is an estimate, not measured speed or promotion.
    /// </summary>
    public static DiscoverEntry? RecommendForThisPc(FirstModelAdvice? advice,
        IEnumerable<DiscoverEntry> entries, bool internetConfirmedOn, DateTime utcNow,
        AiStorageBudgetStatus? storage = null)
    {
        if (advice is null || string.IsNullOrWhiteSpace(advice.RecommendedId)) return null;
        FirstModelCandidate? candidate = null;
        foreach (FirstModelCandidate item in advice.Candidates)
        {
            if (!string.Equals(item.Model.Id, advice.RecommendedId, StringComparison.Ordinal)) continue;
            if (candidate is not null) return null;
            candidate = item;
        }
        if (candidate is null || !FirstModelStarterEligibility.CanRecommend(candidate)
            || candidate.RuntimeRequirementState is not (null or "Satisfied")) return null;

        RecommendedModel model = candidate.Model;
        bool installed = candidate.IsInstalled;
        if (installed)
        {
            if (model.SourceKind != "installed" || candidate.BackendAvailability != "ready") return null;
        }
        else
        {
            // A highlighted Review download must be eligible to open the
            // exact publisher-file review, not just have a fresh repo and fit.
            if (!internetConfirmedOn || utcNow.Kind != DateTimeKind.Utc
                || !ModelHubSplitSetPresentation.IsCurrentDiscoveryRecommendation(advice, advice, model, new DateTimeOffset(utcNow))
                || model.RequiredBackend != "text"
                || model.SizeBasis != "exact_hf_listing" || string.IsNullOrWhiteSpace(model.HuggingFaceRepoId)
                || string.IsNullOrWhiteSpace(model.ChosenQuant) || model.EstimatedSizeBytes <= 0
                || model.QuantVariants.Count(variant => variant.TotalBytes == model.EstimatedSizeBytes
                    && string.Equals(variant.Label, model.ChosenQuant, StringComparison.OrdinalIgnoreCase)) != 1
                || candidate.BackendAvailability is not ("ready" or "installable")
                || candidate.DiskStatus is not ("ok" or "tight" or "unknown")) return null;
        }

        string entryId = installed ? model.Id : "rec:" + model.Id;
        DiscoverEntry[] matches = entries.Where(entry => string.Equals(entry.Id, entryId, StringComparison.Ordinal))
            .Take(2).ToArray();
        if (matches.Length != 1) return null;
        DiscoverEntry match = matches[0];
        if (match.SelectedVulkanCapacityUnconfirmed) return null;
        // A current, adapter-bound shortfall may rule out the highlighted
        // review even when the installed-capacity estimate is positive. Like
        // the disk gate, this is guidance only; the manual card is unchanged.
        // Expired/missing observations and installed inventory retain their
        // existing paths. A live fit cannot rescue an invalid capacity estimate.
        if (!installed && (!IsRunnable(match.Fit)
            || CurrentObservedDedicatedFit(match, utcNow) is { Fit: DiscoverFit.TooBig }
            || match.LicenseStatus != "permissive"
            || match.BackendStatus is not ("ready" or "installable")
            || !CheckDisk(match.SizeBytes, 0, storage?.DestinationFreeBytes, storage?.QuotaHeadroomBytes).CanStart))
            return null;
        return match.Installed == installed && (match.LocalFile is not null) == installed
            && match.SourceKind == model.SourceKind && match.SizeBytes == model.EstimatedSizeBytes
            && string.Equals(match.RepoId, model.HuggingFaceRepoId, StringComparison.Ordinal)
            ? match : null;
    }

    /// <summary>
    /// Pick one listed weight set for an online repository card. Keep the usual
    /// quantization preference when it fits, but don't advertise it as the only
    /// option when another complete set has a runnable size estimate.
    /// </summary>
    internal static (ModelQuantChoice? Choice, DiscoverFit Fit) ChooseSearchFootprint(
        IEnumerable<ModelQuantChoice> choices, Func<long, DiscoverFit> estimateFit)
    {
        (ModelQuantChoice? Choice, DiscoverFit Fit) fallback = (null, DiscoverFit.Unknown);
        foreach (ModelQuantChoice choice in choices.Where(HasCompleteSearchFootprint)
            .OrderBy(c => string.Equals(c.Quantization, "Q4_K_M", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(c => c.SizeBytes)
            .ThenBy(c => c.Directory, StringComparer.Ordinal)
            .ThenBy(c => c.SetName, StringComparer.Ordinal))
        {
            DiscoverFit fit = estimateFit(choice.SizeBytes);
            if (IsRunnable(fit)) return (choice, fit);
            if (fallback.Choice is null) fallback = (choice, fit);
        }

        // If no listed set is known runnable, keep the ordinary footprint and
        // its true Unknown/TooBig verdict. This is not a download-plan check.
        return fallback;
    }

    private static bool HasCompleteSearchFootprint(ModelQuantChoice choice)
    {
        if (!choice.Complete || choice.SizeBytes <= 0) return false;
        if (!choice.IsSplit) return choice.PartCount == 1;
        if (choice.PartCount < 2 || choice.FilePaths?.Count != choice.PartCount
            || choice.PartSizeBytes is not { } sizes || sizes.Count != choice.PartCount) return false;

        // A complete listing proves topology, not length. A shard can be listed
        // without size metadata, leaving a positive subtotal that understates fit.
        long remaining = choice.SizeBytes;
        foreach (long size in sizes)
        {
            if (size <= 0 || size > remaining) return false;
            remaining -= size;
        }
        return remaining == 0;
    }

    /// <summary>
    /// Builds browse suggestions from local size and hardware estimates. The tier names are
    /// stable identifiers, not performance or quality findings.
    /// </summary>
    internal static bool IsDiscoveredVisionTextOnly(DiscoverEntry entry) =>
        entry is { Task: DiscoverTask.Vision, SourceKind: "discovered", HasVisionProjector: false };

    public static IReadOnlyList<DiscoverTierPick> RecommendTiers(
        IEnumerable<DiscoverEntry>? entries, DiscoverTask task, bool italian)
    {
        var result = new List<DiscoverTierPick>();
        List<DiscoverEntry> pool = (entries ?? Enumerable.Empty<DiscoverEntry>())
            .Where(e => e != null && e.Task == task && IsRunnable(e.Fit) && !IsDiscoveredVisionTextOnly(e))
            .ToList();
        if (pool.Count == 0) return result;

        DiscoverEntry? installed = pool.FirstOrDefault(e => e.Installed);
        if (installed != null)
            Add("installed", installed,
                italian ? "Presente nell'inventario locale; l'avvio non è verificato qui."
                        : "Listed in local inventory; startup is not verified here.");

        List<DiscoverEntry> fastPool = pool.Where(e => e.Id != installed?.Id).ToList();
        // These browse rows do not carry the full candidate/runtime/workload binding
        // needed to compare decode measurements, even if they contain a speed value.
        DiscoverEntry? fast = fastPool.Where(e => e.Fit == DiscoverFit.RunsFast)
            .OrderBy(e => e.SizeBytes <= 0 ? long.MaxValue : e.SizeBytes)
            .FirstOrDefault()
            ?? fastPool.OrderBy(e => e.SizeBytes <= 0 ? long.MaxValue : e.SizeBytes).FirstOrDefault();
        if (fast != null)
            Add("fast", fast,
                italian ? "Proposta per dimensione del file; velocità non verificata qui."
                        : "Suggested by file size; speed is not verified here.");

        List<DiscoverEntry> gpuFits = pool.Where(e => e.Fit == DiscoverFit.RunsFast)
            .OrderByDescending(e => e.Curated ? 1 : 0)
            .ThenByDescending(e => e.SizeBytes)
            .ToList();
        DiscoverEntry? balanced = gpuFits.Count >= 3
            ? gpuFits[gpuFits.Count / 2]
            : gpuFits.FirstOrDefault(e => e.Id != fast?.Id) ?? gpuFits.FirstOrDefault() ?? pool.FirstOrDefault();
        if (balanced != null)
            Add("balanced", balanced,
                italian ? "Alternativa da confrontare; il margine di memoria non è misurato."
                        : "Another option to compare; memory headroom is not measured.");

        DiscoverEntry? quality = pool.OrderBy(e => (int)e.Fit).ThenByDescending(e => e.SizeBytes).FirstOrDefault();
        if (quality != null)
            Add("quality", quality,
                italian ? "Proposta per dimensione del file; non è una valutazione di qualità."
                        : "Suggested by file size; this is not a quality assessment.");

        return result;

        void Add(string tier, DiscoverEntry entry, string reason)
        {
            if (result.Any(r => r.Entry.Id == entry.Id)) return;
            string size = FormatSize(entry.SizeBytes);
            if (size.Length == 0) size = italian ? "Dimensione non disponibile" : "File size unavailable";
            string evidence = italian ? "Stima hardware" : "Hardware estimate";
            string tradeoff = size + " · " + evidence + ": " + FitLabel(entry.Fit, italian);
            result.Add(new DiscoverTierPick(tier, entry, reason, tradeoff, entry.EstimateConfidence));
        }
    }

    /// <summary>Advisory only: these browse rows cannot prove exact runtime or file readiness.</summary>
    public static string TierReadinessNote(DiscoverEntry entry, bool italian) => entry.BackendStatus switch
    {
        "store_requires_locate" => italian ? "Individua il runtime prima dell'uso." : "Locate the runtime before use.",
        "needs_runtime_update" => italian ? "La configurazione indica un aggiornamento del runtime."
            : "Current advice calls for a runtime update.",
        "needs_user_action" => italian ? "La configurazione del runtime richiede un intervento."
            : "Runtime setup needs attention.",
        "unavailable" => italian ? "Runtime segnalato non disponibile." : "Runtime reported unavailable.",
        "installable" => italian ? "Runtime da configurare; avvio non verificato."
            : "Runtime setup may be needed; startup is not verified.",
        _ => italian ? "Compatibilità del runtime non verificata per questo file."
            : "Runtime compatibility is not verified for this file."
    };

    public static DiscoverDiskCheck CheckDisk(long totalBytes, long alreadyDownloadedBytes, long? destinationFreeBytes, long? quotaHeadroomBytes)
    {
        long remaining = Math.Max(0, totalBytes - Math.Max(0, alreadyDownloadedBytes));
        if (totalBytes <= 0) return new DiscoverDiskCheck(DiskVerdict.Unknown, 0, destinationFreeBytes ?? 0, 0);
        if (quotaHeadroomBytes is long quota && quota >= 0 && remaining > quota)
            return new DiscoverDiskCheck(DiskVerdict.QuotaExceeded, remaining, destinationFreeBytes ?? 0, remaining - quota);
        if (destinationFreeBytes is not long free) return new DiscoverDiskCheck(DiskVerdict.Unknown, remaining, 0, 0);
        if (remaining > free) return new DiscoverDiskCheck(DiskVerdict.NotEnoughSpace, remaining, free, remaining - free);
        long margin = Math.Max(MinTightMarginBytes, remaining / 10);
        return new DiscoverDiskCheck(free - remaining < margin ? DiskVerdict.Tight : DiskVerdict.Ok, remaining, free, 0);
    }

    public static string DiskText(DiscoverDiskCheck check, bool italian) => check.Verdict switch
    {
        DiskVerdict.NotEnoughSpace => italian
            ? $"Spazio insufficiente: mancano {FormatSize(check.ShortfallBytes)}. Libera spazio sul disco dei modelli e riprova."
            : $"Not enough disk space: {FormatSize(check.ShortfallBytes)} short. Free up space on the models drive and try again.",
        DiskVerdict.QuotaExceeded => italian
            ? $"Supera il limite di spazio per l'IA di PaRuX di {FormatSize(check.ShortfallBytes)}. Elimina un modello che non usi o alza il limite nelle impostazioni."
            : $"This is {FormatSize(check.ShortfallBytes)} over PaRuX's AI storage limit. Remove a model you do not use or raise the limit in Settings.",
        DiskVerdict.Tight => italian
            ? "Lo spazio basta, ma resterà poco disco libero."
            : "There is enough space, but the drive will be nearly full afterwards.",
        _ => string.Empty
    };

    public enum CardAction { Download, Resume, Pause, Use, Retry, GoOnline, None, ConfigureSpeech }

    internal enum SpeechDestination { None, TranscriptionFiles, VoicePreview }

    private static SpeechDestination SpeechRouteForId(string id) => id switch
    {
        "audio:" + ModelCapabilityIds.AudioTranscribe + ":engine:parakeet-stt" => SpeechDestination.TranscriptionFiles,
        "audio:" + ModelCapabilityIds.AudioSpeak + ":engine:kokoro-tts" => SpeechDestination.VoicePreview,
        _ => SpeechDestination.None
    };

    internal static bool IsFixedSpeechRoute(string id) => SpeechRouteForId(id) != SpeechDestination.None;

    internal static SpeechDestination SpeechRouteFor(DiscoverEntry entry) =>
        entry.Task == DiscoverTask.Audio && !entry.Online ? SpeechRouteForId(entry.Id) : SpeechDestination.None;

    internal static string SpeechSettingsActionLabel(DiscoverEntry entry, bool italian) =>
        SpeechRouteFor(entry) switch
        {
            SpeechDestination.TranscriptionFiles => italian ? "Apri la verifica file Parakeet" : "Open Parakeet file verification",
            SpeechDestination.VoicePreview => italian ? "Apri l’anteprima Kokoro" : "Open Kokoro preview settings",
            _ => italian ? "Apri Voce e audio" : "Open Speech & Audio"
        };

    public sealed record CardState(string Headline, string Fix, CardAction Primary, double? Progress, bool IsProblem);

    public static CardState DescribeCard(
        DiscoverEntry entry, ModelDownloadStatus? job, bool online, DiscoverDiskCheck? disk, bool italian)
    {
        // These exact built-in routes only navigate to Speech settings. Package detection
        // does not attest model bytes, and must not expose Use or Download on these rows.
        SpeechDestination speech = SpeechRouteFor(entry);
        if (speech != SpeechDestination.None)
            return new CardState(
                italian ? "Asset locali non verificati" : "Local assets not verified",
                speech == SpeechDestination.TranscriptionFiles
                    ? italian ? "Controlla i file della versione prevista senza installare nulla."
                        : "Check the files for the exact supported revision without installing anything."
                    : italian ? "Apri le impostazioni dell’anteprima locale; l’apertura non avvia la sintesi."
                        : "Open local preview settings; opening them does not start synthesis.",
                CardAction.ConfigureSpeech, null, false);
        if (job != null && ModelDownloadStatusPolicy.IsActive(job.Status))
        {
            double? p = job.TotalBytes > 0 ? Math.Clamp((double)job.BytesDownloaded / job.TotalBytes, 0, 1) : null;
            string percent = p.HasValue ? " " + Math.Round(p.Value * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "…";
            string head = job.Status == "retrying"
                ? (italian ? "Nuovo tentativo" : "Retrying") + percent
                : job.Status == "queued" ? (italian ? "In coda" : "Queued")
                : (italian ? "Download in corso" : "Downloading") + percent;
            return new CardState(head, string.Empty, CardAction.Pause, p, false);
        }
        if (job?.RequiresGgufPlanReview == true)
            return new CardState(italian ? "Serve una nuova revisione del piano" : "New plan review required",
                italian ? "Rivedi il piano di download GGUF completo. Gli eventuali byte parziali sono stati conservati."
                    : "Review the complete GGUF download plan again. Any partial bytes were kept.",
                CardAction.None, ProgressOf(job), true);
        if (job != null && job.Status == "paused")
            return new CardState(italian ? "In pausa" : "Paused",
                italian ? "Il file parziale è conservato: riprendi quando vuoi." : "The partial file is kept: resume whenever you like.",
                CardAction.Resume, ProgressOf(job), false);
        if (job != null && job.Status is "failed" or "cancelled")
        {
            bool cancelled = job.Status == "cancelled";
            string fix = cancelled
                ? (italian ? "Annullato. Riprendi per continuare dal punto raggiunto." : "Cancelled. Resume to continue from where it stopped.")
                : FailureFix(job.FailureClass, italian);
            bool canResume = ModelDownloadRowPresentation.CanResume(job);
            return new CardState(cancelled ? (italian ? "Annullato" : "Cancelled") : (italian ? "Download non riuscito" : "Download failed"),
                fix, canResume ? CardAction.Resume : CardAction.Download, ProgressOf(job), !cancelled);
        }
        if (entry.Installed)
            return new CardState(
                entry.IsCurrentlyAssigned ? (italian ? "Installato · In uso" : "Installed · Active") : (italian ? "Installato" : "Installed"),
                string.Empty, CardAction.Use, null, false);
        if (string.Equals(entry.BackendStatus, "store_requires_locate", StringComparison.OrdinalIgnoreCase))
            return new CardState(
                italian ? "Edizione Microsoft Store" : "Microsoft Store edition",
                entry.BackendNote ?? (italian
                    ? "Individua prima un runtime compatibile nelle Impostazioni (il download di eseguibili è disabilitato)."
                    : "Locate a compatible runtime in Settings first (in-app executable download is disabled)."),
                CardAction.None, null, true);
        if (string.Equals(entry.LicenseStatus, "gated", StringComparison.OrdinalIgnoreCase))
            return new CardState(
                italian ? "Accesso riservato (token HF)" : "Gated repository",
                italian ? "Accetta la licenza su Hugging Face e salva il token nelle Impostazioni." : "Accept the licence on Hugging Face and save a token in Settings.",
                CardAction.None, null, true);
        if (entry.Online && !online)
            return new CardState(italian ? "Serve Internet" : "Needs the internet",
                italian ? "Attiva l'interruttore Internet per cercare e scaricare da Hugging Face." : "Turn on the Internet switch to search and download from Hugging Face.",
                CardAction.GoOnline, null, false);
        if (entry.Fit == DiscoverFit.TooBig)
            return new CardState(italian ? "Troppo grande" : "Too big",
                italian ? "Non entra in questo PC. Scegli una versione più piccola." : "It does not fit this PC. Pick a smaller one.",
                CardAction.None, null, true);
        if (disk is { CanStart: false })
            return new CardState(italian ? "Spazio insufficiente" : "Not enough space", DiskText(disk, italian), CardAction.None, null, true);
        return new CardState(italian ? "Pronto da scaricare" : "Ready to download", string.Empty, CardAction.Download, null, false);
    }

    private static double? ProgressOf(ModelDownloadStatus job) =>
        job.TotalBytes > 0 ? Math.Clamp((double)job.BytesDownloaded / job.TotalBytes, 0, 1) : null;

    public static string FailureFix(string? failureClass, bool italian) => (failureClass ?? string.Empty).ToLowerInvariant() switch
    {
        "disk" => italian ? "Disco pieno. Libera spazio e tocca Riprendi." : "The drive is full. Free up space, then tap Resume.",
        "auth" => italian ? "Questo modello richiede un accesso Hugging Face. Salva un token nelle impostazioni e riprova." : "This model needs a Hugging Face sign-in. Save an access token in Settings, then retry.",
        "transient" => italian ? "Connessione interrotta. Controlla la rete e tocca Riprendi: il file parziale non va perso." : "The connection dropped. Check your network and tap Resume; the partial file is safe.",
        "permanent" => italian ? "Questo file non è più disponibile da quella fonte. Scegli un'altra versione." : "That file is no longer available from the source. Pick another version.",
        _ => italian ? "Non è riuscito. Tocca Riprendi; se si ripete, scegli un'altra versione." : "It did not finish. Tap Resume; if it keeps failing, pick another version."
    };

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return string.Empty;
        return bytes >= GiB
            ? (bytes / (double)GiB).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
            : (bytes / (1024.0 * 1024)).ToString("0", CultureInfo.InvariantCulture) + " MB";
    }

    public static string FormatContext(long tokens)
    {
        if (tokens <= 0) return string.Empty;
        return tokens >= 1000
            ? (tokens / 1024).ToString(CultureInfo.InvariantCulture) + "K"
            : tokens.ToString(CultureInfo.InvariantCulture);
    }

    public static string Facts(DiscoverEntry e, bool italian)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(e.Params)) parts.Add(ModelCatalogText.Quant(e.Params, italian));
        if (!string.IsNullOrWhiteSpace(e.Quant) && !string.Equals(e.Quant, "unknown", StringComparison.OrdinalIgnoreCase)) parts.Add(ModelCatalogText.Quant(e.Quant, italian));
        string size = FormatSize(e.SizeBytes);
        if (size.Length > 0) parts.Add(size);
        string ctx = FormatContext(e.ContextLength);
        if (ctx.Length > 0) parts.Add(ctx + (italian ? " di contesto" : " context"));
        return string.Join(" · ", parts);
    }
}
