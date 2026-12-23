using System;
using System.Collections.Generic;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

public enum ModelHubTab { Start, Text, Media, Downloads, Discover }

/// <summary>Tab ids, labels and automation ids of the Model Hub selector bar. Pure.
/// "Start" is the home of the hub: one tile per capability (chat, images, video, voice, music, 3D) showing what is ready
/// and what is still missing. The other tabs are the detailed catalogues behind it.</summary>
public static class ModelHubTabs
{
    public static IReadOnlyList<ModelHubTab> All { get; } =
        new[] { ModelHubTab.Start, ModelHubTab.Discover, ModelHubTab.Text, ModelHubTab.Media, ModelHubTab.Downloads };

    public static string Label(ModelHubTab tab) => tab switch
    {
        ModelHubTab.Start => "Start",
        ModelHubTab.Discover => "Discover",
        ModelHubTab.Media => "Image, video & audio",
        ModelHubTab.Downloads => "Downloads",
        _ => "Chat models"
    };

    public static string Label(ModelHubTab tab, bool italian)
    {
        if (!italian) return Label(tab);
        return tab switch
        {
            ModelHubTab.Start => "Start",
            ModelHubTab.Discover => "Scopri",
            ModelHubTab.Media => "Immagini, video e audio",
            ModelHubTab.Downloads => "Download",
            _ => "Modelli di chat"
        };
    }

    public static string AutomationId(ModelHubTab tab) => tab switch
    {
        ModelHubTab.Start => "ModelHub_Tab_Start",
        ModelHubTab.Discover => "ModelHub_Tab_Discover",
        ModelHubTab.Media => "ModelHub_Tab_Media",
        ModelHubTab.Downloads => "ModelHub_Tab_Downloads",
        _ => "ModelHub_Tab_Text"
    };

    public static ModelHubTab Parse(string? tag) => tag switch
    {
        "Start" => ModelHubTab.Start,
        "Discover" => ModelHubTab.Discover,
        "Media" => ModelHubTab.Media,
        "Downloads" => ModelHubTab.Downloads,
        "Text" => ModelHubTab.Text,
        _ => ModelHubTab.Start
    };
}

/// <summary>One engine card of the Media tab (ComfyUI image/video/edit, speech, image-to-3D, music).</summary>
public sealed record MediaEngineHubCard(
    string Type, string Title, string AutomationId, bool Installed, string StatusLine, string SizeLine, string LicenseLine,
    string Detail, string ButtonLabel, bool ButtonEnabled, bool IsCancel, bool ShowProgress, double Progress, bool Indeterminate)
{
    public bool IsStatusRetry { get; init; }
}

public sealed record MediaEngineDefinition(string Type, string Title);

/// <summary>
/// Engine cards for the Model Hub. It adds the installed / size / licence facts the Create setup card hides once ready, and
/// reuses <see cref="MediaSetupPresenter"/> for every in-flight, failed, cancelled and blocked state so the wording stays one.
/// </summary>
public static class MediaEngineHubPresenter
{
    public static IReadOnlyList<MediaEngineDefinition> Engines { get; } = new[]
    {
        new MediaEngineDefinition("image", "Image engine (ComfyUI)"),
        new MediaEngineDefinition("video", "Video engine (ComfyUI)"),
        new MediaEngineDefinition("edit", "Image-edit engine (ComfyUI)"),
        new MediaEngineDefinition("speech", "Speech runtime packages"),
        new MediaEngineDefinition("3d", "Image-to-3D engine"),
        new MediaEngineDefinition("music", "Music engine")
    };

    public static string AutomationIdFor(string type) => "ModelHub_Engine_" + type;

    public static string TitleFor(MediaEngineDefinition engine, bool italian) => !italian ? engine.Title : engine.Type switch
    {
        "image" => "Motore immagini (ComfyUI)",
        "video" => "Motore video (ComfyUI)",
        "edit" => "Motore modifica immagini (ComfyUI)",
        "speech" => "Pacchetti del motore vocale",
        "3d" => "Motore da immagine a 3D",
        "music" => "Motore musica",
        _ => engine.Title
    };

    public static MediaEngineHubCard Unavailable(MediaEngineDefinition engine, string reason, bool italian = false) => new(
        engine.Type, TitleFor(engine, italian), AutomationIdFor(engine.Type), false, italian ? "Stato non disponibile" : "Status unavailable",
        string.Empty, string.Empty, reason, italian ? "Riprova" : "Retry", true, false, false, 0, false) { IsStatusRetry = true };

