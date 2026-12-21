using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class RuntimeHardwareAdvisorPresenter
{
    /// <summary>Read-only capacities from a complete DXGI snapshot. Not a live usage sample or a device selector.</summary>
    internal static string BuildPhysicalInventory(RuntimeManagerHardwareStatus? hardware, bool italian)
    {
        string T(string en, string it) => italian ? it : en;
        var culture = CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
        if (ResourceHardwareSnapshotMapper.CompleteDxgiInventory(hardware) is not { } adapters)
            return T("Complete physical GPU inventory unavailable.", "Inventario completo delle GPU fisiche non disponibile.");

        GpuAdapterStatus[] physical = adapters.Where(adapter => !adapter.IsSoftware).ToArray();
        if (physical.Length == 0)
            return T("Windows reported no physical graphics adapters in this inventory.",
                "Windows non ha riportato adattatori grafici fisici in questo inventario.");

        string Capacity(long bytes)
        {
            const long mib = 1024L * 1024;
            return bytes is > 0 and < mib ? "<1 MiB" : (bytes / mib).ToString("N0", culture) + " MiB";
        }

        var lines = new List<string>
        {
            T("Windows-reported capacities, not live free or used memory. Shared RAM is not additional VRAM. Showing an adapter here does not select it or prove it is in use.",
                "Capacità riportate da Windows, non memoria libera o in uso. La RAM condivisa non è VRAM aggiuntiva. La presenza di un adattatore non indica che sia selezionato o in uso.")
        };
        foreach (GpuAdapterStatus adapter in physical)
        {
            string name = adapter.Name is { Length: > 0 and <= 128 } label && !string.IsNullOrWhiteSpace(label)
                && !label.Any(character => char.IsControl(character) || character is '/' or '\\' or ':'
                    || char.GetUnicodeCategory(character) is UnicodeCategory.Format or UnicodeCategory.LineSeparator
                        or UnicodeCategory.ParagraphSeparator)
                ? label.Trim() : T("Graphics adapter", "Adattatore grafico");
            bool sharedPrimary = GpuMemoryTopology.IsSharedMemoryPrimary(adapter);
            string videoMemory = sharedPrimary
                ? T(" · Windows video reservation (part of system RAM, not dedicated VRAM): ",
                    " · riserva video Windows (parte della RAM di sistema, non VRAM dedicata): ")
                : T(" · dedicated video: ", " · video dedicata: ");
            lines.Add(name + videoMemory + Capacity(adapter.DedicatedVideoMemoryBytes)
                + T(" · dedicated system: ", " · di sistema dedicata: ") + Capacity(adapter.DedicatedSystemMemoryBytes)
                + T(" · shared system limit: ", " · limite di sistema condiviso: ") + Capacity(adapter.SharedSystemMemoryBytes));
        }
        return string.Join("\n", lines);
    }

    // The managed library already reads the same status response as the rest of
    // Settings. Attribute Windows usage only through the existing exact adapter gate.
    internal static string BuildManagedLibraryStatus(RuntimeManagerHardwareStatus hardware, bool italian)
    {
        string T(string en, string it) => italian ? it : en;
        var snapshot = new ResourceSnapshot();
        var inventory = ResourceHardwareSnapshotMapper.CompleteDxgiInventory(hardware);
        ResourceHardwareSnapshotMapper.Apply(snapshot, hardware);
        if (inventory?.All(adapter => adapter.IsSoftware) == true
            && (hardware.VramTotalMib > 0 || hardware.AcceleratorProfile?.GpuPresent == true
                || hardware.AcceleratorProfile?.Vendor == "nvidia-legacy"))
            snapshot.GpuInventoryConflict = true;
        string gpu = ResourceHardwareSnapshotMapper.DescribeGpu(snapshot, italian);
        if (!snapshot.GpuInventoryConflict
            && hardware.AcceleratorProfile is { InventorySource: "dxgi", Backend: "text-vulkan", Vendor: "amd" or "intel" } profile)
        {
            if (ResourceHardwareSnapshotMapper.MatchSelectedWindowsVulkanAdapter(inventory, profile) is null)
                gpu = T("Selected Vulkan adapter and its memory are not confirmed by the current inventory",
                    "L’inventario attuale non conferma l’adattatore Vulkan selezionato e la sua memoria");
            else if (ResourceHardwareSnapshotMapper.MatchesSelectedDiscreteWindowsAdapter(inventory, profile))
            {
                if (ResourceHardwareSnapshotMapper.ReadSelectedWindowsDedicatedUsage(hardware, inventory) is int used)
                {
                    string amount = used.ToString("N0", CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US"));
                    gpu += T($" · {amount} MiB in use across the adapter (last Core sample, not the text model’s allocation)",
                        $" · {amount} MiB in uso sull’adattatore (ultimo campione Core, non l’allocazione del modello di testo)");
                }
                else gpu += T(" · dedicated VRAM use not measured for this status", " · uso della VRAM dedicata non misurato per questo stato");
            }
            else if (!profile.SharedMemoryPrimary)
                gpu = T("An independent dedicated-memory pool is not confirmed for the selected Vulkan adapter",
                    "Non è confermata una riserva di memoria dedicata indipendente per l’adattatore Vulkan selezionato");
        }

        string active = hardware.ActiveRole is { Length: > 0 } role
            ? T($"role “{role}” loaded ({hardware.ActiveProfile ?? "unknown profile"})",
                $"ruolo «{role}» caricato ({hardware.ActiveProfile ?? "profilo sconosciuto"})")
            : T("no role currently loaded", "nessun ruolo caricato");
        return T("Runtime Manager: ", "Gestione runtime: ") + gpu + "; " + active
            + (hardware.GamingActive ? T("; Gaming Mode active (loads blocked)", "; Modalità gioco attiva (caricamenti bloccati)") : string.Empty)
            + ".";
    }

    internal static string Build(RuntimeManagerHardwareStatus hardware, RuntimePerformanceProfileSelection? savedBenchmark, bool italian)
        => Build(hardware, savedBenchmark, italian, DateTime.UtcNow);

    internal static string Build(RuntimeManagerHardwareStatus hardware, RuntimePerformanceProfileSelection? savedBenchmark,
        bool italian, DateTime nowUtc)
    {
        string T(string en, string it) => italian ? it : en;
        var culture = CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
        var recommendations = new List<string>();

        RuntimeAcceleratorProfile? accelerator = hardware.AcceleratorProfile;
        var inventory = ResourceHardwareSnapshotMapper.CompleteDxgiInventory(hardware);
        bool inventoryComplete = inventory is not null;
        bool inventoryHasPhysicalGpu = inventory?.Any(adapter => !adapter.IsSoftware) == true;
        bool legacyProbeEvidence = hardware.VramTotalMib > 0
            || string.Equals(accelerator?.Vendor, "nvidia-legacy", StringComparison.OrdinalIgnoreCase);
        bool inventoryConflict = inventoryComplete && !inventoryHasPhysicalGpu
            && (legacyProbeEvidence || accelerator?.GpuPresent == true);
        bool probeOnly = !inventoryComplete && legacyProbeEvidence;
        bool observedWindowsVulkan = accelerator is { InventorySource: "dxgi", Backend: "text-vulkan", Vendor: "amd" or "intel" };
        bool selectedNvidiaUnconfirmed = ResourceHardwareSnapshotMapper.RequiresSelectedNvidiaInventory(accelerator)
            && ResourceHardwareSnapshotMapper.MatchSelectedWindowsNvidiaAdapter(inventory, accelerator!) is null;
        bool selectedAdapterMatches = !selectedNvidiaUnconfirmed && (!observedWindowsVulkan
            || ResourceHardwareSnapshotMapper.MatchSelectedWindowsVulkanAdapter(inventory, accelerator!) is not null);
        // A normalized profile cannot certify current tuning eligibility if
        // physical enumeration is missing, incomplete or contradictory.
        string? backend = inventoryHasPhysicalGpu && selectedAdapterMatches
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
        else if (selectedNvidiaUnconfirmed)
            recommendations.Add(T("Hardware: the current inventory does not confirm the selected NVIDIA adapter and its memory. No eligible text backend is confirmed for that selection.",
                "Hardware: l’inventario attuale non conferma l’adattatore NVIDIA selezionato e la sua memoria. Non è confermato un backend per il testo per questa selezione."));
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

        // A newly projected Windows observation must bind to the exact
        // selected discrete adapter. Never revive that counter from TextLoad.
        // Legacy NVIDIA telemetry has its independent fallback contract.
        RuntimeDedicatedVramUsage? memory = hardware.DedicatedVramUsage;
        if (memory is null && hardware.TextLoad is { VramUsedMib: int legacy, VramUsedSource: "nvidia-device-telemetry" })
            memory = new(legacy, "nvidia-device-telemetry");
        if (!inventoryConflict && !selectedNvidiaUnconfirmed && accelerator?.SharedMemoryPrimary != true &&
            memory is { UsedMib: >= 0 and int used, Source: "nvidia-device-telemetry" or "windows-system-dedicated-usage" }
            && (memory.Source == "nvidia-device-telemetry"
                || ResourceHardwareSnapshotMapper.ReadSelectedWindowsDedicatedUsage(hardware, inventory) == used))
        {
            string amount = used.ToString("N0", culture);
            string source = memory.Source == "windows-system-dedicated-usage"
                ? T("Windows dedicated-memory counter", "contatore Windows della memoria dedicata")
                : T("NVIDIA device telemetry", "telemetria NVIDIA del dispositivo");
            recommendations.Add(T($"Memory: the latest sample ({source}) observed {amount} MiB of dedicated VRAM in use across one graphics adapter. This is not shared RAM or allocation by the text model and does not identify its active adapter.",
                $"Memoria: l’ultimo campione ({source}) ha rilevato {amount} MiB di VRAM dedicata in uso su un adattatore grafico. Non è RAM condivisa né memoria allocata dal modello di testo e non identifica il suo adattatore attivo."));
        }

        else if (backend != null && accelerator is { SharedMemoryPrimary: false, DedicatedVideoMemoryBytes: > 0 }
            && inventory?.Any(adapter => !adapter.IsSoftware && adapter.DedicatedVideoMemoryBytes > 0) == true)
            recommendations.Add(T("Memory: dedicated VRAM usage is unavailable for this sample. That is not a measured zero or evidence of the active inference adapter.",
                "Memoria: l’utilizzo della VRAM dedicata non è disponibile per questo campione. Non equivale a zero misurato e non identifica l’adattatore attivo."));

        // A selected DXGI local-memory budget is independent of the adapter-wide
        // usage above. Do not derive it by subtracting or use legacy free MB.
        if (observedWindowsVulkan && inventoryHasPhysicalGpu
            && accelerator is { GpuPresent: true, AcceleratorEligible: true,
                SharedMemoryPrimary: false, DedicatedVideoMemoryBytes: > 0 } selected)
        {
            if (TryReadExactDedicatedBudget(inventory!, selected, nowUtc) is { } sample)
            {
                const long mib = 1024L * 1024;
                string amount = sample.RemainingBudgetBytes is > 0 and < mib
                    ? "<1 MiB" : (sample.RemainingBudgetBytes / mib).ToString("N0", culture) + " MiB";
                string time = sample.StatusCheckedUtc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
                recommendations.Add(T(
                    $"Memory: Windows reported {amount} of remaining dedicated budget for the selected Vulkan adapter ({time}). This is a snapshot, not a reservation or proof of active inference.",
                    $"Memoria: Windows ha riportato {amount} di budget dedicato residuo per l’adattatore Vulkan selezionato ({time}). È un’istantanea, non una riserva né una prova di inferenza attiva."));
            }
            else
                recommendations.Add(T("Memory: remaining dedicated budget for the selected Vulkan adapter is not confirmed. This is not a measured zero.",
                    "Memoria: il budget dedicato residuo per l’adattatore Vulkan selezionato non è confermato. Non equivale a zero misurato."));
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

    private static RuntimeDedicatedVramHeadroom? TryReadExactDedicatedBudget(IReadOnlyList<GpuAdapterStatus> inventory,
        RuntimeAcceleratorProfile selected, DateTime nowUtc)
    {
        if (!ResourceHardwareSnapshotMapper.MatchesSelectedDiscreteWindowsAdapter(inventory, selected)
            || selected.DedicatedHeadroom is not { StatusCheckedUtc: { Kind: DateTimeKind.Utc } checkedUtc } sample
            || sample.RemainingBudgetBytes < 0 || sample.RemainingBudgetBytes > selected.DedicatedVideoMemoryBytes
            || nowUtc.Kind != DateTimeKind.Utc || checkedUtc == default || checkedUtc > nowUtc
            || nowUtc - checkedUtc > TimeSpan.FromSeconds(30))
            return null;

        return sample;
    }

}
