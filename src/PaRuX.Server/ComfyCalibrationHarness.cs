using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using PaRuX.Contracts;

namespace PaRuX.Server;

/// <summary>Where the calibration's private ComfyUI lives. Production points at the managed install; a measurement run points the
/// same code at an isolated copy of ComfyUI's code and a Python environment, reaching models read-only through extra_model_paths.</summary>
internal sealed class ComfyHarnessOptions
{
    public required string PythonExe { get; init; }
    public required string MainPy { get; init; }
    public required string WorkingDirectory { get; init; }
    /// <summary>Isolated output/temp/input/user root. Nothing is ever written into the install or its models folder.</summary>
    public required string DataRoot { get; init; }
    /// <summary>Folders searched for the workflow's model files (read-only). The install's own models folder is always included.</summary>
    public IReadOnlyList<string> ModelRoots { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> ExtraLaunchArguments { get; init; } = Array.Empty<string>();
    public string? WorkflowTemplatePath { get; init; }
    public string NvidiaSmi { get; init; } = "nvidia-smi";
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromMinutes(3);
    public TimeSpan JobTimeout { get; init; } = TimeSpan.FromMinutes(6);
    public Func<bool> IsGamingActive { get; init; } = () => false;
    public Func<bool> IsBusy { get; init; } = () => false;
    /// <summary>Production: takes the exclusive GPU lease and stops the resident text/media runtimes. Null in measurement runs.</summary>
    public Func<CancellationToken, Task<IAsyncDisposable?>>? AcquireGpu { get; init; }
    public Func<Task>? AfterRun { get; init; }
}

internal sealed class ComfyCalibrationHarness : IComfyCalibrationHarness
{
    private const string Prompt = "a photograph of a lighthouse on a rocky coast at sunrise, detailed, natural light";
    private readonly ComfyHarnessOptions _o;
    private ComfyEngineSnapshot? _snapshot;
    private DateTime _snapshotUtc;
    private string? _snapshotSelection;

    internal ComfyCalibrationHarness(ComfyHarnessOptions options) => _o = options;

    public bool IsGamingActive() => _o.IsGamingActive();
    public bool IsBusy() => _o.IsBusy();

    private void EnsureNotGaming(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (IsGamingActive()) throw new UnavailableDuringGamingException("Gaming Mode is active; media calibration is unavailable.");
    }

    private Task<T> InGamingScopeAsync<T>(Func<CancellationToken, Task<T>> run, CancellationToken ct)
    {
        EnsureNotGaming(ct);
        return GamingChildGate.Ambient is { } gaming
            ? gaming.RunAsync(ct, (token, _) => RunCheckedAsync(token))
            : RunCheckedAsync(ct);

        async Task<T> RunCheckedAsync(CancellationToken token)
        {
            T result = await run(token).ConfigureAwait(false);
            EnsureNotGaming(token);
            return result;
        }
    }

    internal sealed record CalibrationWorkflowTarget(
        string FamilyId,
        string TemplateFile,
        string MainFileName,
        string MainPath,
        string MainLoaderClass,
        string MainLoaderInput,
        string MainLoaderName,
        string? TextEncoderFileName,
        string? TextEncoderPath,
        string? VaeFileName,
        string? VaePath,
        JsonObject Workflow);

    // ---- inspection -----------------------------------------------------------------------------------------------

    public Task<ComfyEngineSnapshot> InspectAsync(CancellationToken ct) =>
        InGamingScopeAsync(InspectCoreAsync, ct);

    private async Task<ComfyEngineSnapshot> InspectCoreAsync(CancellationToken ct)
    {
        string? selection = SelectedOverride();
        if (_snapshot is { } cached && DateTime.UtcNow - _snapshotUtc < TimeSpan.FromMinutes(10)
            && string.Equals(selection, _snapshotSelection, StringComparison.Ordinal)) return cached;
        (string name, long total, long free, double? cc, string? driver) = await ReadGpuAsync(ct).ConfigureAwait(false);
        string installRoot = _o.WorkingDirectory;
        string comfyVersion = ReadComfyVersion(installRoot);
        string? help = File.Exists(_o.PythonExe) && File.Exists(_o.MainPy)
            ? await RunPythonAsync(new[] { "-B", "-s", _o.MainPy, "--help" }, TimeSpan.FromSeconds(90), ct).ConfigureAwait(false)
            : null;
        ComfyCapabilities caps = ComfyHelpParser.Parse(help);
        JsonObject? probe = File.Exists(_o.PythonExe) ? await ProbeEnvironmentAsync(ct).ConfigureAwait(false) : null;
        string torch = probe?["torch"]?.GetValue<string>() ?? "unknown";
        bool torchCuda = probe?["cuda"]?.GetValue<bool>() ?? false;
        var env = new ComfyEnvironmentFacts(torchCuda,
            probe?["sage"]?.GetValue<bool>() ?? false, probe?["xformers"]?.GetValue<bool>() ?? false, probe?["flash"]?.GetValue<bool>() ?? false);

        CalibrationWorkflowTarget? target = ResolveCalibrationTarget();
        long diffusion = target is null ? 0 : FileSizeOrZero(target.MainPath);
        long te = target?.TextEncoderPath is null ? 0 : FileSizeOrZero(target.TextEncoderPath);
        long vae = target?.VaePath is null ? 0 : FileSizeOrZero(target.VaePath);
        string modelId = target is null ? "unknown" : (LocalBenchmarkIdentity.ModelId(target.MainPath) ?? target.MainFileName);
        string label = target is null ? "unknown" : Path.GetFileNameWithoutExtension(target.MainFileName);
        string? witness = target is null ? null : TargetWitness(target);
        bool hasComplete = witness is not null && diffusion > 0;
        EnsureNotGaming(ct);
        var gpuStatus = new GpuInventoryService().GetStatus();
        string hw = LocalBenchmarkIdentity.HardwareDigest(gpuStatus, 0, LocalBenchmarkIdentity.CpuLabel());
        _snapshot = new ComfyEngineSnapshot(hw, comfyVersion, torch, modelId, label,
            new ComfyGpuFacts(name, total, free, cc, driver, name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase), OperatingSystem.IsWindows()),
            new ComfyModelFootprint(diffusion, te, vae, 1024, 1024), env, caps, hasComplete)
        { CalibrationTargetWitness = witness };
        _snapshotSelection = selection;
        _snapshotUtc = DateTime.UtcNow;
        return _snapshot;
    }