    public static MediaEngineHubCard Present(MediaEngineDefinition engine, MediaSetupStatus status, bool italian = false)
    {
        if (status == null) throw new ArgumentNullException(nameof(status));
        string Text(string en, string it) => italian ? it : en;
        string title = TitleFor(engine, italian);
        string size = SizeLine(status, italian);
        string license = LicenseLine(status, italian);
        if (status.Ready && engine.Type == "speech")
        {
            // An older Core may also report ready after only detecting Python packages.
            return new MediaEngineHubCard(engine.Type, title, AutomationIdFor(engine.Type), true,
                Text("Packages installed", "Pacchetti installati"), size, license, SpeechModelsNotVerified(italian),
                Text("Installed", "Installato"), false, false, false, 0, false);
        }
        if (status.Ready)
        {
            return new MediaEngineHubCard(engine.Type, title, AutomationIdFor(engine.Type), true, Text("Installed", "Installato"),
                size, license, string.IsNullOrWhiteSpace(status.Message) ? Text("Installed and verified.", "Installato e verificato.")
                    : ServerNoteText.Localize(status.MessageNote, status.Message, italian),
                Text("Installed", "Installato"), false, false, false, 0, false);
        }

        MediaSetupCardModel card = MediaSetupPresenter.Present(status, title, italian);
        bool running = status.State == "running";
        bool queued = status.State == "queued";
        string statusLine = status.State switch
        {
            "running" => Text("Installing", "Installazione in corso"),
            "queued" => Text("Queued", "In coda"),
            "failed" => Text("Setup stopped", "Configurazione interrotta"),
            "cancelled" => Text("Setup cancelled", "Configurazione annullata"),
            "blocked" => Text("Not available on this PC", "Non disponibile su questo PC"),
            "waiting" => Text("Waiting", "In attesa"),
            _ => Text("Not installed", "Non installato")
        };
        // The Create card words every button "Set up <label>"; in the Hub the engine's own title is already the card heading.
        string button = running ? Text("Cancel", "Annulla") : status.State switch
        {
            "queued" => Text("Queued", "In coda"),
            "failed" => Text("Try again", "Riprova"),
            "cancelled" => Text("Resume", "Riprendi"),
            _ => Text("Install", "Installa")
        };
        string detail = queued && !string.IsNullOrWhiteSpace(status.Message)
            ? ServerNoteText.Localize(status.MessageNote, status.Message, italian) : card.Detail;
        bool enabled = card.ButtonEnabled && status.State is not ("blocked" or "waiting" or "queued");
        return new MediaEngineHubCard(engine.Type, title, AutomationIdFor(engine.Type), false, statusLine,
            size, license, detail, button, enabled, running, card.ShowProgress, card.Progress, card.Indeterminate);
    }

    public static string SpeechModelsNotVerified(bool italian = false) => italian
        ? "Pacchetti installati. Modelli vocali e di trascrizione non verificati dalla configurazione: l’inferenza non scarica le risorse mancanti."
        : "Packages are installed. Voice and transcription models are not verified by setup; inference does not download missing assets.";

    internal static string SizeLine(MediaSetupStatus status, bool italian = false)
    {
        if (status.Steps.Count == 0) return string.Empty;
        long total = status.Steps.Sum(s => s.SizeBytes);
        if (total <= 0) return string.Empty;
        long pending = status.Steps.Where(s => s.State != "done").Sum(s => s.SizeBytes);
        return status.Ready || pending == 0
            ? (italian ? "Spazio su disco: " : "Size on disk: ") + FormatBytes(total)
            : (italian ? "Da scaricare: " : "Download: ") + FormatBytes(pending) + (italian ? " di " : " of ") + FormatBytes(total);
    }

    internal static string LicenseLine(MediaSetupStatus status, bool italian = false)
    {
        List<string> licenses = status.Steps.Select(s => s.License).Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return licenses.Count == 0 ? string.Empty : (italian ? "Licenza: " : "Licence: ") + string.Join(", ", licenses);
    }

    internal static string FormatBytes(long bytes) =>
        bytes >= 1024L * 1024 * 1024
            ? (bytes / (1024.0 * 1024 * 1024)).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + " GB"
            : (bytes / (1024.0 * 1024)).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
}

