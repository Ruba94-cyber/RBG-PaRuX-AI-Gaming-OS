using System;
using System.Collections.Generic;
using System.Globalization;
using PaRuX.Contracts;

namespace PaRuX.Services;

/// <summary>
/// Italian for server sentences that carry a <see cref="UiNote"/> reason code, and for the media names the server
/// identifies by a stable id. The server's English text is the fallback: an unknown code or id shows it unchanged.
/// </summary>
public static class ServerNoteText
{
    private static readonly Dictionary<string, string> Italian = new(StringComparer.Ordinal)
    {
        // Model cards
        ["best_fit"] = "La scelta migliore per questo PC:",
        ["found_on_hf"] = "Trovato su Hugging Face ({0} download, {1} mi piace dichiarati): nessun livello di qualità indicato.",
        ["declared_tier"] = "Livello dichiarato {0} di 5 (non misurato).",
        ["run_ready"] = "PaRuX può eseguirlo.",
        ["run_explicit"] = "Va scelto esplicitamente.",
        ["run_discovered"] = "Modello trovato online: verifica la compatibilità del flusso.",
        ["gguf_unsupported"] = "I modelli di diffusione GGUF non sono ancora supportati: PaRuX non può verificare il nodo e il flusso ComfyUI-GGUF richiesti. Scegli un modello safetensors supportato.",
        ["fit_size_unknown"] = "Dimensione sconosciuta: la precisione \"{0}\" non ha una regola di calcolo e manca un elenco esatto.",
        ["fit_vram_unknown"] = "Richiede circa {0} di memoria video; quella di questa scheda non è stata rilevata.",
        ["fit_no_gpu"] = "Richiede circa {0}; non è stata rilevata una GPU con almeno 2 GB di memoria video dedicata.",
        ["fit_fits"] = "Richiede circa {0} su {1} di memoria video: entra nella GPU.",
        ["fit_working_memory"] = "Anche scaricando i pesi, la memoria di lavoro (~{0}) supera i {1} di memoria video utilizzabili.",
        ["fit_ram_unknown"] = "Richiede circa {0}, più della memoria video utilizzabile; la RAM di sistema non è stata rilevata.",
        ["fit_offload"] = "Richiede circa {0}; circa {1} andrebbero nella RAM di sistema: funziona, ma più lentamente.",
        ["fit_too_large"] = "Richiede circa {0}; memoria video e RAM utilizzabile (~{1}) non bastano.",
        ["managed_fits"] = "Per il pacchetto ComfyUI gestito osservato si stima che rientri nella memoria della scheda. Non verifica memoria libera, compatibilità, velocità o qualità.",
        ["managed_offload"] = "Per il pacchetto ComfyUI gestito osservato si stima un trasferimento parziale in RAM. Non verifica memoria libera, compatibilità, velocità o qualità.",
        ["managed_too_large"] = "La stima supera la capacità del pacchetto ComfyUI gestito osservato. Non verifica memoria libera, compatibilità, velocità o qualità.",
        ["managed_unknown"] = "Stima non disponibile: pacchetto ComfyUI gestito, scheda dedicata o file esatto non confermati.",
        // Automatic selection
        ["auto_default"] = "Automatico mantiene il predefinito del flusso per {0}: nessun modello installato è eseguibile da PaRuX e adatto a questo PC.",
        ["auto_uses"] = "Automatico usa {0} per {1}:",
        ["auto_fit_Fits"] = "entra in questa GPU,",
        ["auto_fit_Offload"] = "usa anche la RAM (più lento),",
        ["auto_fit_Unknown"] = "compatibilità sconosciuta,",
        ["auto_fit_TooLarge"] = "troppo grande per questo PC,",
        ["auto_discovered"] = "trovato online, nessun livello di qualità,",
        ["auto_tier"] = "livello dichiarato {0} di 5,",
        ["auto_last_job"] = "ultimo lavoro misurato {0} s.",
        ["auto_no_timing"] = "nessun tempo locale confrontabile.",
        // Setup steps
        ["speech_packages_ready"] = "Pacchetti vocali installati. La configurazione non verifica i modelli di voce e trascrizione; l'inferenza non scarica nulla.",
        ["speech_packages_install"] = "Installa solo un ambiente Python privato per la voce. L'inferenza usa modelli locali e non scarica file mancanti.",
        ["installed"] = "Installato.",
        ["installed_verified"] = "Installato e verificato.",
        ["comfy_install"] = "PaRuX installa la versione portatile ufficiale di ComfyUI con PyTorch CUDA.",
        ["music_file_present"] = "File locale presente con la dimensione prevista; l'inventario non ricontrolla lo SHA-256.",
        ["music_checkpoint"] = "Un solo modello con checksum verificato che compone canzoni complete, voce e strumenti, su questo PC.",
        ["music_checkpoint_bad"] = "Il modello musicale esistente non è un file locale della dimensione prevista. Non è stato modificato.",
        ["music_inventory_failed"] = "Non è stato possibile controllare in sicurezza il modello musicale locale. Non è stato modificato.",
        ["music_inventory_verify"] = "Usa Verifica file per controllare il modello installato con il suo SHA-256, senza scaricare nulla.",
        ["threed_install"] = "Installa solo un ambiente Python privato con PyTorch e strumenti mesh. Serve a parte un modello di profondità locale verificato.",
        ["runtime_detected"] = "Pacchetti del motore rilevati.",
        ["depth_present"] = "I file del modello locale sono presenti. Verifica i checksum senza scaricare nulla.",
        ["depth_unavailable"] = "Il modello di profondità richiesto manca, non è verificabile o non si carica. Da immagine a 3D non scarica modelli automaticamente.",
        ["cutout_engine_install"] = "PaRuX installa un ambiente Python privato con onnxruntime (CPU), Pillow e NumPy. Nulla viene inviato.",
        ["cutout_occupied"] = "La posizione del modello di rimozione sfondo è occupata da un file non verificato, lasciato invariato. Spostalo e riprova.",
        ["cutout_model"] = "Un modello con checksum verificato che ritaglia il soggetto su questo PC; il download è tenuto solo se lo SHA-256 coincide.",
        ["cutout_listing"] = "L'elenco attuale corrisponde al modello ONNX per CPU già esaminato. Requisito di 8 GiB di RAM rispettato; uso reale non misurato.",
        ["cutout_no_listing"] = "Nessun elenco aggiornato per la rimozione sfondo. Aggiorna il catalogo quando l'accesso a Internet è consentito.",
        ["cutout_no_match"] = "Nessun modello elencato ora corrisponde al flusso di rimozione sfondo su CPU.",
        ["cutout_needs_ram"] = "Questa configurazione guidata su CPU richiede almeno 8 GiB di RAM rilevata. La memoria GPU non è usata.",
        ["assistant_model"] = "Un piccolo modello di testo locale (Qwen3.5-4B Q4_K_M) che prepara i prompt per il motore immagini.",
        ["assistant_unreadable"] = "Il file del modello assistente è presente ma non si legge come GGUF. PaRuX non l'ha sostituito: controllalo o spostalo.",
        ["assistant_installed"] = "Installato (intestazione GGUF controllata).",
        ["needs_model"] = "Serve prima un modello supportato.",
        ["checkpoint_differs"] = "Il modello attivo è diverso da quello della configurazione Standard. Selezionalo, poi controlla i file di supporto.",
        ["companions_needed"] = "L'encoder di testo e il VAE richiesti da questo modello, scaricati da fonti fissate e verificate.",
        ["variant_installed"] = "{0} è installato.",
        ["chosen_model"] = "{0}:",
        ["installed_estimate"] = "La stima usa la memoria della scheda del pacchetto installato, non la VRAM libera attuale.",
        ["offer_unverified"] = "Non è stato possibile identificare un'unica scheda dedicata per ComfyUI. Controlla Runtime o scegli un modello a mano.",
        ["music_no_listing"] = "Nessun elenco musicale aggiornato. Aggiorna il catalogo quando l'accesso a Internet è consentito.",
        ["music_no_match"] = "Nessun modello elencato ora corrisponde al flusso musicale supportato.",
        ["music_listing"] = "L'elenco attuale corrisponde al modello musicale già esaminato.",
        ["cuda_unconfirmed"] = "Memoria dedicata NVIDIA non confermata per installare il motore CUDA. Controlla le schede rilevate o indica un runtime compatibile.",
        ["cuda_needs_2gib"] = "Il motore CUDA guidato richiede almeno 2 GiB di memoria dedicata NVIDIA. Altre schede e memoria condivisa non bastano.",
        ["cuda_fit_unconfirmed"] = "Per il motore CUDA non è stato possibile confermare la memoria dedicata NVIDIA.",
        ["cuda_fit_none"] = "Il motore CUDA richiede una scheda NVIDIA con memoria video dedicata; non ne risultano.",
        ["cuda_fit_estimate"] = "La stima per CUDA usa la maggiore memoria dedicata NVIDIA osservata, non un dispositivo misurato.",
        ["no_standard_model"] = "Nessun modello Standard per {0} è adatto alla configurazione guidata.",
        ["no_current_discovery"] = "Nessuna ricerca aggiornata utilizzabile. Aggiorna il catalogo quando Internet è consentito o controlla i modelli in Model Hub.",
        ["no_discovered_fit"] = "Nessun file della ricerca attuale supera i controlli Standard per questo PC. Controlla il catalogo in Model Hub.",
        ["listings_too_large"] = "I modelli Standard esaminati superano la memoria stimata di questo PC. Cerca un file più piccolo in Model Hub.",
        ["listings_need_offload"] = "I modelli Standard esaminati richiedono troppa RAM per la modalità Semplice. Cerca un file più piccolo in Model Hub.",
        ["listings_unknown_fit"] = "Memoria non confermata sufficiente per i modelli Standard attuali. Controlla GPU e RAM in Model Hub.",
        ["gaming_AiReady"] = "Il server IA locale di PaRuX è attivo e pronto.",
        ["gaming_EnteringGaming"] = "Libero la memoria della GPU e preparo la sessione di gioco...",
        ["gaming_GamingLocal"] = "Sessione di gioco locale attiva.",
        ["gaming_GamingRemote"] = "Sessione di streaming Sunshine attiva.",
        ["gaming_ExitingGaming"] = "Chiudo gli strumenti di gioco e riattivo l'IA...",
        ["gaming_GameSuspended"] = "Gioco sospeso.",
        ["gaming_RestoringAi"] = "Riattivo l'IA...",
        ["gaming_Error"] = "Errore della modalità Gaming.",
        ["coding_off"] = "La scelta automatica del modello di programmazione è disattivata: si usa il modello assegnato al ruolo.",
        ["coding_evidence"] = "Risultati di programmazione misurati insufficienti su questo PC: {0} candidati hanno almeno {1} tentativi e sono compatibili; per un confronto ne servono almeno 2. Si usa il modello assegnato.",
        ["coding_quality_floor"] = "Nessun candidato misurato raggiunge la soglia minima di compiti verificati: si usa il modello assegnato.",
        ["coding_winner"] = "Migliore misurato su questo PC: {0} ({1}/{2} verificati).",
        ["setup_complete"] = "{0}: configurazione completata.",
        ["setup_verify_files"] = "{0}: i file sono presenti. Verificali prima di usare la configurazione."
    };

