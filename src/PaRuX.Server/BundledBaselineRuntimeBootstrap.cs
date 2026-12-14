using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using PaRuX.Contracts;

namespace PaRuX.Server;

internal enum BundledBaselineRuntimeKind
{
    None,
    Vulkan,
    Cuda13
}

/// <summary>
/// Makes the baseline llama.cpp build harvested into the MSI usable by the existing mutable
/// LocalAiPaths layout. The verified archive itself is staged under Program Files; on first server
/// load only, this bootstrap verifies the staged file manifest again and atomically copies the
/// immutable baseline into the current user's LocalAI/runtime folder. Existing/user-managed
/// runtimes are never overwritten.
/// </summary>
internal static class BundledBaselineRuntimeBootstrap
{
    private const string ManifestRelative = "runtime-baseline/staging-manifest.json";
    private const string VulkanRuntimeFolder = "llama.cpp-b10549-vulkan";
    private const string VulkanPayloadRelative = "runtime-baseline/llama.cpp-b10549-vulkan";
    private const string CudaRuntimeFolder = "llama.cpp-b13035-cuda13.5";
    private const string CudaPayloadRelative = "runtime-baseline/llama.cpp-b13035-cuda13.5";
    private const string CudaBuildTag = "b13035";
    private const string CudaToolkit = "13.5";

    /// <summary>
    /// Called explicitly from Program before anything else. It must NOT be a module initializer:
    /// hardware detection awaits async work whose continuations touch types of this assembly, and
    /// those block on the module-initializer lock held by the initializing thread, so the Server
    /// never started on a clean first run (found by real clean-state testing).
    /// </summary>
    internal static void Initialize()
    {
        if (!OperatingSystem.IsWindows()) return;

        // Keep developer/test launches cheap. MSI staging creates this manifest beside the
        // Server; only then is there a bundled baseline worth selecting or probing for.
        string manifestPath = Path.Combine(
            AppContext.BaseDirectory, ManifestRelative.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(manifestPath)) return;

        // The portable ships only Vulkan. Avoid the expensive NVIDIA telemetry/driver
        // probe (up to 8 seconds) if no CUDA payload is packaged: it cannot be selected.
        string cudaExecutable = Path.Combine(
            AppContext.BaseDirectory,
            CudaPayloadRelative.Replace('/', Path.DirectorySeparatorChar),
            LocalAiPaths.LlamaServerExecutable);
        if (!File.Exists(cudaExecutable))
        {
            InstallBaseline(BundledBaselineRuntimeKind.Vulkan);
            return;
        }

        BundledBaselineRuntimeKind target;
        try { target = DetectRuntimeTarget(); }
        catch { target = BundledBaselineRuntimeKind.None; }
        foreach (BundledBaselineRuntimeKind baseline in BaselinesToInstall(target))
            InstallBaseline(baseline);
    }

    /// <summary>
    /// The bundled Vulkan baseline is always installed, as in 1.9.6: the media assistant and non-NVIDIA text
    /// path run on it. The bundled CUDA 13.5 build is added only for hardware that supports it.
    /// </summary>
    internal static IReadOnlyList<BundledBaselineRuntimeKind> BaselinesToInstall(BundledBaselineRuntimeKind target) =>
        target == BundledBaselineRuntimeKind.Cuda13
            ? new[] { BundledBaselineRuntimeKind.Vulkan, BundledBaselineRuntimeKind.Cuda13 }
            : new[] { BundledBaselineRuntimeKind.Vulkan };

