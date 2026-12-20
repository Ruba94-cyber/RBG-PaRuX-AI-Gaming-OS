using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using PaRuX.Contracts;
using PaRuX.Intelligence;

namespace PaRuX.Server;

/// <summary>
/// PaRuX-managed local Training Lab. Python/uv/venv and every dependency live below PaRuXDataRoot;
/// no system-Python fallback exists. SFT, DPO, continued pretraining, GRPO, Vision SFT and SpeechT5
/// TTS SFT all execute through the same durable job surface and Gaming Mode cancellation boundary.
/// </summary>
public sealed class TrainingLabService
{
    internal sealed class RecentOutputBuffer
    {
        internal const int MaxLines = 40;
        private readonly object _gate = new();
        private readonly Queue<string> _lines = new();

        public void Record(string line)
        {
            lock (_gate)
            {
                _lines.Enqueue(line);
                while (_lines.Count > MaxLines) _lines.Dequeue();
            }
        }

        public string? Tail()
        {
            lock (_gate)
            {
                return _lines.Count == 0 ? null : string.Join('\n', _lines);
            }
        }
    }

    private sealed class Entry
    {
        public readonly object Gate = new();
        public readonly object PersistenceGate = new();
        public readonly TrainingJobStatus Status;
        public readonly int MaxWallClockMinutes;
        public readonly TrainingJobRequest? Request;
        public readonly string? DatasetSha256;
        public readonly string? RuntimeFingerprint;
        public Process? Process;
        public bool RunClaimed;
        public int WorkerProgressAtLaunch;
        public string? WorkerGpuBatchRefusal;
        public bool WorkerGpuBatchRefusalAmbiguous;
        public readonly RecentOutputBuffer RecentOutput = new();

        public Entry(
            TrainingJobStatus status,
            int maxWallClockMinutes,
            TrainingJobRequest? request = null,
            string? datasetSha256 = null,
            string? runtimeFingerprint = null)
        {
            Status = status;
            MaxWallClockMinutes = maxWallClockMinutes;
            Request = request;
            DatasetSha256 = datasetSha256;
            RuntimeFingerprint = runtimeFingerprint;
        }
    }

    private static readonly Regex StepProgress = new(
        @"^\s*(?<current>\d+)%\|.*?\|\s*(?<step>\d+)/(?<total>\d+)", RegexOptions.Compiled);

    private readonly ConcurrentDictionary<string, Entry> _jobs = new();
    private readonly LocalRuntimeService _runtime;
    private readonly AdapterManagerService _adapters;

    public TrainingLabService(LocalRuntimeService runtime, AdapterManagerService adapters)
    {
        _runtime = runtime;
        _adapters = adapters;
        RecoverPersistedJobs();
    }

    private static string RuntimeRoot => Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", "training-lab");
    private static string VenvRoot => Path.Combine(RuntimeRoot, ".venv");
    private static string VenvPython => ManagedPythonRuntime.VenvPython(VenvRoot);
    private static string TrainScriptPath => Path.Combine(RuntimeRoot, "parux_train.py");

    /// <summary>
    /// One probe, one JSON line. Importing unsloth is slow and noisy - it prints its own banner and
    /// patches transformers on the way in - so the payload is fenced with a marker rather than
    /// assumed to be the whole of stdout, and a missing package is reported as a null field instead
    /// of failing the probe outright.
    /// </summary>
    private const string EngineProbeScript = """
import json, sys

def version_of(name):
    try:
        module = __import__(name)
        return getattr(module, "__version__", "unknown")
    except Exception:
        return None

torch_version = version_of("torch")
cuda_available = False
device = None
if torch_version is not None:
    try:
        import torch
        cuda_available = bool(torch.cuda.is_available())
        if cuda_available:
            device = torch.cuda.get_device_name(0)
    except Exception:
        cuda_available = False

payload = {
    "python": sys.version.split()[0],
    "torch": torch_version,
    "cudaAvailable": cuda_available,
    "device": device,
    "transformers": version_of("transformers"),
    "trl": version_of("trl"),
    "unsloth": version_of("unsloth"),
}
print("PARUX_ENGINE_PROBE " + json.dumps(payload))
""";

    internal static string ExtractProbeJson(string stdout)
    {
        const string marker = "PARUX_ENGINE_PROBE ";
        int index = stdout.LastIndexOf(marker, StringComparison.Ordinal);
        if (index < 0) return string.Empty;
        string tail = stdout[(index + marker.Length)..].Trim();
        int newline = tail.IndexOf('\n');
        return (newline >= 0 ? tail[..newline] : tail).Trim();
    }

    private static string? ReadProbeString(JsonElement root, string property) =>
        root.TryGetProperty(property, out JsonElement node) && node.ValueKind == JsonValueKind.String
            ? node.GetString()
            : null;

    private static string Truncate(string value, int max)
    {
        value = (value ?? string.Empty).Trim();
        return value.Length <= max ? value : value[..max] + "…";
    }

    public async Task<TrainingEngineStatus> GetEngineStatusAsync(CancellationToken ct)
    {
        if (!File.Exists(VenvPython)) return new TrainingEngineStatus { Installed = false };

        // Provenance before capability. A venv can import the whole stack perfectly and still be one
        // PaRuX will not run: Training Lab admits only environments built on its own managed Python,
        // never the system interpreter. This machine carries a legacy venv from the product's former
        // name, built on user-installed Python 3.13 - the job gate refuses it, correctly, and this
        // status must say the same thing rather than advertising a runtime that cannot start a job.
        if (!ManagedPythonRuntime.IsManagedVenv(VenvRoot))
        {
            return new TrainingEngineStatus
            {
                Installed = false,
                Detail = "A Python environment exists at " + VenvRoot + " but it was not built on "
                    + "PaRuX's managed Python, so Training Lab will not run jobs on it. "
                    + "Install the managed training runtime to replace it."
            };
        }

        try
        {
            // The probe used to report only torch and CUDA, leaving Ready, PythonVersion,
            // UnslothVersion and Backend at their defaults - so an installed, CUDA-verified engine
            // answered "ready: false, unslothVersion: null, backend: unknown" and read, to anyone
            // looking, as an engine that could not train. It reports what it actually found now.
            (int exitCode, string stdout, string stderr) = await RunCapturedAsync(VenvPython,
                new[] { "-c", EngineProbeScript },
                ct, TimeSpan.FromSeconds(180));

            string payload = ExtractProbeJson(stdout);
            if (exitCode != 0 || payload.Length == 0)
            {
                return new TrainingEngineStatus
                {
                    Installed = true,
                    Detail = Truncate(string.IsNullOrWhiteSpace(stderr) ? stdout : stderr, 600)
                };
            }

            using JsonDocument document = JsonDocument.Parse(payload);
            JsonElement root = document.RootElement;

            string? torchVersion = ReadProbeString(root, "torch");
            bool cudaAvailable = root.TryGetProperty("cudaAvailable", out JsonElement cudaNode)
                && cudaNode.ValueKind == JsonValueKind.True;
            string? unslothVersion = ReadProbeString(root, "unsloth");
            bool trlPresent = root.TryGetProperty("trl", out JsonElement trlNode)
                && trlNode.ValueKind == JsonValueKind.String;

            // Ready means a training run would actually start: the pinned stack imports and an
            // accelerator is visible to torch. Without one, Unsloth itself refuses the run.
            bool ready = torchVersion != null && unslothVersion != null && trlPresent && cudaAvailable;

            return new TrainingEngineStatus
            {
                Installed = true,
                Ready = ready,
                PythonVersion = ReadProbeString(root, "python"),
                UnslothVersion = unslothVersion,
                TorchVersion = torchVersion,
                CudaVerified = cudaAvailable,
                Backend = cudaAvailable ? "cuda" : "cpu",
                Detail = ready
                    ? ReadProbeString(root, "device") ?? string.Empty
                    : "No accelerator is visible to torch in the managed training runtime; "
                      + "local fine-tuning needs one.",
                AvailableMethods = ready ? TrainingMethod.All.ToList() : new List<string>()
            };
        }
        catch (UnavailableDuringGamingException)
        {
            return new TrainingEngineStatus
            {
                Installed = true,
                Detail = "Gaming Mode is active, so the training engine was not probed; it is checked again after Gaming."
            };
        }
        catch (Exception exception)
        {
            return new TrainingEngineStatus
            {
                Installed = true,
                Detail = Truncate("Training engine probe failed: " + exception.Message, 600)
            };
        }
    }

    /// <summary>
    /// Removes the managed training runtime and reports what it reclaimed.
    ///
    /// Installing it is a multi-gigabyte decision - torch alone is over 4 GB of the roughly 5 GB
    /// environment - and there was no way to undo it from inside PaRuX: once a user had tried local
    /// fine-tuning once, the disk was spent for good. A local-first product that provisions large
    /// third-party stacks on demand has to be able to give the disk back.
    ///
    /// It refuses while a job is running rather than deleting the interpreter out from under it.
    /// </summary>
    /// <summary>Samples per optimizer step. Kept constant while the split between real batching and
    /// accumulation changes, so tuning for the GPU never alters training dynamics.</summary>
    private const int EffectiveBatchSize = TrainingBatchShapePolicy.DefaultEffectiveBatch;

    /// <summary>
    /// Splits the effective batch between the GPU and gradient accumulation.
    ///
    /// Every method used to run at per_device_train_batch_size=1 with 4 accumulation steps whatever
    /// the hardware, which processes the four samples one at a time. Measured here on an RTX 5080,
    /// same Unsloth kernels, same 30 optimizer steps, same four samples per step: 49.1 s at 1×4
    /// against 18.5 s at 4×1 - **2.65x faster for identical arithmetic**, at 0.93 GB instead of
    /// 0.56 GB of a 16 GB card. Accumulation exists to fit a batch that does not fit; using it when
    /// the batch does fit simply serialises work the GPU could have done at once.
    /// </summary>
    internal static (int MicroBatch, int GradientAccumulation) PlanBatchShape(
        int maxSequenceLength,
        long? availableVramBytesOverride = null)
    {
        long vram = availableVramBytesOverride ?? LargestGpuVideoMemoryBytes();
        return TrainingBatchShapePolicy.Plan(maxSequenceLength, vram);
    }

    private static long LargestGpuVideoMemoryBytes()
    {
        try
        {
            GpuInventoryStatus inventory = new GpuInventoryService().GetStatus();
            return inventory.Adapters
                .Where(adapter => !adapter.IsSoftware)
                .Select(adapter => adapter.DedicatedVideoMemoryBytes)
                .DefaultIfEmpty(0)
                .Max();
        }
        catch { return 0; }
    }

    internal static IReadOnlyList<TrainingRunPlanner.GpuDeviceSpec> DetectAvailableGpus(bool requireNvidia = false)
    {
        try { return ResolveCudaGpuSpecs(new GpuInventoryService().GetStatus(), requireNvidia); }
        catch { return Array.Empty<TrainingRunPlanner.GpuDeviceSpec>(); }
    }

    /// <summary>
    /// Extracts detected accelerator candidates in contiguous 0-based order.
    /// The coarse planner may use non-NVIDIA memory estimates. The launch
    /// recheck must not reinterpret a Radeon ordinal as an observed CUDA GPU.
    /// </summary>
    internal static IReadOnlyList<TrainingRunPlanner.GpuDeviceSpec> ResolveCudaGpuSpecs(
        GpuInventoryStatus? inventory, bool requireNvidia = false)
    {
        if (inventory == null || !inventory.Available || inventory.Adapters.Count == 0)
            return Array.Empty<TrainingRunPlanner.GpuDeviceSpec>();
        List<GpuAdapterStatus> discrete = inventory.Adapters
            .Where(adapter => !adapter.IsSoftware && adapter.DedicatedVideoMemoryBytes > 0)
            .ToList();
        if (discrete.Count == 0) return Array.Empty<TrainingRunPlanner.GpuDeviceSpec>();
        List<GpuAdapterStatus> nvidia = discrete
            .Where(adapter => adapter.VendorId == GpuInventoryService.NvidiaVendorId)
            .ToList();
        List<GpuAdapterStatus> chosen = requireNvidia || nvidia.Count > 0 ? nvidia : discrete;
        var specs = new List<TrainingRunPlanner.GpuDeviceSpec>(chosen.Count);
        for (int i = 0; i < chosen.Count; i++)
        {
            double gib = chosen[i].DedicatedVideoMemoryBytes / (1024.0 * 1024.0 * 1024.0);
            specs.Add(new TrainingRunPlanner.GpuDeviceSpec(i, chosen[i].Name, Math.Round(gib, 2)));
        }
        return specs;
    }

    internal static int[] NormalizeAndValidateGpuDeviceIds(int[]? gpuDeviceIds)
    {
        if (gpuDeviceIds == null || gpuDeviceIds.Length == 0) return Array.Empty<int>();
        var seen = new HashSet<int>();
        var validated = new int[gpuDeviceIds.Length];
        for (int i = 0; i < gpuDeviceIds.Length; i++)
        {
            int id = gpuDeviceIds[i];
            if (id < 0 || id >= 64)
                throw new InvalidDataException($"gpuDeviceIds contains invalid index {id}; indices must be non-negative integers (0-63).");
            if (!seen.Add(id))
                throw new InvalidDataException($"gpuDeviceIds contains duplicate index {id}.");
            validated[i] = id;
        }
        return validated;
    }