    /// <summary>The Italian chain for <paramref name="note"/>, or <paramref name="english"/> when any sentence is unknown.</summary>
    public static string Localize(UiNote? note, string english, bool italian)
    {
        if (!italian || note is null) return english;
        var sentences = new List<string>();
        for (UiNote? part = note; part is not null; part = part.Next)
        {
            string? sentence = Sentence(part);
            if (sentence is null) return english;
            sentences.Add(sentence);
        }
        return string.Join(" ", sentences);
    }

    private static string? Sentence(UiNote note)
    {
        string[] args = note.Args ?? Array.Empty<string>();
        if (note.Code == "family_unsupported")
            return args.Length == 2 && FamilyReason(args[0]) is { } reason ? "PaRuX non può ancora eseguirlo: " + reason : null;
        if (!Italian.TryGetValue(note.Code, out string? format)) return null;
        var values = new object[args.Length];
        for (int i = 0; i < args.Length; i++) values[i] = Argument(args[i]);
        try { return string.Format(CultureInfo.CurrentCulture, format, values); }
        catch (FormatException) { return null; }
    }

    // Capability ids and setup types travel as arguments; names (models, sizes) pass through unchanged.
    private static string Argument(string value) => value switch
    {
        "image" or "image.generate" => "generazione di immagini",
        "edit" or "image.edit" => "modifica immagini",
        "video" or "video.generate" => "generazione video",
        "music" or "audio.music" => "musica",
        "speech" or "audio.speak" => "sintesi vocale",
        "audio.transcribe" => "trascrizione vocale",
        "3d" => "da immagine a 3D",
        "cutout" => "rimozione sfondo",
        _ => value
    };

