using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

public enum MediaHubAction { None, Download, Installed }

/// <summary>One catalogue card in the Model Hub media section.</summary>
public sealed record MediaHubCard(
    string VariantId, string Title, string Subtitle, string Reason, string Status,
    MediaHubAction Action, string ActionLabel, bool IsBest, bool UsedAutomatically, MediaCatalogueEntryDto Entry,
    bool IsBestProposed = false, string Badge = "");

public sealed record MediaHubCapabilityModel(
    string CapabilityId, string Label, string AutomaticLine, MediaHubCard? Best,
    IReadOnlyList<MediaHubCard> Alternatives, string EmptyMessage,
    IReadOnlyList<MediaHubCard>? Discovered = null, string DiscoveredMessage = "")
{
    /// <summary>Models found on Hugging Face for this lane ("discovered, not curated"), best proposed first. Never null.</summary>
    public IReadOnlyList<MediaHubCard> DiscoveredCards { get; } = Discovered ?? Array.Empty<MediaHubCard>();
}

/// <summary>
/// Pure view model for the media section: per capability the best-fit model first (reason, fit class, size, licence), then
/// alternatives, split by the Standard / Uncensored lane. It only restates catalogue and estimate facts: fit is an estimate,
/// the tier is declared (not measured), and a model PaRuX cannot run is shown but never offered for download.
/// </summary>
public static class MediaHubPresenter
{
    public const string Standard = "standard";
    public const string Uncensored = "uncensored";
    public const string DeclaredTierNote = "declared tier, not measured";
    public const string BestForThisPcBadge = "Best for this PC";
    public const string DiscoveredNote = "discovered, not curated";
    public const string DiscoveredNoteItalian = "trovati online, non selezionati";

    private static bool CanShowSavedDiscovery(MediaCatalogueResponse catalogue) =>
        catalogue.DiscoveryStatus is not ("offline_unavailable" or "unavailable");

    /// <summary>Also part of automation ids, so it stays English unless a caller asks for display text.</summary>
    public static string LaneLabel(string lane, bool italian = false) =>
        lane == Uncensored ? (italian ? "Senza censura" : "Uncensored") : "Standard";

    /// <summary>The Model Hub tab to open first for the global content lane (Standard / Uncensored / Automatic): Uncensored opens the
    /// Uncensored group so its models are not hidden behind the Standard tab; Standard and Automatic open Standard.</summary>
    public static string InitialTabFor(string? globalLane) =>
        string.Equals(globalLane?.Trim(), "Uncensored", StringComparison.OrdinalIgnoreCase) ? Uncensored : Standard;

    /// <summary>One line for the Standard tab that says which uncensored models exist (catalogue and discovered) and where they are, so an
    /// uncensored-capable family such as Chroma is never invisible. Empty when the catalogue lists none.</summary>
    public static string UncensoredPointer(MediaCatalogueResponse catalogue, string globalLane, bool italian = false)
    {
        List<MediaCatalogueEntryDto> entries = catalogue.Capabilities.SelectMany(c => c.Entries).Where(e => e.Lane == Uncensored && (!e.Discovered || CanShowSavedDiscovery(catalogue))).ToList();
        if (entries.Count == 0) return string.Empty;
        List<string> names = entries.Where(e => !e.Discovered).Select(e => e.Title).Distinct(StringComparer.Ordinal).Take(4).ToList();
        int discovered = entries.Count(e => e.Discovered);
        string listed = string.Join(", ", names) + (discovered > 0
            ? (names.Count > 0 ? (italian ? " e " : " and ") : string.Empty) + discovered + (italian ? " trovati su Hugging Face" : " found on Hugging Face")
            : string.Empty);
        string when = string.Equals(globalLane?.Trim(), "Uncensored", StringComparison.OrdinalIgnoreCase)
            ? (italian ? "La tua corsia è Senza censura: vengono usati solo questi." : "Your content lane is Uncensored, so only these are used.")
            : string.Equals(globalLane?.Trim(), "Automatic", StringComparison.OrdinalIgnoreCase)
                ? (italian ? "La tua corsia è Automatica: sono usati solo se il prompt chiede esplicitamente contenuti per adulti."
                    : "Your content lane is Automatic: they are used only when the prompt explicitly asks for adult content.")
                : (italian ? "Sono usati solo con la corsia Senza censura, o Automatica con un prompt per adulti esplicito."
                    : "They are used only when the content lane is Uncensored, or Automatic with an explicit adult prompt.");
        return (italian ? "I modelli senza censura sono nella scheda Senza censura: " : "Uncensored models are listed in the Uncensored tab: ")
            + listed + ". " + when;
    }

