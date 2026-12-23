using System;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    public sealed record MediaSetupCardModel(
        bool Visible, string Headline, string Detail, string ButtonLabel, bool ButtonEnabled,
        bool ShowProgress, double Progress, bool Indeterminate);

    /// <summary>
    /// The Create status line shows the setup state only until something more specific replaces it (a validation error, a job,
    /// a result). The card's periodic refresh must never overwrite such a message, or an error vanishes within seconds.
    /// </summary>
    public static class CreateSetupStatusLine
    {
        public const string Checking = "Checking what image generation needs on this PC.";
        public const string Ready = "Create is ready. Every generation runs locally through PaRuX Core.";
        public const string NeedsSetup = "Image generation needs a one-time setup. Use the setup card in the Image section; everything runs and stays on this PC.";

        public const string Unavailable = "Image setup status is unavailable. Checking again automatically.";
        public const string ItUnavailable = "Stato della configurazione immagini non disponibile. Il controllo si ripeterà automaticamente.";

        public const string ItChecking = "Controllo di ciò che serve alla generazione di immagini su questo PC.";
        public const string ItReady = "Crea è pronto. Ogni generazione viene eseguita in locale tramite PaRuX Core.";
        public const string ItNeedsSetup = "La generazione di immagini richiede una configurazione una tantum. Usa la scheda di configurazione nella sezione Immagine; tutto viene eseguito e resta su questo PC.";

        public static string For(bool ready, bool italian = false) =>
            ready ? (italian ? ItReady : Ready) : (italian ? ItNeedsSetup : NeedsSetup);

        /// <summary>The Create mode whose tool the image-generation setup state describes.</summary>
        public const string ImageMode = "Image";

        /// <summary>
        /// The setup line for the selected Create mode. The image-generation setup state is only relevant on the Image tab:
        /// other tabs (Gallery, Video, Speech, ...) show nothing here so an unrelated banner never sits above them.
        /// <paramref name="imageReady"/> is null until the first setup status has arrived.
        /// </summary>
        public static string ForMode(string? mode, bool? imageReady, bool italian = false, bool statusUnavailable = false) =>
            !string.Equals(mode, ImageMode, StringComparison.Ordinal) ? string.Empty
            : statusUnavailable ? (italian ? ItUnavailable : Unavailable)
            : imageReady is null ? (italian ? ItChecking : Checking)
            : For(imageReady.Value, italian);

        /// <summary>True when the line still shows only a setup-state message (or nothing), so the refresh may update it.</summary>
        public static bool MayReplace(string? current) =>
            string.IsNullOrWhiteSpace(current) || current == Checking || current == Ready || current == NeedsSetup
            || current == Unavailable || current == ItUnavailable || current == ItChecking || current == ItReady || current == ItNeedsSetup;
    }

    /// <summary>What the Create "Set up image generation" card shows for one server state. Pure, so tests can pin it.</summary>
    public static class MediaSetupPresenter
    {
        // An older Core must reject the distinct verification route rather than
        // silently interpreting a verification click as a download-capable setup.
        public static string GuidedActionPath(string type, string? checkpointOffer, bool verifyOnly) => verifyOnly
            ? "/api/v1/media/setup/verify?type=" + Uri.EscapeDataString(type)
            : "/api/v1/media/setup/start?discover=true&type=" + Uri.EscapeDataString(type)
                + (checkpointOffer is null ? string.Empty : "&checkpointOffer=" + Uri.EscapeDataString(checkpointOffer));

        internal enum CheckpointReviewState { NotNeeded, Confirmed, Unconfirmed }

        internal static CheckpointReviewState ReadCheckpointReview(string type, MediaSetupStatus status,
            out MediaSetupCheckpointReview? reviewed, DateTime? nowUtc = null)
        {
            reviewed = null;
            string? stepId = type switch
            {
                "image" or "edit" or "video" => type + "-checkpoint",
                "music" => "music-model",
                "cutout" => "cutout-model",
                _ => null
            };
            if (stepId is null || status.InventoryReady || status.State is "running" or "queued" or "waiting" or "blocked")
                return CheckpointReviewState.NotNeeded;
            var steps = status.Steps?.Where(item => item?.Id == stepId).Take(2).ToArray();
            if (steps is not { Length: 1 }) return CheckpointReviewState.Unconfirmed;
            if (steps[0].State == "done" && status.CheckpointOffer is null && status.CheckpointReview is null)
                return CheckpointReviewState.NotNeeded;
            if (steps[0].State != "pending" || status.CheckpointReview is not { } review
                || !LowerHex(status.CheckpointOffer, 64) || review.Offer != status.CheckpointOffer
                || review.Type != type || review.FileName != status.CheckpointOfferName
                || review.Source is not ("discovered" or "seed") || review.Source != status.CheckpointOfferSource
                || (review.Source == "discovered" && !IsCurrentObservation(status.DiscoveryLastSuccessUtc, nowUtc ?? DateTime.UtcNow))
                || !SafeFileName(review.FileName) || !SafeRepository(review.Repository)
                || ((review.PublisherFilePath is not null || review.VisualPublisherFilePath is not null)
                    && ReviewedPublisherFilePath(review) is null)
                || ModelRevisionIdentity.Normalize(review.Revision) is not { } revision || revision != review.Revision
                || !LowerHex(review.Sha256, 64) || review.SizeBytes <= 0 || review.SizeBytes != steps[0].SizeBytes
                || review.PublisherLicense is not { Length: > 0 } license || license != steps[0].License
                || !ModelLicenseReviewRules.IsConservativePermissiveSpdx(license))
                return CheckpointReviewState.Unconfirmed;
            reviewed = review;
            return CheckpointReviewState.Confirmed;
        }

        internal sealed class CheckpointApproval
        {
            private sealed record Step(string Id, string State, long Bytes, string License);
            private readonly string _state;
            private readonly Step[] _steps;
            internal MediaSetupCheckpointReview Review { get; }

            private CheckpointApproval(MediaSetupStatus status, MediaSetupCheckpointReview review)
            {
                Review = review;
                _state = status.State;
                _steps = status.Steps.Select(ToStep).ToArray();
            }

            internal static CheckpointApproval? Capture(string type, MediaSetupStatus status)
                => IsReviewable(status) && ReadCheckpointReview(type, status, out var review) == CheckpointReviewState.Confirmed
                    && review is not null ? new(status, review) : null;

            internal bool Matches(string type, MediaSetupStatus? status)
                => status is not null && IsReviewable(status) && status.State == _state
                    && ReadCheckpointReview(type, status, out var review) == CheckpointReviewState.Confirmed
                    && review == Review && status.Steps.Select(ToStep).SequenceEqual(_steps);

            private static Step ToStep(MediaSetupStepDto step) => new(step.Id, step.State, step.SizeBytes, step.License);

            private static bool IsReviewable(MediaSetupStatus status) => !status.Ready && !status.InventoryReady
                && status.State is ("idle" or "failed" or "cancelled")
                && status.Steps is { Count: > 0 and <= 64 } && status.Steps.All(step => step is not null);
        }

        private static bool IsCurrentObservation(DateTime? observed, DateTime nowUtc) =>
            nowUtc.Kind == DateTimeKind.Utc && observed is { Kind: DateTimeKind.Utc } value && value != default
            && value <= nowUtc && nowUtc - value <= TimeSpan.FromHours(24);

        private static bool LowerHex(string? value, int size) => value is not null && value.Length == size
            && value.All(digit => digit is >= '0' and <= '9' or >= 'a' and <= 'f');

        private static bool SafeFileName(string? file) => file is { Length: > 0 and <= 255 } && file == file.Trim()
            && !file.EndsWith(".", StringComparison.Ordinal) && file != ".."
            && file.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.' or ' ' or '+');

        private static bool SafeRepository(string? repo) => repo is { Length: > 0 and <= 193 }
            && repo.Split('/') is { Length: 2 } parts && parts.All(part => part is { Length: > 0 and <= 96 }
                && char.IsAsciiLetterOrDigit(part[0]) && char.IsAsciiLetterOrDigit(part[^1])
                && !part.Contains("..", StringComparison.Ordinal)
                && part.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.'));

        private static string? ReviewedPublisherFilePath(MediaSetupCheckpointReview review)
        {
            if (review.Source != "discovered") return null;
            string? observed = review.Type switch
            {
                "music" when review.VisualPublisherFilePath is null => review.PublisherFilePath,
                "image" or "edit" or "video" when review.PublisherFilePath is null => review.VisualPublisherFilePath,
                _ => null
            };
            if (observed is not { Length: > 0 and <= 512 } path) return null;
            string[] parts = path.Split('/');
            if (parts[^1] != review.FileName || !SafeFileName(review.FileName)) return null;
            bool valid = review.Type == "music"
                ? parts.Length is >= 2 and <= 6 && parts[..^1].All(folder =>
                    folder is { Length: >= 1 and <= 64 } && char.IsAsciiLetterOrDigit(folder[0])
                    && char.IsAsciiLetterOrDigit(folder[^1])
                    && folder.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
                : parts.Length <= 16 && parts.All(IsReadableVisualPublisherPathPart);
            return valid ? path : null;
        }

        private static bool IsReadableVisualPublisherPathPart(string part) =>
            part.Length is >= 1 and <= 240 && part is not "." and not ".." && part == part.Trim()
            && !part.EndsWith(".", StringComparison.Ordinal)
            && part.All(ch => !char.IsControl(ch) && !char.IsSurrogate(ch)
                && char.GetUnicodeCategory(ch) is not (System.Globalization.UnicodeCategory.Format
                    or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator)
                && ch is not ('\\' or ':' or '<' or '>' or '"' or '|' or '?' or '*' or '#' or '%'));

        internal static string CheckpointReviewNote(MediaSetupCheckpointReview value, bool italian)
        {
            string Text(string en, string it) => italian ? it : en;
            string heading = value.Source == "discovered"
                ? Text("Discovered checkpoint", "Checkpoint rilevato") : Text("Bundled catalogue checkpoint", "Checkpoint del catalogo integrato");
            return heading + ": " + value.FileName + "\n"
                + Text("Publisher repository: ", "Repository del fornitore: ") + value.Repository + "\n"
                + (ReviewedPublisherFilePath(value) is { } path
                    ? Text("Publisher file: ", "File del fornitore: ") + path + "\n" : string.Empty)
                + Text("Immutable revision: ", "Revisione immutabile: ") + value.Revision + "\n"
                + Text("Exact size: ", "Dimensione esatta: ") + value.SizeBytes.ToString("N0",
                    italian ? System.Globalization.CultureInfo.GetCultureInfo("it-IT") : System.Globalization.CultureInfo.InvariantCulture)
                + " byte" + (!italian && value.SizeBytes != 1 ? "s" : "") + "\nSHA-256: " + value.Sha256 + "\n"
                + Text("Publisher-declared licence: ", "Licenza dichiarata dal fornitore: ") + value.PublisherLicense;
        }

        public static bool CanRefreshCatalogue(string type, MediaSetupStatus status) =>
            type is "image" or "edit" or "video" or "music" or "cutout" && !status.Ready && status.State is not ("running" or "queued" or "waiting");

        public static bool CanLocateLocalCutoutModel(string type, MediaSetupStatus status) =>
            type == "cutout" && !CorporateMode.IsActive && status.LocalCutoutModelImportAvailable
            && !status.Ready && !status.InventoryReady && status.State is ("idle" or "failed" or "cancelled" or "blocked");

        public static string LocalCutoutModelInstructions(bool italian = false) => italian
            ? "Se hai già il file BiRefNet-lite ONNX esatto, puoi copiarlo nella cartella gestita dopo una verifica del checksum. Non verrà scaricato o avviato nulla."
            : "If you already have the exact BiRefNet-lite ONNX file, you can copy it into managed storage after checksum verification. Nothing is downloaded or started.";

        public static bool CanLocateLocalDepthPack(string type, MediaSetupStatus status) =>
            type == "3d" && status.LocalDepthPackImportAvailable && !status.Ready && !status.InventoryReady
            // Blocked with the explicit capability is the normal missing-depth state.
            && status.State is ("idle" or "failed" or "cancelled" or "blocked");

        public static bool CanVerifyMusicCheckpointBeforeRuntime(string type, MediaSetupStatus status) =>
            type == "music" && status.LocalMusicCheckpointVerificationAvailable && !status.InventoryReady && !status.Ready
            && status.LocalMusicCheckpointVerifiedUtc is null
            && status.State is ("idle" or "failed" or "cancelled" or "blocked");

        public static string? LocalMusicCheckpointNote(string type, MediaSetupStatus status, bool italian = false) =>
            type == "music" && !status.InventoryReady && status.LocalMusicCheckpointVerificationAvailable
            && status.LocalMusicCheckpointVerifiedUtc is { Kind: DateTimeKind.Utc } checkedAt
                ? (italian ? "Checksum del checkpoint locale verificato il " : "Local checkpoint checksum verified on ")
                    + checkedAt.ToLocalTime().ToString("g")
                    + (italian ? ". Il motore non è ancora pronto." : ". The engine is not ready yet.")
                : null;

        public static string LocalDepthPackInstructions(bool italian = false) => italian
            ? "Seleziona la cartella locale con config.json, preprocessor_config.json e model.safetensors del modello supportato Depth Anything V2 Small. PaRuX copia solo i file verificati, senza scaricare nulla o modificare gli originali."
            : "Select the local folder containing config.json, preprocessor_config.json, and model.safetensors for the supported Depth Anything V2 Small model. PaRuX copies only verified files, without downloading anything or changing the originals.";

        public static string LocalDepthPackImportFeedback(bool copied, bool statusAvailable, bool italian = false)
        {
            if (!copied) return italian
                ? "Importazione non confermata. Controlla che la cartella locale contenga tutti e tre i file attesi e che non sia già presente una copia gestita."
                : "Import not confirmed. Check that the local folder contains all three expected files and that a managed copy is not already present.";
            if (!statusAvailable) return italian
                ? "File copiati e verificati. Lo stato della configurazione non è disponibile; riprova dopo il prossimo aggiornamento."
                : "Files copied and verified. Setup status is unavailable; check again after the next refresh.";
            return italian
                ? "File copiati e verificati. Se compare «Verifica file», usalo per completare il controllo della configurazione. Il modello non è stato avviato."
                : "Files copied and verified. If Verify files is shown, use it to complete the setup check. The model was not started.";
        }

        public static string DiscoveryCatalogueNote(MediaSetupStatus status, bool italian = false)
        {
            if (status.DiscoveryLastSuccessUtc is not { } last)
                return italian ? "Nessuna ricerca online valida salvata." : "No successful online discovery is saved.";
            string catalogueDate = (italian ? "Ultima ricerca valida: " : "Last successful discovery: ")
                + last.ToLocalTime().ToString("g") + ".";
            if (status.HistoricalCheckpointName is not { } name) return catalogueDate;

            string note = italian ? "Risultato storico, non scaricabile" : "Historical result, not available to download";
            if (status.HistoricalCheckpointObservedUtc is { } observed)
                note += (italian ? ", osservato il " : ", observed ") + observed.ToLocalTime().ToString("g");
            return catalogueDate + " " + note + ": " + name + ".";
        }

        public static string DiscoveryRefreshFeedback(string outcome, bool italian = false) => (outcome, italian) switch
        {
            ("ok", false) => "Catalogue refreshed. Review the current offer before setting up.",
            ("ok", true) => "Catalogo aggiornato. Controlla la proposta attuale prima di configurare.",
            ("cooldown", false) => "A recent check already ran. Review the current offer.",
            ("cooldown", true) => "È già stato effettuato un controllo recente. Verifica la proposta attuale.",
            ("offline_cached", false) => "Hugging Face is unavailable. The last known catalogue was kept.",
            ("offline_cached", true) => "Hugging Face non è raggiungibile. È stato mantenuto l’ultimo catalogo disponibile.",
            ("failed_cached", false) => "The catalogue did not refresh. The last known catalogue was kept.",
            ("failed_cached", true) => "Il catalogo non è stato aggiornato. È stato mantenuto l’ultimo catalogo disponibile.",
            ("cancelled_internet_off", false) => "Internet is disabled. The catalogue did not refresh.",
            ("cancelled_internet_off", true) => "Internet è disattivato. Il catalogo non è stato aggiornato.",
            ("skipped_gaming", false) => "Gaming mode is on. The catalogue did not refresh.",
            ("skipped_gaming", true) => "La modalità Gaming è attiva. Il catalogo non è stato aggiornato.",
            ("busy", false) => "Another catalogue refresh is in progress.",
            ("busy", true) => "È in corso un altro aggiornamento del catalogo.",
            _ => italian ? "Aggiornamento del catalogo non confermato." : "Catalogue refresh was not confirmed."
        };

        internal static MediaSetupCardModel? PresentSpeechFileChecks(string type, MediaSetupStatus? status, bool italian = false)
        {
            // The one guided Speech step attests only installed packages.
            // Its "Ready" bit cannot attest a voice or transcription model.
            if (type != "speech"
                || status is not { Ready: true, InventoryReady: true, State: "completed", Error: null,
                    CurrentStepId: null, CheckpointOffer: null, CheckpointOfferName: null,
                    CheckpointOfferSource: null, CheckpointReview: null,
                    Steps: [{ Id: "speech-engine", State: "done", SizeBytes: 0 }] })
                return null;

            return new MediaSetupCardModel(true,
                italian ? "Pacchetti per la voce installati" : "Speech packages installed",
                italian
                    ? "La configurazione non ha verificato i modelli locali di voce e trascrizione. Apri le impostazioni per controllare i file Parakeet esistenti. Il collegamento non scarica modelli né avvia la generazione."
                    : "Setup did not verify local voice or transcription models. Open Settings to check existing Parakeet files. This link does not download models or start generation.",
                italian ? "Apri i controlli dei file locali" : "Open local speech file checks", true, false, 0, false);
        }

        public static MediaSetupCardModel Present(MediaSetupStatus status, string label = "image generation", bool italian = false)
        {
            if (status == null) throw new ArgumentNullException(nameof(status));
            string message = ServerNoteText.Localize(status.MessageNote, status.Message, italian);
            if (status.Ready)
                return new MediaSetupCardModel(false, string.Empty, string.Empty, string.Empty, false, false, 0, false);
            if (status.InventoryReady && status.State is not ("running" or "queued" or "waiting" or "blocked"))
            {
                string detail = italian
                    ? "I file sono presenti. Verifica i checksum locali senza scaricare nulla."
                    : "Files are present. Verify the local checksums without downloading anything.";
                if (status.State == "failed" && !string.IsNullOrWhiteSpace(message)) detail = message + " " + detail;
                return new MediaSetupCardModel(true, italian ? "Verifica dell’installazione" : "Verify the installation",
                    detail, italian ? "Verifica file" : "Verify files", true, false, 0, false);
            }
            if (italian) return PresentItalian(status, ItalianLabel(label));

            switch (status.State)
            {
                case "running":
                    bool known = status.TotalBytes > 0;
                    double fraction = known ? Math.Min(1.0, (double)status.BytesDownloaded / status.TotalBytes) : 0;
                    return new MediaSetupCardModel(true, "Setting up " + label, status.Message, "Cancel setup", true,
                        true, fraction, !known);
                case "queued":
                case "waiting":
                    return new MediaSetupCardModel(true, "Waiting for another setup to finish", status.Message,
                        "Set up " + label, false, false, 0, false);
                case "failed":
                    return new MediaSetupCardModel(true, Cap(label) + " setup stopped",
                        string.IsNullOrWhiteSpace(status.Error) ? status.Message : status.Message + " " + status.Error,
                        "Try again", true, false, 0, false);
                case "cancelled":
                    return new MediaSetupCardModel(true, Cap(label) + " setup was cancelled",
                        status.Message + " Downloads resume where they stopped.", "Resume setup", true, false, 0, false);
                case "blocked":
                    return new MediaSetupCardModel(true, Cap(label) + " is not available on this PC",
                        status.Message, "Set up " + label, false, false, 0, false);
                default:
                    var pending = status.Steps.Where(s => s.State == "pending").ToList();
                    long bytes = pending.Sum(s => s.SizeBytes);
                    string what = pending.Count == 0
                        ? status.Message
                        : "PaRuX will download and install, one verified step at a time: "
                          + string.Join(", ", pending.Select(s => s.Title)) + " (about " + FormatSize(bytes) + "). Licences: "
                          + string.Join(", ", pending.Where(s => !string.IsNullOrWhiteSpace(s.License)).Select(s => s.License + " (" + s.Title + ")")) + ".";
                    return new MediaSetupCardModel(true, "Set up " + label, what, "Set up " + label, true, false, 0, false);
            }
        }

        /// <summary>Italian names of the Create tools whose setup card uses this presenter; unknown labels (engine titles) pass through.</summary>
        private static string ItalianLabel(string label) => label switch
        {
            "image generation" => "generazione di immagini",
            "video generation" => "generazione video",
            "music" => "musica",
            "speech" => "voce",
            "image editing" => "modifica immagini",
            "image to 3D" => "da immagine a 3D",
            "background removal" => "rimozione sfondo",
            _ => label
        };

        private static MediaSetupCardModel PresentItalian(MediaSetupStatus status, string label)
        {
            string message = ServerNoteText.Localize(status.MessageNote, status.Message, true);
            switch (status.State)
            {
                case "running":
                    bool known = status.TotalBytes > 0;
                    double fraction = known ? Math.Min(1.0, (double)status.BytesDownloaded / status.TotalBytes) : 0;
                    return new MediaSetupCardModel(true, "Configurazione in corso: " + label, message, "Annulla configurazione", true,
                        true, fraction, !known);
                case "queued":
                case "waiting":
                    return new MediaSetupCardModel(true, "In attesa che finisca un'altra configurazione", message,
                        "Configura: " + label, false, false, 0, false);
                case "failed":
                    return new MediaSetupCardModel(true, "Configurazione interrotta: " + label,
                        string.IsNullOrWhiteSpace(status.Error) ? message : message + " " + status.Error,
                        "Riprova", true, false, 0, false);
                case "cancelled":
                    return new MediaSetupCardModel(true, "Configurazione annullata: " + label,
                        message + " I download riprendono da dove si erano fermati.", "Riprendi la configurazione", true, false, 0, false);
                case "blocked":
                    return new MediaSetupCardModel(true, Cap(label) + ": non disponibile su questo PC",
                        message, "Configura: " + label, false, false, 0, false);
                default:
                    var pending = status.Steps.Where(s => s.State == "pending").ToList();
                    long bytes = pending.Sum(s => s.SizeBytes);
                    string licenses = string.Join(", ", pending.Where(s => !string.IsNullOrWhiteSpace(s.License)).Select(s => s.License + " (" + ServerNoteText.StepTitle(s.Id, s.Title, true) + ")"));
                    string what = pending.Count == 0
                        ? message
                        : "PaRuX scaricherà e installerà, un passaggio verificato alla volta: "
                          + string.Join(", ", pending.Select(s => ServerNoteText.StepTitle(s.Id, s.Title, true))) + " (circa " + FormatSize(bytes) + "). Licenze: " + licenses + ".";
                    return new MediaSetupCardModel(true, "Configura: " + label, what, "Configura: " + label, true, false, 0, false);
            }
        }

        private static string Cap(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text.Substring(1);

        private static string FormatSize(long bytes) =>
            bytes >= 1024L * 1024 * 1024
                ? (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB"
                : (bytes / (1024.0 * 1024)).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
    }
}
