using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services;

/// <summary>Separate exact publisher file footprints for a manual GGUF review. They are neither
/// runtime compatibility nor an estimate of projector placement during inference.</summary>
internal static class ModelHubGgufFitPresentation
{
    internal sealed record Review(long TextWeightBytes, long? ProjectorBytes, long? VisionWeightBytes);

    internal static Review Inspect(ModelDownloadPlan plan, IReadOnlyList<RecommendedModelPublisherFile>? publisherPins,
        string? reviewedRevision)
    {
        if (plan.Parts is null || plan.MissingPartIndexes is null || plan.ConflictingPaths is null
            || !plan.Complete || plan.PartCount is < 1 or > 120 || plan.Parts.Count != plan.PartCount)
            return new(0, null, null);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var indexes = new HashSet<int>();
        long weights = 0;
        foreach (ModelDownloadPlanFile part in plan.Parts)
        {
            if (!IsFileRow(part) || part.Index < 1 || part.Index > plan.PartCount || !indexes.Add(part.Index)
                || !names.Add(part.FileName) || GgufFileNaming.IsProjector(part.FileName)
                || GgufFileNaming.IsAuxiliaryHead(part.FileName) || part.SizeBytes > long.MaxValue - weights)
                return new(0, null, null);
            weights += part.SizeBytes;
        }

        // Only the exact publisher-roster review can earn a companion bound. A
        // filename, an older unpinned plan or a draft auxiliary head cannot.
        if (plan.Projector is not { } projector || !IsFileRow(projector)
            || projector.Index != 0 || !GgufFileNaming.IsProjector(projector.FileName)
            || GgufFileNaming.IsAuxiliaryHead(projector.FileName) || !names.Add(projector.FileName)
            || !string.IsNullOrEmpty(plan.TextOnlyNote) || projector.SizeBytes > long.MaxValue - weights
            || ModelRevisionIdentity.Normalize(plan.Revision) is not { } revision
            || plan.Revision != revision || revision != reviewedRevision
            || publisherPins?.Count != plan.PartCount + 1)
            return new(weights, null, null);

        var remaining = new Dictionary<string, RecommendedModelPublisherFile>(StringComparer.OrdinalIgnoreCase);
        foreach (RecommendedModelPublisherFile pin in publisherPins)
        {
            if (pin is null || string.IsNullOrWhiteSpace(pin.Path) || !remaining.TryAdd(pin.Path, pin))
                return new(weights, null, null);
        }
        foreach (ModelDownloadPlanFile row in plan.Parts.Append(projector))
        {
            if (!remaining.Remove(row.RepoFilePath, out var pinned) || row.RepoFilePath != pinned.Path
                || row.SizeBytes != pinned.SizeBytes || !IsDigest(row.Sha256) || !IsDigest(pinned.Sha256)
                || !string.Equals(row.Sha256, pinned.Sha256, StringComparison.OrdinalIgnoreCase))
                return new(weights, null, null);
        }

        return new(weights, projector.SizeBytes, weights + projector.SizeBytes);
    }

    private static bool IsFileRow(ModelDownloadPlanFile? row) =>
        row is { SizeBytes: > 0, FileName.Length: > 5 and <= 240, RepoFilePath.Length: > 5 and <= 512 }
        && row.FileName.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
        && row.FileName.IndexOfAny(['/', '\\']) < 0 && !row.RepoFilePath.Contains('\\')
        && row.RepoFilePath[(row.RepoFilePath.LastIndexOf('/') + 1)..] == row.FileName;

    private static bool IsDigest(string? digest) =>
        digest is { Length: 64 } && digest.All(Uri.IsHexDigit);

    internal static string DescribeVision(Review review, RuntimeManagerHardwareStatus? hardware, bool italian, DateTime nowUtc)
    {
        if (review.VisionWeightBytes is not { } total || review.ProjectorBytes is not { } companion)
            return italian ? "Visione: stima non disponibile. Manca un proiettore verificato per questa revisione."
                : "Vision: fit unproven. No verified projector for this revision.";

        string Footprint(long bytes) => bytes.ToString("N0", CultureInfo.GetCultureInfo(italian ? "it-IT" : "en-US"));
        string label = (italian ? "Visione: " : "Vision: ") + Footprint(total)
            + (italian ? " byte (pesi + proiettore da " : " bytes (weights + ")
            + Footprint(companion) + (italian ? " byte); cache e buffer esclusi." : "-byte projector); excludes cache and buffers.");
        if (ObservedAdapterCapacity(hardware) is long capacity && total > capacity)
            label += italian ? " I soli file superano la capacità VRAM dedicata riportata per l’adattatore selezionato."
                : " The files alone exceed the selected adapter’s reported dedicated VRAM capacity.";

        if (ModelDiscoverPolicy.DownloadPlanDedicatedFitLabel(total, hardware, italian, nowUtc) is { } observed)
            label += "\n" + observed;
        else
            label += italian ? " Margine VRAM attuale non verificato." : " Current VRAM headroom is unverified.";
        return label + (italian ? " Compatibilità del runtime Vision non verificata." : " Vision runtime compatibility is unverified.");
    }

    // Only a unique matching complete DXGI adapter may corroborate the
    // selected profile's total dedicated capacity, never its available VRAM.
    private static long? ObservedAdapterCapacity(RuntimeManagerHardwareStatus? hardware)
    {
        if (hardware is not { GamingActive: false, GamingShutdownPending: false,
            AcceleratorProfile: { GpuPresent: true, AcceleratorEligible: true, SharedMemoryPrimary: false,
                DedicatedVideoMemoryBytes: > 0 } profile }
            || ResourceHardwareSnapshotMapper.CompleteDxgiInventory(hardware) is not { } adapters
            || string.IsNullOrWhiteSpace(profile.AdapterName))
            return null;
        if (profile.Vendor is "amd" or "intel")
            return ResourceHardwareSnapshotMapper.MatchesSelectedDiscreteWindowsAdapter(adapters, profile)
                ? profile.DedicatedVideoMemoryBytes : null;
        if (profile is not { Vendor: "nvidia", Backend: "text-cuda" }) return null;
        var rows = adapters.Where(row => !row.IsSoftware && row.VendorId == 0x10DE
            && string.Equals(row.Name?.Trim(), profile.AdapterName.Trim(), StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return rows is [var adapter] && !GpuMemoryTopology.IsSharedMemoryPrimary(adapter)
            && adapter.DedicatedVideoMemoryBytes == profile.DedicatedVideoMemoryBytes
            ? profile.DedicatedVideoMemoryBytes : null;
    }
}
