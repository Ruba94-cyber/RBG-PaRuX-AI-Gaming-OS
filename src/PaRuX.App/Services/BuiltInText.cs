using System;

namespace PaRuX.Services;

/// <summary>
/// Italian names for items PaRuX ships itself, keyed by stable ids or stored category names. Stored values and the
/// server's text are unchanged; product names and user-made items show as they are.
/// </summary>
public static class BuiltInText
{
    public static string StorageCategory(string name, bool italian) => !italian ? name : name switch
    {
        "Conversation history" => "Cronologia delle conversazioni",
        "Attachments" => "Allegati",
        "Generated images" => "Immagini generate",
        "Generated videos" => "Video generati",
        "Generated audio" => "Audio generato",
        "Generated 3D" => "Modelli 3D generati",
        "Backups" => "Copie di backup",
        _ => name
    };

    /// <summary>Display name of a built-in persona; its system prompt goes to the model and stays as written.</summary>
    public static string PersonaName(string id, string name, bool builtIn, bool italian) => !italian || !builtIn ? name : id switch
    {
        "default" => "Predefinita",
        "concise" => "Concisa",
        "friendly" => "Cordiale e informale",
        "professional" => "Professionale",
        "socratic" => "Tutor socratico",
        "creative" => "Scrittura creativa",
        "blunt" => "Diretta, senza giri di parole",
        _ => name
    };

    public static string SourceName(string id, string name, bool italian) => !italian ? name : id switch
    {
        "notes-folder" => "Cartella di note",
        "onedrive-documents" => "Documenti di OneDrive",
        "mail-export" => "Cartella di posta esportata",
        "calendar-ics" => "Calendario (.ics)",
        "edge-bookmarks" => "Preferiti di Microsoft Edge",
        "chrome-bookmarks" => "Preferiti di Google Chrome",
        _ => name
    };

    public static string SourceReads(string id, string english, bool italian) => !italian ? english : id switch
    {
        "obsidian" => "Note Markdown del tuo vault, sottocartelle comprese. La cartella .obsidian delle impostazioni è esclusa.",
        "logseq" => "Pagine e diari Markdown del tuo grafo. La cartella bak è esclusa.",
        "notes-folder" => "Una cartella di note Markdown o di testo scelta da te: Zettlr, esportazioni di Joplin, iA Writer o una semplice cartella.",
        "office-documents" => "Testo dei file .docx, .xlsx e .pptx nella cartella scelta, più PDF e RTF. Sola lettura: PaRuX non modifica mai un documento.",
        "onedrive-documents" => "Gli stessi tipi di documento dalla cartella OneDrive locale. Legge solo i file già sincronizzati su questo PC e non contatta OneDrive.",
        "thunderbird" => "Posta salvata nel profilo di Thunderbird. Sola lettura: PaRuX non contrassegna, sposta o elimina messaggi.",
        "mail-export" => "Una cartella di file .eml esportati da un programma di posta, compresi Outlook e Apple Mail.",
        "calendar-ics" => "Un file .ics o una cartella di file .ics, esportati o sottoscritti da un'app di calendario.",
        "edge-bookmarks" or "chrome-bookmarks" => "Preferiti salvati e relative cartelle. La cronologia di navigazione non viene letta.",
        _ => english
    };

    public static string SourceKind(string kind, bool italian) => !italian ? kind : kind switch
    {
        "notes" => "note",
        "documents" => "documenti",
        "mail" => "posta",
        "calendar" => "calendario",
        "bookmarks" => "preferiti",
        _ => kind
    };

    public static string GamingProvider(string category, string name, string english, bool italian) => !italian ? english : category switch
    {
        "launcher" => "Launcher di giochi: " + name,
        "input" => "Supporto ai controller: " + name,
        "suspend" => "Sospensione dei giochi: " + name,
        "trigger" => "Avvio della sessione: " + ProviderName(name, italian),
        _ => english
    };

    public static string ProviderName(string name, bool italian) =>
        italian && name == "Manual Trigger" ? "Avvio manuale" : name;

    public static string StreamingState(string state, bool italian) => !italian ? state : state.ToLowerInvariant() switch
    {
        "idle" => "Inattiva",
        "starting" => "In avvio",
        "active" => "Attiva",
        "stopping" => "In arresto",
        "failed" => "Non riuscita",
        _ => state
    };

    public static string SearchProvider(string id, string name, bool italian) => !italian ? name : id switch
    {
        "searxng" => "SearXNG (ospitato da te)",
        "brave" => "Brave Search (la tua chiave API)",
        _ => name
    };
}
