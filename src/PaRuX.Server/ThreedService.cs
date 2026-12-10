using System.Diagnostics;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>
/// Local image-to-3D draft mesh generation in a PaRuX-managed Python environment outside the repo.
/// No system Python or user-installed uv is required.
/// </summary>
public sealed class ThreedService
{
    private readonly InternetSettingsService _internet;

    public ThreedService(InternetSettingsService internet) => _internet = internet;

    private static string RuntimeRoot => Path.Combine(
        PaRuX.Contracts.PaRuXDataRoot.Path, "ai-runtimes", "3d-studio");

    private static string VenvRoot => Path.Combine(RuntimeRoot, ".venv");
    private static string VenvPython => ManagedPythonRuntime.VenvPython(VenvRoot);
    private static bool HasManagedRuntime => ManagedPythonRuntime.IsManagedVenv(VenvRoot) && File.Exists(VenvPython);
    private static string LastErrorPath => Path.Combine(RuntimeRoot, "last-install-error.txt");

    internal const int DepthCacheUnavailableExitCode = 18;
    internal const string DepthCacheUnavailableMessage =
        "The exact cached depth model is missing, could not be verified, or could not be loaded. Image-to-3D does not download model files automatically.";

    private const string ManagedDepthInvalidMessage =
        "The imported depth model could not be verified. No cached model was substituted and no files were downloaded.";

    // Build the embedded legacy manifest from the same existing local identity as Desktop import and Core staging.
    private static readonly string DepthCacheProbeCode = FormattableString.Invariant($$"""
import hashlib
import os
from pathlib import Path
import shutil
import stat
import tempfile

_DEPTH_REVISION = '{{LocalDepthPack.Revision}}'
_DEPTH_REPO_DIRECTORY = 'models--depth-anything--Depth-Anything-V2-Small-hf'
_DEPTH_ASSETS = {
{{string.Join(",\n", LocalDepthPack.Assets.Select(asset =>
    FormattableString.Invariant($"    '{asset.Name}': ({asset.Length}, '{asset.Digest}', {(asset.IsLfs ? "True" : "False")})")))}}
}
""") + """


def _hex_component(value, length):
    return len(value) == length and all(ch in '0123456789abcdef' for ch in value)


def _depth_inputs(cache_root, assets=_DEPTH_ASSETS):
    try:
        cache = Path(cache_root).resolve(strict=True)
        repo = cache / _DEPTH_REPO_DIRECTORY
        snapshot = repo / 'snapshots' / _DEPTH_REVISION
        if not snapshot.is_dir() or snapshot.resolve(strict=True) != snapshot:
            return None

        inputs = {}
        for file_name, (length, digest, _) in assets.items():
            entry = snapshot / file_name
            actual = entry.resolve(strict=True)
            if actual != entry:
                blobs = repo / 'blobs'
                if not entry.is_symlink() or blobs.resolve(strict=True) != blobs:
                    return None
                declared_target = Path(os.path.abspath(entry.parent / os.readlink(entry)))
                if declared_target != blobs / digest:
                    return None
                if actual != declared_target:
                    # Recent Hub clients may deduplicate the repo blob into the
                    # cache-wide shared blob store. An arbitrary external link
                    # is not a cache input, even if its file size happens to fit.
                    if not declared_target.is_symlink():
                        return None
                    shared = cache / 'blobs'
                    if shared.resolve(strict=True) != shared:
                        return None
                    parts = actual.relative_to(shared).parts
                    if (len(parts) != 2 or not _hex_component(parts[0], 2)
                            or not _hex_component(parts[1], 64) or not parts[1].startswith(parts[0])):
                        return None
            info = actual.stat()
            if not stat.S_ISREG(info.st_mode) or info.st_size != length:
                return None
            inputs[file_name] = actual
        return inputs
    except (OSError, RuntimeError, ValueError):
        return None


def _depth_inventory_stamp(inputs):
    if inputs is None:
        return None
    try:
        stamp = hashlib.sha256()
        for name, path in inputs.items():
            info = path.stat()
            record = (name, str(path), info.st_size, info.st_mtime_ns, info.st_ctime_ns,
                      info.st_dev, info.st_ino)
            stamp.update(repr(record).encode('utf-8'))
        return stamp.hexdigest()
    except (OSError, UnicodeError):
        return None


def _read_checked_depth_input(source, length, digest, lfs, destination=None):
    expected = hashlib.sha256() if lfs else hashlib.sha1(usedforsecurity=False)
    if not lfs:
        expected.update(f'blob {length}\0'.encode('ascii'))
    flags = os.O_RDONLY | getattr(os, 'O_BINARY', 0) | getattr(os, 'O_NONBLOCK', 0) | getattr(os, 'O_NOFOLLOW', 0)
    with os.fdopen(os.open(source, flags), 'rb') as original:
        info = os.fstat(original.fileno())
        if not stat.S_ISREG(info.st_mode) or info.st_size != length:
            return False
        remaining = length
        while remaining:
            chunk = original.read(min(128 * 1024, remaining))
            if not chunk:
                return False
            expected.update(chunk)
            if destination is not None:
                destination.write(chunk)
            remaining -= len(chunk)
        return not original.read(1) and expected.hexdigest() == digest


def _verify_depth_snapshot(cache_root, assets=_DEPTH_ASSETS):
    inputs = _depth_inputs(cache_root, assets)
    try:
        return inputs is not None and all(
            _read_checked_depth_input(inputs[name], length, digest, lfs)
            for name, (length, digest, lfs) in assets.items()
        )
    except (OSError, ValueError):
        return False


def _stage_depth_snapshot(cache_root, work_root, assets=_DEPTH_ASSETS):
    inputs = _depth_inputs(cache_root, assets)
    if inputs is None:
        return None

    # PaRuX supplies its private per-run working directory. Load the verified
    # copies, not a mutable user cache path which might change after checking.
    staging = Path(tempfile.mkdtemp(prefix='depth-model-', dir=work_root))
    complete = False
    try:
        for name, (length, digest, lfs) in assets.items():
            with (staging / name).open('xb') as private:
                if not _read_checked_depth_input(inputs[name], length, digest, lfs, private):
                    return None
        complete = True
        return staging
    except (OSError, ValueError):
        return None
    finally:
        if not complete:
            shutil.rmtree(staging, ignore_errors=True)
""";
    private const string RuntimeStatusSource = """
import torch, transformers, trimesh
print('PARUX_STATUS:' + torch.__version__)
print('PARUX_CUDA:' + str(torch.cuda.is_available()))
""";
    private static readonly string LegacyStatusSource = DepthCacheProbeCode + "\n" + RuntimeStatusSource + @"
from huggingface_hub.constants import HF_HUB_CACHE
inputs = _depth_inputs(HF_HUB_CACHE)
print('PARUX_DEPTH_CACHE:' + str(inputs is not None))
stamp = _depth_inventory_stamp(inputs)
if stamp is not None:
    print('PARUX_DEPTH_INVENTORY:' + stamp)
";

