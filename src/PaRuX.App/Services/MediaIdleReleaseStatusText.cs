using System;
using System.Globalization;

namespace PaRuX.Services;

internal sealed record MediaIdleReleaseObservation(string? State, DateTime? AtUtc,
    bool? CachedModelsReleased, bool? AssistantUnloaded, Guid ObservationScope);

/// <summary>Report an operation observation, never inferred memory or current residency.</summary>
internal static class MediaIdleReleaseStatusText
{
    internal static string Present(MediaIdleReleaseObservation? row, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        string unavailable = Text("Idle cleanup status unavailable.", "Stato di rilascio dopo inattività non disponibile.");
        if (row is null || row.ObservationScope == Guid.Empty) return unavailable;
        bool? cache = row.CachedModelsReleased, assistant = row.AssistantUnloaded;
        if (row.State == "idle" && cache is null && assistant is null)
            return Text("No media idle cleanup is pending.", "Nessun rilascio dopo inattività in attesa.");
        if (row.AtUtc is not { Kind: DateTimeKind.Utc } observed || observed == default) return unavailable;
        if (cache is null && assistant is null)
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
