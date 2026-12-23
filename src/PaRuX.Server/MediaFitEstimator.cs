using PaRuX.Contracts;

namespace PaRuX.Server;

internal enum MediaFitClass { Fits, Offload, TooLarge, Unknown }

/// <summary>Detected hardware as the estimator needs it. Null means "could not be detected", never zero.</summary>
internal sealed record MediaHardware(long? VramBytes, long? RamBytes)
{
    private long? CudaBootstrapDedicatedVideoBytes { get; init; }
    private long? NvidiaPortableDedicatedBytes { get; init; }
    private long? AmdPortableDedicatedBytes { get; init; }
    private long? IntelPortableDedicatedBytes { get; init; }

    // Only a package-vendor capacity estimate for one unambiguous DXGI adapter.
    // It does not identify a live runtime device, free VRAM, or driver support.
    internal MediaHardware ForInstalledComfyPortable(ComfyBuildIdentity? active) => this with
    {
        VramBytes = active?.Variant switch
        {
            "nvidia" or "nvidia-cu126" => NvidiaPortableDedicatedBytes,
            "amd" => AmdPortableDedicatedBytes,
            "intel" => IntelPortableDedicatedBytes,
            _ => null
        }
    };

    // Capacity planning for the known official CUDA-only portable installer. This
    // neither identifies an active device nor claims a CUDA/driver probe succeeded.
    internal MediaHardware ForManagedCudaBootstrap() => this with { VramBytes = CudaBootstrapDedicatedVideoBytes };

    internal static MediaHardware From(GpuInventoryStatus? gpu, long? systemRamBytes)
    {
        long? vram = null;
        if (gpu is { Adapters.Count: > 0 })
        {
            // A firmware UMA reservation can appear in the DXGI dedicated column even
            // when the GPU uses system RAM. The estimator budgets host memory separately.
            vram = gpu.Adapters.Where(a => !a.IsSoftware && !GpuMemoryTopology.IsSharedMemoryPrimary(a))
                .Select(a => a.DedicatedVideoMemoryBytes).DefaultIfEmpty(0).Max();
        }
        return new MediaHardware(vram, systemRamBytes is > 0 ? systemRamBytes : null)
        {
            CudaBootstrapDedicatedVideoBytes = ReadCudaBootstrapCapacity(gpu),
            NvidiaPortableDedicatedBytes = ReadSinglePortableCapacity(gpu, GpuInventoryService.NvidiaVendorId),
            AmdPortableDedicatedBytes = ReadSinglePortableCapacity(gpu, 0x1002),
            IntelPortableDedicatedBytes = ReadSinglePortableCapacity(gpu, 0x8086)
        };
    }

    private static long? ReadSinglePortableCapacity(GpuInventoryStatus? gpu, uint vendor)
    {
        if (gpu is not { Available: true, Source: "dxgi", Error: null, Adapters: { } adapters }
            || adapters.Any(adapter => adapter is null || adapter.Index < 0 || adapter.DedicatedVideoMemoryBytes < 0)
            || adapters.Select(adapter => adapter.Index).Distinct().Count() != adapters.Count)
            return null;

        var matches = adapters.Where(adapter => !adapter.IsSoftware && adapter.VendorId == vendor).Take(2).ToArray();
        return matches.Length == 1 && !GpuMemoryTopology.IsSharedMemoryPrimary(matches[0])
            ? matches[0].DedicatedVideoMemoryBytes : null;
    }

    private static long? ReadCudaBootstrapCapacity(GpuInventoryStatus? gpu)
    {
        if (gpu is not { Available: true, Source: "dxgi", Error: null, Adapters: { } adapters }
            || adapters.Any(adapter => adapter is null || adapter.Index < 0 || adapter.DedicatedVideoMemoryBytes < 0)
            || adapters.Select(adapter => adapter.Index).Distinct().Count() != adapters.Count)
            return null;

        // Match the CUDA build's vendor, never aggregate independent GPUs, and never
        // count software adapters, shared RAM or another vendor's dedicated memory.
        return adapters.Where(adapter => !adapter.IsSoftware && adapter.VendorId == GpuInventoryService.NvidiaVendorId)
            .Select(adapter => adapter.DedicatedVideoMemoryBytes).DefaultIfEmpty(0).Max();
    }

}

