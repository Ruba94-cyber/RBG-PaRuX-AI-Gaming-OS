using System;
using System.Collections.Generic;
using System.Text.Json;

namespace PaRuX.Services;

[Flags]
internal enum WithheldDocumentProjections
{
    None = 0, Word = 1, Workbook = 2, Presentation = 4, Archive = 8, Rtf = 16,
}

internal sealed record DocumentIndexUpdateCounts(int Indexed, int Unchanged, int MetadataOnly, int Failed,
    int Skipped, int Removed);

/// <summary>Count-only evidence from the existing folder status response. Never retains source names,
/// paths, document excerpts, diagnostic messages or file-level problems.</summary>
internal sealed record DocumentIndexStatusEvidence(DocumentIndexUpdateCounts? CompletedUpdate,
    WithheldDocumentProjections Withheld)
{
    internal static DocumentIndexStatusEvidence Read(JsonElement status, string sourceId)
    {
        WithheldDocumentProjections withheld = WithheldDocumentProjections.None;
        if (HasGuidance("rtfCacheGuidance", "rtf_rescan_required")) withheld |= WithheldDocumentProjections.Rtf;
        if (HasGuidance("wordCacheGuidance", "word_rescan_required")) withheld |= WithheldDocumentProjections.Word;
        if (HasGuidance("workbookCacheGuidance", "workbook_rescan_required")) withheld |= WithheldDocumentProjections.Workbook;
        if (HasGuidance("presentationCacheGuidance", "presentation_rescan_required")) withheld |= WithheldDocumentProjections.Presentation;
        if (HasGuidance("archiveCacheGuidance", "archive_rescan_required")) withheld |= WithheldDocumentProjections.Archive;

        DocumentIndexUpdateCounts? counts = null;
        if (!string.IsNullOrEmpty(sourceId) && status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty("job", out var job) && job.ValueKind == JsonValueKind.Object
            && HasString(job, "sourceId", sourceId) && HasString(job, "state", "done")
            && job.TryGetProperty("progress", out var progress) && progress.ValueKind == JsonValueKind.Object
            && HasString(progress, "state", "done")
            && TryCount(progress, "indexed", out int indexed)
            && TryCount(progress, "unchanged", out int unchanged)
            && TryCount(progress, "metadataOnly", out int metadataOnly)
            && TryCount(progress, "failed", out int failed)
            && TryCount(progress, "skipped", out int skipped)
            && TryCount(progress, "removed", out int removed))
            counts = new(indexed, unchanged, metadataOnly, failed, skipped, removed);
        return new(counts, withheld);

        bool HasGuidance(string property, string code) => status.ValueKind == JsonValueKind.Object
            && status.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.Object
            && HasString(item, "code", code);
    }

    private static bool HasString(JsonElement obj, string property, string expected) =>
        obj.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.String
        && string.Equals(item.GetString(), expected, StringComparison.Ordinal);

    private static bool TryCount(JsonElement obj, string property, out int count)
    {
        count = 0;
        return obj.TryGetProperty(property, out var item) && item.ValueKind == JsonValueKind.Number
            && item.TryGetInt32(out count) && count >= 0;
    }

    internal static string CompletedLabel(int failed, int problems, DocumentIndexStatusEvidence? evidence, bool italian)
    {
        bool needsAttention = failed > 0 || problems > 0 || evidence?.Withheld is not (null or WithheldDocumentProjections.None)
            || evidence?.CompletedUpdate is { MetadataOnly: > 0 } or { Failed: > 0 } or { Skipped: > 0 };
        return needsAttention
            ? (italian ? "Aggiornamento terminato con elementi da controllare" : "Update finished with items to check")
            : (italian ? "Aggiornamento terminato" : "Update finished");
    }

    internal static string IdleLabel(int files, int chunks, DocumentIndexStatusEvidence? evidence, bool italian)
    {
        if (evidence?.Withheld is not (null or WithheldDocumentProjections.None))
            return italian ? "Nuova indicizzazione necessaria" : "Reindex needed";
        if (files > 0 || chunks > 0)
            return italian ? "Indice presente; ultimo aggiornamento non disponibile" : "Index present; last update unavailable";
        return italian ? "Non ancora indicizzata" : "Not indexed yet";
    }

    internal string? Summary(bool completed, bool italian)
    {
        var lines = new List<string>(2);
        if (completed && CompletedUpdate is { } update)
            lines.Add(italian
                ? $"Ultimo aggiornamento: {update.Indexed:N0} indicizzati · {update.Unchanged:N0} invariati · {update.MetadataOnly:N0} solo metadati · {update.Failed:N0} non riusciti · {update.Skipped:N0} saltati · {update.Removed:N0} rimossi dall’indice."
                : $"Last update: {update.Indexed:N0} indexed · {update.Unchanged:N0} unchanged · {update.MetadataOnly:N0} metadata only · {update.Failed:N0} failed · {update.Skipped:N0} skipped · {update.Removed:N0} removed from index.");
        if (Withheld != WithheldDocumentProjections.None)
        {
            var formats = new List<string>(5);
            if (Withheld.HasFlag(WithheldDocumentProjections.Rtf)) formats.Add("RTF");
            if (Withheld.HasFlag(WithheldDocumentProjections.Word)) formats.Add("Word");
            if (Withheld.HasFlag(WithheldDocumentProjections.Workbook)) formats.Add(italian ? "fogli di calcolo" : "spreadsheets");
            if (Withheld.HasFlag(WithheldDocumentProjections.Presentation)) formats.Add(italian ? "presentazioni" : "presentations");
            if (Withheld.HasFlag(WithheldDocumentProjections.Archive)) formats.Add(italian ? "archivi" : "archives");
            if (formats.Count > 0)
                lines.Add(italian
                    ? $"Alcune copie indicizzate meno recenti sono escluse ({string.Join(", ", formats)}). Aggiorna questa cartella per tentare di renderle di nuovo ricercabili."
                    : $"Some older indexed copies are excluded ({string.Join(", ", formats)}). Update this folder to try to make them searchable again.");
        }
        return lines.Count == 0 ? null : string.Join("\n", lines);
    }
}
