using PaRuX.Contracts;
using PaRuX.Services;
using Xunit;

namespace PaRuX.Server.Tests;

public sealed class TrainingGpuSelectionPresentationTests
{
    [Theory]
    [InlineData(false, "CUDA ordinal 2 (adapter not verified)", "does not establish that order")]
    [InlineData(true, "Indice CUDA 2 (scheda non verificata)", "non verifica quest’ordine")]
    public void Runtime_ordinal_has_no_physical_adapter_name(bool italian, string label, string explanation)
    {
        Assert.Equal(label, TrainingGpuSelectionPresentation.OrdinalLabel(2, italian));
        Assert.Contains(explanation, TrainingGpuSelectionPresentation.OrdinalExplanation(italian));
    }

    [Fact]
    public void Mixed_inventory_lists_physical_adapters_without_ordinals_or_combined_vram()
    {
        GpuAdapterStatus[] adapters =
        [
            new() { Index = 4, VendorId = 0x1002, Name = "AMD Adapter", DedicatedVideoMemoryBytes = 512L << 20 },
            new() { Index = 9, VendorId = 0x10DE, Name = "NVIDIA Adapter", DedicatedVideoMemoryBytes = 16L << 30 },
            new() { Index = 11, Name = "Software Adapter", IsSoftware = true, DedicatedVideoMemoryBytes = 32L << 30 }
        ];

        Assert.Equal(
            "Physical GPU inventory (Windows DXGI)\nAMD Adapter · 0.5 GiB reported dedicated VRAM\nNVIDIA Adapter · 16 GiB reported dedicated VRAM",
            TrainingGpuSelectionPresentation.Inventory(true, adapters, false));
        Assert.Equal(
            "Inventario GPU fisiche (Windows DXGI)\nAMD Adapter · 0,5 GiB di VRAM dedicata segnalata\nNVIDIA Adapter · 16 GiB di VRAM dedicata segnalata",
            TrainingGpuSelectionPresentation.Inventory(true, adapters, true));
    }

    [Fact]
    public void Unavailable_inventory_is_not_an_empty_or_software_only_inventory()
    {
        GpuAdapterStatus software = new() { IsSoftware = true };
        Assert.Equal("Physical GPU inventory (Windows DXGI): unavailable.",
            TrainingGpuSelectionPresentation.Inventory(false, [software], false));
        Assert.Equal("Inventario GPU fisiche (Windows DXGI): non disponibile.",
            TrainingGpuSelectionPresentation.Inventory(true, null, true));
        Assert.Equal("Physical GPU inventory (Windows DXGI): no physical adapters reported.",
            TrainingGpuSelectionPresentation.Inventory(true, [software], false));
        Assert.Equal("Inventario GPU fisiche (Windows DXGI): nessuna scheda fisica segnalata.",
            TrainingGpuSelectionPresentation.Inventory(true, [], true));
    }

    [Fact]
    public void Unknown_capacity_is_not_zero_and_shared_memory_is_not_dedicated_vram()
    {
        GpuAdapterStatus[] adapters =
        [
            new() { DedicatedVideoMemoryBytes = -1 },
            new() { Name = "Integrated Adapter", SharedSystemMemoryBytes = 8L << 30 },
            new() { Name = "Small Adapter", DedicatedVideoMemoryBytes = 64L << 20 }
        ];

        Assert.Equal(
            "Physical GPU inventory (Windows DXGI)\nUnnamed adapter · dedicated VRAM unknown\nIntegrated Adapter · 0 GiB reported dedicated VRAM\nSmall Adapter · <0.1 GiB reported dedicated VRAM",
            TrainingGpuSelectionPresentation.Inventory(true, adapters, false));
    }
}