/// <summary>What one variant needs. Weight bytes come from the exact listing when known, else from parameters x precision.</summary>
internal sealed record MediaFitInput(
    string CapabilityId, string Precision, double ParametersBillion, long? ListedWeightBytes,
    long TextEncoderBytes, long VaeBytes, double Megapixels, int Frames, double Seconds);

internal sealed record MediaFitResult(MediaFitClass Class, long RequiredVramBytes, long WeightBytes, string Reason, long SpillBytes = 0)
{
    internal PaRuX.Contracts.UiNote? Note { get; init; }

    /// <summary>The most a "light" offload may spill: a little of the weights waits in system RAM, the job still runs at near GPU speed.</summary>
    internal const long LightSpillMaxBytes = 2L * 1024 * 1024 * 1024;
    internal const double LightSpillMaxWeightFraction = 0.25;

    /// <summary>An offload so small (at most 2 GB and a quarter of the weights) that it must not cost a better model its place.</summary>
    internal bool IsLightOffload => Class == MediaFitClass.Offload && SpillBytes > 0
        && SpillBytes <= LightSpillMaxBytes && SpillBytes <= WeightBytes * LightSpillMaxWeightFraction;

    /// <summary>Ranking used everywhere a media model is chosen: fits or light offload, then offload, then unknown, never too large.
    /// The quality tier decides between models of the same rank, so a light spill never hands the choice to a weaker model.</summary>
    internal int Rank => Class switch
    {
        MediaFitClass.Fits => 0,
        MediaFitClass.Offload => IsLightOffload ? 0 : 1,
        MediaFitClass.Unknown => 2,
        _ => 3
    };

    internal string Code => Class switch
    {
        MediaFitClass.Fits => "fits",
        MediaFitClass.Offload => "offload",
        MediaFitClass.TooLarge => "too_large",
        _ => "unknown"
    };
}

/// <summary>
/// Planning estimate of whether a media model runs on this PC: Fits (all in VRAM), Offload (weights spill to system RAM,
/// slower), TooLarge, or Unknown when the hardware needed to decide was not detected. It is arithmetic on declared sizes,
/// never a benchmark, and it errs towards the worse class: 10% of VRAM is held back and 8 GiB of RAM is left to the OS.
/// </summary>
internal static class MediaFitEstimator
{
    internal const double VramUsableFraction = 0.90;
    internal const double RamUsableFraction = 0.80;
    internal const long RamReserveBytes = 8L * 1024 * 1024 * 1024;
    internal const long MinimumUsableVramBytes = 2L * 1024 * 1024 * 1024;
    private const double Gib = 1024.0 * 1024 * 1024;

    /// <summary>Average stored bytes per parameter, scales included. Null for a precision this table does not know.</summary>
    internal static double? BytesPerParameter(string precision) => precision.Trim().ToLowerInvariant() switch
    {
        "fp32" => 4.0,
        "fp16" or "bf16" => 2.0,
        "fp8" or "fp8_scaled" or "int8" => 1.0,
        "nvfp4" or "fp4" => 0.56,
        "q8_0" => 1.0625,
        "q6_k" => 0.82,
        "q5_k_m" or "q5_0" => 0.69,
        "q4_k_m" or "q4_k_s" or "q4_0" => 0.60,
        "q3_k_m" => 0.49,
        "q2_k" => 0.33,
        _ => null
    };

    /// <summary>Working memory on top of the weights for the requested output size/length (planning heuristic).</summary>
    internal static long ActivationBytes(MediaFitInput i)
    {
        double gib = i.CapabilityId switch
        {
            ModelCapabilityIds.ImageGenerate => 1.0 + 1.0 * i.Megapixels,
            ModelCapabilityIds.ImageEdit => 1.5 + 1.5 * i.Megapixels,
            ModelCapabilityIds.VideoGenerate => 2.0 + 0.06 * i.Megapixels * Math.Max(1, i.Frames),
            "audio.music" => 1.0 + 0.02 * Math.Max(0, i.Seconds),
            ModelCapabilityIds.AudioSpeak => 0.5,
            _ => 2.0
        };
        return (long)(gib * Gib);
    }

