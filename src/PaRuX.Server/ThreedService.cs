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
    private static string LastErrorPath => Path.Combine(RuntimeRoot, "last-install-error.txt");

    internal const int DepthCacheUnavailableExitCode = 18;
    internal const string DepthCacheUnavailableMessage =
        "No compatible cached depth model could be loaded. Image-to-3D does not download model files automatically.";

    // Reuse a single existing snapshot for the legacy worker, without resolving or installing
    // model files. The check is cache presence only, not a publisher-integrity attestation.
    private const string DepthCacheProbeCode = @"
from pathlib import Path
from huggingface_hub import snapshot_download
from huggingface_hub.errors import LocalEntryNotFoundError

def find_cached_depth_snapshot():
    required = ('config.json', 'preprocessor_config.json', 'model.safetensors')
    try:
        path = Path(snapshot_download(repo_id='depth-anything/Depth-Anything-V2-Small-hf',
                                      local_files_only=True, token=False, allow_patterns=list(required)))
        return path if all((path / name).is_file() and (path / name).stat().st_size > 0
                           for name in required) else None
    except (LocalEntryNotFoundError, OSError):
        return None
";
    private const string StatusSource = DepthCacheProbeCode + @"
import torch, transformers, trimesh
print('PARUX_STATUS:' + torch.__version__)
print('PARUX_CUDA:' + str(torch.cuda.is_available()))
print('PARUX_DEPTH_CACHE:' + str(find_cached_depth_snapshot() is not None))
";

    public async Task<ThreedEngineStatus> GetStatusAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string? lastError = File.Exists(LastErrorPath) ? await File.ReadAllTextAsync(LastErrorPath, ct) : null;
        if (!File.Exists(VenvPython)) return new ThreedEngineStatus { Installed = false, LastError = lastError };
        try
        {
            (int exitCode, string stdout, _) = await RunDepthCacheOnlyProcessAsync(VenvPython,
                "-c \"" + StatusSource + "\"", ct, TimeSpan.FromSeconds(60));
            return ParseDependencyProbe(exitCode, stdout, lastError);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            return new ThreedEngineStatus { Installed = false, LastError = ex.Message };
        }
        catch
        {
            return new ThreedEngineStatus { Installed = false, LastError = lastError };
        }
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
        return new ThreedEngineStatus
        {
            Installed = installed,
            TorchVersion = installed ? versionLine![torchMarker.Length..] : null,
            CudaVerified = installed && cuda,
            DepthCacheDetected = installed && found != missing ? found : null,
            LastError = installed ? null : lastError
        };
    }

    public async Task<string> InstallEngineAsync(CancellationToken ct)
    {
        var scope = MediaModelChildEnvironment.Capture(_internet);
        if (scope.CacheOnly)
            throw new InvalidOperationException("3D runtime setup needs explicitly enabled Internet access. The existing offline runtime is unchanged.");
        using var installation = CancellationTokenSource.CreateLinkedTokenSource(ct, scope.SwitchOff);
        ct.ThrowIfCancellationRequested();
        if (scope.SwitchOff.IsCancellationRequested)
            throw new InvalidOperationException("Internet access was switched off; 3D runtime setup did not start.");
        Directory.CreateDirectory(RuntimeRoot);
        var log = new System.Text.StringBuilder();
        try
        {
            TorchHardwareProfile torchHardware = await TorchInstallHardwareDetector.DetectAsync(installation.Token).ConfigureAwait(false);
            TorchInstallChannelPlan torchPlan = TorchInstallChannelPolicy.Select(torchHardware);
            if (!torchPlan.CanInstall) throw new InvalidOperationException(torchPlan.Reason);

            await ManagedPythonRuntime.EnsureVenvAsync(VenvRoot, ManagedPythonRuntime.DefaultPythonVersion, installation.Token)
                .ConfigureAwait(false);
            log.AppendLine(torchPlan.Reason);
            log.Append(await ManagedPythonRuntime.PipInstallAsync(
                VenvRoot,
                torchPlan.PipArguments,
                installation.Token, TimeSpan.FromMinutes(15)).ConfigureAwait(false));
            log.Append(await ManagedPythonRuntime.PipInstallAsync(
                VenvRoot,
                ManagedRequirementLocks.ArgumentsFor("threed"),
                installation.Token, TimeSpan.FromMinutes(10)).ConfigureAwait(false));

            try { File.Delete(LastErrorPath); } catch { }
            return log.ToString();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && scope.SwitchOff.IsCancellationRequested)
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
        if (!File.Exists(VenvPython)) throw new InvalidOperationException("The 3D Studio engine is not installed on this machine yet.");

        DirectoryInfo work = Directory.CreateTempSubdirectory("parux-3d-");
        try
        {
            string imagePath = Path.Combine(work.FullName, "source" + source.Extension);
            string outputPath = Path.Combine(work.FullName, "result.glb");
            string scriptPath = Path.Combine(work.FullName, "depth_worker.py");
            await File.WriteAllBytesAsync(imagePath, source.Bytes, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(scriptPath, ScriptSource, ct).ConfigureAwait(false);
            (int exitCode, string stdout, string stderr) = await RunDepthCacheOnlyProcessAsync(VenvPython,
                "\"" + scriptPath + "\" \"" + imagePath + "\" \"" + outputPath + "\" " + request.Seed,
                ct, TimeSpan.FromMinutes(4));
            if (exitCode == DepthCacheUnavailableExitCode)
                throw new InvalidOperationException(DepthCacheUnavailableMessage);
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
        string fileName, string arguments, CancellationToken ct, TimeSpan timeout) =>
        RunCapturedAsync(fileName, arguments, ct, timeout, onlyLocalProbe: true);

    internal async Task<(int ExitCode, string Stdout, string Stderr)> RunCapturedAsync(
        string fileName, string arguments, CancellationToken ct, TimeSpan timeout,
        string? workingDirectory = null, Dictionary<string, string>? env = null, bool onlyLocalProbe = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName, Arguments = arguments,
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true
        };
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
snapshot = find_cached_depth_snapshot()
if snapshot is None:
    sys.exit({DepthCacheUnavailableExitCode})

import numpy as np
from PIL import Image
import torch
from transformers import AutoImageProcessor, AutoModelForDepthEstimation, DepthEstimationPipeline
import trimesh

image_path = sys.argv[1]
output_path = sys.argv[2]

start = time.monotonic()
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
