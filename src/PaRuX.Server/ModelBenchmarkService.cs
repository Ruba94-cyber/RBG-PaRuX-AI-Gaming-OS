using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

public interface IModelDownloadCompletionHandler
{
    void OnGgufDownloaded(string modelPath, string label);

    /// <summary>A media checkpoint (image/video diffusion weights) finished downloading and verifying. Default: nothing to do.</summary>
    void OnMediaCheckpointDownloaded(string modelPath, string label) { }
}

public interface IModelBenchmarkRunner
{
    Task<ModelBenchmarkMeasurement> RunAsync(string modelPath, CancellationToken cancellationToken);
}

public sealed record ModelBenchmarkMeasurement(
    double TokensPerSecond, int GeneratedTokens, int Repetitions, string Backend, string HardwareKey)
{
    internal string? ReportedBenchBuild { get; init; }
}

/// <summary>Runs the native llama.cpp benchmark executable and parses its machine-readable output.
/// No token count is inferred from text: a missing/invalid avg_ts makes the run fail honestly.</summary>
public sealed class LlamaBenchRunner : IModelBenchmarkRunner
{
    internal const int DecodeWorkloadTokens = 128;
    internal const int DecodeWorkloadRepetitions = 3;
    private readonly LocalAiProcessManager _process;
    private readonly Func<GpuInventoryStatus> _inventory;

    public LlamaBenchRunner(LocalAiProcessManager process, Func<GpuInventoryStatus>? inventory = null)
    {
        _process = process;
        _inventory = inventory ?? (() => new GpuInventoryService().GetStatus());
    }

