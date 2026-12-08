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
        public static FirstModelCandidate? PickRecommended(FirstModelAdvice? advice)
        {
            if (advice == null || string.IsNullOrWhiteSpace(advice.RecommendedId)) return null;
            FirstModelCandidate? candidate = advice.Candidates.FirstOrDefault(x => x?.Model?.Id == advice.RecommendedId);
            return FirstModelStarterEligibility.CanRecommend(candidate) ? candidate : null;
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

        /// <summary>Pick download hints from the Core's existing on-device fit ranking.
        /// Seeds are only examples for a first offline visit, never a replacement for a discovery result.</summary>
        public static FirstModelCandidate[] PickDiscoveryHints(FirstModelAdvice? advice)
        {
            if (advice == null || (!advice.OfflineMode && !advice.DiscoveryLastSuccessUtc.HasValue))
                return Array.Empty<FirstModelCandidate>();

            bool hasDiscovery = advice.DiscoveryLastSuccessUtc.HasValue;
            return advice.Candidates
                .Where(candidate => FirstModelStarterEligibility.CanRecommend(candidate)
                    && !candidate.IsInstalled
                    && candidate.BackendAvailability is "ready" or "installable"
                    && candidate.DiskStatus is not ("not_enough_space" or "quota_exceeded")
                    && candidate.LicenseStatus == "permissive"
                    && candidate.Model is { IsGated: false, RequiredBackend: "text" } model
                    && !string.IsNullOrWhiteSpace(model.HuggingFaceRepoId)
                    && (hasDiscovery
                        ? model.SourceKind == "discovered" && model.SizeBasis == "exact_hf_listing"
                        : model.SourceKind == "curated"))
                .OrderByDescending(candidate => candidate.Rank)
                .DistinctBy(candidate => candidate.Model.HuggingFaceRepoId, StringComparer.OrdinalIgnoreCase)
                .Take(6)
                .ToArray();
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

        /// <summary>Inventory presence does not prove that the configured local Chat can answer.</summary>
        public static string InstalledChatGuidance(bool italian) => italian
            ? "Se serve, apri Scegli un modello locale per Chat e conferma Usa per Chat. Controlla poi la risposta con Verifica la Chat locale."
            : "If needed, open Choose a local Chat model and confirm Use for Chat. Then use Verify local Chat to check that it answers.";

        /// <summary>Label for the single empty-chat button when no model is installed.</summary>
        public static string GetModelButtonText(FirstModelAdvice? advice, bool italian)
        {
            FirstModelCandidate? pick = PickRecommended(advice);
            if (pick == null) return italian ? "Scarica un modello" : "Get a model";
            return (italian ? "Scarica un modello — consigliato: " : "Get a model — recommended: ") + pick.Model.Title;
        }

        /// <summary>Calm explanation under the empty-chat headline (no error wording).</summary>
        public static string NoModelDescription(FirstModelAdvice? advice, bool italian)
        {
            FirstModelCandidate? pick = PickRecommended(advice);
            string basis = italian
                ? "PaRuX ha bisogno di un modello IA sul tuo PC per rispondere."
                : "PaRuX needs an AI model on your PC to reply.";
            if (pick != null) return basis + " " + Reason(pick, advice!, italian);
            return basis + (italian
                ? " Nessun modello di partenza consigliato per la chat generale. Puoi confrontare le opzioni nel Model Hub."
                : " No general-chat starter is recommended. You can compare options in Model Hub.");
        }

        private static string Gb(long bytes) =>
            bytes <= 0 ? string.Empty : Math.Max(1, (int)Math.Round(bytes / 1024d / 1024d / 1024d)).ToString(CultureInfo.InvariantCulture);
    }
}
