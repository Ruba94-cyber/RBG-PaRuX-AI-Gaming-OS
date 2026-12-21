using System.Diagnostics;
using System.Text;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Scoped resident Diffusers worker used for explicit warm measurements and future managed media
/// sessions. Residency never outlives the caller's exclusive media lease: disposing the session
/// unloads the pipeline/process, and cancellation or Gaming Mode kills the worker rather than
/// leaving GPU memory resident behind the coordinator's back.
/// </summary>
public sealed class ManagedDiffusersResidentSession : IAsyncDisposable
{
    public const string WorkerVersion = "2";
    internal const string WorkerWorkload = "text-to-image";
    internal const string WorkerArtifact = "image/png";

    private static readonly SemaphoreSlim SessionGate = new(1, 1);
    private static readonly TimeSpan ReadyTimeout = TimeSpan.FromMinutes(8);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    internal const int MaximumCommandCharacters = 64 * 1024;
    internal const int MaximumReplyCharacters = 16 * 1024;
    private static readonly TimeSpan RenderTimeout = TimeSpan.FromMinutes(25);

    private readonly LocalRuntimeService _runtime;
    private readonly MediaExecutionCoordinator.Lease _mediaLease;
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _disposeGate = new();
    private Task? _disposeTask;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private CancellationTokenRegistration _gamingRegistration;
    private bool _ownsSessionGate;
    private IDisposable? _benchmarkSnapshot;
    private volatile bool _disposed;
    private int _abortRequested;

    private static string Root => Path.Combine(PaRuXDataRoot.Path, "ai-runtimes", "media-diffusers-zimage");
    private static string VenvRoot => Path.Combine(Root, "venv");
    private static string ModelRoot => ManagedDiffusersImageEngine.ModelRoot;
    private static string OutputRoot => Path.Combine(PaRuXDataRoot.Path, "media", "diffusers-zimage");

    private ManagedDiffusersResidentSession(LocalRuntimeService runtime, MediaExecutionCoordinator.Lease mediaLease)
    {
        _runtime = runtime;
        _mediaLease = mediaLease;
    }

    public long LoadMilliseconds { get; private set; }
    public long LoadAllocatedBytes { get; private set; }
    public long LoadReservedBytes { get; private set; }
    public bool IsResident => !_disposed && Volatile.Read(ref _abortRequested) == 0 && _process is { HasExited: false } && _stdin != null && _stdout != null;

