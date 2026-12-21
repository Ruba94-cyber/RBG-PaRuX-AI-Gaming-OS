using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class MediaBundledWorkflowReview
{
    internal static string? Describe(MediaCatalogueEntryDto entry, bool italian, DateTime? nowUtc = null)
    {
        DateTime now = nowUtc ?? DateTime.UtcNow;
        if (entry is not { Discovered: true, Lane: "standard", Support: "supported", SizeBasis: "exact_listing",
                WorkflowRequirements: { } requirements } || requirements.VariantId != entry.VariantId
            || requirements.FamilyId != entry.FamilyId || requirements.CapabilityId != entry.CapabilityId
            || requirements.Repository != entry.Repository || requirements.FileName != entry.FileName
            || requirements.Revision != entry.Revision || requirements.SizeBytes != entry.SizeBytes
            || requirements.Sha256 != entry.Sha256 || requirements.License != entry.License
            || !MediaCatalogueObservation.IsCurrent(requirements.PublisherObservedUtc, now)
            || requirements.SizeBytes is <= 0 or > 1024L * 1024 * 1024 * 1024
            || !Digest(requirements.Sha256) || ModelRevisionIdentity.Normalize(requirements.Revision) != requirements.Revision
            || string.IsNullOrEmpty(requirements.Revision) || !SafeLeaf(requirements.FileName) || !entry.FileName.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)
            || !ModelLicenseReviewRules.IsConservativePermissiveSpdx(entry.License)
            || requirements.Repository is not { Length: > 0 and <= 201 }
            || requirements.PublisherPath is not { Length: > 0 and <= 1024 }
            || requirements.Companions is not { Count: <= 8 })
            return null;
        string[] repository = requirements.Repository.Split('/');
        string[] source = requirements.PublisherPath.Split('/');
        if (repository.Length != 2 || !repository.All(RepoSegment) || !source.All(SafeLeaf)
            || source[^1] != entry.FileName
            || entry.DownloadUrl != $"https://huggingface.co/{entry.Repository}/resolve/{entry.Revision}/"
                + string.Join('/', source.Select(Uri.EscapeDataString)))
            return null;

        string T(string english, string it) => italian ? it : english;
        string? input = (entry.CapabilityId, requirements.Input, requirements.Output) switch
        {
            ("image.generate", "prompt", "image") => T("Text prompt → image.", "Prompt di testo → immagine."),
            ("image.edit", "image_and_prompt", "image") => T("Source image and text instructions → edited image.",
                "Immagine di partenza e istruzioni testuali → immagine modificata."),
            ("video.generate", "prompt", "video") => T("Text prompt → video. No start-image or audio input is verified by this review.",
                "Prompt di testo → video. Questa verifica non conferma ingressi di immagine iniziale o audio."),
            ("video.generate", "prompt_optional_start_image", "video") => T("Text prompt, with an optional start image → video. No audio input is verified.",
                "Prompt di testo, con immagine iniziale facoltativa → video. Nessun ingresso audio verificato."),
            _ => null
        };
        if (input is null) return null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { entry.FileName };
        var lines = new List<string>
        {
            input,
            T("Reviewed model listing: ", "File del modello esaminato: ") + entry.FileName + " · " + entry.Repository,
            T("Publisher revision: ", "Revisione del publisher: ") + entry.Revision,
            T("Publisher listing observed: ", "Metadati del publisher osservati il ")
                + requirements.PublisherObservedUtc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)
        };
        bool hasPreparation = requirements.CheckpointFolder is not null;
        if ((hasPreparation && !MediaWorkflowPreparationRules.AllowsCheckpointFolder(requirements.CheckpointFolder))
            || (!hasPreparation && requirements.Companions.Any(item => item is not null
                && (item.ModelFolder is not null || item.RecordedSource is not null))))
            return null;
        if (hasPreparation)
        {
            lines.Add(T("Preparation checklist (relative to ComfyUI's model root; not a local inventory check):",
                "Checklist di preparazione (percorsi relativi alla cartella modelli di ComfyUI; non è una verifica dei file locali):"));
            lines.Add("• " + T("Main model: ", "Modello principale: ") + requirements.CheckpointFolder + "/" + entry.FileName
                + " · " + FormatBytes(requirements.SizeBytes));
            lines.Add("  " + T("Reviewed publisher file: ", "File del publisher esaminato: ")
                + requirements.Repository + "/" + requirements.PublisherPath + " · " + requirements.License);
            lines.Add("  SHA-256: " + requirements.Sha256);
            lines.Add(T("Companion pins come from the bundled manifest; they were not checked online.",
                "Le fonti dei file complementari sono registrate nel manifesto integrato; non sono state ricontrollate online."));
        }
        else
            lines.Add(T("Additional bundled-workflow requirements (not a local inventory check):",
                "Requisiti aggiuntivi del grafo integrato (non è una verifica dei file locali):"));
        long total = requirements.SizeBytes;
        bool complete = hasPreparation;

        foreach (var component in requirements.Companions)
        {
            if (component is null || !SafeLeaf(component.FileName) || !seen.Add(component.FileName)
                || component.ListedBytes is <= 0 or > 1024L * 1024 * 1024 * 1024)
                return null;
            string? type = component.Role switch
            {
                "text_encoder" => T("Text encoder", "Codificatore del testo"),
                "vae" => T("Image encoding/decoding model (VAE)", "Modello di codifica/decodifica immagini (VAE)"),
                "diffusion_model" => T("Additional diffusion model", "Modello di diffusione aggiuntivo"),
                _ => null
            };
            if (type is null) return null;
            if (hasPreparation)
            {
                if (!MediaWorkflowPreparationRules.AllowsCompanionFolder(component.Role, component.ModelFolder)) return null;
                lines.Add("• " + type + ": " + component.ModelFolder + "/" + component.FileName);
                if (component.RecordedSource is { } recorded)
                {
                    if (!MediaWorkflowPreparationRules.IsCanonicalSource(recorded, component.FileName, component.ListedBytes))
                        return null;
                    lines.Add("  " + T("Recorded publisher file: ", "File del publisher registrato: ")
                        + recorded.Repository + "/" + recorded.PublisherPath);
                    lines.Add("  " + T("Recorded revision: ", "Revisione registrata: ")
                        + recorded.Revision + " · " + recorded.License + " · " + FormatBytes(component.ListedBytes!.Value));
                    lines.Add("  SHA-256: " + recorded.Sha256);
                    total += component.ListedBytes.Value;
                }
                else
                {
                    complete = false;
                    lines.Add("  " + T("No complete approved source pin is recorded. Confirm this dependency separately; do not substitute a similarly named file.",
                        "Non è registrata una fonte approvata con verifica completa. Verifica questa dipendenza separatamente; non sostituirla con un file dal nome simile."));
                }
                continue;
            }
            lines.Add("• " + type + ": " + component.FileName
                + (component.ListedBytes is { } bytes
                    ? " · " + T("listed size ", "dimensione pubblicata ") + (bytes / (1024m * 1024m)).ToString("N1",
                        CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US")) + " MiB"
                    : " · " + T("listed size unavailable", "dimensione pubblicata non disponibile")));
        }
        if (requirements.Companions.Count == 0)
            lines.Add(T("No separate companion files are declared for this bundled graph.",
                "Il grafo integrato non dichiara file complementari separati."));
        if (complete)
            lines.Add(T("Total listed model files (not a free-space estimate): ",
                "Totale dei file modello elencati (non è una stima dello spazio libero): ") + FormatBytes(total));
        else if (hasPreparation)
            lines.Add(T("Total listed bytes unavailable until every required source is recorded.",
                "Totale dei byte non disponibile finché non sono registrate tutte le fonti richieste."));
        lines.Add(T("This checks only the bundled graph and publisher listing. Local files, the renderer and readiness were not checked; nothing was downloaded.",
            "La verifica riguarda solo il grafo integrato e i metadati del publisher. File locali, renderer e operatività non sono stati verificati; non è stato scaricato nulla."));
        return string.Join("\n", lines);

        string FormatBytes(long bytes) => bytes.ToString("N0", CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US")) + " bytes";
    }

    private static bool RepoSegment(string value) => value.Length is > 0 and <= 100 && value is not "." and not ".."
        && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_');

    private static bool SafeLeaf(string? value) => value is { Length: > 0 and <= 200 } && value is not "." and not ".."
        && value == value.Trim() && !value.EndsWith(".", StringComparison.Ordinal)
        && !value.Any(ch => ch is '\\' or '/' or ':' or '<' or '>' or '|' or '"' or '?' or '*' || char.IsControl(ch)
            || char.IsSurrogate(ch) || char.GetUnicodeCategory(ch) == UnicodeCategory.Format);

    private static bool Digest(string? value) => value is { Length: 64 }
        && value.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
}
