using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services
{
    public sealed record ModelSuggestionCard(
        string Key,
        string Repo,
        string Title,
        string SizeText,
        string FitText,
        IReadOnlyList<string> CohortChips,
        string CapabilityText,
        string LicenceText,
        string ReasonText,
        string ProvenanceText,
        bool CanReviewAndDownload,
        string? RuntimeNoticeText,
        bool CanDefer,
        bool CanIgnore,
        string Lane = "standard",
        string? LaneEvidenceText = null,
        string CapabilityGroup = "chat")
    {
        public ModelSuggestionFile? ExactFile { get; init; }
    }

    public sealed record ModelSuggestionFile(string RepoFilePath, string Revision, CandidateUtilityReviewedPublisherPin Pin, string? PublisherLicense, DateTime ObservedUtc)
    {
        internal static ModelSuggestionFile? From(SuggestionFeedProposalDto row) =>
            ModelRevisionIdentity.Normalize(row.Revision) is { } revision && revision == row.Revision
            && row.RepoFilePath is { Length: > 0 and <= 512 } path && !path.Contains('\\')
            && path.Split('/').All(part => part is not ("" or "." or "..") && part == part.Trim()
                && !part.Any(char.IsControl))
            && path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
            && !path.Split('/')[^1].Contains("mmproj", StringComparison.OrdinalIgnoreCase)
            && !GgufFileNaming.TryParseSplitPart(path.Split('/')[^1], out _)
            && !ModelLicenseReviewRules.RequiresReview(row.License, metadataRetrieved: true)
            && row.PublisherObservedUtc is { Kind: DateTimeKind.Utc } observedUtc && observedUtc != default
            && row.PublisherSha256 is { } sha && row.SizeBytes is long bytes
            && new CandidateUtilityReviewedPublisherPin(sha, bytes) is { } pin && pin.IsValid()
                ? new(path, revision, pin, row.License, observedUtc) : null;

        internal ModelDiscoveryCandidate? Bind(ModelSuggestionCard card, ModelDiscoveryCatalog? catalog, DateTime nowUtc)
        {
            if (card.ExactFile != this || !card.CanReviewAndDownload || catalog is null) return null;
            var rows = catalog.Candidates.Where(item => item.Key == card.Key).Take(2).ToArray();
            if (rows is not [var row] || row.RepoId != card.Repo || row.Revision != Revision
                || row.RepoFilePath != RepoFilePath || row.Lifecycle != "Candidate" || row.Disposition != "active"
                || row.IgnoredUtc is not null || !row.PublicUngatedVerified
                || row.DeclaredSizeBytes is not long size || !Pin.Matches(row.DeclaredSha256, size)
                || row.DeclaredLicense != PublisherLicense
                || ModelLicenseReviewRules.RequiresReview(row.DeclaredLicense, metadataRetrieved: true)
                || ModelDiscoveryObservation.CandidateMetadataUtc(catalog, row, nowUtc) != ObservedUtc)
                return null;
            return row;
        }
        internal string? ReadReceipt(ModelDownloadStatus? receipt, string managedFileName)
        {
            if (receipt is null || !Guid.TryParseExact(receipt.Id, "N", out _) || receipt.FileName != managedFileName
                || receipt.Revision != Revision || receipt.TotalBytes != Pin.SizeBytes
                || receipt.BytesDownloaded < 0 || receipt.BytesDownloaded > receipt.TotalBytes
                || (receipt.Sha256 is not null && receipt.Sha256 != Pin.Sha256))
                return null;
            return receipt.Status switch
            {
                "queued" or "downloading" or "retrying" or "paused" => receipt.Status,
                "failed" or "cancelled" => receipt.Status,
                "completed" when receipt.VerificationStatus == "verified" && receipt.Sha256 == Pin.Sha256
                    && receipt.BytesDownloaded == Pin.SizeBytes => "completed",
                _ => null
            };
        }

    }

    public sealed record ModelSuggestionSection(
        string Title,
        string Disclaimer,
        string HardwareText,
        IReadOnlyList<ModelSuggestionCard> Cards,
        string? EmptyText);

    /// <summary>Pure presentation of the maintenance report's candidate proposals. Everything shown is
    /// publisher-declared or derived from this PC's hardware; nothing is validated or recommended.</summary>
    public static class ModelSuggestionPresenter
    {
        public const string SectionAutomationId = "ModelHub_Suggestion_Section";
        public const string EmptyAutomationId = "ModelHub_Suggestion_Empty_Text";
        public const string HardwareAutomationId = "ModelHub_Suggestion_Hardware_Text";
        public const string KindNewCandidate = "new_candidate";
        public const string KindNeedsRuntime = "candidate_needs_runtime_update";
        public const int MaximumCards = 8;

        public static string CardAutomationId(string key, string part) => "ModelHub_Suggestion_" + part + "_" + key;

        public static string FormatFit(string? fitClass, bool italian = false) => fitClass switch
        {
            "FitsOnGpu" => italian ? "Entra nella GPU" : "Fits GPU",
            "SplitWithRam" => italian ? "Diviso tra GPU e RAM" : "GPU/RAM split",
            "FitsSharedGpu" => UiText.Pick("Fits shared GPU memory (system RAM)", "Compatibile con la memoria GPU condivisa (RAM di sistema)"),
            "SharedGpuWithRam" => UiText.Pick("Fits system RAM (shared GPU)", "Compatibile con la RAM di sistema (GPU condivisa)"),
            "CpuOnly" => italian ? "Solo CPU" : "CPU-only",
            _ => italian ? "Compatibilità sconosciuta" : "Fit unknown"
        };

        private static int FitRank(string? fitClass) => fitClass switch
        {
            "FitsOnGpu" or "FitsSharedGpu" => 0, "SplitWithRam" or "SharedGpuWithRam" => 1, "CpuOnly" => 2, _ => 3
        };

        public static string? CohortLabel(string? cohort, bool italian = false) => cohort?.Trim().ToLowerInvariant() switch
        {
            "popular" => italian ? "Popolari" : "Popular",
            "new" => italian ? "Nuovi" : "New",
            "recently_updated" or "updated" => italian ? "Aggiornati di recente" : "Recently updated",
            "trending" => UiText.Pick("Trending", "Di tendenza"),
            _ => null
        };

        public static IReadOnlyList<string> CohortChips(IEnumerable<string>? cohorts, bool italian = false) =>
            (cohorts ?? Array.Empty<string>()).Select(c => CohortLabel(c, italian)).Where(l => l != null)
                .Select(l => l!).Distinct(StringComparer.Ordinal).ToList();

        public static string FormatSize(long? bytes, bool italian = false)
        {
            if (bytes is not > 0) return italian ? "dimensione non dichiarata" : "size not declared";
            double gb = bytes.Value / 1073741824.0;
            return gb >= 1
                ? "~" + gb.ToString("0.0", CultureInfo.InvariantCulture) + " GB"
                : "~" + (bytes.Value / 1048576.0).ToString("0", CultureInfo.InvariantCulture) + " MB";
        }

        public static string FormatCapability(string? capability, bool italian = false)
        {
            if (string.IsNullOrWhiteSpace(capability)) return italian ? "Funzione sconosciuta" : "Capability unknown";
            if (italian)
                return capability.Trim().ToLowerInvariant() switch
                {
                    "chat" or "general" => "Chat",
                    "coding" => "Programmazione",
                    "reasoning" => "Ragionamento",
                    "vision" => "Visione",
                    "embedding" => "Ricerca semantica",
                    _ => capability.Trim().Replace('_', ' ').Replace('-', ' ')
                };
            string text = capability.Trim().Replace('_', ' ').Replace('-', ' ');
            return char.ToUpperInvariant(text[0]) + text[1..];
        }

        public static string FormatHardware(SuggestionFeedFingerprintDto? fingerprint)
        {
            if (fingerprint == null) return UiText.Pick("Hardware profile not available yet.", "Profilo hardware non ancora disponibile.");
            var parts = new List<string>();
            foreach (SuggestionFeedAdapterDto gpu in fingerprint.Adapters.Take(2))
            {
                string name = string.IsNullOrWhiteSpace(gpu.Name) ? "GPU" : gpu.Name.Trim();
                parts.Add(gpu.DedicatedVramBytes > 0 ? name + " (" + Gb(gpu.DedicatedVramBytes) + UiText.Pick(" reported adapter memory)", " di memoria della scheda rilevata)") : name);
            }
            if (fingerprint.Adapters.Count == 0) parts.Add(UiText.Pick("no adapter details reported", "nessun dettaglio sulla scheda disponibile"));
            if (fingerprint.SystemRamBytes > 0) parts.Add(Gb(fingerprint.SystemRamBytes) + " RAM");
            return UiText.Pick("Based on this PC: ", "In base a questo PC: ") + string.Join(" · ", parts) + ".";
        }

        private static string Gb(long bytes) =>
            (bytes / 1073741824.0).ToString("0.#", CultureInfo.InvariantCulture) + " GB";

        public static ModelSuggestionSection Present(
            SuggestionFeedStatusDto? status, ISet<string>? deferredKeys, ISet<string>? hiddenKeys = null,
            int maximumCards = MaximumCards, bool italian = false)
        {
            string title = italian ? "SUGGERITI PER QUESTO PC · CANDIDATI, NON VERIFICATI" : "SUGGESTED FOR THIS PC · CANDIDATES, NOT VALIDATED";
            string disclaimer = italian
                ? "Scelti dai cataloghi pubblici in base all'adattamento a questo PC. I metadati degli autori non sono verificati; nulla viene scaricato, convalidato o instradato senza la tua verifica."
                : "Chosen from public model feeds by how well they fit this PC. Publisher metadata is unverified; nothing is downloaded, validated or routed until you review it.";
            string hardware = FormatHardware(status?.Fingerprint);
            SuggestionFeedReportDto? report = status?.LastReport;
            if (report == null)
                return new ModelSuggestionSection(title, disclaimer, hardware, Array.Empty<ModelSuggestionCard>(),
                    status == null
                        ? UiText.Pick("Suggestions are unavailable: PaRuX Core did not return a maintenance report. Nothing was assumed.", "Suggerimenti non disponibili: PaRuX Core non ha restituito un report di manutenzione. Non è stato ipotizzato nulla.")
                        : UiText.Pick("No suggestions yet. PaRuX has not completed a hardware check; none is shown until it does.", "Ancora nessun suggerimento. PaRuX non ha completato il controllo dell'hardware; non ne verranno mostrati finché non lo fa."));

            string provenance = (italian ? "Controllo di manutenzione " : "Maintenance check ") + report.FinishedUtc.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                + " UTC (" + (string.IsNullOrWhiteSpace(report.Trigger) ? (italian ? "origine sconosciuta" : "unknown trigger") : report.Trigger) + ")";
            List<ModelSuggestionCard> cards = (report.Proposals ?? new List<SuggestionFeedProposalDto>())
                .Where(p => p.Kind is KindNewCandidate or KindNeedsRuntime
                    && !string.IsNullOrWhiteSpace(p.Repo) && !string.IsNullOrWhiteSpace(p.Key))
                .Where(p => deferredKeys?.Contains(p.Key) != true && hiddenKeys?.Contains(p.Key) != true)
                .OrderBy(p => FitRank(p.FitClass))
                .ThenBy(p => (p.Cohorts ?? new List<string>()).Any(c => c is "new" or "recently_updated") ? 0 : 1)
                .ThenBy(p => p.Key, StringComparer.Ordinal)
                .Take(maximumCards)
                .Select(p => BuildCard(p, provenance, italian))
                .ToList();
            string? empty = cards.Count > 0 ? null : EmptyText(report, (deferredKeys?.Count ?? 0) > 0);
            return new ModelSuggestionSection(title, disclaimer, hardware, cards, empty);
        }

        private static string EmptyText(SuggestionFeedReportDto report, bool someDeferred) => report.Outcome switch
        {
            "skipped_gaming" => UiText.Pick("No suggestions yet: the last check was skipped because Gaming mode was active.", "Ancora nessun suggerimento: l'ultimo controllo è stato saltato perché la modalità Gaming era attiva."),
            "skipped_disabled" => UiText.Pick("No suggestions yet: automatic maintenance is turned off.", "Ancora nessun suggerimento: la manutenzione automatica è disattivata."),
            "busy" => UiText.Pick("No suggestions yet: the last check was busy and will be retried.", "Ancora nessun suggerimento: l'ultimo controllo era occupato e verrà ritentato."),
            "error" => UiText.Pick("No suggestions yet: the last check failed. Nothing was assumed.", "Ancora nessun suggerimento: l'ultimo controllo non è riuscito. Non è stato ipotizzato nulla."),
            _ => someDeferred
                ? UiText.Pick("No more suggestions right now. Deferred ones return after PaRuX restarts.", "Nessun altro suggerimento al momento. Quelli rimandati tornano al riavvio di PaRuX.")
                : UiText.Pick("No suggestions yet. The last check found no public model that beats what is installed on this PC.", "Ancora nessun suggerimento. L'ultimo controllo non ha trovato modelli pubblici migliori di quelli installati su questo PC.")
        };

        private static ModelSuggestionCard BuildCard(SuggestionFeedProposalDto p, string provenance, bool italian)
        {
            bool needsRuntime = p.Kind == KindNeedsRuntime;
            string repo = p.Repo!.Trim();
            ModelSuggestionFile? file = ModelSuggestionFile.From(p);
            return new ModelSuggestionCard(
                p.Key.Trim(),
                repo,
                repo,
                FormatSize(p.SizeBytes, italian) + (file is null ? " · " + UiText.Pick("file not pinned", "file non identificato") : " · " + file.RepoFilePath),
                (italian ? "Su questo PC: " : "On this PC: ") + FormatFit(p.FitClass, italian),
                CohortChips(p.Cohorts, italian),
                FormatCapability(p.Capability, italian),
                string.IsNullOrWhiteSpace(p.License) ? (italian ? "Licenza non dichiarata" : "Licence not declared")
                    : (italian ? "Licenza dichiarata dall'autore: " : "Publisher-declared licence: ") + p.License.Trim() + (italian ? " (non verificata)" : " (unverified)"),
                string.IsNullOrWhiteSpace(p.Reason) ? p.Detail ?? string.Empty : p.Reason!,
                provenance,
                CanReviewAndDownload: !needsRuntime && file is not null,
                RuntimeNoticeText: needsRuntime
                    ? (italian ? "Serve un runtime più recente. Aggiornalo prima in Runtime; il download non è offerto."
                        : "Needs a newer runtime before it can run. Update the runtime in Runtime Manager first; no download is offered.")
                    : file is null ? UiText.Pick("This saved suggestion does not identify an exact file. Review a new check or open Discover.",
                        "Questo suggerimento salvato non identifica un file preciso. Verifica un nuovo controllo o apri Scopri.") : null,
                CanDefer: true,
                CanIgnore: true,
                Lane: ModelSuggestionLanePresenter.NormalizeLane(p.Lane) ?? ModelSuggestionLanePresenter.Standard,
                LaneEvidenceText: ModelSuggestionLanePresenter.NormalizeLane(p.Lane) == ModelSuggestionLanePresenter.Uncensored
                    ? (italian ? "Corsia Senza censura perché lo dichiara l'autore (" : "Uncensored lane because the publisher declares it (") + (string.IsNullOrWhiteSpace(p.LaneEvidence) ? (italian ? "indicatore non registrato" : "marker not recorded") : p.LaneEvidence!.Trim()) + ")."
                    : null,
                CapabilityGroup: ModelSuggestionLanePresenter.CapabilityGroupOf(p.Capability)) { ExactFile = file };
        }
    }

    public enum ModelCohortFilter { All, Popular, New, Updated, Trending }

    /// <summary>Pure cohort filter for the Candidates list (discovery provenance only, never quality).</summary>
    public static class ModelCohortFilterPresenter
    {
        public static string AutomationId(ModelCohortFilter filter) => "ModelHub_CohortFilter_" + filter;

        public static string Label(ModelCohortFilter filter, bool italian = false) => filter switch
        {
            ModelCohortFilter.Popular => italian ? "Popolari" : "Popular",
            ModelCohortFilter.New => italian ? "Nuovi" : "New",
            ModelCohortFilter.Updated => italian ? "Aggiornati" : "Updated",
            ModelCohortFilter.Trending => ModelSuggestionPresenter.CohortLabel("trending")!,
            _ => italian ? "Tutti" : "All"
        };

        public static bool Matches(ModelCohortFilter filter, IEnumerable<string>? cohorts)
        {
            if (filter == ModelCohortFilter.All) return true;
            string? wanted = filter switch
            {
                ModelCohortFilter.Popular => "popular",
                ModelCohortFilter.New => "new",
                ModelCohortFilter.Updated => "recently_updated",
                ModelCohortFilter.Trending => "trending",
                _ => null
            };
            return wanted is not null && (cohorts ?? Array.Empty<string>()).Any(c =>
                string.Equals(c?.Trim(), wanted, StringComparison.OrdinalIgnoreCase)
                || (filter == ModelCohortFilter.Updated && string.Equals(c?.Trim(), "updated", StringComparison.OrdinalIgnoreCase)));
        }

        /// <summary>"Discovery feed: Popular, New" or an honest note when no feed label was recorded.</summary>
        public static string CohortLine(IEnumerable<string>? cohorts, bool italian = false)
        {
            IReadOnlyList<string> chips = ModelSuggestionPresenter.CohortChips(cohorts, italian);
            string head = italian ? "Feed di scoperta: " : "Discovery feed: ";
            return chips.Count == 0 ? head + (italian ? "non registrato" : "not recorded") : head + string.Join(", ", chips);
        }
    }

    /// <summary>Category filter for Search results; handles every category the server emits, including
    /// audio, abliterated and uncensored-roleplay, tolerant of case, spaces and underscores.</summary>
    public static class ModelCategoryFilter
    {
        public const string AllCategories = "All categories";

        /// <summary>Display text of one filter value; the value itself stays the matching key.</summary>
        public static string DisplayName(string value, bool italian = false) => !italian ? value : value switch
        {
            AllCategories => "Tutte le categorie",
            "general" => "generale",
            "coding" => "programmazione",
            "reasoning" => "ragionamento",
            "vision" => "visione",
            "reranker" => "riordinamento",
            "uncensored-roleplay" => "gioco di ruolo senza censura",
            "abliterated" => "senza rifiuti",
            _ => value
        };

        public static string Normalize(string? value) =>
            (value ?? string.Empty).Trim().ToLowerInvariant().Replace('_', '-').Replace(' ', '-');

        public static bool Matches(string? selected, string? category) =>
            string.IsNullOrWhiteSpace(selected)
            || string.Equals(selected.Trim(), AllCategories, StringComparison.OrdinalIgnoreCase)
            || Normalize(selected) == Normalize(category);
    }
}
