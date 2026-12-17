using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services
{
    /// <summary>
    /// Bridges the Model Hub's file list and the detected hardware to the pure <see cref="QuantLadderPolicy"/>:
    /// which quantisation file to preselect for this PC, and the plain-language reason shown beside it.
    /// Nothing here downloads or starts anything; the user still reviews size, source and licence and can
    /// pick any other file.
    /// </summary>
    public static class ModelHubQuantAdvice
    {
        private const long MiB = 1024L * 1024;
        /// <summary>KV cache (about 8-16k context) plus compute buffers and the runtime.</summary>
        public const long DefaultReserveBytes = 1536L * MiB;
        /// <summary>Used when the live free-RAM figure is not reported: the share of total RAM assumed free on a desktop in use.</summary>
        public const double AssumedFreeRamFraction = 0.60;
        /// <summary>Used when live free VRAM is not reported: the share of total dedicated VRAM assumed free.</summary>
        public const double AssumedFreeVramFraction = 0.85;

        public sealed record Advice(int? PreferredIndex, string Text, QuantDecision Decision);

        public static QuantBudget BudgetFor(RuntimeManagerHardwareStatus? hardware) =>
            BudgetFor(hardware, DateTime.UtcNow, out _, out _);

        private static QuantBudget BudgetFor(RuntimeManagerHardwareStatus? hardware, DateTime nowUtc,
            out RuntimeDedicatedVramHeadroom? selectedHeadroom, out bool disputedVulkanCapacity)
        {
            selectedHeadroom = null;
            disputedVulkanCapacity = false;
            if (hardware == null) return new QuantBudget(0, 0, DefaultReserveBytes);

            RuntimeAcceleratorProfile? profile = hardware.AcceleratorProfile;
            long gpuFree = 0;

            if (profile != null)
            {
                // Normalized Core backend eligibility is authoritative.
                // Physical DXGI/NVIDIA VRAM alone does not prove that PaRuX
                // has an installed, usable text accelerator.
                if (profile.AcceleratorEligible && !profile.SharedMemoryPrimary)
                {
                    long capacity = Math.Max(0, profile.DedicatedVideoMemoryBytes);
                    bool requiresBoundSample = profile.Vendor is "amd" or "intel";
                    bool reportedWindowsVulkan = requiresBoundSample && profile is
                        { InventorySource: "dxgi", Backend: "text-vulkan", DedicatedVideoMemoryBytes: > 0 };
                    var inventory = reportedWindowsVulkan
                        ? ResourceHardwareSnapshotMapper.CompleteDxgiInventory(hardware) : null;
                    bool boundAdapter = ResourceHardwareSnapshotMapper.MatchesSelectedDiscreteWindowsAdapter(inventory, profile);
                    disputedVulkanCapacity = inventory is not null && !boundAdapter;
                    if (boundAdapter && profile.DedicatedHeadroom is { } sample
                        && sample.RemainingBudgetBytes >= 0 && sample.RemainingBudgetBytes <= capacity
                        && sample.StatusCheckedUtc.Kind == DateTimeKind.Utc && nowUtc.Kind == DateTimeKind.Utc
                        && sample.StatusCheckedUtc <= nowUtc && nowUtc - sample.StatusCheckedUtc <= TimeSpan.FromSeconds(30))
                        selectedHeadroom = sample;

                    // A legacy top-level sample may describe a different adapter than the
                    // re-resolved AMD/Intel Vulkan selection. Only use its bound profile sample.
                    long measuredFree = selectedHeadroom?.RemainingBudgetBytes
                        ?? (!requiresBoundSample && hardware.VramFreeMib is >= 0
                            ? Math.Min(capacity, (long)hardware.VramFreeMib.Value * MiB)
                            : (long)(capacity * AssumedFreeVramFraction));
                    // Complete contradictory evidence cannot donate a fallback
                    // capacity from a different or no-longer-selected adapter.
                    gpuFree = disputedVulkanCapacity ? 0 : Math.Clamp(measuredFree, 0, capacity);
                }
                // UMA: dedicated GPU budget must be zero because the shared
                // aperture and model RAM are backed by the same physical RAM.
                // QuantLadderPolicy must never count it twice. A conservative
                // RAM-budget path is safer than a false "Full GPU" promise.
            }
            else if (hardware.GpuDetected && hardware.VramTotalMib > 0)
            {
                // Older Core without a normalized profile: legacy, provisional
                // VRAM estimate. Preserve compatibility with existing installs.
                long totalMib = hardware.VramTotalMib;
                long freeMib = hardware.VramFreeMib.HasValue
                    ? Math.Clamp((long)hardware.VramFreeMib.Value, 0, totalMib)
                    : (long)(totalMib * AssumedFreeVramFraction);
                gpuFree = freeMib * MiB;
            }

            long totalRam = Math.Max(0, hardware.RamTotalBytes);
            long estimatedFreeRam = (long)(totalRam * AssumedFreeRamFraction);
            bool alreadyUsableBudget = profile?.UsableSystemRamBytes is long;
            long ramFree = profile?.UsableSystemRamBytes is long knownUsableRam
                ? Math.Clamp(knownUsableRam, 0, totalRam > 0 ? totalRam : long.MaxValue)
                : estimatedFreeRam;

            // Physical availability can reduce, but never expand, the conservative host budget.
            if (ObservedAvailableRam(hardware) is long observedRam)
                ramFree = Math.Min(ramFree, observedRam);

            return new QuantBudget(gpuFree, ramFree, DefaultReserveBytes, alreadyUsableBudget);
        }

        /// <summary>True for repositories that name their active parameters ("35B-A3B") or say MoE: the publisher's own words.</summary>
        private static long? ObservedAvailableRam(RuntimeManagerHardwareStatus hardware) =>
            hardware.RamTotalBytes > 0 && hardware.RamAvailableBytes is long observed
                && observed >= 0 && observed <= hardware.RamTotalBytes ? observed : null;

        public static bool LooksLikeMixtureOfExperts(string? repoId) => PaRuX.Intelligence.MixtureOfExpertsNaming.LooksLike(repoId);

        /// <param name="options">The listed files as built by <see cref="ModelHubSplitSetPresentation.BuildQuantChoiceOptions"/>.</param>
        /// <param name="pinnedSetName">Set name the user chose by hand, or null for the automatic choice.</param>
        /// <param name="kind">Mixture-of-Experts models use the 3-bit Dynamic floor.</param>
        /// <param name="evidence">Speeds measured on this PC for these options (by option index as a string); they decide before any estimate.</param>
        /// <param name="pinnedOptionIndex">Current index of an exact prior review, or -1 if it cannot be reselected.</param>
        public static Advice Build(
            IReadOnlyList<ModelHubSplitSetPresentation.QuantChoiceOption> options,
            RuntimeManagerHardwareStatus? hardware, QuantTask task, bool italian, string? pinnedSetName = null,
            QuantModelKind kind = QuantModelKind.Dense, IReadOnlyList<QuantEvidence>? evidence = null,
            int? pinnedOptionIndex = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            var candidates = new List<QuantCandidate>(options.Count);
            for (int i = 0; i < options.Count; i++)
            {
                ModelQuantChoice c = options[i].Choice;
                // The index is the identity: two files can share a quantisation label.
                // A publisher's repeat hash proves identical bytes, not their runtime residency.
                candidates.Add(new QuantCandidate(i.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    c.Quantization, c.SizeBytes, c.Complete, c.SetName));
            }
            string? pinnedId = null;
            if (pinnedOptionIndex is int exactIndex)
            {
                if (exactIndex >= 0 && exactIndex < options.Count && options[exactIndex].CanDownload)
                    pinnedId = candidates[exactIndex].Id;
            }
            else if (pinnedSetName != null)
                for (int i = 0; i < options.Count; i++)
                    if (string.Equals(options[i].Choice.SetName, pinnedSetName, StringComparison.OrdinalIgnoreCase))
                    {
                        if (pinnedId != null) { pinnedId = null; break; }
                        pinnedId = candidates[i].Id;
                    }

            // A manual selection is authoritative even while the hardware probe is unavailable.
            // Never silently replace a stale selection with a different quantisation.
            if ((pinnedOptionIndex.HasValue || pinnedSetName != null) && pinnedId == null)
            {
                var missing = new QuantDecision(QuantDecisionStatus.NoUsableVariant, null,
                    QuantPlacementPlan.Unknown,
                    "Your previous GGUF selection cannot be confirmed. PaRuX will not replace it automatically; refresh the list or choose another variant manually.",
                    "La selezione GGUF precedente non è confermabile. PaRuX non lo sostituisce automaticamente; aggiorna l'elenco oppure scegli una variante manualmente.",
                    false, false);
                return new Advice(null, italian ? missing.ReasonIt : missing.ReasonEn, missing);
            }
            if (hardware == null)
            {
                if (pinnedId != null)
                {
                    int pinIndex = int.Parse(pinnedId, System.Globalization.CultureInfo.InvariantCulture);
                    QuantCandidate selected = candidates[pinIndex];
                    var manual = new QuantDecision(QuantDecisionStatus.UserChoice, selected,
                        QuantPlacementPlan.Unknown,
                        "Your selected GGUF file remains selected. Hardware has not been detected; memory fit, acceleration and speed cannot be verified yet. Review its size and licence before download.",
                        "Il file GGUF scelto resta selezionato. L'hardware non è ancora stato rilevato; memoria, accelerazione e velocità non sono verificabili. Controlla dimensioni e licenza prima del download.",
                        false, false);
                    return new Advice(pinIndex, italian ? manual.ReasonIt : manual.ReasonEn, manual);
                }
                var none = new QuantDecision(QuantDecisionStatus.NoUsableVariant, null, QuantPlacementPlan.Unknown,
                    "Hardware not detected yet, so no file is recommended. Pick one yourself.",
                    "Hardware non ancora rilevato, quindi nessun file è consigliato. Scegline uno tu.", false, false);
                return new Advice(null, italian ? none.ReasonIt : none.ReasonEn, none);
            }

            QuantBudget budget = BudgetFor(hardware, DateTime.UtcNow, out RuntimeDedicatedVramHeadroom? headroom,
                out bool disputedVulkanCapacity);
            string disputed = italian
                ? " La GPU Vulkan selezionata non corrisponde in modo univoco all’inventario attuale; la sua VRAM non è stata conteggiata."
                : " The selected Vulkan adapter does not match the current inventory uniquely; its VRAM was not counted.";
            if (pinnedId == null && budget.GpuFreeBytes <= 0 && budget.RamFreeBytes <= 0
                && headroom is null && ObservedAvailableRam(hardware) is null)
            {
                // Distinguish "hardware unknown" from "this model is too large".
                // A missing Core probe must never look like a measured failure.
                var unknown = new QuantDecision(QuantDecisionStatus.NoUsableVariant, null,
                    QuantPlacementPlan.Unknown,
                    "Usable hardware memory is not measured yet. No variant is recommended; check Core hardware status or choose a file manually.",
                    "La memoria hardware utilizzabile non è stata ancora rilevata. Nessuna variante viene consigliata; controlla il Core oppure scegli un file manualmente.",
                    false, false);
                string reasonUnknown = italian ? unknown.ReasonIt : unknown.ReasonEn;
                return new Advice(null, reasonUnknown + (disputedVulkanCapacity ? disputed : string.Empty), unknown);
            }

            QuantDecision decision = QuantLadderPolicy.Decide(candidates, budget, task, pinnedId, kind, evidence);
            if (hardware.AcceleratorProfile is { AcceleratorEligible: true, SharedMemoryPrimary: true }
                && decision.Placement == QuantPlacementPlan.CpuOnly)
            {
                // A UMA iGPU (Vulkan, etc.) can use shared RAM without CPU
                // fallback. The quant chooser is only comparing bytes in a
                // single host pool and cannot certify runtime GPU placement.
                decision = decision with
                {
                    Placement = QuantPlacementPlan.Unknown,
                    ReasonEn = decision.ReasonEn.Replace(
                        "runs on the CPU from system RAM",
                        "was sized against shared system RAM",
                        StringComparison.OrdinalIgnoreCase)
                        + " Shared-memory GPU: this estimate avoids counting the same RAM twice; GPU acceleration and speed must be verified at launch.",
                    ReasonIt = decision.ReasonIt.Replace(
                        "gira sulla CPU dalla RAM di sistema",
                        "è dimensionato sulla RAM di sistema condivisa",
                        StringComparison.OrdinalIgnoreCase)
                        + " GPU a memoria condivisa: questa stima evita di contare due volte la RAM; accelerazione GPU e velocità vanno verificate all'avvio."
                };
            }
            int? index = decision.Selected != null && int.TryParse(decision.Selected.Id, out int parsed) ? parsed : null;
            string reason = italian ? decision.ReasonIt : decision.ReasonEn;
            if (index is int chosen ? options[chosen].Choice.IsSplit
                : options.Any(option => option.Choice.Complete && option.Choice.IsSplit))
            {
                reason += italian
                    ? " La stima include tutti i file del set GGUF. L’effettivo uso della memoria non è stato misurato."
                    : " The estimate includes every file in the GGUF set. Actual memory use has not been measured.";
            }
            if (headroom is { } sample)
            {
                string checkedAt = sample.StatusCheckedUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'",
                    System.Globalization.CultureInfo.InvariantCulture);
                reason += italian
                    ? $" Stima basata sul margine di VRAM dedicata dell’adattatore selezionato al controllo delle {checkedAt}; non è una prova di avvio."
                    : $" Estimate uses the selected adapter's dedicated VRAM headroom at the {checkedAt} check; it does not prove a successful launch.";
            }
            else if (disputedVulkanCapacity)
                reason += disputed;
            else if (hardware.AcceleratorProfile is { AcceleratorEligible: true, SharedMemoryPrimary: false,
                Vendor: "amd" or "intel", DedicatedVideoMemoryBytes: > 0 })
            {
                reason += italian
                    ? " Margine VRAM attuale non confermato; la stima usa la capacità dell’adattatore, non una misura."
                    : " Current VRAM headroom is unconfirmed; this uses a capacity estimate, not a measurement.";
            }
            string prefix = decision.Status == QuantDecisionStatus.Selected
                ? (italian ? "Consigliato per questo PC: " : "Recommended for this PC: ")
                : string.Empty;
            return new Advice(index, prefix + reason, decision);
        }
    }
}
