using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class RuntimeHardwareAdvisorPresenter
{
    internal static string Build(RuntimeManagerHardwareStatus hardware, RuntimePerformanceProfileSelection? savedBenchmark, bool italian)
    {
        string T(string en, string it) => italian ? it : en;
        var culture = CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
        var recommendations = new List<string>();

        RuntimeAcceleratorProfile? accelerator = hardware.AcceleratorProfile;
        bool inventoryComplete = hardware.GpuInventoryAvailable
            && string.IsNullOrEmpty(hardware.GpuInventoryError)
            && hardware.GpuAdapters is { } adapters && adapters.All(adapter => adapter is not null);
        bool inventoryHasPhysicalGpu = inventoryComplete
            && hardware.GpuAdapters.Any(adapter => !adapter.IsSoftware);
        bool legacyProbeEvidence = hardware.VramTotalMib > 0
            || string.Equals(accelerator?.Vendor, "nvidia-legacy", StringComparison.OrdinalIgnoreCase);
        bool inventoryConflict = inventoryComplete && !inventoryHasPhysicalGpu
            && (legacyProbeEvidence || accelerator?.GpuPresent == true);
        bool probeOnly = !inventoryComplete && legacyProbeEvidence;
        // A normalized profile cannot certify current tuning eligibility if
        // physical enumeration is missing, incomplete or contradictory.
        string? backend = inventoryHasPhysicalGpu
            && accelerator is { GpuPresent: true, AcceleratorEligible: true }
            ? accelerator.Backend switch
            {
                "text-cuda" => "CUDA",
                "text-vulkan" => "Vulkan",
                _ => null
            }
            : null;

        if (inventoryConflict)
            recommendations.Add(T("Hardware: the inventory reported no physical GPU, but other GPU evidence disagrees. A current physical GPU and an eligible text backend are not confirmed.",
                "Hardware: l’inventario non ha rilevato GPU fisiche, ma gli altri riscontri GPU sono discordanti. Non sono confermati né una GPU fisica presente né un backend idoneo per il testo."));
        else if (probeOnly)
            recommendations.Add(T("Hardware: GPU inventory is unavailable. The NVIDIA probe provides GPU evidence that may be cached; a current physical GPU and an eligible text backend are not confirmed.",
                "Hardware: l’inventario GPU non è disponibile. Il rilevamento NVIDIA può provenire dalla cache; non sono confermati né una GPU fisica presente né un backend idoneo per il testo."));
        else if (backend != null)
        {
            recommendations.Add(T($"Hardware: {backend} is eligible for text acceleration. This does not confirm that inference is currently using the GPU.",
                $"Hardware: {backend} è idoneo per l’accelerazione del testo. Questo non conferma che l’inferenza stia usando la GPU."));
            if (accelerator!.SharedMemoryPrimary)
                recommendations.Add(T("Memory: the accelerator uses shared system RAM, not an additional dedicated memory pool.",
                    "Memoria: l’acceleratore usa la RAM di sistema condivisa, non un’ulteriore riserva di memoria dedicata."));
        }
        else if (inventoryHasPhysicalGpu)
            recommendations.Add(T("Hardware: a physical GPU was detected, but no eligible text accelerator backend was confirmed.",
                "Hardware: è stata rilevata una GPU fisica, ma non è stato confermato un backend idoneo per l’accelerazione del testo."));
        else if (inventoryComplete)
            recommendations.Add(T("Hardware: the inventory reported no physical GPU. Software adapters do not provide text acceleration.",
                "Hardware: l’inventario non ha rilevato GPU fisiche. Gli adattatori software non offrono accelerazione del testo."));
        else
            recommendations.Add(T("Hardware: GPU inventory is unavailable. GPU presence and the active inference backend are not confirmed.",
                "Hardware: l’inventario GPU non è disponibile. La presenza di una GPU e il backend di inferenza attivo non sono confermati."));

        // Older Core only provided observed usage inside TextLoad. A present
        // but untrusted new observation must not borrow the old nested value.
        RuntimeDedicatedVramUsage? memory = hardware.DedicatedVramUsage;
        if (memory is null && hardware.TextLoad is { VramUsedMib: int legacy, VramUsedSource: { } legacySource })
            memory = new(legacy, legacySource);
        if (!inventoryConflict && accelerator?.SharedMemoryPrimary != true &&
            memory is { UsedMib: >= 0 and int used, Source: "nvidia-device-telemetry" or "windows-system-dedicated-usage" })
        {
            string amount = used.ToString("N0", culture);
            string source = memory.Source == "windows-system-dedicated-usage"
                ? T("Windows dedicated-memory counter", "contatore Windows della memoria dedicata")
                : T("NVIDIA device telemetry", "telemetria NVIDIA del dispositivo");
            recommendations.Add(T($"Memory: the latest sample ({source}) observed {amount} MiB of dedicated VRAM in use across one graphics adapter. This is not shared RAM or allocation by the text model and does not identify its active adapter.",
                $"Memoria: l’ultimo campione ({source}) ha rilevato {amount} MiB di VRAM dedicata in uso su un adattatore grafico. Non è RAM condivisa né memoria allocata dal modello di testo e non identifica il suo adattatore attivo."));
        }

        bool canRecommendGpuTuning = backend != null && !hardware.GamingActive && !hardware.GamingShutdownPending;
        if (savedBenchmark is { DecodeTokensPerSecond: > 0 } && double.IsFinite(savedBenchmark.DecodeTokensPerSecond))
        {
            string speed = savedBenchmark.DecodeTokensPerSecond.ToString("0.0", culture);
            recommendations.Add(T($"Speed: the saved benchmark matched by model path measured {speed} decode tok/s. It does not verify the current model file, backend or speed.",
                $"Velocità: il benchmark salvato associato al percorso del modello ha misurato {speed} tok/s in decodifica. Non verifica il file del modello, il backend o la velocità attuali."));
            if (canRecommendGpuTuning && savedBenchmark.Profile?.SpeculativeType == "none")
                recommendations.Add(T("Speculative decoding: the saved profile did not use a draft model. Compare a compatible draft against the saved baseline before adopting it.",
                    "Decodifica speculativa: il profilo salvato non usava un modello di bozza. Confronta un modello compatibile con il benchmark salvato prima di adottarlo."));
            if (canRecommendGpuTuning && savedBenchmark.TimeToFirstTokenMilliseconds is double ttft
                && double.IsFinite(ttft) && ttft > 1500)
            {
                string latency = ttft.ToString("0", culture);
                recommendations.Add(T($"Latency: the saved time to first token was {latency} ms. Re-run optimization after a runtime, driver or model change and compare cold and warm runs.",
                    $"Latenza: il tempo salvato al primo token era {latency} ms. Ripeti l’ottimizzazione dopo un cambio di runtime, driver o modello e confronta le prove a freddo e a caldo."));
            }
        }
        else if (canRecommendGpuTuning)
            recommendations.Add(T("Speed: there is no saved measurement matching this model path. Use Optimize for this PC before changing batch, KV cache or GPU layout.",
                "Velocità: non ci sono misure salvate associate al percorso del modello. Usa Ottimizza per questo PC prima di cambiare batch, cache KV o configurazione GPU."));

        recommendations.Add(T("Quality: do not train by default. First build a task-specific Eval Lab dataset from repeated failures; curate a dataset or adapter only when the same measured gap remains across prompts.",
            "Qualità: non addestrare il modello per impostazione predefinita. Crea prima un set di valutazione mirato in Eval Lab a partire dagli errori ricorrenti; prepara un dataset o un adattatore solo se la stessa lacuna misurata persiste tra più prompt."));
        recommendations.Add(T("Model choice: keep Auto as the default. Use Manual when reproducibility or a fixed compliance profile matters.",
            "Scelta del modello: mantieni Auto come impostazione predefinita. Usa Manuale quando serve la riproducibilità o un profilo di conformità fisso."));
        return string.Join("\n", recommendations.Select((item, index) => (index + 1).ToString(culture) + ". " + item));
    }
}