    public async Task<ModelBenchmarkMeasurement> RunAsync(string modelPath, CancellationToken cancellationToken)
    {
        if (_process.GamingActive)
            throw new InvalidOperationException("Gaming Mode is active; model benchmarking is blocked.");
        // A game started while llama-bench is on the GPU cancels the run (killing the benchmark
        // process tree below) instead of letting it finish its repetitions.
        using var gaming = new GamingHardOffWatch(() => _process.GamingActive, cancellationToken);
        cancellationToken = gaming.Token;
        if (await _process.IsMediaHealthyAsync(cancellationToken))
            throw new InvalidOperationException("Media generation is active; stop it before benchmarking a text model.");

        bool restoreText = await _process.IsTextHealthyAsync(cancellationToken);
        bool hasGpu = await _process.HasHeavyGpuAsync(cancellationToken);
        // CPU-only means no usable adapter at all, not merely no NVIDIA card: a host with a Vulkan adapter keeps it.
        bool cpuOnly = RuntimeLaunchOptimizer.ResolveCpuOnly(hasGpu, _inventory);
        string runtime = hasGpu ? LocalAiPaths.RuntimeCudaPath : LocalAiPaths.RuntimeVulkanPath;
        string executable = Path.Combine(runtime, LocalAiPaths.LlamaBenchExecutable);
        if (!File.Exists(executable)) throw new FileNotFoundException("llama-bench was not found.", executable);

        if (!_process.StopText())
            throw new InvalidOperationException("The resident text runtime did not stop, so the benchmark was not started.");
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = executable, WorkingDirectory = runtime, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            foreach (string argument in LlamaBenchRunner.BuildArguments(modelPath, hasGpu, cpuOnly))
                start.ArgumentList.Add(argument);

            using var benchmark = new Process { StartInfo = start };
            benchmark.Start();
            Task<string> stdoutTask = benchmark.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> stderrTask = benchmark.StandardError.ReadToEndAsync(cancellationToken);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(gaming.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(20));
            try { await benchmark.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { if (!benchmark.HasExited) benchmark.Kill(entireProcessTree: true); } catch { }
                if (gaming.Triggered)
                    throw new InvalidOperationException("Gaming Mode started during the benchmark; llama-bench was stopped.");
                cancellationToken.ThrowIfCancellationRequested();
                throw new TimeoutException("llama-bench did not finish within 20 minutes.");
            }

            string stdout = await stdoutTask;
            string stderr = await stderrTask;
            if (benchmark.ExitCode != 0)
                throw new InvalidOperationException("llama-bench failed: " + Trim(stderr));

            return ReadDecodeMeasurement(stdout, modelPath);
        }
        finally
        {
            if (restoreText)
            {
                try { await _process.RestoreTextProfileAsync(CancellationToken.None); } catch { }
            }
        }
    }

    /// <summary>Validate the one decode-only row and the repetitions actually returned
    /// by the native tool. Device labels remain reports, not a physical adapter proof.</summary>
    internal static ModelBenchmarkMeasurement ReadDecodeMeasurement(string stdout, string expectedModelPath)
    {
        const string failure = "llama-bench did not return one consistent measurement for the selected file and decode workload. No throughput was saved.";
        if (stdout.Length > 256 * 1024) throw new InvalidDataException(failure);
        try
        {
            using JsonDocument document = JsonDocument.Parse(stdout, new JsonDocumentOptions { MaxDepth = 8 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != 1
                || root[0].ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(failure);
            JsonElement row = root[0];
            var fields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonProperty property in row.EnumerateObject())
                if (!fields.Add(property.Name)) throw new InvalidDataException(failure);

            if (!TryReadString(row, "model_filename", 4096, out string? model)
                || !Path.IsPathFullyQualified(model) || !Path.IsPathFullyQualified(expectedModelPath)
                || !string.Equals(Path.GetFullPath(model), Path.GetFullPath(expectedModelPath),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
                || !ReadInt(row, "n_prompt", 0) || !ReadInt(row, "n_gen", DecodeWorkloadTokens)
                || (fields.Contains("n_depth") && !ReadInt(row, "n_depth", 0))
                || !ReadSamples(row, "samples_ns", out JsonElement durations)
                || !ReadSamples(row, "samples_ts", out JsonElement rates)
                || !row.TryGetProperty("avg_ts", out JsonElement average) || !ReadPositiveRate(average, out double throughput))
                throw new InvalidDataException(failure);

            double mean = 0;
            for (int i = 0; i < durations.GetArrayLength(); i++)
            {
                JsonElement duration = durations[i];
                if (duration.ValueKind != JsonValueKind.Number || !duration.TryGetUInt64(out ulong nanoseconds) || nanoseconds == 0
                    || !ReadPositiveRate(rates[i], out double rate))
                    throw new InvalidDataException(failure);
                double expectedRate = 1e9 * DecodeWorkloadTokens / nanoseconds;
                if (!MatchesPrintedRate(rate, expectedRate)) throw new InvalidDataException(failure);
                mean += expectedRate / durations.GetArrayLength();
            }
            if (!MatchesPrintedRate(throughput, mean)) throw new InvalidDataException(failure);

            string backend = ReadLabel(row, fields, "backends");
            string hardware = ReadLabel(row, fields, "gpu_info");
            return new ModelBenchmarkMeasurement(throughput, DecodeWorkloadTokens,
                durations.GetArrayLength(), backend, backend + " | " + hardware)
            {
                ReportedBenchBuild = ReadReportedBuild(row, fields)
            };
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new InvalidDataException(failure);
        }

        string ReadLabel(JsonElement row, HashSet<string> fields, string name)
        {
            if (!fields.Contains(name)) return "unknown";
            if (!TryReadString(row, name, 240, out string? value, allowEmpty: true))
                throw new InvalidDataException(failure);
            return string.IsNullOrWhiteSpace(value) ? "unknown" : value;
        }

        string? ReadReportedBuild(JsonElement row, HashSet<string> fields)
        {
            // Upstream emits a Git commit label and build number. This describes the
            // emitter; it is not an executable hash or a physical device attestation.
            if (!TryReadString(row, "build_commit", 40, out string? commit)
                || commit.Length < 7 || !commit.All(Uri.IsHexDigit) || commit.All(c => c == '0')
                || !row.TryGetProperty("build_number", out JsonElement number) || number.ValueKind != JsonValueKind.Number
                || !number.TryGetInt32(out int build) || build <= 0)
                return null;

            string key = FormattableString.Invariant($"llama-bench-v1:{commit.ToLowerInvariant()}:{build}");
            // These are reported settings, not physical-adapter/driver identity or live Chat evidence.
            // Keep a fixed order and explicit missing markers so partial reports cannot match fuller ones.
            string? threads = ReadSetting("n_threads", 1, int.MaxValue);
            string? batch = ReadSetting("n_batch", 1, int.MaxValue);
            string? microBatch = ReadSetting("n_ubatch", 1, int.MaxValue);
            string? offloadLayers = ReadSetting("n_gpu_layers", -1, int.MaxValue);
            string? mainGpu = ReadSetting("main_gpu", 0, int.MaxValue);
            string? flash = ReadSetting("flash_attn", -1, 1, allowBoolean: true);
            string? noKvOffload = ReadSetting("no_kv_offload", 0, 1, allowBoolean: true);
            string?[] settings = [threads, batch, microBatch, offloadLayers, mainGpu, flash, noKvOffload];
            return settings.All(value => value is null) ? key
                : key + ":settings-v1:" + string.Join(",", settings.Select(value => value ?? "?"));

            string? ReadSetting(string name, int min, int max, bool allowBoolean = false)
            {
                if (!fields.Contains(name)) return null;
                if (!row.TryGetProperty(name, out JsonElement element)) throw new InvalidDataException(failure);
                if (allowBoolean && element.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    return element.GetBoolean() ? "1" : "0";
                if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt32(out int value)
                    || value < min || value > max)
                    throw new InvalidDataException(failure);

                return value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        static bool TryReadString(JsonElement row, string name, int maximum,
            [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value, bool allowEmpty = false)
        {
            value = row.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.String
                ? element.GetString() : null;
            return value is not null && value.Length <= maximum && (allowEmpty || value.Length > 0) && !value.Any(char.IsControl);
        }

        static bool ReadInt(JsonElement row, string name, int expected) =>
            row.TryGetProperty(name, out JsonElement element) && element.ValueKind == JsonValueKind.Number
            && element.TryGetInt32(out int value) && value == expected;

        static bool ReadSamples(JsonElement row, string name, out JsonElement value) =>
            row.TryGetProperty(name, out value) && value.ValueKind == JsonValueKind.Array
            && value.GetArrayLength() == DecodeWorkloadRepetitions;

        static bool ReadPositiveRate(JsonElement value, out double rate)
        {
            rate = 0;
            return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out rate) && double.IsFinite(rate) && rate > 0;
        }

        // Samples are printed at limited significant-digit precision by llama-bench.
        // This is a framing consistency check, not an adapter or model-byte attestation.
        static bool MatchesPrintedRate(double actual, double expected) =>
            Math.Abs(actual - expected) <= Math.Max(0.000001, expected * 0.00001);
    }

    /// <summary>
    /// The llama-bench arguments. A Vulkan device is pinned only when a GPU exists to use. On a host with no
    /// usable adapter, -dev would name a device that is not there, so the run offloads nothing (-ngl 0) and
    /// measures the CPU backend, which is the launch the text runtime uses on such a host.
    /// </summary>
    internal static IReadOnlyList<string> BuildArguments(string modelPath, bool hasGpu, bool cpuOnly)
    {
        var arguments = new List<string>
        {
            "-m", modelPath, "-p", "0", "-n", DecodeWorkloadTokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-r", DecodeWorkloadRepetitions.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "-ngl", cpuOnly ? "0" : "99",
            "-fa", "on", "--offline", "-o", "json"
        };
        if (!hasGpu && !cpuOnly) arguments.AddRange(["-dev", VulkanDeviceSelector.ArgumentFor(VulkanDeviceSelector.ResolveBlockingChoice())]);
        return arguments;
    }

    private static string Trim(string value)
    {
        value = value.Trim();
        return value.Length <= 500 ? value : value[..500] + "…";
    }
}

/// <summary>Persistent, serial benchmark queue. Automatic post-download failures are recorded in
/// benchmark history and never retroactively turn a valid completed download into a failure.</summary>
public sealed class ModelBenchmarkService : IModelDownloadCompletionHandler
{
    private readonly ModelBenchmarkStore _store;
    private readonly IModelBenchmarkRunner _runner;
    private readonly SemaphoreSlim _queue = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new();

    public ModelBenchmarkService(ModelBenchmarkStore store, IModelBenchmarkRunner runner)
    {
        _store = store;
        _runner = runner;
    }

    public ModelBenchmarkRun Start(ModelBenchmarkRequest request, bool automatic = false)
    {
        string path = ValidateModelPath(request.ModelPath);
        ModelBenchmarkInput input = ModelBenchmarkInput.Capture(path);
        ModelBenchmarkRun run = _store.Create(path, request.Label, automatic);
        var cancellation = new CancellationTokenSource();
        _active[run.Id] = cancellation;
        _ = Task.Run(() => ExecuteAsync(run.Id, path, input, cancellation));
        return run;
    }

    public void OnGgufDownloaded(string modelPath, string label)
    {
        try { Start(new ModelBenchmarkRequest { ModelPath = modelPath, Label = label }, automatic: true); }
        catch { /* Download remains valid; the benchmark endpoint/history reports benchmark failures. */ }
    }

    public bool Cancel(string id)
    {
        if (!_active.TryGetValue(id, out CancellationTokenSource? cancellation)) return false;
        cancellation.Cancel();
        return true;
    }

    public ModelBenchmarkRun? Get(string id) => _store.Get(id);
    public IReadOnlyList<ModelBenchmarkRun> ListRuns(string? modelPath = null) => _store.List(modelPath);

    public IReadOnlyList<ModelBenchmarkSummary> ListModels()
    {
        var paths = new Dictionary<string, (string Label, long Size, DateTime WriteUtc, string? Observation)>(StringComparer.OrdinalIgnoreCase);
        AddModels(paths, LocalAiPaths.ModelsPath);
        AddModels(paths, ModelDownloadService.ModelsDirectory);
        var results = new List<ModelBenchmarkSummary>();
        DateTime observedUtc = DateTime.UtcNow;
        foreach ((string path, (string label, long size, DateTime writeUtc, string? observation)) in paths)
            results.Add(DescribeSavedSpeed(path, label, size, writeUtc, observedUtc, observation, _store.List(path)));
        return results.OrderBy(r => UsagePriority(r.Usage))
            .ThenBy(r => r.Label, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Display evidence only. These observations are not current routing speed.
    internal static ModelBenchmarkSummary DescribeSavedSpeed(string path, string label, long size,
        DateTime writeUtc, DateTime observedUtc, string? currentFileObservation, IReadOnlyList<ModelBenchmarkRun> runs)
    {
        var summary = new ModelBenchmarkSummary
        {
            ModelPath = path, Label = label, Usage = DescribeUsage(path), SizeBytes = size,
            LastRun = runs.FirstOrDefault(), ObservedModelWriteUtc = writeUtc
        };
        if (currentFileObservation is null || size <= 0 || !IsUtc(writeUtc) || !IsUtc(observedUtc) || writeUtc > observedUtc) return summary;
        bool Measured(ModelBenchmarkRun run) => string.Equals(run.ModelPath, path, StringComparison.OrdinalIgnoreCase)
            && run.InputFileObservation == currentFileObservation
            && run.Status == "completed" && run.TokensPerSecond is double speed && double.IsFinite(speed) && speed > 0
            && run.GeneratedTokens > 0 && run.Repetitions > 0 && Known(run.Backend) && Known(run.HardwareKey)
            && IsUtc(run.StartedUtc) && run.StartedUtc > writeUtc && run.CompletedUtc is DateTime completed
            && IsUtc(completed) && completed >= run.StartedUtc && completed <= observedUtc;
        var measured = runs.Where(Measured).ToArray();
        ModelBenchmarkRun? latest = measured.OrderByDescending(run => run.CompletedUtc)
            .ThenByDescending(run => run.StartedUtc).FirstOrDefault();
        if (latest is null) return summary;

        bool SameCohort(ModelBenchmarkRun run) => run.Backend == latest.Backend && run.HardwareKey == latest.HardwareKey
            && run.GeneratedTokens == latest.GeneratedTokens && run.Repetitions == latest.Repetitions
            && string.Equals(run.ReportedBenchBuild, latest.ReportedBenchBuild, StringComparison.Ordinal);

        // A run ID is not a chronology witness. When the newest timestamps
        // tie across cohorts, do not choose a benchmark context arbitrarily.
        if (measured.Any(run => run.CompletedUtc == latest.CompletedUtc && run.StartedUtc == latest.StartedUtc
            && !SameCohort(run))) return summary;

        // Only these workload/device fields were actually captured. Do not treat
        // them as proof of the current driver, executable or file contents.
        double mean = 0;
        foreach (var run in measured)
        {
            if (!SameCohort(run)) continue;
            mean += (run.TokensPerSecond!.Value - mean) / ++summary.CompletedRunCount;
        }
        summary.AverageTokensPerSecond = mean;
        summary.ObservedInputFileStamp = currentFileObservation;
        summary.ReportedBenchBuild = latest.ReportedBenchBuild;
        summary.Backend = latest.Backend;
        summary.HardwareKey = latest.HardwareKey;
        summary.LastMeasuredUtc = latest.CompletedUtc;
        summary.MeasuredGeneratedTokens = latest.GeneratedTokens;
        summary.MeasuredRepetitions = latest.Repetitions;
        return summary;

        static bool IsUtc(DateTime time) => time.Kind == DateTimeKind.Utc && time.Ticks > 0;
        static bool Known(string? value) => value is { Length: > 0 and <= 256 }
            && !string.IsNullOrWhiteSpace(value) && !value.Any(char.IsControl)
            && !string.Equals(value.Trim(), "unknown", StringComparison.OrdinalIgnoreCase)
            && !value.TrimEnd().EndsWith("| unknown", StringComparison.OrdinalIgnoreCase)
            && !value.TrimEnd().EndsWith('|');
    }

    internal static bool MatchesInstalledSpeedObservation(ManagedModelInfo model, ModelBenchmarkSummary? summary) =>
        summary is { LastMeasuredUtc: not null, AverageTokensPerSecond: > 0 }
        && string.Equals(model.FilePath, summary.ModelPath, StringComparison.OrdinalIgnoreCase)
        && model.SizeBytes == summary.SizeBytes && model.LastWriteTimeUtc.Kind == DateTimeKind.Utc
        && model.LastWriteTimeUtc == summary.ObservedModelWriteUtc;

    internal static Dictionary<string, ModelBenchmarkSummary> UniqueInstalledSummariesByPath(
        IEnumerable<ModelBenchmarkSummary> summaries) =>
        summaries.Where(summary => !string.IsNullOrWhiteSpace(summary.ModelPath))
            .GroupBy(summary => summary.ModelPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.Take(2).ToArray())
            .Where(group => group.Length == 1)
            .ToDictionary(group => group[0].ModelPath, group => group[0], StringComparer.OrdinalIgnoreCase);

    // Reobserve file metadata before publishing a historical speed for the current model row.
    // This is not a content digest, immutable filesystem snapshot, or current runtime measurement.
    internal static bool MatchesCurrentInstalledSpeedObservation(
        ManagedModelInfo model, ModelBenchmarkSummary? summary, DateTime observedUtc)
    {
        if (model.SplitSet is not null || !MatchesInstalledSpeedObservation(model, summary)
            || observedUtc.Kind != DateTimeKind.Utc || summary is not
            {
                LastMeasuredUtc: { Kind: DateTimeKind.Utc } recorded, AverageTokensPerSecond: double rate,
                CompletedRunCount: > 0, ObservedInputFileStamp: { Length: > 0 } stamp
            } || !double.IsFinite(rate) || recorded <= model.LastWriteTimeUtc || recorded > observedUtc)
            return false;

        try
        {
            var file = new FileInfo(model.FilePath);
            return ModelBenchmarkInput.ReadSingleFileObservation(file) == stamp
                && file.Length == model.SizeBytes && file.LastWriteTimeUtc == model.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    internal static InstalledModelDecodeEvidence? DescribeInstalledDecodeEvidence(
        ManagedModelInfo model, ModelBenchmarkSummary summary, DateTime utcNow)
    {
        if (model.SplitSet is not null || !MatchesInstalledSpeedObservation(model, summary)
            || summary.AverageTokensPerSecond is not double rate || !double.IsFinite(rate)
            || summary is not { Backend: { } backend, HardwareKey: { } key, LastMeasuredUtc: { } recorded,
                MeasuredGeneratedTokens: int tokens, MeasuredRepetitions: int repetitions })
            return null;

        string prefix = backend + " | ";
        if (!key.StartsWith(prefix, StringComparison.Ordinal)) return null;
        var evidence = new InstalledModelDecodeEvidence(recorded, backend, key[prefix.Length..],
            tokens, repetitions, summary.CompletedRunCount);
        return evidence.CanPresent(utcNow, model.LastWriteTimeUtc, summary.LastMeasuredUtc) ? evidence : null;
    }

    internal double? GetCurrentSavedDecodeRate(string modelPath) =>
        ReadCurrentSavedDecodeRate(modelPath, path => _store.List(path));

    // The exact manual receipt is display-only, but should not attach an old
    // path-only average to a replacement. Read only the chosen file's history.
    internal static double? ReadCurrentSavedDecodeRate(string modelPath,
        Func<string, IReadOnlyList<ModelBenchmarkRun>> list)
    {
        try
        {
            var file = new FileInfo(modelPath);
            string? observation = ModelBenchmarkInput.ReadSingleFileObservation(file);
            if (observation is null) return null;
            var model = new ManagedModelInfo
            {
                FilePath = file.FullName, SizeBytes = file.Length, LastWriteTimeUtc = file.LastWriteTimeUtc
            };
            var runs = list(model.FilePath);
            DateTime observedUtc = DateTime.UtcNow;
            ModelBenchmarkSummary summary = DescribeSavedSpeed(model.FilePath, file.Name, model.SizeBytes,
                model.LastWriteTimeUtc, observedUtc, observation, runs);
            return MatchesCurrentInstalledSpeedObservation(model, summary, observedUtc)
                ? summary.AverageTokensPerSecond : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or Microsoft.Data.Sqlite.SqliteException)
        {
            // Diagnostics must not prevent the owner's exact choice from loading.
            return null;
        }
    }

    internal static string DescribeUsage(string path)
    {
        if (PathsMatch(path, LocalAiPaths.StandardModel)) return "standard";
        if (PathsMatch(path, LocalAiPaths.UncensoredModel)) return "uncensored";
        if (LocalAiPaths.IsFallbackOnlyModel(path)) return "fallback";
        return "installed";
    }

    private static int UsagePriority(string usage) => usage switch
    {
        "standard" => 0,
        "uncensored" => 1,
        "installed" => 2,
        "fallback" => 3,
        _ => 4
    };

    private static bool PathsMatch(string left, string right)
    {
        try { return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase); }
        catch { return string.Equals(left, right, StringComparison.OrdinalIgnoreCase); }
    }

    private async Task ExecuteAsync(string id, string path, ModelBenchmarkInput input, CancellationTokenSource cancellation)
    {
        try
        {
            await _queue.WaitAsync(cancellation.Token);
            try
            {
                using ModelBenchmarkInput.Lease lease = input.OpenLease(cancellation.Token);
                _store.MarkRunning(id, "Running native llama-bench (128 generated tokens × 3)…");
                cancellation.Token.ThrowIfCancellationRequested();
                ModelBenchmarkMeasurement result = await _runner.RunAsync(path, cancellation.Token);
                string? fileObservation = lease.CorroborateSingleFileObservation(cancellation.Token);
                _store.Complete(id, result.TokensPerSecond, result.GeneratedTokens,
                    result.Repetitions, result.Backend, result.HardwareKey, fileObservation, result.ReportedBenchBuild);
            }
            finally { _queue.Release(); }
        }
        catch (OperationCanceledException) { _store.Cancel(id); }
        catch (Exception ex) { _store.Fail(id, ex.Message); }
        finally
        {
            _active.TryRemove(id, out _);
            cancellation.Dispose();
        }
    }

    private static string ValidateModelPath(string modelPath)
    {
        if (string.IsNullOrWhiteSpace(modelPath)) throw new InvalidDataException("A model path is required.");
        string full = Path.GetFullPath(modelPath);
        if (!full.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Only GGUF text models can be benchmarked.");
        if (!File.Exists(full)) throw new FileNotFoundException("The model file was not found.", full);
        if (!IsInside(full, LocalAiPaths.ModelsPath) && !IsInside(full, ModelDownloadService.ModelsDirectory))
            throw new InvalidDataException("The model must be inside a configured PaRuX/LocalAI model directory.");
        return full;
    }

    private static bool IsInside(string path, string directory)
    {
        string root = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase);
    }

    private static void AddModels(Dictionary<string, (string Label, long Size, DateTime WriteUtc, string? Observation)> paths, string directory)
    {
        if (!Directory.Exists(directory)) return;
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*.gguf", SearchOption.TopDirectoryOnly))
            {
                string full = Path.GetFullPath(file);
                var info = new FileInfo(full);
                paths.TryAdd(full, (Path.GetFileNameWithoutExtension(full), info.Length, info.LastWriteTimeUtc, ModelBenchmarkInput.ReadSingleFileObservation(info)));
            }
        }
        catch { }
    }
}