    private static void InstallBaseline(BundledBaselineRuntimeKind kind)
    {
        try
        {
            string? runtimeFolder = kind switch
            {
                BundledBaselineRuntimeKind.Vulkan => VulkanRuntimeFolder,
                BundledBaselineRuntimeKind.Cuda13 => CudaRuntimeFolder,
                _ => null
            };
            string? payloadRelative = kind switch
            {
                BundledBaselineRuntimeKind.Vulkan => VulkanPayloadRelative,
                BundledBaselineRuntimeKind.Cuda13 => CudaPayloadRelative,
                _ => null
            };
            if (runtimeFolder is null || payloadRelative is null) return;

            // Do not replace a selected or legacy CUDA installation. Older NVIDIA drivers keep
            // the existing CUDA 12.4 on-demand path; they must not be routed to bundled Vulkan.
            if (kind == BundledBaselineRuntimeKind.Cuda13 &&
                (LocalAiPaths.GetActiveRuntimeBuildTag("text-cuda") is not null ||
                 File.Exists(Path.Combine(LocalAiPaths.RuntimeCudaPath, LocalAiPaths.LlamaServerExecutable))))
                return;

            string source = Path.Combine(AppContext.BaseDirectory, payloadRelative.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(Path.Combine(source, LocalAiPaths.LlamaServerExecutable))) return; // dev build / no MSI staging

            // The extracted package and Core must see the same runtime.
            // Reuse the canonical root; a copied host config is not authority
            // to install outside a Portable's own data directory.
            string root = LocalAiPaths.Root;
            string target = Path.Combine(root, "runtime", runtimeFolder);
            bool installedByThisBootstrap = false;
            if (!File.Exists(Path.Combine(target, LocalAiPaths.LlamaServerExecutable)))
            {
                // A pre-existing incomplete directory may belong to the user. Preserve it and let
                // the runtime status surface the missing baseline rather than replacing its files.
                if (Directory.Exists(target)) return;

                string[] requiredFiles = kind == BundledBaselineRuntimeKind.Cuda13
                    ? new[] { LocalAiPaths.LlamaServerExecutable, "cudart64_13.dll", "cublas64_13.dll", "cublasLt64_13.dll" }
                    : new[] { LocalAiPaths.LlamaServerExecutable };
                string parent = Path.GetDirectoryName(target)!;
                Directory.CreateDirectory(parent);
                string temp = Path.Combine(parent, "." + runtimeFolder + ".installing-" + Guid.NewGuid().ToString("N"));
                try
                {
                    string manifest = Path.Combine(AppContext.BaseDirectory, ManifestRelative.Replace('/', Path.DirectorySeparatorChar));
                    StageVerifiedBundledPayload(source, manifest, payloadRelative, requiredFiles, temp);
                    if (File.Exists(Path.Combine(target, LocalAiPaths.LlamaServerExecutable)))
                    {
                        Directory.Delete(temp, recursive: true);
                    }
                    else
                    {
                        Directory.Move(temp, target);
                    }
                    installedByThisBootstrap = true;
                }
                catch
                {
                    try { if (Directory.Exists(temp)) Directory.Delete(temp, recursive: true); } catch { }
                    if (!File.Exists(Path.Combine(target, LocalAiPaths.LlamaServerExecutable))) throw;
                }
            }

            // The CUDA baseline has a distinct version/toolkit folder. Select it only when this
            // bootstrap just installed it and no user-selected build already existed.
            if (kind == BundledBaselineRuntimeKind.Cuda13 && installedByThisBootstrap &&
                LocalAiPaths.GetActiveRuntimeBuildTag("text-cuda") is null)
                LocalAiPaths.SetActiveRuntimeBuildTag("text-cuda", CudaBuildTag, CudaToolkit);

            string errorMarker = Path.Combine(
                PaRuX.Contracts.PaRuXDataRoot.Path, "baseline-bootstrap.error.txt");
            try { File.Delete(errorMarker); } catch { }
        }
        catch (Exception ex)
        {
            // A module initializer must not brick the server process. Fail closed by leaving the
            // runtime absent; normal runtime status then reports it unavailable. Persist a local
            // diagnostic so this never becomes a silent partial-copy failure.
            try
            {
                string state = PaRuX.Contracts.PaRuXDataRoot.Path;
                Directory.CreateDirectory(state);
                File.WriteAllText(Path.Combine(state, "baseline-bootstrap.error.txt"),
                    DateTime.UtcNow.ToString("o") + Environment.NewLine + ex);
            }
            catch { }
        }
    }

    internal static BundledBaselineRuntimeKind SelectRuntimeTarget(
        bool inventoryAvailable,
        bool hasNvidiaAdapter,
        double? computeCapability,
        string? driverVersion)
    {
        if (!inventoryAvailable) return BundledBaselineRuntimeKind.None;
        if (!hasNvidiaAdapter) return BundledBaselineRuntimeKind.Vulkan;
        return RuntimeBuildCatalog.PreferredCudaMajor(computeCapability, driverVersion) == 13
            ? BundledBaselineRuntimeKind.Cuda13
            : BundledBaselineRuntimeKind.None;
    }

    private static BundledBaselineRuntimeKind DetectRuntimeTarget()
    {
        GpuInventoryStatus inventory = new GpuInventoryService().GetStatus();
        GpuAdapterStatus? nvidia = inventory.Adapters
            .Where(adapter => adapter.VendorId == RuntimeBackendAdvisor.NvidiaVendor && !adapter.IsSoftware)
            .OrderByDescending(adapter => adapter.DedicatedVideoMemoryBytes)
            .FirstOrDefault();
        if (nvidia is null)
            return SelectRuntimeTarget(inventory.Available, hasNvidiaAdapter: false, null, null);

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        List<GpuPerformanceTelemetryDto> telemetry = new GpuPerformanceTelemetryService()
            .QueryAsync(timeout.Token).GetAwaiter().GetResult();
        double? computeCapability = telemetry.FirstOrDefault(device => device.ComputeCapability is not null &&
            nvidia.Name.Contains(device.Name, StringComparison.OrdinalIgnoreCase))?.ComputeCapability;
        return SelectRuntimeTarget(inventory.Available, hasNvidiaAdapter: true, computeCapability, nvidia.DriverVersion);
    }

