using System;
using PaRuX.Contracts;

namespace PaRuX.Services
{
    /// <summary>
    /// Localizes the stable reason code of the managed Diffusers engine (<see cref="ManagedMediaEngineStatus.StatusCode"/>), so the
    /// engine setup UI says the true reason (no runtime / no model / no CUDA GPU / failed install) in the selected language.
    /// An unknown code falls back to the server detail, which is never hidden.
    /// </summary>
    public static class DiffusersEngineStatusPresenter
    {
        public static string Describe(ManagedMediaEngineStatus status, Func<string, string, string> t)
        {
            if (status == null) throw new ArgumentNullException(nameof(status));
            if (status.Ready || status.StatusCode == "ready")
            {
                string renderer = t("Diffusers engine ready (offline, local only).", "Motore Diffusers pronto (offline, solo in locale).");
                string? detail = status.SemanticJudgeStatusCode switch
                {
                    "validation_required" => t(
                        "Verify the existing local image judge before using Engine Race.",
                        "Verifica il valutatore immagini locale prima di usare Engine Race."),
                    "local_snapshot_unavailable" => t(
                        "Engine Race needs the complete local image judge. Automatic download is not available.",
                        "Engine Race richiede il valutatore immagini locale completo. Il download automatico non è disponibile."),
                    "ready" => t("Local image judge validated.", "Valutatore immagini locale verificato."),
                    _ => null
                };
                return detail == null ? renderer : renderer + " " + detail;
            }
            return status.StatusCode switch
            {
                "internet_off" => t(
                    "Turn on Internet in PaRuX to prepare the Diffusers runtime. No model files will be downloaded.",
                    "Attiva Internet in PaRuX per preparare il runtime Diffusers. Non verranno scaricati file del modello."),
                "model_integrity_failed" => t(
                    "The local Diffusers files did not match the expected version. Restore the exact files before retrying setup.",
                    "I file locali di Diffusers non corrispondono alla versione attesa. Ripristina i file esatti prima di riprovare."),
                "runtime_missing" when status.ModelInstalled => t(
                    "Local model files were found. Setup verifies them and prepares the managed runtime without downloading the model.",
                    "Sono stati trovati i file locali del modello. L'installazione li verifica e prepara il runtime gestito senza scaricare il modello."),
                "runtime_missing" => t(
                    "The Diffusers engine is not installed yet. Press Install to add the PaRuX-managed runtime and the pinned model.",
                    "Il motore Diffusers non è ancora installato. Premi Installa per aggiungere il runtime gestito da PaRuX e il modello fissato."),
                "model_missing" => t(
                    "The Diffusers runtime is installed, but the pinned model snapshot has not been downloaded yet. Press Install again to finish it.",
                    "Il runtime Diffusers è installato, ma l'istantanea del modello fissato non è ancora stata scaricata. Premi di nuovo Installa per completarla."),
                "publisher_hash_missing" => t(
                    "The exact local Diffusers pipeline is unavailable. Some model files have no publisher SHA-256, so PaRuX will not download them.",
                    "La pipeline locale esatta di Diffusers non è disponibile. Alcuni file del modello non hanno uno SHA-256 del fornitore e PaRuX non li scarica."),
                "cuda_unavailable" => t(
                    "The Diffusers engine cannot run on this PC: PaRuX-managed PyTorch cannot use a CUDA GPU here. It needs a supported NVIDIA GPU; nothing was generated.",
                    "Il motore Diffusers non può funzionare su questo PC: il PyTorch gestito da PaRuX non può usare una GPU CUDA. Serve una GPU NVIDIA supportata; non è stato generato nulla."),
                "install_failed" => t(
                    "The Diffusers engine install is incomplete or failed. Press Install to run it again.",
                    "L'installazione del motore Diffusers è incompleta o non riuscita. Premi Installa per ripeterla."),
                _ => string.IsNullOrWhiteSpace(status.Detail)
                    ? t("The Diffusers engine is not ready.", "Il motore Diffusers non è pronto.")
                    : status.Detail!
            };
        }

        /// <summary>Only the complete local snapshot can be validated without installing the renderer.</summary>
        public static bool CanValidateLocalJudge(ManagedMediaEngineStatus status) =>
            status.Ready && status.SemanticJudgeStatusCode == "validation_required";

        /// <summary>The install button is available when setup can make progress.</summary>
        public static bool CanInstall(ManagedMediaEngineStatus status) =>
            !(status.Ready || status.StatusCode is "ready" or "cuda_unavailable" or "publisher_hash_missing" or "internet_off");
    }
}