    /// <summary>One input-oriented task from the current Standard discovery; no installed or runtime claim.</summary>
    internal static IReadOnlyList<MediaCatalogueEntryDto> StartImageGuideOffers(
        MediaCatalogueResponse catalogue, DateTime utcNow)
    {
        if (catalogue is not { DiscoveryStatus: "ok", DiscoveryLastSuccessUtc: { } observed,
                Capabilities.Count: <= 32 } || observed <= DateTime.UnixEpoch
            || !MediaCatalogueObservation.IsCurrent(observed, utcNow))
            return Array.Empty<MediaCatalogueEntryDto>();
        MediaCatalogueCapabilityDto[] videoGroups = catalogue.Capabilities
            .Where(item => item?.CapabilityId == ModelCapabilityIds.VideoGenerate).Take(2).ToArray();
        // The discovery store caps all capabilities together at 300 candidates. Leave room for
        // the bundled catalogue, but never render a truncated, possibly ambiguous video cohort.
        if (videoGroups is not [var video] || video.Entries is not { Count: <= 512 } entries)
            return Array.Empty<MediaCatalogueEntryDto>();
        var ids = entries.OfType<MediaCatalogueEntryDto>().ToLookup(row => row.VariantId, StringComparer.OrdinalIgnoreCase);
        var publisherFiles = entries.OfType<MediaCatalogueEntryDto>().Where(row => row.DownloadUrl is { Length: > 0 })
            .ToLookup(row => row.DownloadUrl, StringComparer.Ordinal);
        return entries.Where(entry =>
                entry is { Discovered: true, Lane: Standard, CapabilityId: ModelCapabilityIds.VideoGenerate,
                    Support: "supported", Downloadable: true, BundledVideoGraphAcceptsStartImage: true,
                    ManagedComfyCapacityFit: "fits" or "offload", EstimatedVramBytes: > 0,
                    VariantId.Length: > 0 and <= 200,
                    WorkflowRequirements: { Input: "prompt_optional_start_image", Output: "video", CheckpointFolder: not null } graph }
                && entry.FitClass == entry.ManagedComfyCapacityFit
                && graph.PublisherObservedUtc == observed
                && ids[entry.VariantId].Take(2).Count() == 1
                && publisherFiles[entry.DownloadUrl].Take(2).Count() == 1
                && MediaBundledWorkflowReview.Describe(entry, italian: false, utcNow) is not null)
            .OrderBy(entry => entry.ManagedComfyCapacityFit == "fits" ? 0 : 1)
            .ToArray();
    }

