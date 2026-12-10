using System;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>
    /// Converts known Core runtime-start failures into actionable, user-safe guidance.
    /// This policy does not retry, mutate a model selection, install a component,
    /// attach a GPU or change Gaming/AI mode. It is safe for Chat, Settings and tray.
    /// Unrecognised diagnostics remain visible rather than being called a success.
    /// </summary>
    public static class RuntimeRecoveryGuidance
    {
        public enum Reason
        {
            Unknown,
            GamingActive,
            AiOff,
            AcceleratorUnavailable,
            MissingModel,
            MissingRuntime,
            OutOfMemory,
            MemoryUnavailable,
            RuntimeCrashed,
            IncompatibleModel,
            PortOccupied,
            CoreUnavailable,
            TimedOut,
            WindowsCommitLimit,
            CorporatePackageRuntime
        }

        private static bool Has(string source, string value) =>
            source.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

        public static Reason Classify(string? message)
        {
            string raw = message?.Trim() ?? string.Empty;
            if (raw.Length == 0) return Reason.Unknown;

            // Order matters: when the gaming policy owns the GPU, avoid suggesting
            // that the user should bypass it by changing runtimes or GPU settings.
            if (Has(raw, "game is currently active") || Has(raw, "gaming mode is active")
                || Has(raw, "game is running") || Has(raw, "Gaming Mode became active"))
                return Reason.GamingActive;

            if (Has(raw, "OFF mode") || Has(raw, "local AI is switched off"))
                return Reason.AiOff;

            if (Has(raw, "No sufficiently powerful GPU") || Has(raw, "configured discrete GPU isn't attached"))
                return Reason.AcceleratorUnavailable;

            // The actual PaRuX process manager returns "File not found: <path>".
            // A .gguf path identifies a missing model; a llama-server path
            // identifies the missing runtime executable. Do not show paths.
            if ((Has(raw, "File not found:") && Has(raw, ".gguf"))
                || Has(raw, "model file not found") || Has(raw, "model does not exist"))
                return Reason.MissingModel;

            if (Has(raw, CorporateCpuBundleObservation.MissingRecovery)
                || Has(raw, CorporateCpuBundleObservation.IncompleteRecovery)
                || Has(raw, CorporateCpuBundleObservation.UnconfirmedRecovery)
                || Has(raw, CorporateCpuBundleObservation.ChangedRecovery))
                return Reason.CorporatePackageRuntime;

            if (Has(raw, "bundled CPU runtime") || Has(raw, "runtime not installed")
                || Has(raw, "runtime is missing") || Has(raw, "runtime missing")
                || (Has(raw, "File not found:") && Has(raw, "llama-server")))
                return Reason.MissingRuntime;

            if (Has(raw, "corporate cpu memory availability could not be measured"))
                return Reason.MemoryUnavailable;

            if (Has(raw, "commit capacity left") && Has(raw, "private allocations"))
                return Reason.WindowsCommitLimit;

            if (Has(raw, "out of memory") || Has(raw, "CUDA_ERROR_OUT_OF_MEMORY")
                || Has(raw, "failed to allocate memory") || Has(raw, "not enough VRAM")
                || Has(raw, "insufficient VRAM") || Has(raw, "not enough system memory")
                || Has(raw, "not enough free memory for CPU mode")
                || Has(raw, "not enough available memory to start the local model")
                || Has(raw, "not enough free memory to start the local model")
                || Has(raw, "no installed corporate cpu model fits")
                || Has(raw, "ran out of available RAM or virtual memory"))
                return Reason.OutOfMemory;

            if (Has(raw, "unknown model architecture") || Has(raw, "unknown pre-tokenizer type") || Has(raw, "unsupported model architecture")
                || Has(raw, "unsupported GGUF architecture"))
                return Reason.IncompatibleModel;

            // Preserve actionable diagnostics, but do not print the raw JSON + arbitrary stderr
            // in a Chat bubble when a corporate CPU-only llama process terminates unexpectedly.
            if (Has(raw, "llama-server") && Has(raw, "exited unexpectedly"))
                return Reason.RuntimeCrashed;

            // Do not classify any occurrence of the word "bind" as a port
            // conflict: it appears in unrelated component / model binding logs.
            if (Has(raw, "address already in use") || Has(raw, "failed to bind")
                || Has(raw, "could not bind") || Has(raw, "port 1234 is already in use"))
                return Reason.PortOccupied;

            if (Has(raw, "connection refused") || Has(raw, "No connection could be made")
                || Has(raw, "actively refused it"))
                return Reason.CoreUnavailable;

            if (Has(raw, "timed out") || Has(raw, "timeout"))
                return Reason.TimedOut;

            return Reason.Unknown;
        }

        public static string Describe(string? message, bool italian)
        {
            string raw = message?.Trim() ?? string.Empty;
            return Classify(raw) switch
            {
                Reason.GamingActive => italian
                    ? "Gaming attivo: PaRuX mantiene libera la GPU per il gioco. Chiudi il gioco e riprova; non forzare l'avvio dell'IA."
                    : "Gaming is active: PaRuX keeps the GPU free for the game. Close the game and try again; do not force AI startup.",
                Reason.AiOff => italian
                    ? "L'IA locale è disattivata. Dal menu PaRuX scegli AI Auto o AI On e riprova."
                    : "Local AI is switched off. Choose AI Auto or AI On from the PaRuX tray menu, then try again.",
                Reason.AcceleratorUnavailable => italian
                    ? "La GPU richiesta da questo profilo non è disponibile. Ricollega l'acceleratore oppure scegli un profilo compatibile con l'hardware rilevato; nessun driver verrà installato automaticamente."
                    : "The GPU required by this profile is unavailable. Reconnect the accelerator or choose a profile compatible with detected hardware; no driver will be installed automatically.",
                Reason.MissingModel => italian
                    ? "Il file del modello selezionato non è disponibile. Apri Model Hub, controlla il percorso e la presenza di tutte le parti GGUF, poi scegli un modello installato o rivedi il download."
                    : "The selected model file is unavailable. Open Model Hub, check its path and every GGUF part, then select an installed model or review its download.",
                Reason.CorporatePackageRuntime => italian
                    ? "Il motore CPU del pacchetto Corporate non è disponibile o non è verificabile. Estrai di nuovo il pacchetto autorizzato in una cartella locale accessibile, poi ricontrolla i componenti offline in Model Hub."
                    : "The packaged Corporate CPU engine is unavailable or could not be verified. Re-extract the approved package to an accessible local folder, then recheck offline components in Model Hub.",
                Reason.MissingRuntime => italian
                    ? "Il runtime locale richiesto non è presente. Apri Runtime Manager per individuare un'installazione esistente oppure verificare e installare il componente compatibile."
                    : "The required local runtime is missing. Open Runtime Manager to locate an existing installation or review and install a compatible component.",
                Reason.OutOfMemory => italian
                    ? "Memoria insufficiente (RAM/VRAM) per avviare questo modello in questo momento. Chiudi un programma pesante o alcune schede del browser e riprova (puoi controllare la memoria in Runtime Manager), oppure scegli un modello più piccolo in Model Hub; nessuna impostazione verrà cambiata automaticamente e nessun programma verrà chiuso."
                    : "Not enough RAM/VRAM to start this model right now. Close a heavy program or some browser tabs and try again (you can check memory in Runtime Manager), or choose a smaller model in Model Hub; no settings will change automatically and no program will be closed.",
                Reason.WindowsCommitLimit => italian
                    ? "Windows non ha abbastanza memoria virtuale disponibile per avviare il modello, anche se c’è RAM libera. Chiudi un programma pesante o scegli un modello più piccolo. Se il problema persiste, chiedi all’IT di verificare il file di paging; PaRuX non cambia impostazioni di sistema."
                    : "Windows does not have enough virtual memory available to start the model, even if RAM is free. Close a heavy program or choose a smaller model. If the problem persists, ask IT to check the Windows page file; PaRuX does not change system settings.",
                Reason.MemoryUnavailable => italian
                    ? "Impossibile misurare in sicurezza la memoria disponibile per il modello CPU Corporate. Verifica lo stato in Runtime Manager e riprova; PaRuX non aumenterà i limiti né interromperà altri programmi."
                    : "Corporate CPU model memory could not be measured safely. Check Runtime Manager and retry; PaRuX will not increase limits or stop other programs.",
                Reason.RuntimeCrashed => italian
                    ? "Il motore locale llama-server si è chiuso durante l’avvio. Controlla i log e il codice di uscita in Runtime Manager: possono indicare memoria insufficiente, runtime non compatibile o restrizioni IT. PaRuX non disattiva le protezioni aziendali."
                    : "The local llama-server engine stopped during startup. Check its logs and exit code in Runtime Manager for memory pressure, incompatible runtime or IT restrictions. PaRuX does not bypass corporate protections.",
                Reason.IncompatibleModel => italian
                    ? "Il runtime non riconosce l'architettura di questo modello. Controlla compatibilità e versione in Runtime Manager e valuta una versione compatibile, senza sovrascrivere runtime gestiti dall'utente."
                    : "The runtime does not recognise this model architecture. Check compatibility and version in Runtime Manager and review a compatible version without overwriting user-managed runtimes.",
                Reason.PortOccupied => italian
                    ? "La porta del server del modello è occupata da un altro processo. Controlla in Runtime Manager e chiudi soltanto i servizi che gestisci tu; PaRuX non interromperà processi esterni automaticamente."
                    : "The model server port is occupied by another process. Check Runtime Manager and stop only services you own; PaRuX will not kill external processes automatically.",
                Reason.CoreUnavailable => italian
                    ? "Impossibile raggiungere il Core locale. Verifica che PaRuX Core sia in esecuzione e riprova da Chat o Runtime Manager."
                    : "Cannot reach the local PaRuX Core. Check that Core is running, then retry from Chat or Runtime Manager.",
                Reason.TimedOut => italian
                    ? "Il modello non è diventato pronto nel tempo previsto. Potrebbe essere ancora in caricamento: controlla lo stato in Runtime Manager prima di riprovare, senza avviare caricamenti duplicati."
                    : "The model did not become ready in time. It may still be loading: check Runtime Manager status before retrying to avoid duplicate starts.",
                _ => raw.Length == 0
                    ? (italian ? "Il controller dell'IA locale ha segnalato un errore senza dettagli. Controlla Runtime Manager."
                               : "The local AI controller reported a failure without details. Check Runtime Manager.")
                    : raw
            };
        }
    }
}