    private static string? FamilyReason(string familyId)
    {
        if (familyId.StartsWith("wan", StringComparison.OrdinalIgnoreCase))
            return "esegue solo gli esperti testo-video Wan 2.2 14B; le varianti con immagine o audio richiedono grafi non ancora inclusi.";
        if (familyId.Contains("ace", StringComparison.OrdinalIgnoreCase) || familyId.Contains("music", StringComparison.OrdinalIgnoreCase))
            return "installa il motore musica da Crea; Model Hub non gestisce ancora i modelli musicali.";
        if (familyId.Contains("kokoro", StringComparison.OrdinalIgnoreCase))
            return "configura il motore vocale: i pesi Kokoro sono gestiti dal motore, non da Model Hub.";
        if (familyId.Contains("parakeet", StringComparison.OrdinalIgnoreCase) || familyId.Contains("whisper", StringComparison.OrdinalIgnoreCase))
            return "il motore vocale gestisce Parakeet; Model Hub non installa né seleziona ancora i modelli di trascrizione.";
        return null;
    }

    /// <summary>Display text for a coding candidate's status; the server value is left unchanged.</summary>
    public static string CodingStatus(string status, bool italian)
    {
        if (!italian) return status;
        const string insufficient = "insufficient evidence (";
        if (status.StartsWith(insufficient, StringComparison.Ordinal))
            return "prove insufficienti (" + status[insufficient.Length..].Replace(" attempts)", " tentativi)", StringComparison.Ordinal);
        return status switch
        {
            "ranked" => "in classifica",
            "excluded: hardware fit is not confirmed" => "escluso: compatibilità hardware non confermata",
            "excluded: does not fit this hardware" => "escluso: troppo grande per questo PC",
            "below quality floor" => "sotto la soglia di qualità",
            "quality clearly below the best measured candidate" => "qualità nettamente inferiore al migliore misurato",
            _ => status
        };
    }