    public static IReadOnlyList<MediaHubCapabilityModel> Build(MediaCatalogueResponse catalogue, string lane, bool italian = false)
    {
        string l = lane == Uncensored ? Uncensored : Standard;
        var result = new List<MediaHubCapabilityModel>();
        foreach (MediaCatalogueCapabilityDto cap in catalogue.Capabilities)
        {
            List<MediaCatalogueEntryDto> inLane = cap.Entries.Where(e => e.Lane == l && !e.Discovered).ToList();
            // Discovered entries are listed apart, the best proposed one first; the server's order is kept within the rest.
            List<MediaCatalogueEntryDto> found = CanShowSavedDiscovery(catalogue)
                ? cap.Entries.Where(e => e.Lane == l && e.Discovered)
                    .OrderBy(e => e.IsBestProposed ? 0 : 1).ToList()
                : new List<MediaCatalogueEntryDto>();
            // Entries arrive ranked best-first, so the first runnable one that fits is the best for this lane.
            MediaCatalogueEntryDto? best = inLane.FirstOrDefault(e => e.Support == "supported" && e.FitClass != "too_large");
            List<MediaHubCard> alternatives = inLane.Where(e => !ReferenceEquals(e, best)).Select(e => Card(e, false, italian)).ToList();
            string label = ServerNoteText.CapabilityLabel(cap.CapabilityId, cap.Label, italian);
            string name = label.ToLowerInvariant();
            string empty = inLane.Count == 0
                ? (l == Uncensored
                    ? (italian ? "Nel catalogo non c'è ancora un modello senza censura per " + name + ". Un modello compare qui solo se il suo repository lo dichiara."
                        : "No uncensored " + name + " model is in the catalogue yet. A model is listed here only when its own repository declares it.")
                    : (italian ? "Nel catalogo non c'è un modello per " + name + "." : "No " + name + " model is in the catalogue."))
                : best is null ? (italian ? "Nessun modello eseguibile da PaRuX è adatto a questo PC per " + name + "; le alternative sono elencate sotto."
                    : "No catalogue model that PaRuX can run fits this PC for " + name + "; alternatives are listed below.")
                : string.Empty;
            string foundMessage = found.Count > 0 ? string.Empty
                : catalogue.DiscoveryStatus == "never_refreshed"
                    ? (italian ? "Ancora nessuna ricerca. Premi \"Aggiorna da Hugging Face\" per cercare modelli per " + name + " eseguibili da PaRuX."
                        : "Nothing discovered yet. Press \"Refresh from Hugging Face\" to look for " + name + " models PaRuX can run.")
                    : catalogue.DiscoveryLastSuccessUtc is null && catalogue.DiscoveryStatus != "ok"
                        ? (italian ? "Nessuna ricerca valida disponibile per " + name + "." : "No successful discovery is available for " + name + ".")
                        : (italian ? "Nella ricerca salvata non c'è un modello " + (l == Uncensored ? "senza censura" : "Standard") + " per " + name + "."
                            : "No " + l + " " + name + " model is in the saved discovery results.");
            result.Add(new MediaHubCapabilityModel(cap.CapabilityId, label, AutomaticLine(cap, italian), best is null ? null : Card(best, true, italian), alternatives, empty,
                found.Select(e => Card(e, false, italian)).ToList(), foundMessage));
        }
        return result;
    }

    internal static string AutomaticLine(MediaCatalogueCapabilityDto cap, bool italian = false)
    {
        string explanation = ServerNoteText.Localize(cap.AutomaticNote, cap.AutomaticExplanation, italian);
        return string.IsNullOrEmpty(cap.AutomaticFile)
            ? explanation
            : (italian ? "Uso automatico: " : "Use automatically: ") + cap.AutomaticFile + ". " + explanation;
    }

    internal static MediaHubCard Card(MediaCatalogueEntryDto e, bool best, bool italian = false)
    {
        string Text(string en, string it) => italian ? it : en;
        MediaHubAction action = e.Installed ? MediaHubAction.Installed : e.Downloadable ? MediaHubAction.Download : MediaHubAction.None;
        string label = action switch
        {
            MediaHubAction.Download => Text("Download (review licence first)", "Scarica (prima leggi la licenza)"),
            MediaHubAction.Installed => e.UsedAutomatically ? Text("Installed - used automatically", "Installato - usato in automatico") : Text("Installed", "Installato"),
            _ => e.Support != "supported" ? Text("Not runnable by PaRuX yet", "PaRuX non può ancora eseguirlo")
                : e.Discovered ? Text("Listing only · download not offered", "Solo elencato · download non offerto")
                : Text("Bundled with PaRuX workflows", "Incluso nei flussi di PaRuX")
        };
        string status = e.Support != "supported"
            ? Text("Listed only. ", "Solo elencato. ") + ServerNoteText.Localize(e.SupportNote, e.SupportReason, italian)
            : e.Installed ? (e.UsedAutomatically ? Text("Installed. Automatic mode uses this one.", "Installato. La modalità Automatica usa questo.")
                : Text("Installed.", "Installato.")) : string.Empty;
        string serverReason = ServerNoteText.Localize(e.ReasonNote, e.Reason, italian);
        string reason = best && !e.Reason.StartsWith("Best fit", StringComparison.Ordinal)
            ? Text("Best fit for this PC: ", "La scelta migliore per questo PC: ") + serverReason : serverReason;
        bool scoped = e.Discovered && e.Lane == Standard && e.ManagedComfyCapacityFit is not null;
        bool proposed = e.Discovered && e.IsBestProposed && (!scoped || e.ManagedComfyCapacityFit is "fits" or "offload");
        return new MediaHubCard(e.VariantId, e.Title, Subtitle(e, italian), reason, status.Trim(), action, label, best, e.UsedAutomatically, e,
            proposed, !proposed ? string.Empty : scoped ? Text("Recommended by capacity estimate", "Consigliato in base alla capacità stimata")
                : italian ? "Il migliore per questo PC" : BestForThisPcBadge);
    }

