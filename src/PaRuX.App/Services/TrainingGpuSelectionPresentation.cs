using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;

namespace PaRuX.Services;

internal static class TrainingGpuSelectionPresentation
{
    internal static string OrdinalLabel(int ordinal, bool italian) => UiText.Pick(
        $"CUDA ordinal {ordinal} (adapter not verified)",
        $"Indice CUDA {ordinal} (scheda non verificata)", italian);

    internal static string OrdinalExplanation(bool italian) => UiText.Pick(
        "These numbers request devices in the training runtime’s CUDA order. The DXGI inventory below does not establish that order, CUDA availability, or training compatibility.",
        "Questi numeri richiedono i dispositivi nell’ordine CUDA del runtime di training. L’inventario DXGI qui sotto non verifica quest’ordine, la disponibilità di CUDA o la compatibilità con il training.", italian);

    internal static string InventoryUnavailable(bool italian) => UiText.Pick(
        "Physical GPU inventory (Windows DXGI): unavailable.",
        "Inventario GPU fisiche (Windows DXGI): non disponibile.", italian);

    internal static string Inventory(bool available, IReadOnlyList<GpuAdapterStatus>? adapters, bool italian)
    {
        if (!available || adapters is null)
            return InventoryUnavailable(italian);

        var physical = adapters.Where(adapter => !adapter.IsSoftware).ToArray();
        if (physical.Length == 0)
            return UiText.Pick(
                "Physical GPU inventory (Windows DXGI): no physical adapters reported.",
                "Inventario GPU fisiche (Windows DXGI): nessuna scheda fisica segnalata.", italian);

        string title = UiText.Pick("Physical GPU inventory (Windows DXGI)", "Inventario GPU fisiche (Windows DXGI)", italian);
        return title + "\n" + string.Join("\n", physical.Select(adapter => PhysicalAdapterLabel(adapter, italian)));
    }

    private static string PhysicalAdapterLabel(GpuAdapterStatus adapter, bool italian)
    {
        string name = string.IsNullOrWhiteSpace(adapter.Name)
            ? UiText.Pick("Unnamed adapter", "Scheda senza nome", italian)
            : adapter.Name;
        if (adapter.DedicatedVideoMemoryBytes < 0)
            return name + " · " + UiText.Pick("dedicated VRAM unknown", "VRAM dedicata non nota", italian);

        double gibibytes = adapter.DedicatedVideoMemoryBytes / (1024d * 1024d * 1024d);
        CultureInfo culture = CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US");
        string size = gibibytes is > 0 and < 0.1
            ? "<" + 0.1.ToString("0.#", culture)
            : gibibytes.ToString("0.#", culture);
        return name + " · " + UiText.Pick($"{size} GiB reported dedicated VRAM", $"{size} GiB di VRAM dedicata segnalata", italian);
    }
}