    public static string CapabilityLabel(string capabilityId, string english, bool italian) => !italian ? english : capabilityId switch
    {
        "image.generate" => "Generazione immagini",
        "image.edit" => "Modifica immagini",
        "video.generate" => "Generazione video",
        "audio.music" => "Musica",
        "audio.speak" => "Sintesi vocale",
        "audio.transcribe" => "Trascrizione vocale",
        _ => english
    };

    public static string StepTitle(string stepId, string english, bool italian) => !italian ? english : stepId switch
    {
        "comfyui" => "Motore immagini (ComfyUI)",
        "assistant-model" => "Modello assistente per i prompt",
        "image-checkpoint" => "Modello immagini",
        "edit-checkpoint" => "Modello di modifica immagini",
        "video-checkpoint" => "Modello video",
        "image-companions" or "edit-companions" or "video-companions" => "Encoder di testo e VAE",
        "speech-engine" => "Pacchetti del motore vocale (Kokoro + Parakeet)",
        "music-model" => "Modello musicale (ACE-Step 1.5)",
        "music-verify" => "Inventario del modello ACE-Step locale",
        "threed-engine" => "Motore da immagine a 3D",
        "threed-depth-model" => "Modello di profondità locale",
        "cutout-engine" => "Motore di rimozione sfondo",
        "cutout-model" => "Modello di rimozione sfondo (BiRefNet-lite ONNX)",
        _ => english
    };
}