    internal static string? BundledVideoGraphInputLine(MediaCatalogueEntryDto e, bool italian)
    {
        if (e.CapabilityId != "video.generate") return null;
        bool? acceptsStartImage = e.Support is "supported" or "resolver_only" ? e.BundledVideoGraphAcceptsStartImage : null;
        return (acceptsStartImage, italian) switch
        {
            (true, false) => "Bundled graph accepts a start image; local runtime not verified.",
            (true, true) => "Il grafo integrato accetta un’immagine iniziale; runtime locale non verificato.",
            (false, false) => "Bundled graph is text-to-video only; local runtime not verified.",
            (false, true) => "Il grafo integrato è solo testo-video; runtime locale non verificato.",
            (_, false) => "Bundled video graph inputs unknown.",
            (_, true) => "Ingressi del grafo video integrato sconosciuti."
        };
    }

    /// <summary>Show source evidence only for this exact listing, never as local byte or runtime proof.</summary>
    internal static string? PublisherListingText(MediaCatalogueEntryDto entry, bool italian)
    {
        if (!entry.Discovered && string.IsNullOrEmpty(entry.Repository)) return null;
        static bool SafeRepoPart(string value) => value.Length is > 0 and <= 100 && value is not "." and not ".."
            && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_');
        string[] repo = (entry.Repository ?? string.Empty).Split('/');
        string? leaf = entry.FileName;
        bool validName = leaf is { Length: > 0 and <= 200 } && leaf is not "." and not ".." && leaf == leaf.Trim()
            && !leaf.EndsWith(".", StringComparison.Ordinal)
            && !leaf.Any(ch => ch is '/' or '\\' or ':' || char.IsControl(ch) || char.IsSurrogate(ch)
                || char.GetUnicodeCategory(ch) == System.Globalization.UnicodeCategory.Format);
        string? revision = ModelRevisionIdentity.Normalize(entry.Revision);
        bool hasPin = revision is not null && revision == entry.Revision
            && entry.Sha256 is { Length: 64 } hash
            && hash.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');
        if (repo.Length != 2 || !repo.All(SafeRepoPart) || !validName || !hasPin)
            return italian ? "Nessun record del publisher con file, revisione e SHA-256 esatti."
                : "No exact publisher record with a file, revision and SHA-256.";
        var lines = new List<string>
        {
            italian ? "Metadati del publisher. Non verificano il file locale né il runtime."
                : "Publisher metadata only. It does not verify local bytes or the runtime.",
            entry.Repository + " · " + leaf,
            (italian ? "Revisione: " : "Revision: ") + revision,
            "SHA-256: " + entry.Sha256
        };
        if (entry.SizeBasis == "exact_listing" && entry.SizeBytes > 0)
            lines.Add((italian ? "Dimensione pubblicata: " : "Listed size: ")
                + entry.SizeBytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " bytes");
        return string.Join("\n", lines);
    }

    internal static string? ManagedComfyCapacityLine(MediaCatalogueEntryDto e, bool italian)
    {
        if (!e.Discovered || e.Lane != Standard || e.ManagedComfyCapacityFit is null) return null;
        string capacity = (e.ManagedComfyCapacityFit, italian) switch
        {
            ("fits", false) => "Fits the estimated capacity budget for the observed managed ComfyUI package.",
            ("fits", true) => "Rientra nella capacità stimata per il pacchetto ComfyUI gestito osservato.",
            ("offload", false) => "Estimated to require offloading with the observed managed ComfyUI package.",
            ("offload", true) => "Per il pacchetto ComfyUI gestito osservato si stima un trasferimento parziale in RAM.",
            ("too_large", false) => "Exceeds the estimated capacity budget for the observed managed ComfyUI package.",
            ("too_large", true) => "Supera la capacità stimata per il pacchetto ComfyUI gestito osservato.",
            (_, false) => "No capacity estimate: the managed ComfyUI package, its dedicated adapter or the exact listing could not be confirmed.",
            (_, true) => "Stima non disponibile: pacchetto ComfyUI gestito, scheda dedicata o file esatto non confermati."
        };
        return capacity + (italian ? " Non verifica memoria libera, compatibilità, velocità o qualità."
            : " This does not verify free memory, compatibility, speed or quality.");
    }