    private const FileAttributes NonLocalAttributes = FileAttributes.ReparsePoint | FileAttributes.Offline
        | FileAttributes.Device | (FileAttributes)0x00440000; // Recall-on-open / recall-on-data-access.

    internal static void StageVerifiedBundledPayload(string source, string manifestPath, string payloadRelative,
        IReadOnlyCollection<string> requiredFiles, string staging)
    {
        if (!File.Exists(manifestPath))
            throw new InvalidDataException("The MSI baseline runtime manifest is missing.");

        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(manifestPath));
        JsonElement schema = ReadManifestMember(document.RootElement, "schemaVersion");
        if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out int version) || version != 1)
            throw new InvalidDataException("Unsupported MSI baseline runtime manifest schema.");
        JsonElement files = ReadManifestMember(document.RootElement, "files");
        if (files.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("The MSI baseline runtime manifest has no file inventory.");

        string prefix = payloadRelative + "/";
        var plan = new List<(string[] Parts, long Size, string Hash)>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var required = new HashSet<string>(requiredFiles, StringComparer.Ordinal);
        foreach (JsonElement entry in files.EnumerateArray())
        {
            JsonElement path = ReadManifestMember(entry, "path");
            if (path.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(path.GetString()))
                throw new InvalidDataException("A bundled runtime manifest path is not a file name.");
            string relative = path.GetString()!;
            if (!relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            string inside = relative[prefix.Length..];
            string[] parts = inside.Split('/');
            if (parts.Any(part => !PortableLeafName.IsValid(part)) || !paths.Add(inside))
                throw new InvalidDataException("Bundled runtime manifest contains a nonportable or ambiguous file name.");
            JsonElement sizeMember = ReadManifestMember(entry, "sizeBytes");
            JsonElement hashMember = ReadManifestMember(entry, "sha256");
            string? hash = hashMember.ValueKind == JsonValueKind.String ? hashMember.GetString() : null;
            if (sizeMember.ValueKind != JsonValueKind.Number || !sizeMember.TryGetInt64(out long size) ||
                size < 0 || hash is not { Length: 64 } || !hash.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("Bundled runtime manifest lacks a valid size or SHA-256.");
            required.Remove(inside);
            plan.Add((parts, size, hash));
        }
        if (plan.Count == 0 || required.Count != 0)
            throw new InvalidDataException("The MSI baseline runtime manifest did not list every required file.");

        // Only stage files the manifest actually describes. Verify the copied
        // bytes, not a separately opened source that could have changed since
        // the earlier check. Publication is the caller's single directory move.
        foreach (var file in plan)
        {
            string from = source;
            string to = staging;
            if ((File.GetAttributes(from) & (FileAttributes.Directory | NonLocalAttributes)) != FileAttributes.Directory)
                throw new InvalidDataException("Bundled runtime payload is not an ordinary local directory.");
            for (int i = 0; i < file.Parts.Length; i++)
            {
                from = Path.Combine(from, file.Parts[i]);
                to = Path.Combine(to, file.Parts[i]);
                FileAttributes expected = i + 1 == file.Parts.Length ? 0 : FileAttributes.Directory;
                if ((File.GetAttributes(from) & (FileAttributes.Directory | NonLocalAttributes)) != expected)
                    throw new InvalidDataException("A listed runtime file or folder is not an ordinary local entry.");
            }
            if (new FileInfo(from).Length != file.Size)
                throw new InvalidDataException("Bundled runtime size verification failed.");
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Copy(from, to, overwrite: false);
            using FileStream copied = File.OpenRead(to);
            if (copied.Length != file.Size ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(copied)), file.Hash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Bundled runtime size or SHA-256 verification failed.");
        }
    }
    private static JsonElement ReadManifestMember(JsonElement scope, string name)
    {
        if (scope.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("The MSI baseline runtime manifest entry is not an object.");
        JsonElement value = default;
        bool found = false;
        foreach (JsonProperty property in scope.EnumerateObject())
        {
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found || !property.NameEquals(name))
                throw new InvalidDataException("The MSI baseline runtime manifest member is ambiguous.");
            value = property.Value;
            found = true;
        }
        if (!found)
            throw new InvalidDataException("The MSI baseline runtime manifest member is missing.");
        return value;
    }
}
