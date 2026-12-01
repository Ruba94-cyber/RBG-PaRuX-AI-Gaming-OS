using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>What the "Tuning for your PC" status shows right now. Pure view model.</summary>
    public sealed record ModelTuningViewModel(
        bool Visible, string Title, string Detail, bool Busy, bool CanCancel, string? CancelId, string? ProposalText,
        string Severity, bool CanRunNow = false, string? Kind = null);

    /// <summary>
    /// Wording and selection for the non-modal "Tuning for your PC" status (Model Hub header, Chat footer, Create status).
    /// No UI and no HTTP, so it is unit-testable. Results are shown only as measured by the server, never invented.
    /// </summary>
    public static class ModelTuningPresenter
    {
        /// <summary>A finished result stays visible this long, then the status disappears by itself.</summary>
        public static readonly TimeSpan ResultLifetime = TimeSpan.FromMinutes(15);
        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        public static ModelTuningStatusDto Parse(string json)
        {
            ModelTuningStatusDto? status = JsonSerializer.Deserialize<ModelTuningStatusDto>(json, Json);
            status ??= new ModelTuningStatusDto();
            status.Items ??= new List<ModelTuningItemDto>();
            return status;
        }

        public static string StateLabel(ModelTuningItemDto item, bool? italian = null)
        {
            bool it = italian ?? UiText.IsItalian;
            return item.State switch
            {
                ModelTuningStates.Running => UiText.Pick("Tuning", "Ottimizzazione", it),
                ModelTuningStates.Queued => UiText.Pick("Queued", "In coda", it),
                ModelTuningStates.Applied => UiText.Pick("Applied", "Applicato", it),
                ModelTuningStates.Failed => UiText.Pick("Failed", "Non riuscito", it),
                _ => UiText.Pick("Skipped", "Saltato", it)
            };
        }

        /// <summary>One plain sentence: "Applied: +104% tokens/s" / "No faster profile found" / clear queued/waiting explanation.</summary>
        public static string ResultText(ModelTuningItemDto item, bool? italian = null)
        {
            bool it = italian ?? UiText.IsItalian;
            string unit = item.Kind == "media"
                ? UiText.Pick("faster image generation", "generazione immagini più veloce", it)
                : "tokens/s";
            switch (item.State)
            {
                case ModelTuningStates.Applied:
                    double gain = item.GainPercent ?? 0;
                    return UiText.Pick("Applied: +", "Applicato: +", it)
                        + Math.Round(gain, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)
                        + "% " + unit;
                case ModelTuningStates.Running:
                    return string.IsNullOrWhiteSpace(item.Reason)
                        ? UiText.Pick("Measures the fastest local settings for your GPU — no download",
                            "Misura le impostazioni locali più veloci per la tua GPU — nessun download", it)
                        : LocalizeReason(item.Reason!, it);
                case ModelTuningStates.Queued:
                    string what = UiText.Pick(
                        "Measures the fastest local settings for your GPU — no download",
                        "Misura le impostazioni locali più veloci per la tua GPU — nessun download", it);
                    string when = IsDefaultIdleReason(item.Reason)
                        ? UiText.Pick(
                            "Starts automatically after ~20s idle (no active generation, AC power, Gaming Mode off)",
                            "Parte automaticamente dopo ~20s di inattività (nessuna generazione attiva, alimentazione da rete, Gaming Mode disattivato)", it)
                        : LocalizeReason(item.Reason!, it);
                    return what + ". " + when;
                case ModelTuningStates.Failed:
                    return string.IsNullOrWhiteSpace(item.Reason)
                        ? UiText.Pick("Tuning failed; the default settings stay in use",
                            "Ottimizzazione non riuscita; restano attive le impostazioni predefinite", it)
                        : LocalizeReason(item.Reason!, it) + " "
                            + UiText.Pick("The default settings stay in use.", "Restano attive le impostazioni predefinite.", it);
                default:
                    return string.IsNullOrWhiteSpace(item.Reason)
                        ? UiText.Pick("Skipped", "Saltato", it)
                        : LocalizeReason(item.Reason!, it);
            }
        }

        private static bool IsDefaultIdleReason(string? reason) =>
            string.IsNullOrWhiteSpace(reason)
            || string.Equals(reason, "Starts shortly if the PC is idle", StringComparison.OrdinalIgnoreCase)
            || string.Equals(reason, "Waiting for the PC to be idle", StringComparison.OrdinalIgnoreCase);

        private static string LocalizeReason(string reason, bool it)
        {
            if (!it) return reason;
            return reason switch
            {
                "Measuring the fastest settings (KV cache, context, speculative decoding) on this PC" =>
                    "Misurazione delle impostazioni più veloci (cache KV, contesto, decodifica speculativa) su questo PC",
                "Measuring the fastest ComfyUI launch flags on this PC" =>
                    "Misurazione dei flag di avvio ComfyUI più veloci su questo PC",
                "Paused: Gaming Mode is on" => "In pausa: Gaming Mode è attivo",
                "Paused: running on battery" => "In pausa: funzionamento a batteria",
                "Waiting: the GPU is busy" => "In attesa: la GPU è occupata",
                "Waiting: the GPU is busy with a generation" => "In attesa: la GPU è occupata con una generazione",
                "Waiting: media engine setup is in progress" => "In attesa: installazione del motore multimediale in corso",
                "Waiting for the local runtime" => "In attesa del runtime locale",
                "Automatic tuning is off in Settings > Automatic checks" => "L'ottimizzazione automatica è disattivata in Impostazioni > Controlli automatici",
                "Automatic media tuning is off in Settings > Automatic checks" => "L'ottimizzazione multimediale automatica è disattivata in Impostazioni > Controlli automatici",
                "Cancelled by you" => "Annullato da te",
                "Already tuned for this PC" => "Già ottimizzato per questo PC",
                "Already tuned for this PC and media engine" => "Già ottimizzato per questo PC e motore multimediale",
                "Paused because you started using the model; it will retry later when the PC is idle" =>
                    "In pausa perché hai iniziato a usare il modello; riproverà quando il PC sarà inattivo",
                "Starts automatically after ~20s idle (no active generation, AC power, Gaming Mode off)" =>
                    "Parte automaticamente dopo ~20s di inattività (nessuna generazione attiva, alimentazione da rete, Gaming Mode disattivato)",
                "Starts automatically after ~2 min idle (no active generation, AC power, Gaming Mode off)" =>
                    "Parte automaticamente dopo ~2 min di inattività (nessuna generazione attiva, alimentazione da rete, Gaming Mode disattivato)",
                _ when reason.StartsWith("Starts automatically in ~", StringComparison.Ordinal) =>
                    reason.Replace("Starts automatically in ~", "Parte automaticamente tra ~", StringComparison.Ordinal)
                        .Replace("s if idle (no active generation, AC power, Gaming Mode off)",
                            "s se inattivo (nessuna generazione attiva, alimentazione da rete, Gaming Mode disattivato)", StringComparison.Ordinal),
                _ when reason.StartsWith("Paused after an earlier error; automatic retry in ~", StringComparison.Ordinal) =>
                    reason.Replace("Paused after an earlier error; automatic retry in ~",
                        "In pausa dopo un errore precedente; nuovo tentativo automatico tra ~", StringComparison.Ordinal),
                _ when reason.StartsWith("No faster profile found", StringComparison.Ordinal) =>
                    reason.Replace("No faster profile found", "Nessun profilo più veloce trovato", StringComparison.Ordinal),
                _ => reason
            };
        }

        public static string ProposalText(ModelTuningProposalDto? proposal, bool? italian = null)
        {
            if (proposal == null || string.IsNullOrWhiteSpace(proposal.FileName) || proposal.SizeBytes <= 0) return string.Empty;
            bool it = italian ?? UiText.IsItalian;
            double mb = proposal.SizeBytes / 1048576.0;
            string mbText = Math.Round(mb, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
            return it
                ? "Un modello draft può velocizzare questo modello (" + proposal.FileName + ", download " + mbText
                    + " MB). Nulla viene scaricato senza la tua scelta nell'Hub modelli."
                : "A draft head would speed this model up (" + proposal.FileName + ", download " + mbText
                    + " MB). Nothing is downloaded unless you choose it in Model Hub.";
        }

        /// <summary>Most suggestions the InfoBar spells out; the rest stay available through the tuning endpoint.</summary>
        public const int MaximumShownSuggestions = 3;

        /// <summary>
        /// "Next steps: 1. Try the Q4_K_M version of this model - about +45% tokens/s (estimate). 2. ..." for a finished job whose
        /// current settings are already the best measured. Empty when there is nothing to say. Never claims a gain the server did
        /// not label; a downloadable suggestion names the file and size and says it is chosen in Model Hub.
        /// </summary>
        public static string SuggestionsText(IList<ModelTuningSuggestionDto>? suggestions, bool? italian = null)
        {
            if (suggestions == null || suggestions.Count == 0) return string.Empty;
            bool it = italian ?? UiText.IsItalian;
            var parts = new List<string>();
            int number = 0;
            foreach (ModelTuningSuggestionDto s in suggestions.Where(x => !string.IsNullOrWhiteSpace(x.Title)).Take(MaximumShownSuggestions))
            {
                number++;
                string text = number.ToString(CultureInfo.InvariantCulture) + ". " + s.Title.Trim().TrimEnd('.');
                if (!string.IsNullOrWhiteSpace(s.ExpectedGain)) text += " - " + s.ExpectedGain.Trim().TrimEnd('.');
                if (s.ActionKind == "download_file" && !string.IsNullOrWhiteSpace(s.FileName) && s.SizeBytes > 0)
                    text += " [" + s.FileName + ", "
                        + Math.Round(s.SizeBytes / 1048576.0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture)
                        + UiText.Pick(" MB; choose it in Model Hub]", " MB; sceglilo nell'Hub modelli]", it);
                else if (s.ActionKind == "open_runtime_manager")
                    text += UiText.Pick(" [Runtime Manager]", " [Gestione runtime]", it);
                if (s.Kind == "info" && !string.IsNullOrWhiteSpace(s.Detail)) text += ". " + s.Detail.Trim();
                parts.Add(text.TrimEnd('.') + ".");
            }
            return parts.Count == 0 ? string.Empty
                : UiText.Pick("Next steps: ", "Prossimi passi: ", it)
                    + string.Join(" ", parts)
                    + UiText.Pick(" Nothing is downloaded unless you choose it.", " Nulla viene scaricato senza la tua scelta.", it);
        }

        /// <summary>The InfoBar's extra text: the draft-head hint (when no draft suggestion covers it) followed by the suggestions.</summary>
        public static string ExtraText(ModelTuningItemDto item, bool? italian = null)
        {
            bool draftCovered = item.Suggestions != null && item.Suggestions.Any(x => x.Kind == "draft_model");
            string proposal = draftCovered ? string.Empty : ProposalText(item.Proposal, italian);
            string suggestions = SuggestionsText(item.Suggestions, italian);
            return string.Join(" ", new[] { proposal, suggestions }.Where(x => !string.IsNullOrEmpty(x)));
        }

        /// <summary>
        /// The one item worth showing: a running job first, then a queued one, then the most recent result that is still fresh.
        /// <paramref name="activeOnly"/> (Chat footer / Create status) hides finished results.
        /// </summary>
        public static ModelTuningViewModel Present(ModelTuningStatusDto? status, DateTime nowUtc, bool activeOnly = false, string? kind = null, bool? italian = null)
        {
            var hidden = new ModelTuningViewModel(false, string.Empty, string.Empty, false, false, null, null, "none");
            if (status?.Items == null || status.Items.Count == 0) return hidden;
            bool it = italian ?? UiText.IsItalian;
            IEnumerable<ModelTuningItemDto> items = status.Items;
            if (kind != null) items = items.Where(i => i.Kind == kind);

            ModelTuningItemDto? pick = items.Where(i => i.State == ModelTuningStates.Running).OrderByDescending(i => i.UpdatedUtc).FirstOrDefault()
                ?? items.Where(i => i.State == ModelTuningStates.Queued).OrderByDescending(i => i.UpdatedUtc).FirstOrDefault();
            if (pick == null && !activeOnly)
                pick = items.Where(i => ModelTuningStates.IsTerminal(i.State) && nowUtc - i.UpdatedUtc <= ResultLifetime)
                    .OrderByDescending(i => i.UpdatedUtc).FirstOrDefault();
            if (pick == null) return hidden;

            bool active = !ModelTuningStates.IsTerminal(pick.State);
            string name = string.IsNullOrWhiteSpace(pick.ModelLabel) ? UiText.Pick("model", "modello", it) : pick.ModelLabel;
            string title = UiText.Pick("Tuning for your PC: ", "Ottimizzazione per il tuo PC: ", it) + name + " - " + StateLabel(pick, it);
            string severity = pick.State switch
            {
                ModelTuningStates.Applied => "success",
                ModelTuningStates.Failed => "warning",
                _ => "info"
            };
            string extra = ExtraText(pick, it);
            return new ModelTuningViewModel(true, title, ResultText(pick, it), pick.State == ModelTuningStates.Running,
                active, active ? pick.Id : null, string.IsNullOrEmpty(extra) ? null : extra, severity,
                CanRunNow: pick.State == ModelTuningStates.Queued, Kind: pick.Kind);
        }

        /// <summary>Single line for the Chat footer / Create status while a job is queued or running; empty otherwise.</summary>
        public static string FooterLine(ModelTuningStatusDto? status, DateTime nowUtc, string? kind = null, bool? italian = null)
        {
            ModelTuningViewModel vm = Present(status, nowUtc, activeOnly: true, kind: kind, italian: italian);
            return vm.Visible ? vm.Title + ". " + vm.Detail : string.Empty;
        }

        public static string SettingsExplanation => GetSettingsExplanation();

        public static string GetSettingsExplanation(bool? italian = null) => UiText.Pick(
            "After a model finishes downloading (or is first assigned a role), PaRuX measures the fastest settings for it on this PC "
            + "(KV cache, GPU offload, flash attention, threads, context, speculative decoding; for image models, the ComfyUI launch flags and low-VRAM options) "
            + "and keeps them only if they are "
            + "measurably faster and give the same quality. It starts a few seconds after the download when the PC is idle, and stops at "
            + "once if you start generating, turn on Gaming Mode, unplug to battery, or the GPU gets busy. It never downloads anything by itself. When nothing is faster it says how fast the model already runs "
            + "and suggests concrete next steps (a smaller quantization, a draft model, a lower context, another runtime, a distilled or fp8 image model).",
            "Al termine del download di un modello (o alla prima assegnazione di un ruolo), PaRuX misura le impostazioni più veloci su questo PC "
            + "(cache KV, offload GPU, flash attention, thread, contesto, decodifica speculativa; per i modelli immagini, i flag di avvio ComfyUI e le opzioni low-VRAM) "
            + "e le mantiene solo se sono misurabilmente più veloci e offrono la stessa qualità. Parte automaticamente quando il PC è inattivo e si ferma subito "
            + "se inizi a generare, attivi Gaming Mode, passi a batteria o la GPU diventa occupata. Non scarica mai nulla da solo. Quando nulla è più veloce mostra la velocità già misurata "
            + "e suggerisce i prossimi passi concreti (quantizzazione più piccola, modello draft, contesto ridotto, altro runtime, modello immagini distillato o fp8).",
            italian ?? UiText.IsItalian);
    }
}