    internal static string Subtitle(MediaCatalogueEntryDto e, bool italian = false)
    {
        string fit = e.FitClass switch
        {
            "fits" => italian ? "Entra in questa GPU" : "Fits this GPU",
            "offload" => italian ? "Usa anche la RAM (più lento)" : "Runs with offloading (slower)",
            "too_large" => italian ? "Troppo grande per questo PC" : "Too large for this PC",
            _ => italian ? "Compatibilità sconosciuta" : "Fit unknown"
        };
        string size = (e.SizeBasis == "exact_listing" ? string.Empty : "~") + FormatBytes(e.SizeBytes);
        if (e.Discovered)
            return (e.Lane == Standard && e.ManagedComfyCapacityFit is not null ? string.Empty : fit + " · ") + size + " · " + e.License + " · "
                + (italian ? DiscoveredNoteItalian : DiscoveredNote) + " · "
                + e.Downloads.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + (italian ? " download, " : " downloads, ")
                + e.Likes.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + (italian ? " mi piace" : " likes")
                + (e.Lane == Uncensored && e.LaneEvidence.Length > 0 ? (italian ? " · dichiarazione: " : " · lane evidence: ") + e.LaneEvidence : string.Empty);
        return fit + " · " + size + " · " + e.License + (italian ? " · livello " : " · tier ") + e.DeclaredTier + "/5 ("
            + (italian ? "livello dichiarato, non misurato" : DeclaredTierNote) + ")";
    }

    /// <summary>One line under the "Refresh from Hugging Face" button: how current the discovered list is.</summary>
    public static string DiscoveryStatusLine(MediaCatalogueResponse catalogue, bool italian = false)
    {
        string when = catalogue.DiscoveryLastSuccessUtc is { } t
            ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
        if (when.Length == 0 && catalogue.DiscoveryStatus == "offline_cached")
            return italian ? "Offline: nessuna ricerca valida salvata." : "Offline: no successful discovery is saved.";
        string since = when.Length > 0 ? when : "an earlier refresh";
        return (catalogue.DiscoveryStatus, italian) switch
        {
            ("ok", false) => "Discovered models last refreshed " + when + ".",
            ("ok", true) => "Modelli scoperti: ultimo aggiornamento " + when + ".",
            ("partial", false) => "Discovery on " + since + " was incomplete. Only independently verified offers are current.",
            ("partial", true) => "Ricerca del " + since + " incompleta. Solo le offerte verificate in modo indipendente sono aggiornate.",
            ("offline_cached", false) => "Offline: showing the saved list from " + since + ". Discovered downloads are unavailable.",
            ("offline_cached", true) => "Offline: elenco salvato del " + since + ". I download dei modelli scoperti non sono disponibili.",
            ("offline_unavailable", false) => "Offline: no successful discovery is saved.",
            ("offline_unavailable", true) => "Offline: nessuna ricerca valida salvata.",
            ("stale_cached", false) => "Showing the saved list from " + since + ". Refresh it before downloading a discovered model.",
            ("stale_cached", true) => "Elenco salvato del " + since + ". Aggiornalo prima di scaricare un modello scoperto.",
            ("unavailable", false) => "No successful discovery is available. The bundled catalogue is separate.",
            ("unavailable", true) => "Nessuna ricerca valida disponibile. Il catalogo integrato è separato.",
            ("refresh_required", true) => "Elenco precedente del " + since + ". Aggiorna da Hugging Face prima di scaricare un modello scoperto.",
            ("refresh_required", _) => "Showing the previous list from " + since + ". Refresh from Hugging Face before downloading a discovered model.",
            ("newer_catalogue", true) => "L’elenco del " + since + " è stato verificato da una versione più recente di PaRuX. Aggiorna PaRuX prima di scaricare.",
            ("newer_catalogue", _) => "The list from " + since + " was verified by a newer PaRuX version. Update PaRuX before downloading a discovered model.",
            ("failed_cached", true) when when.Length > 0 => "Hugging Face non ha risposto all’ultimo tentativo. Elenco salvato del " + since + ".",
            ("failed_cached", _) when when.Length > 0 => "Hugging Face could not be read at the last attempt; showing the list from " + since + ".",
            ("failed_cached", true) => "Nessuna ricerca valida disponibile. Il catalogo integrato è separato.",
            ("failed_cached", _) => "No successful discovery is available. The bundled catalogue is separate.",
            (_, true) => "Nessun aggiornamento su questo PC. La ricerca elenca i modelli, senza scaricarli.",
            _ => "Not refreshed yet on this PC. Discovery only lists models; it never downloads one."
        };
    }