    private static readonly string DepthIntegritySource = DepthCacheProbeCode + @"
from huggingface_hub.constants import HF_HUB_CACHE
print('PARUX_DEPTH_VERIFIED:' + str(_verify_depth_snapshot(HF_HUB_CACHE)))
";

    internal async Task<bool> VerifyDepthInputsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!HasManagedRuntime) return false;
        if (LocalDepthPackStorage.IsSelected())
        {
            try
            {
                return await RunLocalDepthIoAsync(async token =>
                {
                    await LocalDepthPackStorage.VerifyAsync(token).ConfigureAwait(false);
                    return true;
                }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            { return false; }
        }
        (int exitCode, string stdout, _) = await RunDepthCacheOnlyProcessAsync(VenvPython,
            ["-I", "-X", "utf8", "-c", DepthIntegritySource], ct, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        return exitCode == 0 && HasVerifiedDepthStatus(stdout);
    }

    internal static bool HasVerifiedDepthStatus(string stdout)
    {
        const string prefix = "PARUX_DEPTH_VERIFIED:";
        string[] observations = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.StartsWith(prefix, StringComparison.Ordinal)).Take(2).ToArray();
        return observations.Length == 1 && string.Equals(observations[0], prefix + "True", StringComparison.Ordinal);
    }

    public Task<ThreedEngineStatus> GetStatusAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return GetStatusAsync(LocalDepthPackStorage.IsSelected(), ct);
    }

    internal async Task<ThreedEngineStatus> GetStatusAsync(bool managed, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? lastError = File.Exists(LastErrorPath) ? await File.ReadAllTextAsync(LastErrorPath, ct) : null;
        if (!HasManagedRuntime) return Unavailable(lastError);
        try
        {
            (int exitCode, string stdout, _) = await RunDepthCacheOnlyProcessAsync(VenvPython,
                ["-I", "-X", "utf8", "-c", managed ? RuntimeStatusSource : LegacyStatusSource], ct, TimeSpan.FromSeconds(60));
            ThreedEngineStatus status = ParseDependencyProbe(exitCode, stdout, lastError);
            status.ManagedDepthPackSelected = managed;
            if (managed && status.Installed)
            {
                status.DepthInventoryStamp = LocalDepthPackStorage.ReadInventoryStamp();
                status.DepthCacheDetected = status.DepthInventoryStamp is not null;
            }
            return status;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex) { return Unavailable(ex.Message); }
        catch { return Unavailable(lastError); }

        ThreedEngineStatus Unavailable(string? error) => new()
        {
            ManagedDepthPackSelected = managed, LastError = error
        };
    }

    internal static ThreedEngineStatus ParseDependencyProbe(int exitCode, string stdout, string? lastError)
    {
        string[] lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        const string torchMarker = "PARUX_STATUS:";
        string? versionLine = lines.FirstOrDefault(line => line.StartsWith(torchMarker, StringComparison.Ordinal));
        bool cuda = lines.Contains("PARUX_CUDA:True", StringComparer.Ordinal);
        bool cpu = lines.Contains("PARUX_CUDA:False", StringComparer.Ordinal);
        bool installed = exitCode == 0 && versionLine is not null && versionLine.Length > torchMarker.Length
            && cuda != cpu;
        bool found = lines.Contains("PARUX_DEPTH_CACHE:True", StringComparer.Ordinal);
        bool missing = lines.Contains("PARUX_DEPTH_CACHE:False", StringComparer.Ordinal);
        const string inventoryMarker = "PARUX_DEPTH_INVENTORY:";
        string[] stamps = lines.Where(line => line.StartsWith(inventoryMarker, StringComparison.Ordinal))
            .Take(2).Select(line => line[inventoryMarker.Length..]).ToArray();
        return new ThreedEngineStatus
        {
            Installed = installed,
            TorchVersion = installed ? versionLine![torchMarker.Length..] : null,
            CudaVerified = installed && cuda,
            DepthCacheDetected = installed && found != missing ? found : null,
            DepthInventoryStamp = installed && found && !missing && stamps.Length == 1
                && stamps[0].Length == 64 && stamps[0].All(Uri.IsHexDigit) ? stamps[0] : null,
            LastError = installed ? null : lastError
        };
    }

    internal Func<CancellationToken, Task<TorchHardwareProfile>> DetectInstallHardware { get; init; } =
        TorchInstallHardwareDetector.DetectAsync;

    public Task<string> InstallEngineAsync(CancellationToken ct) => InstallEngineAsync(ct, expectedEpoch: null);

    internal async Task<string> InstallEngineAsync(CancellationToken ct, CancellationToken? expectedEpoch)
    {
        RuntimeDependencyInternetAdmission? admission = RuntimeDependencyInternetAdmission.Capture(_internet, expectedEpoch);
        if (admission == null)
            throw new InvalidOperationException(expectedEpoch is not null
                ? "Internet permission changed. Review the current media setup before retrying; the previous setup will not resume automatically."
                : "3D runtime setup needs explicitly enabled Internet access. The existing offline runtime is unchanged.");
        using var installation = CancellationTokenSource.CreateLinkedTokenSource(ct, admission.Epoch);
        ct.ThrowIfCancellationRequested();
        if (!admission.IsCurrent)
            throw new InvalidOperationException("Internet access was switched off; 3D runtime setup did not start.");
        Directory.CreateDirectory(RuntimeRoot);
        var log = new System.Text.StringBuilder();
        try
        {
            TorchHardwareProfile torchHardware = await DetectInstallHardware(installation.Token).ConfigureAwait(false);
            TorchInstallChannelPlan torchPlan = TorchInstallChannelPolicy.Select(torchHardware);
            if (!torchPlan.CanInstall) throw new InvalidOperationException(torchPlan.Reason);

            await ManagedPythonRuntime.EnsureVenvAsync(VenvRoot, ManagedPythonRuntime.DefaultPythonVersion, installation.Token, admission)
                .ConfigureAwait(false);
            log.AppendLine(torchPlan.Reason);
            log.Append(await ManagedPythonRuntime.PipInstallAsync(
                VenvRoot,
                torchPlan.PipArguments,
                installation.Token, TimeSpan.FromMinutes(15), null, admission).ConfigureAwait(false));
            log.Append(await ManagedPythonRuntime.PipInstallAsync(
                VenvRoot,
                ManagedRequirementLocks.ArgumentsFor("threed"),
                installation.Token, TimeSpan.FromMinutes(10), null, admission).ConfigureAwait(false));

            installation.Token.ThrowIfCancellationRequested();
            if (!admission.IsCurrent) throw new InvalidOperationException("Internet permission changed during 3D runtime setup.");
            try { File.Delete(LastErrorPath); } catch { }
            return log.ToString();
        }
        catch (Exception ex) when (ex is (OperationCanceledException or InvalidOperationException)
            && !ct.IsCancellationRequested && !admission.IsCurrent)
        {
            throw new InvalidOperationException("Internet access was switched off; 3D runtime setup stopped.");
        }
        catch (Exception ex)
        {
            string detail = Trim(ex.Message);
            try { await File.WriteAllTextAsync(LastErrorPath, detail, ct); } catch { }
            throw;
        }
    }

    public async Task<ThreedGenerateResponse> GenerateAsync(ThreedGenerateRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();
        ThreedImageSource source = ThreedImageSource.Read(request.SourceImageBase64);
        if (!HasManagedRuntime) throw new InvalidOperationException("The PaRuX-managed 3D Studio runtime is unavailable.");

        DirectoryInfo work = Directory.CreateTempSubdirectory("parux-3d-");
        try
        {
            string imagePath = Path.Combine(work.FullName, "source" + source.Extension);
            string outputPath = Path.Combine(work.FullName, "result.glb");
            string scriptPath = Path.Combine(work.FullName, "depth_worker.py");
            bool managed = LocalDepthPackStorage.IsSelected();
            if (managed)
            {
                try
                {
                    string staged = await RunLocalDepthIoAsync(
                        token => LocalDepthPackStorage.StageForRunAsync(work.FullName, token), ct).ConfigureAwait(false);
                    if (!string.Equals(staged, Path.Combine(work.FullName, "depth-model"), StringComparison.Ordinal))
                        throw new InvalidDataException();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                { throw new InvalidOperationException(ManagedDepthInvalidMessage); }
            }

            await File.WriteAllBytesAsync(imagePath, source.Bytes, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(scriptPath, ScriptSource, ct).ConfigureAwait(false);
            string[] arguments = ["-I", "-X", "utf8", scriptPath, imagePath, outputPath,
                request.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture)];
            if (managed) arguments = [..arguments, "--managed"];
            (int exitCode, string stdout, string stderr) = await RunDepthCacheOnlyProcessAsync(VenvPython,
                arguments, ct, TimeSpan.FromMinutes(4));
            if (exitCode == DepthCacheUnavailableExitCode)
                throw new InvalidOperationException(managed ? ManagedDepthInvalidMessage : DepthCacheUnavailableMessage);
            if (exitCode != 0)
            {
                string detail = Trim(stderr.Length > 0 ? stderr : stdout);
                try { await File.WriteAllTextAsync(LastErrorPath, detail, ct); } catch { }
                throw new InvalidOperationException("3D generation failed: " + detail);
            }
            if (!File.Exists(outputPath)) throw new InvalidOperationException("The 3D engine produced no output file.");

            JsonElement result = ParseLastJsonObject(stdout);
            byte[] bytes = await ThreedGeneratedGlb.ReadAsync(outputPath, ct).ConfigureAwait(false);
            return new ThreedGenerateResponse
            {
                FileName = "model_" + Guid.NewGuid().ToString("N")[..8] + ".glb",
                MediaType = "model/gltf-binary",
                Base64Data = Convert.ToBase64String(bytes),
                DurationSeconds = result.TryGetProperty("duration", out JsonElement dur) ? dur.GetDouble() : 0
            };
        }
        finally
        {
            try { work.Delete(recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static Task<T> RunLocalDepthIoAsync<T>(Func<CancellationToken, Task<T>> operation, CancellationToken ct)
    {
        return GamingChildGate.Ambient is { } gaming
            ? gaming.RunAsync(ct, (token, _) => RunAsync(token))
            : RunAsync(ct);

        async Task<T> RunAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            T result = await operation(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return result;
        }
    }

    private static JsonElement ParseLastJsonObject(string output)
    {
        foreach (string line in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Reverse())
        {
            string candidate = line.Trim();
            if (!candidate.StartsWith('{') || !candidate.EndsWith('}')) continue;
            try { return JsonDocument.Parse(candidate).RootElement.Clone(); } catch (JsonException) { }
        }
        throw new InvalidDataException("The 3D engine returned an unreadable result.");
    }

    internal Task<(int ExitCode, string Stdout, string Stderr)> RunDepthCacheOnlyProcessAsync(
        string fileName, IReadOnlyList<string> arguments, CancellationToken ct, TimeSpan timeout) =>
        RunCapturedAsync(fileName, arguments, ct, timeout, onlyLocalProbe: true);

    internal async Task<(int ExitCode, string Stdout, string Stderr)> RunCapturedAsync(
        string fileName, IReadOnlyList<string> arguments, CancellationToken ct, TimeSpan timeout,
        string? workingDirectory = null, Dictionary<string, string>? env = null, bool onlyLocalProbe = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (string argument in arguments) psi.ArgumentList.Add(argument);
        if (workingDirectory != null) psi.WorkingDirectory = workingDirectory;
        if (env != null) foreach (KeyValuePair<string, string> kv in env) psi.Environment[kv.Key] = kv.Value;
        var scope = MediaModelChildEnvironment.Capture(_internet, onlyLocalProbe);
        MediaModelChildEnvironment.Apply(psi, scope.CacheOnly);
        using var networkScope = CancellationTokenSource.CreateLinkedTokenSource(ct, scope.SwitchOff);
        using var process = new Process { StartInfo = psi };
        // Gaming hard-off: refused (typed) while Gaming is active, registered so a Gaming start kills it.
        using GamingChildLease gaming = StartChild();
        ChildProcessJob.Assign(process);
        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
        Task<string> stderrTask = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(timeout);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(gaming.Token, deadline.Token);
        try { await process.WaitForExitAsync(wait.Token); }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            gaming.ThrowIfGamingInterrupted();
            ct.ThrowIfCancellationRequested();
            if (scope.SwitchOff.IsCancellationRequested) throw InternetWasDisabled();
            if (deadline.IsCancellationRequested)
                throw new TimeoutException("The 3D worker did not finish in time.");
            throw;
        }
        if (process.ExitCode != 0) gaming.ThrowIfGamingInterrupted();
        if (!ct.IsCancellationRequested && scope.SwitchOff.IsCancellationRequested) throw InternetWasDisabled();
        return (process.ExitCode, await stdoutTask, await stderrTask);

        GamingChildLease StartChild()
        {
            try
            {
                networkScope.Token.ThrowIfCancellationRequested();
                return scope.CacheOnly
                    ? GamingChildGate.StartOwned(process, networkScope.Token)
                    : _internet.UseEnabledEpoch(scope.SwitchOff, () =>
                        GamingChildGate.StartOwned(process, networkScope.Token));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && scope.SwitchOff.IsCancellationRequested)
            {
                throw InternetWasDisabled();
            }
        }

        static InvalidOperationException InternetWasDisabled() =>
            new("Internet access was switched off; the network-capable 3D worker stopped.");
    }

    private static string Trim(string value)
    {
        value = value.Trim();
        return value.Length <= 2000 ? value : "…" + value[^2000..];
    }

    private static readonly string ScriptSource = FormattableString.Invariant($@"
import sys, json, time
{DepthCacheProbeCode}

image_path = sys.argv[1]
output_path = sys.argv[2]
start = time.monotonic()
if len(sys.argv) == 5 and sys.argv[4] == '--managed':
    # Core verified and copied the exact three inputs into its private run directory.
    snapshot = Path(output_path).parent / 'depth-model'
    if not snapshot.is_dir():
        sys.exit({DepthCacheUnavailableExitCode})
else:
    from huggingface_hub.constants import HF_HUB_CACHE
    snapshot = _stage_depth_snapshot(HF_HUB_CACHE, Path(output_path).parent)
if snapshot is None:
    sys.exit({DepthCacheUnavailableExitCode})

import numpy as np
from PIL import Image
import torch
from transformers import AutoImageProcessor, AutoModelForDepthEstimation, DepthEstimationPipeline
import trimesh

max_dim = {ThreedImageSource.RasterEdge}
with Image.open(image_path, formats=('PNG', 'JPEG', 'WEBP', 'BMP')) as source:
    w, h = source.size
    if w < 2 or h < 2 or max(w, h) > {ThreedImageSource.MaximumSide} or w * h > {ThreedImageSource.MaximumPixels}:
        raise ValueError('The 3D source image dimensions are outside the supported range.')
    if min(w, h) * max_dim < 2 * max(w, h):
        raise ValueError('The 3D source image is too narrow to form a mesh.')
    image = source.convert('RGB')
if max(w, h) > max_dim:
    longest = max(w, h)
    w, h = w * max_dim // longest, h * max_dim // longest
    image = image.resize((w, h))

device = 0 if torch.cuda.is_available() else -1
try:
    processor = AutoImageProcessor.from_pretrained(snapshot, local_files_only=True, trust_remote_code=False, token=False)
    model = AutoModelForDepthEstimation.from_pretrained(snapshot, local_files_only=True,
                                                       use_safetensors=True, trust_remote_code=False, token=False)
except (OSError, ValueError):
    sys.exit({DepthCacheUnavailableExitCode})
depth_pipe = DepthEstimationPipeline(model=model, image_processor=processor, task='depth-estimation', device=device)
result = depth_pipe(image)
depth = np.array(result['depth'], dtype=np.float32)
# PARUX_RELIEF_GRID_BEGIN
if depth.shape != (h, w) or not np.isfinite(depth).all():
    raise ValueError('The depth worker returned a grid that does not match the source raster.')
depth_range = depth.max() - depth.min()
depth = (depth - depth.min()) / depth_range if depth_range > 1e-6 else np.zeros_like(depth)

step = max(1, w // 400)
xs = np.arange(0, w, step)
ys = np.arange(0, h, step)
gw, gh = len(xs), len(ys)
scale_dim = max(w, h)
relief_strength = 0.35

# Preserve row-major vertices, the existing UVs and the triangle order. The
# float64 intermediates reproduce the scalar calculation before float32 storage.
vertices = np.empty((gh, gw, 3), dtype=np.float32)
vertices[:, :, 0] = (xs - w / 2) / scale_dim
vertices[:, :, 1] = (-(ys - h / 2) / scale_dim)[:, None]
vertices[:, :, 2] = depth[np.ix_(ys, xs)].astype(np.float64) * relief_strength
vertices = vertices.reshape(-1, 3)

uvs = np.empty((gh, gw, 2), dtype=np.float32)
uvs[:, :, 0] = xs / w
uvs[:, :, 1] = (1 - ys / h)[:, None]
uvs = uvs.reshape(-1, 2)

indices = np.arange(gw * gh, dtype=np.int64).reshape(gh, gw)
a, b = indices[:-1, :-1], indices[:-1, 1:]
c, d = indices[1:, :-1], indices[1:, 1:]
faces = np.empty((gh - 1, gw - 1, 2, 3), dtype=np.int64)
faces[:, :, 0, 0], faces[:, :, 0, 1], faces[:, :, 0, 2] = a, b, c
faces[:, :, 1, 0], faces[:, :, 1, 1], faces[:, :, 1, 2] = b, d, c
faces = faces.reshape(-1, 3)
# PARUX_RELIEF_GRID_END

material = trimesh.visual.material.PBRMaterial(baseColorTexture=image)
visual = trimesh.visual.TextureVisuals(uv=uvs, material=material)
mesh = trimesh.Trimesh(vertices=vertices, faces=faces, visual=visual, process=False)
mesh.export(output_path)

elapsed = time.monotonic() - start
print(json.dumps(dict(duration=elapsed)))
");
}
