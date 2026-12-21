using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services
{
    /// <summary>Where the "Set up automatically" run currently is. Persisted, so a restart resumes.</summary>
    public enum AutoSetupPhase
    {
        NotStarted,
        CheckingHardware,
        CheckingRuntime,
        SelectingModel,
        Downloading,
        AssigningRoles,
        VerifyingChat,
        /// <summary>Chat answered a one-time code through the local route. The only success state.</summary>
        Ready,
        /// <summary>No recommended model fits this PC. Manual path stays available.</summary>
        NoModelFits,
        /// <summary>A step failed. FailedPhase says which; Retry resumes there.</summary>
        Failed,
        /// <summary>The user cancelled, or declined the licence review. Nothing is marked ready.</summary>
        Cancelled,
        Skipped,
        /// <summary>An exact already-landed split job is awaiting explicitly requested local verification.</summary>
        ReviewExistingFiles
    }

    public enum AutoSetupFit { Fits, Tight, TooBig, Unknown }

    /// <summary>One reviewed flat library filename and its publisher byte identity.</summary>
    public sealed record AutoSetupReviewedDownload(string FileName, long SizeBytes, string Sha256);

    /// <summary>Nonsecret coordinates for matching a freshly attested Core, never for connecting to it.</summary>
    public sealed record AutoSetupDownloadOwner(int ProcessId, long ProcessStartUtcTicks, long BootstrapUtcTicks)
    {
        internal bool IsUsable => ProcessId > 0 && ProcessStartUtcTicks > 0 && BootstrapUtcTicks >= ProcessStartUtcTicks;
    }

    /// <summary>No pinned request was sent through an unobserved or replacement Core.</summary>
    internal sealed class OnboardingDownloadCoreChangedException : InvalidOperationException
    {
    }

    internal static class OnboardingDownloadCancellationEvidence
    {
        internal static HashSet<string> ExactIds(IEnumerable<string> ids) =>
            ids.Where(id => Guid.TryParseExact(id, "N", out Guid value) && value != Guid.Empty &&
                id == value.ToString("N")).ToHashSet(StringComparer.Ordinal);

        internal static IReadOnlyList<string> TerminalIds(IReadOnlySet<string> expected,
            IEnumerable<ModelDownloadStatus> observed) =>
            observed.Where(row => row != null && expected.Contains(row.Id))
                .GroupBy(row => row.Id, StringComparer.Ordinal)
                .Where(group => group.Count() == 1 && group.First().Status is ("cancelled" or "completed" or "failed"))
                .Select(group => group.Key).ToArray();
    }

    /// <summary>Persisted run state. Contains no secrets, only identifiers of the pinned plan.</summary>
    public sealed class AutoSetupState
    {
        public int Version { get; set; } = 1;
        public AutoSetupPhase Phase { get; set; } = AutoSetupPhase.NotStarted;
        public AutoSetupPhase FailedPhase { get; set; } = AutoSetupPhase.NotStarted;
        public string? Message { get; set; }
        public string? RuntimeNote { get; set; }
        /// <summary>Why a recommended model was skipped in favour of a smaller one that fits.</summary>
        public string? ModelNote { get; set; }
        /// <summary>True when a persisted Ready was withdrawn because the verified model is gone.</summary>
        public bool ReadyWithdrawn { get; set; }
        public string? RepoId { get; set; }
        public string? ModelTitle { get; set; }
        public string? Quantization { get; set; }
        public string? SetName { get; set; }
        public string? Directory { get; set; }
        public int PartCount { get; set; }
        public string? Revision { get; set; }
        public long TotalBytes { get; set; }
        public bool DownloadAdmissionUnconfirmed { get; set; }
        public AutoSetupDownloadOwner? DownloadOwner { get; set; }

        [System.Text.Json.Serialization.JsonIgnore]
        public bool DownloadCancellationPending => Phase == AutoSetupPhase.Cancelled &&
            (DownloadAdmissionUnconfirmed || DownloadIds.Count != 0);

        [System.Text.Json.Serialization.JsonIgnore]
        public bool CanCheckDownloadCancellation => DownloadCancellationPending &&
            DownloadOwner != null && DownloadIds.Count != 0;
        /// <summary>A paused role step requires a positively read Auto choice before explicit Retry can assign.</summary>
        public bool RoleChoiceRequiresAuto { get; set; }
        public List<string> DownloadIds { get; set; } = new();
        /// <summary>Exact publisher files for a discovery-first transfer. Null identifies legacy/manual state.</summary>
        public AutoSetupReviewedDownload[]? ReviewedDownloadFiles { get; set; }
        [System.Text.Json.Serialization.JsonIgnore]
        public bool RequiresManualAdmissionRecovery => DownloadAdmissionUnconfirmed && ReviewedDownloadFiles is not null;
        public Dictionary<string, int> Attempts { get; set; } = new();
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

        public AutoSetupState Clone() => new()
        {
            Version = Version, Phase = Phase, FailedPhase = FailedPhase, Message = Message, RuntimeNote = RuntimeNote,
            ModelNote = ModelNote, ReadyWithdrawn = ReadyWithdrawn,
            RepoId = RepoId, ModelTitle = ModelTitle, Quantization = Quantization, SetName = SetName,
            Directory = Directory, PartCount = PartCount, Revision = Revision, TotalBytes = TotalBytes,
            DownloadAdmissionUnconfirmed = DownloadAdmissionUnconfirmed, RoleChoiceRequiresAuto = RoleChoiceRequiresAuto,
            DownloadOwner = DownloadOwner, DownloadIds = new List<string>(DownloadIds), Attempts = new Dictionary<string, int>(Attempts),
            ReviewedDownloadFiles = ReviewedDownloadFiles?.ToArray(), UpdatedUtc = UpdatedUtc
        };
    }

    public sealed class AutoSetupSnapshot
    {
        public AutoSetupState State { get; init; } = new();
        public InstallProgressPresentation? Progress { get; init; }
    }

    public sealed class AutoSetupRuntimeOffer
    {
        public string ComponentId { get; set; } = string.Empty;
        public string Title { get; set; } = string.Empty;
        public string Reason { get; set; } = string.Empty;
        /// <summary>True when there is no usable text runtime and this install is the only way forward.</summary>
        public bool Required { get; set; }
    }

    public static class AutoSetupRuntimeSelection
    {
        public static ComponentStatus? Select(IEnumerable<ComponentStatus> components)
        {
            var text = components.Where(c => c.Id is "llama-server-vulkan" or "llama-server-cuda" or "llama-server-cpu").ToList();
            return text.FirstOrDefault(c => c.Detected && c.Ownership == ComponentOwnership.USER_MANAGED)
                ?? text.FirstOrDefault(c => c.Detected && c.Id != "llama-server-cpu")
                ?? text.FirstOrDefault(c => c.Detected);
        }
        internal static ComponentStatus? FindInstallable(IEnumerable<ComponentStatus> components, string id)
        {
            ComponentStatus[] matches = components.Where(c => c.Id == id).Take(2).ToArray();
            return matches is [{ Detected: false, Skipped: false, Ownership: ComponentOwnership.PARUX_MANAGED } item]
                && item.Actions?.Contains("install", StringComparer.Ordinal) == true ? item : null;
        }

        internal static bool InstallOfferStillCurrent(IReadOnlyList<ComponentStatus> components,
            AutoSetupRuntimeOffer offer, bool executableDownloadsAllowed)
        {
            ComponentStatus? active = Select(components);
            return executableDownloadsAllowed && active?.Ownership != ComponentOwnership.USER_MANAGED
                && offer.Required == (active is null) && FindInstallable(components, offer.ComponentId) is not null;
        }

        internal static AutoSetupRuntimeOffer? Offer(
            IEnumerable<ComponentStatus> components, ComponentStatus? active, bool nvidia, bool executableDownloadsAllowed)
        {
            if (!executableDownloadsAllowed || active?.Ownership == ComponentOwnership.USER_MANAGED) return null;
            if (nvidia && FindInstallable(components, "llama-server-cuda") is { } cuda)
                return new AutoSetupRuntimeOffer
                {
                    ComponentId = cuda.Id,
                    Title = cuda.DisplayName,
                    Required = active is null,
                    Reason = active is null
                        ? UiText.Pick("An NVIDIA GPU was found. PaRuX can install the matching CUDA runtime after confirmation.",
                            "È stata trovata una GPU NVIDIA. Dopo la conferma PaRuX può installare il runtime CUDA compatibile.")
                        : UiText.Pick("An NVIDIA GPU was found. CUDA is optional; your current runtime is kept if you decline.",
                            "È stata trovata una GPU NVIDIA. CUDA è facoltativo: se rifiuti, mantieni il runtime attuale.")
                };
            if (active is null && FindInstallable(components, "llama-server-vulkan") is { } vulkan)
                return new AutoSetupRuntimeOffer
                {
                    ComponentId = vulkan.Id,
                    Title = vulkan.DisplayName,
                    Required = true,
                    Reason = UiText.Pick("No text runtime was found. PaRuX can install its Vulkan runtime after confirmation.",
                        "Non è stato trovato un runtime di testo. Dopo la conferma PaRuX può installare il suo runtime Vulkan.")
                };
            return null;
        }
    }

    public sealed class AutoSetupRuntimeInfo
    {
        public bool Detected { get; set; }
        public string? ComponentId { get; set; }
        /// <summary>PARUX_MANAGED, USER_MANAGED or SYSTEM_DETECTED.</summary>
        public string Ownership { get; set; } = string.Empty;
        public string? Version { get; set; }
        /// <summary>A better backend or a missing baseline PaRuX could install. Null when none.</summary>
        public AutoSetupRuntimeOffer? Offer { get; set; }

        public bool IsUserManaged =>
            string.Equals(Ownership, "USER_MANAGED", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>All I/O the orchestration needs. The desktop view implements it over the existing
    /// clients; tests fake it, so the whole flow is hermetic.</summary>
    public interface IAutoSetupHost
    {
        Task<FirstModelAdvice> GetAdviceAsync(CancellationToken ct);
        Task<AutoSetupRuntimeInfo> GetTextRuntimeAsync(CancellationToken ct);
        /// <summary>Read the owner's existing Chat choice without applying it.</summary>
        Task<ChatRoutingPreferenceDto?> ReadChatPreferenceAsync(CancellationToken ct) =>
            Task.FromResult<ChatRoutingPreferenceDto?>(null);
        /// <summary>Explicit user confirmation for a PaRuX-managed runtime install. False = declined.</summary>
        Task<bool> ConfirmRuntimeInstallAsync(AutoSetupRuntimeOffer offer, CancellationToken ct);
        Task InstallRuntimeAsync(AutoSetupRuntimeOffer offer, IProgress<InstallProgressPresentation> progress, CancellationToken ct);
        /// <summary>Presence-only check for the Standard Portable starter; does not prove inference.</summary>
        bool HasBundledStandardPortableStarter();
        Task<IReadOnlyList<ModelQuantChoice>> GetQuantChoicesAsync(string repoId, CancellationToken ct);
        Task<AutoSetupFit> EstimateFitAsync(long totalBytes, CancellationToken ct);
        Task<ModelDownloadPlan> GetPlanAsync(string repoId, ModelQuantChoice choice, CancellationToken ct, bool textWeightsOnly);
        /// <summary>True when every file of the plan is already in managed storage.</summary>
        /// <summary>Runs the existing licence review (ModelLicenseConsentPrompt) and, only if the user
        /// agrees, starts the pinned plan. Call ensureAdmission after consent and before queuing.
        /// Returns the download ids, or null when the user declined.</summary>
        Task<IReadOnlyList<string>?> ReviewLicenceAndStartAsync(ModelDownloadPlan plan, ModelQuantChoice choice,
            IReadOnlyList<RecommendedModelPublisherFile>? expectedPublisherFiles,
            Func<Func<CancellationToken, Task<FirstModelAdvice>>?, Task> ensureAdmissionAsync, CancellationToken ct);
        Task<IReadOnlyList<ModelDownloadStatus>> ListDownloadsAsync(CancellationToken ct);
        Task<IReadOnlyList<ModelDownloadStatus>> ListReviewedDownloadsAsync(AutoSetupDownloadOwner owner, CancellationToken ct);
        Task<ChatRoutingPreferenceDto?> ReadReviewedChatPreferenceAsync(AutoSetupDownloadOwner owner, CancellationToken ct);
        Task<RoleAutoAssignResponse> AutoAssignReviewedRolesAsync(AutoSetupDownloadOwner owner, CancellationToken ct);
        AutoSetupDownloadOwner? AdmittedDownloadOwner { get; }
        Task<IReadOnlyList<string>> SettleDownloadsAsync(AutoSetupDownloadOwner owner, IReadOnlyList<string> ids,
            bool requestStop, CancellationToken ct);
        Task<RoleAutoAssignResponse> AutoAssignRolesAsync(CancellationToken ct);
        /// <summary>Existing verified-chat challenge. Null = verified; otherwise the honest failure.</summary>
        Task<string?> VerifyChatAsync(CancellationToken ct);
    }

    public interface IAutoSetupStateStore
    {
        AutoSetupState? Load();
        void Save(AutoSetupState state);
        void Clear();
    }

    public sealed class InMemoryAutoSetupStateStore : IAutoSetupStateStore
    {
        private string? _json;
        public AutoSetupState? Load() => _json == null ? null : JsonSerializer.Deserialize<AutoSetupState>(_json);
        public void Save(AutoSetupState state) => _json = JsonSerializer.Serialize(state);
        public void Clear() => _json = null;
    }

    public sealed class FileAutoSetupStateStore : IAutoSetupStateStore
    {
        private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };
        private readonly string _path;
        public FileAutoSetupStateStore(string path) => _path = path;

        public AutoSetupState? Load()
        {
            try
            {
                if (!File.Exists(_path)) return null;
                AutoSetupState? state = JsonSerializer.Deserialize<AutoSetupState>(File.ReadAllText(_path));
                return state is { Version: 1 } ? state : null;
            }
            catch { return null; }
        }

        public void Save(AutoSetupState state)
        {
            try
            {
                string? dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string temp = _path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(state, Options));
                File.Move(temp, _path, overwrite: true);
            }
            catch { /* progress persistence is best effort; the live run is unaffected */ }
        }

        public void Clear()
        {
            try { if (File.Exists(_path)) File.Delete(_path); } catch { }
        }
    }

    /// <summary>Pure model selection for the automatic path.</summary>
    public static class AutoSetupModelPicker
    {
        private static readonly string[] PreferredQuants =
        {
            "Q4_K_M", "Q4_K_S", "Q5_K_M", "Q4_0", "Q5_K_S", "Q6_K", "Q4_1", "IQ4_XS", "Q3_K_L", "Q3_K_M", "Q8_0"
        };

        /// <summary>Best standard general-chat candidate that fits and whose runtime requirement is satisfied.
        /// Null when nothing fits (the TooLarge / no-model path).</summary>
        public static FirstModelCandidate? PickCandidate(FirstModelAdvice? advice) =>
            RankedCandidates(advice).FirstOrDefault();

        /// <summary>
        /// Every eligible candidate in the order the automatic setup should try them: the advisor's
        /// recommendation first, then the rest by fit tier and rank. The setup walks this list so a
        /// recommended model with no file that fits in memory falls back to a smaller one instead of ending.
        /// </summary>
        public static IReadOnlyList<FirstModelCandidate> RankedCandidates(FirstModelAdvice? advice, DateTimeOffset? now = null)
        {
            if (advice == null || advice.OfflineMode) return Array.Empty<FirstModelCandidate>();
            DateTimeOffset observedNow = now ?? DateTimeOffset.UtcNow;
            var ordered = advice.Candidates.Where(candidate =>
                    FirstModelStarterEligibility.CanRecommend(candidate)
                    && !candidate.IsInstalled && !candidate.Model.IsGated
                    && !string.IsNullOrWhiteSpace(candidate.Model.HuggingFaceRepoId)
                    && candidate.BackendAvailability is "ready" or "installable"
                    && candidate.RuntimeRequirementState is null or "Satisfied"
                    && candidate.DiskStatus is not ("not_enough_space" or "quota_exceeded")
                    && (candidate.Model.SourceKind != "discovered" || candidate.LicenseStatus == "permissive")
                    && CanUseDiscoveryEvidence(advice, candidate, observedNow))
                .OrderBy(candidate => TierOf(candidate.Suitability)).ThenByDescending(candidate => candidate.Rank)
                .ToList();
            FirstModelCandidate? recommended = ordered.FirstOrDefault(c => c.Model.Id == advice.RecommendedId);
            if (recommended != null)
            {
                ordered.Remove(recommended);
                ordered.Insert(0, recommended);
            }
            return ordered;
        }

        internal static FirstModelCandidate? FindExistingStandardAssignment(FirstModelAdvice? advice)
        {
            if (advice?.Candidates is not { } inventory) return null;
            FirstModelCandidate[] assigned = inventory.Where(candidate => candidate is
            {
                IsCurrentlyAssigned: true,
                AssignedRole: "standard"
            }).Take(2).ToArray();
            return assigned is [{ IsInstalled: true, BackendAvailability: "ready",
                RuntimeRequirementState: null or "Satisfied",
                Model: { SourceKind: "installed", SizeBasis: "exact_local_file", EstimatedSizeBytes: > 0 } model }]
                && model.Id.StartsWith("local:", StringComparison.Ordinal)
                && FirstModelStarterEligibility.CanRecommend(assigned[0]) ? assigned[0] : null;
        }

        internal static bool MatchesOwnerManualChat(FirstModelCandidate assigned, ChatRoutingPreferenceDto? preference)
        {
            if (preference is not { Mode: RouteMode.Manual, Unreadable: false, ManualModelFileName: { } file }
                || file.Length is <= 5 or > 255 || !file.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                || file.Any(ch => ch is '/' or '\\' or ':' || char.IsControl(ch)))
                return false;
            return preference.Selector == "parux-manual:" + file && assigned.Model.Id == "local:" + file[..^5];
        }

        internal static bool CanUseDiscoveryEvidence(
            FirstModelAdvice advice, FirstModelCandidate candidate, DateTimeOffset now) =>
            !advice.DiscoveryFirst
            || (!advice.OfflineMode
                && advice.CatalogFreshness == "live"
                && candidate.LicenseStatus == "permissive"
                && HasCurrentPublisherOffer(candidate.Model, advice.DiscoveryLastSuccessUtc, now));

        internal static bool HasCurrentPublisherOffer(RecommendedModel model, DateTime? catalogueUtc, DateTimeOffset now) =>
            model is { SourceKind: "discovered", PublicUngatedVerified: true, IsGated: false, ProviderObservedUtc: { } observed }
            && catalogueUtc is { } published && IsFreshUtc(published, now) && IsFreshUtc(observed, now)
            && observed <= published
            && CompletePublisherInventory(model);

        internal static bool IsFreshUtc(DateTime timestamp, DateTimeOffset now) =>
            timestamp.Kind == DateTimeKind.Utc && timestamp != default
            && now.UtcDateTime - timestamp >= TimeSpan.Zero
            && now.UtcDateTime - timestamp <= TimeSpan.FromHours(24);

        internal static bool CompletePublisherInventory(RecommendedModel model)
        {
            if (!ModelRevisionIdentity.IsValid(model.ProviderRevision)
                || model.ProviderFiles is not { Count: > 0 } files)
                return false;
            long bytesLeft = model.EstimatedSizeBytes;
            // Managed GGUF downloads place selected parts under one local
            // model directory. Distinct publisher directories or case spellings
            // cannot turn the same local filename into independent evidence.
            var localNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var partIndexes = new HashSet<int>();
            string? setKey = null, setDirectory = null;
            foreach (RecommendedModelPublisherFile pin in files)
            {
                if (pin == null || string.IsNullOrWhiteSpace(pin.Path)
                    // A complete set can contain GGUF shards, but never a projector or draft head.
                    || !pin.Path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                    || GgufFileNaming.IsProjector(pin.Path) || GgufFileNaming.IsAuxiliaryHead(pin.Path)
                    || pin.SizeBytes <= 0 || pin.SizeBytes > bytesLeft
                    || !IsSha256(pin.Sha256))
                    return false;
                int slash = pin.Path.LastIndexOf('/');
                string fileName = pin.Path[(slash + 1)..];
                if (fileName.Length == 0 || !localNames.Add(fileName)) return false;
                // Matching byte totals do not establish that the pins represent
                // one runnable file or all numbered members of one split set.
                if (GgufFileNaming.TryParseSplitPart(fileName, out var part))
                {
                    if (part.Total != files.Count || !partIndexes.Add(part.Index)) return false;
                    string directory = slash < 0 ? string.Empty : pin.Path[..slash];
                    setKey ??= part.SetKey;
                    setDirectory ??= directory;
                    if (!string.Equals(setKey, part.SetKey, StringComparison.OrdinalIgnoreCase)
                        || !string.Equals(setDirectory, directory, StringComparison.OrdinalIgnoreCase))
                        return false;
                }
                else if (files.Count != 1) return false;
                bytesLeft -= pin.SizeBytes;
            }
            return bytesLeft == 0;
        }

        private static bool IsSha256(string? digest) =>
            digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

        private static bool MatchesPublisherInventory(
            RecommendedModel model, IEnumerable<(string Path, long SizeBytes, string? Sha256)> inventory)
        {
            if (!CompletePublisherInventory(model)) return false;
            var byPath = model.ProviderFiles.ToDictionary(pin => pin.Path, StringComparer.Ordinal);
            foreach (var part in inventory)
            {
                if (string.IsNullOrEmpty(part.Path) || !byPath.Remove(part.Path, out RecommendedModelPublisherFile? expected)
                    || expected.SizeBytes != part.SizeBytes
                    || !string.Equals(expected.Sha256, part.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            return byPath.Count == 0;
        }

        private static bool QuantMatchesPublisherPaths(RecommendedModel model, ModelQuantChoice choice) =>
            choice.PartCount > 0 && choice.FilePaths.Count == choice.PartCount
            && choice.PartCount == model.ProviderFiles.Count
            && new HashSet<string>(model.ProviderFiles.Select(pin => pin.Path), StringComparer.Ordinal).SetEquals(choice.FilePaths);

        internal static bool PlanMatchesPublisherInventory(
            RecommendedModel model, ModelQuantChoice choice, ModelDownloadPlan plan) =>
            string.Equals(model.HuggingFaceRepoId, plan.RepoId, StringComparison.Ordinal)
            && ModelRevisionIdentity.Normalize(plan.Revision) is { } revision
            && string.Equals(ModelRevisionIdentity.Normalize(model.ProviderRevision), revision, StringComparison.Ordinal)
            && string.Equals(choice.Quantization, plan.Quantization, StringComparison.OrdinalIgnoreCase)
            && string.Equals(choice.SetName, plan.SetName, StringComparison.Ordinal)
            && string.Equals(choice.Directory, plan.Directory, StringComparison.Ordinal)
            && plan.Complete && plan.PartCount == choice.PartCount && plan.Parts.Count == choice.PartCount
            && choice.FilePaths.Count == plan.PartCount
            && plan.Parts.All(part => part is { RepoFilePath: { Length: > 0 } path } && part.Index >= 1 && part.Index <= plan.PartCount
                && string.Equals(path, choice.FilePaths[part.Index - 1], StringComparison.Ordinal)
                // The licence prompt shows this flat local name. It must describe
                // the same part whose exact publisher path and bytes were reviewed.
                && part.FileName is { Length: > 0 }
                && string.Equals(part.FileName, path[(path.LastIndexOf('/') + 1)..], StringComparison.Ordinal))
            && plan.Parts.Select(part => part.Index).Distinct().Count() == plan.PartCount
            // A projector is also transferred by Core; a general-chat model pin cannot authorize an extra file.
            && plan is { TextWeightsOnly: true, Projector: null, TextWeightsPublisherDeclaredLicense: { } license }
            && string.Equals(model.DeclaredLicense, license, StringComparison.Ordinal)
            && !ModelLicenseReviewRules.RequiresReview(license, metadataRetrieved: true)
            && MatchesPublisherInventory(model, plan.Parts.Select(part => (part.RepoFilePath, part.SizeBytes, part.Sha256)));

        internal static bool CurrentAdviceStillOffersReviewedArtifact(FirstModelAdvice? current, string reviewedRepoId,
            DateTime? reviewedCatalogueUtc, DateTime? reviewedPublisherUtc, string? reviewedLicense,
            ModelQuantChoice choice, ModelDownloadPlan plan,
            DateTimeOffset now)
        {
            if (current is not { DiscoveryFirst: true, DiscoveryLastSuccessUtc: { } latestCatalogue, Candidates: not null }
                || reviewedCatalogueUtc is not { } priorCatalogue || latestCatalogue < priorCatalogue
                || reviewedPublisherUtc is not { } priorPublisher)
                return false;

            // Require one current eligible advice row for this publisher, not
            // the new default recommendation (which might be a different model).
            // Exact case matters for the selected publisher request; aliases
            // still count when detecting ambiguity.
            FirstModelCandidate[] matches = RankedCandidates(current, now).Where(row =>
                string.Equals(row.Model.HuggingFaceRepoId, reviewedRepoId, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            return matches is [var match] && match.Model.HuggingFaceRepoId == reviewedRepoId
                && match.Model.ProviderObservedUtc is { } latestPublisher && latestPublisher >= priorPublisher
                && string.Equals(match.Model.ChosenQuant, choice.Quantization, StringComparison.OrdinalIgnoreCase)
                && match.Model.EstimatedSizeBytes == choice.SizeBytes
                && string.Equals(match.Model.DeclaredLicense, reviewedLicense, StringComparison.Ordinal)
                && PlanMatchesPublisherInventory(match.Model, choice, plan);
        }

        internal static bool CanAdmitMeasuredFit(AutoSetupFit fit) =>
            fit is AutoSetupFit.Fits or AutoSetupFit.Tight;

        private static int TierOf(string suitability) => suitability switch
        {
            "FitsOnGpu" => 0, "SplitWithRam" => 1, "CpuOnly" => 2, _ => 3
        };

        /// <summary>Picks the complete quantisation that fits best: fit tier, then the hinted quant,
        /// then the common-quality order, then the smaller file. An over-size file is only allowed when
        /// the candidate itself is already a RAM/CPU model and the file is not much bigger than estimated.</summary>
        public static async Task<ModelQuantChoice?> PickQuantAsync(
            IEnumerable<ModelQuantChoice> choices, FirstModelCandidate candidate,
            Func<long, Task<AutoSetupFit>> estimateFit, bool requirePublisherInventory = false)
        {
            if (candidate.Model.SourceKind == "discovered")
            {
                ModelQuantChoice[] exact = choices.Where(choice => choice.Complete && choice.SizeBytes > 0
                    && !string.IsNullOrWhiteSpace(candidate.Model.ChosenQuant)
                    && string.Equals(choice.Quantization, candidate.Model.ChosenQuant, StringComparison.OrdinalIgnoreCase)
                    && choice.SizeBytes == candidate.Model.EstimatedSizeBytes
                    && (!requirePublisherInventory || QuantMatchesPublisherPaths(candidate.Model, choice))).Take(2).ToArray();
                if (exact.Length != 1) return null;
                AutoSetupFit estimate = await estimateFit(exact[0].SizeBytes).ConfigureAwait(false);
                return CanAdmitMeasuredFit(estimate) ? exact[0] : null;
            }

            var scored = new List<(ModelQuantChoice Choice, int Tier)>();
            foreach (ModelQuantChoice choice in choices)
            {
                if (!choice.Complete || choice.SizeBytes <= 0) continue;
                if (IsBelowThreeBits(choice.Quantization)) continue;
                // A real quantisation is never a small fraction of the model's estimated size; a file that is
                // (an auxiliary head, a draft model) is not the chat model and must not be downloaded as one.
                if (candidate.Model.EstimatedSizeBytes > 0 && choice.SizeBytes < candidate.Model.EstimatedSizeBytes * 0.30) continue;
                AutoSetupFit fit = await estimateFit(choice.SizeBytes).ConfigureAwait(false);
                int tier = fit switch { AutoSetupFit.Fits => 0, AutoSetupFit.Tight => 1, AutoSetupFit.Unknown => 2, _ => 3 };
                if (tier == 3)
                {
                    bool offloadModel = candidate.Suitability is "SplitWithRam" or "CpuOnly";
                    long estimate = candidate.Model.EstimatedSizeBytes;
                    if (!offloadModel || estimate <= 0 || choice.SizeBytes > estimate * 1.25) continue;
                }
                if (tier == 2 && candidate.Suitability == "TooLarge") continue;
                scored.Add((choice, tier));
            }

            string hint = candidate.Model.QuantHint?.Trim() ?? string.Empty;
            return scored
                .OrderBy(s => s.Tier)
                .ThenBy(s => string.Equals(s.Choice.Quantization, hint, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(s => PreferenceOf(s.Choice.Quantization))
                .ThenBy(s => s.Choice.SizeBytes)
                .Select(s => s.Choice)
                .FirstOrDefault();
        }

        /// <summary>1-2 bit quantisations (IQ1_*, IQ2_*, Q2_K, TQ*) are not a usable first model; the automatic
        /// setup prefers a smaller model at a sound quantisation over a big one squeezed this far.</summary>
        internal static bool IsBelowThreeBits(string? quant)
        {
            if (string.IsNullOrWhiteSpace(quant)) return false;
            string q = quant.Trim().ToUpperInvariant();
            return q.StartsWith("IQ1", StringComparison.Ordinal) || q.StartsWith("IQ2", StringComparison.Ordinal)
                || q.StartsWith("Q2", StringComparison.Ordinal) || q.StartsWith("TQ", StringComparison.Ordinal);
        }

        private static int PreferenceOf(string quant)
        {
            int index = Array.FindIndex(PreferredQuants,
                q => string.Equals(q, quant, StringComparison.OrdinalIgnoreCase));
            return index < 0 ? PreferredQuants.Length : index;
        }
    }

    /// <summary>
    /// Pure orchestration of "Set up automatically": hardware, runtime, one pinned model plan,
    /// download, role assignment, then the verified-chat challenge. Every external effect goes through
    /// <see cref="IAutoSetupHost"/>. State is persisted after each transition so a restart resumes,
    /// retries are bounded per phase, and Ready is only reached when chat verification passes.
    /// </summary>
    public sealed class OnboardingAutoSetupService
    {
        public const int MaxRetriesPerPhase = 3;
        /// <summary>Text the chat check reports when the model or runtime changed while it ran.</summary>
        public const string TransientVerificationMarker = "changed during verification";
        public const int MaxConsecutivePollFailures = 8;
        public const int MaxModelRestarts = 2;

        private readonly IAutoSetupHost _host;
        private readonly IAutoSetupStateStore _store;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly Func<DateTimeOffset> _now;
        private readonly TimeSpan _pollInterval;
        private readonly TimeSpan _stallTimeout;
        private AutoSetupState _state;
        private int _modelRestarts;

        public event Action<AutoSetupSnapshot>? Changed;

        public OnboardingAutoSetupService(
            IAutoSetupHost host, IAutoSetupStateStore store,
            Func<TimeSpan, CancellationToken, Task>? delay = null,
            Func<DateTimeOffset>? now = null,
            TimeSpan? pollInterval = null, TimeSpan? stallTimeout = null)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
            _store = store ?? throw new ArgumentNullException(nameof(store));
            _delay = delay ?? Task.Delay;
            _now = now ?? (() => DateTimeOffset.UtcNow);
            _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(1500);
            _stallTimeout = stallTimeout ?? TimeSpan.FromMinutes(15);
            _state = _store.Load() ?? new AutoSetupState();
        }

        public AutoSetupState State => _state.Clone();

        /// <summary>True when a previous process stopped mid-run and <see cref="RunAsync"/> would resume it.</summary>
        public bool IsResumable => _state.Phase is AutoSetupPhase.CheckingHardware or AutoSetupPhase.CheckingRuntime
            or AutoSetupPhase.SelectingModel or AutoSetupPhase.Downloading or AutoSetupPhase.AssigningRoles
            or AutoSetupPhase.VerifyingChat;

        public bool IsTerminal => !IsResumable && _state.Phase != AutoSetupPhase.NotStarted;

        /// <summary>Begins from the top (NotStarted, Cancelled, Skipped, NoModelFits), keeping a running or
        /// failed run untouched. Call <see cref="RunAsync"/> afterwards.</summary>
        public void Start()
        {
            if (_state.DownloadCancellationPending || _state.RequiresManualAdmissionRecovery) return;
            if (_state.Phase is AutoSetupPhase.NotStarted or AutoSetupPhase.Cancelled
                or AutoSetupPhase.Skipped or AutoSetupPhase.NoModelFits)
            {
                _state = new AutoSetupState { Phase = AutoSetupPhase.CheckingHardware, Attempts = _state.Attempts };
                _modelRestarts = 0;
                Persist();
            }
        }

        /// <summary>Failed -> resume at the failed phase, unless that phase already used its retries.</summary>
        public bool TryPrepareRetry()
        {
            if (_state.Phase != AutoSetupPhase.Failed || _state.RequiresManualAdmissionRecovery) return false;
            string key = _state.FailedPhase.ToString();
            _state.Attempts.TryGetValue(key, out int used);
            if (used >= MaxRetriesPerPhase)
            {
                _state.Message = "Automatic retries for this step are used up (" + MaxRetriesPerPhase
                    + "). Use the manual path in Components, Model Hub or Verify local chat, then continue.";
                Persist();
                return false;
            }

            _state.Attempts[key] = used + 1;
            _state.Phase = _state.FailedPhase == AutoSetupPhase.NotStarted ? AutoSetupPhase.CheckingHardware : _state.FailedPhase;
            _state.Message = null;
            Persist();
            return true;
        }

        /// <summary>
        /// A persisted Ready is a claim about an earlier moment. When real readiness evidence later shows no chat
        /// model is installed, withdraw it so the card stops reporting success. Returns true when it changed.
        /// Callers must only pass evidence they actually observed (never "unknown").
        /// </summary>
        public bool InvalidateStaleReady(bool chatModelAvailable)
        {
            if (_state.Phase != AutoSetupPhase.Ready || chatModelAvailable) return false;
            string model = string.IsNullOrWhiteSpace(_state.ModelTitle) ? "the model" : _state.ModelTitle!;
            _state.Phase = AutoSetupPhase.NotStarted;
            _state.FailedPhase = AutoSetupPhase.NotStarted;
            _state.ReadyWithdrawn = true;
            _state.DownloadIds.Clear();
            _state.Message = "The model verified earlier (" + model + ") is no longer installed. "
                + "Set up again or choose a model below.";
            Persist();
            return true;
        }

        public void Skip()
        {
            if (_state.DownloadCancellationPending || _state.RequiresManualAdmissionRecovery) return;
            if (_state.Phase == AutoSetupPhase.Ready) return;
            _state.Phase = AutoSetupPhase.Skipped;
            _state.Message = "Automatic setup skipped. The manual steps below stay available.";
            Persist();
        }

        public void Reset()
        {
            if (_state.DownloadCancellationPending || _state.RequiresManualAdmissionRecovery) return;
            _state = new AutoSetupState();
            _modelRestarts = 0;
            _store.Clear();
            Raise(null);
        }

        public async Task<AutoSetupState> RunAsync(CancellationToken ct)
        {
            if (_state.Phase == AutoSetupPhase.NotStarted) Start();
            AutoSetupPhase running = _state.Phase;
            try
            {
                while (IsResumable)
                {
                    ct.ThrowIfCancellationRequested();
                    running = _state.Phase;
                    switch (_state.Phase)
                    {
                        case AutoSetupPhase.CheckingHardware: await CheckHardwareAsync(ct).ConfigureAwait(false); break;
                        case AutoSetupPhase.CheckingRuntime: await CheckRuntimeAsync(ct).ConfigureAwait(false); break;
                        case AutoSetupPhase.SelectingModel: await SelectModelAsync(ct).ConfigureAwait(false); break;
                        case AutoSetupPhase.Downloading: await DownloadAsync(ct).ConfigureAwait(false); break;
                        case AutoSetupPhase.AssigningRoles: await AssignRolesAsync(ct).ConfigureAwait(false); break;
                        case AutoSetupPhase.VerifyingChat: await VerifyAsync(ct).ConfigureAwait(false); break;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                await HandleCancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail(running, DescribeFailure(running, ex));
            }

            return State;
        }

        // ---- phases ---------------------------------------------------------------------------

        internal const string DiscoveryEvidenceUnavailableMessage =
            "No fresh public model recommendation qualifies for this PC; no download was attempted. "
            + "Refresh public model metadata or choose a model manually in Model Hub.";

        internal const string DiscoveryPinUnsupportedMessage =
            "The local Core cannot enforce the discovered publisher file pins; no download was attempted. "
            + "Update PaRuX Core or choose a model manually in Model Hub.";

        internal const string DiscoveryAdviceChangedMessage =
            "Current discovery advice no longer confirms the exact reviewed publisher files; no download was attempted. "
            + "Refresh public model metadata or choose a model manually in Model Hub.";

        internal const string DiscoveryPlanChangedMessage =
            "The current download plan does not match the discovered publisher revision and files; no download was attempted. "
            + "Refresh public model metadata or choose a model manually in Model Hub.";

        internal const string HardwareFitUnavailableMessage =
            "The exact file no longer has a confirmed hardware fit; no download was attempted. "
            + "Try setup again or choose a model manually in Model Hub.";

        internal const string ExactDownloadReceiptsUnavailableMessage =
            "The original reviewed transfer could not be found. No replacement was requested. "
            + "Check Model Hub > Downloads, or retry to check the same receipts only.";

        internal const string ExactDownloadCoreUnavailableMessage =
            "The original Core for this reviewed transfer could not be confirmed. "
            + "No replacement was requested and this step did not confirm role assignment. Check Model Hub > Downloads.";

        internal const string ExactLandedVerificationRequiredMessage =
            "Open Model Hub > Downloads and choose Verify existing files for the paused model set. "
            + "Setup did not request verification or assign roles. Nothing is marked ready.";

        internal const string ExactAdmissionUnconfirmedMessage =
            "PaRuX could not confirm whether Core accepted the reviewed transfer. Setup will not send it again. "
            + "Check Model Hub > Downloads before choosing a manual recovery.";

        internal const string RoleChoicePausedMessage =
            "The model files were kept, but your current Chat choice is manual or could not be confirmed. "
            + "No roles were assigned in this step. Choose Verify local Chat to check your choice, "
            + "or select Auto in Model Hub and explicitly retry to resume role assignment.";

        private sealed class DiscoveryAdmissionException : Exception
        {
            public DiscoveryAdmissionException(string message) : base(message) { }
        }

        private async Task CheckHardwareAsync(CancellationToken ct)
        {
            Move(AutoSetupPhase.CheckingHardware, "Reading this PC's GPU and memory...");
            FirstModelAdvice advice = await _host.GetAdviceAsync(ct).ConfigureAwait(false);
            _state.Message = advice.HardwareSummary;
            Move(AutoSetupPhase.CheckingRuntime, "Checking the local text runtime...");
        }

        private async Task CheckRuntimeAsync(CancellationToken ct)
        {
            AutoSetupRuntimeInfo info = await _host.GetTextRuntimeAsync(ct).ConfigureAwait(false);
            AutoSetupRuntimeOffer? offer = info.Offer;

            if (info.Detected && info.IsUserManaged)
            {
                // Never offer, install or change anything next to software the user manages.
                _state.RuntimeNote = "Using your own text runtime (user-managed). PaRuX did not change it.";
            }
            else if (info.Detected && (offer == null || offer.Required))
            {
                _state.RuntimeNote = "Using the existing text runtime"
                    + (string.IsNullOrWhiteSpace(info.Version) ? "." : " " + info.Version + ".");
            }
            else if (info.Detected)
            {
                // A better backend is available. Optional, only after an explicit yes.
                if (await _host.ConfirmRuntimeInstallAsync(offer!, ct).ConfigureAwait(false))
                {
                    Move(AutoSetupPhase.CheckingRuntime, "Installing " + offer!.Title + "...");
                    await _host.InstallRuntimeAsync(offer, new Progress<InstallProgressPresentation>(p => Raise(p)), ct)
                        .ConfigureAwait(false);
                    _state.RuntimeNote = offer.Title + " installed by PaRuX.";
                }
                else
                {
                    _state.RuntimeNote = "Keeping the current runtime; the optional " + offer!.Title + " was not installed.";
                }
            }
            else
            {
                if (offer == null)
                    throw new InvalidOperationException(
                        "No text runtime is installed and PaRuX has no installable build for it. Locate one in Components.");
                if (!await _host.ConfirmRuntimeInstallAsync(offer, ct).ConfigureAwait(false))
                    throw new InvalidOperationException(
                        "A text runtime is required and its install was not confirmed. Choose Install with PaRuX or Locate existing in Components.");
                Move(AutoSetupPhase.CheckingRuntime, "Installing " + offer.Title + "...");
                await _host.InstallRuntimeAsync(offer, new Progress<InstallProgressPresentation>(p => Raise(p)), ct)
                    .ConfigureAwait(false);
                _state.RuntimeNote = offer.Title + " installed by PaRuX.";
            }

            Move(AutoSetupPhase.SelectingModel, "Choosing the best model for this PC...");
        }

        private async Task SelectModelAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (_state.RequiresManualAdmissionRecovery)
            {
                Fail(AutoSetupPhase.SelectingModel, ExactAdmissionUnconfirmedMessage);
                return;
            }
            if (_host.HasBundledStandardPortableStarter())
            {
                // Do not replace existing model/role choices or query a remote catalogue.
                // The actual configured local model must still pass the chat challenge.
                _state.ModelNote = "A Portable starter is present. The current local Chat configuration still needs verification.";
                Move(AutoSetupPhase.VerifyingChat, "Verifying the current local Chat configuration...");
                return;
            }
            // Runtime setup or a previous selection attempt can outlive a hardware,
            // Internet or catalogue change even if its old measurements are within their age limit.
            FirstModelAdvice advice = await _host.GetAdviceAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            bool newSelection = !_state.DownloadAdmissionUnconfirmed && _state.DownloadIds.Count == 0 && _state.RepoId is null;
            if (newSelection)
            {
                // An unrepresented manual choice is not an invitation to look up or
                // install a replacement. Establish the preference even with no eligible inventory row.
                ChatRoutingPreferenceDto? preference = await _host.ReadChatPreferenceAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (AutoSetupModelPicker.FindExistingStandardAssignment(advice) is { } existing
                    && AutoSetupModelPicker.MatchesOwnerManualChat(existing, preference))
                {
                    // The normal challenge verifies the actual local route, not
                    // the identity or quality of this inventory entry.
                    _state.ModelNote = "The existing Standard Chat choice was kept. No model or role changes were made.";
                    Move(AutoSetupPhase.VerifyingChat, "Verifying the existing local Chat configuration...");
                    return;
                }
                if (preference is { Mode: RouteMode.Manual } or { Unreadable: true })
                {
                    Move(AutoSetupPhase.NoModelFits, "The existing Chat choice could not be matched to the installed Standard model. "
                        + "Review it in Model Hub or choose Verify local Chat. No model or role changes were made.");
                    return;
                }
            }
            if (!advice.DiscoveryFirst && !advice.OfflineMode)
            {
                Move(AutoSetupPhase.NoModelFits, DiscoveryPinUnsupportedMessage);
                return;
            }
            IReadOnlyList<FirstModelCandidate> ranked = AutoSetupModelPicker.RankedCandidates(advice, _now());
            if (ranked.Count == 0)
            {
                _state.Phase = AutoSetupPhase.NoModelFits;
                _state.Message = advice.OfflineMode
                    ? "Model discovery is offline; no download was attempted. Choose an installed model in Model Hub."
                    : advice.DiscoveryFirst ? DiscoveryEvidenceUnavailableMessage
                    : advice.DiscoveryLastSuccessUtc == null && advice.Candidates.Count == 0
                        ? "No model discovery has completed. Refresh public model metadata or choose an installed model in Model Hub."
                        : "No available recommendation qualifies for this PC. Choose another model in Model Hub.";
                Persist();
                return;
            }

            // Walk the ranked list: a recommended model with no complete file that fits is skipped, not fatal.
            const int MaxCandidatesTried = 6;
            FirstModelCandidate? candidate = null;
            ModelQuantChoice? choice = null;
            var skipped = new List<string>();
            foreach (FirstModelCandidate attempt in ranked.Take(MaxCandidatesTried))
            {
                ct.ThrowIfCancellationRequested();
                if (!AutoSetupModelPicker.CanUseDiscoveryEvidence(advice, attempt, _now())) continue;
                IReadOnlyList<ModelQuantChoice> attemptChoices = await _host
                    .GetQuantChoicesAsync(attempt.Model.HuggingFaceRepoId, ct).ConfigureAwait(false);
                if (!AutoSetupModelPicker.CanUseDiscoveryEvidence(advice, attempt, _now())) continue;
                ModelQuantChoice? picked = await AutoSetupModelPicker.PickQuantAsync(
                    attemptChoices, attempt, bytes => _host.EstimateFitAsync(bytes, ct),
                    requirePublisherInventory: advice.DiscoveryFirst).ConfigureAwait(false);
                if (!AutoSetupModelPicker.CanUseDiscoveryEvidence(advice, attempt, _now())) continue;
                if (picked != null)
                {
                    candidate = attempt;
                    choice = picked;
                    break;
                }
                skipped.Add(attempt.Model.Title);
            }
            if (candidate == null || choice == null)
            {
                _state.Phase = AutoSetupPhase.NoModelFits;
                _state.Message = advice.DiscoveryFirst && !ranked.Any(c => AutoSetupModelPicker.CanUseDiscoveryEvidence(advice, c, _now()))
                    ? DiscoveryEvidenceUnavailableMessage
                    : advice.DiscoveryFirst
                        ? "No complete file set matched the publisher discovery and fit this PC; no download was attempted. Choose another model in Model Hub."
                        : "No complete file of " + string.Join(", ", skipped) + " fits this PC's memory, so nothing was downloaded. "
                    + "Choose another model in Model Hub.";
                Persist();
                return;
            }
            _state.ModelNote = skipped.Count == 0 ? null
                : advice.DiscoveryFirst
                    ? "No matching file set for " + string.Join(", ", skipped) + " fit this PC, so PaRuX chose " + candidate.Model.Title + " instead."
                    : string.Join(", ", skipped) + " did not fit this PC's memory, so PaRuX chose " + candidate.Model.Title + " instead.";
            string repoId = candidate.Model.HuggingFaceRepoId;

            ModelDownloadPlan plan = await _host.GetPlanAsync(repoId, choice, ct, textWeightsOnly: advice.DiscoveryFirst).ConfigureAwait(false);
            if (!AutoSetupModelPicker.CanUseDiscoveryEvidence(advice, candidate, _now()))
            {
                Move(AutoSetupPhase.NoModelFits, DiscoveryEvidenceUnavailableMessage);
                return;
            }
            if (advice.DiscoveryFirst && !plan.SupportsExpectedPublisherFiles)
            {
                Move(AutoSetupPhase.NoModelFits, DiscoveryPinUnsupportedMessage);
                return;
            }
            if (advice.DiscoveryFirst && !AutoSetupModelPicker.PlanMatchesPublisherInventory(candidate.Model, choice, plan))
            {
                Move(AutoSetupPhase.NoModelFits, DiscoveryPlanChangedMessage);
                return;
            }
            if (!plan.Complete)
                throw new InvalidOperationException("The chosen file set is incomplete at the source and cannot be downloaded.");
            if (!ModelRevisionIdentity.IsValid(plan.Revision))
                throw new InvalidOperationException("The repository did not report a pinned revision for this download.");

            List<RecommendedModelPublisherFile>? expectedPublisherFiles = advice.DiscoveryFirst
                ? plan.Parts.OrderBy(part => part.Index).Select(part => new RecommendedModelPublisherFile
                    { Path = part.RepoFilePath, SizeBytes = part.SizeBytes, Sha256 = part.Sha256! }).ToList()
                : null;

            long reviewedBytes = choice.SizeBytes;
            string? reviewedRevision = plan.Revision;
            string reviewedSetName = choice.SetName;
            string? reviewedDirectory = choice.Directory;
            string reviewedQuantization = choice.Quantization;
            DateTime? reviewedCatalogueUtc = advice.DiscoveryLastSuccessUtc;
            DateTime? reviewedPublisherUtc = candidate.Model.ProviderObservedUtc;
            string? reviewedLicense = candidate.Model.DeclaredLicense;
            var reviewedFiles = expectedPublisherFiles?
                .Select(file => (file.Path, file.SizeBytes, file.Sha256)).ToArray();

            _state.RepoId = repoId;
            _state.ModelTitle = candidate.Model.Title;
            _state.Quantization = choice.Quantization;
            _state.SetName = choice.SetName;
            _state.Directory = choice.Directory;
            _state.PartCount = choice.PartCount;
            _state.Revision = plan.Revision;
            _state.TotalBytes = plan.TotalBytes;
            _state.ReviewedDownloadFiles = expectedPublisherFiles?.Select(pin =>
                new AutoSetupReviewedDownload(pin.Path.Split('/')[^1], pin.SizeBytes, pin.Sha256.ToLowerInvariant())).ToArray();

            _state.DownloadAdmissionUnconfirmed = true;
            Move(AutoSetupPhase.SelectingModel, "Review the licence for " + candidate.Model.Title + " to start the download...");
            IReadOnlyList<string>? ids;
            try
            {
                ids = await _host.ReviewLicenceAndStartAsync(plan, choice, expectedPublisherFiles, async readCurrentAdvice =>
                {
                    // This callback runs after any owner review but before contacting the
                    // download endpoint. A paused review cannot carry a prior fit into admission.
                    AutoSetupFit fit;
                    try
                    {
                        ct.ThrowIfCancellationRequested();
                        fit = await _host.EstimateFitAsync(reviewedBytes, ct).ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        if (AutoSetupModelPicker.CanAdmitMeasuredFit(fit) && newSelection)
                        {
                            // Local Chat may have acquired an owner's manual choice while the
                            // licence dialog or the fit read was in flight. This is still pre-POST.
                            ChatRoutingPreferenceDto? current;
                            try { current = await _host.ReadChatPreferenceAsync(ct).ConfigureAwait(false); }
                            catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
                            {
                                throw new DiscoveryAdmissionException("The current Chat choice could not be checked. "
                                    + "No download was requested. Review the choice in Model Hub and start a new setup if needed.");
                            }
                            ct.ThrowIfCancellationRequested();
                            if (current is { Mode: RouteMode.Manual } or { Unreadable: true })
                                throw new DiscoveryAdmissionException("Your current Chat choice was kept. "
                                    + "No download was requested. Review it in Model Hub or choose Verify local Chat.");
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        _state.DownloadAdmissionUnconfirmed = false;
                        throw;
                    }
                    if (!AutoSetupModelPicker.CanAdmitMeasuredFit(fit))
                        throw new DiscoveryAdmissionException(HardwareFitUnavailableMessage);
                    if (!AutoSetupModelPicker.CanUseDiscoveryEvidence(advice, candidate, _now()))
                        throw new DiscoveryAdmissionException(DiscoveryEvidenceUnavailableMessage);
                    if (advice.DiscoveryFirst && !plan.SupportsExpectedPublisherFiles)
                        throw new DiscoveryAdmissionException(DiscoveryPinUnsupportedMessage);
                    if (advice.DiscoveryFirst && (choice.SizeBytes != reviewedBytes || plan.RepoId != repoId
                        || plan.Revision != reviewedRevision
                        || choice.SetName != reviewedSetName || choice.Directory != reviewedDirectory
                        || choice.Quantization != reviewedQuantization
                        || !AutoSetupModelPicker.PlanMatchesPublisherInventory(candidate.Model, choice, plan)
                        || reviewedFiles == null
                        || !reviewedFiles.SequenceEqual(plan.Parts.OrderBy(part => part.Index)
                            .Select(part => (part.RepoFilePath, part.SizeBytes, part.Sha256!)))))
                        throw new DiscoveryAdmissionException(DiscoveryPlanChangedMessage);
                    if (advice.DiscoveryFirst)
                    {
                        FirstModelAdvice? currentAdvice;
                        try
                        {
                            currentAdvice = readCurrentAdvice is null ? null : await readCurrentAdvice(ct).ConfigureAwait(false);
                            ct.ThrowIfCancellationRequested();
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            _state.DownloadAdmissionUnconfirmed = false;
                            throw;
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException && !ct.IsCancellationRequested)
                        {
                            throw new DiscoveryAdmissionException(DiscoveryAdviceChangedMessage);
                        }
                        if (!AutoSetupModelPicker.CurrentAdviceStillOffersReviewedArtifact(currentAdvice, repoId,
                                reviewedCatalogueUtc, reviewedPublisherUtc, reviewedLicense, choice, plan, _now()))
                            throw new DiscoveryAdmissionException(DiscoveryAdviceChangedMessage);
                        // Preserve the review across the fresh read, not only
                        // across the dialog; the new advice cannot replace it.
                        if (choice.SizeBytes != reviewedBytes || plan.RepoId != repoId
                            || plan.Revision != reviewedRevision || choice.SetName != reviewedSetName
                            || choice.Directory != reviewedDirectory || choice.Quantization != reviewedQuantization
                            || !plan.SupportsExpectedPublisherFiles || reviewedFiles == null
                            || !reviewedFiles.SequenceEqual(plan.Parts.OrderBy(part => part.Index)
                                .Select(part => (part.RepoFilePath, part.SizeBytes, part.Sha256!))))
                            throw new DiscoveryAdmissionException(DiscoveryPlanChangedMessage);
                    }
                }, ct).ConfigureAwait(false);
            }
            catch (GuidedTextWeightsQuotaRefusedException) when (advice.DiscoveryFirst && !ct.IsCancellationRequested)
            {
                // Only this explicit POST was refused before queuing. This is not a statement about previous jobs.
                _state.DownloadAdmissionUnconfirmed = false;
                Move(AutoSetupPhase.NoModelFits, GuidedTextWeightsQuotaRefusedException.English);
                return;
            }
            catch (DiscoveryAdmissionException ex)
            {
                // The guard ran before the host issued any admission request.
                _state.DownloadAdmissionUnconfirmed = false;
                Move(AutoSetupPhase.NoModelFits, ex.Message);
                return;
            }
            catch (OnboardingDownloadCoreChangedException)
            {
                // The host could not attest a starting peer before a pinned POST.
                _state.DownloadAdmissionUnconfirmed = false;
                Move(AutoSetupPhase.NoModelFits, ExactDownloadCoreUnavailableMessage);
                return;
            }
            // An acknowledged admission may have started jobs. Do not clear the
            // pending marker if Core did not give us unambiguous receipts to track.
            List<string>? admitted = ids?.ToList();
            if (admitted != null && !TryReadDistinctDownloadIds(admitted, out _))
                throw new InvalidOperationException("Core returned ambiguous download receipts. Check Model Hub > Downloads before retrying.");
            _state.DownloadAdmissionUnconfirmed = false;
            if (admitted == null)
            {
                _state.Phase = AutoSetupPhase.Cancelled;
                _state.Message = "Licence review was declined, so nothing was downloaded.";
                Persist();
                return;
            }

            _state.DownloadOwner = _host.AdmittedDownloadOwner;
            _state.DownloadIds = admitted;
            if (advice.DiscoveryFirst && _state.DownloadOwner is not { IsUsable: true })
            {
                Fail(admitted.Count == 0 ? AutoSetupPhase.AssigningRoles : AutoSetupPhase.Downloading,
                    ExactDownloadCoreUnavailableMessage);
                return;
            }
            if (admitted.Count == 0)
            {
                Move(AutoSetupPhase.AssigningRoles, "The existing model set was verified. Assigning roles...");
                return;
            }
            Move(AutoSetupPhase.Downloading, "Downloading " + candidate.Model.Title + "...");
        }

        private static bool TryReadDistinctDownloadIds(IEnumerable<string> ids, out HashSet<string> distinct)
        {
            distinct = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in ids)
                if (string.IsNullOrWhiteSpace(id) || !distinct.Add(id)) return false;
            return true;
        }

        private bool MatchesReviewedDownloadProgress(IReadOnlyList<ModelDownloadStatus> observations)
        {
            if (_state.ReviewedDownloadFiles is not { } expected) return true;
            if (expected.Length == 0 || expected.Length != _state.PartCount
                || ModelRevisionIdentity.Normalize(_state.Revision) is not { } revision)
                return false;

            long bytesLeft = _state.TotalBytes;
            var byName = new Dictionary<string, AutoSetupReviewedDownload>(StringComparer.OrdinalIgnoreCase);
            foreach (AutoSetupReviewedDownload pin in expected)
            {
                if (pin is null || string.IsNullOrEmpty(pin.FileName) || pin.SizeBytes <= 0 || pin.SizeBytes > bytesLeft
                    || pin.Sha256 is not { Length: 64 } || !pin.Sha256.All(Uri.IsHexDigit)
                    || !byName.TryAdd(pin.FileName, pin)) return false;
                bytesLeft -= pin.SizeBytes;
            }
            if (bytesLeft != 0) return false;
            foreach (ModelDownloadStatus receipt in observations)
            {
                if (string.IsNullOrEmpty(receipt.FileName) || !byName.Remove(receipt.FileName, out var file)
                    || receipt.FileName != file.FileName || receipt.Revision != revision
                    || receipt.TotalBytes != file.SizeBytes || receipt.BytesDownloaded < 0 || receipt.BytesDownloaded > file.SizeBytes
                    || receipt.Status == "completed" && receipt.BytesDownloaded != file.SizeBytes
                    || !string.Equals(receipt.Sha256, file.Sha256, StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            // Already-present reviewed shards need no receipt; Core verified them before admission.
            return true;
        }

        private bool IsAwaitingExactLandedVerification(ModelDownloadStatus job) =>
            job.Status == "paused" && !job.SplitVerificationChecking && job.BytesDownloaded == job.TotalBytes
            && LandedSplitVerificationRequest.Observe(job) is { } intent
            && PaRuX.Intelligence.GgufFileNaming.TryParseSplitPart(intent.FileName, out var part)
            && part.Total == _state.PartCount;

        private async Task DownloadAsync(CancellationToken ct)
        {
            if (!TryReadDistinctDownloadIds(_state.DownloadIds, out HashSet<string> expected)
                || expected.Count == 0)
                throw new InvalidOperationException("The saved download receipts are ambiguous. Check Model Hub > Downloads before retrying.");
            bool reviewed = _state.ReviewedDownloadFiles is not null;
            AutoSetupDownloadOwner? owner = _state.DownloadOwner;
            if (reviewed && owner is not { IsUsable: true })
            {
                Fail(AutoSetupPhase.Downloading, ExactDownloadCoreUnavailableMessage);
                return;
            }
            int pollFailures = 0;
            long lastBytes = -1;
            DateTimeOffset lastProgressAt = _now();
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                IReadOnlyList<ModelDownloadStatus> all;
                try
                {
                    all = reviewed
                        ? await _host.ListReviewedDownloadsAsync(owner!, ct).ConfigureAwait(false)
                        : await _host.ListDownloadsAsync(ct).ConfigureAwait(false);
                    pollFailures = 0;
                }
                catch (OnboardingDownloadCoreChangedException)
                {
                    Fail(AutoSetupPhase.Downloading, ExactDownloadCoreUnavailableMessage);
                    return;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (++pollFailures >= MaxConsecutivePollFailures)
                        throw new InvalidOperationException("PaRuX Core stopped answering download status requests: " + ex.Message);
                    await _delay(_pollInterval, ct).ConfigureAwait(false);
                    continue;
                }

                var mine = all.Where(s => expected.Contains(s.Id)).ToList();
                if (!TryReadDistinctDownloadIds(mine.Select(s => s.Id), out _))
                    throw new InvalidOperationException("Core reported ambiguous download progress. Check Model Hub > Downloads before retrying.");
                if (mine.Count == 0)
                {
                    if (_state.ReviewedDownloadFiles is not null)
                    {
                        // A missing job is not a licence to choose another file
                        // or to repeat admission. Retry can only read these IDs.
                        Fail(AutoSetupPhase.Downloading, ExactDownloadReceiptsUnavailableMessage);
                        return;
                    }
                    // Legacy Core restarted and forgot the job. Re-plan; an already complete file is detected there
                    // and a partial one resumes through the normal download path.
                    if (++_modelRestarts > MaxModelRestarts)
                        throw new InvalidOperationException("The download keeps disappearing from PaRuX Core. Use Model Hub to resume it.");
                    _state.DownloadIds.Clear();
                    Move(AutoSetupPhase.SelectingModel, "Reconnecting to the download...");
                    return;
                }

                ModelDownloadStatus? failed = mine.FirstOrDefault(s => s.Status is "failed" or "cancelled");
                if (failed != null)
                    throw new InvalidOperationException(string.IsNullOrWhiteSpace(failed.Error)
                        ? "The download " + failed.Status + "."
                        : failed.Error);
                if (mine.Any(s => s.Status == ModelDownloadStatus.VerifiedExisting))
                    throw new InvalidOperationException("The existing split files were verified without assigning any model roles. Review the installed set in Model Hub.");
                ModelDownloadStatus? unverified = mine.FirstOrDefault(s =>
                    s.Status == "completed" && !string.Equals(s.VerificationStatus, "verified", StringComparison.OrdinalIgnoreCase));
                if (unverified != null)
                    throw new InvalidOperationException("The downloaded file has no confirmed publisher checksum and cannot be used in setup.");

                // A familiar job ID is not enough to display progress for a
                // reviewed part. Require the same exact pin before using bytes.
                if (!MatchesReviewedDownloadProgress(mine))
                    throw new InvalidOperationException(mine.All(s => s.Status == "completed")
                        ? "The completed download does not match the reviewed publisher file. Check Model Hub > Downloads before retrying."
                        : "Download progress does not match the reviewed publisher file. Check Model Hub > Downloads before retrying.");

                // The exact guided set has no runnable sibling and its final job is
                // waiting for an explicit read-only action in Downloads. Do not stay
                // busy forever (paused byte transfers legitimately keep waiting).
                if (reviewed && _state.PartCount >= 2 && mine.Count == expected.Count
                    && mine.Count(IsAwaitingExactLandedVerification) == 1
                    && mine.All(s => s.Status == "completed" || IsAwaitingExactLandedVerification(s)))
                {
                    ct.ThrowIfCancellationRequested();
                    Move(AutoSetupPhase.ReviewExistingFiles, ExactLandedVerificationRequiredMessage);
                    return;
                }

                if (mine.Count == expected.Count && mine.All(s => s.Status == "completed"))
                {
                    _state.DownloadIds.Clear();
                    Move(AutoSetupPhase.AssigningRoles, "Download complete. Assigning model roles...");
                    return;
                }

                long done = mine.Sum(s => s.BytesDownloaded);
                long total = Math.Max(mine.Sum(s => s.TotalBytes), _state.TotalBytes);
                double speed = mine.Sum(s => s.SpeedBytesPerSecond ?? 0);
                bool paused = mine.Any(s => s.Status == "paused");
                Raise(InstallProgressPresenter.Present(done, total, paused ? "paused" : "downloading",
                    speed > 0 ? speed : null, _state.ModelTitle));

                DateTimeOffset now = _now();
                if (done != lastBytes) { lastBytes = done; lastProgressAt = now; }
                else if (!paused && now - lastProgressAt > _stallTimeout)
                    throw new InvalidOperationException("The download made no progress for "
                        + (int)_stallTimeout.TotalMinutes + " minutes.");

                await _delay(_pollInterval, ct).ConfigureAwait(false);
            }
        }

        private async Task AssignRolesAsync(CancellationToken ct)
        {
            bool reviewed = _state.ReviewedDownloadFiles is not null;
            AutoSetupDownloadOwner? owner = _state.DownloadOwner;
            if (reviewed && owner is not { IsUsable: true })
            {
                Fail(AutoSetupPhase.AssigningRoles, ExactDownloadCoreUnavailableMessage);
                return;
            }
            Move(AutoSetupPhase.AssigningRoles, "Assigning model roles...");
            // Files can finish after the owner changes Chat while setup is downloading or closed.
            // Retain this checkpoint, not the authority implied by the original configuration.
            ChatRoutingPreferenceDto? current;
            try
            {
                current = reviewed
                    ? await _host.ReadReviewedChatPreferenceAsync(owner!, ct).ConfigureAwait(false)
                    : await _host.ReadChatPreferenceAsync(ct).ConfigureAwait(false);
            }
            catch (OnboardingDownloadCoreChangedException)
            {
                Fail(AutoSetupPhase.AssigningRoles, ExactDownloadCoreUnavailableMessage);
                return;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                PauseRoleChoice();
                return;
            }
            // Null remains the legacy default only before this step has ever
            // been paused. A retry cannot replace that refusal with an absent read.
            bool confirmedAuto = current is { Mode: RouteMode.Auto, Unreadable: false };
            if (ct.IsCancellationRequested || (!confirmedAuto && (reviewed || current is not null || _state.RoleChoiceRequiresAuto)))
            {
                PauseRoleChoice();
                return;
            }
            RoleAutoAssignResponse response;
            try
            {
                response = reviewed
                    ? await _host.AutoAssignReviewedRolesAsync(owner!, ct).ConfigureAwait(false)
                    : await _host.AutoAssignRolesAsync(ct).ConfigureAwait(false);
            }
            catch (OnboardingDownloadCoreChangedException)
            {
                Fail(AutoSetupPhase.AssigningRoles, ExactDownloadCoreUnavailableMessage);
                return;
            }
            if (!response.Success)
                throw new InvalidOperationException("Roles could not be assigned automatically: " + response.Summary);
            _state.RoleChoiceRequiresAuto = false;
            Move(AutoSetupPhase.VerifyingChat, "Asking the local model to repeat a one-time code...");
        }

        private void PauseRoleChoice()
        {
            _state.RoleChoiceRequiresAuto = true;
            Fail(AutoSetupPhase.AssigningRoles, RoleChoicePausedMessage);
        }

        private async Task VerifyAsync(CancellationToken ct)
        {
            // The managed runtime updater (or a role change) can legitimately switch the configuration while
            // the one-time-code check runs; that is transient, so the check is repeated a few times instead of
            // stopping the whole setup. A wrong answer or a missing model is a real failure and is not retried.
            const int MaxTransientVerifyAttempts = 3;
            string? failure = null;
            for (int attempt = 1; attempt <= MaxTransientVerifyAttempts; attempt++)
            {
                failure = await _host.VerifyChatAsync(ct).ConfigureAwait(false);
                if (failure == null || !failure.Contains(TransientVerificationMarker, StringComparison.Ordinal)) break;
                await _delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            }
            if (failure != null) throw new InvalidOperationException(failure);
            _state.Phase = AutoSetupPhase.Ready;
            _state.Message = "Local Chat answered the one-time code. This checks basic Chat operation, not which runtime or model served the reply.";
            Persist();
        }

        // ---- helpers --------------------------------------------------------------------------

        private async Task HandleCancelAsync()
        {
            _state.Phase = AutoSetupPhase.Cancelled;
            PersistCancellation();
            await SettleCancelledDownloadsAsync(requestStop: true, CancellationToken.None).ConfigureAwait(false);
        }

        public Task RecheckCancelledDownloadsAsync(CancellationToken ct) =>
            SettleCancelledDownloadsAsync(requestStop: false, ct);

        private async Task SettleCancelledDownloadsAsync(bool requestStop, CancellationToken ct)
        {
            if (!_state.CanCheckDownloadCancellation || _state.DownloadOwner is not { } owner ||
                !TryReadDistinctDownloadIds(_state.DownloadIds, out HashSet<string> expected)) return;

            List<string> ids = _state.DownloadIds.ToList();
            IReadOnlyList<string> settled;
            try { settled = await _host.SettleDownloadsAsync(owner, ids, requestStop, ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { return; }
            if (ct.IsCancellationRequested || !_state.CanCheckDownloadCancellation || _state.DownloadOwner != owner ||
                !_state.DownloadIds.SequenceEqual(ids, StringComparer.Ordinal) ||
                !TryReadDistinctDownloadIds(settled, out HashSet<string> confirmed) || !confirmed.IsSubsetOf(expected))
                return;

            _state.DownloadIds.RemoveAll(confirmed.Contains);
            PersistCancellation();
        }

        private void PersistCancellation()
        {
            if (!_state.DownloadCancellationPending) _state.DownloadOwner = null;
            _state.Message = _state.DownloadCancellationPending
                ? "Setup was cancelled, but Core did not confirm that all downloads stopped. Check Model Hub > Downloads. Nothing is marked ready."
                : "Automatic setup was cancelled. Nothing is marked ready. Start it again or use the manual steps.";
            Persist();
        }

        private void Fail(AutoSetupPhase phase, string message)
        {
            _state.FailedPhase = phase;
            _state.Phase = AutoSetupPhase.Failed;
            _state.Message = message;
            Persist();
        }

        private static string DescribeFailure(AutoSetupPhase phase, Exception ex)
        {
            string step = phase switch
            {
                AutoSetupPhase.CheckingHardware => "Reading hardware",
                AutoSetupPhase.CheckingRuntime => "Preparing the text runtime",
                AutoSetupPhase.SelectingModel => "Choosing the model",
                AutoSetupPhase.Downloading => "Downloading the model",
                AutoSetupPhase.AssigningRoles => "Assigning roles",
                AutoSetupPhase.VerifyingChat => "Verifying local chat",
                _ => "Setup"
            };
            return step + " failed: " + ex.Message;
        }

        private void Move(AutoSetupPhase phase, string message)
        {
            _state.Phase = phase;
            _state.Message = message;
            Persist();
        }

        private void Persist()
        {
            _state.UpdatedUtc = DateTime.UtcNow;
            _store.Save(_state);
            Raise(null);
        }

        private void Raise(InstallProgressPresentation? progress) =>
            Changed?.Invoke(new AutoSetupSnapshot { State = _state.Clone(), Progress = progress });
    }
}