    /// <summary>The status text after pressing Refresh, built from the server's honest outcome.</summary>
    public static string RefreshResultLine(MediaDiscoveryRefreshResultDto r, bool italian = false) => (r.Outcome, italian) switch
    {
        ("ok", false) => "Discovery completed: " + r.CandidateCount + " model(s) in the saved catalogue. Compatibility is estimated.",
        ("ok", true) => "Ricerca completata: " + r.CandidateCount + " modelli nel catalogo salvato. La compatibilità è stimata.",
        ("partial", false) => "Discovery was incomplete. Some model listings could not be verified.",
        ("partial", true) => "Ricerca incompleta. Alcuni elenchi di modelli non sono stati verificati.",
        ("cooldown", false) => "No new check: the most recent attempt is still within the retry interval.",
        ("cooldown", true) => "Nessuna nuova verifica: l’ultimo tentativo è ancora nell’intervallo di attesa.",
        ("offline_cached", false) => "Discovery could not reach Hugging Face. No new catalogue was verified.",
        ("offline_cached", true) => "Impossibile raggiungere Hugging Face. Nessun nuovo catalogo verificato.",
        ("failed_cached", false) when r.ErrorCode == "newer_access_proof" =>
            "Update PaRuX to refresh this catalogue; this version did not replace it.",
        ("failed_cached", true) when r.ErrorCode == "newer_access_proof" =>
            "Aggiorna PaRuX per aggiornare il catalogo: questa versione non lo ha sostituito.",
        ("failed_cached", false) when r.ErrorCode == "clock_unverified" =>
            "The PC clock could not verify the refresh date. No new catalogue was verified.",
        ("failed_cached", true) when r.ErrorCode == "clock_unverified" =>
            "L’orologio del PC non ha permesso di verificare la data. Nessun nuovo catalogo verificato.",
        ("skipped_gaming", false) => "Gaming mode is on, so discovery did not run.",
        ("skipped_gaming", true) => "La modalità Gaming è attiva: ricerca non eseguita.",
        ("busy", false) => "A discovery refresh is already running.",
        ("busy", true) => "È già in corso un aggiornamento della ricerca.",
        ("cancelled_internet_off", false) => "Discovery did not complete because Internet access is off.",
        ("cancelled_internet_off", true) => "Ricerca non completata perché l’accesso a Internet è disattivato.",
        (_, false) => "Discovery did not complete. No new catalogue was verified.",
        _ => "Ricerca non completata. Nessun nuovo catalogo verificato."
    };

    internal static string FormatBytes(long bytes)
    {
        double gb = bytes / (1024.0 * 1024 * 1024);
        return gb >= 1 ? gb.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB"
            : (bytes / (1024.0 * 1024)).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
    }

    /// <summary>The existing consent/revision-pinned download lane takes a RecommendedCheckpoint, so a downloadable catalogue
    /// entry is adapted to it; nothing else about the download path changes.</summary>
    public static RecommendedCheckpoint? ToDownload(MediaCatalogueEntryDto e)
    {
        if (!e.Downloadable || string.IsNullOrEmpty(e.DownloadUrl)) return null;
        return new RecommendedCheckpoint
        {
            Id = e.VariantId,
            Type = e.CapabilityId switch { ModelCapabilityIds.ImageEdit => "edit", ModelCapabilityIds.VideoGenerate => "video", _ => "image" },
            CapabilityId = e.CapabilityId,
            Title = e.Title,
            Description = e.Reason,
            HuggingFaceRepoId = e.Repository,
            FileName = e.FileName,
            DownloadUrl = e.DownloadUrl,
            EstimatedSizeBytes = e.SizeBytes,
            Revision = string.IsNullOrWhiteSpace(e.Revision) ? null : e.Revision.Trim(),
            Sha256 = string.IsNullOrWhiteSpace(e.Sha256) ? null : e.Sha256.Trim(),
            License = string.IsNullOrWhiteSpace(e.License) ? null : e.License.Trim()
        };
    }
}
