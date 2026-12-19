using System;
using System.Globalization;

namespace PaRuX.Services;

internal sealed record MediaIdleReleaseObservation(string? State, DateTime? AtUtc,
    bool? CachedModelsReleased, bool? AssistantUnloaded, Guid ObservationScope, string? NotAttemptedReason = null);

/// <summary>Report an operation observation, never inferred memory or current residency.</summary>
internal static class MediaIdleReleaseStatusText
{
    internal static string Present(MediaIdleReleaseObservation? row, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        string unavailable = Text("Idle cleanup status unavailable.", "Stato di rilascio dopo inattività non disponibile.");
        if (row is null || row.ObservationScope == Guid.Empty) return unavailable;
        bool? cache = row.CachedModelsReleased, assistant = row.AssistantUnloaded;
        if (row.State == "idle" && cache is null && assistant is null && row.NotAttemptedReason is null)
            return Text("No media idle cleanup is pending.", "Nessun rilascio dopo inattività in attesa.");
        if (row.AtUtc is not { Kind: DateTimeKind.Utc } observed || observed == default) return unavailable;
        if (cache is null && assistant is null && row.NotAttemptedReason is null)
        {
            if (row.State == "busy") return Text("Media work is running.", "Elaborazione multimediale in corso.");
            if (row.State == "armed")
                return Text("Idle cleanup is scheduled; nothing is confirmed yet.",
                    "Rilascio dopo inattività programmato; nessun esito ancora confermato.");
        }
        // This is the timestamp from the recorded observation, not the current
        // time, a countdown, or proof of the assistant's current residency.
        string AtRecordedTime() => Text(" Recorded: ", " Osservazione registrata: ")
            + observed.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture) + ".";
        if (row.NotAttemptedReason is { } reason)
        {
            if (row.State != "not-released" || cache is not null || assistant is not null) return unavailable;
            string? why = reason switch
            {
                "runtime-replaced" => Text("The media runtime changed.", "Il runtime multimediale è cambiato."),
                "superseded" => Text("New media work replaced the idle cycle.", "Una nuova elaborazione multimediale ha sostituito il ciclo di inattività."),
                "worker-quarantined" => Text("A media worker was isolated.", "Un processo multimediale era in quarantena."),
                "gpu-busy" => Text("Other GPU work remained active.", "Altre elaborazioni sulla GPU erano ancora in corso."),
                _ => null
            };
            return why is null ? unavailable
                : Text("Idle cleanup was not attempted. ", "Il rilascio dopo inattività non è stato tentato. ")
                  + why + " " + Text("VRAM was not measured.", "La VRAM non è stata misurata.") + AtRecordedTime();
        }
        if (row.State == "skipped")
            return Text("Idle cleanup was skipped or interrupted; passive memory recovery is unconfirmed.",
                "Rilascio dopo inattività saltato o interrotto; recupero passivo della memoria non confermato.") + AtRecordedTime();
        bool cacheConfirmed = cache == true, assistantConfirmed = assistant == true;
        bool valid = row.State switch
        {
            "released" => cacheConfirmed && assistantConfirmed,
            "partially-released" => cacheConfirmed != assistantConfirmed,
            "not-released" or "failed" => !cacheConfirmed && !assistantConfirmed,
            _ => false
        };
        if (!valid) return unavailable;
        string result = (cacheConfirmed
            ? Text("ComfyUI acknowledged the cache unload request.", "ComfyUI ha confermato la richiesta di scaricamento della cache.")
            : Text("ComfyUI cache unload unconfirmed.", "Scaricamento della cache ComfyUI non confermato."))
            + " " + (assistantConfirmed
                ? Text("The 4B assistant exited.", "Il processo dell’assistente 4B è terminato.")
                : Text("4B assistant exit unconfirmed.", "Terminazione dell’assistente 4B non confermata."));
        return Text("Last idle cleanup: ", "Ultimo rilascio dopo inattività: ") + result + " "
            + Text("VRAM was not measured.", "La VRAM non è stata misurata.") + AtRecordedTime();
    }
}
