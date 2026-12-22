using System;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>
    /// Plain-words recommendation for the first-run model choice, built only from the hardware-fit verdict the Core already computed
    /// (Suitability, VRAM, RAM). It states what fits and how replies will feel; it never claims answer quality.
    /// </summary>
    public static class FirstModelRecommendationPresenter
    {
        /// <summary>The general-chat candidate to preselect, or null when none is recommended or it is no longer offered.</summary>
        public static FirstModelCandidate? PickRecommended(FirstModelAdvice? advice) =>
            PickRecommended(advice, DateTime.UtcNow);

        private static FirstModelCandidate? PickRecommended(FirstModelAdvice? advice, DateTime nowUtc)
        {
            if (advice == null || string.IsNullOrWhiteSpace(advice.RecommendedId)) return null;
            var rows = advice.Candidates.Where(item => item?.Model?.Id == advice.RecommendedId).Take(2).ToArray();
            // A saved public candidate may still be browsed when offline, but
            // the Core's hardware-fit ranking cannot make it a usable local starter.
            if (rows.Length != 1 || !FirstModelStarterEligibility.CanRecommend(rows[0])) return null;
            // Keep the automatic headline aligned with the guided review. A
            // stale or incomplete publisher pin may still be browsed manually.
            return rows[0].IsInstalled || !advice.DiscoveryFirst
                || (nowUtc.Kind == DateTimeKind.Utc && HasDownloadCapacity(rows[0])
                    && AutoSetupModelPicker.CanUseDiscoveryEvidence(advice, rows[0], new DateTimeOffset(nowUtc)))
                ? rows[0] : null;
        }

        /// <summary>Keep a manual choice if it is still listed, with current evidence. Otherwise
        /// resolve the current eligible default or none; never retain an older automatic pick.</summary>
        public static (FirstModelCandidate? Candidate, bool IsExplicit) ResolveSelection(
            FirstModelAdvice? advice, string? explicitlySelectedId)
        {
            if (advice == null) return (null, false);
            if (!string.IsNullOrWhiteSpace(explicitlySelectedId) &&
                advice.Candidates.FirstOrDefault(x => x?.Model?.Id == explicitlySelectedId) is { } explicitChoice)
                return (explicitChoice, true);
            return (PickRecommended(advice), false);
        }

        /// <summary>Snapshot of the manual choice, not a byte verification or download grant.</summary>
        internal sealed class ReviewedSelection
        {
            private readonly FirstModelCandidate _from;
            private readonly ModelChoice _choice;
            private readonly Part?[] _files;
            private readonly FitDecision _fit;

            internal ReviewedSelection(FirstModelCandidate candidate)
            {
                _from = candidate;
                _choice = Describe(candidate);
                _fit = DescribeFit(candidate);
                _files = candidate.Model.ProviderFiles?.Select(DescribePart).ToArray() ?? [];
            }

            internal string Id => _choice.Id;

            internal bool Matches(FirstModelCandidate candidate, bool requireSameFitDecision = false)
            {
                if (requireSameFitDecision && _fit != DescribeFit(candidate)) return false;
                if (_choice != Describe(candidate) || !_files.SequenceEqual(
                        candidate.Model.ProviderFiles?.Select(DescribePart) ?? Enumerable.Empty<Part?>()))
                    return false;
                // Discovery without an exact publisher artifact and installed
                // rows without a local observation may still be browsed on the
                // current panel. Neither can prove a match after refresh.
                bool snapshotOnly = _choice.SourceKind == "discovered"
                        && (string.IsNullOrEmpty(_choice.Revision) || _files.Length == 0 || _files.Any(part => part is null))
                    || _choice.Installed && _choice.InstalledWriteUtc is null;
                return !snapshotOnly || ReferenceEquals(_from, candidate);
            }

            private static ModelChoice Describe(FirstModelCandidate candidate)
            {
                var model = candidate.Model;
                return new(model.Id, model.SourceKind, candidate.IsInstalled, model.HuggingFaceRepoId,
                    model.ContentProfileId, model.RequiredBackend, model.ChosenQuant ?? model.QuantHint, model.EstimatedSizeBytes,
                    model.ProviderRevision, model.InstalledObservationWriteUtc);
            }

            private static FitDecision DescribeFit(FirstModelCandidate candidate) =>
                new(candidate.Suitability, candidate.RuntimeRequirementState, candidate.BackendAvailability,
                    candidate.DiskStatus, candidate.LicenseStatus, candidate.DeclaredLicense, candidate.Model.DeclaredLicense);

            private static Part? DescribePart(RecommendedModelPublisherFile? file) =>
                file is null ? null : new(file.Path, file.SizeBytes, file.Sha256);

            private sealed record ModelChoice(string Id, string SourceKind, bool Installed, string RepoId,
                string Lane, string? Backend, string Quantization, long Bytes, string? Revision, DateTime? InstalledWriteUtc);
            private sealed record Part(string Path, long Bytes, string Sha256);
            private sealed record FitDecision(string Fit, string? Runtime, string Availability, string Disk,
                string License, string? DeclaredLicense, string? ModelLicense);
        }

        internal static (FirstModelCandidate? Candidate, bool IsExplicit) ResolveReviewedSelection(
            FirstModelAdvice? advice, ReviewedSelection? reviewed)
        {
            if (advice is not null && reviewed is not null)
            {
                var rows = advice.Candidates.Where(item => item?.Model?.Id == reviewed.Id).Take(2).ToArray();
                if (rows.Length == 1 && reviewed.Matches(rows[0]))
                    return (rows[0], true);
            }
            return (PickRecommended(advice), false);
        }

        internal enum FirstModelHandoff { Browse, LocalPicker, ReviewedCatalogueFile, PortableRuntimeComponents, PortableVerifyOnly }

        internal static bool HasPortableStarter(FirstModelAdvice? advice, bool corporate) =>
            !corporate && !string.IsNullOrWhiteSpace(advice?.BundledPortableStarterModel);

        internal static bool ShouldReviewPortableRuntime(FirstModelAdvice? advice, bool corporate) =>
            HasPortableStarter(advice, corporate) && advice?.BundledPortableStarterCpuExecutablePresent != true;

        internal sealed class DisplayedHandoff
        {
            private readonly FirstModelAdvice? _advice;
            private readonly ReviewedSelection? _file;
            private readonly bool _corporate;

            internal DisplayedHandoff(FirstModelAdvice? advice, FirstModelCandidate? candidate, bool corporate, DateTime nowUtc)
            {
                _advice = advice;
                _corporate = corporate;
                Action = ResolveHandoff(advice, candidate, corporate, nowUtc);
                _file = Action == FirstModelHandoff.ReviewedCatalogueFile ? new ReviewedSelection(candidate!) : null;
            }

            internal FirstModelHandoff Action { get; }

            internal bool Matches(FirstModelAdvice? advice, FirstModelCandidate? candidate, bool corporate, DateTime nowUtc)
            {
                if (!ReferenceEquals(advice, _advice) || corporate != _corporate
                    || Action != ResolveHandoff(advice, candidate, corporate, nowUtc)) return false;
                return _file is null || candidate is not null && _file.Matches(candidate, requireSameFitDecision: true);
            }
        }

        private static FirstModelHandoff ResolveHandoff(FirstModelAdvice? advice, FirstModelCandidate? candidate,
            bool corporate, DateTime nowUtc)
        {
            if (HasPortableStarter(advice, corporate))
                return ShouldReviewPortableRuntime(advice, corporate)
                    ? FirstModelHandoff.PortableRuntimeComponents
                    : FirstModelHandoff.PortableVerifyOnly;
            if (UseLocalChatPicker(advice, candidate, corporate)) return FirstModelHandoff.LocalPicker;
            return !corporate && nowUtc.Kind == DateTimeKind.Utc
                && advice is { OfflineMode: false, CatalogFreshness: "live" }
                && candidate is { IsInstalled: false, LicenseStatus: "permissive",
                    Suitability: "FitsOnGpu" or "SplitWithRam" or "CpuOnly" }
                && candidate.RuntimeRequirementState is not ("NeedsRuntimeUpdate" or "NeedsUserAction" or "Unverified")
                && HasDownloadCapacity(candidate)
                && candidate.Model is { ContentProfileId: ModelContentProfileIds.Standard, RequiredBackend: "text" } model
                && model.CapabilityIds?.Contains(ModelCapabilityIds.GeneralChat, StringComparer.Ordinal) == true
                && !string.IsNullOrWhiteSpace(model.HuggingFaceRepoId)
                && AutoSetupModelPicker.HasCurrentPublisherOffer(model, advice.DiscoveryLastSuccessUtc, new DateTimeOffset(nowUtc))
                ? FirstModelHandoff.ReviewedCatalogueFile : FirstModelHandoff.Browse;
        }

        // A publisher pin describes the file, not the current ability to install it.
        private static bool HasDownloadCapacity(FirstModelCandidate candidate) =>
            candidate.BackendAvailability is "ready" or "installable"
            && candidate.DiskStatus is not ("not_enough_space" or "quota_exceeded");

        /// <summary>Pick download hints from the Core's existing on-device fit ranking.
        /// Seeds are only examples for a first offline visit, never a replacement for a discovery result.</summary>
        public static FirstModelCandidate[] PickDiscoveryHints(FirstModelAdvice? advice, DateTime? nowUtc = null)
        {
            DateTime now = nowUtc ?? DateTime.UtcNow;
            if (advice is not { Candidates: { } pool } || now.Kind != DateTimeKind.Utc)
                return Array.Empty<FirstModelCandidate>();

            DateTimeOffset observedNow = new(now);
            DateTime? last = advice.DiscoveryLastSuccessUtc;
            if (last is { } stamp)
            {
                if (!IsObservedUtc(stamp, now) || !advice.OfflineMode
                    && (advice.CatalogFreshness != "live" || now - stamp > TimeSpan.FromHours(24)))
                    return Array.Empty<FirstModelCandidate>();
            }
            else if (!advice.OfflineMode)
                return Array.Empty<FirstModelCandidate>();

            return pool
                .Where(candidate => FirstModelStarterEligibility.CanRecommend(candidate)
                    && !candidate.IsInstalled
                    && candidate.BackendAvailability is "ready" or "installable"
                    && candidate.DiskStatus is not ("not_enough_space" or "quota_exceeded")
                    && candidate.LicenseStatus == "permissive"
                    && candidate.Model is { IsGated: false, RequiredBackend: "text" } model
                    && !string.IsNullOrWhiteSpace(model.HuggingFaceRepoId)
                    && (last is { } publishedBatch
                        ? model.SourceKind == "discovered" && model.SizeBasis == "exact_hf_listing"
                            && (advice.OfflineMode || AutoSetupModelPicker.HasCurrentPublisherOffer(model, publishedBatch, observedNow))
                        : model.SourceKind == "curated"))
                .OrderByDescending(candidate => candidate.Rank)
                .DistinctBy(candidate => candidate.Model.HuggingFaceRepoId, StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToArray();

            static bool IsObservedUtc(DateTime stamp, DateTime upper) =>
                stamp.Kind == DateTimeKind.Utc && stamp != default && stamp <= upper;
        }

        /// <summary>One short sentence, e.g. "Fits your 16 GB graphics card, so replies are fast."</summary>
        public static string Reason(FirstModelCandidate candidate, FirstModelAdvice advice, bool italian)
        {
            if (candidate.IsInstalled)
                return italian ? "Già presente su questo PC. Non serve scaricarlo." : "Already on this PC. No download is needed.";

            string vram = Gb(advice.VramBytes), ram = Gb(advice.RamBytes);
            switch (candidate.Suitability)
            {
                case "FitsOnGpu" when vram.Length > 0:
                    return italian ? $"Entra nella tua scheda video da {vram} GB (stima di compatibilità)."
                                   : $"Fits your {vram} GB graphics card (hardware-fit estimate).";
                case "SplitWithRam" when vram.Length > 0 && ram.Length > 0:
                    return italian ? $"Usa insieme la scheda video ({vram} GB) e la memoria ({ram} GB), quindi può essere più lento."
                                   : $"Uses your graphics card ({vram} GB) and memory ({ram} GB) together, which reduces speed.";
                case "CpuOnly" when ram.Length > 0:
                    return italian ? $"Gira sul processore con i tuoi {ram} GB di memoria senza accelerazione GPU."
                                   : $"Runs on your processor with your {ram} GB of memory without GPU acceleration.";
                default:
                    return candidate.Reason;
            }
        }

        public static string Headline(FirstModelCandidate candidate, FirstModelAdvice advice, bool italian) =>
            (italian ? "Consigliato per il tuo PC: " : "Recommended for your PC: ") + candidate.Model.Title + ". " + Reason(candidate, advice, italian);

        /// <summary>Offline discovery is browse-only. Open the existing local picker instead of
        /// treating a saved online hint (or the absence of one) as a provider handoff.</summary>
        internal static bool UseLocalChatPicker(FirstModelAdvice? advice, FirstModelCandidate? choice, bool corporate) =>
            advice is not null && string.IsNullOrWhiteSpace(advice.BundledPortableStarterModel)
            && (choice?.IsInstalled == true || advice.OfflineMode && !corporate);

        /// <summary>Inventory presence does not prove that the configured local Chat can answer.</summary>
        public static string InstalledChatGuidance(bool italian) => italian
            ? "Se serve, apri Scegli un modello locale per Chat e conferma Usa per Chat. Controlla poi la risposta con Verifica la Chat locale."
            : "If needed, open Choose a local Chat model and confirm Use for Chat. Then use Verify local Chat to check that it answers.";

        /// <summary>Label for the single empty-chat button when no model is installed.</summary>
        public static string GetModelButtonText(FirstModelAdvice? advice, bool italian)
        {
            if (advice is { DiscoveryFirst: true, OfflineMode: true })
                return italian ? "Apri il Model Hub" : "Open Model Hub";
            FirstModelCandidate? pick = PickRecommended(advice);
            if (pick == null) return italian ? "Scarica un modello" : "Get a model";
            return (italian ? "Scarica un modello — consigliato: " : "Get a model — recommended: ") + pick.Model.Title;
        }

        /// <summary>Explains the absence of a starter without selecting a model or interpreting
        /// one candidate's refusal as the reason for an entire set.</summary>
        public static string? NoRecommendationReason(FirstModelAdvice? advice, bool italian) =>
            NoRecommendationReason(advice, italian, DateTime.UtcNow);

        private static string? NoRecommendationReason(FirstModelAdvice? advice, bool italian, DateTime nowUtc)
        {
            if (advice is not { DiscoveryFirst: true, Candidates: not null }
                || !string.IsNullOrWhiteSpace(advice.BundledPortableStarterModel) || PickRecommended(advice, nowUtc) != null)
                return null;
            if (advice.OfflineMode)
                return italian
                    ? "PaRuX è offline e non ha un modello di partenza da suggerire. Nel Model Hub puoi controllare i modelli già presenti sul PC."
                    : "PaRuX is offline and has no starter to suggest. Check the models already on this PC in Model Hub.";
            if (advice.CatalogFreshness != "live" || nowUtc.Kind != DateTimeKind.Utc
                || advice.DiscoveryLastSuccessUtc is not { } observed
                || !AutoSetupModelPicker.IsFreshUtc(observed, new DateTimeOffset(nowUtc)))
                return italian
                    ? "Non c'è una ricerca recente da usare per il consiglio. Puoi aggiornare i metadati pubblici senza scaricare i modelli."
                    : "There is no recent discovery to use for a recommendation. You can refresh public metadata without downloading models.";

            var standardChat = advice.Candidates.Where(candidate =>
                    candidate?.Model is { ContentProfileId: ModelContentProfileIds.Standard } model
                    && model.CapabilityIds?.Contains(ModelCapabilityIds.GeneralChat, StringComparer.Ordinal) == true
                    && (candidate.IsInstalled || model.SourceKind == "discovered"))
                .ToArray();

            if (standardChat.Length == 0)
                return italian
                    ? "La ricerca disponibile non contiene opzioni per la Chat standard da valutare. Puoi consultare le altre opzioni nel Model Hub."
                    : "The available discovery contains no Standard Chat options to assess. You can browse the other options in Model Hub.";
            if (standardChat.All(candidate => candidate.Suitability == "TooLarge"))
                return italian
                    ? "Le opzioni Chat standard osservate superano la memoria stimata per questo PC. Cerca un modello più piccolo nel Model Hub."
                    : "The observed Standard Chat options exceed the estimated memory available on this PC. Look for a smaller model in Model Hub.";
            if (standardChat.All(candidate => candidate.RuntimeRequirementState is "Unverified"))
                return italian
                    ? "La compatibilità del motore non è stata verificata per le opzioni Chat standard osservate. Puoi consultarle nel Model Hub."
                    : "Runtime compatibility was not verified for the observed Standard Chat options. You can still review them in Model Hub.";
            if (standardChat.All(candidate => candidate.RuntimeRequirementState is "NeedsRuntimeUpdate" or "NeedsUserAction"))
                return italian
                    ? "Le opzioni Chat standard osservate richiedono un aggiornamento o una modifica del motore. Controlla i dettagli nel Model Hub."
                    : "The observed Standard Chat options need a runtime update or a setup change. Check the details in Model Hub.";
            if (standardChat.All(candidate => !candidate.IsInstalled && candidate.DiskStatus is "not_enough_space" or "quota_exceeded"))
                return italian
                    ? "Le opzioni Chat standard osservate superano lo spazio libero o la quota dei modelli. Controlla lo spazio nel Model Hub."
                    : "The observed Standard Chat options exceed the free space or model quota. Check storage in Model Hub.";
            if (standardChat.All(candidate => !candidate.IsInstalled
                    && candidate.LicenseStatus is "review_required" or "undeclared" or "gated"))
                return italian
                    ? "Per le opzioni Chat standard osservate, la licenza o l'accesso richiedono una verifica manuale nel Model Hub."
                    : "For the observed Standard Chat options, licence or access needs manual review in Model Hub.";

            return italian
                ? "Nessuna opzione Chat standard ha superato tutte le verifiche per il consiglio. Nel Model Hub puoi controllare compatibilità, spazio, licenza e file disponibili."
                : "No Standard Chat option passed all recommendation checks. In Model Hub, you can review fit, storage, licences and available files.";
        }

        /// <summary>A historical catalogue observation, never evidence of a current
        /// recommendation, a live refresh, or the identity of an installed model.</summary>
        public static string? SavedDiscoveryDate(FirstModelAdvice? advice, bool italian, DateTime utcNow)
        {
            if (utcNow.Kind != DateTimeKind.Utc
                || advice is not { DiscoveryFirst: true, DiscoveryLastSuccessUtc: { Kind: DateTimeKind.Utc } observed }
                || advice.CatalogFreshness is not ("live" or "cached" or "stale")
                || observed == default || observed > utcNow)
                return null;

            if (advice.DiscoveryLastBroadSuccessUtc is { Kind: DateTimeKind.Utc } broad
                && broad > DateTime.UnixEpoch && broad <= observed)
                return (italian ? "Ricerca ampia dei modelli, aggiornata il " : "Broad model discovery updated on ")
                    + broad.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) + ".";
            return (italian ? "Ricerca modelli salvata, aggiornata il " : "Saved model discovery updated on ")
                + observed.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)
                + (italian ? ". Può riferirsi a un solo repository." : ". This may be a single-repository check.");
        }

        // A saved discovery or a first-offline example can be shown as context,
        // never as a new recommendation or a basis for a publisher review.
        internal static StartChatOfferPresentation? ClassifyStartChatOffer(
            FirstModelAdvice? advice, RecommendedModel? displayed, DateTime utcNow)
        {
            if (advice is null || displayed is null
                || !PickDiscoveryHints(advice, utcNow).Any(candidate => ReferenceEquals(candidate.Model, displayed)))
                return null;

            if (!advice.OfflineMode)
                return ModelHubSplitSetPresentation.IsCurrentDiscoveryRecommendation(advice, advice, displayed, new DateTimeOffset(utcNow))
                    ? StartChatOfferPresentation.Current : null;

            if (displayed.SourceKind == "curated" && advice.DiscoveryLastSuccessUtc is null)
                return StartChatOfferPresentation.OfflineExample;
            return advice.DiscoveryLastSuccessUtc is { } savedUtc
                && SavedDiscoveryDate(advice, italian: false, utcNow) is not null
                && displayed is { SourceKind: "discovered", PublicUngatedVerified: true,
                    ProviderObservedUtc: { Kind: DateTimeKind.Utc } observedUtc }
                && observedUtc != default && observedUtc <= savedUtc
                    ? StartChatOfferPresentation.SavedDiscovery : null;
        }

        public static string OfflineDiscoveryDate(FirstModelAdvice advice, bool italian, DateTime utcNow) =>
            SavedDiscoveryDate(advice, italian, utcNow) ?? (italian
                ? "Nessuna data verificata per una ricerca modelli salvata."
                : "No verified date is available for saved model discovery.");

        /// <summary>Calm explanation under the empty-chat headline (no error wording).</summary>
        public static string NoModelDescription(FirstModelAdvice? advice, bool italian, DateTime? utcNow = null)
        {
            DateTime now = utcNow ?? DateTime.UtcNow;
            FirstModelCandidate? pick = PickRecommended(advice, now);
            string basis = italian
                ? "PaRuX ha bisogno di un modello IA sul tuo PC per rispondere."
                : "PaRuX needs an AI model on your PC to reply.";
            string guidance = pick != null ? Reason(pick, advice!, italian)
                : NoRecommendationReason(advice, italian, now) ?? (italian
                    ? "Nessun modello di partenza consigliato per la chat generale. Puoi confrontare le opzioni nel Model Hub."
                    : "No general-chat starter is recommended. You can compare options in Model Hub.");
            if (advice is { DiscoveryFirst: true, OfflineMode: true }
                && string.IsNullOrWhiteSpace(advice.BundledPortableStarterModel))
                guidance += " " + OfflineDiscoveryDate(advice, italian, now);
            return basis + " " + guidance;
        }

        private static string Gb(long bytes) =>
            bytes <= 0 ? string.Empty : Math.Max(1, (int)Math.Round(bytes / 1024d / 1024d / 1024d)).ToString(CultureInfo.InvariantCulture);
    }
}