    internal static async Task<ManagedDiffusersResidentSession> StartAsync(
        LocalRuntimeService runtime,
        MediaExecutionCoordinator.Lease mediaLease,
        DiffusersBenchmarkSnapshot snapshot,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (runtime.GamingMode)
            throw new InvalidOperationException("Gaming Mode is active, so a resident media worker cannot start.");
        if (!MediaExecutionCoordinator.Current.IsCurrentMediaWriter(mediaLease, "benchmark:diffusers-cold-warm"))
            throw new InvalidOperationException("A resident media worker requires an active exclusive media lease.");

        ManagedMediaEngineStatus installed = new ManagedDiffusersImageEngine(runtime).GetStatus();
        if (!installed.Ready)
            throw new InvalidOperationException(installed.Detail ?? "The managed Diffusers engine is not installed.");

        await SessionGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var session = new ManagedDiffusersResidentSession(runtime, mediaLease) { _ownsSessionGate = true };
        try
        {
            session._benchmarkSnapshot = snapshot.Retain();
            await session.StartWorkerAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task<ResidentRenderResult> GenerateAsync(MediaJobRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ThrowIfDisposed();
        if (_runtime.GamingMode)
            throw new InvalidOperationException("Gaming Mode is active, so media generation is unavailable.");
        if (!string.Equals((request.Type ?? string.Empty).Trim(), "image", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The resident Diffusers worker supports text-to-image jobs only.");
        if (string.IsNullOrWhiteSpace(request.Prompt)) throw new InvalidDataException("A media prompt is required.");
        if (request.Prompt.Length > MaximumCommandCharacters)
            throw new InvalidDataException("The resident Diffusers prompt exceeds the command limit.");

        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            if (!IsResident || _stdin == null || _stdout == null)
                throw new InvalidOperationException("The resident Diffusers worker is not available.");

            int width = MediaGenerationService.NormalizeDimension(request.Width, 1024);
            int height = MediaGenerationService.NormalizeDimension(request.Height, 1024);
            int steps = Math.Clamp(request.Steps <= 0 ? 9 : request.Steps, 4, 60);
            long seed = request.Seed <= 0 ? Random.Shared.NextInt64(1, long.MaxValue) : request.Seed;
            long maxArtifactBytes = Math.Max(1,
                ExecutionProfileStore.Current.Get(ManagedDiffusersImageEngine.ModelId).Effective.Budget.MaxArtifactBytes);
            string requestId = Guid.NewGuid().ToString("N");
            string outputPath = Path.Combine(OutputRoot,
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-warm-" + Guid.NewGuid().ToString("N")[..8] + ".png");
            Directory.CreateDirectory(OutputRoot);

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(
                cancellationToken, _runtime.GamingCancellationToken, _stopping.Token);
            linked.CancelAfter(RenderTimeout);
            try
            {
                string command = JsonSerializer.Serialize(new
                {
                    apiVersion = WorkerVersion,
                    workload = WorkerWorkload,
                    artifact = WorkerArtifact,
                    id = requestId,
                    op = "generate",
                    prompt = request.Prompt.Trim(),
                    width,
                    height,
                    steps,
                    seed,
                    output = outputPath
                });
                await WriteCommandAsync(_stdin, command, linked.Token).ConfigureAwait(false);

                string line = await ReadEventAsync(_stdout, linked.Token).ConfigureAwait(false);
                using JsonDocument document = JsonDocument.Parse(line);
                WorkerTelemetry measurement = ReadRenderEvent(document.RootElement, requestId);

                byte[] bytes = await ManagedDiffusersImageArtifact.ReadBoundedAsync(outputPath, maxArtifactBytes, linked.Token)
                    .ConfigureAwait(false);
                ManagedDiffusersImageArtifact.RequireMatchingPng(bytes, width, height, maxArtifactBytes);
                var asset = new MediaAsset
                {
                    FileName = Path.GetFileName(outputPath),
                    MediaType = "image/png",
                    Base64Data = Convert.ToBase64String(bytes),
                    Seed = seed,
                    Width = width,
                    Height = height,
                    Steps = steps
                };
                linked.Token.ThrowIfCancellationRequested();
                return new ResidentRenderResult(
                    asset,
                    measurement.Milliseconds,
                    measurement.AllocatedBytes,
                    measurement.ReservedBytes);
            }
            catch (OperationCanceledException)
            {
                AbortWorker();
                throw;
            }
            catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException)
            {
                AbortWorker();
                throw new InvalidOperationException("Resident Diffusers protocol lost synchronization: " + ex.Message, ex);
            }
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private async Task StartWorkerAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        DiffusersResidentBootstrap.Prepared bootstrap = DiffusersResidentBootstrap.Prepare(PythonWorker);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(OutputRoot);

        string python = ManagedPythonRuntime.VenvPython(VenvRoot);
        if (!File.Exists(python)) throw new InvalidOperationException("The PaRuX Diffusers venv is unavailable.");
        var info = new ProcessStartInfo
        {
            FileName = python,
            WorkingDirectory = Root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        DiffusersResidentBootstrap.AddArguments(info, ModelRoot, bootstrap);
        ManagedPythonRuntime.ApplyEnvironment(info);
        info.Environment["HF_HOME"] = Path.Combine(Root, "hf-cache");
        info.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        info.Environment["HF_HUB_DISABLE_IMPLICIT_TOKEN"] = "1";
        info.Environment["HF_HUB_OFFLINE"] = "1";
        info.Environment["TRANSFORMERS_OFFLINE"] = "1";
        info.Environment["DO_NOT_TRACK"] = "1";
        info.Environment["TOKENIZERS_PARALLELISM"] = "false";

        var process = new Process { StartInfo = info };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Could not start the resident PaRuX Diffusers worker.");
        }
        _process = process;
        if (OperatingSystem.IsWindows() && !ChildProcessJob.Assign(process))
        {
            AbortWorker();
            throw new InvalidOperationException("The resident Diffusers worker could not be bound to the Windows process job.");
        }
        _stdin = process.StandardInput;
        _stdout = process.StandardOutput;
        _ = DrainErrorsAsync(process.StandardError.BaseStream);
        _gamingRegistration = _runtime.GamingCancellationToken.Register(
            static state => ((ManagedDiffusersResidentSession)state!).AbortWorker(), this);

        using var readyCts = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken, _runtime.GamingCancellationToken);
        readyCts.CancelAfter(ReadyTimeout);
        try
        {
            // Send only to the exact already-owned child's input before any job can be submitted.
            await DiffusersResidentBootstrap.WriteAsync(_stdin, bootstrap, readyCts.Token).ConfigureAwait(false);
            string line = await ReadEventAsync(_stdout, readyCts.Token).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(line);
            WorkerTelemetry measurement = ReadReadyEvent(document.RootElement);
            LoadMilliseconds = measurement.Milliseconds;
            LoadAllocatedBytes = measurement.AllocatedBytes;
            LoadReservedBytes = measurement.ReservedBytes;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_runtime.GamingMode)
        {
            AbortWorker();
            throw new TimeoutException("The resident PaRuX Diffusers worker did not become ready within eight minutes.");
        }
        catch
        {
            AbortWorker();
            throw;
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
            return new ValueTask(_disposeTask ??= DisposeWorkerAsync());
    }

    private async Task DisposeWorkerAsync()
    {
        _disposed = true;
        _stopping.Cancel();
        using var drainCts = new CancellationTokenSource(ShutdownTimeout);
        try { await _requestGate.WaitAsync(drainCts.Token).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            AbortWorker();
            throw QuarantineWorker();
        }

        try
        {
            Process? process = _process;
            if (process != null && !await StopAndConfirmAsync(
                () => process.HasExited, process.WaitForExitAsync, () => process.Kill(entireProcessTree: true),
                Volatile.Read(ref _abortRequested) == 0 ? _stdin : null, ShutdownTimeout).ConfigureAwait(false))
                throw QuarantineWorker();

            FinishStoppedWorker(process);
        }
        finally { _requestGate.Release(); }
    }

    private InvalidOperationException QuarantineWorker()
    {
        MediaExecutionCoordinator.Current.QuarantineMediaWriter(_mediaLease);
        Process? attributed = _process;
        if (attributed != null)
            _ = RecoverWhenStoppedAsync(attributed);
        return new InvalidOperationException("The resident Diffusers worker could not be confirmed stopped; GPU execution remains blocked.");
    }

    private async Task RecoverWhenStoppedAsync(Process attributed)
    {
        try
        {
            // Keep the original Process object. Never re-open a PID, which may
            // have been recycled. This background wait may stay pending and
            // makes no new termination attempt or GPU acquisition.
            await RecoverAfterExitAndDrainAsync(
                () => attributed.WaitForExitAsync(),
                _requestGate,
                () => ReferenceEquals(_process, attributed) && attributed.HasExited,
                () =>
                {
                    FinishStoppedWorker(attributed);
                    MediaExecutionCoordinator.Current.RecoverQuarantinedMediaWriter(_mediaLease);
                }).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsShutdownFailure(ex)) { /* remains quarantined */ }
    }

    internal static async Task RecoverAfterExitAndDrainAsync(
        Func<Task> waitForExit, SemaphoreSlim requestGate, Func<bool> confirmedOwnedExit, Action recover)
    {
        await waitForExit().ConfigureAwait(false);
        await requestGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (confirmedOwnedExit()) recover();
        }
        finally { requestGate.Release(); }
    }

    private void FinishStoppedWorker(Process? process)
    {
        _gamingRegistration.Dispose();
        process?.Dispose();
        _process = null;
        _stdin = null;
        _stdout = null;
        try { Interlocked.Exchange(ref _benchmarkSnapshot, null)?.Dispose(); }
        finally
        {
            if (_ownsSessionGate)
            {
                _ownsSessionGate = false;
                SessionGate.Release();
            }
        }
    }

    internal static async Task<bool> StopAndConfirmAsync(
        Func<bool> hasExited, Func<CancellationToken, Task> waitForExit, Action kill, TextWriter? writer, TimeSpan timeout)
    {
        using var shutdown = new CancellationTokenSource(timeout);
        try
        {
            if (hasExited()) return true;
            if (writer != null)
            {
                string command = JsonSerializer.Serialize(new
                {
                    apiVersion = WorkerVersion, workload = WorkerWorkload, artifact = WorkerArtifact, op = "shutdown"
                });
                await WriteCommandAsync(writer, command, shutdown.Token).ConfigureAwait(false);
            }
            await waitForExit(shutdown.Token).WaitAsync(shutdown.Token).ConfigureAwait(false);
            return hasExited();
        }
        catch (Exception ex) when (IsShutdownFailure(ex)) { }

        using var confirmation = new CancellationTokenSource(timeout);
        try
        {
            if (!hasExited())
            {
                // A failed termination request is not an exit signal. The independent
                // confirmation deadline applies even when process inspection stalls.
                await Task.Run(kill)
                    .WaitAsync(confirmation.Token).ConfigureAwait(false);
            }
            await waitForExit(confirmation.Token).WaitAsync(confirmation.Token).ConfigureAwait(false);
            return hasExited();
        }
        catch (Exception ex) when (IsShutdownFailure(ex))
        {
            try { return hasExited(); }
            catch (Exception check) when (IsShutdownFailure(check)) { return false; }
        }
    }

    private static bool IsShutdownFailure(Exception ex) =>
        ex is OperationCanceledException or IOException or InvalidOperationException
            or System.ComponentModel.Win32Exception or AggregateException or NotSupportedException;

    private void AbortWorker()
    {
        if (Interlocked.Exchange(ref _abortRequested, 1) != 0) return;
        Process? process = _process;
        if (process is null) return;
        // Gaming callbacks and request cancellation must not wait on process APIs.
        // Disposal independently verifies the same child exited.
        _ = Task.Run(() =>
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (Exception ex) when (IsShutdownFailure(ex)) { }
        });
    }

    internal static async Task<string> ReadEventAsync(TextReader reader, CancellationToken cancellationToken)
    {
        var line = new StringBuilder();
        var character = new char[1];
        while (true)
        {
            int read = await reader.ReadAsync(character.AsMemory(), cancellationToken).AsTask()
                .WaitAsync(cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new IOException("The resident Diffusers worker closed an incomplete protocol event.");
            if (character[0] == '\n') return line.ToString().TrimEnd('\r');
            if (line.Length == MaximumReplyCharacters)
                throw new InvalidDataException("The resident Diffusers worker exceeded the protocol event limit.");
            line.Append(character[0]);
        }
    }

    internal static async Task WriteCommandAsync(TextWriter writer, string command, CancellationToken cancellationToken)
    {
        if (command.Length > MaximumCommandCharacters)
            throw new InvalidDataException("The resident Diffusers command exceeds the protocol limit.");
        await writer.WriteLineAsync(command.AsMemory(), cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        await writer.FlushAsync(cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task DrainErrorsAsync(Stream stderr)
    {
        // Drain the pipe to prevent deadlock, without accumulating unbounded logs
        // or returning worker stderr (which may contain private paths) over HTTP.
        try { await stderr.CopyToAsync(Stream.Null).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(ManagedDiffusersResidentSession));
    }

    internal readonly record struct WorkerTelemetry(long Milliseconds, long AllocatedBytes, long ReservedBytes);

    internal static WorkerTelemetry ReadReadyEvent(JsonElement root)
    {
        RequireImageWorkerProtocol(root);
        if (ReadWorkerString(root, "type") != "ready")
            throw new InvalidDataException("Resident Diffusers worker did not emit a ready event.");
        if (ReadWorkerString(root, "modelRevision") != ManagedDiffusersImageEngine.ModelRevision)
            throw new InvalidDataException("Resident Diffusers worker model revision does not match the pinned engine revision.");
        return ReadWorkerTelemetry(root, "loadMilliseconds", "allocatedBytes", "reservedBytes");
    }

    internal static WorkerTelemetry ReadRenderEvent(JsonElement root, string requestId)
    {
        RequireImageWorkerProtocol(root);
        if (ReadWorkerString(root, "id") != requestId)
            throw new InvalidDataException("Resident Diffusers worker returned an event for the wrong request id.");
        string? type = ReadWorkerString(root, "type");
        if (type == "error")
            throw new InvalidOperationException("Resident Diffusers generation failed: " + Trim(ReadWorkerString(root, "error"), 1200));
        if (type != "done")
            throw new InvalidDataException("Resident Diffusers worker returned an unsupported event type.");
        return ReadWorkerTelemetry(root, "generationMilliseconds", "peakAllocatedBytes", "peakReservedBytes");
    }

    private static void RequireImageWorkerProtocol(JsonElement root)
    {
        if (ReadWorkerString(root, "apiVersion") != WorkerVersion
            || ReadWorkerString(root, "workload") != WorkerWorkload
            || ReadWorkerString(root, "artifact") != WorkerArtifact)
            throw new InvalidDataException("A versioned text-to-image PNG worker is required.");
    }

    private static WorkerTelemetry ReadWorkerTelemetry(JsonElement root, string time, string allocated, string reserved)
    {
        if (ReadWorkerProperty(root, "error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw InvalidWorkerEvidence();

        long milliseconds = ReadNonnegativeWorkerInteger(root, time);
        long allocatedBytes = ReadNonnegativeWorkerInteger(root, allocated);
        long reservedBytes = ReadNonnegativeWorkerInteger(root, reserved);
        if (reservedBytes < allocatedBytes) throw InvalidWorkerEvidence();
        return new(milliseconds, allocatedBytes, reservedBytes);
    }

    private static long ReadNonnegativeWorkerInteger(JsonElement root, string name)
    {
        JsonElement element = ReadWorkerProperty(root, name);
        if (element.ValueKind != JsonValueKind.Number || !element.TryGetInt64(out long value) || value < 0)
            throw InvalidWorkerEvidence();
        return value;
    }

    private static string? ReadWorkerString(JsonElement root, string name)
    {
        JsonElement element = ReadWorkerProperty(root, name);
        if (element.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        if (element.ValueKind != JsonValueKind.String) throw InvalidWorkerEvidence();
        try { return element.GetString(); }
        catch (InvalidOperationException) { throw InvalidWorkerEvidence(); }
    }

    private static JsonElement ReadWorkerProperty(JsonElement root, string canonical)
    {
        if (root.ValueKind != JsonValueKind.Object) throw InvalidWorkerEvidence();
        JsonElement result = default;
        foreach (JsonProperty property in root.EnumerateObject())
        {
            string name;
            try { name = property.Name; }
            catch (InvalidOperationException) { throw InvalidWorkerEvidence(); }
            if (!string.Equals(name, canonical, StringComparison.OrdinalIgnoreCase)) continue;
            if (name != canonical || result.ValueKind != JsonValueKind.Undefined)
                throw InvalidWorkerEvidence();
            result = property.Value;
        }
        return result;
    }

    private static InvalidDataException InvalidWorkerEvidence() =>
        new("Resident Diffusers worker returned missing, malformed or ambiguous protocol evidence.");

    private static string Trim(string? value, int max)
    {
        string text = (value ?? string.Empty).Trim();
        return text.Length <= max ? text : text[..max] + "…";
    }

    public sealed record ResidentRenderResult(
        MediaAsset Asset,
        long WorkerGenerationMilliseconds,
        long PeakAllocatedBytes,
        long PeakReservedBytes);

    internal const string PythonWorker = """
import json
import os
import sys
import time
import traceback

os.environ["HF_HUB_OFFLINE"] = "1"
os.environ["TRANSFORMERS_OFFLINE"] = "1"
os.environ["HF_HUB_DISABLE_TELEMETRY"] = "1"
os.environ["DO_NOT_TRACK"] = "1"
os.environ["TOKENIZERS_PARALLELISM"] = "false"


API_VERSION = "2"
WORKLOAD = "text-to-image"
ARTIFACT = "image/png"


def emit(payload):
    envelope = {"apiVersion": API_VERSION, "workload": WORKLOAD, "artifact": ARTIFACT}
    envelope.update(payload)
    print(json.dumps(envelope, separators=(",", ":")), flush=True)


def distinct_object(pairs):
    result = {}
    seen = set()
    for key, value in pairs:
        folded = key.casefold()
        if folded in seen:
            raise ValueError("ambiguous worker command fields")
        seen.add(folded)
        result[key] = value
    return result


def main():
    if len(sys.argv) != 2:
        raise SystemExit("usage: resident-worker.py <model-dir>")

    import torch
    from diffusers import ZImagePipeline

    if not torch.cuda.is_available():
        raise RuntimeError("CUDA is not available to the resident PaRuX Diffusers worker")

    model_dir = sys.argv[1]
    load_started = time.perf_counter()
    pipe = ZImagePipeline.from_pretrained(
        model_dir,
        dtype=torch.bfloat16,
        local_files_only=True,
        use_safetensors=True,
        device_map="cuda",
    )
    torch.cuda.synchronize()
    emit({
        "type": "ready",
        "modelRevision": "f332072aa78be7aecdf3ee76d5c247082da564a6",
        "loadMilliseconds": round((time.perf_counter() - load_started) * 1000),
        "allocatedBytes": int(torch.cuda.memory_allocated()),
        "reservedBytes": int(torch.cuda.memory_reserved()),
    })

    for raw in sys.stdin:
        command = {}
        if not raw.strip():
            continue
        try:
            parsed = json.loads(raw, object_pairs_hook=distinct_object)
            if not isinstance(parsed, dict):
                raise ValueError("invalid worker command")
            command = parsed
            if (command.get("apiVersion") != API_VERSION or command.get("workload") != WORKLOAD
                    or command.get("artifact") != ARTIFACT):
                raise ValueError("unsupported image worker protocol")
            op = command.get("op")
            if op == "shutdown":
                emit({"type": "stopped"})
                return
            if op != "generate":
                raise ValueError("unsupported worker operation")

            request_id = str(command.get("id", ""))
            if not request_id:
                raise ValueError("missing request id")
            torch.cuda.reset_peak_memory_stats()
            started = time.perf_counter()
            generator = torch.Generator(device="cuda").manual_seed(int(command["seed"]))
            result = pipe(
                str(command["prompt"]),
                width=int(command["width"]),
                height=int(command["height"]),
                num_inference_steps=int(command["steps"]),
                guidance_scale=0.0,
                max_sequence_length=1024,
                generator=generator,
            )
            result.images[0].save(str(command["output"]), format="PNG", optimize=False)
            torch.cuda.synchronize()
            emit({
                "id": request_id,
                "type": "done",
                "generationMilliseconds": round((time.perf_counter() - started) * 1000),
                "peakAllocatedBytes": int(torch.cuda.max_memory_allocated()),
                "peakReservedBytes": int(torch.cuda.max_memory_reserved()),
            })
        except Exception as exc:
            emit({
                "id": str(command.get("id", "")),
                "type": "error",
                "error": str(exc),
            })


if __name__ == "__main__":
    try:
        main()
    except Exception:
        traceback.print_exc(file=sys.stderr)
        raise
""";
}