    internal static MediaFitResult Estimate(MediaFitInput input, MediaHardware hw)
    {
        long weights;
        if (input.ListedWeightBytes is > 0) weights = input.ListedWeightBytes.Value;
        else if (BytesPerParameter(input.Precision) is { } bpp && input.ParametersBillion > 0)
            weights = (long)(input.ParametersBillion * 1e9 * bpp);
        else
            return new MediaFitResult(MediaFitClass.Unknown, 0, 0, $"Size unknown: precision \"{input.Precision}\" has no size rule and no exact listing is held.") { Note = PaRuX.Contracts.UiNote.Of("fit_size_unknown", input.Precision) };

        long activation = ActivationBytes(input);
        // The text encoder runs first and is then released, so it is not part of the peak video memory; it is counted
        // against system RAM when weights have to spill.
        long required = weights + input.VaeBytes + activation;

        if (hw.VramBytes is null)
            return new MediaFitResult(MediaFitClass.Unknown, required, weights, $"Needs about {Gb(required)} of video memory; this PC's GPU memory could not be detected, so fit is not claimed.") { Note = PaRuX.Contracts.UiNote.Of("fit_vram_unknown", Gb(required)) };
        if (hw.VramBytes < MinimumUsableVramBytes)
            return new MediaFitResult(MediaFitClass.TooLarge, required, weights, $"Needs about {Gb(required)}; no GPU with at least 2 GB of dedicated video memory was detected.") { Note = PaRuX.Contracts.UiNote.Of("fit_no_gpu", Gb(required)) };

        double usable = hw.VramBytes.Value * VramUsableFraction;
        if (required <= usable)
            return new MediaFitResult(MediaFitClass.Fits, required, weights, $"Needs about {Gb(required)} of {Gb(hw.VramBytes.Value)} video memory: fits on the GPU.") { Note = PaRuX.Contracts.UiNote.Of("fit_fits", Gb(required), Gb(hw.VramBytes.Value)) };

        // Activations and the VAE must stay on the GPU; only weights can spill to system RAM.
        long mustStayOnGpu = activation + input.VaeBytes;
        if (mustStayOnGpu > usable)
            return new MediaFitResult(MediaFitClass.TooLarge, required, weights, $"Even with weights offloaded, working memory (~{Gb(mustStayOnGpu)}) exceeds the usable {Gb((long)usable)} of video memory.") { Note = PaRuX.Contracts.UiNote.Of("fit_working_memory", Gb(mustStayOnGpu), Gb((long)usable)) };
        if (hw.RamBytes is null)
            return new MediaFitResult(MediaFitClass.Unknown, required, weights, $"Needs about {Gb(required)}, more than the usable video memory; system RAM could not be detected so offloading is not claimed.") { Note = PaRuX.Contracts.UiNote.Of("fit_ram_unknown", Gb(required)) };

        double spill = required - usable;
        double ramUsable = Math.Max(0, hw.RamBytes.Value - RamReserveBytes) * RamUsableFraction;
        if (spill + input.TextEncoderBytes <= ramUsable)
            return new MediaFitResult(MediaFitClass.Offload, required, weights, $"Needs about {Gb(required)}; about {Gb((long)spill)} would spill to system RAM, so it runs but slower.", (long)spill) { Note = PaRuX.Contracts.UiNote.Of("fit_offload", Gb(required), Gb((long)spill)) };
        return new MediaFitResult(MediaFitClass.TooLarge, required, weights, $"Needs about {Gb(required)}; video memory plus usable system RAM (~{Gb((long)(usable + ramUsable))}) is not enough.") { Note = PaRuX.Contracts.UiNote.Of("fit_too_large", Gb(required), Gb((long)(usable + ramUsable))) };
    }

    private static string Gb(long bytes) => $"{bytes / Gib:0.#} GB";
}