    internal static string? BuildCudaVisibleDevices(int[]? gpuDeviceIds)
    {
        int[] validated = NormalizeAndValidateGpuDeviceIds(gpuDeviceIds);
        if (validated.Length == 0) return null;
        return string.Join(",", validated.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)));
    }

    internal static double[] ComputePerGpuMaxMemoryGib(
        IReadOnlyList<TrainingRunPlanner.GpuDeviceSpec> availableGpus,
        int[]? selectedGpuIds)
    {
        if (availableGpus.Count == 0) return Array.Empty<double>();
        IEnumerable<TrainingRunPlanner.GpuDeviceSpec> selected = selectedGpuIds is { Length: > 0 }
            ? selectedGpuIds
                .Select(id => availableGpus.FirstOrDefault(g => g.Index == id))
                .OfType<TrainingRunPlanner.GpuDeviceSpec>()
            : availableGpus;
        return selected
            .Select(g => Math.Max(1.0, Math.Floor(g.VramGib * 0.90)))
            .ToArray();
    }

    internal static bool RequiresCudaWorkerInventory(string? strategy, int[]? requestedDeviceIds) =>
        TrainingMultiGpuStrategy.Normalize(strategy) != TrainingMultiGpuStrategy.Single ||
        requestedDeviceIds is { Length: > 0 };

    internal sealed record LaunchGpuPlan(
        string Strategy, int[] ExplicitDeviceIds, int DeviceCount, int WorldSize,
        long PerGpuVramBytes, double[] MaxMemoryGib);

    /// <summary>
    /// Revalidates current detected ordinals at worker admission. An explicit
    /// choice is never shrunk or replaced by auto selection. This inventory is
    /// an ordinal observation, not a durable physical GPU or CUDA proof.
    /// </summary>
    internal static LaunchGpuPlan PlanLaunchGpus(string? strategy, int[]? requestedDeviceIds,
        IReadOnlyList<TrainingRunPlanner.GpuDeviceSpec> detected, Func<long> singleAutoVramFallback)
    {
        string normalized = TrainingMultiGpuStrategy.Normalize(strategy);
        int[] ids = NormalizeAndValidateGpuDeviceIds(requestedDeviceIds);
        bool multi = normalized != TrainingMultiGpuStrategy.Single;
        if ((!multi && ids.Length > 1) || (multi && ids.Length == 1))
            throw new InvalidDataException("The GPU selection does not match the requested training strategy. Review the plan again.");

        List<TrainingRunPlanner.GpuDeviceSpec> selected;
        if (ids.Length > 0)
        {
            selected = new(ids.Length);
            foreach (int id in ids)
            {
                var observations = detected.Where(g => g.Index == id).Take(2).ToArray();
                if (observations.Length != 1 || !IsUsableGpuObservation(observations[0]))
                    throw new InvalidDataException($"Selected GPU {id} cannot be confirmed. Reconnect it or review the training plan again.");
                selected.Add(observations[0]);
            }
        }
        else
        {
            selected = detected.ToList();
            if (multi && (selected.Count > 64 ||
                selected.Any(g => !IsUsableGpuObservation(g)) ||
                !selected.Select(g => g.Index).SequenceEqual(Enumerable.Range(0, selected.Count))))
                throw new InvalidDataException("The current GPU inventory cannot confirm an ordered multi-GPU selection. Review the training plan again.");
        }

        if (multi && selected.Count < 2)
            throw new InvalidDataException("The requested multi-GPU strategy needs at least two currently detected GPUs. Review the training plan again.");

        long bytes = selected.Count == 0
            ? singleAutoVramFallback()
            : ToGpuVramBytes(selected.Min(g => g.VramGib));
        int worldSize = normalized == TrainingMultiGpuStrategy.DataParallel ? selected.Count : 1;
        double[] memory = normalized == TrainingMultiGpuStrategy.DeviceMapAuto
            ? ComputePerGpuMaxMemoryGib(selected, selectedGpuIds: null)
            : Array.Empty<double>();
        return new(normalized, ids, selected.Count, worldSize, bytes, memory);
    }

    private static bool IsUsableGpuObservation(TrainingRunPlanner.GpuDeviceSpec gpu) =>
        double.IsFinite(gpu.VramGib) && gpu.VramGib > 0;

    private static long ToGpuVramBytes(double gib)
    {
        double bytes = gib * (1024d * 1024 * 1024);
        return bytes >= long.MaxValue ? long.MaxValue : (long)bytes;
    }

    internal static ProcessStartInfo BuildTrainingProcessStartInfo(
        string venvPython,
        string runtimeRoot,
        string trainScriptPath,
        string configPath,
        string multiGpuStrategy,
        int[]? gpuDeviceIds,
        int detectedGpuCount)
    {
        string strategy = TrainingMultiGpuStrategy.Normalize(multiGpuStrategy);
        int[] validatedIds = NormalizeAndValidateGpuDeviceIds(gpuDeviceIds);
        string? cudaVisible = BuildCudaVisibleDevices(validatedIds);

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = runtimeRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        if (cudaVisible != null)
            psi.Environment["CUDA_VISIBLE_DEVICES"] = cudaVisible;

        if (strategy == TrainingMultiGpuStrategy.DataParallel)
        {
            int nproc = validatedIds.Length >= 2 ? validatedIds.Length : detectedGpuCount;
            if (nproc < 2)
                throw new InvalidOperationException(
                    $"Multi-GPU Data Parallel requires at least 2 GPUs, but only {nproc} is configured/detected.");
            string? venvBinDir = Path.GetDirectoryName(venvPython);
            string torchrunName = OperatingSystem.IsWindows() ? "torchrun.exe" : "torchrun";
            string? torchrunPath = string.IsNullOrEmpty(venvBinDir) ? null : Path.Combine(venvBinDir, torchrunName);
            if (!string.IsNullOrEmpty(torchrunPath) && File.Exists(torchrunPath))
            {
                psi.FileName = torchrunPath;
                psi.ArgumentList.Add("--standalone");
                psi.ArgumentList.Add("--nproc_per_node=" + nproc.ToString(System.Globalization.CultureInfo.InvariantCulture));
                psi.ArgumentList.Add(trainScriptPath);
                psi.ArgumentList.Add(configPath);
            }
            else
            {
                psi.FileName = venvPython;
                psi.ArgumentList.Add("-m");
                psi.ArgumentList.Add("torch.distributed.run");
                psi.ArgumentList.Add("--standalone");
                psi.ArgumentList.Add("--nproc_per_node=" + nproc.ToString(System.Globalization.CultureInfo.InvariantCulture));
                psi.ArgumentList.Add(trainScriptPath);
                psi.ArgumentList.Add(configPath);
            }
        }
        else
        {
            psi.FileName = venvPython;
            psi.ArgumentList.Add(trainScriptPath);
            psi.ArgumentList.Add(configPath);
        }

        return psi;
    }

    public Task<TrainingEngineRemovalResult> UninstallEngineAsync(CancellationToken ct)
    {
        string[] busy = _jobs.Values
            .Where(entry => entry.Status.Status is "running" or "queued")
            .Select(entry => entry.Status.Id)
            .ToArray();
        if (busy.Length > 0)
        {
            return Task.FromResult(new TrainingEngineRemovalResult
            {
                Removed = false,
                Detail = "A training job is still running (" + string.Join(", ", busy)
                    + "). Stop it before removing the runtime."
            });
        }

        if (!Directory.Exists(RuntimeRoot))
        {
            return Task.FromResult(new TrainingEngineRemovalResult
            {
                Removed = false,
                Detail = "The managed training runtime is not installed."
            });
        }

        long freedBytes = 0;
        try
        {
            freedBytes = new DirectoryInfo(RuntimeRoot)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(file => file.Length);
        }
        catch (Exception) { /* Size is a courtesy; a failure to measure must not block removal. */ }

        try
        {
            Directory.Delete(RuntimeRoot, recursive: true);
            TrainingRuntimeCatalog.InvalidateCache(RuntimeRoot, VenvRoot);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Task.FromResult(new TrainingEngineRemovalResult
            {
                Removed = false,
                Detail = Truncate("Could not remove the training runtime: " + exception.Message, 600)
            });
        }

        return Task.FromResult(new TrainingEngineRemovalResult
        {
            Removed = true,
            FreedBytes = freedBytes,
            Detail = "Managed training runtime removed. Training can be installed again at any time; "
                + "datasets, adapters and job history are kept."
        });
    }

    public async Task<string> InstallEngineAsync(CancellationToken ct)
    {
        string log = await TrainingRuntimeCatalog.InstallAsync(RuntimeRoot, VenvRoot, ct).ConfigureAwait(false);
        TrainingRuntimeCatalog.InvalidateCache(RuntimeRoot, VenvRoot);
        WriteTrainScript();
        return log;
    }

    public TrainingJobStatus CreateJob(TrainingJobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateBaseModelSource(request.BaseModel);
        if (string.IsNullOrWhiteSpace(request.TrainJsonlPath) || !File.Exists(request.TrainJsonlPath))
            throw new InvalidDataException("trainJsonlPath must point to a real existing JSONL file.");
        if (string.IsNullOrWhiteSpace(request.BaseModel)) throw new InvalidDataException("baseModel is required.");
        string method = NormalizeMethod(request.Method);
        TrainingRuntimeStatus runtimeStatus = TrainingRuntimeJobGate.GetVerifiedStatus(RuntimeRoot, VenvRoot, method);
        return CreateJobCore(request, method, runtimeStatus);
    }

    internal TrainingJobStatus CreateJobWithVerifiedRuntime(TrainingJobRequest request, TrainingRuntimeStatus verifiedStatus)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(verifiedStatus);
        ValidateBaseModelSource(request.BaseModel);
        if (string.IsNullOrWhiteSpace(request.TrainJsonlPath) || !File.Exists(request.TrainJsonlPath))
            throw new InvalidDataException("trainJsonlPath must point to a real existing JSONL file.");
        if (string.IsNullOrWhiteSpace(request.BaseModel)) throw new InvalidDataException("baseModel is required.");
        string method = NormalizeMethod(request.Method);
        TrainingRuntimeJobGate.ValidateStatus(verifiedStatus, method);
        return CreateJobCore(request, method, verifiedStatus);
    }

    private TrainingJobStatus CreateJobCore(TrainingJobRequest request, string method, TrainingRuntimeStatus runtimeStatus)
    {
        ValidateDatasetForMethod(request.TrainJsonlPath, method, request.GrpoRewardMode);
        ValidateRequest(request, method);
        // Training is additive GPU load. Two jobs would fight over the same VRAM (and over what chat or a game
        // needs), so a second job is refused with the reason instead of being queued behind an unknown wait.
        TrainingJobStatus? active = _jobs.Values
            .Select(e => Snapshot(e))
            .FirstOrDefault(j => j.Status is "queued" or "running");
        if (active != null)
            throw new InvalidOperationException(
                "A training job is already " + active.Status + ". Wait for it or cancel it first; PaRuX runs one training job at a time so it never takes VRAM from itself, chat or a game.");

        if (method == TrainingMethod.Kto)
        {
            var batchShape = PlanBatchShape(request.MaxSequenceLength);
            ValidateKtoMicroBatch(batchShape.MicroBatch);
        }
        TrainingJobRequest requestSnapshot = CloneRequest(request);
        string datasetSha256 = TrainingJobDurability.ComputeFileSha256(requestSnapshot.TrainJsonlPath);
        VerifyExpectedDatasetHash(requestSnapshot.ExpectedDatasetSha256, datasetSha256);
        string runtimeFingerprint = TrainingJobDurability.ComputeRuntimeFingerprint(runtimeStatus);
        var status = new TrainingJobStatus
        {
            Id = Guid.NewGuid().ToString("N"),
            TotalSteps = Math.Max(1, requestSnapshot.MaxSteps),
            Method = method,
            Precision = TrainingPrecision.Normalize(requestSnapshot.Precision),
            CreatedUtc = DateTime.UtcNow,
            UpdatedUtc = DateTime.UtcNow
        };
        int maxWallClockMinutes = ResolveWallClockMinutes(ExecutionProfileStore.Current.Get(requestSnapshot.BaseModel).Effective);
        var entry = new Entry(status, maxWallClockMinutes, requestSnapshot, datasetSha256, runtimeFingerprint);

        // Journal creation is part of admission. A job is not made visible or queued unless PaRuX
        // can first persist enough identity to recover it without guessing after a process crash.
        PersistEntry(entry);
        _jobs[status.Id] = entry;
        _ = Task.Run(() => RunAsync(entry, requestSnapshot));
        return Snapshot(entry);
    }

    /// <summary>
    /// Optional owner-reviewed dataset identity. The earlier planner's checksum is
    /// not trusted by itself: it must match the actual bytes on the Core at admission.
    /// Legacy Advanced/CLI requests without this field remain compatible.
    /// </summary>
    internal static void VerifyExpectedDatasetHash(string? expected, string actual)
    {
        if (string.IsNullOrWhiteSpace(expected)) return;
        if (expected.Length != 64 || expected.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("Expected training dataset SHA-256 must be exactly 64 hex characters.");
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                "The training dataset changed after full preflight. Review the dataset again before submitting.");
    }

    internal static void ValidateKtoMicroBatch(int microBatch)
    {
        // TRL 0.24 recommends >=4 physical samples for a reliable KTO KL estimate,
        // plus an effective batch of 16..128. Accumulation cannot make a 1x4
        // physical micro-batch behave like four concurrent KL partners.
        if (microBatch < 4)
            throw new InvalidOperationException(
                "KTO requires at least four physical samples per GPU step for a reliable KL estimate. "
                + "Reduce maximum sequence length or use an accelerator with more free VRAM.");
    }

    internal static int ResolveWallClockMinutes(ModelExecutionProfile? profile) =>
        Math.Clamp(profile?.Budget?.MaxWallClockMinutes ?? 60, 1, 1_440);

    /// <summary>Folder the runner writes its result to: a PEFT adapter, or - for full 16-bit fine-tuning - a
    /// complete model directory. Mirrors the runner script, which cannot share this constant.</summary>
    internal static string ArtifactDirectoryName(string? precision) =>
        string.Equals(precision, TrainingPrecision.Full16Bit, StringComparison.OrdinalIgnoreCase) ? "full-model" : "lora-adapter";

    internal static bool IsFullModelOutput(TrainingJobRequest? request) =>
        request != null && string.Equals(request.Precision, TrainingPrecision.Full16Bit, StringComparison.OrdinalIgnoreCase);

    private void MarkFullModelSaved(Entry entry)
    {
        lock (entry.Gate)
        {
            entry.Status.OutputModelPath = entry.Status.AdapterPath;
            entry.Status.Precision ??= TrainingPrecision.Full16Bit;
            entry.Status.Stage = "Completed - full model saved (not an adapter; export it from the Export step)";
            entry.Status.UpdatedUtc = DateTime.UtcNow;
        }
        TryPersistEntry(entry);
    }

    internal static string NormalizeMethod(string? rawMethod) => TrainingMethod.Normalize(rawMethod);

    internal static void ValidateDpoJsonlShape(string path) =>
        ValidateDatasetForMethod(path, TrainingMethod.Dpo, GrpoRewardMode.ExactReference);

    internal static void ValidateDatasetForMethod(string path, string method, string? rewardMode)
    {
        TrainingDatasetShape.Shape shape = TrainingDatasetShape.Inspect(path);
        if (shape.LinesRead == 0) throw new InvalidDataException(shape.Summary);
        bool supported = TrainingRunPlanner.Supports(shape, method);
        if (!supported)
            throw new InvalidDataException("Dataset is not compatible with " + method + ". " + shape.Summary);
        if (shape.MissingMediaFiles > 0 && method is TrainingMethod.VisionSft or TrainingMethod.TtsSft)
            throw new InvalidDataException(shape.MissingMediaFiles + " referenced media file(s) do not exist.");
        // The shape inspector intentionally samples the first 2,000 lines. That is
        // sufficient for a fast preview, NOT for admitting a new preference trainer:
        // a malformed line after the sample must not waste hours of GPU training.
        if (method == TrainingMethod.Kto)
        {
            int lineNo = 0, valid = 0, desirable = 0, undesirable = 0;
            foreach (string raw in File.ReadLines(path))
            {
                lineNo++;
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (raw.Length > 1_000_000)
                    throw new InvalidDataException("KTO row " + lineNo + " exceeds the 1 MB record limit.");
                JsonDocument document;
                try { document = JsonDocument.Parse(raw); }
                catch (JsonException exception)
                {
                    throw new InvalidDataException("Invalid KTO JSONL at line " + lineNo + ".", exception);
                }
                using (document)
                {
                    JsonElement record = document.RootElement;
                    if (!HasNonEmptyStringProperty(record, "prompt")
                        || !HasNonEmptyStringProperty(record, "completion")
                        || !record.TryGetProperty("label", out JsonElement label)
                        || label.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new InvalidDataException("KTO row " + lineNo
                            + " needs prompt and completion strings and a boolean label (true/false).");
                    valid++;
                    if (label.ValueKind == JsonValueKind.True) desirable++;
                    else undesirable++;
                }
            }
            if (valid < 4 || desirable == 0 || undesirable == 0)
                throw new InvalidDataException("KTO needs at least four records, including both true and false labels.");
        }
        if (method == TrainingMethod.Orpo)
        {
            int lineNo = 0;
            foreach (string raw in File.ReadLines(path))
            {
                lineNo++;
                if (string.IsNullOrWhiteSpace(raw)) continue;
                if (raw.Length > 1_000_000)
                    throw new InvalidDataException("ORPO row " + lineNo + " exceeds the 1 MB record limit.");
                JsonDocument document;
                try { document = JsonDocument.Parse(raw); }
                catch (JsonException exception)
                {
                    throw new InvalidDataException("Invalid ORPO JSONL at line " + lineNo + ".", exception);
                }
                using (document)
                {
                    JsonElement row = document.RootElement;
                    if (!HasNonEmptyStringProperty(row, "prompt")
                        || !HasNonEmptyStringProperty(row, "chosen")
                        || !HasNonEmptyStringProperty(row, "rejected"))
                        throw new InvalidDataException("ORPO row " + lineNo
                            + " requires non-empty prompt, chosen and rejected strings.");
                }
            }
        }
        if (method == TrainingMethod.Grpo)
        {
            string reward = GrpoRewardMode.Normalize(rewardMode);
            if (reward is GrpoRewardMode.ExactReference or GrpoRewardMode.ContainsReference)
            {
                foreach (string raw in File.ReadLines(path).Take(TrainingDatasetShape.SampleLineLimit))
                {
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    using JsonDocument doc = JsonDocument.Parse(raw);
                    if (!HasNonEmptyStringProperty(doc.RootElement, "reference"))
                        throw new InvalidDataException("GRPO reward mode " + reward + " requires a non-empty reference field on every row.");
                }
            }
        }
    }

    private static void ValidateBaseModelSource(string? baseModel)
    {
        if (TrainingPrecisionAdmission.RefuseUnsupportedBaseModel(baseModel) is { } refusal)
            throw new InvalidDataException(refusal.Message);
    }

    internal static void ValidateRequest(TrainingJobRequest request, string method)
    {
        ValidateBaseModelSource(request.BaseModel);
        string precision = TrainingPrecision.Normalize(request.Precision);
        string targets = TrainingTargetPreset.Normalize(request.TargetPreset);
        if (precision == TrainingPrecision.Lora16Bit
            && (request.BaseModel.Contains("4bit", StringComparison.OrdinalIgnoreCase)
                || request.BaseModel.Contains("bnb-4bit", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException(
                "16-bit LoRA needs a true unquantized Hugging Face checkpoint, not a prequantized 4-bit model.");
        // One shared rule set with the preflight planner: full 16-bit only for SFT/CPT, no DoRA on full
        // fine-tuning, embedding fine-tuning only as 16-bit LoRA, DoRA only for text/embedding methods.
        string? admission = TrainingPrecisionAdmission.Refusal(method, precision, request.BaseModel, request.UseDora);
        if (admission != null) throw new InvalidDataException(admission);
        if (precision == TrainingPrecision.Full16Bit && request.PackSequences && method != TrainingMethod.Sft
            && method != TrainingMethod.ContinuedPretraining)
            throw new InvalidDataException("Sequence packing requires text SFT or continued pretraining.");
        if (precision == TrainingPrecision.Lora16Bit
            && (method is TrainingMethod.VisionSft or TrainingMethod.TtsSft))
            throw new InvalidDataException(
                "16-bit LoRA is not validated for Vision/TTS. Use 4-bit QLoRA or a supported text method.");
        if (targets != TrainingTargetPreset.Attention
            && (method is TrainingMethod.VisionSft or TrainingMethod.TtsSft))
            throw new InvalidDataException("Vision/TTS trainers use fixed LoRA targets; select attention.");
        if (request.PackSequences && method != TrainingMethod.Sft && method != TrainingMethod.ContinuedPretraining)
            throw new InvalidDataException("Sequence packing is currently available only for text SFT and continued pretraining.");
        if (request.LoraRank is < 1 or > 256) throw new InvalidDataException("loraRank must be between 1 and 256.");
        if (request.MaxSteps is < 1 or > 1_000_000) throw new InvalidDataException("maxSteps must be between 1 and 1,000,000.");
        if (request.LearningRate is <= 0 or > 0.01 || double.IsNaN(request.LearningRate) || double.IsInfinity(request.LearningRate))
            throw new InvalidDataException("learningRate must be finite, > 0 and <= 0.01.");
        if (request.MaxSequenceLength is < 128 or > 1_048_576)
            throw new InvalidDataException("maxSequenceLength must be between 128 and 1,048,576.");
        if ((method is TrainingMethod.Dpo or TrainingMethod.Orpo or TrainingMethod.Kto) && request.DpoBeta is <= 0 or > 10)
            throw new InvalidDataException("Preference beta must be > 0 and <= 10.");
        if (method != TrainingMethod.Grpo
            && GrpoImportanceSampling.Normalize(request.GrpoImportanceSampling) != GrpoImportanceSampling.Token)
            throw new InvalidDataException("GSPO (sequence importance sampling) applies to GRPO only.");
        if (method == TrainingMethod.Grpo)
        {
            _ = GrpoRewardMode.Normalize(request.GrpoRewardMode);
            _ = GrpoImportanceSampling.Normalize(request.GrpoImportanceSampling);
            if (request.GrpoGenerations is < 2 or > 16) throw new InvalidDataException("grpoGenerations must be between 2 and 16.");
        }
        ValidateFieldName(request.TextField, "textField");
        ValidateFieldName(request.ImageField, "imageField");
        ValidateFieldName(request.AudioField, "audioField");
        string multiGpuStrategy = TrainingMultiGpuStrategy.Normalize(request.MultiGpuStrategy);
        int[] gpuIds = NormalizeAndValidateGpuDeviceIds(request.GpuDeviceIds);
        if (multiGpuStrategy == TrainingMultiGpuStrategy.Single && gpuIds.Length > 1)
            throw new InvalidDataException("Single-GPU strategy accepts at most one GPU device ID. Choose device-map-auto or data-parallel for multiple GPUs.");
        if (multiGpuStrategy != TrainingMultiGpuStrategy.Single && gpuIds.Length == 1)
            throw new InvalidDataException("Multi-GPU strategy requires at least two GPU device IDs (or leave empty to use all detected GPUs).");
        if (multiGpuStrategy == TrainingMultiGpuStrategy.DeviceMapAuto
            && method is TrainingMethod.TtsSft or TrainingMethod.EmbeddingFt)
            throw new InvalidDataException("Auto model splitting (device-map-auto) is supported for text and vision LLM methods only.");
        if (multiGpuStrategy == TrainingMultiGpuStrategy.DataParallel
            && method == TrainingMethod.EmbeddingFt)
            throw new InvalidDataException("Distributed Data Parallel (torchrun) is not supported for embedding fine-tuning.");
        if (method == TrainingMethod.TtsSft
            && !request.BaseModel.Contains("speecht5", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The current PaRuX TTS training adapter supports SpeechT5-family base models. Other TTS families are not silently routed through an incompatible trainer.");
    }

    private static void ValidateFieldName(string? value, string name)
    {
        string field = value ?? string.Empty;
        if (field.Length is < 1 or > 80 || field.Any(ch => !(char.IsLetterOrDigit(ch) || ch is '_' or '-')))
            throw new InvalidDataException(name + " must be a simple JSON property name (letters, digits, _ or -, max 80)." );
    }

    private static bool HasNonEmptyStringProperty(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object
        && obj.TryGetProperty(name, out JsonElement value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString());

    public IReadOnlyList<TrainingJobStatus> List() => _jobs.Values.Select(Snapshot).OrderByDescending(s => s.CreatedUtc).ToList();
    public TrainingJobStatus? Get(string id) => _jobs.TryGetValue(id, out Entry? entry) ? Snapshot(entry) : null;

    public bool Cancel(string id)
    {
        if (!_jobs.TryGetValue(id, out Entry? entry)) return false;
        if (!TryCancelActiveTraining(entry.Gate, entry.Status, ref entry.Process, out Process? started)) return false;
        // A concurrent exit/disposal is harmless: the exact process was already stopped.
        try { started?.Kill(entireProcessTree: true); } catch { }
        TryPersistEntry(entry);
        return true;
    }

    private void RecoverPersistedJobs()
    {
        IReadOnlyList<TrainingJobDurability.LoadResult> persisted;
        try { persisted = TrainingJobDurability.LoadAll(RuntimeRoot); }
        catch { return; }

        foreach (TrainingJobDurability.LoadResult loaded in persisted)
        {
            if (loaded.Value == null)
            {
                var broken = new TrainingJobStatus
                {
                    Id = loaded.Id,
                    Status = "failed",
                    Stage = "Recovery failed",
                    Error = "Training journal could not be loaded: " + loaded.Error,
                    CreatedUtc = DateTime.UtcNow,
                    UpdatedUtc = DateTime.UtcNow
                };
                _jobs.TryAdd(loaded.Id, new Entry(broken, 1));
                continue;
            }

            TrainingJobDurability.Journal journal = loaded.Value;
            journal.Status.History ??= new List<TrainingMetricSample>();
            var entry = new Entry(
                journal.Status,
                journal.MaxWallClockMinutes,
                journal.Request,
                journal.DatasetSha256,
                journal.RuntimeFingerprint);
            if (!_jobs.TryAdd(journal.Status.Id, entry) || IsTerminal(journal.Status.Status)) continue;

            lock (entry.Gate)
            {
                if (IsTerminal(entry.Status.Status)) continue;
                entry.Status.Status = "queued";
                entry.Status.Stage = "Recovery pending";
                entry.Status.Error = null;
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            TryPersistEntry(entry);
            _ = Task.Run(() => RecoverAsync(entry));
        }
    }

    private async Task RecoverAsync(Entry entry)
    {
        if (entry.Request == null) return;
        while (_runtime.GamingMode)
        {
            lock (entry.Gate)
            {
                if (entry.Status.Status != "queued" || entry.RunClaimed) return;
                entry.Status.Status = "queued";
                entry.Status.Stage = "Recovery deferred by Gaming Mode";
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            TryPersistEntry(entry);
            await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }

        lock (entry.Gate)
        {
            if (entry.Status.Status != "queued" || entry.RunClaimed) return;
        }

        try
        {
            string outputDir = TrainingJobDurability.OutputDirectory(RuntimeRoot, entry.Status.Id);
            string adapterPath = Path.Combine(outputDir, ArtifactDirectoryName(entry.Request.Precision));
            string completionMarker = Path.Combine(outputDir, "parux-training-complete");
            if (File.Exists(completionMarker) && Directory.Exists(adapterPath))
            {
                lock (entry.Gate)
                {
                    if (entry.Status.Status != "queued" || entry.RunClaimed) return;
                    entry.Status.Status = "completed";
                    entry.Status.Stage = "Completed before Core restart";
                    entry.Status.AdapterPath = adapterPath;
                    entry.Status.Error = null;
                    entry.Status.UpdatedUtc = DateTime.UtcNow;
                }
                TryPersistEntry(entry);
                if (IsFullModelOutput(entry.Request)) { MarkFullModelSaved(entry); return; }
                try { _adapters.RegisterFromTrainingJob(Snapshot(entry), entry.Request); }
                catch (Exception ex)
                {
                    lock (entry.Gate)
                    {
                        entry.Status.Stage = "Completed before Core restart, but the adapter was not registered";
                        entry.Status.Error = "Adapter exists at " + entry.Status.AdapterPath + " but registration failed: " + ex.Message;
                        entry.Status.UpdatedUtc = DateTime.UtcNow;
                    }
                    TryPersistEntry(entry);
                }
                return;
            }

            VerifyRecoveryIdentity(entry);
            string? checkpoint = TrainingJobDurability.FindLatestCompleteCheckpoint(outputDir);
            if (checkpoint == null)
                throw new InvalidDataException(
                    "The interrupted training job has no complete Trainer checkpoint. PaRuX will not silently restart it from step zero.");

            if (!TryQueueTrainingRecovery(entry.Gate, entry.Status, ref entry.RunClaimed, "Resuming from " + Path.GetFileName(checkpoint)))
                return;
            TryPersistEntry(entry);
            await RunAsync(entry, entry.Request, checkpoint).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            lock (entry.Gate)
            {
                if (entry.Status.Status != "queued" || entry.RunClaimed) return;
                entry.Status.Status = "failed";
                entry.Status.Stage = "Recovery failed";
                entry.Status.Error = ex.Message;
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            TryPersistEntry(entry);
        }
    }

    private async Task RunAsync(Entry entry, TrainingJobRequest request, string? resumeCheckpoint = null)
    {
        if (!TryClaimTrainingRun(entry.Gate, entry.Status, ref entry.RunClaimed)) return;
        try { await RunClaimedTrainingAsync(entry, request, resumeCheckpoint).ConfigureAwait(false); }
        catch (Exception ex)
        {
            // Only the executor holding the claim may settle unexpected preparation
            // errors. A late duplicate recovery cannot overwrite this run's state.
            lock (entry.Gate)
            {
                if (IsTerminal(entry.Status.Status)) return;
                entry.Status.Status = "failed";
                entry.Status.Stage = resumeCheckpoint == null ? "Training preparation failed" : "Recovery failed";
                entry.Status.Error = ex.Message;
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            TryPersistEntry(entry);
        }
    }

    private async Task RunClaimedTrainingAsync(Entry entry, TrainingJobRequest request, string? resumeCheckpoint)
    {
        WriteTrainScript();
        string configPath = Path.Combine(RuntimeRoot, "run-config-" + entry.Status.Id + ".json");
        string outputDir = TrainingJobDurability.OutputDirectory(RuntimeRoot, entry.Status.Id);
        Directory.CreateDirectory(outputDir);

        try
        {
            VerifyRecoveryIdentity(entry);
        }
        catch (Exception ex)
        {
            lock (entry.Gate)
            {
                if (IsTerminal(entry.Status.Status)) return;
                entry.Status.Status = "failed";
                entry.Status.Stage = resumeCheckpoint == null ? "Training identity changed before start" : "Recovery identity mismatch";
                entry.Status.Error = ex.Message;
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            TryPersistEntry(entry);
            return;
        }

        try
        {
            ModelExecutionProfile executionProfile = ExecutionProfileStore.Current.Get(request.BaseModel).Effective;
            ExecutionResourceDecision admission = await ExecutionResourceGuard.CheckCurrentAsync(
                executionProfile,
                enforceCurrentVram: true,
                _runtime.GamingCancellationToken).ConfigureAwait(false);
            if (!admission.Allowed)
            {
                lock (entry.Gate)
                {
                    if (IsTerminal(entry.Status.Status)) return;
                    entry.Status.Status = "failed";
                    entry.Status.Stage = "Blocked by execution profile resource guard";
                    entry.Status.Error = admission.Message;
                    entry.Status.UpdatedUtc = DateTime.UtcNow;
                }
                TryPersistEntry(entry);
                return;
            }
        }
        catch (OperationCanceledException) when (_runtime.GamingCancellationToken.IsCancellationRequested)
        {
            lock (entry.Gate)
            {
                if (IsTerminal(entry.Status.Status)) return;
                entry.Status.Status = "cancelled";
                entry.Status.Stage = "Cancelled by Gaming Mode";
                entry.Status.Error = null;
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            TryPersistEntry(entry);
            return;
        }
        catch (Exception ex)
        {
            lock (entry.Gate)
            {
                if (IsTerminal(entry.Status.Status)) return;
                entry.Status.Status = "failed";
                entry.Status.Stage = "Execution Profile resource admission failed";
                entry.Status.Error = ex.Message;
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            TryPersistEntry(entry);
            return;
        }

        lock (entry.Gate)
        {
            if (IsTerminal(entry.Status.Status)) return;
        }
        LaunchGpuPlan gpuPlan;
        try
        {
            bool requiresCudaInventory = RequiresCudaWorkerInventory(request.MultiGpuStrategy, request.GpuDeviceIds);
            gpuPlan = PlanLaunchGpus(request.MultiGpuStrategy, request.GpuDeviceIds,
                DetectAvailableGpus(requireNvidia: requiresCudaInventory), LargestGpuVideoMemoryBytes);
        }
        catch (InvalidDataException ex)
        {
            lock (entry.Gate)
            {
                if (!IsTerminal(entry.Status.Status))
                {
                    entry.Status.Status = "failed";
                    entry.Status.Stage = "Training GPU admission failed";
                    entry.Status.Error = ex.Message;
                    entry.Status.UpdatedUtc = DateTime.UtcNow;
                }
            }
            TryPersistEntry(entry);
            return;
        }

        (int microBatch, int gradientAccumulation, _) =
            TrainingBatchShapePolicy.PlanMultiGpu(request.MaxSequenceLength, gpuPlan.PerGpuVramBytes, gpuPlan.WorldSize);
        // KTO's loss estimates a KL term over contemporaneous physical samples;
        // its effective batch is deliberately raised from 4 to 16 without
        // changing the native per-device batch or other training objectives.
        if (entry.Status.Method == TrainingMethod.Kto)
            gradientAccumulation = Math.Max(4, gradientAccumulation);
        // Available free VRAM may have changed since job admission. If the second
        // check fails, persist a terminal status instead of letting the fire-and-
        // forget worker throw and leaving the job permanently "queued".
        if (entry.Status.Method == TrainingMethod.Kto)
        {
            try { ValidateKtoMicroBatch(microBatch); }
            catch (InvalidOperationException ex)
            {
                lock (entry.Gate)
                {
                    if (IsTerminal(entry.Status.Status)) return;
                    entry.Status.Status = "failed";
                    entry.Status.Stage = "KTO physical batch resource admission failed";
                    entry.Status.Error = ex.Message;
                    entry.Status.UpdatedUtc = DateTime.UtcNow;
                }
                TryPersistEntry(entry);
                return;
            }
        }

        var workerThresholds = TrainingBatchShapePolicy.VisibleVramBatchThresholds(request.MaxSequenceLength);
        var workerBatchBudget = RequiresCudaWorkerInventory(gpuPlan.Strategy, gpuPlan.ExplicitDeviceIds)
            ? new
            {
                version = 1,
                one_bytes = workerThresholds.One,
                two_bytes = workerThresholds.Two,
                four_bytes = workerThresholds.Four
            }
            : null;
        string? allocatorObservation = gpuPlan.Strategy == "single" ? Guid.NewGuid().ToString("N") : null;
        var config = new
        {
            train_jsonl = Path.GetFullPath(request.TrainJsonlPath),
            dataset_dir = Path.GetDirectoryName(Path.GetFullPath(request.TrainJsonlPath)),
            base_model = request.BaseModel.Trim(),
            batch_size = microBatch,
            gradient_accumulation_steps = gradientAccumulation,
            lora_rank = request.LoraRank,
            max_steps = request.MaxSteps,
            learning_rate = request.LearningRate,
            output_dir = outputDir,
            method = entry.Status.Method,
            dpo_beta = request.DpoBeta,
            max_seq_length = request.MaxSequenceLength,
            precision = TrainingPrecision.Normalize(request.Precision),
            target_preset = TrainingTargetPreset.Normalize(request.TargetPreset),
            pack_sequences = request.PackSequences,
            use_dora = request.UseDora,
            gradient_checkpointing = request.GradientCheckpointing,
            grpo_reward_mode = GrpoRewardMode.Normalize(request.GrpoRewardMode),
            grpo_generations = request.GrpoGenerations,
            grpo_importance_sampling = GrpoImportanceSampling.Normalize(request.GrpoImportanceSampling),
            text_field = request.TextField,
            image_field = request.ImageField,
            audio_field = request.AudioField,
            multi_gpu_strategy = gpuPlan.Strategy,
            gpu_device_ids = gpuPlan.ExplicitDeviceIds,
            gpu_expected_count = gpuPlan.DeviceCount,
            cuda_batch_budget = workerBatchBudget,
            allocator_observation = allocatorObservation,
            checkpoint_steps = Math.Clamp(Math.Min(request.MaxSteps, 50), 1, 50),
            resume_checkpoint = resumeCheckpoint
        };
        await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(config)).ConfigureAwait(false);
        ProcessStartInfo psi = BuildTrainingProcessStartInfo(
            VenvPython, RuntimeRoot, TrainScriptPath, configPath,
            gpuPlan.Strategy, gpuPlan.ExplicitDeviceIds, gpuPlan.DeviceCount);
        using var process = new Process { StartInfo = psi, EnableRaisingEvents = true };
        using var budgetCts = new CancellationTokenSource(TimeSpan.FromMinutes(entry.MaxWallClockMinutes));
        using var executionLink = CancellationTokenSource.CreateLinkedTokenSource(_runtime.GamingCancellationToken, budgetCts.Token);

        try
        {
            if (!TryStartActiveTraining(entry.Gate, entry.Status, executionLink.Token,
                () =>
                {
                    if (!process.Start()) throw new InvalidOperationException("The training process did not start.");
                    entry.Process = process;
                    entry.WorkerProgressAtLaunch = entry.Status.CurrentStep;
                    entry.WorkerGpuBatchRefusal = null;
                    entry.WorkerGpuBatchRefusalAmbiguous = false;
                },
                resumeCheckpoint == null
                    ? "Starting " + entry.Status.Method
                    : "Resuming " + entry.Status.Method + " from " + Path.GetFileName(resumeCheckpoint)))
                return;
            // Register against an already started process. A Gaming/timeout cancellation
            // that happened during Start invokes the callback immediately on registration.
            using var stop = executionLink.Token.Register(() => { try { process.Kill(entireProcessTree: true); } catch { } });
            TryPersistEntry(entry);
            Task stdoutTask = PumpAsync(process.StandardOutput, entry, allocatorObservation);
            Task stderrTask = PumpAsync(process.StandardError, entry);
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            bool justCompleted = false;
            lock (entry.Gate)
            {
                if (IsTerminal(entry.Status.Status)) { }
                else if (_runtime.GamingCancellationToken.IsCancellationRequested)
                {
                    entry.Status.Status = "cancelled";
                    entry.Status.Stage = "Cancelled by Gaming Mode";
                    entry.Status.Error = null;
                }
                else if (budgetCts.IsCancellationRequested)
                {
                    entry.Status.Status = "cancelled";
                    entry.Status.Stage = "Stopped by execution profile budget";
                    entry.Status.Error = $"Training exceeded the active execution profile wall-clock budget of {entry.MaxWallClockMinutes} minute(s).";
                }
                else if (process.ExitCode == 0)
                {
                    string adapterPath = Path.Combine(outputDir, ArtifactDirectoryName(request.Precision));
                    string completionMarker = Path.Combine(outputDir, "parux-training-complete");
                    if (Directory.Exists(adapterPath) && File.Exists(completionMarker))
                    {
                        entry.Status.Status = "completed";
                        entry.Status.Stage = "Completed";
                        entry.Status.AdapterPath = adapterPath;
                        justCompleted = true;
                    }
                    else
                    {
                        entry.Status.Status = "failed";
                        entry.Status.Stage = "Failed";
                        entry.Status.Error = "Training reported success but did not produce both the adapter and durable completion marker.";
                    }
                }
                else
                {
                    entry.Status.Status = "failed";
                    entry.Status.Stage = "Failed";
                    if (entry.Status.CurrentStep == entry.WorkerProgressAtLaunch && !entry.WorkerGpuBatchRefusalAmbiguous
                        && entry.WorkerGpuBatchRefusal is { } refusal)
                    {
                        entry.Status.Stage = "Training GPU batch admission failed";
                        entry.Status.Error = refusal;
                    }
                    else
                    {
                        string baseError = "Training process exited with code " + process.ExitCode + ".";
                        string? tail = entry.RecentOutput.Tail();
                        entry.Status.Error ??= tail == null ? baseError : baseError + "\nLast output:\n" + tail;
                    }
                }
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            TryPersistEntry(entry);

            if (justCompleted && IsFullModelOutput(request)) MarkFullModelSaved(entry);
            else if (justCompleted)
            {
                try { _adapters.RegisterFromTrainingJob(Snapshot(entry), request); }
                catch (Exception ex)
                {
                    lock (entry.Gate)
                    {
                        entry.Status.Stage = "Completed, but the adapter was not registered";
                        entry.Status.Error = "Adapter exists at " + entry.Status.AdapterPath + " but registration failed: " + ex.Message;
                        entry.Status.UpdatedUtc = DateTime.UtcNow;
                    }
                    TryPersistEntry(entry);
                }
            }
        }
        catch (Exception ex)
        {
            lock (entry.Gate)
            {
                if (IsTerminal(entry.Status.Status)) return;
                if (_runtime.GamingCancellationToken.IsCancellationRequested)
                {
                    entry.Status.Status = "cancelled";
                    entry.Status.Stage = "Cancelled by Gaming Mode";
                    entry.Status.Error = null;
                }
                else if (budgetCts.IsCancellationRequested)
                {
                    entry.Status.Status = "cancelled";
                    entry.Status.Stage = "Stopped by execution profile budget";
                    entry.Status.Error = $"Training exceeded the active execution profile wall-clock budget of {entry.MaxWallClockMinutes} minute(s).";
                }
                else if (!IsTerminal(entry.Status.Status))
                {
                    entry.Status.Status = "failed";
                    entry.Status.Stage = "Failed";
                    entry.Status.Error = ex.Message;
                }
                entry.Status.UpdatedUtc = DateTime.UtcNow;
            }
            TryPersistEntry(entry);
        }
        finally
        {
            ClearExactTrainingProcess(entry.Gate, ref entry.Process, process);
            try { File.Delete(configPath); } catch { }
        }
    }

    internal static bool TryClaimTrainingRun(object gate, TrainingJobStatus status, ref bool runClaimed)
    {
        lock (gate)
        {
            if (status.Status != "queued" || runClaimed) return false;
            runClaimed = true; // this exact entry has one executor through its lifetime
            return true;
        }
    }

    internal static bool TryQueueTrainingRecovery(object gate, TrainingJobStatus status, ref bool runClaimed, string stage)
    {
        lock (gate)
        {
            if (status.Status != "queued" || runClaimed) return false;
            status.Status = "queued";
            status.Stage = stage;
            status.Error = null;
            status.UpdatedUtc = DateTime.UtcNow;
            return true;
        }
    }

    internal static bool TryCancelActiveTraining<T>(object gate, TrainingJobStatus status,
        ref T? process, out T? started) where T : class
    {
        lock (gate)
        {
            started = null;
            if (IsTerminal(status.Status)) return false;
            status.Status = "cancelled";
            status.Stage = "Cancelled";
            status.UpdatedUtc = DateTime.UtcNow;
            started = process;
            return true;
        }
    }

    internal static bool ClearExactTrainingProcess<T>(object gate, ref T? current, T expected) where T : class
    {
        lock (gate)
        {
            if (!ReferenceEquals(current, expected)) return false;
            current = null;
            return true;
        }
    }

    internal static bool TryStartActiveTraining(object gate, TrainingJobStatus status, CancellationToken execution,
        Action startAndPublish, string stage)
    {
        lock (gate)
        {
            // The existing owner Cancel also takes this exact lock. It either
            // wins before dispatch, or can see the already started process.
            if (status.Status != "queued") return false;
            execution.ThrowIfCancellationRequested();
            startAndPublish();
            status.Status = "running";
            status.Stage = stage;
            status.UpdatedUtc = DateTime.UtcNow;
            return true;
        }
    }

    internal static string? ReadWorkerGpuBatchRefusal(string line) => line switch
    {
        "[PaRuX GPU batch refusal] policy_unverified" or "[PaRuX GPU batch refusal] plan_invalid" =>
            "The worker could not verify the admitted training batch policy. Review the training plan before retrying.",
        "[PaRuX GPU batch refusal] cuda_unverified" =>
            "The worker could not verify its visible CUDA device count or capacity. Review the selected devices.",
        "[PaRuX GPU batch refusal] below_minimum" =>
            "The worker reported CUDA capacity below the one-sample batch estimate. Review the selected devices or sequence length.",
        "[PaRuX GPU batch refusal] kto_physical_batch" =>
            "The visible CUDA capacity did not satisfy the KTO four-sample physical batch estimate. Review the selected devices or sequence length.",
        "[PaRuX GPU batch refusal] resume_shape_changed" =>
            "The worker would need a different batch shape. The checkpoint was not loaded. Review recovery before resuming.",
        "[PaRuX GPU batch refusal] ddp_common_shape_unavailable" =>
            "A worker could not retain the admitted common data-parallel batch. Review the selected devices or sequence length.",
        _ => null
    };

    private async Task PumpAsync(StreamReader reader, Entry entry, string? allocatorObservation = null)
    {
        int lastAllocatorStep;
        lock (entry.Gate)
            lastAllocatorStep = entry.Status.History.LastOrDefault(s => s.WorkerCudaAllocationStep.HasValue)
                ?.WorkerCudaAllocationStep ?? 0;
        (int Step, double Mib, double Loss)? pendingAllocation = null;
        bool seenAllocationLine = false;
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (line.StartsWith(WorkerAllocationPrefix, StringComparison.Ordinal))
            {
                pendingAllocation = seenAllocationLine ? null : ReadWorkerAllocation(line, allocatorObservation);
                seenAllocationLine = true;
                continue; // This internal receipt never enters user-facing output or retained history.
            }
            var allocation = pendingAllocation;
            pendingAllocation = null;
            seenAllocationLine = false;
            if (!string.IsNullOrWhiteSpace(line)) entry.RecentOutput.Record(line);
            if (ReadWorkerGpuBatchRefusal(line) is { } refusal)
            {
                lock (entry.Gate)
                {
                    if (!IsTerminal(entry.Status.Status) && entry.Status.CurrentStep == entry.WorkerProgressAtLaunch)
                    {
                        if (entry.WorkerGpuBatchRefusal is { } observed && observed != refusal)
                            entry.WorkerGpuBatchRefusalAmbiguous = true;
                        entry.WorkerGpuBatchRefusal = refusal;
                    }
                }
                continue;
            }
            TrainingMetricsParser.Sample sample = TrainingMetricsParser.Parse(line);
            if (sample.HasAnything)
            {
                double? allocatorMib = null;
                int? allocatorStep = null;
                if (allocation is { } candidate && candidate.Step > lastAllocatorStep
                    && candidate.Step <= entry.Status.TotalSteps && sample.Loss == candidate.Loss)
                {
                    allocatorMib = candidate.Mib;
                    allocatorStep = candidate.Step;
                    lastAllocatorStep = candidate.Step;
                }
                lock (entry.Gate)
                {
                    if (!IsTerminal(entry.Status.Status))
                        ApplyMetricSample(entry.Status, sample, null, allocatorMib, allocatorStep);
                }
                continue;
            }
            Match stepMatch = StepProgress.Match(line);
            if (stepMatch.Success && int.TryParse(stepMatch.Groups["step"].Value, out int step))
            {
                lock (entry.Gate)
                {
                    if (IsTerminal(entry.Status.Status)) continue;
                    entry.Status.CurrentStep = Math.Max(entry.Status.CurrentStep, step);
                    entry.Status.UpdatedUtc = DateTime.UtcNow;
                }
            }
        }
    }

    internal static void RecordOutputLine(
        TrainingJobStatus status,
        string line,
        (double? GpuUtilPercent, double? VramMib)? resources = null)
    {
        ArgumentNullException.ThrowIfNull(status);
        TrainingMetricsParser.Sample sample = TrainingMetricsParser.Parse(line);
        if (sample.HasAnything)
        {
            ApplyMetricSample(status, sample, resources);
            return;
        }
        Match stepMatch = StepProgress.Match(line);
        if (stepMatch.Success && int.TryParse(stepMatch.Groups["step"].Value, out int step))
        {
            status.CurrentStep = Math.Max(status.CurrentStep, step);
            status.UpdatedUtc = DateTime.UtcNow;
        }
    }

    private static void ApplyMetricSample(
        TrainingJobStatus status,
        TrainingMetricsParser.Sample sample,
        (double? GpuUtilPercent, double? VramMib)? resources,
        double? allocatorMib = null, int? allocatorStep = null)
    {
        if (sample.Loss.HasValue) status.LastLoss = sample.Loss.Value;
        if (sample.GradientNorm.HasValue) status.LastGradientNorm = sample.GradientNorm.Value;
        if (sample.LearningRate.HasValue) status.LastLearningRate = sample.LearningRate.Value;
        if (sample.Epoch.HasValue) status.LastEpoch = sample.Epoch.Value;
        AppendHistory(status, sample, resources, allocatorMib, allocatorStep);
        status.Stage = "Training";
        status.UpdatedUtc = DateTime.UtcNow;
    }

    internal const int MaximumHistorySamples = 500;

    private const string WorkerAllocationPrefix = "[PaRuX CUDA allocation] ";

    internal static (int Step, double Mib, double Loss)? ReadWorkerAllocation(string line, string? observation)
    {
        if (observation is null || line.Length > 160 || !line.StartsWith(WorkerAllocationPrefix, StringComparison.Ordinal))
            return null;
        string[] fields = line[WorkerAllocationPrefix.Length..].Split(' ');
        const System.Globalization.NumberStyles Integer = System.Globalization.NumberStyles.None;
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        if (fields.Length != 4 || !string.Equals(fields[0], observation, StringComparison.Ordinal)
            || !int.TryParse(fields[1], Integer, culture, out int step) || step < 1
            || !long.TryParse(fields[2], Integer, culture, out long bytes)
            || !double.TryParse(fields[3], System.Globalization.NumberStyles.Float, culture, out double loss)
            || !double.IsFinite(loss))
            return null;
        return (step, bytes / (1024d * 1024d), loss);
    }

    /// <summary>History for a run: the retained per-run file when present, else the live job.</summary>
    internal TrainingRunHistoryStore.LoadResult GetHistory(string id)
    {
        if (id?.Length != 32 || id.Any(ch => !char.IsAsciiHexDigit(ch))) return new(null, "invalid id");
        if (_jobs.TryGetValue(id, out Entry? entry) && !IsTerminal(entry.Status.Status))
        {
            TrainingJobStatus live = Snapshot(entry);
            return new(new TrainingRunHistoryStore.RunHistory
            {
                JobId = live.Id, Method = live.Method, Status = live.Status, CreatedUtc = live.CreatedUtc,
                SavedUtc = DateTime.UtcNow, TotalSteps = live.TotalSteps, OriginalSampleCount = live.History.Count,
                Samples = TrainingRunHistoryStore.Bound(live.History)
            }, null);
        }
        TrainingRunHistoryStore.LoadResult stored = TrainingRunHistoryStore.Load(RuntimeRoot, id);
        if (stored.Value != null || stored.Error != null) return stored;
        TrainingJobStatus? job = Get(id);
        return job == null ? new(null, null) : new(new TrainingRunHistoryStore.RunHistory
        {
            JobId = job.Id, Method = job.Method, Status = job.Status, CreatedUtc = job.CreatedUtc,
            SavedUtc = DateTime.UtcNow, TotalSteps = job.TotalSteps, OriginalSampleCount = job.History.Count,
            Samples = TrainingRunHistoryStore.Bound(job.History)
        }, null);
    }

    internal static void AppendHistory(TrainingJobStatus status, TrainingMetricsParser.Sample sample,
        (double? GpuUtilPercent, double? VramMib)? resources = null,
        double? allocatorMib = null, int? allocatorStep = null)
    {
        if (!sample.Loss.HasValue) return;
        int step = status.History.Count > 0 ? status.History[^1].Step + 1 : 1;
        status.History.Add(new TrainingMetricSample
        {
            Step = step,
            Loss = sample.Loss,
            GradientNorm = sample.GradientNorm,
            LearningRate = sample.LearningRate,
            Epoch = sample.Epoch,
            TokensPerSecond = sample.TokensPerSecond,
            GpuUtilPercent = resources?.GpuUtilPercent,
            VramMib = resources?.VramMib,
            WorkerCudaAllocatedMib = allocatorMib,
            WorkerCudaAllocationStep = allocatorStep
        });
        status.CurrentStep = Math.Max(status.CurrentStep, step);
        if (status.History.Count <= MaximumHistorySamples) return;
        var thinned = new List<TrainingMetricSample>(status.History.Count / 2 + 1);
        for (int index = 0; index < status.History.Count; index += 2) thinned.Add(status.History[index]);
        status.History = thinned;
    }

    internal static double? TryParseLoss(string logLine) => TrainingMetricsParser.Parse(logLine).Loss;

    private void VerifyRecoveryIdentity(Entry entry)
    {
        if (entry.Request == null || string.IsNullOrWhiteSpace(entry.DatasetSha256)
            || string.IsNullOrWhiteSpace(entry.RuntimeFingerprint))
            throw new InvalidDataException("Training job has no durable recovery identity.");
        ValidateBaseModelSource(entry.Request.BaseModel);
        if (!File.Exists(entry.Request.TrainJsonlPath))
            throw new InvalidDataException("Training dataset no longer exists at its recorded path.");

        string currentDataset = TrainingJobDurability.ComputeFileSha256(entry.Request.TrainJsonlPath);
        if (!string.Equals(currentDataset, entry.DatasetSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Training dataset changed after the job was admitted; recovery is refused.");

        TrainingRuntimeStatus currentRuntime = TrainingRuntimeJobGate.GetVerifiedStatus(
            RuntimeRoot, VenvRoot, entry.Status.Method);
        string currentFingerprint = TrainingJobDurability.ComputeRuntimeFingerprint(currentRuntime);
        if (!string.Equals(currentFingerprint, entry.RuntimeFingerprint, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Training runtime identity changed after the job was admitted; recovery is refused.");
    }

    private static TrainingJobRequest CloneRequest(TrainingJobRequest request) =>
        JsonSerializer.Deserialize<TrainingJobRequest>(JsonSerializer.Serialize(request))
        ?? throw new InvalidDataException("Training request could not be snapshotted for durable recovery.");

    private static bool IsTerminal(string? status) =>
        status is "completed" or "failed" or "cancelled";

    private static void PersistEntry(Entry entry)
    {
        if (entry.Request == null || string.IsNullOrWhiteSpace(entry.DatasetSha256)
            || string.IsNullOrWhiteSpace(entry.RuntimeFingerprint))
            throw new InvalidDataException("Training job has no durable recovery identity.");
        TrainingJobDurability.Save(RuntimeRoot, new TrainingJobDurability.Journal
        {
            Request = entry.Request,
            Status = Snapshot(entry),
            MaxWallClockMinutes = entry.MaxWallClockMinutes,
            DatasetSha256 = entry.DatasetSha256,
            RuntimeFingerprint = entry.RuntimeFingerprint
        });
    }

    private static void TryPersistEntry(Entry entry)
    {
        // Serialize snapshot + durable update for this job alone. Without this,
        // an older queued snapshot can be written after the owner's cancellation.
        // Callers release Gate before entering this separate persistence lock.
        lock (entry.PersistenceGate)
        {
            try
            {
                PersistEntry(entry);
                if (IsTerminal(entry.Status.Status)) TrainingRunHistoryStore.Save(RuntimeRoot, Snapshot(entry));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
            {
                lock (entry.Gate)
                {
                    string warning = "Training journal update failed: " + ex.Message;
                    entry.Status.Error = string.IsNullOrWhiteSpace(entry.Status.Error)
                        ? warning
                        : entry.Status.Error + "\n" + warning;
                }
            }
        }
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCapturedAsync(
        string fileName, IReadOnlyList<string> arguments, CancellationToken ct, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string argument in arguments) psi.ArgumentList.Add(argument);
        using var process = new Process { StartInfo = psi };
        // Gaming hard-off: the engine probe imports torch and initialises CUDA, so it is refused (typed) while Gaming is
        // active and killed on a Gaming start instead of being a bare status read that could hold the GPU.
        using GamingChildLease gaming = GamingChildGate.StartOwned(process, ct);
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(gaming.Token);
        timeoutCts.CancelAfter(timeout);
        try { await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            gaming.ThrowIfGamingInterrupted();
            throw;
        }
        gaming.ThrowIfGamingInterrupted();
        return (process.ExitCode, await stdoutTask.ConfigureAwait(false), await stderrTask.ConfigureAwait(false));
    }

    private static TrainingJobStatus Snapshot(Entry entry)
    {
        lock (entry.Gate)
        {
            TrainingJobStatus s = entry.Status;
            return new TrainingJobStatus
            {
                Id = s.Id, Status = s.Status, Stage = s.Stage,
                CurrentStep = s.CurrentStep, TotalSteps = s.TotalSteps, LastLoss = s.LastLoss,
                LastGradientNorm = s.LastGradientNorm, LastLearningRate = s.LastLearningRate,
                LastEpoch = s.LastEpoch, History = s.History.ToList(),
                Error = s.Error, AdapterPath = s.AdapterPath, OutputModelPath = s.OutputModelPath,
                Precision = s.Precision, Method = s.Method,
                CreatedUtc = s.CreatedUtc, UpdatedUtc = s.UpdatedUtc
            };
        }
    }

    private static void WriteTrainScript()
    {
        Directory.CreateDirectory(RuntimeRoot);
        File.WriteAllText(TrainScriptPath, TrainScriptSource, new System.Text.UTF8Encoding(false));
    }

    private const string TrainScriptSource = """
import json, math, os, re, sys
from pathlib import Path

with open(sys.argv[1], encoding="utf-8") as f:
    cfg = json.load(f)
method = cfg.get("method", "sft")
base_model = cfg["base_model"]
out_dir = cfg["output_dir"]
adapter_dir = os.path.join(out_dir, "full-model" if cfg.get("precision") == "full-16bit" else "lora-adapter")
resume_checkpoint = cfg.get("resume_checkpoint") or None
checkpoint_steps = max(1, min(int(cfg.get("checkpoint_steps", 50)), int(cfg["max_steps"])))
multi_gpu_strategy = cfg.get("multi_gpu_strategy", "single")
gpu_expected_count = cfg.get("gpu_expected_count")
explicit_single_gpu = multi_gpu_strategy == "single" and bool(cfg.get("gpu_device_ids"))
try:
    rank_defaults = {} if multi_gpu_strategy == "data-parallel" else {"RANK": "0", "LOCAL_RANK": "0", "WORLD_SIZE": "1"}
    global_rank, local_rank, world_size = (
        int(os.environ.get(name, rank_defaults.get(name))) for name in ("RANK", "LOCAL_RANK", "WORLD_SIZE")
    )
except (TypeError, ValueError) as exc:
    raise RuntimeError("[PaRuX Multi-GPU] Invalid or missing torchrun RANK, LOCAL_RANK, or WORLD_SIZE.") from exc
is_main_process = (global_rank == 0)
os.makedirs(out_dir, exist_ok=True)

def refuse_gpu_batch(code, message):
    # A fixed verdict survives torchrun's subsequent wrapper/traceback output.
    print(f"[PaRuX GPU batch refusal] {code}", file=sys.stderr, flush=True)
    raise RuntimeError(f"[PaRuX GPU batch] {message}") from None

def reconcile_visible_cuda_batch(cfg, capacity_bytes, conservative_resume, common_ddp_shape):
    budget = cfg.get("cuda_batch_budget")
    if type(budget) is not dict or set(budget) != {"version", "one_bytes", "two_bytes", "four_bytes"}:
        refuse_gpu_batch("policy_unverified", "Worker batch policy is unverified. Review this training job.")
    version, one, two, four = (budget[k] for k in ("version", "one_bytes", "two_bytes", "four_bytes"))
    if (type(version) is not int or version != 1
        or any(type(n) is not int for n in (one, two, four)) or not (0 < one < two < four <= 2**63 - 1)):
        refuse_gpu_batch("policy_unverified", "Worker batch policy is invalid. Review this training job.")
    batch, accumulation = cfg.get("batch_size"), cfg.get("gradient_accumulation_steps")
    if type(batch) is not int or batch not in (1, 2, 4) or type(accumulation) is not int or not (1 <= accumulation <= 4):
        refuse_gpu_batch("plan_invalid", "Planned batch shape is invalid. Review this training job.")
    if capacity_bytes < one:
        refuse_gpu_batch("below_minimum", "Visible CUDA capacity is below the one-sample batch estimate.")
    worker_cap = 4 if capacity_bytes >= four else 2 if capacity_bytes >= two else 1
    admitted = min(batch, worker_cap)
    if cfg.get("method") == "kto" and admitted < 4:
        refuse_gpu_batch("kto_physical_batch", "KTO requires four physical samples on every visible training GPU.")
    if admitted == batch:
        return
    if conservative_resume:
        refuse_gpu_batch("resume_shape_changed", "The checkpoint needs its previous batch shape. Review recovery before resuming.")
    if common_ddp_shape:
        # Without a cross-rank rendezvous, independent capacity observations
        # cannot safely change DDP's shared gradient synchronization schedule.
        refuse_gpu_batch("ddp_common_shape_unavailable", "This rank cannot retain the admitted common data-parallel batch. Review the GPU plan.")
    # All allowed micro-batches divide one another. Keep identical samples per
    # optimizer step without increasing the single worker's micro-batch.
    cfg["batch_size"] = admitted
    cfg["gradient_accumulation_steps"] = accumulation * (batch // admitted)

def resolve_multi_gpu(torch_mod):
    requires_visible_cuda = explicit_single_gpu or multi_gpu_strategy in ("device-map-auto", "data-parallel")
    try:
        visible_gpus = torch_mod.cuda.device_count() if torch_mod.cuda.is_available() else 0
    except Exception:
        if requires_visible_cuda:
            refuse_gpu_batch("cuda_unverified", "Visible CUDA device count is unavailable.")
        raise
    if requires_visible_cuda and (type(visible_gpus) is not int or not (0 <= visible_gpus <= 64)):
        refuse_gpu_batch("cuda_unverified", "Visible CUDA device count is unverified.")
    if is_main_process:
        print(
            f"[PaRuX Multi-GPU] strategy={multi_gpu_strategy} visible_gpus={visible_gpus} "
            f"CUDA_VISIBLE_DEVICES={os.environ.get('CUDA_VISIBLE_DEVICES', '<all>')} "
            f"world_size={world_size} local_rank={local_rank}",
            flush=True,
        )
    if explicit_single_gpu and visible_gpus != 1:
        raise RuntimeError(
            f"[PaRuX GPU] The explicit GPU selection needs exactly one visible CUDA device, "
            f"but torch.cuda.device_count()={visible_gpus}. Check GPU visibility and restart the training job."
        )
    if multi_gpu_strategy in ("device-map-auto", "data-parallel"):
        if type(gpu_expected_count) is not int or gpu_expected_count < 2:
            raise RuntimeError(f"[PaRuX Multi-GPU] {multi_gpu_strategy}: invalid admitted CUDA device count; restart the training job.")
        if visible_gpus != gpu_expected_count:
            raise RuntimeError(
                f"[PaRuX Multi-GPU] {multi_gpu_strategy}: admitted {gpu_expected_count} CUDA devices, "
                f"but torch.cuda.device_count()={visible_gpus}. Check GPU visibility and restart the training job."
            )
    if multi_gpu_strategy == "data-parallel":
        # The launcher admits a single-node torchrun group, not a multi-node job.
        if world_size != gpu_expected_count or not (0 <= local_rank < world_size) or global_rank != local_rank:
            raise RuntimeError(
                f"[PaRuX Multi-GPU] data-parallel: expected a single-node world of {gpu_expected_count}; "
                f"got WORLD_SIZE={world_size}, RANK={global_rank}, LOCAL_RANK={local_rank}."
            )

    max_mem = {}
    if requires_visible_cuda:
        # CUDA's visible ordinals are not the DXGI order. Each rank checks the
        # minimum across its entire admitted visible set, not just its own size.
        visible_capacities = []
        for i in range(visible_gpus):
            try:
                total_bytes = torch_mod.cuda.get_device_properties(i).total_memory
            except Exception:
                refuse_gpu_batch("cuda_unverified", f"Memory properties unavailable for visible CUDA device {i}.")
            if type(total_bytes) is not int or not (1024 ** 2 <= total_bytes <= 2**63 - 1):
                refuse_gpu_batch("cuda_unverified", f"Invalid memory budget for visible CUDA device {i}.")
            visible_capacities.append(total_bytes)
            if multi_gpu_strategy == "device-map-auto":
                budget_mib = (total_bytes * 9) // (10 * 1024 ** 2)
                if budget_mib < 1:
                    refuse_gpu_batch("cuda_unverified", f"Insufficient memory budget for visible CUDA device {i}.")
                max_mem[i] = f"{budget_mib}MiB"
        # Never apply a new shape speculatively to a checkpoint. Do not start
        # reading training examples or loading model data until this gate runs.
        before = cfg.get("batch_size")
        reconcile_visible_cuda_batch(cfg, min(visible_capacities), bool(cfg.get("resume_checkpoint")),
                                     multi_gpu_strategy == "data-parallel")
        if is_main_process and before != cfg["batch_size"]:
            print(f"[PaRuX GPU batch] Adjusted physical batch to {cfg['batch_size']} and accumulation "
                f"to {cfg['gradient_accumulation_steps']} from visible CUDA capacity; effective batch unchanged.", flush=True)

    if multi_gpu_strategy == "device-map-auto":
        return "device-map-auto", "auto", max_mem, {}
    if multi_gpu_strategy == "data-parallel":
        torch_mod.cuda.set_device(local_rank)
        return "data-parallel", {"": local_rank}, None, {"ddp_find_unused_parameters": False}
    return "single", None, None, {}

def apply_device_map_kwargs(fn, kwargs, device_map, max_memory):
    if device_map is None:
        return kwargs
    import inspect
    try:
        params = inspect.signature(fn).parameters
    except (TypeError, ValueError) as exc:
        raise RuntimeError("[PaRuX Multi-GPU] Cannot verify the model loader's placement arguments.") from exc
    accepts_var_kw = any(p.kind == inspect.Parameter.VAR_KEYWORD for p in params.values())
    placement = {"device_map": device_map}
    if max_memory is not None:
        placement["max_memory"] = max_memory
    for name in placement:
        param = params.get(name)
        accepts_keyword = (accepts_var_kw if param is None else param.kind in (
            inspect.Parameter.POSITIONAL_OR_KEYWORD, inspect.Parameter.KEYWORD_ONLY,
            inspect.Parameter.VAR_KEYWORD,
        ))
        if not accepts_keyword:
            raise RuntimeError(f"[PaRuX Multi-GPU] The model loader cannot accept the required '{name}' argument.")
    kwargs.update(placement)
    return kwargs

def publish_worker_cuda_allocation(torch_mod, model, step, loss):
    # Report live PyTorch tensor allocations in this worker, not device-wide
    # NVML usage, free memory, reserved caching allocator bytes, or peak memory.
    observation = cfg.get("allocator_observation")
    if (multi_gpu_strategy != "single" or world_size != 1 or global_rank != 0
            or type(step) is not int or step < 1 or type(loss) not in (int, float) or not math.isfinite(loss)
            or not isinstance(observation, str) or re.fullmatch(r"[a-f0-9]{32}", observation) is None):
        return
    try:
        device = None
        count = 0
        # Reject empty, empty-placement, mixed, CPU/offloaded and unproven placement.
        for tensors in (model.parameters(), model.buffers()):
            for tensor in tensors:
                count += 1
                current = tensor.device
                if count > 32768 or current.type != "cuda" or type(current.index) is not int or current.index < 0:
                    return
                if device is not None and device.index != current.index:
                    return
                device = current
        # CPU and ambiguous placements must not call a CUDA API. A qualified
        # model is observed only when this worker already initialized CUDA.
        if device is None or not torch_mod.version.cuda or not torch_mod.cuda.is_initialized():
            return
        amount = torch_mod.cuda.memory_allocated(device)
        if type(amount) is not int or not (0 <= amount <= 2**63 - 1):
            return
        print(f"[PaRuX CUDA allocation] {observation} {step} {amount} {loss!r}", flush=True)
    except Exception:
        return

def observe_training_allocator(torch_mod, trainer):
    # Emit alongside the real loss step without mutating Trainer logs/checkpoints.
    # An interposed output line makes the optional measurement unavailable.
    original = trainer.log
    def log_with_allocation(logs, *args, **kwargs):
        if isinstance(logs, dict) and "loss" in logs:
            step = getattr(getattr(trainer, "state", None), "global_step", None)
            publish_worker_cuda_allocation(torch_mod, trainer.model, step, logs["loss"])
        return original(logs, *args, **kwargs)
    if multi_gpu_strategy == "single" and cfg.get("allocator_observation"):
        trainer.log = log_with_allocation

def rows():
    with open(cfg["train_jsonl"], encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line:
                yield json.loads(line)

def resolve_media(value):
    p = Path(value)
    if not p.is_absolute():
        p = Path(cfg["dataset_dir"]) / p
    return str(p.resolve())

if method == "tts-sft":
    import torch
    _, _, _, ddp_trainer_args = resolve_multi_gpu(torch)

    import librosa
    from datasets import Dataset
    from transformers import SpeechT5Processor, SpeechT5ForTextToSpeech, Seq2SeqTrainer, Seq2SeqTrainingArguments
    from peft import LoraConfig, get_peft_model

    processor = SpeechT5Processor.from_pretrained(base_model)
    model = SpeechT5ForTextToSpeech.from_pretrained(base_model)
    model = get_peft_model(model, LoraConfig(
        r=cfg["lora_rank"], lora_alpha=cfg["lora_rank"] * 2,
        target_modules=["q_proj", "v_proj"], lora_dropout=0.0, bias="none"))

    def normalize_tts_spectrogram(labels):
        labels = torch.as_tensor(labels)
        # SpeechT5 processors may retain the singleton batch of a single audio target.
        # Dataset rows must contain [frames, mel bins], not [1, frames, mel bins].
        if labels.ndim == 3 and labels.shape[0] == 1:
            labels = labels[0]
        if labels.ndim != 2 or labels.shape[0] == 0 or labels.shape[1] == 0:
            raise ValueError("TTS example must contain one nonempty rank-2 spectrogram")
        return labels.tolist()

    prepared = []
    for record in rows():
        audio, _ = librosa.load(resolve_media(record[cfg["audio_field"]]), sr=16000, mono=True)
        item = processor(text=record[cfg["text_field"]], audio_target=audio, sampling_rate=16000,
                         return_attention_mask=False)
        item["labels"] = normalize_tts_spectrogram(item["labels"])
        item["speaker_embeddings"] = [0.0] * 512
        prepared.append(item)
    dataset = Dataset.from_list(prepared)

    class TtsCollator:
        def __init__(self, processor, model):
            self.processor, self.model = processor, model
        def __call__(self, features):
            inputs = [{"input_ids": f["input_ids"]} for f in features]
            labels = [{"input_values": normalize_tts_spectrogram(f["labels"])} for f in features]
            batch = self.processor.pad(input_ids=inputs, labels=labels, return_tensors="pt")
            if batch["labels"].ndim != 3:
                raise ValueError("TTS batch spectrograms must have shape [batch, frames, mel bins]")
            if "decoder_attention_mask" in batch:
                if tuple(batch["decoder_attention_mask"].shape) != tuple(batch["labels"].shape[:2]):
                    raise ValueError("TTS decoder attention mask must align with spectrogram frames")
                batch["labels"] = batch["labels"].masked_fill(batch["decoder_attention_mask"].unsqueeze(-1).ne(1), -100)
                del batch["decoder_attention_mask"]
            factor = getattr(self.model.config, "reduction_factor", 1)
            if factor > 1:
                max_len = batch["labels"].shape[1]
                max_len -= max_len % factor
                batch["labels"] = batch["labels"][:, :max_len]
            batch["speaker_embeddings"] = torch.tensor([f["speaker_embeddings"] for f in features], dtype=torch.float32)
            return batch

    trainer = Seq2SeqTrainer(
        model=model, train_dataset=dataset, data_collator=TtsCollator(processor, model),
        args=Seq2SeqTrainingArguments(
            output_dir=out_dir, per_device_train_batch_size=cfg.get("batch_size", 1), gradient_accumulation_steps=cfg.get("gradient_accumulation_steps", 4),
            max_steps=cfg["max_steps"], learning_rate=cfg["learning_rate"], logging_steps=1,
            save_strategy="steps", save_steps=checkpoint_steps, save_total_limit=2,
            report_to=[], fp16=torch.cuda.is_available() and not torch.cuda.is_bf16_supported(),
            bf16=torch.cuda.is_available() and torch.cuda.is_bf16_supported(), remove_unused_columns=False, **ddp_trainer_args))
    observe_training_allocator(torch, trainer)
    trainer.train(resume_from_checkpoint=resume_checkpoint)
    if is_main_process:
        model.save_pretrained(adapter_dir)
        processor.save_pretrained(adapter_dir)
elif method == "embedding-ft":
    # Contrastive fine-tune of an embedding / retrieval encoder: InfoNCE over in-batch negatives
    # (plus an explicit hard negative per row when the dataset provides one), trained as a LoRA/DoRA
    # adapter. No Trainer is involved, so the loop below emits the same log line the metrics parser reads.
    import torch
    if explicit_single_gpu:
        resolve_multi_gpu(torch)

    import random, time
    import torch.nn.functional as F
    from transformers import AutoTokenizer, AutoModel
    from peft import LoraConfig, get_peft_model

    data = []
    for record in rows():
        item = {"q": record["query"], "p": record["positive"]}
        if isinstance(record.get("negative"), str) and record["negative"].strip():
            item["n"] = record["negative"]
        data.append(item)
    if len(data) < 2:
        raise ValueError("Embedding fine-tuning needs at least two query/positive rows")
    device = "cuda" if torch.cuda.is_available() else "cpu"
    use_bf16 = device == "cuda" and torch.cuda.is_bf16_supported()
    tokenizer = AutoTokenizer.from_pretrained(base_model)
    model = AutoModel.from_pretrained(base_model, dtype=torch.bfloat16 if use_bf16 else torch.float32).to(device)
    decoder = bool(getattr(model.config, "is_decoder", False)) or getattr(model.config, "model_type", "") in (
        "qwen2", "qwen3", "llama", "gemma", "gemma2", "gemma3", "mistral", "phi3")
    if decoder:
        tokenizer.padding_side = "left"
    if tokenizer.pad_token is None:
        tokenizer.pad_token = tokenizer.eos_token
    names = [name for name, _ in model.named_modules()]
    targets = None
    for candidate in (["q_proj", "k_proj", "v_proj", "o_proj"], ["query", "key", "value"]):
        if all(any(n == t or n.endswith("." + t) for n in names) for t in candidate):
            targets = candidate
            break
    if targets is None:
        raise ValueError("No supported attention projections were found in this embedding model")
    if cfg.get("gradient_checkpointing", True):
        model.gradient_checkpointing_enable()
        model.enable_input_require_grads()
    model = get_peft_model(model, LoraConfig(
        r=cfg["lora_rank"], lora_alpha=cfg["lora_rank"] * 2, target_modules=targets,
        lora_dropout=0.0, bias="none", use_dora=bool(cfg.get("use_dora"))))

    counted = {"tokens": 0}
    def embed(texts):
        batch = tokenizer(texts, padding=True, truncation=True, max_length=cfg["max_seq_length"],
                          return_tensors="pt").to(device)
        counted["tokens"] += int(batch["attention_mask"].sum().item())
        hidden = model(**batch).last_hidden_state
        if decoder:
            vector = hidden[:, -1]
        else:
            mask = batch["attention_mask"].unsqueeze(-1).to(hidden.dtype)
            vector = (hidden * mask).sum(1) / mask.sum(1).clamp(min=1)
        return F.normalize(vector.float(), dim=-1)

    micro = min(max(int(cfg.get("batch_size", 1)), 4), len(data))
    accumulation = max(1, round(int(cfg.get("batch_size", 1)) * int(cfg.get("gradient_accumulation_steps", 1)) / micro))
    params = [p for p in model.parameters() if p.requires_grad]
    optimizer = torch.optim.AdamW(params, lr=cfg["learning_rate"], weight_decay=0.0)
    total = int(cfg["max_steps"])
    warmup = max(1, total // 10)
    scheduler = torch.optim.lr_scheduler.LambdaLR(
        optimizer, lambda s: min((s + 1) / warmup, max(0.0, (total - s) / max(1, total - warmup))))
    rng = random.Random(3407)
    order = []
    model.train()
    started = time.time()
    for step in range(1, total + 1):
        optimizer.zero_grad(set_to_none=True)
        step_loss = 0.0
        for _ in range(accumulation):
            if len(order) < micro:
                order = rng.sample(range(len(data)), len(data))
            picked = [order.pop() for _ in range(micro)]
            query = embed([data[i]["q"] for i in picked])
            candidates = embed([data[i]["p"] for i in picked])
            hard = [data[i]["n"] for i in picked if "n" in data[i]]
            if hard:
                candidates = torch.cat([candidates, embed(hard)])
            logits = query @ candidates.T / 0.05
            loss = F.cross_entropy(logits, torch.arange(len(picked), device=device)) / accumulation
            loss.backward()
            step_loss += loss.item()
        grad_norm = float(torch.nn.utils.clip_grad_norm_(params, 1.0))
        optimizer.step()
        scheduler.step()
        elapsed = max(time.time() - started, 1e-6)
        metrics = {"loss": step_loss, "grad_norm": grad_norm,
                   "learning_rate": optimizer.param_groups[0]["lr"], "epoch": step * micro * accumulation / len(data),
                   "tokens_per_second": counted["tokens"] / elapsed}
        publish_worker_cuda_allocation(torch, model, step, step_loss)
        print(metrics, flush=True)
    model.save_pretrained(adapter_dir)
    tokenizer.save_pretrained(adapter_dir)
else:
    import torch
    effective_strategy, resolved_device_map, resolved_max_memory, ddp_trainer_args = resolve_multi_gpu(torch)

    from datasets import Dataset

    def sft_config(**kwargs):
        # TRL renamed SFTConfig.max_seq_length to max_length; the pinned Unsloth resolves whichever TRL
        # it requires, so accept both instead of failing every SFT/CPT/Vision launch on the newer name.
        import inspect
        from trl import SFTConfig
        accepted = inspect.signature(SFTConfig.__init__).parameters
        if "max_seq_length" in kwargs and "max_seq_length" not in accepted and "max_length" in accepted:
            kwargs["max_length"] = kwargs.pop("max_seq_length")
        return SFTConfig(**kwargs)

    if method == "vision-sft":
        from unsloth import FastVisionModel
        from unsloth.trainer import UnslothVisionDataCollator
        from PIL import Image
        vision_load_kwargs = apply_device_map_kwargs(
            FastVisionModel.from_pretrained,
            {"model_name": base_model, "load_in_4bit": True, "use_gradient_checkpointing": "unsloth"},
            resolved_device_map, resolved_max_memory)
        model, tokenizer = FastVisionModel.from_pretrained(**vision_load_kwargs)
        model = FastVisionModel.get_peft_model(
            model, finetune_vision_layers=True, finetune_language_layers=True,
            finetune_attention_modules=True, finetune_mlp_modules=True,
            r=cfg["lora_rank"], lora_alpha=cfg["lora_rank"] * 2, lora_dropout=0, bias="none")
        converted = []
        for record in rows():
            image = Image.open(resolve_media(record[cfg["image_field"]])).convert("RGB")
            if "messages" in record:
                text_messages = record["messages"]
                user_text = "\n".join(m.get("content", "") for m in text_messages if m.get("role") == "user")
                assistant_text = "\n".join(m.get("content", "") for m in text_messages if m.get("role") == "assistant")
            else:
                user_text, assistant_text = record["prompt"], record["response"]
            converted.append({"messages": [
                {"role": "user", "content": [{"type": "image", "image": image}, {"type": "text", "text": user_text}]},
                {"role": "assistant", "content": [{"type": "text", "text": assistant_text}]}
            ]})
        dataset = Dataset.from_list(converted)
        from trl import SFTTrainer, SFTConfig
        trainer = SFTTrainer(
            model=model, tokenizer=tokenizer, train_dataset=dataset,
            data_collator=UnslothVisionDataCollator(model, tokenizer),
            args=sft_config(
                per_device_train_batch_size=cfg.get("batch_size", 1), gradient_accumulation_steps=cfg.get("gradient_accumulation_steps", 4),
                max_steps=cfg["max_steps"], learning_rate=cfg["learning_rate"], logging_steps=1,
                save_strategy="steps", save_steps=checkpoint_steps, save_total_limit=2,
                output_dir=out_dir, report_to=[], remove_unused_columns=False,
                dataset_text_field="", dataset_kwargs={"skip_prepare_dataset": True},
                max_seq_length=cfg["max_seq_length"], **ddp_trainer_args))
        observe_training_allocator(torch, trainer)
        trainer.train(resume_from_checkpoint=resume_checkpoint)
    else:
        from unsloth import FastLanguageModel
        precision = cfg.get("precision", "qlora-4bit")
        if precision not in ("qlora-4bit", "lora-16bit", "full-16bit"):
            raise ValueError("Unrecognized training precision")
        full_finetune = precision == "full-16bit"
        preset = cfg.get("target_preset", "attention")
        if preset not in ("attention", "all-linear"):
            raise ValueError("Unrecognized LoRA target preset")
        targets = ["q_proj", "k_proj", "v_proj", "o_proj"]
        if preset == "all-linear":
            targets += ["gate_proj", "up_proj", "down_proj"]
        if precision != "qlora-4bit" and "4bit" in base_model.lower():
            raise ValueError("16-bit LoRA / full fine-tuning requires an unquantized base model, not a bnb-4bit checkpoint")
        # Unsloth offloaded gradient checkpointing is the default memory saver; the Teach-your-model
        # policy turns it off only when the activations clearly fit in the detected VRAM.
        ckpt_mode = "unsloth" if cfg.get("gradient_checkpointing", True) else False
        llm_load_kwargs = apply_device_map_kwargs(
            FastLanguageModel.from_pretrained,
            {},
            resolved_device_map, resolved_max_memory)
        model, tokenizer = FastLanguageModel.from_pretrained(
            model_name=base_model, max_seq_length=cfg["max_seq_length"], dtype=None,
            load_in_4bit=(precision == "qlora-4bit"), full_finetuning=full_finetune,
            use_gradient_checkpointing=ckpt_mode, **llm_load_kwargs)
        if full_finetune:
            # Every weight trains in bf16/fp16; there is no adapter to attach. 8-bit Adam keeps the
            # optimizer state (otherwise 8 bytes/parameter) small enough for a consumer GPU.
            extra_optim = {"optim": "adamw_8bit"}
        else:
            extra_optim = {}
            # Fail with a useful explanation instead of letting PEFT silently skip
            # missing layers in a model family that uses different projection names.
            names = tuple(name for name, _ in model.named_modules())
            missing = [t for t in targets if not any(n == t or n.endswith("." + t) for n in names)]
            if missing:
                raise ValueError("Selected LoRA target preset is incompatible with this model: missing " + ", ".join(missing))
            peft_kwargs = {"use_dora": True} if cfg.get("use_dora") else {}
            model = FastLanguageModel.get_peft_model(
                model, r=cfg["lora_rank"], target_modules=targets,
                lora_alpha=cfg["lora_rank"] * 2, lora_dropout=0, bias="none",
                use_gradient_checkpointing=ckpt_mode, random_state=3407, **peft_kwargs)

        if method == "kto":
            # KTO learns from independent binary judgements instead of paired ranked
            # completions. The pinned TRL estimator needs physical batches of >= 2
            # (gradient accumulation alone cannot create its mismatched KL pairs).
            if cfg.get("batch_size", 1) < 4 or (
                    cfg.get("batch_size", 1) * cfg.get("gradient_accumulation_steps", 1) < 16):
                raise ValueError("KTO needs at least four physical examples and an effective batch of sixteen")
            data = [{"prompt": r["prompt"], "completion": r["completion"], "label": r["label"]} for r in rows()]
            dataset = Dataset.from_list(data)
            positive_count = sum(1 for item in data if item["label"])
            negative_count = len(data) - positive_count
            if positive_count == 0 or negative_count == 0:
                raise ValueError("KTO requires true and false feedback examples")
            # Upweight the smaller class, with bounded multipliers so an
            # extremely skewed dataset does not dominate a single batch.
            desirable_weight = min(10.0, max(1.0, negative_count / positive_count))
            undesirable_weight = min(10.0, max(1.0, positive_count / negative_count))
            from trl import KTOTrainer, KTOConfig
            trainer = KTOTrainer(
                model=model, train_dataset=dataset, processing_class=tokenizer,
                args=KTOConfig(
                    per_device_train_batch_size=cfg["batch_size"],
                    gradient_accumulation_steps=cfg.get("gradient_accumulation_steps", 4),
                    max_steps=cfg["max_steps"], learning_rate=cfg["learning_rate"],
                    max_length=cfg["max_seq_length"],
                    max_prompt_length=max(64, cfg["max_seq_length"] // 2),
                    beta=cfg.get("dpo_beta", .1), loss_type="kto",
                    desirable_weight=desirable_weight, undesirable_weight=undesirable_weight,
                    logging_steps=1, save_strategy="steps", save_steps=checkpoint_steps,
                    save_total_limit=2, output_dir=out_dir, report_to=[],
                    fp16=not torch.cuda.is_bf16_supported(), bf16=torch.cuda.is_bf16_supported(), **ddp_trainer_args))
            observe_training_allocator(torch, trainer)
            trainer.train(resume_from_checkpoint=resume_checkpoint)
        elif method == "orpo":
            # ORPO uses the same genuine paired preference schema as DPO, but it
            # optimizes chosen likelihood + an odds-ratio penalty without a reference model.
            data = [{"prompt": r["prompt"], "chosen": r["chosen"], "rejected": r["rejected"]} for r in rows()]
            dataset = Dataset.from_list(data)
            from trl import ORPOTrainer, ORPOConfig
            trainer = ORPOTrainer(
                model=model, train_dataset=dataset, processing_class=tokenizer,
                args=ORPOConfig(
                    per_device_train_batch_size=cfg.get("batch_size", 1),
                    gradient_accumulation_steps=cfg.get("gradient_accumulation_steps", 4),
                    max_steps=cfg["max_steps"], learning_rate=cfg["learning_rate"],
                    max_length=cfg["max_seq_length"],
                    max_prompt_length=max(64, cfg["max_seq_length"] // 2),
                    beta=cfg.get("dpo_beta", .1), logging_steps=1,
                    save_strategy="steps", save_steps=checkpoint_steps, save_total_limit=2,
                    output_dir=out_dir, report_to=[],
                    fp16=not torch.cuda.is_bf16_supported(), bf16=torch.cuda.is_bf16_supported(), **ddp_trainer_args))
            observe_training_allocator(torch, trainer)
            trainer.train(resume_from_checkpoint=resume_checkpoint)
        elif method == "dpo":
            data = [{"prompt": r["prompt"], "chosen": r["chosen"], "rejected": r["rejected"]} for r in rows()]
            dataset = Dataset.from_list(data)
            from trl import DPOTrainer, DPOConfig
            trainer = DPOTrainer(
                model=model, ref_model=None, train_dataset=dataset, processing_class=tokenizer,
                args=DPOConfig(
                    per_device_train_batch_size=cfg.get("batch_size", 1), gradient_accumulation_steps=cfg.get("gradient_accumulation_steps", 4),
                    max_steps=cfg["max_steps"], learning_rate=cfg["learning_rate"], logging_steps=1,
                    save_strategy="steps", save_steps=checkpoint_steps, save_total_limit=2,
                    output_dir=out_dir, report_to=[], beta=cfg.get("dpo_beta", .1),
                    fp16=not torch.cuda.is_bf16_supported(), bf16=torch.cuda.is_bf16_supported(), **ddp_trainer_args))
            observe_training_allocator(torch, trainer)
            trainer.train(resume_from_checkpoint=resume_checkpoint)
        elif method == "grpo":
            reward_mode = cfg.get("grpo_reward_mode", "exact-reference")
            data = []
            for r in rows():
                item = {"prompt": r["prompt"]}
                if "reference" in r: item["reference"] = r["reference"]
                data.append(item)
            dataset = Dataset.from_list(data)

            def completion_text(c):
                if isinstance(c, str): return c
                if isinstance(c, list):
                    if c and isinstance(c[0], dict): return "".join(str(x.get("content", "")) for x in c)
                    return "".join(map(str, c))
                return str(c)

            def reward_func(prompts, completions, reference=None, **kwargs):
                refs = reference if reference is not None else [""] * len(completions)
                scores = []
                for completion, ref in zip(completions, refs):
                    text = completion_text(completion).strip()
                    expected = str(ref or "").strip()
                    if reward_mode == "exact-reference": score = 1.0 if text == expected else 0.0
                    elif reward_mode == "contains-reference": score = 1.0 if expected and expected in text else 0.0
                    elif reward_mode == "json-format":
                        try: json.loads(text); score = 1.0
                        except Exception: score = 0.0
                    else:
                        score = 1.0 if re.fullmatch(r"\s*<[^>]+>.*</[^>]+>\s*", text, re.S) else 0.0
                    scores.append(score)
                return scores

            from trl import GRPOTrainer, GRPOConfig
            grpo_extra = {}
            if cfg.get("grpo_importance_sampling", "token") == "sequence":
                # GSPO: sequence-level importance ratio. Refuse loudly when the installed TRL cannot do it
                # instead of silently training plain GRPO under a GSPO label.
                import inspect
                accepted = inspect.signature(GRPOConfig.__init__).parameters
                if "importance_sampling_level" not in accepted:
                    raise ValueError("The installed TRL does not support GSPO (GRPOConfig.importance_sampling_level)")
                grpo_extra["importance_sampling_level"] = "sequence"
                if "epsilon_high" in accepted:
                    grpo_extra["epsilon"] = 3e-4
                    grpo_extra["epsilon_high"] = 4e-4
                if "num_iterations" in accepted:
                    grpo_extra["num_iterations"] = 2
            trainer = GRPOTrainer(
                model=model, processing_class=tokenizer, reward_funcs=reward_func, train_dataset=dataset,
                args=GRPOConfig(
                    per_device_train_batch_size=cfg.get("batch_size", 1), gradient_accumulation_steps=cfg.get("gradient_accumulation_steps", 4),
                    num_generations=cfg.get("grpo_generations", 4), max_steps=cfg["max_steps"],
                    learning_rate=cfg["learning_rate"], logging_steps=1,
                    save_strategy="steps", save_steps=checkpoint_steps, save_total_limit=2,
                    output_dir=out_dir, report_to=[],
                    fp16=not torch.cuda.is_bf16_supported(), bf16=torch.cuda.is_bf16_supported(), **grpo_extra, **ddp_trainer_args))
            observe_training_allocator(torch, trainer)
            trainer.train(resume_from_checkpoint=resume_checkpoint)
        else:
            if method == "continued-pretraining":
                # Continued pretraining is language modelling on all corpus tokens.
                data = [{"text": r[cfg["text_field"]]} for r in rows()]
            else:
                # SFT should predict assistant COMPLETIONS, not memorize user and
                # system prompts. TRL's conversational prompt/completion pipeline
                # applies the tokenizer's own chat template and masks the prompt.
                # Emit one target per assistant reply, keeping full preceding turns
                # as context; this supports multi-turn teaching without requiring
                # a tokenizer-specific {% generation %} marker.
                data = []
                for record in rows():
                    history = []
                    for turn in record["messages"]:
                        if (turn["role"] == "assistant"
                                and isinstance(turn["content"], str)
                                and turn["content"].strip()
                                and any(previous["role"] == "user" for previous in history)):
                            data.append({"prompt": list(history), "completion": [turn]})
                        history.append(turn)
                if not data:
                    raise ValueError("SFT training has no assistant response after a real user message")
            dataset = Dataset.from_list(data)
            from trl import SFTTrainer, SFTConfig
            trainer = SFTTrainer(
                model=model, train_dataset=dataset, processing_class=tokenizer,
                args=sft_config(
                    dataset_text_field="text", max_seq_length=cfg["max_seq_length"],
                    completion_only_loss=(method == "sft"),
                    packing=(method == "continued-pretraining" or bool(cfg.get("pack_sequences", False))),
                    per_device_train_batch_size=cfg.get("batch_size", 1), gradient_accumulation_steps=cfg.get("gradient_accumulation_steps", 4),
                    max_steps=cfg["max_steps"], learning_rate=cfg["learning_rate"], logging_steps=1,
                    save_strategy="steps", save_steps=checkpoint_steps, save_total_limit=2,
                    output_dir=out_dir, report_to=[], fp16=not torch.cuda.is_bf16_supported(),
                    bf16=torch.cuda.is_bf16_supported(), **extra_optim, **ddp_trainer_args))
            observe_training_allocator(torch, trainer)
            trainer.train(resume_from_checkpoint=resume_checkpoint)

    if is_main_process:
        model.save_pretrained(adapter_dir)
        tokenizer.save_pretrained(adapter_dir)

if is_main_process:
    marker_tmp = os.path.join(out_dir, ".parux-training-complete.tmp")
    with open(marker_tmp, "w", encoding="utf-8") as marker:
        marker.write("completed\n")
    os.replace(marker_tmp, os.path.join(out_dir, "parux-training-complete"))
    print("PARUX_TRAINING_DONE", adapter_dir)
""";
}