/// <summary>What the "Use this model" / "Automatic" controls of one catalogue card show.</summary>
public sealed record MediaSelectionModel(bool ShowUse, bool UseEnabled, string UseLabel, bool IsActive, string ActiveLine);

/// <summary>
/// Model selection per capability. "Use this model" pins the file as the checkpoint override for the media type (POST
/// /media/checkpoints/{type}); "Automatic" clears the override (POST .../reset) so the catalogue's best fit is used again.
/// </summary>
public static class MediaSelectionPresenter
{
    public static string SummarySource(MediaCheckpointStatus status, bool italian = false) => status.RoutingUsesOverride
        ? (italian ? "instradamento " + RouteName(status.RoutingMode, true) : status.RoutingMode + " routing")
            + (status.IsCheckpointPinned ? (italian ? " · scelta salvata ignorata" : " · saved pin shadowed") : string.Empty)
        : status.IsCheckpointPinned ? (italian ? "scelta manuale" : "custom selection") : (italian ? "selezione automatica" : "Automatic selection");

    private static string RouteName(string mode, bool italian) => !italian ? mode : mode switch
    {
        "Force" => "Forza",
        "Prefer" => "Preferisci",
        _ => "Automatico"
    };

    public static string SettingsBadge(MediaCheckpointStatus status, bool italian = false) => status.RoutingUsesOverride
        ? (italian ? "Instradamento " + RouteName(status.RoutingMode, true) : status.RoutingMode + " routing")
        : status.IsCheckpointPinned ? (italian ? "Manuale" : "Custom") : (italian ? "Automatico" : "Automatic");

    public static string? SettingsRoutingHint(MediaCheckpointStatus status, bool italian = false) => italian ? ItalianRoutingHint(status)
        : status.RoutingUsesOverride
        ? status.IsCheckpointPinned
            ? $"The active model is selected by {status.RoutingMode} routing; a saved checkpoint pin is shadowed."
            : $"The active model is selected by {status.RoutingMode} routing."
        : status.RoutingMode is "Force" or "Prefer"
            ? $"No {status.RoutingMode} model is currently available; the active checkpoint is the fallback."
            : null;

    private static string? ItalianRoutingHint(MediaCheckpointStatus status) => status.RoutingUsesOverride
        ? "Il modello attivo è scelto dall'instradamento " + RouteName(status.RoutingMode, true)
            + (status.IsCheckpointPinned ? "; la scelta salvata è ignorata." : ".")
        : status.RoutingMode is "Force" or "Prefer"
            ? "Nessun modello " + RouteName(status.RoutingMode, true) + " disponibile: si usa quello di riserva."
            : null;

    /// <summary>The checkpoint type ("image", "video", "edit") a catalogue capability is assigned through, or null for none.</summary>
    public static string? TypeFor(string capabilityId) => capabilityId switch
    {
        ModelCapabilityIds.ImageEdit => "edit",
        ModelCapabilityIds.VideoGenerate => "video",
        ModelCapabilityIds.ImageGenerate => "image",
        _ => null
    };

    public static MediaSelectionModel ForCard(MediaCatalogueEntryDto entry, MediaCheckpointStatus? current, bool italian = false)
    {
        string? type = TypeFor(entry.CapabilityId);
        // Only a model PaRuX has a validated workflow for, that is on disk in ComfyUI's folder, can be pinned.
        if (type == null || entry.Support != "supported" || !entry.Installed || string.IsNullOrEmpty(entry.FileName))
            return new MediaSelectionModel(false, false, string.Empty, false, string.Empty);

        bool routed = current?.RoutingUsesOverride == true;
        bool pinned = current != null && current.IsCheckpointPinned && !routed
            && string.Equals(current.CurrentFile, entry.FileName, StringComparison.OrdinalIgnoreCase);
        if (pinned)
            return new MediaSelectionModel(true, false, italian ? "In uso" : "In use", true, italian ? "Attivo: l'hai scelto tu." : "Active: you chose this model.");
        bool active = current != null && string.Equals(current.CurrentFile, entry.FileName, StringComparison.OrdinalIgnoreCase);
        string line = active ? RouteDescription(current!, italian) : string.Empty;
        return new MediaSelectionModel(true, true, italian ? "Usa questo modello" : "Use this model", active, line);
    }

