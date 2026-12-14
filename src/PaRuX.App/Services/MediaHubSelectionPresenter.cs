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

    public static MediaEngineHubCard Unavailable(MediaEngineDefinition engine, string reason) => new(
        engine.Type, engine.Title, AutomationIdFor(engine.Type), false, "Status unavailable", string.Empty, string.Empty,
        reason, "Retry", true, false, false, 0, false) { IsStatusRetry = true };

    public static MediaEngineHubCard Present(MediaEngineDefinition engine, MediaSetupStatus status)
    {
        if (status == null) throw new ArgumentNullException(nameof(status));
        string size = SizeLine(status);
        string license = LicenseLine(status);
        if (status.Ready && engine.Type == "speech")
        {
            // An older Core may also report ready after only detecting Python packages.
            return new MediaEngineHubCard(engine.Type, engine.Title, AutomationIdFor(engine.Type), true,
                "Packages installed", size, license, SpeechModelsNotVerified(), "Installed", false, false, false, 0, false);
        }
        if (status.Ready)
        {
            return new MediaEngineHubCard(engine.Type, engine.Title, AutomationIdFor(engine.Type), true, "Installed",
                size, license, string.IsNullOrWhiteSpace(status.Message) ? "Installed and verified." : status.Message,
                "Installed", false, false, false, 0, false);
        }

        MediaSetupCardModel card = MediaSetupPresenter.Present(status, engine.Title);
        bool running = status.State == "running";
        bool queued = status.State == "queued";
        string statusLine = status.State switch
        {
            "running" => "Installing",
            "queued" => "Queued",
            "failed" => "Setup stopped",
            "cancelled" => "Setup cancelled",
            "blocked" => "Not available on this PC",
            "waiting" => "Waiting",
            _ => "Not installed"
        };
        // The Create card words every button "Set up <label>"; in the Hub the engine's own title is already the card heading.
        string button = running ? "Cancel" : status.State switch
        {
            "queued" => "Queued",
            "failed" => "Try again",
            "cancelled" => "Resume",
            "blocked" or "waiting" => "Install",
            _ => "Install"
        };
        string detail = queued && !string.IsNullOrWhiteSpace(status.Message) ? status.Message : card.Detail;
        bool enabled = card.ButtonEnabled && status.State is not ("blocked" or "waiting" or "queued");
        return new MediaEngineHubCard(engine.Type, engine.Title, AutomationIdFor(engine.Type), false, statusLine,
            size, license, detail, button, enabled, running, card.ShowProgress, card.Progress, card.Indeterminate);
    }

    public static string SpeechModelsNotVerified(bool italian = false) => italian
        ? "Pacchetti installati. Modelli vocali e di trascrizione non verificati dalla configurazione: l’inferenza non scarica le risorse mancanti."
        : "Packages are installed. Voice and transcription models are not verified by setup; inference does not download missing assets.";

    internal static string SizeLine(MediaSetupStatus status)
    {
        if (status.Steps.Count == 0) return string.Empty;
        long total = status.Steps.Sum(s => s.SizeBytes);
        if (total <= 0) return string.Empty;
        long pending = status.Steps.Where(s => s.State != "done").Sum(s => s.SizeBytes);
        return status.Ready || pending == 0
            ? "Size on disk: " + FormatBytes(total)
            : "Download: " + FormatBytes(pending) + " of " + FormatBytes(total);
    }

    internal static string LicenseLine(MediaSetupStatus status)
    {
        List<string> licenses = status.Steps.Select(s => s.License).Where(l => !string.IsNullOrWhiteSpace(l))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return licenses.Count == 0 ? string.Empty : "Licence: " + string.Join(", ", licenses);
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
    public static string SummarySource(MediaCheckpointStatus status) => status.RoutingUsesOverride
        ? status.IsCheckpointPinned ? $"{status.RoutingMode} routing · saved pin shadowed" : $"{status.RoutingMode} routing"
        : status.IsCheckpointPinned ? "custom selection" : "Automatic selection";

    public static string SettingsBadge(MediaCheckpointStatus status) => status.RoutingUsesOverride
        ? status.RoutingMode + " routing"
        : status.IsCheckpointPinned ? "Custom" : "Automatic";

    public static string? SettingsRoutingHint(MediaCheckpointStatus status) => status.RoutingUsesOverride
        ? status.IsCheckpointPinned
            ? $"The active model is selected by {status.RoutingMode} routing; a saved checkpoint pin is shadowed."
            : $"The active model is selected by {status.RoutingMode} routing."
        : status.RoutingMode is "Force" or "Prefer"
            ? $"No {status.RoutingMode} model is currently available; the active checkpoint is the fallback."
            : null;

    /// <summary>The checkpoint type ("image", "video", "edit") a catalogue capability is assigned through, or null for none.</summary>
    public static string? TypeFor(string capabilityId) => capabilityId switch
    {
        ModelCapabilityIds.ImageEdit => "edit",
        ModelCapabilityIds.VideoGenerate => "video",
        ModelCapabilityIds.ImageGenerate => "image",
        _ => null
    };

    public static MediaSelectionModel ForCard(MediaCatalogueEntryDto entry, MediaCheckpointStatus? current)
    {
        string? type = TypeFor(entry.CapabilityId);
        // Only a model PaRuX has a validated workflow for, that is on disk in ComfyUI's folder, can be pinned.
        if (type == null || entry.Support != "supported" || !entry.Installed || string.IsNullOrEmpty(entry.FileName))
            return new MediaSelectionModel(false, false, string.Empty, false, string.Empty);

        bool routed = current?.RoutingUsesOverride == true;
        bool pinned = current != null && current.IsCheckpointPinned && !routed
            && string.Equals(current.CurrentFile, entry.FileName, StringComparison.OrdinalIgnoreCase);
        if (pinned)
            return new MediaSelectionModel(true, false, "In use", true, "Active: you chose this model.");
        bool active = current != null && string.Equals(current.CurrentFile, entry.FileName, StringComparison.OrdinalIgnoreCase);
        string line = active ? RouteDescription(current!) : string.Empty;
        return new MediaSelectionModel(true, true, "Use this model", active, line);
    }

    /// <summary>The per-capability header: which choice is active and whether the Automatic button does anything.</summary>
    public static (string ActiveLine, bool AutomaticEnabled, string AutomaticLabel) ForCapability(MediaCheckpointStatus? current)
    {
        if (current == null) return ("Active model unknown.", false, "Automatic");
        if (current.RoutingUsesOverride)
        {
            string route = current.RoutingMode switch
            {
                "Force" => "Force",
                "Prefer" => "Prefer",
                _ => "Automatic"
            };
            string pinNote = current.IsCheckpointPinned ? " A saved pin is shadowed by routing." : string.Empty;
            return ($"Active: {current.CurrentFile} (selected by {route} routing).{pinNote}", current.IsCheckpointPinned, current.IsCheckpointPinned ? "Clear pinned model" : "Automatic (active)");
        }
        if (current.IsCheckpointPinned)
            return ("Active: " + current.CurrentFile + " (your choice).", true, "Automatic");
        if (current.RoutingMode is "Force" or "Prefer")
        {
            string fallback = current.RoutingRefusalCode is null ? string.Empty : $" ({current.RoutingRefusalCode})";
            return ($"Active: {current.CurrentFile} (no {current.RoutingMode} model available{fallback}; using fallback).", false, "Automatic");
        }
        return (string.IsNullOrWhiteSpace(current.CurrentFile)
            ? "Automatic: no model installed yet."
            : "Automatic: " + current.CurrentFile + ".", false, "Automatic (active)");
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

    private static string RouteDescription(MediaCheckpointStatus current) => current.RoutingUsesOverride
        ? $"Active: selected by {current.RoutingMode} routing." + (current.IsCheckpointPinned ? " A saved pin is shadowed by routing." : string.Empty)
        : current.IsCheckpointPinned ? "Active: you chose this model." : "Active: picked by Automatic.";
}

/// <summary>Client-side shape check of the "Add a checkpoint from Hugging Face" form. The server repeats and enforces it.</summary>
public static class HuggingFaceCheckpointForm
{
    public static readonly string[] Types = { "image", "video", "edit" };

    /// <summary>Null when the three fields are plausible; otherwise the reason to show.</summary>
    public static string? Validate(string? repoId, string? filePath, string? type)
    {
        if (type == null || !Types.Contains(type, StringComparer.Ordinal)) return "Choose image, video or edit.";
        string[] parts = (repoId ?? string.Empty).Trim().Split('/');
        if (parts.Length != 2 || parts.Any(p => p.Length == 0))
            return "Repository must look like owner/name.";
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