    private async Task<(string Name, long Total, long Free, double? Cc, string? Driver)> ReadGpuAsync(CancellationToken ct)
    {
        EnsureNotGaming(ct);
        string? text = await RunAsync(_o.NvidiaSmi, new[] { "--query-gpu=name,memory.total,memory.free,compute_cap,driver_version", "--format=csv,noheader,nounits" },
            TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        string[] p = (text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split(',', StringSplitOptions.TrimEntries) ?? Array.Empty<string>();
        if (p.Length < 5) return ("unknown", 0, 0, null, null);
        long mib(string s) => long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long v) ? v * 1048576L : 0;
        double? cc = double.TryParse(p[3], NumberStyles.Float, CultureInfo.InvariantCulture, out double c) ? c : null;
        return (p[0], mib(p[1]), mib(p[2]), cc, p[4]);
    }

    private static string ReadComfyVersion(string installRoot)
    {
        try
        {
            string f = Path.Combine(installRoot, "comfyui_version.py");
            foreach (string line in File.ReadLines(f))
                if (line.StartsWith("__version__", StringComparison.Ordinal))
                    return line.Split('"').ElementAtOrDefault(1) ?? "unknown";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return "unknown";
    }

    private async Task<JsonObject?> ProbeEnvironmentAsync(CancellationToken ct)
    {
        const string code = @"
import json, importlib.util
out = {}
try:
    import torch
    out['torch'] = torch.__version__
    out['cuda'] = bool(torch.cuda.is_available()) and torch.version.cuda is not None
except Exception as e:
    out['torch'] = 'unknown'; out['cuda'] = False
def has(m):
    try: return importlib.util.find_spec(m) is not None
    except Exception: return False
out['sage'] = has('sageattention') and has('triton')
out['xformers'] = has('xformers')
out['flash'] = has('flash_attn')
print(json.dumps(out))";
        string? text = await RunPythonAsync(new[] { "-B", "-s", "-c", code }, TimeSpan.FromSeconds(90), ct).ConfigureAwait(false);
        try { return JsonNode.Parse((text ?? "").Split('\n').LastOrDefault(l => l.TrimStart().StartsWith('{')) ?? "{}") as JsonObject; }
        catch (JsonException) { return null; }
    }

    internal JsonObject LoadWorkflow()
    {
        CalibrationWorkflowTarget? target = ResolveCalibrationTarget();
        if (target is not null) return CloneWorkflow(target.Workflow);
        string path = _o.WorkflowTemplatePath ?? LocalAiPaths.ImageWorkflowTemplate;
        if (!File.Exists(path)) { ConfigAssets.EnsureAll(); }
        JsonObject workflow = (JsonObject)JsonNode.Parse(File.ReadAllText(path))!;
        SubstituteInstalledZImage(workflow);
        return workflow;
    }

    /// <summary>Why the last <see cref="ResolveCalibrationTarget"/> returned no target although a model was selected; null otherwise.</summary>
    public string? TargetRefusal { get; private set; }

    internal CalibrationWorkflowTarget? ResolveCalibrationTarget()
    {
        TargetRefusal = null; // never report an earlier call's refusal for this one
        if (_o.WorkflowTemplatePath is { } customPath && File.Exists(customPath))
            return ResolveCustomTemplateTarget(customPath);

        MediaCompanionRegistry registry = MediaCompanionRegistry.Shipped;
        // A selected media checkpoint represents the user's active workload and must win over the
        // default family preference; otherwise calibration can benchmark a different model.
        string[] preferredOrder = { "sdxl", "flux1-schnell", "chroma", "qwen-image", "flux2-klein" };
        var orderedFamilies = new List<RegistryFamily>();
        if (registry.FindFamily("z-image") is { IsSupported: true } zImageFamily)
            orderedFamilies.Add(zImageFamily);
        foreach (string id in preferredOrder)
            if (registry.FindFamily(id) is { IsSupported: true } fam) orderedFamilies.Add(fam);
        foreach (RegistryFamily fam in registry.Families)
            if (fam.IsSupported && fam.Id != "z-image"
                && (fam.Pipelines.Contains("image", StringComparer.Ordinal) || fam.Pipelines.Contains("edit", StringComparer.Ordinal))
                && !orderedFamilies.Contains(fam))
                orderedFamilies.Add(fam);

        TargetRefusal = null;
        string? activeOverride = SelectedOverride();
        if (!string.IsNullOrWhiteSpace(activeOverride))
        {
            foreach (RegistryFamily fam in orderedFamilies)
                if (TryResolveFamilyTarget(fam, activeOverride) is { } overrideTarget)
                    return overrideTarget;
            // The user selected this model: benchmarking another one would report numbers for the wrong workload.
            TargetRefusal = activeOverride.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase)
                ? $"The selected media model '{activeOverride}' is a GGUF file. Calibrating it needs the ComfyUI-GGUF node, which is not installed in the PaRuX-managed ComfyUI; nothing was tuned."
                : $"The selected media model '{activeOverride}' or one of its companion files (text encoder, VAE) is not installed; calibration did not switch to a different model. Finish its download or select another model.";
            return null;
        }

        // With no active override, prefer Z-Image Turbo when the checkpoint and both companions
        // (qwen_3_4b + ae) exist on disk.
        if (registry.FindFamily("z-image") is { } zImage && TryResolveFamilyTarget(zImage, preferInstalledOverride: null) is { } zTarget)
            return zTarget;

        // Otherwise use the first installed supported image/edit family with all companions on disk.
        foreach (RegistryFamily fam in orderedFamilies)
        {
            if (fam.Id == "z-image") continue;
            if (TryResolveFamilyTarget(fam, preferInstalledOverride: null) is { } resolved)
                return resolved;
        }

        return null;
    }

    private static string? SelectedOverride() =>
        LocalAiPaths.GetMediaCheckpointOverride("image") ?? LocalAiPaths.GetMediaCheckpointOverride("edit");

    // Bounded local change witness, not a proof of all checkpoint bytes. Do not store paths or add it to catalogue rankings.
    internal static string? TargetWitness(CalibrationWorkflowTarget target)
    {
        try
        {
            var files = new List<object>();
            foreach (string? path in new[] { target.MainPath, target.TextEncoderPath, target.VaePath })
            {
                if (path is null) { files.Add(""); continue; }
                var file = new FileInfo(path);
                if (!file.Exists || file.Length <= 0) return null;
                files.Add(new { file.FullName, file.Length, Modified = file.LastWriteTimeUtc.Ticks });
            }
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(
                new { target.FamilyId, target.MainLoaderName, target.Workflow, Files = files })));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private CalibrationWorkflowTarget ResolveInspectedTarget(ComfyEngineSnapshot? expected)
    {
        CalibrationWorkflowTarget? target = ResolveCalibrationTarget();
        if (expected is not null && (target is null || expected.CalibrationTargetWitness is not { } witness
            || !string.Equals(witness, TargetWitness(target), StringComparison.Ordinal)))
        {
            _snapshot = null;
            throw new ComfyCalibrationTargetChangedException();
        }
        return target ?? throw new InvalidOperationException("No complete supported media model and companion files were found on disk.");
    }

    public void EnsureCurrentTarget(ComfyEngineSnapshot expected) => ResolveInspectedTarget(expected);

    public async Task<ComfyCalibrationInputLease?> CaptureInputsAsync(ComfyEngineSnapshot expected, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) return null; // Only the Windows runtime path uses the shared-read handles as a guard.
        ComfyCalibrationInputLease lease = await ComfyCalibrationInputLease.OpenAsync(ResolveInspectedTarget(expected), ct)
            .ConfigureAwait(false);
        try { EnsureCurrentTarget(expected); return lease; }
        catch { await lease.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private CalibrationWorkflowTarget? ResolveCustomTemplateTarget(string customPath)
    {
        JsonObject workflow = (JsonObject)JsonNode.Parse(File.ReadAllText(customPath))!;
        SubstituteInstalledZImage(workflow);
        JsonObject? nodes = workflow["prompt"] as JsonObject;
        if (nodes is null) return null;
        JsonObject? loaderNode = nodes["1"] as JsonObject;
        string loaderClass = loaderNode?["class_type"]?.GetValue<string>() ?? "UNETLoader";
        JsonObject? loaderInputs = loaderNode?["inputs"] as JsonObject;
        string loaderInput = loaderInputs?.ContainsKey("ckpt_name") == true ? "ckpt_name" : "unet_name";
        string? mainFile = loaderInputs?[loaderInput]?.GetValue<string>();
        string[] mainFolders = loaderClass == "CheckpointLoaderSimple"
            ? new[] { "checkpoints" }
            : new[] { "diffusion_models", "unet" };
        string? mainPath = FindModel(mainFile, mainFolders);
        if (mainPath is null || string.IsNullOrWhiteSpace(mainFile) || FileSizeOrZero(mainPath) <= 0) return null;

        string? teFile = nodes["2"]?["inputs"]?["clip_name"]?.GetValue<string>();
        string? tePath = string.IsNullOrWhiteSpace(teFile) ? null : FindModel(teFile, "text_encoders", "clip");
        if (!string.IsNullOrWhiteSpace(teFile) && (tePath is null || FileSizeOrZero(tePath) <= 0)) return null;

        string? vaeFile = nodes["3"]?["inputs"]?["vae_name"]?.GetValue<string>();
        string? vaePath = string.IsNullOrWhiteSpace(vaeFile) ? null : FindModel(vaeFile, "vae");
        if (!string.IsNullOrWhiteSpace(vaeFile) && (vaePath is null || FileSizeOrZero(vaePath) <= 0)) return null;

        return new CalibrationWorkflowTarget("custom", Path.GetFileName(customPath), mainFile, mainPath,
            loaderClass, loaderInput, mainFile, teFile, tePath, vaeFile, vaePath, workflow);
    }

    private CalibrationWorkflowTarget? TryResolveFamilyTarget(RegistryFamily family, string? preferInstalledOverride)
    {
        if (family.MainLoader is not { } loader) return null;
        string[] folders = loader.Folder == "checkpoints"
            ? new[] { "checkpoints" }
            : new[] { "diffusion_models", "unet" };
        (string FileName, string FullPath, string LoaderName, int Depth)? main = FindFamilyMainModel(family, folders, preferInstalledOverride);
        if (main is null) return null;

        string? teFile = null, tePath = null, vaeFile = null, vaePath = null;
        foreach (RegistryCompanion companion in family.Companions)
        {
            string[] companionFolders = companion.Folder == "text_encoders"
                ? new[] { "text_encoders", "clip" }
                : new[] { companion.Folder };
            (string FileName, string FullPath)? found = FindCompanionFile(companion, companionFolders);
            if (found is null) return null;
            if (companion.Role == "text_encoder") { teFile = found.Value.FileName; tePath = found.Value.FullPath; }
            else if (companion.Role == "vae") { vaeFile = found.Value.FileName; vaePath = found.Value.FullPath; }
        }

        string? templateFile = family.Id == "qwen-image" && main.Value.FileName.Contains("edit", StringComparison.OrdinalIgnoreCase)
            ? (family.TemplateFor("edit") ?? family.TemplateFor("image"))
            : (family.TemplateFor("image") ?? family.TemplateFor("edit") ?? family.TemplateFile);
        if (string.IsNullOrWhiteSpace(templateFile)) return null;
        JsonObject? workflow = LoadTemplateJson(templateFile);
        if (workflow is null) return null;

        if (family.Id == "flux2-klein")
            ConvertFlux2KleinEditToLightweightT2i(workflow);

        PatchLoaderInputs(workflow, family.MainLoader, main.Value.LoaderName, teFile, vaeFile);
        return new CalibrationWorkflowTarget(family.Id, templateFile, main.Value.FileName, main.Value.FullPath,
            loader.ClassType, loader.Input, main.Value.LoaderName, teFile, tePath, vaeFile, vaePath, workflow);
    }

    private (string FileName, string FullPath, string LoaderName, int Depth)? FindFamilyMainModel(RegistryFamily family, string[] folders, string? preferFile)
    {
        var candidates = new List<(string FileName, string FullPath, string LoaderName, int Depth)>();
        foreach (string root in AllModelRoots())
        {
            foreach (string folder in folders)
            {
                string dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
                IEnumerable<string> files;
                try { files = Directory.EnumerateFiles(dir, "*.safetensors", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
                foreach (string fullPath in files)
                {
                    if (FileSizeOrZero(fullPath) <= 0) continue;
                    string name = Path.GetFileName(fullPath);
                    if (!string.IsNullOrWhiteSpace(preferFile) && !string.Equals(name, preferFile, StringComparison.OrdinalIgnoreCase))
                        continue;
                    MediaFamilyDetection detection = MediaFamilyDetector.DetectFile(fullPath, MediaCompanionRegistry.Shipped);
                    bool matched = string.Equals(detection.FamilyId, family.Id, StringComparison.Ordinal)
                        || (detection.FamilyId is null && MatchesFamilyFileName(family.Id, name));
                    if (!matched) continue;
                    string loaderName = Path.GetRelativePath(dir, fullPath);
                    candidates.Add((name, Path.GetFullPath(fullPath), loaderName, LoaderKey(loaderName).Count(ch => ch == '/')));
                }
            }
        }
        var byPath = candidates.DistinctBy(c => c.FullPath, HostPathComparer).ToArray();
        if (byPath.Length == 0) return null;
        int closestDepth = byPath.Min(c => c.Depth);
        var closest = byPath.Where(c => c.Depth == closestDepth).ToArray();
        // An older saved basename can still refer to one installed copy. If the closest layer
        // has multiple copies, a basename is not sufficient evidence to benchmark any of them.
        if (!string.IsNullOrWhiteSpace(preferFile) && closest.Length != 1) return null;

        var chosen = closest.OrderBy(c => family.Id != "z-image" ? 0
                : c.FileName.Contains("nvfp4", StringComparison.OrdinalIgnoreCase) ? 0
                : c.FileName.Contains("bf16", StringComparison.OrdinalIgnoreCase) ? 1
                : c.FileName.Contains("fp8", StringComparison.OrdinalIgnoreCase) ? 2 : 3)
            .ThenBy(c => c.FileName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.LoaderName, StringComparer.Ordinal).First();
        return byPath.Count(c => SameLoaderName(c.LoaderName, chosen.LoaderName)) == 1 ? chosen : null;
    }

    private static StringComparer HostPathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static string LoaderKey(string name) => name.Replace('\\', '/');

    private static bool SameLoaderName(string a, string b) =>
        string.Equals(LoaderKey(a), LoaderKey(b), StringComparison.OrdinalIgnoreCase);

    internal static string? MatchCalibrationLoaderName(IReadOnlyList<string>? listed, string expected)
    {
        if (listed is null) return null;
        // Handle separator spelling, not a different basename, folder or case-colliding entry.
        string[] matches = listed.Where(v => SameLoaderName(v, expected)).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static bool MatchesFamilyFileName(string familyId, string fileName) => familyId switch
    {
        "z-image" => fileName.StartsWith("z_image_turbo", StringComparison.OrdinalIgnoreCase),
        "flux2-klein" => fileName.StartsWith("flux-2-klein", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("flux2-klein", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("flux_2_klein", StringComparison.OrdinalIgnoreCase),
        "sdxl" => fileName.StartsWith("sd_xl", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("sdxl", StringComparison.OrdinalIgnoreCase),
        "chroma" => fileName.StartsWith("chroma", StringComparison.OrdinalIgnoreCase),
        "flux1-schnell" => fileName.StartsWith("flux1-schnell", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("flux1_schnell", StringComparison.OrdinalIgnoreCase),
        "qwen-image" => fileName.StartsWith("qwen_image", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("qwen-image", StringComparison.OrdinalIgnoreCase),
        _ => false
    };

    private (string FileName, string FullPath)? FindCompanionFile(RegistryCompanion companion, string[] folders)
    {
        IReadOnlyCollection<string> exactPaths = FindModelPaths(companion.FileName, folders);
        if (exactPaths.Count > 1) return null;
        string? exact = exactPaths.FirstOrDefault();
        if (exact is not null && FileSizeOrZero(exact) > 0)
            return (Path.GetFileName(exact), exact);
        if (companion.Match is null) return null;
        var matches = new List<(string FileName, string FullPath)>();
        foreach (string root in AllModelRoots())
        {
            foreach (string folder in folders)
            {
                string dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
                try
                {
                    foreach (string fullPath in Directory.EnumerateFiles(dir))
                    {
                        if (FileSizeOrZero(fullPath) <= 0) continue;
                        string name = Path.GetFileName(fullPath);
                        if (MediaCompanionResolver.GlobMatch(companion.Match.Pattern, name)
                            && !companion.Match.Exclude.Any(ex => MediaCompanionResolver.GlobMatch(ex, name)))
                            matches.Add((name, fullPath));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return matches.Count == 1 ? matches[0] : null;
    }

    private static JsonObject? LoadTemplateJson(string templateFile)
    {
        try
        {
            string diskPath = Path.Combine(LocalAiPaths.ConfigDir, templateFile);
            if (File.Exists(diskPath))
                return JsonNode.Parse(File.ReadAllText(diskPath)) as JsonObject;
            string? embedded = ConfigAssets.ReadEmbedded(templateFile);
            return embedded is null ? null : JsonNode.Parse(embedded) as JsonObject;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static void ConvertFlux2KleinEditToLightweightT2i(JsonObject workflow)
    {
        if (workflow["prompt"] is not JsonObject nodes) return;
        foreach (string removeId in new[] { "4", "5", "6", "9", "10", "11" }) nodes.Remove(removeId);
        if (nodes["12"]?["inputs"] is JsonObject latent)
        {
            latent["width"] = 1024;
            latent["height"] = 1024;
        }
        if (nodes["14"]?["inputs"] is JsonObject sched)
        {
            sched["steps"] = 4;
            sched["width"] = 1024;
            sched["height"] = 1024;
        }
        if (nodes["16"]?["inputs"] is JsonObject guider)
        {
            guider["positive"] = new JsonArray("7", 0);
            guider["negative"] = new JsonArray("8", 0);
        }
    }

    private static void PatchLoaderInputs(JsonObject workflow, RegistryMainLoader loader, string mainFile, string? teFile, string? vaeFile)
    {
        if (workflow["prompt"] is not JsonObject nodes) return;
        if (nodes[loader.Node]?["inputs"] is JsonObject mainInputs)
            mainInputs[loader.Input] = mainFile;
        foreach (KeyValuePair<string, JsonNode?> kv in nodes)
        {
            if (kv.Value is not JsonObject node || node["inputs"] is not JsonObject inputs) continue;
            string? classType = node["class_type"]?.GetValue<string>();
            if (teFile is not null && classType == "CLIPLoader" && inputs.ContainsKey("clip_name"))
                inputs["clip_name"] = teFile;
            else if (vaeFile is not null && classType == "VAELoader" && inputs.ContainsKey("vae_name"))
                inputs["vae_name"] = vaeFile;
        }
    }

    private static JsonObject CloneWorkflow(JsonObject workflow) =>
        (JsonObject)JsonNode.Parse(workflow.ToJsonString())!;

    private static long FileSizeOrZero(string path)
    {
        try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    /// <summary>The template names one Z-Image precision (nvfp4). A PC that installed another one (bf16, int8) would make ComfyUI reject
    /// the calibration workflow ("value not in list"), so the measurement uses whichever Z-Image Turbo file is actually installed.</summary>
    private void SubstituteInstalledZImage(JsonObject workflow)
    {
        JsonObject? inputs = workflow["prompt"]?["1"]?["inputs"] as JsonObject;
        string? wanted = inputs?["unet_name"]?.GetValue<string>();
        if (inputs is null || string.IsNullOrWhiteSpace(wanted) || FindModelPaths(wanted, "diffusion_models", "unet").Count > 0) return;
        foreach (string root in AllModelRoots())
            foreach (string folder in new[] { "diffusion_models", "unet" })
            {
                string dir = Path.Combine(root, folder);
                if (!Directory.Exists(dir)) continue;
                string? alt = Directory.EnumerateFiles(dir, "z_image_turbo*.safetensors")
                    .Select(Path.GetFileName).OfType<string>().OrderBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault();
                if (alt is not null) { inputs["unet_name"] = alt; return; }
            }
    }

    private IEnumerable<string> AllModelRoots()
    {
        yield return Path.Combine(_o.WorkingDirectory, "models");
        foreach (string r in _o.ModelRoots) yield return r;
    }

    private string? FindModel(string? file, params string[] folders)
    {
        IReadOnlyCollection<string> paths = FindModelPaths(file, folders);
        return paths.Count == 1 ? paths.First() : null;
    }

    private IReadOnlyCollection<string> FindModelPaths(string? file, params string[] folders)
    {
        if (string.IsNullOrWhiteSpace(file)) return Array.Empty<string>();
        string key = LoaderKey(file);
        if (key.Contains(':') || key.Split('/').Any(part => string.IsNullOrWhiteSpace(part) || part is "." or ".."))
            return Array.Empty<string>();
        string relative = key.Replace('/', Path.DirectorySeparatorChar);
        var paths = new HashSet<string>(HostPathComparer);
        foreach (string root in AllModelRoots())
            foreach (string folder in folders)
            {
                string p = Path.Combine(root, folder, relative);
                if (File.Exists(p)) paths.Add(Path.GetFullPath(p));
                if (paths.Count > 1) return paths;
            }
        return paths;
    }

    // ---- one candidate --------------------------------------------------------------------------------------------

    public Task<ComfyCandidateRun> RunAsync(IReadOnlyList<string> tuningArguments, int warmRuns, CancellationToken ct,
        ComfyEngineSnapshot? expected = null) =>
        InGamingScopeAsync(token => RunCandidateAsync(tuningArguments, warmRuns, token, expected), ct);

    private async Task<ComfyCandidateRun> RunCandidateAsync(IReadOnlyList<string> tuningArguments, int warmRuns,
        CancellationToken ct, ComfyEngineSnapshot? expected)
    {
        // SEC-F01: the calibration ComfyUI is bound to loopback like the managed one; no candidate may re-bind or expose it.
        if (ComfyLaunchArguments.ContainsNetworkFlag(tuningArguments) || ComfyLaunchArguments.ContainsNetworkFlag(_o.ExtraLaunchArguments))
            throw new InvalidOperationException("A ComfyUI calibration argument names a network option; PaRuX binds ComfyUI to loopback only.");
        CalibrationWorkflowTarget target = ResolveInspectedTarget(expected);
        ct.ThrowIfCancellationRequested();
        // Prepare calibration directories before preparing or evicting any resident GPU model.
        foreach (string sub in new[] { "output", "temp", "input", "user" }) Directory.CreateDirectory(Path.Combine(_o.DataRoot, sub));
        await using IAsyncDisposable? lease = _o.AcquireGpu is null ? null : await _o.AcquireGpu(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The calibration could not acquire its GPU lease.");
        ct.ThrowIfCancellationRequested();
        if (expected is not null) target = ResolveInspectedTarget(expected);
        int port = FreePort();
        string output = Path.Combine(_o.DataRoot, "output");
        ComfyCapabilities caps = expected?.Caps ?? _snapshot?.Caps ?? ComfyCapabilities.None;
        // Isolation and quiet-output flags are optional niceties: a ComfyUI that does not list one still runs, just less isolated.
        var args = new List<string> { "-B", "-s", _o.MainPy, "--listen", "127.0.0.1", "--port", port.ToString(CultureInfo.InvariantCulture) };
        void Optional(string flag, string? value = null)
        {
            if (caps.Flags.Count > 0 && !caps.Supports(flag)) return;
            args.Add(flag);
            if (value is not null) args.Add(value);
        }
        Optional("--disable-auto-launch");
        Optional("--output-directory", output);
        Optional("--temp-directory", Path.Combine(_o.DataRoot, "temp"));
        Optional("--input-directory", Path.Combine(_o.DataRoot, "input"));
        Optional("--user-directory", Path.Combine(_o.DataRoot, "user"));
        Optional("--disable-all-custom-nodes");
        Optional("--dont-print-server");
        Optional("--preview-method", "none");
        args.AddRange(_o.ExtraLaunchArguments);
        args.AddRange(tuningArguments);

        var info = new ProcessStartInfo
        {
            FileName = _o.PythonExe, WorkingDirectory = _o.WorkingDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (string a in args) info.ArgumentList.Add(a);
        info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        info.Environment["PYTHONUTF8"] = "1";

        EnsureNotGaming(ct);
        using var sampler = new VramSampler(_o.NvidiaSmi, EnsureNotGaming);
        Process? process = null;
        GamingChildLease? gaming = null;
        var log = new StringBuilder();
        try
        {
            await sampler.StartAsync(ct).ConfigureAwait(false);
            await Task.Delay(700, ct).ConfigureAwait(false); // let the sampler read the idle baseline
            sampler.MarkWorkloadStart();
            var startClock = Stopwatch.StartNew();
            EnsureNotGaming(ct);
            process = new Process { StartInfo = info };
            gaming = GamingChildGate.StartOwned(process, ct);
            ChildProcessJob.Assign(process);
            process.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (log) { if (log.Length < 6000) log.AppendLine(e.Data); } };
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (log) { if (log.Length < 6000) log.AppendLine(e.Data); } };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            // A released port is not a reservation. Trust only connections
            // whose exact server peer is this newly launched private process.
            ExpectedPeerIdentity? launched = ConnectedPeerAttestation.TryCaptureIdentity(process.Id);
            using HttpClient http = CreateOwnedCalibrationHttpClient(port, launched);
            await WaitReadyAsync(http, process, log, ct).ConfigureAwait(false);
            double startup = startClock.Elapsed.TotalSeconds;
            if (expected is not null) target = ResolveInspectedTarget(expected);
            await VerifyWorkflowModelsInComfyAsync(http, target, ct).ConfigureAwait(false);

            var samples = new List<ComfyRunSample>();
            for (int i = 0; i <= warmRuns; i++)
            {
                EnsureNotGaming(ct);
                if (process.HasExited) throw new InvalidOperationException("ComfyUI exited during the run: " + Tail(log));
                long seed = ComfyMediaOptimizer.SeedFor(i);
                ComfyRunSample sample = await RunJobAsync(http, process, target, seed, output, log, ct).ConfigureAwait(false);
                // Cold is elapsed from process start through first output. Warm samples time only the individual jobs.
                samples.Add(i == 0 ? sample with { Seconds = startClock.Elapsed.TotalSeconds } : sample);
            }
            long? diagnosticVram = await sampler.FinishAsync(ct).ConfigureAwait(false);
            var result = new ComfyCandidateRun(samples, diagnosticVram, startup);
            ComfyMediaOptimizer.ValidateSamples(result, warmRuns);
            if (expected is not null) EnsureCurrentTarget(expected);
            return result;
        }
        finally
        {
            bool stopped = StopOwned(process, gaming);
            sampler.Stop();
            if (!stopped && !ct.IsCancellationRequested)
                throw new InvalidOperationException("The private calibration process did not confirm exit.");
            try { if (_o.AfterRun is { } after) await after().ConfigureAwait(false); } catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
    }

    internal static HttpClient CreateOwnedCalibrationHttpClient(int port, ExpectedPeerIdentity? launched)
    {
        if (port is <= 0 or > 65535 || launched is not { ProcessId: > 0, StartTimeUtcTicks: > 0 } identity
            || string.IsNullOrWhiteSpace(identity.ImagePath))
            throw new InvalidOperationException("Could not verify the identity of the private ComfyUI calibration process.");

        var endpoint = new IPEndPoint(IPAddress.Loopback, port);
        return new HttpClient(AttestedLoopbackHttp.CreateHandler(
            candidate => ExpectedCalibrationPeers(endpoint, candidate, identity),
            allowUnattestedWhenPlatformUnsupported: false))
        {
            BaseAddress = new Uri("http://" + endpoint + "/"),
            Timeout = TimeSpan.FromSeconds(30)
        };
    }

    internal static IReadOnlyList<ExpectedPeerIdentity> ExpectedCalibrationPeers(
        IPEndPoint ownedEndpoint, IPEndPoint connectedEndpoint, ExpectedPeerIdentity identity) =>
        ownedEndpoint.Equals(connectedEndpoint) ? new[] { identity } : Array.Empty<ExpectedPeerIdentity>();

    private async Task VerifyWorkflowModelsInComfyAsync(HttpClient http, CalibrationWorkflowTarget target, CancellationToken ct)
    {
        await VerifyNodeInputInObjectInfoAsync(http, target.MainLoaderClass, target.MainLoaderInput, target.MainLoaderName, target.Workflow, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(target.TextEncoderFileName))
            await VerifyNodeInputInObjectInfoAsync(http, "CLIPLoader", "clip_name", target.TextEncoderFileName, target.Workflow, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(target.VaeFileName))
            await VerifyNodeInputInObjectInfoAsync(http, "VAELoader", "vae_name", target.VaeFileName, target.Workflow, ct).ConfigureAwait(false);
    }

    private static async Task VerifyNodeInputInObjectInfoAsync(
        HttpClient http, string nodeClass, string inputName, string wantedFile, JsonObject workflow, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(20));
            using HttpResponseMessage r = await http.GetAsync($"object_info/{Uri.EscapeDataString(nodeClass)}", cts.Token).ConfigureAwait(false);
            if (!r.IsSuccessStatusCode)
                throw new InvalidOperationException($"ComfyUI could not describe the {nodeClass} node (HTTP {(int)r.StatusCode}); the workflow was not sent.");
            JsonNode? root = JsonNode.Parse(await r.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false));
            if (root?[nodeClass] is null)
                throw new InvalidOperationException($"The ComfyUI runtime has no {nodeClass} node (a custom node is missing); the workflow was not sent.");
            IReadOnlyList<string>? listed = ComboValues(root[nodeClass]?["input"]?["required"]?[inputName]);
            string? match = MatchCalibrationLoaderName(listed, wantedFile);
            if (match is null)
                throw new InvalidOperationException($"ComfyUI did not list one exact choice for {nodeClass}.{inputName}; the workflow was not sent.");
            if (!string.Equals(match, wantedFile, StringComparison.Ordinal) && workflow["prompt"] is JsonObject nodes)
            {
                foreach (KeyValuePair<string, JsonNode?> kv in nodes)
                    if (kv.Value is JsonObject node && string.Equals(node["class_type"]?.GetValue<string>(), nodeClass, StringComparison.Ordinal)
                        && node["inputs"] is JsonObject inputs && inputs[inputName] is JsonValue value
                        && value.TryGetValue<string>(out string? current) && current is not null && SameLoaderName(current, wantedFile))
                        inputs[inputName] = match;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new InvalidOperationException($"ComfyUI did not list the {nodeClass} models within 20 s; the workflow was not sent."); }
        catch (HttpRequestException ex)
        { throw new InvalidOperationException($"ComfyUI could not be reached to check the {nodeClass} models: {ex.Message}"); }
        catch (JsonException) { throw new InvalidOperationException($"ComfyUI returned an unreadable description of the {nodeClass} node."); }
    }

    /// <summary>File choices of a node input in both shapes ComfyUI uses: legacy <c>[["a","b"], {...}]</c> and
    /// current <c>["COMBO", {"options": ["a","b"]}]</c>. Null when the input is not a list of choices.</summary>
    internal static IReadOnlyList<string>? ComboValues(JsonNode? inputSpec)
    {
        if (inputSpec is not JsonArray spec || spec.Count == 0) return null;
        JsonArray? options = spec[0] as JsonArray;
        if (options is null && spec[0] is JsonValue v && v.TryGetValue(out string? kind) && kind == "COMBO" && spec.Count > 1)
            options = spec[1]?["options"] as JsonArray;
        if (options is null) return null;
        return options.Select(o => o is JsonValue jv && jv.TryGetValue(out string? s) ? s : null)
            .Where(s => !string.IsNullOrWhiteSpace(s)).Cast<string>().ToList();
    }

    private async Task WaitReadyAsync(HttpClient http, Process process, StringBuilder log, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + _o.StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited) throw new InvalidOperationException("ComfyUI exited during startup (code " + process.ExitCode + "): " + Tail(log));
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(2));
                using HttpResponseMessage r = await http.GetAsync("system_stats", cts.Token).ConfigureAwait(false);
                if (r.IsSuccessStatusCode) return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            catch (HttpRequestException) { }
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        throw new TimeoutException("ComfyUI did not become healthy in time: " + Tail(log));
    }

    private async Task<ComfyRunSample> RunJobAsync(
        HttpClient http, Process process, CalibrationWorkflowTarget target, long seed, string output, StringBuilder log, CancellationToken ct)
    {
        JsonObject req = CloneWorkflow(target.Workflow);
        // Even candidates with the same seed use different artifact identities.
        string basename = "run-" + Guid.NewGuid().ToString("N");
        req["client_id"] = "parux-calibration-" + basename;
        JsonObject nodes = (JsonObject)req["prompt"]!;
        string saveNodeId = PatchWorkflowForRun(nodes, seed, basename, _o.DataRoot);
        var clock = Stopwatch.StartNew();
        using var content = new StringContent(req.ToJsonString(), Encoding.UTF8, "application/json");
        using HttpResponseMessage queued = await http.PostAsync("prompt", content, ct).ConfigureAwait(false);
        string body = await queued.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        if (!queued.IsSuccessStatusCode) throw new InvalidOperationException("ComfyUI rejected the calibration workflow: " + DescribePromptRejection(body));
        if (JsonNode.Parse(body) is not JsonObject queuedPrompt
            || ReadCalibrationText(queuedPrompt, "prompt_id") is not { Length: 36 } promptId
            || !Guid.TryParseExact(promptId, "D", out _))
            throw new InvalidDataException("The calibration runtime did not acknowledge a valid prompt ID.");
        DateTime deadline = DateTime.UtcNow + _o.JobTimeout;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited) throw new InvalidOperationException("ComfyUI exited mid-job: " + Tail(log));
            await Task.Delay(100, ct).ConfigureAwait(false);
            using HttpResponseMessage h = await http.GetAsync($"history/{promptId}", ct).ConfigureAwait(false);
            if (!h.IsSuccessStatusCode) continue;
            JsonNode? entry = JsonNode.Parse(await h.Content.ReadAsStringAsync(ct).ConfigureAwait(false))?[promptId];
            if (entry is null) continue;
            string? status = entry["status"]?["status_str"]?.GetValue<string>();
            if (string.Equals(status, "error", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("ComfyUI generation failed: " + Clip(entry["status"]?.ToJsonString()) + " " + Tail(log));
            if (entry["status"]?["completed"]?.GetValue<bool>() != true) continue;
            double seconds = clock.Elapsed.TotalSeconds;
            return new ComfyRunSample(seed, seconds,
                RequireCalibrationImage(entry["outputs"], saveNodeId, output, basename));
        }
        throw new TimeoutException("calibration job timed out");
    }

    private static string? ReadCalibrationText(JsonObject node, string key) =>
        node[key] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    internal static string RequireCalibrationImage(JsonNode? outputs, string saveNodeId, string outputRoot, string basename)
    {
        if (outputs is not JsonObject nodes || nodes[saveNodeId] is not JsonObject save
            || save["images"] is not JsonArray { Count: 1 } children || children[0] is not JsonObject image
            || ReadCalibrationText(image, "type") != "output"
            || ReadCalibrationText(image, "subfolder") != "calibration"
            || ReadCalibrationText(image, "filename") is not { } filename
            || filename.Length < basename.Length + 11
            || !filename.StartsWith(basename + "_", StringComparison.Ordinal)
            || !filename.EndsWith("_.png", StringComparison.Ordinal))
            throw new InvalidDataException("The calibration sample was not saved by this job.");

        // SaveImage appends a numeric counter. Neither a preview nor a
        // previous job's artifact can satisfy this sample.
        ReadOnlySpan<char> counter = filename.AsSpan((basename.Length + 1)..^5);
        if (counter.Length < 5 || counter.Length > 10 || counter.IndexOfAnyExceptInRange('0', '9') >= 0)
            throw new InvalidDataException("The calibration sample name is invalid.");

        string path = ComfySavedOutputValidator.ResolvePath(filename, "calibration", outputRoot);
        try
        {
            for (DirectoryInfo? parent = new(Path.GetDirectoryName(path)!); parent is not null; parent = parent.Parent)
                if ((File.GetAttributes(parent.FullName) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException("The calibration output folder is not an ordinary local directory.");
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) != 0
                || new FileInfo(path).Length <= 0)
                throw new InvalidDataException("The calibration output must be a nonempty ordinary file.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("The owned calibration output is unavailable.", ex);
        }
        return path;
    }

    internal static string PatchWorkflowForRun(JsonObject nodes, long seed, string basename, string dataRoot)
    {
        string? saveNodeId = null;
        bool promptPatched = false;
        foreach (KeyValuePair<string, JsonNode?> kv in nodes)
        {
            if (kv.Value is not JsonObject node || node["inputs"] is not JsonObject inputs) continue;
            string? classType = node["class_type"]?.GetValue<string>();
            switch (classType)
            {
                case "CLIPTextEncode":
                    if (!promptPatched && (kv.Key is "4" or "7" || !string.IsNullOrEmpty(inputs["text"]?.GetValue<string>())))
                    {
                        inputs["text"] = Prompt;
                        promptPatched = true;
                    }
                    break;
                case "TextEncodeQwenImageEdit":
                    if (!promptPatched && (kv.Key is "7" || !string.IsNullOrEmpty(inputs["prompt"]?.GetValue<string>())))
                    {
                        inputs["prompt"] = Prompt;
                        promptPatched = true;
                    }
                    break;
                case "TextEncodeQwenImage21":
                    if (!promptPatched && (kv.Key is "4" || !string.IsNullOrEmpty(inputs["prompt"]?.GetValue<string>())))
                    {
                        inputs["prompt"] = Prompt;
                        promptPatched = true;
                    }
                    break;
                case "KSampler":
                    inputs["seed"] = seed;
                    int currentSteps = inputs["steps"]?.GetValue<int>() ?? 8;
                    inputs["steps"] = Math.Min(currentSteps, 8);
                    break;
                case "RandomNoise":
                    inputs["noise_seed"] = seed;
                    break;
                case "Flux2Scheduler":
                    inputs["steps"] = 4;
                    inputs["width"] = 1024;
                    inputs["height"] = 1024;
                    break;
                case "EmptySD3LatentImage":
                case "EmptyLatentImage":
                case "EmptyFlux2LatentImage":
                    inputs["width"] = 1024;
                    inputs["height"] = 1024;
                    break;
                case "LoadImage":
                    EnsureCalibrationSeedImage(dataRoot, "calibration-seed.png");
                    inputs["image"] = "calibration-seed.png";
                    break;
                case "SaveImage":
                    if (saveNodeId is not null)
                        throw new InvalidDataException("A calibration workflow must have one SaveImage node.");
                    inputs["filename_prefix"] = "calibration/" + basename;
                    saveNodeId = kv.Key;
                    break;
            }
        }
        return saveNodeId ?? throw new InvalidDataException("The calibration workflow has no SaveImage node.");
    }

    private static void EnsureCalibrationSeedImage(string dataRoot, string fileName)
    {
        string inputDir = Path.Combine(dataRoot, "input");
        Directory.CreateDirectory(inputDir);
        string path = Path.Combine(inputDir, fileName);
        if (File.Exists(path)) return;
        // Minimal valid 1x1 RGB PNG for workflows that include LoadImage.
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAIAAACQd1PeAAAADElEQVR4nGP4z8AAAAMBAQDJ/pLvAAAAAElFTkSuQmCC");
        File.WriteAllBytes(path, png);
    }

    // ---- image comparison -----------------------------------------------------------------------------------------

    private const string CompareScript = @"
import sys, json
import numpy as np
from PIL import Image
a = np.asarray(Image.open(sys.argv[1]).convert('RGB'), dtype=np.float64)
b = np.asarray(Image.open(sys.argv[2]).convert('RGB'), dtype=np.float64)
if a.shape != b.shape:
    print(json.dumps({'identical': False, 'ssim': 0.0})); sys.exit(0)
identical = bool(np.array_equal(a, b))
if identical:
    print(json.dumps({'identical': True, 'ssim': 1.0})); sys.exit(0)
def integral(x):
    s = np.cumsum(np.cumsum(x, axis=0), axis=1)
    return np.pad(s, ((1, 0), (1, 0)))
def boxmean(x, w):
    s = integral(x)
    h, wd = x.shape
    t = s[w:, w:] - s[:-w, w:] - s[w:, :-w] + s[:-w, :-w]
    return t / (w * w)
ga = a.mean(axis=2); gb = b.mean(axis=2)
w = 7
mu_a = boxmean(ga, w); mu_b = boxmean(gb, w)
saa = boxmean(ga * ga, w) - mu_a ** 2
sbb = boxmean(gb * gb, w) - mu_b ** 2
sab = boxmean(ga * gb, w) - mu_a * mu_b
n = w * w; cov = n / (n - 1)
saa *= cov; sbb *= cov; sab *= cov
c1 = (0.01 * 255) ** 2; c2 = (0.03 * 255) ** 2
ssim = ((2 * mu_a * mu_b + c1) * (2 * sab + c2)) / ((mu_a ** 2 + mu_b ** 2 + c1) * (saa + sbb + c2))
print(json.dumps({'identical': False, 'ssim': float(ssim.mean())}))";

    public Task<ComfyImageComparison> CompareAsync(string referenceImage, string candidateImage, CancellationToken ct) =>
        InGamingScopeAsync(token => CompareCoreAsync(referenceImage, candidateImage, token), ct);

    private async Task<ComfyImageComparison> CompareCoreAsync(string referenceImage, string candidateImage, CancellationToken ct)
    {
        string? text = await RunPythonAsync(new[] { "-B", "-s", "-c", CompareScript, referenceImage, candidateImage }, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);
        JsonNode? n = JsonNode.Parse((text ?? "").Split('\n').LastOrDefault(l => l.TrimStart().StartsWith('{')) ?? "{}");
        if (n?["ssim"] is null) throw new InvalidOperationException("image comparison produced no result");
        return new ComfyImageComparison(n["identical"]?.GetValue<bool>() ?? false, n["ssim"]!.GetValue<double>());
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    private Task<string?> RunPythonAsync(IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct)
    {
        EnsureNotGaming(ct);
        return RunAsync(_o.PythonExe, args, timeout, ct, _o.WorkingDirectory);
    }

    private static async Task<string?> RunAsync(string exe, IReadOnlyList<string> args, TimeSpan timeout,
        CancellationToken ct, string? cwd = null, bool requireSuccessfulStdout = false)
    {
        ct.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo { FileName = exe, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (cwd is not null) info.WorkingDirectory = cwd;
        foreach (string a in args) info.ArgumentList.Add(a);
        info.Environment["PYTHONDONTWRITEBYTECODE"] = "1";
        info.Environment["PYTHONUTF8"] = "1";
        var process = new Process { StartInfo = info };
        GamingChildLease? gaming = null;
        try
        {
            gaming = GamingChildGate.StartOwned(process, ct);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(gaming.Token);
            cts.CancelAfter(timeout);
            Task<string> stdout = requireSuccessfulStdout
                ? NvidiaSmiProbe.ReadBoundedOutputAsync(process.StandardOutput, cts)
                : process.StandardOutput.ReadToEndAsync(cts.Token);
            Task<string> stderr = requireSuccessfulStdout
                ? NvidiaSmiProbe.ReadBoundedOutputAsync(process.StandardError, cts)
                : process.StandardError.ReadToEndAsync(cts.Token);
            Task complete = Task.WhenAll(stdout, stderr, process.WaitForExitAsync(cts.Token));
            try { await complete.WaitAsync(cts.Token).ConfigureAwait(false); }
            finally
            {
                _ = complete.ContinueWith(static failed => _ = failed.Exception,
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            gaming.ThrowIfGamingInterrupted();
            ct.ThrowIfCancellationRequested();
            string output = await stdout.ConfigureAwait(false);
            if (requireSuccessfulStdout) return process.ExitCode == 0 ? output : null;
            return output.Length > 0 ? output : await stderr.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            gaming?.ThrowIfGamingInterrupted();
            ct.ThrowIfCancellationRequested();
            return null;
        }
        catch (Exception ex) when (ex is not UnavailableDuringGamingException
            && ex is (System.ComponentModel.Win32Exception or InvalidOperationException or IOException or InvalidDataException))
        {
            gaming?.ThrowIfGamingInterrupted();
            ct.ThrowIfCancellationRequested();
            return null;
        }
        finally
        {
            _ = StopOwned(process, gaming);
        }
    }

    private static bool StopOwned(Process? process, GamingChildLease? gaming)
    {
        if (process is null) return true;
        bool exited = false;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
        try { exited = process.WaitForExit(5000); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }

        // Do not close the exact handle while the Gaming registry still needs to
        // retry/confirm this child's exit. Never ask the lease to infer an exit
        // from a disposed process object.
        if (exited || gaming is null)
        {
            gaming?.Dispose();
            process.Dispose();
        }
        return exited || gaming is null;
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static string Tail(StringBuilder log)
    {
        lock (log)
        {
            string t = log.ToString();
            // argparse prints the whole usage block first; the reason is the line containing "error:".
            string? err = t.Split('\n').LastOrDefault(l => l.Contains("error:", StringComparison.OrdinalIgnoreCase) || l.Contains("Error", StringComparison.Ordinal));
            return Clip(err ?? (t.Length > 700 ? t[^700..] : t));
        }
    }
    /// <summary>Turns a ComfyUI /prompt 400 body into one readable line: the top error plus the first node errors
    /// (node, class, input, message and details such as "value_not_in_list: ... not in [...]").</summary>
    internal static string DescribePromptRejection(string? body)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(body ?? string.Empty); }
        catch (JsonException) { return Clip(body); }
        if (root is not JsonObject obj) return Clip(body);
        var parts = new List<string>();
        if (obj["error"] is JsonObject err)
        {
            string top = (err["message"]?.ToString() ?? err["type"]?.ToString() ?? "validation error").Trim();
            string details = err["details"]?.ToString()?.Trim() ?? string.Empty;
            parts.Add(details.Length > 0 && !details.Equals(top, StringComparison.Ordinal) ? top + " (" + details + ")" : top);
        }
        if (obj["node_errors"] is JsonObject nodeErrors)
        {
            foreach (KeyValuePair<string, JsonNode?> node in nodeErrors.Take(3))
            {
                string cls = node.Value?["class_type"]?.ToString() ?? "?";
                if (node.Value?["errors"] is not JsonArray errors) continue;
                foreach (JsonNode? e in errors.Take(2))
                {
                    string type = e?["type"]?.ToString() ?? string.Empty;
                    string msg = e?["message"]?.ToString() ?? string.Empty;
                    string det = e?["details"]?.ToString() ?? string.Empty;
                    string input = e?["extra_info"]?["input_name"]?.ToString() ?? string.Empty;
                    parts.Add("node " + node.Key + " " + cls + (input.Length > 0 ? "." + input : string.Empty) + ": "
                        + (type.Length > 0 ? type + " " : string.Empty) + msg + (det.Length > 0 ? " - " + det : string.Empty));
                }
            }
        }
        if (parts.Count == 0) return Clip(body);
        string line = string.Join("; ", parts).Replace('\n', ' ').Replace('\r', ' ');
        return line.Length <= 900 ? line : line[..900];
    }

    private static string Clip(string? v) { string t = (v ?? "").Replace('\n', ' ').Replace('\r', ' '); return t.Length <= 400 ? t : t[..400]; }

    /// <summary>Optional whole-adapter diagnostic, not per-process VRAM. A complete
    /// inventory is read once on each side of the continuous UUID-bearing stream.</summary>
    private sealed class VramSampler(string exe, Action<CancellationToken> ensureNotGaming) : IDisposable
    {
        private const long MaximumSampleGapMs = 2000;
        private readonly ComfyCalibrationVramObservation _observation = new();
        private readonly object _gate = new();
        private Process? _p;
        private GamingChildLease? _gaming;
        private bool _workloadStarted;
        private bool _finished;
        private bool _streamBroken;
        private long _lastSampleAt;

        internal async Task StartAsync(CancellationToken ct)
        {
            ensureNotGaming(ct);
            string? snapshot = await ReadInventoryAsync(ct).ConfigureAwait(false);
            if (!_observation.ObserveInventory(snapshot, final: false)) return;
            var info = new ProcessStartInfo
            {
                FileName = exe, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
            };
            foreach (string arg in (ComfyCalibrationVramObservation.QueryArguments + " --loop-ms=200").Split(' '))
                info.ArgumentList.Add(arg);
            try
            {
                ensureNotGaming(ct);
                _p = new Process { StartInfo = info };
                _gaming = GamingChildGate.StartOwned(_p, ct);
                _p.OutputDataReceived += (_, e) =>
                {
                    lock (_gate)
                    {
                        if (_finished) return;
                        long now = Environment.TickCount64;
                        if (e.Data is null || (_lastSampleAt != 0 && now - _lastSampleAt > MaximumSampleGapMs))
                            _streamBroken = true;
                        _lastSampleAt = now;
                        _observation.AddSample(e.Data, _workloadStarted);
                    }
                };
                _p.BeginOutputReadLine();
            }
            catch (Exception ex) when (ex is not UnavailableDuringGamingException
                && ex is (System.ComponentModel.Win32Exception or InvalidOperationException or IOException or InvalidDataException))
            {
                lock (_gate) _streamBroken = true;
            }
        }

        internal void MarkWorkloadStart()
        {
            lock (_gate) _workloadStarted = true;
        }

        internal async Task<long?> FinishAsync(CancellationToken ct)
        {
            lock (_gate)
            {
                _finished = true;
                if (_streamBroken || _lastSampleAt == 0 || Environment.TickCount64 - _lastSampleAt > MaximumSampleGapMs)
                    return null;
            }
            if (!Stop()) return null;
            string? snapshot = await ReadInventoryAsync(ct).ConfigureAwait(false);
            _observation.ObserveInventory(snapshot, final: true);
            return _observation.PeakDeltaBytes;
        }

        private Task<string?> ReadInventoryAsync(CancellationToken ct)
        {
            ensureNotGaming(ct);
            return RunAsync(exe, ComfyCalibrationVramObservation.QueryArguments.Split(' ', StringSplitOptions.RemoveEmptyEntries),
                NvidiaSmiProbe.Timeout, ct, requireSuccessfulStdout: true);
        }

        internal bool Stop()
        {
            Process? process = _p;
            GamingChildLease? gaming = _gaming;
            _p = null;
            _gaming = null;
            return StopOwned(process, gaming);
        }

        public void Dispose() => _ = Stop();
    }
}