    /// <summary>The per-capability header: which choice is active and whether the Automatic button does anything.</summary>
    public static (string ActiveLine, bool AutomaticEnabled, string AutomaticLabel) ForCapability(MediaCheckpointStatus? current, bool italian = false)
    {
        string Text(string en, string it) => italian ? it : en;
        string automatic = Text("Automatic", "Automatico");
        string automaticActive = Text("Automatic (active)", "Automatico (attivo)");
        if (current == null) return (Text("Active model unknown.", "Modello attivo sconosciuto."), false, automatic);
        if (current.RoutingUsesOverride)
        {
            string route = RouteName(current.RoutingMode is "Force" or "Prefer" ? current.RoutingMode : "Automatic", italian);
            string pinNote = current.IsCheckpointPinned
                ? Text(" A saved pin is shadowed by routing.", " La scelta salvata è ignorata dall'instradamento.") : string.Empty;
            return (Text($"Active: {current.CurrentFile} (selected by {route} routing).{pinNote}", $"Attivo: {current.CurrentFile} (scelto dall'instradamento {route}).{pinNote}"),
                current.IsCheckpointPinned, current.IsCheckpointPinned ? Text("Clear pinned model", "Rimuovi la scelta") : automaticActive);
        }
        if (current.IsCheckpointPinned)
            return (Text("Active: ", "Attivo: ") + current.CurrentFile + Text(" (your choice).", " (scelto da te)."), true, automatic);
        if (current.RoutingMode is "Force" or "Prefer")
        {
            string fallback = current.RoutingRefusalCode is null ? string.Empty : $" ({current.RoutingRefusalCode})";
            return (Text($"Active: {current.CurrentFile} (no {current.RoutingMode} model available{fallback}; using fallback).",
                $"Attivo: {current.CurrentFile} (nessun modello {RouteName(current.RoutingMode, true)} disponibile{fallback}; uso quello di riserva)."), false, automatic);
        }
        return (string.IsNullOrWhiteSpace(current.CurrentFile)
            ? Text("Automatic: no model installed yet.", "Automatico: nessun modello installato.")
            : Text("Automatic: ", "Automatico: ") + current.CurrentFile + ".", false, automaticActive);
    }

    internal static string DescribeMutation(string type, string? requestedFile, string title,
        MediaCheckpointStatus? receipt, bool italian)
    {
        string Text(string en, string it) => italian ? it : en;
        string unconfirmed = Text(
            "Model selection was not confirmed. Check the refreshed catalogue before trying again.",
            "La selezione del modello non è stata confermata. Controlla il catalogo aggiornato prima di riprovare.");
        if (type is not ("image" or "edit" or "video") || receipt is null || receipt.Type != type
            || string.IsNullOrWhiteSpace(receipt.Template)
            || receipt.RoutingMode is not ("Automatic" or "Force" or "Prefer"))
            return unconfirmed;

        if (requestedFile is null)
        {
            if (receipt.IsCheckpointPinned || !string.IsNullOrEmpty(receipt.PinnedFile)) return unconfirmed;
            if (!string.IsNullOrEmpty(receipt.RoutingRefusalCode))
                return Text("Saved pin cleared. Current routing still reports that it cannot start a job.",
                    "Selezione salvata rimossa. L’instradamento attuale segnala ancora che non può avviare un lavoro.");
            if (receipt.RoutingMode is "Force" or "Prefer")
                return Text("Saved pin cleared. The capability routing rule was not changed.",
                    "Selezione salvata rimossa. La regola di instradamento della funzione non è cambiata.");
            return Text("Saved pin cleared. Automatic selection is restored.",
                "Selezione salvata rimossa. La selezione automatica è stata ripristinata.");
        }

        if (string.IsNullOrWhiteSpace(requestedFile) || !receipt.IsCheckpointPinned
            || !string.Equals(receipt.PinnedFile, requestedFile, StringComparison.OrdinalIgnoreCase))
            return unconfirmed;
        if (!string.IsNullOrEmpty(receipt.RoutingRefusalCode))
            return title + Text(" was pinned, but current routing reports it cannot start a job.",
                " è stato fissato, ma l’instradamento attuale segnala che non può avviare un lavoro.");
        if (receipt.RoutingUsesOverride)
            return title + Text(" was pinned. The active model is still determined by capability routing.",
                " è stato fissato. Il modello attivo è ancora determinato dall’instradamento della funzione.");
        return string.Equals(receipt.CurrentFile, requestedFile, StringComparison.OrdinalIgnoreCase)
            ? title + Text(" was pinned and is the current selection.", " è stato fissato ed è la selezione attuale.")
            : unconfirmed;
    }

