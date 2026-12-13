using System;
using System.Collections.Generic;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Services
{
    public enum ModelFit
    {
        Unknown,
        ExcellentFit,
        GoodFit,
        WorksWithOffload,
        NotRecommended,
        // Append new values to preserve the numeric identity of legacy entries.
        CpuRamOnly
    }

    /// <summary>
    /// The Settings screen's word for one model's fit on this PC (GPU or CPU/RAM).
    /// This is a view, not a second estimator: the verdict comes from <see cref="ModelHardwareFitEstimator"/>, the same function the
    /// Model Hub uses, so one model cannot get two verdicts on two screens. Only the words change here.
    /// </summary>
    public static class ModelFitClassifier
    {
        private const long MiB = 1024L * 1024L;

        public static ModelFit Classify(GgufModelInfo model, ResourceSnapshot resources)
        {
            if (model == null || resources == null || model.SizeBytes <= 0)
                return ModelFit.Unknown;

            RuntimeManagerHardwareStatus? core = resources.CoreHardware;
            RuntimeAcceleratorProfile? profile = core?.AcceleratorProfile;
            // Keep legacy physical GPU telemetry separate from a proven usable backend.
            RuntimeManagerHardwareStatus hardware = ForFit(resources, core, profile);
            // Core can see a physical NVIDIA/AMD/Intel adapter that has no
            // installed eligible backend. Raw nvidia-smi VRAM must not count
            // as runnable GPU capacity in that case.
            bool hasGpuCapacity = profile == null
                ? !resources.CoreHardwareProbeAttempted
                    && resources.GpuAvailable && resources.VramTotalMb > 0
                : profile.AcceleratorEligible
                    && (profile.SharedMemoryPrimary
                        ? profile.SharedSystemMemoryLimitBytes > 0
                        : profile.DedicatedVideoMemoryBytes > 0);
            bool hasRamCapacity = hardware.RamTotalBytes > 0;
            if (!hasGpuCapacity && !hasRamCapacity)
                return ModelFit.Unknown;

            ModelHardwareFitEstimate estimate = ModelHardwareFitEstimator.Estimate(
                model.SizeBytes,
                hardware,
                model,
                0,
                ModelHardwareFitEstimator.LaunchCacheType);
            return estimate.Tier switch
            {
                ModelHardwareFitTier.PartialOffload when !hasGpuCapacity
                    && estimate.Verdict == ModelFitVerdict.Fits => ModelFit.CpuRamOnly,
                ModelHardwareFitTier.ExcellentFullGpu => ModelFit.ExcellentFit,
                ModelHardwareFitTier.FullGpuLikely => ModelFit.GoodFit,
                ModelHardwareFitTier.PartialOffload or ModelHardwareFitTier.MultiGpuSplitPossible => ModelFit.WorksWithOffload,
                ModelHardwareFitTier.NotRecommended => ModelFit.NotRecommended,
                _ => ModelFit.Unknown
            };
        }

        /// <summary>The verdict word first, the reason after it, so Settings uses the same vocabulary as Model Hub.</summary>
        public static string Describe(ModelFit fit) => fit switch
        {
            ModelFit.ExcellentFit => ModelFitVerdictWords.Of(ModelFitVerdict.Fits) + " · headroom in GPU memory",
            ModelFit.GoodFit => ModelFitVerdictWords.Of(ModelFitVerdict.Tight) + " · little GPU headroom",
            ModelFit.WorksWithOffload => ModelFitVerdictWords.Of(ModelFitVerdict.Big) + " · needs GPU/RAM offload",
            ModelFit.CpuRamOnly => ModelFitVerdictWords.Of(ModelFitVerdict.Fits) + " · CPU/RAM only; inference may be slow",
            ModelFit.NotRecommended => ModelFitVerdictWords.Of(ModelFitVerdict.Big) + " · exceeds the estimated memory budget",
            // Unknown means both reliable RAM and usable GPU capacity data are missing,
            // or this model's file size was not published.
            _ => ModelFitVerdictWords.Of(ModelFitVerdict.Unknown) + " · insufficient model or hardware data"
        };

        // A missing Core reading is not a zero observation. Reuse an explicit local
        // physical sample only when it belongs to a coherent total (allowing MiB rounding).
        // If both observations exist, keep the lower cap for this estimate.
        private static RuntimeManagerHardwareStatus ForFit(ResourceSnapshot resources,
            RuntimeManagerHardwareStatus? core, RuntimeAcceleratorProfile? profile)
        {
            long localTotal = resources.RamAvailable && resources.RamTotalMb is > 0 and <= long.MaxValue / MiB
                ? resources.RamTotalMb * MiB : 0;
            long coreTotal = Math.Max(0, core?.RamTotalBytes ?? 0);
            long total = profile is not null && coreTotal > 0 ? coreTotal : localTotal > 0 ? localTotal : coreTotal;
            long? localAvailable = localTotal > 0 && Math.Abs(total - localTotal) < MiB
                && resources.RamAvailablePhysicalMib is long availableMib
                && availableMib >= 0 && availableMib <= resources.RamTotalMb
                ? Math.Min(total, availableMib * MiB) : null;
            long? coreAvailable = coreTotal > 0 && Math.Abs(total - coreTotal) < MiB
                && core?.RamAvailableBytes is long availableBytes && availableBytes >= 0 && availableBytes <= coreTotal
                ? Math.Min(total, availableBytes) : null;
            long? available = localAvailable is long local && coreAvailable is long observed
                ? Math.Min(local, observed) : localAvailable ?? coreAvailable;

            if (profile is not null && core is not null)
            {
                if (total == core.RamTotalBytes && available == core.RamAvailableBytes) return core;
                // This projection belongs only to the estimator, not the shared status DTO.
                return new RuntimeManagerHardwareStatus
                {
                    RamTotalBytes = total,
                    RamAvailableBytes = available,
                    AcceleratorProfile = profile,
                    GpuDetected = core.GpuDetected,
                    VramTotalMib = core.VramTotalMib,
                    GpuInventoryAvailable = core.GpuInventoryAvailable,
                    GpuInventoryError = core.GpuInventoryError,
                    GpuAdapters = core.GpuAdapters
                };
            }

            bool hasGpuCapacity = resources.GpuAvailable && resources.VramTotalMb > 0
                && !resources.CoreHardwareProbeAttempted;
            return new RuntimeManagerHardwareStatus
            {
                GpuDetected = hasGpuCapacity,
                VramTotalMib = hasGpuCapacity ? (int)Math.Min(int.MaxValue, resources.VramTotalMb) : 0,
                RamTotalBytes = total,
                RamAvailableBytes = available,
                GpuInventoryAvailable = hasGpuCapacity,
                GpuInventorySource = "resource-monitor",
                GpuAdapters = hasGpuCapacity
                    ? new List<GpuAdapterStatus>
                    {
                        new()
                        {
                            Index = 0,
                            Name = resources.GpuName ?? string.Empty,
                            DedicatedVideoMemoryBytes = resources.VramTotalMb * MiB
                        }
                    }
                    : new List<GpuAdapterStatus>()
            };
        }
    }
}