    private static string RouteDescription(MediaCheckpointStatus current, bool italian) => current.RoutingUsesOverride
        ? (italian ? "Attivo: scelto dall'instradamento " + RouteName(current.RoutingMode, true) + "." : $"Active: selected by {current.RoutingMode} routing.")
            + (current.IsCheckpointPinned ? (italian ? " La scelta salvata è ignorata." : " A saved pin is shadowed by routing.") : string.Empty)
        : current.IsCheckpointPinned ? (italian ? "Attivo: l'hai scelto tu." : "Active: you chose this model.")
        : italian ? "Attivo: scelto da Automatico." : "Active: picked by Automatic.";
}

/// <summary>Client-side shape check of the "Add a checkpoint from Hugging Face" form. The server repeats and enforces it.</summary>
public static class HuggingFaceCheckpointForm
{
    public static readonly string[] Types = { "image", "video", "edit" };

    /// <summary>Null when the three fields are plausible; otherwise the reason to show.</summary>
    public static string? Validate(string? repoId, string? filePath, string? type, bool italian = false)
    {
        if (type == null || !Types.Contains(type, StringComparer.Ordinal)) return italian ? "Scegli immagine, video o modifica." : "Choose image, video or edit.";
        string[] parts = (repoId ?? string.Empty).Trim().Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0))
            return italian ? "Il repository va scritto come proprietario/nome." : "Repository must look like owner/name.";
        string path = (filePath ?? string.Empty).Trim();
        if (path.Length == 0) return "Enter the file path inside the repository.";
        if (!path.EndsWith(".safetensors", StringComparison.OrdinalIgnoreCase)) return "Only .safetensors checkpoints can be added.";
        if (path.Contains("://", StringComparison.Ordinal)) return "Enter the path inside the repository, not a URL.";
        return null;
    }

    public static string TypeLabel(string type) => type switch { "video" => "Video", "edit" => "Image edit", _ => "Image" };
}

/// <summary>One row of "checkpoints you added from Hugging Face": the download state and what can be done next.</summary>
public sealed record CustomCheckpointRow(string FileName, string Type, string StatusText, bool CanInstall, bool Failed);

public static class CustomCheckpointPresenter
{
    public static CustomCheckpointRow Present(string fileName, string type, ModelDownloadStatus? job)
    {
        if (job == null)
            return new CustomCheckpointRow(fileName, type, "Waiting for the download queue to report it.", false, false);
        switch (job.Status)
        {
            case "completed":
                return new CustomCheckpointRow(fileName, type, "Downloaded and checked: this file belongs to a family the " + type + " workflow can run. Install it to use it.", true, false);
            case "failed":
            {
                string reason = job.ErrorDetail != null
                    ? job.ErrorDetail.Message + (string.IsNullOrWhiteSpace(job.ErrorDetail.NextAction) ? string.Empty : " " + job.ErrorDetail.NextAction)
                    : (string.IsNullOrWhiteSpace(job.Error) ? "The download failed." : job.Error);
                return new CustomCheckpointRow(fileName, type, "Refused or failed: " + reason, false, true);
            }
            case "cancelled":
                return new CustomCheckpointRow(fileName, type, "Download cancelled.", false, true);
            default:
                string progress = job.TotalBytes > 0
                    ? " " + (int)Math.Min(100, job.BytesDownloaded * 100 / job.TotalBytes) + "%"
                    : string.Empty;
                return new CustomCheckpointRow(fileName, type, "Downloading" + progress + ". The model family is checked when it finishes.", false, false);
        }
    }

    /// <summary>The server answers {"error":"..."}; show the sentence, not the JSON.</summary>
    public static string ExtractServerError(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return "Unknown error.";
        int start = message.IndexOf('{');
        if (start >= 0)
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(message[start..]);
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                    && doc.RootElement.TryGetProperty("error", out var error) && error.ValueKind == System.Text.Json.JsonValueKind.String)
                    return error.GetString() ?? message;
            }
            catch (System.Text.Json.JsonException) { }
        }
        return message;
    }
}
